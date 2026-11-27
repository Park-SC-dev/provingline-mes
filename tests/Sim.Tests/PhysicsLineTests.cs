using System.Globalization;
using System.Text;
using System.Text.Json;
using Dapper;
using FactorySim.Kernel;
using FactorySim.Line;
using FactorySim.Measure;
using FactorySim.Physics;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace Sim.Tests;

/// <summary>Every Track-out as MES received it, as JSON, for a test that scans what left the equipment.</summary>
public sealed class RecordingMes(IEquipmentMes inner) : IEquipmentMes
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public List<string> TrackOuts { get; } = [];
    public Task<TxnOutcome> TrackInAsync(TrackInRequest r, CancellationToken ct) => inner.TrackInAsync(r, ct);
    public Task<TxnOutcome> StartAsync(StartRequest r, CancellationToken ct) => inner.StartAsync(r, ct);
    public Task<TxnOutcome> TrackOutAsync(TrackOutRequest r, CancellationToken ct)
    {
        TrackOuts.Add(JsonSerializer.Serialize(r, Json));
        return inner.TrackOutAsync(r, ct);
    }
    public Task<TxnOutcome> MoveRequestAsync(MoveRequest r, CancellationToken ct) => inner.MoveRequestAsync(r, ct);
    public Task<TxnOutcome> MoveStartAsync(MoveStartRequest r, CancellationToken ct) => inner.MoveStartAsync(r, ct);
    public Task<TxnOutcome> MoveDoneAsync(MoveDoneRequest r, CancellationToken ct) => inner.MoveDoneAsync(r, ct);
    public Task<TxnOutcome> ReportAsync(EquipmentReport r, CancellationToken ct) => inner.ReportAsync(r, ct);
}

/// <summary>A cell OCV2 judged NG, followed back through MES genealogy alone: cell → stack → cathode coil → its P07 run → the die and its stroke count.</summary>
public sealed record TracedNg(string Cell, double Ocv2V, double Ocv1V, string Stack, string Coil, string Die, long StrokesAfterCoil, long CoilTrackOutAt);

/// <summary>
/// The cell physics on the line with the real MES rules: NG rates per operation on the shared 72 h line1-ci run, and a worn
/// cathode die on its own run of the same seed, whose OCV2 NG cells MES genealogy leads back to that die.
/// </summary>
[Collection(Line1ciCollection.Name)]
public class PhysicsLineTests(Line1ciRun run)
{
    /// <summary>The die the worn run wears fast, and how: 16 µm per million strokes, so its 400,000 starting strokes give 10.4 µm and its coils go up from there [가정, the F1 kind of die].</summary>
    public const string WornDie = "DIE-C1-A";
    public static readonly DieConfig Worn = new(4.0, 1.6e-5);

    /// <summary>OCV2 NG cells of a run's database, each traced through wip.material_edges and the coil's P07 run (wip.step_results.tool_id, eqp.tools), MES tables only.</summary>
    public static async Task<List<TracedNg>> TraceAsync(Db.Tests.TestDb db)
    {
        await using var c = await db.OpenAsync();
        return [.. await c.QueryAsync<TracedNg>("""
            WITH ng AS (
              SELECT r.unit_id AS cell_id, r.value_num AS ocv2 FROM wip.cell_results r WHERE r.op_id = 22 AND r.result = 'NG'
            ), traced AS (
              SELECT ng.cell_id, ng.ocv2, s.parent_id AS stack_id, k.parent_id AS coil_id
              FROM ng JOIN wip.material_edges s ON s.child_id = ng.cell_id AND s.parent_rank = 6 AND s.reversed_txn_no IS NULL
              JOIN wip.material_edges k ON k.child_id = s.parent_id AND k.parent_rank = 5 AND k.reversed_txn_no IS NULL
            ), p07 AS (
              SELECT l.unit_id AS coil_id, r.run_id, r.tool_id, r.track_out_at, e.pole FROM wip.step_results r JOIN wip.lots l USING (lot_id) JOIN mdm.equipment e USING (equipment_id)
              WHERE r.op_id = 7 AND r.run_state = 'D'
            )
            SELECT cu.unit_code AS Cell, t.ocv2 AS Ocv2V,
                   (SELECT o.value_num FROM wip.cell_results o WHERE o.unit_id = t.cell_id AND o.op_id = 20 ORDER BY o.measured_at DESC LIMIT 1) AS Ocv1V,
                   su.unit_code AS Stack, ku.unit_code AS Coil, tl.tool_code AS Die,
                   tl.strokes_used - COALESCE((SELECT sum(x.qty_in) FROM wip.step_results x WHERE x.op_id = 7 AND x.tool_id = p.tool_id AND x.run_state = 'D' AND x.run_id > p.run_id), 0) AS StrokesAfterCoil,
                   p.track_out_at AS CoilTrackOutAt
            FROM traced t JOIN p07 p ON p.coil_id = t.coil_id AND p.pole = 'C'
            JOIN wip.units cu ON cu.unit_id = t.cell_id JOIN wip.units su ON su.unit_id = t.stack_id JOIN wip.units ku ON ku.unit_id = t.coil_id
            JOIN eqp.tools tl ON tl.tool_id = p.tool_id
            ORDER BY cu.unit_code
            """)];
    }

    /// <summary>NG and judged cells per operation from wip.cell_results.</summary>
    public static async Task<SortedDictionary<int, (long Ng, long All)>> RatesAsync(Db.Tests.TestDb db)
    {
        await using var c = await db.OpenAsync();
        var rows = await c.QueryAsync<(short Op, long Ng, long All)>("SELECT op_id, count(*) FILTER (WHERE result = 'NG'), count(*) FROM wip.cell_results GROUP BY op_id ORDER BY op_id");
        return new(rows.ToDictionary(r => (int)r.Op, r => (r.Ng, r.All)));
    }

    static string Table(SortedDictionary<int, (long Ng, long All)> rates) => string.Join("\n", rates.Select(r =>
        $"P{r.Key:00} {r.Value.Ng,6}/{r.Value.All,7} = {(r.Value.All == 0 ? 0 : (double)r.Value.Ng / r.Value.All).ToString("P3", CultureInfo.InvariantCulture)}"));

    /// <summary>When PL_PHYSICS_REPORT names a file, what a test measured is appended there (the physics report's numbers).</summary>
    static void Report(string text)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(text);
        if (Environment.GetEnvironmentVariable("PL_PHYSICS_REPORT") is { Length: > 0 } file) File.AppendAllText(file, text + "\n\n", Encoding.UTF8);
    }

    /// <summary>
    /// The shared 72 h run: MES accepted every Track-out (no JUDGE_MISMATCH anywhere: the OCV testers judge only the OCV2 range, MES the drop, Task 7; no
    /// QTY_MISMATCH: P23 took out the cells MES made NG at P22, SortOutMask, so its tray and the lot agree), OCV2 was reached and judged, INV-M7 holds, and the
    /// cell-segment NG rates stay near process-units' 4.3 % (J25): each physics operation within reach of its target, the run's sum between 2 % and 7 %.
    /// </summary>
    [Fact]
    public async Task Line1ci_ng_rates_and_no_judge_mismatch()
    {
        var rates = await RatesAsync(run.Rig.Db);
        await using var c = await run.Rig.Db.OpenAsync();
        Report($"line1-ci seed {Line1ciRun.Seed}, {Line1ciRun.Until / 3600} h, event hash {run.Rig.Hash}\nphysics_hash {run.Rig.Factory.Line.Scenario.PhysicsHash}\n{Table(rates)}");
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM audit.txn_log WHERE response_json::text LIKE '%JUDGE_MISMATCH%'"));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM audit.txn_log WHERE response_json::text LIKE '%QTY_MISMATCH%'"));
        // MES alone made some P22 cells NG, and P23 took each of them out: none of them has a P23 reading
        var mesNg = await c.ExecuteScalarAsync<long>("SELECT count(*) FROM wip.cell_results WHERE op_id = 22 AND values_extra ->> 'mes_ng' = 'true'");
        Assert.True(mesNg > 0, "MES 만 NG 로 본 P22 셀이 없습니다");
        Assert.Equal(0, await c.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM wip.cell_results r WHERE r.op_id = 22 AND r.values_extra ->> 'mes_ng' = 'true' AND EXISTS (SELECT 1 FROM wip.cell_results p WHERE p.unit_id = r.unit_id AND p.op_id = 23)"));
        Assert.True(rates.TryGetValue(22, out var ocv2) && ocv2.All >= 24 * 20, $"OCV2 판정 {(rates.TryGetValue(22, out var x) ? x.All : 0)}셀");
        var m7 = await c.ExecuteScalarAsync<string>("SELECT check_sql FROM ops.invariant_checks WHERE invariant_id = 'INV-M7'");
        Assert.Equal(0, await c.ExecuteScalarAsync<long>($"SELECT count(*) FROM ({m7}) x")); // INV-M7, the P22 tray rule in SQL included
        var judged = new[] { 8, 9, 10, 11, 12, 15, 17, 18, 22, 23 };
        var sum = judged.Where(rates.ContainsKey).Sum(op => (double)rates[op].Ng / rates[op].All);
        Assert.InRange(sum, 0.02, 0.07);
    }

    /// <summary>
    /// P2 Task 2 on the shared run: every electrode Track-out's Summary reached MES (qual.run_measurements), slot by slot. Cathode: P01 solids and viscosity per
    /// batch, P03 all eight values (loading statistics over 1,000 profiles), P04 four. Anode (no hidden loading, ruling G7; no sourced coefficients, fix round 1):
    /// P01 nothing, P03 and P04 the line speed alone. Both poles: P05 the width, P07 the tab CCD NG count, P06 one Karl Fischer moisture per dry batch
    /// (run_group_id), on its first roll's Track-out (G7b).
    /// </summary>
    [Fact]
    public async Task Electrode_summaries_reach_mes()
    {
        await using var c = await run.Rig.Db.OpenAsync();
        var runs = (await c.QueryAsync<(short Op, string Pole, long Run, long? Group, string Chs)>("""
            SELECT s.op_id, e.pole, s.run_id, s.run_group_id, coalesce(string_agg(m.characteristic, ',' ORDER BY oc.slot), '')
            FROM wip.step_results s JOIN mdm.equipment e USING (equipment_id)
            LEFT JOIN qual.run_measurements m USING (run_id) LEFT JOIN mdm.op_characteristics oc ON oc.op_id = m.op_id AND oc.characteristic = m.characteristic AND oc.area = 'summary'
            WHERE s.op_id IN (1, 3, 4, 5, 6, 7) AND s.run_state = 'D' GROUP BY 1, 2, 3, 4
            """)).ToList();
        string Slots(int op) => string.Join(",", PlcUnits.SummarySlots[op]);
        foreach (var op in new[] { 1, 3, 4, 5, 6, 7 }) Assert.Contains(runs, r => r.Op == op);
        Assert.Contains(runs, r => r.Op == 3 && r.Pole == "A");
        Assert.Contains(runs, r => r.Op == 1 && r.Pole == "A");
        Assert.All(runs.Where(r => r.Op == 1), r => Assert.Equal(r.Pole == "C" ? "solid_pct,viscosity_cp" : "", r.Chs));
        Assert.All(runs.Where(r => r.Op == 3 && r.Pole == "C"), r => Assert.Equal(Slots(3), r.Chs));
        Assert.All(runs.Where(r => r.Op == 3 && r.Pole == "A"), r => Assert.Equal("line_speed_m_min", r.Chs));
        Assert.Contains(runs, r => r.Op == 4 && r.Pole == "A");
        Assert.All(runs.Where(r => r.Op == 4), r => Assert.Equal(r.Pole == "C" ? Slots(4) : "line_speed_m_min", r.Chs));
        Assert.All(runs.Where(r => r.Op == 5), r => Assert.Equal("width_mm", r.Chs));
        Assert.All(runs.Where(r => r.Op == 7), r => Assert.Equal("tab_ng_count", r.Chs));
        foreach (var g in runs.Where(r => r.Op == 6).GroupBy(r => r.Group))
        {
            Assert.NotNull(g.Key);
            Assert.Equal(1, g.Count(r => r.Chs == "moisture_ppm"));
            Assert.Equal(g.Count() - 1, g.Count(r => r.Chs == ""));
            Assert.Equal(g.Min(r => r.Run), g.Single(r => r.Chs == "moisture_ppm").Run); // the batch's first Track-out
        }
        // the values as MES has them: 1,000 profiles, the mean near the batch mixture (19.92 / 20.0 / 20.08), calendered thickness near 58.9 µm
        Assert.All(await c.QueryAsync<double>("SELECT value_num FROM qual.run_measurements WHERE op_id = 3 AND characteristic = 'loading_profiles'"), v => Assert.Equal(1000, v));
        Assert.All(await c.QueryAsync<double>("SELECT value_num FROM qual.run_measurements WHERE op_id = 3 AND characteristic = 'loading_mg_cm2'"), v => Assert.InRange(v, 19.8, 20.2));
        Assert.All(await c.QueryAsync<double>("SELECT value_num FROM qual.run_measurements WHERE op_id = 4 AND characteristic = 'thickness_um'"), v => Assert.InRange(v, 55.9, 61.9));
        // judged by MES against the seed's rows (LOADING_OOS, THICKNESS_OOS, SLURRY_QC, DRY_MOISTURE): every judged value names its spec row
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM qual.run_measurements m JOIN mdm.op_characteristics oc USING (op_id, characteristic) WHERE oc.judged_by = 'mes' AND m.spec_limit_id IS NULL
            """));
        Assert.True(await c.ExecuteScalarAsync<long>("SELECT count(*) FROM qual.run_measurements WHERE spec_limit_id IS NOT NULL") > 0);
    }

    /// <summary>
    /// P2 Task 8 on the shared run: every P08 Track-out carried the dry room's dew point (Summary slot 1), every P13, P16 and P21 Track-out the tray's
    /// temperature average, minimum, maximum and its stay (slots 1~4), and MES stored them in qual.run_measurements. Values: P08 −45 ± 0.8 °C, P13 near 25 °C,
    /// P16 near 60 °C (the chamber), P21 near 25 °C (the rack), minimum and maximum 0.3 °C from the average, the stay at least the operation's process time
    /// (line1-ci) and at most its Track-in to Track-out. MES judges the dew point (≤ −40 °C, DRYROOM_DEW) and the P16 average (58~62 °C, AGING_TEMP) against the
    /// seed's rows; P13's and P21's are recorded.
    /// </summary>
    [Fact]
    public async Task Aging_summaries_reach_mes()
    {
        await using var c = await run.Rig.Db.OpenAsync();
        var runs = (await c.QueryAsync<(short Op, long Run, string Chs)>("""
            SELECT s.op_id, s.run_id, coalesce(string_agg(m.characteristic, ',' ORDER BY oc.slot), '')
            FROM wip.step_results s LEFT JOIN qual.run_measurements m USING (run_id)
            LEFT JOIN mdm.op_characteristics oc ON oc.op_id = m.op_id AND oc.characteristic = m.characteristic AND oc.area = 'summary'
            WHERE s.op_id IN (8, 13, 16, 21) AND s.run_state = 'D' GROUP BY 1, 2
            """)).ToList();
        foreach (var op in new[] { 8, 13, 16, 21 }) Assert.Contains(runs, r => r.Op == op);
        Assert.All(runs.Where(r => r.Op == 8), r => Assert.Equal("dew_point_c", r.Chs));
        Assert.All(runs.Where(r => r.Op != 8), r => Assert.Equal("temp_avg_c,temp_min_c,temp_max_c,duration_s", r.Chs));
        Assert.All(await c.QueryAsync<double>("SELECT value_num FROM qual.run_measurements WHERE op_id = 8 AND characteristic = 'dew_point_c'"), v => Assert.InRange(v, -49, -41));
        var temps = (await c.QueryAsync<(short Op, double Avg, double Min, double Max, double Stay, long In, long Out)>("""
            SELECT s.op_id, a.value_num, n.value_num, x.value_num, d.value_num, s.track_in_at, s.track_out_at FROM wip.step_results s
            JOIN qual.run_measurements a ON a.run_id = s.run_id AND a.characteristic = 'temp_avg_c' JOIN qual.run_measurements n ON n.run_id = s.run_id AND n.characteristic = 'temp_min_c'
            JOIN qual.run_measurements x ON x.run_id = s.run_id AND x.characteristic = 'temp_max_c' JOIN qual.run_measurements d ON d.run_id = s.run_id AND d.characteristic = 'duration_s'
            WHERE s.op_id IN (13, 16, 21)
            """)).ToList();
        var seconds = LineConfig.Load(LineConfig.PathFor("line1-ci"));
        Assert.All(temps, t =>
        {
            Assert.InRange(t.Avg, t.Op == 16 ? 57.0 : 21.0, t.Op == 16 ? 63.0 : 29.0);
            Assert.InRange(t.Avg - t.Min, 0.299, 0.301);
            Assert.InRange(t.Max - t.Avg, 0.299, 0.301);
            Assert.InRange(t.Stay, seconds.Seconds(t.Op), t.Out - t.In);
        });
        // judged by MES against the seed's rows: every dew point and P16 average names its spec row; P13 and P21 temperatures are recorded only
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM qual.run_measurements WHERE ((op_id = 8 AND characteristic = 'dew_point_c') OR (op_id = 16 AND characteristic = 'temp_avg_c')) AND spec_limit_id IS NULL
            """));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM qual.run_measurements WHERE op_id IN (13, 21) AND spec_limit_id IS NOT NULL"));
        Report($"P2 Task 8 summaries: P08 {runs.Count(r => r.Op == 8)} runs, P13 {temps.Count(t => t.Op == 13)}, P16 {temps.Count(t => t.Op == 16)}, P21 {temps.Count(t => t.Op == 21)}");
    }

    /// <summary>
    /// P2 Task 8 (report item 15): the pre-charge (P14) puts 32 % of the capacity in [P 1차 화성 SOC 30–40 %]: its charge_ah over the shared run averages
    /// 0.32 × 80 = 25.6 Ah (the cells' capacity before the low-capacity loss, plus the charger channels' fixed bias, which averages out over many channels).
    /// </summary>
    [Fact]
    public async Task Pre_charge_reaches_32_percent()
    {
        await using var c = await run.Rig.Db.OpenAsync();
        var (n, mean) = await c.QuerySingleAsync<(long, double)>("SELECT count(*), avg(value_num) FROM wip.cell_results WHERE op_id = 14");
        Assert.True(n > 1000, $"P14 {n} cells");
        Assert.InRange(mean, 25.5, 25.7);
        Report($"P14 charge_ah mean {mean:F4} Ah over {n} cells");
    }

    /// <summary>
    /// every machine of the shared run reports the recipe it holds (config recipes[], FactorySim's copy) at Track-in, MES compares it with the
    /// version in force and its parameters' checksum, and none is refused: no RECIPE_MISMATCH on a line whose copy matches the seed. Every Track-in decision
    /// of an operation with a recipe recorded what was held (TI-3, TI-4 since WMS), and the operations that have parameters reported their non-empty checksum.
    /// </summary>
    [Fact]
    public async Task Line_recipes_are_never_refused()
    {
        await using var c = await run.Rig.Db.OpenAsync();
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM audit.track_in_decisions WHERE primary_code = 'RECIPE_MISMATCH' OR inputs_json::text LIKE '%RECIPE_MISMATCH%'"));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'TrackIn' AND response_json::text LIKE '%RECIPE_MISMATCH%'"));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM audit.track_in_decisions WHERE rule_version <> 'TI-4' OR NOT inputs_json ? 'recipe_held'"));
        var held = (await c.QueryAsync<(short Op, int Held, int Sum)>("""
            SELECT DISTINCT op_id, (inputs_json ->> 'recipe_held')::int, (inputs_json ->> 'recipe_checksum_held')::int FROM audit.track_in_decisions ORDER BY 1
            """)).ToList();
        var config = run.Rig.Factory.Line.Config.Recipes;
        Assert.True(held.Count >= 20, $"Track-in 공정 {held.Count}개");
        Assert.All(held, h => Assert.Equal((config[h.Op].Version, (int)config[h.Op].Checksum), (h.Held, h.Sum)));
        Assert.Contains(held, h => h.Op == 3 && h.Sum != 0xFFFF);
        Assert.Contains(held, h => h.Op == 8 && h.Sum == 0xFFFF);
    }

    /// <summary>
    /// Worn_die_raises_ocv2_ng: the same seed and 72 h as the shared run, with DIE-C1-A wearing fast. More of OCV2 is NG; most of the NG cells, followed through
    /// MES genealogy, come from coils that die cut, at a higher stroke count than the fresh run's; and every Track-out message of the run carries no hidden
    /// field and no hidden value (Phys_Hidden_NotSent).
    /// </summary>
    [Fact]
    public async Task Worn_die_raises_ocv2_ng()
    {
        RecordingMes? recorder = null;
        await using var worn = await LockstepRig.StartLineAsync(Line1ciRun.Seed, Line1ciRun.Until,
            physics: PhysicsConfig.For(PhysicsConfig.DefaultFileName).WithDie(WornDie, Worn), wrap: m => recorder = new RecordingMes(m));
        await worn.RunToEndAsync();

        var fresh = await RatesAsync(run.Rig.Db);
        var wornRates = await RatesAsync(worn.Db);
        double Rate(SortedDictionary<int, (long Ng, long All)> r) => (double)r[22].Ng / r[22].All;
        var tracedWorn = await TraceAsync(worn.Db);
        var tracedFresh = await TraceAsync(run.Rig.Db);
        Report($"worn {WornDie} ({Worn}) seed {Line1ciRun.Seed}: event hash {worn.Hash}\n{Table(wornRates)}\n" +
               $"OCV2 NG fresh {Rate(fresh):P3} ({fresh[22].Ng}/{fresh[22].All}), worn {Rate(wornRates):P3} ({wornRates[22].Ng}/{wornRates[22].All})\n" +
               $"traced worn by die: {string.Join(", ", tracedWorn.GroupBy(t => t.Die).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}"))}\n" +
               $"traced fresh by die: {string.Join(", ", tracedFresh.GroupBy(t => t.Die).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}"))}\n" +
               string.Join("\n", tracedWorn.Where(t => t.Die == WornDie).Take(5).Select(t => JsonSerializer.Serialize(t))));

        Assert.True(Rate(wornRates) > 2 * Rate(fresh), $"OCV2 불량 {Rate(fresh):P3} → {Rate(wornRates):P3}");
        Assert.Equal(wornRates[22].Ng, tracedWorn.Count); // every NG cell has a stack, a cathode coil and that coil's die in MES
        var byDie = tracedWorn.GroupBy(t => t.Die).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(WornDie, byDie.MaxBy(x => x.Value).Key);
        Assert.True(byDie[WornDie] > tracedWorn.Count / 2, $"{WornDie} 에서 온 불량 {byDie[WornDie]}/{tracedWorn.Count}");
        Assert.All(tracedWorn.Where(t => t.Die == WornDie), t => Assert.InRange(t.StrokesAfterCoil, 400_000 + NewLots.CoilSheets, 2_000_000));

        // Phys_Hidden_NotSent: no hidden name, and no stack's hidden value among the numbers sent (exact doubles, as JSON round-trips them)
        Assert.NotNull(recorder);
        Assert.True(recorder!.TrackOuts.Count > 1000, $"Track-out {recorder.TrackOuts.Count}건");
        string[] hidden = ["burr", "short_cause", "shortcause", "r0ohm", "r0_ohm", "t_on", "tonh", "tau_h", "tauh", "i_sd", "isd25", "q_true", "qtrue", "qcharge", "delta_um", "deltaum", "soc_i", "soci", "k_lot", "klot", "truth", "draws", "fill_ratio", "lossfill", "loss_fill"];
        foreach (var json in recorder.TrackOuts)
            foreach (var name in hidden)
                Assert.DoesNotContain(name, json.ToLowerInvariant());
        var physics = worn.Factory.Line.Physics!;
        var sent = recorder.TrackOuts.SelectMany(Numbers).ToHashSet();
        var stacks = worn.Factory.Line.State.Physics.Stacks;
        Assert.True(stacks.Count > 100, $"라인에 남은 스택 {stacks.Count}개");
        int checkedValues = 0, skipped = 0;
        foreach (var (code, s) in stacks)
        {
            var t = physics.Truth(code, s);
            foreach (var (name, v) in new[] { ("burr", t.BurrUm), ("loadingCoil", t.LoadingCoil), ("loadingCell", t.LoadingCell), ("qTrue", t.QTrueAh), ("qCharge", t.QChargeAh), ("r0", t.R0Ohm), ("iSd25", t.ISd25Ma), ("delta", t.DeltaUm), ("socI", t.SocI) })
            {
                // exact: the hidden double itself never goes out. Only the burr can sit on the 0.001 grid (a die's burr 4 + 1.6e-5 × 525,000 strokes is exactly 12.4), where it is
                // indistinguishable from a quantized P07 burr sample that rounds to it by chance, so only that field may be skipped, and only for a small share (below)
                if (name == "burr" && Math.Round(v, 3) == v) { skipped++; continue; }
                checkedValues++;
                Assert.False(sent.Contains(v), $"{code} {name} = {v:R} 이 보낸 숫자에 있습니다");
            }
        }
        Assert.True(skipped < checkedValues / 50, $"격자 위의 burr 로 건너뛴 {skipped}개 / 확인 {checkedValues}개");
    }

    // ───────────── formation curves as files outside PostgreSQL (report item 16) ─────────────

    /// <summary>Counts the P15 Track-outs MES received, so a run can stop right after the ones a test needs.</summary>
    sealed class FormationCounter(IEquipmentMes inner) : IEquipmentMes
    {
        public int P15;
        public Task<TxnOutcome> TrackInAsync(TrackInRequest r, CancellationToken ct) => inner.TrackInAsync(r, ct);
        public Task<TxnOutcome> StartAsync(StartRequest r, CancellationToken ct) => inner.StartAsync(r, ct);
        public async Task<TxnOutcome> TrackOutAsync(TrackOutRequest r, CancellationToken ct)
        {
            var o = await inner.TrackOutAsync(r, ct);
            if (r.OpId == 15) P15++;
            return o;
        }
        public Task<TxnOutcome> MoveRequestAsync(MoveRequest r, CancellationToken ct) => inner.MoveRequestAsync(r, ct);
        public Task<TxnOutcome> MoveStartAsync(MoveStartRequest r, CancellationToken ct) => inner.MoveStartAsync(r, ct);
        public Task<TxnOutcome> MoveDoneAsync(MoveDoneRequest r, CancellationToken ct) => inner.MoveDoneAsync(r, ct);
        public Task<TxnOutcome> ReportAsync(EquipmentReport r, CancellationToken ct) => inner.ReportAsync(r, ct);
    }

    /// <summary>line1-ci with two trays released, curves written under root, run until both trays' P15 Track-outs are in MES.</summary>
    static async Task<LockstepRig> TwoTraysThroughP15Async(string root, List<string> warnings)
    {
        FormationCounter? counter = null;
        var rig = await LockstepRig.StartLineAsync(Line1ciRun.Seed, Line1ciRun.Until, trays: 2, wrap: m => counter = new FormationCounter(m));
        rig.Factory.Line.Curves = new CurveStore(root, warnings.Add);
        await rig.RunUntilAsync(_ => counter!.P15 >= 2);
        Assert.Equal(2, counter!.P15);
        return rig;
    }

    static string NewFolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vgf-curves-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// Curves on (FactorySim:Curves:Root, here a temporary folder): every P15 reading of the two trays has its gzip CSV at {root}/{equipment}/{seq:D6}/{pos:D2}.csv.gz,
    /// MES linked each one in wip.cell_results.curve_uri as curve://{equipment}/{seq:D6}/{pos:D2} from the Track-out's own equipment, seq and the cell's tray
    /// position, the run's Summary slot 1 says how many were written (curve_count, record only), and the file ends on the end voltage MES stored.
    /// </summary>
    [Fact]
    public async Task Curves_written_and_linked_when_enabled()
    {
        var root = NewFolder();
        try
        {
            var warnings = new List<string>();
            await using var rig = await TwoTraysThroughP15Async(root, warnings);
            Assert.Empty(warnings);
            await using var c = await rig.Db.OpenAsync();
            var rows = (await c.QueryAsync<(string? Uri, string Eq, long Seq, short Pos, double EndV, long Run)>("""
                SELECT r.curve_uri, e.equipment_code, t.seq, b.position, (r.values_extra ->> 'end_v')::float8, r.run_id
                FROM wip.cell_results r JOIN wip.step_results s USING (run_id) JOIN mdm.equipment e ON e.equipment_id = s.equipment_id
                JOIN audit.txn_log t ON t.txn_no = s.out_txn_no
                JOIN wip.carrier_bindings b ON b.unit_id = r.unit_id AND b.from_at <= r.measured_at AND (b.to_at IS NULL OR b.to_at >= r.measured_at)
                WHERE r.op_id = 15
                """)).ToList();
            Assert.InRange(rows.Count, 40, 48);                                            // two trays of 24, less any cell an earlier operation scrapped
            Assert.All(rows, x => Assert.Equal(CurveFiles.Uri(x.Eq, x.Seq, x.Pos), x.Uri));
            var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(root, f)).Order(StringComparer.Ordinal).ToList();
            Assert.Equal(rows.Select(x => CurveFiles.RelativePath(x.Eq, x.Seq, x.Pos)).Order(StringComparer.Ordinal), files);
            foreach (var run in rows.GroupBy(x => x.Run))
                Assert.Equal(run.Count(), await c.ExecuteScalarAsync<double>(
                    "SELECT value_num FROM qual.run_measurements WHERE run_id = @run AND characteristic = 'curve_count' AND op_id = 15", new { run = run.Key }));
            foreach (var x in rows.Take(3))
            {
                Assert.True(CurveFiles.TryParse(x.Uri, out var id));
                var lines = CurveStore.ReadLines(CurveFiles.PathOf(root, id));
                Assert.Equal(CurveFiles.Header, lines[0]);
                Assert.Equal(x.EndV, double.Parse(lines[^1].Split(',')[1], CultureInfo.InvariantCulture));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>
    /// P2 Task 6 on the shared run: each tab welder's uses are the P10 readings MES stored from it since its last PM done (MachineModel.Uses, the horn wear), and
    /// every P10 reading carries the weld window's extras (energy, amplitude, height) and P12's its weights and vacuum, with post = pre + fill to the 0.1 g tag.
    /// </summary>
    [Fact]
    public async Task Welders_count_their_welds_and_readings_carry_the_signatures()
    {
        await using var c = await run.Rig.Db.OpenAsync();
        foreach (var code in new[] { "TAB-1", "TAB-2" })
        {
            var welded = await c.ExecuteScalarAsync<long>("""
                SELECT count(*) FROM wip.cell_results r JOIN wip.step_results s USING (run_id) JOIN mdm.equipment e ON e.equipment_id = s.equipment_id
                WHERE r.op_id = 10 AND e.equipment_code = @code
                  AND r.measured_at > coalesce((SELECT max(p.done_at) FROM eqp.pm_schedules p WHERE p.equipment_id = e.equipment_id), -9223372036854775808)
                """, new { code });
            Assert.True(welded > 0, code);
            Assert.Equal(welded, run.Rig.Factory.Line.MachineOf(code).Model.Uses);
        }
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM wip.cell_results WHERE op_id = 10 AND NOT jsonb_exists_all(values_extra, ARRAY['weld_energy_j', 'amplitude_um', 'post_height_mm'])
            """));
        var fills = (await c.QueryAsync<(double Fill, double Pre, double Post, double Vacuum)>("""
            SELECT value_num, (values_extra ->> 'pre_weight_g')::float8, (values_extra ->> 'post_weight_g')::float8, (values_extra ->> 'vacuum_kpa')::float8
            FROM wip.cell_results WHERE op_id = 12
            """)).ToList();
        Assert.True(fills.Count > 100, $"P12 측정 {fills.Count}개");
        Assert.All(fills, f => Assert.InRange(f.Post - f.Pre - f.Fill, -0.11, 0.11)); // each rounded on its own tag: pre and post to 0.1 g, fill to 0.01 g
        Assert.All(fills, f => Assert.InRange(f.Vacuum, -100, -90));
    }

    /// <summary>Curves off (the default, an empty FactorySim:Curves:Root): the shared run wrote no curve, P15 sends no Summary, and every curve_uri is null.</summary>
    [Fact]
    public async Task Curves_off_by_default_leave_uri_null()
    {
        Assert.Null(run.Rig.Factory.Line.Curves);
        Assert.Equal("", new FactorySim.FactorySimSettings().Curves.Root);
        await using var c = await run.Rig.Db.OpenAsync();
        Assert.True(await c.ExecuteScalarAsync<long>("SELECT count(*) FROM wip.cell_results WHERE op_id = 15") > 100);
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM wip.cell_results WHERE curve_uri IS NOT NULL"));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM qual.run_measurements WHERE characteristic = 'curve_count'"));
    }

    /// <summary>
    /// A root the equipment cannot write (a read-only folder, as a full disk would be): the Track-outs go through ACCEPT, the run says curve_count 0, every
    /// curve_uri is null, no file is left, and FactorySim logs one warning line for the whole run of failures (not one per Track-out or per cell).
    /// </summary>
    [Fact, System.Runtime.Versioning.UnsupportedOSPlatform("windows")] // a read-only folder by Unix mode; the project runs on macOS and Linux
    public async Task Curve_write_failure_leaves_uri_null()
    {
        var root = NewFolder();
        try
        {
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var warnings = new List<string>();
            await using var rig = await TwoTraysThroughP15Async(root, warnings);
            Assert.Single(warnings);
            Assert.Contains(root, warnings[0]);
            Assert.All(rig.Lines.Select(l => l.Split('|')).Where(f => f[2].StartsWith("RACK-", StringComparison.Ordinal) && f[3] == "track_out"), f => Assert.Equal("ACCEPT", f[6])); // the racks' Track-outs, P15's among them
            await using var c = await rig.Db.OpenAsync();
            Assert.True(await c.ExecuteScalarAsync<long>("SELECT count(*) FROM wip.cell_results WHERE op_id = 15") >= 40);
            Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM wip.cell_results WHERE curve_uri IS NOT NULL"));
            Assert.Equal([0.0, 0.0], await c.QueryAsync<double>("SELECT value_num FROM qual.run_measurements WHERE characteristic = 'curve_count' ORDER BY run_id"));
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// Curves never block production (carry note C10): a curve that cannot even be built (here a missing value, as any exception would be) makes the Track-out's
    /// count 0 with one warning line, exactly like a write that fails; the next good Track-out writes again and says so.
    /// </summary>
    [Fact]
    public void Curve_build_failure_counts_zero_and_warns_once()
    {
        var root = NewFolder();
        try
        {
            var warnings = new List<string>();
            var store = new CurveStore(root, warnings.Add);
            IReadOnlyList<(int, IReadOnlyList<CurvePoint>)> Broken() => throw new InvalidOperationException("P15 자리 3 에 end_v 값이 없어 곡선을 만들 수 없습니다.");
            Assert.Equal(0, store.WriteTrackOut("RACK-01", 1, Broken));
            Assert.Equal(0, store.WriteTrackOut("RACK-01", 2, Broken));
            Assert.Single(warnings);
            Assert.Contains("end_v", warnings[0]);
            Assert.Equal(2, store.FailedTrackOuts);
            Assert.Equal(1, store.WriteTrackOut("RACK-01", 3, () => [(1, [new CurvePoint(0, 3.5, 16, 25)])]));
            Assert.Equal(2, warnings.Count);
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>
    /// A temporary file a killed FactorySim left behind (carry note C11) is removed when the store is made; finished curves stay. A written curve is flushed to the
    /// disk before its rename, so a crash cannot leave a renamed but empty file.
    /// </summary>
    [Fact]
    public void Store_removes_stale_temporary_files_at_start()
    {
        var root = NewFolder();
        try
        {
            var dir = Path.Combine(root, "RACK-01", "000001");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "01.csv.gz.tmp"), "half");
            File.WriteAllText(Path.Combine(dir, "02.csv.gz"), "kept");
            _ = new CurveStore(root, _ => { });
            Assert.Equal([Path.Combine(dir, "02.csv.gz")], Directory.GetFiles(root, "*", SearchOption.AllDirectories));
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>Carry note C17: a cleanup that fails (here a folder the process may not list) is a warning line, never a store that cannot be made.</summary>
    [Fact]
    public void Store_is_made_when_cleanup_fails()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = NewFolder();
        var locked = Path.Combine(root, "RACK-01");
        Directory.CreateDirectory(locked);
        try
        {
            File.SetUnixFileMode(locked, UnixFileMode.None);
            var warnings = new List<string>();
            var store = new CurveStore(root, warnings.Add);
            Assert.Equal(Path.GetFullPath(root), store.Root);
            Assert.Single(warnings);
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(root, true);
        }
    }

    static IEnumerable<double> Numbers(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var stack = new Stack<JsonElement>([doc.RootElement.Clone()]);
        while (stack.TryPop(out var e))
            switch (e.ValueKind)
            {
                case JsonValueKind.Object: foreach (var p in e.EnumerateObject()) stack.Push(p.Value); break;
                case JsonValueKind.Array: foreach (var x in e.EnumerateArray()) stack.Push(x); break;
                case JsonValueKind.Number: yield return e.GetDouble(); break;
            }
    }
}
