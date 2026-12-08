Imports System.Text.Json.Nodes
Imports Microsoft.Web.WebView2.Core
Imports Microsoft.Web.WebView2.WinForms

''' <summary>
''' 页面与宿主的消息通道。
''' 
''' 入站：<see cref="CoreWebView2.WebMessageReceived"/>，把 <c>request</c> 报文交给
''' 命令分发器（<see cref="Attach"/> 传入的委托），再把结果以 <c>reply</c> 回送。
''' 
''' 出站："PostWebMessageAsJson"，只在 UI 线程调用；从工具线程、
''' LLM 流式回调等后台线程调用 <see cref="Push"/> 时会自动 <c>BeginInvoke</c> 封送。
''' 
''' 任何异常都在这里被拦住：命令处理器的失败只会变成一条
''' <c>{"ok":false,"error":"..."}</c> 应答，绝不会以 COM 异常的形式打断宿主。
''' </summary>
Public Class WebBridge

    ReadOnly _view As WebView2

    ''' <summary>命令分发器：command + payload(json) → 应答(json)。</summary>
    Dim _dispatch As Func(Of String, String, Task(Of String))

    Dim _attached As Boolean
    Dim _closed As Boolean

    Public Sub New(view As WebView2)
        If view Is Nothing Then
            Throw New ArgumentNullException(NameOf(view))
        End If

        _view = view
    End Sub

    ''' <summary>宿主 UI 线程上的运行状态，供状态栏与权限弹窗兜底判断。</summary>
    Public Property IsReady As Boolean

    ''' <summary>
    ''' 挂上入站监听。必须在 <c>EnsureCoreWebView2Async</c> 之后调用。
    ''' </summary>
    ''' <param name="dispatch">命令分发器，返回值必须是 <see cref="BridgeProtocol.Ok"/> 或 <see cref="BridgeProtocol.Fail"/>。</param>
    Public Sub Attach(dispatch As Func(Of String, String, Task(Of String)))
        If _attached Then
            Return
        End If

        _dispatch = dispatch

        AddHandler _view.CoreWebView2.WebMessageReceived, AddressOf OnWebMessageReceived

        ' 页面还没加载完、事件监听也还没挂上，此时推送会静默丢失；
        ' 因此就绪状态由页面自己调用 app.init 时置位（见 MarkDocumentReady）
        _attached = True
    End Sub

    ''' <summary>页面加载完成后由宿主置位。</summary>
    Public Sub MarkDocumentReady()
        IsReady = True
    End Sub

    ''' <summary>入站报文：解析信封，调用分发器，回送应答。</summary>
    Private Async Sub OnWebMessageReceived(sender As Object, e As CoreWebView2WebMessageReceivedEventArgs)
        Dim requestId As String = Nothing
        Dim command As String = Nothing

        Try
            ' 只认工作台自己的顶层页面：预览文档即便与页面同源，也不该能驱动宿主命令
            If Not IsTrustedSource(e.Source) Then
                Call WorkbenchLog.Write("bridge", $"ignored a message from an untrusted source: {e.Source}")
                Return
            End If

            Dim root As JsonObject = BridgeProtocol.Payload(e.WebMessageAsJson)

            If BridgeProtocol.Str(root, "type") <> BridgeProtocol.KindRequest Then
                ' 目前只有 request 一种入站报文；其余类型（例如页面自己的日志）忽略
                Return
            End If

            requestId = BridgeProtocol.Str(root, "id")
            command = BridgeProtocol.Str(root, "command")

            If String.IsNullOrEmpty(requestId) OrElse String.IsNullOrEmpty(command) Then
                Return
            End If

            Dim payload As String = BridgeProtocol.Str(root, "payload")
            Dim result As String
            Dim watch As Stopwatch = Stopwatch.StartNew()

            If _dispatch Is Nothing Then
                result = BridgeProtocol.Fail("the host command router is not attached yet")
            Else
                Try
                    result = Await _dispatch(command, payload)
                Catch ex As Exception
                    result = BridgeProtocol.Fail($"{command} failed: {ex.Message}")
                    Call WorkbenchLog.WriteException("bridge", command, ex)
                End Try
            End If

            watch.Stop()

            ' 命令量不大（流式片段走事件而不是命令），这里按条记录便于排查“页面点不动”的问题
            Call WorkbenchLog.Write("bridge",
                                    $"{command} {watch.ElapsedMilliseconds}ms " &
                                    If(result.Contains("""ok"":false"), "FAIL", "ok"))

            Call Post(BridgeProtocol.Envelope(
                BridgeProtocol.KindReply,
                id:=requestId,
                command:=command,
                payload:=If(result, BridgeProtocol.Ok())))
        Catch ex As Exception
            ' 连应答都构造不出来时，至少让页面知道这次调用失败了
            If Not String.IsNullOrEmpty(requestId) Then
                Call Post(BridgeProtocol.Envelope(
                    BridgeProtocol.KindReply,
                    id:=requestId,
                    command:=command,
                    payload:=BridgeProtocol.Fail(ex.Message)))
            End If
        End Try
    End Sub

    ''' <summary>
    ''' 每条出站事件都会经过这里，<paramref name="payloadJson"/> 是事件载荷原文。
    ''' 供宿主侧界面（如 WinForms 状态栏）镜像运行态；订阅者只读，不得回写通道。
    ''' </summary>
    Public Event EventPushed(name As String, payloadJson As String)

    ''' <summary>向页面推送一个事件，<paramref name="payload"/> 会被序列化成 JSON。</summary>
    Public Sub Push(name As String, Optional payload As Object = Nothing)
        Call PushJson(name, If(payload Is Nothing, "{}", BridgeProtocol.Serialize(payload)))
    End Sub

    ''' <summary>向页面推送一个事件，<paramref name="payloadJson"/> 必须已经是 JSON 文本。</summary>
    Public Sub PushJson(name As String, payloadJson As String)
        If _closed Then
            Return
        End If

        ' 页面还没挂上监听时推送会丢失，但宿主侧观察者仍应看到这条事件
        Try
            RaiseEvent EventPushed(name, If(payloadJson, "{}"))
        Catch ex As Exception
            ' 观察者是纯展示层，绝不能因为它让生成线程报错
            Call Console.Error.WriteLine($"[bridge] event observer failed: {name}: {ex.Message}")
        End Try

        Call Post(BridgeProtocol.Envelope(
            BridgeProtocol.KindEvent,
            eventName:=name,
            payload:=If(payloadJson, "{}")))
    End Sub

    ''' <summary>关闭通道：之后所有推送都静默丢弃（窗体正在销毁时不再访问 WebView2）。</summary>
    Public Sub Close()
        _closed = True
        IsReady = False

        If _attached AndAlso _view IsNot Nothing AndAlso Not _view.IsDisposed Then
            Try
                RemoveHandler _view.CoreWebView2.WebMessageReceived, AddressOf OnWebMessageReceived
            Catch
            End Try
        End If

        _attached = False
    End Sub

    ''' <summary>
    ''' 只接受工作台顶层页面（<c>https://harness.local/index.html</c>）发来的报文。
    ''' 预览的 HTML 文档与服务同源，若不加限制，它们也能向宿主发命令。
    ''' </summary>
    Private Shared Function IsTrustedSource(source As String) As Boolean
        If String.IsNullOrEmpty(source) Then
            Return False
        End If

        If Not source.StartsWith(AppResourceServer.BaseUrl, StringComparison.OrdinalIgnoreCase) Then
            Return False
        End If

        Dim rest As String = source.Substring(AppResourceServer.BaseUrl.Length)

        Return rest.StartsWith("index.html", StringComparison.OrdinalIgnoreCase)
    End Function

    ''' <summary>
    ''' 真正写往页面。必须在 UI 线程执行：后台线程调用时封送去 UI 线程，
    ''' 但封送目标可能已经销毁（窗体关闭中），因此每一步都做存活性判断。
    ''' </summary>
    Private Sub Post(json As String)
        If _closed OrElse _view Is Nothing OrElse _view.IsDisposed Then
            Return
        End If

        Try
            If _view.IsHandleCreated AndAlso _view.InvokeRequired Then
                Call _view.BeginInvoke(New Action(Of String)(AddressOf PostCore), json)
            Else
                Call PostCore(json)
            End If
        Catch ex As Exception
            ' 句柄在封送过程中被销毁：丢弃这条推送即可，会话状态仍以磁盘日志为准
            Call App.LogException(ex)
        End Try
    End Sub

    Private Sub PostCore(json As String)
        Try
            Dim core As CoreWebView2 = _view.CoreWebView2

            If core Is Nothing Then
                Return
            End If

            Call core.PostWebMessageAsJson(json)
        Catch ex As Exception
            ' 页面还没挂上监听、或者 WebView2 正在销毁：静默失败
        End Try
    End Sub

End Class
