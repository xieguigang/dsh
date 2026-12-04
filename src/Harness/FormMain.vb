Imports System.Diagnostics
Imports System.IO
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
''' </summary>
Public Class FormMain

    Dim _context As WorkbenchContext
    Dim _bridge As WebBridge
    Dim _resource As AppResourceServer
    Dim _router As CommandRouter
    Dim _smoke As Boolean
    Dim _smokeStarted As Boolean

    Private Async Sub FormMain_Load(sender As Object, e As EventArgs) Handles Me.Load
        Dim args As String() = Environment.GetCommandLineArgs()
        Dim devtools As Boolean = args.Any(Function(a) String.Equals(a, "--devtools", StringComparison.OrdinalIgnoreCase))

        _smoke = args.Any(Function(a) String.Equals(a, "--smoke", StringComparison.OrdinalIgnoreCase))

        Try
            Await WebViewLoader.Init(WebView21, enableDevTool:=devtools, verboseDebug:=devtools)
        Catch ex As Exception
            Call My.MyApplication.LogCrash("WebView2 init", ex)
            Call MessageBox.Show(
                "WebView2 运行时初始化失败，工作台无法启动。" & vbCrLf & vbCrLf & ex.Message,
                "Harness Agent 工作台",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error)

            Call Close()
            Return
        End Try

        WebView21.DefaultBackgroundColor = Color.FromArgb(248, 248, 248)

        Try
            _bridge = New WebBridge(WebView21)
            _context = New WorkbenchContext(_bridge)
            _resource = New AppResourceServer(WebView21, AppResourceServer.ResolveAppsRoot())
            _router = New CommandRouter()

            Call AppCommands.Register(_router, _context, _bridge, _resource)
            Call SessionCommands.Register(_router, _context, _bridge)
            Call SkillCommands.Register(_router, _context, _bridge)
            Call LogCommands.Register(_router, _context)

            Call _bridge.Attach(AddressOf _router.DispatchAsync)
            Call _resource.Attach()

            AddHandler WebView21.CoreWebView2.NavigationCompleted, AddressOf OnNavigationCompleted
            AddHandler WebView21.CoreWebView2.ProcessFailed, AddressOf OnProcessFailed

            ' 恢复上次的工作区（可能没有），再加载页面；页面会通过 app.init 拉快照
            Call _context.RestoreLastWorkspace()
            Call _resource.Navigate()

            If devtools Then
                Call WebView21.CoreWebView2.OpenDevToolsWindow()
            End If
        Catch ex As Exception
            Call My.MyApplication.LogCrash("FormMain_Load", ex)
            Call MessageBox.Show(ex.ToString(), "Harness Agent 工作台 - 启动失败")
        End Try
    End Sub

    ''' <summary>页面加载结束后把焦点交给输入框，省掉用户的一次点击。</summary>
    Private Async Sub OnNavigationCompleted(sender As Object, e As CoreWebView2NavigationCompletedEventArgs)
        Try
            If Not e.IsSuccess Then
                System.Diagnostics.Debug.WriteLine($"[web] navigation failed: {e.WebErrorStatus}")

                Return
            End If

            ' 页面已能收发消息：从这里开始权限请求才会被送到弹窗，而不是直接判拒绝
            _bridge?.MarkDocumentReady()

            Await WebView21.CoreWebView2.ExecuteScriptAsync("window.harnessFocusInput && window.harnessFocusInput();")

            ' --smoke：页面就绪后自动跑一遍界面冒烟测试，结束后自行退出
            If _smoke AndAlso Not _smokeStarted AndAlso _context IsNot Nothing Then
                _smokeStarted = True
                Await UiSmokeTest.Run(WebView21, _context)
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
                Call MessageBox.Show(
                    "WebView2 浏览器进程已退出，请重启工作台。会话记录已保存在工作区的 .harness 目录下。",
                    "Harness Agent 工作台",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning)
            End If
        Catch
        End Try
    End Sub

    Private Sub FormMain_FormClosing(sender As Object, e As FormClosingEventArgs) Handles Me.FormClosing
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
    End Sub

End Class
