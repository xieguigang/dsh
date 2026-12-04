Imports System.IO
Imports System.Text.Json.Nodes

''' <summary>
''' 全局技能管理命令：列表、详情、重扫、导入、启用/禁用、删除、打开目录。
''' 
''' 技能目录是**全局**的（<c>%LOCALAPPDATA%\HarnessDev\skills</c>），与工作区无关：
''' 换一个工作区不会丢失已安装的插件。
''' </summary>
Public Module SkillCommands

    Public Sub Register(router As CommandRouter, context As WorkbenchContext, bridge As WebBridge)

        Call router.Register("skill.list",
            Function(args As JsonObject) As String
                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "root", context.SkillsRoot,
                    "skills", ToArray(context.Catalog.List())))
            End Function)

        Call router.Register("skill.refresh",
            Function(args As JsonObject) As String
                Dim count As Integer = context.Catalog.Refresh()

                Call bridge.Push(BridgeProtocol.EventStatus, BridgeProtocol.J(
                    "reason", "skill.refreshed",
                    "skills", context.Catalog.List()))

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "root", context.SkillsRoot,
                    "count", count,
                    "skills", ToArray(context.Catalog.List())))
            End Function)

        Call router.Register("skill.detail",
            Function(args As JsonObject) As String
                Dim name As String = BridgeProtocol.Str(args, "name")

                If String.IsNullOrWhiteSpace(name) Then
                    Return BridgeProtocol.Fail("'name' is required")
                End If

                Dim detail As Object = context.Catalog.Detail(name)

                If detail Is Nothing Then
                    Return BridgeProtocol.Fail($"the skill '{name}' is not installed")
                End If

                Return BridgeProtocol.Ok(detail)
            End Function)

        Call router.Register("skill.browse",
            Function(args As JsonObject) As String
                Using dialog As New System.Windows.Forms.FolderBrowserDialog()
                    dialog.Description = "选择包含 SKILL.md 的技能文件夹"
                    dialog.UseDescriptionForTitle = True

                    If dialog.ShowDialog() <> System.Windows.Forms.DialogResult.OK Then
                        Return BridgeProtocol.Ok(BridgeProtocol.J("cancelled", True))
                    End If

                    Return BridgeProtocol.Ok(BridgeProtocol.J(
                        "cancelled", False,
                        "path", dialog.SelectedPath))
                End Using
            End Function)

        Call router.Register("skill.import",
            Function(args As JsonObject) As String
                Dim path As String = BridgeProtocol.Str(args, "path")

                If String.IsNullOrWhiteSpace(path) Then
                    Return BridgeProtocol.Fail("'path' is required")
                End If

                Dim name As String

                Try
                    name = context.Catalog.Import(path)
                Catch ex As Exception
                    Return BridgeProtocol.Fail(ex.Message)
                End Try

                Call bridge.Push(BridgeProtocol.EventStatus, BridgeProtocol.J(
                    "reason", "skill.imported",
                    "name", name,
                    "skills", context.Catalog.List()))

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "name", name,
                    "skills", ToArray(context.Catalog.List())))
            End Function)

        Call router.Register("skill.enable",
            Function(args As JsonObject) As String
                Dim name As String = BridgeProtocol.Str(args, "name")
                Dim enabled As Boolean = BridgeProtocol.Bool(args, "enabled", True)

                If String.IsNullOrWhiteSpace(name) Then
                    Return BridgeProtocol.Fail("'name' is required")
                End If

                Dim applied As Boolean = context.Catalog.SetEnabled(name, enabled)

                ' 技能集合变了，系统提示词要重新生成
                If context.Current IsNot Nothing Then
                    Call context.Current.Rebuild()
                End If

                Call bridge.Push(BridgeProtocol.EventStatus, BridgeProtocol.J(
                    "reason", "skill.enabled",
                    "name", name,
                    "enabled", enabled,
                    "skills", context.Catalog.List()))

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "applied", applied,
                    "skills", ToArray(context.Catalog.List())))
            End Function)

        Call router.Register("skill.delete",
            Function(args As JsonObject) As String
                Dim name As String = BridgeProtocol.Str(args, "name")

                If String.IsNullOrWhiteSpace(name) Then
                    Return BridgeProtocol.Fail("'name' is required")
                End If

                Dim removed As Boolean = context.Catalog.Delete(name)

                If context.Current IsNot Nothing Then
                    Call context.Current.Rebuild()
                End If

                Call bridge.Push(BridgeProtocol.EventStatus, BridgeProtocol.J(
                    "reason", "skill.deleted",
                    "name", name,
                    "skills", context.Catalog.List()))

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "removed", removed,
                    "skills", ToArray(context.Catalog.List())))
            End Function)

        Call router.Register("skill.open-folder",
            Function(args As JsonObject) As String
                Dim name As String = BridgeProtocol.Str(args, "name")

                Call context.Catalog.OpenFolder(name)

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "root", context.SkillsRoot,
                    "name", name))
            End Function)

    End Sub

    Private Function ToArray(items As IEnumerable(Of Object)) As JsonArray
        Dim array As New JsonArray()

        If items Is Nothing Then
            Return array
        End If

        For Each item In items
            Call array.Add(BridgeProtocol.ToNode(item))
        Next

        Return array
    End Function

End Module
