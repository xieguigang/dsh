Imports System.Text.Json.Nodes
Imports System.Threading.Tasks
Imports Harness

''' <summary>
''' 会话相关命令：增删改查、发送消息、停止生成、清空上下文、权限应答。
''' </summary>
Public Module SessionCommands

    Public Sub Register(router As CommandRouter, context As WorkbenchContext, bridge As WebBridge)

        Call router.Register("session.list",
            Function(args As JsonObject) As String
                Dim current As JsonNode = Nothing

                If context.Current IsNot Nothing Then
                    current = context.Current.Stats()
                End If

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "sessions", context.SessionList(),
                    "current", current))
            End Function)

        Call router.Register("session.create",
            Function(args As JsonObject) As String
                If context.Store Is Nothing Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                Dim meta As SessionMeta = context.CreateSession(BridgeProtocol.Str(args, "title"))

                If meta Is Nothing Then
                    Return BridgeProtocol.Fail("the session could not be created")
                End If

                Call NotifyChanged(bridge, context, "session.created")

                Return BridgeProtocol.OkNode(context.Current.Transcript())
            End Function)

        Call router.Register("session.switch",
            Function(args As JsonObject) As String
                Dim id As String = BridgeProtocol.Str(args, "id")

                If String.IsNullOrEmpty(id) Then
                    Return BridgeProtocol.Fail("'id' is required")
                End If

                Dim meta As SessionMeta = context.SwitchSession(id)

                If meta Is Nothing Then
                    Return BridgeProtocol.Fail($"the session '{id}' does not exist in this workspace")
                End If

                Call NotifyChanged(bridge, context, "session.switched")

                Return BridgeProtocol.OkNode(context.Current.Transcript())
            End Function)

        Call router.Register("session.rename",
            Function(args As JsonObject) As String
                Dim id As String = BridgeProtocol.Str(args, "id")
                Dim title As String = BridgeProtocol.Str(args, "title")

                If String.IsNullOrEmpty(id) OrElse String.IsNullOrWhiteSpace(title) Then
                    Return BridgeProtocol.Fail("both 'id' and 'title' are required")
                End If

                Dim meta As SessionMeta = context.RenameSession(id, title)

                If meta Is Nothing Then
                    Return BridgeProtocol.Fail($"the session '{id}' does not exist")
                End If

                Call NotifyChanged(bridge, context, "session.renamed")

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "id", meta.Id,
                    "title", meta.Title))
            End Function)

        Call router.Register("session.delete",
            Function(args As JsonObject) As String
                Dim id As String = BridgeProtocol.Str(args, "id")

                If String.IsNullOrEmpty(id) Then
                    Return BridgeProtocol.Fail("'id' is required")
                End If

                Dim removed As Boolean = context.DeleteSession(id)

                Call NotifyChanged(bridge, context, "session.deleted")

                Return BridgeProtocol.Ok(BridgeProtocol.J("removed", removed))
            End Function)

        Call router.Register("session.transcript",
            Function(args As JsonObject) As String
                If context.Current Is Nothing Then
                    Return BridgeProtocol.Ok(BridgeProtocol.J(
                        "sessions", New JsonArray(),
                        "messages", New JsonArray(),
                        "total", 0))
                End If

                Dim maxMessages As Integer = BridgeProtocol.Int(args, "maxMessages", 1000)

                Return BridgeProtocol.OkNode(context.Current.Transcript(maxMessages))
            End Function)

        Call router.Register("session.turns",
            Function(args As JsonObject) As String
                Dim store As SessionStore = context.Store

                If store Is Nothing Then
                    Return BridgeProtocol.Ok(BridgeProtocol.J(
                        "sessionId", "",
                        "turns", New JsonArray()))
                End If

                Dim id As String = BridgeProtocol.Str(args, "id")

                If String.IsNullOrEmpty(id) AndAlso context.Current IsNot Nothing Then
                    id = context.Current.SessionId
                End If

                If String.IsNullOrEmpty(id) Then
                    Return BridgeProtocol.Ok(BridgeProtocol.J(
                        "sessionId", "",
                        "turns", New JsonArray()))
                End If

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "sessionId", id,
                    "turns", TurnSummaries.Load(store.TurnsFile(id))))
            End Function)

        Call router.Register("session.stats",
            Function(args As JsonObject) As String
                If context.Current Is Nothing Then
                    Return BridgeProtocol.Ok(BridgeProtocol.J("sessionId", ""))
                End If

                Return BridgeProtocol.OkNode(context.Current.Stats())
            End Function)

        ' ---------------------------------------------------------------- chat
        Call router.Register("session.send",
            Function(args As JsonObject) As String
                Dim text As String = BridgeProtocol.Str(args, "text")

                If String.IsNullOrWhiteSpace(text) Then
                    Return BridgeProtocol.Fail("the message is empty")
                End If

                If context.Current Is Nothing Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                If context.Current.IsBusy Then
                    Return BridgeProtocol.Fail("a request is already running, stop it first")
                End If

                ' 故意不 Await：生成在后台进行，过程通过事件推送，命令立刻返回
                Call context.Current.SendAsync(text)

                Call NotifyChanged(bridge, context, "session.send")

                Return BridgeProtocol.Ok(BridgeProtocol.J("accepted", True))
            End Function)

        Call router.Register("session.cancel",
            Function(args As JsonObject) As String
                If context.Current Is Nothing Then
                    Return BridgeProtocol.Ok(BridgeProtocol.J("cancelled", False))
                End If

                Call context.Current.Cancel()

                Return BridgeProtocol.Ok(BridgeProtocol.J("cancelled", True))
            End Function)

        Call router.Register("session.clear",
            Function(args As JsonObject) As String
                If context.Current Is Nothing Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                Dim cleared As Boolean = context.Current.ClearContext()

                Call NotifyChanged(bridge, context, "session.cleared")

                Return BridgeProtocol.Ok(BridgeProtocol.J("cleared", cleared))
            End Function)

        Call router.Register("session.rebuild",
            Function(args As JsonObject) As String
                If context.Current Is Nothing Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                Call context.Current.Rebuild()

                Return BridgeProtocol.OkNode(context.Current.Stats())
            End Function)

        ' ---------------------------------------------------------------- mode
        Call router.Register("session.mode",
            Function(args As JsonObject) As String
                If context.Current Is Nothing Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                Dim text As String = BridgeProtocol.Str(args, "mode")

        If String.IsNullOrWhiteSpace(text) Then
            Return BridgeProtocol.Fail("'mode' is required (Standard / Plan / Ask / SkillAuthoring)")
        End If

        Dim mode As WorkMode

        If Not [Enum].TryParse(text.Trim(), True, mode) Then
            Return BridgeProtocol.Fail($"unknown mode '{text}'; use Standard, Plan, Ask or SkillAuthoring")
        End If

        ' 技能工具在 workspace 被关闭时，“创建技能”模式没有可用的工具，直接拒绝进入
        If mode = WorkMode.SkillAuthoring AndAlso
           (context.Settings Is Nothing OrElse Not context.Settings.SkillToolsEnabled) Then

            Return BridgeProtocol.Fail("enable skill tools in the workspace settings before switching to skill authoring mode")
        End If

                Dim applied As Boolean = context.Current.SetMode(mode)

                Call NotifyChanged(bridge, context, "session.mode")

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "mode", WorkModes.ToText(mode),
                    "modeLabel", WorkModes.Label(mode),
                    "description", WorkModes.Describe(mode),
                    "applied", applied,
                    "stats", context.Current.Stats()))
            End Function)

        ' ---------------------------------------------------------------- plan
        Call router.Register("session.plan",
            Function(args As JsonObject) As String
                If context.Current Is Nothing Then
                    Return BridgeProtocol.Ok(New JsonObject())
                End If

                Return BridgeProtocol.OkNode(context.Current.Plan.ToJson())
            End Function)

        Call router.Register("plan.pending",
            Function(args As JsonObject) As String
                Dim items As New JsonArray()

                For Each item In context.PlanBroker.Pending()
                    Call items.Add(BridgeProtocol.J(
                        "id", item.id,
                        "sessionId", item.sessionId,
                        "plan", item.plan,
                        "todos", If(item.todos Is Nothing, Nothing, item.todos.DeepClone()),
                        "expiresAt", item.expiresAt,
                        "timeoutMs", item.timeoutMs))
                Next

                Return BridgeProtocol.Ok(BridgeProtocol.J("pending", items))
            End Function)

        Call router.Register("plan.resolve",
            Function(args As JsonObject) As String
                Dim id As String = BridgeProtocol.Str(args, "id")

                If String.IsNullOrEmpty(id) Then
                    Return BridgeProtocol.Fail("'id' is required")
                End If

                Dim decision As String = BridgeProtocol.Str(args, "decision", "reject")
                Dim feedback As String = BridgeProtocol.Str(args, "feedback")

                Dim applied As Boolean = context.PlanBroker.Resolve(id, decision, feedback)

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "applied", applied,
                    "id", id,
                    "decision", decision))
            End Function)

        ' ---------------------------------------------------------------- question
        Call router.Register("question.pending",
            Function(args As JsonObject) As String
                Dim items As New JsonArray()

                For Each item In context.Questions.Pending()
                    Call items.Add(BridgeProtocol.J(
                        "id", item.id,
                        "questions", If(item.questions Is Nothing, Nothing, item.questions.DeepClone()),
                        "expiresAt", item.expiresAt,
                        "timeoutMs", item.timeoutMs))
                Next

                Return BridgeProtocol.Ok(BridgeProtocol.J("pending", items))
            End Function)

        Call router.Register("question.resolve",
            Function(args As JsonObject) As String
                Dim id As String = BridgeProtocol.Str(args, "id")

                If String.IsNullOrEmpty(id) Then
                    Return BridgeProtocol.Fail("'id' is required")
                End If

                Dim applied As Boolean = context.Questions.Resolve(id, ReadAnswers(args))

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "applied", applied,
                    "id", id))
            End Function)

        ' ---------------------------------------------------------------- usage
        Call router.Register("session.usage",
            Function(args As JsonObject) As String
                If context.Current Is Nothing Then
                    Return BridgeProtocol.Ok(BridgeProtocol.J(
                        "history", New JsonArray(),
                        "stats", New JsonObject()))
                End If

                Dim max As Integer = BridgeProtocol.Int(args, "max", 50)

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "history", context.Current.UsageHistory(max),
                    "usage", context.Current.UsageSummary(),
                    "stats", context.Current.Stats()))
            End Function)

        Call router.Register("session.usage.reset",
            Function(args As JsonObject) As String
                If context.Current Is Nothing Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                Return BridgeProtocol.Ok(BridgeProtocol.J("reset", context.Current.ResetUsage()))
            End Function)

        ' ---------------------------------------------------------------- permission
        Call router.Register("permission.resolve",
            Function(args As JsonObject) As String
                Dim id As String = BridgeProtocol.Str(args, "id")
                Dim decision As String = BridgeProtocol.Str(args, "decision", "deny")

                Dim applied As Boolean = context.Broker.Resolve(id, decision)

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "applied", applied,
                    "id", id,
                    "decision", decision))
            End Function)

        Call router.Register("permission.pending",
            Function(args As JsonObject) As String
                Dim items As New JsonArray()

                For Each item In context.Broker.Pending()
                    Call items.Add(BridgeProtocol.J(
                        "id", item.id,
                        "operation", item.operation,
                        "target", item.target,
                        "requestedPermission", item.requestedPermission,
                        "justification", item.justification,
                        "insideWorkspace", item.insideWorkspace,
                        "expiresAt", item.expiresAt,
                        "timeoutMs", item.timeoutMs))
                Next

                Return BridgeProtocol.Ok(BridgeProtocol.J("pending", items))
            End Function)

    End Sub

    ''' <summary>把页面提交的 <c>{ 问题 id: 答案 }</c> 解析成答案字典。</summary>
    Private Function ReadAnswers(args As JsonObject) As Dictionary(Of String, String)
        Dim result As New Dictionary(Of String, String)(StringComparer.Ordinal)
        Dim node As JsonNode = Nothing

        If args Is Nothing OrElse Not args.TryGetPropertyValue("answers", node) OrElse node Is Nothing Then
            Return result
        End If

        Dim answers As JsonObject = TryCast(node, JsonObject)

        If answers Is Nothing Then
            Return result
        End If

        For Each pair In answers
            If pair.Value Is Nothing Then
                Continue For
            End If

            Dim text As String = Nothing
            Dim scalar As JsonValue = TryCast(pair.Value, JsonValue)

            If scalar IsNot Nothing AndAlso scalar.TryGetValue(text) Then
                result(pair.Key) = If(text, "")
            End If
        Next

        Return result
    End Function

    ''' <summary>状态变化后推一条事件，让页面刷新侧边栏与状态栏。</summary>
    Friend Sub NotifyChanged(bridge As WebBridge, context As WorkbenchContext, reason As String)
        Dim current As JsonNode = Nothing

        If context.Current IsNot Nothing Then
            current = context.Current.Stats()
        End If

        Call bridge.Push(BridgeProtocol.EventStatus, BridgeProtocol.J(
            "reason", reason,
            "sessions", context.SessionList(),
            "current", current,
            "workspace", context.Workspace))
    End Sub

End Module
