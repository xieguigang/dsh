Option Infer On

Imports System.Text
Imports System.Text.RegularExpressions
Imports System.Threading
Imports System.Threading.Tasks
Imports Ollama

''' <summary>
''' 独立于主对话的「摘要 LLM」：生成会话标题与逐回合标题（TOC）。
''' 
''' 三条约束：
''' 
''' 1. **独立客户端**：不复用 <see cref="AgentSession"/> 的客户端，否则摘要提示词会被
'''    写进用户对话上下文，还会把摘要文本混进流式输出与用量统计；
''' 2. **无记忆、少轮次**：<c>preserveMemory:=False</c> + <c>maxRounds:=2</c>，每次调用
'''    都是一次性纯文本请求，客户端按配置签名缓存，不重复创建；
''' 3. **绝不阻塞主回合**：所有方法都可以 fire-and-forget，内部有超时，任何失败都吞掉
'''    并写日志，由调用方用占位标题兜底。
''' </summary>
Public Class LlmSummarizer
    Implements IDisposable

    ''' <summary>单次摘要请求的超时时间（秒）。</summary>
    Public Const TimeoutSeconds As Integer = 20

    Const TitleSystemPrompt As String =
        "You write very short session titles for a desktop LLM agent workbench. " &
        "Reply with the title only: one sentence, no quotes, no markdown, no trailing punctuation. " &
        "Write 30-50 characters for Chinese, or about 8-14 words for English. " &
        "Name the concrete goal of the user's request, not the tooling. Use the same language as the user's message."

    Const TurnSystemPrompt As String =
        "You write very short labels for the turns of a conversation with a desktop LLM agent. " &
        "Reply with the label only: no quotes, no markdown. Write at most 30 characters for Chinese, " &
        "or about 6-10 words for English. Name the concrete task this exchange accomplished. " &
        "Use the same language as the user's message."

    ReadOnly _config As Func(Of LLMConfig)
    ReadOnly _sync As New Object()
    ''' <summary>同一时刻只允许一个摘要请求：共享的 LLMClient 不适合并发调用。</summary>
    ReadOnly _gate As New SemaphoreSlim(1, 1)

    Dim _client As LLMClient
    Dim _signature As String

    ''' <param name="configProvider">每次取当前生效的 llm.ini 配置（配置可能被用户随时修改）。</param>
    Public Sub New(configProvider As Func(Of LLMConfig))
        If configProvider Is Nothing Then
            Throw New ArgumentNullException(NameOf(configProvider))
        End If

        _config = configProvider
    End Sub

    ''' <summary>把首条用户消息总结成一句话的会话标题（30–50 字）。失败返回 Nothing。</summary>
    Public Async Function SuggestTitleAsync(userText As String,
                                           Optional cancellationToken As CancellationToken = Nothing) As Task(Of String)
        Dim text As String = Clamp(userText, 4000)

        If text.Length = 0 Then
            Return Nothing
        End If

        Dim prompt As New StringBuilder()
        Call prompt.AppendLine(TitleSystemPrompt)
        Call prompt.AppendLine()
        Call prompt.AppendLine("User's first message:")
        Call prompt.AppendLine(text)
        Call prompt.AppendLine()
        Call prompt.AppendLine("Write the session title now.")

        Dim raw As String = Await CompleteAsync(prompt.ToString(), cancellationToken)

        Return SanitizeTitle(raw, 50)
    End Function

    ''' <summary>
    ''' 把一轮「用户提问 → assistant 回答」总结成不超过 30 字的标题。
    ''' 失败返回 Nothing，由调用方用问题前 30 字兜底。
    ''' </summary>
    Public Async Function SuggestTurnTitleAsync(question As String,
                                                answer As String,
                                                toolNames As String(),
                                                Optional cancellationToken As CancellationToken = Nothing) As Task(Of String)
        Dim ask As String = Clamp(question, 2000)

        If ask.Length = 0 Then
            Return Nothing
        End If

        Dim prompt As New StringBuilder()
        Call prompt.AppendLine(TurnSystemPrompt)
        Call prompt.AppendLine()
        Call prompt.AppendLine("User question:")
        Call prompt.AppendLine(ask)
        Call prompt.AppendLine()
        Call prompt.AppendLine("Assistant answer:")
        Call prompt.AppendLine(Clamp(answer, 8000))

        If toolNames IsNot Nothing AndAlso toolNames.Length > 0 Then
            Call prompt.AppendLine()
            Call prompt.AppendLine("Tools used: " & String.Join(", ", toolNames.Take(12)))
        End If

        Call prompt.AppendLine()
        Call prompt.AppendLine("Write the turn label now.")

        Dim raw As String = Await CompleteAsync(prompt.ToString(), cancellationToken)

        Return SanitizeTitle(raw, 30)
    End Function

    ''' <summary>
    ''' 清洗模型返回的标题：去代码围栏、去「标题：」之类前缀、只保留第一行、
    ''' 去引号与多余空白，并按上限截断。供自检直接调用。
    ''' </summary>
    Friend Shared Function SanitizeTitle(raw As String, maxChars As Integer) As String
        If String.IsNullOrWhiteSpace(raw) Then
            Return Nothing
        End If

        Dim text As String = raw.Trim()

        ' 去掉整段代码围栏
        If text.StartsWith("```", StringComparison.Ordinal) Then
            Dim lines As New List(Of String)(text.Replace(vbCrLf, vbLf).Split(ControlChars.Lf))

            If lines.Count > 0 AndAlso lines(0).TrimStart().StartsWith("```", StringComparison.Ordinal) Then
                Call lines.RemoveAt(0)
            End If

            If lines.Count > 0 AndAlso lines(lines.Count - 1).Trim().StartsWith("```", StringComparison.Ordinal) Then
                Call lines.RemoveAt(lines.Count - 1)
            End If

            text = String.Join(vbLf, lines.ToArray()).Trim()
        End If

        ' 只保留第一行
        text = text.Replace(vbCrLf, vbLf).Split(ControlChars.Lf)(0).Trim()

        Dim prefixes As String() = {"标题：", "标题:", "会话标题：", "会话标题:", "Title:", "title:", "Label:", "label:"}

        For Each prefix As String In prefixes
            If text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) Then
                text = text.Substring(prefix.Length).Trim()
            End If
        Next

        If text.StartsWith("#", StringComparison.Ordinal) Then
            text = text.TrimStart("#"c).Trim()
        End If

        If text.StartsWith("- ", StringComparison.Ordinal) OrElse text.StartsWith("* ", StringComparison.Ordinal) Then
            text = text.Substring(2).Trim()
        End If

        text = text.Trim(""""c, "'"c, "`"c, "*"c, " "c, ControlChars.Tab)
        text = text.Replace("“", "").Replace("”", "").Replace("‘", "").Replace("’", "")
        text = Regex.Replace(text, "\s+", " ").Trim()

        If text.Length = 0 Then
            Return Nothing
        End If

        If text.Length > maxChars Then
            text = text.Substring(0, maxChars).Trim()
        End If

        Return If(text.Length >= 2, text, Nothing)
    End Function

    ' ========================================================================
    ' internals
    ' ========================================================================

    Private Async Function CompleteAsync(prompt As String, cancellationToken As CancellationToken) As Task(Of String)
        Dim client As LLMClient = EnsureClient()

        If client Is Nothing Then
            Return Nothing
        End If

        Try
            Await _gate.WaitAsync(cancellationToken)
        Catch ex As OperationCanceledException
            Return Nothing
        End Try

        Dim timeout As New CancellationTokenSource(TimeSpan.FromSeconds(TimeoutSeconds))
        Dim linked As CancellationTokenSource = Nothing
        Dim token As CancellationToken

        If cancellationToken.CanBeCanceled Then
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token)
            token = linked.Token
        Else
            token = timeout.Token
        End If

        Try
            Dim response As LLMsResponse = Await client.Chat(prompt, token)

            If response Is Nothing Then
                Return Nothing
            End If

            Return If(response.output, "").Trim()
        Catch ex As MaxTryRunException
            Call WorkbenchLog.Write("summary", $"the summarizer produced no answer: {ex.Message}")
        Catch ex As OperationCanceledException
            Call WorkbenchLog.Write("summary", $"the summarizer timed out after {TimeoutSeconds}s")
        Catch ex As Exception
            Call WorkbenchLog.Write("summary", $"the summarizer failed: {ex.Message}")
        Finally
            If linked IsNot Nothing Then
                Call linked.Dispose()
            End If

            Call timeout.Dispose()

            Try
                Call _gate.Release()
            Catch
            End Try
        End Try

        Return Nothing
    End Function

    ''' <summary>按当前配置签名取（或重建）缓存的无状态客户端。</summary>
    Private Function EnsureClient() As LLMClient
        Dim config As LLMConfig = Nothing

        Try
            config = _config()
        Catch ex As Exception
            Call WorkbenchLog.Write("summary", $"cannot read the llm configuration: {ex.Message}")

            Return Nothing
        End Try

        If config Is Nothing OrElse String.IsNullOrWhiteSpace(config.provider) OrElse String.IsNullOrWhiteSpace(config.model) Then
            Return Nothing
        End If

        Dim url As String = If(config.HasSummaryModel, config.summary_provider, config.provider)
        Dim model As String = If(config.HasSummaryModel, config.summary_model, config.model)
        Dim key As String = If(String.IsNullOrWhiteSpace(config.summary_key), config.key, config.summary_key)
        Dim signature As String = url & "|" & model & "|" & If(key, "")

        SyncLock _sync
            If _client IsNot Nothing AndAlso String.Equals(_signature, signature, StringComparison.Ordinal) Then
                Return _client
            End If

            If _client IsNot Nothing Then
                Try
                    Call _client.Dispose()
                Catch
                End Try

                _client = Nothing
                _signature = Nothing
            End If

            Try
                Dim provider As ILLMProvider = LLMUrl.Create(url, apikey:=key)
                Dim client As New LLMClient(provider, model, preserveMemory:=False, maxRound:=2) With {
                    .temperature = 0.2,
                    .echo_think_chunks = False
                }

                _client = client
                _signature = signature

                Return client
            Catch ex As Exception
                Call WorkbenchLog.Write("summary", $"cannot create the summarizer client: {ex.Message}")

                Return Nothing
            End Try
        End SyncLock
    End Function

    Private Shared Function Clamp(text As String, limit As Integer) As String
        If String.IsNullOrWhiteSpace(text) Then
            Return ""
        End If

        Dim trimmed As String = text.Trim()

        Return If(trimmed.Length > limit, trimmed.Substring(0, limit), trimmed)
    End Function

    Protected Overridable Sub Dispose(disposing As Boolean)
        If Not disposing Then
            Return
        End If

        SyncLock _sync
            If _client IsNot Nothing Then
                Try
                    Call _client.Dispose()
                Catch
                End Try

                _client = Nothing
                _signature = Nothing
            End If
        End SyncLock

        Try
            Call _gate.Dispose()
        Catch
        End Try
    End Sub

    Public Sub Dispose() Implements IDisposable.Dispose
        Call Dispose(True)
        GC.SuppressFinalize(Me)
    End Sub

End Class
