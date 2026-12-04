Imports System.Text.Json.Nodes

''' <summary>
''' 「工具调用历史」命令：日志会话枚举、记录分页筛选、单条详情、溢出结果切片、原始 JSON。
''' 
''' 数据全部来自磁盘（<c>.harness\toolcalls</c> 与 <c>.harness\llm-sessions</c>），
''' 因此进程重启后仍然可查；工作区没打开时返回空集合而不是报错。
''' </summary>
Public Module LogCommands

    Public Sub Register(router As CommandRouter, context As WorkbenchContext)

        Call router.Register("log.sessions",
            Function(args As JsonObject) As String
                If context.Logs Is Nothing Then
                    Return BridgeProtocol.Ok(BridgeProtocol.J(
                        "tool", New JsonArray(),
                        "llm", New JsonArray(),
                        "runs", New JsonArray()))
                End If

                ' 当前会话用到的日志 id，页面上可以直接高亮“本会话”
                Dim runs As New JsonArray()

                If context.Current IsNot Nothing AndAlso context.Current.Meta.Runs IsNot Nothing Then
                    For Each id In context.Current.Meta.Runs
                        Call runs.Add(JsonValue.Create(id))
                    Next
                End If

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "workspace", context.Workspace,
                    "tool", context.Logs.Sessions(),
                    "llm", context.Logs.LlmSessions(),
                    "runs", runs))
            End Function)

        Call router.Register("log.open",
            Function(args As JsonObject) As String
                If context.Logs Is Nothing Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                Dim sessionId As String = BridgeProtocol.Str(args, "sessionId")
                Dim kind As String = BridgeProtocol.Str(args, "kind", ToolCallLogReader.ToolCallsFolder)

                Dim data As JsonObject = context.Logs.Open(sessionId, kind)

                If data Is Nothing Then
                    Return BridgeProtocol.Fail($"the log session '{sessionId}' was not found")
                End If

                Return BridgeProtocol.OkNode(data)
            End Function)

        Call router.Register("log.records",
            Function(args As JsonObject) As String
                If context.Logs Is Nothing Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                Dim sessionId As String = BridgeProtocol.Str(args, "sessionId")
                Dim data As JsonObject = context.Logs.Records(
                    sessionId,
                    BridgeProtocol.Int(args, "offset", 0),
                    BridgeProtocol.Int(args, "limit", 200),
                    BridgeProtocol.Str(args, "tool"),
                    BridgeProtocol.Str(args, "status"),
                    BridgeProtocol.Str(args, "keyword"))

                If data Is Nothing Then
                    Return BridgeProtocol.Fail($"the log session '{sessionId}' was not found")
                End If

                Return BridgeProtocol.OkNode(data)
            End Function)

        Call router.Register("log.record",
            Function(args As JsonObject) As String
                If context.Logs Is Nothing Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                Dim data As JsonObject = context.Logs.Record(
                    BridgeProtocol.Str(args, "sessionId"),
                    BridgeProtocol.Int(args, "seq", -1))

                If data Is Nothing Then
                    Return BridgeProtocol.Fail("the record was not found")
                End If

                Return BridgeProtocol.OkNode(data)
            End Function)

        Call router.Register("log.payload",
            Function(args As JsonObject) As String
                If context.Logs Is Nothing Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                Dim data As JsonObject = context.Logs.Payload(
                    BridgeProtocol.Str(args, "sessionId"),
                    BridgeProtocol.Str(args, "name"),
                    BridgeProtocol.Int(args, "offset", 0),
                    BridgeProtocol.Int(args, "limit", 40000))

                If data Is Nothing Then
                    Return BridgeProtocol.Fail("the payload file was not found")
                End If

                Return BridgeProtocol.OkNode(data)
            End Function)

        Call router.Register("log.raw",
            Function(args As JsonObject) As String
                If context.Logs Is Nothing Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                Dim data As JsonObject = context.Logs.Raw(
                    BridgeProtocol.Str(args, "sessionId"),
                    BridgeProtocol.Str(args, "name"),
                    BridgeProtocol.Int(args, "maxChars", 400000),
                    BridgeProtocol.Str(args, "kind", ToolCallLogReader.ToolCallsFolder))

                If data Is Nothing Then
                    Return BridgeProtocol.Fail("the log file was not found")
                End If

                Return BridgeProtocol.OkNode(data)
            End Function)

        Call router.Register("log.refresh",
            Function(args As JsonObject) As String
                If context.Logs IsNot Nothing Then
                    Call context.Logs.ClearCache()
                End If

                Return BridgeProtocol.Ok(BridgeProtocol.J("refreshed", True))
            End Function)

    End Sub

End Module
