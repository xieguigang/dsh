Option Infer On
Imports System.IO
Imports System.Runtime.ExceptionServices
Imports System.Text
Imports System.Text.Json.Nodes
Imports Harness
Imports Harness.Logging
Imports Harness.SkillSystem
Imports Ollama
Imports Ollama.JSON.FunctionCall
Imports ScriptHost

''' <summary>
''' 工作台向模型暴露的**全部**工具 —— 只有五个，且都属于 SKILL 系统：
''' 
''' <list>
'''   <item><c>list_skills</c> - 列出已安装且启用的技能</item>
'''   <item><c>load_skill</c> - 加载某个技能的完整说明（Markdown 正文 + 资源清单）</item>
'''   <item><c>read_skill_file</c> - 按需读取技能引用的单个文件</item>
'''   <item><c>execute_skill_script</c> - 执行技能自带的脚本</item>
'''   <item><c>create_skill</c> - 把用户描述的工作步骤写成一个新的技能包</item>
''' </list>
''' 
''' 工作台刻意**不**调用 <see cref="Sandbox.RegisterTo"/>：那会把 read / write /
''' shell / grep 等 19 个内置工具一次性注册进来，违背「工作台不内置任何工具、能力全部由
''' 技能插件提供」的设计目标。唯一例外是 <c>create_skill</c>：它的实现放在
''' <see cref="Harness.Tools.CreateSkillTool"/> 里（连同一份属性化的 FunctionModel），
''' 因为「把工作步骤固化成技能」本身就是工作台的核心能力；这里仍然手写 schema，
''' 以便套上工作台自己的权限 / 事件 / 日志包装。
''' 
''' 每个工具的后端都经过两层包装：
''' 
''' 1. <see cref="ToolCallLogger.Wrap"/> —— 把参数、结果、耗时、状态写进
'''    <c>.harness\toolcalls\&lt;runId&gt;\tool-calls.json</c>，这是「工具调用历史」的数据源；
''' 2. <see cref="Watch"/> —— 再向页面推送一条 <c>tool.call</c> 事件，让对话里的工具卡片
'''    可以实时出现（历史视图仍然读磁盘日志，两者互不依赖）。
''' </summary>
Public Class SkillToolHost

    ReadOnly _sandbox As Sandbox
    ReadOnly _catalog As SkillCatalog
    ReadOnly _workspace As String
    ReadOnly _push As Action(Of String, Object)
    ReadOnly _runner As New ScriptRunner()
    ReadOnly _createSkill As Harness.Tools.CreateSkillTool

    Public Sub New(sandbox As Sandbox, catalog As SkillCatalog, push As Action(Of String, Object))
        If sandbox Is Nothing Then
            Throw New ArgumentNullException(NameOf(sandbox))
        End If
        If catalog Is Nothing Then
            Throw New ArgumentNullException(NameOf(catalog))
        End If

        _sandbox = sandbox
        _catalog = catalog
        _workspace = sandbox.Workspace
        _push = push

        ' 技能包一律写进全局技能目录，这样新建的技能对之后所有会话都可见
        _createSkill = New Harness.Tools.CreateSkillTool(sandbox, catalog.Root)
    End Sub

    ''' <summary>脚本执行的超时时间（毫秒），透传给 <see cref="ScriptRunner"/>。</summary>
    Public Property ScriptTimeoutMs As Integer
        Get
            Return _runner.TimeoutMs
        End Get
        Set(value As Integer)
            _runner.TimeoutMs = value
        End Set
    End Property

    ''' <summary>
    ''' 把技能工具注册到 LLM 客户端。
    ''' </summary>
    ''' <param name="allowed">
    ''' 当前模式 / 工作区允许注册的技能工具名；<c>Nothing</c> 表示全部注册。
    ''' 传入集合后，模型侧真正可调用的函数与系统提示词里的工具清单保持一致。
    ''' </param>
    Public Sub RegisterTo(client As LLMClient, Optional allowed As HashSet(Of String) = Nothing)
        If client Is Nothing Then
            Throw New ArgumentNullException(NameOf(client))
        End If

        Call RegisterOne(client, allowed, ListSkillsModel(), AddressOf ListSkills)
        Call RegisterOne(client, allowed, LoadSkillModel(), AddressOf LoadSkill)
        Call RegisterOne(client, allowed, ReadSkillFileModel(), AddressOf ReadSkillFile)
        Call RegisterOne(client, allowed, ExecuteScriptModel(), AddressOf ExecuteScript)
        Call RegisterOne(client, allowed, CreateSkillModel(), AddressOf CreateSkillAndRefresh)
    End Sub

    Private Sub RegisterOne(client As LLMClient,
                            allowed As HashSet(Of String),
                            model As FunctionModel,
                            backend As Func(Of FunctionCall, String))

        If allowed IsNot Nothing AndAlso Not allowed.Contains(model.name) Then
            Return
        End If

        Call AddTool(client, model, backend)
    End Sub

    ' ========================================================================
    ' tool schemas
    ' ========================================================================

    Public Shared Function ListSkillsModel() As FunctionModel
        Return New FunctionModel(
            "list_skills",
            "List every installed and enabled skill of this workbench. " &
            "A skill is the only way to gain extra capability here: the workbench itself ships no file, shell or web tools. " &
            "Returns a json array of { name, description, version, tags }.")
    End Function

    Public Shared Function LoadSkillModel() As FunctionModel
        Dim skillName As New ParameterProperties("skill_name", "The exact skill name as returned by list_skills.", TypeCode.String)

        Dim model As New FunctionModel(
            "load_skill",
            "Load the complete instruction document of one skill (Markdown body, execution flow, input/output spec, constraints) " &
            "together with the list of files and scripts the skill ships. " &
            "Call this before following a skill, and read the files it references with read_skill_file on demand.",
            skillName)

        model.parameters.required = New String() {"skill_name"}

        Return model
    End Function

    Public Shared Function ReadSkillFileModel() As FunctionModel
        Dim skillName As New ParameterProperties("skill_name", "The skill that references the file.", TypeCode.String)
        Dim relativePath As New ParameterProperties("relative_path",
            "The path exactly as written in the skill, e.g. 'references/spec.md' or 'scripts/run.py'.",
            TypeCode.String)

        Dim model As New FunctionModel(
            "read_skill_file",
            "Read one text file that belongs to a skill. Paths are resolved inside the skill package: a path escaping it is rejected. " &
            "Use it for documentation and small data samples, not for executing anything.",
            skillName, relativePath)

        model.parameters.required = New String() {"skill_name", "relative_path"}

        Return model
    End Function

    Public Shared Function ExecuteScriptModel() As FunctionModel
        Dim skillName As New ParameterProperties("skill_name", "The skill whose script should run.", TypeCode.String)
        Dim scriptName As New ParameterProperties("script_name",
            "The script path inside the skill folder, e.g. 'scripts/extract_text.py'.",
            TypeCode.String)
        Dim args As New ParameterProperties("args",
            "Optional command line forwarded to the script; it is split on whitespace like a shell would (quote a value to keep its spaces).",
            TypeCode.String)
        Dim workingDir As New ParameterProperties("working_dir",
            "Optional working directory for the child process, relative to the workspace or absolute inside it. " &
            "Defaults to the workspace root, so relative outputs land in the workspace.",
            TypeCode.String)

        Dim model As New FunctionModel(
            "execute_skill_script",
            "Run a Python / PowerShell / batch / bash / Node script that a skill ships. " &
            "The child process starts in the workspace (unless working_dir says otherwise) and receives " &
            "HARNESS_WORKSPACE, HARNESS_SKILL_NAME and HARNESS_SKILL_DIR in its environment. " &
            "Returns json { success, exitCode, stdout, stderr, workingDir }.",
            skillName, scriptName, args, workingDir)

        model.parameters.required = New String() {"skill_name", "script_name"}

        Return model
    End Function

    Public Shared Function CreateSkillModel() As FunctionModel
        Dim skillName As New ParameterProperties("skill_name",
            "The front matter name and the folder name: lower case ascii letters, digits, '-' and '.' only, e.g. 'weekly-csv-report'. It must not end with '-shared'.",
            TypeCode.String)
        Dim description As New ParameterProperties("description",
            "One factual line telling the router when this skill applies; it is the only signal the router sees, so name the user goals and the trigger words.",
            TypeCode.String)
        Dim executionFlow As New ParameterProperties("execution_flow",
            "Markdown body of the '## Execution Flow' section: numbered steps, each stating what it does, what it reads and what it produces.",
            TypeCode.String)
        Dim inputSpec As New ParameterProperties("input_spec",
            "Optional markdown body of the '## Input Specification' section.",
            TypeCode.String)
        Dim outputSpec As New ParameterProperties("output_spec",
            "Optional markdown body of the '## Output Specification' section.",
            TypeCode.String)
        Dim constraints As New ParameterProperties("constraints",
            "Optional markdown body of the '## Constraints' section.",
            TypeCode.String)
        Dim tags As New ParameterProperties("tags",
            "Optional comma separated tags, e.g. 'csv, reporting'.",
            TypeCode.String)
        Dim version As New ParameterProperties("version",
            "Optional version string written into the front matter. Defaults to 1.0.0.",
            TypeCode.String)
        Dim author As New ParameterProperties("author",
            "Optional author written into the front matter.",
            TypeCode.String)
        Dim files As New ParameterProperties("files",
            "Optional JSON array encoded as a string, each entry shaped {""path"":""references/usage.md"",""content"":""...""}. Text extensions only, at most 200 KB per file; paths may not escape the skill folder or overwrite SKILL.md.",
            TypeCode.String)
        Dim mode As New ParameterProperties("mode",
            "'create' (the default) refuses to touch an existing skill of the same name; 'replace' overwrites it after keeping a backup.",
            TypeCode.String)
        Dim sandboxPermissions As New ParameterProperties("sandbox_permissions",
            "The narrowest wider sandbox mode for a one-shot retry of the exact operation the sandbox just denied; the retry asks the user for approval. One of ""workspace-write"" (target inside the workspace) or ""danger-full-access"" (target outside it). Leave empty unless the sandbox denied the operation.",
            TypeCode.String)
        Dim justification As New ParameterProperties("justification",
            "Required with sandbox_permissions: one sentence for the user explaining why this exact write needs the wider access. Use the language of the user's current request.",
            TypeCode.String)

        Dim model As New FunctionModel(
            "create_skill",
            "Create a skill package (SKILL.md plus optional files) inside the global skill folder and verify that the skill system recognises it. " &
            "Use it when the user asks to turn a workflow into a reusable skill: the package becomes available to every later session. " &
            "Returns json { success, skill, folder, recognized, files, sections, warnings }. " &
            "The call is rolled back when the written package does not parse.",
            skillName, description, executionFlow, inputSpec, outputSpec, constraints,
            tags, version, author, files, mode, sandboxPermissions, justification)

        model.parameters.required = New String() {"skill_name", "description", "execution_flow"}

        Return model
    End Function

    ''' <summary>
    ''' 工作台向模型注册的**全部**技能工具 schema。
    ''' 
    ''' 与 <see cref="RegisterTo"/> 使用同一批工厂函数，因此工具浏览器展示的说明
    ''' 与真正发给模型的 schema 不可能出现偏差。
    ''' </summary>
    Public Shared Function Models() As FunctionModel()
        Return New FunctionModel() {
            ListSkillsModel(),
            LoadSkillModel(),
            ReadSkillFileModel(),
            ExecuteScriptModel(),
            CreateSkillModel()
        }
    End Function

    ' ========================================================================
    ' registration
    ' ========================================================================

    Private Sub AddTool(client As LLMClient, model As FunctionModel, backend As Func(Of FunctionCall, String))
        Dim name As String = model.name

        ' 先经过沙盒的工具日志（写盘 + 参数诊断），再套一层向页面推送的事件包装
        Dim logged As Func(Of FunctionCall, String) = _sandbox.ToolLog.Wrap(
            model,
            Harness.Logging.ToolLogText.SourceSkill,
            backend,
            originalName:=name)

        Dim watched As Func(Of FunctionCall, String) = Watch(name, logged)

        Call client.AddFunction(model, watched)
    End Sub

    ''' <summary>
    ''' 注册一个「工作台自带」的工具（例如计划模式的两个工具）。
    ''' 
    ''' 与技能工具走完全相同的两层包装（写入工具日志 + 向页面推送 <c>tool.call</c>），
    ''' 只是日志来源标成 <c>workbench</c>，便于在工具调用历史里区分。
    ''' </summary>
    Public Sub RegisterWorkbenchTool(client As LLMClient,
                                     model As FunctionModel,
                                     backend As Func(Of FunctionCall, String))
        If client Is Nothing Then
            Throw New ArgumentNullException(NameOf(client))
        End If
        If model Is Nothing Then
            Throw New ArgumentNullException(NameOf(model))
        End If

        Dim name As String = model.name

        Dim logged As Func(Of FunctionCall, String) = _sandbox.ToolLog.Wrap(
            model,
            "workbench",
            backend,
            originalName:=name)

        Dim watched As Func(Of FunctionCall, String) = Watch(name, logged)

        Call client.AddFunction(model, watched)
    End Sub

    ''' <summary>
    ''' 注册一个工作区里的 JavaScript 工具。
    ''' 
    ''' 与技能工具共用同一套包装（写工具日志 + 推 <c>tool.call</c>），
    ''' 日志来源标成 <c>script</c>；真正的执行交给 <see cref="ScriptToolRuntime"/>。
    ''' </summary>
    Public Sub RegisterScriptTool(client As LLMClient, model As FunctionModel, tool As ScriptedTool)
        If client Is Nothing Then
            Throw New ArgumentNullException(NameOf(client))
        End If

        If model Is Nothing OrElse tool Is Nothing Then
            Return
        End If

        Dim workspace As String = _workspace

        Dim backend As Func(Of FunctionCall, String) =
            Function([call] As FunctionCall) As String
                Dim arguments As Dictionary(Of String, String) = Nothing

                If [call] IsNot Nothing Then
                    arguments = [call].arguments
                End If

                Return ScriptToolRuntime.Execute(tool, arguments, workspace)
            End Function

        Dim logged As Func(Of FunctionCall, String) = _sandbox.ToolLog.Wrap(
            model,
            Harness.Logging.ToolLogText.SourceScript,
            backend,
            originalName:=model.name)

        Dim watched As Func(Of FunctionCall, String) = Watch(model.name, logged)

        Call client.AddFunction(model, watched)
    End Sub

    ''' <summary>
    ''' 事件包装：计时后向页面推一条 <c>tool.call</c>；异常照原样抛回，
    ''' 模型与工具日志看到的行为完全不变。
    ''' </summary>
    Private Function Watch(name As String, inner As Func(Of FunctionCall, String)) As Func(Of FunctionCall, String)
        Return Function([call] As FunctionCall) As String
                   Dim timer As Stopwatch = Stopwatch.StartNew()
                   Dim result As String = Nothing
                   Dim thrown As Exception = Nothing

                   Try
                       result = inner([call])
                   Catch ex As Exception
                       thrown = ex
                   End Try

                   timer.Stop()
                   Call PushToolCall(name, [call], result, thrown, timer.Elapsed.TotalMilliseconds)

                   If thrown IsNot Nothing Then
                       Call ExceptionDispatchInfo.Capture(thrown).Throw()
                   End If

                   Return result
               End Function
    End Function

    Private Sub PushToolCall(name As String, [call] As FunctionCall, result As String, thrown As Exception, elapsedMs As Double)
        If _push Is Nothing Then
            Return
        End If

        Try
            Dim arguments As New JsonObject()

            If [call] IsNot Nothing AndAlso [call].arguments IsNot Nothing Then
                For Each pair In [call].arguments
                    Call arguments.Add(pair.Key, JsonValue.Create(Shorten(pair.Value, 400)))
                Next
            End If

            Dim status As String = "ok"

            If thrown IsNot Nothing Then
                status = "failed"
            ElseIf IsDenial(result) Then
                status = "denied"
            ElseIf IsFailure(result) Then
                status = "error"
            End If

            Call _push(BridgeProtocol.EventToolCall, New With {
                .tool = name,
                .arguments = arguments,
                .status = status,
                .durationMs = Math.Round(elapsedMs, 1),
                .resultPreview = Shorten(result, 600),
                .resultLength = If(result, "").Length,
                .error = If(thrown Is Nothing, Nothing, thrown.Message)
            })
        Catch ex As Exception
            ' 推送失败不能影响工具调用本身
        End Try
    End Sub

    ' ========================================================================
    ' tool 1: list_skills
    ' ========================================================================

    Private Function ListSkills([call] As FunctionCall) As String
        Dim items As New JsonArray()

        For Each meta In _catalog.EnabledMetadata()
            Dim tags As New JsonArray()

            If meta.Tags IsNot Nothing Then
                For Each tag In meta.Tags
                    Call tags.Add(JsonValue.Create(tag))
                Next
            End If

            Call items.Add(BridgeProtocol.J(
                "name", meta.Name,
                "description", meta.Description,
                "version", meta.Version,
                "tags", tags))
        Next

        If items.Count = 0 Then
            Return BridgeProtocol.J(
                "skills", items,
                "hint", "no skill is installed or enabled; tell the user to import one in the Skills panel of the workbench").ToJsonString(BridgeProtocol.JsonOptions)
        End If

        Return items.ToJsonString(BridgeProtocol.JsonOptions)
    End Function

    ' ========================================================================
    ' tool 2: load_skill
    ' ========================================================================

    Private Function LoadSkill([call] As FunctionCall) As String
        Dim skillName As String = [call]!skill_name

        If String.IsNullOrWhiteSpace(skillName) Then
            Return "error: 'skill_name' is required"
        End If

        Dim meta As SkillMetadata = _catalog.Manager.GetMetadata(skillName)

        If meta Is Nothing Then
            Return $"error: the skill '{skillName}' is not installed. Call list_skills to see the available names."
        End If

        If Not _catalog.IsEnabled(meta.Name) Then
            Return $"error: the skill '{meta.Name}' is disabled by the user in the workbench skill panel."
        End If

        Dim definition As SkillDefinition

        Try
            definition = _catalog.Manager.LoadFullSkill(meta.Name)
        Catch ex As Exception
            Return $"error: the skill '{meta.Name}' could not be loaded: {ex.Message}"
        End Try

        If definition Is Nothing Then
            Return $"error: the skill '{meta.Name}' has no readable SKILL.md."
        End If

        Dim text As New StringBuilder()
        Dim files As List(Of SkillResource) = _catalog.Manager.EnumerateResources(meta.Name)

        Call text.AppendLine(definition.BuildPromptFragment())
        Call text.AppendLine()
        Call text.AppendLine("## Skill files")
        Call text.AppendLine("Read any of these on demand with read_skill_file(skill_name, relative_path):")

        Dim scripts As New List(Of SkillResource)()

        For Each file In files
            If file.Kind = SkillResource.ResourceKind.Script Then
                Call scripts.Add(file)
            Else
                Call text.AppendLine($"- {file.RelativePath} ({file.Kind}, {file.SizeBytes} bytes)")
            End If
        Next

        If scripts.Count > 0 Then
            Call text.AppendLine()
            Call text.AppendLine("## Executable scripts")
            Call text.AppendLine("Run one with execute_skill_script(skill_name, script_name, args):")

            For Each script In scripts.Take(60)
                Call text.AppendLine($"- {script.RelativePath}")
            Next
        End If

        Call text.AppendLine()
        Call text.AppendLine($"Skill folder: {meta.FolderPath}")
        Call text.AppendLine($"Workspace folder: {_workspace}")

        Return text.ToString()
    End Function

    ' ========================================================================
    ' tool 3: read_skill_file
    ' ========================================================================

    Private Function ReadSkillFile([call] As FunctionCall) As String
        Dim skillName As String = [call]!skill_name
        Dim relativePath As String = [call]!relative_path

        If String.IsNullOrWhiteSpace(skillName) OrElse String.IsNullOrWhiteSpace(relativePath) Then
            Return "error: both 'skill_name' and 'relative_path' are required"
        End If

        Dim meta As SkillMetadata = _catalog.Manager.GetMetadata(skillName)

        If meta Is Nothing Then
            Return $"error: the skill '{skillName}' is not installed"
        End If

        Dim resolved As String = _catalog.Manager.ResolveSkillRelativePath(Path.Combine(meta.FolderPath, "SKILL.md"), relativePath)

        If resolved Is Nothing Then
            Return $"error: '{relativePath}' escapes the skill package and is rejected"
        End If

        ' 技能包是用户显式安装的只读插件区：读取直接放行，但仍然写入权限日志以便审计。
        ' （工作区之外的**其它**路径不走这里，仍然按沙盒策略询问。）
        Try
            Call _sandbox.ToolLog.LogPermission("Read", resolved, Nothing, Nothing, True,
                                               "the skill plugin folder is a trusted read-only area of the workbench",
                                               False)
        Catch
        End Try

        Return _catalog.Manager.ReadSkillFile(meta.Name, relativePath)
    End Function

    ' ========================================================================
    ' tool 4: execute_skill_script
    ' ========================================================================

    Private Function ExecuteScript([call] As FunctionCall) As String
        Dim skillName As String = [call]!skill_name
        Dim scriptName As String = [call]!script_name
        Dim args As String = If([call] Is Nothing, Nothing, [call]!args)
        Dim requestedDir As String = [call]!working_dir

        If String.IsNullOrWhiteSpace(skillName) OrElse String.IsNullOrWhiteSpace(scriptName) Then
            Return "error: both 'skill_name' and 'script_name' are required"
        End If

        Dim meta As SkillMetadata = _catalog.Manager.GetMetadata(skillName)

        If meta Is Nothing Then
            Return $"error: the skill '{skillName}' is not installed"
        End If

        If Not _catalog.IsEnabled(meta.Name) Then
            Return $"error: the skill '{meta.Name}' is disabled by the user"
        End If

        Dim scriptPath As String = _catalog.Manager.ResolveSkillRelativePath(Path.Combine(meta.FolderPath, "SKILL.md"), scriptName)

        If scriptPath Is Nothing Then
            Return $"error: the script '{scriptName}' escapes the skill package and is rejected"
        End If

        If Not File.Exists(scriptPath) Then
            Return $"error: the script '{scriptName}' does not exist in the skill '{meta.Name}'"
        End If

        ' 执行脚本是唯一会真正运行代码的动作：任何档位都要按沙盒策略过一遍
        Dim denial As String = _sandbox.Authorize(SandboxOperation.Execute, scriptPath, False)

        If denial IsNot Nothing Then
            Return denial
        End If

        Dim workingDir As String = _workspace
        Dim dirNote As String = Nothing

        If Not String.IsNullOrWhiteSpace(requestedDir) Then
            Try
                Dim resolved As String = _sandbox.ResolvePath(requestedDir)

                If Not _sandbox.IsInsideWorkspace(resolved) Then
                    Return $"error: working_dir '{requestedDir}' is outside the workspace '{_workspace}'"
                End If

                Dim writeDenial As String = _sandbox.Authorize(SandboxOperation.Write, resolved, True)

                If writeDenial IsNot Nothing Then
                    Return writeDenial
                End If

                If Not Directory.Exists(resolved) Then
                    Call Directory.CreateDirectory(resolved)
                End If

                workingDir = resolved
            Catch ex As Exception
                Return $"error: cannot prepare working_dir '{requestedDir}': {ex.Message}"
            End Try
        End If

        Dim result As ScriptExecutionResult = _runner.Execute(
            scriptPath,
            workingDir,
            args,
            New Dictionary(Of String, String) From {
                {"HARNESS_WORKSPACE", _workspace},
                {"HARNESS_SKILL_NAME", meta.Name},
                {"HARNESS_SKILL_DIR", meta.FolderPath}
            })

        Dim payload As JsonObject = BridgeProtocol.J(
            "success", result.Success,
            "exitCode", result.ExitCode,
            "script", scriptPath,
            "workingDir", workingDir,
            "stdout", If(result.Stdout, ""),
            "stderr", If(result.Stderr, ""))

        If dirNote IsNot Nothing Then
            Call payload.Add("note", JsonValue.Create(dirNote))
        End If

        Return payload.ToJsonString(BridgeProtocol.JsonOptions)
    End Function

    ' ========================================================================
    ' tool 5: create_skill
    ' ========================================================================

    Private Function CreateSkillAndRefresh([call] As FunctionCall) As String
        Dim result As String = CreateSkill([call])

        ' 新技能已落盘：立刻重扫，让这一轮里的 list_skills / load_skill 就能看到它，
        ' 同时把最新清单推给技能面板
        If Not IsFailure(result) Then
            Try
                Call _catalog.Refresh()
                Call _push(BridgeProtocol.EventStatus, BridgeProtocol.J(
                    "reason", "skill.created",
                    "skills", _catalog.List()))
            Catch ex As Exception
                Call Console.Error.WriteLine($"[skill] 新建技能后重扫失败: {ex.Message}")
            End Try
        End If

        Return result
    End Function

    Private Function CreateSkill([call] As FunctionCall) As String
        If [call] Is Nothing OrElse [call].arguments Is Nothing Then
            Return "error: create_skill was called without arguments"
        End If

        Return _createSkill.create_skill(
            Arg([call], "skill_name"),
            Arg([call], "description"),
            Arg([call], "execution_flow"),
            input_spec:=Arg([call], "input_spec"),
            output_spec:=Arg([call], "output_spec"),
            constraints:=Arg([call], "constraints"),
            tags:=Arg([call], "tags"),
            version:=Arg([call], "version"),
            author:=Arg([call], "author"),
            files:=Arg([call], "files"),
            mode:=Arg([call], "mode"),
            sandbox_permissions:=Arg([call], "sandbox_permissions"),
            justification:=Arg([call], "justification"))
    End Function

    ''' <summary>
    ''' 读取一个可选参数：缺省时返回 Nothing，而不是走 <c>FunctionCall.Item</c>
    ''' （那个入口会为每个缺失的下标写一条 missing_index 诊断日志）。
    ''' </summary>
    Private Shared Function Arg([call] As FunctionCall, name As String) As String
        If [call] Is Nothing OrElse [call].arguments Is Nothing Then
            Return Nothing
        End If

        Dim value As String = Nothing

        If [call].arguments.TryGetValue(name, value) Then
            Return value
        End If

        Return Nothing
    End Function

    ' ========================================================================
    ' helpers
    ' ========================================================================

    Private Shared Function IsDenial(text As String) As Boolean
        If String.IsNullOrEmpty(text) Then
            Return False
        End If

        Dim lowered As String = text.ToLowerInvariant()

        Return lowered.Contains("permission denied") OrElse
               lowered.Contains("security policy") OrElse
               lowered.Contains("outside the sandbox") OrElse
               lowered.Contains("the user denied")
    End Function

    Private Shared Function IsFailure(text As String) As Boolean
        If String.IsNullOrEmpty(text) Then
            Return False
        End If

        Dim head As String = text.TrimStart()

        Return head.StartsWith("error", StringComparison.OrdinalIgnoreCase) OrElse
               head.StartsWith("{""error""", StringComparison.OrdinalIgnoreCase)
    End Function

    Private Shared Function Shorten(text As String, limit As Integer) As String
        If text Is Nothing Then
            Return Nothing
        End If

        If text.Length <= limit Then
            Return text
        End If

        Return text.Substring(0, limit) & $" … [+{text.Length - limit} chars]"
    End Function

End Class
