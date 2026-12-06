Option Infer On
Imports System.Diagnostics
Imports System.Text.Json.Nodes
Imports Ollama
Imports Ollama.Logging

''' <summary>
''' 一个会话的 token 用量统计。
''' 
''' 三个层次：
''' 
''' 1. **累计**（会话生命周期）——直接读 <see cref="LLMClient.prompt_tokens"/> 等属性；
''' 2. **本轮**——回合开始时记下累计基线，结束时相减；
''' 3. **实时**——流式片段到达时累计字符数，定时估算输出 token 与 tok/s。
''' 
''' tok/s 的口径：回合结束后用 <see cref="ChatSessionLogger.Turns"/> 里每一轮记录的真实
''' <c>StreamMs</c> 与 <c>CompletionTokens</c> 计算（精确值）；生成过程中用「字符启发式 +
''' 流式窗口时长」估算（界面标注为估计值）。
''' </summary>
Public Class UsageTracker

    ReadOnly _sync As New Object()

    Dim _active As Boolean
    Dim _watch As Stopwatch
    Dim _outputChars As Integer
    Dim _thinkChars As Integer
    Dim _streamMs As Double
    Dim _lastDeltaAt As DateTime?

    Dim _basePrompt As Long
    Dim _baseCompletion As Long
    Dim _baseCacheHit As Long
    Dim _baseCacheMiss As Long

    Dim _lastTurn As JsonObject
    Dim _lastRound As JsonObject

    ''' <summary>是否正在统计一轮生成。</summary>
    Public ReadOnly Property IsActive As Boolean
        Get
            SyncLock _sync
                Return _active
            End SyncLock
        End Get
    End Property

    ''' <summary>上一轮结束时的用量快照；还没有跑过任何一轮时为 Nothing。</summary>
    Public ReadOnly Property LastTurn As JsonObject
        Get
            SyncLock _sync
                Return _lastTurn
            End SyncLock
        End Get
    End Property

    ''' <summary>开始统计一轮生成，记录累计基线。</summary>
    Public Sub BeginTurn(client As LLMClient)
        SyncLock _sync
            _active = True
            _watch = Stopwatch.StartNew()
            _outputChars = 0
            _thinkChars = 0
            _streamMs = 0
            _lastDeltaAt = Nothing
            _basePrompt = If(client Is Nothing, 0L, client.prompt_tokens)
            _baseCompletion = If(client Is Nothing, 0L, client.completion_tokens)
            _baseCacheHit = If(client Is Nothing, 0L, client.cache_hit_tokens)
            _baseCacheMiss = If(client Is Nothing, 0L, client.cache_miss_tokens)
        End SyncLock
    End Sub

    ''' <summary>流式输出片段到达（模型正文）。</summary>
    Public Sub AddOutput(text As String)
        If String.IsNullOrEmpty(text) Then
            Return
        End If

        SyncLock _sync
            Dim now As DateTime = DateTime.UtcNow

            If _lastDeltaAt.HasValue Then
                Dim gap As Double = (now - _lastDeltaAt.Value).TotalMilliseconds

                ' 片段之间的短暂停顿算作生成时间；长停顿（工具调用 / 换轮）不计入，
                ' 否则 tok/s 会被工具执行时间稀释
                If gap > 0 AndAlso gap <= 2000 Then
                    _streamMs += gap
                End If
            End If

            _lastDeltaAt = now
            _outputChars += text.Length
        End SyncLock
    End Sub

    ''' <summary>流式思考片段到达（reasoning 模型的 think 通道）。</summary>
    Public Sub AddThink(text As String)
        If String.IsNullOrEmpty(text) Then
            Return
        End If

        SyncLock _sync
            _thinkChars += text.Length
        End SyncLock
    End Sub

    ''' <summary>生成过程中的实时快照（界面标为估算值）。</summary>
    Public Function Tick(client As LLMClient) As JsonObject
        SyncLock _sync
            If Not _active Then
                Return Nothing
            End If

            Dim elapsedMs As Double = If(_watch Is Nothing, 0, _watch.Elapsed.TotalMilliseconds)
            Dim estimated As Integer = EstimateTokens(_outputChars)
            Dim seconds As Double = Math.Max(_streamMs, 1.0R) / 1000.0R

            Return BridgeProtocol.J(
                "live", True,
                "exact", False,
                "elapsedMs", Math.Round(elapsedMs, 1),
                "streamMs", Math.Round(_streamMs, 1),
                "outputChars", _outputChars,
                "thinkChars", _thinkChars,
                "estimatedTokens", estimated,
                "tokensPerSecond", Math.Round(estimated / seconds, 2),
                "promptTokens", If(client Is Nothing, 0L, client.prompt_tokens) - _basePrompt,
                "completionTokens", If(client Is Nothing, 0L, client.completion_tokens) - _baseCompletion,
                "cacheHitTokens", If(client Is Nothing, 0L, client.cache_hit_tokens) - _baseCacheHit,
                "cacheMissTokens", If(client Is Nothing, 0L, client.cache_miss_tokens) - _baseCacheMiss)
        End SyncLock
    End Function

    ''' <summary>结束一轮统计，产出精确的本轮用量。</summary>
    ''' <param name="client">本轮使用的客户端。</param>
    ''' <param name="failure">本轮的错误信息（可空）。</param>
    Public Function Finish(client As LLMClient, Optional failure As String = Nothing) As JsonObject
        Dim turn As New TurnMeasure()

        SyncLock _sync
            _active = False

            If _watch IsNot Nothing Then
                turn.DurationMs = _watch.Elapsed.TotalMilliseconds
                _watch.Stop()
                _watch = Nothing
            End If

            turn.OutputChars = _outputChars
            turn.ThinkChars = _thinkChars
            turn.StreamMs = _streamMs
            turn.PromptTokens = If(client Is Nothing, 0L, client.prompt_tokens) - _basePrompt
            turn.CompletionTokens = If(client Is Nothing, 0L, client.completion_tokens) - _baseCompletion
            turn.CacheHitTokens = If(client Is Nothing, 0L, client.cache_hit_tokens) - _baseCacheHit
            turn.CacheMissTokens = If(client Is Nothing, 0L, client.cache_miss_tokens) - _baseCacheMiss
        End SyncLock

        Dim rounds As RoundMeasure = ReadRounds(client)

        If rounds.StreamMs > 0 Then
            turn.StreamMs = rounds.StreamMs
        End If

        turn.FirstTokenMs = rounds.FirstTokenMs
        turn.RoundCount = rounds.Count
        turn.ToolCalls = rounds.ToolCalls

        If rounds.CompletionTokens > 0 Then
            turn.CompletionTokens = rounds.CompletionTokens
        End If

        If rounds.PromptTokens > 0 Then
            turn.PromptTokens = rounds.PromptTokens
        End If

        Dim seconds As Double = turn.StreamMs / 1000.0R

        If seconds <= 0 Then
            seconds = turn.DurationMs / 1000.0R
        End If

        turn.TokensPerSecond = If(seconds > 0, turn.CompletionTokens / seconds, 0)

        Dim node As JsonObject = BridgeProtocol.J(
            "turn", rounds.Turn,
            "promptTokens", turn.PromptTokens,
            "completionTokens", turn.CompletionTokens,
            "cacheHitTokens", turn.CacheHitTokens,
            "cacheMissTokens", turn.CacheMissTokens,
            "hitRate", HitRate(turn.CacheHitTokens, turn.CacheMissTokens),
            "cacheSupported", If(client Is Nothing, False, client.cache_supported),
            "durationMs", Math.Round(turn.DurationMs, 1),
            "streamMs", Math.Round(turn.StreamMs, 1),
            "firstTokenMs", Math.Round(turn.FirstTokenMs, 1),
            "tokensPerSecond", Math.Round(turn.TokensPerSecond, 2),
            "exact", True,
            "rounds", turn.RoundCount,
            "toolCalls", turn.ToolCalls,
            "outputChars", turn.OutputChars,
            "thinkChars", turn.ThinkChars,
            "at", DateTimeOffset.Now.ToString("o"),
            "error", failure)

        SyncLock _sync
            _lastTurn = node
            _lastRound = rounds.LastRound
        End SyncLock

        Return node
    End Function

    ''' <summary>供 <c>Stats()</c> 使用的轻量摘要（累计 + 本轮 + 上轮）。</summary>
    Public Function Summary(client As LLMClient) As JsonObject
        SyncLock _sync
            ' JsonNode 只能挂在一个父节点下：每次返回都要深拷贝，
            ' 否则第二次 Stats() 会把同一个节点再挂一次并抛异常
            Dim lastTurnCopy As JsonNode = If(_lastTurn Is Nothing, Nothing, _lastTurn.DeepClone())
            Dim lastRoundCopy As JsonNode = If(_lastRound Is Nothing, Nothing, _lastRound.DeepClone())

            Dim node As JsonObject = BridgeProtocol.J(
                "promptTokens", If(client Is Nothing, 0L, client.prompt_tokens),
                "completionTokens", If(client Is Nothing, 0L, client.completion_tokens),
                "cacheHitTokens", If(client Is Nothing, 0L, client.cache_hit_tokens),
                "cacheMissTokens", If(client Is Nothing, 0L, client.cache_miss_tokens),
                "cacheHitRate", If(client Is Nothing, 0.0R, Math.Round(client.cache_hit_rate, 4)),
                "cacheSupported", If(client Is Nothing, False, client.cache_supported),
                "contextTokens", If(client Is Nothing, 0, client.context_tokens),
                "maxContextTokens", If(client Is Nothing, 0, client.max_context_tokens),
                "lastTurn", lastTurnCopy,
                "lastRound", lastRoundCopy)

            Return node
        End SyncLock
    End Function

    ''' <summary>逐请求的用量明细（最近 <paramref name="max"/> 条）。</summary>
    Public Shared Function History(client As LLMClient, Optional max As Integer = 50) As JsonArray
        Dim array As New JsonArray()

        If client Is Nothing Then
            Return array
        End If

        Dim log As ChatUsageRecord() = client.cache_usage_log

        If log Is Nothing OrElse log.Length = 0 Then
            Return array
        End If

        Dim first As Integer = Math.Max(0, log.Length - Math.Max(1, max))

        For i As Integer = first To log.Length - 1
            Dim record As ChatUsageRecord = log(i)

            Call array.Add(BridgeProtocol.J(
                "at", record.TimeStamp.ToString("o"),
                "model", record.Model,
                "promptTokens", record.PromptTokens,
                "completionTokens", record.CompletionTokens,
                "cacheHitTokens", record.CacheHitTokens,
                "cacheMissTokens", record.CacheMissTokens,
                "hitRate", Math.Round(record.HitRate, 4),
                "cacheSupported", record.HasCacheStats))
        Next

        Return array
    End Function

    ''' <summary>清零累计统计与本轮快照（不影响对话上下文）。</summary>
    Public Sub Reset(client As LLMClient)
        SyncLock _sync
            _lastTurn = Nothing
            _lastRound = Nothing
            _outputChars = 0
            _thinkChars = 0
            _streamMs = 0
        End SyncLock

        If client IsNot Nothing Then
            Call client.ResetCacheStats()
        End If
    End Sub

    ''' <summary>清零本会话的累积统计（不影响对话上下文）。</summary>
    Public Shared Function ResetClient(client As LLMClient) As Boolean
        If client Is Nothing Then
            Return False
        End If

        Call client.ResetCacheStats()

        Return True
    End Function

    ' ========================================================================
    ' internals
    ' ========================================================================

    ''' <summary>
    ''' 粗略的 token 估算：ASCII 字符按 4 个 1 token，非 ASCII（中文等）按 1 字符 1 token。
    ''' 只用于生成过程中的实时显示，回合结束后一律使用后端报告的精确值。
    ''' </summary>
    Public Shared Function EstimateTokens(text As String) As Integer
        If String.IsNullOrEmpty(text) Then
            Return 0
        End If

        Dim ascii As Integer = 0
        Dim wide As Integer = 0

        For Each ch As Char In text
            If AscW(ch) < 128 Then
                ascii += 1
            Else
                wide += 1
            End If
        Next

        Return CInt(Math.Ceiling(ascii / 4.0R)) + wide
    End Function

    Private Shared Function HitRate(hit As Long, miss As Long) As Double
        If hit + miss <= 0 Then
            Return 0
        End If

        Return Math.Round(hit / CDbl(hit + miss), 4)
    End Function

    ''' <summary>读取当前会话最后一轮的日志记录，得到精确的首字延迟 / 流式时长 / token 数。</summary>
    Private Shared Function ReadRounds(client As LLMClient) As RoundMeasure
        Dim measure As New RoundMeasure()

        If client Is Nothing OrElse client.SessionLog Is Nothing Then
            Return measure
        End If

        Try
            Dim turns As IReadOnlyList(Of ChatTurnRecord) = client.SessionLog.Turns

            If turns Is Nothing OrElse turns.Count = 0 Then
                Return measure
            End If

            Dim turn As ChatTurnRecord = turns(turns.Count - 1)

            If turn Is Nothing Then
                Return measure
            End If

            measure.Turn = turn.Seq
            measure.ToolCalls = turn.ToolCallCount

            If turn.Rounds Is Nothing Then
                Return measure
            End If

            measure.Count = turn.Rounds.Count

            For Each round As ChatRoundRecord In turn.Rounds
                If round Is Nothing Then
                    Continue For
                End If

                measure.StreamMs += Math.Max(round.StreamMs, 0)

                If measure.FirstTokenMs <= 0 AndAlso round.FirstTokenMs > 0 Then
                    measure.FirstTokenMs = round.FirstTokenMs
                End If

                If round.Usage IsNot Nothing Then
                    measure.PromptTokens += round.Usage.PromptTokens
                    measure.CompletionTokens += round.Usage.CompletionTokens
                End If
            Next

            If turn.Rounds.Count > 0 Then
                measure.LastRound = FromRound(turn.Rounds(turn.Rounds.Count - 1))
            End If
        Catch ex As Exception
            ' 日志结构异常绝不能影响一轮对话的收尾
        End Try

        Return measure
    End Function

    Private Shared Function FromRound(round As ChatRoundRecord) As JsonObject
        If round Is Nothing Then
            Return Nothing
        End If

        Dim completion As Long = 0
        Dim promptTokens As Long = 0
        Dim hit As Long = 0
        Dim miss As Long = 0

        If round.Usage IsNot Nothing Then
            promptTokens = round.Usage.PromptTokens
            completion = round.Usage.CompletionTokens
            hit = round.Usage.CacheHitTokens
            miss = round.Usage.CacheMissTokens
        End If

        Dim seconds As Double = Math.Max(round.StreamMs, 1.0R) / 1000.0R

        Return BridgeProtocol.J(
            "at", round.TimestampUtc,
            "promptTokens", promptTokens,
            "completionTokens", completion,
            "cacheHitTokens", hit,
            "cacheMissTokens", miss,
            "hitRate", If(round.Usage Is Nothing, 0.0R, Math.Round(round.Usage.HitRate, 4)),
            "firstTokenMs", Math.Round(round.FirstTokenMs, 1),
            "streamMs", Math.Round(round.StreamMs, 1),
            "durationMs", Math.Round(round.DurationMs, 1),
            "tokensPerSecond", Math.Round(completion / seconds, 2))
    End Function

    Private Class TurnMeasure
        Public Property DurationMs As Double
        Public Property StreamMs As Double
        Public Property FirstTokenMs As Double
        Public Property OutputChars As Integer
        Public Property ThinkChars As Integer
        Public Property PromptTokens As Long
        Public Property CompletionTokens As Long
        Public Property CacheHitTokens As Long
        Public Property CacheMissTokens As Long
        Public Property TokensPerSecond As Double
        Public Property RoundCount As Integer
        Public Property ToolCalls As Integer
    End Class

    Private Class RoundMeasure
        Public Property Turn As Integer
        Public Property Count As Integer
        Public Property ToolCalls As Integer
        Public Property StreamMs As Double
        Public Property FirstTokenMs As Double
        Public Property PromptTokens As Long
        Public Property CompletionTokens As Long
        Public Property LastRound As JsonObject
    End Class

End Class
