Imports System.IO
Imports System.Text
Imports System.Text.Json
Imports Harness.SkillSystem

''' <summary>
''' 全局技能目录（<c>%LOCALAPPDATA%\HarnessDev\skills</c>）的管理门面。
''' 
''' 技能是工作台唯一的能力来源：工作台本身不注册任何内置工具，
''' 模型能做的所有事情都来自这里安装的 SKILL 插件。
''' 
''' 一个技能就是技能根目录下的一个子目录，形如：
''' <code>
''' skills\
'''   pdf-extract\
'''     SKILL.md          (YAML front matter: name / description / version / tags)
'''     manifest.yaml     (可选，声明 always_load 资源)
'''     scripts\*.py
'''     references\*.md
''' </code>
''' 
''' 禁用状态不通过移走目录表达，而是记在 <c>.disabled.json</c> 里：
''' 目录保持不变，扫描照常，只是禁用项不会进入系统提示词与 <c>list_skills</c>。
''' </summary>
Public Class SkillCatalog

    ''' <summary>技能根目录下的禁用名单文件。</summary>
    Private Const DisabledFile As String = ".disabled.json"

    ''' <summary>
    ''' 技能根目录下的播种名单：记录哪些随程序发布的技能已经复制进来过，
    ''' 这样用户删掉它们之后下次启动不会再自动复活。
    ''' </summary>
    Private Const SeededFile As String = ".seeded.json"

    ''' <summary>删除技能时的回收目录。</summary>
    Private Const TrashFolder As String = ".trash"

    ReadOnly _root As String
    Dim _manager As SkillManager
    Dim _disabled As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

    Public Sub New(root As String)
        If String.IsNullOrWhiteSpace(root) Then
            Throw New ArgumentNullException(NameOf(root))
        End If

        _root = IO.Path.GetFullPath(root)
        _manager = New SkillManager(_root)
    End Sub

    ''' <summary>技能根目录的绝对路径。</summary>
    Public ReadOnly Property Root As String
        Get
            Return _root
        End Get
    End Property

    ''' <summary>底层扫描/加载/执行门面（只读复用，工作台不修改它的行为）。</summary>
    Public ReadOnly Property Manager As SkillManager
        Get
            Return _manager
        End Get
    End Property

    ''' <summary>默认技能根目录：<c>%LOCALAPPDATA%\HarnessDev\skills</c>。</summary>
    Public Shared Function DefaultRoot() As String
        Return IO.Path.Combine(App.ProductProgramData, "skills")
    End Function

    ''' <summary>
    ''' 随程序发布的技能目录：构建输出里与 <c>apps</c> 并排的 <c>skills</c>
    ''' （也就是仓库的 <c>dist\skills</c>）。开发态则允许从更上层的 dist 找到。
    ''' </summary>
    ''' <returns>第一个含有 <c>*\SKILL.md</c> 的候选目录；都不存在时返回第一候选。</returns>
    Public Shared Function BundledRoot() As String
        Dim startup As String = App.StartupDirectory
        Dim candidates As New List(Of String)()

        Try
            Dim apps As String = AppResourceServer.ResolveAppsRoot()
            Call candidates.Add(IO.Path.GetFullPath(IO.Path.Combine(apps, "..", "skills")))
        Catch
        End Try

        Call candidates.Add(IO.Path.GetFullPath(IO.Path.Combine(startup, "skills")))
        Call candidates.Add(IO.Path.GetFullPath(IO.Path.Combine(startup, "..", "skills")))
        Call candidates.Add(IO.Path.GetFullPath(IO.Path.Combine(startup, "..", "..", "dist", "skills")))

        For Each candidate As String In candidates
            Try
                If Directory.Exists(candidate) AndAlso HasSkillPackages(candidate) Then
                    Return candidate
                End If
            Catch
            End Try
        Next

        Return candidates(0)
    End Function

    Private Shared Function HasSkillPackages(root As String) As Boolean
        For Each folder As String In Directory.GetDirectories(root)
            If IO.File.Exists(IO.Path.Combine(folder, "SKILL.md")) Then
                Return True
            End If
        Next

        Return False
    End Function

    ''' <summary>
    ''' 把随程序发布的技能复制进全局技能目录：只处理还没安装、也还没播种过
    ''' 的包，因此用户手动删除过的默认技能不会在下次启动时复活。
    ''' </summary>
    ''' <param name="bundledRoot">要播种的目录；留空则用 <see cref="BundledRoot"/>。</param>
    ''' <returns>本次实际安装的技能名。</returns>
    Public Function SeedBundled(Optional bundledRoot As String = Nothing) As List(Of String)
        Dim copied As New List(Of String)()
        Dim source As String = If(String.IsNullOrWhiteSpace(bundledRoot), SkillCatalog.BundledRoot(), IO.Path.GetFullPath(bundledRoot))

        If Not Directory.Exists(source) Then
            Return copied
        End If

        Dim seeded As HashSet(Of String) = LoadSeeded()

        For Each folder As String In Directory.GetDirectories(source).OrderBy(Function(path) path)
            Dim folderName As String = IO.Path.GetFileName(folder)

            If String.IsNullOrWhiteSpace(folderName) OrElse folderName.StartsWith(".") Then
                Continue For
            End If

            If Not IO.File.Exists(IO.Path.Combine(folder, "SKILL.md")) Then
                Continue For
            End If

            ' 已播种过（用户可能已经删掉）或同名目录已存在：都不覆盖
            If seeded.Contains(folderName) OrElse Directory.Exists(IO.Path.Combine(_root, folderName)) Then
                Continue For
            End If

            Try
                Dim installed As String = Import(folder)

                Call seeded.Add(folderName)
                Call copied.Add(installed)
            Catch ex As Exception
                Call Console.Error.WriteLine($"[skill] bundled skill '{folderName}' could not be seeded: {ex.Message}")
            End Try
        Next

        Call SaveSeeded(seeded)

        Return copied
    End Function

    ''' <summary>确保目录存在并完成首次扫描。</summary>
    Public Sub Initialize()
        If Not Directory.Exists(_root) Then
            Call Directory.CreateDirectory(_root)
        End If

        Call LoadDisabled()

        ' 随程序发布的默认技能（dist\skills）先播种到全局技能目录，再统一扫描
        Try
            Call SeedBundled()
        Catch ex As Exception
            Call Console.Error.WriteLine($"[skill] seeding the bundled skills failed: {ex.Message}")
        End Try

        Call Refresh()
    End Sub

    ''' <summary>重新扫描技能目录与禁用名单，返回扫描到的技能数量。</summary>
    Public Function Refresh() As Integer
        _manager = New SkillManager(_root)
        Call LoadDisabled()

        Return _manager.ScanSkills()
    End Function

    ''' <summary>是否被用户禁用。</summary>
    Public Function IsEnabled(name As String) As Boolean
        Return Not String.IsNullOrEmpty(name) AndAlso Not _disabled.Contains(name)
    End Function

    ''' <summary>
    ''' 参与提示词与工具枚举的技能：跳过内部共享包与被禁用的技能。
    ''' </summary>
    Public Function EnabledMetadata() As List(Of SkillMetadata)
        Return _manager.GetRoutableMetadata() _
            .Where(Function(m) IsEnabled(m.Name)) _
            .OrderBy(Function(m) m.Name) _
            .ToList()
    End Function

    ''' <summary>管理界面用的技能清单（含被禁用项）。</summary>
    Public Function List() As List(Of Object)
        Dim result As New List(Of Object)()

        For Each meta In _manager.GetAllMetadata().OrderBy(Function(m) m.Name)
            result.Add(Project(meta))
        Next

        Return result
    End Function

    ''' <summary>单个技能的完整详情，供详情面板渲染。</summary>
    Public Function Detail(name As String) As Object
        Dim meta As SkillMetadata = _manager.GetMetadata(name)

        If meta Is Nothing Then
            Return Nothing
        End If

        Dim definition As SkillDefinition = Nothing
        Dim loadError As String = Nothing

        Try
            definition = _manager.LoadFullSkill(meta.Name)
        Catch ex As Exception
            loadError = ex.Message
        End Try

        Dim resources As New List(Of Object)()

        Try
            For Each item In _manager.EnumerateResources(meta.Name)
                resources.Add(New With {
                    .relativePath = item.RelativePath,
                    .kind = item.Kind.ToString(),
                    .extension = item.Extension,
                    .sizeBytes = item.SizeBytes
                })
            Next
        Catch ex As Exception
            loadError = If(loadError, ex.Message)
        End Try

        Dim alwaysLoad As New List(Of String)()

        If definition IsNot Nothing AndAlso definition.Manifest IsNot Nothing Then
            alwaysLoad.AddRange(definition.Manifest.AlwaysLoad)
        End If

        Return New With {
            .name = meta.Name,
            .title = meta.Name,
            .description = meta.Description,
            .version = meta.Version,
            .author = meta.Author,
            .tags = meta.Tags,
            .folder = meta.FolderPath,
            .enabled = IsEnabled(meta.Name),
            .sharedPackage = meta.IsSharedPackage,
            .updatedAt = If(Directory.Exists(meta.FolderPath), Directory.GetLastWriteTime(meta.FolderPath).ToString("o"), Nothing),
            .body = Truncate(If(definition Is Nothing, "", definition.BodyMarkdown), 30000),
            .executionFlow = Truncate(If(definition Is Nothing, "", definition.ExecutionFlow), 8000),
            .inputSpec = Truncate(If(definition Is Nothing, "", definition.InputSpec), 8000),
            .outputSpec = Truncate(If(definition Is Nothing, "", definition.OutputSpec), 8000),
            .constraints = Truncate(If(definition Is Nothing, "", definition.Constraints), 8000),
            .resources = resources,
            .alwaysLoad = alwaysLoad,
            .loadError = loadError
        }
    End Function

    ''' <summary>启用 / 禁用技能，并写回 <c>.disabled.json</c>。</summary>
    Public Function SetEnabled(name As String, enabled As Boolean) As Boolean
        If String.IsNullOrEmpty(name) Then
            Return False
        End If

        If enabled Then
            Call _disabled.Remove(name)
        Else
            Call _disabled.Add(name)
        End If

        Call SaveDisabled()

        Return True
    End Function

    ''' <summary>
    ''' 从任意文件夹导入一个技能：要求源目录里有 SKILL.md，
    ''' 复制到技能根目录下的同名子目录，然后重新扫描确认 front matter 可解析。
    ''' </summary>
    ''' <returns>导入后 front matter 中声明的技能名。</returns>
    Public Function Import(folderPath As String) As String
        If String.IsNullOrWhiteSpace(folderPath) OrElse Not Directory.Exists(folderPath) Then
            Throw New ArgumentException("the selected folder does not exist: " & If(folderPath, "(null)"), NameOf(folderPath))
        End If

        Dim source As String = IO.Path.GetFullPath(folderPath).TrimEnd(IO.Path.DirectorySeparatorChar)
        Dim skillMd As String = IO.Path.Combine(source, "SKILL.md")

        If Not File.Exists(skillMd) Then
            Throw New InvalidOperationException($"'{source}' does not contain a SKILL.md and is not a skill package")
        End If

        Dim folderName As String = SafeName(IO.Path.GetFileName(source))
        Dim target As String = IO.Path.Combine(_root, folderName)

        If Directory.Exists(target) Then
            Throw New InvalidOperationException($"a skill folder named '{folderName}' already exists in '{_root}'")
        End If

        Call CopyFolder(source, target)

        Try
            Call Refresh()
        Catch ex As Exception
            Call MoveToTrash(target)
            Throw
        End Try

        Dim installed As SkillMetadata = _manager.GetAllMetadata() _
            .FirstOrDefault(Function(m) String.Equals(TrimPath(m.FolderPath), TrimPath(target), StringComparison.OrdinalIgnoreCase))

        If installed Is Nothing Then
            Call MoveToTrash(target)

            Throw New InvalidOperationException(
                "the imported folder was copied but its SKILL.md carries no parsable YAML front matter (name / description), so it was removed again.")
        End If

        Return installed.Name
    End Function

    ''' <summary>把技能整体移入 <c>.trash</c>，并从禁用名单里清除。</summary>
    Public Function Delete(name As String) As Boolean
        Dim meta As SkillMetadata = _manager.GetMetadata(name)

        If meta Is Nothing OrElse Not Directory.Exists(meta.FolderPath) Then
            Return False
        End If

        Call MoveToTrash(meta.FolderPath)
        Call _disabled.Remove(name)
        Call SaveDisabled()
        Call Refresh()

        Return True
    End Function

    ''' <summary>在资源管理器中打开技能目录。</summary>
    Public Sub OpenFolder(name As String)
        Dim folder As String = _root

        If Not String.IsNullOrEmpty(name) Then
            Dim meta As SkillMetadata = _manager.GetMetadata(name)

            If meta IsNot Nothing Then
                folder = meta.FolderPath
            End If
        End If

        If Not Directory.Exists(folder) Then
            Call Directory.CreateDirectory(folder)
        End If

        Call Process.Start(New ProcessStartInfo(folder) With {.UseShellExecute = True})
    End Sub

    ''' <summary>列出技能的脚本资源（执行工具的提示信息里会用）。</summary>
    Public Function Scripts(name As String) As List(Of String)
        Dim result As New List(Of String)()

        Try
            For Each item In _manager.EnumerateResources(name)
                If item.Kind = SkillResource.ResourceKind.Script Then
                    result.Add(item.RelativePath)
                End If
            Next
        Catch ex As Exception
            Call Console.Error.WriteLine($"[skill] enumerate resources of '{name}' failed: {ex.Message}")
        End Try

        Return result
    End Function

    ' ========================================================================
    ' internals
    ' ========================================================================

    ''' <summary>把一个 <see cref="SkillMetadata"/> 投影成界面用的匿名对象。</summary>
    Private Function Project(meta As SkillMetadata) As Object
        Dim scripts As New List(Of String)()
        Dim scriptFolder As String = IO.Path.Combine(meta.FolderPath, "scripts")

        Try
            If Directory.Exists(scriptFolder) Then
                For Each file In Directory.GetFiles(scriptFolder, "*", SearchOption.AllDirectories)
                    scripts.Add(file.Substring(meta.FolderPath.Length).TrimStart("\"c, "/"c).Replace("\"c, "/"c))
                Next
            End If
        Catch
        End Try

        Return New With {
            .name = meta.Name,
            .description = meta.Description,
            .version = meta.Version,
            .author = meta.Author,
            .tags = meta.Tags,
            .folder = meta.FolderPath,
            .enabled = IsEnabled(meta.Name),
            .sharedPackage = meta.IsSharedPackage,
            .scriptCount = scripts.Count,
            .hasManifest = File.Exists(IO.Path.Combine(meta.FolderPath, "manifest.yaml")),
            .updatedAt = If(Directory.Exists(meta.FolderPath), Directory.GetLastWriteTime(meta.FolderPath).ToString("o"), Nothing)
        }
    End Function

    Private Sub LoadDisabled()
        _disabled = New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

        Dim path As String = IO.Path.Combine(_root, DisabledFile)

        If Not File.Exists(path) Then
            Return
        End If

        Try
            Dim names As String() = JsonSerializer.Deserialize(Of String())(File.ReadAllText(path, Encoding.UTF8), BridgeProtocol.JsonOptions)

            If names IsNot Nothing Then
                For Each name In names
                    If Not String.IsNullOrWhiteSpace(name) Then
                        Call _disabled.Add(name.Trim())
                    End If
                Next
            End If
        Catch ex As Exception
            Call Console.Error.WriteLine($"[skill] cannot read '{path}': {ex.Message}")
        End Try
    End Sub

    Private Sub SaveDisabled()
        Try
            Dim path As String = IO.Path.Combine(_root, DisabledFile)

            Call File.WriteAllText(path, BridgeProtocol.Serialize(_disabled.OrderBy(Function(s) s).ToArray()), New UTF8Encoding(False))
        Catch ex As Exception
            Call Console.Error.WriteLine($"[skill] cannot write the disabled list: {ex.Message}")
        End Try
    End Sub

    Private Function LoadSeeded() As HashSet(Of String)
        Dim seeded As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        Dim path As String = IO.Path.Combine(_root, SeededFile)

        If Not File.Exists(path) Then
            Return seeded
        End If

        Try
            Dim names As String() = JsonSerializer.Deserialize(Of String())(File.ReadAllText(path, Encoding.UTF8), BridgeProtocol.JsonOptions)

            If names IsNot Nothing Then
                For Each name In names
                    If Not String.IsNullOrWhiteSpace(name) Then
                        Call seeded.Add(name.Trim())
                    End If
                Next
            End If
        Catch ex As Exception
            Call Console.Error.WriteLine($"[skill] cannot read '{path}': {ex.Message}")
        End Try

        Return seeded
    End Function

    Private Sub SaveSeeded(seeded As HashSet(Of String))
        Try
            Dim path As String = IO.Path.Combine(_root, SeededFile)

            Call File.WriteAllText(path, BridgeProtocol.Serialize(seeded.OrderBy(Function(s) s).ToArray()), New UTF8Encoding(False))
        Catch ex As Exception
            Call Console.Error.WriteLine($"[skill] cannot write the seeded list: {ex.Message}")
        End Try
    End Sub

    Private Sub MoveToTrash(folder As String)
        Dim trash As String = IO.Path.Combine(_root, TrashFolder)

        If Not Directory.Exists(trash) Then
            Call Directory.CreateDirectory(trash)
        End If

        Dim target As String = IO.Path.Combine(trash, $"{IO.Path.GetFileName(folder)}-{DateTime.Now:yyyyMMdd-HHmmss}")

        Call Directory.Move(folder, target)
    End Sub

    Private Shared Sub CopyFolder(source As String, target As String)
        Call Directory.CreateDirectory(target)

        For Each file In Directory.GetFiles(source)
            Call IO.File.Copy(file, IO.Path.Combine(target, IO.Path.GetFileName(file)), overwrite:=False)
        Next

        For Each child In Directory.GetDirectories(source)
            Call CopyFolder(child, IO.Path.Combine(target, IO.Path.GetFileName(child)))
        Next
    End Sub

    Private Shared Function TrimPath(path As String) As String
        If String.IsNullOrEmpty(path) Then
            Return ""
        End If

        Return IO.Path.GetFullPath(path).TrimEnd(IO.Path.DirectorySeparatorChar, IO.Path.AltDirectorySeparatorChar)
    End Function

    Private Shared Function SafeName(name As String) As String
        Dim sb As New StringBuilder()

        For Each c As Char In If(name, "skill")
            Select Case c
                Case "a"c To "z"c, "A"c To "Z"c, "0"c To "9"c, "-"c, "_"c, "."c
                    Call sb.Append(c)
                Case Else
                    Call sb.Append("-"c)
            End Select
        Next

        Dim text As String = sb.ToString().Trim("."c, "-"c)

        Return If(String.IsNullOrEmpty(text), "skill", text)
    End Function

    Private Shared Function Truncate(text As String, limit As Integer) As String
        If String.IsNullOrEmpty(text) OrElse text.Length <= limit Then
            Return If(text, "")
        End If

        Return text.Substring(0, limit) & vbCrLf & $"... [{text.Length - limit} more characters truncated]"
    End Function

End Class
