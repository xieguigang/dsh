Imports System.IO
Imports System.Text
Imports System.Text.Json.Nodes
Imports System.Text.RegularExpressions

''' <summary>
''' Git 仓库的只读查询，以及把 <c>.harness</c> 排除出仓库的保护逻辑。
''' 
''' 所有结果都直接组装成 <see cref="JsonObject"/>（与其它命令一样经
''' <see cref="BridgeProtocol.OkNode"/> 回给页面），页面不需要了解 git 的文本格式。
''' </summary>
Public Module GitRepository

    ''' <summary>允许传给 git 的提交哈希（完整或缩写），同时也是防参数注入的白名单。</summary>
    Private ReadOnly HashPattern As New Regex("^[0-9a-fA-F]{4,40}$", RegexOptions.Compiled)

    ''' <summary>未提交变更最多列出多少条，避免超大工作区把消息撑爆。</summary>
    Private Const MaxChanges As Integer = 200

    ' ========================================================================
    ' status
    ' ========================================================================

    ''' <summary>
    ''' 仓库概览：是否仓库、根目录、分支、上游、领先/落后提交数、未提交变更。
    ''' 不是仓库时 <c>repo=false</c>，但仍会在 <c>error</c> 里带上 git 无法启动的原因。
    ''' </summary>
    Public Function Status(workspace As String) As JsonObject
        Dim toplevel As GitResult = GitRunner.Run(workspace, New String() {"rev-parse", "--show-toplevel"})

        If toplevel.Failure IsNot Nothing Then
            Return BridgeProtocol.J("repo", False, "error", toplevel.Failure)
        End If

        If Not toplevel.Success OrElse String.IsNullOrWhiteSpace(toplevel.Output) Then
            Return BridgeProtocol.J("repo", False, "error", Nothing)
        End If

        Dim repoRoot As String = toplevel.Output.Trim()
        Dim statusRun As GitResult = GitRunner.Run(workspace, New String() {
            "status", "--porcelain=v1", "-z", "--branch", "--untracked-files=normal"
        })

        Dim branch As String = ""
        Dim upstream As String = ""
        Dim ahead As Integer = 0
        Dim behind As Integer = 0
        Dim changeCount As Integer = 0
        Dim truncated As Boolean = False
        Dim changes As New JsonArray()

        If statusRun.Success Then
            Dim records As String() = statusRun.Output.Split(ChrW(0))
            Dim index As Integer = 0

            While index < records.Length
                Dim record As String = records(index)

                index += 1

                If String.IsNullOrEmpty(record) Then
                    Continue While
                End If

                If record.StartsWith("## ", StringComparison.Ordinal) Then
                    Call ParseBranch(record.Substring(3), branch, upstream, ahead, behind)
                    Continue While
                End If

                If record.Length < 3 Then
                    Continue While
                End If

                changeCount += 1

                If changes.Count < MaxChanges Then
                    Call changes.Add(BridgeProtocol.J(
                        "code", record.Substring(0, 2).Trim(),
                        "path", record.Substring(3)))
                Else
                    truncated = True
                End If

                ' 重命名 / 复制在 -z 模式下用 NUL 分隔原路径与新路径，跳过后面那一项
                If record(0) = "R"c OrElse record(0) = "C"c Then
                    index += 1
                End If
            End While
        End If

        Return BridgeProtocol.J(
            "repo", True,
            "root", repoRoot,
            "branch", branch,
            "upstream", upstream,
            "ahead", ahead,
            "behind", behind,
            "changeCount", changeCount,
            "changes", changes,
            "truncated", truncated,
            "error", If(statusRun.Success, Nothing, Shorten(statusRun.ErrorText)))
    End Function

    ''' <summary>
    ''' 解析 <c>git status --branch</c> 的头部：
    ''' <c>main...origin/main [ahead 1, behind 2]</c>，以及空仓库的
    ''' <c>No commits yet on main</c> 与游离头 <c>HEAD (no branch)</c>。
    ''' </summary>
    Private Sub ParseBranch(text As String,
                            ByRef branch As String,
                            ByRef upstream As String,
                            ByRef ahead As Integer,
                            ByRef behind As Integer)

        Dim head As String = text
        Dim tracking As String = ""

        Dim bracket As Integer = head.IndexOf(" [", StringComparison.Ordinal)

        If bracket >= 0 Then
            tracking = head.Substring(bracket + 2).TrimEnd("]"c)
            head = head.Substring(0, bracket)
        End If

        Dim separator As Integer = head.IndexOf("...", StringComparison.Ordinal)

        If separator >= 0 Then
            branch = head.Substring(0, separator)
            upstream = head.Substring(separator + 3)
        Else
            branch = head
        End If

        If branch.StartsWith("No commits yet on ", StringComparison.OrdinalIgnoreCase) Then
            branch = branch.Substring("No commits yet on ".Length)
        ElseIf branch.StartsWith("Initial commit on ", StringComparison.OrdinalIgnoreCase) Then
            branch = branch.Substring("Initial commit on ".Length)
        ElseIf branch.Equals("HEAD (no branch)", StringComparison.OrdinalIgnoreCase) Then
            branch = "(detached)"
        End If

        Dim match As Match = Regex.Match(tracking, "ahead (\d+)")

        If match.Success Then
            ahead = Integer.Parse(match.Groups(1).Value)
        End If

        match = Regex.Match(tracking, "behind (\d+)")

        If match.Success Then
            behind = Integer.Parse(match.Groups(1).Value)
        End If
    End Sub

    ' ========================================================================
    ' log
    ' ========================================================================

    ''' <summary>
    ''' 提交历史（当前分支，最新的在前）。字段用 0x1f 分隔、记录用 0x1e 结尾，
    ''' 这样提交说明里的换行、逗号都不会破坏解析。
    ''' </summary>
    Public Function Log(workspace As String, limit As Integer) As JsonObject
        Dim format As String = "%H%x1f%h%x1f%an%x1f%ae%x1f%aI%x1f%s%x1f%D%x1f%P%x1e"
        Dim result As GitResult = GitRunner.Run(workspace, New String() {
            "log", $"--max-count={limit + 1}", "--pretty=tformat:" & format
        })

        If result.Failure IsNot Nothing Then
            Return BridgeProtocol.J("commits", New JsonArray(), "error", result.Failure)
        End If

        If Not result.Success Then
            Dim reason As String = result.ErrorText.Trim()
            Dim isEmpty As Boolean = reason.Length = 0 OrElse
                                     reason.IndexOf("does not have any commits", StringComparison.OrdinalIgnoreCase) >= 0

            Return BridgeProtocol.J(
                "commits", New JsonArray(),
                "empty", isEmpty,
                "error", If(isEmpty, Nothing, Shorten(reason)))
        End If

        Dim commits As New JsonArray()
        Dim truncated As Boolean = False

        For Each record As String In result.Output.Split(ChrW(30))
            Dim text As String = record.Trim(ChrW(10), ChrW(13), ChrW(0), " "c)

            If text.Length = 0 Then
                Continue For
            End If

            Dim fields As String() = text.Split(ChrW(31))

            If fields.Length < 8 Then
                Continue For
            End If

            If commits.Count >= limit Then
                truncated = True
                Exit For
            End If

            Call commits.Add(BridgeProtocol.J(
                "hash", fields(0),
                "short", fields(1),
                "author", fields(2),
                "email", fields(3),
                "date", fields(4),
                "subject", fields(5),
                "refs", fields(6),
                "parents", fields(7)))
        Next

        Return BridgeProtocol.J("commits", commits, "truncated", truncated)
    End Function

    ' ========================================================================
    ' commit
    ' ========================================================================

    ''' <summary>单次提交的详情：作者、时间、完整说明与逐个文件的增删行数。</summary>
    Public Function Commit(workspace As String, hash As String) As JsonObject
        If String.IsNullOrWhiteSpace(hash) OrElse Not HashPattern.IsMatch(hash.Trim()) Then
            Return BridgeProtocol.J("error", "invalid commit hash")
        End If

        Dim target As String = hash.Trim()
        Dim format As String = "%H%x1f%h%x1f%an%x1f%ae%x1f%aI%x1f%cn%x1f%cI%x1f%P%x1f%B"
        Dim head As GitResult = GitRunner.Run(workspace, New String() {
            "show", "-s", "--pretty=tformat:" & format, target
        })

        If head.Failure IsNot Nothing Then
            Return BridgeProtocol.J("error", head.Failure)
        End If

        If Not head.Success Then
            Return BridgeProtocol.J("error", Shorten(head.ErrorText))
        End If

        Dim fields As String() = head.Output.Split(ChrW(31))

        If fields.Length < 9 Then
            Return BridgeProtocol.J("error", "cannot parse the commit header")
        End If

        Dim message As String = String.Join(ChrW(31).ToString(), fields.Skip(8)).Trim()
        Dim subject As String = message.Split(ChrW(10))(0).Trim()
        Dim parents As New JsonArray()

        For Each parent As String In fields(7).Split(" "c)
            If parent.Length > 0 Then
                Call parents.Add(JsonValue.Create(parent))
            End If
        Next

        Dim files As New JsonArray()
        Dim additions As Long = 0
        Dim deletions As Long = 0
        Dim stat As GitResult = GitRunner.Run(workspace, New String() {
            "show", "--numstat", "--format=", "--no-color", target
        })

        If stat.Success Then
            For Each line As String In stat.Output.Split(ChrW(10))
                Dim text As String = line.TrimEnd(ChrW(13))

                If String.IsNullOrWhiteSpace(text) Then
                    Continue For
                End If

                Dim parts As String() = text.Split(ChrW(9))

                If parts.Length < 3 Then
                    Continue For
                End If

                Dim binary As Boolean = parts(0) = "-" AndAlso parts(1) = "-"
                Dim fileAdditions As Long = 0
                Dim fileDeletions As Long = 0

                If Not binary Then
                    Call Long.TryParse(parts(0), fileAdditions)
                    Call Long.TryParse(parts(1), fileDeletions)
                    additions += fileAdditions
                    deletions += fileDeletions
                End If

                Call files.Add(BridgeProtocol.J(
                    "path", String.Join(ChrW(9).ToString(), parts.Skip(2)),
                    "additions", fileAdditions,
                    "deletions", fileDeletions,
                    "binary", binary))
            Next
        End If

        Return BridgeProtocol.J(
            "hash", fields(0),
            "short", fields(1),
            "author", fields(2),
            "email", fields(3),
            "date", fields(4),
            "committer", fields(5),
            "committerDate", fields(6),
            "parents", parents,
            "subject", subject,
            "message", message,
            "files", files,
            "additions", additions,
            "deletions", deletions)
    End Function

    ' ========================================================================
    ' diff
    ' ========================================================================

    ''' <summary>
    ''' 某次提交里单个文件的 unified diff。
    ''' 
    ''' 路径先经 <see cref="AppResourceServer.ResolveWorkspacePath"/> 校验（禁止 <c>..</c>、
    ''' 盘符与 <c>.harness</c>），再用 <c>--</c> 分隔，git 不会把它当成选项。
    ''' </summary>
    Public Function Diff(workspace As String, hash As String, path As String) As JsonObject
        If String.IsNullOrWhiteSpace(hash) OrElse Not HashPattern.IsMatch(hash.Trim()) Then
            Return BridgeProtocol.J("error", "invalid commit hash")
        End If

        If String.IsNullOrWhiteSpace(path) Then
            Return BridgeProtocol.J("error", "a file path is required")
        End If

        Dim relative As String = path.Trim().Replace("\"c, "/"c)
        Dim fullPath As String = Nothing
        Dim rejection As String = AppResourceServer.ResolveWorkspacePath(workspace, relative, fullPath)

        If rejection IsNot Nothing Then
            Return BridgeProtocol.J("error", rejection)
        End If

        Dim result As GitResult = GitRunner.Run(workspace, New String() {
            "show", "--format=", "--no-color", "--no-ext-diff", "--find-renames",
            hash.Trim(), "--", relative
        })

        If result.Failure IsNot Nothing Then
            Return BridgeProtocol.J("error", result.Failure)
        End If

        If Not result.Success Then
            Return BridgeProtocol.J("error", Shorten(result.ErrorText))
        End If

        Dim text As String = result.Output.Replace(vbCrLf, vbLf)

        Return BridgeProtocol.J(
            "hash", hash.Trim(),
            "path", relative,
            "diff", text,
            "binary", text.IndexOf("Binary files ", StringComparison.Ordinal) >= 0,
            "exists", IO.File.Exists(fullPath))
    End Function

    ' ========================================================================
    ' .harness 忽略规则
    ' ========================================================================

    ''' <summary>
    ''' 如果工作区里已经有 <c>.gitignore</c>，确保它忽略 <c>.harness</c> 目录。
    ''' 
    ''' <list>
    '''   <item>没有 <c>.gitignore</c> 时什么也不做（不新建文件）；</item>
    '''   <item>已经存在 <c>.harness</c> / <c>.harness/</c> / <c>/.harness</c> 规则时直接返回 False；</item>
    '''   <item>保留原有编码与换行风格，只追加一行 <c>.harness/</c>。</item>
    ''' </list>
    ''' </summary>
    ''' <returns>实际追加了规则时返回 True。</returns>
    Public Function EnsureHarnessIgnored(workspace As String) As Boolean
        Dim file As String = IO.Path.Combine(workspace, ".gitignore")

        If Not IO.File.Exists(file) Then
            Return False
        End If

        Dim encoding As Encoding = DetectEncoding(file)
        Dim text As String = IO.File.ReadAllText(file, encoding)

        For Each line As String In text.Split(New String() {vbCrLf, vbLf, vbCr}, StringSplitOptions.None)
            Dim entry As String = line.Trim()

            If entry.Length = 0 OrElse entry.StartsWith("#"c) Then
                Continue For
            End If

            entry = entry.TrimEnd("/"c, "\"c)

            If String.Equals(entry, ".harness", StringComparison.OrdinalIgnoreCase) OrElse
               String.Equals(entry, "/.harness", StringComparison.OrdinalIgnoreCase) Then
                Return False
            End If
        Next

        Dim eol As String = If(text.Contains(vbCrLf), vbCrLf, vbLf)
        Dim separator As String = If(text.Length = 0 OrElse text.EndsWith(vbLf), "", eol)

        IO.File.WriteAllText(file, text & separator & ".harness/" & eol, encoding)

        Return True
    End Function

    ''' <summary>按 BOM 判断 .gitignore 的编码；没有 BOM 时按 UTF-8 处理。</summary>
    Private Function DetectEncoding(file As String) As Encoding
        Dim head(3) As Byte

        Try
            Using stream As New FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
                Dim count As Integer = stream.Read(head, 0, head.Length)

                If count >= 2 AndAlso head(0) = &HFF AndAlso head(1) = &HFE Then
                    Return New UnicodeEncoding(False, True)
                End If

                If count >= 2 AndAlso head(0) = &HFE AndAlso head(1) = &HFF Then
                    Return New UnicodeEncoding(True, True)
                End If

                If count >= 3 AndAlso head(0) = &HEF AndAlso head(1) = &HBB AndAlso head(2) = &HBF Then
                    Return New UTF8Encoding(True)
                End If
            End Using
        Catch
        End Try

        Return New UTF8Encoding(False)
    End Function

    Private Function Shorten(text As String) As String
        Dim oneLine As String = If(text, "").Replace(vbCrLf, " ").Replace(vbLf, " ").Trim()

        Return If(oneLine.Length <= 200, oneLine, oneLine.Substring(0, 200) & "…")
    End Function

End Module
