Option Infer On
Imports System.IO
Imports System.Text
Imports System.Text.Json
Imports System.Text.Json.Nodes
Imports System.Text.Json.Serialization
Imports Harness
Imports Ollama

''' <summary>
''' 应用级状态：数据目录、当前工作区、当前会话、全局技能目录与 llm.ini。
''' 
''' 这里是「工作台」与「一个会话」之间的分界：
''' 
''' - <see cref="WorkbenchContext"/> 负责跨会话存在的东西 —— 最近工作区列表、
'''   沙盒档位、全局技能目录、LLM 配置、权限桥；
''' - <see cref="AgentSession"/> 负责一次对话里的东西 —— LLM 客户端、沙盒实例、上下文记忆。
''' 
''' 切换工作区会重建 <see cref="SessionStore"/> / <see cref="ToolCallLogReader"/> 并关闭旧会话，
''' 因为这两者的路径都以工作区为根。
''' </summary>
Public Class WorkbenchContext
    Implements IDisposable

    ''' <summary>跨进程保存的界面状态（<c>%LOCALAPPDATA%\HarnessDev\state.json</c>）。</summary>
    Private Class WorkbenchState

        <JsonPropertyName("workspace")>
        Public Property Workspace As String

        <JsonPropertyName("security")>
        Public Property Security As String

        <JsonPropertyName("recent")>
        Public Property Recent As List(Of String)

    End Class

    ReadOnly _dataRoot As String
    ReadOnly _stateFile As String
    ReadOnly _bridge As WebBridge
    ReadOnly _broker As PermissionBroker
    ReadOnly _questions As QuestionBroker
    ReadOnly _planBroker As PlanBroker
    ReadOnly _catalog As SkillCatalog
    ReadOnly _config As New LlmConfigStore()
    ReadOnly _recent As New List(Of String)()
    ReadOnly _summarizer As New LlmSummarizer(Function() _config.Load())

    Dim _logs As ToolCallLogReader
    Dim _store As SessionStore
    Dim _current As AgentSession
    Dim _workspace As String
    Dim _security As SecurityPolicy = SecurityPolicy.AskPermission
    Dim _settings As ToolSettings
    Dim _agent As AgentRuntimeSettings
    Dim _disposed As Boolean

    Public Sub New(bridge As WebBridge)
        If bridge Is Nothing Then
            Throw New ArgumentNullException(NameOf(bridge))
        End If

        _bridge = bridge
        _dataRoot = App.ProductProgramData
        _stateFile = IO.Path.Combine(_dataRoot, "state.json")

        If Not Directory.Exists(_dataRoot) Then
            Call Directory.CreateDirectory(_dataRoot)
        End If

        _broker = New PermissionBroker(
            Sub(name As String, payload As Object) _bridge.Push(name, payload),
            Function() _bridge.IsReady)

        _questions = New QuestionBroker(
            Sub(name As String, payload As Object) _bridge.Push(name, payload),
            Function() _bridge.IsReady)

        _planBroker = New PlanBroker(
            Sub(name As String, payload As Object) _bridge.Push(name, payload),
            Function() _bridge.IsReady)

        _catalog = New SkillCatalog(SkillCatalog.DefaultRoot())
        Call _catalog.Initialize()

        Call LoadState()
    End Sub

    ' ========================================================================
    ' properties
    ' ========================================================================

    ''' <summary>工作台数据目录（<c>%LOCALAPPDATA%\HarnessDev</c>）。</summary>
    Public ReadOnly Property DataRoot As String
        Get
            Return _dataRoot
        End Get
    End Property

    ''' <summary>全局技能根目录。</summary>
    Public ReadOnly Property SkillsRoot As String
        Get
            Return _catalog.Root
        End Get
    End Property

    Public ReadOnly Property Catalog As SkillCatalog
        Get
            Return _catalog
        End Get
    End Property

    Public ReadOnly Property Config As LlmConfigStore
        Get
            Return _config
        End Get
    End Property

    Public ReadOnly Property Broker As PermissionBroker
        Get
            Return _broker
        End Get
    End Property

    ''' <summary>模型提问与页面之间的桥。</summary>
    Public ReadOnly Property Questions As QuestionBroker
        Get
            Return _questions
        End Get
    End Property

    ''' <summary>计划确认与页面之间的桥。</summary>
    Public ReadOnly Property PlanBroker As PlanBroker
        Get
            Return _planBroker
        End Get
    End Property

    ''' <summary>当前工作区的工具启用设置；未打开工作区时为 Nothing。</summary>
    Public ReadOnly Property Settings As ToolSettings
        Get
            Return _settings
        End Get
    End Property

    ''' <summary>当前工作区的 LLM 运行参数（温度 / 轮次 / 上下文预算）；未打开时为 Nothing。</summary>
    Public ReadOnly Property Agent As AgentRuntimeSettings
        Get
            Return _agent
        End Get
    End Property

    ''' <summary>跨会话复用的标题摘要服务（独立于主对话的 LLM 客户端）。</summary>
    Public ReadOnly Property Summarizer As LlmSummarizer
        Get
            Return _summarizer
        End Get
    End Property

    ''' <summary>当前工作区路径；未打开时为 Nothing。</summary>
    Public ReadOnly Property Workspace As String
        Get
            Return _workspace
        End Get
    End Property

    ''' <summary>当前沙盒档位（新会话默认使用）。</summary>
    Public ReadOnly Property Security As SecurityPolicy
        Get
            Return _security
        End Get
    End Property

    ''' <summary>会话存储门面；未打开工作区时为 Nothing。</summary>
    Public ReadOnly Property Store As SessionStore
        Get
            Return _store
        End Get
    End Property

    ''' <summary>工具调用日志读取器；未打开工作区时为 Nothing。</summary>
    Public ReadOnly Property Logs As ToolCallLogReader
        Get
            Return _logs
        End Get
    End Property

    ''' <summary>当前会话运行时；未打开工作区时为 Nothing。</summary>
    Public ReadOnly Property Current As AgentSession
        Get
            Return _current
        End Get
    End Property

    ''' <summary>最近使用的工作区（最新的在前）。</summary>
    Public ReadOnly Property RecentWorkspaces As List(Of String)
        Get
            SyncLock _recent
                Return _recent.ToList()
            End SyncLock
        End Get
    End Property

    ' ========================================================================
    ' workspace
    ' ========================================================================

    ''' <summary>
    ''' 启动时恢复上次的工作区；没有历史或路径已失效时保持未打开状态。
    ''' </summary>
    Public Sub RestoreLastWorkspace()
        Dim last As String = Nothing

        SyncLock _recent
            last = _recent.FirstOrDefault()
        End SyncLock

        If Not String.IsNullOrEmpty(last) AndAlso Directory.Exists(last) Then
            Call OpenWorkspace(last)
        End If
    End Sub

    ''' <summary>打开（或切换）工作区。</summary>
    ''' <returns>Nothing 表示成功，否则是失败原因。</returns>
    Public Function OpenWorkspace(path As String) As String
        If String.IsNullOrWhiteSpace(path) Then
            Return "the workspace path is empty"
        End If

        Dim full As String

        Try
            full = IO.Path.GetFullPath(path.Trim())
        Catch ex As Exception
            Return $"invalid workspace path '{path}': {ex.Message}"
        End Try

        If Not Directory.Exists(full) Then
            Return $"the folder '{full}' does not exist"
        End If

        If _current IsNot Nothing AndAlso String.Equals(_current.Workspace, full, StringComparison.OrdinalIgnoreCase) Then
            Return Nothing
        End If

        Call CloseCurrent()

        _workspace = full

        Try
            Call EnsureHarnessFolders(full)
        Catch ex As Exception
            _workspace = Nothing
            Return $"cannot prepare the .harness folder inside '{full}': {ex.Message}"
        End Try

        ' 把 .harness 排除在 git 之外：只在工作区本来就有 .gitignore 时追加，重复打开不会重复写入
        Try
            If GitRepository.EnsureHarnessIgnored(full) Then
                Call WorkbenchLog.Write("git", $"added .harness/ to {IO.Path.Combine(full, ".gitignore")}")
            End If
        Catch ex As Exception
            Call WorkbenchLog.Write("git", $"cannot update .gitignore in '{full}': {ex.Message}")
        End Try

        ' 自定义 JavaScript 工具（.harness\tools\*.js）：工作区切换后重新扫描
        Call ScriptToolRegistry.Refresh(full)

        _store = New SessionStore(full)
        _logs = New ToolCallLogReader(full)
        _settings = New ToolSettings(full)
        _agent = New AgentRuntimeSettings(full)
        _broker.Workspace = full

        Call TouchRecent(full)
        Call SaveState()

        ' 恢复最近编辑过的会话；全新的工作区则直接建一个
        Dim sessions As List(Of SessionMeta) = _store.List()
        Dim meta As SessionMeta = sessions.FirstOrDefault()

        If meta Is Nothing Then
            meta = _store.Create(security:=_security)
        End If

        _current = CreateRuntime(meta)

        Return Nothing
    End Function

    ''' <summary>关闭当前工作区（不删除任何文件）。</summary>
    Public Sub CloseWorkspace()
        Call CloseCurrent()

        _workspace = Nothing
        _store = Nothing
        _logs = Nothing
        _settings = Nothing
        _agent = Nothing

        Call ScriptToolRegistry.Clear()

        Call SaveState()
    End Sub

    ''' <summary>确保工作区内的 <c>.harness</c> 子目录存在。</summary>
    Public Shared Sub EnsureHarnessFolders(workspace As String)
        Dim harness As String = IO.Path.Combine(workspace, Sandbox.ArtifactFolder)
        Dim folders As String() = {
            harness,
            IO.Path.Combine(harness, SessionStore.FolderName),
            IO.Path.Combine(harness, ToolCallLogReader.ToolCallsFolder),
            IO.Path.Combine(harness, ToolCallLogReader.LlmSessionsFolder)
        }

        For Each folder In folders
            If Not Directory.Exists(folder) Then
                Call Directory.CreateDirectory(folder)
            End If
        Next
    End Sub

    ' ========================================================================
    ' sessions
    ' ========================================================================

    ''' <summary>新建会话并切换过去。</summary>
    Public Function CreateSession(Optional title As String = Nothing) As SessionMeta
        If _store Is Nothing Then
            Return Nothing
        End If

        Call CloseCurrent()

        Dim meta As SessionMeta = _store.Create(title, _security)

        _current = CreateRuntime(meta)

        Return meta
    End Function

    ''' <summary>切换到已有的会话。</summary>
    Public Function SwitchSession(id As String) As SessionMeta
        If _store Is Nothing OrElse String.IsNullOrEmpty(id) Then
            Return Nothing
        End If

        Dim meta As SessionMeta = _store.Read(id)

        If meta Is Nothing Then
            Return Nothing
        End If

        Call CloseCurrent()

        _current = CreateRuntime(meta)

        Return meta
    End Function

    ''' <summary>重命名会话。</summary>
    Public Function RenameSession(id As String, title As String) As SessionMeta
        If _store Is Nothing Then
            Return Nothing
        End If

        Dim meta As SessionMeta = _store.Rename(id, title)

        If meta IsNot Nothing AndAlso _current IsNot Nothing AndAlso _current.SessionId = id Then
            _current.Meta.Title = meta.Title
            _current.Meta.TitleSource = "user"

            ' 同步写回当前运行时持有的 meta 实例：否则并发的回合收尾可能用旧标题覆盖这次改名
            _store.SaveMeta(_current.Meta)
        End If

        Return meta
    End Function

    ''' <summary>删除会话（移到 <c>sessions\.trash</c>）；删除的是当前会话时自动新建一个。</summary>
    Public Function DeleteSession(id As String) As Boolean
        If _store Is Nothing OrElse String.IsNullOrEmpty(id) Then
            Return False
        End If

        Dim wasCurrent As Boolean = _current IsNot Nothing AndAlso _current.SessionId = id

        If wasCurrent Then
            Call CloseCurrent()
        End If

        Dim removed As Boolean = _store.Delete(id)

        If wasCurrent AndAlso _store IsNot Nothing Then
            Dim meta As SessionMeta = _store.Create(security:=_security)

            _current = CreateRuntime(meta)
        End If

        Return removed
    End Function

    ''' <summary>列出当前工作区的会话摘要。</summary>
    Public Function SessionList() As JsonArray
        Dim result As New JsonArray()

        If _store Is Nothing Then
            Return result
        End If

        For Each meta In _store.List()
            Call result.Add(BridgeProtocol.J(
                "id", meta.Id,
                "title", meta.Title,
                "createdAt", meta.CreatedAt,
                "updatedAt", meta.UpdatedAt,
                "messageCount", meta.MessageCount,
                "security", meta.Security,
                "mode", If(String.IsNullOrEmpty(meta.Mode), WorkModes.ToText(WorkMode.Standard), meta.Mode),
                "current", _current IsNot Nothing AndAlso _current.SessionId = meta.Id))
        Next

        Return result
    End Function

    ' ========================================================================
    ' policy
    ' ========================================================================

    ''' <summary>切换沙盒档位并持久化；当前会话会立即（或排队）跟随。</summary>
    Public Function SetSecurity(policy As SecurityPolicy) As Boolean
        _security = policy

        Try
            If _current IsNot Nothing Then
                Return _current.SwitchPolicy(policy)
            End If
        Finally
            Call SaveState()
        End Try

        Return True
    End Function

    ' ========================================================================
    ' snapshot
    ' ========================================================================

    ''' <summary>
    ''' <c>app.init</c> 的返回体：页面一次拿到渲染首屏所需的全部状态。
    ''' </summary>
    Public Function Snapshot() As JsonObject
        Dim appInfo As JsonObject = BridgeProtocol.J(
            "product", "Harness LLM Agent Workbench",
            "version", If(Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(), "1.0.0"),
            "dataRoot", _dataRoot,
            "skillsRoot", _catalog.Root,
            "appsRoot", AppResourceServer.ResolveAppsRoot(),
            "stateFile", _stateFile,
            "platform", $"{Environment.OSVersion} / CLR {Environment.Version}")

        Dim recent As New JsonArray()

        For Each item In RecentWorkspaces
            Call recent.Add(JsonValue.Create(item))
        Next

        Dim harnessRoot As String = Nothing

        If _workspace IsNot Nothing Then
            harnessRoot = IO.Path.Combine(_workspace, Sandbox.ArtifactFolder)
        End If

        Dim harness As JsonObject = BridgeProtocol.J(
            "root", harnessRoot,
            "sessions", If(_store Is Nothing, 0, _store.List().Count),
            "toolRuns", If(_logs Is Nothing, 0, _logs.Sessions().Count),
            "llmRuns", If(_logs Is Nothing, 0, _logs.LlmSessions().Count))

        Dim workspaceInfo As JsonObject = BridgeProtocol.J(
            "path", _workspace,
            "exists", _workspace IsNot Nothing AndAlso Directory.Exists(_workspace),
            "security", _security.ToString(),
            "skillToolsEnabled", If(_settings Is Nothing, True, _settings.SkillToolsEnabled),
            "recent", recent,
            "harness", harness)

        Dim skills As New JsonArray()

        For Each item In _catalog.List()
            Call skills.Add(JsonSerializer.SerializeToNode(item, BridgeProtocol.JsonOptions))
        Next

        ' 工具目录的轻量摘要：首屏与工具浏览器都靠它渲染，
        ' 完整参数表在 tool.detail 里按需拉取
        Dim tools As New JsonArray()

        For Each item In ToolCatalog.All()
            Dim enabled As Boolean

            If _settings Is Nothing Then
                enabled = Not ToolCatalog.DefaultDisabled().Contains(item.Name, StringComparer.OrdinalIgnoreCase)
            Else
                enabled = _settings.IsEnabled(item.Name)
            End If

            ' 工作区关闭技能工具时，技能类工具统一显示为未启用
            If item.Source = ToolCatalog.SourceSkill AndAlso
               (_settings Is Nothing OrElse Not _settings.SkillToolsEnabled) Then

                enabled = False
            End If

            Call tools.Add(BridgeProtocol.J(
                "name", item.Name,
                "source", item.Source,
                "category", item.Category,
                "summary", Shorten(item.Summary, 240),
                "enabled", enabled,
                "readonlySafe", item.ReadonlySafe,
                "destructive", item.Destructive,
                "paramCount", item.Parameters.Count))
        Next

        Dim pending As New JsonArray()

        For Each item In _broker.Pending()
            Call pending.Add(BridgeProtocol.J(
                "id", item.id,
                "operation", item.operation,
                "target", item.target,
                "requestedPermission", item.requestedPermission,
                "justification", item.justification,
                "insideWorkspace", item.insideWorkspace,
                "expiresAt", item.expiresAt,
                "timeoutMs", item.timeoutMs))
        Next

        Dim sessionNode As JsonNode = Nothing

        If _current IsNot Nothing Then
            sessionNode = _current.Stats()
        End If

        Return BridgeProtocol.J(
            "app", appInfo,
            "workspace", workspaceInfo,
            "session", sessionNode,
            "sessions", SessionList(),
            "skills", skills,
            "tools", tools,
            "llm", _config.Snapshot(),
            "agent", If(_agent Is Nothing, Nothing, _agent.ToJson()),
            "pendingPermissions", pending)
    End Function

    ' ========================================================================
    ' lifecycle
    ' ========================================================================

    Private Shared Function Shorten(text As String, limit As Integer) As String
        If String.IsNullOrEmpty(text) OrElse text.Length <= limit Then
            Return text
        End If

        Return text.Substring(0, limit) & "…"
    End Function

    Private Function CreateRuntime(meta As SessionMeta) As AgentSession
        If meta Is Nothing OrElse _store Is Nothing Then
            Return Nothing
        End If

        Dim config As LLMConfig = _config.Load()

        Dim session As New AgentSession(
            _store,
            meta,
            _security,
            config,
            _config.ActiveFile,
            _catalog,
            Sub(name As String, payload As Object) _bridge.Push(name, payload),
            _broker,
            _settings,
            _questions,
            _planBroker,
            _summarizer)

        Call ApplyAgentSettings(session)

        Return session
    End Function

    ''' <summary>
    ''' 把工作区的运行参数写进会话对象。修改参数后必须先调用它再 Rebuild，
    ''' 否则重建出的运行时仍然是旧的上限。
    ''' </summary>
    Public Sub ApplyAgentSettings(session As AgentSession)
        If session Is Nothing OrElse _agent Is Nothing Then
            Return
        End If

        session.Temperature = _agent.Temperature
        session.MaxRounds = _agent.MaxRounds
        session.MaxContextTokens = _agent.MaxContextTokens
    End Sub

    Private Sub CloseCurrent()
        If _current IsNot Nothing Then
            Try
                Call _current.Close()
            Catch ex As Exception
                Call Console.Error.WriteLine($"[workbench] 关闭会话失败: {ex.Message}")
            End Try

            _current = Nothing
        End If
    End Sub

    Private Sub TouchRecent(path As String)
        SyncLock _recent
            Call _recent.RemoveAll(Function(item) String.Equals(item, path, StringComparison.OrdinalIgnoreCase))
            Call _recent.Insert(0, path)

            While _recent.Count > 8
                Call _recent.RemoveAt(_recent.Count - 1)
            End While
        End SyncLock
    End Sub

    Private Sub LoadState()
        If Not File.Exists(_stateFile) Then
            Return
        End If

        Try
            Dim json As String = File.ReadAllText(_stateFile, Encoding.UTF8)
            Dim state As WorkbenchState = JsonSerializer.Deserialize(Of WorkbenchState)(json, BridgeProtocol.JsonOptions)

            If state Is Nothing Then
                Return
            End If

            Dim parsed As SecurityPolicy

            If Not String.IsNullOrEmpty(state.Security) AndAlso
               [Enum].TryParse(state.Security, parsed) Then

                _security = parsed
            End If

            If state.Recent IsNot Nothing Then
                SyncLock _recent
                    For Each item In state.Recent
                        If Not String.IsNullOrWhiteSpace(item) AndAlso Not _recent.Contains(item) Then
                            Call _recent.Add(item)
                        End If
                    Next
                End SyncLock
            End If

            If Not String.IsNullOrWhiteSpace(state.Workspace) Then
                Call TouchRecent(state.Workspace)
            End If
        Catch ex As Exception
            Call Console.Error.WriteLine($"[workbench] state.json 读取失败: {ex.Message}")
        End Try
    End Sub

    Private Sub SaveState()
        Try
            Dim state As New WorkbenchState With {
                .Workspace = _workspace,
                .Security = _security.ToString(),
                .Recent = RecentWorkspaces
            }

            Dim temp As String = _stateFile & ".tmp"

            Call File.WriteAllText(temp, BridgeProtocol.Serialize(state), New UTF8Encoding(False))
            Call File.Move(temp, _stateFile, overwrite:=True)
        Catch ex As Exception
            Call Console.Error.WriteLine($"[workbench] state.json 保存失败: {ex.Message}")
        End Try
    End Sub

    Protected Overridable Sub Dispose(disposing As Boolean)
        If _disposed Then
            Return
        End If

        If disposing Then
            Call _broker.DenyAll("the workbench is shutting down")
            Call CloseCurrent()
            Call SaveState()

            Try
                Call _summarizer.Dispose()
            Catch
            End Try
        End If

        _disposed = True
    End Sub

    Public Sub Dispose() Implements IDisposable.Dispose
        Call Dispose(True)
        GC.SuppressFinalize(Me)
    End Sub

End Class
