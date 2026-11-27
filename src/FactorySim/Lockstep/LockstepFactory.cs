using FactorySim.Equipment;
using FactorySim.Kernel;
using FactorySim.Line;
using FactorySim.Line.Machines;
using ProvingLine.Contracts;

namespace FactorySim.Lockstep;

/// <summary>Quiet means a checkpoint may be written. Blocking says why not, in words a person can act on.</summary>
public sealed record QuietReport(IReadOnlyList<string> Blocking)
{
    public bool IsQuiet => Blocking.Count == 0;
}

/// <summary>Writes the independent ledger and the event log from the same entry. The ledger's real-time fields stay out of the log.</summary>
public sealed class EventLedger(IEquipmentLedger ledger, IEventSink events) : IEquipmentLedger
{
    /// <summary>The equipment of an entry that names none: the M0 ledger had one machine.</summary>
    public const string DefaultEquipment = "STK-01";

    public long Lines { get; private set; }

    public void Restore(long lines) => Lines = lines;

    public void Record(LedgerEntry e)
    {
        ledger.Record(e);
        Lines++;
        var code = e.Equipment ?? DefaultEquipment;
        events.Append(code, e.Kind, e.Lot, $"{code}:{e.Seq:D6}", "", new { e.Seq, e.Lot, e.FactoryTs, e.Good, e.Bad });
    }
}

/// <summary>
/// Lockstep mode (checkpoint.md section 1): a virtual clock that moves only from one event to the next, and only after the host has answered everything the last event asked.
/// One thread of control and one request at a time, so the same seed gives the same lines. Nothing here reads real time, and there are no timeouts.
/// Every machine of the line has its own channel; at each event they are stepped and exchanged in code order until none has anything left to do (settle).
/// The MES clock (J29) is told the factory time at every mes_tick event, so the Q-time watch runs on factory time.
/// The warehouse (WMS) is told what the supplier side physically did, before the line takes it in: the ASN, each lot of a truck, each lab verdict, and an
/// 8-hour reconciliation at the first mes_tick after a boundary (IWarehouseMes; null: no WMS, the sim runs on its own stock).
/// </summary>
public sealed class LockstepFactory : IAsyncDisposable
{
    /// <summary>Passes of one settle. A tick can chain handshakes (a Track-out sends a tray down a conveyor into the next Track-in, a put into a slot), so this is generous.</summary>
    const int MaxPasses = 512;

    readonly EventLedger _ledger;
    readonly SemaphoreSlim _baton = new(1, 1); // held for one event, or by a checkpoint between two events
    readonly List<(LineMachine Machine, IEquipmentChannel Channel)> _lanes = [];
    readonly IMesClock? _clock;
    readonly IWarehouseMes? _wms;
    long? _reconciledAt; // null until the first mes_tick after a start or a restore: then WMS says which boundary its newest run is at

    LockstepFactory(FactoryLine line, EventLog events, EventLedger ledger, Func<LineMachine, IEquipmentChannel> channel, IMesClock? clock, IWarehouseMes? wms)
    {
        Line = line; Events = events; _ledger = ledger; _clock = clock; _wms = wms;
        foreach (var m in line.Machines) _lanes.Add((m, channel(m)));
    }

    public FactoryLine Line { get; }
    public EventLog Events { get; }
    public string Mode => _lanes.Count > 0 ? _lanes[0].Channel.Mode : ChannelModes.Locked;

    static Func<LineMachine, IEquipmentChannel> Direct(IEquipmentMes mes) =>
        m => new DirectChannel(m.Memory, m.Map, m.Code, mes, (kind, unit, txn, decision, payload) =>
        {
            m.Line.Log(m.Code, kind, unit, txn, decision, payload);
            m.Decided(kind, decision);
        });

    /// <param name="channel">Null is the real one, DirectChannel. A test passes another to show what a save does on a channel that is not.</param>
    /// <param name="clock">The MES clock (J29). Null: no Q-time watch runs (a test that wraps the rules without one).</param>
    /// <param name="wms">The warehouse. Null: trucks and the lab still happen in the sim, WMS is not told.</param>
    public static LockstepFactory Start(ScenarioConfig scenario, IEquipmentMes mes, IEquipmentLedger ledger, IComparer<ScheduledEvent>? order = null,
        Func<LineMachine, IEquipmentChannel>? channel = null, IMesClock? clock = null, IWarehouseMes? wms = null)
    {
        var scheduler = new Scheduler(order);
        var events = new EventLog(scheduler);
        var counted = new EventLedger(ledger, events);
        return new LockstepFactory(FactoryLine.Create(scenario, scheduler, counted, events), events, counted, channel ?? Direct(mes), clock ?? mes as IMesClock, wms ?? mes as IWarehouseMes);
    }

    /// <param name="earlier">The lines before the checkpoint. The whole-run hash stays meaningful after a restore; their count and hash are checked against the state.</param>
    public static LockstepFactory Resume(FactoryState state, IReadOnlyList<string> earlier, IEquipmentMes mes, IEquipmentLedger ledger, IMesClock? clock = null, IWarehouseMes? wms = null)
    {
        if (earlier.Count != state.Events.Lines || EventHash.Of(earlier) != state.Events.Hash)
            throw new StateFormatException($"줄 파일이 상태와 맞지 않습니다: 상태는 {state.Events.Lines}줄, 파일은 {earlier.Count}줄입니다. 체크포인트를 다시 만드세요.");
        var scheduler = Scheduler.Restore(state.Clock);
        var events = new EventLog(scheduler, earlier);
        var counted = new EventLedger(ledger, events);
        counted.Restore(state.Ledger.Lines);
        return new LockstepFactory(FactoryLine.FromState(state, scheduler, counted, events), events, counted, Direct(mes), clock ?? mes as IMesClock, wms ?? mes as IWarehouseMes);
    }

    /// <summary>Runs until nothing is planned, the scenario's end time, or stop says so. stop is asked between two events, never inside one.</summary>
    public async Task RunAsync(Func<LockstepFactory, bool>? stop = null, CancellationToken ct = default)
    {
        while (true)
        {
            await _baton.WaitAsync(ct);
            try
            {
                if (stop?.Invoke(this) == true || Line.Finished || Line.Scheduler.Take() is not { } e) return;
                await DispatchAsync(e, ct);
            }
            finally { _baton.Release(); }
        }
    }

    async Task DispatchAsync(ScheduledEvent e, CancellationToken ct)
    {
        if (e.Kind == FactoryLine.MesTick && _clock is not null) await _clock.TickAsync(e.Tick, ct);
        if (_wms is not null)
        {
            if (e.Kind == FactoryLine.MesTick) await ReconcileAsync(e.Tick, ct);
            else if (e.Kind is FactoryLine.Asn or FactoryLine.Truck or FactoryLine.Iqc) await TellWarehouseAsync(e, ct);
        }
        Line.Handle(e);
        await SettleAsync(ct);
    }

    /// <summary>Said when a reconciliation could not be recorded (it is tried again at the next mes_tick). Null: written to standard error.</summary>
    public Action<string>? Warn { get; set; }

    /// <summary>How many reconciliation calls were not recorded so far (each one is retried at the next mes_tick).</summary>
    public int ReconcileFailures { get; private set; }

    /// <summary>
    /// The first mes_tick after an 8-hour boundary (D10) runs WMS's reconciliation at that boundary's second. Where the last one stood comes from WMS (its newest recorded
    /// run), also after a restore, so a boundary whose mes_tick had not run when the checkpoint was taken is not skipped. The run is idempotent by its second, so repeating
    /// one changes nothing. An answer without a run (WMS was busy or refused) is said out loud and tried again at the next mes_tick.
    /// </summary>
    async Task ReconcileAsync(long tick, CancellationToken ct)
    {
        _reconciledAt ??= await _wms!.LastReconciledAtAsync(ct);
        var boundary = Supply.ReconcileBoundary(tick);
        if (boundary <= _reconciledAt) return;
        var answer = await _wms!.ReconcileAsync(boundary, ct);
        if (answer.Done) { _reconciledAt = boundary; return; }
        ReconcileFailures++;
        var text = $"WMS 재고 대사({answer.TxnId}, 공장 {boundary}초)가 기록되지 않았습니다. 다음 mes_tick 에서 다시 합니다.";
        if (Warn is { } warn) warn(text); else Console.Error.WriteLine(text);
    }

    /// <summary>
    /// What the supplier side did at this event, said to WMS (the physical world tells the system, like equipment does): the day's ASNs, a truck's receipts (one per lot),
    /// the lab's verdicts. The same pure functions the live dock service calls (Supply). WMS refusing one is a bug in the line or the rules, never silently skipped.
    /// </summary>
    async Task TellWarehouseAsync(ScheduledEvent e, CancellationToken ct)
    {
        var supply = Line.Config.Supply ?? throw new InvalidOperationException($"{e.Kind} 사건이 있지만 라인 설정에 supply 가 없습니다.");
        using var payload = System.Text.Json.JsonDocument.Parse(e.Payload);
        var day = payload.RootElement.GetProperty("day").GetInt32();
        switch (e.Kind)
        {
            case FactoryLine.Asn:
                foreach (var n in Supply.Notices(supply, day)) Accepted(await _wms!.NoticeAsync(n, ct));
                break;
            case FactoryLine.Truck:
                foreach (var r in Supply.Receipts(supply, day)) Accepted(await _wms!.ReceiveAsync(r, ct));
                break;
            default:
                foreach (var r in Supply.Reports(supply, day)) Accepted(await _wms!.InspectAsync(r, ct));
                break;
        }
    }

    static void Accepted(WmsAnswer a)
    {
        if (!a.Accepted) throw new LockstepHaltedException($"WMS 가 {a.TxnId} 를 받지 않았습니다: {a.ReasonCode} ({a.Observed})");
    }

    /// <summary>Machines, hosts, machines, hosts, at one tick, until none has anything left to do. A request and its answer are one event.</summary>
    async Task SettleAsync(CancellationToken ct)
    {
        var now = TimeSpan.FromSeconds(Line.Scheduler.Tick);
        for (var pass = 0; pass < MaxPasses; pass++)
        {
            var before = Position();
            Line.Poll();
            foreach (var (m, channel) in _lanes)
            {
                var h = m.Handshake;
                h.Step(now > h.FactoryNow ? now - h.FactoryNow : TimeSpan.Zero, TimeSpan.Zero);
                await channel.ExchangeAsync(ct);
            }
            if (Position() == before) return;
        }
        var busy = _lanes.Where(l => l.Machine.OpenBits().Any()).Select(l => $"{l.Machine.Code} {l.Machine.Handshake.State} [{string.Join(", ", l.Machine.OpenBits())}]");
        throw new LockstepHaltedException($"한 사건 안에서 {MaxPasses}번을 돌아도 설비와 호스트가 멈추지 않습니다(tick {Line.Scheduler.Tick}): {string.Join("; ", busy)}");
    }

    /// <summary>Everything a pass can move: each machine's state, number, queue and bits. Equal before and after a pass: settled.</summary>
    string Position() => string.Join("|", _lanes.Select(l =>
        $"{(int)l.Machine.Handshake.State},{l.Machine.Handshake.Seq},{l.Machine.Handshake.QueueLength},{Bits(l.Machine)}"));

    static int Bits(LineMachine m)
    {
        var bits = m.Memory.GetBits();
        var v = 0;
        for (var i = 0; i < bits.Length && i < 31; i++) if (bits[i]) v |= 1 << i;
        return v;
    }

    /// <summary>checkpoint.md section 3, with what exists at M1. Plant.Api's outbox, module messages and background jobs do not exist yet, so they cannot block anything.</summary>
    public QuietReport Quiet() => Report(heldHere: false);

    QuietReport Report(bool heldHere)
    {
        var blocking = new List<string>();
        if (!heldHere && _baton.CurrentCount == 0) blocking.Add("사건을 처리하는 중입니다");
        var inFlight = _lanes.Sum(l => l.Channel.InFlight);
        if (inFlight > 0) blocking.Add($"응답을 기다리는 MES 호출 {inFlight}건");
        foreach (var (m, _) in _lanes)
            if (m.OpenBits().ToList() is { Count: > 0 } open) blocking.Add($"끝나지 않은 핸드셰이크: {m.Code} {string.Join(", ", open)}");
        return new QuietReport(blocking);
    }

    /// <summary>
    /// Stops the factory between two events and keeps it there. Waits at most limit for the current event to end; a request still in flight then blocks the save, it is never dropped.
    /// On a quiet report the factory stays held until Release. On any other report it runs on.
    /// </summary>
    public async Task<QuietReport> HoldAtQuietPointAsync(TimeSpan limit, CancellationToken ct = default)
    {
        if (!await _baton.WaitAsync(limit, ct)) return Report(heldHere: false);
        var report = Report(heldHere: true);
        if (!report.IsQuiet) _baton.Release();
        return report;
    }

    public void Release() => _baton.Release();

    public FactoryState Capture() => Line.Capture(new LedgerPosition(_ledger.Lines), new EventPosition(Events.Lines.Count, Events.Hash));

    public async ValueTask DisposeAsync()
    {
        _baton.Dispose();
        foreach (var (_, c) in _lanes) await c.DisposeAsync();
    }
}
