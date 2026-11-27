using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using ProvingLine.Contracts;

namespace E2E.Tests;

public enum Link { Connecting, Live, Down }

/// <summary>Where to listen. The Gateway is read directly, so the spool depth stays visible while the API is down.</summary>
public sealed record LiveOptions(string ApiUrl, string GatewayUrl)
{
    public TimeSpan Retry { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan GatewayPoll { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>How long the hub may stay silent before the link counts as dead. The server pings every 2 seconds.</summary>
    public TimeSpan ServerTimeout { get; init; } = TimeSpan.FromSeconds(8);
}

/// <summary>What the Gateway's /status says. Keeps the last answer when the Gateway stops answering.</summary>
public sealed record GatewayView(
    bool Connected, long SpoolDepth, long Gaps, long Dropped, long DeadLetters, long Quarantined, long HeldRequests, long TornReads, long SeqResets,
    IReadOnlyDictionary<string, long> LastSeqByEquipment);

/// <summary>An immutable picture of everything the page shows. A new one replaces the old one on every change, so a render never sees half an update.</summary>
public sealed record LiveState(
    Link Link, DateTimeOffset? DisconnectedAt, int Attempts, DateTimeOffset? LastReceivedAt,
    IReadOnlyList<TxnEvent> Recent, IReadOnlyList<EquipmentLive> Equipment,
    GatewayView? Gateway, DateTimeOffset? GatewayDownAt, DateTimeOffset? GatewayReceivedAt,
    string? RecoveryNote, DateTimeOffset? RecoveredAt)
{
    public static LiveState Empty { get; } = new(Link.Connecting, null, 0, null, [], [], null, null, null, null, null);
}

/// <summary>
/// Keeps the screen's numbers: listens on Plant.Api's /live hub, catches up from the snapshot after every (re)connect, and polls the Gateway.
/// When the API dies nothing is cleared. The last values stay, with the time they went quiet.
/// </summary>
public sealed class LiveFeedClient(LiveOptions options, HttpClient? http = null, TimeProvider? clock = null) : IAsyncDisposable
{
    public const int RecentCount = 20;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    readonly HttpClient _http = http ?? new HttpClient();
    readonly object _gate = new();
    readonly CancellationTokenSource _stop = new();
    HubConnection? _hub;
    Task? _connectLoop, _gatewayLoop;
    LiveState _state = LiveState.Empty;

    public LiveState State { get { lock (_gate) return _state; } }
    public event Action? Changed;

    public void Start()
    {
        if (_connectLoop is not null) return;
        _hub = new HubConnectionBuilder().WithUrl(options.ApiUrl.TrimEnd('/') + LiveHubNames.Path).Build();
        _hub.ServerTimeout = options.ServerTimeout;
        _hub.KeepAliveInterval = TimeSpan.FromSeconds(2);
        _hub.On<TxnEvent>(LiveHubNames.Txn, e => Apply(s => s with { LastReceivedAt = _clock.GetUtcNow(), Recent = Merge(s.Recent, [e]) }));
        _connectLoop = Task.Run(() => ConnectLoopAsync(_stop.Token));
        _gatewayLoop = Task.Run(() => GatewayLoopAsync(_stop.Token));
    }

    async Task ConnectLoopAsync(CancellationToken ct)
    {
        var hub = _hub!;
        while (!ct.IsCancellationRequested)
        {
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task OnClosed(Exception? _) { closed.TrySetResult(); return Task.CompletedTask; }
            hub.Closed += OnClosed;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(options.RequestTimeout);
                await hub.StartAsync(timeout.Token);
                // Listen first, then take the snapshot: an event that lands in between is merged by TxnNo, never lost and never doubled.
                var snapshot = await _http.GetFromJsonAsync<LiveSnapshot>(options.ApiUrl.TrimEnd('/') + "/api/v1/live/snapshot", Json, timeout.Token)
                    ?? throw new InvalidOperationException("빈 스냅샷");
                Apply(s => Up(s, snapshot));
                await closed.Task.WaitAsync(ct);
                MarkDown();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception) { MarkDown(); }
            finally { hub.Closed -= OnClosed; }
            try { if (hub.State != HubConnectionState.Disconnected) await hub.StopAsync(CancellationToken.None); } catch { /* the next StartAsync decides */ }
            try { await Task.Delay(options.Retry, _clock, ct); } catch (OperationCanceledException) { return; }
        }
    }

    LiveState Up(LiveState s, LiveSnapshot snap)
    {
        var now = _clock.GetUtcNow();
        var note = s.DisconnectedAt is { } since ? $"{Math.Max(0, (int)(now - since).TotalSeconds)}초 끊겼음, 최신으로 갱신함" : null;
        return s with
        {
            Link = Link.Live, DisconnectedAt = null, Attempts = 0, LastReceivedAt = now,
            Recent = Merge(s.Recent, snap.Recent), Equipment = snap.Equipment,
            RecoveryNote = note ?? s.RecoveryNote, RecoveredAt = note is null ? s.RecoveredAt : now,
        };
    }

    void MarkDown() => Apply(s => s.Link == Link.Down
        ? s with { Attempts = s.Attempts + 1 }
        : s with { Link = Link.Down, DisconnectedAt = s.Link == Link.Live ? _clock.GetUtcNow() : s.DisconnectedAt ?? _clock.GetUtcNow(), Attempts = 1, RecoveryNote = null });

    /// <summary>Union by TxnNo, newest first, at most 20. An event and a snapshot that both carry the same row count it once.</summary>
    public static IReadOnlyList<TxnEvent> Merge(IReadOnlyList<TxnEvent> have, IEnumerable<TxnEvent> add) =>
        have.Concat(add).GroupBy(e => e.TxnNo).Select(g => g.First()).OrderByDescending(e => e.TxnNo).Take(RecentCount).ToList();

    async Task GatewayLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(options.GatewayPoll, _clock);
        do
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(options.RequestTimeout);
                var g = await ReadGatewayAsync(timeout.Token);
                Apply(s => s with { Gateway = g, GatewayDownAt = null, GatewayReceivedAt = _clock.GetUtcNow() });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception) { Apply(s => s with { GatewayDownAt = s.GatewayDownAt ?? _clock.GetUtcNow() }); }
        }
        while (await WaitAsync(timer, ct));
    }

    static async Task<bool> WaitAsync(PeriodicTimer t, CancellationToken ct)
    {
        try { return await t.WaitForNextTickAsync(ct); } catch (OperationCanceledException) { return false; }
    }

    async Task<GatewayView> ReadGatewayAsync(CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await _http.GetStringAsync(options.GatewayUrl.TrimEnd('/') + "/status", ct));
        var r = doc.RootElement;
        long N(string name) => r.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;
        var seqs = r.TryGetProperty("lastSeqByEquipment", out var m) && m.ValueKind == JsonValueKind.Object
            ? m.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt64()) : new Dictionary<string, long>();
        return new GatewayView(r.GetProperty("connected").GetBoolean(), N("spoolDepth"), N("gaps"), N("dropped"), N("deadLetters"), N("quarantined"), N("heldRequests"), N("tornReads"), N("seqResets"), seqs);
    }

    void Apply(Func<LiveState, LiveState> change)
    {
        lock (_gate) _state = change(_state);
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { if (_connectLoop is { } c) await c; if (_gatewayLoop is { } g) await g; } catch { /* stopping */ }
        if (_hub is { } h) await h.DisposeAsync();
        if (http is null) _http.Dispose();
    }
}
