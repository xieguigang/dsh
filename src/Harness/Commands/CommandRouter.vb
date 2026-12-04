Imports System.Text.Json.Nodes
Imports System.Threading.Tasks

''' <summary>
''' 前端命令的分发表。
''' 
''' 命令以名字注册（<c>session.send</c>、<c>skill.list</c> …），处理器接收
''' <see cref="JsonObject"/> 参数、返回 <see cref="BridgeProtocol.Ok"/> /
''' <see cref="BridgeProtocol.Fail"/> 形式的 JSON 文本。
''' 
''' 三条硬性约束：
''' 
''' 1. 处理器**不得**抛出异常给 COM 边界 —— 这里统一 try/catch 后转成失败应答；
''' 2. 处理器默认运行在 UI 线程（<c>WebMessageReceived</c> 的线程），因此需要
'''    调用 <see cref="System.Windows.Forms.FolderBrowserDialog"/> 之类的界面操作是安全的；
''' 3. 长任务（LLM 生成、脚本执行）必须自行转到后台线程，绝不能在这里同步等待，
'''    否则页面会失去响应。
''' </summary>
Public Class CommandRouter

    ReadOnly _handlers As New Dictionary(Of String, Func(Of JsonObject, Task(Of String)))(StringComparer.OrdinalIgnoreCase)
    ReadOnly _names As New List(Of String)()

    Public Sub New()
    End Sub

    ''' <summary>已注册的命令名（供 <c>app.commands</c> 自省）。</summary>
    Public ReadOnly Property Commands As String()
        Get
            Return _names.ToArray()
        End Get
    End Property

    ''' <summary>注册一个异步命令处理器。</summary>
    Public Sub Register(name As String, handler As Func(Of JsonObject, Task(Of String)))
        If String.IsNullOrWhiteSpace(name) OrElse handler Is Nothing Then
            Throw New ArgumentNullException(NameOf(name))
        End If

        _handlers(name) = handler

        If Not _names.Contains(name) Then
            Call _names.Add(name)
        End If
    End Sub

    ''' <summary>注册一个同步命令处理器。</summary>
    Public Sub Register(name As String, handler As Func(Of JsonObject, String))
        If handler Is Nothing Then
            Throw New ArgumentNullException(NameOf(handler))
        End If

        Call Register(name, Function(args As JsonObject) Task.FromResult(handler(args)))
    End Sub

    ''' <summary>分发一次调用。未知命令与处理器异常都变成失败应答。</summary>
    Public Function DispatchAsync(command As String, payload As String) As Task(Of String)
        If String.IsNullOrWhiteSpace(command) Then
            Return Task.FromResult(BridgeProtocol.Fail("the command name is empty"))
        End If

        Dim handler As Func(Of JsonObject, Task(Of String)) = Nothing

        If Not _handlers.TryGetValue(command, handler) Then
            Return Task.FromResult(BridgeProtocol.Fail($"unknown command '{command}'"))
        End If

        Dim args As JsonObject = BridgeProtocol.Payload(payload)

        Return InvokeHandler(command, handler, args)
    End Function

    Private Async Function InvokeHandler(command As String,
                                         handler As Func(Of JsonObject, Task(Of String)),
                                         args As JsonObject) As Task(Of String)

        Try
            Dim result As String = Await handler(args)

            Return If(result, BridgeProtocol.Ok())
        Catch ex As Exception
            Call Console.Error.WriteLine($"[command] {command} 执行失败: {ex}")

            Return BridgeProtocol.Fail($"{command} failed: {ex.Message}")
        End Try
    End Function

End Class
