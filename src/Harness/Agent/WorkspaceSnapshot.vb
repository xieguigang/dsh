Imports System.IO

''' <summary>
''' 工作区的轻量快照：只记录每个文件的相对路径与 (size, lastWriteUtcTicks)，
''' 用来在回合前后比对出本轮**新增 / 修改 / 删除**的文件。
''' 
''' 为什么不用工具调用日志：工作台只向模型开放 5 个技能工具，<c>write</c> /
''' <c>edit</c> 根本没有注册，而 <c>execute_skill_script</c> 的日志里只有
''' <c>workingDir</c> 与 stdout，无法枚举脚本真正写出的文件。快照比对与格式无关，
''' 也是唯一能覆盖"技能脚本产出"的办法。
''' 
''' 取舍：同一回合内用户手改的文件同样会被记为变更，所以界面文案用"本轮变更"；
''' 改名表现为 deleted + added。快照本身有深度与条目上限，且跳过重解析点，
''' 异常一律吞掉——它绝不能影响回合结果。
''' </summary>
Friend NotInheritable Class WorkspaceSnapshot

    ''' <summary>递归深度上限。</summary>
    Public Const MaxDepth As Integer = 12

    ''' <summary>条目总数上限。</summary>
    Public Const MaxEntries As Integer = 50000

    ''' <summary>与目录树一致的排除项。</summary>
    Private Shared ReadOnly ExcludedNames As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase) From {
        Harness.Sandbox.ArtifactFolder,
        ".git",
        ".vs",
        ".venv",
        "__pycache__",
        "node_modules",
        "bin",
        "obj"
    }

    ''' <summary>一个文件的指纹。</summary>
    Public Structure FileStamp

        Public Size As Long

        Public ModifiedTicks As Long

    End Structure

    ''' <summary>变更清单里的一条。</summary>
    Public Class ChangedFile

        Public Property Path As String

        Public Property Size As Long

    End Class

    ''' <summary>一次比对的结果。</summary>
    Public Class WorkspaceChange

        Public Property Added As New List(Of ChangedFile)

        Public Property Modified As New List(Of ChangedFile)

        Public Property Deleted As New List(Of ChangedFile)

        Public ReadOnly Property IsEmpty As Boolean
            Get
                Return Added.Count = 0 AndAlso Modified.Count = 0 AndAlso Deleted.Count = 0
            End Get
        End Property

    End Class

    ''' <summary>
    ''' 采集一份快照。工作区不存在或不可读时返回空表，从不抛异常。
    ''' </summary>
    Public Shared Function Capture(root As String) As Dictionary(Of String, FileStamp)
        Dim result As New Dictionary(Of String, FileStamp)(StringComparer.OrdinalIgnoreCase)

        If String.IsNullOrWhiteSpace(root) OrElse Not Directory.Exists(root) Then
            Return result
        End If

        Dim full As String = IO.Path.GetFullPath(root).TrimEnd(IO.Path.DirectorySeparatorChar, IO.Path.AltDirectorySeparatorChar)

        Call Walk(full, full, 0, result)

        Return result
    End Function

    Private Shared Sub Walk(folder As String, root As String, depth As Integer, result As Dictionary(Of String, FileStamp))
        If depth > MaxDepth OrElse result.Count >= MaxEntries Then
            Return
        End If

        Try
            For Each file As String In Directory.EnumerateFiles(folder)
                If result.Count >= MaxEntries Then
                    Return
                End If

                Try
                    Dim info As New FileInfo(file)

                    If info.Attributes.HasFlag(FileAttributes.ReparsePoint) Then
                        Continue For
                    End If

                    Dim relative As String = file.Substring(root.Length).TrimStart("\"c, "/"c).Replace("\"c, "/"c)

                    result(relative) = New FileStamp With {
                        .Size = info.Length,
                        .ModifiedTicks = info.LastWriteTimeUtc.Ticks
                    }
                Catch
                    ' 单个文件读不到（被占用、无权限）就跳过，不影响其它文件
                End Try
            Next
        Catch
        End Try

        Try
            For Each dir As String In Directory.EnumerateDirectories(folder)
                Try
                    Dim info As New DirectoryInfo(dir)

                    If ExcludedNames.Contains(info.Name) OrElse info.Attributes.HasFlag(FileAttributes.ReparsePoint) Then
                        Continue For
                    End If
                Catch
                    Continue For
                End Try

                Call Walk(dir, root, depth + 1, result)

                If result.Count >= MaxEntries Then
                    Return
                End If
            Next
        Catch
        End Try
    End Sub

    ''' <summary>按相对路径比较两份快照，返回新增 / 修改 / 删除三类。</summary>
    Public Shared Function Diff(before As Dictionary(Of String, FileStamp),
                                after As Dictionary(Of String, FileStamp)) As WorkspaceChange

        Dim change As New WorkspaceChange()

        If after IsNot Nothing Then
            For Each entry As KeyValuePair(Of String, FileStamp) In after
                Dim previous As FileStamp

                If before Is Nothing OrElse Not before.TryGetValue(entry.Key, previous) Then
                    Call change.Added.Add(New ChangedFile With {.Path = entry.Key, .Size = entry.Value.Size})
                ElseIf previous.Size <> entry.Value.Size OrElse previous.ModifiedTicks <> entry.Value.ModifiedTicks Then
                    Call change.Modified.Add(New ChangedFile With {.Path = entry.Key, .Size = entry.Value.Size})
                End If
            Next
        End If

        If before IsNot Nothing Then
            For Each entry As KeyValuePair(Of String, FileStamp) In before
                If after Is Nothing OrElse Not after.ContainsKey(entry.Key) Then
                    Call change.Deleted.Add(New ChangedFile With {.Path = entry.Key, .Size = entry.Value.Size})
                End If
            Next
        End If

        SortInPlace(change.Added)
        SortInPlace(change.Modified)
        SortInPlace(change.Deleted)

        Return change
    End Function

    Private Shared Sub SortInPlace(items As List(Of ChangedFile))
        items.Sort(Function(a, b) String.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase))
    End Sub

End Class
