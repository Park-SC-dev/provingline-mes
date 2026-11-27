using System.Globalization;
using System.Text.Json;
using Dapper;
using Db.Tests;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Plant.Mes;
using Plant.Mes.TrackOut;
using Plant.Mes.Transactions;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace Api.Tests;

/// <summary>
/// The line 1 test plant for the Track-out tests: a throw-away database with db/seed/line1-ci.sql (line 1 with the wait windows divided by 100, J38),
/// and MES called directly, as lockstep mode calls it (MesRules, no HTTP), connected as vgf_app so every write goes through the generated grants.
/// Each machine numbers its own transactions. The helpers build only what the seed does not have: slit rolls and mother rolls waiting at a step, tray lots at a step.
/// </summary>
sealed class Line1 : IAsyncDisposable
{
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    readonly Dictionary<string, long> _seq = [];

    public TestDb Db { get; }
    public NpgsqlDataSource App { get; }
    public IEquipmentMes Mes { get; }
    /// <summary>WMS as the physical world sees it (receiving, inspection, reconciliation), same services and database as <see cref="Mes"/>.</summary>
    public IWarehouseMes Wms { get; }

    Line1(TestDb db, NpgsqlDataSource app)
    {
        Db = db;
        App = app;
        // the requests of these tests carry no recipe: served as an M0 host serves them
        var services = new ServiceCollection().AddLogging().AddSingleton(new Plant.Mes.TrackIn.TrackInOptions { AcceptUnreportedRecipe = true }).AddMesRules(_ => app).BuildServiceProvider();
        Mes = services.GetRequiredService<IEquipmentMes>();
        Wms = services.GetRequiredService<IWarehouseMes>();
    }

    /// <param name="seed">The seed file under db/seed: line1-ci.sql (wait windows /100, J38) unless a test needs the full line 1 windows (line1.sql).</param>
    public static async Task<Line1> CreateAsync(string connectionExtra = "", string seed = "line1-ci.sql")
    {
        var db = await TestDb.CreateAsync();
        await using (var c = await db.OpenAsync()) await c.ExecuteAsync(File.ReadAllText(RepoFile("db", "seed", seed)));
        return new Line1(db, NpgsqlDataSource.Create(ApiHarness.AppConnection(db, connectionExtra)));
    }

    public static string RepoFile(params string[] parts)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = Path.Combine([d.FullName, .. parts]);
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException(Path.Combine(parts));
    }

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        await Db.DisposeAsync();
    }

    /// <summary>The equipment's next seq: each machine numbers its own transactions.</summary>
    public long Next(string eq) => _seq[eq] = _seq.GetValueOrDefault(eq) + 1;

    public static string Decided(TxnOutcome o) => o is TxnOutcome.Decided d ? d.Json : throw new Xunit.Sdk.XunitException($"decided answer expected, got {o}");

    public async Task<TrackInResponse> InAsync(string eq, string lot, int op, long ts, int slot = 1, string? carrier = null, string? tool = null,
        string[]? inputs = null, string? newUnit = null, string? group = null)
    {
        var s = Next(eq);
        var json = Decided(await Mes.TrackInAsync(new TrackInRequest($"{eq}:{s:D6}", eq, s, lot, op, ts, slot, carrier, tool, inputs, newUnit, group), Ct));
        return JsonSerializer.Deserialize<TrackInResponse>(json, Web)!;
    }

    public async Task InOkAsync(string eq, string lot, int op, long ts, int slot = 1, string? carrier = null, string? tool = null,
        string[]? inputs = null, string? newUnit = null, string? group = null)
    {
        var a = await InAsync(eq, lot, op, ts, slot, carrier, tool, inputs, newUnit, group);
        Assert.True(a.Decision == HandshakeDecision.Allow, $"Track-in {lot} op {op} on {eq}: {string.Join("; ", a.Reasons.Select(x => $"{x.Code} {x.Observed} / {x.Expected}"))}");
    }

    public async Task StartOkAsync(string eq, string lot, int op, long ts)
    {
        var s = Next(eq);
        var r = JsonSerializer.Deserialize<TxnResponse>(Decided(await Mes.StartAsync(new StartRequest($"{eq}:{s:D6}", eq, s, lot, op, ts), Ct)), Web)!;
        Assert.True(r.Decision == TxnDecision.Accept, $"Start {lot} on {eq}: {string.Join("; ", r.Reasons.Select(x => x.Code))}");
    }

    public TrackOutRequest Out(string eq, string lot, int op, long ts, int good, int bad = 0, int abort = 0, string? tool = null, long? first = null,
        IReadOnlyList<CellReading>? cells = null, IReadOnlyList<InputUse>? inputs = null, IReadOnlyList<CoilSwitch>? switches = null, string? toEquipment = null)
    {
        var s = Next(eq);
        return new TrackOutRequest($"{eq}:{s:D6}", eq, s, lot, op, good, bad, ts, abort, tool, first, cells, inputs, switches, toEquipment) { Summary = RequiredSummary(eq, op) };
    }

    /// <summary>
    /// What the equipment always sends of the summaries MES requires (0024, mdm.op_characteristics.required), in spec: P01, P03 and P04 on cathode equipment
    /// (solids 72 %, loading 20.0 mg/cm2, calendered thickness 58.91 um), P08's dew point −45 degC and P16's chamber average 60 degC. P06's moisture is the dry
    /// batch's first Track-out's only (group_first), so a test sends it itself. A test that needs another summary, or none, sets Summary with `with`.
    /// </summary>
    public static IReadOnlyList<SummaryReading>? RequiredSummary(string eq, int op) => op switch
    {
        1 when eq.Contains("-C", StringComparison.Ordinal) => [new("solid_pct", 72)],
        3 when eq.Contains("-C", StringComparison.Ordinal) => [new("loading_mg_cm2", 20.0)],
        4 when eq.Contains("-C", StringComparison.Ordinal) => [new("thickness_um", 58.91)],
        8 => [new("dew_point_c", -45)],
        16 => [new("temp_avg_c", 60)],
        _ => null,
    };

    public Task<TxnOutcome> SendOutcomeAsync(TrackOutRequest r) => Mes.TrackOutAsync(r, Ct);

    public async Task<(TxnResponse Body, string Json)> SendAsync(TrackOutRequest r)
    {
        var json = Decided(await Mes.TrackOutAsync(r, Ct));
        return (JsonSerializer.Deserialize<TxnResponse>(json, Web)!, json);
    }

    public async Task<TxnResponse> OutOkAsync(TrackOutRequest r)
    {
        var (body, _) = await SendAsync(r);
        Assert.True(body.Decision == TxnDecision.Accept, $"Track-out {r.LotCode} op {r.OpId}: {string.Join("; ", body.Reasons.Select(x => $"{x.Code} {x.Observed} / {x.Expected}"))}");
        return body;
    }

    /// <summary>Track-in, Start and Track-out of one run, each accepted. The run lasts from ts to ts + 10.</summary>
    public async Task RunAsync(string eq, string lot, int op, long ts, int good, int bad = 0, int slot = 1, string? carrier = null, string? tool = null,
        string[]? declare = null, string? newUnit = null, string? group = null, long? first = null, IReadOnlyList<CellReading>? cells = null,
        IReadOnlyList<InputUse>? inputs = null, IReadOnlyList<CoilSwitch>? switches = null, string? toEquipment = null)
    {
        await InOkAsync(eq, lot, op, ts, slot, carrier, tool, declare, newUnit, group);
        await StartOkAsync(eq, lot, op, ts + 1);
        await OutOkAsync(Out(eq, lot, op, ts + 10, good, bad, 0, tool, first, cells, inputs, switches, toEquipment));
    }

    public async Task<T> Sql<T>(string sql, object? args = null)
    {
        await using var c = await Db.OpenAsync();
        return await c.ExecuteScalarAsync<T>(sql, args) ?? throw new InvalidOperationException("no row: " + sql);
    }

    public async Task<List<T>> Rows<T>(string sql, object? args = null)
    {
        await using var c = await Db.OpenAsync();
        return (await c.QueryAsync<T>(sql, args)).ToList();
    }

    public async Task Exec(string sql, object? args = null)
    {
        await using var c = await Db.OpenAsync();
        await c.ExecuteAsync(sql, args);
    }

    public Task<long> TxnNo(string txnId) => Sql<long>("SELECT txn_no FROM audit.txn_log WHERE txn_id = @txnId", new { txnId });

    /// <summary>A roll lot of route 1 owning a new unit of the rank, waiting at the step of the operation: what the earlier steps leave behind.</summary>
    public Task RollLotAt(string unitCode, short rank, int op, int qty) => Exec("""
        WITH u AS (INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES (@unitCode, @rank, 0) RETURNING unit_id)
        INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id)
        SELECT 'LOT-' || @unitCode, 'roll', (SELECT product_id FROM mdm.products), 1, @op, @qty, @qty, 0, unit_id FROM u
        """, new { unitCode, rank, op = (short)op, qty });

    /// <summary>A tray lot of route 1 waiting at the step of the operation, with qty cells (rank 7) bound to positions 1..qty.</summary>
    public Task TrayLotAt(string lot, string tray, int op, int qty) => Exec("""
        INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, carrier_id)
        SELECT @lot, 'tray', (SELECT product_id FROM mdm.products), 1, @op, @qty, @qty, 0, carrier_id FROM wip.carriers WHERE carrier_code = @tray;
        WITH u AS (INSERT INTO wip.units (unit_code, unit_rank, born_at) SELECT @lot || '-C' || g, 7, 0 FROM generate_series(1, @qty) g RETURNING unit_id, unit_code)
        INSERT INTO wip.carrier_bindings (carrier_id, position, unit_id, from_at)
        SELECT (SELECT carrier_id FROM wip.carriers WHERE carrier_code = @tray), substr(u.unit_code, length(@lot) + 3)::smallint, u.unit_id, 0 FROM u;
        """, new { lot, tray, op = (short)op, qty });

    /// <summary>A notched coil of the pole: a slit roll waiting at P07 (made directly), notched on NOTCH-{pole}1 with its mounted die, ts .. ts + 10.</summary>
    public async Task<string> CoilAsync(string pole, int no, long ts)
    {
        var slit = TrackOutUnits.SlitRoll(pole, no);
        await RollLotAt(slit, 4, 7, 3000);
        var coil = $"COIL-{pole}-{no:D6}";
        await RunAsync($"NOTCH-{pole}1", "LOT-" + coil, 7, ts, NewLots.CoilSheets, tool: $"DIE-{pole}1-A", declare: [slit], newUnit: coil);
        return coil;
    }

    /// <summary>A judged value inside the line 1 spec of the operation, and one outside it (db/seed/line1.sql). Record-only operations have no NG value.</summary>
    public static (double Ok, double? Ng) Values(int op) => op switch
    {
        8 => (100, -300), 9 => (500, 100), 10 => (400, 450), 11 => (190, 180), 12 => (200, 210), 14 => (8, null), 15 => (92, 80), 17 => (2.0, 3.0),
        18 => (81, 70), 19 => (24, null), 20 => (3.48, null), 22 => (3.477, 3.39), 23 => (0, 2),
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "no measurement at this operation"),
    };

    /// <summary>
    /// The extra slots every reading of the operation carries, in spec: P11 seal pressure (MPa) and time (s), both judged by the equipment, P15 end voltage
    /// (V) and highest temperature (degC), both judged by the equipment (P2 Task 4, 0019), P22 ACIR (mOhm) and measuring temperature T2 (degC), recorded,
    /// and P23 thickness (mm) and weight (g), recorded, P10 weld energy (J) and amplitude (um), recorded (P2 Task 6, 0021). Other operations: none.
    /// </summary>
    public static (double? Extra1, double? Extra2) Extras(int op) => op switch { 10 => (600, 45), 11 => (0.75, 3.0), 15 => (4.2, 26.5), 22 => (0.5, 25.0), 23 => (11.0, 1050), _ => (null, null) };

    /// <summary>
    /// The extras of an NG reading: in spec, except where the operation judges an extra and not its slot 0. P15 (0019) judges the end voltage, so its NG reading
    /// ends at 4.18 V (below 4.191, FORM_V_FAULT); its charge (slot 0) is recorded only.
    /// </summary>
    public static (double? Extra1, double? Extra2) NgExtras(int op) => op == 15 ? (4.18, 26.5) : Extras(op);

    /// <summary>
    /// The third extra in spec: P10's post-weld height (mm, judged by the equipment, 1.10~1.30, P2 Task 6, 0021), P09's smallest overhang (um, judged by the
    /// equipment from 100, P2 Task 8, 0023). Other operations: none.
    /// </summary>
    public static double? Extra3(int op) => op switch { 10 => 1.2, 9 => 300, _ => null };

    /// <summary>One reading per position, OK with an in-spec value except the NG positions, which get an out-of-spec value (slot 0, or NgExtras); extras in spec (Extras).</summary>
    public static List<CellReading> Cells(int op, IEnumerable<int> positions, params int[] ng) =>
        positions.Select(p => ng.Contains(p) ? new CellReading(p, "NG", Values(op).Ng, NgExtras(op).Extra1, NgExtras(op).Extra2, Extra3(op))
            : new CellReading(p, "OK", Values(op).Ok, Extras(op).Extra1, Extras(op).Extra2, Extra3(op))).ToList();

    public static IEnumerable<int> All(int n = 24) => Enumerable.Range(1, n);
}

/// <summary>
/// Task 7: what each operation's Track-out writes (process-units chapter 3, J18), the cell judgment against the Track-in spec row (J19), lot progress,
/// the port placement rule (J20, J34) and the equipment state (productive at Start, standby when nothing is left running).
/// </summary>
public class TrackOutEffectsTests
{
    static readonly string[] StackInputs = ["COIL-C-000001", "COIL-A-000001", "ML-SEPARATOR-01"];

    /// <summary>Two coils (C and A) and a new tray lot on STK-1, started: what P08 needs before its Track-out.</summary>
    static async Task<Line1> StackingStartedAsync(string tray = "T-00001", string lot = "LOT-T-00001", long at = 200)
    {
        var p = await Line1.CreateAsync();
        await p.CoilAsync("C", 1, 100);
        await p.CoilAsync("A", 1, 120);
        await p.InOkAsync("STK-1", lot, 8, at, carrier: tray, inputs: StackInputs);
        await p.StartOkAsync("STK-1", lot, 8, at + 1);
        return p;
    }

    [Fact]
    public async Task Stacking_creates_stacks_bindings_and_scraps()
    {
        await using var p = await StackingStartedAsync();
        var r = p.Out("STK-1", "LOT-T-00001", 8, 1160, good: 23, bad: 1, first: 1, cells: Line1.Cells(8, Line1.All(), 5));
        var (body, json) = await p.SendAsync(r);
        Assert.Equal(TxnDecision.Accept, body.Decision);
        var txn = await p.TxnNo(r.TxnId);

        // 24 stacks numbered from FirstUnitNo by tray position, born with this Track-out
        Assert.Equal(Enumerable.Range(1, 24).Select(n => TrackOutUnits.Stack(n)).ToList(),
            await p.Rows<string>("SELECT unit_code FROM wip.units WHERE unit_rank = 6 AND born_at = 1160 AND born_txn_no = @txn ORDER BY unit_code", new { txn }));
        // the 23 OK stacks are bound to the tray at their positions, the NG one is scrapped with the stacking cause
        Assert.Equal(Line1.All().Where(x => x != 5).ToList(), await p.Rows<int>("""
            SELECT b.position::int FROM wip.carrier_bindings b JOIN wip.carriers c USING (carrier_id) JOIN wip.units u USING (unit_id)
            WHERE c.carrier_code = 'T-00001' AND b.to_at IS NULL AND b.from_at = 1160 AND u.unit_code = 'STACK-' || lpad(b.position::text, 7, '0') ORDER BY 1
            """));
        Assert.Equal("STACK-0000005|STK_MISALIGN|1160", Assert.Single(await p.Rows<string>(
            "SELECT u.unit_code || '|' || s.reason_code || '|' || s.scrapped_at FROM wip.unit_scraps s JOIN wip.units u USING (unit_id) WHERE s.txn_no = @txn", new { txn })));
        Assert.Equal("wait|9|23", await p.Sql<string>("SELECT status || '|' || step_no || '|' || qty FROM wip.lots WHERE lot_code = 'LOT-T-00001'"));
        Assert.Equal("D|23|1|0", await p.Sql<string>("SELECT run_state || '|' || qty_good || '|' || qty_ng || '|' || qty_abort FROM wip.step_results WHERE op_id = 8"));

        // every stack: 40 sheets of each pole's coil [계산 30,000/750] and the BOM separator per stack (3.0 m), all 24 including the scrapped one
        Assert.Equal(24 * 3, await p.Sql<long>("SELECT count(*) FROM wip.material_edges WHERE child_rank = 6 AND txn_no = @txn", new { txn }));
        Assert.Equal(new[] { "COIL-A-000001|24|960", "COIL-C-000001|24|960", "ML-SEPARATOR-01|24|72" }, await p.Rows<string>("""
            SELECT u.unit_code || '|' || count(*) || '|' || trim_scale(sum(e.qty)) FROM wip.material_edges e JOIN wip.units u ON u.unit_id = e.parent_id
            WHERE e.child_rank = 6 GROUP BY u.unit_code ORDER BY 1
            """));
        // the readings, judged as the equipment judged them
        Assert.Equal(24, await p.Sql<long>("SELECT count(*) FROM wip.cell_results WHERE op_id = 8 AND measured_at = 1160"));
        Assert.Equal("STACK-0000005", await p.Sql<string>("SELECT u.unit_code FROM wip.cell_results r JOIN wip.units u USING (unit_id) WHERE r.result = 'NG'"));
        Assert.Equal(-300.0, await p.Sql<double>("SELECT value_num FROM wip.cell_results r JOIN wip.units u USING (unit_id) WHERE u.unit_code = 'STACK-0000005'"));
        // the tray leaves STK-1 on the conveyor (J20): its port placement is closed
        Assert.Equal(1160L, await p.Sql<long>("""
            SELECT p.to_at FROM mcs.carrier_placements p JOIN mcs.locations l USING (location_id) JOIN wip.carriers c USING (carrier_id)
            WHERE l.location_code = 'STK-1-PORT' AND c.carrier_code = 'T-00001'
            """));

        // the same number again: the stored bytes, nothing made twice; the same number with another reading: TXN_CONFLICT (every reading is in the hash)
        Assert.Equal(json, (await p.SendAsync(r)).Json);
        Assert.Equal(24, await p.Sql<long>("SELECT count(*) FROM wip.units WHERE unit_rank = 6"));
        var changed = r with { Cells = Line1.Cells(8, Line1.All(), 5).Select(c => c.Pos == 1 ? c with { ValueNum = 101 } : c).ToList() };
        Assert.Equal(ReasonCodes.TxnConflict, Assert.Single((await p.SendAsync(changed)).Body.Reasons).Code);
    }

    [Fact]
    public async Task Coil_switch_splits_one_stack_into_two_edges()
    {
        var edges = await StackedWithCathodeSwitchAsync(new CoilSwitch("C", 9, 15));
        // stacks 1..8 take the first cathode coil only, stack 9 takes 15 sheets from the first and the other 25 from the second, stacks 10..24 the second only
        foreach (var n in Line1.All())
        {
            string[] expected = n < 9 ? ["COIL-C-000001|40"] : n == 9 ? ["COIL-C-000001|15", "COIL-C-000002|25"] : ["COIL-C-000002|40"];
            Assert.Equal(expected, edges.Where(e => e.Child == TrackOutUnits.Stack(n) && e.Parent.StartsWith("COIL-C")).Select(e => $"{e.Parent}|{e.Qty:0}").ToArray());
        }
        // the anode coil did not change: 24 edges of 40
        Assert.Equal(24, edges.Count(e => e.Parent == "COIL-A-000001" && e.Qty == 40m));
    }

    [Fact]
    public async Task Coil_switch_on_a_stack_boundary_takes_the_whole_stack_from_the_second_coil()
    {
        // 30,000 sheets = 750 stacks x 40 with no notching NG (J25): a coil often ends exactly between two stacks. Reported as SheetsFromFirst 0 (controller ruling, Task 7 fix 1).
        var edges = await StackedWithCathodeSwitchAsync(new CoilSwitch("C", 9, 0));
        foreach (var n in Line1.All())
        {
            string[] expected = n < 9 ? ["COIL-C-000001|40"] : ["COIL-C-000002|40"];
            Assert.Equal(expected, edges.Where(e => e.Child == TrackOutUnits.Stack(n) && e.Parent.StartsWith("COIL-C")).Select(e => $"{e.Parent}|{e.Qty:0}").ToArray());
        }
        Assert.DoesNotContain(edges, e => e.Qty <= 0);
        Assert.Equal(24, edges.Count(e => e.Parent == "COIL-A-000001" && e.Qty == 40m));
    }

    /// <summary>Two cathode coils and one anode coil into a new tray on STK-1, stacked with the switch; the coil → stack edges.</summary>
    static async Task<List<(string Parent, string Child, decimal Qty)>> StackedWithCathodeSwitchAsync(CoilSwitch change)
    {
        await using var p = await Line1.CreateAsync();
        await p.CoilAsync("C", 1, 100);
        await p.CoilAsync("C", 2, 120);
        await p.CoilAsync("A", 1, 140);
        await p.InOkAsync("STK-1", "LOT-T-00001", 8, 200, carrier: "T-00001", inputs: ["COIL-C-000001", "COIL-C-000002", "COIL-A-000001", "ML-SEPARATOR-01"]);
        await p.StartOkAsync("STK-1", "LOT-T-00001", 8, 201);
        await p.OutOkAsync(p.Out("STK-1", "LOT-T-00001", 8, 1160, good: 24, first: 1, cells: Line1.Cells(8, Line1.All()), switches: [change]));
        return await p.Rows<(string Parent, string Child, decimal Qty)>("""
            SELECT pu.unit_code, cu.unit_code, e.qty FROM wip.material_edges e JOIN wip.units pu ON pu.unit_id = e.parent_id JOIN wip.units cu ON cu.unit_id = e.child_id
            WHERE e.parent_rank = 5 ORDER BY 2, 1
            """);
    }

    [Fact]
    public async Task Coil_switch_beyond_the_tray_is_rejected()
    {
        // A tray of 10 stacks (a lot the seed made, J24 shape, now with unit numbers): a switch at position 12 would leave the second coil with no stack.
        await using var p = await Line1.CreateAsync();
        await p.CoilAsync("C", 1, 100);
        await p.CoilAsync("C", 2, 120);
        await p.CoilAsync("A", 1, 140);
        await p.Exec("""
            INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, carrier_id)
            SELECT 'LOT-T-SHORT', 'tray', (SELECT product_id FROM mdm.products), 1, 8, 10, 10, 0, carrier_id FROM wip.carriers WHERE carrier_code = 'T-00001'
            """);
        await p.InOkAsync("STK-1", "LOT-T-SHORT", 8, 200, inputs: ["COIL-C-000001", "COIL-C-000002", "COIL-A-000001", "ML-SEPARATOR-01"]);
        await p.StartOkAsync("STK-1", "LOT-T-SHORT", 8, 201);
        var (body, _) = await p.SendAsync(p.Out("STK-1", "LOT-T-SHORT", 8, 600, good: 10, first: 1, cells: Line1.Cells(8, Line1.All(10)), switches: [new CoilSwitch("C", 12, 20)]));

        var reason = Assert.Single(body.Reasons);
        Assert.Equal((ReasonCodes.QtyMismatch, "coil_switch_pos=12;pole=C", "coil_switch_pos<=10"), (reason.Code, reason.Observed, reason.Expected));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM wip.units WHERE unit_rank = 6"));
        Assert.Equal("R", await p.Sql<string>("SELECT run_state::text FROM wip.step_results WHERE op_id = 8"));
    }

    [Fact]
    public async Task Warehouse_track_out_cannot_drop_cells_without_readings()
    {
        // P24 carries no readings (TryValidate keeps cells off it), so an NG count there names no position: refused, or the lot would shrink with every cell still bound (INV-Q3).
        await using var p = await Line1.CreateAsync();
        await p.TrayLotAt("LOT-W1", "T-00001", 24, 24);
        await p.InOkAsync("WH-1", "LOT-W1", 24, 100, slot: 1);
        await p.StartOkAsync("WH-1", "LOT-W1", 24, 101);
        foreach (var (good, bad) in new[] { (23, 1), (0, 24) })
        {
            var reason = Assert.Single((await p.SendAsync(p.Out("WH-1", "LOT-W1", 24, 900, good, bad))).Body.Reasons);
            Assert.Equal((ReasonCodes.QtyMismatch, $"cells=none;qty_bad={bad}", "qty_bad=0"), (reason.Code, reason.Observed, reason.Expected));
        }
        Assert.Equal("R", await p.Sql<string>("SELECT run_state::text FROM wip.step_results"));
        Assert.Equal("running|24|24", await p.Sql<string>("SELECT status || '|' || step_no || '|' || qty FROM wip.lots"));
        Assert.Equal(24, await p.Sql<long>("SELECT count(*) FROM wip.carrier_bindings WHERE to_at IS NULL"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'Scrap'"));

        // all good: the tray goes on to shipping
        await p.OutOkAsync(p.Out("WH-1", "LOT-W1", 24, 900, 24));
        Assert.Equal("wait|25|24", await p.Sql<string>("SELECT status || '|' || step_no || '|' || qty FROM wip.lots"));
    }

    [Fact]
    public async Task Packaging_issues_cells_and_rebinds()
    {
        await using var p = await StackingStartedAsync();
        await p.OutOkAsync(p.Out("STK-1", "LOT-T-00001", 8, 1160, good: 23, bad: 1, first: 1, cells: Line1.Cells(8, Line1.All(), 5)));
        var bound = Line1.All().Where(x => x != 5).ToList();
        await p.RunAsync("HIPOT-1", "LOT-T-00001", 9, 1200, 23, cells: Line1.Cells(9, bound));
        await p.RunAsync("TAB-1", "LOT-T-00001", 10, 1400, 23, declare: ["ML-TAB-01"], cells: Line1.Cells(10, bound));
        await p.RunAsync("PKG-1", "LOT-T-00001", 11, 1600, 22, bad: 1, declare: ["ML-POUCH-FILM-01"], first: 1001, cells: Line1.Cells(11, bound, 7));
        var txn = await p.Sql<long>("SELECT out_txn_no FROM wip.step_results WHERE op_id = 11");

        // one cell per bound stack, numbered by tray position from FirstUnitNo, tied 1:1 to its stack
        Assert.Equal(bound.Select(pos => $"{TrackOutUnits.Stack(pos)}>{TrackOutUnits.Cell(1000 + pos)}").ToList(), await p.Rows<string>("""
            SELECT s.unit_code || '>' || c.unit_code FROM wip.cells x JOIN wip.units s ON s.unit_id = x.stack_id JOIN wip.units c ON c.unit_id = x.cell_id
            WHERE c.born_txn_no = @txn AND c.unit_rank = 7 ORDER BY c.unit_code
            """, new { txn }));
        // lineage: stack → cell (1) and pouch film → cell (BOM 0.45 m2); the tab went to every stack at P10 (BOM 2)
        Assert.Equal(new[] { "6|23|23", "1|23|10.35" }, await p.Rows<string>(
            "SELECT parent_rank || '|' || count(*) || '|' || trim_scale(sum(qty)) FROM wip.material_edges WHERE child_rank = 7 GROUP BY parent_rank ORDER BY parent_rank DESC"));
        Assert.Equal("23|46", await p.Sql<string>("""
            SELECT count(*) || '|' || trim_scale(sum(e.qty)) FROM wip.material_edges e JOIN wip.units u ON u.unit_id = e.parent_id WHERE u.unit_code = 'ML-TAB-01'
            """));
        // the stack bindings end at the Track-out and the cells take the same positions from the same second; the NG cell is scrapped, not bound
        Assert.Equal(23, await p.Sql<long>("SELECT count(*) FROM wip.carrier_bindings b JOIN wip.units u USING (unit_id) WHERE u.unit_rank = 6 AND b.to_at = 1610"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM wip.carrier_bindings b JOIN wip.units u USING (unit_id) WHERE u.unit_rank = 6 AND b.to_at IS NULL"));
        Assert.Equal(bound.Where(x => x != 7).Select(pos => $"{pos}|{TrackOutUnits.Cell(1000 + pos)}").ToList(), await p.Rows<string>("""
            SELECT b.position || '|' || u.unit_code FROM wip.carrier_bindings b JOIN wip.units u USING (unit_id) WHERE u.unit_rank = 7 AND b.to_at IS NULL AND b.from_at = 1610 ORDER BY b.position
            """));
        Assert.Equal("CELL-00001007|SEAL_LEAK", await p.Sql<string>(
            "SELECT u.unit_code || '|' || s.reason_code FROM wip.unit_scraps s JOIN wip.units u USING (unit_id) WHERE s.txn_no = @txn", new { txn }));
        Assert.Equal(23, await p.Sql<long>("SELECT count(*) FROM wip.cell_results r JOIN wip.units u USING (unit_id) WHERE r.op_id = 11 AND u.unit_rank = 7"));
        Assert.Equal("wait|12|22", await p.Sql<string>("SELECT status || '|' || step_no || '|' || qty FROM wip.lots WHERE lot_code = 'LOT-T-00001'"));
    }

    [Theory]
    [InlineData(251.0, "OK", "NG")] // above usl 250 reported OK
    [InlineData(-251.0, "OK", "NG")] // below lsl -250 reported OK (signed, two-sided since 0012)
    [InlineData(100.0, "NG", "OK")] // inside the spec reported NG
    public async Task Judgment_disagreeing_with_spec_is_rejected(double value, string reported, string judged)
    {
        await using var p = await StackingStartedAsync();
        var cells = Line1.Cells(8, Line1.All()).Select(c => c.Pos == 3 ? c with { Result = reported, ValueNum = value } : c).ToList();
        var ng = reported == "NG" ? 1 : 0;
        var r = p.Out("STK-1", "LOT-T-00001", 8, 1160, good: 24 - ng, bad: ng, first: 1, cells: cells);
        var (body, json) = await p.SendAsync(r);

        Assert.Equal(TxnDecision.Reject, body.Decision);
        var reason = Assert.Single(body.Reasons);
        Assert.Equal(ReasonCodes.JudgeMismatch, reason.Code);
        Assert.Equal("lot:LOT-T-00001", reason.Target);
        Assert.Equal($"pos=3;result={reported};value={value.ToString(CultureInfo.InvariantCulture)}", reason.Observed);
        var spec = await p.Sql<int>("SELECT spec_limit_id FROM mdm.spec_limits WHERE op_id = 8");
        Assert.Equal($"result={judged};spec_limit_id={spec};characteristic=align_mean_um;lsl=-250;usl=250", reason.Expected);

        // stored like any decision, the same bytes on a resend
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM audit.txn_log WHERE txn_id = @id AND txn_kind = 'TrackOut'", new { id = r.TxnId }));
        Assert.Equal(json, (await p.SendAsync(r)).Json);
        // and no business change: the run still running, the lot as it was, nothing made, measured, bound or moved
        Assert.Equal("R", await p.Sql<string>("SELECT run_state::text FROM wip.step_results WHERE op_id = 8"));
        Assert.Equal("running|8|24", await p.Sql<string>("SELECT status || '|' || step_no || '|' || qty FROM wip.lots WHERE lot_code = 'LOT-T-00001'"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM wip.units WHERE unit_rank = 6"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM wip.carrier_bindings"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM wip.cell_results"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM wip.unit_scraps"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM wip.material_edges WHERE child_rank = 6"));
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM mcs.carrier_placements WHERE to_at IS NULL"));
        Assert.Equal("productive", await p.Sql<string>("SELECT s.status FROM eqp.equipment_states s JOIN mdm.equipment e USING (equipment_id) WHERE e.equipment_code = 'STK-1'"));
    }

    [Fact]
    public async Task Slitting_makes_four_slit_lots()
    {
        await using var p = await Line1.CreateAsync();
        await p.RollLotAt("MR-C-000001", 3, 5, 3000);
        await p.RunAsync("SLIT-C1", "LOT-MR-C-000001", 5, 100, 3000, first: 41);
        var txn = await p.Sql<long>("SELECT out_txn_no FROM wip.step_results WHERE op_id = 5");

        // four slit rolls from FirstUnitNo with the slitter's pole, each its own roll lot waiting at P06 with the mother roll's length
        Assert.Equal(new[] { "LOT-SLIT-C-000041|SLIT-C-000041|wait|6|3000|3000", "LOT-SLIT-C-000042|SLIT-C-000042|wait|6|3000|3000",
                      "LOT-SLIT-C-000043|SLIT-C-000043|wait|6|3000|3000", "LOT-SLIT-C-000044|SLIT-C-000044|wait|6|3000|3000" }, await p.Rows<string>("""
            SELECT l.lot_code || '|' || u.unit_code || '|' || l.status || '|' || l.step_no || '|' || l.initial_qty || '|' || l.qty
            FROM wip.lots l JOIN wip.units u USING (unit_id) WHERE l.lot_kind = 'roll' AND u.unit_rank = 4 AND u.born_txn_no = @txn AND l.opened_at = 110 ORDER BY 1
            """, new { txn }));
        Assert.Equal(4, await p.Sql<long>("""
            SELECT count(*) FROM wip.material_edges e JOIN wip.units m ON m.unit_id = e.parent_id
            WHERE m.unit_code = 'MR-C-000001' AND e.parent_rank = 3 AND e.child_rank = 4 AND e.qty = 3000 AND e.txn_no = @txn AND e.occurred_at = 110
            """, new { txn }));
        // the mother roll is used up: done where it was cut
        Assert.Equal("done|5|110", await p.Sql<string>("SELECT status || '|' || step_no || '|' || closed_at FROM wip.lots WHERE lot_code = 'LOT-MR-C-000001'"));
    }

    [Fact]
    public async Task Notching_adds_strokes_under_tool_lock()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var p = await Line1.CreateAsync(";Options=-c lock_timeout=200");
        await p.RollLotAt("SLIT-C-000001", 4, 7, 3000);
        await p.InOkAsync("NOTCH-C1", "LOT-COIL-C-000001", 7, 100, tool: "DIE-C1-A", inputs: ["SLIT-C-000001"], newUnit: "COIL-C-000001");
        await p.StartOkAsync("NOTCH-C1", "LOT-COIL-C-000001", 7, 101);
        Assert.Equal(400_000L, await p.Sql<long>("SELECT strokes_used FROM eqp.tools WHERE tool_code = 'DIE-C1-A'"));

        // a Track-out naming another die than the run's is refused (CHECK_FAILED), and changes nothing
        var wrong = await p.SendAsync(p.Out("NOTCH-C1", "LOT-COIL-C-000001", 7, 6100, NewLots.CoilSheets, tool: "DIE-C1-B"));
        var reason = Assert.Single(wrong.Body.Reasons);
        Assert.Equal((ReasonCodes.CheckFailed, "tool_code=DIE-C1-B", "tool_code=DIE-C1-A"), (reason.Code, reason.Observed, reason.Expected));

        // the die row is locked (lock order 3) before its strokes change: while someone else holds it the Track-out cannot decide and leaves nothing behind
        var r = p.Out("NOTCH-C1", "LOT-COIL-C-000001", 7, 6100, NewLots.CoilSheets, tool: "DIE-C1-A");
        await using (var blocker = await p.Db.OpenAsync())
        {
            await using var tx = await blocker.BeginTransactionAsync(ct);
            await blocker.ExecuteAsync("SELECT 1 FROM eqp.tools WHERE tool_code = 'DIE-C1-A' FOR NO KEY UPDATE", transaction: tx);
            Assert.IsType<TxnOutcome.Unavailable>(await p.SendOutcomeAsync(r));
            Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM audit.txn_log WHERE txn_id = @id", new { id = r.TxnId }));
            Assert.Equal("R", await p.Sql<string>("SELECT run_state::text FROM wip.step_results WHERE op_id = 7"));
            await tx.RollbackAsync(ct);
        }
        await p.OutOkAsync(r);
        Assert.Equal(430_000L, await p.Sql<long>("SELECT strokes_used FROM eqp.tools WHERE tool_code = 'DIE-C1-A'"));

        // the slit roll became the coil (30,000 sheets); both lots are finished: the coil is consumed later as a declared input of P08
        Assert.Equal("SLIT-C-000001>COIL-C-000001|30000", await p.Sql<string>("""
            SELECT pu.unit_code || '>' || cu.unit_code || '|' || trim_scale(e.qty) FROM wip.material_edges e
            JOIN wip.units pu ON pu.unit_id = e.parent_id JOIN wip.units cu ON cu.unit_id = e.child_id WHERE e.parent_rank = 4
            """));
        Assert.Equal(new[] { "LOT-COIL-C-000001|done|6100", "LOT-SLIT-C-000001|done|6100" }, await p.Rows<string>(
            "SELECT lot_code || '|' || status || '|' || closed_at FROM wip.lots ORDER BY lot_code"));
    }

    [Fact]
    public async Task All_ng_tray_closes_lot_with_scrap_txn()
    {
        await using var p = await StackingStartedAsync();
        var r = p.Out("STK-1", "LOT-T-00001", 8, 1160, good: 0, bad: 24, first: 1, cells: Line1.Cells(8, Line1.All(), [.. Line1.All()]));
        await p.OutOkAsync(r);

        Assert.Equal("closed|8|0|1160", await p.Sql<string>("SELECT status || '|' || step_no || '|' || qty || '|' || closed_at FROM wip.lots WHERE lot_code = 'LOT-T-00001'"));
        // the lot's end has its own system Scrap transaction (SYS-{kind}-{target}), with the process-NG reason
        Assert.Equal("Scrap|SYS|SCR-NG|LOT-T-00001|1160|system", await p.Sql<string>("""
            SELECT txn_kind || '|' || source_kind || '|' || reason_code || '|' || unit_ref || '|' || factory_at || '|' || actor_role
            FROM audit.txn_log WHERE txn_id = 'SYS-Scrap-LOT-T-00001'
            """));
        Assert.Equal(24, await p.Sql<long>("SELECT count(*) FROM wip.unit_scraps WHERE reason_code = 'STK_MISALIGN'"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM wip.carrier_bindings WHERE to_at IS NULL"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM mcs.carrier_placements WHERE to_at IS NULL"));
        // the empty tray can carry the next lot
        await p.InOkAsync("STK-1", "LOT-T-00001-2", 8, 1200, carrier: "T-00001", inputs: StackInputs);
    }

    [Fact]
    public async Task Qty_balance_still_enforced()
    {
        await using var p = await Line1.CreateAsync();
        await p.RollLotAt("MR-C-000001", 3, 4, 3000);
        await p.InOkAsync("CAL-C1", "LOT-MR-C-000001", 4, 100);
        await p.StartOkAsync("CAL-C1", "LOT-MR-C-000001", 4, 101);

        // qty_in = qty_good + qty_ng + qty_abort: 2,900 + 0 + 50 is not 3,000
        var (body, _) = await p.SendAsync(p.Out("CAL-C1", "LOT-MR-C-000001", 4, 2400, 2900, abort: 50));
        var reason = Assert.Single(body.Reasons);
        Assert.Equal((ReasonCodes.QtyMismatch, "qty_good=2900;qty_bad=0;qty_abort=50", "qty_in=3000"), (reason.Code, reason.Observed, reason.Expected));
        Assert.Equal("R", await p.Sql<string>("SELECT run_state::text FROM wip.step_results"));

        // with the aborted metres counted it balances; the lot carries the good metres on
        await p.OutOkAsync(p.Out("CAL-C1", "LOT-MR-C-000001", 4, 2400, 2900, abort: 100));
        Assert.Equal("D|2900|0|100", await p.Sql<string>("SELECT run_state || '|' || qty_good || '|' || qty_ng || '|' || qty_abort FROM wip.step_results"));
        Assert.Equal("wait|5|2900", await p.Sql<string>("SELECT status || '|' || step_no || '|' || qty FROM wip.lots"));
    }

    [Fact]
    public async Task Mixer_out_records_vessel_transfer()
    {
        await using var p = await Line1.CreateAsync();
        string[] materials = ["ML-NCM-01", "ML-CB-01", "ML-PVDF-01", "ML-NMP-01"];
        await p.InOkAsync("MIX-C1", "LOT-BATCH-C-000001", 1, 100, inputs: materials, newUnit: "BATCH-C-000001");
        await p.StartOkAsync("MIX-C1", "LOT-BATCH-C-000001", 1, 101);
        InputUse[] used = [new("ML-NCM-01", 1355), new("ML-CB-01", 45), new("ML-PVDF-01", 45), new("ML-NMP-01", 1055)];
        var r = p.Out("MIX-C1", "LOT-BATCH-C-000001", 1, 14500, NewLots.SlurryBatchKg, inputs: used, toEquipment: "TANK-1");
        await p.OutOkAsync(r);
        var txn = await p.TxnNo(r.TxnId);

        // the batch goes to the tank named by the mixer: one transfer row, the clock of the P03 wait window (process-units chapter 5)
        Assert.Equal($"BATCH-C-000001|MIX-C1|TANK-1|14500|2500|{txn}", await p.Sql<string>("""
            SELECT u.unit_code || '|' || f.equipment_code || '|' || t.equipment_code || '|' || v.transferred_at || '|' || trim_scale(v.qty_kg) || '|' || v.txn_no
            FROM wip.vessel_transfers v JOIN wip.units u ON u.unit_id = v.batch_unit_id
            JOIN mdm.equipment f ON f.equipment_id = v.from_equipment_id JOIN mdm.equipment t ON t.equipment_id = v.to_equipment_id
            """));
        // the materials went into the batch in the quantities the mixer reported
        Assert.Equal(new[] { "ML-CB-01|45", "ML-NCM-01|1355", "ML-NMP-01|1055", "ML-PVDF-01|45" }, await p.Rows<string>("""
            SELECT pu.unit_code || '|' || trim_scale(e.qty) FROM wip.material_edges e JOIN wip.units pu ON pu.unit_id = e.parent_id JOIN wip.units cu ON cu.unit_id = e.child_id
            WHERE cu.unit_code = 'BATCH-C-000001' AND e.parent_rank = 1 AND e.child_rank = 2 AND e.txn_no = @txn ORDER BY 1
            """, new { txn }));
        Assert.Equal("wait|2|2500", await p.Sql<string>("SELECT status || '|' || step_no || '|' || qty FROM wip.lots WHERE lot_code = 'LOT-BATCH-C-000001'"));

        // P03 measures its wait from that transfer: 72 s minimum in line1-ci
        var early = await p.InAsync("COAT-C1", "LOT-MR-C-000001", 3, 14550, inputs: ["BATCH-C-000001", "ML-AL-FOIL-01"], newUnit: "MR-C-000001");
        Assert.Equal(ReasonCodes.MinTime, Assert.Single(early.Reasons).Code);
        await p.InOkAsync("COAT-C1", "LOT-MR-C-000001", 3, 14600, inputs: ["BATCH-C-000001", "ML-AL-FOIL-01"], newUnit: "MR-C-000001");
    }

    /// <summary>
    /// P15's end voltage on its limit (0019): a cell that ended at exactly 4.191 V (4191 counts of the 1 mV tag) is OK for the equipment and for MES (a value on a
    /// limit is OK), so the Track-out is accepted without a JUDGE_MISMATCH, the reading is stored OK with end_v 4.191 in values_extra, and INV-M7 re-judges it clean.
    /// One cell at 4.190 V is NG with FORM_V_FAULT.
    /// </summary>
    [Fact]
    public async Task Formation_end_voltage_on_its_limit_is_ok()
    {
        await using var p = await Line1.CreateAsync();
        await p.TrayLotAt("LOT-V1", "T-00001", 15, 24);
        await p.InOkAsync("RACK-01", "LOT-V1", 15, 100, slot: 1);
        await p.StartOkAsync("RACK-01", "LOT-V1", 15, 101);
        var cells = Line1.All().Select(pos => pos switch
        {
            1 => new CellReading(pos, "OK", 92, 4.191, 26.5),
            2 => new CellReading(pos, "NG", 92, 4.190, 26.5),
            _ => new CellReading(pos, "OK", 92, 4.2, 26.5),
        }).ToList();
        await p.OutOkAsync(p.Out("RACK-01", "LOT-V1", 15, 43300, 23, bad: 1, cells: cells));
        Assert.Equal("OK|4.191", await p.Sql<string>(
            "SELECT r.result || '|' || (r.values_extra ->> 'end_v') FROM wip.cell_results r JOIN wip.units u USING (unit_id) WHERE r.op_id = 15 AND u.unit_code = 'LOT-V1-C1'"));
        Assert.Equal("NG|FORM_V_FAULT", await p.Sql<string>(
            "SELECT r.result || '|' || s.reason_code FROM wip.cell_results r JOIN wip.units u USING (unit_id) JOIN wip.unit_scraps s USING (unit_id) WHERE r.op_id = 15 AND u.unit_code = 'LOT-V1-C2'"));
        Assert.Equal(0, await p.Sql<long>("SELECT violations FROM ops.run_invariants() WHERE invariant_id = 'INV-M7'"));
    }

    [Fact]
    public async Task Rack_stays_productive_while_a_slot_runs()
    {
        await using var p = await Line1.CreateAsync();
        await p.TrayLotAt("LOT-R1", "T-00001", 15, 24);
        await p.TrayLotAt("LOT-R2", "T-00002", 15, 24);
        await p.InOkAsync("RACK-01", "LOT-R1", 15, 100, slot: 1);
        await p.InOkAsync("RACK-01", "LOT-R2", 15, 110, slot: 2);
        await p.StartOkAsync("RACK-01", "LOT-R1", 15, 101);
        await p.StartOkAsync("RACK-01", "LOT-R2", 15, 111);
        const string Events = "SELECT count(*) FROM eqp.state_events s JOIN mdm.equipment e USING (equipment_id) WHERE e.equipment_code = 'RACK-01'";
        const string Status = "SELECT s.status || '|' || s.since_at FROM eqp.equipment_states s JOIN mdm.equipment e USING (equipment_id) WHERE e.equipment_code = 'RACK-01'";
        // the first Start made the rack productive (one state change, one event); the second found it productive already
        Assert.Equal("productive|101", await p.Sql<string>(Status));
        Assert.Equal(1, await p.Sql<long>(Events));

        // one slot finishes while the other still runs: the rack stays productive and no state event is written
        var first = p.Out("RACK-01", "LOT-R1", 15, 43300, 24, cells: Line1.Cells(15, Line1.All()));
        await p.OutOkAsync(first);
        Assert.Equal("productive|101", await p.Sql<string>(Status));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM eqp.state_events WHERE txn_no = @t", new { t = await p.TxnNo(first.TxnId) }));
        Assert.Equal(1, await p.Sql<long>(Events));

        // the last one finishes: standby, one more event, from this Track-out
        var last = p.Out("RACK-01", "LOT-R2", 15, 43310, 24, cells: Line1.Cells(15, Line1.All()));
        await p.OutOkAsync(last);
        Assert.Equal("standby|43310", await p.Sql<string>(Status));
        Assert.Equal($"standby|43310|{await p.TxnNo(last.TxnId)}", await p.Sql<string>(
            "SELECT s.status || '|' || s.at || '|' || s.txn_no FROM eqp.state_events s JOIN mdm.equipment e USING (equipment_id) WHERE e.equipment_code = 'RACK-01' ORDER BY s.event_id DESC LIMIT 1"));
        Assert.Equal(2, await p.Sql<long>(Events));
    }

    [Fact]
    public async Task Port_placement_stays_for_crane_pickup()
    {
        await using var p = await StackingStartedAsync();
        await p.OutOkAsync(p.Out("STK-1", "LOT-T-00001", 8, 1160, good: 24, first: 1, cells: Line1.Cells(8, Line1.All())));
        await p.RunAsync("HIPOT-1", "LOT-T-00001", 9, 1200, 24, cells: Line1.Cells(9, Line1.All()));
        await p.RunAsync("TAB-1", "LOT-T-00001", 10, 1400, 24, declare: ["ML-TAB-01"], cells: Line1.Cells(10, Line1.All()));
        const string Port = """
            SELECT coalesce(p.to_at::text, 'open') FROM mcs.carrier_placements p JOIN mcs.locations l USING (location_id) JOIN wip.carriers c USING (carrier_id)
            WHERE l.location_code = @port AND c.carrier_code = 'T-00001'
            """;

        // P11: the conveyor takes the tray on to filling, so the packaging port is free again
        await p.InOkAsync("PKG-1", "LOT-T-00001", 11, 1600, inputs: ["ML-POUCH-FILM-01"]);
        Assert.Equal("open", await p.Sql<string>(Port, new { port = "PKG-1-PORT" }));
        await p.StartOkAsync("PKG-1", "LOT-T-00001", 11, 1601);
        await p.OutOkAsync(p.Out("PKG-1", "LOT-T-00001", 11, 1610, 24, first: 1, cells: Line1.Cells(11, Line1.All())));
        Assert.Equal("1610", await p.Sql<string>(Port, new { port = "PKG-1-PORT" }));

        // P12: a crane takes the tray to pre-aging, so the tray stays on the filling port until the crane's MoveDone closes it (J34)
        await p.RunAsync("FILL-1", "LOT-T-00001", 12, 1700, 24, declare: ["ML-ELECTROLYTE-01"], cells: Line1.Cells(12, Line1.All()));
        Assert.Equal("open", await p.Sql<string>(Port, new { port = "FILL-1-PORT" }));
        Assert.Equal(24, await p.Sql<long>("""
            SELECT count(*) FROM wip.material_edges e JOIN wip.units u ON u.unit_id = e.parent_id WHERE u.unit_code = 'ML-ELECTROLYTE-01' AND e.child_rank = 7 AND e.qty = 0.2
            """));
    }

    [Fact]
    public async Task One_tray_through_every_step_leaves_invariants_clean()
    {
        await using var p = await StackingStartedAsync();
        var bound = Line1.All().ToList();
        List<int> Without(int pos) { bound.Remove(pos); return bound; }

        // P08 .. P24 with the line1-ci wait windows (P14 1,296 s after P12 since P2 Task 8, P17 864 s after P15, P20 144 s after P19, P22 6,048 s after P20).
        // NG on the way: a stack at P08 (position 5), a cell at P15 (position 7), a cell at P22 (position 9, OCV2 out of range: the tester's NG, OCV_RANGE).
        await p.OutOkAsync(p.Out("STK-1", "LOT-T-00001", 8, 1160, good: 23, bad: 1, first: 1, cells: Line1.Cells(8, Line1.All(), 5)));
        Without(5);
        await p.RunAsync("HIPOT-1", "LOT-T-00001", 9, 1200, 23, cells: Line1.Cells(9, bound));
        await p.RunAsync("TAB-1", "LOT-T-00001", 10, 1300, 23, declare: ["ML-TAB-01"], cells: Line1.Cells(10, bound));
        await p.RunAsync("PKG-1", "LOT-T-00001", 11, 1400, 23, declare: ["ML-POUCH-FILM-01"], first: 1, cells: Line1.Cells(11, bound));
        await p.RunAsync("FILL-1", "LOT-T-00001", 12, 1500, 23, declare: ["ML-ELECTROLYTE-01"], cells: Line1.Cells(12, bound));
        await p.RunAsync("AGE-PRE", "LOT-T-00001", 13, 1600, 23, slot: 1);
        await p.RunAsync("RACK-01", "LOT-T-00001", 14, 2900, 23, slot: 3, cells: Line1.Cells(14, bound));
        await p.RunAsync("RACK-01", "LOT-T-00001", 15, 3000, 22, bad: 1, slot: 3, cells: Line1.Cells(15, bound, 7));
        Without(7);
        await p.RunAsync("AGE-HT", "LOT-T-00001", 16, 3100, 22, slot: 1);
        await p.RunAsync("DEG-1", "LOT-T-00001", 17, 4000, 22, cells: Line1.Cells(17, bound));
        await p.RunAsync("RACK-02", "LOT-T-00001", 18, 4100, 22, slot: 1, cells: Line1.Cells(18, bound));
        await p.RunAsync("RACK-02", "LOT-T-00001", 19, 4200, 22, slot: 1, cells: Line1.Cells(19, bound));
        await p.RunAsync("OCV-1", "LOT-T-00001", 20, 4400, 22, cells: Line1.Cells(20, bound));
        await p.RunAsync("AGE-RT", "LOT-T-00001", 21, 4500, 22, slot: 1);
        await p.RunAsync("OCV-1", "LOT-T-00001", 22, 10500, 21, bad: 1, cells: Line1.Cells(22, bound, 9));
        Without(9);
        await p.RunAsync("FIN-1", "LOT-T-00001", 23, 10600, 21, cells: Line1.Cells(23, bound));
        await p.RunAsync("WH-1", "LOT-T-00001", 24, 10700, 21, slot: 1);

        Assert.Equal("wait|25|21", await p.Sql<string>("SELECT status || '|' || step_no || '|' || qty FROM wip.lots WHERE lot_code = 'LOT-T-00001'"));
        Assert.Equal(bound.Select(pos => TrackOutUnits.Cell(pos)).ToList(), await p.Rows<string>(
            "SELECT u.unit_code FROM wip.carrier_bindings b JOIN wip.units u USING (unit_id) WHERE b.to_at IS NULL ORDER BY b.position"));
        Assert.Equal(new[] { "CELL-00000007|FORM_V_FAULT", "CELL-00000009|OCV_RANGE", "STACK-0000005|STK_MISALIGN" }, await p.Rows<string>(
            "SELECT u.unit_code || '|' || s.reason_code FROM wip.unit_scraps s JOIN wip.units u USING (unit_id) ORDER BY 1"));
        // every equipment that ran is standing by again
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM eqp.equipment_states WHERE status <> 'standby'"));

        await AssertInvariantsClean(p);
    }

    [Fact]
    public async Task Electrode_chain_P01_to_P07_leaves_invariants_clean()
    {
        await using var p = await Line1.CreateAsync();
        // P01 mixing into a tank, P03 coating from the batch and the foil, P04 calendering, P05 slitting into four, P06 vacuum drying one slit roll, P07 notching it
        await p.RunAsync("MIX-C1", "LOT-BATCH-C-000001", 1, 100, NewLots.SlurryBatchKg, declare: ["ML-NCM-01", "ML-PVDF-01", "ML-NMP-01"], newUnit: "BATCH-C-000001",
            inputs: [new("ML-NCM-01", 1400), new("ML-PVDF-01", 50), new("ML-NMP-01", 1050)], toEquipment: "TANK-2");
        await p.RunAsync("COAT-C1", "LOT-MR-C-000001", 3, 300, NewLots.MotherRollM, declare: ["BATCH-C-000001", "ML-AL-FOIL-01"], newUnit: "MR-C-000001",
            inputs: [new("BATCH-C-000001", 2500), new("ML-AL-FOIL-01", 3000)]);
        Assert.Equal("done", await p.Sql<string>("SELECT status FROM wip.lots WHERE lot_code = 'LOT-BATCH-C-000001'"));
        Assert.Equal(new[] { "BATCH-C-000001|2|2500", "ML-AL-FOIL-01|1|3000" }, await p.Rows<string>("""
            SELECT pu.unit_code || '|' || e.parent_rank || '|' || trim_scale(e.qty) FROM wip.material_edges e JOIN wip.units pu ON pu.unit_id = e.parent_id
            JOIN wip.units cu ON cu.unit_id = e.child_id WHERE cu.unit_code = 'MR-C-000001' ORDER BY 1
            """));
        Assert.Equal("wait|4", await p.Sql<string>("SELECT status || '|' || step_no FROM wip.lots WHERE lot_code = 'LOT-MR-C-000001'"));
        await p.RunAsync("CAL-C1", "LOT-MR-C-000001", 4, 400, 3000);
        Assert.Equal("wait|5", await p.Sql<string>("SELECT status || '|' || step_no FROM wip.lots WHERE lot_code = 'LOT-MR-C-000001'"));
        await p.RunAsync("SLIT-C1", "LOT-MR-C-000001", 5, 500, 3000, first: 1);
        await p.RunAsync("VD-1", "LOT-SLIT-C-000001", 6, 600, 3000, slot: 4, group: "DRY-000003");
        Assert.Equal("wait|7|3", await p.Sql<string>("""
            SELECT l.status || '|' || l.step_no || '|' || s.run_group_id FROM wip.lots l JOIN wip.step_results s USING (lot_id) WHERE l.lot_code = 'LOT-SLIT-C-000001' AND s.op_id = 6
            """));
        await p.RunAsync("NOTCH-C1", "LOT-COIL-C-000001", 7, 700, NewLots.CoilSheets, tool: "DIE-C1-A", declare: ["SLIT-C-000001"], newUnit: "COIL-C-000001");
        Assert.Equal(new[] { "LOT-SLIT-C-000002|wait|6", "LOT-SLIT-C-000003|wait|6", "LOT-SLIT-C-000004|wait|6" }, await p.Rows<string>(
            "SELECT lot_code || '|' || status || '|' || step_no FROM wip.lots WHERE closed_at IS NULL ORDER BY 1"));
        // the coil traces back to the materials through slit roll, mother roll and batch
        Assert.Equal(new[] { "BATCH-C-000001", "ML-AL-FOIL-01", "ML-NCM-01", "ML-NMP-01", "ML-PVDF-01", "MR-C-000001", "SLIT-C-000001" }, await p.Rows<string>("""
            WITH RECURSIVE up(id) AS (SELECT unit_id FROM wip.units WHERE unit_code = 'COIL-C-000001'
                                      UNION SELECT e.parent_id FROM wip.material_edges e JOIN up ON e.child_id = up.id)
            SELECT u.unit_code FROM up JOIN wip.units u ON u.unit_id = up.id WHERE u.unit_code <> 'COIL-C-000001' ORDER BY 1
            """));
        await AssertInvariantsClean(p);
    }

    /// <summary>
    /// P11 judges three cell slots: temperature on the cell value, pressure and time on extras 1 and 2, each with its own spec row and all with SEAL_LEAK.
    /// A cell in spec on temperature but at 0.45 MPa (window 0.5~1.0) is NG for the equipment and for MES, and scrapped as SEAL_LEAK; its readings are stored
    /// under their names.
    /// </summary>
    [Fact]
    public async Task Seal_pressure_out_of_window_is_seal_leak()
    {
        await using var p = await StackingStartedAsync();
        await p.OutOkAsync(p.Out("STK-1", "LOT-T-00001", 8, 1160, good: 24, first: 1, cells: Line1.Cells(8, Line1.All())));
        await p.RunAsync("HIPOT-1", "LOT-T-00001", 9, 1200, 24, cells: Line1.Cells(9, Line1.All()));
        await p.RunAsync("TAB-1", "LOT-T-00001", 10, 1400, 24, declare: ["ML-TAB-01"], cells: Line1.Cells(10, Line1.All()));
        var answer = await p.InAsync("PKG-1", "LOT-T-00001", 11, 1600, inputs: ["ML-POUCH-FILM-01"]);
        Assert.Equal(["seal_temp_c", "seal_pressure_mpa", "seal_time_s"], answer.Limits!.Select(l => l.Characteristic));
        Assert.Equal([0, 1, 2], answer.Limits!.Select(l => l.Slot));
        await p.StartOkAsync("PKG-1", "LOT-T-00001", 11, 1601);
        var cells = Line1.Cells(11, Line1.All()).Select(c => c.Pos == 7 ? c with { Result = "NG", Extra1 = 0.45 } : c).ToList();
        await p.OutOkAsync(p.Out("PKG-1", "LOT-T-00001", 11, 1610, 23, bad: 1, first: 1, cells: cells));
        Assert.Equal("CELL-00000007|SEAL_LEAK", await p.Sql<string>("SELECT u.unit_code || '|' || s.reason_code FROM wip.unit_scraps s JOIN wip.units u USING (unit_id)"));
        Assert.Equal("190|0.45|3", await p.Sql<string>("""
            SELECT r.value_num || '|' || (r.values_extra ->> 'seal_pressure_mpa') || '|' || (r.values_extra ->> 'seal_time_s')
            FROM wip.cell_results r JOIN wip.units u USING (unit_id) WHERE r.op_id = 11 AND u.unit_code = 'CELL-00000007'
            """));
        // the equipment calling it OK would be a JUDGE_MISMATCH: MES judges the extra slot itself
        Assert.Equal(0, await p.Sql<long>("SELECT violations FROM ops.run_invariants() WHERE invariant_id = 'INV-M7'"));
    }

    /// <summary>
    /// P23 Track-out grades every OK cell from mdm.grade_bins valid at the run's Track-in (report item 3): the unit's latest P18 discharge, and P22's ACIR and K
    /// (values_extra acir_mohm, k_value, stored since Task 7). Bins of the seed [가정]: A ≥ 80 Ah (ACIR ≤ 0.55 mOhm, K ≤ 0.60 mV/day), B ≥ 79 Ah, else C. The bin row
    /// is stored beside the grade. Fails closed: a cell with no P18 discharge gets grade_withheld = no_discharge, one with no P22 ACIR no_acir, no grade. An NG cell
    /// has neither. The trace answer shows the grade on the P23 line. (In line1-ci K is about 100 times its line 1 value, so a full-route test may assert only
    /// A|B|C; this one sets the inputs itself.)
    /// </summary>
    [Fact]
    public async Task P23_ok_cells_get_a_grade_and_ng_cells_none()
    {
        await using var p = await Line1.CreateAsync();
        await p.TrayLotAt("LOT-F1", "T-00001", 23, 6);
        await using (var c = await p.Db.OpenAsync())
        {
            // a finished P18 run of the lot (the readings need a run to belong to; A → R → D as the transition table allows) and its discharge readings, as the
            // P18 Track-out would have stored them
            Task<long> Txn(string kind, long at) => c.ExecuteScalarAsync<long>("""
                INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at)
                VALUES ('SYS-T-' || @kind || '-F1-' || @at, @kind, 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'test', 'system', @at) RETURNING txn_no
                """, new { kind, at });
            async Task<long> DoneRun(int op, string equipment, long at)
            {
                var run = await c.ExecuteScalarAsync<long>("""
                    INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, qty_in, in_txn_no, track_in_at)
                    SELECT (SELECT lot_id FROM wip.lots WHERE lot_code = 'LOT-F1'), @op, (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = @equipment),
                           (SELECT recipe_id FROM mdm.recipes WHERE op_id = @op AND valid_to IS NULL), 5, @txn, @at
                    RETURNING run_id
                    """, new { op = (short)op, equipment, at, txn = await Txn("TrackIn", at) });
                await c.ExecuteAsync("UPDATE wip.step_results SET run_state = 'R', started_at = @at, start_txn_no = @t WHERE run_id = @run",
                    new { run, at = at + 1, t = await Txn("Start", at + 1) });
                await c.ExecuteAsync("UPDATE wip.step_results SET run_state = 'D', track_out_at = @at, qty_good = 5, qty_ng = 0, out_txn_no = @t WHERE run_id = @run",
                    new { run, at = at + 10, t = await Txn("TrackOut", at + 10) });
                return run;
            }
            var run18 = await DoneRun(18, "RACK-02", 50);
            await c.ExecuteAsync("""
                INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num)
                SELECT 60, @run, u.unit_id, 18, 'OK', v.ah FROM (VALUES ('LOT-F1-C1', 80.5), ('LOT-F1-C2', 79.2), ('LOT-F1-C3', 78.5), ('LOT-F1-C4', 81.0), ('LOT-F1-C6', 81.0)) v(code, ah)
                JOIN wip.units u ON u.unit_code = v.code
                """, new { run = run18 });
            // P22 as its Track-out stores it: ACIR (the tester's slot 1) and K (MES); position 6 has a reading without ACIR
            var run22 = await DoneRun(22, "OCV-1", 70);
            await c.ExecuteAsync("""
                INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num, values_extra)
                SELECT 80, @run, u.unit_id, 22, 'OK', 3.477, v.extra::jsonb FROM (VALUES ('LOT-F1-C1', '{"acir_mohm": 0.5, "k_value": 0.4}'), ('LOT-F1-C2', '{"acir_mohm": 0.5, "k_value": 0.4}'),
                    ('LOT-F1-C3', '{"acir_mohm": 0.5, "k_value": 0.4}'), ('LOT-F1-C4', '{"acir_mohm": 0.5, "k_value": 0.4}'), ('LOT-F1-C5', '{"acir_mohm": 0.5, "k_value": 0.4}'),
                    ('LOT-F1-C6', '{"k_value": 0.4}')) v(code, extra)
                JOIN wip.units u ON u.unit_code = v.code
                """, new { run = run22 });
        }
        // position 4 is NG (visual code 2, DENT..TAB_DAMAGE [가정]); position 5 has no P18 reading, position 6 no P22 ACIR: their grades are withheld, not given
        await p.RunAsync("FIN-1", "LOT-F1", 23, 100, 5, bad: 1, cells: Line1.Cells(23, Line1.All(6), 4));
        var grades = await p.Rows<(string Code, string? Grade, string? Withheld)>("""
            SELECT u.unit_code, r.values_extra ->> 'grade', r.values_extra ->> 'grade_withheld' FROM wip.cell_results r JOIN wip.units u USING (unit_id) WHERE r.op_id = 23 ORDER BY u.unit_code
            """);
        Assert.All(grades.Where(g => g.Code is not ("LOT-F1-C4" or "LOT-F1-C5" or "LOT-F1-C6")), g => Assert.Contains(g.Grade, new[] { "A", "B", "C" }));
        Assert.Equal([("LOT-F1-C1", "A", null), ("LOT-F1-C2", "B", null), ("LOT-F1-C3", "C", null), ("LOT-F1-C4", null, null), ("LOT-F1-C5", (string?)null, "no_discharge"),
            ("LOT-F1-C6", null, "no_acir")], grades);
        // each grade names the bin row it came from; a withheld or NG cell names none
        Assert.Equal(["A|A", "B|B", "C|C"], await p.Rows<string>("""
            SELECT r.values_extra ->> 'grade' || '|' || g.grade FROM wip.cell_results r JOIN mdm.grade_bins g ON g.grade_bin_id = (r.values_extra ->> 'grade_bin_id')::int
            WHERE r.op_id = 23 ORDER BY 1
            """));
        Assert.Equal(3, await p.Sql<long>("SELECT count(*) FROM wip.cell_results WHERE op_id = 23 AND values_extra ? 'grade_bin_id'"));
        // the recorded extras stay beside the grade
        Assert.Equal("11|1050|A", await p.Sql<string>("""
            SELECT (r.values_extra ->> 'thickness_mm') || '|' || (r.values_extra ->> 'weight_g') || '|' || (r.values_extra ->> 'grade')
            FROM wip.cell_results r JOIN wip.units u USING (unit_id) WHERE r.op_id = 23 AND u.unit_code = 'LOT-F1-C1'
            """));
        Assert.Equal("FINAL_VIS", await p.Sql<string>("SELECT reason_code FROM wip.unit_scraps"));
        // the trace page's measurement lines: the grade on the P23 cell-value line only
        await using var r = await p.Db.OpenAsync();
        var lines = (await r.QueryAsync<ProvingLine.Contracts.TraceMeasure>(Plant.Api.Ops.OpsEndpoints.TraceMeasuresSql, new { cell = "LOT-F1-C2" })).ToList();
        Assert.Equal([("vis_ng_code", "B"), ("thickness_mm", null), ("weight_g", null)], lines.Where(m => m.OpCode == "P23").Select(m => (m.Characteristic, m.Grade)));
    }

    // ───────────── P22: the tester judges the OCV2 range, MES the drop ─────────────

    /// <summary>
    /// A tray lot of n cells at P19, run through P19, P20 (OCV1 3.48 V, at 300..310) and P21 with the line1-ci windows (P20 144 s after P19), and Track-in and
    /// Start at P22 at 6400 (6048 s after P20): what a P22 Track-out needs. bindExtra binds one more cell at position n + 1 after P20 (no OCV1 of its own).
    /// </summary>
    static async Task<Line1> AtOcv2Async(int n = 24, bool bindExtra = false)
    {
        var p = await Line1.CreateAsync();
        await p.TrayLotAt("LOT-O1", "T-00001", 19, n);
        await p.RunAsync("RACK-02", "LOT-O1", 19, 100, n, slot: 1, cells: Line1.Cells(19, Line1.All(n)));
        await p.RunAsync("OCV-1", "LOT-O1", 20, 300, n, cells: Line1.Cells(20, Line1.All(n)));
        if (bindExtra)
            await p.Exec("""
                WITH u AS (INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES ('LOT-O1-C' || @pos, 7, 0) RETURNING unit_id)
                INSERT INTO wip.carrier_bindings (carrier_id, position, unit_id, from_at) SELECT (SELECT carrier_id FROM wip.carriers WHERE carrier_code = 'T-00001'), @pos, unit_id, 320 FROM u;
                UPDATE wip.lots SET qty = qty + 1 WHERE lot_code = 'LOT-O1';
                """, new { pos = (short)(n + 1) });
        var m = bindExtra ? n + 1 : n;
        await p.RunAsync("AGE-RT", "LOT-O1", 21, 400, m, slot: 1);
        await p.InOkAsync("OCV-1", "LOT-O1", 22, 6400);
        await p.StartOkAsync("OCV-1", "LOT-O1", 22, 6401);
        return p;
    }

    /// <summary>P22 readings of positions 1..n, OK at 3.477 V (drop 3.0 mV) with ACIR 0.5 mOhm and T2 25 degC, except the given OCV2 values (equipment result OK).</summary>
    static List<CellReading> Ocv2Cells(int n, params (int Pos, double Ocv2)[] other) =>
        [.. Line1.Cells(22, Line1.All(n)).Select(c => other.FirstOrDefault(o => o.Pos == c.Pos) is { Pos: > 0 } o ? c with { ValueNum = o.Ocv2 } : c)];

    /// <summary>
    /// The tester judges only the OCV2 range (3.40~3.70 V), so it calls a cell whose drop is 6.0 mV (3.0 mV over the tray median, limit 2.4 mV) OK; MES judges the
    /// drop and makes it NG: result NG, values_extra.mes_ng true with the drop, median, K (mV/day) and K limit, scrapped as OCV_NG, out of the tray and the lot,
    /// while step_results keeps the tester's quantities (qty_ng 0, INV-Q1) and every invariant holds.
    /// </summary>
    [Fact]
    public async Task P22_equipment_ok_mes_ng_cell_is_scrapped_as_ocv_ng()
    {
        await using var p = await AtOcv2Async();
        await p.OutOkAsync(p.Out("OCV-1", "LOT-O1", 22, 6410, good: 24, cells: Ocv2Cells(24, (6, 3.474))));
        var row = await p.Rows<(string Result, string? MesNg, double? Drop, double? Median, double? K, double? KLimit, double? Dt, double? Acir, double? T)>("""
            SELECT r.result, r.values_extra ->> 'mes_ng', (r.values_extra ->> 'ocv_drop_v')::float8, (r.values_extra ->> 'median_drop_v')::float8,
                   (r.values_extra ->> 'k_value')::float8, (r.values_extra ->> 'k_limit_mv_per_day')::float8, (r.values_extra ->> 'dt_days')::float8,
                   (r.values_extra ->> 'acir_mohm')::float8, (r.values_extra ->> 't_c')::float8
            FROM wip.cell_results r JOIN wip.units u USING (unit_id) WHERE r.op_id = 22 AND u.unit_code = 'LOT-O1-C6'
            """);
        var v = Assert.Single(row);
        var dt = (6410 - 310) / 86400.0;
        Assert.Equal(("NG", "true"), (v.Result, v.MesNg));
        Assert.Equal(3.48 - 3.474, v.Drop!.Value, 12);
        Assert.Equal(3.48 - 3.477, v.Median!.Value, 12);
        Assert.Equal(dt, v.Dt!.Value, 12);
        Assert.Equal((3.48 - 3.474) * 1000 / dt, v.K!.Value, 9);
        Assert.Equal((3.48 - 3.477 + 0.0024) * 1000 / dt, v.KLimit!.Value, 9);
        Assert.Equal((0.5, 25.0), (v.Acir!.Value, v.T!.Value));
        // the other cells: OK, mes_ng false, K stored for the grade
        Assert.Equal(23, await p.Sql<long>("SELECT count(*) FROM wip.cell_results WHERE op_id = 22 AND result = 'OK' AND values_extra ->> 'mes_ng' = 'false' AND values_extra ? 'k_value'"));
        Assert.Equal("LOT-O1-C6|OCV_NG", await p.Sql<string>("SELECT u.unit_code || '|' || s.reason_code FROM wip.unit_scraps s JOIN wip.units u USING (unit_id)"));
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM wip.carrier_bindings b JOIN wip.units u USING (unit_id) WHERE u.unit_code = 'LOT-O1-C6' AND b.to_at = 6410"));
        Assert.Equal("wait|23", await p.Sql<string>("SELECT status || '|' || qty FROM wip.lots WHERE lot_code = 'LOT-O1'"));
        Assert.Equal("24|0", await p.Sql<string>("SELECT qty_good || '|' || qty_ng FROM wip.step_results WHERE op_id = 22"));
        await AssertInvariantsClean(p);
    }

    /// <summary>An OCV2 outside 3.40~3.70 V is the tester's NG, scrapped as OCV_RANGE (not OCV_NG, though its drop is NG too); mes_ng stays false (not MES alone).</summary>
    [Fact]
    public async Task P22_out_of_range_is_ocv_range()
    {
        await using var p = await AtOcv2Async();
        var answer = await p.Rows<string>("SELECT response_json::text FROM audit.txn_log WHERE txn_kind = 'TrackIn' AND txn_id LIKE 'OCV-1:%' ORDER BY txn_no DESC LIMIT 1");
        Assert.Contains("\"ocv2_v\"", answer[0]);
        Assert.DoesNotContain("ocv_drop_v", answer[0]); // MES judges the drop: the answer carries only the tester's range
        var cells = Ocv2Cells(24).Select(c => c.Pos == 4 ? c with { Result = "NG", ValueNum = Line1.Values(22).Ng } : c).ToList();
        await p.OutOkAsync(p.Out("OCV-1", "LOT-O1", 22, 6410, good: 23, bad: 1, cells: cells));
        Assert.Equal("LOT-O1-C4|OCV_RANGE", await p.Sql<string>("SELECT u.unit_code || '|' || s.reason_code FROM wip.unit_scraps s JOIN wip.units u USING (unit_id)"));
        Assert.Equal("NG|false", await p.Sql<string>("""
            SELECT r.result || '|' || (r.values_extra ->> 'mes_ng') FROM wip.cell_results r JOIN wip.units u USING (unit_id) WHERE r.op_id = 22 AND u.unit_code = 'LOT-O1-C4'
            """));
        Assert.Equal("wait|23", await p.Sql<string>("SELECT status || '|' || qty FROM wip.lots WHERE lot_code = 'LOT-O1'"));
        await AssertInvariantsClean(p);
    }

    /// <summary>The tester no longer judges the drop: a cell inside the range it calls NG (as the old tester did on a 6 mV drop) is a JUDGE_MISMATCH.</summary>
    [Fact]
    public async Task Equipment_judging_the_drop_is_a_mismatch()
    {
        await using var p = await AtOcv2Async();
        var cells = Ocv2Cells(24, (6, 3.474)).Select(c => c.Pos == 6 ? c with { Result = "NG" } : c).ToList();
        var (body, _) = await p.SendAsync(p.Out("OCV-1", "LOT-O1", 22, 6410, good: 23, bad: 1, cells: cells));
        Assert.Equal(TxnDecision.Reject, body.Decision);
        Assert.Contains(body.Reasons, r => r.Code == ReasonCodes.JudgeMismatch && r.Observed.StartsWith("pos=6;result=NG", StringComparison.Ordinal));
    }

    /// <summary>
    /// Review Focus 3: a bound cell with no P20 reading. The tester judged its range only, so the Track-out is accepted; MES makes that cell NG (OCV_NG,
    /// no_ocv1 true, no drop, no K), and the other cells are judged without it.
    /// </summary>
    [Fact]
    public async Task P22_cell_without_ocv1_is_mes_ng_and_the_track_out_is_accepted()
    {
        await using var p = await AtOcv2Async(23, bindExtra: true);
        await p.OutOkAsync(p.Out("OCV-1", "LOT-O1", 22, 6410, good: 24, cells: Ocv2Cells(24)));
        Assert.Equal("NG|true|true|null|null", await p.Sql<string>("""
            SELECT r.result || '|' || (r.values_extra ->> 'mes_ng') || '|' || (r.values_extra ->> 'no_ocv1') || '|' || (r.values_extra -> 'ocv_drop_v')::text || '|' || (r.values_extra -> 'k_value')::text
            FROM wip.cell_results r JOIN wip.units u USING (unit_id) WHERE r.op_id = 22 AND u.unit_code = 'LOT-O1-C24'
            """));
        Assert.Equal("LOT-O1-C24|OCV_NG", await p.Sql<string>("SELECT u.unit_code || '|' || s.reason_code FROM wip.unit_scraps s JOIN wip.units u USING (unit_id)"));
        Assert.Equal(23, await p.Sql<long>("SELECT count(*) FROM wip.cell_results WHERE op_id = 22 AND result = 'OK' AND NOT values_extra ? 'no_ocv1'"));
        await AssertInvariantsClean(p);
    }

    /// <summary>
    /// Carry note N13: a bound cell with no OCV2 value. With the OCV2 range record-only (no ocv2_v row) CellJudge lets a reading without slot 0 through; MES cannot
    /// judge its drop, so the cell is MES NG (OCV_NG, no_ocv2 true, no drop, no K) instead of passing unjudged, and INV-M7 stays clean.
    /// </summary>
    [Fact]
    public async Task P22_cell_without_ocv2_is_mes_ng()
    {
        await using var p = await AtOcv2Async();
        await CloseOcv2RangeAsync(p);
        var cells = Ocv2Cells(24).Select(c => c.Pos == 5 ? c with { ValueNum = null } : c).ToList();
        await p.OutOkAsync(p.Out("OCV-1", "LOT-O1", 22, 6410, good: 24, cells: cells));
        Assert.Equal("NG|true|true|null|null", await p.Sql<string>("""
            SELECT r.result || '|' || (r.values_extra ->> 'mes_ng') || '|' || (r.values_extra ->> 'no_ocv2') || '|' || (r.values_extra -> 'ocv_drop_v')::text || '|' || (r.values_extra -> 'k_value')::text
            FROM wip.cell_results r JOIN wip.units u USING (unit_id) WHERE r.op_id = 22 AND u.unit_code = 'LOT-O1-C5'
            """));
        Assert.Equal("LOT-O1-C5|OCV_NG", await p.Sql<string>("SELECT u.unit_code || '|' || s.reason_code FROM wip.unit_scraps s JOIN wip.units u USING (unit_id)"));
        Assert.Equal(23, await p.Sql<long>("SELECT count(*) FROM wip.cell_results WHERE op_id = 22 AND result = 'OK' AND NOT values_extra ? 'no_ocv2'"));
        Assert.Equal("wait|23", await p.Sql<string>("SELECT status || '|' || qty FROM wip.lots WHERE lot_code = 'LOT-O1'"));
        await AssertInvariantsClean(p);
    }

    /// <summary>
    /// Carry note N13, review fix: a record-only OCV2 tester that sends no readings at all. Every bound cell is MES NG (OCV_NG), and each still gets a P22 row
    /// (value null, result NG, no_ocv2 true) so its trace shows why it left; the lot closes and the invariants hold.
    /// </summary>
    [Fact]
    public async Task P22_without_readings_writes_a_no_ocv2_row_per_cell()
    {
        await using var p = await AtOcv2Async();
        await CloseOcv2RangeAsync(p);
        await p.OutOkAsync(p.Out("OCV-1", "LOT-O1", 22, 6410, good: 24, cells: null));
        Assert.Equal(24, await p.Sql<long>("""
            SELECT count(*) FROM wip.cell_results WHERE op_id = 22 AND result = 'NG' AND value_num IS NULL AND values_extra ->> 'no_ocv2' = 'true' AND values_extra ->> 'mes_ng' = 'true'
            """));
        Assert.Equal(24, await p.Sql<long>("SELECT count(*) FROM wip.unit_scraps WHERE reason_code = 'OCV_NG'"));
        Assert.Equal("closed|0", await p.Sql<string>("SELECT status || '|' || qty FROM wip.lots WHERE lot_code = 'LOT-O1'"));
        await AssertInvariantsClean(p);
    }

    /// <summary>The OCV2 range turns record-only: its row closes (an approved change effective at 1000) before the P22 Track-in at 6400 judges with the rows valid then.</summary>
    static Task CloseOcv2RangeAsync(Line1 p) => p.Exec("""
            INSERT INTO mdm.master_change_requests (object_type, object_ref, requested_by, requested_at) VALUES ('spec', 'n13', 'requester', 1000);
            UPDATE mdm.master_change_requests SET status = 'submitted' WHERE object_ref = 'n13';
            UPDATE mdm.master_change_requests SET status = 'approved', approved_by = 'approver', approved_at = 1000, effective_at = 1000 WHERE object_ref = 'n13';
            UPDATE mdm.spec_limits SET valid_to = 1000, closed_change_request_id = (SELECT change_request_id FROM mdm.master_change_requests WHERE object_ref = 'n13')
            WHERE op_id = 22 AND characteristic = 'ocv2_v' AND valid_to IS NULL;
            """);

    /// <summary>
    /// Carry note N15, MES's half: 11 cells (the fixed 5.4 mV rule) whose drops are all 6.0 mV. The tester calls them OK (in range); MES makes all 11 NG and
    /// closes the lot at P22, so P23 refuses the tray with LOT_CLOSED first (PLC number 9, FactorySim's only cue to pull it, A_tray_mes_closed_at_p22_is_pulled_at_p23);
    /// STEP_MISMATCH fails as well (the lot is not waiting), behind it.
    /// </summary>
    [Fact]
    public async Task P22_all_mes_ng_closes_the_lot_and_p23_refuses_lot_closed()
    {
        await using var p = await AtOcv2Async(11);
        await p.OutOkAsync(p.Out("OCV-1", "LOT-O1", 22, 6410, good: 11, cells: Ocv2Cells(11, [.. Enumerable.Range(1, 11).Select(pos => (pos, 3.474))])));
        Assert.Equal(11, await p.Sql<long>("SELECT count(*) FROM wip.unit_scraps WHERE reason_code = 'OCV_NG'"));
        Assert.Equal(0, await p.Sql<int>("SELECT qty FROM wip.lots WHERE lot_code = 'LOT-O1'"));
        Assert.True(await p.Sql<bool>("SELECT closed_at IS NOT NULL FROM wip.lots WHERE lot_code = 'LOT-O1'"));
        var answer = await p.InAsync("FIN-1", "LOT-O1", 23, 6500);
        Assert.Equal(HandshakeDecision.Reject, answer.Decision);
        Assert.Equal([ReasonCodes.LotClosed, ReasonCodes.StepMismatch], answer.Reasons.Select(r => r.Code).Take(2));
        Assert.Equal((ushort)9, HostAnswer.RejectNumber(answer.Reasons[0].Code));
        await AssertInvariantsClean(p);
    }

    /// <summary>The P23 Track-in answer names the positions MES made NG at the lot's latest P22 run (SortOut, PLC SortOutMask); the P23 Track-out without them is accepted.</summary>
    [Fact]
    public async Task P23_track_in_sorts_out_mes_ng_positions()
    {
        await using var p = await AtOcv2Async();
        await p.OutOkAsync(p.Out("OCV-1", "LOT-O1", 22, 6410, good: 24, cells: Ocv2Cells(24, (6, 3.474))));
        var answer = await p.InAsync("FIN-1", "LOT-O1", 23, 6500);
        Assert.Equal(HandshakeDecision.Allow, answer.Decision);
        Assert.Equal([6], answer.SortOut!);
        var plc = TrackInAnswer.FromResponse(System.Text.Json.JsonSerializer.Serialize(answer, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal(1L << 5, MaskOf(plc));
        await p.StartOkAsync("FIN-1", "LOT-O1", 23, 6501);
        await p.OutOkAsync(p.Out("FIN-1", "LOT-O1", 23, 6510, good: 23, cells: Line1.Cells(23, Line1.All().Where(pos => pos != 6))));
        await AssertInvariantsClean(p);
    }

    /// <summary>Review Focus 4: no MES NG at P22, nothing to sort out: SortOut absent from the answer and the PLC mask 0, P23 runs as before.</summary>
    [Fact]
    public async Task Sort_out_mask_is_zero_without_mes_ng()
    {
        await using var p = await AtOcv2Async();
        await p.OutOkAsync(p.Out("OCV-1", "LOT-O1", 22, 6410, good: 24, cells: Ocv2Cells(24)));
        var answer = await p.InAsync("FIN-1", "LOT-O1", 23, 6500);
        Assert.Equal(HandshakeDecision.Allow, answer.Decision);
        Assert.Null(answer.SortOut);
        var plc = TrackInAnswer.FromResponse(System.Text.Json.JsonSerializer.Serialize(answer, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal(0L, MaskOf(plc));
        // a lot that never saw P22 (a tray lot put at P23 directly): no P22 run to sort by
        await using var q = await Line1.CreateAsync();
        await q.TrayLotAt("LOT-O2", "T-00001", 23, 5);
        var direct = await q.InAsync("FIN-1", "LOT-O2", 23, 100);
        Assert.Equal((HandshakeDecision.Allow, (IReadOnlyList<int>?)null), (direct.Decision, direct.SortOut));
    }

    /// <summary>The SortOutMask word a tray machine's PLC gets for an answer.</summary>
    static long MaskOf(TrackInAnswer a)
    {
        var map = ProvingLine.Contracts.Plc.PlcMap.Tray;
        var m = new ProvingLine.Contracts.Plc.PlcMemory(map.BitCount, map.WordCount);
        ProvingLine.Contracts.Plc.HostAnswer.Write(new ProvingLine.Contracts.Plc.PlcView(m, ProvingLine.Contracts.Plc.PlcWriter.Host, map), map, 1, a);
        return map.ReadUInt32(m.GetWords(0, map.WordCount), "SortOutMask");
    }

    static async Task AssertInvariantsClean(Line1 p)
    {
        var results = await p.Rows<(string Id, long? Violations)>("SELECT invariant_id, violations FROM ops.run_invariants(60000) ORDER BY invariant_id");
        Assert.Equal(45, results.Count);
        Assert.All(results, r => Assert.True(r.Violations == 0, $"{r.Id}: {r.Violations?.ToString() ?? "not checked"} violations"));
    }
}

/// <summary>Task 7 rules that need no database: the judgment, the NG causes, the cell checks and the request form.</summary>
public class TrackOutRuleTests
{
    /// <summary>The 400 message for a request, or null when it passes.</summary>
    static string? ErrorOf(TrackOutRequest r) => TrackOutService.TryValidate(r, out var error) ? null : error;

    static readonly SpecLimit Upper = new(1, "align_mean_um", null, 206);
    static readonly SpecLimit Both = new(2, "fill_g", 193.8, 206.2);
    static readonly SpecLimit Lower = new(3, "seal_temp_c", 185, null);

    [Theory]
    [InlineData(206.0, "OK")]
    [InlineData(206.0001, "NG")]
    [InlineData(-5.0, "OK")]
    public void Judge_upper_limit_is_inclusive(double value, string expected) => Assert.Equal(expected, CellJudge.Judge(Upper, value));

    [Theory]
    [InlineData(193.8, "OK")]
    [InlineData(206.2, "OK")]
    [InlineData(193.79, "NG")]
    [InlineData(206.21, "NG")]
    public void Judge_two_sided_limits(double value, string expected) => Assert.Equal(expected, CellJudge.Judge(Both, value));

    [Theory]
    [InlineData(185.0, "OK")]
    [InlineData(184.99, "NG")]
    [InlineData(1e9, "OK")]
    public void Judge_lower_limit_is_inclusive(double value, string expected) => Assert.Equal(expected, CellJudge.Judge(Lower, value));

    /// <summary>
    /// The scrap cause of an NG cell is the ng_reason of the judged characteristic that made it NG (mdm.op_characteristics, 0011), the cause config/line1.json gives
    /// the operation's measurement; a record-only operation judges nothing. P22's tester judges ocv2_v (OCV_RANGE); MES judges the derived drop (OCV_NG, 0015).
    /// </summary>
    [Fact]
    public async Task Ng_reason_codes_match_line_config()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        using var cfg = JsonDocument.Parse(File.ReadAllText(Line1.RepoFile("config", "line1.json")));
        var measured = cfg.RootElement.GetProperty("measure").EnumerateArray().Where(m => !m.TryGetProperty("slot", out var sl) || sl.GetInt32() == 0).ToList();
        Assert.NotEmpty(measured);
        foreach (var m in measured)
        {
            var op = m.GetProperty("op").GetInt32();
            var all = await CellJudge.CharacteristicsAsync(c, null, op, TestContext.Current.CancellationToken);
            var judged = all.Where(x => x.Rule is not null && x.JudgedBy == "equipment").ToList();
            // P11 judges three slots, all SEAL_LEAK (0014); P15 two extras, FORM_V_FAULT and FORM_TEMP_HIGH, and records its slot 0 (0019)
            var reasons = cfg.RootElement.GetProperty("measure").EnumerateArray()
                .Where(x => x.GetProperty("op").GetInt32() == op && (!x.TryGetProperty("area", out var a) || a.GetString() == "cell"))
                .Select(x => x.GetProperty("reason").GetString()).Where(r => r is not null).Distinct().Order().ToArray();
            Assert.Equal(reasons, judged.Select(x => x.NgReason).Distinct().Order().ToArray());
            // what MES judges has its own cause: per cell only P22's drop (0015), OCV_NG; per run only P11's peel sample (0016), a Hold cause, SEAL_PEEL_LOW
            Assert.Equal(op == 22 ? ["ocv_drop_v|OCV_NG"] : [], all.Where(x => x.JudgedBy == "mes" && x.Area != OpCharacteristic.Summary).Select(x => $"{x.Characteristic}|{x.NgReason}"));
            // and P08's dew point (0023), DRYROOM_DEW
            Assert.Equal(op switch { 11 => ["peel_n_15mm|SEAL_PEEL_LOW"], 8 => ["dew_point_c|DRYROOM_DEW"], _ => [] },
                all.Where(x => x.JudgedBy == "mes" && x.Area == OpCharacteristic.Summary).Select(x => $"{x.Characteristic}|{x.NgReason}"));
        }
        // no cell measurement at all, only its run's summary (0016: temperatures and time, recorded)
        Assert.All(await CellJudge.CharacteristicsAsync(c, null, 13, TestContext.Current.CancellationToken), x => Assert.Equal((OpCharacteristic.Summary, "record"), (x.Area, x.JudgedBy)));
        // P16 likewise, but MES judges the chamber's average (0023, AGING_TEMP, a Hold cause)
        Assert.Equal(["temp_avg_c|AGING_TEMP"], (await CellJudge.CharacteristicsAsync(c, null, 16, TestContext.Current.CancellationToken))
            .Where(x => x.JudgedBy == "mes").Select(x => $"{x.Characteristic}|{x.NgReason}"));

        // the first slot that made the cell NG names the cause; a cell NG on a slot that judged nothing falls to the first judged row
        OpCharacteristic[] two = [new("weld_mohm", "cell", 0, "equipment", "limit", "WELD_R_HIGH"), new("weld_extra_x", "cell", 1, "equipment", "limit", "SEAL_LEAK")];
        SpecLimit[] limits = [new(1, "weld_mohm", null, 0.155, 0), new(2, "weld_extra_x", null, 1.0, 1)];
        Assert.Equal("SEAL_LEAK", CellJudge.NgReason(two, limits, new CellReading(1, "NG", 0.1, 2.0, null)));
        Assert.Equal("WELD_R_HIGH", CellJudge.NgReason(two, limits, new CellReading(1, "NG", 0.2, 2.0, null)));
        Assert.Equal("WELD_R_HIGH", CellJudge.NgReason(two, limits, new CellReading(1, "NG", 0.1, 0.5, null)));
        Assert.Null(CellJudge.NgReason(two, [], new CellReading(1, "NG", 0.1, 0.5, null)));
    }

    /// <summary>
    /// values_extra holds each extra slot under the name of the characteristic the operation carries there (mdm.op_characteristics), not under its slot number,
    /// and MES judges the extra slot with its own spec row. A test-only characteristic at P09 slot 3 (slots 0~2 are ir_mohm, test_voltage_v and leak_ua since Task 5).
    /// </summary>
    [Fact]
    public async Task Extras_are_stored_under_their_characteristic_names()
    {
        await using var p = await Line1.CreateAsync();
        await p.Exec("""
            INSERT INTO mdm.characteristics VALUES ('hipot_extra_x', 'mA', '시험용 보조 특성');
            INSERT INTO mdm.op_characteristics (op_id, characteristic, area, slot, judged_by, rule, ng_reason) VALUES (9, 'hipot_extra_x', 'cell', 4, 'equipment', 'limit', 'SEAL_LEAK');
            INSERT INTO mdm.spec_limits (op_id, characteristic, usl, valid_from, change_request_id)
              SELECT 9, 'hipot_extra_x', 1.0, effective_at, change_request_id FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial';
            """);
        await p.TrayLotAt("LOT-H1", "T-00001", 9, 3);
        var answer = await p.InAsync("HIPOT-1", "LOT-H1", 9, 100);
        Assert.Equal(["ir_mohm", "overhang_min_um", "hipot_extra_x"], answer.Limits!.Select(l => l.Characteristic));   // slot order (slot 3 is the overhang since P2 Task 8)
        Assert.Equal([0, 3, 4], answer.Limits!.Select(l => l.Slot));
        await p.StartOkAsync("HIPOT-1", "LOT-H1", 9, 101);

        // position 3 is NG on the extra slot alone: MES agrees, and scraps it with the extra's own cause
        CellReading[] cells = [new(1, "OK", 500, null, null, 300, 0.5), new(2, "OK", 500, null, null, 300, null), new(3, "NG", 500, null, null, 300, 2.0)];
        var mismatch = await p.SendAsync(p.Out("HIPOT-1", "LOT-H1", 9, 110, 2, 1, cells: cells));
        var r = Assert.Single(mismatch.Body.Reasons);   // position 2 sent no value on a judged slot
        Assert.Equal((ReasonCodes.JudgeMismatch, "pos=2;result=OK;value=500"), (r.Code, r.Observed));
        Assert.Contains("characteristic=hipot_extra_x", r.Expected);

        await p.OutOkAsync(p.Out("HIPOT-1", "LOT-H1", 9, 111, 2, 1, cells: [cells[0], cells[1] with { Extra4 = 0.25 }, cells[2]]));
        Assert.Equal(["0.5", "0.25", "2"], await p.Rows<string>("""
            SELECT r.values_extra->>'hipot_extra_x' FROM wip.cell_results r JOIN wip.units u USING (unit_id) WHERE r.op_id = 9 ORDER BY u.unit_code
            """));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM wip.cell_results WHERE values_extra ->> 'extra1' IS NOT NULL"));
        Assert.Equal("SEAL_LEAK", await p.Sql<string>("SELECT reason_code FROM wip.unit_scraps"));
        Assert.Equal(0, await p.Sql<long>("SELECT violations FROM ops.run_invariants() WHERE invariant_id = 'INV-M7'"));
    }

    /// <summary>A value in a slot the operation names no characteristic for has no place in values_extra: MES refuses it rather than drop it.</summary>
    [Fact]
    public async Task An_extra_on_an_unnamed_slot_is_refused()
    {
        await using var p = await Line1.CreateAsync();
        await p.TrayLotAt("LOT-H1", "T-00001", 9, 1);
        await p.InOkAsync("HIPOT-1", "LOT-H1", 9, 100);
        await p.StartOkAsync("HIPOT-1", "LOT-H1", 9, 101);
        var (body, _) = await p.SendAsync(p.Out("HIPOT-1", "LOT-H1", 9, 110, 1, cells: [new(1, "OK", 500, null, null, 300, 7.0)]));
        var r = Assert.Single(body.Reasons);
        Assert.Equal((ReasonCodes.CheckFailed, "pos=1;slot=4;characteristic=none", "slots=0,1,2,3"), (r.Code, r.Observed, r.Expected));
    }

    [Fact]
    public void Cell_checks_compare_positions_counts_and_judgment()
    {
        var all = Enumerable.Range(1, 4).ToList();
        CellReading Ok(int p, double v = 100) => new(p, "OK", v, null, null);

        Assert.Empty(CellJudge.Check("lot:L", all, [Ok(1), Ok(2), Ok(3), new(4, "NG", 300, null, null)], [Upper], 3, 1));
        // a position the tray does not hold, and one it holds with no reading
        var pos = Assert.Single(CellJudge.Check("lot:L", all, [Ok(1), Ok(2), Ok(3), Ok(5)], [Upper], 4, 0));
        Assert.Equal((ReasonCodes.QtyMismatch, "missing_pos=4;extra_pos=5"), (pos.Code, pos.Observed));
        // the readings do not add up to the reported quantities
        var count = Assert.Single(CellJudge.Check("lot:L", all, [Ok(1), Ok(2), Ok(3), Ok(4)], [Upper], 3, 1));
        Assert.Equal((ReasonCodes.QtyMismatch, "cells_ok=4;cells_ng=0", "qty_good=3;qty_bad=1"), (count.Code, count.Observed, count.Expected));
        // a judged operation with a reading that has no value, and with no readings at all
        Assert.Equal(ReasonCodes.JudgeMismatch, Assert.Single(CellJudge.Check("lot:L", all, [Ok(1), Ok(2), Ok(3), new(4, "OK", null, null, null)], [Upper], 4, 0)).Code);
        var none = Assert.Single(CellJudge.Check("lot:L", all, null, [Upper], 4, 0));
        Assert.Equal((ReasonCodes.JudgeMismatch, "cells=none", "cells=4;spec_limit_id=1"), (none.Code, none.Observed, none.Expected));
        // a record-only operation (no spec row) has nothing that can make a cell NG
        var recordOnly = Assert.Single(CellJudge.Check("lot:L", all, [Ok(1), Ok(2), Ok(3), new(4, "NG", 8, null, null)], [], 3, 1));
        Assert.Equal((ReasonCodes.JudgeMismatch, "result=OK;spec=none"), (recordOnly.Code, recordOnly.Expected));
        // and without readings it may still report no NG, but no NG count either; an empty list is no readings
        Assert.Empty(CellJudge.Check("lot:L", all, null, [], 4, 0));
        Assert.Empty(CellJudge.Check("lot:L", all, [], [], 4, 0));
        Assert.Equal("cells=none", Assert.Single(CellJudge.Check("lot:L", all, [], [Upper], 4, 0)).Observed);
        Assert.Equal(ReasonCodes.QtyMismatch, Assert.Single(CellJudge.Check("lot:L", all, null, [], 3, 1)).Code);
    }

    static TrackOutRequest Req(int op, int good = 24, int bad = 0) => new($"EQ-1:{1:D6}", "EQ-1", 1, "LOT-1", op, good, bad, 100);
    static readonly CellReading[] Good24 = [.. Enumerable.Range(1, 24).Select(p => new CellReading(p, "OK", 100, null, null))];

    public static TheoryData<string, TrackOutRequest, string> Malformed => new()
    {
        { "cell position 0", Req(8) with { FirstUnitNo = 1, Cells = [new(0, "OK", 1, null, null)] }, "pos" },
        { "cell position twice", Req(8) with { FirstUnitNo = 1, Cells = [new(1, "OK", 1, null, null), new(1, "OK", 1, null, null)] }, "pos" },
        { "cell result word", Req(8) with { FirstUnitNo = 1, Cells = [new(1, "GOOD", 1, null, null)] }, "result" },
        { "cell value not finite", Req(8) with { FirstUnitNo = 1, Cells = [new(1, "OK", double.NaN, null, null)] }, "valueNum" },
        { "null cell", Req(8) with { FirstUnitNo = 1, Cells = [null!] }, "cells" },
        { "cells off a tray operation", Req(4) with { Cells = Good24 }, "cells" },
        { "readings without unit numbers at P08", Req(8) with { Cells = Good24 }, "firstUnitNo" },
        // Task 10 (carry from Task 7): the M0 quantity-only stacking shape is gone; a P08 Track-out always names its stacks, or the tray keeps no binding (INV-Q3).
        { "stacking without unit numbers (the M0 shape)", Req(8, good: 9, bad: 1), "firstUnitNo" },
        { "abort on a tray", Req(8, good: 23) with { QtyAbort = 1, FirstUnitNo = 1, Cells = Good24 }, "qtyAbort" },
        { "negative abort", Req(4) with { QtyAbort = -1 }, "qtyAbort" },
        { "mixer without inputs", Req(1) with { ToEquipmentCode = "TANK-1" }, "inputs" },
        { "mixer without tank", Req(1) with { Inputs = [new("ML-1", 10)] }, "toEquipmentCode" },
        { "input quantity 0", Req(1) with { ToEquipmentCode = "TANK-1", Inputs = [new("ML-1", 0)] }, "qty" },
        { "input named twice", Req(3) with { Inputs = [new("ML-1", 1), new("ML-1", 2)] }, "inputs" },
        { "inputs where a BOM decides", Req(10) with { Inputs = [new("ML-1", 1)] }, "inputs" },
        { "notching without its die", Req(7), "toolCode" },
        { "slitting without unit numbers", Req(5), "firstUnitNo" },
        { "packaging without unit numbers", Req(11), "firstUnitNo" },
        { "unit numbers out of the code width", Req(8) with { FirstUnitNo = 9_999_990, Cells = Good24 }, "firstUnitNo" },
        { "coil switch with all sheets from the first coil", Req(8) with { FirstUnitNo = 1, Cells = Good24, CoilSwitches = [new("C", 9, 40)] }, "sheetsFromFirst" },
        { "coil switch with negative sheets", Req(8) with { FirstUnitNo = 1, Cells = Good24, CoilSwitches = [new("C", 9, -1)] }, "sheetsFromFirst" },
        { "coil switch pole", Req(8) with { FirstUnitNo = 1, Cells = Good24, CoilSwitches = [new("X", 9, 10)] }, "pole" },
        { "coil switch off stacking", Req(9) with { CoilSwitches = [new("C", 9, 10)] }, "coilSwitches" },
        { "tank off mixing", Req(3) with { Inputs = [new("ML-1", 1)], ToEquipmentCode = "TANK-1" }, "toEquipmentCode" },
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public void Validate_names_the_bad_M1_field(string why, TrackOutRequest r, string mention)
    {
        var message = ErrorOf(r);
        Assert.True(message is not null, why);
        Assert.Contains(mention, message);
        Assert.Matches("[가-힣]", message);
    }

    [Fact]
    public void Well_formed_M1_requests_pass_validation()
    {
        Assert.Null(ErrorOf(Req(8) with { FirstUnitNo = 1, Cells = Good24, CoilSwitches = [new("C", 9, 15)] }));
        Assert.Null(ErrorOf(Req(8) with { FirstUnitNo = 1, Cells = Good24, CoilSwitches = [new("C", 9, 0)] })); // a switch on a stack boundary
        Assert.Null(ErrorOf(Req(1) with { Inputs = [new("ML-1", 10.5)], ToEquipmentCode = "TANK-1" }));
        Assert.Null(ErrorOf(Req(7) with { ToolCode = "DIE-C1-A" }));
        Assert.Null(ErrorOf(Req(4, good: 2900) with { QtyAbort = 100 }));
        Assert.Null(ErrorOf(Req(13) with { Cells = [], Inputs = [], CoilSwitches = [] })); // empty areas of a PLC record are absent
    }
}
