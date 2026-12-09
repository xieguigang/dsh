Imports System.Text.Json.Nodes
Imports System.Threading.Tasks

''' <summary>
''' Git 仓库相关命令：读取仓库概览、提交历史与单次提交详情。
''' 
''' 全部是只读操作，参数只有 <c>limit</c> 与 <c>hash</c>：前者夹在 1..500，
''' 后者在 <see cref="GitRepository.Commit"/> 里按十六进制哈希校验，
''' 因此页面无法把任意参数拼进 git 命令行。
''' </summary>
Public Module GitCommands

    Public Sub Register(router As CommandRouter, context As WorkbenchContext)
        Call router.Register("git.status",
            Function(args As JsonObject) As Task(Of String)
                Dim workspace As String = context.Workspace

                If String.IsNullOrWhiteSpace(workspace) Then
                    Return Task.FromResult(BridgeProtocol.Fail("no workspace is open"))
                End If

                Return Task.Run(Function() BridgeProtocol.OkNode(GitRepository.Status(workspace)))
            End Function)

        Call router.Register("git.log",
            Function(args As JsonObject) As Task(Of String)
                Dim workspace As String = context.Workspace

                If String.IsNullOrWhiteSpace(workspace) Then
                    Return Task.FromResult(BridgeProtocol.Fail("no workspace is open"))
                End If

                Dim limit As Integer = Math.Max(1, Math.Min(BridgeProtocol.Int(args, "limit", 100), 500))

                Return Task.Run(Function() BridgeProtocol.OkNode(GitRepository.Log(workspace, limit)))
            End Function)

        Call router.Register("git.commit",
            Function(args As JsonObject) As Task(Of String)
                Dim workspace As String = context.Workspace
                Dim hash As String = BridgeProtocol.Str(args, "hash")

                If String.IsNullOrWhiteSpace(workspace) Then
                    Return Task.FromResult(BridgeProtocol.Fail("no workspace is open"))
                End If

                If String.IsNullOrWhiteSpace(hash) Then
                    Return Task.FromResult(BridgeProtocol.Fail("a commit hash is required"))
                End If

                Return Task.Run(Function() BridgeProtocol.OkNode(GitRepository.Commit(workspace, hash)))
            End Function)
        Call router.Register("git.diff",
            Function(args As JsonObject) As Task(Of String)
                Dim workspace As String = context.Workspace
                Dim hash As String = BridgeProtocol.Str(args, "hash")
                Dim path As String = BridgeProtocol.Str(args, "path")

                If String.IsNullOrWhiteSpace(workspace) Then
                    Return Task.FromResult(BridgeProtocol.Fail("no workspace is open"))
                End If

                If String.IsNullOrWhiteSpace(hash) OrElse String.IsNullOrWhiteSpace(path) Then
                    Return Task.FromResult(BridgeProtocol.Fail("a commit hash and a file path are required"))
                End If

                Return Task.Run(Function() BridgeProtocol.OkNode(GitRepository.Diff(workspace, hash, path)))
            End Function)
    End Sub
End Module
