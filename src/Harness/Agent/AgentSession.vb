Imports System.IO
Imports System.Text.Json.Nodes
Imports System.Threading
Imports Harness
Imports Harness.Logging
Imports Ollama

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

    Dim _security As SecurityPolicy
    Dim _client As LLMClient
    Dim _sandbox As Sandbox
    Dim _memory As MemoryPersistsStorage
    Dim _tools As SkillToolHost
    Dim _cts As CancellationTokenSource
    Dim _busy As Boolean
    Dim _pendingPolicy As SecurityPolicy?
    Dim _buildError As String
    Dim _lastError As String

    Public Sub New(store As SessionStore,
                   meta As SessionMeta,
                   security As SecurityPolicy,
                   config As LLMConfig,
                   configFile As String,
                   catalog As SkillCatalog,
                   push As Action(Of String, Object),
                   broker As PermissionBroker)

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

            ' 技能清单一并写进系统提示词：模型通常第一轮就能挑中正确的技能，省一次 list_skills 往返
            llm.system_message = SystemPromptBuilder.Build(_store.Workspace, _security, _catalog.EnabledMetadata())

            box = New Sandbox(_store.Workspace, _security)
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
            Call tools.RegisterTo(llm)

            AddHandler box.RequestPermission, AddressOf OnPermission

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
    ''' 重建运行时（切换沙盒档位 / 模型 / 工作区后调用）。
    ''' 重建前落盘、重建后重新加载，因此对话上下文不会丢。
    ''' </summary>
    ''' <param name="security">新的沙盒档位；留空表示保持当前档位。</param>
    Public Sub Rebuild(Optional security As SecurityPolicy? = Nothing)
        Dim target As SecurityPolicy = If(security.HasValue, security.Value, _security)

        If _busy Then
            ' 正在生成时不能拆掉运行时：记下目标档位，本轮结束后自动重建
            _pendingPolicy = target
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
        _meta.Security = target.ToString()
        Call _store.SaveMeta(_meta)

        Call Build()

        Call _push(BridgeProtocol.EventStatus, New With {
            .reason = "session.rebuild",
            .sessionId = _meta.Id,
            .security = target.ToString(),
            .buildError = _buildError
        })
    End Sub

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
        If _sandbox IsNot Nothing Then
            Try
                RemoveHandler _sandbox.RequestPermission, AddressOf OnPermission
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

        If String.IsNullOrWhiteSpace(_meta.Title) OrElse _meta.Title.StartsWith("新会话", StringComparison.Ordinal) Then
            Dim trimmed As String = text.Trim()
            _meta.Title = If(trimmed.Length > 40, trimmed.Substring(0, 40) & "…", trimmed)
        End If

        Dim client As LLMClient = _client

        Call PushState("begin", Nothing)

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

    Private Sub PushDelta(kind As String, text As String)
        If String.IsNullOrEmpty(text) Then
            Return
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

        _busy = False
        _lastError = failure

        If _cts IsNot Nothing Then
            Try
                _cts.Dispose()
            Catch
            End Try

            _cts = Nothing
        End If

        Call PushState(If(String.IsNullOrEmpty(failure), "end", "error"), failure)

        ' 先让页面解除 busy，再做产物扫描：扫描慢一点也不会拖住下一轮输入
        Call RecordArtifacts(before)

        If _pendingPolicy.HasValue Then
            Dim queued As SecurityPolicy = _pendingPolicy.Value
            _pendingPolicy = Nothing

            Call Rebuild(queued)
        End If
    End Sub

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
            "busy", _busy,
            "model", If(_config.model, ""),
            "provider", If(_config.provider, ""),
            "configFile", _configFile,
            "temperature", Temperature,
            "buildError", _buildError,
            "lastError", _lastError)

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

    ''' <summary>
    ''' 会话记录（消息数组 + 统计），供页面重建对话视图。
    ''' 
    ''' 返回体要经 <c>PostWebMessageAsJson</c> 交给页面，而 WebView2 的消息体积有限，
    ''' 因此这里做两重裁剪：单条消息最多 <see cref="MaxTranscriptMessageChars"/> 个字符，
    ''' 整份回放最多 <see cref="MaxTranscriptChars"/> 个字符（从最新的消息往前装，
    ''' 装不下就停下，并把省略的条数通过 <c>offset</c> 报给页面）。
    ''' 完整内容始终可以从 <c>messages.json</c> 或 LLM 日志读取。
    ''' </summary>
    Public Function Transcript(Optional maxMessages As Integer = 200) As JsonObject
        Call EnsureBuilt()

        Dim list As New List(Of ChatMessage)()

        If _client IsNot Nothing Then
            list = _client.Context.ExportMessages()
        End If

        Dim limit As Integer = Math.Max(1, Math.Min(maxMessages, list.Count))
        Dim first As Integer = Math.Max(0, list.Count - limit)
        Dim budget As Integer = MaxTranscriptChars
        Dim start As Integer = list.Count

        ' 从最新一条往前装，超预算就停在当前位置
        For i As Integer = list.Count - 1 To first Step -1
            Dim msg As ChatMessage = list(i)
            Dim size As Integer = Math.Min(If(msg.Content, "").Length, MaxTranscriptMessageChars) + 80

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
            Dim truncated As Boolean = content.Length > MaxTranscriptMessageChars

            If truncated Then
                content = content.Substring(0, MaxTranscriptMessageChars) & vbCrLf &
                          $"... [{content.Length - MaxTranscriptMessageChars} more characters]"
            End If

            Dim item As JsonObject = BridgeProtocol.J(
                "role", msg.Role,
                "content", content,
                "truncated", truncated)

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

    ''' <summary>单条消息回放时的最大字符数。</summary>
    Public Const MaxTranscriptMessageChars As Integer = 6000

    ''' <summary>整份回放的最大字符预算（约 400 KB，远低于 WebView2 消息上限）。</summary>
    Public Const MaxTranscriptChars As Integer = 400000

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
