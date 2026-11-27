using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using OnCall.Providers;
using ProvingLine.Contracts;

namespace OnCall.Tests;

public class RecordedCallTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Gemini_receives_the_original_clip_and_operation_queue(int turn)
    {
        var reader = new FakeMesReader();
        reader.Down("COAT-A1", "P03", 42);
        reader.Op(new FloorOpDetail(100, new FloorOp(3, "P03", "코팅", "", 8, 0, 0, 8, 0, 1, 0, 1, 42), [], [], false));
        var chat = new FakeChat();
        var result = await RecordedCall.ReplyAsync(turn, new ProviderKeys(null, "test"), reader, chat,
            Options.Create(new OnCallOptions { GeminiModel = "test" }), TestContext.Current.CancellationToken);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        var request = Assert.Single(chat.TranslationRequests);
        Assert.Contains("\"공정 전체 대기 lot 수\":8", Assert.Single(request.Messages).Text);
        var parts = GeminiChat.BuildBody(request)["contents"]![0]!["parts"]!;
        Assert.Equal("audio/mpeg", parts[1]!["inlineData"]!["mimeType"]!.GetValue<string>());
        using var asset = typeof(RecordedCall).Assembly.GetManifestResourceStream($"replay.{turn}.mp3")!;
        using var original = new MemoryStream();
        await asset.CopyToAsync(original, TestContext.Current.CancellationToken);
        Assert.Equal(original.ToArray(), Convert.FromBase64String(parts[1]!["inlineData"]!["data"]!.GetValue<string>()));
    }

    static async Task<IResult> Summary(RecordedCall.SummaryBody? body, FakeChat chat, string? key = "test")
    {
        var reader = new FakeMesReader();
        reader.Down("COAT-A1", "P03", 42);
        reader.Op(new FloorOpDetail(100, new FloorOp(3, "P03", "코팅", "", 8, 0, 0, 8, 0, 1, 0, 1, 42), [], [], false));
        return await RecordedCall.SummaryAsync(body, new ProviderKeys(null, key), reader, chat, Options.Create(new OnCallOptions { GeminiModel = "test" }), TestContext.Current.CancellationToken);
    }

    /// <summary>Item 6: both person clips, both AI replies of this call and the MES records go in one request; the answer is labelled a draft and nothing is stored.</summary>
    [Fact]
    public async Task Log_draft_sends_both_clips_and_both_replies()
    {
        var chat = new FakeChat();
        var result = await Summary(new(["대기 lot은 8개입니다.", "10분 뒤 도착 예정으로 이해했습니다."]), chat);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        var request = Assert.Single(chat.TranslationRequests);
        var evidence = Assert.Single(request.Messages).Text!;
        foreach (var expected in new[] { "대기 lot은 8개입니다.", "10분 뒤 도착 예정으로 이해했습니다.", "\"공정 전체 대기 lot 수\":8", "코바치 벤체", "공장 1일차 00:00", "P03 코팅·건조" })
            Assert.Contains(expected, evidence);
        Assert.Contains("'다음 단계:'", request.System);
        Assert.Contains("도착이나 조치가 끝났다고 쓰지 마세요", request.System);
        var parts = GeminiChat.BuildBody(request)["contents"]![0]!["parts"]!.AsArray();
        Assert.Equal(3, parts.Count); // the evidence text, clip 1, clip 2
        foreach (var (turn, index) in new[] { (1, 1), (2, 2) })
        {
            using var asset = typeof(RecordedCall).Assembly.GetManifestResourceStream($"replay.{turn}.mp3")!;
            using var original = new MemoryStream();
            await asset.CopyToAsync(original, TestContext.Current.CancellationToken);
            Assert.Equal(original.ToArray(), Convert.FromBase64String(parts[index]!["inlineData"]!["data"]!.GetValue<string>()));
        }
        var value = Assert.IsAssignableFrom<IValueHttpResult>(result).Value!;
        Assert.Equal(RecordedCall.DraftLabel, value.GetType().GetProperty("label")!.GetValue(value));
        Assert.Equal("초안 · 저장은 담당자가", RecordedCall.DraftLabel);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Log_draft_needs_exactly_the_two_replies(int count)
    {
        var chat = new FakeChat();
        var result = await Summary(new([.. Enumerable.Repeat("답", count)]), chat);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Empty(chat.TranslationRequests);
    }

    [Fact]
    public async Task Log_draft_refuses_empty_or_overlong_replies_and_needs_a_key()
    {
        var chat = new FakeChat();
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await Summary(new(["답", "  "]), chat)).StatusCode);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await Summary(new(["답", new string('가', RecordedCall.MaxReplyChars + 1)]), chat)).StatusCode);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await Summary(null, chat)).StatusCode);
        Assert.Equal(503, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await Summary(new(["답", "답"]), chat, key: null)).StatusCode);
        Assert.Empty(chat.TranslationRequests);
    }
}
