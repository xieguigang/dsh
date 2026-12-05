Imports System.IO
Imports System.Threading
Imports System.Threading.Tasks
Imports Microsoft.Web.WebView2.Core

Namespace My
    ' The following events are available for MyApplication:
    ' Startup: Raised when the application starts, before the startup form is created.
    ' Shutdown: Raised after all application forms are closed. This event is not raised if the application terminates abnormally.
    ' UnhandledException: Raised if the application encounters an unhandled exception.
    ' StartupNextInstance: Raised when launching a single-instance application and the application is already active.
    ' NetworkAvailabilityChanged: Raised when the network connection is connected or disconnected.

    Partial Friend Class MyApplication

        ''' <summary>
        ''' 全局异常兜底：任何未捕获异常都写进
        ''' <c>%LOCALAPPDATA%\HarnessDev\logs\crash-yyyyMMdd.log</c>，
        ''' 便于事后定位（工作台不弹崩溃对话框，避免打断长时间任务）。
        ''' </summary>
        Private Sub MyApplication_Startup(sender As Object,
                                          e As Microsoft.VisualBasic.ApplicationServices.StartupEventArgs) Handles Me.Startup

            AddHandler Global.System.Windows.Forms.Application.ThreadException, AddressOf OnThreadException
            AddHandler AppDomain.CurrentDomain.UnhandledException, AddressOf OnUnhandledException

            ' --selftest：不打开窗口，跑一遍无头自检（断言 + DebugAudit 报告）后退出。
            ' 自检必须在后台线程执行：它内部会同步等待 LLM 往返，占住 UI 线程会拖慢并可能死锁。
            Dim args As String() = Environment.GetCommandLineArgs()

            If args.Any(Function(arg) String.Equals(arg, "--selftest", StringComparison.OrdinalIgnoreCase)) Then
                Dim exitCode As Integer = 1

                e.Cancel = True

                Dim worker As New Threading.Thread(
                    Sub()
                        Try
                            exitCode = WorkbenchSelfTest.Run()
                        Catch ex As Exception
                            Call Console.Error.WriteLine(ex.ToString())
                            Call LogCrash("selftest", ex)
                        End Try
                    End Sub)

                worker.IsBackground = True
                Call worker.Start()
                Call worker.Join()

                Call Environment.Exit(exitCode)
            End If

            ' 窗体创建之前就把 WebView2 的浏览器进程拉起来：
            ' 它与主窗体创建、启动画面绘制并行，首屏等待因此少掉一次冷启动
            Call PrewarmWebView2()
        End Sub

        ''' <summary>
        ''' 预启动 WebView2 环境。真正初始化时 <see cref="CoreWebView2Environment.CreateAsync"/>
        ''' 会复用同一个用户数据目录的浏览器进程，所以这一步把「启动浏览器」的
        ''' 时间从串行路径里挪到了窗体创建期间。
        ''' 
        ''' 失败一律忽略：真正的初始化会给出完整错误，预启动不能影响启动流程。
        ''' </summary>
        Private Shared Sub PrewarmWebView2()
            Dim args As String() = Environment.GetCommandLineArgs()

            ' --devtools 使用带浏览器日志参数的独立环境，预启动会把那些参数吃掉，跳过
            If args.Any(Function(arg) String.Equals(arg, "--devtools", StringComparison.OrdinalIgnoreCase)) Then
                Return
            End If

            ' 路径必须与 WebViewLoader.Init 完全一致（含末尾斜杠），否则会变成两个数据目录
            Dim folder As String = Microsoft.VisualBasic.App.ProductProgramData & "/.webView2_cache/"

            Try
                If Not Directory.Exists(folder) Then
                    Call Directory.CreateDirectory(folder)
                End If
            Catch
                Return
            End Try

            ' 用后台线程而不是 Task.Run + Async Function：VB 编译器在异步 lambda
            ' 上会走一条容易内部崩溃的重写路径，这里没有必须 async 的理由
            Dim worker As New Threading.Thread(
                Sub()
                    Try
                        ' 没有同步上下文，直接等结果是安全的
                        CoreWebView2Environment.CreateAsync(Nothing, folder, Nothing).GetAwaiter().GetResult()
                        Call WorkbenchLog.Write("startup", "webview2 environment prewarmed")
                    Catch ex As Exception
                        Call WorkbenchLog.Write("startup", $"webview2 prewarm skipped: {ex.Message}")
                    End Try
                End Sub)

            worker.IsBackground = True

            ' WebView2 的环境创建要求调用线程已经进入正确的 COM 单元（STA），
            ' 线程池线程默认是 MTA，直接调用会报 RPC_E_CHANGED_MODE
            Try
                worker.SetApartmentState(ApartmentState.STA)
            Catch
            End Try

            Call worker.Start()
        End Sub

        Private Sub OnThreadException(sender As Object, e As ThreadExceptionEventArgs)
            Call LogCrash("UI thread exception", e.Exception)
        End Sub

        Private Sub OnUnhandledException(sender As Object, e As System.UnhandledExceptionEventArgs)
            Call LogCrash("unhandled exception", TryCast(e.ExceptionObject, Exception))
        End Sub

        ''' <summary>把异常追加到当天的崩溃日志。日志写入失败时静默放弃，绝不二次抛出。</summary>
        Friend Shared Sub LogCrash(kind As String, ex As Exception)
            Try
                Dim folder As String = IO.Path.Combine(Microsoft.VisualBasic.App.ProductProgramData, "logs")

                If Not Directory.Exists(folder) Then
                    Call Directory.CreateDirectory(folder)
                End If

                Dim logFile As String = IO.Path.Combine(folder, $"crash-{DateTime.Now:yyyyMMdd}.log")
                Dim text As String = $"[{DateTimeOffset.Now:o}] {kind}{vbCrLf}{If(ex?.ToString(), "(no exception object)")}{vbCrLf}{vbCrLf}"

                Call File.AppendAllText(logFile, text)
            Catch
            End Try
        End Sub

    End Class
End Namespace
