Option Infer On
Imports System.IO
Imports System.Text
Imports System.Text.Json.Nodes
Imports Harness

''' <summary>
''' 一个工作区的工具启用设置，保存在 <c>&lt;workspace&gt;\.harness\tools.json</c>：
''' <code>{ "disabled": ["write", "shell", ...], "skillToolsEnabled": true }</code>
''' 
''' 存「禁用名单」而不是「启用名单」，这样以后 Harness 新增的工具默认就是可用的，
''' 不需要用户重新保存一次设置；默认禁用名单见
''' <see cref="ToolCatalog.DefaultDisabled"/>（写文件 / 执行命令 / 外网访问）。
''' 
''' <c>skillToolsEnabled</c> 是工作区级的总开关：关闭后所有技能来源的工具
''' （列表 / 读取 / 执行脚本 / 创建技能）都不会注册给模型。
''' </summary>
Public Class ToolSettings

    Private Const FileName As String = "tools.json"

    ReadOnly _path As String
    ReadOnly _disabled As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
    ReadOnly _sync As New Object()

    ''' <summary>是否允许访问技能工具（默认允许，兼容旧的 tools.json）。</summary>
    Dim _skillToolsEnabled As Boolean = True

    Public Sub New(workspace As String)
        If String.IsNullOrWhiteSpace(workspace) Then
            Throw New ArgumentNullException(NameOf(workspace))
        End If

        _path = IO.Path.Combine(workspace, Sandbox.ArtifactFolder, FileName)

        Call Load()
    End Sub

    ''' <summary>设置文件的绝对路径。</summary>
    Public ReadOnly Property Path As String
        Get
            Return _path
        End Get
    End Property

    ''' <summary>当前禁用的工具名（排序后返回，稳定输出）。</summary>
    Public Function DisabledNames() As String()
        SyncLock _sync
            Dim names As List(Of String) = _disabled.ToList()

            Call names.Sort(StringComparer.OrdinalIgnoreCase)

            Return names.ToArray()
        End SyncLock
    End Function

    ''' <summary>工作区是否允许访问技能工具（技能列表 / 读取 / 执行脚本 / 创建技能）。</summary>
    Public ReadOnly Property SkillToolsEnabled As Boolean
        Get
            SyncLock _sync
                Return _skillToolsEnabled
            End SyncLock
        End Get
    End Property

    ''' <summary>切换工作区的技能工具总开关并立即写盘。</summary>
    ''' <returns>True 表示状态确实发生了变化。</returns>
    Public Function SetSkillToolsEnabled(enabled As Boolean) As Boolean
        Dim changed As Boolean

        SyncLock _sync
            changed = (_skillToolsEnabled <> enabled)
            _skillToolsEnabled = enabled
        End SyncLock

        If changed Then
            Call Save()
        End If

        Return changed
    End Function

    ''' <summary>用户是否启用了这个工具（不考虑模式收窄）。</summary>
    Public Function IsEnabled(name As String) As Boolean
        If String.IsNullOrWhiteSpace(name) Then
            Return False
        End If

        SyncLock _sync
            Return Not _disabled.Contains(name.Trim())
        End SyncLock
    End Function

    ''' <summary>启用 / 禁用单个工具并立即写盘。</summary>
    ''' <returns>True 表示状态确实发生了变化。</returns>
    Public Function SetEnabled(name As String, enabled As Boolean) As Boolean
        If String.IsNullOrWhiteSpace(name) Then
            Return False
        End If

        Dim changed As Boolean

        SyncLock _sync
            If enabled Then
                changed = _disabled.Remove(name.Trim())
            Else
                changed = _disabled.Add(name.Trim())
            End If
        End SyncLock

        If changed Then
            Call Save()
        End If

        Return changed
    End Function

    ''' <summary>
    ''' 某个模式下真正可以注册给模型的工具集合：用户启用集合，再按模式收窄
    ''' （问答模式只留只读工具；计划模式额外保证提问工具可用；计划工具只在计划模式出现）。
    ''' </summary>
    Public Function EffectiveEnabled(mode As WorkMode) As HashSet(Of String)
        Dim enabled As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

        SyncLock _sync
            For Each item As ToolDescriptor In ToolCatalog.All()
                If (item.Source = ToolCatalog.SourceSandbox OrElse
                    item.Source = ToolCatalog.SourceScript) AndAlso _disabled.Contains(item.Name) Then
                    Continue For
                End If

                ' 工作区总开关：关闭后所有技能工具都不再出现
                If item.Source = ToolCatalog.SourceSkill AndAlso Not _skillToolsEnabled Then
                    Continue For
                End If

                ' create_skill 只在“创建技能”模式注册，避免普通任务里顺手造技能
                If String.Equals(item.Name, "create_skill", StringComparison.OrdinalIgnoreCase) AndAlso
                   mode <> WorkMode.SkillAuthoring Then

                    Continue For
                End If

                If ToolCatalog.IsPlanTool(item.Name) AndAlso mode <> WorkMode.Plan Then
                    Continue For
                End If

                Call enabled.Add(item.Name)
            Next
        End SyncLock

        If mode = WorkMode.Ask Then
            Dim allowed As HashSet(Of String) = ToolCatalog.ReadonlyAllowed()

            Call enabled.RemoveWhere(Function(name As String) Not allowed.Contains(name))
        End If

        If mode = WorkMode.SkillAuthoring Then
            Dim allowed As HashSet(Of String) = ToolCatalog.SkillAuthoringAllowed()

            Call enabled.RemoveWhere(Function(name As String) Not allowed.Contains(name))
        End If

        If mode = WorkMode.Plan Then
            Call enabled.Add("ask_user_question")
        End If

        Return enabled
    End Function

    ' ========================================================================
    ' io
    ' ========================================================================

    Private Sub Load()
        If Not File.Exists(_path) Then
            ' 首次打开工作区：把默认禁用名单落盘，用户下次打开就能看到同样的设置
            SyncLock _sync
                For Each name As String In ToolCatalog.DefaultDisabled()
                    Call _disabled.Add(name)
                Next
            End SyncLock

            Call Save()

            Return
        End If

        Try
            Dim text As String = File.ReadAllText(_path, Encoding.UTF8)
            Dim root As JsonObject = TryCast(JsonNode.Parse(text), JsonObject)

            If root Is Nothing Then
                Return
            End If

            ' 技能工具总开关：缺省为 true，兼容旧的 tools.json
            Dim master As JsonNode = Nothing

            If root.TryGetPropertyValue("skillToolsEnabled", master) AndAlso master IsNot Nothing Then
                Dim scalar As JsonValue = TryCast(master, JsonValue)
                Dim flag As Boolean

                If scalar IsNot Nothing AndAlso scalar.TryGetValue(flag) Then
                    _skillToolsEnabled = flag
                End If
            End If

            Dim disabled As JsonNode = Nothing

            If Not root.TryGetPropertyValue("disabled", disabled) OrElse disabled Is Nothing Then
                Return
            End If

            Dim array As JsonArray = TryCast(disabled, JsonArray)

            If array Is Nothing Then
                Return
            End If

            SyncLock _sync
                For Each node As JsonNode In array
                    If node Is Nothing Then
                        Continue For
                    End If

                    Dim name As String = Nothing
                    Dim scalar As JsonValue = TryCast(node, JsonValue)

                    If scalar IsNot Nothing AndAlso scalar.TryGetValue(name) AndAlso Not String.IsNullOrWhiteSpace(name) Then
                        Call _disabled.Add(name.Trim())
                    End If
                Next
            End SyncLock
        Catch ex As Exception
            ' 配置损坏时按默认禁用名单处理，不阻塞工作区打开
            Call WorkbenchLog.Write("tools", $"tools.json 读取失败: {ex.Message}")

            SyncLock _sync
                _disabled.Clear()

                For Each name As String In ToolCatalog.DefaultDisabled()
                    Call _disabled.Add(name)
                Next
            End SyncLock
        End Try
    End Sub

    Private Sub Save()
        Try
            Dim array As New JsonArray()

            For Each name As String In DisabledNames()
                Call array.Add(JsonValue.Create(name))
            Next

            Dim root As New JsonObject()
            root("disabled") = array

            Dim master As Boolean

            SyncLock _sync
                master = _skillToolsEnabled
            End SyncLock

            root("skillToolsEnabled") = JsonValue.Create(master)

            Dim folder As String = IO.Path.GetDirectoryName(_path)

            If Not String.IsNullOrEmpty(folder) AndAlso Not Directory.Exists(folder) Then
                Call Directory.CreateDirectory(folder)
            End If

            Dim temp As String = _path & ".tmp"

            Call File.WriteAllText(temp, root.ToJsonString(BridgeProtocol.JsonOptions), New UTF8Encoding(False))
            Call File.Move(temp, _path, overwrite:=True)
        Catch ex As Exception
            Call WorkbenchLog.Write("tools", $"tools.json 保存失败: {ex.Message}")
        End Try
    End Sub

End Class
