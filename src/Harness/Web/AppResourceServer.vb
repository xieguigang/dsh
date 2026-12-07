Imports System.IO
Imports System.Text
Imports Microsoft.Web.WebView2.Core
Imports Microsoft.Web.WebView2.WinForms

''' <summary>
''' 把 <c>dist\apps</c> 里的静态前端（html / css / js / 图片 / 字体）通过 WebView2 的
''' <see cref="CoreWebView2WebResourceRequestedEventArgs"/> 自定义响应提供给页面。
''' 
''' 虚拟域名固定为 <see cref="VirtualHost"/>，页面地址形如
''' <c>https://harness.local/index.html</c>。之所以自己实现而不复用
''' <see cref="WebViewLoader.NavigateToLargeString"/>：那个只把一段 HTML 内联成主文档，
''' 而工作台需要 css / js 作为**独立请求**返回，因此过滤器必须覆盖
''' <see cref="CoreWebView2WebResourceContext.All"/> 而不是只有 <c>Document</c>。
''' 
''' 安全：请求路径先做 URL 解码，再 <see cref="Path.GetFullPath"/> 并校验仍在
''' apps 根目录之下，从而拒绝 <c>..\</c> 之类的目录穿越；只放行白名单扩展名。
''' </summary>
Public Class AppResourceServer

    ''' <summary>前端资源所用的虚拟主机名。</summary>
    Public Const VirtualHost As String = "harness.local"

    ''' <summary>页面根地址，例如 <c>https://harness.local/</c>。</summary>
    Public Shared ReadOnly BaseUrl As String = $"https://{VirtualHost}/"

    ''' <summary>放行的扩展名 → Content-Type。</summary>
    Private Shared ReadOnly MimeTable As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase) From {
        {".html", "text/html; charset=utf-8"},
        {".htm", "text/html; charset=utf-8"},
        {".css", "text/css; charset=utf-8"},
        {".js", "text/javascript; charset=utf-8"},
        {".mjs", "text/javascript; charset=utf-8"},
        {".json", "application/json; charset=utf-8"},
        {".map", "application/json; charset=utf-8"},
        {".svg", "image/svg+xml; charset=utf-8"},
        {".png", "image/png"},
        {".jpg", "image/jpeg"},
        {".jpeg", "image/jpeg"},
        {".gif", "image/gif"},
        {".webp", "image/webp"},
        {".ico", "image/x-icon"},
        {".woff", "font/woff"},
        {".woff2", "font/woff2"},
        {".ttf", "font/ttf"},
        {".txt", "text/plain; charset=utf-8"},
        {".md", "text/markdown; charset=utf-8"},
        {".xml", "text/xml; charset=utf-8"}
    }

    ReadOnly _view As WebView2
    ReadOnly _root As String
    ReadOnly _assetsRoot As String
    ReadOnly _filter As String = $"*://{VirtualHost}/*"

    ''' <summary>
    ''' 当前工作区根目录的取值委托。工作区会随用户切换而变化，且
    ''' <see cref="AppResourceServer"/> 在工作区恢复之前就已创建，所以这里必须每次现取。
    ''' </summary>
    ReadOnly _workspace As Func(Of String)

    Dim _attached As Boolean
    Dim _lastError As String

    ''' <summary>把工作区文件提供给页面的保留前缀（<c>/__file/&lt;relative path&gt;</c>）。</summary>
    Public Const WorkspaceFilePrefix As String = "/__file/"

    ''' <summary>
    ''' 按扩展名下发系统文件图标的保留前缀（<c>/__fileicon/&lt;extension&gt;</c>）。
    ''' 图标由 <see cref="ShellFileIcons"/> 从 Windows 文件关联中取出。
    ''' </summary>
    Public Const FileIconPrefix As String = "/__fileicon/"

    ''' <summary>把 <c>dist\assets</c> 里的图标等静态素材提供给页面的前缀。</summary>
    Public Const AssetsPrefix As String = "/assets/"

    ''' <summary>单个工作区文件一次下发的上限（字节）。</summary>
    Public Const MaxWorkspaceFileBytes As Long = 32L * 1024 * 1024

    ''' <param name="view">已经完成 <c>EnsureCoreWebView2Async</c> 的 WebView2 控件。</param>
    ''' <param name="appsRoot">前端资源根目录（内含 index.html）。</param>
    ''' <param name="workspace">返回当前工作区根目录的委托；为空时 <c>/__file/</c> 一律 404。</param>
    Public Sub New(view As WebView2, appsRoot As String, Optional workspace As Func(Of String) = Nothing)
        If view Is Nothing Then
            Throw New ArgumentNullException(NameOf(view))
        End If

        _view = view
        _root = NormalizeRoot(appsRoot)
        _assetsRoot = ResolveAssetsRoot()
        _workspace = workspace
    End Sub

    ''' <summary>前端资源根目录的绝对路径。</summary>
    Public ReadOnly Property Root As String
        Get
            Return _root
        End Get
    End Property

    ''' <summary>最近一次响应失败的原因，供状态栏显示。</summary>
    Public ReadOnly Property LastError As String
        Get
            Return _lastError
        End Get
    End Property

    ''' <summary>首页地址。</summary>
    Public ReadOnly Property IndexUrl As String
        Get
            Return BaseUrl & "index.html"
        End Get
    End Property

    ''' <summary>注册资源过滤器与导航拦截。必须在 CoreWebView2 就绪后调用。</summary>
    Public Sub Attach()
        If _attached Then
            Return
        End If

        Dim core As CoreWebView2 = _view.CoreWebView2

        Call core.AddWebResourceRequestedFilter(_filter, CoreWebView2WebResourceContext.All)

        AddHandler core.WebResourceRequested, AddressOf OnWebResourceRequested
        AddHandler core.NavigationStarting, AddressOf OnNavigationStarting

        _attached = True
    End Sub

    ''' <summary>导航到前端首页（或指定页面）。</summary>
    Public Sub Navigate(Optional page As String = "index.html")
        If Not IO.File.Exists(Path.Combine(_root, page)) Then
            _lastError = $"the web ui file '{Path.Combine(_root, page)}' does not exist"

            Call _view.CoreWebView2.NavigateToString(BuildErrorPage(_lastError))
            Return
        End If

        Dim url As String = BaseUrl & page.Replace("\"c, "/"c).TrimStart("/"c)

        Call _view.CoreWebView2.Navigate(url)
    End Sub

    ''' <summary>撤销过滤器与事件订阅（窗体关闭时调用）。</summary>
    Public Sub Detach()
        If Not _attached OrElse _view Is Nothing OrElse _view.IsDisposed Then
            Return
        End If

        Try
            Dim core As CoreWebView2 = _view.CoreWebView2

            RemoveHandler core.WebResourceRequested, AddressOf OnWebResourceRequested
            RemoveHandler core.NavigationStarting, AddressOf OnNavigationStarting
            Call core.RemoveWebResourceRequestedFilter(_filter, CoreWebView2WebResourceContext.All)
        Catch
        End Try

        _attached = False
    End Sub

    ' ========================================================================
    ' resources
    ' ========================================================================

    Private Sub OnWebResourceRequested(sender As Object, e As CoreWebView2WebResourceRequestedEventArgs)
        Try
            Dim uri As New Uri(e.Request.Uri)

            If Not uri.Host.Equals(VirtualHost, StringComparison.OrdinalIgnoreCase) Then
                Return
            End If

            If Not String.Equals(e.Request.Method, "GET", StringComparison.OrdinalIgnoreCase) Then
                Call Respond(e, 405, "Method Not Allowed", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("only GET is supported"))
                Return
            End If

            Dim urlPath As String = Uri.UnescapeDataString(uri.AbsolutePath)

            ' 工作区文件走另一条根目录：必须在下面把路径改写成 '\' 之前分流
            If urlPath.StartsWith(WorkspaceFilePrefix, StringComparison.OrdinalIgnoreCase) Then
                Call ServeWorkspaceFile(e, urlPath.Substring(WorkspaceFilePrefix.Length))
                Return
            End If

            ' 系统文件图标：按扩展名现取，不读工作区
            If urlPath.StartsWith(FileIconPrefix, StringComparison.OrdinalIgnoreCase) Then
                Call ServeFileIcon(e, urlPath.Substring(FileIconPrefix.Length))
                Return
            End If

            ' 前端素材（dist\assets）走第三条根目录
            If urlPath.StartsWith(AssetsPrefix, StringComparison.OrdinalIgnoreCase) Then
                Call ServeAsset(e, urlPath.Substring(AssetsPrefix.Length))
                Return
            End If

            Dim relative As String = urlPath.Replace("/"c, "\"c).TrimStart("\"c)

            If String.IsNullOrEmpty(relative) OrElse relative.EndsWith("\"c) Then
                relative &= "index.html"
            End If

            Dim fullPath As String = Nothing
            Dim rejection As String = ResolveRequestPath(relative, fullPath)

            If rejection IsNot Nothing Then
                _lastError = rejection
                Call Respond(e, 403, "Forbidden", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(rejection))
                Return
            End If

            If Not IO.File.Exists(fullPath) Then
                _lastError = $"404: {relative}"
                Call Respond(e, 404, "Not Found", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(BuildErrorPage($"the web resource '{relative}' was not found under '{_root}'.")))
                Return
            End If

            Dim extension As String = Path.GetExtension(fullPath)
            Dim contentType As String = Nothing

            If Not MimeTable.TryGetValue(extension, contentType) Then
                _lastError = $"unsupported resource type: {extension}"

                ' 未在白名单内的文件不下发，避免把任意磁盘内容暴露给页面
                Call Respond(e, 415, "Unsupported Media Type", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes($"'{extension}' is not a servable web resource type"))
                Return
            End If

            Dim bytes As Byte() = IO.File.ReadAllBytes(fullPath)

            Call Respond(e, 200, "OK", contentType, bytes)
        Catch ex As Exception
            _lastError = ex.Message

            Try
                Call Respond(e, 500, "Internal Server Error", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(ex.Message))
            Catch
            End Try
        End Try
    End Sub

    ' ========================================================================
    ' workspace files
    ' ========================================================================

    ''' <summary>
    ''' 把工作区里的文件原样交给页面（<c>/__file/&lt;relative&gt;</c>）。
    ''' 
    ''' 只有"浏览器直接渲染也安全"的内容给出真实 MIME：图片与 PDF 由浏览器自己
    ''' 渲染；<c>.html/.svg/.js/.xml</c> 一律按 <c>text/plain</c>，避免工作区里的
    ''' 文档与工作台同源并拿到 <c>window.chrome.webview</c> 的能力。其余类型走
    ''' <c>application/octet-stream</c>，由前端按扩展名选择解析库。
    ''' </summary>
    Private Sub ServeWorkspaceFile(e As CoreWebView2WebResourceRequestedEventArgs, rawPath As String)
        Dim root As String = CurrentWorkspace()

        If String.IsNullOrEmpty(root) Then
            _lastError = "no workspace is open"
            Call Respond(e, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("no workspace is open"))
            Return
        End If

        Dim relative As String = rawPath.Replace("/"c, "\"c).TrimStart("\"c)

        If String.IsNullOrEmpty(relative) Then
            Call Respond(e, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("a file path is required"))
            Return
        End If

        Dim fullPath As String = Nothing
        Dim rejection As String = ResolveWorkspacePath(root, relative, fullPath)

        If rejection IsNot Nothing Then
            _lastError = rejection
            Call Respond(e, 403, "Forbidden", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(rejection))
            Return
        End If

        If Not IO.File.Exists(fullPath) Then
            _lastError = $"404: {relative}"
            Call Respond(e, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes($"'{relative}' was not found in the workspace."))
            Return
        End If

        Dim info As New FileInfo(fullPath)

        If info.Length > MaxWorkspaceFileBytes Then
            _lastError = $"413: {relative} is {info.Length} bytes"
            Call Respond(e, 413, "Payload Too Large", "text/plain; charset=utf-8",
                         Encoding.UTF8.GetBytes($"the file is {info.Length} bytes, above the {MaxWorkspaceFileBytes} byte preview limit."))
            Return
        End If

        Try
            Dim bytes As Byte() = IO.File.ReadAllBytes(fullPath)
            Call Respond(e, 200, "OK", WorkspaceContentType(Path.GetExtension(fullPath)), bytes)
        Catch ex As Exception
            _lastError = ex.Message
            Call Respond(e, 500, "Internal Server Error", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(ex.Message))
        End Try
    End Sub

    ''' <summary>
    ''' 按扩展名下发 Windows 文件关联图标（PNG）。扩展名由页面从文件条目里取，
    ''' 这里再做一次白名单化（<see cref="ShellFileIcons.Normalize"/>），不会触碰磁盘路径。
    ''' </summary>
    Private Sub ServeFileIcon(e As CoreWebView2WebResourceRequestedEventArgs, rawExtension As String)
        Try
            Dim png As Byte() = ShellFileIcons.GetIconPng(rawExtension)

            If png Is Nothing OrElse png.Length = 0 Then
                Call Respond(e, 404, "Not Found", "text/plain; charset=utf-8",
                             Encoding.UTF8.GetBytes("no icon could be extracted for this extension"))

                Return
            End If

            Call Respond(e, 200, "OK", "image/png", png, cacheControl:="public, max-age=86400")
        Catch ex As Exception
            _lastError = ex.Message

            Call Respond(e, 500, "Internal Server Error", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(ex.Message))
        End Try
    End Sub

    ''' <summary>下发 <c>dist\assets</c> 里的静态素材；只放行图片类型。</summary>
    Private Sub ServeAsset(e As CoreWebView2WebResourceRequestedEventArgs, rawPath As String)
        If String.IsNullOrEmpty(_assetsRoot) OrElse Not Directory.Exists(_assetsRoot) Then
            Call Respond(e, 404, "Not Found", "text/plain; charset=utf-8",
                         Encoding.UTF8.GetBytes("the assets folder does not exist"))

            Return
        End If

        Dim relative As String = rawPath.Replace("/"c, "\"c).TrimStart("\"c)

        If String.IsNullOrEmpty(relative) OrElse
           relative.IndexOf("..", StringComparison.Ordinal) >= 0 OrElse
           relative.IndexOf(":"c) >= 0 Then

            Call Respond(e, 403, "Forbidden", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("illegal asset path"))

            Return
        End If

        Dim fullPath As String

        Try
            fullPath = Path.GetFullPath(Path.Combine(_assetsRoot, relative))
        Catch ex As Exception
            Call Respond(e, 403, "Forbidden", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(ex.Message))

            Return
        End Try

        If Not fullPath.StartsWith(_assetsRoot & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) Then
            Call Respond(e, 403, "Forbidden", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("illegal asset path"))

            Return
        End If

        If Not IO.File.Exists(fullPath) Then
            Call Respond(e, 404, "Not Found", "text/plain; charset=utf-8",
                         Encoding.UTF8.GetBytes($"the asset '{relative}' was not found"))

            Return
        End If

        Dim extension As String = Path.GetExtension(fullPath).ToLowerInvariant()
        Dim contentType As String = Nothing

        ' 只允许图片素材，避免把 assets 目录当成任意文件的第二个出口
        Select Case extension
            Case ".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg", ".ico"
                If Not MimeTable.TryGetValue(extension, contentType) Then
                    contentType = "application/octet-stream"
                End If
            Case Else
                Call Respond(e, 415, "Unsupported Media Type", "text/plain; charset=utf-8",
                             Encoding.UTF8.GetBytes($"'{extension}' is not a servable asset type"))

                Return
        End Select

        Try
            Call Respond(e, 200, "OK", contentType, IO.File.ReadAllBytes(fullPath), cacheControl:="public, max-age=3600")
        Catch ex As Exception
            _lastError = ex.Message

            Call Respond(e, 500, "Internal Server Error", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(ex.Message))
        End Try
    End Sub

    Private Function CurrentWorkspace() As String
        If _workspace Is Nothing Then
            Return Nothing
        End If

        Try
            Dim root As String = _workspace()

            If String.IsNullOrWhiteSpace(root) Then
                Return Nothing
            End If

            Return NormalizeRoot(root)
        Catch
            Return Nothing
        End Try
    End Function

    ''' <summary>
    ''' 把请求的相对路径解析到工作区内。返回 Nothing 表示合法，否则是拒绝原因。
    ''' 与会话、工具日志同处一室的 <c>.harness</c> 不接受浏览。
    ''' </summary>
    Friend Shared Function ResolveWorkspacePath(root As String, relative As String, ByRef fullPath As String) As String
        fullPath = Nothing

        If relative.IndexOf("..", StringComparison.Ordinal) >= 0 Then
            Return $"illegal path '{relative}': parent directory traversal is not allowed"
        End If

        If relative.IndexOf(":"c) >= 0 Then
            Return $"illegal path '{relative}': drive or stream specifiers are not allowed"
        End If

        Dim segments As String() = relative.Split(New Char() {"\"c, "/"c}, StringSplitOptions.RemoveEmptyEntries)

        If segments.Length = 0 Then
            Return $"illegal path '{relative}': a file path is required"
        End If

        If String.Equals(segments(0), Harness.Sandbox.ArtifactFolder, StringComparison.OrdinalIgnoreCase) Then
            Return $"illegal path '{relative}': the '{Harness.Sandbox.ArtifactFolder}' folder holds session logs and is not browsable"
        End If

        Try
            fullPath = Path.GetFullPath(Path.Combine(root, relative))
        Catch ex As Exception
            Return $"illegal path '{relative}': {ex.Message}"
        End Try

        If fullPath.Equals(root, StringComparison.OrdinalIgnoreCase) Then
            Return $"illegal path '{relative}': a file path is required, not the workspace root"
        End If

        If Not fullPath.StartsWith(root & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) Then
            Return $"illegal path '{relative}': it escapes the workspace"
        End If

        Return Nothing
    End Function

    ''' <summary>
    ''' 工作区文件下发的 Content-Type。只对"浏览器直接渲染也安全"的类型给出真实
    ''' 媒体类型；主动内容（html/svg/js/xml）降级为纯文本。
    ''' </summary>
    Private Shared Function WorkspaceContentType(extension As String) As String
        Select Case If(extension, "").ToLowerInvariant()
            Case ".png"
                Return "image/png"
            Case ".jpg", ".jpeg"
                Return "image/jpeg"
            Case ".gif"
                Return "image/gif"
            Case ".webp"
                Return "image/webp"
            Case ".bmp"
                Return "image/bmp"
            Case ".ico"
                Return "image/x-icon"
            Case ".pdf"
                Return "application/pdf"
            Case ".txt", ".md", ".json", ".csv", ".tsv", ".log", ".yaml", ".yml"
                Return "text/plain; charset=utf-8"
            Case ".html", ".htm", ".svg", ".js", ".mjs", ".cjs", ".xml"
                ' 这些文档一旦按主动类型下发，就会与页面同源并获得 window.chrome.webview
                Return "text/plain; charset=utf-8"
            Case Else
                Return "application/octet-stream"
        End Select
    End Function

    ''' <summary>
    ''' 把请求的相对路径解析成 apps 根目录下的绝对路径。
    ''' 返回 Nothing 表示合法，否则返回拒绝原因。
    ''' </summary>
    ''' <param name="relative">已 URL 解码、已把 "/" 换成 "\" 的相对路径。</param>
    ''' <param name="fullPath">解析成功时的绝对路径（即使被拒绝也可能已赋值，便于日志）。</param>
    Private Function ResolveRequestPath(relative As String, ByRef fullPath As String) As String
        fullPath = Nothing

        If relative.IndexOf("..", StringComparison.Ordinal) >= 0 Then
            Return $"illegal path '{relative}': parent directory traversal is not allowed"
        End If

        If relative.IndexOf(":"c) >= 0 Then
            Return $"illegal path '{relative}': drive or stream specifiers are not allowed"
        End If

        Try
            fullPath = Path.GetFullPath(Path.Combine(_root, relative))
        Catch ex As Exception
            Return $"illegal path '{relative}': {ex.Message}"
        End Try

        If fullPath.Equals(_root, StringComparison.OrdinalIgnoreCase) Then
            Return Nothing
        End If

        If Not fullPath.StartsWith(_root & Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) Then
            Return $"illegal path '{relative}': it escapes the application root"
        End If

        Return Nothing
    End Function

    ''' <summary>用给定内容构造一次自定义响应。</summary>
    Private Sub Respond(e As CoreWebView2WebResourceRequestedEventArgs,
                        statusCode As Integer,
                        statusText As String,
                        contentType As String,
                        body As Byte(),
                        Optional extraHeaders As String = Nothing,
                        Optional cacheControl As String = "no-store, no-cache, must-revalidate")

        Dim deferral As CoreWebView2Deferral = e.GetDeferral()

        Try
            Dim environment As CoreWebView2Environment = _view.CoreWebView2.Environment
            Dim headers As String =
                $"Content-Type: {contentType}" & vbCrLf &
                "X-Content-Type-Options: nosniff" & vbCrLf &
                $"Cache-Control: {cacheControl}" & vbCrLf &
                "Access-Control-Allow-Origin: *"

            If If(cacheControl, "").StartsWith("no-store", StringComparison.OrdinalIgnoreCase) Then
                headers &= vbCrLf & "Pragma: no-cache"
            End If

            If Not String.IsNullOrEmpty(extraHeaders) Then
                headers &= vbCrLf & extraHeaders
            End If

            Dim stream As New MemoryStream(If(body, New Byte() {}), writable:=False)

            e.Response = environment.CreateWebResourceResponse(stream, statusCode, statusText, headers)
        Finally
            Call deferral.Complete()
        End Try
    End Sub

    ''' <summary>
    ''' 页内错误页：前端资源缺失时不能白屏，否则用户无法分辨是路径问题还是程序崩溃。
    ''' </summary>
    Private Shared Function BuildErrorPage(message As String) As String
        Dim sb As New StringBuilder()

        sb.AppendLine("<!DOCTYPE html><html lang=""zh-CN""><head><meta charset=""utf-8"">")
        sb.AppendLine("<title>Harness Workbench - resource error</title>")
        sb.AppendLine("<style>body{font-family:'Segoe UI','Noto Sans',sans-serif;background:#f8f8f8;color:#1f1f1f;padding:40px}")
        sb.AppendLine("h1{font-size:18px;font-weight:600;margin:0 0 12px}code{background:#e5e5e5;padding:2px 6px;border-radius:2px}")
        sb.AppendLine("p{font-size:13px;line-height:1.7;color:#6e6e6e;max-width:720px}</style></head><body>")
        sb.AppendLine("<h1>前端资源不可用 / web ui resource unavailable</h1>")
        sb.AppendLine($"<p><code>{System.Net.WebUtility.HtmlEncode(message)}</code></p>")
        sb.AppendLine("<p>请确认 <code>dist\apps</code> 目录与其中的 index.html、css、js 文件存在。</p>")
        sb.AppendLine("</body></html>")

        Return sb.ToString()
    End Function

    ' ========================================================================
    ' navigation
    ' ========================================================================

    ''' <summary>
    ''' 页面里点到的外部链接不在工作台内打开，交给系统默认浏览器，
    ''' 避免工作台被导航到任意站点后失去宿主绑定。
    ''' </summary>
    Private Sub OnNavigationStarting(sender As Object, e As CoreWebView2NavigationStartingEventArgs)
        If String.IsNullOrEmpty(e.Uri) Then
            Return
        End If

        If e.Uri.StartsWith(BaseUrl, StringComparison.OrdinalIgnoreCase) Then
            Return
        End If

        If e.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) OrElse
           e.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) Then

            Return
        End If

        e.Cancel = True

        Try
            Call Process.Start(New ProcessStartInfo(e.Uri) With {.UseShellExecute = True})
        Catch ex As Exception
            _lastError = $"cannot open the external link '{e.Uri}': {ex.Message}"
        End Try
    End Sub

    ' ========================================================================
    ' discovery
    ' ========================================================================

    ''' <summary>规范化根目录：去掉末尾分隔符（保留驱动器根的 "C:\"）。</summary>
    Private Shared Function NormalizeRoot(path As String) As String
        If String.IsNullOrWhiteSpace(path) Then
            Return IO.Path.GetFullPath(".")
        End If

        Dim full As String = IO.Path.GetFullPath(path)
        Dim trimmed As String = full.TrimEnd(IO.Path.DirectorySeparatorChar, IO.Path.AltDirectorySeparatorChar)

        If trimmed.Length > 2 Then
            full = trimmed
        End If

        Return full
    End Function

    ''' <summary>
    ''' 定位前端资源目录。构建输出在 <c>dist\bin</c>，因此运行态优先看
    ''' <c>&lt;exe&gt;\apps</c> 与 <c>&lt;exe&gt;\..\apps</c>；开发态则允许从
    ''' 更上层的 <c>dist\apps</c> 找到资源。
    ''' </summary>
    ''' <returns>第一个包含 index.html 的候选目录；都不存在时返回第一候选（由错误页提示）。</returns>
    Public Shared Function ResolveAppsRoot() As String
        Dim startup As String = App.StartupDirectory
        Dim candidates As New List(Of String) From {
            Path.Combine(startup, "apps"),
            Path.Combine(startup, "..", "apps"),
            Path.Combine(startup, "..", "..", "dist", "apps"),
            Path.Combine(startup, "..", "..", "..", "dist", "apps"),
            Path.Combine(startup, "..", "..", "..", "..", "dist", "apps")
        }

        For Each candidate As String In candidates
            Try
                Dim full As String = Path.GetFullPath(candidate)

                If IO.File.Exists(Path.Combine(full, "index.html")) Then
                    Return full
                End If
            Catch
            End Try
        Next

        Return Path.GetFullPath(candidates(0))
    End Function

    ''' <summary>
    ''' 定位前端静态素材目录（图标等）。素材与 <c>apps</c> 平级，位于 <c>dist\assets</c>，
    ''' 因此候选目录与 <see cref="ResolveAppsRoot"/> 同构，只是把最后一段换成 <c>assets</c>。
    ''' </summary>
    ''' <returns>第一个存在的候选目录；都不存在时返回第一候选。</returns>
    Public Shared Function ResolveAssetsRoot() As String
        Dim startup As String = App.StartupDirectory
        Dim candidates As New List(Of String) From {
            Path.Combine(startup, "assets"),
            Path.Combine(startup, "..", "assets"),
            Path.Combine(startup, "..", "..", "dist", "assets"),
            Path.Combine(startup, "..", "..", "..", "dist", "assets"),
            Path.Combine(startup, "..", "..", "..", "..", "dist", "assets")
        }

        For Each candidate As String In candidates
            Try
                Dim full As String = Path.GetFullPath(candidate)

                If Directory.Exists(full) Then
                    Return full
                End If
            Catch
            End Try
        Next

        Return Path.GetFullPath(candidates(0))
    End Function

End Class
