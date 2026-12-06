Imports System.IO
Imports System.Text
Imports System.Text.Json.Nodes

''' <summary>
''' 会话产物记录的读写：<c>&lt;ws&gt;\.harness\sessions\&lt;id&gt;\artifacts.json</c>
''' 是一个 JSON 数组，一个回合一条。
''' 
''' 单独拆出来是因为写入方（<see cref="AgentSession"/>）与读取方
''' （<see cref="WorkspaceCommands"/>）不在同一个文件里，而"追加 + 只留最近 50 回合"
''' 这套规则必须只有一份实现，也便于自检直接验证。
''' </summary>
Friend Module TurnArtifacts

    ''' <summary>最多保留的回合数。</summary>
    Public Const MaxTurns As Integer = 50

    ''' <summary>读取产物记录；文件不存在或损坏时返回空数组，从不抛异常。</summary>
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
            Call WorkbenchLog.Write("artifacts", $"cannot read '{path}': {ex.Message}")
        End Try

        Return New JsonArray()
    End Function

    ''' <summary>
    ''' 追加一条回合记录并原子写回。记录里缺少 <c>turn</c> 时由这里补上。
    ''' </summary>
    ''' <returns>这一条记录的回合号。</returns>
    Public Function Append(path As String, record As JsonObject) As Integer
        Dim turns As JsonArray = Load(path)
        Dim turn As Integer = turns.Count + 1

        If record.ContainsKey("turn") Then
            Call record.Remove("turn")
        End If

        Call record.Add("turn", JsonValue.Create(turn))
        Call turns.Add(record)

        While turns.Count > MaxTurns
            Call turns.RemoveAt(0)
        End While

        Call Save(path, turns)

        Return turn
    End Function

    ''' <summary>原子写入（先写 .tmp 再替换），与 <see cref="SessionStore"/> 的写法一致。</summary>
    Public Sub Save(path As String, turns As JsonArray)
        Dim folder As String = IO.Path.GetDirectoryName(path)

        If Not String.IsNullOrEmpty(folder) AndAlso Not Directory.Exists(folder) Then
            Call Directory.CreateDirectory(folder)
        End If

        Dim temp As String = path & ".tmp"

        Call File.WriteAllText(temp, turns.ToJsonString(BridgeProtocol.JsonOptions), New UTF8Encoding(False))
        Call File.Move(temp, path, overwrite:=True)
    End Sub

End Module
