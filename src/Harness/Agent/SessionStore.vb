Imports System.IO
Imports System.Text
Imports System.Text.Json
Imports System.Text.Json.Serialization
Imports Harness
Imports Harness.Logging
Imports Ollama

''' <summary>
''' 一个会话的元数据。会话本体（消息数组）另存为 <c>messages.json</c>，
''' 由 <see cref="MemoryPersistsStorage"/> 维护；这里只放界面需要的轻量信息。
''' </summary>
Public Class SessionMeta

    <JsonPropertyName("id")>
    Public Property Id As String

    <JsonPropertyName("title")>
    Public Property Title As String

    <JsonPropertyName("createdAt")>
    Public Property CreatedAt As String

    <JsonPropertyName("updatedAt")>
    Public Property UpdatedAt As String

    <JsonPropertyName("model")>
    Public Property Model As String

    <JsonPropertyName("provider")>
    Public Property Provider As String

    ''' <summary>创建会话时的沙盒档位；运行态以 <see cref="AgentSession.Security"/> 为准。</summary>
    <JsonPropertyName("security")>
    Public Property Security As String

    ''' <summary>
    ''' 会话的工作模式：<c>Standard</c> / <c>Plan</c> / <c>Ask</c>。
    ''' 空值按 <c>Standard</c> 处理（兼容旧会话文件）。
    ''' </summary>
    <JsonPropertyName("mode")>
    Public Property Mode As String

    ''' <summary>
    ''' 标题来源：<c>auto</c>（首条消息占位）/ <c>llm</c>（摘要模型生成）/ <c>user</c>（用户手动改名）。
    ''' 旧会话为空，按 <c>auto</c> 处理。
    ''' </summary>
    <JsonPropertyName("titleSource")>
    Public Property TitleSource As String

    <JsonPropertyName("messageCount")>
    Public Property MessageCount As Integer

    ''' <summary>
    ''' 这个会话历次运行时用到的工具日志 id（= <c>.harness\toolcalls\&lt;id&gt;</c>）。
    ''' <see cref="ToolCallLogger"/> 的 session id 由构造时自动生成且不可指定，
    ''' 因此只能把它回填到会话元数据里做对账。
    ''' </summary>
    <JsonPropertyName("runs")>
    Public Property Runs As List(Of String)

    <JsonPropertyName("workspace")>
    Public Property Workspace As String

    Public Sub New()
        Runs = New List(Of String)()
    End Sub

End Class

''' <summary>
''' <c>&lt;workspace&gt;\.harness\sessions\&lt;id&gt;\</c> 的读写门面。
''' 
''' 目录结构：
''' <list>
'''   <item><c>meta.json</c> - <see cref="SessionMeta"/>，原子写入（先写 .tmp 再替换）</item>
'''   <item><c>messages.json</c> - 活跃上下文消息数组，由 <see cref="MemoryPersistsStorage"/> 写入</item>
'''   <item><c>archive.jsonl</c> - 被裁剪掉的长期记忆（同样由 MemoryPersistsStorage 追加）</item>
''' </list>
''' 
''' 删除会话不真删文件，而是整体移动到 <c>sessions\.trash\</c>，避免误操作丢失对话记录。
''' </summary>
Public Class SessionStore

    ''' <summary>会话目录名，位于工作区的 <c>.harness</c> 下。</summary>
    Public Const FolderName As String = "sessions"

    ReadOnly _workspace As String
    ReadOnly _root As String

    ''' <summary>
    ''' 串行化 meta.json 的写入：后台标题任务与回合收尾可能同时落盘，
    ''' 两个线程都会写 <c>meta.json.tmp</c>，不加锁会互相覆盖或撞 Move。
    ''' </summary>
    ReadOnly _metaSync As New Object()

    Public Sub New(workspace As String)
        If String.IsNullOrWhiteSpace(workspace) Then
            Throw New ArgumentNullException(NameOf(workspace))
        End If

        _workspace = IO.Path.GetFullPath(workspace)
        _root = IO.Path.Combine(IO.Path.Combine(_workspace, Sandbox.ArtifactFolder), FolderName)
    End Sub

    ''' <summary>会话根目录（<c>&lt;ws&gt;\.harness\sessions</c>）。</summary>
    Public ReadOnly Property Root As String
        Get
            Return _root
        End Get
    End Property

    Public ReadOnly Property Workspace As String
        Get
            Return _workspace
        End Get
    End Property

    ''' <summary>确保会话根目录存在。</summary>
    Public Sub EnsureRoot()
        If Not Directory.Exists(_root) Then
            Call Directory.CreateDirectory(_root)
        End If
    End Sub

    ''' <summary>指定会话的目录（不保证已存在）。</summary>
    Public Function GetFolder(id As String) As String
        Return IO.Path.Combine(_root, SafeName(id))
    End Function

    ''' <summary>指定会话的消息文件。</summary>
    Public Function MessagesFile(id As String) As String
        Return IO.Path.Combine(GetFolder(id), "messages.json")
    End Function

    ''' <summary>指定会话的长期记忆归档文件。</summary>
    Public Function ArchiveFile(id As String) As String
        Return IO.Path.Combine(GetFolder(id), "archive.jsonl")
    End Function

    ''' <summary>
    ''' 指定会话的产物记录：每个回合一条，记录本轮工作区新增 / 修改 / 删除的文件。
    ''' </summary>
    Public Function ArtifactsFile(id As String) As String
        Return IO.Path.Combine(GetFolder(id), "artifacts.json")
    End Function

    ''' <summary>指定会话的计划与待办清单（计划模式）。</summary>
    Public Function PlanFile(id As String) As String
        Return IO.Path.Combine(GetFolder(id), "plan.json")
    End Function

    ''' <summary>指定会话的逐回合标题索引（左侧栏目录）。</summary>
    Public Function TurnsFile(id As String) As String
        Return IO.Path.Combine(GetFolder(id), "turns.json")
    End Function

    ''' <summary>列出全部会话，按更新时间倒序。</summary>
    Public Function List() As List(Of SessionMeta)
        Dim result As New List(Of SessionMeta)()

        If Not Directory.Exists(_root) Then
            Return result
        End If

        For Each folder As String In Directory.GetDirectories(_root)
            Dim name As String = IO.Path.GetFileName(folder)

            If name.StartsWith("."c) Then
                ' .trash 之类的内部目录不是会话
                Continue For
            End If

            Dim meta As SessionMeta = TryReadMeta(folder)

            If meta Is Nothing Then
                meta = New SessionMeta With {
                    .Id = name,
                    .Title = name,
                    .CreatedAt = Directory.GetCreationTime(folder).ToString("o"),
                    .UpdatedAt = Directory.GetLastWriteTime(folder).ToString("o"),
                    .Security = SecurityPolicy.AskPermission.ToString(),
                    .Workspace = _workspace
                }
            End If

            result.Add(meta)
        Next

        Return result.OrderByDescending(Function(m) If(m.UpdatedAt, "")).ToList()
    End Function

    ''' <summary>读取单个会话的元数据；目录不存在时返回 Nothing。</summary>
    Public Function Read(id As String) As SessionMeta
        Dim folder As String = GetFolder(id)

        If Not Directory.Exists(folder) Then
            Return Nothing
        End If

        Dim meta As SessionMeta = TryReadMeta(folder)

        If meta Is Nothing Then
            meta = New SessionMeta With {
                .Id = id,
                .Title = id,
                .CreatedAt = Directory.GetCreationTime(folder).ToString("o"),
                .UpdatedAt = Directory.GetLastWriteTime(folder).ToString("o"),
                .Workspace = _workspace
            }
        End If

        Return meta
    End Function

    ''' <summary>新建一个会话目录与元数据（不创建消息文件）。</summary>
    Public Function Create(Optional title As String = Nothing, Optional security As SecurityPolicy = SecurityPolicy.AskPermission) As SessionMeta
        Call EnsureRoot()

        Dim id As String = NewSessionId()
        Dim folder As String = GetFolder(id)

        Call Directory.CreateDirectory(folder)

        Dim now As String = DateTimeOffset.Now.ToString("o")
        Dim meta As New SessionMeta With {
            .Id = id,
            .Title = If(String.IsNullOrWhiteSpace(title), "新会话 / New session", title),
            .TitleSource = "auto",
            .CreatedAt = now,
            .UpdatedAt = now,
            .Security = security.ToString(),
            .MessageCount = 0,
            .Workspace = _workspace
        }

        Call SaveMeta(meta)

        Return meta
    End Function

    ''' <summary>
    ''' 原子写入 meta.json：先写 <c>meta.json.tmp</c> 再替换，
    ''' 这样进程在写入途中被杀死也不会留下半截 JSON。
    ''' </summary>
    Public Sub SaveMeta(meta As SessionMeta)
        If meta Is Nothing OrElse String.IsNullOrEmpty(meta.Id) Then
            Return
        End If

        SyncLock _metaSync
            Dim folder As String = GetFolder(meta.Id)

            If Not Directory.Exists(folder) Then
                Call Directory.CreateDirectory(folder)
            End If

            meta.Workspace = _workspace

            Dim target As String = IO.Path.Combine(folder, "meta.json")
            Dim temp As String = target & ".tmp"
            Dim json As String = BridgeProtocol.Serialize(meta)

            Call File.WriteAllText(temp, json, New UTF8Encoding(False))
            Call File.Move(temp, target, overwrite:=True)
        End SyncLock
    End Sub

    ''' <summary>重命名单个会话。</summary>
    Public Function Rename(id As String, title As String) As SessionMeta
        Dim meta As SessionMeta = Read(id)

        If meta Is Nothing Then
            Return Nothing
        End If

        meta.Title = If(String.IsNullOrWhiteSpace(title), meta.Title, title.Trim())
        meta.TitleSource = "user"
        meta.UpdatedAt = DateTimeOffset.Now.ToString("o")

        Call SaveMeta(meta)

        Return meta
    End Function

    ''' <summary>把会话整体移入 <c>sessions\.trash</c>。</summary>
    Public Function Delete(id As String) As Boolean
        If String.IsNullOrEmpty(id) Then
            Return False
        End If

        Dim folder As String = GetFolder(id)

        If Not Directory.Exists(folder) Then
            Return False
        End If

        Dim trash As String = IO.Path.Combine(_root, ".trash")

        If Not Directory.Exists(trash) Then
            Call Directory.CreateDirectory(trash)
        End If

        Dim stamp As String = DateTime.Now.ToString("yyyyMMdd-HHmmss")
        Dim target As String = IO.Path.Combine(trash, $"{SafeName(id)}-{stamp}")

        Call Directory.Move(folder, target)

        Return True
    End Function

    ''' <summary>生成一个新的会话 id，形如 <c>s-20261204-153012-4f2a</c>。</summary>
    Public Function NewSessionId() As String
        Return $"s-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N").Substring(0, 4)}"
    End Function

    ' ========================================================================
    ' internals
    ' ========================================================================

    Private Function TryReadMeta(folder As String) As SessionMeta
        Dim path As String = IO.Path.Combine(folder, "meta.json")

        If Not File.Exists(path) Then
            Return Nothing
        End If

        Try
            Dim json As String = File.ReadAllText(path, Encoding.UTF8)
            Dim meta As SessionMeta = JsonSerializer.Deserialize(Of SessionMeta)(json, BridgeProtocol.JsonOptions)

            If meta Is Nothing Then
                Return Nothing
            End If

            If String.IsNullOrEmpty(meta.Id) Then
                meta.Id = IO.Path.GetFileName(folder)
            End If
            If meta.Runs Is Nothing Then
                meta.Runs = New List(Of String)()
            End If

            Return meta
        Catch ex As Exception
            Call Console.Error.WriteLine($"[session] meta.json 解析失败 '{path}': {ex.Message}")
            Return Nothing
        End Try
    End Function

    ''' <summary>把 id 收敛成安全目录名，杜绝 <c>..\</c> 之类的注入。</summary>
    Private Shared Function SafeName(id As String) As String
        If String.IsNullOrWhiteSpace(id) Then
            Return "unknown"
        End If

        Dim sb As New StringBuilder(id.Length)

        For Each c As Char In id.Trim()
            Select Case c
                Case "a"c To "z"c, "A"c To "Z"c, "0"c To "9"c, "-"c, "_"c, "."c
                    Call sb.Append(c)
                Case Else
                    Call sb.Append("_"c)
            End Select
        Next

        Dim text As String = sb.ToString()

        If text = "." OrElse text = ".." Then
            Return "unknown"
        End If

        Return text
    End Function

End Class
