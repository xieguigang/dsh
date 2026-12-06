Option Infer On
Imports System.Text
Imports System.Text.Json.Nodes
Imports Ollama.JSON.FunctionCall

''' <summary>
''' 计划模式专用的两个工作台工具：
''' 
''' <list>
'''   <item><c>submit_plan(plan, todos)</c> — 把工作计划与待办清单交给用户确认，
'''     阻塞到用户批准 / 拒绝为止；批准后模型才继续执行。</item>
'''   <item><c>update_todos(todos)</c> — 执行过程中更新待办状态，页面上的待办面板随之刷新。</item>
''' </list>
''' 
''' 这两个工具只在 <see cref="WorkMode.Plan"/> 模式下注册，因此在标准 / 问答模式里
''' 模型根本看不到它们。
''' </summary>
Public Class PlanTools

    ReadOnly _broker As PlanBroker
    ReadOnly _state As PlanState
    ReadOnly _path As String
    ReadOnly _push As Action(Of String, Object)
    ReadOnly _sessionId As String

    Public Sub New(broker As PlanBroker,
                   state As PlanState,
                   planFile As String,
                   push As Action(Of String, Object),
                   sessionId As String)

        If broker Is Nothing Then
            Throw New ArgumentNullException(NameOf(broker))
        End If
        If state Is Nothing Then
            Throw New ArgumentNullException(NameOf(state))
        End If

        _broker = broker
        _state = state
        _path = planFile
        _push = push
        _sessionId = sessionId
    End Sub

    ' ========================================================================
    ' schemas
    ' ========================================================================

    ''' <summary>两个计划工具的函数描述（与注册给模型的是同一份对象）。</summary>
    Public Shared Function Models() As FunctionModel()
        Dim planText As New ParameterProperties(
            "plan",
            "The plan in Markdown: a short goal line, the ordered steps, and what each step reads or produces. " &
            "It is shown to the user in a confirmation dialog, so keep it under 4000 characters.",
            TypeCode.String)

        Dim todos As New ParameterProperties(
            "todos",
            "A JSON array of todo objects, each shaped {""id"":""t1"",""title"":""..."",""status"":""pending""}. " &
            "status is one of pending / in_progress / completed. Every step of the plan must appear here, in execution order.",
            TypeCode.String)

        Dim submit As New FunctionModel(
            "submit_plan",
            "Submit the working plan and its todo list for user approval. The call blocks until the user answers: " &
            "a rejected plan comes back with the feedback to revise, an approved plan means you may start executing. " &
            "Only available in plan mode; never call it before you finished asking clarifying questions.",
            planText, todos)

        submit.parameters.required = New String() {"plan", "todos"}

        Dim update As New FunctionModel(
            "update_todos",
            "Replace the todo list with the current status of every item. Call it after finishing each item " &
            "(and once when starting an item) so the user can follow the progress live.",
            todos)

        update.parameters.required = New String() {"todos"}

        Return New FunctionModel() {submit, update}
    End Function

    ' ========================================================================
    ' backends
    ' ========================================================================

    ''' <summary><c>submit_plan</c> 的后端。</summary>
    Public Function SubmitPlan([call] As FunctionCall) As String
        Dim plan As String = Arg([call], "plan")
        Dim todosJson As String = Arg([call], "todos")

        If String.IsNullOrWhiteSpace(plan) Then
            Return "error: 'plan' is required"
        End If

        Dim todos As List(Of TodoItem)

        Try
            todos = PlanState.ParseTodos(todosJson)
        Catch ex As FormatException
            Return $"error: {ex.Message}"
        End Try

        If todos.Count = 0 Then
            Return "error: the plan needs at least one todo item; write the steps into 'todos'"
        End If

        Dim decision As PlanBroker.PlanDecision = _broker.Request(_sessionId, plan, ToArray(todos))

        _state.Plan = plan
        _state.Todos = todos

        If decision.Approved Then
            _state.Status = PlanState.PlanStatusApproved
            _state.UpdatedAt = DateTimeOffset.Now.ToString("o")
            _state.Save(_path)
            Call PushPlan(BridgeProtocol.EventPlanUpdated)

            Dim sb As New StringBuilder()
            Call sb.AppendLine("<plan status=""approved"">")
            Call sb.AppendLine("The user approved the plan. Execute the todo list in order.")
            Call sb.AppendLine("Call update_todos with status ""in_progress"" when you start an item and ""completed"" when it is done.")
            Call sb.AppendLine("</plan>")

            Return sb.ToString()
        End If

        _state.Status = PlanState.PlanStatusRejected
        _state.UpdatedAt = DateTimeOffset.Now.ToString("o")
        _state.Save(_path)
        Call PushPlan(BridgeProtocol.EventPlanUpdated)

        Dim feedback As String = If(String.IsNullOrWhiteSpace(decision.Feedback), "(no reason given)", decision.Feedback)
        Dim text As New StringBuilder()

        Call text.AppendLine("<plan status=""rejected"">")
        Call text.AppendLine($"The user did not approve the plan. Feedback: {feedback}")
        Call text.AppendLine("Revise the plan and call submit_plan again; do not start executing yet.")
        Call text.AppendLine("</plan>")

        Return text.ToString()
    End Function

    ''' <summary><c>update_todos</c> 的后端。</summary>
    Public Function UpdateTodos([call] As FunctionCall) As String
        Dim todosJson As String = Arg([call], "todos")

        Dim todos As List(Of TodoItem)

        Try
            todos = PlanState.ParseTodos(todosJson)
        Catch ex As FormatException
            Return $"error: {ex.Message}"
        End Try

        _state.Todos = todos
        _state.UpdatedAt = DateTimeOffset.Now.ToString("o")
        _state.Save(_path)
        Call PushPlan(BridgeProtocol.EventTodo)

        Dim done As Integer = _state.CompletedCount()

        Return BridgeProtocol.J(
            "success", True,
            "total", todos.Count,
            "completed", done).ToJsonString(BridgeProtocol.JsonOptions)
    End Function

    ' ========================================================================
    ' helpers
    ' ========================================================================

    Private Sub PushPlan(eventName As String)
        If _push Is Nothing Then
            Return
        End If

        Try
            Call _push(eventName, _state.ToJson())
        Catch
        End Try
    End Sub

    Friend Shared Function ToArray(todos As List(Of TodoItem)) As JsonArray
        Dim array As New JsonArray()

        If todos Is Nothing Then
            Return array
        End If

        For Each item In todos
            Call array.Add(BridgeProtocol.J(
                "id", item.Id,
                "title", item.Title,
                "status", PlanState.NormalizeStatus(item.Status),
                "note", item.Note))
        Next

        Return array
    End Function

    ''' <summary>
    ''' 读取一个可选参数：缺省时返回 Nothing，而不是走 <c>FunctionCall.Item</c>
    ''' （那个入口会为每个缺失的下标写一条 missing_index 诊断日志）。
    ''' </summary>
    Private Shared Function Arg([call] As FunctionCall, name As String) As String
        If [call] Is Nothing OrElse [call].arguments Is Nothing Then
            Return Nothing
        End If

        Dim value As String = Nothing

        If [call].arguments.TryGetValue(name, value) Then
            Return value
        End If

        Return Nothing
    End Function

End Class
