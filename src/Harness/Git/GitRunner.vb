Imports System.Diagnostics
Imports System.Text
Imports System.Threading.Tasks

''' <summary>
''' 一次 git 调用的结果。启动失败、超时都用字段表达，调用方不必处理异常。
''' </summary>
Public Class GitResult

    Public Property ExitCode As Integer
    Public Property Output As String = ""
    Public Property ErrorText As String = ""
    Public Property TimedOut As Boolean
    ''' <summary>进程本身没能跑起来（例如没有安装 git）。</summary>
    Public Property Failure As String

    Public ReadOnly Property Success As Boolean
        Get
            Return Failure Is Nothing AndAlso Not TimedOut AndAlso ExitCode = 0
        End Get
    End Property
End Class

''' <summary>
''' 对工作区执行只读的 git 命令。
''' 
''' 几个刻意的约束：
''' <list>
'''   <item>参数一律走 <see cref="ProcessStartInfo.ArgumentList"/>，不手工拼引号，避免路径里的空格与引号出问题；</item>
'''   <item>固定 <c>core.quotePath=false</c> 与 UTF-8 输出，中文提交信息与中文文件名可以直接显示；</item>
'''   <item>关闭所有交互（<c>GIT_TERMINAL_PROMPT=0</c>）并设置超时，绝不让页面的请求悬住；</item>
'''   <item><c>GIT_OPTIONAL_LOCKS=0</c> 让 status 之类的命令不写索引锁。</item>
''' </list>
''' </summary>
Public Module GitRunner

    ''' <summary>单次 git 调用的默认超时。</summary>
    Public Const DefaultTimeoutMs As Integer = 20000

    ''' <summary>
    ''' 在工作区里执行 <c>git &lt;arguments&gt;</c>，返回退出码与输出。
    ''' </summary>
    Public Function Run(workspace As String,
                        arguments As String(),
                        Optional timeoutMs As Integer = DefaultTimeoutMs) As GitResult

        Dim result As New GitResult()
        Dim info As New ProcessStartInfo("git") With {
            .UseShellExecute = False,
            .RedirectStandardOutput = True,
            .RedirectStandardError = True,
            .CreateNoWindow = True,
            .StandardOutputEncoding = Encoding.UTF8,
            .StandardErrorEncoding = Encoding.UTF8,
            .WorkingDirectory = If(workspace, "")
        }

        Call info.ArgumentList.Add("--no-pager")
        Call info.ArgumentList.Add("-c")
        Call info.ArgumentList.Add("core.quotePath=false")
        Call info.ArgumentList.Add("-C")
        Call info.ArgumentList.Add(If(workspace, "."))

        For Each argument As String In arguments
            Call info.ArgumentList.Add(argument)
        Next

        info.Environment("GIT_TERMINAL_PROMPT") = "0"
        info.Environment("GCM_INTERACTIVE") = "never"
        info.Environment("GIT_OPTIONAL_LOCKS") = "0"

        Dim process As Process = Nothing

        Try
            process = Process.Start(info)
        Catch ex As Exception
            result.Failure = $"git 命令不可用：{ex.Message}"
            Return result
        End Try

        Try
            Dim stdout As Task(Of String) = process.StandardOutput.ReadToEndAsync()
            Dim stderr As Task(Of String) = process.StandardError.ReadToEndAsync()

            If Not process.WaitForExit(Math.Max(1000, timeoutMs)) Then
                result.TimedOut = True

                Try
                    Call process.Kill(entireProcessTree:=True)
                Catch
                End Try

                Call process.WaitForExit(2000)
            End If

            result.Output = stdout.GetAwaiter().GetResult()
            result.ErrorText = stderr.GetAwaiter().GetResult()
            result.ExitCode = If(result.TimedOut, -1, process.ExitCode)
        Catch ex As Exception
            result.Failure = ex.Message
        Finally
            Try
                process.Dispose()
            Catch
            End Try
        End Try

        Return result
    End Function
End Module
