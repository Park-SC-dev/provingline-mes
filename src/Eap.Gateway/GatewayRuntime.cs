using ProvingLine.Contracts.Plc;

namespace Eap.Gateway;

/// <summary>
/// One handshake worker per equipment plus the forwarder lanes. A failure that is not a broken link (the spool cannot be written, a bug) stops the process
/// instead of limping on: request bits stay up on the equipment, unacknowledged results stay in PLC memory, /health turns 503 until the process is gone.
/// </summary>
public sealed class GatewayRuntime : BackgroundService
{
    readonly GatewayOptions _options;
    readonly IHostApplicationLifetime _lifetime;
    readonly ILogger<GatewayRuntime> _log;
    readonly Dictionary<string, HandshakeWorker> _workers = [];
    readonly Forwarder _forwarder;
    volatile string? _failure;

    public GatewayRuntime(GatewayOptions options, Spool spool, HttpClient http, IHostApplicationLifetime lifetime, ILoggerFactory logs)
    {
        _options = options; _lifetime = lifetime;
        _log = logs.CreateLogger<GatewayRuntime>();
        _forwarder = new Forwarder(http, spool, options.Forwarding, logs.CreateLogger<Forwarder>(), code => _workers[code].Wake(), code => options.MapOf(code).Kind);
        foreach (var code in options.Equipment)
            _workers[code] = new HandshakeWorker(code, options.MapOf(code), spool, _forwarder, options, logs);
    }

    public bool Connected => _workers.Count > 0 && _workers.Values.All(w => w.Connected);
    public string? Failure => _failure;

    /// <summary>Each equipment's own PLC link (OPC UA or SLMP), for /status.</summary>
    public IReadOnlyDictionary<string, bool> ConnectionStates => _workers.ToDictionary(w => w.Key, w => w.Value.Connected);

    /// <summary>1 if the Gateway refused to start (a configured machine is not on the OPC UA server). Program.cs returns it.</summary>
    public int ExitCode { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Yield(); // host startup must not wait for the OPC UA server
        try
        {
            if (!await StartupCheckAsync(ct)) return;
            await Task.WhenAll(
                _workers.Values.Select(w => GuardAsync(w.RunAsync, ct))
                    .Concat(_options.Equipment.Select(code => GuardAsync(c => _forwarder.RunLaneAsync(code, c), ct))));
        }
        finally
        {
            foreach (var w in _workers.Values) await w.DisposeAsync();
        }
    }

    /// <summary>
    /// Every configured machine must exist on the OPC UA server before anything runs. Otherwise its worker would retry a missing node forever and look like a dead link.
    /// The server may still be starting: an unreachable server is waited for, a reachable one that lacks a machine ends the process with the codes named.
    /// </summary>
    async Task<bool> StartupCheckAsync(CancellationToken ct)
    {
        if (_options.Transport != PlcTransportKind.OpcUa) return true; // SLMP and HSMS have no node list to ask; a missing station or device is refused on the first read (EndOutOfRange, an aborted S1F3)
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var missing = await PlcClient.MissingNodesAsync(_options.OpcUrl, _options.PkiRoot, _options.Equipment, ct);
                if (missing.Count == 0) return true;
                _failure = $"OPC UA 서버에 없는 설비가 있어 시작하지 않습니다: {string.Join(", ", missing)} ({missing.Count}대 / 설정 {_options.Equipment.Count}대). FactorySim 의 설비 구성과 GATEWAY_EQUIPMENT 를 맞추세요.";
                _log.LogCritical("{Failure}", _failure);
                Console.Error.WriteLine("[오류] " + _failure);
                ExitCode = 1;
                _lifetime.StopApplication();
                return false;
            }
            catch (Exception e) when (PlcClient.IsLinkFailure(e) && !ct.IsCancellationRequested)
            {
                _log.LogWarning("OPC UA 서버에 아직 연결되지 않았습니다 ({Why}). {Delay}ms 뒤 설비 목록 검사를 다시 합니다", e.Message, _options.ReconnectDelay.TotalMilliseconds);
                try { await Task.Delay(_options.ReconnectDelay, ct); }
                catch (OperationCanceledException) { }
            }
        }
        return false;
    }

    /// <summary>Every loop is guarded on its own: lanes and workers run forever, so waiting for all of them would hide the first failure.</summary>
    async Task GuardAsync(Func<CancellationToken, Task> loop, CancellationToken ct)
    {
        try { await loop(ct); }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            _failure = $"{e.GetType().Name}: {e.Message}";
            _log.LogCritical(e, "Gateway 내부 오류로 멈춥니다. 요청 비트는 설비에 남아 있어 재시작 뒤 다시 읽습니다");
            ExitCode = 1;
            _lifetime.StopApplication();
        }
    }
}
