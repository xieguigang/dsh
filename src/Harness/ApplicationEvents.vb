Imports System.IO
Imports System.Threading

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
