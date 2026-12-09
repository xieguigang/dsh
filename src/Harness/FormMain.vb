Imports System.Diagnostics
Imports System.IO
Imports System.Threading.Tasks
Imports Microsoft.Web.WebView2.Core

''' <summary>
''' 工作台主窗体：只做「装配」这一件事。
''' 
''' <list>
'''   <item>初始化 WebView2（复用 <see cref="WebViewLoader.Init"/> 的环境与缓存目录）；</item>
'''   <item>创建 <see cref="AppResourceServer"/>，把 <c>dist\apps</c> 挂到虚拟域名；</item>
'''   <item>创建 <see cref="WebBridge"/> 与 <see cref="CommandRouter"/>，连通页面与 VB 侧运行时；</item>
'''   <item>导航到首页，并在关闭时收好会话、日志与监听。</item>
''' </list>
''' 
''' 界面本身完全由 WebView2 内的页面负责，WinForms 侧不放置任何业务控件。
''' 
''' 启动顺序刻意不是「初始化 → 装配 → 导航」的串行流程：
''' 
''' 1. 窗体一出现就先盖一层与主题同色的启动画面（<c>#F8F8F8</c> + 标题条 + 状态条），
'''    因此窗口立刻有内容，用户看到的不是一整块白；
''' 2. WebView2 在首屏画出来之前保持隐藏——它的 HWND 会盖住普通控件，
'''    隐藏之后启动画面才真的可见；页面就绪时再一次性显示，避免「白块 → 页面」的跳变；
''' 3. 浏览器进程启动与 VB 侧运行时装配（技能扫描、状态恢复）并行进行，
'''    两者互不依赖，串行等待等于把两段耗时相加。
''' </summary>
Public Class FormMain

    Dim _context As WorkbenchContext
    Dim _bridge As WebBridge
    Dim _resource As AppResourceServer
    Dim _router As CommandRouter
    Dim _status As StatusBarPresenter
    Dim _smoke As Boolean
    Dim _smokeStarted As Boolean
    Dim _navigationIssued As Boolean
    Dim _startupWatch As Stopwatch
    ''' <summary>命令行传入的工作区（资源管理器右键菜单的 --open）。</summary>
    Dim _openTarget As String

    Dim _loading As Panel
    Dim _loadingTitle As Label
    Dim _loadingStatus As Label
    Dim _loadingTrack As Panel
    Dim _loadingBar As Panel
    Dim _loadingTimer As Timer
    Dim _loadingWatchdog As Timer
    Dim _loadingOffset As Integer
    Dim _loadingStep As Integer = 1

    Private Async Sub FormMain_Load(sender As Object, e As EventArgs) Handles Me.Load
        Dim args As String() = Environment.GetCommandLineArgs()
        Dim devtools As Boolean = args.Any(Function(a) String.Equals(a, "--devtools", StringComparison.OrdinalIgnoreCase))

        _smoke = args.Any(Function(a) String.Equals(a, "--smoke", StringComparison.OrdinalIgnoreCase))
        _startupWatch = Stopwatch.StartNew()

        ' 资源管理器右键菜单：HarnessDev.exe --open "G:\some\folder"
        _openTarget = CommandLineOptions.FindOpenTarget(args)

        If Not String.IsNullOrEmpty(_openTarget) Then
            Call WorkbenchLog.Write("startup", $"open target from command line: {_openTarget}")
        End If

        Call WorkbenchLog.Write("startup", "form load")

        ' 启动画面必须最先出现：它是 WebView2 初始化期间唯一可见的内容
        Call ShowLoadingOverlay()

        ' WebView2 的 HWND 会盖住普通控件（airspace），所以先隐藏它，页面就绪后再显示
        WebView21.Visible = False
        Call ApplyWebViewBackground()

        ' 运行时装配是纯文件 IO（技能扫描 / 状态恢复），和浏览器进程启动并行
        Dim backend As Task = Task.Run(Sub() BuildBackend())

        Try
            Await WebViewLoader.Init(WebView21, enableDevTool:=devtools, verboseDebug:=devtools)
        Catch ex As Exception
            Call My.MyApplication.LogCrash("WebView2 init", ex)
            Call HideLoadingOverlay()
            Call MessageBox.Show(
                "WebView2 运行时初始化失败，工作台无法启动。" & vbCrLf & vbCrLf & ex.Message,
                "Harness Agent 工作台",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error)

            Call Close()
            Return
        End Try

        Call WorkbenchLog.Write("startup", $"webview ready {_startupWatch.ElapsedMilliseconds}ms")

        Call ApplyWebViewBackground()

        Try
            Await backend
        Catch ex As Exception
            Call My.MyApplication.LogCrash("workbench runtime init", ex)
            Call HideLoadingOverlay()
            Call MessageBox.Show(
                "工作台运行时初始化失败。" & vbCrLf & vbCrLf & ex.Message,
                "Harness Agent 工作台",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error)

            Call Close()
            Return
        End Try

        Call WorkbenchLog.Write("startup", $"backend ready {_startupWatch.ElapsedMilliseconds}ms")

        ' 状态栏由 WinForms 侧渲染：数值取自宿主运行态，刷新由出站事件驱动
        _status = New StatusBarPresenter(_context, StatusStrip1, ToolStripStatusLabel1,
                                         ToolStripStatusLabel2, ToolStripStatusLabelRightWorkspace,
                                         ToolStripStatusLabelRightTraffic)
        AddHandler _bridge.EventPushed, AddressOf _status.Observe
        AddHandler _status.WorkspaceClicked, AddressOf OnStatusWorkspaceClicked
        Call _status.Refresh()

        Try
            Dim core As CoreWebView2 = WebView21.CoreWebView2

            Call _bridge.Attach(AddressOf _router.DispatchAsync)
            Call _resource.Attach()

            AddHandler core.NavigationCompleted, AddressOf OnNavigationCompleted
            AddHandler core.ProcessFailed, AddressOf OnProcessFailed

            ' 工作区已经在后台恢复好，这里直接导航；页面通过 app.init 拉快照
            _navigationIssued = True
            Call _resource.Navigate()
            Call StartLoadingWatchdog()

            If devtools Then
                Call core.OpenDevToolsWindow()
            End If
        Catch ex As Exception
            Call My.MyApplication.LogCrash("FormMain_Load", ex)
            Call HideLoadingOverlay()
            Call MessageBox.Show(ex.ToString(), "Harness Agent 工作台 - 启动失败")
        End Try
    End Sub

    ''' <summary>
    ''' 在后台线程装配运行时：WebView2 的初始化不依赖它，因此不需要占据 UI 线程。
    ''' 全部字段在最后一次性赋值，中途失败时 <see cref="FormMain_Load"/> 不会拿到半成品。
    ''' </summary>
    Private Sub BuildBackend()
        Dim bridge As New WebBridge(WebView21)
        Dim context As New WorkbenchContext(bridge)
        Dim resource As New AppResourceServer(WebView21, AppResourceServer.ResolveAppsRoot(),
                                              Function() context.Workspace)
        Dim router As New CommandRouter()

        Call AppCommands.Register(router, context, bridge, resource)
        Call SessionCommands.Register(router, context, bridge)
            Call SkillCommands.Register(router, context, bridge)
            Call ToolCommands.Register(router, context, bridge)
            Call LogCommands.Register(router, context)
        Call WorkspaceCommands.Register(router, context)
        Call GitCommands.Register(router, context)
        Call ScriptToolCommands.Register(router, context, bridge)

        ' 恢复上次工作区同样是纯文件 IO：扫会话目录、读 state.json、准备 AgentSession。
        ' 从资源管理器右键菜单启动时，改为直接打开命令行指定的文件夹（已有会话则续用最近一条）。
        If Not String.IsNullOrEmpty(_openTarget) Then
            Dim openError As String = context.OpenWorkspace(_openTarget)

            If openError IsNot Nothing Then
                Call WorkbenchLog.Write("startup", $"cannot open '{_openTarget}': {openError}")
                Call context.RestoreLastWorkspace()
            End If
        Else
            Call context.RestoreLastWorkspace()
        End If

        _bridge = bridge
        _context = context
        _resource = resource
        _router = router
    End Sub

    ''' <summary>页面加载结束后把焦点交给输入框，省掉用户的一次点击。</summary>
    Private Async Sub OnNavigationCompleted(sender As Object, e As CoreWebView2NavigationCompletedEventArgs)
        ' 首屏已经画好（或明确失败）：一次性把 WebView 显示出来，启动画面到此结束。
        ' 只认我们自己发起的导航：初始化阶段隐式的 about:blank 不允许揭幕，否则会露出空白。
        If _navigationIssued Then
            Call RevealWebView()
        End If

        Call WorkbenchLog.Write("startup", $"navigation completed {_startupWatch.ElapsedMilliseconds}ms success={e.IsSuccess}")

        Try
            If Not e.IsSuccess Then
                _status?.MarkFailed()

                System.Diagnostics.Debug.WriteLine($"[web] navigation failed: {e.WebErrorStatus}")

                Return
            End If

            ' 页面已能收发消息：从这里开始权限请求才会被送到弹窗，而不是直接判拒绝
            _bridge?.MarkDocumentReady()
            _status?.MarkConnected()

            Await WebView21.CoreWebView2.ExecuteScriptAsync("window.harnessFocusInput && window.harnessFocusInput();")

            ' --smoke：页面就绪后自动跑一遍界面冒烟测试，结束后自行退出
            If _smoke AndAlso Not _smokeStarted AndAlso _context IsNot Nothing Then
                _smokeStarted = True
                Await UiSmokeTest.Run(WebView21, _context, _status)
            End If
        Catch ex As Exception
            System.Diagnostics.Debug.WriteLine($"[web] post navigation hook failed: {ex.Message}")
        End Try
    End Sub

    ''' <summary>渲染进程崩溃时提示用户（而不是留下一个白窗口）。</summary>
    Private Sub OnProcessFailed(sender As Object, e As CoreWebView2ProcessFailedEventArgs)
        Call My.MyApplication.LogCrash("WebView2 process failed", New Exception($"{e.ProcessFailedKind}: {e.Reason}"))

        Try
            If e.ProcessFailedKind = CoreWebView2ProcessFailedKind.BrowserProcessExited Then
                _status?.MarkFailed()

                Call MessageBox.Show(
                    "WebView2 浏览器进程已退出，请重启工作台。会话记录已保存在工作区的 .harness 目录下。",
                    "Harness Agent 工作台",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning)
            End If
        Catch
        End Try
    End Sub

    ''' <summary>点击状态栏上的工作区名称：复用已有的 <c>workspace.reveal</c> 命令打开资源管理器。</summary>
    Private Async Sub OnStatusWorkspaceClicked(sender As Object, e As EventArgs)
        If _router Is Nothing OrElse _context Is Nothing OrElse String.IsNullOrWhiteSpace(_context.Workspace) Then
            Return
        End If

        Try
            Await _router.DispatchAsync("workspace.reveal", "{""target"":""workspace""}")
        Catch ex As Exception
            Call WorkbenchLog.Write("ui", $"workspace reveal failed: {ex.Message}")
        End Try
    End Sub

    Private Sub FormMain_FormClosing(sender As Object, e As FormClosingEventArgs) Handles Me.FormClosing
        ' 先摘掉状态栏观察者，再关通道（运行时的收尾会继续推送事件）
        Try
            If _bridge IsNot Nothing AndAlso _status IsNot Nothing Then
                RemoveHandler _bridge.EventPushed, AddressOf _status.Observe
            End If
        Catch
        End Try

        Try
            If _status IsNot Nothing Then
                RemoveHandler _status.WorkspaceClicked, AddressOf OnStatusWorkspaceClicked
            End If
        Catch
        End Try

        ' 顺序很重要：先停推送，再关运行时（运行时的收尾会写日志）
        Try
            If _bridge IsNot Nothing Then
                Call _bridge.Close()
            End If
        Catch
        End Try

        Try
            If _context IsNot Nothing Then
                Call _context.Dispose()
            End If
        Catch ex As Exception
            Call My.MyApplication.LogCrash("FormMain_FormClosing", ex)
        End Try

        Try
            If _resource IsNot Nothing Then
                Call _resource.Detach()
            End If
        Catch
        End Try

        Call HideLoadingOverlay()
    End Sub

    ' ========================================================================
    ' 启动画面
    ' ========================================================================

    ''' <summary>WebView2 之前的底色必须和页面一致，否则显示那一刻会闪白。</summary>
    Private Sub ApplyWebViewBackground()
        Try
            WebView21.DefaultBackgroundColor = Color.FromArgb(248, 248, 248)
        Catch
        End Try
    End Sub

    ''' <summary>
    ''' 盖一层与主题同色的启动画面：背景取 <c>--bg-sidebar</c>，顶部取 <c>--bg-titlebar</c>，
    ''' 因此真正页面出现时色块的位置与颜色都对得上，观感是一次填充而不是换屏。
    ''' 底部不需要再画一条：真正的 <c>StatusStrip1</c> 就在窗体底部，会透过启动画面显示。
    ''' </summary>
    Private Sub ShowLoadingOverlay()
        If _loading IsNot Nothing Then
            Return
        End If

        _loading = New Panel With {
            .Dock = DockStyle.Fill,
            .BackColor = Color.FromArgb(248, 248, 248)
        }

        Dim titlebar As New Panel With {
            .Dock = DockStyle.Top,
            .Height = 32,
            .BackColor = Color.FromArgb(221, 221, 221)
        }

        _loadingTitle = New Label With {
            .Text = "Harness",
            .ForeColor = Color.FromArgb(44, 44, 50),
            .Font = New Font("Segoe UI Semibold", 22.0!, FontStyle.Bold, GraphicsUnit.Point),
            .AutoSize = False,
            .TextAlign = ContentAlignment.MiddleCenter,
            .BackColor = Color.Transparent,
            .Size = New Size(360, 44)
        }

        _loadingStatus = New Label With {
            .Text = "正在启动工作台…",
            .ForeColor = Color.FromArgb(110, 110, 110),
            .Font = New Font("Segoe UI", 9.75!, FontStyle.Regular, GraphicsUnit.Point),
            .AutoSize = False,
            .TextAlign = ContentAlignment.MiddleCenter,
            .BackColor = Color.Transparent,
            .Size = New Size(360, 24)
        }

        _loadingTrack = New Panel With {
            .BackColor = Color.FromArgb(228, 230, 241),
            .Size = New Size(220, 3)
        }

        _loadingBar = New Panel With {
            .BackColor = Color.FromArgb(0, 95, 184),
            .Size = New Size(64, 3)
        }

        Call _loadingTrack.Controls.Add(_loadingBar)
        Call _loading.Controls.Add(_loadingTitle)
        Call _loading.Controls.Add(_loadingStatus)
        Call _loading.Controls.Add(_loadingTrack)
        Call _loading.Controls.Add(titlebar)
        Call Me.Controls.Add(_loading)
        Call _loading.BringToFront()

        AddHandler _loading.Resize, Sub() CenterLoadingOverlay()
        Call CenterLoadingOverlay()

        _loadingTimer = New Timer With {.Interval = 16}
        AddHandler _loadingTimer.Tick, AddressOf OnLoadingTick
        _loadingTimer.Start()
    End Sub

    Private Sub CenterLoadingOverlay()
        If _loading Is Nothing OrElse _loadingTitle Is Nothing Then
            Return
        End If

        Dim centerX As Integer = _loading.ClientSize.Width \ 2
        Dim centerY As Integer = _loading.ClientSize.Height \ 2

        _loadingTitle.SetBounds(centerX - (_loadingTitle.Width \ 2), centerY - 58,
                                _loadingTitle.Width, _loadingTitle.Height)
        _loadingStatus.SetBounds(centerX - (_loadingStatus.Width \ 2), centerY,
                                 _loadingStatus.Width, _loadingStatus.Height)
        _loadingTrack.SetBounds(centerX - (_loadingTrack.Width \ 2), centerY + 34,
                                _loadingTrack.Width, _loadingTrack.Height)
    End Sub

    ''' <summary>一条往返移动的细线：证明程序在动，而不是卡死。</summary>
    Private Sub OnLoadingTick(sender As Object, e As EventArgs)
        If _loadingBar Is Nothing OrElse _loadingTrack Is Nothing Then
            Return
        End If

        Dim span As Integer = _loadingTrack.ClientSize.Width - _loadingBar.Width

        If span <= 0 Then
            Return
        End If

        _loadingOffset += 4 * _loadingStep

        If _loadingOffset <= 0 Then
            _loadingOffset = 0
            _loadingStep = 1
        ElseIf _loadingOffset >= span Then
            _loadingOffset = span
            _loadingStep = -1
        End If

        _loadingBar.Location = New Point(_loadingOffset, 0)
    End Sub

    ''' <summary>首屏可以显示：先显示 WebView（它会盖住启动画面），再回收启动画面。</summary>
    Private Sub RevealWebView()
        Try
            If Not WebView21.Visible Then
                WebView21.Visible = True
            End If
        Catch
        End Try

        Call HideLoadingOverlay()
    End Sub

    Private Sub HideLoadingOverlay()
        If _loadingTimer IsNot Nothing Then
            Dim timer As Timer = _loadingTimer
            _loadingTimer = Nothing
            RemoveHandler timer.Tick, AddressOf OnLoadingTick
            timer.Stop()
            timer.Dispose()
        End If

        If _loadingWatchdog IsNot Nothing Then
            Dim watchdog As Timer = _loadingWatchdog
            _loadingWatchdog = Nothing
            RemoveHandler watchdog.Tick, AddressOf OnLoadingWatchdog
            watchdog.Stop()
            watchdog.Dispose()
        End If

        If _loading IsNot Nothing Then
            Me.Controls.Remove(_loading)
            _loading.Dispose()
            _loading = Nothing
        End If
    End Sub

    ''' <summary>
    ''' 导航长时间不结束（例如资源服务器出问题）时也要把窗口交出来，
    ''' 否则启动画面会永远挡住页面自带错误页。
    ''' </summary>
    Private Sub StartLoadingWatchdog()
        If _loading Is Nothing OrElse _loadingWatchdog IsNot Nothing Then
            Return
        End If

        _loadingWatchdog = New Timer With {.Interval = 15000}
        AddHandler _loadingWatchdog.Tick, AddressOf OnLoadingWatchdog
        _loadingWatchdog.Start()
    End Sub

    Private Sub OnLoadingWatchdog(sender As Object, e As EventArgs)
        Call WorkbenchLog.Write("startup", "navigation did not complete within 15s; revealing the web view")
        Call RevealWebView()
    End Sub

End Class
