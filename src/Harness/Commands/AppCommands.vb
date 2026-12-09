Imports System.Diagnostics
Imports System.IO
Imports System.Text.Json.Nodes
Imports Harness
Imports Ollama

''' <summary>
''' 应用级命令：启动快照、工作区打开/切换、沙盒档位、llm.ini 读写、目录揭示。
''' </summary>
Public Module AppCommands

    ''' <summary>把这一组命令注册到分发器。</summary>
    Public Sub Register(router As CommandRouter,
                        context As WorkbenchContext,
                        bridge As WebBridge,
                        resource As AppResourceServer)

        Call router.Register("app.init",
            Function(args As JsonObject) As String
                ' 页面挂好事件监听后才会发这条命令，从这一刻起宿主才可以安全地推送事件
                Call bridge.MarkDocumentReady()

                Return BridgeProtocol.OkNode(context.Snapshot())
            End Function)

        Call router.Register("app.snapshot",
            Function(args As JsonObject) As String
                Return BridgeProtocol.OkNode(context.Snapshot())
            End Function)

        Call router.Register("app.commands",
            Function(args As JsonObject) As String
                Return BridgeProtocol.Ok(router.Commands)
            End Function)

        Call router.Register("app.log",
            Function(args As JsonObject) As String
                ' 页面把 JS 异常、未处理的 Promise 拒绝送到这里，落到 %LOCALAPPDATA%\HarnessDev\logs\ui-*.log
                Dim level As String = BridgeProtocol.Str(args, "level", "info")
                Dim message As String = BridgeProtocol.Str(args, "message", "")

                Call WorkbenchLog.Write("ui", $"[{level}] {message}")

                Return BridgeProtocol.Ok(BridgeProtocol.J("logged", True))
            End Function)

        Call router.Register("app.about",
            Function(args As JsonObject) As String
                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "webRoot", resource.Root,
                    "indexUrl", resource.IndexUrl,
                    "resourceError", resource.LastError))
            End Function)

        ' ---------------------------------------------------------------- workspace
        Call router.Register("workspace.browse",
            Function(args As JsonObject) As String
                Using dialog As New System.Windows.Forms.FolderBrowserDialog()
                    dialog.Description = "选择一个文件夹作为 LLM agent 工作区"
                    dialog.UseDescriptionForTitle = True

                    If Not String.IsNullOrEmpty(context.Workspace) AndAlso Directory.Exists(context.Workspace) Then
                        dialog.SelectedPath = context.Workspace
                    End If

                    If dialog.ShowDialog() <> System.Windows.Forms.DialogResult.OK Then
                        Return BridgeProtocol.Ok(BridgeProtocol.J("cancelled", True))
                    End If

                    Return BridgeProtocol.Ok(BridgeProtocol.J(
                        "cancelled", False,
                        "path", dialog.SelectedPath))
                End Using
            End Function)

        Call router.Register("workspace.open",
            Function(args As JsonObject) As String
                Dim path As String = BridgeProtocol.Str(args, "path")
                Dim errorMessage As String = context.OpenWorkspace(path)

                If errorMessage IsNot Nothing Then
                    Return BridgeProtocol.Fail(errorMessage)
                End If

                Call bridge.Push(BridgeProtocol.EventStatus, BridgeProtocol.J(
                    "reason", "workspace.opened",
                    "workspace", context.Workspace))

                Return BridgeProtocol.OkNode(context.Snapshot())
            End Function)

        Call router.Register("workspace.close",
            Function(args As JsonObject) As String
                Call context.CloseWorkspace()

                Call bridge.Push(BridgeProtocol.EventStatus, BridgeProtocol.J("reason", "workspace.closed"))

                Return BridgeProtocol.OkNode(context.Snapshot())
            End Function)

        Call router.Register("workspace.policy",
            Function(args As JsonObject) As String
                Dim text As String = BridgeProtocol.Str(args, "policy")
                Dim policy As SecurityPolicy

                If Not [Enum].TryParse(text, True, policy) Then
                    Return BridgeProtocol.Fail($"unknown sandbox policy '{text}'")
                End If

                Dim applied As Boolean = context.SetSecurity(policy)

                Call bridge.Push(BridgeProtocol.EventStatus, BridgeProtocol.J(
                    "reason", "workspace.policy",
                    "security", policy.ToString(),
                    "applied", applied))

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "policy", policy.ToString(),
                    "appliedImmediately", applied))
            End Function)

        Call router.Register("workspace.skill-tools",
            Function(args As JsonObject) As String
                Dim settings As ToolSettings = context.Settings

                If settings Is Nothing Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                Dim enabled As Boolean = BridgeProtocol.Bool(args, "enabled", True)
                Dim changed As Boolean = settings.SetSkillToolsEnabled(enabled)
                Dim applied As Boolean = False

                If changed AndAlso context.Current IsNot Nothing Then
                    ' 关闭后“创建技能”模式会没有任何工具，自动退回标准模式
                    If Not enabled AndAlso context.Current.Mode = WorkMode.SkillAuthoring Then
                        Call context.Current.SetMode(WorkMode.Standard)
                    Else
                        Call context.Current.Rebuild()
                    End If

                    applied = True
                End If

                Call SessionCommands.NotifyChanged(bridge, context, "workspace.skill-tools")

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "enabled", settings.SkillToolsEnabled,
                    "changed", changed,
                    "applied", applied,
                    "mode", If(context.Current Is Nothing, "", WorkModes.ToText(context.Current.Mode))))
            End Function)

        Call router.Register("workspace.reveal",
            Function(args As JsonObject) As String
                Dim target As String = BridgeProtocol.Str(args, "target", "workspace")
                Dim path As String = Nothing

                Select Case If(target, "").ToLowerInvariant()
                    Case "skills"
                        path = context.SkillsRoot
                    Case "data"
                        path = context.DataRoot
                    Case "harness"
                        If context.Workspace IsNot Nothing Then
                            path = IO.Path.Combine(context.Workspace, Sandbox.ArtifactFolder)
                        End If
                    Case "logs"
                        If context.Workspace IsNot Nothing Then
                            path = IO.Path.Combine(IO.Path.Combine(context.Workspace, Sandbox.ArtifactFolder), ToolCallLogReader.ToolCallsFolder)
                        End If
                    Case Else
                        path = context.Workspace
                End Select

                If String.IsNullOrEmpty(path) Then
                    Return BridgeProtocol.Fail("there is no folder to reveal yet")
                End If

                If Not Directory.Exists(path) Then
                    Call Directory.CreateDirectory(path)
                End If

                Call Process.Start(New ProcessStartInfo(path) With {.UseShellExecute = True})

                Return BridgeProtocol.Ok(BridgeProtocol.J("path", path))
            End Function)

        ' ---------------------------------------------------------------- settings
        Call router.Register("settings.load",
            Function(args As JsonObject) As String
                Return BridgeProtocol.Ok(context.Config.Snapshot())
            End Function)

        Call router.Register("settings.save",
            Function(args As JsonObject) As String
                Dim current As LLMConfig = context.Config.Load()

                Dim provider As String = BridgeProtocol.Str(args, "provider", current.provider)
                Dim model As String = BridgeProtocol.Str(args, "model", current.model)
                Dim key As String = BridgeProtocol.Str(args, "key")

                ' 页面只显示掩码，用户不重填时不要覆盖真实 key
                If String.IsNullOrWhiteSpace(key) Then
                    key = current.key
                End If

                ' 可选的摘要模型（会话标题 / TOC 标题）；留空即回退主模型
                Dim summaryProvider As String = BridgeProtocol.Str(args, "summaryProvider", current.summary_provider)
                Dim summaryModel As String = BridgeProtocol.Str(args, "summaryModel", current.summary_model)
                Dim summaryKey As String = BridgeProtocol.Str(args, "summaryKey")

                If String.IsNullOrWhiteSpace(summaryKey) Then
                    summaryKey = current.summary_key
                End If

                Dim target As String = Nothing

                Select Case If(BridgeProtocol.Str(args, "target"), "active").ToLowerInvariant()
                    Case "workbench"
                        target = LlmConfigStore.WorkbenchConfigPath()
                    Case "shared"
                        target = LlmConfigStore.SharedConfigPath()
                End Select

                Dim config As New LLMConfig With {
                    .provider = If(provider, "").Trim(),
                    .model = If(model, "").Trim(),
                    .key = If(key, "").Trim(),
                    .summary_provider = If(summaryProvider, "").Trim(),
                    .summary_model = If(summaryModel, "").Trim(),
                    .summary_key = If(summaryKey, "").Trim()
                }

                Dim written As String = context.Config.Save(config, target)

                ' 配置变化后重建运行时，让新的 provider / model 立刻生效
                If context.Current IsNot Nothing Then
                    Call context.Current.Rebuild()
                End If

                Call bridge.Push(BridgeProtocol.EventStatus, BridgeProtocol.J(
                    "reason", "settings.saved",
                    "file", written))

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "file", written,
                    "llm", context.Config.Snapshot(config)))
            End Function)

        Call router.Register("settings.open",
            Function(args As JsonObject) As String
                Dim configFile As String = context.Config.ActiveFile

                If Not IO.File.Exists(configFile) Then
                    ' 文件还不存在时，先用当前配置写出一份，保证用户点开就能编辑
                    Call context.Config.Save(context.Config.Load(), configFile)
                End If

                Dim arguments As String = """" & configFile & """"

                Call Process.Start(New ProcessStartInfo("notepad.exe", arguments) With {.UseShellExecute = True})

                Return BridgeProtocol.Ok(BridgeProtocol.J("file", configFile))
            End Function)

        ' ---------------------------------------------------------------- agent runtime
        Call router.Register("agent.settings.save",
            Function(args As JsonObject) As String
                Dim settings As AgentRuntimeSettings = context.Agent

                If settings Is Nothing Then
                    Return BridgeProtocol.Fail("请先打开一个工作区")
                End If

                Dim temperature As Double = ParseDouble(BridgeProtocol.Str(args, "temperature"), settings.Temperature)
                Dim rounds As Integer = ParseInt(BridgeProtocol.Str(args, "maxRounds"), settings.MaxRounds)
                Dim contextTokens As Integer = ParseInt(BridgeProtocol.Str(args, "maxContextTokens"), settings.MaxContextTokens)

                Call settings.Update(temperature, rounds, contextTokens)
                Call settings.Save()

                Dim applied As Boolean = False

                If context.Current IsNot Nothing Then
                    ' 先写进会话对象再重建，否则新运行时仍然带旧上限
                    Call context.ApplyAgentSettings(context.Current)
                    Call context.Current.Rebuild()
                    applied = True
                End If

                Call bridge.Push(BridgeProtocol.EventStatus, BridgeProtocol.J(
                    "reason", "agent.settings.changed",
                    "file", settings.Path))

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "agent", settings.ToJson(),
                    "applied", applied))
            End Function)

        ' 资源管理器右键菜单：注册 / 取消注册 / 查询状态
        Call router.Register("integration.status",
            Function(args As JsonObject) As String
                Return BridgeProtocol.Ok(ExplorerContextMenu.Status())
            End Function)

        Call router.Register("integration.register",
            Function(args As JsonObject) As String
                Dim exePath As String = BridgeProtocol.Str(args, "exe")
                Dim errorMessage As String = ExplorerContextMenu.Register(exePath)

                If errorMessage IsNot Nothing Then
                    Return BridgeProtocol.Fail(errorMessage)
                End If

                Call bridge.Push(BridgeProtocol.EventStatus, BridgeProtocol.J("reason", "integration.changed"))

                Return BridgeProtocol.Ok(ExplorerContextMenu.Status())
            End Function)

        Call router.Register("integration.unregister",
            Function(args As JsonObject) As String
                Dim errorMessage As String = ExplorerContextMenu.Unregister()

                If errorMessage IsNot Nothing Then
                    Return BridgeProtocol.Fail(errorMessage)
                End If

                Call bridge.Push(BridgeProtocol.EventStatus, BridgeProtocol.J("reason", "integration.changed"))

                Return BridgeProtocol.Ok(ExplorerContextMenu.Status())
            End Function)

    End Sub

    ''' <summary>解析页面传来的数字；空值或非法值沿用当前设置。</summary>
    Private Function ParseDouble(text As String, fallback As Double) As Double
        Dim value As Double

        If Double.TryParse(If(text, ""), Globalization.NumberStyles.Float,
                           Globalization.CultureInfo.InvariantCulture, value) Then
            Return value
        End If

        Return fallback
    End Function

    Private Function ParseInt(text As String, fallback As Integer) As Integer
        Dim value As Integer

        If Integer.TryParse(If(text, ""), Globalization.NumberStyles.Integer,
                            Globalization.CultureInfo.InvariantCulture, value) Then
            Return value
        End If

        Return fallback
    End Function

End Module
