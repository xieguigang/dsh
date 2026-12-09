Option Infer On

Imports System.Text.RegularExpressions

''' <summary>
''' 启动参数解析：资源管理器右键菜单会把目标文件夹以
''' <c>--open "&lt;path&gt;"</c> 传给新的 HarnessDev 进程。
''' 
''' 同时兼容三种写法，便于手工测试与拖拽：
''' 
''' <list type="bullet">
''' <item><c>HarnessDev.exe --open "G:\project"</c></item>
''' <item><c>HarnessDev.exe --open=G:\project</c></item>
''' <item><c>HarnessDev.exe "G:\project"</c>（裸路径）</item>
''' </list>
''' </summary>
Public Module CommandLineOptions

    ''' <summary>从命令行参数里找出要打开的工作区；找不到或路径无效时返回 Nothing。</summary>
    ''' <param name="args">完整的 <see cref="Environment.GetCommandLineArgs"/>（第 0 项是 exe）。</param>
    Public Function FindOpenTarget(args As String()) As String
        If args Is Nothing OrElse args.Length <= 1 Then
            Return Nothing
        End If

        For i As Integer = 1 To args.Length - 1
            Dim arg As String = If(args(i), "")

            If String.Equals(arg, "--open", StringComparison.OrdinalIgnoreCase) Then
                If i + 1 <= args.Length - 1 Then
                    Return NormalizeTarget(args(i + 1))
                End If

                Return Nothing
            End If

            If arg.StartsWith("--open=", StringComparison.OrdinalIgnoreCase) Then
                Return NormalizeTarget(arg.Substring("--open=".Length))
            End If
        Next

        ' 裸路径：资源管理器/拖拽直接放到命令行里
        For i As Integer = 1 To args.Length - 1
            Dim arg As String = If(args(i), "")

            If Not arg.StartsWith("--", StringComparison.Ordinal) Then
                Dim target As String = NormalizeTarget(arg)

                If target IsNot Nothing Then
                    Return target
                End If
            End If
        Next

        Return Nothing
    End Function

    ''' <summary>
    ''' 规范化命令行里的路径：去引号、补驱动器根目录的尾斜杠，并确认真实存在。
    ''' 
    ''' 驱动器根目录（<c>G:\</c>）作为 <c>%1</c> 传入时，命令行的 <c>"G:\"</c>
    ''' 可能被解析成 <c>G:"</c>——这里把末尾的引号去掉，并把 <c>G:</c> 补回 <c>G:\</c>。
    ''' </summary>
    Public Function NormalizeTarget(raw As String) As String
        If String.IsNullOrWhiteSpace(raw) Then
            Return Nothing
        End If

        Dim quote As Char = ChrW(34)
        Dim text As String = raw.Trim()

        text = text.TrimEnd(quote)
        text = text.Trim(New Char() {quote, " "c})

        If text.Length = 0 Then
            Return Nothing
        End If

        If Regex.IsMatch(text, "^[A-Za-z]:$") Then
            text &= "\"
        End If

        Try
            Dim full As String = IO.Path.GetFullPath(text)

            If IO.Directory.Exists(full) Then
                Return full
            End If
        Catch
        End Try

        Return Nothing
    End Function

End Module
