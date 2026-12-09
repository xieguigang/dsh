Option Infer On

Imports System.Text.Json.Nodes
Imports Harness

''' <summary>
''' 工具浏览器的命令：列出目录、查看单个工具的完整参数表、启用 / 禁用。
''' 
''' 开关是**工作区级**设置（<c>.harness\tools.json</c>），写入后立即重建当前会话，
''' 让下一轮请求带上新的工具集合；正在生成时会排队到本轮结束（与切换沙盒档位一致）。
''' </summary>
Public Module ToolCommands

    Public Sub Register(router As CommandRouter, context As WorkbenchContext, bridge As WebBridge)

        Call router.Register("tool.list",
            Function(args As JsonObject) As String
                Return BridgeProtocol.Ok(BuildList(context))
            End Function)

        Call router.Register("tool.detail",
            Function(args As JsonObject) As String
                Dim name As String = BridgeProtocol.Str(args, "name")

                If String.IsNullOrWhiteSpace(name) Then
                    Return BridgeProtocol.Fail("'name' is required")
                End If

                Dim item As ToolDescriptor = ToolCatalog.Find(name)

                If item Is Nothing Then
                    Return BridgeProtocol.Fail($"the tool '{name}' does not exist")
                End If

                Dim mode As WorkMode = CurrentMode(context)
                Dim effective As HashSet(Of String) = EffectiveSet(context, mode)

                Return BridgeProtocol.Ok(ToJson(item, effective, IsEnabled(context, item), mode))
            End Function)

        Call router.Register("tool.set",
            Function(args As JsonObject) As String
                Dim settings As ToolSettings = context.Settings

                If settings Is Nothing Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                Dim name As String = BridgeProtocol.Str(args, "name")

                If String.IsNullOrWhiteSpace(name) Then
                    Return BridgeProtocol.Fail("'name' is required")
                End If

                Dim item As ToolDescriptor = ToolCatalog.Find(name)

                If item Is Nothing Then
                    Return BridgeProtocol.Fail($"the tool '{name}' does not exist")
                End If

                Dim scriptable As Boolean =
                    String.Equals(item.Source, ToolCatalog.SourceSandbox, StringComparison.OrdinalIgnoreCase) OrElse
                    String.Equals(item.Source, ToolCatalog.SourceScript, StringComparison.OrdinalIgnoreCase)

                If Not scriptable Then
                    Return BridgeProtocol.Fail("only sandbox and script tools can be switched here; skill tools follow the skill enable switch")
                End If

                Dim enabled As Boolean = BridgeProtocol.Bool(args, "enabled", True)
                Dim changed As Boolean = settings.SetEnabled(item.Name, enabled)
                Dim rebuilt As Boolean = False

                If changed AndAlso context.Current IsNot Nothing Then
                    Call context.Current.Rebuild()
                    rebuilt = True
                End If

                Call SessionCommands.NotifyChanged(bridge, context, "tool.changed")

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "name", item.Name,
                    "enabled", settings.IsEnabled(item.Name),
                    "changed", changed,
                    "applied", rebuilt,
                    "path", settings.Path))
            End Function)

    End Sub

    ' ========================================================================
    ' payload
    ' ========================================================================

    Private Function BuildList(context As WorkbenchContext) As JsonObject
        Dim mode As WorkMode = CurrentMode(context)
        Dim effective As HashSet(Of String) = EffectiveSet(context, mode)
        Dim tools As New JsonArray()
        Dim enabledCount As Integer = 0

        For Each item In ToolCatalog.All()
            Dim enabled As Boolean = IsEnabled(context, item)

            If enabled Then
                enabledCount += 1
            End If

            Call tools.Add(ToJson(item, effective, enabled, mode))
        Next

        Return BridgeProtocol.J(
            "workspace", context.Workspace,
            "mode", WorkModes.ToText(mode),
            "modeLabel", WorkModes.Label(mode),
            "modeDescription", WorkModes.Describe(mode),
            "skillToolsEnabled", If(context.Settings Is Nothing, True, context.Settings.SkillToolsEnabled),
            "scriptErrors", ToArray(ScriptToolRegistry.Errors()),
            "scriptFolder", ScriptToolRegistry.FolderOf(context.Workspace),
            "effectiveCount", effective.Count,
            "enabledCount", enabledCount,
            "total", tools.Count,
            "groups", ToArray(ToolCatalog.Groups()),
            "tools", tools)
    End Function

    Private Function ToJson(item As ToolDescriptor,
                            effective As HashSet(Of String),
                            enabled As Boolean,
                            mode As WorkMode) As JsonObject

        Dim parameters As New JsonArray()

        For Each parameter In item.Parameters
            Call parameters.Add(BridgeProtocol.J(
                "name", parameter.Name,
                "type", parameter.Type,
                "description", parameter.Description,
                "default", parameter.DefaultValue,
                "required", parameter.Required))
        Next

        Return BridgeProtocol.J(
            "name", item.Name,
            "source", item.Source,
            "category", item.Category,
            "summary", item.Summary,
            "enabled", enabled,
            "readonlySafe", item.ReadonlySafe,
            "destructive", item.Destructive,
            "effective", effective.Contains(item.Name),
            "togglable", String.Equals(item.Source, ToolCatalog.SourceSandbox, StringComparison.OrdinalIgnoreCase) OrElse
                         String.Equals(item.Source, ToolCatalog.SourceScript, StringComparison.OrdinalIgnoreCase),
            "editable", String.Equals(item.Source, ToolCatalog.SourceScript, StringComparison.OrdinalIgnoreCase),
            "scriptPath", item.ScriptPath,
            "mode", WorkModes.ToText(mode),
            "parameters", parameters)
    End Function

    Private Function ToArray(names As IEnumerable(Of String)) As JsonArray
        Dim array As New JsonArray()

        For Each name As String In names
            Call array.Add(JsonValue.Create(name))
        Next

        Return array
    End Function

    Private Function CurrentMode(context As WorkbenchContext) As WorkMode
        If context.Current Is Nothing Then
            Return WorkMode.Standard
        End If

        Return context.Current.Mode
    End Function

    Private Function EffectiveSet(context As WorkbenchContext, mode As WorkMode) As HashSet(Of String)
        If context.Settings Is Nothing Then
            Return New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        End If

        Return context.Settings.EffectiveEnabled(mode)
    End Function

    Private Function IsEnabled(context As WorkbenchContext, item As ToolDescriptor) As Boolean
        If context.Settings Is Nothing Then
            Return Not ToolCatalog.DefaultDisabled().Contains(item.Name, StringComparer.OrdinalIgnoreCase)
        End If

        Dim enabled As Boolean = context.Settings.IsEnabled(item.Name)

        ' 工作区关闭技能工具时，技能类工具统一显示为未启用
        If item.Source = ToolCatalog.SourceSkill AndAlso Not context.Settings.SkillToolsEnabled Then
            enabled = False
        End If

        Return enabled
    End Function

End Module
