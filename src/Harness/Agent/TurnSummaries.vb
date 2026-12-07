Option Infer On

Imports System.IO
Imports System.Text
Imports System.Text.Json
Imports System.Text.Json.Nodes

''' <summary>
''' 会话的逐回合标题索引：<c>&lt;ws&gt;\.harness\sessions\&lt;id&gt;\turns.json</c>。
''' 
''' 每条记录对应一次「用户提问 → LLM 回答」：
''' <code>
''' { "turn": 1, "at": "...", "runId": "...", "question": "问题前 120 字",
'''   "title": "≤30 字标题", "source": "llm|fallback" }
''' </code>
''' 
''' 写入方是 <see cref="AgentSession"/> 的后台摘要任务，读取方是左侧栏目录；
''' 「按回合号去重、按回合号排序、只保留最近 <see cref="MaxTurns"/> 条」
''' 这套规则集中在这里，避免两处实现漂移。
''' </summary>
Friend Module TurnSummaries

    ''' <summary>最多保留的回合数。</summary>
    Public Const MaxTurns As Integer = 200

    ReadOnly _sync As New Object()

    ''' <summary>读取回合索引；文件不存在或损坏时返回空数组，从不抛异常。</summary>
    Public Function Load(path As String) As JsonArray
        If String.IsNullOrWhiteSpace(path) OrElse Not File.Exists(path) Then
            Return New JsonArray()
        End If

        Try
            Dim parsed As JsonArray = TryCast(JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)), JsonArray)

            If parsed IsNot Nothing Then
                Return parsed
            End If
        Catch ex As Exception
            Call WorkbenchLog.Write("summary", $"cannot read '{path}': {ex.Message}")
        End Try

        Return New JsonArray()
    End Function

    ''' <summary>
    ''' 按回合号写入 / 覆盖一条记录，并按回合号排序后原子落盘。
    ''' </summary>
    ''' <param name="path">turns.json 的绝对路径。</param>
    ''' <param name="record">记录；缺少合法 <c>turn</c> 时自动取当前最大值 + 1。</param>
    ''' <returns>实际写入的回合号。</returns>
    Public Function Upsert(path As String, record As JsonObject) As Integer
        If String.IsNullOrWhiteSpace(path) OrElse record Is Nothing Then
            Return 0
        End If

        SyncLock _sync
            Dim turns As JsonArray = Load(path)
            Dim turn As Integer = TurnOf(record)

            If turn <= 0 Then
                turn = NextTurn(turns)
            End If

            record("turn") = JsonValue.Create(turn)

            For i As Integer = turns.Count - 1 To 0 Step -1
                If TurnOf(turns(i)) = turn Then
                    Call turns.RemoveAt(i)
                End If
            Next

            Call turns.Add(record)
            Call Normalize(turns)
            Call Save(path, turns)

            Return turn
        End SyncLock
    End Function

    ''' <summary>原子写入（先写 .tmp 再替换），与 <see cref="SessionStore"/> 的写法一致。</summary>
    Public Sub Save(path As String, turns As JsonArray)
        SyncLock _sync
            Try
                Dim folder As String = IO.Path.GetDirectoryName(path)

                If Not String.IsNullOrEmpty(folder) AndAlso Not Directory.Exists(folder) Then
                    Call Directory.CreateDirectory(folder)
                End If

                Dim temp As String = path & ".tmp"

                Call File.WriteAllText(temp, turns.ToJsonString(BridgeProtocol.JsonOptions), New UTF8Encoding(False))
                Call File.Move(temp, path, overwrite:=True)
            Catch ex As Exception
                Call WorkbenchLog.Write("summary", $"cannot write '{path}': {ex.Message}")
            End Try
        End SyncLock
    End Sub

    ''' <summary>按回合号升序排列，并只保留最近 <see cref="MaxTurns"/> 条。</summary>
    Private Sub Normalize(turns As JsonArray)
        Dim ordered As List(Of JsonNode) = turns.OrderBy(Function(node) TurnOf(node)).ToList()

        For i As Integer = turns.Count - 1 To 0 Step -1
            Call turns.RemoveAt(i)
        Next

        For Each node As JsonNode In ordered
            Call turns.Add(node)
        Next

        While turns.Count > MaxTurns
            Call turns.RemoveAt(0)
        End While
    End Sub

    Private Function NextTurn(turns As JsonArray) As Integer
        Dim max As Integer = 0

        For Each node As JsonNode In turns
            Dim value As Integer = TurnOf(node)

            If value > max Then
                max = value
            End If
        Next

        Return max + 1
    End Function

    Friend Function TurnOf(node As JsonNode) As Integer
        If node Is Nothing Then
            Return 0
        End If

        Dim obj As JsonObject = TryCast(node, JsonObject)

        If obj Is Nothing Then
            Return 0
        End If

        Dim value As JsonNode = Nothing

        If Not obj.TryGetPropertyValue("turn", value) OrElse value Is Nothing Then
            Return 0
        End If

        Dim scalar As JsonValue = TryCast(value, JsonValue)

        If scalar Is Nothing Then
            Return 0
        End If

        ' 磁盘上的 turn 是数字；BridgeProtocol.J 传进来的也应当是数字，
        ' 但历史文件里也允许写成字符串，两种都接受。
        Select Case scalar.GetValueKind()
            Case JsonValueKind.Number
                Try
                    Return scalar.GetValue(Of Integer)()
                Catch
                    Return 0
                End Try

            Case JsonValueKind.String
                Dim text As String = scalar.GetValue(Of String)()
                Dim parsed As Integer

                If Integer.TryParse(text, parsed) Then
                    Return parsed
                End If
        End Select

        Return 0
    End Function

End Module
