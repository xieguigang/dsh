Option Infer On
Imports System.Reflection
Imports Harness
Imports Ollama
Imports Ollama.JSON.FunctionCall
Imports ScriptHost

''' <summary>工具函数的一个参数。</summary>
Public Class ToolParameter

    Public Property Name As String
    Public Property Type As String
    Public Property Description As String
    Public Property DefaultValue As String
    Public Property Required As Boolean

End Class

''' <summary>
''' 工具浏览器的数据模型：一个工具函数的名称、来源、分类、说明与参数表。
''' </summary>
Public Class ToolDescriptor

    ''' <summary>模型调用它时使用的名字。</summary>
    Public Property Name As String

    ''' <summary><c>sandbox</c> / <c>skill</c> / <c>workbench</c>。</summary>
    Public Property Source As String

    ''' <summary>界面分组：文件 / 执行 / 任务 / 交互 / 网络 / 技能 / 工作台。</summary>
    Public Property Category As String

    Public Property Summary As String

    ''' <summary>问答（只读）模式下是否仍然可用。</summary>
    Public Property ReadonlySafe As Boolean

    ''' <summary>是否可能改动工作区或执行代码（界面用来标红提示）。</summary>
    Public Property Destructive As Boolean

    ''' <summary>脚本来源的工具所对应的 .js 文件；其它来源为 Nothing。</summary>
    Public Property ScriptPath As String

    Public Property Parameters As New List(Of ToolParameter)()

End Class

''' <summary>
''' 工作台可用的全部工具函数目录。
''' 
''' 沙盒工具的描述与参数表直接从 <c>Harness</c> 程序集的工具类型上反射得到
''' （<see cref="CLRFunction.GetMetadata"/> 读的是工具方法上的 <c>&lt;Description&gt;</c> /
''' <c>&lt;Argument&gt;</c> 注解），因此这里只维护「名字 → 类型 → 分类 → 只读安全性」这张表，
''' 说明文字永远和目标程序集保持一致。
''' 
''' 技能工具与工作台自带的计划工具没有 CLR 方法可反射，直接读它们的
''' <see cref="FunctionModel"/>（与真正注册进 LLM 的是同一份 schema）。
''' </summary>
Public Module ToolCatalog

    Public Const SourceSandbox As String = "sandbox"
    Public Const SourceSkill As String = "skill"
    Public Const SourceWorkbench As String = "workbench"
    ''' <summary>用户用 JavaScript 写的自定义工具（ScriptHost）。</summary>
    Public Const SourceScript As String = "script"

    Public Const CategoryFiles As String = "文件"
    Public Const CategoryExecute As String = "执行"
    Public Const CategoryJobs As String = "任务"
    Public Const CategoryChat As String = "交互"
    Public Const CategoryWeb As String = "网络"
    Public Const CategorySkills As String = "技能"
    Public Const CategoryWorkbench As String = "工作台"
    Public Const CategoryScript As String = "脚本"

    ''' <summary>
    ''' 沙盒工具表。刻意不含 <c>create_skill</c>：它在 <c>Sandbox</c> 与技能宿主里各有一套实现，
    ''' 工作台统一使用技能宿主那一套（带日志、事件与技能重扫），因此这里不重复登记。
    ''' </summary>
    Private ReadOnly SandboxTable As (Name As String, Tool As Type, Category As String, ReadonlySafe As Boolean, Destructive As Boolean)() = {
        ("read", GetType(Harness.Tools.ReadTool), CategoryFiles, True, False),
        ("write", GetType(Harness.Tools.WriteTool), CategoryFiles, False, True),
        ("edit", GetType(Harness.Tools.EditTool), CategoryFiles, False, True),
        ("multi_edit", GetType(Harness.Tools.MultiEditTool), CategoryFiles, False, True),
        ("apply_patch", GetType(Harness.Tools.ApplyPatchTool), CategoryFiles, False, True),
        ("glob", GetType(Harness.Tools.GlobTool), CategoryFiles, True, False),
        ("grep", GetType(Harness.Tools.GrepTool), CategoryFiles, True, False),
        ("ls", GetType(Harness.Tools.LsTool), CategoryFiles, True, False),
        ("delete", GetType(Harness.Tools.DeleteTool), CategoryFiles, False, True),
        ("move", GetType(Harness.Tools.MoveTool), CategoryFiles, False, True),
        ("shell", GetType(Harness.Tools.ShellTool), CategoryExecute, False, True),
        ("ask_user_question", GetType(Harness.Tools.AskUserQuestionTool), CategoryChat, True, False),
        ("job_start", GetType(Harness.Tools.JobStartTool), CategoryJobs, False, True),
        ("job_kill", GetType(Harness.Tools.JobKillTool), CategoryJobs, False, True),
        ("job_list", GetType(Harness.Tools.JobListTool), CategoryJobs, True, False),
        ("job_output", GetType(Harness.Tools.JobOutputTool), CategoryJobs, True, False),
        ("search_web", GetType(Harness.Tools.Web.SearchWebTool), CategoryWeb, False, False),
        ("web_fetch", GetType(Harness.Tools.Web.WebFetchTool), CategoryWeb, False, False)
    }

    ''' <summary>默认禁用的工具：所有会写文件、执行命令或访问外网的沙盒工具。</summary>
    Private ReadOnly DefaultDisabledNames As String() = {
        "write", "edit", "multi_edit", "apply_patch", "delete", "move", "shell", "search_web", "web_fetch"
    }

    ''' <summary>问答（只读）模式下允许的工具。</summary>
    Private ReadOnly ReadonlyNames As String() = {
        "read", "ls", "glob", "grep",
        "list_skills", "load_skill", "read_skill_file"
    }

    ''' <summary>只在计划模式下注册的工作台工具。</summary>
    Private ReadOnly PlanOnlyNames As String() = {"submit_plan", "update_todos"}

    ''' <summary>
    ''' 创建技能模式允许的工具：只保留“看现有技能”和“写新技能”这几项，
    ''' 不包含脚本执行与任何沙盒工具，避免该模式退化成通用的代码执行入口。
    ''' </summary>
    Private ReadOnly SkillAuthoringNames As String() = {
        "list_skills", "load_skill", "read_skill_file", "create_skill"
    }

    ''' <summary>创建技能模式下允许的工具集合（副本，调用方可安全改写）。</summary>
    Public Function SkillAuthoringAllowed() As HashSet(Of String)
        Return New HashSet(Of String)(SkillAuthoringNames, StringComparer.OrdinalIgnoreCase)
    End Function

    Private ReadOnly _sync As New Object()
    Private _all As List(Of ToolDescriptor)

    ''' <summary>完整目录（缓存一次；描述由特性反射得到，不会随会话变化）。</summary>
    Public Function All() As List(Of ToolDescriptor)
        SyncLock _sync
            If _all Is Nothing Then
                _all = BuildAll()
            End If

            Return _all
        End SyncLock
    End Function

    ''' <summary>按名字查找；不存在时返回 Nothing。</summary>
    Public Function Find(name As String) As ToolDescriptor
        If String.IsNullOrWhiteSpace(name) Then
            Return Nothing
        End If

        Return All().FirstOrDefault(Function(item) String.Equals(item.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
    End Function

    ''' <summary>
    ''' 丢弃目录缓存。工作区脚本变动（新增 / 删除 / 保存）后调用，
    ''' 下一次 <see cref="All"/> 会重新合并脚本工具。
    ''' </summary>
    Public Sub Invalidate()
        SyncLock _sync
            _all = Nothing
        End SyncLock
    End Sub

    ''' <summary>默认禁用的工具名（写入 <c>.harness\tools.json</c>）。</summary>
    Public Function DefaultDisabled() As String()
        Return DefaultDisabledNames.ToArray()
    End Function

    ''' <summary>问答（只读）模式下可用的工具名。</summary>
    Public Function ReadonlyAllowed() As HashSet(Of String)
        Return New HashSet(Of String)(ReadonlyNames, StringComparer.OrdinalIgnoreCase)
    End Function

    ''' <summary>是否只在计划模式下注册的工作台工具。</summary>
    Public Function IsPlanTool(name As String) As Boolean
        Return PlanOnlyNames.Contains(name, StringComparer.OrdinalIgnoreCase)
    End Function

    ''' <summary>按分类分组，保持目录里稳定的顺序。</summary>
    Public Function Groups() As List(Of String)
        Dim order As String() = {CategoryFiles, CategoryExecute, CategoryJobs, CategoryChat, CategoryWeb, CategorySkills, CategoryWorkbench, CategoryScript}
        Dim result As New List(Of String)()

        For Each groupName As String In order
            If All().Any(Function(item) item.Category = groupName) Then
                Call result.Add(groupName)
            End If
        Next

        Return result
    End Function

    ' ========================================================================
    ' build
    ' ========================================================================

    Private Function BuildAll() As List(Of ToolDescriptor)
        Dim result As New List(Of ToolDescriptor)()

        For Each entry In SandboxTable
            Dim item As ToolDescriptor = FromType(entry.Name, entry.Tool)

            If item IsNot Nothing Then
                item.Source = SourceSandbox
                item.Category = entry.Category
                item.ReadonlySafe = entry.ReadonlySafe
                item.Destructive = entry.Destructive
                Call result.Add(item)
            End If
        Next

        For Each model In SkillToolHost.Models()
            Dim item As ToolDescriptor = FromModel(model, SourceSkill, CategorySkills,
                                                   readonlySafe:=model.name <> "create_skill" AndAlso model.name <> "execute_skill_script",
                                                   destructive:=model.name = "create_skill" OrElse model.name = "execute_skill_script")

            If item IsNot Nothing Then
                Call result.Add(item)
            End If
        Next

        For Each model In PlanTools.Models()
            Dim item As ToolDescriptor = FromModel(model, SourceWorkbench, CategoryWorkbench, True, False)

            If item IsNot Nothing Then
                Call result.Add(item)
            End If
        Next

        ' 用户自定义的 JavaScript 工具：说明与参数来自 JSDoc（脚本作者自己维护）
        For Each tool As ScriptedTool In ScriptToolRegistry.Snapshot()
            Call result.Add(FromScript(tool))
        Next

        Return result
    End Function

    ''' <summary>把脚本工具转成工具浏览器的条目。</summary>
    Private Function FromScript(tool As ScriptedTool) As ToolDescriptor
        Dim item As New ToolDescriptor With {
            .Name = tool.Name,
            .Source = SourceScript,
            .Category = CategoryScript,
            .Summary = tool.Description,
            .ReadonlySafe = False,
            .Destructive = True,
            .ScriptPath = tool.FilePath
        }

        For Each parameter As ScriptedToolParameter In tool.Parameters
            Call item.Parameters.Add(New ToolParameter With {
                .Name = parameter.Name,
                .Type = parameter.Type,
                .Description = parameter.Description,
                .DefaultValue = parameter.DefaultValue,
                .Required = parameter.Required
            })
        Next

        Return item
    End Function

    ''' <summary>从工具类型上的方法特性构造描述（与工具真正注册时使用的 schema 同源）。</summary>
    Private Function FromType(name As String, type As Type) As ToolDescriptor
        Dim handle As MethodInfo = CLRFunction.GetTarget(type, name).FirstOrDefault()

        If handle Is Nothing Then
            ' 工具方法改名或注解缺失：仍然保留条目，让界面能显示出来并提示重新构建
            Return New ToolDescriptor With {
                .Name = name,
                .Summary = "(this tool has no <Description> attribute and cannot be inspected)",
                .ReadonlySafe = False,
                .Destructive = True
            }
        End If

        Dim model As FunctionModel = CLRFunction.GetMetadata(handle)
        Dim item As ToolDescriptor = FromModel(model, SourceSandbox, CategoryFiles, False, True)
        Dim declared As ParameterInfo() = handle.GetParameters()

        Call OrderParameters(item, declared)

        Return item
    End Function

    Private Function FromModel(model As FunctionModel,
                               source As String,
                               category As String,
                               Optional readonlySafe As Boolean = False,
                               Optional destructive As Boolean = False) As ToolDescriptor
        If model Is Nothing Then
            Return Nothing
        End If

        Dim item As New ToolDescriptor With {
            .Name = model.name,
            .Source = source,
            .Category = category,
            .Summary = If(model.description, ""),
            .ReadonlySafe = readonlySafe,
            .Destructive = destructive
        }

        Dim properties As Dictionary(Of String, ParameterProperties) = Nothing
        Dim required As String() = New String() {}

        If model.parameters IsNot Nothing Then
            properties = model.parameters.properties
            required = If(model.parameters.required, New String() {})
        End If

        If properties IsNot Nothing Then
            For Each pair In properties
                Call item.Parameters.Add(New ToolParameter With {
                    .Name = pair.Key,
                    .Type = pair.Value.type,
                    .Description = If(pair.Value.description, ""),
                    .DefaultValue = pair.Value.[default],
                    .Required = required.Contains(pair.Key, StringComparer.Ordinal)
                })
            Next
        End If

        Return item
    End Function

    ''' <summary>按方法签名里的参数顺序重排，避免字典顺序在不同运行时不稳。</summary>
    Private Sub OrderParameters(item As ToolDescriptor, declared As ParameterInfo())
        If item Is Nothing OrElse declared Is Nothing OrElse declared.Length = 0 Then
            Return
        End If

        Dim ordered As New List(Of ToolParameter)()

        For Each parameter In declared
            Dim found As ToolParameter = item.Parameters.FirstOrDefault(
                Function(p) String.Equals(p.Name, parameter.Name, StringComparison.Ordinal))

            If found IsNot Nothing Then
                Call ordered.Add(found)
            End If
        Next

        For Each parameter In item.Parameters
            If Not ordered.Contains(parameter) Then
                Call ordered.Add(parameter)
            End If
        Next

        item.Parameters = ordered
    End Sub

End Module
