Imports System.IO
Imports System.Text

''' <summary>
''' 工作台的轻量文本日志。
''' 
''' 只用于「事后能看出发生过什么」这类信息：WebView2 的命令往返、页面抛出的 JS 错误、
''' 权限询问的结果。结构化数据（工具调用、LLM 请求）仍然写在工作区的 <c>.harness</c> 里，
''' 这里不重复记录。
''' 
''' 每条日志一行，按天分文件，写入失败静默忽略——日志本身绝不能影响业务。
''' </summary>
Public Module WorkbenchLog

    ReadOnly SyncRoot As New Object()

    ''' <summary>
    ''' 日志目录：<c>%LOCALAPPDATA%\HarnessDev\logs</c>。
    ''' 
    ''' 名字刻意不叫 <c>Folder</c>：VB 的模块成员会进入整个项目的名字空间，
    ''' 叫 Folder 会让别处 <c>For Each folder In ...</c> 的循环变量解析成这个属性。
    ''' </summary>
    Public ReadOnly Property LogFolder As String
        Get
            Return IO.Path.Combine(Microsoft.VisualBasic.App.ProductProgramData, "logs")
        End Get
    End Property

    ''' <summary>追加一行日志。</summary>
    ''' <param name="channel">文件名前缀，例如 "bridge" / "ui" / "session"。</param>
    ''' <param name="message">单行内容（内部换行会被替换成 " | "）。</param>
    Public Sub Write(channel As String, message As String)
        Try
            Dim targetFolder As String = LogFolder

            If Not Directory.Exists(targetFolder) Then
                SyncLock SyncRoot
                    If Not Directory.Exists(targetFolder) Then
                        Call Directory.CreateDirectory(targetFolder)
                    End If
                End SyncLock
            End If

            Dim name As String = If(String.IsNullOrWhiteSpace(channel), "workbench", channel.Trim())
            Dim logFile As String = IO.Path.Combine(targetFolder, $"{name}-{DateTime.Now:yyyyMMdd}.log")
            Dim line As String = $"[{DateTimeOffset.Now:HH:mm:ss.fff}] " &
                                 If(message, "").Replace(vbCrLf, " | ").Replace(vbCr, " | ").Replace(vbLf, " | ") &
                                 vbCrLf

            SyncLock SyncRoot
                Call IO.File.AppendAllText(logFile, line, New UTF8Encoding(False))
            End SyncLock
        Catch
            ' 日志失败不能影响调用方
        End Try
    End Sub

    ''' <summary>记录一个异常（类型 + 消息 + 堆栈首行）。</summary>
    Public Sub WriteException(channel As String, context As String, ex As Exception)
        If ex Is Nothing Then
            Call Write(channel, context & " -> (no exception)")
        Else
            Call Write(channel, $"{context} -> {ex.GetType().Name}: {ex.Message}")
        End If
    End Sub

End Module
