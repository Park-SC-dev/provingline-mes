using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dapper;
using Db.Tests;
using Eap.Gateway;
using FactorySim.Lockstep;
using FactorySim.Opc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Plant.Mes.TrackOut;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace E2E.Tests;

/// <summary>
/// Task 9 (B24): lockstep and live read the same PLC words into the same requests. The real DirectChannel (FactorySim lockstep) and the real Gateway HandshakeWorker
/// (over a real OPC UA server and a real SQLite spool) each read their own PlcMemory, into which the same equipment writes the same records in the same order.
/// The bytes MES would get must be the same on both paths, and so must the answer each writes back. A path that decoded differently, dropped a field or answered
/// in other words fails here; comparing EquipmentRecord with itself could not.
/// </summary>
public class DecodeParityTests
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly string Pki = Path.Combine(Path.GetTempPath(), "vgf-parity-pki"); // certificates are slow to make, share them

    const long Ts = 4_318_200;
    const string Lot = "LOT-T-00412-07";

    /// <summary>One equipment step: what it writes and which bit it moves, then what MES answers when it asks something.</summary>
    sealed record Step(string What, EquipmentRecord? Record, string Bit, bool Value, string? Answer = null);

    static EquipmentRecord R(long seq, int op, ushort result, string lot = Lot) => EquipmentRecord.New(seq, lot, op, result, Ts);

    static string Accept(string code, long seq) => $$"""{"txnId":"{{code}}:{{seq:D6}}","decision":"ACCEPT","reasons":[]}""";

    static (string Code, PlcMap Map, List<Step> Steps) Script(string type)
    {
        List<Step> Cycle(EquipmentRecord request, string answer, EquipmentRecord start, EquipmentRecord result, EquipmentRecord report) =>
        [
            new("요청", request, "TrackInReq", true, answer),
            new("시작", start, "TrackInReq", false),
            new("결과", result, "TrackOutReq", true),
            new("결과 내림", null, "TrackOutReq", false),
            new("보고", report, "TrackOutReq", true),
            new("보고 내림", null, "TrackOutReq", false),
        ];
        switch (type)
        {
            case "roll":
            {
                const string c = "NOTCH-C2";
                return (c, PlcMap.Roll.WithScales(new Dictionary<string, (double, string)> { ["line_speed_m_min"] = (10, "m/s") }), Cycle(
                    R(1, 7, PlcMap.ResultRequest) with { ToolCode = "DIE-C2-B", InputCodes = ["SLIT-C-000048"], NewUnitCode = "COIL-C-000231" },
                    $$"""{"txnId":"{{c}}:000001","decision":"ALLOW","reasons":[],"recipeNo":2}""",
                    R(2, 7, PlcMap.ResultStarted),
                    R(3, 7, PlcMap.ResultOk) with { QtyGood = 30_000, ToolCode = "DIE-C2-B", Summary = [new("tab_ng_count", 3)] }, // P07's one Summary slot
                    R(4, 0, PlcMap.ResultToolChanged, "") with { ToolCode = "DIE-C2-C", ReportCode = "TOOL-PM", FirstArticleBurrUm = 6.125 }));
            }
            case "batch":
            {
                const string c = "MIX-C1";
                string[] inputs = ["ML-NCM-01", "ML-CB-02", "ML-PVDF-03", "ML-NMP-101"];
                return (c, PlcMap.Batch, Cycle(
                    R(1, 1, PlcMap.ResultRequest) with { InputCodes = inputs, NewUnitCode = "SLY-C-000012" },
                    $$"""{"txnId":"{{c}}:000001","decision":"ALLOW","reasons":[],"recipeNo":1}""",
                    R(2, 1, PlcMap.ResultStarted),
                    R(3, 1, PlcMap.ResultOk) with
                    {
                        QtyGood = 2_500, InputCodes = inputs, InputQty = [1_350.125, 45, 45, 1_050.5], ToEquipmentCode = "TANK-2",
                        Summary = [new("solid_pct", 62.5), new("viscosity_cp", 5_200)], // P01's two Summary slots
                    },
                    R(4, 0, PlcMap.ResultAlarmRaised, "") with { ReportCode = "LID_OPEN" }));
            }
            case "single":
            {
                // OCV-2 reports in µV (process-units chapter 9): the answer's limits and the cells go through the unit conversion on both paths.
                const string c = "OCV-2";
                var cells = Enumerable.Range(1, 24).Select(p => new CellReading(p, p is 4 or 19 ? "NG" : "OK", p is 4 ? 3.4719 : p is 19 ? 3.4821 : 3.4770 + p * 0.0001, null, null)).ToList();
                return (c, PlcMap.Tray.WithScales(new Dictionary<string, (double, string)> { ["ocv2_v"] = (1, "uV") }), Cycle(
                    R(1, 22, PlcMap.ResultRequest) with { CarrierCode = "T-00412" },
                    $$$"""{"txnId":"{{{c}}}:000001","decision":"ALLOW","reasons":[],"recipeNo":4,"limits":[{"specLimitId":10,"characteristic":"ocv2_v","lsl":3.472,"usl":3.482,"slot":0}]}""",
                    R(2, 22, PlcMap.ResultStarted) with { CarrierCode = "T-00412" },
                    R(3, 22, PlcMap.ResultNg) with { CarrierCode = "T-00412", QtyGood = 22, QtyBad = 2, Cells = cells },
                    R(4, 0, PlcMap.ResultAlarmRaised, "") with { ReportCode = "PROBE_CONTACT_FAIL" }));
            }
            case "long":
            {
                // A long machine's slot. The first ask is refused with the time still to wait (J36), the equipment takes the refusal down and asks again later.
                const string c = "RACK-03";
                var cells = Enumerable.Range(1, 24).Select(p => new CellReading(p, p == 2 ? "NG" : "OK", p == 2 ? 88.125 : 91.5 + p * 0.001, null, null)).ToList();
                var steps = new List<Step>
                {
                    new("요청", R(1, 15, PlcMap.ResultRequest) with { CarrierCode = "T-00413", SlotNo = 17 }, "TrackInReq", true,
                        $$"""{"txnId":"{{c}}:000001","decision":"REJECT","reasons":[{"code":"MIN_TIME","target":"lot:{{Lot}}","observed":"o","expected":"e"}],"recipeNo":null,"retryAfterS":3600}"""),
                    new("거부 받고 내림", null, "TrackInReq", false),
                };
                steps.AddRange(Cycle(
                    R(2, 15, PlcMap.ResultRequest) with { CarrierCode = "T-00413", SlotNo = 17 },
                    $$$"""{"txnId":"{{{c}}}:000002","decision":"ALLOW","reasons":[],"recipeNo":7,"limits":[{"specLimitId":6,"characteristic":"charge_ah","lsl":89.3,"usl":null,"slot":0}]}""",
                    R(3, 15, PlcMap.ResultStarted) with { CarrierCode = "T-00413", SlotNo = 17 },
                    // P15 has no Summary slot; the aging operations' temperature summary goes through the same words (Contracts.Tests Summary_roundtrips_on_the_slots_of_its_operation)
                    R(4, 15, PlcMap.ResultNg) with { CarrierCode = "T-00413", SlotNo = 17, QtyGood = 23, QtyBad = 1, Cells = cells },
                    R(5, 0, PlcMap.ResultPmStarted, "")));
                return (c, PlcMap.Tray.WithScales(new Dictionary<string, (double, string)> { ["charge_ah"] = (1000, "Ah") }), steps);
            }
            case "logistics":
            {
                // The warehouse crane's FIFO outbound: no tray named, MCS picks one and the dock; the answer carries both back to the crane.
                const string c = "CRN-W1";
                return (c, PlcMap.Crane, Cycle(
                    R(1, 0, PlcMap.ResultRequest, "") with { FromLocation = "WH-1" },
                    $$"""{"txnId":"{{c}}:000001","decision":"ALLOW","reasons":[],"carrierCode":"T-00412","toLocation":"DOCK-1","jobId":42}""",
                    R(2, 0, PlcMap.ResultStarted, "") with { CarrierCode = "T-00412" },
                    R(3, 0, PlcMap.ResultOk, "") with { CarrierCode = "T-00412", ToLocation = "DOCK-1" },
                    R(4, 0, PlcMap.ResultAlarmRaised, "") with { ReportCode = "SAFETY_SCAN" }));
            }
            default: throw new ArgumentOutOfRangeException(nameof(type));
        }
    }

    /// <summary>Plays MES for DirectChannel: keeps the bytes of each request as JSON, answers what the script says.</summary>
    sealed class RecordingMes(Func<long, string?> answerFor) : IEquipmentMes
    {
        public readonly List<byte[]> Bodies = [];

        Task<TxnOutcome> Keep<T>(T request, string txnId, long seq)
        {
            Bodies.Add(JsonSerializer.SerializeToUtf8Bytes(request, Json));
            return Task.FromResult<TxnOutcome>(new TxnOutcome.Decided(answerFor(seq) ?? $$"""{"txnId":"{{txnId}}","decision":"ACCEPT","reasons":[]}"""));
        }

        public Task<TxnOutcome> TrackInAsync(TrackInRequest r, CancellationToken ct) => Keep(r, r.TxnId, r.Seq);
        public Task<TxnOutcome> StartAsync(StartRequest r, CancellationToken ct) => Keep(r, r.TxnId, r.Seq);
        public Task<TxnOutcome> TrackOutAsync(TrackOutRequest r, CancellationToken ct) => Keep(r, r.TxnId, r.Seq);
        public Task<TxnOutcome> MoveRequestAsync(MoveRequest r, CancellationToken ct) => Keep(r, r.TxnId, r.Seq);
        public Task<TxnOutcome> MoveStartAsync(MoveStartRequest r, CancellationToken ct) => Keep(r, r.TxnId, r.Seq);
        public Task<TxnOutcome> MoveDoneAsync(MoveDoneRequest r, CancellationToken ct) => Keep(r, r.TxnId, r.Seq);
        public Task<TxnOutcome> ReportAsync(EquipmentReport r, CancellationToken ct) => Keep(r, r.TxnId, r.Seq);
    }

    [Theory]
    [InlineData("roll")]
    [InlineData("batch")]
    [InlineData("single")]
    [InlineData("long")]
    [InlineData("logistics")]
    public async Task Direct_and_gateway_decode_same_bytes(string type)
    {
        var ct = TestContext.Current.CancellationToken;
        var (code, map, steps) = Script(type);
        var answers = steps.Where(s => s.Answer is not null).ToDictionary(s => s.Record!.Seq, s => s.Answer!);
        string? AnswerFor(long seq) => answers.GetValueOrDefault(seq);

        // lockstep: DirectChannel on its own memory
        var direct = new PlcMemory(map.BitCount, map.WordCount);
        var mes = new RecordingMes(AnswerFor);
        await using var channel = new DirectChannel(direct, map, code, mes, (_, _, _, _, _) => { });

        // live: OPC UA server over another memory, the Gateway's worker and forwarder, and a stamped stand-in for Plant.Api that keeps every body
        var live = new PlcMemory(map.BitCount, map.WordCount);
        var dir = Path.Combine(Path.GetTempPath(), "vgf-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        int opcPort = FreePort(), apiPort = FreePort();
        var posted = new ConcurrentQueue<byte[]>();
        var api = await StartApiAsync(apiPort, posted, AnswerFor);
        var opc = new PlcOpcServer(live, new OpcServerOptions(opcPort, Pki, code) { Map = map });
        await opc.StartAsync();
        var options = new GatewayOptions("http://127.0.0.1:0", $"http://127.0.0.1:{apiPort}", $"opc.tcp://localhost:{opcPort}/factory-sim", [code], Path.Combine(dir, "spool.db"), Pki)
        {
            ReadPeriod = TimeSpan.FromMilliseconds(50), ReconnectDelay = TimeSpan.FromMilliseconds(100),
        };
        var spool = Spool.Open(options.SpoolPath);
        using var http = new HttpClient { BaseAddress = new Uri(options.ApiUrl), Timeout = ForwarderOptions.ApiCallTimeout };
        HandshakeWorker? worker = null;
        var forwarder = new Forwarder(http, spool, new ForwarderOptions(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200)), NullLogger<Forwarder>.Instance, _ => worker?.Wake());
        worker = new HandshakeWorker(code, map, spool, forwarder, options, NullLoggerFactory.Instance);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = Task.WhenAll(Task.Run(() => worker.RunAsync(stop.Token), ct), Task.Run(() => forwarder.RunLaneAsync(code, stop.Token), ct));
        try
        {
            await Line.Until(() => worker.Connected, "Gateway가 OPC UA에 연결됨", 30);
            var views = new[] { new PlcView(direct, PlcWriter.Equipment, map), new PlcView(live, PlcWriter.Equipment, map) };
            bool LiveBit(string name) => live.GetBit(map.Bit(name).Address);

            foreach (var step in steps)
            {
                foreach (var v in views)
                {
                    if (step.Record is { } record) EquipmentRecord.Write(v, map, record);
                    v.SetBit(map.Bit(step.Bit).Address, step.Value);
                }
                var expectBodies = mes.Bodies.Count + (step.Record is null || (step.Bit == "TrackInReq" && !step.Value && step.Record.ResultCode != PlcMap.ResultStarted) ? 0 : 1);
                await channel.ExchangeAsync(ct);
                Assert.Equal(expectBodies, mes.Bodies.Count);

                // the live path reaches the same point: the answer is up, the start is taken, the result is kept, or the Ack is down again
                Func<bool> settled = (step.Bit, step.Value) switch
                {
                    ("TrackInReq", true) => () => LiveBit("TrackInAck"),
                    ("TrackInReq", false) => () => !LiveBit("TrackInAck") && !LiveBit("TrackInNg"),
                    ("TrackOutReq", true) => () => LiveBit("TrackOutAck"),
                    _ => () => !LiveBit("TrackOutAck"),
                };
                await Line.Until(() => settled() && posted.Count == expectBodies, $"{type} {step.What}: Gateway가 같은 지점에 도달 (보낸 본문 {posted.Count}/{expectBodies})");

                var sent = posted.ToArray();
                for (var i = 0; i < expectBodies; i++)
                    Assert.True(mes.Bodies[i].AsSpan().SequenceEqual(sent[i]), $"{type} {step.What} 본문 {i + 1}:\n잠금 {Encoding.UTF8.GetString(mes.Bodies[i])}\n라이브 {Encoding.UTF8.GetString(sent[i])}");
                Assert.Equal(direct.GetWords(map.HostWords.Start, map.HostWords.Length), live.GetWords(map.HostWords.Start, map.HostWords.Length));
                foreach (var bit in new[] { "TrackInAck", "TrackInNg", "TrackOutAck" })
                    Assert.True(direct.GetBit(map.Bit(bit).Address) == LiveBit(bit), $"{type} {step.What}: {bit}");
            }

            // and what was sent is what the equipment wrote, in the canonical units (spot checks; the full shapes are Contracts.Tests)
            var bodies = mes.Bodies.Select(b => JsonDocument.Parse(b).RootElement).ToList();
            switch (type)
            {
                case "roll":
                    Assert.Equal("DIE-C2-B", bodies[0].GetProperty("toolCode").GetString());
                    var tag = EquipmentRecord.Encode(map, steps[2].Record!);
                    Assert.Equal(3_000, (tag[map.SummaryEntry(7, 1).Address] << 16) | tag[map.SummaryEntry(7, 1).Address + 1]); // the tag: P07 slot 1, ×1000
                    Assert.Equal(1, tag[map.Word("SummaryMask").Address]);
                    Assert.Equal(("tab_ng_count", 3.0), (bodies[2].GetProperty("summary")[0].GetProperty("characteristic").GetString(), bodies[2].GetProperty("summary")[0].GetProperty("value").GetDouble()));
                    Assert.Equal(6.125, bodies[3].GetProperty("firstArticleBurrUm").GetDouble());
                    break;
                case "single":
                    Assert.Equal(3.4719, bodies[2].GetProperty("cells")[3].GetProperty("valueNum").GetDouble());
                    Assert.Equal(3_472_000, Int32At(direct, map.LimitEntry("ocv2_v").Address)); // the first limit slot's Lsl: µV on the PLC, V in MES
                    break;
                case "long":
                    Assert.Equal(17, bodies[0].GetProperty("slotNo").GetInt32());
                    Assert.Equal(2, bodies[1].GetProperty("seq").GetInt64()); // asked again after the refusal
                    Assert.Equal(24, bodies[3].GetProperty("cells").GetArrayLength());
                    break;
                case "logistics":
                    Assert.Equal(JsonValueKind.Null, bodies[0].GetProperty("carrierCode").ValueKind);
                    Assert.Equal("DOCK-1", AsciiWords.Decode(direct.GetWords(map.Word("DestLocation").Address, map.Word("DestLocation").Length)));
                    Assert.Equal("T-00412", bodies[1].GetProperty("carrierCode").GetString());
                    break;
            }
        }
        finally
        {
            await stop.CancelAsync();
            await running;
            await spool.DisposeAsync();
            await opc.DisposeAsync();
            await api.StopAsync(CancellationToken.None);
            await api.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Refusal_answers_carry_the_wait_on_both_paths()
    {
        // The long script's first answer is a MIN_TIME refusal; both memories must hold its reject number and the seconds still to wait.
        var (_, map, steps) = Script("long");
        var m = new PlcMemory(map.BitCount, map.WordCount);
        var answer = steps[0].Answer!;
        var mes = new RecordingMes(seq => seq == 1 ? answer : null);
        await using var channel = new DirectChannel(m, map, "RACK-03", mes, (_, _, _, _, _) => { });
        var eq = new PlcView(m, PlcWriter.Equipment, map);
        EquipmentRecord.Write(eq, map, steps[0].Record!);
        eq.SetBit(map.Bit("TrackInReq").Address, true);
        await channel.ExchangeAsync(TestContext.Current.CancellationToken);
        Assert.Equal(HostAnswer.RejectNumber(ReasonCodes.MinTime), m.GetWord(map.Word("HostRejectCode").Address));
        Assert.Equal(3600L, HostAnswer.Read(map, m.GetWords(0, map.WordCount), 15).RetryAfterS);
        Assert.False(map.CanStart(m, 1));
    }

    /// <summary>
    /// The line 1 seed against the maps (J36): every characteristic's unit is the canonical unit the conversion aims at, every spec row the Track-in answer can carry
    /// fits the tag scale of every machine that judges it exactly (a limit off by part of a step would flip cells next to it into JUDGE_MISMATCH),
    /// and every code the records carry fits its area.
    /// </summary>
    [Fact]
    public async Task Line1_seed_units_limits_and_codes_fit_the_maps()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync(File.ReadAllText(Path.Combine(Root, "db", "seed", "line1.sql")));

        var uom = (await c.QueryAsync<(string Ch, string Uom)>("SELECT characteristic, uom FROM mdm.characteristics")).ToDictionary(x => x.Ch, x => x.Uom);
        Assert.Equal(uom.Keys.Order(), PlcUnits.MdmCharacteristics.Order());
        Assert.All(uom, kv => Assert.Equal(kv.Value, PlcUnits.CanonicalUnit(kv.Key)));

        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "config", "line1.json")));
        var machines = config.RootElement.GetProperty("equipment").EnumerateArray().Select(e => (
            Code: e.GetProperty("code").GetString()!,
            Ops: e.GetProperty("ops").EnumerateArray().Select(o => o.GetInt32()).ToList(),
            Map: PlcMap.ForConfig(e))).ToList();
        var limits = (await c.QueryAsync<(short Op, string Ch, double? Lsl, double? Usl)>(
            "SELECT op_id, characteristic, lsl, usl FROM mdm.spec_limits WHERE characteristic <> 'tool_strokes'")).ToList();
        Assert.NotEmpty(limits);
        foreach (var l in limits)
        {
            // The limit the host writes is on what the equipment measures (one of the operation's cell slots, P11 three since 0014). P22's drop row (ocv_drop_v) is
            // MES's since Task 7 (OcvJudge): no answer carries it; the tester's row is its OCV2 range, on slot 0.
            if (l.Op == 22 && l.Ch == OcvDropRule.Characteristic) continue;
            // a Summary value's row (P11 peel_n_15mm) is MES's too: no answer carries it, the value comes in its own Summary slot, in the tag's scale
            if (PlcUnits.SummarySlots.TryGetValue(l.Op, out var summary) && summary.Contains(l.Ch))
            {
                var slot = 1 + summary.ToList().IndexOf(l.Ch);
                foreach (var m in machines.Where(m => m.Ops.Contains(l.Op)))
                    foreach (var v in new[] { l.Lsl, l.Usl }.OfType<double>())
                        Assert.True(PlcUnits.Quantize(v, m.Map.SummaryEntry(l.Op, slot)) == v, $"{m.Code} P{l.Op:D2} {l.Ch} 요약 한계 {v} 가 배율 ×{m.Map.SummaryEntry(l.Op, slot).Scale} 에 정확히 들어가지 않습니다");
                continue;
            }
            Assert.Contains(l.Ch, PlcUnits.CellSlots[l.Op]);
            var judges = machines.Where(m => m.Ops.Contains(l.Op)).ToList();
            Assert.NotEmpty(judges);
            foreach (var m in judges)
            {
                var entry = m.Map.LimitEntry(l.Ch);
                foreach (var v in new[] { l.Lsl, l.Usl }.OfType<double>())
                    Assert.True(PlcUnits.Quantize(v, entry) == v, $"{m.Code} P{l.Op:D2} {l.Ch} 한계 {v} 가 배율 ×{entry.Scale} 에 정확히 들어가지 않습니다");
            }
        }

        async Task Fits(string sql, PlcMap map, string area)
        {
            var longest = await c.ExecuteScalarAsync<int>(sql);
            Assert.True(longest <= map.Word(area).ElementLength * 2, $"{area}: 가장 긴 코드 {longest}자 > {map.Word(area).ElementLength * 2}자");
        }
        await Fits("SELECT max(length(location_code)) FROM mcs.locations", PlcMap.Crane, "ToLocation");
        await Fits("SELECT max(length(location_code)) FROM mcs.locations", PlcMap.Crane, "DestLocation");
        await Fits("SELECT max(length(carrier_code)) FROM wip.carriers", PlcMap.Tray, "CarrierCode");
        await Fits("SELECT max(length(unit_code)) FROM wip.units", PlcMap.Tray, "InputCodes");
        await Fits("SELECT max(length(tool_code)) FROM eqp.tools", PlcMap.Roll, "ToolCode");
        await Fits("SELECT max(length(equipment_code)) FROM mdm.equipment", PlcMap.Batch, "ToEquipmentCode");
    }

    /// <summary>
    /// J9 at run time (controller ruling): the line 1 machines whose tags are in another unit than the canonical one [가정] judge every cell exactly as MES does.
    /// For each such machine and its canonical sibling, with the seed's spec row of the operation: the host writes the limit in the machine's tag unit, the machine
    /// reads it back as the MES limit, judges the value it writes (quantized), and MES judges the value the Gateway decodes with the database's row: no
    /// JUDGE_MISMATCH at the limits, half a step off them or a step off them. A reading both tags can hold decodes to the same double on both machines.
    /// </summary>
    [Fact]
    public async Task Machines_in_other_tag_units_judge_as_MES_does()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync(File.ReadAllText(Path.Combine(Root, "db", "seed", "line1.sql")));
        var limits = (await c.QueryAsync<(int Id, short Op, string Ch, double? Lsl, double? Usl)>(
            "SELECT spec_limit_id, op_id, characteristic, lsl, usl FROM mdm.spec_limits WHERE characteristic NOT IN ('tool_strokes', 'ocv_drop_v')"))
            .Where(l => l.Ch == PlcUnits.CellCharacteristic(l.Op)).ToDictionary(l => (int)l.Op); // the cell value's row (P11 also judges two extras since 0014; no machine has them in another unit)
        // P22's row here is the tester's OCV2 range, OCV-2 in µV among the odd tags; the drop row is MES's and reaches no PLC word (Sim.Tests
        // MeasureTests.Ocv2_range_through_the_plc_and_drop_by_mes).

        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "config", "line1.json")));
        var machines = config.RootElement.GetProperty("equipment").EnumerateArray().Select(e => (
            Code: e.GetProperty("code").GetString()!, Type: e.GetProperty("type").GetString()!, Ops: e.GetProperty("ops").EnumerateArray().Select(o => o.GetInt32()).ToArray(),
            Map: PlcMap.ForConfig(e),
            Odd: e.GetProperty("scales").EnumerateArray().Where(s => s.GetProperty("unit").GetString() != PlcUnits.CanonicalUnit(s.GetProperty("characteristic").GetString()!))
                .Select(s => s.GetProperty("characteristic").GetString()!).ToList())).ToList();
        var odd = machines.Where(m => m.Odd.Count > 0).ToList();
        Assert.True(odd.Count >= 3, $"태그 단위가 기준 단위와 다른 설비 {odd.Count}대");

        var judged = 0;
        foreach (var m in odd)
        {
            var sibling = machines.First(x => x.Type == m.Type && x.Ops.SequenceEqual(m.Ops) && x.Odd.Count == 0);
            foreach (var op in m.Ops.Where(op => limits.TryGetValue(op, out var l) && m.Odd.Contains(l.Ch)))
            {
                var l = limits[op];
                var limit = new SpecLimit(l.Id, l.Ch, l.Lsl, l.Usl);
                double Step(PlcMap map) => 1 / (double)PlcUnits.ToRaw(1, map.CellValueEntry(op));
                var (fine, coarse) = (Math.Min(Step(m.Map), Step(sibling.Map)), Math.Max(Step(m.Map), Step(sibling.Map)));
                var values = new[] { l.Lsl, l.Usl }.OfType<double>()
                    .SelectMany(b => new[] { b, b - fine, b + fine, b - coarse / 2, b + coarse / 2, b - coarse, b + coarse }).ToList();

                var decoded = new List<double[]>();
                foreach (var x in new[] { m, sibling })
                {
                    // the answer as the machine reads it: the MES limit, in canonical units, exactly
                    var memory = new PlcMemory(x.Map.BitCount, x.Map.WordCount);
                    HostAnswer.Write(new PlcView(memory, PlcWriter.Host, x.Map), x.Map, 1, new TrackInAnswer(true, 1, 0) { Limits = [limit] });
                    var seen = HostAnswer.Read(x.Map, memory.GetWords(0, x.Map.WordCount), op).Limits!.Single();
                    Assert.Equal(limit, seen);

                    // the machine judges what it writes; MES judges what the Gateway reads, with the database's row
                    var entry = x.Map.CellValueEntry(op);
                    var cells = values.Select((v, i) => new CellReading(i + 1, CellJudge.Judge(seen, PlcUnits.Quantize(v, entry)), v, null, null)).ToList();
                    var record = EquipmentRecord.New(1, Lot, op, PlcMap.ResultOk, Ts) with
                    {
                        CarrierCode = "T-00412", Cells = cells, QtyGood = (ushort)cells.Count(z => z.Result == CellJudge.Ok), QtyBad = (ushort)cells.Count(z => z.Result == CellJudge.Ng),
                    };
                    var words = new ushort[x.Map.WordCount];
                    EquipmentRecord.Encode(x.Map, record).CopyTo(words, 0);
                    var sent = JsonSerializer.Deserialize<TrackOutRequest>(EquipmentRecord.Decode(x.Map, words).ResultBody(x.Code), Json)!;
                    Assert.Empty(CellJudge.Check($"tray:{x.Code}", Enumerable.Range(1, cells.Count).ToList(), sent.Cells, [limit], sent.QtyGood, sent.QtyBad));
                    decoded.Add(sent.Cells!.Select(z => z.ValueNum!.Value).ToArray());
                }
                // the readings both tags hold come back as the same double from both machines
                for (var i = 0; i < values.Count; i++)
                    if (PlcUnits.Quantize(values[i], m.Map.CellValueEntry(op)) == PlcUnits.Quantize(values[i], sibling.Map.CellValueEntry(op)))
                        Assert.Equal(decoded[0][i], decoded[1][i]);
                Assert.Equal(decoded[0][0], decoded[1][0]); // the limit itself
                judged++;
            }
        }
        Assert.True(judged >= 3, $"규격 행으로 확인한 설비·공정 {judged}개");
    }

    static string Root { get; } = FindRoot();

    static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "ProvingLine.slnx"))) return d.FullName;
        throw new DirectoryNotFoundException("저장소 루트(ProvingLine.slnx)를 찾지 못했습니다.");
    }

    static int Int32At(PlcMemory m, int address) => (int)(((uint)m.GetWord(address) << 16) | m.GetWord(address + 1));

    static async Task<WebApplication> StartApiAsync(int port, ConcurrentQueue<byte[]> posted, Func<long, string?> answerFor)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls($"http://127.0.0.1:{port}");
        b.Logging.ClearProviders();
        var app = b.Build();
        app.MapPost("/api/v1/{kind}", async (HttpContext http) =>
        {
            using var body = new MemoryStream();
            await http.Request.Body.CopyToAsync(body);
            var bytes = body.ToArray();
            posted.Enqueue(bytes);
            using var request = JsonDocument.Parse(bytes);
            var txnId = request.RootElement.GetProperty("txnId").GetString()!;
            var seq = request.RootElement.GetProperty("seq").GetInt64();
            http.Response.Headers[ServiceStamp.Header] = ServiceStamp.PlantApi;
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync(answerFor(seq) ?? Accept(txnId[..txnId.LastIndexOf(':')], seq));
        });
        await app.StartAsync();
        return app;
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
