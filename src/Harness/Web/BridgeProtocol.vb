Imports System.Text.Encodings.Web
Imports System.Text.Json
Imports System.Text.Json.Nodes
Imports System.Text.Json.Serialization

''' <summary>
''' 工作台前端（WebView2 内的页面）与 WinForms 宿主之间的报文契约。
''' 
''' 只有三条报文：
''' 
''' 1. <c>request</c> - 页面发起一次命令调用：
'''    <code>{ "type": "request", "id": "r17", "command": "session.send", "payload": "{...}" }</code>
''' 2. <c>reply</c> - 宿主对该调用的应答，<see cref="Envelope"/> 中的 payload 是
'''    <c>{ ok, data, error }</c> 的 JSON 文本：
'''    <code>{ "type": "reply", "id": "r17", "payload": "{\"ok\":true,\"data\":{}}" }</code>
''' 3. <c>event</c> - 宿主主动推送的流式事件 / 状态变化 / 权限询问：
'''    <code>{ "type": "event", "event": "llm.delta", "payload": "{...}" }</code>
''' 
''' payload 一律以 **JSON 字符串**承载而不是嵌套对象：序列化只发生一次，
''' 页面端 <c>JSON.parse</c> 一次即可拿到对象，避免 VB 匿名对象与 JsonNode 之间的二次转义。
''' </summary>
Public Module BridgeProtocol

    ''' <summary>页面 → 宿主：一次命令调用。</summary>
    Public Const KindRequest As String = "request"
    ''' <summary>宿主 → 页面：对某次命令调用的应答。</summary>
    Public Const KindReply As String = "reply"
    ''' <summary>宿主 → 页面：主动推送。</summary>
    Public Const KindEvent As String = "event"

    ''' <summary>模型流式输出的一小段文本（think 或 output）。</summary>
    Public Const EventLlmDelta As String = "llm.delta"
    ''' <summary>一次生成开始 / 结束 / 失败。</summary>
    Public Const EventLlmState As String = "llm.state"
    ''' <summary>一次工具调用完成（名称、参数、耗时、状态、结果预览）。</summary>
    Public Const EventToolCall As String = "tool.call"
    ''' <summary>沙盒请求授权，页面需要弹出确认框。</summary>
    Public Const EventPermission As String = "permission.request"
    ''' <summary>一条权限请求已被处理（超时、由其它入口决定或宿主关闭）。</summary>
    Public Const EventPermissionClosed As String = "permission.closed"
    ''' <summary>会话 / 工作区级别的状态发生变化，页面应刷新快照。</summary>
    Public Const EventStatus As String = "app.status"
    ''' <summary>
    ''' 一个回合结束后，本轮工作区新增 / 修改 / 删除的文件清单
    ''' （payload: <c>sessionId, turn, added[], modified[], deleted[]</c>）。
    ''' </summary>
    Public Const EventWorkspaceChanged As String = "workspace.changed"
    ''' <summary>
    ''' 一次生成过程中 / 结束时的 token 用量快照
    ''' （payload: <c>sessionId, live, elapsedMs, tokensPerSecond, lastRound, turnUsage, cumulative...</c>）。
    ''' </summary>
    Public Const EventLlmUsage As String = "llm.usage"
    ''' <summary>模型通过 <c>ask_user_question</c> 提问，页面需要弹出问答界面。</summary>
    Public Const EventQuestion As String = "question.request"
    ''' <summary>一条提问已被回答、取消或超时。</summary>
    Public Const EventQuestionClosed As String = "question.closed"
    ''' <summary>计划模式下模型提交了计划，等待用户批准。</summary>
    Public Const EventPlan As String = "plan.request"
    ''' <summary>一条计划请求已结束（批准 / 拒绝 / 超时）。</summary>
    Public Const EventPlanClosed As String = "plan.closed"
    ''' <summary>计划正文或待办清单更新（payload: <c>plan, todos, status</c>）。</summary>
    Public Const EventPlanUpdated As String = "plan.update"
    ''' <summary>待办清单的单项状态变化（payload: <c>todos</c>）。</summary>
    Public Const EventTodo As String = "todo.update"
    ''' <summary>
    ''' 后台摘要模型生成了新的会话标题
    ''' （payload: <c>sessionId, title, titleSource</c>）。页面只需更新标题与侧边栏，不必整页刷新。
    ''' </summary>
    Public Const EventSessionTitle As String = "session.title"
    ''' <summary>
    ''' 某一回合的 TOC 标题已写入 <c>turns.json</c>
    ''' （payload: <c>sessionId, turn</c>）；左侧栏目录按需重新拉取。
    ''' </summary>
    Public Const EventSessionTurns As String = "session.turns.changed"

    ''' <summary>
    ''' 统一序列化选项：忽略空值、不转义中文与斜杠、属性名保持代码中的写法
    ''' （宿主侧的 DTO 与本模块的匿名对象都显式使用 camelCase 成员名）。
    ''' </summary>
    Public ReadOnly JsonOptions As New JsonSerializerOptions With {
        .DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        .Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        .PropertyNameCaseInsensitive = True,
        .WriteIndented = False
    }

    ''' <summary>
    ''' 构造一个 <see cref="JsonObject"/>：<c>J("a", 1, "b", "x")</c>。
    ''' 
    ''' VB 的对象初始化器不能给带参数的索引器赋值（<c>With {.Item("a") = 1}</c> 不合法），
    ''' 而 <see cref="JsonObject"/> 又只提供索引器/Add，因此统一走这个辅助函数：
    ''' 键值成对传入，值可以是 <see cref="JsonNode"/>、CLR 对象或 Nothing（Nothing 会写成 null 节点）。
    ''' </summary>
    Public Function J(ParamArray fields As Object()) As JsonObject
        Dim o As New JsonObject()

        If fields Is Nothing Then
            Return o
        End If

        Dim i As Integer = 0

        While i + 1 < fields.Length
            Dim key As String = If(fields(i) Is Nothing, "", fields(i).ToString())

            If Not String.IsNullOrEmpty(key) Then
                o(key) = ToNode(fields(i + 1))
            End If

            i += 2
        End While

        Return o
    End Function

    ''' <summary>把任意值转成 <see cref="JsonNode"/>（已经是节点的直接透传）。</summary>
    Public Function ToNode(value As Object) As JsonNode
        If value Is Nothing Then
            Return Nothing
        End If

        If TypeOf value Is JsonNode Then
            Return DirectCast(value, JsonNode)
        End If

        Return JsonSerializer.SerializeToNode(value, JsonOptions)
    End Function

    ''' <summary>把一个 CLR 对象序列化成 JSON 文本。</summary>
    Public Function Serialize(value As Object, Optional options As JsonSerializerOptions = Nothing) As String
        If value Is Nothing Then
            Return "null"
        End If

        Return JsonSerializer.Serialize(value, If(options, JsonOptions))
    End Function

    ''' <summary>成功应答：<c>{ "ok": true, "data": ... }</c>。</summary>
    Public Function Ok(Optional data As Object = Nothing) As String
        Dim o As New JsonObject()

        o("ok") = JsonValue.Create(True)

        If data IsNot Nothing Then
            o("data") = JsonSerializer.SerializeToNode(data, JsonOptions)
        End If

        Return o.ToJsonString(JsonOptions)
    End Function

    ''' <summary>成功应答，data 已经是 <see cref="JsonNode"/>（避免再次序列化）。</summary>
    Public Function OkNode(data As JsonNode) As String
        Dim o As New JsonObject()

        o("ok") = JsonValue.Create(True)

        If data IsNot Nothing Then
            o("data") = data
        End If

        Return o.ToJsonString(JsonOptions)
    End Function

    ''' <summary>失败应答：<c>{ "ok": false, "error": "..." }</c>。</summary>
    Public Function Fail(message As String) As String
        Dim o As New JsonObject()

        o("ok") = JsonValue.Create(False)
        o("error") = JsonValue.Create(If(message, "unknown error"))

        Return o.ToJsonString(JsonOptions)
    End Function

    ''' <summary>构造一条线上报文；为空的字段直接省略。</summary>
    Public Function Envelope(kind As String,
                             Optional id As String = Nothing,
                             Optional command As String = Nothing,
                             Optional eventName As String = Nothing,
                             Optional payload As String = Nothing) As String

        Dim o As New JsonObject()

        o("type") = JsonValue.Create(kind)

        If Not String.IsNullOrEmpty(id) Then
            o("id") = JsonValue.Create(id)
        End If
        If Not String.IsNullOrEmpty(command) Then
            o("command") = JsonValue.Create(command)
        End If
        If Not String.IsNullOrEmpty(eventName) Then
            o("event") = JsonValue.Create(eventName)
        End If
        If payload IsNot Nothing Then
            o("payload") = JsonValue.Create(payload)
        End If

        Return o.ToJsonString(JsonOptions)
    End Function

    ''' <summary>
    ''' 解析命令的参数文本。空文本或非法 JSON 一律退化成空对象，
    ''' 命令处理器因此不必为参数缺失写一堆判空分支。
    ''' </summary>
    Public Function Payload(text As String) As JsonObject
        If String.IsNullOrWhiteSpace(text) Then
            Return New JsonObject()
        End If

        Try
            Dim node As JsonNode = JsonNode.Parse(text)

            If TypeOf node Is JsonObject Then
                Return DirectCast(node, JsonObject)
            End If
        Catch ex As Exception
            ' 非法 JSON 与空参数等价：命令处理器会用默认值
        End Try

        Return New JsonObject()
    End Function

    ''' <summary>读取字符串参数；缺失或为 null 时返回 <paramref name="fallback"/>。</summary>
    Public Function Str(node As JsonObject, name As String, Optional fallback As String = Nothing) As String
        Dim value As JsonNode = Nothing

        If node Is Nothing OrElse Not node.TryGetPropertyValue(name, value) OrElse value Is Nothing Then
            Return fallback
        End If

        If TypeOf value Is JsonValue Then
            Dim text As String = Nothing

            If DirectCast(value, JsonValue).TryGetValue(text) Then
                Return text
            End If
        End If

        Return value.ToJsonString(JsonOptions)
    End Function

    ''' <summary>读取整数参数，缺失或无法解析时返回 <paramref name="fallback"/>。</summary>
    Public Function Int(node As JsonObject, name As String, Optional fallback As Integer = 0) As Integer
        Dim text As String = Str(node, name)
        Dim value As Integer

        If Integer.TryParse(text, value) Then
            Return value
        End If

        Return fallback
    End Function

    ''' <summary>读取布尔参数，缺失时返回 <paramref name="fallback"/>。</summary>
    Public Function Bool(node As JsonObject, name As String, Optional fallback As Boolean = False) As Boolean
        Dim text As String = Str(node, name)
        Dim value As Boolean

        If Boolean.TryParse(text, value) Then
            Return value
        End If

        Return fallback
    End Function

End Module
