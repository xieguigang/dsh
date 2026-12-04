Imports System.Threading
Imports System.Threading.Tasks
Imports Harness

''' <summary>
''' 沙盒授权请求与 Web 界面之间的桥。
''' 
''' <see cref="Global.Sandbox.RequestPermission"/> 在**工具执行线程**上同步触发，
''' 而用户在页面上点击按钮是异步的。这里的做法：
''' 
''' 1. 把请求转成 <see cref="PendingPermission"/>，推送 <c>permission.request</c> 事件；
''' 2. 用 <see cref="TaskCompletionSource(Of TResult)"/> 阻塞**工具线程**等待用户决定；
''' 3. 页面调用 <c>permission.resolve</c> 命令 → <see cref="Resolve"/> 完成等待；
''' 4. 超时（默认 60 秒）或宿主关闭时一律视为拒绝，避免工具线程永久挂住。
''' 
''' 关键约束：阻塞的是工具线程，不是 UI 线程。调用方（<see cref="AgentSession"/>）
''' 必须保证 <c>LLMClient.Chat</c> 跑在 <c>Task.Run</c> 里。
''' </summary>
Public Class PermissionBroker

    ''' <summary>一条等待用户决定的授权请求。</summary>
    Public Class PendingPermission

        Public Property id As String
        Public Property operation As String
        Public Property target As String
        Public Property requestedPermission As String
        Public Property justification As String
        Public Property insideWorkspace As Boolean
        Public Property createdAt As String
        Public Property expiresAt As String
        Public Property timeoutMs As Integer

        ''' <summary>用户可以做出的选择：allow / deny / upgrade。</summary>
        Public Property options As String()

        Friend Property Completion As TaskCompletionSource(Of String)
    End Class

    ''' <summary>页面 → 宿主的推送通道。</summary>
    ReadOnly _push As Action(Of String, Object)
    ''' <summary>页面是否已经可以接收事件（未就绪时直接拒绝，不让工具线程干等）。</summary>
    ReadOnly _canAsk As Func(Of Boolean)

    ReadOnly _pending As New Dictionary(Of String, PendingPermission)(StringComparer.Ordinal)
    ReadOnly _sync As New Object()
    Dim _seq As Integer

    Public Sub New(push As Action(Of String, Object), canAsk As Func(Of Boolean))
        If push Is Nothing Then
            Throw New ArgumentNullException(NameOf(push))
        End If

        _push = push
        _canAsk = canAsk
    End Sub

    ''' <summary>等待用户决定的超时时间（毫秒）。</summary>
    Public Property TimeoutMs As Integer = 60000

    ''' <summary>
    ''' 询问用户。返回 <c>allow</c> / <c>deny</c> / <c>upgrade</c>。
    ''' </summary>
    Public Function Ask(e As PermissionEventArg) As String
        If e Is Nothing Then
            Return "deny"
        End If

        Dim askable As Boolean = False

        Try
            askable = If(_canAsk Is Nothing, True, _canAsk())
        Catch
            askable = False
        End Try

        If Not askable Then
            ' 页面还没就绪（启动中 / 正在重新加载）：按拒绝处理并留下记录
            Call LogClosed(e, "deny", "the workbench ui is not ready to answer a permission request")

            Return "deny"
        End If

        Dim item As New PendingPermission With {
            .id = NextId(),
            .operation = e.Operation.ToString(),
            .target = e.Target,
            .requestedPermission = e.RequestedPermission,
            .justification = e.Justification,
            .insideWorkspace = IsInside(e.Target),
            .createdAt = DateTimeOffset.Now.ToString("o"),
            .expiresAt = DateTimeOffset.Now.AddMilliseconds(TimeoutMs).ToString("o"),
            .timeoutMs = TimeoutMs,
            .options = New String() {"allow", "deny", "upgrade"},
            .Completion = New TaskCompletionSource(Of String)(TaskCreationOptions.RunContinuationsAsynchronously)
        }

        SyncLock _sync
            _pending(item.id) = item
        End SyncLock

        Call _push(BridgeProtocol.EventPermission, item)

        Dim decision As String

        Try
            decision = If(item.Completion.Task.Wait(TimeoutMs), item.Completion.Task.Result, "timeout")
        Catch ex As Exception
            decision = "deny"
        End Try

        SyncLock _sync
            Call _pending.Remove(item.id)
        End SyncLock

        If decision = "timeout" Then
            decision = "deny"
            Call LogClosed(e, decision, $"{TimeoutMs} ms passed without an answer, the request is treated as denied")
        End If

        Return decision
    End Function

    ''' <summary>页面回答一条授权请求。</summary>
    ''' <param name="id">请求 id。</param>
    ''' <param name="decision">allow / deny / upgrade。</param>
    ''' <returns>True 表示找到了这条请求并已处理。</returns>
    Public Function Resolve(id As String, decision As String) As Boolean
        If String.IsNullOrEmpty(id) Then
            Return False
        End If

        Dim item As PendingPermission = Nothing

        SyncLock _sync
            _pending.TryGetValue(id, item)
        End SyncLock

        If item Is Nothing Then
            Return False
        End If

        Dim text As String = If(String.IsNullOrWhiteSpace(decision), "deny", decision.Trim().ToLowerInvariant())

        If text <> "allow" AndAlso text <> "upgrade" Then
            text = "deny"
        End If

        ' TrySetResult 可能失败（超时分支已经放弃等待），此时用户的选择被忽略即可
        If Not item.Completion.TrySetResult(text) Then
            Return False
        End If

        Return True
    End Function

    ''' <summary>当前未决的授权请求（页面刷新后重新渲染弹窗用）。</summary>
    Public Function Pending() As PendingPermission()
        SyncLock _sync
            Return _pending.Values.ToArray()
        End SyncLock
    End Function

    ''' <summary>宿主关闭时把未决请求全部置为拒绝，释放工具线程。</summary>
    Public Function DenyAll(reason As String) As Integer
        Dim items As PendingPermission()

        SyncLock _sync
            items = _pending.Values.ToArray()
        End SyncLock

        Dim count As Integer = 0

        For Each item In items
            If item.Completion.TrySetResult("deny") Then
                count += 1
            End If

            Call Push(BridgeProtocol.EventPermissionClosed, New With {
                .id = item.id,
                .decision = "deny",
                .reason = reason
            })
        Next

        Return count
    End Function

    ' ========================================================================
    ' internals
    ' ========================================================================

    Private Sub LogClosed(e As PermissionEventArg, decision As String, reason As String)
        Call Push(BridgeProtocol.EventPermissionClosed, New With {
            .id = "",
            .decision = decision,
            .reason = reason,
            .operation = e.Operation.ToString(),
            .target = e.Target
        })
    End Sub

    Private Sub Push(name As String, payload As Object)
        Try
            Call _push(name, payload)
        Catch
        End Try
    End Sub

    Private Function NextId() As String
        Return "p" & Interlocked.Increment(_seq).ToString()
    End Function

    ''' <summary>
    ''' 当前工作区根目录，仅用于给弹窗标注「工作区内 / 外」；
    ''' 真正的判定由 <see cref="Global.Sandbox"/> 完成。
    ''' </summary>
    Public Property Workspace As String

    ''' <summary>目标是否在工作区内（展示用途）。</summary>
    Private Function IsInside(target As String) As Boolean
        If String.IsNullOrEmpty(target) OrElse String.IsNullOrEmpty(Workspace) Then
            Return False
        End If

        If target.Equals(Workspace, StringComparison.OrdinalIgnoreCase) Then
            Return True
        End If

        Return target.StartsWith(Workspace & IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
    End Function

End Class
