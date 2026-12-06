Option Infer On
Imports System.Threading
Imports System.Text.Json.Nodes
Imports Harness

''' <summary>
''' <see cref="Sandbox.AskUser"/> 事件与页面之间的桥。
''' 
''' 模型调用 <c>ask_user_question</c> 时，工具会在**工具线程**上同步等待答案；
''' 这里的做法与 <see cref="PermissionBroker"/> 完全一致：
''' 
''' 1. 把一批问题转成 <see cref="PendingQuestion"/>，推送 <c>question.request</c>；
''' 2. 用 <see cref="TaskCompletionSource(Of TResult)"/> 阻塞工具线程；
''' 3. 页面调用 <c>question.resolve</c> → <see cref="Resolve"/> 完成等待；
''' 4. 超时、用户取消或宿主关闭时调用 <see cref="DeclineAll"/>，绝不永久挂住工具线程。
''' 
''' 注意：<c>ask_user_question</c> 自己也有一段等待（默认 300 秒），这里的超时略长一点，
''' 让工具自己的超时逻辑先生效。
''' </summary>
Public Class QuestionBroker

    ''' <summary>一条等待用户回答的提问批次。</summary>
    Public Class PendingQuestion

        Public Property id As String
        Public Property sessionId As String
        Public Property questions As JsonArray
        Public Property createdAt As String
        Public Property expiresAt As String
        Public Property timeoutMs As Integer

        Friend Property Completion As TaskCompletionSource(Of Dictionary(Of String, String))
    End Class

    ReadOnly _push As Action(Of String, Object)
    ReadOnly _canAsk As Func(Of Boolean)

    ReadOnly _pending As New Dictionary(Of String, PendingQuestion)(StringComparer.Ordinal)
    ReadOnly _sync As New Object()
    Dim _seq As Integer

    Public Sub New(push As Action(Of String, Object), canAsk As Func(Of Boolean))
        If push Is Nothing Then
            Throw New ArgumentNullException(NameOf(push))
        End If

        _push = push
        _canAsk = canAsk
    End Sub

    ''' <summary>等待用户回答的超时时间（毫秒）。</summary>
    Public Property TimeoutMs As Integer = 330000

    ''' <summary>当前未决的提问（页面刷新后重新渲染用）。</summary>
    Public Function Pending() As PendingQuestion()
        SyncLock _sync
            Return _pending.Values.ToArray()
        End SyncLock
    End Function

    ''' <summary>
    ''' 询问用户并把答案写回 <paramref name="e"/>。
    ''' </summary>
    ''' <returns>True 表示用户回答了（答案已通过 <c>Reply</c> 写回）；False 表示已取消 / 超时。</returns>
    Public Function Ask(e As Harness.Tools.QuestionEventArg) As Boolean
        If e Is Nothing Then
            Return False
        End If

        Dim askable As Boolean

        Try
            askable = If(_canAsk Is Nothing, True, _canAsk())
        Catch
            askable = False
        End Try

        If Not askable Then
            Call e.Decline()
            Call PushClosed(Nothing, "declined", "the workbench ui is not ready to answer a question")

            Return False
        End If

        Dim batch As New PendingQuestion With {
            .id = NextId(),
            .questions = ToJson(e.Questions),
            .createdAt = DateTimeOffset.Now.ToString("o"),
            .expiresAt = DateTimeOffset.Now.AddMilliseconds(TimeoutMs).ToString("o"),
            .timeoutMs = TimeoutMs,
            .Completion = New TaskCompletionSource(Of Dictionary(Of String, String))(TaskCreationOptions.RunContinuationsAsynchronously)
        }

        SyncLock _sync
            _pending(batch.id) = batch
        End SyncLock

        Call Push(BridgeProtocol.EventQuestion, New With {
            .id = batch.id,
            .questions = batch.questions,
            .createdAt = batch.createdAt,
            .expiresAt = batch.expiresAt,
            .timeoutMs = batch.timeoutMs
        })

        Dim answers As Dictionary(Of String, String) = Nothing

        Try
            If batch.Completion.Task.Wait(TimeoutMs) Then
                answers = batch.Completion.Task.Result
            End If
        Catch ex As Exception
            answers = Nothing
        End Try

        SyncLock _sync
            Call _pending.Remove(batch.id)
        End SyncLock

        If answers Is Nothing Then
            Call e.Decline()
            Call PushClosed(batch.id, "declined", "no answer arrived before the question expired")

            Return False
        End If

        Call e.Reply(answers)
        Call PushClosed(batch.id, "answered", Nothing)

        Return True
    End Function

    ''' <summary>页面回答一条提问。</summary>
    ''' <param name="id">提问批次 id。</param>
    ''' <param name="answers">每个问题 id → 选中的标签 / 自由文本。</param>
    Public Function Resolve(id As String, answers As Dictionary(Of String, String)) As Boolean
        If String.IsNullOrEmpty(id) Then
            Return False
        End If

        Dim batch As PendingQuestion = Nothing

        SyncLock _sync
            _pending.TryGetValue(id, batch)
        End SyncLock

        If batch Is Nothing Then
            Return False
        End If

        Dim payload As Dictionary(Of String, String) = If(answers, New Dictionary(Of String, String)())

        ' 空答案视为「取消提问」：模型会收到 declined，而不是一份没有答案的 <answers>
        If payload.Count = 0 Then
            Return batch.Completion.TrySetResult(Nothing)
        End If

        Return batch.Completion.TrySetResult(payload)
    End Function

    ''' <summary>宿主关闭 / 用户停止生成时，把所有未决提问置为取消。</summary>
    Public Function DeclineAll(reason As String) As Integer
        Dim items As PendingQuestion()

        SyncLock _sync
            items = _pending.Values.ToArray()
        End SyncLock

        Dim count As Integer = 0

        For Each item In items
            If item.Completion.TrySetResult(Nothing) Then
                count += 1
            End If

            Call PushClosed(item.id, "declined", reason)
        Next

        Return count
    End Function

    ' ========================================================================
    ' internals
    ' ========================================================================

    Private Shared Function ToJson(questions As IReadOnlyList(Of Harness.Tools.UserQuestion)) As JsonArray
        Dim array As New JsonArray()

        If questions Is Nothing Then
            Return array
        End If

        For Each question In questions
            Dim options As New JsonArray()

            If question.Options IsNot Nothing Then
                For Each choice In question.Options
                    Call options.Add(BridgeProtocol.J(
                        "label", If(choice.Label, ""),
                        "description", If(choice.Description, "")))
                Next
            End If

            Call array.Add(BridgeProtocol.J(
                "id", question.Id,
                "question", question.Question,
                "header", question.Header,
                "multiSelect", question.MultiSelect,
                "options", options))
        Next

        Return array
    End Function

    Private Sub PushClosed(id As String, decision As String, reason As String)
        Call Push(BridgeProtocol.EventQuestionClosed, New With {
            .id = id,
            .decision = decision,
            .reason = reason
        })
    End Sub

    Private Sub Push(name As String, payload As Object)
        Try
            Call _push(name, payload)
        Catch
        End Try
    End Sub

    Private Function NextId() As String
        Return "q" & Interlocked.Increment(_seq).ToString()
    End Function

End Class
