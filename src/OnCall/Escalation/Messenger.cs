using System.Net.Http.Json;
using Microsoft.Extensions.Options;

namespace OnCall.Escalation;

/// <summary>Sends a page's message to one person. v1 delivers to the inbox in ops-web; Slack is an optional one-way copy (spec 5).</summary>
public interface IMessenger
{
    /// <param name="pageId">The page the message belongs to; the inbox shows its status next to the text.</param>
    Task SendAsync(long pageId, short personId, string text, CancellationToken ct);
}

/// <summary>
/// Records every message as a messenger_sent event (the inbox reads those). When OnCall:SlackWebhookUrl is set the same text is also posted there;
/// a Slack failure is logged and otherwise ignored, so paging never waits on Slack.
/// </summary>
public sealed class Messenger(PageStore store, TimeProvider time, IHttpClientFactory clients, IOptions<OnCallOptions> options, ILogger<Messenger> log) : IMessenger
{
    public const string SlackClient = "slack";

    public async Task SendAsync(long pageId, short personId, string text, CancellationToken ct)
    {
        await store.AddEventAsync(pageId, time.GetUtcNow(), "messenger_sent", personId, text, ct);
        if (options.Value.SlackWebhookUrl is not { Length: > 0 } webhook) return;
        try
        {
            using var r = await clients.CreateClient(SlackClient).PostAsJsonAsync(webhook, new { text }, ct);
            if (!r.IsSuccessStatusCode) log.LogWarning("슬랙 전송 실패: 호출 {PageId}, 사람 {PersonId}, HTTP {Status}. 알림함에는 들어갔습니다.", pageId, personId, (int)r.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning("슬랙 전송 실패: 호출 {PageId}, 사람 {PersonId}, {Error}. 알림함에는 들어갔습니다.", pageId, personId, e.GetType().Name);
        }
    }
}
