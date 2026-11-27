using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace Eap.Gateway;

/// <summary>Values from recovery-matrix section 5: T_API_RETRY starts at 0.2 s, doubles, stops at 2 s, and keeps going.</summary>
public sealed record ForwarderOptions(TimeSpan RetryStart, TimeSpan RetryMax)
{
    /// <summary>T_API_CALL, one call to the API.</summary>
    public static readonly TimeSpan ApiCallTimeout = TimeSpan.FromSeconds(2);
    public static ForwarderOptions Default { get; } = new(TimeSpan.FromSeconds(0.2), TimeSpan.FromSeconds(2));
    public TimeSpan Next(TimeSpan current) => current * 2 < RetryMax ? current * 2 : RetryMax;
}

/// <summary>
/// Sends spooled rows to Plant.Api. One lane per equipment, in arrival order, so one equipment waiting on retries or holding poison never stops another.
/// The body sent is the stored bytes: nothing is rebuilt or re-stamped, because factoryTs is part of request_hash.
///
/// A response counts only if it carries the Plant.Api stamp: a process that died can leave another service answering on the port (recovery-matrix section 5),
/// and its 400 is not a verdict on our request. Anything unstamped is retried, like a network failure.
/// Stamped: 200 with an answer to this request is final, REJECT included. 400, 500 and a 200 that answers nothing are poison: dead-lettered at once, never re-sent,
/// the lane moves on. Every other status is retried.
/// </summary>
public sealed partial class Forwarder(HttpClient http, Spool spool, ForwarderOptions options, ILogger<Forwarder> log, Action<string> onResolved, Func<string, PlcMapKind>? kindOf = null)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Channel<bool>> _kicks = new();

    /// <summary>New work for this equipment. Coalesces: many kicks while a lane is busy are one wake-up.</summary>
    public void Kick(string equipment) => Signal(equipment).Writer.TryWrite(true);

    [LoggerMessage(EventId = 3001, Level = LogLevel.Warning, Message = "{Equipment} seq {Seq}: 전달 실패({Why}). {Wait}ms 뒤 같은 내용으로 다시 보냅니다")]
    static partial void LogRetry(ILogger log, string equipment, long seq, string why, double wait);

    [LoggerMessage(EventId = 3002, Level = LogLevel.Error, Message = "{Equipment} seq {Seq}: 고칠 수 없는 요청으로 보류합니다(HTTP {Http}): {Why}")]
    static partial void LogPoison(ILogger log, string equipment, long seq, int http, string why);

    Channel<bool> Signal(string equipment) => _kicks.GetOrAdd(equipment, _ =>
        Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite }));

    public async Task RunLaneAsync(string equipment, CancellationToken ct)
    {
        var wait = options.RetryStart;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var row = await spool.NextPendingAsync(equipment, ct);
                if (row is null)
                {
                    await Signal(equipment).Reader.ReadAsync(ct); // rows left from before a restart were seen above, without a kick
                    continue;
                }
                var outcome = await SendAsync(row, ct);
                if (outcome is Outcome.Retry retry)
                {
                    await spool.NoteRetryAsync(row.Id, retry.Why);
                    LogRetry(log, equipment, row.Seq, retry.Why, wait.TotalMilliseconds);
                    await Task.Delay(wait, ct);
                    wait = options.Next(wait);
                    continue;
                }
                wait = options.RetryStart;
                if (outcome is Outcome.Final f) await spool.ResolveAsync(row.Id, f.Status, 200, f.Json);
                else if (outcome is Outcome.Poison p)
                {
                    await spool.ResolveAsync(row.Id, SpoolStatus.Dead, p.Http, null, p.Why);
                    LogPoison(log, equipment, row.Seq, p.Http, p.Why);
                }
                onResolved(equipment);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    abstract record Outcome
    {
        public sealed record Final(string Status, string Json) : Outcome;
        public sealed record Retry(string Why) : Outcome;
        public sealed record Poison(int Http, string Why) : Outcome;
    }

    async Task<Outcome> SendAsync(SpoolRow row, CancellationToken ct)
    {
        using var content = new ByteArrayContent(row.RequestBody);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var path = PathOf(row);
        try
        {
            using var response = await http.PostAsync(path, content, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            var code = (int)response.StatusCode;
            if (!FromPlantApi(response)) return new Outcome.Retry($"HTTP {code}, Plant.Api 도장 없음");
            return code switch
            {
                200 => Read(row, IsCrane(row), text),
                400 or 500 => new Outcome.Poison(code, text),
                _ => new Outcome.Retry($"HTTP {code}"),
            };
        }
        catch (Exception e) when ((e is HttpRequestException or IOException or TaskCanceledException) && !ct.IsCancellationRequested)
        {
            return new Outcome.Retry(e.GetType().Name);
        }
    }

    /// <summary>
    /// The route follows the machine's map and, on the Track-out bit, the record: a crane's three steps are move-request, move-start and move-done (J20), and an alarm,
    /// PM or die change (ResultCode 4~8) is an equipment report on any map. The stored body says which: only a report carries a kind of ReportKinds.
    /// </summary>
    string PathOf(SpoolRow row)
    {
        var crane = IsCrane(row);
        return row.Kind switch
        {
            SpoolKind.TrackIn => crane ? "/api/v1/move-request" : "/api/v1/track-in",
            SpoolKind.Start => crane ? "/api/v1/move-start" : "/api/v1/start",
            _ when IsReport(row.RequestBody) => "/api/v1/equipment-report",
            _ => crane ? "/api/v1/move-done" : "/api/v1/track-out",
        };
    }

    bool IsCrane(SpoolRow row) => (kindOf?.Invoke(row.Equipment) ?? PlcMapKind.StackerV1) == PlcMapKind.Crane;

    static bool IsReport(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String && ReportKinds.All.Contains(k.GetString()!);
        }
        catch (JsonException) { return false; }
    }

    static bool FromPlantApi(HttpResponseMessage response) =>
        response.Headers.TryGetValues(ServiceStamp.Header, out var values) && values.Contains(ServiceStamp.PlantApi);

    /// <summary>
    /// A 200 counts only if it answers this request and the worker can act on it. Checked here, so a malformed answer ends as a dead letter
    /// instead of reaching the worker and stopping the Gateway. Anything else is not a decision we may act on, and retrying would not change it.
    /// A handshake row (spool kind TrackIn) is answered with a TrackInResponse, or a MoveResponse for a crane; both are read through IHandshakeAnswer.
    /// </summary>
    static Outcome Read(SpoolRow row, bool crane, string text)
    {
        var expected = $"{row.Equipment}:{row.Seq:D6}";
        try
        {
            if (row.Kind == SpoolKind.TrackIn)
            {
                IHandshakeAnswer? a = crane ? JsonSerializer.Deserialize<MoveResponse>(text, Json) : JsonSerializer.Deserialize<TrackInResponse>(text, Json);
                if (a?.TxnId == expected && Usable(a)) return new Outcome.Final(SpoolStatus.Answered, text);
            }
            else
            {
                var a = JsonSerializer.Deserialize<TxnResponse>(text, Json);
                if (a?.TxnId == expected && a.Decision == TxnDecision.Accept) return new Outcome.Final(SpoolStatus.Done, text);
                if (a?.TxnId == expected && a.Decision == TxnDecision.Reject && HasReasonCodes(a.Reasons)) return new Outcome.Final(SpoolStatus.Quarantine, text);
            }
        }
        catch (JsonException) { }
        return new Outcome.Poison(200, $"이 요청에 대한 응답으로 읽을 수 없습니다: {text[..Math.Min(text.Length, 200)]}");
    }

    /// <summary>A refusal has a reason to put in the reject word; a Track-in's recipe number fits its word.</summary>
    static bool Usable(IHandshakeAnswer a) => a.Decision switch
    {
        HandshakeDecision.Allow => a is not TrackInResponse t || t.RecipeNo is null or (>= 0 and <= ushort.MaxValue),
        HandshakeDecision.Reject => HasReasonCodes(a.Reasons),
        _ => false,
    };

    static bool HasReasonCodes(IReadOnlyList<Reason>? reasons) =>
        reasons is { Count: > 0 } && reasons.All(reason => !string.IsNullOrWhiteSpace(reason?.Code));
}
