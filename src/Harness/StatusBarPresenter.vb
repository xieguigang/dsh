Imports System.Globalization
Imports System.Text
Imports System.Text.Json.Nodes
Imports System.Threading
Imports Ollama

''' <summary>
''' WinForms 状态栏呈现器：把宿主侧的运行态映射到 <c>StatusStrip1</c> 的四个标签，
''' 取代原先由页面 <c>footer.statusbar</c> 渲染的状态栏。
''' 
''' 数据只读，全部取自 <see cref="AgentSession.Stats"/>（与 <c>app.snapshot</c> 同一个来源），
''' 因此状态栏与页面显示的数字不会产生分歧。刷新由宿主的出站事件驱动
''' （<see cref="WebBridge.EventPushed"/>），不做轮询；同一帧内的多次请求会被合并。
''' 
''' 线程模型：事件可能来自生成线程，<see cref="RequestRefresh"/> 负责封送到 UI 线程；
''' 文本未变化时不赋值，避免 600ms 的用量 tick 让 Spring 标签反复重排。
''' </summary>
Public Class StatusBarPresenter

    ''' <summary>状态组内部的分隔符（与页面的 chip 间距等价）。</summary>
    Private Const Sep As String = "  │  "

    ReadOnly _context As WorkbenchContext
    ReadOnly _strip As StatusStrip
    ReadOnly _left As ToolStripStatusLabel
    ReadOnly _spring As ToolStripStatusLabel
    ReadOnly _workspace As ToolStripStatusLabel
    ReadOnly _traffic As ToolStripStatusLabel

    ''' <summary>页面已完成首屏导航：未完成前显示「正在连接…」。</summary>
    Dim _ready As Boolean
    ''' <summary>WebView2 进程 / 导航失败：显示「宿主未连接」。</summary>
    Dim _failed As Boolean

    ''' <summary>最近一次 llm.usage 给出的输出速度（tok/s）与它属于哪个会话。</summary>
    Dim _speed As Double
    Dim _speedEstimated As Boolean
    Dim _speedSession As String

    ''' <summary>刷新请求的合并标记（0 = 空闲，1 = 已排队）。</summary>
    Dim _pending As Integer

    Dim _leftText As String
    Dim _workspaceText As String
    Dim _trafficText As String
    Dim _leftTip As String
    Dim _workspaceTip As String
    Dim _trafficTip As String

    Public Sub New(context As WorkbenchContext,
                   strip As StatusStrip,
                   left As ToolStripStatusLabel,
                   spring As ToolStripStatusLabel,
                   workspace As ToolStripStatusLabel,
                   traffic As ToolStripStatusLabel)

        If strip Is Nothing Then
            Throw New ArgumentNullException(NameOf(strip))
        End If

        _context = context
        _strip = strip
        _left = left
        _spring = spring
        _workspace = workspace
        _traffic = traffic

        If _workspace IsNot Nothing Then
            AddHandler _workspace.Click, AddressOf OnWorkspaceClick
        End If
    End Sub

    ''' <summary>状态组标签的当前文字（供 <c>--smoke</c> 断言）。</summary>
    Public ReadOnly Property LeftText As String
        Get
            Return If(_left Is Nothing, "", _left.Text)
        End Get
    End Property

    ''' <summary>流量组标签的当前文字（供 <c>--smoke</c> 断言）。</summary>
    Public ReadOnly Property TrafficText As String
        Get
            Return If(_traffic Is Nothing, "", _traffic.Text)
        End Get
    End Property

    ''' <summary>页面首屏导航完成：从「正在连接…」切到真实状态。</summary>
    Public Sub MarkConnected()
        _ready = True
        _failed = False
        Call RequestRefresh()
    End Sub

    ''' <summary>WebView2 进程或导航失败：状态栏不再声称已连接。</summary>
    Public Sub MarkFailed()
        _failed = True
        Call RequestRefresh()
    End Sub

    ''' <summary>
    ''' 观察一条出站事件。只认会改变状态栏的几种，其余（尤其 <c>llm.delta</c>，
    ''' 每秒几十条）立即返回，不产生任何封送开销。
    ''' </summary>
    Public Sub Observe(name As String, payloadJson As String)
        Select Case name
            Case BridgeProtocol.EventLlmUsage
                Call CaptureUsage(payloadJson)
                Call RequestRefresh()

            Case BridgeProtocol.EventLlmState
                Dim stateNode As JsonObject = BridgeProtocol.Payload(payloadJson)

                If String.Equals(BridgeProtocol.Str(stateNode, "mode"), "begin", StringComparison.OrdinalIgnoreCase) Then
                    _speed = 0
                    _speedEstimated = False
                    _speedSession = Nothing
                End If

                Call RequestRefresh()

            Case BridgeProtocol.EventStatus, BridgeProtocol.EventToolCall, BridgeProtocol.EventSessionTitle
                Call RequestRefresh()
        End Select
    End Sub

    ''' <summary>合并同一帧内的多次刷新请求：只有第一次会排队，其余并进同一次刷新。</summary>
    Public Sub RequestRefresh()
        If _strip Is Nothing OrElse _strip.IsDisposed Then
            Return
        End If

        If Not _strip.IsHandleCreated Then
            ' 窗体还没创建句柄：等下一次刷新即可，不能从后台线程直接改控件
            Return
        End If

        If Not _strip.InvokeRequired Then
            Call Refresh()
            Return
        End If

        If Interlocked.Exchange(_pending, 1) = 0 Then
            Try
                Call _strip.BeginInvoke(New Action(AddressOf Refresh))
            Catch ex As Exception
                ' 句柄在封送过程中被销毁：丢掉这次刷新即可
                _pending = 0
            End Try
        End If
    End Sub

    ''' <summary>按当前运行态重算四个标签。必须在 UI 线程调用。</summary>
    Public Sub Refresh()
        _pending = 0

        If _strip Is Nothing OrElse _strip.IsDisposed Then
            Return
        End If

        Try
            Call Compose()
        Catch ex As Exception
            ' 状态栏是纯展示层：任何意外都不能打断输入与生成
            Call Console.Error.WriteLine($"[status] refresh failed: {ex.Message}")
        End Try
    End Sub

    Private Sub Compose()
        Dim session As AgentSession = If(_context Is Nothing, Nothing, _context.Current)
        Dim stats As JsonObject = If(session Is Nothing, Nothing, session.Stats())

        ' ---------------------------------------------------------------- 状态组
        Dim model As String = If(stats Is Nothing, Nothing, BridgeProtocol.Str(stats, "model"))

        If String.IsNullOrWhiteSpace(model) Then
            model = ConfiguredModel()
        End If

        If String.IsNullOrWhiteSpace(model) Then
            model = "no model"
        End If

        Dim mode As String = If(stats Is Nothing, Nothing, BridgeProtocol.Str(stats, "mode"))
        Dim modeLabel As String = If(stats Is Nothing, Nothing, BridgeProtocol.Str(stats, "modeLabel"))

        If String.IsNullOrWhiteSpace(modeLabel) Then
            modeLabel = WorkModeLabel(mode)
        End If

        Dim policy As String = Nothing

        If stats IsNot Nothing Then
            policy = BridgeProtocol.Str(stats, "effectiveSecurity")

            If String.IsNullOrWhiteSpace(policy) Then
                policy = BridgeProtocol.Str(stats, "security")
            End If
        End If

        If String.IsNullOrWhiteSpace(policy) AndAlso _context IsNot Nothing Then
            policy = _context.Security.ToString()
        End If

        Dim busy As Boolean = stats IsNot Nothing AndAlso BridgeProtocol.Bool(stats, "busy")
        Dim provider As String = If(stats Is Nothing, Nothing, BridgeProtocol.Str(stats, "provider"))

        Dim left As New StringBuilder()
        Call left.Append(StateText(busy))
        Call left.Append(Sep).Append(model)
        Call left.Append(Sep).Append("模式：").Append(modeLabel)
        Call left.Append(Sep).Append("沙盒：").Append(SecurityLabel(policy))

        Dim leftTip As New StringBuilder()

        If Not String.IsNullOrWhiteSpace(provider) Then
            Call leftTip.Append(provider).Append(vbCrLf)
        End If

        Call leftTip.Append(ModeDescription(mode))
        Call leftTip.Append(vbCrLf).Append("沙盒策略：").Append(SecurityDescription(policy))

        ' ---------------------------------------------------------------- 工作区
        Dim workspacePath As String = If(_context Is Nothing, Nothing, _context.Workspace)
        Dim workspaceText As String = If(String.IsNullOrWhiteSpace(workspacePath), "无工作区", BaseName(workspacePath))
        Dim workspaceTip As String = If(String.IsNullOrWhiteSpace(workspacePath), "尚未打开工作区", workspacePath & "（点击在资源管理器中打开）")

        ' ---------------------------------------------------------------- 流量组
        Dim contextTokens As Long = If(stats Is Nothing, 0L, Whole(stats, "contextTokens"))
        Dim promptTokens As Long = If(stats Is Nothing, 0L, Whole(stats, "promptTokens"))
        Dim completionTokens As Long = If(stats Is Nothing, 0L, Whole(stats, "completionTokens"))

        Dim usage As JsonObject = Child(stats, "usage")
        Dim lastTurn As JsonObject = Child(usage, "lastTurn")

        Dim sessionId As String = If(stats Is Nothing, Nothing, BridgeProtocol.Str(stats, "sessionId"))
        Dim speed As Double = 0
        Dim estimated As Boolean = False

        If _speed > 0 AndAlso (String.IsNullOrEmpty(_speedSession) OrElse String.Equals(_speedSession, sessionId, StringComparison.Ordinal)) Then
            speed = _speed
            estimated = _speedEstimated
        Else
            speed = Number(lastTurn, "tokensPerSecond")
        End If

        Dim cacheSupported As Boolean = stats IsNot Nothing AndAlso BridgeProtocol.Bool(stats, "cacheSupported")
        Dim cacheRate As Double = If(stats Is Nothing, 0, Number(stats, "cacheHitRate"))
        Dim cacheVisible As Boolean = cacheSupported AndAlso cacheRate > 0

        Dim traffic As New StringBuilder()
        Call traffic.Append(FormatNumber(contextTokens)).Append(" ctx · ")
        Call traffic.Append(FormatNumber(promptTokens)).Append("↑ ")
        Call traffic.Append(FormatNumber(completionTokens)).Append("↓")

        If speed > 0 Then
            Call traffic.Append(" · ").Append(speed.ToString("0.0", CultureInfo.InvariantCulture)).Append(" tok/s")

            If estimated Then
                Call traffic.Append("（估算）")
            End If
        End If

        If cacheVisible Then
            Call traffic.Append(" · 缓存命中 ").Append(Math.Round(cacheRate * 100).ToString("0", CultureInfo.InvariantCulture)).Append("%")
        End If

        Dim trafficTip As New StringBuilder("上下文估算 token / 累计输入 / 累计输出")

        If speed > 0 Then
            If estimated Then
                Call trafficTip.Append(vbCrLf).Append("生成中的估算速度，回合结束后换成精确值")
            Else
                Call trafficTip.Append(vbCrLf).Append("本轮输出速度：")
                Call trafficTip.Append(FormatNumber(Whole(lastTurn, "completionTokens")))
                Call trafficTip.Append(" tokens / ")
                Call trafficTip.Append(Number(lastTurn, "streamMs").ToString("0", CultureInfo.InvariantCulture))
                Call trafficTip.Append(" 流式时长")
            End If
        End If

        If cacheVisible Then
            Call trafficTip.Append(vbCrLf).Append("命中 ")
            Call trafficTip.Append(FormatNumber(Whole(usage, "cacheHitTokens")))
            Call trafficTip.Append(" / 未命中 ")
            Call trafficTip.Append(FormatNumber(Whole(usage, "cacheMissTokens")))
        End If

        ' ---------------------------------------------------------------- 赋值
        Call Apply(_left, left.ToString(), _leftText, leftTip.ToString())
        Call Apply(_workspace, workspaceText, _workspaceText, workspaceTip)
        Call Apply(_traffic, traffic.ToString(), _trafficText, trafficTip.ToString())
    End Sub

    Private Shared Sub Apply(label As ToolStripStatusLabel, text As String, ByRef lastText As String, tip As String)
        If label Is Nothing Then
            Return
        End If

        If Not String.Equals(lastText, text, StringComparison.Ordinal) Then
            label.Text = text
            lastText = text
        End If

        If tip IsNot Nothing AndAlso Not String.Equals(label.ToolTipText, tip, StringComparison.Ordinal) Then
            label.ToolTipText = tip
        End If
    End Sub

    Private Sub OnWorkspaceClick(sender As Object, e As EventArgs)
        If _context Is Nothing OrElse String.IsNullOrWhiteSpace(_context.Workspace) Then
            Return
        End If

        RaiseEvent WorkspaceClicked(Me, EventArgs.Empty)
    End Sub

    ''' <summary>工作区标签被点击（且确实有工作区时才会触发）。</summary>
    Public Event WorkspaceClicked As EventHandler

    ' ========================================================================
    ' 文案
    ' ========================================================================

    Private Function StateText(busy As Boolean) As String
        If _failed Then
            Return "宿主未连接"
        End If

        If Not _ready Then
            Return "正在连接…"
        End If

        Return If(busy, "生成中", "已连接")
    End Function

    ''' <summary>与 <c>app.js</c> 的 <c>modeLabel()</c> 一致：Plan/Ask 之外一律按标准显示。</summary>
    Private Shared Function WorkModeLabel(mode As String) As String
        Select Case If(mode, "").ToLowerInvariant()
            Case "plan"
                Return "计划"
            Case "ask"
                Return "问答"
            Case "skillauthoring"
                Return "创建技能"
            Case Else
                Return "标准"
        End Select
    End Function

    ''' <summary>与 <c>app.js</c> 的 <c>modeDescription()</c> 一致。</summary>
    Private Shared Function ModeDescription(mode As String) As String
        Select Case If(mode, "").ToLowerInvariant()
            Case "plan"
                Return "先提问确认意图，再给出计划与待办清单，批准后才开始执行。"
            Case "ask"
                Return "只读问答：只读取工作区文件来回答，不写文件、不执行脚本。"
            Case "skillauthoring"
                Return "创建技能：只使用技能工具把工作步骤整理成可复用的技能包。"
            Case Else
                Return "直接开工；只有目标含糊时才提问确认方向。"
        End Select
    End Function

    ''' <summary>与 <c>app.js</c> 的 <c>policyLabel()</c> 一致：AskPermission 之外的两档之外一律显示「询问」。</summary>
    Private Shared Function SecurityLabel(policy As String) As String
        Select Case If(policy, "").ToLowerInvariant()
            Case "readonly"
                Return "只读"
            Case "fullcontrols"
                Return "完全控制"
            Case Else
                Return "询问"
        End Select
    End Function

    Private Shared Function SecurityDescription(policy As String) As String
        Select Case If(policy, "").ToLowerInvariant()
            Case "readonly"
                Return "只读：只能读取工作区文件，不写文件、不执行脚本。"
            Case "fullcontrols"
                Return "完全控制：越界操作不再询问，直接执行。"
            Case Else
                Return "询问：越界或写入操作需要你确认。"
        End Select
    End Function

    ''' <summary>无当前会话时，模型名回退到 llm.ini 里配置的模型。</summary>
    Private Function ConfiguredModel() As String
        If _context Is Nothing OrElse _context.Config Is Nothing Then
            Return Nothing
        End If

        Try
            Dim config As LLMConfig = _context.Config.Load()

            Return If(config Is Nothing, Nothing, config.model)
        Catch
            Return Nothing
        End Try
    End Function

    ' ========================================================================
    ' 解析
    ' ========================================================================

    Private Sub CaptureUsage(payloadJson As String)
        Dim node As JsonObject = BridgeProtocol.Payload(payloadJson)

        _speed = Number(node, "tokensPerSecond")
        _speedEstimated = BridgeProtocol.Bool(node, "live")
        _speedSession = BridgeProtocol.Str(node, "sessionId")
    End Sub

    ''' <summary>取嵌套对象；缺失或类型不符时返回 Nothing。</summary>
    Private Shared Function Child(node As JsonObject, name As String) As JsonObject
        If node Is Nothing Then
            Return Nothing
        End If

        Dim value As JsonNode = Nothing

        If Not node.TryGetPropertyValue(name, value) OrElse value Is Nothing Then
            Return Nothing
        End If

        Return TryCast(value, JsonObject)
    End Function

    Private Shared Function Number(node As JsonObject, name As String, Optional fallback As Double = 0) As Double
        Dim text As String = BridgeProtocol.Str(node, name)
        Dim value As Double

        If Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, value) Then
            Return value
        End If

        Return fallback
    End Function

    Private Shared Function Whole(node As JsonObject, name As String, Optional fallback As Long = 0) As Long
        Dim text As String = BridgeProtocol.Str(node, name)
        Dim value As Long

        If Long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, value) Then
            Return value
        End If

        Return fallback
    End Function

    ''' <summary>与页面的 <c>toLocaleString('zh-CN')</c> 一致：千分位逗号。</summary>
    Private Shared Function FormatNumber(value As Long) As String
        Return value.ToString("#,0", CultureInfo.InvariantCulture)
    End Function

    Private Shared Function BaseName(path As String) As String
        If String.IsNullOrWhiteSpace(path) Then
            Return ""
        End If

        Dim parts As String() = path.Split(New Char() {"\"c, "/"c}, StringSplitOptions.RemoveEmptyEntries)

        Return If(parts.Length = 0, path, parts(parts.Length - 1))
    End Function

End Class
