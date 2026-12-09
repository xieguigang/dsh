Imports System.IO
Imports System.Text
Imports System.Text.Json.Nodes

''' <summary>
''' 一个工作区的 LLM 运行参数，保存在 <c>&lt;workspace&gt;\.harness\agent.json</c>：
''' <code>{ "temperature": 0.2, "maxRounds": 40, "maxContextTokens": 128000 }</code>
''' 
''' 与 <c>llm.ini</c> 分开存放：模型端点（provider / model / key）可能与其他应用共享，
''' 而温度、工具轮次上限、上下文预算只属于当前工作区的运行时。修改后需要重建会话
''' （<see cref="WorkbenchContext.ApplyAgentSettings"/> + Rebuild）才会生效。
''' </summary>
Public Class AgentRuntimeSettings

    Private Const FileName As String = "agent.json"

    Public Const DefaultTemperature As Double = 0.2R
    Public Const DefaultMaxRounds As Integer = 40
    Public Const DefaultMaxContextTokens As Integer = 128000

    Public Const MinTemperature As Double = 0R
    Public Const MaxTemperature As Double = 2R
    Public Const MinRounds As Integer = 1
    Public Const MaxRoundsLimit As Integer = 500
    Public Const MinContextTokens As Integer = 4096
    Public Const MaxContextTokensLimit As Integer = 2000000

    ReadOnly _path As String
    ReadOnly _sync As New Object()

    Public Sub New(workspace As String)
        If String.IsNullOrWhiteSpace(workspace) Then
            Throw New ArgumentNullException(NameOf(workspace))
        End If

        _path = IO.Path.Combine(workspace, ".harness", FileName)

        Call Load()
    End Sub

    ''' <summary>设置文件的绝对路径。</summary>
    Public ReadOnly Property Path As String
        Get
            Return _path
        End Get
    End Property

    ''' <summary>采样温度（0–2）。</summary>
    Public Property Temperature As Double = DefaultTemperature

    ''' <summary>一次生成最多允许的工具调用轮数。</summary>
    Public Property MaxRounds As Integer = DefaultMaxRounds

    ''' <summary>上下文窗口的 token 预算。</summary>
    Public Property MaxContextTokens As Integer = DefaultMaxContextTokens

    ''' <summary>一次性更新三个参数并夹到允许区间。</summary>
    Public Sub Update(temperature As Double, maxRounds As Integer, maxContextTokens As Integer)
        SyncLock _sync
            Me.Temperature = ClampTemperature(temperature)
            Me.MaxRounds = ClampRounds(maxRounds)
            Me.MaxContextTokens = ClampContext(maxContextTokens)
        End SyncLock
    End Sub

    ''' <summary>写回 <c>.harness\agent.json</c>（先写临时文件再替换）。</summary>
    Public Sub Save()
        SyncLock _sync
            Dim root As New JsonObject()

            root("temperature") = JsonValue.Create(Math.Round(Temperature, 2))
            root("maxRounds") = JsonValue.Create(MaxRounds)
            root("maxContextTokens") = JsonValue.Create(MaxContextTokens)

            Try
                Dim folder As String = IO.Path.GetDirectoryName(_path)

                If Not String.IsNullOrEmpty(folder) AndAlso Not Directory.Exists(folder) Then
                    Call Directory.CreateDirectory(folder)
                End If

                Dim temp As String = _path & ".tmp"

                Call File.WriteAllText(temp, root.ToJsonString(BridgeProtocol.JsonOptions), New UTF8Encoding(False))
                Call File.Move(temp, _path, overwrite:=True)
            Catch ex As Exception
                Call WorkbenchLog.Write("agent", $"agent.json 保存失败: {ex.Message}")
            End Try
        End SyncLock
    End Sub

    ''' <summary>供页面使用的当前值与默认值。</summary>
    Public Function ToJson() As JsonObject
        SyncLock _sync
            Return BridgeProtocol.J(
                "temperature", Math.Round(Temperature, 2),
                "maxRounds", MaxRounds,
                "maxContextTokens", MaxContextTokens,
                "file", _path,
                "defaults", BridgeProtocol.J(
                    "temperature", DefaultTemperature,
                    "maxRounds", DefaultMaxRounds,
                    "maxContextTokens", DefaultMaxContextTokens),
                "limits", BridgeProtocol.J(
                    "temperature", BridgeProtocol.J("min", MinTemperature, "max", MaxTemperature),
                    "maxRounds", BridgeProtocol.J("min", MinRounds, "max", MaxRoundsLimit),
                    "maxContextTokens", BridgeProtocol.J("min", MinContextTokens, "max", MaxContextTokensLimit)))
        End SyncLock
    End Function

    Public Shared Function ClampTemperature(value As Double) As Double
        If Double.IsNaN(value) Then
            Return DefaultTemperature
        End If

        Return Math.Max(MinTemperature, Math.Min(MaxTemperature, Math.Round(value, 2)))
    End Function

    Public Shared Function ClampRounds(value As Integer) As Integer
        Return Math.Max(MinRounds, Math.Min(MaxRoundsLimit, value))
    End Function

    Public Shared Function ClampContext(value As Integer) As Integer
        Return Math.Max(MinContextTokens, Math.Min(MaxContextTokensLimit, value))
    End Function

    Private Sub Load()
        SyncLock _sync
            If Not File.Exists(_path) Then
                Return
            End If

            Try
                Dim root As JsonObject = TryCast(JsonNode.Parse(File.ReadAllText(_path, Encoding.UTF8)), JsonObject)

                If root Is Nothing Then
                    Return
                End If

                Dim temperature As Double
                Dim rounds As Integer
                Dim context As Integer

                If TryReadDouble(root, "temperature", temperature) Then
                    Me.Temperature = ClampTemperature(temperature)
                End If

                If TryReadInt(root, "maxRounds", rounds) Then
                    Me.MaxRounds = ClampRounds(rounds)
                End If

                If TryReadInt(root, "maxContextTokens", context) Then
                    Me.MaxContextTokens = ClampContext(context)
                End If
            Catch ex As Exception
                ' 文件损坏时按默认值启动，不阻塞工作区打开
                Call WorkbenchLog.Write("agent", $"agent.json 读取失败: {ex.Message}")
            End Try
        End SyncLock
    End Sub

    Private Shared Function TryReadDouble(node As JsonObject, name As String, ByRef value As Double) As Boolean
        Dim item As JsonNode = Nothing

        If node Is Nothing OrElse Not node.TryGetPropertyValue(name, item) OrElse item Is Nothing Then
            Return False
        End If

        Dim scalar As JsonValue = TryCast(item, JsonValue)

        If scalar Is Nothing Then
            Return False
        End If

        ' JSON 里可能是浮点、整数或字符串，三种都接受
        Dim number As Double = 0

        If scalar.TryGetValue(number) Then
            value = number
            Return True
        End If

        Dim whole As Integer = 0

        If scalar.TryGetValue(whole) Then
            value = whole
            Return True
        End If

        Dim text As String = Nothing

        If scalar.TryGetValue(text) AndAlso
           Double.TryParse(text, Globalization.NumberStyles.Float,
                           Globalization.CultureInfo.InvariantCulture, number) Then

            value = number
            Return True
        End If

        Return False
    End Function

    Private Shared Function TryReadInt(node As JsonObject, name As String, ByRef value As Integer) As Boolean
        Dim number As Double

        If Not TryReadDouble(node, name, number) Then
            Return False
        End If

        value = CInt(Math.Round(number))

        Return True
    End Function

End Class
