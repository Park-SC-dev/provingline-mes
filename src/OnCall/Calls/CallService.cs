using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using OnCall.Escalation;

namespace OnCall.Calls;

public sealed record CallStart(long CallId, string Language, string GreetingText, byte[] GreetingAudio);

/// <summary>TurnNo is the AI turn's number in the log (2k for exchange k); its audio is served under that number.</summary>
public sealed record TurnReply(int TurnNo, string ReplyText, byte[] ReplyAudio, bool Ended, string? Outcome);

/// <summary>A call request that cannot be served; the route answers <see cref="StatusCode"/> with the Korean message.</summary>
public sealed class CallRefusedException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// AI calls (spec 6, 7). The engine rings (an open calls row); <see cref="StartAsync"/> answers it with the fixed greeting; every
/// <see cref="TurnAsync"/> is speech → LLM with read-only tools → grounding guard → speech, logged as a person turn and an AI turn whose Korean
/// translation follows in the background. Limits: MaxTurns exchanges, MaxCallSeconds from the ring, LlmTimeoutSeconds per LLM reply.
/// Once a turn has an answer it is logged and its outcome applied even when the request is cancelled meanwhile (the browser left, or
/// Ops.Console gave up waiting): a record_response that already moved the page must never be left without the exchange that explains it.
/// </summary>
public sealed class CallService(PageStore store, IMesReader mes, EscalationEngine engine, CallTools tools, ISpeechToText stt, ITextToSpeech tts,
    IChatModel chat, TimeProvider time, IOptions<OnCallOptions> options, IServiceScopeFactory scopes, IHostApplicationLifetime lifetime,
    ILogger<CallService> log)
{
    const int MaxToolRounds = 3;
    static readonly TimeSpan KeepEndedSession = TimeSpan.FromMinutes(10);

    readonly ConcurrentDictionary<long, CallSession> _sessions = new();

    OnCallOptions O => options.Value;

    /// <summary>
    /// Answers the page's ringing call: the open calls row the engine made (never a new one). The greeting is a fixed sentence with the minutes
    /// since the stop by factory time (asOf − since, spec D1), not an LLM reply. Answering again returns the same greeting.
    /// </summary>
    public async Task<CallStart> StartAsync(long pageId, CancellationToken ct)
    {
        PruneEnded();
        var page = await store.PageAsync(pageId, ct) ?? throw new CallRefusedException(404, $"호출 {pageId}을(를) 찾지 못했습니다.");
        var open = await store.OpenCallAsync(pageId, ct) ?? throw new CallRefusedException(404, $"호출 {pageId}에 지금 받을 통화가 없습니다.");
        if (_sessions.TryGetValue(open.CallId, out var known)) return new CallStart(open.CallId, known.Context.Language, known.Greeting, known.Audio(0) ?? []);
        var call = await store.CallAsync(open.CallId, ct) ?? throw new CallRefusedException(404, $"통화 {open.CallId}을(를) 찾지 못했습니다.");

        var overview = await mes.OverviewAsync(ct);
        var alert = overview.Alerts.FirstOrDefault(a => EscalationEngine.IsBreakdown(a) && a.Subject == page.EquipmentCode);
        var since = alert?.Since ?? page.DownAt;
        var stoppedSeconds = Math.Max(0, overview.AsOf - since);
        var minutes = (int)(stoppedSeconds / 60);
        var lang = call.Language;
        var greeting = Phrases.Greeting(lang, page.EquipmentCode, Phrases.Breakdown(lang), minutes);
        var alertJson = new JsonObject
        {
            ["equipmentCode"] = page.EquipmentCode, ["opCode"] = page.OpCode, ["kind"] = "breakdown", ["elapsedSeconds"] = stoppedSeconds,
        }.ToJsonString();
        var ctx = new CallContext(call.CallId, pageId, call.PersonId, lang, page.EquipmentCode, page.OpCode, page.DownAt);
        var session = new CallSession(ctx, call.VoiceId ?? "", greeting, alertJson, call.StartedWall, call.TurnCount);
        session.SetAudio(0, await SpeakAsync(greeting, session, ct));
        if (!_sessions.TryAdd(call.CallId, session)) session = _sessions[call.CallId];
        else
        {
            var greetingKo = lang == "ko" ? greeting : Phrases.Greeting("ko", page.EquipmentCode, Phrases.Breakdown("ko"), minutes);
            // The session is in place now, so a second answer returns it: the greeting row and the answered mark must not be lost to a cancelled request.
            await store.AddTurnsAsync(call.CallId, [new TurnRow(call.CallId, 0, "ai", greeting, greetingKo, null, false, null)], null, CancellationToken.None);
            await engine.AnsweredAsync(pageId, call.CallId, call.StartedWall, CancellationToken.None); // from now MaxCall, not the ring time, before the next rank
            log.LogInformation("통화 {CallId}: 호출 {PageId}의 전화를 받았습니다.", call.CallId, pageId);
            for (var n = 1; n <= Phrases.FillerCount; n++) _ = FillerTask(session, n); // ready before the first question
        }
        return new CallStart(call.CallId, lang, session.Greeting, session.Audio(0) ?? []);
    }

    /// <summary>
    /// One spoken turn: speech to text; nothing heard → SayAgain; page resolved → Resolved and the end; otherwise the LLM with at most three
    /// tool rounds, whose answer must pass the grounding guard or becomes NotInMes. Then speech, the two log rows and the Korean translation.
    /// </summary>
    public async Task<TurnReply> TurnAsync(long callId, Stream audio, string contentType, CancellationToken ct)
    {
        var s = _sessions.TryGetValue(callId, out var found) ? found : throw new CallRefusedException(404, $"통화 {callId}을(를) 먼저 받으세요.");
        await s.Gate.WaitAsync(ct);
        try
        {
            if (s.Ended) throw Over(callId);
            var call = await store.CallAsync(callId, ct) ?? throw new CallRefusedException(404, $"통화 {callId}을(를) 찾지 못했습니다.");
            if (call.Outcome is { } closed && closed != "resolved")
            {
                // Ended elsewhere: acknowledged in the inbox, or the engine gave up waiting.
                s.EndedWall = call.EndedWall ?? time.GetUtcNow();
                throw Over(callId);
            }

            var clock = Stopwatch.StartNew();
            var lang = s.Context.Language;
            var exchange = s.Exchanges + 1;
            var answer = await AnswerAsync(s, call, audio, contentType, ct);
            // From here the exchange is persisted whatever happens to the request.
            var persist = CancellationToken.None;

            var ended = answer.EndOutcome is not null;
            var reply = answer.Text;
            var replyKo = answer.TextKo;
            if (!ended && (exchange >= O.MaxTurns || time.GetUtcNow() - s.RingWall >= O.MaxCall))
            {
                reply += " " + Phrases.Goodbye(lang);
                replyKo = replyKo is null ? null : replyKo + " " + Phrases.Goodbye("ko");
                ended = true;
            }

            byte[] mp3;
            try { mp3 = await SpeakAsync(reply, s, ct); }
            catch (OperationCanceledException) { mp3 = []; } // nobody is listening any more; the log still gets the turn
            var personNo = 2 * exchange - 1;
            var aiNo = 2 * exchange;
            // Marked before the rows exist, so no poll of the log ever sees them as failed translations (번역 실패) in between.
            if (lang != "ko") store.BeginTranslating(callId, [personNo, aiNo]);
            try
            {
                await store.AddTurnsAsync(callId,
                [
                    new TurnRow(callId, personNo, "person", answer.Heard, lang == "ko" || answer.Heard.Length == 0 ? answer.Heard : null, null, false, null),
                    new TurnRow(callId, aiNo, "ai", reply, lang == "ko" ? reply : replyKo, answer.ToolsUsed, answer.GuardReplaced, (int)clock.ElapsedMilliseconds),
                ], exchange, persist);
            }
            catch
            {
                store.EndTranslating(callId, personNo);
                store.EndTranslating(callId, aiNo);
                throw;
            }
            s.Exchanges = exchange;
            s.SetAudio(aiNo, mp3);

            string? outcome = null;
            if (ended) outcome = await FinishAsync(s, answer.EndOutcome ?? "no_answer", persist);
            if (lang != "ko") TranslateLater(callId, [personNo, aiNo]);
            return new TurnReply(aiNo, reply, mp3, ended, outcome);
        }
        finally { s.Gate.Release(); }
    }

    /// <summary>Hangs up: ended_wall, the outcome (no_answer unless the call already has one) and a call_ended event.</summary>
    public async Task EndAsync(long callId, CancellationToken ct)
    {
        if (_sessions.TryGetValue(callId, out var s))
        {
            await s.Gate.WaitAsync(ct);
            try { await FinishAsync(s, "no_answer", ct); }
            finally { s.Gate.Release(); }
            return;
        }
        var call = await store.CallAsync(callId, ct) ?? throw new CallRefusedException(404, $"통화 {callId}을(를) 찾지 못했습니다.");
        if (call.Outcome is null) await CloseRowAsync(call.CallId, call.PageId, call.PersonId, "no_answer", ct);
    }

    /// <summary>Translates one logged turn into Korean again (the 다시 번역 button). Null when it failed again; the row stays without text_ko. A turn that already has Korean returns it.</summary>
    public async Task<string?> TranslateAsync(long callId, int turnNo, CancellationToken ct)
    {
        var call = await store.CallAsync(callId, ct) ?? throw new CallRefusedException(404, $"통화 {callId}을(를) 찾지 못했습니다.");
        var turn = await store.TurnAsync(callId, turnNo, ct) ?? throw new CallRefusedException(404, $"통화 {callId}에 {turnNo}번 말이 없습니다.");
        if (turn.TextKo is not null) return turn.TextKo; // already translated: the button never pays for a second LLM request
        // Still being translated in the background: a second request would only pay twice and race it (review 2026-11-18).
        if (store.IsTranslating(callId, turnNo)) throw new CallRefusedException(409, "지금 번역하고 있습니다. 잠시 뒤 기록에 저절로 채워집니다.");
        return await TranslateTurnAsync(store, chat, call.Language, turn, ct);
    }

    /// <summary>The mp3 of an AI turn of an answered call (0 is the greeting); null when there is none.</summary>
    public byte[]? Audio(long callId, int turnNo) => _sessions.TryGetValue(callId, out var s) ? s.Audio(turnNo) : null;

    // Hold lines by (voice, language, n): made once per voice and kept, so a call's hold line is in the same voice as its answers.
    readonly ConcurrentDictionary<(string Voice, string Lang, int N), Task<byte[]>> _fillers = new();

    /// <summary>Hold line n (1..3) of this call in the call's own voice; null when the call is not open here, n is out of range or speech failed.</summary>
    public async Task<byte[]?> FillerAsync(long callId, int n)
    {
        if (n < 1 || n > Phrases.FillerCount || !_sessions.TryGetValue(callId, out var s)) return null;
        try
        {
            var mp3 = await FillerTask(s, n);
            return mp3.Length > 0 ? mp3 : null;
        }
        catch (OperationCanceledException) { return null; } // the service is stopping: no hold line, not an error
    }

    Task<byte[]> FillerTask(CallSession s, int n)
    {
        var key = (s.VoiceId, s.Context.Language, n);
        var task = _fillers.GetOrAdd(key, _ => SpeakAsync(Phrases.Filler(s.Context.Language, n), s, lifetime.ApplicationStopping));
        // A failed one is tried again next time, not kept.
        task.ContinueWith(t => { if (t.IsFaulted || t.IsCanceled || t.Result.Length == 0) _fillers.TryRemove(new KeyValuePair<(string, string, int), Task<byte[]>>(key, task)); },
            TaskScheduler.Default);
        return task;
    }

    sealed record Answer(string Heard, string Text, string? TextKo, string? ToolsUsed, bool GuardReplaced, string? EndOutcome);

    async Task<Answer> AnswerAsync(CallSession s, CallRow call, Stream audio, string contentType, CancellationToken ct)
    {
        var lang = s.Context.Language;
        string heard;
        try { heard = (await stt.TranscribeAsync(audio, contentType, lang, ct)).Trim(); }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("통화 {CallId}: 음성 인식이 실패했습니다({Error}).", s.Context.CallId, e.GetType().Name);
            return Fixed("", lang, Phrases.LlmDown) with { EndOutcome = "failed" };
        }
        if (heard.Length == 0) return Fixed(heard, lang, Phrases.SayAgain);
        if (call.Outcome == "resolved" || (await store.PageAsync(s.Context.PageId, ct))?.Status == "resolved")
            return Fixed(heard, lang, Phrases.Resolved) with { EndOutcome = "resolved" };

        var system = SystemPrompt.ForCall(s.Context, s.Greeting);
        var messages = new List<ChatMessage>(s.History) { ChatMessage.User(heard) };
        var evidence = new List<string> { s.Greeting, s.AlertJson };
        var used = new JsonArray();
        string? recorded = null;
        string? text = null;
        var capped = false;
        try
        {
            for (var round = 0; ; round++)
            {
                ChatReply reply;
                try { reply = await CompleteAsync(new ChatRequest(system, messages.ToList(), tools.Specs), ct); }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    log.LogWarning("통화 {CallId}: LLM이 제시간에 답하지 못했습니다({Error}).", s.Context.CallId, e.GetType().Name);
                    return Fixed(heard, lang, Phrases.LlmDown) with { ToolsUsed = Json(used), EndOutcome = recorded ?? "failed" };
                }
                if (reply.Calls.Count == 0)
                {
                    text = reply.Text?.Trim();
                    break;
                }
                if (round == MaxToolRounds)
                {
                    // Still asking for tools: no answer to give. Not a guard replacement, so it is noted beside the tools instead.
                    log.LogWarning("통화 {CallId}: LLM이 도구를 {Rounds}번 넘게 불러 확인 불가로 답합니다.", s.Context.CallId, MaxToolRounds);
                    used.Add(new JsonObject { ["note"] = "tool_round_cap" });
                    capped = true;
                    break;
                }
                foreach (var toolCall in reply.Calls)
                {
                    messages.Add(ChatMessage.ModelCall(toolCall));
                    var result = await tools.ExecuteAsync(toolCall, s.Context, ct);
                    messages.Add(ChatMessage.Tool(result));
                    evidence.Add(result.Json);
                    used.Add(UsedEntry(toolCall, result));
                    if (toolCall.Name == "record_response" && RecordedOutcome(result.Json) is { } o) recorded = o;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && recorded is not null)
        {
            // The request went away after record_response changed the page: end the call on that outcome and log the exchange.
            log.LogWarning("통화 {CallId}: 답을 만드는 중에 요청이 끊겼습니다. 기록한 응답({Outcome})으로 통화를 마칩니다.", s.Context.CallId, recorded);
            return Fixed(heard, lang, Phrases.Goodbye) with { ToolsUsed = Json(used), EndOutcome = recorded };
        }

        // guard_replaced means the grounding guard ran and failed; an empty answer (or the tool-round cap) also says NotInMes, without that mark.
        var guardReplaced = false;
        var noAnswer = string.IsNullOrEmpty(text);
        if (noAnswer)
        {
            if (!capped)
            {
                log.LogWarning("통화 {CallId}: LLM이 대답을 내지 않아 확인 불가로 답합니다.", s.Context.CallId);
                used.Add(new JsonObject { ["note"] = "empty_reply" });
            }
        }
        else if (GroundingGuard.Check(text!, new Evidence(evidence)) is { Passed: false } guard)
        {
            log.LogWarning("통화 {CallId}: 근거 없는 값({Values})이 있어 확인 불가로 바꿉니다.", s.Context.CallId, string.Join(", ", guard.Ungrounded));
            guardReplaced = true;
        }

        var notInMes = noAnswer || guardReplaced;
        var spoken = notInMes ? Phrases.NotInMes(lang) : text!;
        messages.Add(ChatMessage.Model(spoken));
        s.History.Clear();
        s.History.AddRange(messages);
        return new Answer(heard, spoken, notInMes ? Phrases.NotInMes("ko") : KoreanOfFixed(lang, spoken), Json(used), guardReplaced, recorded);
    }

    /// <summary>One LLM reply within LlmTimeoutSeconds; a timeout surfaces as an exception like any other LLM failure.</summary>
    async Task<ChatReply> CompleteAsync(ChatRequest request, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(O.LlmTimeoutSeconds));
        var failed = true;
        try
        {
            var reply = await chat.CompleteAsync(request, timeout.Token);
            failed = false;
            return reply;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("The LLM did not answer in time."); }
        finally { await CountLlmAsync(store, "answer", failed); }
    }

    /// <summary>Counts one Gemini request (oncall.llm_usage). A count that cannot be written is logged and never fails the call.</summary>
    async Task CountLlmAsync(PageStore to, string purpose, bool failed)
    {
        try { await to.CountLlmAsync(purpose, failed, time.GetUtcNow(), time.LocalTimeZone, CancellationToken.None); }
        catch (Exception e) { log.LogWarning("Gemini 요청 수를 기록하지 못했습니다({Error}).", e.GetType().Name); }
    }

    /// <summary>Ends the call with <paramref name="outcome"/> unless it already has one, and returns the outcome it ended with.</summary>
    async Task<string?> FinishAsync(CallSession s, string outcome, CancellationToken ct)
    {
        s.EndedWall ??= time.GetUtcNow();
        var call = await store.CallAsync(s.Context.CallId, ct);
        if (call is null) return outcome;
        if (call.Outcome is null) await CloseRowAsync(call.CallId, call.PageId, call.PersonId, outcome, ct);
        log.LogInformation("통화 {CallId}: 통화를 마칩니다({Outcome}).", call.CallId, outcome);
        return (await store.CallAsync(s.Context.CallId, ct))?.Outcome ?? outcome;
    }

    /// <summary>
    /// Closes an open call row. Through the engine when it knows the outcome, so the page moves on (failed and no_answer pass it to the next
    /// rank at the next tick); directly, with the call_ended event, when the page is already closed.
    /// </summary>
    async Task CloseRowAsync(long callId, long pageId, short personId, string outcome, CancellationToken ct)
    {
        if (EscalationEngine.Outcomes.Contains(outcome) && await engine.ApplyOutcomeAsync(pageId, outcome, ct)) return;
        if (await store.EndCallAsync(callId, outcome, time.GetUtcNow(), ct))
            await store.AddEventAsync(pageId, time.GetUtcNow(), "call_ended", personId, outcome, ct);
    }

    async Task<byte[]> SpeakAsync(string text, CallSession s, CancellationToken ct)
    {
        try { return await tts.SpeakAsync(text, s.Context.Language, s.VoiceId, ct); }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // The text still goes back; the screen shows it without sound.
            log.LogWarning("통화 {CallId}: 음성 합성이 실패했습니다({Error}).", s.Context.CallId, e.GetType().Name);
            return [];
        }
    }

    /// <summary>Translates the turns after the reply has gone, in a scope of their own; a failure leaves text_ko null for the retry button.</summary>
    void TranslateLater(long callId, int[] turnNos)
    {
        var stopping = lifetime.ApplicationStopping;
        store.BeginTranslating(callId, turnNos); // already marked by the caller before the rows were written; kept so any caller is covered
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopes.CreateScope();
                var scopedStore = scope.ServiceProvider.GetRequiredService<PageStore>();
                var scopedChat = scope.ServiceProvider.GetRequiredService<IChatModel>();
                var call = await scopedStore.CallAsync(callId, stopping);
                if (call is null) return;
                foreach (var n in turnNos)
                    if (await scopedStore.TurnAsync(callId, n, stopping) is { TextKo: null } turn)
                        await TranslateTurnAsync(scopedStore, scopedChat, call.Language, turn, stopping);
            }
            catch (Exception e)
            {
                log.LogWarning("통화 {CallId}: 번역을 기록하지 못했습니다({Error}).", callId, e.GetType().Name);
            }
            finally
            {
                foreach (var n in turnNos) store.EndTranslating(callId, n);
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Writes the turn's Korean. An AI turn's translation must pass the grounding guard against what the AI actually said, so a translation that
    /// adds or changes a number or code is not kept: the row stays without text_ko and the screen shows 번역 실패 with the retry button.
    /// </summary>
    async Task<string?> TranslateTurnAsync(PageStore turnStore, IChatModel model, string lang, TurnRow turn, CancellationToken ct)
    {
        string? ko;
        if (lang == "ko" || turn.TextOriginal.Length == 0) ko = turn.TextOriginal;
        else
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(O.LlmTimeoutSeconds));
                ko = (await model.CompleteAsync(new ChatRequest(SystemPrompt.Translation(lang), [ChatMessage.User(turn.TextOriginal)], []), timeout.Token)).Text?.Trim();
                await CountLlmAsync(turnStore, "translation", false);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                await CountLlmAsync(turnStore, "translation", true);
                log.LogWarning("통화 {CallId}: {TurnNo}번 말을 번역하지 못했습니다({Error}).", turn.CallId, turn.TurnNo, e.GetType().Name);
                return null;
            }
            if (string.IsNullOrEmpty(ko)) return null;
            // Evidence: only what the AI said, with its number words as digits, so "tíz perc" may become "10분" but the translation cannot add a
            // number the AI did not say, even one the turn's MES results hold.
            string[] evidence = [turn.TextOriginal, string.Join(" ", NumberWords.Digits(turn.TextOriginal))];
            if (turn.Speaker == "ai" && GroundingGuard.Check(ko, new Evidence(evidence)) is { Passed: false } guard)
            {
                log.LogWarning("통화 {CallId}: {TurnNo}번 말의 번역에 원문에 없는 값({Values})이 있어 버립니다.", turn.CallId, turn.TurnNo, string.Join(", ", guard.Ungrounded));
                return null;
            }
        }
        await turnStore.SetTextKoAsync(turn.CallId, turn.TurnNo, ko, ct);
        return ko;
    }

    /// <summary>A fixed sentence needs no translation: its Korean is in the phrase book.</summary>
    static Answer Fixed(string heard, string lang, Func<string, string> phrase) => new(heard, phrase(lang), phrase("ko"), null, false, null);

    static readonly Func<string, string>[] FixedPhrases =
        [Phrases.NotInMes, Phrases.FieldDecision, Phrases.LlmDown, Phrases.SayAgain, Phrases.Resolved, Phrases.Goodbye];

    /// <summary>The Korean of an LLM answer that is word for word one of the fixed sentences (the prompt asks for them so); otherwise null.</summary>
    static string? KoreanOfFixed(string lang, string text) => FixedPhrases.FirstOrDefault(p => p(lang) == text) is { } phrase ? phrase("ko") : null;

    /// <summary>tools_used entry (spec 7): the tool, its arguments, what it actually read (target) and its result.</summary>
    static JsonObject UsedEntry(ToolCall call, ToolResult result)
    {
        JsonNode? resultNode;
        try { resultNode = JsonNode.Parse(result.Json); } catch (JsonException) { resultNode = result.Json; }
        var target = resultNode is JsonObject o ? (o["code"] ?? o["opCode"])?.GetValue<string>() : null;
        return new JsonObject
        {
            ["name"] = call.Name,
            ["args"] = call.Args.ValueKind is JsonValueKind.Undefined ? null : JsonNode.Parse(call.Args.GetRawText()),
            ["target"] = target,
            ["result"] = resultNode,
        };
    }

    static string? RecordedOutcome(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("recorded", out var r) && r.ValueKind == JsonValueKind.True ? doc.RootElement.GetProperty("outcome").GetString() : null;
    }

    static string? Json(JsonArray used) => used.Count == 0 ? null : used.ToJsonString();

    static CallRefusedException Over(long callId) => new(409, $"통화 {callId}은(는) 이미 끝났습니다.");

    void PruneEnded()
    {
        var cutoff = time.GetUtcNow() - KeepEndedSession;
        foreach (var (id, s) in _sessions)
            if (s.EndedWall is { } ended && ended < cutoff) _sessions.TryRemove(id, out _);
    }
}
