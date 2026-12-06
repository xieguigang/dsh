Option Infer On
Imports System.Threading
Imports System.Text.Json.Nodes
Imports Harness

''' <summary>
''' 计划模式下 <c>submit_plan</c> 与页面之间的桥：模型提交计划后阻塞等待用户批准。
''' 
''' 交互与 <see cref="PermissionBroker"/> / <see cref="QuestionBroker"/> 一致：
''' 推送 <c>plan.request</c> → 页面弹确认框 → <c>plan.resolve</c> 完成等待。
''' 超时按「拒绝」处理，用户点「停止生成」时由 <see cref="DenyAll"/> 一并释放。
''' </summary>
Public Class PlanBroker

    ''' <summary>一次计划确认的结果。</summary>
    Public Class PlanDecision

        Public Property Approved As Boolean
        Public Property Feedback As String
        Public Property TimedOut As Boolean

        Public Shared Function Reject(reason As String) As PlanDecision
            Return New PlanDecision With {.Approved = False, .Feedback = reason}
        End Function
    End Class

    ''' <summary>一条等待批准的计划。</summary>
    Public Class PendingPlan

        Public Property id As String
        Public Property sessionId As String
        Public Property plan As String
        Public Property todos As JsonArray
        Public Property createdAt As String
        Public Property expiresAt As String
        Public Property timeoutMs As Integer

        Friend Property Completion As TaskCompletionSource(Of PlanDecision)
    End Class

    ReadOnly _push As Action(Of String, Object)
    ReadOnly _canAsk As Func(Of Boolean)

    ReadOnly _pending As New Dictionary(Of String, PendingPlan)(StringComparer.Ordinal)
    ReadOnly _sync As New Object()
    Dim _seq As Integer

    Public Sub New(push As Action(Of String, Object), canAsk As Func(Of Boolean))
        If push Is Nothing Then
            Throw New ArgumentNullException(NameOf(push))
        End If

        _push = push
        _canAsk = canAsk
    End Sub

    ''' <summary>等待用户批准的超时时间（毫秒）。</summary>
    Public Property TimeoutMs As Integer = 600000

    ''' <summary>当前未决的计划（页面刷新后重新渲染用）。</summary>
    Public Function Pending() As PendingPlan()
        SyncLock _sync
            Return _pending.Values.ToArray()
        End SyncLock
    End Function

    ''' <summary>
    ''' 把计划交给用户确认，并阻塞到有结果为止。
    ''' </summary>
    Public Function Request(sessionId As String, plan As String, todos As JsonArray) As PlanDecision
        Dim askable As Boolean

        Try
            askable = If(_canAsk Is Nothing, True, _canAsk())
        Catch
            askable = False
        End Try

        If Not askable Then
            Return PlanDecision.Reject("the workbench ui is not ready to confirm a plan")
        End If

        Dim item As New PendingPlan With {
            .id = NextId(),
            .sessionId = sessionId,
            .plan = plan,
            .todos = If(todos, New JsonArray()),
            .createdAt = DateTimeOffset.Now.ToString("o"),
            .expiresAt = DateTimeOffset.Now.AddMilliseconds(TimeoutMs).ToString("o"),
            .timeoutMs = TimeoutMs,
            .Completion = New TaskCompletionSource(Of PlanDecision)(TaskCreationOptions.RunContinuationsAsynchronously)
        }

        SyncLock _sync
            _pending(item.id) = item
        End SyncLock

        Call Push(BridgeProtocol.EventPlan, New With {
            .id = item.id,
            .sessionId = item.sessionId,
            .plan = item.plan,
            .todos = item.todos,
            .createdAt = item.createdAt,
            .expiresAt = item.expiresAt,
            .timeoutMs = item.timeoutMs
        })

        Dim decision As PlanDecision = Nothing

        Try
            If item.Completion.Task.Wait(TimeoutMs) Then
                decision = item.Completion.Task.Result
            End If
        Catch ex As Exception
            decision = Nothing
        End Try

        SyncLock _sync
            Call _pending.Remove(item.id)
        End SyncLock

        If decision Is Nothing Then
            decision = New PlanDecision With {
                .Approved = False,
                .Feedback = "the plan was not confirmed before it expired",
                .TimedOut = True
            }

            Call Push(BridgeProtocol.EventPlanClosed, New With {
                .id = item.id,
                .decision = "timeout",
                .feedback = decision.Feedback
            })
        Else
            Call Push(BridgeProtocol.EventPlanClosed, New With {
                .id = item.id,
                .decision = If(decision.Approved, "approve", "reject"),
                .feedback = decision.Feedback
            })
        End If

        Return decision
    End Function

    ''' <summary>页面回答一条计划请求。</summary>
    ''' <param name="id">计划请求 id。</param>
    ''' <param name="decision"><c>approve</c> / <c>reject</c>。</param>
    ''' <param name="feedback">拒绝时用户给出的修改意见。</param>
    Public Function Resolve(id As String, decision As String, Optional feedback As String = Nothing) As Boolean
        If String.IsNullOrEmpty(id) Then
            Return False
        End If

        Dim item As PendingPlan = Nothing

        SyncLock _sync
            _pending.TryGetValue(id, item)
        End SyncLock

        If item Is Nothing Then
            Return False
        End If

        Dim approved As Boolean = String.Equals(If(decision, "").Trim(), "approve", StringComparison.OrdinalIgnoreCase) OrElse
                                  String.Equals(If(decision, "").Trim(), "approved", StringComparison.OrdinalIgnoreCase)

        Return item.Completion.TrySetResult(New PlanDecision With {
            .Approved = approved,
            .Feedback = If(feedback, "")
        })
    End Function

    ''' <summary>宿主关闭 / 用户停止生成时，让所有未决计划按拒绝结束。</summary>
    Public Function DenyAll(reason As String) As Integer
        Dim items As PendingPlan()

        SyncLock _sync
            items = _pending.Values.ToArray()
        End SyncLock

        Dim count As Integer = 0

        For Each item In items
            If item.Completion.TrySetResult(PlanDecision.Reject(reason)) Then
                count += 1
            End If

            Call Push(BridgeProtocol.EventPlanClosed, New With {
                .id = item.id,
                .decision = "reject",
                .feedback = reason
            })
        Next

        Return count
    End Function

    Private Sub Push(name As String, payload As Object)
        Try
            Call _push(name, payload)
        Catch
        End Try
    End Sub

    Private Function NextId() As String
        Return "plan" & Interlocked.Increment(_seq).ToString()
    End Function

End Class
