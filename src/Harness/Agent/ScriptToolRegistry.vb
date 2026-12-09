Imports System.Collections.Generic
Imports System.Text.Json.Nodes
Imports Ollama.JSON.FunctionCall
Imports ScriptHost

''' <summary>
''' 工作区里的 JavaScript 工具注册表：把 <c>.harness\tools\*.js</c> 解析出的函数
''' 变成 <see cref="ToolDescriptor"/> 与 <see cref="FunctionModel"/>。
''' 
''' 解析结果是进程级缓存：工作区打开 / 脚本保存 / 删除时调用 <see cref="Refresh"/>，
''' 同时让 <see cref="ToolCatalog"/> 丢弃目录缓存。JSDoc 解析失败不会抛异常，
''' 只记一条错误，由工具页面提示用户。
''' </summary>
Public Module ScriptToolRegistry

    Private ReadOnly _sync As New Object()
    Private _workspace As String
    Private _tools As New List(Of ScriptedTool)()
    Private _errors As New List(Of String)()

    ''' <summary>某个工作区的脚本目录（<c>&lt;workspace&gt;\.harness\tools</c>）。</summary>
    Public Function FolderOf(workspace As String) As String
        Return ScriptToolLoader.FolderOf(workspace)
    End Function

    ''' <summary>重新扫描脚本目录并刷新工具目录缓存。</summary>
    Public Sub Refresh(workspace As String)
        Dim result As New ScriptToolParseResult()

        If Not String.IsNullOrWhiteSpace(workspace) Then
            result = ScriptToolLoader.LoadFolder(ScriptToolLoader.FolderOf(workspace))
        End If

        SyncLock _sync
            _workspace = workspace
            _tools = result.Tools
            _errors = result.Errors
        End SyncLock

        ToolCatalog.Invalidate()
    End Sub

    ''' <summary>关闭工作区：清空脚本工具。</summary>
    Public Sub Clear()
        SyncLock _sync
            _workspace = Nothing
            _tools = New List(Of ScriptedTool)()
            _errors = New List(Of String)()
        End SyncLock

        ToolCatalog.Invalidate()
    End Sub

    ''' <summary>当前脚本工具的快照（调用方可以安全遍历）。</summary>
    Public Function Snapshot() As List(Of ScriptedTool)
        SyncLock _sync
            Return New List(Of ScriptedTool)(_tools)
        End SyncLock
    End Function

    ''' <summary>解析阶段记录的错误（文件名前缀 + 原因）。</summary>
    Public Function Errors() As String()
        SyncLock _sync
            Return _errors.ToArray()
        End SyncLock
    End Function

    Public Function Find(name As String) As ScriptedTool
        If String.IsNullOrWhiteSpace(name) Then
            Return Nothing
        End If

        SyncLock _sync
            Return _tools.FirstOrDefault(
                Function(item As ScriptedTool) String.Equals(item.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
        End SyncLock
    End Function

    ''' <summary>
    ''' 构造发给模型的 function schema。说明与参数表全部来自 JSDoc，
    ''' 与工具页面展示的是同一份 <see cref="ScriptedTool"/>。
    ''' </summary>
    Public Function ModelFor(tool As ScriptedTool) As FunctionModel
        If tool Is Nothing Then
            Return Nothing
        End If

        Dim properties As New List(Of ParameterProperties)()

        For Each parameter As ScriptedToolParameter In tool.Parameters
            Call properties.Add(New ParameterProperties With {
                .name = parameter.Name,
                .description = If(parameter.Description, ""),
                .type = parameter.Type,
                .default = parameter.DefaultValue
            })
        Next

        Dim model As New FunctionModel(tool.Name, If(tool.Description, tool.Name), properties.ToArray())
        Dim required As String() = tool.Parameters.
            Where(Function(parameter As ScriptedToolParameter) parameter.Required).
            Select(Function(parameter As ScriptedToolParameter) parameter.Name).
            ToArray()

        If required.Length > 0 Then
            model.parameters.required = required
        End If

        Return model
    End Function

End Module
