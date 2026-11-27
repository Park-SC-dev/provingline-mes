using System.Net.Http.Json;
using ProvingLine.Contracts;
using Xunit;

namespace OnCall.Tests;

/// <summary>Every Gemini request OnCall sends is counted by purpose (0010, GET /api/oncall/llm-usage): call answers per tool round, and translations.</summary>
public sealed class LlmUsageTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<LlmUsage> UsageAsync(OnCallHarness h) => (await h.Client.GetFromJsonAsync<LlmUsage>("/api/oncall/llm-usage", Ct))!;

    [Fact]
    public async Task An_answer_with_one_lookup_is_two_requests_and_each_translated_line_one()
    {
        var (h, pageId) = await CallTests.RingingAsync();
        await using var _ = h;
        var before = await UsageAsync(h);
        Assert.Equal(0, before.AnswerRequests + before.TranslationRequests);

        var call = await CallTests.AnswerAsync(h, pageId); // the greeting is a fixed sentence: no request
        h.Stt.Hear("Mióta áll a gép?");
        h.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });
        h.Chat.Answer("A NOTCH-C2 37 perce áll.");
        await CallTests.SayAsync(h, call.CallId);
        await CallTests.DetailWhenAsync(h, pageId, d => d.Calls.Single().Turns.All(t => t.TextKo is not null));

        var u = await UsageAsync(h);
        Assert.Equal(2, u.AnswerRequests);       // the lookup round, then the answer
        Assert.Equal(2, u.TranslationRequests);  // the person's line and the AI's line
        Assert.Equal(0, u.Failures);
        Assert.Equal(4, u.AllDaysRequests);
        Assert.NotNull(u.LastWall);
        Assert.False(string.IsNullOrEmpty(u.Model));
    }

    [Fact]
    public async Task A_failed_request_is_counted_as_a_request_and_a_failure()
    {
        var (h, pageId) = await CallTests.RingingAsync();
        await using var _ = h;
        var call = await CallTests.AnswerAsync(h, pageId);
        h.Chat.Translate = _ => throw new HttpRequestException("Gemini down (test)");
        h.Stt.Hear("Mióta áll a gép?");
        h.Chat.Answer("Rendben.");
        await CallTests.SayAsync(h, call.CallId);
        for (var i = 0; i < 100 && h.Chat.TranslationRequests.Count < 2; i++) await Task.Delay(50, Ct);
        await Task.Delay(300, Ct);

        var u = await UsageAsync(h);
        Assert.Equal(1, u.AnswerRequests);
        Assert.Equal(2, u.TranslationRequests);
        Assert.Equal(2, u.Failures);
    }
}
