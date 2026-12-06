Imports System.IO
Imports System.Text.Json.Nodes

''' <summary>
''' 工作区文件浏览：目录树按层枚举、读取产物记录、用系统程序打开文件。
''' 
''' 这三条命令都只碰**当前工作区**：路径先经 <see cref="AppResourceServer.ResolveWorkspacePath"/>
''' 校验（拒绝 <c>..</c>、盘符与 <c>.harness</c>），磁盘枚举放到后台线程，
''' 避免拖住 UI。文件内容本身不走 JSON 消息，而是由 <c>/__file/</c> 资源路由
''' 以二进制下发，见 <see cref="AppResourceServer"/>。
''' </summary>
Public Module WorkspaceCommands

    ''' <summary>单层目录一次最多返回的条目数。</summary>
    Private Const DefaultLimit As Integer = 500

    ''' <summary>
    ''' 枚举时跳过的名字：会话日志、版本库、依赖与构建产物。
    ''' </summary>
    Private ReadOnly ExcludedNames As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase) From {
        Harness.Sandbox.ArtifactFolder,
        ".git",
        ".vs",
        ".venv",
        "__pycache__",
        "node_modules",
        "bin",
        "obj"
    }

    Public Sub Register(router As CommandRouter, context As WorkbenchContext)

        Call router.Register("workspace.tree",
            Function(args As JsonObject) As Task(Of String)
                Dim relative As String = BridgeProtocol.Str(args, "path")
                Dim limit As Integer = BridgeProtocol.Int(args, "limit", DefaultLimit)

                Return Task.Run(Function() ListFolder(context.Workspace, relative, limit))
            End Function)

        Call router.Register("workspace.artifacts",
            Function(args As JsonObject) As Task(Of String)
                Dim sessionId As String = BridgeProtocol.Str(args, "sessionId")

                Return Task.Run(Function() ReadArtifacts(context, sessionId))
            End Function)

        Call router.Register("workspace.open-external",
            Function(args As JsonObject) As Task(Of String)
                Dim relative As String = BridgeProtocol.Str(args, "path")

                Return Task.Run(Function() OpenExternal(context, relative))
            End Function)

    End Sub

    ' ========================================================================
    ' workspace.tree
    ' ========================================================================

    ''' <summary>
    ''' 列出工作区内某一层目录，返回 <see cref="BridgeProtocol.Ok"/> 包裹的 JSON。
    ''' 只列一层：树的展开由前端逐层请求。
    ''' </summary>
    Friend Function ListFolder(root As String, relative As String, limit As Integer) As String
        If String.IsNullOrWhiteSpace(root) Then
            Return BridgeProtocol.Fail("no workspace is open")
        End If

        root = IO.Path.GetFullPath(root).TrimEnd(IO.Path.DirectorySeparatorChar, IO.Path.AltDirectorySeparatorChar)

        Dim fullPath As String = Nothing

        If String.IsNullOrWhiteSpace(relative) Then
            ' 空路径就是工作区根：目录树的第一层
            fullPath = root
        Else
            Dim rejection As String = AppResourceServer.ResolveWorkspacePath(root, relative, fullPath)

            If rejection IsNot Nothing Then
                Return BridgeProtocol.Fail(rejection)
            End If
        End If

        If Not Directory.Exists(fullPath) Then
            Return BridgeProtocol.Fail($"'{relative}' is not a folder inside the workspace")
        End If

        If limit <= 0 Then
            limit = DefaultLimit
        ElseIf limit > 2000 Then
            limit = 2000
        End If

        Try
            Dim items As New List(Of FileSystemInfo)()
            Dim info As New DirectoryInfo(fullPath)

            For Each dir As DirectoryInfo In info.EnumerateDirectories()
                If Not IsExcluded(dir) Then
                    Call items.Add(dir)
                End If
            Next

            For Each file As FileInfo In info.EnumerateFiles()
                If Not file.Attributes.HasFlag(FileAttributes.ReparsePoint) Then
                    Call items.Add(file)
                End If
            Next

            Dim entries As New JsonArray()
            Dim truncated As Boolean = False

            For Each item As FileSystemInfo In items.OrderBy(Function(x) If(TypeOf x Is DirectoryInfo, 0, 1)).
                                                         ThenBy(Function(x) x.Name, StringComparer.OrdinalIgnoreCase)

                If entries.Count >= limit Then
                    truncated = True
                    Exit For
                End If

                Call entries.Add(Project(item, root))
            Next

            Dim current As String = If(String.IsNullOrWhiteSpace(relative), "", NormalizeRelative(relative))

            Return BridgeProtocol.Ok(BridgeProtocol.J(
                "workspace", root,
                "path", current,
                "entries", entries,
                "truncated", truncated))
        Catch ex As Exception
            Return BridgeProtocol.Fail($"cannot list '{fullPath}': {ex.Message}")
        End Try
    End Function

    Private Function IsExcluded(dir As DirectoryInfo) As Boolean
        If ExcludedNames.Contains(dir.Name) Then
            Return True
        End If

        Return dir.Attributes.HasFlag(FileAttributes.ReparsePoint)
    End Function

    Private Function Project(item As FileSystemInfo, root As String) As JsonObject
        Dim folder As DirectoryInfo = TryCast(item, DirectoryInfo)
        Dim relative As String = item.FullName.Substring(root.Length).TrimStart("\"c, "/"c).Replace("\"c, "/"c)

        If folder IsNot Nothing Then
            Return BridgeProtocol.J(
                "name", item.Name,
                "path", relative,
                "isDir", True,
                "size", 0L,
                "modifiedAt", item.LastWriteTimeUtc.ToString("o"),
                "ext", "")
        End If

        Dim file As FileInfo = DirectCast(item, FileInfo)

        Return BridgeProtocol.J(
            "name", file.Name,
            "path", relative,
            "isDir", False,
            "size", file.Length,
            "modifiedAt", file.LastWriteTimeUtc.ToString("o"),
            "ext", If(IO.Path.GetExtension(file.Name), "").ToLowerInvariant())
    End Function

    Private Function NormalizeRelative(relative As String) As String
        Return relative.Trim().Replace("\"c, "/"c).Trim("/"c)
    End Function

    ' ========================================================================
    ' workspace.artifacts
    ' ========================================================================

    Private Function ReadArtifacts(context As WorkbenchContext, sessionId As String) As String
        Dim store As SessionStore = context.Store

        If store Is Nothing Then
            Return BridgeProtocol.Fail("no workspace is open")
        End If

        If String.IsNullOrWhiteSpace(sessionId) Then
            Dim current As AgentSession = context.Current

            If current Is Nothing Then
                Return BridgeProtocol.Fail("there is no active session")
            End If

            sessionId = current.SessionId
        End If

        Dim path As String = store.ArtifactsFile(sessionId)
        Dim turns As JsonArray = TurnArtifacts.Load(path)

        Return BridgeProtocol.Ok(BridgeProtocol.J(
            "sessionId", sessionId,
            "file", path,
            "turns", turns))
    End Function

    ' ========================================================================
    ' workspace.open-external
    ' ========================================================================

    Private Function OpenExternal(context As WorkbenchContext, relative As String) As String
        Dim root As String = context.Workspace

        If String.IsNullOrWhiteSpace(root) Then
            Return BridgeProtocol.Fail("no workspace is open")
        End If

        Dim fullPath As String = Nothing
        Dim rejection As String = AppResourceServer.ResolveWorkspacePath(root, relative, fullPath)

        If rejection IsNot Nothing Then
            Return BridgeProtocol.Fail(rejection)
        End If

        If Not File.Exists(fullPath) Then
            Return BridgeProtocol.Fail($"'{relative}' is not a file inside the workspace")
        End If

        Try
            Call Process.Start(New ProcessStartInfo(fullPath) With {.UseShellExecute = True})
        Catch ex As Exception
            Return BridgeProtocol.Fail($"cannot open '{fullPath}': {ex.Message}")
        End Try

        Return BridgeProtocol.Ok(BridgeProtocol.J("path", fullPath))
    End Function

End Module
