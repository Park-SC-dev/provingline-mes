using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OnCall.Calls;
using ProvingLine.Contracts;

namespace OnCall.Tests;

/// <summary>
/// AI calls (spec 6, 7) with fake speech and LLM. NOTCH-C2 at P07: rank 1 is person 4, Nagy Eszter, who speaks Hungarian. The page is left
/// unacknowledged for the 300 s wait, so the engine opens her call row and the test answers it.
/// </summary>
public class CallTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    const long AsOf = 100_000;

    internal static async Task<(OnCallHarness H, long PageId)> RingingAsync(string code = "NOTCH-C2", string op = "P07", bool callsConfigured = true,
        IReadOnlyDictionary<string, string>? settings = null)
    {
        var h = await OnCallHarness.CreateAsync(callsConfigured: callsConfigured, settings: settings);
        h.Mes.AsOf = AsOf;
        h.Mes.Down(code, op, since: AsOf - 37 * 60, opNameKo: "노칭");
        var pageId = await h.PageAsync(code);
        await h.AdvanceAndTickAsync(301);
        return (h, pageId);
    }

    internal static async Task<CallStarted> AnswerAsync(OnCallHarness h, long pageId)
    {
        var r = await h.Client.PostAsync($"/api/oncall/pages/{pageId}/calls", null, Ct);
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<CallStarted>(Ct))!;
    }

    internal static async Task<CallTurnResult> SayAsync(OnCallHarness h, long callId)
    {
        var r = await PostTurnAsync(h, callId);
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<CallTurnResult>(Ct))!;
    }

    static Task<HttpResponseMessage> PostTurnAsync(OnCallHarness h, long callId)
    {
        var form = new MultipartFormDataContent();
        var audio = new ByteArrayContent([0x1a, 0x45, 0xdf, 0xa3]);
        audio.Headers.ContentType = new("audio/webm");
        form.Add(audio, "audio", "turn.webm");
        return h.Client.PostAsync($"/api/oncall/calls/{callId}/turns", form, Ct);
    }

    sealed record TurnRow(int TurnNo, string Speaker, string TextOriginal, string? TextKo, string? ToolsUsed, bool GuardReplaced);

    static Task<List<TurnRow>> TurnsAsync(OnCallHarness h, long callId) => h.Rows<TurnRow>("""
        SELECT turn_no AS TurnNo, speaker AS Speaker, text_original AS TextOriginal, text_ko AS TextKo, tools_used::text AS ToolsUsed, guard_replaced AS GuardReplaced
        FROM oncall.call_turns WHERE call_id = @callId ORDER BY turn_no
        """, new { callId });

    /// <summary>Waits for the background translation to settle: until <paramref name="done"/> holds for the page detail, or 5 s.</summary>
    internal static async Task<PageDetail> DetailWhenAsync(OnCallHarness h, long pageId, Func<PageDetail, bool> done)
    {
        for (var i = 0; ; i++)
        {
            var d = await h.DetailAsync(pageId);
            if (done(d) || i == 100) return d;
            await Task.Delay(50, Ct);
        }
    }

    [Fact]
    public async Task Greeting_is_fixed_text_in_person_language()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;

        var call = await AnswerAsync(h, pageId);

        Assert.Equal("hu", call.Language);
        Assert.Equal(Phrases.Greeting("hu", "NOTCH-C2", Phrases.Breakdown("hu"), 37), call.GreetingText);
        Assert.Empty(h.Chat.Requests);
        Assert.Empty(h.Chat.TranslationRequests);
        Assert.Equal(4, await h.Scalar<short>("SELECT person_id FROM oncall.calls WHERE call_id = @id", new { id = call.CallId }));
        Assert.Equal(1L, await h.Scalar<long>("SELECT count(*) FROM oncall.calls")); // picked up the engine's row, made none

        var audio = await h.Client.GetAsync($"/api/oncall/calls/{call.CallId}/audio/0", Ct);
        Assert.Equal("audio/mpeg", audio.Content.Headers.ContentType?.MediaType);
        Assert.Equal([1, 2, 3], await audio.Content.ReadAsByteArrayAsync(Ct));

        var greeting = Assert.Single(await TurnsAsync(h, call.CallId));
        Assert.Equal(("ai", Phrases.Greeting("ko", "NOTCH-C2", Phrases.Breakdown("ko"), 37)), (greeting.Speaker, greeting.TextKo));
    }

    [Fact]
    public async Task Answering_without_a_ringing_call_is_404()
    {
        await using var h = await OnCallHarness.CreateAsync();
        h.Mes.Down("NOTCH-C2", "P07", since: AsOf - 600);
        var pageId = await h.PageAsync("NOTCH-C2"); // still notifying: the engine has not rung anyone

        var r = await h.Client.PostAsync($"/api/oncall/pages/{pageId}/calls", null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        Assert.Contains("받을 통화가 없습니다", await r.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Question_uses_tool_and_answers_from_it()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Stt.Hear("Mióta áll?");
        h.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });
        h.Chat.Answer("A NOTCH-C2 37 perce áll.");

        var reply = await SayAsync(h, call.CallId);

        Assert.Equal("A NOTCH-C2 37 perce áll.", reply.ReplyText);
        Assert.False(reply.Ended);
        Assert.Equal(["hu"], h.Stt.Languages);
        var turns = await TurnsAsync(h, call.CallId);
        Assert.Equal([(0, "ai"), (1, "person"), (2, "ai")], turns.Select(t => (t.TurnNo, t.Speaker)));
        Assert.Equal("Mióta áll?", turns[1].TextOriginal);
        Assert.False(turns[2].GuardReplaced);
        Assert.Contains("get_equipment_status", turns[2].ToolsUsed);
        Assert.Equal(2, reply.TurnNo);

        // The second request carries the tool result, with the elapsed time the guard grounds "37 perce" on.
        var toolTurn = Assert.Single(h.Chat.Requests[1].Messages, m => m.Role == "tool");
        Assert.Contains("\"elapsedSeconds\":2220", toolTurn.Result!.Json);
        Assert.Contains("NOTCH-C2", h.Chat.Requests[0].System);
        Assert.Contains("Hungarian", h.Chat.Requests[0].System);
        Assert.Equal(1, await h.Scalar<int>("SELECT turn_count FROM oncall.calls WHERE call_id = @id", new { id = call.CallId }));
    }

    [Fact]
    public async Task Invented_number_is_replaced()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Stt.Hear("Mióta áll?");
        h.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });
        h.Chat.Answer("A NOTCH-C2 99 perce áll.");

        var reply = await SayAsync(h, call.CallId);

        Assert.Equal(Phrases.NotInMes("hu"), reply.ReplyText);
        var ai = (await TurnsAsync(h, call.CallId))[^1];
        Assert.True(ai.GuardReplaced);
        Assert.Equal(Phrases.NotInMes("hu"), ai.TextOriginal);
    }

    [Fact]
    public async Task No_tool_offered_changes_factory_state()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        string[] six = ["get_equipment_status", "get_operation", "get_waiting_lots", "get_line_alerts", "get_contacts", "record_response"];

        var tools = h.Factory.Services.GetRequiredService<CallTools>().Specs.Select(t => t.Name).ToList();
        Assert.Equal(six.Order(), tools.Order());
        Assert.DoesNotContain(tools, n => new[] { "set_", "start_", "stop_", "release_", "restart_" }.Any(n.StartsWith));

        var call = await AnswerAsync(h, pageId);
        h.Stt.Hear("Szia");
        h.Chat.Answer("Rendben.");
        await SayAsync(h, call.CallId);
        Assert.Equal(six.Order(), h.Chat.Requests[0].Tools.Select(t => t.Name).Order());
    }

    [Fact]
    public async Task Empty_transcript_says_again_without_llm()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Stt.Hear("   ");

        var reply = await SayAsync(h, call.CallId);

        Assert.Equal(Phrases.SayAgain("hu"), reply.ReplyText);
        Assert.False(reply.Ended);
        Assert.Empty(h.Chat.Requests);
        var ai = (await TurnsAsync(h, call.CallId))[^1];
        Assert.Equal(Phrases.SayAgain("ko"), ai.TextKo); // a fixed phrase needs no translation
    }

    [Fact]
    public async Task Unknown_tool_or_api_down_does_not_crash()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Stt.Hear("Indítsd újra a sort!", "Mióta áll?");
        h.Chat.CallTool("reboot_line", new { });
        h.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });
        h.Chat.Answer(Phrases.NotInMes("hu"));
        h.Mes.Broken = true;

        var reply = await SayAsync(h, call.CallId);

        Assert.Contains(reply.ReplyText, new[] { Phrases.NotInMes("hu"), Phrases.LlmDown("hu") });
        Assert.Equal("{\"error\":\"unavailable\"}", Assert.Single(h.Chat.Requests[1].Messages, m => m.Role == "tool").Result!.Json);
        Assert.Equal("{\"error\":\"unavailable\"}", h.Chat.Requests[2].Messages.Last(m => m.Role == "tool").Result!.Json);

        // The call goes on once Plant.Api is back.
        h.Mes.Broken = false;
        h.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });
        h.Chat.Answer("A NOTCH-C2 37 perce áll.");
        var next = await SayAsync(h, call.CallId);
        Assert.Equal("A NOTCH-C2 37 perce áll.", next.ReplyText);
        Assert.Null(Assert.Single(await h.Rows<string?>("SELECT outcome FROM oncall.calls WHERE call_id = @id", new { id = call.CallId })));
    }

    [Fact]
    public async Task Resolved_page_ends_call()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Mes.Up("NOTCH-C2");
        await h.AdvanceAndTickAsync(5);
        h.Stt.Hear("Halló?");

        var reply = await SayAsync(h, call.CallId);

        Assert.Equal(Phrases.Resolved("hu"), reply.ReplyText);
        Assert.True(reply.Ended);
        Assert.Equal("resolved", reply.Outcome);
        Assert.Empty(h.Chat.Requests);
        Assert.Equal(HttpStatusCode.Conflict, (await PostTurnAsync(h, call.CallId)).StatusCode);
    }

    [Fact]
    public async Task Record_response_en_route_updates_page()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Stt.Hear("Megyek, 10 perc múlva ott vagyok.");
        h.Chat.CallTool("record_response", new { outcome = "en_route", eta_minutes = 10 });
        h.Chat.Answer("Rendben, 10 perc múlva várjuk.");

        var reply = await SayAsync(h, call.CallId);

        Assert.Equal("Rendben, 10 perc múlva várjuk.", reply.ReplyText);
        Assert.True(reply.Ended);
        Assert.Equal("en_route", reply.Outcome);
        var detail = await h.DetailAsync(pageId);
        Assert.Equal("en_route", detail.Page.Status);
        Assert.Equal("en_route", Assert.Single(detail.Calls).Outcome);
        Assert.Contains("\"eta_minutes\": 10", (await TurnsAsync(h, call.CallId))[^1].ToolsUsed);
    }

    [Fact]
    public async Task Max_turns_ends_with_goodbye()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);

        for (var turn = 1; turn <= 8; turn++)
        {
            h.Stt.Hear("Értem.");
            h.Chat.Answer("Rendben.");
            var reply = await SayAsync(h, call.CallId);
            if (turn < 8)
            {
                Assert.False(reply.Ended, $"turn {turn}");
                continue;
            }
            Assert.True(reply.Ended);
            Assert.Equal("Rendben. " + Phrases.Goodbye("hu"), reply.ReplyText);
            Assert.Equal("no_answer", reply.Outcome);
        }
        Assert.Equal("no_answer", await h.Scalar<string>("SELECT outcome FROM oncall.calls WHERE call_id = @id", new { id = call.CallId }));
        Assert.Equal(8, await h.Scalar<int>("SELECT turn_count FROM oncall.calls WHERE call_id = @id", new { id = call.CallId }));
    }

    [Fact]
    public async Task Call_past_the_time_limit_ends_with_goodbye()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Time.Advance(TimeSpan.FromSeconds(241)); // 240 s from the ring, without a tick
        h.Stt.Hear("Értem.");
        h.Chat.Answer("Rendben.");

        var reply = await SayAsync(h, call.CallId);

        Assert.True(reply.Ended);
        Assert.EndsWith(Phrases.Goodbye("hu"), reply.ReplyText);
    }

    [Fact]
    public async Task Llm_timeout_says_llm_down()
    {
        var (h, pageId) = await RingingAsync(settings: new Dictionary<string, string> { ["OnCall:LlmTimeoutSeconds"] = "1" });
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Stt.Hear("Mióta áll?");
        h.Chat.Hang();

        var reply = await SayAsync(h, call.CallId);

        Assert.Equal(Phrases.LlmDown("hu"), reply.ReplyText);
        Assert.True(reply.Ended);
        Assert.Equal("failed", reply.Outcome);
        Assert.Equal("failed", await h.Scalar<string>("SELECT outcome FROM oncall.calls WHERE call_id = @id", new { id = call.CallId }));
    }

    [Fact]
    public async Task Log_shows_korean_only()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Stt.Hear("Mióta áll a gép?");
        h.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });
        h.Chat.Answer("A NOTCH-C2 37 perce áll.");
        await SayAsync(h, call.CallId);

        var detail = await DetailWhenAsync(h, pageId, d => d.Calls.Single().Turns.All(t => t.TextKo is not null));

        var turns = Assert.Single(detail.Calls).Turns;
        Assert.Equal(3, turns.Count);
        Assert.All(turns, t => Assert.NotNull(t.TextKo));
        Assert.Equal("한국어 번역", turns[1].TextKo);
        Assert.Equal(["get_equipment_status NOTCH-C2"], turns[2].Tools);
        var raw = await h.Client.GetStringAsync($"/api/oncall/pages/{pageId}", Ct);
        Assert.DoesNotContain("Mióta", raw);
        Assert.DoesNotContain("A NOTCH-C2 37 perce áll", raw); // the messenger event keeps its sent text; the call log does not
        Assert.DoesNotContain(Phrases.Greeting("hu", "NOTCH-C2", Phrases.Breakdown("hu"), 37), raw);
        Assert.DoesNotContain("riginal", raw);
    }

    [Fact]
    public async Task Korean_call_copies_the_text()
    {
        var (h, pageId) = await RingingAsync(code: "COAT-A1", op: "P03"); // person 1, 김도윤, Korean
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        Assert.Equal("ko", call.Language);
        h.Stt.Hear("얼마나 멈췄어요?");
        h.Chat.CallTool("get_equipment_status", new { code = "COAT-A1" });
        h.Chat.Answer("COAT-A1은 37분째 멈춰 있습니다.");
        await SayAsync(h, call.CallId);

        var detail = await DetailWhenAsync(h, pageId, d => d.Calls.Single().Turns.All(t => t.TextKo is not null));

        Assert.Equal(["얼마나 멈췄어요?", "COAT-A1은 37분째 멈춰 있습니다."], detail.Calls.Single().Turns.Skip(1).Select(t => t.TextKo));
        Assert.Empty(h.Chat.TranslationRequests);
    }

    [Fact]
    public async Task Translation_failure_saved_null_then_retry_fills()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Chat.Translate = _ => throw new HttpRequestException("Gemini down (test)");
        h.Stt.Hear("Mióta áll a gép?");
        h.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });
        h.Chat.Answer("A NOTCH-C2 37 perce áll.");
        await SayAsync(h, call.CallId);
        for (var i = 0; i < 100 && h.Chat.TranslationRequests.Count < 2; i++) await Task.Delay(50, Ct);
        await Task.Delay(200, Ct);

        var failed = (await h.DetailAsync(pageId)).Calls.Single().Turns;
        Assert.Null(failed[1].TextKo);
        Assert.Null(failed[2].TextKo);

        h.Chat.Translate = text => "다시 번역함";
        var r = await h.Client.PostAsync($"/api/oncall/calls/{call.CallId}/turns/1/translate", null, Ct);
        r.EnsureSuccessStatusCode();
        Assert.Equal("다시 번역함", (await r.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("textKo").GetString());
        var turns = (await h.DetailAsync(pageId)).Calls.Single().Turns;
        Assert.Equal("다시 번역함", turns[1].TextKo);
        Assert.Null(turns[2].TextKo);
    }

    // Pressing 다시 번역 on a turn that already has Korean must not spend another LLM request (security review F1, 2026-11-18).
    [Fact]
    public async Task Retranslate_of_a_translated_turn_returns_the_stored_text()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Stt.Hear("Mióta áll a gép?");
        h.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });
        h.Chat.Answer("A NOTCH-C2 37 perce áll.");
        await SayAsync(h, call.CallId);
        for (var i = 0; i < 100 && (await h.DetailAsync(pageId)).Calls.Single().Turns[1].TextKo is null; i++) await Task.Delay(50, Ct);
        var before = h.Chat.TranslationRequests.Count;

        for (var i = 0; i < 3; i++)
        {
            var r = await h.Client.PostAsync($"/api/oncall/calls/{call.CallId}/turns/1/translate", null, Ct);
            r.EnsureSuccessStatusCode();
            Assert.Equal("한국어 번역", (await r.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("textKo").GetString());
        }
        Assert.Equal(before, h.Chat.TranslationRequests.Count);
    }

    [Fact]
    public async Task Missing_keys_block_calls_only()
    {
        var (h, pageId) = await RingingAsync(callsConfigured: false); // POST /pages inside succeeded
        await using var _ = h;

        var r = await h.Client.PostAsync($"/api/oncall/pages/{pageId}/calls", null, Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.Contains("통화 설정이 없습니다", await r.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task End_closes_call_as_no_answer()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);

        (await h.Client.PostAsync($"/api/oncall/calls/{call.CallId}/end", null, Ct)).EnsureSuccessStatusCode();

        var detail = await h.DetailAsync(pageId);
        Assert.Equal("no_answer", detail.Calls.Single().Outcome);
        Assert.NotNull(detail.Calls.Single().EndedWall);
        Assert.Contains(detail.Events, e => e.Kind == "call_ended" && e.Detail == "no_answer");
        Assert.Equal(HttpStatusCode.Conflict, (await PostTurnAsync(h, call.CallId)).StatusCode);
    }

    [Fact]
    public async Task Cancelled_request_after_the_tool_round_still_logs_the_exchange()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Stt.Hear("Most nem tudok menni.");
        h.Chat.CallTool("record_response", new { outcome = "declined" });
        h.Chat.Hang(); // the browser leaves (or Ops.Console gives up) while the LLM is still writing the answer
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var turn = h.Factory.Services.GetRequiredService<CallService>().TurnAsync(call.CallId, new MemoryStream([1, 2, 3]), "audio/webm", request.Token);
        for (var i = 0; i < 100 && h.Chat.Requests.Count < 2; i++) await Task.Delay(20, Ct);
        Assert.Equal(2, h.Chat.Requests.Count);
        await request.CancelAsync();
        var reply = await turn;

        Assert.True(reply.Ended);
        Assert.Equal("declined", reply.Outcome);
        var turns = await TurnsAsync(h, call.CallId);
        Assert.Equal([(0, "ai"), (1, "person"), (2, "ai")], turns.Select(t => (t.TurnNo, t.Speaker)));
        Assert.Equal("Most nem tudok menni.", turns[1].TextOriginal);
        Assert.Contains("record_response", turns[2].ToolsUsed);
        Assert.Equal(1, await h.Scalar<int>("SELECT turn_count FROM oncall.calls WHERE call_id = @id", new { id = call.CallId }));
        var detail = await h.DetailAsync(pageId);
        Assert.Equal(("notifying", 2), (detail.Page.Status, detail.Page.CurrentRank)); // the state change the exchange explains
        Assert.Equal("declined", Assert.Single(detail.Calls).Outcome);
    }

    [Fact]
    public async Task Empty_llm_reply_says_not_in_mes_without_a_guard_mark()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Stt.Hear("Mióta áll?");
        h.Chat.Answer("");

        var reply = await SayAsync(h, call.CallId);

        Assert.Equal(Phrases.NotInMes("hu"), reply.ReplyText);
        var ai = (await TurnsAsync(h, call.CallId))[^1];
        Assert.False(ai.GuardReplaced); // the guard never ran: nothing was said to check
        Assert.Contains("\"note\": \"empty_reply\"", ai.ToolsUsed);
        Assert.Empty((await h.DetailAsync(pageId)).Calls.Single().Turns[^1].Tools);
    }

    [Fact]
    public async Task Tool_round_cap_says_not_in_mes_without_a_guard_mark()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Stt.Hear("Mióta áll?");
        for (var i = 0; i < 4; i++) h.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });

        var reply = await SayAsync(h, call.CallId);

        Assert.Equal(Phrases.NotInMes("hu"), reply.ReplyText);
        var ai = (await TurnsAsync(h, call.CallId))[^1];
        Assert.False(ai.GuardReplaced);
        Assert.Contains("\"note\": \"tool_round_cap\"", ai.ToolsUsed);
        Assert.Equal(Enumerable.Repeat("get_equipment_status NOTCH-C2", 3), (await h.DetailAsync(pageId)).Calls.Single().Turns[^1].Tools);
    }

    [Fact]
    public async Task Translation_with_a_number_the_ai_did_not_say_is_not_kept()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Chat.Translate = text => text.StartsWith("A NOTCH-C2", StringComparison.Ordinal) ? "NOTCH-C2는 99분째 멈춰 있습니다." : "얼마나 멈췄나요?";
        h.Stt.Hear("Mióta áll a gép?");
        h.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });
        h.Chat.Answer("A NOTCH-C2 37 perce áll.");
        await SayAsync(h, call.CallId);
        for (var i = 0; i < 100 && h.Chat.TranslationRequests.Count < 2; i++) await Task.Delay(50, Ct);
        await Task.Delay(200, Ct);

        var turns = (await h.DetailAsync(pageId)).Calls.Single().Turns;
        Assert.Equal("얼마나 멈췄나요?", turns[1].TextKo);
        Assert.Null(turns[2].TextKo); // shown as 번역 실패 with the retry button

        h.Chat.Translate = _ => "NOTCH-C2는 37분째 멈춰 있습니다.";
        var r = await h.Client.PostAsync($"/api/oncall/calls/{call.CallId}/turns/2/translate", null, Ct);
        r.EnsureSuccessStatusCode();
        Assert.Equal("NOTCH-C2는 37분째 멈춰 있습니다.", (await h.DetailAsync(pageId)).Calls.Single().Turns[2].TextKo);
    }

    // The hold line ("one moment") is said in the voice the AI speaks this call with, not a stock voice per language (demo 2026-11-18: a woman's
    // voice cut into a man's call).
    [Fact]
    public async Task Hold_line_is_spoken_in_the_calls_own_voice()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        string greetingVoice;
        lock (h.Tts.Spoken) greetingVoice = h.Tts.Voices[h.Tts.Spoken.FindIndex(s => s.Text == call.GreetingText)];

        var r = await h.Client.GetAsync($"/api/oncall/calls/{call.CallId}/filler/2", Ct);
        r.EnsureSuccessStatusCode();
        Assert.Equal("audio/mpeg", r.Content.Headers.ContentType?.MediaType);
        Assert.NotEmpty(await r.Content.ReadAsByteArrayAsync(Ct));
        lock (h.Tts.Spoken)
        {
            var k = h.Tts.Spoken.FindIndex(s => s.Text == Phrases.Filler(call.Language, 2));
            Assert.True(k >= 0);
            Assert.Equal(greetingVoice, h.Tts.Voices[k]);
        }

        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await h.Client.GetAsync($"/api/oncall/calls/{call.CallId}/filler/4", Ct)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await h.Client.GetAsync("/api/oncall/calls/999999/filler/1", Ct)).StatusCode);
    }

    // A translation still running is not a failed one: the log says 번역 중 until it lands (demo recording 2026-11-18 showed 번역 실패 right after the call).
    [Fact]
    public async Task A_translation_in_progress_is_marked_translating_not_failed()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        using var release = new ManualResetEventSlim(false);
        h.Chat.Translate = _ => { release.Wait(TimeSpan.FromSeconds(10)); return "번역됨"; };
        h.Stt.Hear("Mióta áll a gép?");
        h.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });
        h.Chat.Answer("A NOTCH-C2 37 perce áll.");
        await SayAsync(h, call.CallId);

        var during = (await h.DetailAsync(pageId)).Calls.Single().Turns;
        Assert.Null(during[1].TextKo);
        Assert.True(during[1].Translating);
        Assert.True(during[2].Translating);
        Assert.False(during[0].Translating); // the greeting has its Korean already

        // Pressing 다시 번역 meanwhile does not start a second translation.
        var retry = await h.Client.PostAsync($"/api/oncall/calls/{call.CallId}/turns/2/translate", null, Ct);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, retry.StatusCode);

        release.Set();
        var after = (await DetailWhenAsync(h, pageId, d => d.Calls.Single().Turns.All(t => t.TextKo is not null))).Calls.Single().Turns;
        Assert.All(after, t => Assert.False(t.Translating));
    }

    [Fact]
    public async Task A_failed_translation_is_not_marked_translating()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Chat.Translate = _ => throw new HttpRequestException("Gemini down (test)");
        h.Stt.Hear("Mióta áll a gép?");
        h.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });
        h.Chat.Answer("A NOTCH-C2 37 perce áll.");
        await SayAsync(h, call.CallId);
        for (var i = 0; i < 100 && h.Chat.TranslationRequests.Count < 2; i++) await Task.Delay(50, Ct);

        var turns = (await DetailWhenAsync(h, pageId, d => !d.Calls.Single().Turns.Any(t => t.Translating))).Calls.Single().Turns;
        Assert.Null(turns[2].TextKo); // 번역 실패 with the retry button
    }

    // The translation may only carry numbers the AI said; a true MES value from the turn's results that the AI did not say is not added.
    [Fact]
    public async Task Translation_adding_a_number_the_ai_did_not_say_is_not_kept_even_when_the_results_hold_it()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Chat.Translate = text => text.StartsWith("A NOTCH-C2", StringComparison.Ordinal) ? "NOTCH-C2는 37분째 멈춰 있습니다." : "얼마나 멈췄나요?";
        h.Stt.Hear("Mióta áll a gép?");
        h.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });
        h.Chat.Answer("A NOTCH-C2 régóta áll.");
        await SayAsync(h, call.CallId);

        var turns = (await DetailWhenAsync(h, pageId, d => !d.Calls.Single().Turns.Any(t => t.Translating))).Calls.Single().Turns;
        Assert.Equal("얼마나 멈췄나요?", turns[1].TextKo);
        Assert.Null(turns[2].TextKo);
    }

    // The AI may say a number as a word ("harminchét" = 37, "tíz" = 10); its Korean writes the digits, grounded by the number word itself
    // (demo recording 2026-11-18: "tíz perc" → "10분" was thrown away).
    [Fact]
    public async Task Translation_writing_a_spoken_number_word_as_digits_is_kept()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Chat.Translate = text => text.StartsWith("A NOTCH-C2", StringComparison.Ordinal) ? "NOTCH-C2는 37분째 멈춰 있습니다." : "얼마나 멈췄나요?";
        h.Stt.Hear("Mióta áll a gép?");
        h.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });
        h.Chat.Answer("A NOTCH-C2 harminchét perce áll.");
        await SayAsync(h, call.CallId);

        var detail = await DetailWhenAsync(h, pageId, d => d.Calls.Single().Turns.All(t => t.TextKo is not null));
        Assert.Equal("NOTCH-C2는 37분째 멈춰 있습니다.", detail.Calls.Single().Turns[2].TextKo);
    }

    [Fact]
    public async Task Answered_call_gets_the_full_call_time()
    {
        var (h, pageId) = await RingingAsync();
        await using var _ = h;
        await AnswerAsync(h, pageId);

        await h.AdvanceAndTickAsync(240 + 120 - 1); // well past the 60 s ring
        Assert.Equal(("calling", 1), Short(await h.DetailAsync(pageId)));
        await h.AdvanceAndTickAsync(2);
        Assert.Equal(("notifying", 2), Short(await h.DetailAsync(pageId)));
    }

    [Fact]
    public async Task Failed_call_messages_the_same_person()
    {
        var (h, pageId) = await RingingAsync(settings: new Dictionary<string, string> { ["OnCall:LlmTimeoutSeconds"] = "1" });
        await using var _ = h;
        var call = await AnswerAsync(h, pageId);
        h.Stt.Hear("Mióta áll?");
        h.Chat.Hang();

        var reply = await SayAsync(h, call.CallId);

        Assert.Equal("failed", reply.Outcome);
        var inbox = await h.InboxAsync(4); // LlmDown promised the details by messenger
        Assert.Equal(2, inbox.Count);
        Assert.All(inbox, m => Assert.Contains("NOTCH-C2", m.Text));
        Assert.Equal(inbox[1].Text, inbox[0].Text);
        await h.AdvanceAndTickAsync(1); // and the page still moves on to the next rank
        Assert.Equal("notifying", (await h.DetailAsync(pageId)).Page.Status);
        Assert.Equal(2, (await h.DetailAsync(pageId)).Page.CurrentRank);
    }

    static (string, int) Short(PageDetail d) => (d.Page.Status, d.Page.CurrentRank);

    // ---- the tools on their own -------------------------------------------------------------------------------------------------

    static CallContext Context(string code = "NOTCH-C2", string op = "P07") => new(1, 1, 4, "hu", code, op, AsOf - 37 * 60);

    static async Task<JsonElement> RunToolAsync(OnCallHarness h, string name, object args, CallContext? ctx = null)
    {
        var result = await h.Factory.Services.GetRequiredService<CallTools>()
            .ExecuteAsync(new ToolCall(name, JsonSerializer.SerializeToElement(args)), ctx ?? Context(), Ct);
        Assert.Equal(name, result.Name);
        return JsonDocument.Parse(result.Json).RootElement.Clone();
    }

    [Fact]
    public async Task Garbled_code_falls_back_to_the_page_machine()
    {
        await using var h = await OnCallHarness.CreateAsync();
        h.Mes.Down("NOTCH-C2", "P07", since: AsOf - 37 * 60);

        var json = await RunToolAsync(h, "get_equipment_status", new { code = "NOTCHA ce kettő" });
        Assert.Equal("NOTCH-C2", json.GetProperty("code").GetString());
        Assert.Equal(2220, json.GetProperty("elapsedSeconds").GetInt64());
        Assert.Equal("NOTCH-C2", (await RunToolAsync(h, "get_equipment_status", new { })).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Every_since_gets_a_seconds_field()
    {
        await using var h = await OnCallHarness.CreateAsync();
        var op = new FloorOp(7, "P07", "노칭", "assembly", 5, 50, 1, 3, 1, 2, 1, 1, AsOf - 3_600);
        h.Mes.Op(new FloorOpDetail(AsOf, op,
            [new FloorEquipment("NOTCH-C2", "machine", null, "down", "online", AsOf - 2_220, "LOT-0001", AsOf - 4_000)],
            [
                new FloorLot("LOT-0002", "waiting", 10, null, "STK-3", "stocker", null, AsOf - 600, null, null),
                new FloorLot("LOT-0003", "waiting", 10, null, "STK-3", "stocker", null, AsOf - 1_800, null, null),
                new FloorLot("LOT-0001", "running", 10, null, null, null, "NOTCH-C2", AsOf - 4_000, null, null),
            ], false));

        var operation = await RunToolAsync(h, "get_operation", new { op_code = "P7" });
        Assert.Equal(3_600, operation.GetProperty("oldestWaitSeconds").GetInt64());
        var machine = operation.GetProperty("equipment")[0];
        Assert.Equal(2_220, machine.GetProperty("elapsedSeconds").GetInt64());
        Assert.Equal(4_000, machine.GetProperty("currentRunSeconds").GetInt64());

        var waiting = await RunToolAsync(h, "get_waiting_lots", new { op_code = "P99" }); // unknown op: the page's
        Assert.Equal(["LOT-0003", "LOT-0002"], waiting.GetProperty("lots").EnumerateArray().Select(l => l.GetProperty("lotCode").GetString()));
        Assert.Equal(1_800, waiting.GetProperty("lots")[0].GetProperty("elapsedSeconds").GetInt64());
    }

    [Fact]
    public async Task Long_result_drops_items_and_stays_json()
    {
        await using var h = await OnCallHarness.CreateAsync();
        for (var i = 0; i < 60; i++) h.Mes.Alert(new FloorAlert("queue", "warning", 7, "P07", $"P07-Q{i:00}", "대기 lot이 많습니다", AsOf - i * 60));

        var result = await h.Factory.Services.GetRequiredService<CallTools>()
            .ExecuteAsync(new ToolCall("get_line_alerts", JsonSerializer.SerializeToElement(new { })), Context(), Ct);

        Assert.True(System.Text.Encoding.UTF8.GetByteCount(result.Json) <= 2048);
        var json = JsonDocument.Parse(result.Json).RootElement;
        var kept = json.GetProperty("alerts").GetArrayLength();
        Assert.InRange(kept, 1, 59);
        Assert.Equal(60 - kept, json.GetProperty("alertsDropped").GetInt32());
    }

    [Fact]
    public async Task Contacts_come_from_the_roster_without_phones()
    {
        await using var h = await OnCallHarness.CreateAsync();

        var json = await RunToolAsync(h, "get_contacts", new { op_code = "P07" });

        var contacts = json.GetProperty("contacts").EnumerateArray().ToList();
        Assert.Equal(["Nagy Eszter", "김도윤", "박지현"], contacts.Select(c => c.GetProperty("name").GetString()));
        Assert.Equal([1, 2, 3], contacts.Select(c => c.GetProperty("rank").GetInt32()));
        Assert.Equal("hu", contacts[0].GetProperty("language").GetString());
        Assert.False(contacts[0].GetProperty("substitute").GetBoolean());
        Assert.DoesNotContain("+00", json.GetRawText());
    }

    [Fact]
    public async Task Bad_arguments_are_unavailable()
    {
        await using var h = await OnCallHarness.CreateAsync();
        var json = await RunToolAsync(h, "record_response", new { outcome = "reboot" });
        Assert.Equal("unavailable", json.GetProperty("error").GetString());
    }
}
