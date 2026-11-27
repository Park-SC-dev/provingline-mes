using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using Plant.Mes;
using Plant.Mes.Quality;
using ProvingLine.Contracts;

namespace Plant.Api.Wms;

/// <summary>Wms:Dock section: Enabled turns the live dock off (lockstep runs and tests set it false); IntervalSeconds is how often it looks at factory time, in real seconds.</summary>
public sealed class DockSettings
{
    public const string Section = "Wms:Dock";

    public bool Enabled { get; set; } = true;
    [Range(0, 3600)] public int IntervalSeconds { get; set; } = 10;
}

/// <summary>What one dock run told WMS.</summary>
public sealed record DockRun(int Notices, int Receipts, int Inspections, bool Reconciled);

/// <summary>
/// The supplier's dock and the incoming-inspection lab of live mode (WMS plan D1-D3, D10): the live FactorySim runs its own truck and lab events (FactoryLine Asn,
/// Truck, Iqc) and fills its own stock, but has no link to MES, so this service tells WMS the same facts from the same schedule: at the largest factory_ts MES has
/// received from equipment (audit.txn_log, source EQP; never the wall clock, like the Q-time watch) it sends every ASN, receipt and lab verdict whose factory second has
/// come, using the pure functions in Contracts (Supply) and the same config file, so the sim and WMS agree by construction. Every call is idempotent by its txn id,
/// so a restart, or a catch-up from day 1, writes nothing twice. Lockstep mode has no service: LockstepFactory makes the same calls itself, and a lockstep host sets
/// Wms__Dock__Enabled=false for the Plant.Api next to it (scripts/demo-busy.sh), like QTimeWatch__IntervalSeconds=0.
/// A call WMS does not accept is logged and tried again on the next run; later days wait behind it, so the order stays right.
/// A line file without a supply block (line1-ci, stacker-only) makes this service do nothing.
/// </summary>
public sealed class DockService(IWarehouseMes wms, QTimeWatch watch, IOptions<DockSettings> settings, IOptions<LineOptions> line, IConfiguration configuration, TimeProvider time, ILogger<DockService> log) : BackgroundService
{
    SupplyConfig? _supply;
    int _asnDay, _truckDay, _iqcDay;
    long _reconciledAt;

    /// <summary>The supply block of the line file (config/line1.json, or Line:Config); null when it has none.</summary>
    public SupplyConfig? Supply => _supply ??= LoadSupply();

    SupplyConfig? LoadSupply()
    {
        var path = line.Value.Config is { Length: > 0 } p ? p : Plant.Mes.LineConfig.DefaultPath();
        return ProvingLine.Contracts.Supply.Load(path);
    }

    /// <summary>
    /// The line file the dock reads and the scenario name the simulator runs (FactorySim:Scenario or VGF_SCENARIO, default line1; the demo starts both with the same environment). A mismatch
    /// makes the dock send trucks of another line, which WMS then refuses forever. Null when they agree.
    /// </summary>
    public string? ScenarioMismatch()
    {
        var path = line.Value.Config is { Length: > 0 } p ? p : Plant.Mes.LineConfig.DefaultPath();
        var file = Path.GetFileNameWithoutExtension(path);
        var scenario = configuration["FactorySim:Scenario"] is { Length: > 0 } s ? s : configuration["VGF_SCENARIO"] is { Length: > 0 } v ? v : "line1";
        return string.Equals(file, scenario, StringComparison.OrdinalIgnoreCase) ? null
            : $"입고 도크가 읽는 라인 파일({path})의 이름 '{file}' 이 시뮬레이터 시나리오 '{scenario}' 와 다릅니다. 도크가 다른 라인의 트럭을 보내면 WMS 가 계속 거절하고 창고 화면에는 이 라인에 없는 입고 예정이 나옵니다. Line:Config 와 FactorySim:Scenario 를 같은 라인으로 맞추세요.";
    }

    /// <summary>One run at the largest received factory_ts. Null when no equipment transaction has arrived yet or the line has no supply block.</summary>
    public async Task<DockRun?> RunOnceAsync(CancellationToken ct) =>
        await watch.LatestEquipmentFactoryTsAsync(ct) is { } ts ? await RunAtAsync(ts, ct) : null;

    /// <summary>Tells WMS what the supplier side did up to factory second ts: ASNs, then receipts, then lab verdicts (each day in order), then the 8-hour reconciliation.</summary>
    public async Task<DockRun?> RunAtAsync(long ts, CancellationToken ct)
    {
        if (Supply is not { } c) return null;
        int notices = 0, receipts = 0, inspections = 0;
        while (ProvingLine.Contracts.Supply.AsnAt(c, _asnDay + 1) <= ts)
        {
            foreach (var n in ProvingLine.Contracts.Supply.Notices(c, _asnDay + 1))
            {
                if (!Ok(await wms.NoticeAsync(n, ct))) return new DockRun(notices, receipts, inspections, false);
                notices++;
            }
            _asnDay++;
        }
        while (ProvingLine.Contracts.Supply.TruckAt(c, _truckDay + 1) <= ts && _truckDay < _asnDay)
        {
            foreach (var r in ProvingLine.Contracts.Supply.Receipts(c, _truckDay + 1))
            {
                if (!Ok(await wms.ReceiveAsync(r, ct))) return new DockRun(notices, receipts, inspections, false);
                receipts++;
            }
            _truckDay++;
        }
        while (ProvingLine.Contracts.Supply.IqcAt(c, _iqcDay + 1) <= ts && _iqcDay < _truckDay)
        {
            foreach (var r in ProvingLine.Contracts.Supply.Reports(c, _iqcDay + 1))
            {
                if (!Ok(await wms.InspectAsync(r, ct))) return new DockRun(notices, receipts, inspections, false);
                inspections++;
            }
            _iqcDay++;
        }
        var boundary = ProvingLine.Contracts.Supply.ReconcileBoundary(ts);
        var reconciled = false;
        if (boundary > _reconciledAt)
        {
            var answer = await wms.ReconcileAsync(boundary, ct);
            if (answer.Done) { _reconciledAt = boundary; reconciled = true; }
            else log.LogWarning("WMS 재고 대사({Txn}, 공장 {Boundary}초)가 기록되지 않았습니다. 다음 주기에 다시 합니다.", answer.TxnId, boundary);
        }
        return new DockRun(notices, receipts, inspections, reconciled);
    }

    bool Ok(WmsAnswer a)
    {
        if (a.Accepted) return true;
        log.LogWarning("WMS 가 {Txn} 를 받지 않았습니다: {Reason} ({Observed}). 다음 주기에 다시 보냅니다.", a.TxnId, a.ReasonCode, a.Observed);
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var s = settings.Value;
        if (!s.Enabled || s.IntervalSeconds <= 0) return;
        try
        {
            if (Supply is null) return; // this line has no supplier trucks
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            log.LogWarning(e, "라인 설정에서 공급(supply)을 읽지 못해 입고 도크를 켜지 않습니다.");
            return;
        }
        if (ScenarioMismatch() is { } mismatch) log.LogWarning("{Mismatch}", mismatch);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(s.IntervalSeconds), time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await RunOnceAsync(stoppingToken); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.LogWarning(e, "입고 도크를 돌리지 못했습니다. 다음 주기에 다시 돌립니다(같은 txn id 라 두 번 써지지 않습니다).");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}

public static class DockSetup
{
    public static IServiceCollection AddDock(this IServiceCollection services)
    {
        services.AddCheckedOptions<DockSettings>(DockSettings.Section);
        services.AddHostedService<DockService>();
        return services;
    }
}
