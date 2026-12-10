Imports System.IO
Imports System.Text
Imports System.Text.Json.Nodes
Imports ScriptHost

''' <summary>
''' 脚本工具的管理命令：读取源码、保存（含 JSDoc 与语法校验）、删除。
''' 
''' 保存后立即重扫 <c>.harness\tools</c>、重建当前会话并通知页面，
''' 因此下一轮请求就能看到新的工具函数。文件只能落在脚本目录内，
''' 文件名不允许带路径分隔符。
''' </summary>
Public Module ScriptToolCommands

    Public Sub Register(router As CommandRouter, context As WorkbenchContext, bridge As WebBridge)

        Call router.Register("scripttool.detail",
            Function(args As JsonObject) As String
                Dim folder As String = ScriptToolRegistry.FolderOf(context.Workspace)

                If String.IsNullOrWhiteSpace(folder) Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                Dim full As String = ResolveScriptFile(folder, BridgeProtocol.Str(args, "file"))

                If full Is Nothing Then
                    Return BridgeProtocol.Fail("invalid script file name")
                End If

                If Not File.Exists(full) Then
                    Return BridgeProtocol.Fail($"the script '{Path.GetFileName(full)}' does not exist")
                End If

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "file", Path.GetFileName(full),
                    "source", File.ReadAllText(full, Encoding.UTF8)))
            End Function)

        Call router.Register("scripttool.save",
            Function(args As JsonObject) As String
                Dim workspace As String = context.Workspace

                If String.IsNullOrWhiteSpace(workspace) Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                Dim sourceText As String = BridgeProtocol.Str(args, "source")

                If String.IsNullOrWhiteSpace(sourceText) Then
                    Return BridgeProtocol.Fail("the script source is empty")
                End If

                ' 新建时按 language 选扩展名；编辑时沿用原文件
                Dim language As String = ScriptLanguages.Normalize(BridgeProtocol.Str(args, "language"))
                Dim requested As String = BridgeProtocol.Str(args, "file")
                Dim extension As String = If(String.IsNullOrWhiteSpace(requested),
                                              ScriptLanguages.ExtensionFor(language),
                                              Path.GetExtension(requested.Trim()))

                If Not (String.Equals(extension, ".js", StringComparison.OrdinalIgnoreCase) OrElse
                        String.Equals(extension, ".lua", StringComparison.OrdinalIgnoreCase)) Then
                    Return BridgeProtocol.Fail("脚本扩展名只支持 .js 与 .lua")
                End If

                ' 编辑已有文件时以扩展名为准（新建时来自 language）
                language = If(String.Equals(extension, ".lua", StringComparison.OrdinalIgnoreCase),
                              ScriptLanguages.Lua, ScriptLanguages.JavaScript)

                Dim draft As String = If(String.IsNullOrWhiteSpace(requested), "draft" & extension, requested.Trim())
                Dim syntax As String = ScriptToolLoader.CheckSyntax(sourceText, draft)

                If syntax IsNot Nothing Then
                    Return BridgeProtocol.Fail("语法错误：" & syntax)
                End If

                Dim folder As String = ScriptToolRegistry.FolderOf(workspace)
                Dim parsed As ScriptToolParseResult = ScriptToolLoader.Parse(sourceText, draft)

                If parsed.Tools.Count = 0 Then
                    Dim hint As String = If(language = ScriptLanguages.Lua,
                        "没有找到带 LuaDoc 的顶层函数：说明来自 --- 注释，参数来自 ---@param",
                        "没有找到带 JSDoc 的顶层函数：工具说明与参数表都来自 /** ... */ 注释，请补上再保存")

                    Return BridgeProtocol.Fail(hint)
                End If

                Dim target As String

                If String.IsNullOrWhiteSpace(requested) Then
                    ' 新建：用第一个函数名做文件名
                    target = ResolveScriptFile(folder, parsed.Tools(0).Name & extension)

                    If target Is Nothing Then
                        Return BridgeProtocol.Fail("cannot derive a valid script file name")
                    End If

                    If File.Exists(target) Then
                        Return BridgeProtocol.Fail(
                            $"脚本 '{Path.GetFileName(target)}' 已存在；请从左侧列表打开它再编辑，或换一个函数名")
                    End If
                Else
                    target = ResolveScriptFile(folder, requested)

                    If target Is Nothing Then
                        Return BridgeProtocol.Fail("invalid script file name")
                    End If
                End If

                ' 工具名必须全局唯一：与其它脚本里的函数重名会让模型看到两个同名 schema
                For Each existing As ScriptedTool In ScriptToolRegistry.Snapshot()
                    If String.Equals(existing.FilePath, target, StringComparison.OrdinalIgnoreCase) Then
                        Continue For
                    End If

                    Dim clash As ScriptedTool = parsed.Tools.FirstOrDefault(
                        Function(tool As ScriptedTool) String.Equals(tool.Name, existing.Name, StringComparison.OrdinalIgnoreCase))

                    If clash IsNot Nothing Then
                        Return BridgeProtocol.Fail(
                            $"工具名 '{clash.Name}' 已被脚本 '{existing.FileName}' 使用；同一个工作区里工具名必须唯一")
                    End If
                Next

                Try
                    If Not Directory.Exists(folder) Then
                        Call Directory.CreateDirectory(folder)
                    End If

                    Call File.WriteAllText(target, sourceText, New UTF8Encoding(False))
                Catch ex As Exception
                    Return BridgeProtocol.Fail($"cannot write '{Path.GetFileName(target)}': {ex.Message}")
                End Try

                ' 重新解析一次，让返回的工具带着真实的文件路径
                Dim saved As ScriptToolParseResult = ScriptToolLoader.Parse(sourceText, target)

                Call ScriptToolRegistry.Refresh(workspace)
                Call ApplyToSession(context, bridge)

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "file", Path.GetFileName(target),
                    "folder", folder,
                    "language", If(Path.GetExtension(target).Equals(".lua", StringComparison.OrdinalIgnoreCase),
                                   ScriptLanguages.Lua, ScriptLanguages.JavaScript),
                    "tools", ToolArray(saved),
                    "errors", StringArray(saved.Errors)))
            End Function)

        Call router.Register("scripttool.delete",
            Function(args As JsonObject) As String
                Dim workspace As String = context.Workspace

                If String.IsNullOrWhiteSpace(workspace) Then
                    Return BridgeProtocol.Fail("open a workspace first")
                End If

                Dim folder As String = ScriptToolRegistry.FolderOf(workspace)
                Dim full As String = ResolveScriptFile(folder, BridgeProtocol.Str(args, "file"))

                If full Is Nothing Then
                    Return BridgeProtocol.Fail("invalid script file name")
                End If

                If Not File.Exists(full) Then
                    Return BridgeProtocol.Fail($"the script '{Path.GetFileName(full)}' does not exist")
                End If

                Try
                    Call File.Delete(full)
                Catch ex As Exception
                    Return BridgeProtocol.Fail($"cannot delete '{Path.GetFileName(full)}': {ex.Message}")
                End Try

                Call ScriptToolRegistry.Refresh(workspace)
                Call ApplyToSession(context, bridge)

                Return BridgeProtocol.Ok(BridgeProtocol.J(
                    "deleted", True,
                    "file", Path.GetFileName(full)))
            End Function)

    End Sub

    ''' <summary>重建会话让新工具进入下一轮请求，并推送一条状态变化给页面。</summary>
    Private Sub ApplyToSession(context As WorkbenchContext, bridge As WebBridge)
        If context.Current IsNot Nothing Then
            Try
                Call context.Current.Rebuild()
            Catch ex As Exception
                Call WorkbenchLog.Write("script", $"rebuild after script change failed: {ex.Message}")
            End Try
        End If

        Call SessionCommands.NotifyChanged(bridge, context, "scripttool.changed")
    End Sub

    ''' <summary>解析并校验脚本路径：只能落在脚本目录内，文件名不能带分隔符。</summary>
    Private Function ResolveScriptFile(folder As String, file As String) As String
        If String.IsNullOrWhiteSpace(folder) OrElse String.IsNullOrWhiteSpace(file) Then
            Return Nothing
        End If

        Dim name As String = file.Trim()

        If name.IndexOfAny(New Char() {"/"c, "\"c, ":"c}) >= 0 Then
            Return Nothing
        End If

        If Not ScriptLanguages.IsSupported(name) Then
            Return Nothing
        End If

        Dim full As String = Path.GetFullPath(Path.Combine(folder, name))
        Dim root As String = Path.GetFullPath(folder) & Path.DirectorySeparatorChar

        If Not full.StartsWith(root, StringComparison.OrdinalIgnoreCase) Then
            Return Nothing
        End If

        Return full
    End Function

    Private Function ToolArray(parsed As ScriptToolParseResult) As JsonArray
        Dim array As New JsonArray()

        For Each tool As ScriptedTool In parsed.Tools
            Dim parameters As New JsonArray()

            For Each parameter As ScriptedToolParameter In tool.Parameters
                Call parameters.Add(BridgeProtocol.J(
                    "name", parameter.Name,
                    "type", parameter.Type,
                    "description", parameter.Description,
                    "required", parameter.Required,
                    "default", parameter.DefaultValue))
            Next

            Call array.Add(BridgeProtocol.J(
                "name", tool.Name,
                "description", tool.Description,
                "file", Path.GetFileName(tool.FilePath),
                "parameters", parameters))
        Next

        Return array
    End Function

    Private Function StringArray(values As IEnumerable(Of String)) As JsonArray
        Dim array As New JsonArray()

        For Each value As String In values
            Call array.Add(JsonValue.Create(value))
        Next

        Return array
    End Function

End Module
