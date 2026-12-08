Imports System.IO
Imports System.Text
Imports System.Text.Json.Nodes
Imports Harness
Imports Harness.Logging
Imports Ollama

''' <summary>
''' 读取工作区 <c>.harness</c> 下的结构化日志，供「工具调用历史」视图使用。
''' 
''' 目录布局（由 <see cref="Sandbox"/> 与 <see cref="LLMClient"/> 写入）：
''' <code>
''' &lt;ws&gt;\.harness\toolcalls\&lt;runId&gt;\
'''     tool-calls.json   每次工具调用一条记录（json 数组）
'''     tools.json        注册给模型的工具 schema 快照
'''     permissions.json  每次权限询问与结果
'''     session.json      该次运行的汇总
'''     payloads\*.txt    超长结果溢出文件
''' &lt;ws&gt;\.harness\llm-sessions\&lt;runId&gt;\
'''     session.json / turns.json / tool-calls.json / usage.json / messages.json
''' </code>
''' 
''' 记录本身已经是 camelCase JSON（上游 DTO 带 <c>JsonPropertyName</c>），
''' 所以这里不再映射 DTO，而是直接在 <see cref="JsonNode"/> 上做筛选与裁剪——少一层模型就少一处不同步。
''' 
''' 性能：每个 json 文件按 <c>lastWrite + length</c> 缓存解析结果，日志在被持续追加时
''' 只有真正变化的那份会重新解析；列表一律分页读取。
''' </summary>
Public Class ToolCallLogReader

    ''' <summary>工具调用日志根目录名（<see cref="Sandbox.ArtifactFolder"/> 下）。</summary>
    Public Const ToolCallsFolder As String = "toolcalls"

    ''' <summary>LLM 会话日志根目录名（<c>Sandbox.LinkSessionLog</c> 的默认落点）。</summary>
    Public Const LlmSessionsFolder As String = "llm-sessions"

    Private NotInheritable Class CachedJson

        Public Property LastWrite As DateTime
        Public Property Length As Long
        ''' <summary>
        ''' 缓存的是**原始文本**而不是解析后的节点：JsonNode 一旦被挂进某个父对象就不能再挂第二次，
        ''' 而同一个日志会被多次读取（列表、详情、原始视图），所以每次重新解析成独立的树。
        ''' </summary>
        Public Property Text As String

    End Class

    ReadOnly _workspace As String
    ReadOnly _harnessRoot As String
    ReadOnly _cache As New Dictionary(Of String, CachedJson)(StringComparer.OrdinalIgnoreCase)
    ReadOnly _sync As New Object()

    Public Sub New(workspace As String)
        If String.IsNullOrWhiteSpace(workspace) Then
            Throw New ArgumentNullException(NameOf(workspace))
        End If

        _workspace = IO.Path.GetFullPath(workspace)
        _harnessRoot = IO.Path.Combine(_workspace, Sandbox.ArtifactFolder)
    End Sub

    ''' <summary>工作区根目录。</summary>
    Public ReadOnly Property Workspace As String
        Get
            Return _workspace
        End Get
    End Property

    ''' <summary><c>&lt;ws&gt;\.harness</c>。</summary>
    Public ReadOnly Property HarnessRoot As String
        Get
            Return _harnessRoot
        End Get
    End Property

    ''' <summary><c>&lt;ws&gt;\.harness\toolcalls</c>。</summary>
    Public ReadOnly Property ToolCallsRoot As String
        Get
            Return IO.Path.Combine(_harnessRoot, ToolCallsFolder)
        End Get
    End Property

    ''' <summary><c>&lt;ws&gt;\.harness\llm-sessions</c>。</summary>
    Public ReadOnly Property LlmSessionsRoot As String
        Get
            Return IO.Path.Combine(_harnessRoot, LlmSessionsFolder)
        End Get
    End Property

    ' ========================================================================
    ' session listing
    ' ========================================================================

    ''' <summary>
    ''' 列出工具调用日志的会话（一次 Sandbox 生命周期 = 一个会话），最新的在前。
    ''' </summary>
    Public Function Sessions() As JsonArray
        Dim result As New JsonArray()

        For Each folder In EnumerateSessionFolders(ToolCallsRoot)
            Dim calls As JsonArray = ReadArray(IO.Path.Combine(folder, "tool-calls.json"))
            Dim permissions As JsonArray = ReadArray(IO.Path.Combine(folder, "permissions.json"))

            Call result.Add(BridgeProtocol.J(
                "kind", ToolCallsFolder,
                "sessionId", IO.Path.GetFileName(folder),
                "folder", folder,
                "lastWrite", Directory.GetLastWriteTime(folder).ToString("o"),
                "totalCalls", If(calls Is Nothing, 0, calls.Count),
                "permissionEvents", If(permissions Is Nothing, 0, permissions.Count),
                "summary", ReadNode(IO.Path.Combine(folder, "session.json"))))
        Next

        Return result
    End Function

    ''' <summary>列出 LLM 会话日志的会话，最新的在前。</summary>
    Public Function LlmSessions() As JsonArray
        Dim result As New JsonArray()

        For Each folder In EnumerateSessionFolders(LlmSessionsRoot)
            Dim turns As JsonArray = ReadArray(IO.Path.Combine(folder, "turns.json"))

            Call result.Add(BridgeProtocol.J(
                "kind", LlmSessionsFolder,
                "sessionId", IO.Path.GetFileName(folder),
                "folder", folder,
                "lastWrite", Directory.GetLastWriteTime(folder).ToString("o"),
                "turns", If(turns Is Nothing, 0, turns.Count),
                "summary", ReadNode(IO.Path.Combine(folder, "session.json"))))
        Next

        Return result
    End Function

    ''' <summary>打开一个会话：汇总、文件清单与权限事件。</summary>
    Public Function Open(sessionId As String, Optional kind As String = ToolCallsFolder) As JsonObject
        Dim folder As String = SessionFolder(sessionId, kind)

        If folder Is Nothing OrElse Not Directory.Exists(folder) Then
            Return Nothing
        End If

        Dim files As New JsonArray()

        Try
            For Each path As String In Directory.GetFiles(folder)
                Call files.Add(BridgeProtocol.J(
                    "name", IO.Path.GetFileName(path),
                    "size", New FileInfo(path).Length))
            Next
        Catch
        End Try

        Dim payloads As New JsonArray()
        Dim payloadFolder As String = IO.Path.Combine(folder, "payloads")

        If Directory.Exists(payloadFolder) Then
            For Each path In Directory.GetFiles(payloadFolder, "*.txt").OrderBy(Function(p) p).Take(200)
                Call payloads.Add(BridgeProtocol.J(
                    "name", "payloads/" & IO.Path.GetFileName(path),
                    "size", New FileInfo(path).Length))
            Next
        End If

        Return BridgeProtocol.J(
            "kind", kind,
            "sessionId", sessionId,
            "folder", folder,
            "summary", ReadNode(IO.Path.Combine(folder, "session.json")),
            "files", files,
            "payloads", payloads,
            "permissions", ReadArray(IO.Path.Combine(folder, "permissions.json")),
            "tools", ReadArray(IO.Path.Combine(folder, "tools.json")))
    End Function

    ' ========================================================================
    ' records
    ' ========================================================================

    ''' <summary>
    ''' 分页读取工具调用记录。<paramref name="keyword"/> 会同时匹配工具名、
    ''' 参数值与结果预览；结果主体与堆栈在列表里被剥掉，只在详情里返回。
    ''' </summary>
    Public Function Records(sessionId As String,
                            Optional offset As Integer = 0,
                            Optional limit As Integer = 200,
                            Optional tool As String = Nothing,
                            Optional status As String = Nothing,
                            Optional keyword As String = Nothing) As JsonObject

        Dim folder As String = SessionFolder(sessionId, ToolCallsFolder)

        If folder Is Nothing Then
            Return Nothing
        End If

        Dim array As JsonArray = ReadArray(IO.Path.Combine(folder, "tool-calls.json"))

        If array Is Nothing Then
            Return BridgeProtocol.J(
                "total", 0,
                "offset", 0,
                "limit", limit,
                "records", New JsonArray())
        End If

        Dim matched As New List(Of JsonObject)()
        Dim needle As String = If(keyword, "").Trim()
        Dim tools As New Dictionary(Of String, Integer)(StringComparer.OrdinalIgnoreCase)

        For Each node As JsonNode In array
            Dim record As JsonObject = TryCast(node, JsonObject)

            If record Is Nothing Then
                Continue For
            End If

            Dim toolName As String = FieldText(record, "tool")

            If Not String.IsNullOrEmpty(toolName) Then
                Dim count As Integer = 0

                tools.TryGetValue(toolName, count)
                tools(toolName) = count + 1
            End If

            If Not String.IsNullOrEmpty(tool) AndAlso Not String.Equals(toolName, tool, StringComparison.OrdinalIgnoreCase) Then
                Continue For
            End If

            If Not String.IsNullOrEmpty(status) AndAlso Not String.Equals(FieldText(record, "status"), status, StringComparison.OrdinalIgnoreCase) Then
                Continue For
            End If

            If needle.Length > 0 AndAlso Not Matches(record, needle) Then
                Continue For
            End If

            Call matched.Add(record)
        Next

        Dim start As Integer = Math.Max(0, offset)
        Dim page As New JsonArray()

        For i As Integer = start To Math.Min(matched.Count, start + Math.Max(1, limit)) - 1
            Call page.Add(Slim(matched(i)))
        Next

        Dim toolList As New JsonArray()

        For Each pair In tools.OrderBy(Function(p) p.Key)
            Call toolList.Add(BridgeProtocol.J(
                "name", pair.Key,
                "count", pair.Value))
        Next

        Return BridgeProtocol.J(
            "total", matched.Count,
            "offset", start,
            "limit", limit,
            "tools", toolList,
            "records", page)
    End Function

    ''' <summary>一次调用的完整记录（含完整结果、参数明细、异常堆栈）。</summary>
    Public Function Record(sessionId As String, seq As Integer) As JsonObject
        Dim folder As String = SessionFolder(sessionId, ToolCallsFolder)

        If folder Is Nothing Then
            Return Nothing
        End If

        Dim array As JsonArray = ReadArray(IO.Path.Combine(folder, "tool-calls.json"))

        If array Is Nothing Then
            Return Nothing
        End If

        For Each node As JsonNode In array
            Dim item As JsonObject = TryCast(node, JsonObject)

            If item Is Nothing Then
                Continue For
            End If

            Dim value As JsonNode = Nothing

            If item.TryGetPropertyValue("seq", value) AndAlso value IsNot Nothing AndAlso value.ToString() = seq.ToString() Then
                Return DirectCast(item.DeepClone(), JsonObject)
            End If
        Next

        Return Nothing
    End Function

    ''' <summary>读取一个结果溢出文件的片段。</summary>
    Public Function Payload(sessionId As String, relativePath As String, Optional offset As Integer = 0, Optional limit As Integer = 40000) As JsonObject
        If String.IsNullOrWhiteSpace(relativePath) OrElse relativePath.IndexOf("..", StringComparison.Ordinal) >= 0 Then
            Return Nothing
        End If

        Dim folder As String = SessionFolder(sessionId, ToolCallsFolder)

        If folder Is Nothing Then
            Return Nothing
        End If

        Dim full As String = IO.Path.GetFullPath(IO.Path.Combine(folder, relativePath.Replace("/"c, IO.Path.DirectorySeparatorChar)))

        If Not full.StartsWith(folder, StringComparison.OrdinalIgnoreCase) Then
            Return Nothing
        End If

        If Not File.Exists(full) Then
            Return Nothing
        End If

        Dim text As String = ReadAllTextShared(full)
        Dim start As Integer = Math.Max(0, Math.Min(offset, text.Length))
        Dim length As Integer = Math.Min(Math.Max(1, limit), text.Length - start)

        Return BridgeProtocol.J(
            "name", relativePath,
            "offset", start,
            "totalLength", text.Length,
            "text", text.Substring(start, length))
    End Function

    ''' <summary>读取会话里某个 json 文件的原始内容（便于人工核对）。</summary>
    Public Function Raw(sessionId As String, fileName As String, Optional maxChars As Integer = 400000,
                        Optional kind As String = ToolCallsFolder) As JsonObject

        If String.IsNullOrWhiteSpace(fileName) OrElse fileName.IndexOf("..", StringComparison.Ordinal) >= 0 Then
            Return Nothing
        End If

        Dim folder As String = SessionFolder(sessionId, kind)

        If folder Is Nothing Then
            Return Nothing
        End If

        Dim full As String = IO.Path.Combine(folder, IO.Path.GetFileName(fileName))

        If Not File.Exists(full) Then
            Return Nothing
        End If

        Dim text As String = ReadAllTextShared(full)
        Dim cut As Boolean = text.Length > maxChars

        If cut Then
            text = text.Substring(0, maxChars)
        End If

        Return BridgeProtocol.J(
            "name", IO.Path.GetFileName(fileName),
            "size", New FileInfo(full).Length,
            "truncated", cut,
            "text", text)
    End Function

    ''' <summary>丢弃解析缓存，下一次读取会重新加载磁盘内容。</summary>
    Public Sub ClearCache()
        SyncLock _sync
            Call _cache.Clear()
        End SyncLock
    End Sub

    ' ========================================================================
    ' internals
    ' ========================================================================

    ''' <summary>会话目录（已做 id 合法性校验），不存在时返回 Nothing。</summary>
    Public Function SessionFolder(sessionId As String, Optional kind As String = ToolCallsFolder) As String
        If String.IsNullOrWhiteSpace(sessionId) OrElse sessionId.IndexOf("..", StringComparison.Ordinal) >= 0 OrElse sessionId.IndexOfAny(New Char() {"\"c, "/"c}) >= 0 Then
            Return Nothing
        End If

        Dim root As String = If(String.Equals(kind, LlmSessionsFolder, StringComparison.OrdinalIgnoreCase), LlmSessionsRoot, ToolCallsRoot)

        Return IO.Path.Combine(root, sessionId)
    End Function

    Private Shared Function EnumerateSessionFolders(root As String) As List(Of String)
        Dim list As New List(Of String)()

        If Not Directory.Exists(root) Then
            Return list
        End If

        For Each folder In Directory.GetDirectories(root)
            If IO.Path.GetFileName(folder).StartsWith("."c) Then
                Continue For
            End If

            list.Add(folder)
        Next

        Return list.OrderByDescending(Function(f) Directory.GetLastWriteTime(f)).ToList()
    End Function

    ''' <summary>读取并缓存一个 json 文件；文件不存在或解析失败时返回 Nothing。</summary>
    Private Function ReadNode(path As String) As JsonNode
        If Not File.Exists(path) Then
            Return Nothing
        End If

        Dim info As New FileInfo(path)
        Dim text As String = Nothing

        SyncLock _sync
            Dim cached As CachedJson = Nothing

            If _cache.TryGetValue(path, cached) AndAlso
               cached.LastWrite = info.LastWriteTime AndAlso
               cached.Length = info.Length Then

                text = cached.Text
            End If
        End SyncLock

        If text Is Nothing Then
            Try
                text = ReadAllTextShared(path)
            Catch ex As Exception
                Return Nothing
            End Try

            SyncLock _sync
                _cache(path) = New CachedJson With {
                    .LastWrite = info.LastWriteTime,
                    .Length = info.Length,
                    .Text = text
                }
            End SyncLock
        End If

        If String.IsNullOrWhiteSpace(text) Then
            Return Nothing
        End If

        Try
            ' 每次返回一棵独立的树：调用方会把节点挂进自己的响应对象
            Return JsonNode.Parse(text)
        Catch ex As Exception
            ' 日志正在被追加时可能读到半截 JSON：本次返回空，下一次调用重新解析
            Return Nothing
        End Try
    End Function

    Private Function ReadArray(path As String) As JsonArray
        Return TryCast(ReadNode(path), JsonArray)
    End Function

    ''' <summary>
    ''' 读一个日志文件，允许与正在追加的写入器同时存在。
    ''' 
    ''' <see cref="ToolCallLogger"/> 用自己的 FileStream 追加记录并保持打开，
    ''' 默认的 <see cref="File.ReadAllText(String, Encoding)"/> 会以 FileShare.Read 打开，
    ''' 与写入端的共享模式不兼容——会话进行中读取历史就会失败。这里显式声明 FileShare.ReadWrite，
    ''' 页面因此可以在模型还在生成时查看已经完成的工具调用。
    ''' </summary>
    Private Shared Function ReadAllTextShared(path As String) As String
        Using stream As New FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
            Using reader As New StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks:=True)
                Return reader.ReadToEnd()
            End Using
        End Using
    End Function

    Private Shared Function FieldText(record As JsonObject, name As String) As String
        Dim value As JsonNode = Nothing

        If record Is Nothing OrElse Not record.TryGetPropertyValue(name, value) OrElse value Is Nothing Then
            Return Nothing
        End If

        Return value.ToString()
    End Function

    Private Shared Function Matches(record As JsonObject, needle As String) As Boolean
        For Each field As String In {"tool", "originalName", "status", "resultPreview", "errorMessage", "description"}
            Dim text As String = FieldText(record, field)

            If Not String.IsNullOrEmpty(text) AndAlso text.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0 Then
                Return True
            End If
        Next

        Dim arguments As JsonNode = Nothing

        If record.TryGetPropertyValue("arguments", arguments) AndAlso arguments IsNot Nothing Then
            If arguments.ToJsonString().IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0 Then
                Return True
            End If
        End If

        Return False
    End Function

    ''' <summary>
    ''' 列表用的精简记录：去掉完整结果与异常堆栈，只留预览与元信息，
    ''' 保证一页 200 条不会把几百 MB 的日志推给页面。
    ''' </summary>
    Private Shared Function Slim(record As JsonObject) As JsonObject
        Dim copy As JsonObject = DirectCast(record.DeepClone(), JsonObject)
        Dim full As JsonNode = Nothing

        If copy.TryGetPropertyValue("result", full) AndAlso full IsNot Nothing Then
            Dim text As String = full.ToString()
            Dim preview As String = If(text.Length <= 600, text, text.Substring(0, 600) & " …")

            copy.Remove("result")
            copy("resultPreview") = JsonValue.Create(preview)
        End If

        copy.Remove("errorStackTrace")
        copy.Remove("parameters")
        copy.Remove("context")

        Return copy
    End Function

End Class
