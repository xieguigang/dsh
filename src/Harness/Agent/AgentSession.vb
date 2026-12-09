Option Infer On
Imports System.IO
Imports System.Text
Imports System.Text.Json.Nodes
Imports System.Threading
Imports Harness
Imports Harness.Logging
Imports Ollama
Imports Ollama.JSON.FunctionCall
Imports ScriptHost

''' <summary>
''' 一个会话的运行时：把「LLM 客户端 + 沙盒 + 技能 + 上下文记忆 + 两份日志」装配在一起。
''' 
''' 生命周期：
''' 
''' 1. <see cref="EnsureBuilt"/>（惰性）— 创建 <see cref="LLMClient"/>、<see cref="Sandbox"/>、
'''    注册四个技能工具、加载 <c>messages.json</c> 里已有的对话。惰性构建的好处是
'''    llm.ini 配错或工作区不可写时，界面仍能打开并把错误显示出来，而不是启动即崩。
''' 2. <see cref="SendAsync"/> — 在 <c>Task.Run</c> 里跑 <see cref="LLMClient.Chat"/>，
'''    流式片段通过 <see cref="BridgeProtocol.EventLlmDelta"/> 推给页面。
''' 3. <see cref="Rebuild"/> — 切换沙盒档位 / 模型 / 工作区时重建运行时；
'''    重建前先把消息落盘，重建后再从盘上加载，保证上下文不丢。
''' 4. <see cref="Close"/> — 收尾：保存消息、写 meta、关闭日志。
''' 
''' 日志对齐：<see cref="ToolCallLogger"/> 的 session id 在 <c>New Sandbox</c> 时
''' 自动生成且不可指定，因此这里把它取出来当作「本次运行」的 id，再用同一个 id 打开
''' LLM 会话日志，并在两份日志的 <c>session.json</c> 里互相记录对方目录。
''' </summary>
Public Class AgentSession

    ReadOnly _store As SessionStore
    ReadOnly _meta As SessionMeta
    ReadOnly _catalog As SkillCatalog
    ReadOnly _config As LLMConfig
    ReadOnly _configFile As String
    ReadOnly _push As Action(Of String, Object)
    ReadOnly _broker As PermissionBroker
    ReadOnly _settings As ToolSettings
    ReadOnly _questions As QuestionBroker
    ReadOnly _planBroker As PlanBroker
    ReadOnly _summary As LlmSummarizer
    ReadOnly _usage As New UsageTracker()

    Dim _security As SecurityPolicy
    Dim _mode As WorkMode
    Dim _client As LLMClient
    Dim _sandbox As Sandbox
    Dim _memory As MemoryPersistsStorage
    Dim _tools As SkillToolHost
    Dim _planTools As PlanTools
    Dim _plan As PlanState
    Dim _cts As CancellationTokenSource
    Dim _busy As Boolean
    Dim _pendingPolicy As SecurityPolicy?
    Dim _pendingMode As WorkMode?
    ''' <summary>忙碌期间只要求“重建运行时”（例如切换工作区工具开关），本轮结束后补做。</summary>
    Dim _rebuildPending As Boolean
    Dim _buildError As String
    Dim _lastError As String
    Dim _usageTimer As System.Threading.Timer
    Dim _titleQueued As Boolean

    Public Sub New(store As SessionStore,
                   meta As SessionMeta,
                   security As SecurityPolicy,
                   config As LLMConfig,
                   configFile As String,
                   catalog As SkillCatalog,
                   push As Action(Of String, Object),
                   broker As PermissionBroker,
                   Optional settings As ToolSettings = Nothing,
                   Optional questions As QuestionBroker = Nothing,
                   Optional planBroker As PlanBroker = Nothing,
                   Optional summarizer As LlmSummarizer = Nothing)

        If store Is Nothing Then Throw New ArgumentNullException(NameOf(store))
        If meta Is Nothing Then Throw New ArgumentNullException(NameOf(meta))
        If catalog Is Nothing Then Throw New ArgumentNullException(NameOf(catalog))
        If push Is Nothing Then Throw New ArgumentNullException(NameOf(push))
        If broker Is Nothing Then Throw New ArgumentNullException(NameOf(broker))

        _store = store
        _meta = meta
        _catalog = catalog
        _push = push
        _broker = broker
        _config = If(config, New LLMConfig())
        _configFile = configFile
        _security = security

        ' 工作台之外（例如无头自检）构造会话时，这些协作对象缺省按最保守的方式补齐：
        ' 工具设置用默认禁用名单，提问 / 计划请求一律按「无人应答」处理。
        _settings = If(settings, New ToolSettings(store.Workspace))
        _questions = If(questions, New QuestionBroker(push, Function() False))
        _planBroker = If(planBroker, New PlanBroker(push, Function() False))
        _summary = summarizer

        _mode = WorkModes.Parse(meta.Mode)
        _meta.Mode = WorkModes.ToText(_mode)

        If String.IsNullOrEmpty(_meta.TitleSource) Then
            _meta.TitleSource = "auto"
        End If

        _plan = If(PlanState.Load(store.PlanFile(meta.Id)), New PlanState())
        _planTools = New PlanTools(_planBroker, _plan, store.PlanFile(meta.Id), push, meta.Id)
    End Sub

    ' ========================================================================
    ' surface
    ' ========================================================================

    Public ReadOnly Property SessionId As String
        Get
            Return _meta.Id
        End Get
    End Property

    Public ReadOnly Property Meta As SessionMeta
        Get
            Return _meta
        End Get
    End Property

    Public ReadOnly Property Workspace As String
        Get
            Return _store.Workspace
        End Get
    End Property

    Public ReadOnly Property Security As SecurityPolicy
        Get
            Return _security
        End Get
    End Property

    ''' <summary>当前工作模式（标准 / 计划 / 问答 / 创建技能）。</summary>
    Public ReadOnly Property Mode As WorkMode
        Get
            Return _mode
        End Get
    End Property

    ''' <summary>当前实际生效的沙盒档位：问答模式一律降为只读。</summary>
    Public ReadOnly Property EffectiveSecurity As SecurityPolicy
        Get
            Return EffectivePolicy(_mode)
        End Get
    End Property

    ''' <summary>计划模式的计划与待办清单（其它模式下也可能是上一次的内容）。</summary>
    Public ReadOnly Property Plan As PlanState
        Get
            Return _plan
        End Get
    End Property

    ''' <summary>本会话的 token 用量统计。</summary>
    Public ReadOnly Property Usage As UsageTracker
        Get
            Return _usage
        End Get
    End Property

    ''' <summary>底层 LLM 客户端；仅供程序集内自检注入消息、验证回放。</summary>
    Friend ReadOnly Property Client As LLMClient
        Get
            Return _client
        End Get
    End Property

    ''' <summary>当前模式下真正注册给模型的工具名（排序后）。</summary>
    Public Function EffectiveToolNames() As String()
        Dim enabled As HashSet(Of String) = _settings.EffectiveEnabled(_mode)
        Dim names As List(Of String) = enabled.ToList()

        Call names.Sort(StringComparer.OrdinalIgnoreCase)

        Return names.ToArray()
    End Function

    Public ReadOnly Property IsBusy As Boolean
        Get
            Return _busy
        End Get
    End Property

    ''' <summary>运行时构建失败的原因（llm.ini 无效、客户端创建失败等）。</summary>
    Public ReadOnly Property BuildError As String
        Get
            Return _buildError
        End Get
    End Property

    ''' <summary>最近一轮生成失败的原因。</summary>
    Public ReadOnly Property LastError As String
        Get
            Return _lastError
        End Get
    End Property

    ''' <summary>各轮生成使用的采样温度。</summary>
    Public Property Temperature As Double = 0.2

    ''' <summary>一次生成最多允许的工具调用轮数。</summary>
    Public Property MaxRounds As Integer = 40

    ''' <summary>上下文窗口的 token 预算。</summary>
    Public Property MaxContextTokens As Integer = 128000

    ' ========================================================================
    ' build / rebuild
    ' ========================================================================

    ''' <summary>确保运行时已经构建。构建失败时返回 False，原因见 <see cref="BuildError"/>。</summary>
    Public Function EnsureBuilt() As Boolean
        If _client IsNot Nothing Then
            Return True
        End If

        Call Build()

        Return _client IsNot Nothing
    End Function

    Private Sub Build()
        _buildError = Nothing

        Dim llm As LLMClient = Nothing
        Dim box As Sandbox = Nothing
        Dim memory As MemoryPersistsStorage = Nothing

        Try
            llm = _config.CreateLLm()

            If llm Is Nothing Then
                Throw New InvalidOperationException(
                    $"cannot create an LLM client from '{_configFile}' (provider='{_config.provider}', model='{_config.model}')")
            End If

            llm.maxRounds = MaxRounds
            llm.temperature = Temperature
            llm.max_context_tokens = MaxContextTokens

            Dim effective As SecurityPolicy = EffectivePolicy(_mode)
            Dim enabled As HashSet(Of String) = _settings.EffectiveEnabled(_mode)
            Dim promptTools As List(Of String) = enabled.ToList()

            Call promptTools.Sort(StringComparer.OrdinalIgnoreCase)

            ' 系统提示词按模式与启用工具生成：模型必须看到与请求里完全一致的能力清单
            llm.system_message = SystemPromptBuilder.Build(
                _store.Workspace, effective, _catalog.EnabledMetadata(), _mode, promptTools)

            box = New Sandbox(_store.Workspace, effective)
            box.ToolLogEnabled = True

            Dim runId As String = box.ToolLog.SessionId
            Dim harnessRoot As String = IO.Path.Combine(_store.Workspace, Sandbox.ArtifactFolder)
            Dim llmSessions As String = IO.Path.Combine(harnessRoot, ToolCallLogReader.LlmSessionsFolder)

            ' 两份日志用同一个 id，并互相记录对方目录，事后可以对照阅读
            Call llm.EnableSessionLog(llmSessions, sessionId:=runId)

            If llm.SessionLog IsNot Nothing Then
                box.ToolLog.LlmLogFolder = llm.SessionLog.Folder
                llm.SessionLog.HarnessLogFolder = box.ToolLog.Folder
            End If

            memory = New MemoryPersistsStorage(llm.Context, _store.MessagesFile(_meta.Id), _store.ArchiveFile(_meta.Id))

            If File.Exists(_store.MessagesFile(_meta.Id)) Then
                ' 恢复上次会话：Load 会重建活跃队列与全文索引，并加载被裁剪的长期记忆
                Call memory.Load()
            End If

        Dim tools As New SkillToolHost(box, _catalog, _push)

        ' 只注册当前模式 / 工作区允许的技能工具：
        ' 关闭技能工具时这里一个都不注册，create_skill 也只在“创建技能”模式出现。
        Call tools.RegisterTo(llm, enabled)

            ' 沙盒工具按工作区设置注册。create_skill 由技能宿主提供（带日志、事件与技能重扫），
            ' 这里必须剔除，否则同名 schema 会出现两次、函数注册表被覆盖。
            Dim sandboxNames As List(Of String) =
                enabled.Where(Function(name) Not String.Equals(name, "create_skill", StringComparison.OrdinalIgnoreCase)).ToList()

            Call box.RegisterTo(llm, sandboxNames)

            ' 计划工具只在计划模式出现
            If _mode = WorkMode.Plan Then
                For Each model As FunctionModel In PlanTools.Models()
                    Call tools.RegisterWorkbenchTool(llm, model, PlanBackend(model.name))
                Next
            End If

            ' 用户自定义的 JavaScript 工具：只在工作区启用、且当前模式允许时注册
            For Each scriptTool As ScriptedTool In ScriptToolRegistry.Snapshot()
                If Not enabled.Contains(scriptTool.Name) Then
                    Continue For
                End If

                Call tools.RegisterScriptTool(llm, ScriptToolRegistry.ModelFor(scriptTool), scriptTool)
            Next

            ' 未注册 / 被禁用的工具给模型一条可读的解释，而不是引擎默认的 "not registered"
            Dim modeName As String = WorkModes.ToText(_mode)

            llm.tool_invoke = Function([call] As FunctionCall) As String
                                  Return $"error: the tool '{[call].name}' is disabled in this workspace or unavailable in '{modeName}' mode. " &
                                         "Open the Tools panel of the workbench to enable it, or continue without it."
                              End Function

            AddHandler box.RequestPermission, AddressOf OnPermission
            AddHandler box.AskUser, AddressOf OnAskUser

            Call llm.HookResponseStream(
                Sub(text As String) PushDelta("output", text),
                Sub(text As String) PushDelta("think", text))

            _client = llm
            _sandbox = box
            _memory = memory
            _tools = tools

            _meta.Model = _config.model
            _meta.Provider = _config.provider
            _meta.Security = _security.ToString()

            If _meta.Runs Is Nothing Then
                _meta.Runs = New List(Of String)()
            End If

            If Not _meta.Runs.Contains(runId) Then
                Call _meta.Runs.Add(runId)
            End If

            While _meta.Runs.Count > 50
                Call _meta.Runs.RemoveAt(0)
            End While

            Call _store.SaveMeta(_meta)
        Catch ex As Exception
            _buildError = ex.Message
            _lastError = ex.Message

            If memory IsNot Nothing Then
                Try
                    Call memory.Dispose()
                Catch
                End Try
            End If

            If box IsNot Nothing Then
                Try
                    Call box.CloseToolLog()
                Catch
                End Try
            End If

            If llm IsNot Nothing Then
                Try
                    Call llm.Dispose()
                Catch
                End Try
            End If

            _client = Nothing
            _sandbox = Nothing
            _memory = Nothing
            _tools = Nothing
        End Try
    End Sub

    ''' <summary>
    ''' 重建运行时（切换沙盒档位 / 工作模式 / 工具启用集合后调用）。
    ''' 重建前落盘、重建后重新加载，因此对话上下文不会丢。
    ''' </summary>
    ''' <param name="security">新的沙盒档位；留空表示保持当前档位。</param>
    ''' <param name="mode">新的工作模式；留空表示保持当前模式。</param>
    Public Sub Rebuild(Optional security As SecurityPolicy? = Nothing, Optional mode As WorkMode? = Nothing)
        Dim target As SecurityPolicy = If(security.HasValue, security.Value, _security)
        Dim targetMode As WorkMode = If(mode.HasValue, mode.Value, _mode)

        If _busy Then
            ' 正在生成时不能拆掉运行时：记下目标，本轮结束后自动重建
            If security.HasValue Then
                _pendingPolicy = target
            End If
            If mode.HasValue Then
                _pendingMode = targetMode
            End If
            If Not security.HasValue AndAlso Not mode.HasValue Then
                _rebuildPending = True
            End If

            Return
        End If

        If _client IsNot Nothing AndAlso _memory IsNot Nothing Then
            Try
                Call _memory.Save()
            Catch ex As Exception
                Call Console.Error.WriteLine($"[session] 保存上下文失败: {ex.Message}")
            End Try
        End If

        Call CloseRuntime()

        _security = target
        _mode = targetMode
        _meta.Security = target.ToString()
        _meta.Mode = WorkModes.ToText(targetMode)
        Call _store.SaveMeta(_meta)

        Call Build()

        Call _push(BridgeProtocol.EventStatus, New With {
            .reason = "session.rebuild",
            .sessionId = _meta.Id,
            .security = target.ToString(),
            .mode = WorkModes.ToText(targetMode),
            .buildError = _buildError
        })
    End Sub

    ''' <summary>切换工作模式；生成中调用会排队到本轮结束。</summary>
    ''' <returns>True 表示已立即重建；False 表示已排队。</returns>
    Public Function SetMode(mode As WorkMode) As Boolean
        _meta.Mode = WorkModes.ToText(mode)

        If _busy Then
            _pendingMode = mode
            Call _push(BridgeProtocol.EventStatus, New With {
                .reason = "session.mode.pending",
                .sessionId = _meta.Id,
                .mode = WorkModes.ToText(mode)
            })

            Return False
        End If

        Call Rebuild(mode:=mode)

        Return True
    End Function

    ''' <summary>切换沙盒档位。生成中调用会排队到本轮结束。</summary>
    ''' <returns>True 表示已立即重建；False 表示已排队。</returns>
    Public Function SwitchPolicy(policy As SecurityPolicy) As Boolean
        If _busy Then
            _pendingPolicy = policy
            Call _push(BridgeProtocol.EventStatus, New With {
                .reason = "session.policy.pending",
                .sessionId = _meta.Id,
                .security = policy.ToString()
            })

            Return False
        End If

        Call Rebuild(policy)

        Return True
    End Function

    Private Sub CloseRuntime()
        Call StopUsageTimer()

        ' 释放所有阻塞在工具线程上的等待，避免重建时卡住一轮生成
        Try
            Call _questions.DeclineAll("the session runtime is being rebuilt")
        Catch
        End Try
        Try
            Call _planBroker.DenyAll("the session runtime is being rebuilt")
        Catch
        End Try

        If _sandbox IsNot Nothing Then
            Try
                RemoveHandler _sandbox.RequestPermission, AddressOf OnPermission
            Catch
            End Try
            Try
                RemoveHandler _sandbox.AskUser, AddressOf OnAskUser
            Catch
            End Try
            Try
                Call _sandbox.CloseToolLog()
            Catch
            End Try
            Try
                Call _sandbox.CloseMcpServers()
            Catch
            End Try
        End If

        If _client IsNot Nothing Then
            Try
                _client.Dispose()
            Catch ex As Exception
                Call Console.Error.WriteLine($"[session] 关闭 LLM 客户端失败: {ex.Message}")
            End Try
        End If

        _client = Nothing
        _sandbox = Nothing
        _memory = Nothing
        _tools = Nothing
    End Sub

    ' ========================================================================
    ' chat
    ' ========================================================================

    ''' <summary>
    ''' 发送一条用户消息并开始生成。立即返回：生成在后台线程执行，
    ''' 过程通过事件推送给页面。
    ''' </summary>
    Public Function SendAsync(text As String) As Task
        If String.IsNullOrWhiteSpace(text) Then
            Return Task.CompletedTask
        End If

        If _busy Then
            Call _push(BridgeProtocol.EventStatus, New With {
                .reason = "session.busy",
                .sessionId = _meta.Id,
                .message = "a request is already running; stop it before sending another one"
            })

            Return Task.CompletedTask
        End If

        If Not EnsureBuilt() Then
            Call PushState("error", If(_buildError, "the runtime could not be built"))

            Return Task.CompletedTask
        End If

        _busy = True
        _lastError = Nothing
        _cts = New CancellationTokenSource()

        Dim token As CancellationToken = _cts.Token

        Dim placeholder As Boolean = String.IsNullOrWhiteSpace(_meta.Title) OrElse
                                     _meta.Title.StartsWith("新会话", StringComparison.Ordinal)

        If placeholder Then
            Dim trimmed As String = text.Trim()
            _meta.Title = If(trimmed.Length > 40, trimmed.Substring(0, 40) & "…", trimmed)
            _meta.TitleSource = "auto"
        End If

        Dim client As LLMClient = _client

        Call _usage.BeginTurn(client)
        Call PushState("begin", Nothing)
        Call StartUsageTimer()

        ' 首轮提问：后台生成一个 30–50 字的会话标题（与主回答并行，不阻塞首字）
        If _summary IsNot Nothing AndAlso Not _titleQueued AndAlso
           Not String.Equals(_meta.TitleSource, "user", StringComparison.OrdinalIgnoreCase) AndAlso
           Not String.Equals(_meta.TitleSource, "llm", StringComparison.OrdinalIgnoreCase) Then

            _titleQueued = True
            Call QueueTitle(text)
        End If

        Return Task.Run(
            Async Function() As Task
                Dim failure As String = Nothing

                ' 回合开始前留一份工作区快照：结束时比对出"本轮变更"。
                ' 采集在后台线程，且 WorkspaceSnapshot 自己吞异常，不会影响对话。
                Dim before As Dictionary(Of String, WorkspaceSnapshot.FileStamp) = WorkspaceSnapshot.Capture(_store.Workspace)

                Try
                    Await client.Chat(text, token)
                Catch ex As MaxTryRunException
                    failure = $"the model used up all {client.maxRounds} tool rounds without producing a final answer"
                Catch ex As OperationCanceledException
                    failure = "stopped by the user"
                Catch ex As Exception
                    failure = ex.Message
                Finally
                    Call FinishTurn(failure, before)
                End Try
            End Function)
    End Function

    ''' <summary>请求停止当前生成。</summary>
    Public Sub Cancel()
        If _cts IsNot Nothing Then
            Try
                Call _cts.Cancel()
            Catch
            End Try
        End If

        ' 停止生成时不能留下阻塞在工具线程上的提问 / 计划确认
        Try
            Call _questions.DeclineAll("the user stopped the turn")
        Catch
        End Try
        Try
            Call _planBroker.DenyAll("the user stopped the turn")
        Catch
        End Try
    End Sub

    ''' <summary>清空上下文（消息与长期归档都不删，只清活跃窗口）。</summary>
    Public Function ClearContext() As Boolean
        If _busy Then
            Return False
        End If

        Try
            If _client IsNot Nothing Then
                Call _client.Clear()
            End If

            If _memory IsNot Nothing Then
                Call _memory.Save()
            Else
                Dim path As String = _store.MessagesFile(_meta.Id)

                If File.Exists(path) Then
                    Call File.Delete(path)
                End If
            End If

            _meta.MessageCount = 0
            _meta.UpdatedAt = DateTimeOffset.Now.ToString("o")
            Call _store.SaveMeta(_meta)

            Call _push(BridgeProtocol.EventStatus, New With {
                .reason = "session.context.cleared",
                .sessionId = _meta.Id
            })

            Return True
        Catch ex As Exception
            _lastError = ex.Message
            Return False
        End Try
    End Function

    Private Sub OnPermission(sender As Object, e As PermissionEventArg)
        Dim decision As String = _broker.Ask(e)

        e.PermissionGranted = (decision <> "deny")

        If decision = "upgrade" Then
            ' 提档只能在本轮结束、运行时可以安全重建时生效
            _pendingPolicy = SecurityPolicy.FullControls
        End If
    End Sub

    ''' <summary>
    ''' 模型通过 <c>ask_user_question</c> 提问：转成页面问答并阻塞到用户作答。
    ''' 页面未就绪 / 超时 / 用户停止生成时 <see cref="QuestionBroker"/> 会自行 Decline。
    ''' </summary>
    Private Sub OnAskUser(sender As Object, e As Harness.Tools.QuestionEventArg)
        If e Is Nothing Then
            Return
        End If

        Call _questions.Ask(e)
    End Sub

    ''' <summary>问答模式强制只读，其余模式沿用用户选择的沙盒档位。</summary>
    Private Function EffectivePolicy(mode As WorkMode) As SecurityPolicy
        If mode = WorkMode.Ask Then
            Return SecurityPolicy.[Readonly]
        End If

        Return _security
    End Function

    Private Function PlanBackend(name As String) As Func(Of FunctionCall, String)
        Select Case If(name, "").Trim().ToLowerInvariant()
            Case "submit_plan"
                Return Function([call] As FunctionCall) _planTools.SubmitPlan([call])
            Case "update_todos"
                Return Function([call] As FunctionCall) _planTools.UpdateTodos([call])
            Case Else
                Return Function([call] As FunctionCall) $"error: the workbench tool '{name}' is not implemented"
        End Select
    End Function

    ' ========================================================================
    ' live usage
    ' ========================================================================

    Private Sub StartUsageTimer()
        Call StopUsageTimer()

        _usageTimer = New System.Threading.Timer(AddressOf OnUsageTick, Nothing, 600, 600)
    End Sub

    Private Sub StopUsageTimer()
        Dim timer As System.Threading.Timer = _usageTimer

        _usageTimer = Nothing

        If timer IsNot Nothing Then
            Try
                Call timer.Dispose()
            Catch
            End Try
        End If
    End Sub

    Private Sub OnUsageTick(state As Object)
        Try
            If Not _busy Then
                Return
            End If

            Dim client As LLMClient = _client

            If client Is Nothing Then
                Return
            End If

            Dim live As JsonObject = _usage.Tick(client)

            If live Is Nothing Then
                Return
            End If

            live("sessionId") = JsonValue.Create(_meta.Id)

            Call _push(BridgeProtocol.EventLlmUsage, live)
        Catch ex As Exception
            ' 实时统计失败绝不能影响生成
        End Try
    End Sub

    Private Sub PushUsageSnapshot(node As JsonObject)
        If node Is Nothing Then
            Return
        End If

        Try
            node("sessionId") = JsonValue.Create(_meta.Id)

            Call _push(BridgeProtocol.EventLlmUsage, node)
        Catch
        End Try
    End Sub

    Private Sub PushDelta(kind As String, text As String)
        If String.IsNullOrEmpty(text) Then
            Return
        End If

        If String.Equals(kind, "think", StringComparison.OrdinalIgnoreCase) Then
            Call _usage.AddThink(text)
        Else
            Call _usage.AddOutput(text)
        End If

        Call _push(BridgeProtocol.EventLlmDelta, New With {
            .sessionId = _meta.Id,
            .kind = kind,
            .text = text
        })
    End Sub

    Private Sub PushState(mode As String, failure As String)
        Call _push(BridgeProtocol.EventLlmState, New With {
            .sessionId = _meta.Id,
            .mode = mode,
            .error = failure,
            .stats = Stats()
        })
    End Sub

    ''' <summary>一轮生成结束后的收尾：落盘、写 meta、发状态、应用排队的档位变更。</summary>
    Private Sub FinishTurn(failure As String,
                           Optional before As Dictionary(Of String, WorkspaceSnapshot.FileStamp) = Nothing)
        Try
            If _memory IsNot Nothing Then
                Call _memory.Save()
            End If

            _meta.MessageCount = If(_client Is Nothing, 0, _client.Context.Count)
            _meta.UpdatedAt = DateTimeOffset.Now.ToString("o")
            Call _store.SaveMeta(_meta)
        Catch ex As Exception
            Call Console.Error.WriteLine($"[session] 会话落盘失败: {ex.Message}")
            failure = If(failure, "the session could not be saved: " & ex.Message)
        End Try

        ' 回合内容此刻完整：抓一份切片，后台生成 TOC 标题
        Call CaptureTurnSummary()

        _busy = False
        _lastError = failure

        If _cts IsNot Nothing Then
            Try
                _cts.Dispose()
            Catch
            End Try

            _cts = Nothing
        End If

        ' 先停掉实时统计，再落一份精确的本轮用量
        Call StopUsageTimer()
        Call PushUsageSnapshot(_usage.Finish(_client, failure))

        Call PushState(If(String.IsNullOrEmpty(failure), "end", "error"), failure)

        ' 先让页面解除 busy，再做产物扫描：扫描慢一点也不会拖住下一轮输入
        Call RecordArtifacts(before)

        Dim queuedPolicy As SecurityPolicy? = _pendingPolicy
        Dim queuedMode As WorkMode? = _pendingMode
        Dim queuedRebuild As Boolean = _rebuildPending

        _pendingPolicy = Nothing
        _pendingMode = Nothing
        _rebuildPending = False

        If queuedPolicy.HasValue OrElse queuedMode.HasValue Then
            Call Rebuild(queuedPolicy, queuedMode)
        ElseIf queuedRebuild Then
            Call Rebuild()
        End If
    End Sub

    ' ========================================================================
    ' titles / turn summaries
    ' ========================================================================

    ''' <summary>
    ''' 首轮提问后，用独立摘要模型生成 30–50 字的会话标题。
    ''' 后台执行，不阻塞回答；用户手动改过名（<c>user</c>）时丢弃结果。
    ''' </summary>
    Private Sub QueueTitle(text As String)
        Dim summarizer As LlmSummarizer = _summary

        If summarizer Is Nothing Then
            Return
        End If

        Dim sessionId As String = _meta.Id

        Call Task.Run(
            Async Function() As Task
                Dim title As String = Nothing

                Try
                    title = Await summarizer.SuggestTitleAsync(text, CancellationToken.None)
                Catch ex As Exception
                    Call WorkbenchLog.Write("summary", $"session title failed: {ex.Message}")
                End Try

                If String.IsNullOrWhiteSpace(title) Then
                    Return
                End If

                Try
                    If String.Equals(_meta.TitleSource, "user", StringComparison.OrdinalIgnoreCase) OrElse
                       String.Equals(_meta.TitleSource, "llm", StringComparison.OrdinalIgnoreCase) Then
                        Return
                    End If

                    _meta.Title = title
                    _meta.TitleSource = "llm"

                    ' 故意不顺带改 UpdatedAt：否则会话会被排到侧边栏最前面
                    Call _store.SaveMeta(_meta)

                    Call _push(BridgeProtocol.EventSessionTitle, New With {
                        .sessionId = sessionId,
                        .title = title,
                        .titleSource = "llm"
                    })
                Catch ex As Exception
                    Call WorkbenchLog.Write("summary", $"session title save failed: {ex.Message}")
                End Try
            End Function)
    End Sub

    ''' <summary>
    ''' 回合结束后抓取本回合的消息切片（同步、廉价），再丢给后台生成 TOC 标题。
    ''' 与 <see cref="RecordArtifacts"/> 一样：失败只写日志，绝不影响这一轮的结果。
    ''' </summary>
    Private Sub CaptureTurnSummary()
        Dim summarizer As LlmSummarizer = _summary

        If summarizer Is Nothing OrElse _client Is Nothing OrElse _store Is Nothing Then
            Return
        End If

        Try
            Dim messages As List(Of ChatMessage) = _client.Context.ExportMessages()

            If messages Is Nothing OrElse messages.Count = 0 Then
                Return
            End If

            Dim turn As Integer = 0
            Dim lastUser As Integer = -1

            For i As Integer = 0 To messages.Count - 1
                If String.Equals(messages(i).Role, "user", StringComparison.OrdinalIgnoreCase) Then
                    turn += 1
                    lastUser = i
                End If
            Next

            If turn <= 0 OrElse lastUser < 0 Then
                Return
            End If

            Dim question As String = If(messages(lastUser).Content, "").Trim()

            If question.Length = 0 Then
                Return
            End If

            Dim answer As New StringBuilder()
            Dim tools As New List(Of String)()

            For i As Integer = lastUser + 1 To messages.Count - 1
                Dim message As ChatMessage = messages(i)

                If String.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase) Then
                    If Not String.IsNullOrWhiteSpace(message.Content) Then
                        If answer.Length > 0 Then
                            Call answer.AppendLine()
                        End If

                        Call answer.AppendLine(message.Content)
                    End If

                    If message.ToolCalls IsNot Nothing Then
                        For Each [call] In message.ToolCalls
                            If Not String.IsNullOrWhiteSpace([call].FunctionName) AndAlso
                               Not tools.Contains([call].FunctionName) Then

                                Call tools.Add([call].FunctionName)
                            End If
                        Next
                    End If
                End If
            Next

            Dim text As String = answer.ToString().Trim()

            If text.Length = 0 Then
                Return
            End If

            Dim sessionId As String = _meta.Id
            Dim runId As String = If(_meta.Runs Is Nothing OrElse _meta.Runs.Count = 0, "", _meta.Runs.Last())
            Dim path As String = _store.TurnsFile(sessionId)
            Dim fallback As String = Shorten(question, 30)
            Dim questionPreview As String = Shorten(question, 120)

            Call Task.Run(
                Async Function() As Task
                    Dim title As String = Nothing

                    Try
                        title = Await summarizer.SuggestTurnTitleAsync(question, text, tools.ToArray(), CancellationToken.None)
                    Catch ex As Exception
                        Call WorkbenchLog.Write("summary", $"turn title failed: {ex.Message}")
                    End Try

                    Dim finalTitle As String = If(String.IsNullOrWhiteSpace(title), fallback, title)

                    Try
                        Call TurnSummaries.Upsert(path, BridgeProtocol.J(
                            "at", DateTimeOffset.Now.ToString("o"),
                            "runId", runId,
                            "question", questionPreview,
                            "title", finalTitle,
                            "source", If(String.IsNullOrWhiteSpace(title), "fallback", "llm")))

                        Call _push(BridgeProtocol.EventSessionTurns, New With {
                            .sessionId = sessionId,
                            .turn = turn
                        })
                    Catch ex As Exception
                        Call WorkbenchLog.Write("summary", $"turn summary save failed: {ex.Message}")
                    End Try
                End Function)
        Catch ex As Exception
            Call WorkbenchLog.Write("summary", $"turn summary capture failed: {ex.Message}")
        End Try
    End Sub

    ''' <summary>单行化并按长度裁剪（标题 / TOC 的兜底文本用）。</summary>
    Private Shared Function Shorten(text As String, limit As Integer) As String
        If String.IsNullOrWhiteSpace(text) Then
            Return ""
        End If

        Dim trimmed As String = text.Trim().Replace(vbCrLf, " ").Replace(ControlChars.Lf, " ").Replace(ControlChars.Cr, " ")

        Return If(trimmed.Length > limit, trimmed.Substring(0, limit), trimmed)
    End Function

    ' ========================================================================
    ' turn artifacts
    ' ========================================================================

    ''' <summary>
    ''' 落盘并推送"本轮变更"：把回合结束时的快照与开始前的快照比对。
    ''' 整个过程吞掉异常——产物记录失败绝不能把一轮成功的对话标成失败。
    ''' </summary>
    Private Sub RecordArtifacts(before As Dictionary(Of String, WorkspaceSnapshot.FileStamp))
        If before Is Nothing OrElse _store Is Nothing Then
            Return
        End If

        Try
            Dim after As Dictionary(Of String, WorkspaceSnapshot.FileStamp) = WorkspaceSnapshot.Capture(_store.Workspace)
            Dim change As WorkspaceSnapshot.WorkspaceChange = WorkspaceSnapshot.Diff(before, after)

            If change.IsEmpty Then
                Return
            End If

            Dim path As String = _store.ArtifactsFile(_meta.Id)

            Dim record As JsonObject = BridgeProtocol.J(
                "at", DateTimeOffset.Now.ToString("o"),
                "runId", If(_meta.Runs Is Nothing OrElse _meta.Runs.Count = 0, "", _meta.Runs.Last()),
                "added", ToJsonArray(change.Added),
                "modified", ToJsonArray(change.Modified),
                "deleted", ToJsonArray(change.Deleted))

            Dim turn As Integer = TurnArtifacts.Append(path, record)

            Call _push(BridgeProtocol.EventWorkspaceChanged, New With {
                .sessionId = _meta.Id,
                .turn = turn,
                .added = record("added"),
                .modified = record("modified"),
                .deleted = record("deleted")
            })
        Catch ex As Exception
            Call WorkbenchLog.Write("artifacts", $"turn scan failed: {ex.Message}")
        End Try
    End Sub

    Private Shared Function ToJsonArray(items As List(Of WorkspaceSnapshot.ChangedFile)) As JsonArray
        Dim array As New JsonArray()

        For Each item As WorkspaceSnapshot.ChangedFile In items
            Call array.Add(BridgeProtocol.J("path", item.Path, "size", item.Size))
        Next

        Return array
    End Function

    ' ========================================================================
    ' snapshots
    ' ========================================================================

    ''' <summary>会话运行态统计，供状态栏与会话列表使用。</summary>
    Public Function Stats() As JsonObject
        Dim client As LLMClient = _client

        Dim o As JsonObject = BridgeProtocol.J(
            "sessionId", _meta.Id,
            "title", _meta.Title,
            "workspace", _store.Workspace,
            "security", _security.ToString(),
            "mode", WorkModes.ToText(_mode),
            "modeLabel", WorkModes.Label(_mode),
            "effectiveSecurity", EffectivePolicy(_mode).ToString(),
            "busy", _busy,
            "model", If(_config.model, ""),
            "provider", If(_config.provider, ""),
            "configFile", _configFile,
            "temperature", Temperature,
            "maxRounds", MaxRounds,
            "maxContextTokens", MaxContextTokens,
            "buildError", _buildError,
            "lastError", _lastError)

        Dim effectiveNames As String() = EffectiveToolNames()
        Dim toolList As New JsonArray()

        For Each name As String In effectiveNames
            Call toolList.Add(JsonValue.Create(name))
        Next

        Call o.Add("toolsEnabled", JsonValue.Create(effectiveNames.Length))
        Call o.Add("toolsTotal", JsonValue.Create(ToolCatalog.All().Count))
        Call o.Add("tools", toolList)
        Call o.Add("plan", _plan.ToJson())
        Call o.Add("usage", _usage.Summary(client))

        If client Is Nothing Then
            Call o.Add("messageCount", JsonValue.Create(_meta.MessageCount))
            Call o.Add("contextTokens", JsonValue.Create(0))
            Call o.Add("promptTokens", JsonValue.Create(0))
            Call o.Add("completionTokens", JsonValue.Create(0))
            Call o.Add("cacheHitRate", JsonValue.Create(0))
            Call o.Add("cacheSupported", JsonValue.Create(False))
        Else
            Call o.Add("messageCount", JsonValue.Create(client.Context.Count))
            Call o.Add("contextTokens", JsonValue.Create(client.context_tokens))
            Call o.Add("promptTokens", JsonValue.Create(client.prompt_tokens))
            Call o.Add("completionTokens", JsonValue.Create(client.completion_tokens))
            Call o.Add("cacheHitRate", JsonValue.Create(Math.Round(client.cache_hit_rate, 4)))
            Call o.Add("cacheSupported", JsonValue.Create(client.cache_supported))
        End If

        Dim runs As New JsonArray()

        If _meta.Runs IsNot Nothing Then
            For Each id In _meta.Runs
                Call runs.Add(JsonValue.Create(id))
            Next
        End If

        Call o.Add("runs", runs)

        Return o
    End Function

    ''' <summary>供页面「用量」抽屉使用的用量摘要（独立节点，可安全嵌套）。</summary>
    Public Function UsageSummary() As JsonObject
        Return _usage.Summary(_client)
    End Function

    ''' <summary>逐请求的 token 用量明细（最近 <paramref name="max"/> 条）。</summary>
    Public Function UsageHistory(Optional max As Integer = 50) As JsonArray
        Return UsageTracker.History(_client, max)
    End Function

    ''' <summary>清零本会话的累计用量统计（不影响对话上下文）。</summary>
    Public Function ResetUsage() As Boolean
        _usage.Reset(_client)

        Return True
    End Function

    ''' <summary>
    ''' 会话记录（消息数组 + 统计），供页面重建对话视图。
    ''' 
    ''' 返回体要经 <c>PostWebMessageAsJson</c> 交给页面，而 WebView2 的消息体积有限，
    ''' 因此整份回放最多 <see cref="MaxTranscriptChars"/> 个字符（从最新的消息往前装，
    ''' 装不下就整条省略更早的消息，并把省略的条数通过 <c>offset</c> 报给页面）。
    ''' 
    ''' <c>assistant</c> 的回答**不做单条截断**（用户要求完整回放）；
    ''' 只有 <c>tool</c> 结果仍限 <see cref="MaxTranscriptToolChars"/> 字符，
    ''' 它默认折叠在工具历史里。思维链随 <c>think</c> 字段一起回放。
    ''' 完整内容始终可以从 <c>messages.json</c> 或 LLM 日志读取。
    ''' </summary>
    Public Function Transcript(Optional maxMessages As Integer = 1000) As JsonObject
        Call EnsureBuilt()

        Dim list As New List(Of ChatMessage)()

        If _client IsNot Nothing Then
            list = _client.Context.ExportMessages()
        End If

        ' 每条消息的回合号 = 它之前（含自身）出现过多少条 user 消息。
        ' 在完整列表上计算，这样因预算被省略的早期消息不会让后面的回合号错位。
        Dim turnsByIndex As New Dictionary(Of Integer, Integer)()
        Dim runningTurn As Integer = 0

        For i As Integer = 0 To list.Count - 1
            If String.Equals(list(i).Role, "user", StringComparison.OrdinalIgnoreCase) Then
                runningTurn += 1
            End If

            turnsByIndex(i) = runningTurn
        Next

        Dim limit As Integer = Math.Max(1, Math.Min(maxMessages, list.Count))
        Dim first As Integer = Math.Max(0, list.Count - limit)
        Dim budget As Integer = MaxTranscriptChars
        Dim start As Integer = list.Count

        ' 从最新一条往前装，超预算就停在当前位置（整条省略，绝不截断新的回答）
        For i As Integer = list.Count - 1 To first Step -1
            Dim msg As ChatMessage = list(i)
            Dim contentLen As Integer = If(msg.Content, "").Length

            If IsToolMessage(msg) Then
                contentLen = Math.Min(contentLen, MaxTranscriptToolChars)
            End If

            Dim thinkLen As Integer = If(msg.Think, "").Length
            Dim size As Integer = contentLen + thinkLen + 80

            If start < list.Count AndAlso budget - size < 0 Then
                Exit For
            End If

            budget -= size
            start = i
        Next

        Dim messages As New JsonArray()

        For i As Integer = start To list.Count - 1
            Dim msg As ChatMessage = list(i)
            Dim content As String = If(msg.Content, "")
            Dim truncated As Boolean = False

            ' 工具输出仍然限长：它默认折叠在工具历史里，不影响主回答
            If IsToolMessage(msg) AndAlso content.Length > MaxTranscriptToolChars Then
                truncated = True
                content = content.Substring(0, MaxTranscriptToolChars) & vbCrLf &
                          $"... [{content.Length - MaxTranscriptToolChars} more characters]"
            End If

            Dim item As JsonObject = BridgeProtocol.J(
                "role", msg.Role,
                "content", content,
                "truncated", truncated)

            If Not String.IsNullOrEmpty(msg.Think) Then
                Call item.Add("think", JsonValue.Create(msg.Think))
            End If

            Dim turn As Integer = 0

            If turnsByIndex.TryGetValue(i, turn) AndAlso turn > 0 Then
                Call item.Add("turn", JsonValue.Create(turn))
            End If

            If Not String.IsNullOrEmpty(msg.ToolCallId) Then
                Call item.Add("toolCallId", JsonValue.Create(msg.ToolCallId))
            End If

            If msg.ToolCalls IsNot Nothing AndAlso msg.ToolCalls.Length > 0 Then
                Dim calls As New JsonArray()

                For Each [call] In msg.ToolCalls
                    Call calls.Add(BridgeProtocol.J(
                        "id", [call].Id,
                        "name", [call].FunctionName,
                        "arguments", [call].FunctionArguments))
                Next

                Call item.Add("toolCalls", calls)
            End If

            Call messages.Add(item)
        Next

        Return BridgeProtocol.J(
            "sessionId", _meta.Id,
            "title", _meta.Title,
            "workspace", _store.Workspace,
            "total", list.Count,
            "offset", start,
            "messages", messages,
            "stats", Stats())
    End Function

    Private Shared Function IsToolMessage(msg As ChatMessage) As Boolean
        Return msg IsNot Nothing AndAlso String.Equals(If(msg.Role, ""), "tool", StringComparison.OrdinalIgnoreCase)
    End Function

    ''' <summary>单条工具结果回放时的最大字符数（避免 shell 输出撑爆回放）。</summary>
    Public Const MaxTranscriptToolChars As Integer = 20000

    ''' <summary>整份回放的最大字符预算（约 1.5 MB，仍低于 WebView2 的报文上限）。</summary>
    Public Const MaxTranscriptChars As Integer = 1500000

    ''' <summary>收尾：保存会话、关闭日志与客户端。可重复调用。</summary>
    Public Sub Close()
        Try
            Call Cancel()
        Catch
        End Try

        If _memory IsNot Nothing Then
            Try
                Call _memory.Save()
            Catch
            End Try
        End If

        Try
            _meta.MessageCount = If(_client Is Nothing, _meta.MessageCount, _client.Context.Count)
            _meta.UpdatedAt = DateTimeOffset.Now.ToString("o")
            Call _store.SaveMeta(_meta)
        Catch
        End Try

        Call CloseRuntime()
    End Sub

End Class
