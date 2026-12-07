Option Infer On

Imports System.Collections.Generic
Imports System.Drawing
Imports System.Drawing.Imaging
Imports System.IO
Imports System.Runtime.InteropServices

''' <summary>
''' 从 Windows 文件关联中取出扩展名对应的图标，并统一转成 PNG 字节交给页面。
''' 
''' 做法是 <c>Shell32.SHGetFileInfo</c> + <c>SHGFI_USEFILEATTRIBUTES</c>：
''' 只凭扩展名就能拿到「双击这个文件时资源管理器会显示的那个图标」，
''' 因此不需要文件真的存在，也不会触发任何文件读取。
''' 
''' 结果按扩展名缓存（图标很少、重复请求很多），落盘与否由资源服务器决定。
''' </summary>
Public Module ShellFileIcons

    Private Const SHGFI_ICON As Integer = &H100
    Private Const SHGFI_LARGEICON As Integer = &H0
    Private Const SHGFI_USEFILEATTRIBUTES As Integer = &H10
    Private Const FILE_ATTRIBUTE_NORMAL As Integer = &H80

    Private Const MaxCachedExtensions As Integer = 512

    <StructLayout(LayoutKind.Sequential, CharSet:=CharSet.Unicode)>
    Private Structure SHFILEINFO
        Public hIcon As IntPtr
        Public iIcon As Integer
        Public dwAttributes As UInteger

        <MarshalAs(UnmanagedType.ByValTStr, SizeConst:=260)>
        Public szDisplayName As String

        <MarshalAs(UnmanagedType.ByValTStr, SizeConst:=80)>
        Public szTypeName As String
    End Structure

    <DllImport("shell32.dll", CharSet:=CharSet.Unicode, SetLastError:=True)>
    Private Function SHGetFileInfoW(pszPath As String,
                                    dwFileAttributes As Integer,
                                    ByRef psfi As SHFILEINFO,
                                    cbFileInfo As Integer,
                                    uFlags As Integer) As IntPtr
    End Function

    <DllImport("user32.dll", SetLastError:=True)>
    Private Function DestroyIcon(hIcon As IntPtr) As Boolean
    End Function

    ReadOnly _sync As New Object()
    ReadOnly _cache As New Dictionary(Of String, Byte())(StringComparer.OrdinalIgnoreCase)

    ''' <summary>
    ''' 取某个扩展名对应的系统图标 PNG 字节。
    ''' </summary>
    ''' <param name="extension">
    ''' 不带点的小写扩展名（<c>"txt"</c>、<c>"png"</c>）；空字符串表示通用文件图标。
    ''' </param>
    ''' <returns>PNG 字节；取不到系统图标时返回内置的占位文档图标。</returns>
    Public Function GetIconPng(extension As String) As Byte()
        Dim key As String = Normalize(extension)

        SyncLock _sync
            Dim cached As Byte() = Nothing

            If _cache.TryGetValue(key, cached) Then
                Return cached
            End If
        End SyncLock

        Dim png As Byte() = Extract(key)

        SyncLock _sync
            If _cache.Count < MaxCachedExtensions Then
                _cache(key) = png
            End If
        End SyncLock

        Return png
    End Function

    ''' <summary>
    ''' 把 URL 片段规范成扩展名：去掉前导点与空白，只接受字母 / 数字 / <c>-</c> / <c>_</c>。
    ''' 任何可疑输入都退化成通用图标，避免被当成路径传给 shell。
    ''' </summary>
    Public Function Normalize(extension As String) As String
        Dim text As String = If(extension, "").Trim().TrimStart("."c).ToLowerInvariant()

        If text.Length = 0 OrElse text.Length > 16 Then
            Return ""
        End If

        For Each ch As Char In text
            If Not (Char.IsLetterOrDigit(ch) OrElse ch = "-"c OrElse ch = "_"c) Then
                Return ""
            End If
        Next

        Return text
    End Function

    ' ========================================================================
    ' extraction
    ' ========================================================================

    Private Function Extract(extension As String) As Byte()
        Dim hIcon As IntPtr = IntPtr.Zero

        Try
            ' 假文件名：SHGetFileInfo 只用到扩展名，不会去打开它
            Dim probe As String = If(extension.Length = 0, "harness-generic-file", "harness-file." & extension)
            Dim info As New SHFILEINFO()
            Dim flags As Integer = SHGFI_ICON Or SHGFI_LARGEICON Or SHGFI_USEFILEATTRIBUTES

            Dim answered As IntPtr = SHGetFileInfoW(probe, FILE_ATTRIBUTE_NORMAL, info,
                                                    Marshal.SizeOf(Of SHFILEINFO)(), flags)

            If answered = IntPtr.Zero OrElse info.hIcon = IntPtr.Zero Then
                Return FallbackPng()
            End If

            hIcon = info.hIcon

            Using icon As Icon = Icon.FromHandle(hIcon)
                Using bitmap As Bitmap = icon.ToBitmap()
                    Return ToPng(bitmap)
                End Using
            End Using
        Catch ex As Exception
            Call WorkbenchLog.Write("icons", $"shell icon extraction failed for '{extension}': {ex.Message}")

            Return FallbackPng()
        Finally
            ' Icon.FromHandle 不拥有句柄，必须自己销毁
            If hIcon <> IntPtr.Zero Then
                Call DestroyIcon(hIcon)
            End If
        End Try
    End Function

    Private Function ToPng(bitmap As Bitmap) As Byte()
        Using stream As New MemoryStream()
            bitmap.Save(stream, ImageFormat.Png)

            Return stream.ToArray()
        End Using
    End Function

    ''' <summary>系统图标取不到时的兜底：一个 32×32 的灰色文档形状。</summary>
    Private Function FallbackPng() As Byte()
        Using bitmap As New Bitmap(32, 32)
            Using canvas As Graphics = Graphics.FromImage(bitmap)
                canvas.Clear(Color.Transparent)

                Using page As New SolidBrush(Color.FromArgb(255, 242, 242, 242))
                    canvas.FillRectangle(page, 7, 3, 18, 26)
                End Using

                Using outline As New Pen(Color.FromArgb(255, 160, 160, 160), 1.4F)
                    canvas.DrawRectangle(outline, 7, 3, 18, 26)
                    canvas.DrawLine(outline, 11, 11, 21, 11)
                    canvas.DrawLine(outline, 11, 16, 21, 16)
                    canvas.DrawLine(outline, 11, 21, 18, 21)
                End Using
            End Using

            Return ToPng(bitmap)
        End Using
    End Function

End Module
