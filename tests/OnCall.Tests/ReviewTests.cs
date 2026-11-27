using System.Net;
using System.Net.Http.Json;
using ProvingLine.Contracts;
using Xunit;

namespace OnCall.Tests;

/// <summary>
/// The call summary a person sees on opening the screens (0009, GET /api/oncall/reviews): every ended call nobody has marked read, built from
/// the log only (no LLM), until someone presses 확인 (POST /api/oncall/calls/{id}/review).
/// </summary>
public sealed class ReviewTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<IReadOnlyList<CallReview>> ReviewsAsync(OnCallHarness h, bool all = false) =>
        (await h.Client.GetFromJsonAsync<List<CallReview>>(all ? "/api/oncall/reviews?all=true" : "/api/oncall/reviews", Ct))!;

    [Fact]
    public async Task Ended_call_is_summarised_from_the_log_until_someone_marks_it_read()
    {
        var (h, pageId) = await CallTests.RingingAsync();
        await using var _ = h;
        var call = await CallTests.AnswerAsync(h, pageId);
        h.Chat.Translate = text => text.StartsWith("A NOTCH-C2", StringComparison.Ordinal) ? "NOTCH-C2는 37분째 멈춰 있습니다." : "알겠습니다.";
        h.Stt.Hear("Mióta áll a gép?");
        h.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });
        h.Chat.Answer("A NOTCH-C2 37 perce áll.");
        await CallTests.SayAsync(h, call.CallId);
        Assert.Empty(await ReviewsAsync(h)); // still talking: nothing to review yet

        h.Stt.Hear("Megyek, 10 perc múlva ott vagyok.");
        h.Chat.CallTool("record_response", new { outcome = "en_route", eta_minutes = 10 });
        h.Chat.Answer("Rendben, 10 perc múlva várjuk.");
        await CallTests.SayAsync(h, call.CallId);
        await CallTests.DetailWhenAsync(h, pageId, d => d.Calls.Single().Turns.All(t => t.TextKo is not null));

        var r = Assert.Single(await ReviewsAsync(h));
        Assert.Equal(call.CallId, r.CallId);
        Assert.Equal(pageId, r.PageId);
        Assert.Equal("NOTCH-C2", r.EquipmentCode);
        Assert.Equal("en_route", r.Outcome);
        Assert.Equal(10, r.EtaMinutes);
        Assert.Equal(["get_equipment_status NOTCH-C2"], r.Tools); // what the AI read; the record_response write is the outcome, not a lookup
        Assert.Equal(["NOTCH-C2는 37분째 멈춰 있습니다.", "알겠습니다."], r.AiSaidKo); // the greeting left out
        Assert.Equal(0, r.GuardReplaced);
        Assert.Null(r.ReviewedWall);

        (await h.Client.PostAsync($"/api/oncall/calls/{call.CallId}/review", null, Ct)).EnsureSuccessStatusCode();
        Assert.Empty(await ReviewsAsync(h));
        var read = Assert.Single(await ReviewsAsync(h, all: true));
        Assert.NotNull(read.ReviewedWall);
        Assert.Equal(read.ReviewedWall, (await h.DetailAsync(pageId)).Calls.Single().ReviewedWall);

        (await h.Client.PostAsync($"/api/oncall/calls/{call.CallId}/review", null, Ct)).EnsureSuccessStatusCode(); // again: still fine, first time kept
        Assert.Equal(read.ReviewedWall, Assert.Single(await ReviewsAsync(h, all: true)).ReviewedWall);
    }

    [Fact]
    public async Task A_call_still_going_cannot_be_marked_read_and_an_unknown_one_is_not_found()
    {
        var (h, pageId) = await CallTests.RingingAsync();
        await using var _ = h;
        var call = await CallTests.AnswerAsync(h, pageId);

        Assert.Equal(HttpStatusCode.Conflict, (await h.Client.PostAsync($"/api/oncall/calls/{call.CallId}/review", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Client.PostAsync("/api/oncall/calls/999999/review", null, Ct)).StatusCode);
    }
}
