Option Infer On
''' <summary>
''' 一个会话的工作模式。
''' 
''' <list>
'''   <item><see cref="Standard"/> - 收到提示词后直接开工；只有目标含糊时才提问。</item>
'''   <item><see cref="Plan"/> - 先提问澄清意图，再提交计划与 todo 清单等待用户批准，批准后逐项执行。</item>
'''   <item><see cref="Ask"/> - 只读问答：只读取工作区内容回答问题，不写文件、不执行脚本。</item>
'''   <item><see cref="SkillAuthoring"/> - 创建技能：只调用技能相关工具，把工作步骤整理成可复用的技能包。</item>
''' </list>
''' </summary>
Public Enum WorkMode
    Standard
    Plan
    Ask
    SkillAuthoring
End Enum

''' <summary><see cref="WorkMode"/> 的文本转换（持久化与命令参数都用字符串）。</summary>
Public Module WorkModes

    ''' <summary>解析模式文本；无法识别时回退到 <see cref="WorkMode.Standard"/>。</summary>
    Public Function Parse(text As String) As WorkMode
        Dim value As WorkMode

        If Not String.IsNullOrWhiteSpace(text) AndAlso [Enum].TryParse(text.Trim(), True, value) Then
            Return value
        End If

        Return WorkMode.Standard
    End Function

    ''' <summary>规范化后的模式名（写进 <c>meta.json</c> 与命令参数）。</summary>
    Public Function ToText(mode As WorkMode) As String
        Return mode.ToString()
    End Function

    ''' <summary>界面标签。</summary>
    Public Function Label(mode As WorkMode) As String
        Select Case mode
            Case WorkMode.Plan
                Return "计划"
            Case WorkMode.Ask
                Return "问答"
            Case WorkMode.SkillAuthoring
                Return "创建技能"
            Case Else
                Return "标准"
        End Select
    End Function

    ''' <summary>模式的完整说明，供设置页与提示信息使用。</summary>
    Public Function Describe(mode As WorkMode) As String
        Select Case mode
            Case WorkMode.Plan
                Return "先提问确认意图，再给出工作计划与待办清单，等你批准后才开始执行。"
            Case WorkMode.Ask
                Return "只读问答：只读取工作区内的文件来回答，不写文件、不执行脚本。"
            Case WorkMode.SkillAuthoring
                Return "创建技能：只使用技能工具，把工作步骤整理成可复用的技能包；不改工作区文件、不执行脚本。"
            Case Else
                Return "直接按目标开工；只有当提示词含糊时才提几个问题确认方向。"
        End Select
    End Function

End Module
