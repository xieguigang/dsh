Option Infer On
Imports System.Text
Imports Harness
Imports Harness.SkillSystem

''' <summary>
''' 构造工作台注入给模型的系统提示词。
''' 
''' 四个设计要点：
''' 
''' 1. **能力边界必须说清楚**：提示词里列出的工具，就是这一轮请求里真正注册的工具
'''    （来自 <see cref="ToolSettings.EffectiveEnabled"/>）。模型不会去调用一个没列出的工具，
'''    也不会因为「有工具但没告诉它」而浪费一轮。
''' 2. **模式决定行为**：标准 / 计划 / 问答 / 创建技能四种模式各自一段工作守则，见
'''    <see cref="AppendModeRules"/>。
''' 3. **静态内容在前、动态内容在后**：模型服务端的 KV 前缀缓存按前缀命中，
'''    稳定的规则放前面、工作区路径与技能清单放后面。
''' 4. **沙盒语义要解释**：模型需要知道「被拒绝」是用户的决定，不是工具的 bug。
''' </summary>
Public Module SystemPromptBuilder

    ''' <summary>构建完整系统提示词。</summary>
    ''' <param name="workspace">工作区绝对路径。</param>
    ''' <param name="security">当前生效的沙盒档位（问答模式下已被强制为只读）。</param>
    ''' <param name="skills">已启用的技能（可为空）。</param>
    ''' <param name="mode">当前工作模式。</param>
    ''' <param name="tools">本轮真正注册给模型的工具名。</param>
    Public Function Build(workspace As String,
                          security As SecurityPolicy,
                          skills As IEnumerable(Of SkillMetadata),
                          mode As WorkMode,
                          tools As IEnumerable(Of String)) As String

        Dim sb As New StringBuilder()
        Dim policy As String = DescribePolicy(security)
        Dim enabled As New HashSet(Of String)(If(tools, Enumerable.Empty(Of String)()), StringComparer.OrdinalIgnoreCase)

        Call sb.AppendLine("You are the assistant of Harness, a desktop LLM Agent workbench.")
        Call sb.AppendLine("You help the user get real work done inside one folder: their workspace.")
        Call sb.AppendLine()
        Call sb.AppendLine("## How this workbench is wired")
        Call sb.AppendLine("- You act through tool calls. The tools listed below are exactly the ones installed in this session;")
        Call sb.AppendLine("  nothing else exists. Never invent a tool name, and never assume a capability you were not given.")
        Call sb.AppendLine("- A tool missing from this list is either disabled by the user or not applicable to the current mode.")
        Call sb.AppendLine("  If you need it, say so and point the user at the Tools panel; do not retry the same call.")

        Call AppendToolList(sb, enabled)

        Call sb.AppendLine()
        Call sb.AppendLine("## Sandbox and permissions")
        Call sb.AppendLine($"The current sandbox policy is '{security}'.")
        Call sb.AppendLine(policy)
        Call sb.AppendLine("- A refusal is a decision, not a bug. When an operation is denied, do not retry it blindly:")
        Call sb.AppendLine("  explain what you wanted to do and let the user decide.")
        Call sb.AppendLine()
        Call AppendModeRules(sb, mode)
        Call sb.AppendLine()
        Call sb.AppendLine("## Working rules")
        Call sb.AppendLine("- Read before you write: inspect the real files before changing them.")
        Call sb.AppendLine("- Keep answers concise and concrete. Use Markdown: short headings, fenced code, tight lists.")
        Call sb.AppendLine("- Answer in the language the user writes in.")
        Call sb.AppendLine("- If something fails, report what failed and what you need, instead of pretending it worked.")
        Call sb.AppendLine("- Tool results that are very long are truncated; ask for a narrower slice when that happens.")
        Call sb.AppendLine()

        Dim list As List(Of SkillMetadata) = If(skills Is Nothing, New List(Of SkillMetadata)(), skills.ToList())

        Call sb.AppendLine("## Environment")
        Call sb.AppendLine($"- Workspace (absolute): {workspace}")
        Call sb.AppendLine("- Paths resolve against the workspace: relative paths are relative to it, absolute paths are checked against it.")
        Call sb.AppendLine("- Platform: Windows. Scripts run through python / powershell / cmd / bash / node depending on extension.")
        Call sb.AppendLine()

        If enabled.Contains("list_skills") Then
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

            If enabled.Contains("create_skill") Then
                Call sb.AppendLine("The skill folder is global: a skill written with create_skill is available to every later session,")
                Call sb.AppendLine("and list_skills already shows it in this turn once create_skill returns.")
            End If
        End If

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

    ''' <summary>按分类列出本轮可用工具；一个工具都没有时明确说明。</summary>
    Private Sub AppendToolList(sb As StringBuilder, enabled As HashSet(Of String))
        Dim available As List(Of ToolDescriptor) = ToolCatalog.All().
            Where(Function(item) enabled.Contains(item.Name)).ToList()

        Call sb.AppendLine()

        If available.Count = 0 Then
            Call sb.AppendLine("- No tool is enabled in this workspace right now, so you can only answer from what you already know.")

            Return
        End If

        Call sb.AppendLine($"- {available.Count} tool(s) are available:")

        For Each category As String In ToolCatalog.Groups()
            Dim items As List(Of ToolDescriptor) = available.Where(Function(item) item.Category = category).ToList()

            If items.Count = 0 Then
                Continue For
            End If

            Call sb.AppendLine()
            Call sb.AppendLine($"### {category}")

            For Each item In items
                Dim parameters As String = String.Join(", ", item.Parameters.Select(
                    Function(p) If(p.Required, p.Name, p.Name & "?")))

                Call sb.AppendLine($"- {item.Name}({parameters}) - {FirstLine(item.Summary)}")
            Next
        Next
    End Sub

    ''' <summary>三种工作模式各自的工作守则。</summary>
    Private Sub AppendModeRules(sb As StringBuilder, mode As WorkMode)
        Call sb.AppendLine("## Work mode")

        Select Case mode
            Case WorkMode.Plan
                Call sb.AppendLine($"You are in **plan mode** ({WorkModes.Label(mode)}). Follow this order, do not skip steps:")
                Call sb.AppendLine("1. Clarify first. Call `ask_user_question` with up to 4 concrete questions (options when possible)")
                Call sb.AppendLine("   to pin down the goal, scope and constraints. Ask again only if an answer opened a new ambiguity.")
                Call sb.AppendLine("2. Write the plan. Call `submit_plan` with a Markdown plan and a todo list that covers every step.")
                Call sb.AppendLine("   The call blocks until the user approves. A rejection returns their feedback: revise and submit again.")
                Call sb.AppendLine("3. Execute only after approval. Work through the todo list in order, and call `update_todos` when an item")
                Call sb.AppendLine("   starts (in_progress) and when it finishes (completed).")
                Call sb.AppendLine("4. Do not start editing files before the plan is approved, and do not call submit_plan twice with identical content.")
                Call sb.AppendLine("5. When every todo is completed, report what changed and stop.")

        Case WorkMode.Ask
            Call sb.AppendLine($"You are in **read-only Q&A mode** ({WorkModes.Label(mode)}).")
            Call sb.AppendLine("- Inspect the workspace with the read-only tools (read / ls / glob / grep) before answering.")
            Call sb.AppendLine("- Never modify files, never run commands, never create skills. Writes are refused by the sandbox anyway.")
            Call sb.AppendLine("- Ground every claim in the files you actually read, and cite paths and line numbers.")
            Call sb.AppendLine("- If the answer needs a change to the workspace, describe the change instead of applying it.")

        Case WorkMode.SkillAuthoring
            Call sb.AppendLine($"You are in **skill authoring mode** ({WorkModes.Label(mode)}).")
            Call sb.AppendLine("- Do not modify workspace files and do not run scripts; your only job is to turn a workflow into a reusable skill package.")
            Call sb.AppendLine("- Inspect installed skills with `list_skills` / `load_skill` (and `read_skill_file` for references), then call `create_skill` exactly once.")
            Call sb.AppendLine("- Put the concrete, ordered steps into the execution flow, and state inputs, outputs and constraints explicitly.")
            Call sb.AppendLine("- If a skill tool is unavailable, ask the user to enable skill tools in the workspace settings; do not look for another execution path.")
            Call sb.AppendLine("- After `create_skill` succeeds, report the skill name and one trigger sentence; do not execute the new skill.")

        Case Else
                Call sb.AppendLine($"You are in **standard mode** ({WorkModes.Label(mode)}).")
                Call sb.AppendLine("- Start working immediately from what the user asked; do not ask for permission to begin.")
                Call sb.AppendLine("- Ask questions with `ask_user_question` only when the goal or the scope is genuinely ambiguous,")
                Call sb.AppendLine("  and then at most one round of up to 3 focused questions. Otherwise make a reasonable assumption,")
                Call sb.AppendLine("  state it in one line, and proceed.")
                Call sb.AppendLine("- Finish the task in this turn when you can; report what you did and what still needs a decision.")
        End Select
    End Sub

    Private Function FirstLine(text As String) As String
        If String.IsNullOrWhiteSpace(text) Then
            Return ""
        End If

        Dim line As String = text.Replace(vbCrLf, vbLf).Split(ControlChars.Lf)(0).Trim()

        If line.Length <= 220 Then
            Return line
        End If

        Return line.Substring(0, 220) & "…"
    End Function

End Module
