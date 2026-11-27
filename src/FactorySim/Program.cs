using FactorySim;
using FactorySim.Line.Machines;
using FactorySim.Equipment;
using FactorySim.Kernel;
using FactorySim.Line;
using FactorySim.Opc;
using FactorySim.Secs;
using FactorySim.Slmp;
using Microsoft.Extensions.Options;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;
using ProvingLine.Contracts.Secs;

// FactorySim, live mode: the line of a scenario (FactoryLine, J24: the same kernel and measurement model as lockstep mode), moved by real time, and an OPC UA server
// over one machine's PlcMemory. Lockstep mode has no process of its own: Plant.Checkpoint runs the same line without OPC UA.
// Settings: the FactorySim section of appsettings.json (FactorySimSettings), or the flat names the scripts set (VGF_SCENARIO, FACTORYSIM_SPEED, ...; docs/configuration.md).
// The M0 FACTORYSIM_FEED_GAP_MS is gone: trays are released on the factory clock (config release), not when the stacker stands idle.
// VGF_HOME/factorysim/retained.bin keeps the equipment numbers across restarts of a one-machine line (stacker-only); line 1 restarts from a checkpoint (M3 keeps
// every machine's numbers). A state dropped at RestoreDrop.PathIn(VGF_HOME) is loaded once, and the line then waits for POST /control/start, which refuses until a
// passed cross-check has named that state. A restored line that restarts before it is done refuses to start (RestoreDrop).
var builder = WebApplication.CreateBuilder(args);
builder.UseHostSettings("FactorySim:Url", FactorySimSettings.LegacyNames);
builder.Services.AddCheckedOptions<FactorySimSettings>(FactorySimSettings.Section);
var app = builder.Build();

FactorySimSettings settings;
try { settings = app.Services.GetRequiredService<IOptions<FactorySimSettings>>().Value; }
catch (OptionsValidationException e)
{
    Console.Error.WriteLine("[오류] " + e.Message);
    return 1;
}
var clock = new FactoryClock(settings.Speed!.Value);
var home = HostSettings.ExpandHome(settings.Home);
var ledgerPath = settings.Ledger is { Length: > 0 } l ? l : Path.Combine(home, "factorysim", "ledger.jsonl");
var scenarioName = settings.Scenario;

var dropped = RestoreDrop.Take(home);
var restored = dropped?.State;
var refusal = restored is null ? RestoreDrop.WhyNotFreshStart(home) : LedgerCount.Mismatch(ledgerPath, restored.Ledger.Lines);
if (refusal is not null)
{
    Console.Error.WriteLine($"[오류] {refusal}");
    return 1;
}

ScenarioConfig scenario;
long? cap = settings.AutoFeed == 0 ? 0 : settings.MaxUnits is > 0 and var m ? m : null;
scenario = ScenarioConfig.Named(scenarioName, settings.Seed!.Value, trays: cap);
var handshakeCodes = LineConfig.Load(scenario.LinePath).Equipment.Where(e => e.Handshake).Select(e => e.Code).ToList();
var oneMachine = handshakeCodes.Count == 1;

if (restored is null && !oneMachine && new FileInfo(ledgerPath) is { Exists: true, Length: > 0 })
{
    Console.Error.WriteLine($"[오류] 여러 설비의 기존 생산 기록이 있습니다 ({ledgerPath}). 설비 번호가 중복되므로 새 라인을 시작하지 않습니다. 기록을 보려면 './demo start --no-line'을 사용하세요.");
    return 1;
}

using var ledger = new EquipmentLedgerFile(ledgerPath, "STK-01");
using var retained = new RetainedFile(Path.Combine(home, "factorysim", "retained.bin"));
IRetainedNumbers numbers = oneMachine ? retained : NoRetained.Instance;
var line = restored is null
    ? FactoryLine.Create(scenario, new Scheduler(), ledger, NoEvents.Instance, numbers)
    : FactoryLine.FromState(restored, Scheduler.Restore(restored.Clock), ledger, NoEvents.Instance, numbers);
// P15 charge curves as files, off unless FactorySim:Curves:Root is set.
if (settings.Curves.Root is { Length: > 0 } curveRoot)
{
    line.Curves = new FactorySim.Measure.CurveStore(HostSettings.ExpandHome(curveRoot), message => Console.Error.WriteLine(message));
    Console.WriteLine($"화성 곡선 파일: {line.Curves.Root}");
}
var lineDone = false;
var paused = restored is not null;
var exposed = settings.OpcEquipment is { Length: > 0 } code ? line.MachineOf(code) : line.Machines[0];
var map = exposed.Map;
var memory = exposed.Memory;
var machine = exposed.Handshake;
var port = settings.OpcPort!.Value;

IReadOnlyList<LineMachine> served = settings.OpcEquipment is { Length: > 0 } ? new[] { exposed } : line.Machines;
OpcMachine Serve(LineMachine m)
{
    var (inAck, outAck) = (m.Map.Bit("TrackInAck").Address, m.Map.Bit("TrackOutAck").Address);
    return new OpcMachine(m.Code, m.Memory, m.Map, (bit, on) => { if (on && (bit == inAck || bit == outAck)) ledger.HostAnswered(); });
}
await using var channel = new OpcChannel(memory, new OpcServerOptions(port, Path.Combine(home, "pki"), exposed.Code)
{
    Map = map,
    Machines = served.Select(Serve).ToList(),
});
await channel.OpenAsync();

// SLMP 3E beside OPC UA, off unless FactorySim:Slmp:Port is set. Stations: the configuration's handshake machines in file order, from 1, as the Gateway numbers them.
// SECURITY: SLMP has no authentication. The server binds 127.0.0.1 only.
var stationOf = Slmp.StationsInOrder(handshakeCodes);
var answerBits = served.ToDictionary(m => stationOf[m.Code], m => (In: m.Map.Bit("TrackInAck").Address, Out: m.Map.Bit("TrackOutAck").Address));
await using var slmp = settings.Slmp.Port is > 0 and var slmpPort
    ? new SlmpServer(served.ToDictionary(m => stationOf[m.Code], m => (m.Memory, m.Map)), slmpPort)
    {
        HostBitWritten = (station, bit, on) => { if (on && (bit == answerBits[station].In || bit == answerBits[station].Out)) ledger.HostAnswered(); },
        Log = app.Logger,
    }
    : null;
if (slmp is not null)
{
    await slmp.StartAsync();
    app.Logger.LogWarning("SLMP 서버를 127.0.0.1:{Port} 에 켰습니다. 인증이 없으니 외부망에 노출하지 마세요.", slmp.Port);
}

// HSMS (SEMI E37) beside OPC UA, off unless FactorySim:Hsms:Port is set: a PLC image tunnel (S1F3/4, S1F13/14, S2F41/42, S6F11/12), not GEM.
// Device IDs: the configuration's handshake machines in file order, from 1, as the Gateway numbers them. SECURITY: HSMS has no authentication; 127.0.0.1 only.
var deviceOf = Hsms.DeviceIdsInOrder(handshakeCodes);
var answerBitsOfDevice = served.ToDictionary(m => deviceOf[m.Code], m => (In: m.Map.Bit("TrackInAck").Address, Out: m.Map.Bit("TrackOutAck").Address));
await using var hsms = settings.Hsms.Port is > 0 and var hsmsPort
    ? new HsmsEquipmentServer(served.ToDictionary(m => deviceOf[m.Code], m => (m.Memory, m.Map)), hsmsPort)
    {
        HostBitWritten = (device, bit, on) => { if (on && (bit == answerBitsOfDevice[device].In || bit == answerBitsOfDevice[device].Out)) ledger.HostAnswered(); },
        Log = app.Logger,
    }
    : null;
if (hsms is not null)
{
    await hsms.StartAsync();
    app.Logger.LogWarning("HSMS 서버를 127.0.0.1:{Port} 에 켰습니다. 인증이 없으니 외부망에 노출하지 마세요. GEM 준수가 아닌 PLC 이미지 터널입니다.", hsms.Port);
}

var loop = ControlLoop.Stepping(clock, async (factory, real) =>
{
    if (Volatile.Read(ref paused)) return; // the elapsed time is dropped: a restored factory waits at its own factory_ts
    line.Advance(factory, real);
    if (restored is not null && !lineDone && line.Finished)
    {
        lineDone = true;
        RestoreDrop.Done(home);
        app.Logger.LogInformation("복원한 라인이 가져온 일을 모두 마쳤습니다. 다음 시작부터는 새 라인입니다.");
    }
    await channel.ExchangeAsync(app.Lifetime.ApplicationStopping);
}, app.Logger, () => { Environment.ExitCode = 1; app.Lifetime.StopApplication(); });

app.MapHealth("FactorySim", () => loop.Failure);
// Spec-level event counters of the machine OPC UA serves: gaps (skipped seq) and requestsLostBeforeWire (a seq was used, nothing was written).
// bits: TrackInReq, TrackInAck, TrackOutReq, TrackOutAck as 0 or 1, in that order.
string Bits() => string.Concat(new[] { "TrackInReq", "TrackInAck", "TrackOutReq", "TrackOutAck" }.Select(name => memory.GetBit(map.Bit(name).Address) ? '1' : '0'));
app.MapGet("/counters", () => Results.Json(new
{
    equipment = exposed.Code, scenario = scenario.Name, machines = line.Machines.Count, state = machine.State.ToString(), seq = machine.Seq, alarm = machine.AlarmCode,
    gaps = machine.Counters.Gaps, requestsLostBeforeWire = machine.Counters.RequestsLostBeforeWire, issued = machine.Counters.Issued,
    opcRefreshErrors = channel.RefreshErrors, speed = clock.Speed, opc = channel.EndpointUrl, bits = Bits(),
    plcSeq = map.ReadEquipmentSeq(memory), unit = machine.Unit?.Lot, paused = Volatile.Read(ref paused), factoryTs = (long)machine.FactoryNow.TotalSeconds,
    released = line.Trays,
}));
// The start button of checkpoint.md section 5 step 9. Restore leaves the line waiting here. It only ever starts the clock.
app.MapPost("/control/start", () =>
{
    if (dropped is not null && Volatile.Read(ref paused) && RestoreDrop.WhyNotStart(home, dropped.Sha256) is { } why)
        return Results.Json(new { paused = true, reason = why }, statusCode: StatusCodes.Status409Conflict);
    Volatile.Write(ref paused, false);
    return Results.Json(new { paused = false });
});

var loopTask = loop.RunAsync(app.Lifetime.ApplicationStopping);
await app.RunAsync();
await loopTask;
return Environment.ExitCode;
