Imports System.Text
Imports Harness
Imports Harness.SkillSystem

''' <summary>
''' 构造工作台注入给模型的系统提示词。
''' 
''' 三个设计要点：
''' 
''' 1. **能力边界必须说清楚**：工作台只有四个技能工具，没有任何读写文件 / 执行命令 /
'''    联网的工具。模型如果按「通用编码助手」的直觉去调 <c>shell</c>、<c>read</c>，
'''    只会得到 "not registered" 的报错，凭空浪费一轮。
''' 2. **静态内容在前、动态内容在后**：模型服务端的 KV 前缀缓存按前缀命中，
'''    把稳定的规则放在前面、把工作区路径与技能清单放在后面，可以显著提高命中率。
''' 3. **沙盒语义要解释**：模型需要知道「被拒绝」是用户的决定，不是工具的 bug，
'''    应该换一种做法或如实告诉用户，而不是反复重试同一个调用。
''' </summary>
Public Module SystemPromptBuilder

    ''' <summary>构建完整系统提示词。</summary>
    ''' <param name="workspace">工作区绝对路径。</param>
    ''' <param name="security">当前沙盒档位。</param>
    ''' <param name="skills">已启用的技能（可为空）。</param>
    Public Function Build(workspace As String,
                          security As SecurityPolicy,
                          skills As IEnumerable(Of SkillMetadata)) As String

        Dim sb As New StringBuilder()
        Dim policy As String = DescribePolicy(security)

        Call sb.AppendLine("You are the assistant of Harness, a desktop LLM Agent workbench.")
        Call sb.AppendLine("You help the user get real work done inside one folder: their workspace.")
        Call sb.AppendLine()
        Call sb.AppendLine("## How this workbench is wired")
        Call sb.AppendLine("- The workbench ships NO built-in tools. There is no file reader, no shell, no web search tool.")
        Call sb.AppendLine("  Everything you can do comes from the skills installed in the workbench.")
        Call sb.AppendLine("- The only tools you have are:")
        Call sb.AppendLine("  * list_skills() - list installed and enabled skills")
        Call sb.AppendLine("  * load_skill(skill_name) - read the full instructions of one skill, plus the files and scripts it ships")
        Call sb.AppendLine("  * read_skill_file(skill_name, relative_path) - read one file a skill references")
        Call sb.AppendLine("  * execute_skill_script(skill_name, script_name, args, working_dir) - run one of the skill's scripts")
        Call sb.AppendLine("  * create_skill(skill_name, description, execution_flow, ...) - write a new skill package (SKILL.md plus")
        Call sb.AppendLine("    optional files) into the global skill folder, used when the user asks to turn a workflow into a skill")
        Call sb.AppendLine("- Never invent a tool name. If a capability is missing, say so and point the user at the skill panel.")
        Call sb.AppendLine("- Skills are progressive: call list_skills, then load_skill for the relevant one, then read the")
        Call sb.AppendLine("  individual files it references only when you actually need them. Do not dump whole skills into the answer.")
        Call sb.AppendLine()
        Call sb.AppendLine("## Sandbox and permissions")
        Call sb.AppendLine($"The current sandbox policy is '{security}'.")
        Call sb.AppendLine(policy)
        Call sb.AppendLine("- A refusal is a decision, not a bug. When an operation is denied, do not retry it blindly:")
        Call sb.AppendLine("  explain what you wanted to do and let the user decide.")
        Call sb.AppendLine()
        Call sb.AppendLine("## Working rules")
        Call sb.AppendLine("- Prefer doing the work with a skill over reasoning in the abstract.")
        Call sb.AppendLine("- Pass absolute paths when a script needs files; relative paths resolve against the workspace.")
        Call sb.AppendLine("- Skill scripts start in the workspace root, so their relative outputs land in the workspace.")
        Call sb.AppendLine("- Keep answers concise and concrete. Use Markdown: short headings, fenced code, tight lists.")
        Call sb.AppendLine("- Answer in the language the user writes in.")
        Call sb.AppendLine("- If something fails, report what failed and what you need, instead of pretending it worked.")
        Call sb.AppendLine()
        Call sb.AppendLine("## Environment")
        Call sb.AppendLine($"- Workspace (absolute): {workspace}")
        Call sb.AppendLine("- Platform: Windows. Scripts run through python / powershell / cmd / bash / node depending on extension.")
        Call sb.AppendLine("- Tool results that are very long are truncated; ask for a narrower slice when that happens.")

        Dim list As List(Of SkillMetadata) = If(skills Is Nothing, New List(Of SkillMetadata)(), skills.ToList())

        Call sb.AppendLine()
        Call sb.AppendLine("## Installed skills")

        If list.Count = 0 Then
            Call sb.AppendLine("(none installed or every skill is disabled - tell the user to import a skill in the Skills panel)")
        Else
            Call sb.AppendLine("Call load_skill before following one of these:")

            For Each meta In list
                Call sb.AppendLine(meta.ToSummaryLine(400))
            Next
        End If

        Call sb.AppendLine()
        Call sb.AppendLine("The skill folder is global: a skill written with create_skill is available to every later session,")
        Call sb.AppendLine("and list_skills already shows it in this turn once create_skill returns.")

        Return sb.ToString()
    End Function

    ''' <summary>把沙盒档位翻译成模型能理解的行为约束。</summary>
    Public Function DescribePolicy(security As SecurityPolicy) As String
        Select Case security
            Case SecurityPolicy.[Readonly]
                Return "- Read-only: reads inside the workspace are allowed, while any write or script execution is refused outright. " &
                       "Plan accordingly and tell the user when an operation needs a higher policy."

            Case SecurityPolicy.FullControls
                Return "- Full control: operations run without asking, but every call is still logged for review. " &
                       "Stay inside the workspace unless the user explicitly asks for something outside it."

            Case Else
                Return "- Ask permission: reads inside the workspace run silently; writes, script execution and anything outside " &
                       "the workspace raise a dialog the user answers. A request that times out counts as denied."
        End Select
    End Function

End Module
