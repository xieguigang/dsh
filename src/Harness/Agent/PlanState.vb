Option Infer On
Imports System.IO
Imports System.Text
Imports System.Text.Json
Imports System.Text.Json.Nodes
Imports System.Text.Json.Serialization

''' <summary>计划里的一项待办。</summary>
Public Class TodoItem

    <JsonPropertyName("id")>
    Public Property Id As String

    <JsonPropertyName("title")>
    Public Property Title As String

    ''' <summary><c>pending</c> / <c>in_progress</c> / <c>completed</c>。</summary>
    <JsonPropertyName("status")>
    Public Property Status As String = "pending"

    <JsonPropertyName("note")>
    Public Property Note As String

End Class

''' <summary>
''' 计划模式的运行态：一份计划正文 + 一份待办清单，落盘到
''' <c>&lt;session&gt;\plan.json</c>，这样切换会话 / 重启工作台后待办面板还能恢复。
''' </summary>
Public Class PlanState

    Public Const TodoStatusPending As String = "pending"
    Public Const TodoStatusActive As String = "in_progress"
    Public Const TodoStatusDone As String = "completed"

    Public Const PlanStatusDraft As String = "draft"
    Public Const PlanStatusApproved As String = "approved"
    Public Const PlanStatusRejected As String = "rejected"

    <JsonPropertyName("plan")>
    Public Property Plan As String

    <JsonPropertyName("todos")>
    Public Property Todos As New List(Of TodoItem)()

    <JsonPropertyName("status")>
    Public Property Status As String = PlanStatusDraft

    <JsonPropertyName("updatedAt")>
    Public Property UpdatedAt As String

    ''' <summary>已经完成的待办数量。</summary>
    Public Function CompletedCount() As Integer
        Return Todos.Where(Function(item) IsCompleted(item.Status)).Count()
    End Function

    ''' <summary>待办是否全部完成（没有待办时返回 False）。</summary>
    Public Function AllCompleted() As Boolean
        Return Todos.Count > 0 AndAlso CompletedCount() = Todos.Count
    End Function

    Public Shared Function IsCompleted(status As String) As Boolean
        Return String.Equals(status, TodoStatusDone, StringComparison.OrdinalIgnoreCase)
    End Function

    ''' <summary>转成页面使用的 JSON 形状。</summary>
    Public Function ToJson() As JsonObject
        Dim array As New JsonArray()

        For Each item In Todos
            Call array.Add(BridgeProtocol.J(
                "id", item.Id,
                "title", item.Title,
                "status", NormalizeStatus(item.Status),
                "note", item.Note))
        Next

        Return BridgeProtocol.J(
            "plan", Plan,
            "todos", array,
            "status", Status,
            "updatedAt", UpdatedAt,
            "completed", CompletedCount(),
            "total", Todos.Count)
    End Function

    ' ========================================================================
    ' io
    ' ========================================================================

    ''' <summary>读取计划文件；不存在或损坏时返回 Nothing。</summary>
    Public Shared Function Load(path As String) As PlanState
        If String.IsNullOrWhiteSpace(path) OrElse Not File.Exists(path) Then
            Return Nothing
        End If

        Try
            Dim text As String = File.ReadAllText(path, Encoding.UTF8)
            Dim state As PlanState = JsonSerializer.Deserialize(Of PlanState)(text, BridgeProtocol.JsonOptions)

            If state Is Nothing Then
                Return Nothing
            End If

            If state.Todos Is Nothing Then
                state.Todos = New List(Of TodoItem)()
            End If

            For Each item In state.Todos
                item.Status = NormalizeStatus(item.Status)
            Next

            Return state
        Catch ex As Exception
            Call WorkbenchLog.Write("plan", $"plan.json 读取失败: {ex.Message}")

            Return Nothing
        End Try
    End Function

    ''' <summary>原子写盘（先写 .tmp 再替换）。</summary>
    Public Sub Save(path As String)
        If String.IsNullOrWhiteSpace(path) Then
            Return
        End If

        Try
            Dim folder As String = IO.Path.GetDirectoryName(path)

            If Not String.IsNullOrEmpty(folder) AndAlso Not Directory.Exists(folder) Then
                Call Directory.CreateDirectory(folder)
            End If

            UpdatedAt = DateTimeOffset.Now.ToString("o")

            Dim temp As String = path & ".tmp"

            Call File.WriteAllText(temp, JsonSerializer.Serialize(Me, BridgeProtocol.JsonOptions), New UTF8Encoding(False))
            Call File.Move(temp, path, overwrite:=True)
        Catch ex As Exception
            Call WorkbenchLog.Write("plan", $"plan.json 保存失败: {ex.Message}")
        End Try
    End Sub

    ''' <summary>
    ''' 解析模型给出的 todo 数组。接受对象数组 <c>{id,title,status,note}</c>
    ''' 与纯字符串数组两种写法；无法解析时抛 <see cref="FormatException"/>，
    ''' 由工具后端转成一段模型可读的错误。
    ''' </summary>
    Public Shared Function ParseTodos(json As String) As List(Of TodoItem)
        If String.IsNullOrWhiteSpace(json) Then
            Return New List(Of TodoItem)()
        End If

        Dim node As JsonNode

        Try
            node = JsonNode.Parse(json)
        Catch ex As Exception
            Throw New FormatException($"the 'todos' argument is not valid json: {ex.Message}")
        End Try

        Dim array As JsonArray = TryCast(node, JsonArray)

        If array Is Nothing Then
            Throw New FormatException("the 'todos' argument must be a json array")
        End If

        Dim result As New List(Of TodoItem)()

        For index As Integer = 0 To array.Count - 1
            Dim entry As JsonNode = array(index)

            If entry Is Nothing Then
                Continue For
            End If

            Dim scalar As JsonValue = TryCast(entry, JsonValue)

            If scalar IsNot Nothing Then
                Dim text As String = Nothing

                If scalar.TryGetValue(text) Then
                    Call result.Add(New TodoItem With {
                        .Id = $"t{index + 1}",
                        .Title = text,
                        .Status = TodoStatusPending
                    })

                    Continue For
                End If
            End If

            Dim item As JsonObject = TryCast(entry, JsonObject)

            If item Is Nothing Then
                Continue For
            End If

            Dim title As String = Field(item, "title")

            If String.IsNullOrWhiteSpace(title) Then
                title = Field(item, "task")
            End If

            If String.IsNullOrWhiteSpace(title) Then
                title = Field(item, "content")
            End If

            If String.IsNullOrWhiteSpace(title) Then
                Continue For
            End If

            Dim id As String = Field(item, "id")

            Call result.Add(New TodoItem With {
                .Id = If(String.IsNullOrWhiteSpace(id), $"t{index + 1}", id),
                .Title = title,
                .Status = NormalizeStatus(Field(item, "status")),
                .Note = Field(item, "note")
            })
        Next

        Return result
    End Function

    Public Shared Function NormalizeStatus(status As String) As String
        Select Case If(status, "").Trim().ToLowerInvariant()
            Case "completed", "complete", "done", "finished", "已完成"
                Return TodoStatusDone
            Case "in_progress", "active", "running", "doing", "进行中"
                Return TodoStatusActive
            Case Else
                Return TodoStatusPending
        End Select
    End Function

    Private Shared Function Field(node As JsonObject, name As String) As String
        Dim value As JsonNode = Nothing

        If Not node.TryGetPropertyValue(name, value) OrElse value Is Nothing Then
            Return Nothing
        End If

        Dim text As String = Nothing
        Dim scalar As JsonValue = TryCast(value, JsonValue)

        If scalar IsNot Nothing AndAlso scalar.TryGetValue(text) Then
            Return text
        End If

        Return Nothing
    End Function

End Class
