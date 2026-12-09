Option Infer On

Imports System.Diagnostics
Imports Microsoft.Win32

''' <summary>
''' Windows 资源管理器右键菜单注册：在文件夹、文件夹空白处与磁盘根目录上增加
''' 「在 Harness 工作台中打开」，点击后把路径以 <c>--open "&lt;path&gt;"</c> 传给新的进程。
''' 
''' 只写 <c>HKCU\Software\Classes</c>（当前用户），不需要管理员权限，
''' 也不会影响其他用户或系统级菜单。
''' </summary>
Public Module ExplorerContextMenu

    ''' <summary>右键菜单显示的文字。</summary>
    Public Const MenuText As String = "在 Harness 工作台中打开"

    ''' <summary>注册表里的菜单键名。</summary>
    Public Const MenuKey As String = "HarnessWorkbench"

    ''' <summary>右键点击文件夹。</summary>
    Public Const FolderKey As String = "Software\Classes\Directory\shell\" & MenuKey

    ''' <summary>右键点击文件夹内的空白处（当前目录用 %V）。</summary>
    Public Const BackgroundKey As String = "Software\Classes\Directory\Background\shell\" & MenuKey

    ''' <summary>右键点击磁盘根目录。</summary>
    Public Const DriveKey As String = "Software\Classes\Drive\shell\" & MenuKey

    ''' <summary>
    ''' 生成菜单命令：显式加引号，路径里有空格也能正确传给新进程。
    ''' </summary>
    ''' <param name="exePath">HarnessDev.exe 的绝对路径。</param>
    ''' <param name="placeholder">Explorer 的替换符：<c>%1</c>（目标文件夹）或 <c>%V</c>（当前目录）。</param>
    Public Function BuildCommand(exePath As String, placeholder As String) As String
        Return """" & exePath & """ --open """ & placeholder & """"
    End Function

    ''' <summary>
    ''' 当前进程真正可执行的路径。
    ''' 
    ''' <c>Microsoft.VisualBasic.App.ExecutablePath</c> 在 .NET 下返回的是入口程序集
    ''' （<c>HarnessDev.dll</c>），直接写进注册表会让资源管理器去“打开 dll”。
    ''' 这里优先取与程序集同目录的 apphost（<c>HarnessDev.exe</c>），再退回进程主模块。
    ''' </summary>
    Public Function CurrentExePath() As String
        Try
            Dim entry As Reflection.Assembly = Reflection.Assembly.GetEntryAssembly()

            If entry IsNot Nothing Then
                Dim location As String = entry.Location

                If Not String.IsNullOrWhiteSpace(location) Then
                    Dim appHost As String = IO.Path.ChangeExtension(location, ".exe")

                    If IO.File.Exists(appHost) Then
                        Return IO.Path.GetFullPath(appHost)
                    End If
                End If
            End If
        Catch
        End Try

        Try
            Using current As Process = Process.GetCurrentProcess()
                Dim mainModule As ProcessModule = current.MainModule

                If mainModule IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(mainModule.FileName) Then
                    Return IO.Path.GetFullPath(mainModule.FileName)
                End If
            End Using
        Catch
        End Try

        Return Microsoft.VisualBasic.App.ExecutablePath
    End Function

    ''' <summary>
    ''' 写入三个右键菜单键。成功返回 Nothing，失败返回可读原因。
    ''' </summary>
    Public Function Register(Optional exePath As String = Nothing) As String
        Dim exe As String = If(String.IsNullOrWhiteSpace(exePath), CurrentExePath(), exePath.Trim())

        If Not IO.File.Exists(exe) Then
            Return $"the executable '{exe}' does not exist"
        End If

        Try
            Call WriteMenuKey(FolderKey, exe, "%1", multiSelect:=True)
            Call WriteMenuKey(BackgroundKey, exe, "%V", multiSelect:=False)
            Call WriteMenuKey(DriveKey, exe, "%1", multiSelect:=True)

            Return Nothing
        Catch ex As Exception
            Return $"cannot register the Explorer menu: {ex.Message}"
        End Try
    End Function

    ''' <summary>移除三个右键菜单键。成功（或本来就不存在）返回 Nothing。</summary>
    Public Function Unregister() As String
        Try
            Call RemoveKeyTree(FolderKey)
            Call RemoveKeyTree(BackgroundKey)
            Call RemoveKeyTree(DriveKey)

            Return Nothing
        Catch ex As Exception
            Return $"cannot remove the Explorer menu: {ex.Message}"
        End Try
    End Function

    ''' <summary>三个菜单键都存在且命令非空时视为已注册。</summary>
    Public Function IsRegistered() As Boolean
        Return Not String.IsNullOrWhiteSpace(ReadCommand(FolderKey)) AndAlso
               Not String.IsNullOrWhiteSpace(ReadCommand(BackgroundKey)) AndAlso
               Not String.IsNullOrWhiteSpace(ReadCommand(DriveKey))
    End Function

    ''' <summary>
    ''' 注册项是否指向**当前**的 HarnessDev.exe。
    ''' 程序移动目录后旧的注册仍然存在，但命令路径会失效；设置页据此提示重新注册。
    ''' </summary>
    Public Function IsCurrent() As Boolean
        Dim exe As String = CurrentExePath()

        Return String.Equals(ReadCommand(FolderKey), BuildCommand(exe, "%1"), StringComparison.OrdinalIgnoreCase) AndAlso
               String.Equals(ReadCommand(BackgroundKey), BuildCommand(exe, "%V"), StringComparison.OrdinalIgnoreCase) AndAlso
               String.Equals(ReadCommand(DriveKey), BuildCommand(exe, "%1"), StringComparison.OrdinalIgnoreCase)
    End Function

    ''' <summary>单个菜单键的 <c>command</c> 默认值（未注册时为 Nothing）。</summary>
    Public Function ReadCommand(keyPath As String) As String
        Try
            Using key As RegistryKey = Registry.CurrentUser.OpenSubKey(keyPath & "\command")

                If key Is Nothing Then
                    Return Nothing
                End If

                Dim value As Object = key.GetValue(Nothing)

                Return If(value Is Nothing, Nothing, value.ToString())
            End Using
        Catch
            Return Nothing
        End Try
    End Function

    ''' <summary>供设置页展示的状态快照。</summary>
    Public Function Status() As Object
        Dim exe As String = CurrentExePath()

        Return New With {
            .registered = IsRegistered(),
            .current = IsCurrent(),
            .menuText = MenuText,
            .exe = exe,
            .command = ReadCommand(FolderKey),
            .backgroundCommand = ReadCommand(BackgroundKey),
            .driveCommand = ReadCommand(DriveKey),
            .expected = BuildCommand(exe, "%1"),
            .folderKey = "HKCU\" & FolderKey,
            .backgroundKey = "HKCU\" & BackgroundKey,
            .driveKey = "HKCU\" & DriveKey
        }
    End Function

    ' ========================================================================
    ' registry helpers
    ' ========================================================================

    Private Sub WriteMenuKey(keyPath As String, exe As String, placeholder As String, multiSelect As Boolean)
        Using key As RegistryKey = Registry.CurrentUser.CreateSubKey(keyPath, writable:=True)

            If key Is Nothing Then
                Throw New InvalidOperationException($"cannot create HKCU\{keyPath}")
            End If

            Call key.SetValue(Nothing, MenuText, RegistryValueKind.String)
            Call key.SetValue("Icon", exe & ",0", RegistryValueKind.String)

            If multiSelect Then
                ' Windows 11：多选文件夹时只显示一次，避免同一命令被调用多次
                Call key.SetValue("MultiSelectModel", "Single", RegistryValueKind.String)
            End If

            Using command As RegistryKey = key.CreateSubKey("command", writable:=True)

                If command Is Nothing Then
                    Throw New InvalidOperationException($"cannot create HKCU\{keyPath}\command")
                End If

                Call command.SetValue(Nothing, BuildCommand(exe, placeholder), RegistryValueKind.String)
            End Using
        End Using
    End Sub

    Private Sub RemoveKeyTree(keyPath As String)
        Try
            Call Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey:=False)
        Catch ex As Exception
            Throw New InvalidOperationException($"cannot delete HKCU\{keyPath}: {ex.Message}", ex)
        End Try
    End Sub

End Module
