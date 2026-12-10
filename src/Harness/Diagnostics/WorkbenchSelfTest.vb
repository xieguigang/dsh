Imports System.IO
Imports System.Runtime.InteropServices
Imports System.Text
Imports System.Text.Json.Nodes
Imports Harness
Imports Harness.SkillSystem
Imports Microsoft.VisualBasic.ApplicationServices.Debugging
Imports Ollama
Imports Ollama.JSON.FunctionCall
Imports ScriptHost

''' <summary>
''' <c>--selftest</c> 无头自检：不打开窗口，按顺序验证工作台的每一条链路，
''' 并用 <see cref="DebugAudit"/> 记录断言结果、生成 JSON 与文本两份报告。
''' 
''' 覆盖范围：
''' 
''' 1. 前端资源定位（dist\apps 与 index.html / css / js 是否齐全）；
''' 2. 技能扫描、导入、读取与脚本执行（<see cref="SkillManager"/> + <see cref="ScriptRunner"/>）；
''' 3. 会话存储（<c>.harness\sessions</c> 的创建 / 读回 / 删除到回收站）；
''' 4. 工具日志读取（分页、筛选、单条详情、payload 切片）；
''' 5. 沙盒授权（Readonly / AskPermission / FullControls 三档行为）；
''' 6. llm.ini 解析与真实 LLM 往返（默认用 AthenaDesktop 那份配置，可用 --llm 指定）；
''' 7. 端到端 Agent 回合：模型经技能工具真正执行一次脚本，日志落盘；
''' 8. 端到端技能创建：模型按 build-skills 的流程调用 create_skill 写一个新技能，并验证被识别。
''' 
''' 用法：<c>HarnessDev.exe --selftest</c>（可配合 <c>--quick</c> 跳过真实 LLM 用例，
''' <c>--llm &lt;path&gt;</c> 指定一份 llm.ini）。
''' </summary>
Public Module WorkbenchSelfTest

    <DllImport("kernel32.dll", SetLastError:=True)>
    Private Function AttachConsole(dwProcessId As Integer) As Boolean
    End Function

    Private Const AttachParentProcess As Integer = -1

    Dim _checks As Integer
    Dim _failures As Integer
    Dim _report As New StringBuilder()

    ''' <summary>运行全部自检。</summary>
    ''' <returns>进程退出码：0 表示全部通过，1 表示有失败。</returns>
    Public Function Run() As Integer
        Call AttachConsole(AttachParentProcess)

        Dim stamp As String = DateTime.Now.ToString("yyyyMMdd-HHmmss")
        Dim logFolder As String = IO.Path.Combine(Microsoft.VisualBasic.App.ProductProgramData, "logs")
        Dim jsonPath As String = IO.Path.Combine(logFolder, $"selftest-{stamp}.json")
        Dim textPath As String = IO.Path.Combine(logFolder, $"selftest-{stamp}.md")
        Dim quick As Boolean = Environment.GetCommandLineArgs().Any(Function(a) String.Equals(a, "--quick", StringComparison.OrdinalIgnoreCase))
        Dim llmFile As String = ExplicitConfigPath()

        Call DebugAudit.Reset()

        _checks = 0
        _failures = 0
        _report = New StringBuilder()

        Call _report.AppendLine("# Harness 工作台自检报告")
        Call _report.AppendLine()
        Call _report.AppendLine($"- 时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}")
        Call _report.AppendLine($"- 程序：{Microsoft.VisualBasic.App.ExecutablePath}")
        Call _report.AppendLine($"- 数据目录：{Microsoft.VisualBasic.App.ProductProgramData}")
        Call _report.AppendLine($"- 快速模式：{If(quick, "是（跳过真实 LLM 用例）", "否")}")
        Call _report.AppendLine($"- 配置文件：{If(llmFile, "自动（AthenaDesktop 优先，其次 HarnessDev）")}")
        Call _report.AppendLine()

        Call DebugAudit.Mark("selftest.start", stamp)

        Dim workspace As String = MakeScratchWorkspace()

        Call RunSection("1. 前端资源", Sub() TestWebUi())

        Dim catalog As SkillCatalog = Nothing

        Call RunSection("2. 技能系统", Sub() catalog = TestSkills(workspace))

        Call RunSection("3. 会话存储", Sub() TestSessionStore(workspace))

        Call RunSection("4. 工具日志读取", Sub() TestToolLogs(workspace))

        Call RunSection("5. 沙盒授权", Sub() TestSandbox(workspace))

        Dim config As LLMConfig = Nothing
        Dim configFile As String = Nothing

        Call Section("6. LLM 配置与往返")

        If quick Then
            Call Info("已跳过（--quick）")
        Else
            Try
                Call TestLlmRoundTrip(config, configFile, workspace, llmFile)
            Catch ex As Exception
                Call Check("llm section", False, ex.GetType().Name & ": " & ex.Message)
                config = Nothing
            End Try
        End If

        Call Section("7. 端到端 Agent 回合")

        If quick OrElse config Is Nothing OrElse catalog Is Nothing Then
            Call Info("已跳过（--quick、缺少配置或技能系统不可用）")
        Else
            Try
                Call TestAgentTurn(config, configFile, catalog, workspace)
            Catch ex As Exception
                Call Check("agent section", False, ex.GetType().Name & ": " & ex.Message)
            End Try
        End If

        Call Section("8. 技能创建（LLM 端到端）")

        If quick OrElse config Is Nothing OrElse catalog Is Nothing Then
            Call Info("已跳过（--quick、缺少配置或技能系统不可用）")
        Else
            Try
                Call TestCreateSkill(config, configFile, catalog, workspace)
            Catch ex As Exception
                Call Check("create skill section", False, ex.GetType().Name & ": " & ex.Message)
            End Try
        End If

        Call RunSection("9. 工作区文件浏览与产物", Sub() TestWorkspaceFiles(workspace))

        Call RunSection("10. 工具目录与启用集合", Sub() TestToolCatalog(workspace))

        Call RunSection("11. 沙盒工具注册白名单", Sub() TestSandboxRegistration(workspace))

        Call RunSection("12. 计划 / 待办 / 用量", Sub() TestPlanAndUsage())

        Call RunSection("13. 会话装配与模式", Sub() TestAgentWiring(workspace, catalog))

        Call RunSection("14. 会话回放与思考链", Sub() TestConversationReplay(workspace, catalog))

        Call RunSection("15. 标题与目录索引", Sub() TestSummaryIndex(workspace))

        Call RunSection("16. 资源管理器右键菜单", Sub() TestExplorerIntegration(workspace))

        Call RunSection("17. Git 仓库与 .harness 忽略", Sub() TestGit(workspace))

        Call RunSection("18. JavaScript 脚本工具", Sub() TestScriptTools(workspace, catalog))

        Call RunSection("19. LLM 运行参数", Sub() TestAgentRuntimeSettings(workspace))

        Call Section("结论")
        Call _report.AppendLine($"- 断言：{_checks} 条，失败 {_failures} 条")
        Call _report.AppendLine($"- DebugAudit 记录的失败计数：{DebugAudit.FailureCount}")
        Call _report.AppendLine()

        Try
            If Not Directory.Exists(logFolder) Then
                Call Directory.CreateDirectory(logFolder)
            End If

            Call DebugAudit.SaveReport(jsonPath)
            Call File.WriteAllText(textPath, _report.ToString(), New UTF8Encoding(False))
        Catch ex As Exception
            Call Console.Error.WriteLine("写报告失败: " & ex.Message)
        End Try

        Call Console.WriteLine()
        Call Console.WriteLine($"自检完成：{_checks} 条断言，失败 {_failures} 条")
        Call Console.WriteLine($"  JSON 报告：{jsonPath}")
        Call Console.WriteLine($"  文本报告：{textPath}")

        Return If(_failures = 0, 0, 1)
    End Function

    ' ========================================================================
    ' 1. 前端资源
    ' ========================================================================

    Private Sub TestWebUi()
        Dim root As String = AppResourceServer.ResolveAppsRoot()

        Call Check("web root resolved", Directory.Exists(root), root)

        Dim files As String() = {
            "index.html",
            "css\vscode-light.css",
            "css\app.css",
            "js\bridge.js",
            "js\app.js",
            "js\util\dom.js",
            "js\util\markdown.js",
            "js\util\textfile.js",
            "js\util\binary.js",
            "js\views\chat.js",
            "js\views\workspace.js",
            "js\views\skills.js",
            "js\views\logs.js",
            "js\views\settings.js",
            "js\views\tools.js",
            "js\views\git.js",
            "js\views\files.js",
            "js\preview\vendor.js",
            "js\preview\highlight.js",
            "js\preview\preview.js"
        }

        For Each file In files
            Dim path As String = IO.Path.Combine(root, file)
            Dim length As Long = If(IO.File.Exists(path), New FileInfo(path).Length, 0)

            Call Check("web resource: " & file, length > 0, $"{length} bytes")
        Next

        ' index.html 必须引用到全部脚本，否则页面会静默缺功能
        Dim index As String = File.ReadAllText(IO.Path.Combine(root, "index.html"))

        For Each file In files.Where(Function(f) f.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
            Call Check("index.html references " & IO.Path.GetFileName(file),
                       index.Contains(file.Replace("\"c, "/"c)),
                       file)
        Next

        ' 预览库是惰性加载的，不在 index.html 里，单独确认文件已随程序发布
        Dim bundles As String() = {
            "vendor\xlsx\xlsx.full.min.js",
            "vendor\jszip\jszip.min.js",
            "vendor\docx\docx-preview.min.js",
            "vendor\excel-preview\js-preview-excel.umd.js",
            "vendor\excel-preview\js-preview-excel.css",
            "vendor\pptx\pptx-preview.umd.js"
        }

        For Each bundle In bundles
            Dim path As String = IO.Path.Combine(root, bundle)
            Dim length As Long = If(IO.File.Exists(path), New FileInfo(path).Length, 0)

            Call Check("preview bundle: " & IO.Path.GetFileName(bundle), length > 10000, $"{length} bytes")
        Next

        ' 树形视图的图标：目录/源码图标来自 dist\assets，文件图标来自 Windows 文件关联
        Dim assets As String = AppResourceServer.ResolveAssetsRoot()

        Call Check("assets root resolved", Directory.Exists(assets), assets)

        For Each name As String In {"icons8-file-explorer-new-96.png", "icons8-source-code-96.png"}
            Dim path As String = IO.Path.Combine(assets, name)
            Dim length As Long = If(IO.File.Exists(path), New FileInfo(path).Length, 0)

            Call Check("icon asset: " & name, length > 0, $"{length} bytes")
        Next

        Dim fileIcon As Byte() = ShellFileIcons.GetIconPng("txt")
        Dim iconIsPng As Boolean = fileIcon IsNot Nothing AndAlso fileIcon.Length > 8 AndAlso
                                   fileIcon(0) = &H89 AndAlso fileIcon(1) = &H50 AndAlso
                                   fileIcon(2) = &H4E AndAlso fileIcon(3) = &H47

        Call Check("shell icon for .txt is a png", iconIsPng,
                   If(fileIcon Is Nothing, "null", fileIcon.Length & " bytes"))

        Dim genericIcon As Byte() = ShellFileIcons.GetIconPng("")

        Call Check("shell icon fallback is a png",
                   genericIcon IsNot Nothing AndAlso genericIcon.Length > 8 AndAlso genericIcon(0) = &H89,
                   If(genericIcon Is Nothing, "null", genericIcon.Length & " bytes"))

        Call Check("icon extension normalization rejects traversal",
                   ShellFileIcons.Normalize("..\evil") = "", ShellFileIcons.Normalize("..\evil"))
        Call Check("icon extension normalization keeps txt",
                   ShellFileIcons.Normalize(".TXT") = "txt", ShellFileIcons.Normalize(".TXT"))
    End Sub

    ' ========================================================================
    ' 2. 技能
    ' ========================================================================

    Private Function TestSkills(workspace As String) As SkillCatalog
        Dim root As String = SkillCatalog.DefaultRoot()
        Dim catalog As New SkillCatalog(root)

        Call catalog.Initialize()

        Call Check("skills root ready", Directory.Exists(root), root)

        ' 演示技能：仓库里随 dist\skills-demo 一起分发，首次自检时导入到全局技能目录
        If catalog.Manager.GetMetadata("workspace-inventory") Is Nothing Then
            Dim source As String = LocateDemoSkill()

            If source IsNot Nothing Then
                Try
                    Dim imported As String = catalog.Import(source)

                    Call Check("demo skill imported", Not String.IsNullOrEmpty(imported), imported)
                Catch ex As Exception
                    Call Check("demo skill imported", False, ex.Message)
                End Try
            Else
                Call Check("demo skill source found", False, "dist\skills-demo\workspace-inventory not found")
            End If
        Else
            Call Info("演示技能已安装，跳过导入")
        End If

        Dim metadata As SkillMetadata = catalog.Manager.GetMetadata("workspace-inventory")

        Call Check("demo skill scanned", metadata IsNot Nothing, "workspace-inventory")

        If metadata Is Nothing Then
            Return catalog
        End If

        Call Check("demo skill enabled by default", catalog.IsEnabled(metadata.Name), metadata.Name)

        Dim content As String = catalog.Manager.ReadSkillFile(metadata.Name, "SKILL.md")
        Call Check("SKILL.md readable", Not String.IsNullOrEmpty(content), $"{If(content, "").Length} chars")

        Dim resources = catalog.Manager.EnumerateResources(metadata.Name)
        Call Check("skill ships a script",
                   resources.Any(Function(r) r.RelativePath.EndsWith("inventory.ps1", StringComparison.OrdinalIgnoreCase)),
                   resources.Count & " resources")

        Dim definition As SkillDefinition = catalog.Manager.LoadFullSkill(metadata.Name)
        Call Check("skill definition parsed",
                   definition IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(definition.ExecutionFlow),
                   "execution flow section")

        ' 直接跑一次脚本（不经过 LLM），验证解释器选择与工作目录
        Dim scriptPath As String = IO.Path.Combine(metadata.FolderPath, "scripts\inventory.ps1")
        Dim runner As New ScriptRunner With {.TimeoutMs = 60000}
        Dim result As ScriptExecutionResult = runner.Execute(
            scriptPath,
            workspace,
            "-Top 5",
            New Dictionary(Of String, String) From {{"HARNESS_WORKSPACE", workspace}})

        Call Check("skill script runs", result.Success, $"exit={result.ExitCode} stderr={Shorten(result.Stderr)}")
        Call Check("skill script reports files", result.Stdout.Contains("totalFiles"), Shorten(result.Stdout))

        ' 随程序发布的默认技能：dist\skills 在 Initialize 时被播种进全局技能目录，
        ' 这里验证它确实被 SkillSystem 识别，而不是只躺在 dist 里
        Dim bundled As SkillMetadata = catalog.Manager.GetMetadata("build-skills")

        Call Check("bundled skill seeded (build-skills)", bundled IsNot Nothing, SkillCatalog.BundledRoot())
        Call Check("bundled skill enabled", bundled IsNot Nothing AndAlso catalog.IsEnabled(bundled.Name), "build-skills")

        If bundled IsNot Nothing Then
            Call Check("bundled skill has a router description",
                       Not String.IsNullOrWhiteSpace(bundled.Description), Shorten(bundled.Description))

            Dim bundledDefinition As SkillDefinition = catalog.Manager.LoadFullSkill(bundled.Name)

            Call Check("bundled skill keeps its execution flow",
                       bundledDefinition IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(bundledDefinition.ExecutionFlow),
                       If(bundledDefinition?.ExecutionFlow?.Length, 0) & " chars")
        End If

        Return catalog
    End Function

    Private Function LocateDemoSkill() As String
        Dim root As String = AppResourceServer.ResolveAppsRoot()
        Dim candidates As New List(Of String) From {
            IO.Path.GetFullPath(IO.Path.Combine(root, "..", "skills-demo", "workspace-inventory")),
            IO.Path.GetFullPath(IO.Path.Combine(root, "..", "..", "dist", "skills-demo", "workspace-inventory")),
            IO.Path.GetFullPath(IO.Path.Combine(App.StartupDirectory, "..", "skills-demo", "workspace-inventory"))
        }

        Return candidates.FirstOrDefault(Function(path) File.Exists(IO.Path.Combine(path, "SKILL.md")))
    End Function

    ' ========================================================================
    ' 3. 会话存储
    ' ========================================================================

    Private Sub TestSessionStore(workspace As String)
        Dim store As New SessionStore(workspace)

        Call store.EnsureRoot()
        Call Check("sessions folder", Directory.Exists(store.Root), store.Root)

        Dim meta As SessionMeta = store.Create("自检会话", SecurityPolicy.AskPermission)

        Call Check("session created", meta IsNot Nothing AndAlso Directory.Exists(store.GetFolder(meta.Id)), meta.Id)

        meta.MessageCount = 7
        Call store.SaveMeta(meta)

        Dim loaded As SessionMeta = store.Read(meta.Id)

        Call Check("session meta roundtrip", loaded IsNot Nothing AndAlso loaded.MessageCount = 7, $"{loaded?.Title}")
        Call Check("session listed", store.List().Any(Function(item) item.Id = meta.Id), store.List().Count & " sessions")
        Call Check("messages path inside session", store.MessagesFile(meta.Id).StartsWith(store.GetFolder(meta.Id), StringComparison.OrdinalIgnoreCase), store.MessagesFile(meta.Id))

        Dim renamed As SessionMeta = store.Rename(meta.Id, "重命名后的会话")
        Call Check("session renamed", renamed IsNot Nothing AndAlso renamed.Title = "重命名后的会话", renamed?.Title)

        Call Check("session deleted", store.Delete(meta.Id), "moved to .trash")
        Call Check("session folder gone", Not Directory.Exists(store.GetFolder(meta.Id)), store.GetFolder(meta.Id))
    End Sub

    ' ========================================================================
    ' 4. 工具日志读取
    ' ========================================================================

    Private Sub TestToolLogs(workspace As String)
        Dim runId As String = "selftest-run"
        Dim folder As String = IO.Path.Combine(IO.Path.Combine(IO.Path.Combine(workspace, Sandbox.ArtifactFolder), ToolCallLogReader.ToolCallsFolder), runId)

        Call Directory.CreateDirectory(IO.Path.Combine(folder, "payloads"))

        Dim records As New JsonArray()

        Call records.Add(BridgeProtocol.J(
            "seq", 1,
            "id", "a1",
            "sessionId", runId,
            "timestampLocal", DateTimeOffset.Now.ToString("o"),
            "tool", "list_skills",
            "source", "skill",
            "status", "ok",
            "durationMs", 12.5,
            "arguments", New JsonObject(),
            "result", "[]",
            "resultLength", 2))

        Call records.Add(BridgeProtocol.J(
            "seq", 2,
            "id", "a2",
            "sessionId", runId,
            "timestampLocal", DateTimeOffset.Now.ToString("o"),
            "tool", "execute_skill_script",
            "source", "skill",
            "status", "denied",
            "durationMs", 3.1,
            "arguments", BridgeProtocol.J("skill_name", "workspace-inventory", "script_name", "scripts/inventory.ps1"),
            "result", "Error: permission denied by the user",
            "resultLength", 38,
            "resultPayloadFile", "payloads/0002-test.txt"))

        Call File.WriteAllText(IO.Path.Combine(folder, "tool-calls.json"),
                               records.ToJsonString(BridgeProtocol.JsonOptions), New UTF8Encoding(False))

        Dim permissions As New JsonArray()

        Call permissions.Add(BridgeProtocol.J(
            "seq", 1,
            "sessionId", runId,
            "operation", "Execute",
            "target", "F:\demo\scripts\inventory.ps1",
            "insideWorkspace", False,
            "granted", False,
            "reason", "the host denied the request"))

        Call File.WriteAllText(IO.Path.Combine(folder, "permissions.json"),
                               permissions.ToJsonString(BridgeProtocol.JsonOptions), New UTF8Encoding(False))

        Call File.WriteAllText(IO.Path.Combine(folder, "session.json"),
                               BridgeProtocol.J("sessionId", runId, "totalCalls", 2, "securityPolicy", "AskPermission").ToJsonString(BridgeProtocol.JsonOptions),
                               New UTF8Encoding(False))

        Call File.WriteAllText(IO.Path.Combine(folder, "payloads", "0002-test.txt"),
                               "完整的工具结果文本", New UTF8Encoding(False))

        Dim reader As New ToolCallLogReader(workspace)
        Dim sessions As JsonArray = reader.Sessions()

        Call Check("tool log session discovered",
                   sessions.Any(Function(item) item("sessionId").ToString() = runId),
                   sessions.Count & " sessions")

        Dim page As JsonObject = reader.Records(runId, 0, 100)

        Call Check("tool log record count", page IsNot Nothing AndAlso page("total").ToString() = "2", page("total").ToString())

        Dim filtered As JsonObject = reader.Records(runId, 0, 100, "list_skills")

        Call Check("tool log filter by tool", filtered IsNot Nothing AndAlso filtered("total").ToString() = "1", filtered("total").ToString())

        Dim denied As JsonObject = reader.Records(runId, 0, 100, Nothing, "denied")

        Call Check("tool log filter by status", denied IsNot Nothing AndAlso denied("total").ToString() = "1", denied("total").ToString())

        Dim detailRecord As JsonObject = reader.Record(runId, 2)

        Call Check("tool log record detail", detailRecord IsNot Nothing AndAlso detailRecord("status").ToString() = "denied", detailRecord?.ToJsonString())

        Dim payload As JsonObject = reader.Payload(runId, "payloads/0002-test.txt")

        Call Check("payload slice readable", payload IsNot Nothing AndAlso payload("text").ToString().Contains("工具结果"), payload?.ToJsonString())

        Dim raw As JsonObject = reader.Raw(runId, "tool-calls.json")

        Call Check("raw json readable", raw IsNot Nothing AndAlso raw("text").ToString().Contains("list_skills"), "tool-calls.json")

        Dim open As JsonObject = reader.Open(runId)

        Call Check("session opened with permissions", open IsNot Nothing AndAlso open("permissions").AsArray().Count = 1, "permissions")
    End Sub

    ' ========================================================================
    ' 5. 沙盒授权
    ' ========================================================================

    Private Sub TestSandbox(workspace As String)
        Dim inside As String = IO.Path.Combine(workspace, "notes.txt")
        Dim outside As String = IO.Path.Combine(IO.Path.GetTempPath(), "harness-outside.txt")

        Dim readonlySandbox As New Sandbox(workspace, SecurityPolicy.[Readonly])

        Call Check("readonly allows workspace read", readonlySandbox.Authorize(SandboxOperation.Read, inside, True) Is Nothing, "Read")
        Call Check("readonly denies workspace write", readonlySandbox.Authorize(SandboxOperation.Write, inside, True) IsNot Nothing, "Write")
        Call Check("readonly denies outside read", readonlySandbox.Authorize(SandboxOperation.Read, outside, False) IsNot Nothing, "outside")

        Dim full As New Sandbox(workspace, SecurityPolicy.FullControls)

        Call Check("full control allows write", full.Authorize(SandboxOperation.Write, inside, True) Is Nothing, "Write")
        Call Check("full control allows outside", full.Authorize(SandboxOperation.Execute, outside, False) Is Nothing, "Execute")

        Dim ask As New Sandbox(workspace, SecurityPolicy.AskPermission)

        ' 没有宿主订阅 RequestPermission 时，事件不会触发，PermissionGranted 保持 False → 拒绝
        Call Check("ask permission allows inside read", ask.Authorize(SandboxOperation.Read, inside, True) Is Nothing, "Read")
        Call Check("ask permission denies without host", ask.Authorize(SandboxOperation.Write, inside, True) IsNot Nothing, "Write")

        Dim resolved As String = Nothing

        Call Check("path resolution inside workspace",
                   ask.ResolveAndAuthorize("notes.txt", SandboxOperation.Read, resolved) Is Nothing AndAlso
                   resolved.Equals(inside, StringComparison.OrdinalIgnoreCase),
                   resolved)

        Call Check("path traversal rejected",
                   ask.ResolveAndAuthorize("..\..\windows\system32\drivers\etc\hosts", SandboxOperation.Read, resolved) IsNot Nothing,
                   resolved)

        ' 授权请求在页面未就绪时必须立刻拒绝，而不是把工具线程挂住
        Dim broker As New PermissionBroker(AddressOf IgnorePush, Function() False)
        Dim stopwatch As Stopwatch = Stopwatch.StartNew()
        Dim decision As String = broker.Ask(New PermissionEventArg With {
            .Operation = SandboxOperation.Execute,
            .Target = inside
        })
        stopwatch.Stop()

        Call Check("permission broker fails fast when ui is not ready",
                   decision = "deny" AndAlso stopwatch.ElapsedMilliseconds < 1000,
                   decision & " in " & stopwatch.ElapsedMilliseconds & " ms")

        Call readonlySandbox.CloseToolLog()
        Call full.CloseToolLog()
        Call ask.CloseToolLog()
    End Sub

    ' ========================================================================
    ' 6. LLM 往返
    ' ========================================================================

    Private Sub TestLlmRoundTrip(ByRef config As LLMConfig, ByRef configFile As String, workspace As String, explicitFile As String)
        Dim store As New LlmConfigStore()

        ' --llm 给了路径就严格用它（默认的 ActiveFile 会优先 AthenaDesktop 那份）
        configFile = If(String.IsNullOrWhiteSpace(explicitFile), store.ActiveFile, IO.Path.GetFullPath(explicitFile))

        Call Check("llm.ini exists", File.Exists(configFile), configFile)

        If File.Exists(configFile) Then
            config = LLMConfig.Load(configFile)
        Else
            config = store.Load()
        End If

        Call Check("llm.ini has model", Not String.IsNullOrWhiteSpace(config.model), config.model)
        Call Check("llm.ini has provider", Not String.IsNullOrWhiteSpace(config.provider), config.provider)
        Call Check("llm.ini has api key", Not String.IsNullOrWhiteSpace(config.key), LlmConfigStore.Mask(config.key))

        Dim client As LLMClient = Nothing

        Try
            client = config.CreateLLm()

            Call Check("llm client created", client IsNot Nothing, config.model)
        Catch ex As Exception
            Call Check("llm client created", False, ex.Message)
            config = Nothing
            Return
        End Try

        If client Is Nothing Then
            config = Nothing
            Return
        End If

        Try
            client.system_message = "You are a connectivity probe. Answer with exactly one short line."
            client.maxRounds = 2

            Dim watch As Stopwatch = Stopwatch.StartNew()
            Dim task As Task(Of LLMsResponse) = System.Threading.Tasks.Task.Run(Function() client.Chat("Reply with exactly: HARNESS-OK"))
            Dim finished As Boolean = task.Wait(TimeSpan.FromSeconds(150))
            watch.Stop()

            Call Check("llm responds within 150s", finished, watch.Elapsed.TotalSeconds.ToString("F1") & " s")

            If finished AndAlso task.Result IsNot Nothing Then
                Dim output As String = If(task.Result.output, "")

                ' 模型有时会在词之间插入标点（"HARNESS---- OK"），因此只比较字母与数字
                Dim normalized As String = New String(output.ToUpperInvariant().Where(Function(c) Char.IsLetterOrDigit(c)).ToArray())

                Call Check("llm answered", Not String.IsNullOrWhiteSpace(output), Shorten(output))
                Call Check("llm followed the probe", normalized.Contains("HARNESSOK"), Shorten(output))
                Call Check("llm reported usage", task.Result.usage IsNot Nothing, "usage snapshot")

                Call Info($"模型 {config.model} 往返耗时 {watch.Elapsed.TotalSeconds:F1}s，输出 {output.Length} 字符")
            End If
        Catch ex As Exception
            Call Check("llm roundtrip", False, ex.GetType().Name & ": " & ex.Message)
        Finally
            Try
                client.Dispose()
            Catch
            End Try
        End Try
    End Sub

    ' ========================================================================
    ' 7. 端到端 Agent 回合
    ' ========================================================================

    Private Sub TestAgentTurn(config As LLMConfig, configFile As String, catalog As SkillCatalog, workspace As String)
        Dim store As New SessionStore(workspace)
        Dim meta As SessionMeta = store.Create("自检 Agent 回合", SecurityPolicy.FullControls)
        Dim broker As New PermissionBroker(AddressOf IgnorePush, Function() False)

        Dim session As New AgentSession(
            store,
            meta,
            SecurityPolicy.FullControls,
            config,
            configFile,
            catalog,
            AddressOf IgnorePush,
            broker)

        Try
            Call Check("agent runtime built", session.EnsureBuilt(), session.BuildError)

            If session.BuildError IsNot Nothing Then
                Return
            End If

            Dim prompt As String =
                "Use the workspace-inventory skill on the current workspace: " &
                "call list_skills, then load_skill('workspace-inventory'), then execute_skill_script for scripts/inventory.ps1. " &
                "Finally answer with one short sentence that states how many files the workspace contains."

            Dim watch As Stopwatch = Stopwatch.StartNew()
            Dim task As Task = session.SendAsync(prompt)
            Dim finished As Boolean = task.Wait(TimeSpan.FromSeconds(240))
            watch.Stop()

            Call Check("agent turn finished within 240s", finished, watch.Elapsed.TotalSeconds.ToString("F1") & " s")

            Dim transcript As JsonObject = session.Transcript(50)
            Dim messages As JsonArray = transcript("messages").AsArray()

            Call Check("agent produced messages", messages.Count > 0, messages.Count & " messages")

            Dim answer As String = ""

            For Each node As JsonNode In messages
                Dim item As JsonObject = TryCast(node, JsonObject)

                If item IsNot Nothing AndAlso item("role").ToString() = "assistant" Then
                    answer = item("content").ToString()
                End If
            Next

            Call Check("agent answered", Not String.IsNullOrWhiteSpace(answer), Shorten(answer))

            ' 工具调用是否落盘（这是“工具调用历史”视图的数据来源）
            Dim reader As New ToolCallLogReader(workspace)
            Dim callCount As Integer = 0
            Dim seen As New List(Of String)()

            For Each node As JsonNode In reader.Sessions()
                Dim item As JsonObject = TryCast(node, JsonObject)

                If item Is Nothing Then
                    Continue For
                End If

                Dim runId As String = item("sessionId").ToString()
                Dim calls As String = If(item.ContainsKey("totalCalls"), item("totalCalls").ToString(), "?")

                Call seen.Add(runId & "=" & calls)

                If meta.Runs IsNot Nothing AndAlso meta.Runs.Contains(runId) Then
                    callCount += CInt(If(calls = "?", "0", calls))
                End If
            Next

            Call Check("agent tool calls recorded", callCount > 0,
                       callCount & " calls; runs=[" & String.Join(",", If(meta.Runs, New List(Of String)())) & "]; seen=[" & String.Join(", ", seen) & "]")

            Dim turns As JsonObject = session.Stats()

            Call Info($"Agent 回合：{watch.Elapsed.TotalSeconds:F1}s，消息 {turns("messageCount")} 条，上下文 {turns("contextTokens")} tokens")
        Catch ex As Exception
            Call Check("agent turn", False, ex.GetType().Name & ": " & ex.Message)
        Finally
            Try
                Call session.Close()
            Catch
            End Try
        End Try
    End Sub

    ' ========================================================================
    ' 8. 技能创建（LLM 端到端）
    ' ========================================================================

    ''' <summary>
    ''' 让模型按 build-skills 的流程真的写一个新技能，然后验证它进了全局技能目录
    ''' 并且能被 <see cref="SkillManager"/> 完整解析；最后按真实删除链路清理。
    ''' </summary>
    Private Sub TestCreateSkill(config As LLMConfig, configFile As String, catalog As SkillCatalog, workspace As String)
        Dim skillName As String = "selftest-skill-" & DateTime.Now.ToString("HHmmss")
        Dim store As New SessionStore(workspace)
        Dim meta As SessionMeta = store.Create("自检技能创建", SecurityPolicy.FullControls)
        Dim broker As New PermissionBroker(AddressOf IgnorePush, Function() False)

        Dim session As New AgentSession(
            store,
            meta,
            SecurityPolicy.FullControls,
            config,
            configFile,
            catalog,
            AddressOf IgnorePush,
            broker)

        Try
            Call Check("create_skill runtime built", session.EnsureBuilt(), session.BuildError)

            If session.BuildError IsNot Nothing Then
                Return
            End If

            ' create_skill 只在新加的“创建技能”模式注册
            Call session.SetMode(WorkMode.SkillAuthoring)

            Call Check("create_skill session switched to authoring mode",
                       session.Mode = WorkMode.SkillAuthoring AndAlso String.IsNullOrEmpty(session.BuildError),
                       session.BuildError)

            If Not String.IsNullOrEmpty(session.BuildError) Then
                Return
            End If

            Dim prompt As String =
                "Create a new workbench skill by following the build-skills skill. " &
                "Call load_skill('build-skills') first and follow its execution flow. " &
                "Then call create_skill exactly once with skill_name='" & skillName & "', " &
                "a one line description saying that it lists the markdown files of the workspace and counts them, " &
                "and an execution flow of three numbered steps: list the markdown files, count them, report the count. " &
                "Do not ship any extra file. Finally answer with the skill name that create_skill reported."

            Dim watch As Stopwatch = Stopwatch.StartNew()
            Dim task As Task = session.SendAsync(prompt)
            Dim finished As Boolean = task.Wait(TimeSpan.FromSeconds(240))
            watch.Stop()

            Call Check("create_skill turn finished within 240s", finished, watch.Elapsed.TotalSeconds.ToString("F1") & " s")

            Dim transcript As JsonObject = session.Transcript(80)
            Dim messages As JsonArray = transcript("messages").AsArray()
            Dim called As Boolean = False

            For Each node As JsonNode In messages
                Dim item As JsonObject = TryCast(node, JsonObject)

                If item Is Nothing OrElse Not item.ContainsKey("toolCalls") Then
                    Continue For
                End If

                For Each callNode As JsonNode In item("toolCalls").AsArray()
                    If String.Equals(callNode("name").ToString(), "create_skill", StringComparison.OrdinalIgnoreCase) Then
                        called = True
                    End If
                Next
            Next

            Call Check("create_skill tool called", called, skillName)

            ' 重扫一遍：SkillToolHost 也会在成功后刷新，这里再确认一次结果已落盘
            Call catalog.Refresh()

            Dim created As SkillMetadata = catalog.Manager.GetMetadata(skillName)

            Call Check("created skill scanned", created IsNot Nothing, catalog.Root)
            Call Check("created skill folder exists",
                       Directory.Exists(IO.Path.Combine(catalog.Root, skillName)),
                       IO.Path.Combine(catalog.Root, skillName))

            If created IsNot Nothing Then
                Call Check("created skill has a description", Not String.IsNullOrWhiteSpace(created.Description), Shorten(created.Description))

                Dim definition As SkillDefinition = catalog.Manager.LoadFullSkill(skillName)

                Call Check("created skill parsed",
                           definition IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(definition.ExecutionFlow),
                           If(definition?.ExecutionFlow?.Length, 0) & " chars")
            End If

            ' 清理：走真实删除链路（移入 .trash），避免污染用户的技能目录
            Call Check("created skill removed", catalog.Delete(skillName), skillName)
        Catch ex As Exception
            Call Check("create_skill turn", False, ex.GetType().Name & ": " & ex.Message)
        Finally
            Try
                Call session.Close()
            Catch
            End Try
        End Try
    End Sub

    ' ========================================================================
    ' 9. 工作区文件浏览与产物
    ' ========================================================================

    ''' <summary>
    ''' 离线验证文件浏览的三块地基：资源路由的路径边界、目录树命令、回合产物的
    ''' 快照比对与落盘。
    ''' </summary>
    Private Sub TestWorkspaceFiles(workspace As String)
        Dim root As String = IO.Path.GetFullPath(workspace).TrimEnd(IO.Path.DirectorySeparatorChar, IO.Path.AltDirectorySeparatorChar)

        ' ---- 文件路由的路径边界 ----
        Dim full As String = Nothing

        Call Check("workspace file path accepted",
                   AppResourceServer.ResolveWorkspacePath(root, "README.md", full) Is Nothing AndAlso IO.File.Exists(full),
                   If(full, ""))

        Call Check("workspace file traversal rejected",
                   AppResourceServer.ResolveWorkspacePath(root, "..\..\windows\system32\drivers\etc\hosts", full) IsNot Nothing,
                   If(full, ""))

        Call Check("workspace file drive spec rejected",
                   AppResourceServer.ResolveWorkspacePath(root, "C:\windows\win.ini", full) IsNot Nothing,
                   If(full, ""))

        Call Check("workspace file artifact folder rejected",
                   AppResourceServer.ResolveWorkspacePath(root, Harness.Sandbox.ArtifactFolder & "\sessions", full) IsNot Nothing,
                   If(full, ""))

        ' ---- 目录树命令 ----
        Dim entries As JsonArray = ParseTree(WorkspaceCommands.ListFolder(root, "", 500))
        Dim names As List(Of String) = EntryNames(entries)

        Call Check("tree lists the markdown file", names.Contains("README.md"), String.Join(", ", names))
        Call Check("tree lists the data folder", names.Contains("data"), String.Join(", ", names))
        Call Check("tree hides the artifact folder",
                   Not names.Contains(Harness.Sandbox.ArtifactFolder), String.Join(", ", names))

        Dim subEntries As JsonArray = ParseTree(WorkspaceCommands.ListFolder(root, "data", 50))
        Call Check("tree lists a sub folder", EntryNames(subEntries).Contains("measurements.csv"),
                   String.Join(", ", EntryNames(subEntries)))

        Dim limited As JsonArray = ParseTree(WorkspaceCommands.ListFolder(root, "", 1))
        Call Check("tree honours the limit", limited.Count = 1, limited.Count.ToString())

        Call Check("tree rejects a climbing path",
                   WorkspaceCommands.ListFolder(root, "..", 10).Contains("""ok"":false"),
                   "traversal")

        ' ---- 回合快照差异 ----
        Dim before As Dictionary(Of String, WorkspaceSnapshot.FileStamp) = WorkspaceSnapshot.Capture(workspace)

        Call IO.File.WriteAllText(IO.Path.Combine(workspace, "artifact-added.md"), "# added" & vbCrLf)
        Call IO.File.WriteAllText(IO.Path.Combine(workspace, "notes.txt"), "changed content" & vbCrLf)
        Call IO.File.Delete(IO.Path.Combine(workspace, "README.md"))

        Dim after As Dictionary(Of String, WorkspaceSnapshot.FileStamp) = WorkspaceSnapshot.Capture(workspace)
        Dim change As WorkspaceSnapshot.WorkspaceChange = WorkspaceSnapshot.Diff(before, after)

        Call Check("snapshot detects an added file",
                   change.Added.Any(Function(f) f.Path = "artifact-added.md"),
                   String.Join(", ", change.Added.Select(Function(f) f.Path)))

        Call Check("snapshot detects a modified file",
                   change.Modified.Any(Function(f) f.Path = "notes.txt"),
                   String.Join(", ", change.Modified.Select(Function(f) f.Path)))

        Call Check("snapshot detects a deleted file",
                   change.Deleted.Any(Function(f) f.Path = "README.md"),
                   String.Join(", ", change.Deleted.Select(Function(f) f.Path)))

        Call Check("snapshot ignores the artifact folder",
                   Not after.Keys.Any(Function(key) key.StartsWith(Harness.Sandbox.ArtifactFolder, StringComparison.OrdinalIgnoreCase)),
                   after.Count.ToString() & " files")

        ' ---- 产物记录 ----
        Dim artifactsPath As String = IO.Path.Combine(workspace, Harness.Sandbox.ArtifactFolder, "sessions", "selftest-artifacts", "artifacts.json")

        If IO.File.Exists(artifactsPath) Then
            Call IO.File.Delete(artifactsPath)
        End If

        Dim turn As Integer = TurnArtifacts.Append(artifactsPath, NewArtifactRecord("r1"))
        Call Check("artifact record starts at turn 1", turn = 1, turn.ToString())

        Dim second As Integer = TurnArtifacts.Append(artifactsPath, NewArtifactRecord("r2"))
        Call Check("artifact record increments the turn", second = 2, second.ToString())

        Dim stored As JsonArray = TurnArtifacts.Load(artifactsPath)
        Call Check("artifact file round trips",
                   stored.Count = 2 AndAlso stored(0)("turn").GetValue(Of Integer)() = 1,
                   stored.Count.ToString() & " turns")

        For i As Integer = 3 To TurnArtifacts.MaxTurns + 5
            Call TurnArtifacts.Append(artifactsPath, NewArtifactRecord("r" & i))
        Next

        Dim trimmed As JsonArray = TurnArtifacts.Load(artifactsPath)
        Call Check("artifact history is capped", trimmed.Count = TurnArtifacts.MaxTurns,
                   trimmed.Count.ToString() & " turns")
    End Sub

    Private Function NewArtifactRecord(runId As String) As JsonObject
        Return BridgeProtocol.J(
            "at", DateTimeOffset.Now.ToString("o"),
            "runId", runId,
            "added", New JsonArray(),
            "modified", New JsonArray(),
            "deleted", New JsonArray())
    End Function

    Private Function ParseTree(listing As String) As JsonArray
        Dim envelope As JsonObject = TryCast(JsonNode.Parse(listing), JsonObject)

        If envelope Is Nothing Then
            Return New JsonArray()
        End If

        Dim data As JsonObject = TryCast(envelope("data"), JsonObject)

        If data Is Nothing Then
            Return New JsonArray()
        End If

        Return If(TryCast(data("entries"), JsonArray), New JsonArray())
    End Function

    Private Function EntryNames(entries As JsonArray) As List(Of String)
        Dim names As New List(Of String)()

        If entries Is Nothing Then
            Return names
        End If

        For Each node As JsonNode In entries
            Dim item As JsonObject = TryCast(node, JsonObject)

            If item IsNot Nothing AndAlso item.ContainsKey("name") Then
                Call names.Add(item("name").ToString())
            End If
        Next

        Return names
    End Function

    ''' <summary>
    ''' 解析 <c>--llm &lt;path&gt;</c> / <c>--llm=&lt;path&gt;</c>；没有时返回 Nothing 表示用自动定位。
    ''' </summary>
    Private Function ExplicitConfigPath() As String
        Dim args As String() = Environment.GetCommandLineArgs()
        Dim prefix As String = "--llm="

        For i As Integer = 0 To args.Length - 1
            Dim arg As String = args(i)

            If arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) Then
                Return arg.Substring(prefix.Length).Trim(""""c)
            End If

            If String.Equals(arg, "--llm", StringComparison.OrdinalIgnoreCase) AndAlso i + 1 < args.Length Then
                Return args(i + 1).Trim(""""c)
            End If
        Next

        Return Nothing
    End Function

    ' ========================================================================
    ' 辅助
    ' ========================================================================

    ''' <summary>为自检准备一个干净的临时工作区，并放几个文件让清单脚本有内容可统计。</summary>
    Private Function MakeScratchWorkspace() As String
        Dim root As String = IO.Path.Combine(IO.Path.GetTempPath(), "harness-selftest", DateTime.Now.ToString("HHmmss"))

        Call Directory.CreateDirectory(root)
        Call Directory.CreateDirectory(IO.Path.Combine(root, "data"))

        Call File.WriteAllText(IO.Path.Combine(root, "README.md"), "# selftest workspace" & vbCrLf, New UTF8Encoding(False))
        Call File.WriteAllText(IO.Path.Combine(root, "notes.txt"), "harness selftest notes" & vbCrLf, New UTF8Encoding(False))
        Call File.WriteAllText(IO.Path.Combine(root, "data", "measurements.csv"),
                               "id,value" & vbCrLf & "a,1" & vbCrLf & "b,2" & vbCrLf, New UTF8Encoding(False))

        Call WorkbenchContext.EnsureHarnessFolders(root)

        Return root
    End Function

    Private Sub Section(title As String)
        Call Console.WriteLine()
        Call Console.WriteLine("== " & title & " ==")
        Call _report.AppendLine("## " & title)
        Call _report.AppendLine()
    End Sub

    ' ========================================================================
    ' 10. 工具目录与启用集合
    ' ========================================================================

    Private Sub TestToolCatalog(workspace As String)
        Dim all As List(Of ToolDescriptor) = ToolCatalog.All()

        Call Check("tool catalog has entries", all.Count >= 20, all.Count & " tools")

        Dim names As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

        For Each item As ToolDescriptor In all
            Call Check("tool name is unique: " & item.Name, names.Add(item.Name), item.Name)
            Call Check("tool has description: " & item.Name, Not String.IsNullOrWhiteSpace(item.Summary), item.Name)
            Call Check("tool has category: " & item.Name, Not String.IsNullOrWhiteSpace(item.Category), item.Name)
        Next

        Dim readTool As ToolDescriptor = ToolCatalog.Find("read")

        Call Check("catalog finds read", readTool IsNot Nothing, Nothing)

        If readTool IsNot Nothing Then
            Call Check("read is a sandbox tool", readTool.Source = ToolCatalog.SourceSandbox, readTool.Source)
            Call Check("read is readonly safe", readTool.ReadonlySafe, Nothing)
            Call Check("read has parameters", readTool.Parameters.Count > 0, readTool.Parameters.Count & " params")
            Call Check("read file_path is required",
                       readTool.Parameters.Any(Function(p As ToolParameter) p.Name = "file_path" AndAlso p.Required),
                       Nothing)
        End If

        Call Check("create_skill appears once",
                   all.Where(Function(t As ToolDescriptor) t.Name = "create_skill").Count() = 1,
                   Nothing)
        Call Check("submit_plan is plan only", ToolCatalog.IsPlanTool("submit_plan"), Nothing)
        Call Check("work mode parse", WorkModes.Parse("Plan") = WorkMode.Plan, Nothing)
        Call Check("work mode parse fallback", WorkModes.Parse("nonsense") = WorkMode.Standard, Nothing)

        Dim settings As New ToolSettings(workspace)

        Call Check("default enables read", settings.IsEnabled("read"), Nothing)
        Call Check("default enables job_list", settings.IsEnabled("job_list"), Nothing)
        Call Check("default disables write", Not settings.IsEnabled("write"), Nothing)
        Call Check("default disables shell", Not settings.IsEnabled("shell"), Nothing)
        Call Check("default disables web_fetch", Not settings.IsEnabled("web_fetch"), Nothing)
        Call Check("tools.json written", IO.File.Exists(settings.Path), settings.Path)

        Call Check("enable write", settings.SetEnabled("write", True), Nothing)

        Dim reloaded As New ToolSettings(workspace)

        Call Check("enable write persists", reloaded.IsEnabled("write"), Nothing)

        Call settings.SetEnabled("write", False)

        Dim askSet As HashSet(Of String) = settings.EffectiveEnabled(WorkMode.Ask)

        Call Check("ask mode keeps read", askSet.Contains("read"), Nothing)
        Call Check("ask mode drops write", Not askSet.Contains("write"), Nothing)
        Call Check("ask mode drops ask_user_question", Not askSet.Contains("ask_user_question"), Nothing)
        Call Check("ask mode drops plan tools", Not askSet.Contains("submit_plan"), Nothing)

        Dim planSet As HashSet(Of String) = settings.EffectiveEnabled(WorkMode.Plan)

        Call Check("plan mode adds ask_user_question", planSet.Contains("ask_user_question"), Nothing)
        Call Check("plan mode adds submit_plan", planSet.Contains("submit_plan"), Nothing)

        Dim standardSet As HashSet(Of String) = settings.EffectiveEnabled(WorkMode.Standard)

        Call Check("standard mode hides plan tools", Not standardSet.Contains("submit_plan"), Nothing)
        Call Check("standard mode hides create_skill", Not standardSet.Contains("create_skill"), Nothing)
        Call Check("ask mode hides create_skill", Not askSet.Contains("create_skill"), Nothing)

        Dim authoringSet As HashSet(Of String) = settings.EffectiveEnabled(WorkMode.SkillAuthoring)

        Call Check("authoring mode keeps create_skill", authoringSet.Contains("create_skill"), Nothing)
        Call Check("authoring mode keeps list_skills", authoringSet.Contains("list_skills"), Nothing)
        Call Check("authoring mode keeps load_skill", authoringSet.Contains("load_skill"), Nothing)
        Call Check("authoring mode keeps read_skill_file", authoringSet.Contains("read_skill_file"), Nothing)
        Call Check("authoring mode drops execute_skill_script", Not authoringSet.Contains("execute_skill_script"), Nothing)
        Call Check("authoring mode drops sandbox tools",
                   Not authoringSet.Contains("read") AndAlso Not authoringSet.Contains("write"), Nothing)
        Call Check("authoring mode drops plan tools", Not authoringSet.Contains("submit_plan"), Nothing)

        Call Check("skill tools enabled by default", settings.SkillToolsEnabled, Nothing)
        Call Check("disable skill tools", settings.SetSkillToolsEnabled(False), Nothing)

        Dim disabledReload As New ToolSettings(workspace)

        Call Check("skill tool switch persists", Not disabledReload.SkillToolsEnabled, Nothing)
        Call Check("disabled skill tools drop list_skills",
                   Not disabledReload.EffectiveEnabled(WorkMode.Standard).Contains("list_skills"), Nothing)
        Call Check("disabled skill tools drop execute_skill_script",
                   Not disabledReload.EffectiveEnabled(WorkMode.Standard).Contains("execute_skill_script"), Nothing)
        Call Check("disabled skill tools drop create_skill",
                   Not disabledReload.EffectiveEnabled(WorkMode.SkillAuthoring).Contains("create_skill"), Nothing)

        Call settings.SetSkillToolsEnabled(True)
        Call Check("enable skill tools", settings.SkillToolsEnabled, Nothing)
    End Sub

    ' ========================================================================
    ' 11. 沙盒工具注册白名单
    ' ========================================================================

    Private Sub TestSandboxRegistration(workspace As String)
        Dim probe As String = IO.Path.Combine(workspace, "tool-probe.txt")

        Call IO.File.WriteAllText(probe, "line-1" & vbCrLf & "line-2", New UTF8Encoding(False))

        Dim client As New LLMClient(New OllamaProvider(), "selftest-model")
        Dim box As New Sandbox(workspace, SecurityPolicy.FullControls)

        Try
            Call box.RegisterTo(client, New String() {"read", "ls"})

            Dim names As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

            If client.tools IsNot Nothing Then
                For Each tool In client.tools
                    If tool IsNot Nothing AndAlso tool.function IsNot Nothing Then
                        Call names.Add(tool.function.name)
                    End If
                Next
            End If

            Call Check("whitelist registers read", names.Contains("read"), Nothing)
            Call Check("whitelist registers ls", names.Contains("ls"), Nothing)
            Call Check("whitelist skips write", Not names.Contains("write"), Nothing)
            Call Check("whitelist skips shell", Not names.Contains("shell"), Nothing)
            Call Check("whitelist schema count", names.Count = 2, names.Count & " tools")
        Finally
            Call box.CloseToolLog()
            Call box.CloseMcpServers()
            Call client.Dispose()
        End Try
    End Sub

    ' ========================================================================
    ' 12. 计划 / 待办 / 用量
    ' ========================================================================

    Private Sub TestPlanAndUsage()
        Dim todos As List(Of TodoItem) = PlanState.ParseTodos("[{""id"":""t1"",""title"":""read the file"",""status"":""done""}]")

        Call Check("parse todos", todos.Count = 1, Nothing)
        Call Check("todo status normalized", todos(0).Status = PlanState.TodoStatusDone, Nothing)
        Call Check("todo title kept", todos(0).Title = "read the file", Nothing)

        Dim state As New PlanState With {
            .Plan = "# plan",
            .Todos = todos,
            .Status = PlanState.PlanStatusApproved
        }

        Dim node As JsonObject = state.ToJson()

        Call Check("plan json has todos", node("todos") IsNot Nothing, Nothing)
        Call Check("plan completed count", state.CompletedCount() = 1, Nothing)
        Call Check("plan all completed", state.AllCompleted(), Nothing)

        Call Check("estimate tokens ascii", UsageTracker.EstimateTokens("hello world") > 0, Nothing)
        Call Check("estimate tokens cjk", UsageTracker.EstimateTokens("中文") = 2, Nothing)
        Call Check("estimate tokens empty", UsageTracker.EstimateTokens("") = 0, Nothing)
    End Sub

    ' ========================================================================
    ' 13. 会话装配与模式
    ' ========================================================================

    Private Sub TestAgentWiring(workspace As String, catalog As SkillCatalog)
        If catalog Is Nothing Then
            Call Check("agent wiring skipped", True, "the skill catalog is unavailable")

            Return
        End If

        Dim store As New SessionStore(workspace)
        Dim meta As SessionMeta = store.Create("selftest-wiring", SecurityPolicy.FullControls)
        Dim sink As Action(Of String, Object) =
            Sub(name As String, payload As Object)
                ' 无头自检不转发事件
            End Sub
        Dim broker As New PermissionBroker(sink, Function() False)
        Dim config As New LLMConfig With {.provider = "ollama", .model = "selftest-model"}
        Dim settings As New ToolSettings(workspace)
        Dim session As New AgentSession(store, meta, SecurityPolicy.FullControls, config, "selftest.ini", catalog,
                                        sink, broker, settings:=settings)

        Try
            Call Check("agent session builds", session.EnsureBuilt(), session.BuildError)

            If Not String.IsNullOrEmpty(session.BuildError) Then
                Return
            End If

            Dim names As String() = session.EffectiveToolNames()

            Call Check("standard session registers read", names.Contains("read"), Nothing)
            Call Check("standard session registers grep", names.Contains("grep"), Nothing)
            Call Check("standard session exposes ask_user_question", names.Contains("ask_user_question"), Nothing)
            Call Check("standard session hides shell by default", Not names.Contains("shell"), Nothing)
            Call Check("standard session hides plan tools", Not names.Contains("submit_plan"), Nothing)
            Call Check("standard session keeps skill tools", names.Contains("list_skills"), Nothing)
            Call Check("standard session drops create_skill", Not names.Contains("create_skill"), Nothing)

            Dim registered As HashSet(Of String) = RegisteredToolNames(session.Client)

            Call Check("standard client omits create_skill", Not registered.Contains("create_skill"), Nothing)

            Call Check("session summary reports tools", session.Stats()("toolsEnabled") IsNot Nothing, Nothing)

            Call session.SetMode(WorkMode.Plan)

            Call Check("plan session builds", String.IsNullOrEmpty(session.BuildError), session.BuildError)
            Call Check("plan session registers submit_plan", session.EffectiveToolNames().Contains("submit_plan"), Nothing)
            Call Check("plan session registers update_todos", session.EffectiveToolNames().Contains("update_todos"), Nothing)

            Call session.SetMode(WorkMode.Ask)

            Call Check("ask session builds", String.IsNullOrEmpty(session.BuildError), session.BuildError)
            Call Check("ask session is readonly", session.EffectiveSecurity = SecurityPolicy.[Readonly], session.EffectiveSecurity.ToString())
            Call Check("ask session keeps read", session.EffectiveToolNames().Contains("read"), Nothing)
            Call Check("ask session drops write", Not session.EffectiveToolNames().Contains("write"), Nothing)
            Call Check("ask session drops ask_user_question", Not session.EffectiveToolNames().Contains("ask_user_question"), Nothing)
            Call Check("ask session drops plan tools", Not session.EffectiveToolNames().Contains("submit_plan"), Nothing)

            Call session.SetMode(WorkMode.SkillAuthoring)

            Dim authoring As String() = session.EffectiveToolNames()
            Dim authoringClient As HashSet(Of String) = RegisteredToolNames(session.Client)

            Call Check("authoring session builds", String.IsNullOrEmpty(session.BuildError), session.BuildError)
            Call Check("authoring session keeps create_skill", authoring.Contains("create_skill"), Nothing)
            Call Check("authoring session keeps list_skills", authoring.Contains("list_skills"), Nothing)
            Call Check("authoring session drops execute_skill_script", Not authoring.Contains("execute_skill_script"), Nothing)
            Call Check("authoring session drops read", Not authoring.Contains("read"), Nothing)
            Call Check("authoring client registers create_skill", authoringClient.Contains("create_skill"), Nothing)
            Call Check("authoring client omits execute_skill_script", Not authoringClient.Contains("execute_skill_script"), Nothing)

            ' 工作区关闭技能工具：同一个 settings 实例，Rebuild 后客户端里不应再有任何技能函数
            Call settings.SetSkillToolsEnabled(False)
            Call session.Rebuild()

            Dim blocked As String() = session.EffectiveToolNames()
            Dim blockedClient As HashSet(Of String) = RegisteredToolNames(session.Client)

            Call Check("disabled workspace drops skill tools", Not blocked.Contains("list_skills"), Nothing)
            Call Check("disabled workspace omits skill functions", Not blockedClient.Contains("list_skills"), Nothing)
            Call Check("disabled workspace omits create_skill function", Not blockedClient.Contains("create_skill"), Nothing)

            Call settings.SetSkillToolsEnabled(True)
            Call session.Rebuild()
        Finally
            Call session.Close()
        End Try
    End Sub

    ''' <summary>真正注册到 LLM 客户端的函数名（用于验证注册过滤，而不只是 EffectiveEnabled）。</summary>
    Private Function RegisteredToolNames(client As LLMClient) As HashSet(Of String)
        Dim names As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

        If client IsNot Nothing AndAlso client.tools IsNot Nothing Then
            For Each tool In client.tools
                If tool IsNot Nothing AndAlso tool.[function] IsNot Nothing Then
                    Call names.Add(tool.[function].name)
                End If
            Next
        End If

        Return names
    End Function

    ' ========================================================================
    ' 14. 会话回放与思考链
    ' ========================================================================

    Private Sub TestConversationReplay(workspace As String, catalog As SkillCatalog)
        If catalog Is Nothing Then
            Call Check("conversation replay skipped", True, "the skill catalog is unavailable")

            Return
        End If

        Dim store As New SessionStore(workspace)
        Dim meta As SessionMeta = store.Create("selftest-replay", SecurityPolicy.FullControls)
        Dim sink As Action(Of String, Object) =
            Sub(name As String, payload As Object)
                ' 无头自检不转发事件
            End Sub
        Dim broker As New PermissionBroker(sink, Function() False)
        Dim config As New LLMConfig With {.provider = "ollama", .model = "selftest-model"}
        Dim longAnswer As String = New String("x"c, 12000)
        Dim reasoning As String = "先读目录，再合并章节。"

        Dim first As New AgentSession(store, meta, SecurityPolicy.FullControls, config, "selftest.ini", catalog, sink, broker)

        Try
            Call Check("replay session builds", first.EnsureBuilt(), first.BuildError)

            If Not String.IsNullOrEmpty(first.BuildError) Then
                Return
            End If

            Dim context As ChatContextMemory = first.Client.Context

            Call context.EnqueueAsync(New ChatMessage With {.Role = "user", .Content = "帮我整理文档"}).GetAwaiter().GetResult()
            Call context.EnqueueAsync(New ChatMessage With {
                .Role = "assistant",
                .Content = longAnswer,
                .Think = reasoning
            }).GetAwaiter().GetResult()

            Call CheckTranscript(first.Transcript(100), longAnswer.Length, reasoning)
        Finally
            Call first.Close()
        End Try

        ' 重新“启动”：从 messages.json 读回，验证 think 与完整回答都能回放
        Dim reloaded As New AgentSession(store, meta, SecurityPolicy.FullControls, config, "selftest.ini", catalog, sink, broker)

        Try
            Call Check("replay session reloads", reloaded.EnsureBuilt(), reloaded.BuildError)

            If String.IsNullOrEmpty(reloaded.BuildError) Then
                Call CheckTranscript(reloaded.Transcript(100), longAnswer.Length, reasoning)
            End If
        Finally
            Call reloaded.Close()
        End Try
    End Sub

    Private Sub CheckTranscript(transcript As JsonObject, expectedLength As Integer, expectedThink As String)
        Dim messages As JsonArray = TryCast(transcript("messages"), JsonArray)

        Call Check("transcript has two messages", messages IsNot Nothing AndAlso messages.Count = 2,
                   If(messages Is Nothing, "null", messages.Count & " messages"))

        If messages Is Nothing OrElse messages.Count < 2 Then
            Return
        End If

        Dim assistant As JsonObject = TryCast(messages(1), JsonObject)

        If assistant Is Nothing Then
            Return
        End If

        Dim contentNode As JsonNode = assistant("content")
        Dim thinkNode As JsonNode = assistant("think")
        Dim turnNode As JsonNode = assistant("turn")
        Dim truncatedNode As JsonNode = assistant("truncated")
        Dim content As String = If(contentNode Is Nothing, "", contentNode.GetValue(Of String)())
        Dim think As String = If(thinkNode Is Nothing, "", thinkNode.GetValue(Of String)())
        Dim turn As Integer = If(turnNode Is Nothing, 0, turnNode.GetValue(Of Integer)())
        Dim truncated As Boolean = If(truncatedNode Is Nothing, False, truncatedNode.GetValue(Of Boolean)())

        Call Check("assistant answer is complete", content.Length = expectedLength, content.Length & " chars")
        Call Check("assistant think is replayed", think = expectedThink, think)
        Call Check("assistant keeps its turn number", turn = 1, turn.ToString())
        Call Check("assistant is not marked truncated", Not truncated, truncated.ToString())
    End Sub

    ' ========================================================================
    ' 15. 标题与目录索引
    ' ========================================================================

    Private Sub TestSummaryIndex(workspace As String)
        Dim path As String = IO.Path.Combine(workspace, ".harness", "sessions", "selftest-turns", "turns.json")

        If IO.File.Exists(path) Then
            Call IO.File.Delete(path)
        End If

        Call TurnSummaries.Upsert(path, BridgeProtocol.J("turn", 2, "title", "第二"))
        Call TurnSummaries.Upsert(path, BridgeProtocol.J("turn", 1, "title", "第一"))
        Call TurnSummaries.Upsert(path, BridgeProtocol.J("turn", 2, "title", "第二改"))

        Dim turns As JsonArray = TurnSummaries.Load(path)

        Call Check("turn summaries upsert", turns.Count = 2, turns.Count & " turns")
        Call Check("turn summaries are sorted",
                   turns.Count = 2 AndAlso TurnSummaries.TurnOf(turns(0)) = 1 AndAlso TurnSummaries.TurnOf(turns(1)) = 2,
                   Nothing)
        Call Check("turn summary is overwritten",
                   turns.Count = 2 AndAlso turns(1)("title").GetValue(Of String)() = "第二改",
                   If(turns.Count = 2, turns(1)("title").GetValue(Of String)(), ""))

        Dim sanitized As String = LlmSummarizer.SanitizeTitle("```" & vbCrLf & "标题：整理文档" & vbCrLf & "```", 50)

        Call Check("sanitize strips fence and label", sanitized = "整理文档", sanitized)
        Call Check("sanitize clamps to the limit",
                   LlmSummarizer.SanitizeTitle(New String("字"c, 80), 30).Length = 30,
                   Nothing)
        Call Check("sanitize strips quotes",
                   LlmSummarizer.SanitizeTitle("""整理代码""", 30) = "整理代码",
                   LlmSummarizer.SanitizeTitle("""整理代码""", 30))

        Dim store As New SessionStore(workspace)
        Dim meta As SessionMeta = store.Create("selftest-title", SecurityPolicy.FullControls)
        Call store.Rename(meta.Id, "手工标题")

        Dim reread As SessionMeta = store.Read(meta.Id)

        Call Check("rename marks the title as user", reread IsNot Nothing AndAlso reread.TitleSource = "user",
                   If(reread Is Nothing, "null", reread.TitleSource))
    End Sub

    ' ========================================================================
    ' 16. 资源管理器右键菜单
    ' ========================================================================

    Private Sub TestExplorerIntegration(workspace As String)
        Dim exe As String = ExplorerContextMenu.CurrentExePath()
        Dim expected As String = """" & exe & """ --open ""%1"""

        Call Check("explorer command points at the exe",
                   exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase),
                   exe)
        Call Check("explorer command quotes the path",
                   ExplorerContextMenu.BuildCommand(exe, "%1") = expected,
                   ExplorerContextMenu.BuildCommand(exe, "%1"))

        If ExplorerContextMenu.IsRegistered() Then
            Call Check("explorer menu points at this exe", ExplorerContextMenu.IsCurrent(), ExplorerContextMenu.ReadCommand(ExplorerContextMenu.FolderKey))
        End If

        Dim full As String = IO.Path.GetFullPath(workspace)

        Call Check("command line finds --open target",
                   CommandLineOptions.FindOpenTarget(New String() {"HarnessDev.exe", "--open", workspace}) = full,
                   Nothing)
        Call Check("command line finds --open= target",
                   CommandLineOptions.FindOpenTarget(New String() {"HarnessDev.exe", "--open=" & workspace}) = full,
                   Nothing)
        Call Check("command line accepts a bare folder",
                   CommandLineOptions.FindOpenTarget(New String() {"HarnessDev.exe", workspace}) = full,
                   Nothing)
        Call Check("command line ignores diagnostic flags",
                   CommandLineOptions.FindOpenTarget(New String() {"HarnessDev.exe", "--selftest", "--quick"}) Is Nothing,
                   Nothing)

        Dim quoted As String = ChrW(34) & workspace & ChrW(34)

        Call Check("command line strips surrounding quotes",
                   CommandLineOptions.NormalizeTarget(quoted) = full,
                   quoted)
        Call Check("command line rejects a missing folder",
                   CommandLineOptions.NormalizeTarget(IO.Path.Combine(workspace, "does-not-exist")) Is Nothing,
                   Nothing)

        ' 注册表往返：已经注册过就保持用户现状，只验证状态可读
        If ExplorerContextMenu.IsRegistered() Then
            Call Check("explorer menu already registered", True, "left untouched")

            Return
        End If

        Dim errorMessage As String = Nothing

        Try
            errorMessage = ExplorerContextMenu.Register(exe)

            Call Check("explorer menu registers", errorMessage Is Nothing, If(errorMessage, ""))
            Call Check("explorer menu reports registered", ExplorerContextMenu.IsRegistered(), Nothing)
            Call Check("explorer menu points at this exe", ExplorerContextMenu.IsCurrent(), Nothing)
        Finally
            Call ExplorerContextMenu.Unregister()
        End Try

        Call Check("explorer menu unregisters", Not ExplorerContextMenu.IsRegistered(), Nothing)
    End Sub

    ''' <summary>
    ''' Git 支持：.gitignore 的 .harness 规则（只在已有文件上追加、幂等），
    ''' 以及真实 git init 之后的 status / log 读取。
    ''' </summary>
    Private Sub TestGit(workspace As String)
        Dim probe As String = IO.Path.Combine(workspace, "git-probe")

        Call Directory.CreateDirectory(probe)

        ' 没有 .gitignore 时不新建文件
        Dim created As Boolean = GitRepository.EnsureHarnessIgnored(probe)
        Call Check("gitignore is not created from scratch",
                   Not created AndAlso Not IO.File.Exists(IO.Path.Combine(probe, ".gitignore")),
                   probe)

        Dim ignore As String = IO.Path.Combine(probe, ".gitignore")

        Call IO.File.WriteAllText(ignore, "bin/" & vbCrLf & "obj/" & vbCrLf, New UTF8Encoding(False))

        Dim appended As Boolean = GitRepository.EnsureHarnessIgnored(probe)
        Dim text As String = IO.File.ReadAllText(ignore)

        Call Check("harness is appended to .gitignore",
                   appended AndAlso text.Contains(".harness/"),
                   text.Replace(vbCrLf, "|"))
        Call Check("gitignore keeps its existing rules",
                   text.Contains("bin/") AndAlso text.Contains("obj/"),
                   text.Replace(vbCrLf, "|"))

        Dim again As Boolean = GitRepository.EnsureHarnessIgnored(probe)
        Dim rules As Integer = IO.File.ReadAllLines(ignore).Count(
            Function(line As String) line.Trim().TrimEnd("/"c, "\"c) = ".harness")

        Call Check("gitignore update is idempotent",
                   Not again AndAlso rules = 1, $"{rules} rules")

        ' 已经手写了 .harness 规则时不再追加
        Call IO.File.WriteAllText(ignore, ".harness/" & vbLf & "bin/" & vbLf, New UTF8Encoding(False))

        Call Check("existing harness rule is respected",
                   Not GitRepository.EnsureHarnessIgnored(probe), ignore)

        ' 真正初始化一个仓库，验证仓库探测与空仓库的历史
        Dim init As GitResult = GitRunner.Run(probe, New String() {"init", "-q"})

        If Not init.Success Then
            Dim reason As String = If(init.Failure, init.ErrorText).Trim()

            Call Info("git 命令不可用，跳过仓库读取用例：" &
                      If(reason.Length <= 160, reason, reason.Substring(0, 160)))

            Return
        End If

        Dim status As JsonObject = GitRepository.Status(probe)

        Call Check("status detects an initialized repository",
                   BridgeProtocol.Bool(status, "repo"), status?.ToJsonString())

        Dim log As JsonObject = GitRepository.Log(probe, 10)
        Dim commits As JsonArray = TryCast(log("commits"), JsonArray)

        Call Check("empty repository has no commits",
                   commits IsNot Nothing AndAlso commits.Count = 0, log?.ToJsonString())

        Dim rejected As JsonObject = GitRepository.Commit(probe, "../../etc")

        Call Check("commit rejects a non-hash argument",
                   Not String.IsNullOrWhiteSpace(BridgeProtocol.Str(rejected, "error")),
                   rejected?.ToJsonString())

        ' 造一次真实提交，验证 log 与 commit 详情的解析
        Call IO.File.WriteAllText(IO.Path.Combine(probe, "hello.txt"), "hello" & vbCrLf, New UTF8Encoding(False))

        Call GitRunner.Run(probe, New String() {"add", "-A"})

        Dim commitRun As GitResult = GitRunner.Run(probe, New String() {
            "-c", "user.name=Harness SelfTest",
            "-c", "user.email=selftest@example.com",
            "-c", "commit.gpgsign=false",
            "commit", "-q", "-m", "selftest commit"
        })

        If Not commitRun.Success Then
            Call Info("无法创建测试提交，跳过详情用例：" & ShortenText(commitRun.ErrorText, 160))

            Return
        End If

        Dim history As JsonObject = GitRepository.Log(probe, 10)
        Dim historyCommits As JsonArray = TryCast(history("commits"), JsonArray)

        Call Check("log lists the new commit",
                   historyCommits IsNot Nothing AndAlso historyCommits.Count = 1,
                   history?.ToJsonString())

        If historyCommits Is Nothing OrElse historyCommits.Count = 0 Then
            Return
        End If

        Dim first As JsonObject = TryCast(historyCommits(0), JsonObject)
        Dim hash As String = BridgeProtocol.Str(first, "hash")
        Dim detail As JsonObject = GitRepository.Commit(probe, hash)
        Dim detailFiles As JsonArray = TryCast(detail("files"), JsonArray)
        Dim hasHello As Boolean = detailFiles IsNot Nothing AndAlso
                                  detailFiles.Any(Function(node As JsonNode)
                                                      Return node IsNot Nothing AndAlso
                                                             BridgeProtocol.Str(TryCast(node, JsonObject), "path") = "hello.txt"
                                                  End Function)

        Call Check("commit detail parses the changed file", hasHello, detail?.ToJsonString())

        Call Check("commit detail keeps the message",
                   BridgeProtocol.Str(detail, "message").Contains("selftest commit"),
                   detail?.ToJsonString())

        Dim diff As JsonObject = GitRepository.Diff(probe, hash, "hello.txt")
        Dim diffText As String = BridgeProtocol.Str(diff, "diff")

        Call Check("diff contains the added line",
                   diffText.Contains("+hello") AndAlso BridgeProtocol.Bool(diff, "exists"),
                   ShortenText(diffText, 200))

        Dim outside As JsonObject = GitRepository.Diff(probe, hash, "../outside.txt")

        Call Check("diff rejects a path outside the workspace",
                   Not String.IsNullOrWhiteSpace(BridgeProtocol.Str(outside, "error")),
                   outside?.ToJsonString())
    End Sub

    Private Function ShortenText(text As String, limit As Integer) As String
        Dim oneLine As String = If(text, "").Replace(vbCrLf, " ").Replace(vbLf, " ").Trim()

        Return If(oneLine.Length <= limit, oneLine, oneLine.Substring(0, limit))
    End Function

    ''' <summary>
    ''' JavaScript 脚本工具：JSDoc 解析、目录注册、schema 生成、参数默认值与执行。
    ''' </summary>
    Private Sub TestScriptTools(workspace As String, catalog As SkillCatalog)
        Dim folder As String = ScriptToolRegistry.FolderOf(workspace)

        Call Directory.CreateDirectory(folder)

        Dim scriptFile As String = IO.Path.Combine(folder, "selftest_echo.js")

        Call File.WriteAllText(scriptFile, "
/**
 * 回显一段文本。
 *
 * @param {string} text 要回显的文本。
 * @param {number} [times=1] 重复次数。
 */
function selftest_echo(text, times) {
    return text + ' x' + times;
}
", New UTF8Encoding(False))

        Dim luaFile As String = IO.Path.Combine(folder, "selftest_lua.lua")

        Call File.WriteAllText(luaFile, "
--- 回显一段文本（Lua 版）。
---
---@param text string 要回显的文本。
---@param times? number 重复次数。
---@return string
function selftest_lua_echo(text, times)
    return text .. ' x' .. (times or 1)
end

--- 返回一个表，验证 JSON 序列化。
function selftest_lua_table()
    return { name = 'x', items = {1, 2, 3}, ok = true }
end
", New UTF8Encoding(False))

        Call ScriptToolRegistry.Refresh(workspace)

        Dim item As ToolDescriptor = ToolCatalog.Find("selftest_echo")

        Call Check("script tool appears in the catalog",
                   item IsNot Nothing AndAlso item.Source = ToolCatalog.SourceScript,
                   If(item Is Nothing, "null", item.Source & " / " & item.Category))
        Call Check("script tool parameters come from JSDoc",
                   item IsNot Nothing AndAlso item.Parameters.Count = 2 AndAlso
                   item.Parameters(0).Name = "text" AndAlso item.Parameters(0).Required AndAlso
                   item.Parameters(0).Type = "string" AndAlso
                   Not item.Parameters(1).Required AndAlso item.Parameters(1).DefaultValue = "1" AndAlso
                   item.Parameters(1).Type = "number",
                   If(item Is Nothing, "null", String.Join("; ", item.Parameters.Select(
                       Function(p As ToolParameter) $"{p.Name}/{p.Type}/req={p.Required}/def={If(p.DefaultValue, "")}"))))

        Dim settings As New ToolSettings(workspace)

        Call Check("script tool is registered for the model",
                   settings.EffectiveEnabled(WorkMode.Standard).Contains("selftest_echo"), Nothing)

        Dim tool As ScriptedTool = ScriptToolRegistry.Find("selftest_echo")
        Dim model As FunctionModel = ScriptToolRegistry.ModelFor(tool)

        Call Check("script tool schema keeps the JSDoc description",
                   model IsNot Nothing AndAlso model.description.Contains("回显") AndAlso
                   model.parameters.properties.ContainsKey("text") AndAlso
                   model.parameters.required.Contains("text"),
                   If(model Is Nothing, "null", model.description))

        ' 真正装配一个会话，确认真实注册进 LLM 客户端的函数清单里也有它
        If catalog IsNot Nothing Then
            Dim store As New SessionStore(workspace)
            Dim meta As SessionMeta = store.Create("selftest-script", SecurityPolicy.FullControls)
            Dim sink As Action(Of String, Object) = Sub(name As String, payload As Object)
                                                         ' 无头自检不转发事件
                                                     End Sub
            Dim broker As New PermissionBroker(sink, Function() False)
            Dim config As New LLMConfig With {.provider = "ollama", .model = "selftest-model"}
            Dim scriptSessionSettings As New ToolSettings(workspace)
            Dim session As New AgentSession(store, meta, SecurityPolicy.FullControls, config, "selftest.ini",
                                            catalog, sink, broker, settings:=scriptSessionSettings)

            Try
                Call Check("script tool session builds", session.EnsureBuilt(), session.BuildError)

                If String.IsNullOrEmpty(session.BuildError) Then
                    Dim registered As HashSet(Of String) = RegisteredToolNames(session.Client)

                    Call Check("script tool is registered on the llm client",
                               registered.Contains("selftest_echo") AndAlso registered.Contains("selftest_lua_echo"),
                               String.Join(", ", registered))
                End If
            Finally
                Try
                    session.Close()
                Catch
                End Try
            End Try
        End If

        Dim result As String = ScriptToolRuntime.Execute(
            tool, New Dictionary(Of String, String) From {{"text", "hi"}, {"times", "3"}}, workspace)

        Call Check("script tool runs with arguments", result = "hi x3", result)

        Dim fallback As String = ScriptToolRuntime.Execute(
            tool, New Dictionary(Of String, String) From {{"text", "hi"}}, workspace)

        Call Check("script tool uses the JSDoc default", fallback = "hi x1", fallback)

        Call Check("script syntax errors are reported",
                   ScriptToolLoader.CheckSyntax("function bad(") IsNot Nothing, Nothing)

        ' ---------------- Lua 工具 ----------------
        Dim luaTool As ScriptedTool = ScriptToolRegistry.Find("selftest_lua_echo")

        Call Check("lua tool appears with its language",
                   luaTool IsNot Nothing AndAlso luaTool.Language = ScriptLanguages.Lua AndAlso
                   luaTool.Parameters.Count = 2 AndAlso
                   luaTool.Parameters(0).Name = "text" AndAlso luaTool.Parameters(0).Required AndAlso
                   luaTool.Parameters(0).Type = "string" AndAlso
                   Not luaTool.Parameters(1).Required AndAlso luaTool.Parameters(1).Type = "number",
                   If(luaTool Is Nothing, "null", luaTool.Language & " / " & String.Join("; ", luaTool.Parameters.Select(
                       Function(p As ScriptedToolParameter) $"{p.Name}/{p.Type}/req={p.Required}"))))

        Dim luaResult As String = ScriptToolRuntime.Execute(
            luaTool, New Dictionary(Of String, String) From {{"text", "hi"}, {"times", "3"}}, workspace)

        Call Check("lua tool runs with arguments", luaResult = "hi x3", luaResult)

        Dim luaFallback As String = ScriptToolRuntime.Execute(
            luaTool, New Dictionary(Of String, String) From {{"text", "hi"}}, workspace)

        Call Check("lua tool treats a missing optional as nil", luaFallback = "hi x1", luaFallback)

        Dim luaTable As String = ScriptToolRuntime.Execute(
            ScriptToolRegistry.Find("selftest_lua_table"), New Dictionary(Of String, String), workspace)

        Call Check("lua table result is serialized as json",
                   luaTable.Contains("""items"":[1,2,3]") AndAlso luaTable.Contains("""ok"":true"),
                   luaTable)

        Call Check("lua syntax errors are reported",
                   ScriptToolLoader.CheckSyntax("function bad(", "draft.lua") IsNot Nothing, Nothing)

        ' 同名工具：后来的文件应被忽略并记录一条错误
        Dim duplicate As String = IO.Path.Combine(folder, "duplicate.js")

        Call File.WriteAllText(duplicate,
                               "/** 重名函数。 */" & vbCrLf & "function selftest_echo() { return 'dup'; }",
                               New UTF8Encoding(False))

        Dim parsed As ScriptToolParseResult = ScriptToolLoader.LoadFolder(folder)

        Call Check("duplicate script tool names are rejected",
                   parsed.Errors.Any(Function(message As String) message.Contains("重复")) AndAlso
                   parsed.Tools.Where(Function(entry As ScriptedTool) entry.Name = "selftest_echo").Count() = 1,
                   String.Join(" | ", parsed.Errors))

        ' 清理：不把测试脚本留在工作区里
        Try
            Call File.Delete(duplicate)
            Call File.Delete(scriptFile)
            Call File.Delete(luaFile)
        Catch
        End Try

        Call ScriptToolRegistry.Clear()
    End Sub

    ''' <summary>
    ''' LLM 运行参数：默认值、持久化、边界夹取与快照结构。
    ''' </summary>
    Private Sub TestAgentRuntimeSettings(workspace As String)
        Dim file As String = IO.Path.Combine(workspace, ".harness", "agent.json")

        If IO.File.Exists(file) Then
            Call IO.File.Delete(file)
        End If

        Dim settings As New AgentRuntimeSettings(workspace)

        Call Check("runtime settings fall back to defaults",
                   settings.Temperature = AgentRuntimeSettings.DefaultTemperature AndAlso
                   settings.MaxRounds = AgentRuntimeSettings.DefaultMaxRounds AndAlso
                   settings.MaxContextTokens = AgentRuntimeSettings.DefaultMaxContextTokens,
                   settings.ToJson().ToJsonString())

        Call settings.Update(0.8, 120, 64000)
        Call settings.Save()

        Dim reloaded As New AgentRuntimeSettings(workspace)

        Call Check("runtime settings persist",
                   reloaded.Temperature = 0.8 AndAlso
                   reloaded.MaxRounds = 120 AndAlso
                   reloaded.MaxContextTokens = 64000,
                   reloaded.ToJson().ToJsonString())

        Call Check("runtime settings are clamped",
                   AgentRuntimeSettings.ClampTemperature(9) = 2 AndAlso
                   AgentRuntimeSettings.ClampTemperature(-1) = 0 AndAlso
                   AgentRuntimeSettings.ClampRounds(0) = 1 AndAlso
                   AgentRuntimeSettings.ClampRounds(9999) = 500 AndAlso
                   AgentRuntimeSettings.ClampContext(1) = 4096 AndAlso
                   AgentRuntimeSettings.ClampContext(99999999) = 2000000,
                   "temperature 0..2 / rounds 1..500 / context 4096..2000000")

        Dim payload As JsonObject = settings.ToJson()

        Call Check("runtime settings payload exposes defaults and file",
                   BridgeProtocol.Str(payload, "file") = file AndAlso
                   payload("defaults") IsNot Nothing AndAlso
                   payload("limits") IsNot Nothing,
                   payload.ToJsonString())

        ' 恢复默认，避免把测试值留给后续用例
        Call settings.Update(AgentRuntimeSettings.DefaultTemperature,
                             AgentRuntimeSettings.DefaultMaxRounds,
                             AgentRuntimeSettings.DefaultMaxContextTokens)
        Call settings.Save()
    End Sub

    ''' <summary>跑一个小节；小节内部抛异常时记一条失败，而不是中断整份报告。</summary>
    Private Sub RunSection(title As String, action As Action)
        Call Section(title)

        Try
            Call action()
        Catch ex As Exception
            Call Check(title & " section", False, ex.GetType().Name & ": " & ex.Message)
        End Try
    End Sub

    Private Sub Check(name As String, condition As Boolean, detail As String)
        _checks += 1

        Dim ok As Boolean = DebugAudit.Test(condition, name)

        If Not ok Then
            _failures += 1
        End If

        Dim line As String = $"- [{(If(ok, "PASS", "FAIL"))}] {name} — {detail}"

        Call Console.WriteLine(line)
        Call _report.AppendLine(line)

        Call DebugAudit.Mark("check", New Dictionary(Of String, Object) From {
            {"name", name},
            {"passed", ok},
            {"detail", If(detail, "")}
        })
    End Sub

    Private Sub Info(message As String)
        Call Console.WriteLine("  · " & message)
        Call _report.AppendLine("- " & message)

        Call DebugAudit.Mark("info", message)
    End Sub

    ''' <summary>自检期间不向任何页面推事件（无头模式没有 WebView2）。</summary>
    Private Sub IgnorePush(name As String, payload As Object)
    End Sub

    Private Function Shorten(text As String, Optional limit As Integer = 160) As String
        If String.IsNullOrEmpty(text) Then
            Return ""
        End If

        Dim oneLine As String = text.Replace(vbCrLf, " ").Replace(vbLf, " ").Trim()

        If oneLine.Length <= limit Then
            Return oneLine
        End If

        Return oneLine.Substring(0, limit) & "…"
    End Function

End Module
