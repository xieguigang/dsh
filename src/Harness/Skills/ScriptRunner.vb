Imports System.Diagnostics
Imports System.IO
Imports System.Text
Imports Harness.SkillSystem

''' <summary>
''' 技能脚本的执行器。
''' 
''' 与 <see cref="SkillScriptExecutor"/> 的差别只在一处：**工作目录可控**。
''' 上游实现把 CWD 固定成技能自身目录，脚本写出的相对路径文件会落在只读的插件区里；
''' 在 Agent 工作台中，脚本的产出必须落在用户的工作区，因此这里以工作区为默认 CWD，
''' 并通过环境变量把上下文传给脚本：
''' 
''' <list>
'''   <item><c>HARNESS_WORKSPACE</c> - 工作区绝对路径</item>
'''   <item><c>HARNESS_SKILL_NAME</c> - 当前技能名</item>
'''   <item><c>HARNESS_SKILL_DIR</c> - 当前技能目录绝对路径</item>
''' </list>
''' 
''' 安全与稳定性沿用上游做法：UTF-8 输出、超时杀整棵进程树、stdout/stderr 各自上限，
''' 避免失控脚本把模型上下文冲爆。
''' </summary>
Public Class ScriptRunner

    ''' <summary>单次执行的超时时间（毫秒），默认 2 分钟。</summary>
    Public Property TimeoutMs As Integer = 120000

    ''' <summary>stdout / stderr 各自保留的最大字符数。</summary>
    Public Const MaxCapturedChars As Integer = 60000

    ''' <summary>支持的脚本扩展名（用于界面提示）。</summary>
    Public Shared ReadOnly SupportedExtensions As String() = {".py", ".pyw", ".sh", ".bat", ".cmd", ".ps1", ".js", ".mjs", ".cjs"}

    ''' <summary>
    ''' 执行一个脚本文件。
    ''' </summary>
    ''' <param name="scriptPath">脚本的绝对路径。</param>
    ''' <param name="workingDir">子进程的工作目录（通常为工作区根目录）。</param>
    ''' <param name="args">命令行参数字符串，按 shell 规则切分（引号内的空格保留）。</param>
    ''' <param name="environment">额外的环境变量。</param>
    Public Function Execute(scriptPath As String,
                            workingDir As String,
                            Optional args As String = "",
                            Optional environment As IDictionary(Of String, String) = Nothing) As ScriptExecutionResult

        Dim result As New ScriptExecutionResult()

        If Not File.Exists(scriptPath) Then
            result.Success = False
            result.ExitCode = -1
            result.Stderr = $"script not found: {scriptPath}"
            Return result
        End If

        Dim extension As String = Path.GetExtension(scriptPath).ToLowerInvariant()
        Dim psi As New ProcessStartInfo()

        psi.WorkingDirectory = If(String.IsNullOrWhiteSpace(workingDir), Path.GetDirectoryName(scriptPath), workingDir)
        psi.UseShellExecute = False
        psi.RedirectStandardOutput = True
        psi.RedirectStandardError = True
        psi.RedirectStandardInput = True
        psi.CreateNoWindow = True
        psi.StandardOutputEncoding = Encoding.UTF8
        psi.StandardErrorEncoding = Encoding.UTF8

        Select Case extension
            Case ".py", ".pyw"
                psi.FileName = "python"
                Call psi.ArgumentList.Add(scriptPath)

            Case ".sh"
                psi.FileName = "bash"
                Call psi.ArgumentList.Add(scriptPath)

            Case ".bat", ".cmd"
                psi.FileName = "cmd.exe"
                Call psi.ArgumentList.Add("/c")
                Call psi.ArgumentList.Add(scriptPath)

            Case ".ps1"
                psi.FileName = "powershell.exe"
                Call psi.ArgumentList.Add("-NoProfile")
                Call psi.ArgumentList.Add("-ExecutionPolicy")
                Call psi.ArgumentList.Add("Bypass")
                Call psi.ArgumentList.Add("-File")
                Call psi.ArgumentList.Add(scriptPath)

            Case ".js", ".mjs", ".cjs"
                psi.FileName = "node"
                Call psi.ArgumentList.Add(scriptPath)

            Case Else
                result.Success = False
                result.ExitCode = -1
                result.Stderr = $"unsupported script extension: {extension}" & vbCrLf &
                                "supported: " & String.Join(" ", SupportedExtensions)
                Return result
        End Select

        For Each argument As String In SplitArguments(args)
            Call psi.ArgumentList.Add(argument)
        Next

        If environment IsNot Nothing Then
            For Each pair In environment
                If Not String.IsNullOrEmpty(pair.Key) Then
                    psi.Environment(pair.Key) = If(pair.Value, "")
                End If
            Next
        End If

        Try
            Using proc As New Process()
                proc.StartInfo = psi
                Call proc.Start()

                ' 两个管道必须异步读，否则任一管道写满缓冲区就会互相等待
                Dim stdoutTask As Task(Of String) = proc.StandardOutput.ReadToEndAsync()
                Dim stderrTask As Task(Of String) = proc.StandardError.ReadToEndAsync()

                Try
                    Call proc.StandardInput.Close()
                Catch
                End Try

                Dim exited As Boolean = proc.WaitForExit(If(TimeoutMs > 0, TimeoutMs, Integer.MaxValue))

                If Not exited Then
                    Try
                        ' 启动器（uv / npx 之类）会留下孙进程，必须整棵树杀掉
                        Call proc.Kill(entireProcessTree:=True)
                    Catch
                    End Try

                    Try
                        Call proc.WaitForExit(2000)
                    Catch
                    End Try

                    result.Success = False
                    result.ExitCode = -1
                    result.Stdout = Captured(stdoutTask)
                    result.Stderr = $"script timed out after {TimeoutMs} ms." & vbCrLf & Captured(stderrTask)
                    Return result
                End If

                result.Stdout = Captured(stdoutTask)
                result.Stderr = Captured(stderrTask)
                result.ExitCode = proc.ExitCode
                result.Success = (proc.ExitCode = 0)
            End Using
        Catch ex As Exception
            result.Success = False
            result.ExitCode = -1
            result.Stderr = $"failed to launch the script: {ex.Message}"
        End Try

        Return result
    End Function

    ''' <summary>
    ''' 按 shell 规则切分参数：空白分隔，成对的单/双引号内的空白保留，引号本身不进入参数。
    ''' </summary>
    Public Shared Function SplitArguments(text As String) As String()
        If String.IsNullOrWhiteSpace(text) Then
            Return New String() {}
        End If

        Dim args As New List(Of String)()
        Dim sb As New StringBuilder()
        Dim quote As Char = ChrW(0)
        Dim hasContent As Boolean = False

        For Each c As Char In text
            If quote <> ChrW(0) Then
                If c = quote Then
                    quote = ChrW(0)
                Else
                    Call sb.Append(c)
                    hasContent = True
                End If
            ElseIf c = """"c OrElse c = "'"c Then
                quote = c
                hasContent = True
            ElseIf Char.IsWhiteSpace(c) Then
                If hasContent Then
                    args.Add(sb.ToString())
                    Call sb.Clear()
                    hasContent = False
                End If
            Else
                Call sb.Append(c)
                hasContent = True
            End If
        Next

        If hasContent Then
            args.Add(sb.ToString())
        End If

        Return args.ToArray()
    End Function

    Private Shared Function Captured(task As Task(Of String)) As String
        Dim text As String = ""

        Try
            If task.Wait(3000) Then
                text = If(task.Result, "")
            End If
        Catch
        End Try

        If text.Length > MaxCapturedChars Then
            Return text.Substring(0, MaxCapturedChars) & vbCrLf &
                   $"... [{text.Length - MaxCapturedChars} more characters truncated]"
        End If

        Return text
    End Function

End Class
