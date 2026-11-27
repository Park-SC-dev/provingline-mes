using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace Api.Tests;

/// <summary>
/// a run's Summary values (roll, batch and tray summaries, PlcUnits.SummarySlots) are stored per characteristic in qual.run_measurements and judged by
/// MES with the judged_by 'mes' rows of mdm.op_characteristics (SummaryJudge). A summary NG never scraps anything: it places a quality Hold on the run's lot and on
/// every open lot made from it (wip.material_edges), so their next Track-in is refused HOLD. In Task 1 only P11's peel sample has a MES row; the tests that need
/// one elsewhere (P03 loading, P05 width) make it themselves, as Tasks 2 and 8 will in the seed.
/// </summary>
public class SummaryTests
{
    static readonly InputUse[] AnodeSlurry = [new("ML-GRAPHITE-01", 1400), new("ML-CMC-01", 50), new("ML-CB-01", 1050)];
    const string AnodeFoil = "ML-CU-FOIL-01";

    static readonly double[] P03Values = [20.0, 19.7, 20.3, 0.12, 1000, 58.9, 60, 1.5];

    static IReadOnlyList<SummaryReading> P03(double loading = 20.0) =>
        [.. PlcUnits.SummarySlots[3].Select((ch, i) => new SummaryReading(ch, i == 0 ? loading : P03Values[i]))];

    /// <summary>P01 mixing into a tank and P03 started on the batch and the foil: what a P03 Track-out needs. The mother roll's lot is LOT-MR-C-000001.</summary>
    static async Task<Line1> CoatingStartedAsync()
    {
        var p = await Line1.CreateAsync();
        await p.RunAsync("MIX-C1", "LOT-BATCH-C-000001", 1, 100, NewLots.SlurryBatchKg, declare: ["ML-NCM-01", "ML-PVDF-01", "ML-NMP-01"], newUnit: "BATCH-C-000001",
            inputs: [new("ML-NCM-01", 1400), new("ML-PVDF-01", 50), new("ML-NMP-01", 1050)], toEquipment: "TANK-2");
        await p.InOkAsync("COAT-C1", "LOT-MR-C-000001", 3, 300, inputs: ["BATCH-C-000001", "ML-AL-FOIL-01"], newUnit: "MR-C-000001");
        await p.StartOkAsync("COAT-C1", "LOT-MR-C-000001", 3, 301);
        return p;
    }

    static TrackOutRequest CoatOut(Line1 p, IReadOnlyList<SummaryReading>? summary) =>
        p.Out("COAT-C1", "LOT-MR-C-000001", 3, 310, NewLots.MotherRollM, inputs: [new("BATCH-C-000001", 2500), new("ML-AL-FOIL-01", 3000)]) with { Summary = summary };

    /// <summary>A tray lot through P08, P09, P10 and started at P11 (PKG-1), its cells to be CELL-00000001..24. Same chain as Seal_pressure_out_of_window_is_seal_leak.</summary>
    static async Task<Line1> PackagingStartedAsync()
    {
        var p = await Line1.CreateAsync();
        await p.CoilAsync("C", 1, 100);
        await p.CoilAsync("A", 1, 120);
        await p.RunAsync("STK-1", "LOT-T-00001", 8, 200, 24, carrier: "T-00001", declare: ["COIL-C-000001", "COIL-A-000001", "ML-SEPARATOR-01"], first: 1,
            cells: Line1.Cells(8, Line1.All()));
        await p.RunAsync("HIPOT-1", "LOT-T-00001", 9, 1200, 24, cells: Line1.Cells(9, Line1.All()));
        await p.RunAsync("TAB-1", "LOT-T-00001", 10, 1400, 24, declare: ["ML-TAB-01"], cells: Line1.Cells(10, Line1.All()));
        await p.InOkAsync("PKG-1", "LOT-T-00001", 11, 1600, inputs: ["ML-POUCH-FILM-01"]);
        await p.StartOkAsync("PKG-1", "LOT-T-00001", 11, 1601);
        return p;
    }

    static TrackOutRequest PackOut(Line1 p, IReadOnlyList<SummaryReading>? summary) =>
        p.Out("PKG-1", "LOT-T-00001", 11, 1610, 24, first: 1, cells: Line1.Cells(11, Line1.All())) with { Summary = summary };

    /// <summary>What Tasks 2 and 8 put in the seed: the characteristic judged by MES with a limit and a Hold cause, and its spec row from the seed's change request.</summary>
    static async Task MesLimitAsync(Line1 p, int op, string characteristic, double? lsl, double? usl, string reason)
    {
        await p.Exec("UPDATE mdm.op_characteristics SET judged_by = 'mes', rule = 'limit', ng_reason = @reason WHERE op_id = @op AND characteristic = @characteristic",
            new { op = (short)op, characteristic, reason });
        await p.Exec("""
            INSERT INTO mdm.spec_limits (op_id, characteristic, lsl, usl, valid_from, change_request_id)
            SELECT @op, @characteristic, @lsl, @usl, effective_at, change_request_id FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial'
            """, new { op = (short)op, characteristic, lsl, usl });
    }

    static Task<List<string>> ActiveHolds(Line1 p) => p.Rows<string>("""
        SELECT l.lot_code || '|' || h.reason_code || '|' || h.hold_kind || '|' || h.placed_at FROM qual.holds h JOIN wip.lots l USING (lot_id)
        WHERE h.status = 'active' ORDER BY 1
        """);

    static async Task AssertHoldRefusal(Line1 p, string eq, string lot, int op, long ts, string[]? inputs = null, int slot = 1, string? group = null)
    {
        var a = await p.InAsync(eq, lot, op, ts, slot: slot, inputs: inputs, group: group);
        Assert.Equal(HandshakeDecision.Reject, a.Decision);
        Assert.Contains(a.Reasons, r => r.Code == ReasonCodes.Hold);
    }

    [Fact]
    public async Task Summary_is_stored_per_characteristic()
    {
        await using var p = await CoatingStartedAsync();
        var r = CoatOut(p, P03());
        await p.OutOkAsync(r);
        // one row per value, under its characteristic, as sent; measured at the Track-out time, on the run; the mean loading judged by MES with the seed's row
        // (LOADING_OOS 19.6–20.4, 0017), the other seven recorded: OK, no spec row
        var rows = await p.Rows<(string Ch, double Value, string Result, bool Spec, long At, short Op)>("""
            SELECT m.characteristic, m.value_num, m.result, m.spec_limit_id IS NOT NULL, m.measured_at, m.op_id FROM qual.run_measurements m
            JOIN wip.step_results s USING (run_id) WHERE s.op_id = 3 ORDER BY (SELECT oc.slot FROM mdm.op_characteristics oc WHERE oc.op_id = 3 AND oc.characteristic = m.characteristic)
            """);
        Assert.Equal(PlcUnits.SummarySlots[3].Select((ch, i) => (ch, P03Values[i], "OK", i == 0, 310L, (short)3)), rows);
        Assert.Empty(await ActiveHolds(p));
        // the same number again: the stored answer, nothing stored twice
        await p.OutOkAsync(r);
        Assert.Equal(8, await p.Sql<long>("SELECT count(*) FROM qual.run_measurements WHERE op_id = 3"));
        Assert.Equal(0, await p.Sql<long>("SELECT violations FROM ops.run_invariants() WHERE invariant_id = 'INV-M7'"));
        // append only: a stored summary is never changed
        await Assert.ThrowsAnyAsync<Exception>(() => p.Exec("UPDATE qual.run_measurements SET value_num = 1"));
    }

    [Fact]
    public async Task Absent_summary_slot_is_not_stored()
    {
        // P11 sends its peel sample on one tray in ten: the others carry SummaryMask 0, which decodes as no summary (Contracts.Tests) and stores nothing
        await using var p = await PackagingStartedAsync();
        await p.OutOkAsync(PackOut(p, null));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM qual.run_measurements WHERE op_id = 11"));
        Assert.Empty(await ActiveHolds(p));
    }

    [Fact]
    public async Task Summary_ng_holds_the_lot()
    {
        // P03 loading 19.3 mg/cm2 against the seed's MES lower limit of 19.6 (0017): the mother roll's lot is held LOADING_OOS; the run and its roll go on (a
        // summary NG scraps nothing)
        await using var p = await CoatingStartedAsync();
        await p.OutOkAsync(CoatOut(p, P03(loading: 19.3)));
        Assert.Equal(["LOT-MR-C-000001|LOADING_OOS|quality|310"], await ActiveHolds(p));
        Assert.Equal("loading_mg_cm2|NG|19.3", await p.Sql<string>("""
            SELECT m.characteristic || '|' || m.result || '|' || m.value_num FROM qual.run_measurements m
            JOIN mdm.spec_limits s USING (spec_limit_id) WHERE s.characteristic = 'loading_mg_cm2' AND s.lsl = 19.6
            """));
        Assert.Equal(7, await p.Sql<long>("SELECT count(*) FROM qual.run_measurements WHERE result = 'OK' AND spec_limit_id IS NULL"));
        Assert.Equal("wait|4|3000", await p.Sql<string>("SELECT status || '|' || step_no || '|' || qty FROM wip.lots WHERE lot_code = 'LOT-MR-C-000001'"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM wip.unit_scraps"));
        // the Hold is the Track-out's own doing: placed by MES in the Track-out transaction
        Assert.Equal("TrackOut|MES", await p.Sql<string>("SELECT t.txn_kind || '|' || h.placed_by FROM qual.holds h JOIN audit.txn_log t ON t.txn_no = h.placed_txn_no"));
        // its next step is refused HOLD (INV-H1)
        await AssertHoldRefusal(p, "CAL-C1", "LOT-MR-C-000001", 4, 400);
        Assert.Equal(0, await p.Sql<long>("SELECT violations FROM ops.run_invariants() WHERE invariant_id = 'INV-M7'"));
    }

    [Fact]
    public async Task Summary_ng_holds_the_descendant_lots()
    {
        // P05 width NG on the mother roll: the four slit rolls this same Track-out made are lots of their own already (wip.material_edges mother → slit), so they
        // are held too and P06 refuses them; a lot made from none of it is not held
        await using var p = await Line1.CreateAsync();
        await MesLimitAsync(p, 5, "width_mm", 162.5, 163.5, "Q-YIELD");
        await p.RollLotAt("MR-C-000001", 3, 5, 3000);
        await p.RollLotAt("SLIT-C-000099", 4, 6, 3000);
        await p.InOkAsync("SLIT-C1", "LOT-MR-C-000001", 5, 100);
        await p.StartOkAsync("SLIT-C1", "LOT-MR-C-000001", 5, 101);
        await p.OutOkAsync(p.Out("SLIT-C1", "LOT-MR-C-000001", 5, 110, 3000, first: 1) with { Summary = [new("width_mm", 164.0), new("line_speed_m_min", 80)] });
        Assert.Equal(new[] { "LOT-MR-C-000001", "LOT-SLIT-C-000001", "LOT-SLIT-C-000002", "LOT-SLIT-C-000003", "LOT-SLIT-C-000004" }.Select(l => $"{l}|Q-YIELD|quality|110"),
            await ActiveHolds(p));
        await AssertHoldRefusal(p, "VD-1", "LOT-SLIT-C-000002", 6, 200, slot: 1, group: "DRY-000001");
        await p.InOkAsync("VD-1", "LOT-SLIT-C-000099", 6, 210, slot: 2, group: "DRY-000002");
    }

    /// <summary>
    /// P06's moisture is the dry batch's one Karl Fischer sample, sent with the batch's first Track-out only. Above the seed's 400 ppm (DRY_MOISTURE,
    /// 0017) it holds every lot of the batch (same run_group_id on VD-1), the rolls still in the dryer included; their own Track-outs (no Summary) still go through.
    /// A roll of another batch is not held.
    /// </summary>
    [Fact]
    public async Task Moisture_ng_holds_every_lot_of_the_dry_batch()
    {
        await using var p = await Line1.CreateAsync();
        foreach (var n in new[] { 1, 2, 3, 9 }) await p.RollLotAt($"SLIT-C-00000{n}", 4, 6, 3000);
        for (var k = 1; k <= 3; k++) await p.InOkAsync("VD-1", $"LOT-SLIT-C-00000{k}", 6, 100 + k, slot: k, group: "DRY-000001");
        for (var k = 1; k <= 3; k++) await p.StartOkAsync("VD-1", $"LOT-SLIT-C-00000{k}", 6, 110 + k);
        await p.OutOkAsync(p.Out("VD-1", "LOT-SLIT-C-000001", 6, 200, 3000) with { Summary = [new("moisture_ppm", 450)] });
        Assert.Equal(new[] { 1, 2, 3 }.Select(k => $"LOT-SLIT-C-00000{k}|DRY_MOISTURE|quality|200"), await ActiveHolds(p));
        Assert.Equal("moisture_ppm|450|NG|400", await p.Sql<string>(
            "SELECT m.characteristic || '|' || m.value_num || '|' || m.result || '|' || s.usl FROM qual.run_measurements m JOIN mdm.spec_limits s USING (spec_limit_id)"));
        await p.OutOkAsync(p.Out("VD-1", "LOT-SLIT-C-000002", 6, 201, 3000));
        await p.OutOkAsync(p.Out("VD-1", "LOT-SLIT-C-000003", 6, 202, 3000));
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM qual.run_measurements"));
        Assert.Equal(3, await p.Sql<long>("SELECT count(*) FROM qual.holds"));
        Assert.Equal(0, await p.Sql<long>("SELECT violations FROM ops.run_invariants() WHERE invariant_id = 'INV-M7'"));
    }

    /// <summary>
    /// P2 Task 2 fix 1: P01 solids below the seed's 70 % (SLURRY_QC) hold the batch lot and, since P03 tracks in with no lot and checks the Holds of its declared
    /// inputs' units only, the batch's own unit too: the coater's Track-in declaring that batch is refused HOLD.
    /// </summary>
    [Fact]
    public async Task Slurry_qc_ng_holds_the_batch_so_coating_it_is_refused()
    {
        await using var p = await Line1.CreateAsync();
        await p.InOkAsync("MIX-C1", "LOT-BATCH-C-000001", 1, 100, inputs: ["ML-NCM-01", "ML-PVDF-01", "ML-NMP-01"], newUnit: "BATCH-C-000001");
        await p.StartOkAsync("MIX-C1", "LOT-BATCH-C-000001", 1, 101);
        await p.OutOkAsync(p.Out("MIX-C1", "LOT-BATCH-C-000001", 1, 110, NewLots.SlurryBatchKg,
            inputs: [new("ML-NCM-01", 1400), new("ML-PVDF-01", 50), new("ML-NMP-01", 1050)], toEquipment: "TANK-2") with { Summary = [new("solid_pct", 69.0), new("viscosity_cp", 10000)] });
        Assert.Equal(["LOT-BATCH-C-000001|SLURRY_QC|quality|110"], await ActiveHolds(p));
        Assert.Equal("BATCH-C-000001|SLURRY_QC", await p.Sql<string>(
            "SELECT u.unit_code || '|' || h.reason_code FROM qual.holds h JOIN wip.units u USING (unit_id) WHERE h.scope_kind = 'unit' AND h.status = 'active'"));
        var a = await p.InAsync("COAT-C1", "LOT-MR-C-000001", 3, 100_000, inputs: ["BATCH-C-000001", "ML-AL-FOIL-01"], newUnit: "MR-C-000001");
        Assert.Equal(HandshakeDecision.Reject, a.Decision);
        Assert.Contains(a.Reasons, r => r.Code == ReasonCodes.Hold);
    }

    /// <summary>
    /// Carry note C1 (fix 5): a summary NG on a lot from which an open lot was already made before this Track-out (impossible by routing; forged here with a
    /// material edge) is refused CHECK_FAILED, a stored decision the Gateway does not retry, never a 500. The same lot's in-spec summary is accepted.
    /// </summary>
    [Fact]
    public async Task Summary_ng_with_an_older_descendant_lot_is_refused()
    {
        await using var p = await CoatingStartedAsync();
        await p.RollLotAt("SLIT-C-000777", 4, 6, 3000);
        await p.Exec("""
            INSERT INTO wip.material_edges (parent_id, child_id, parent_rank, child_rank, qty, occurred_at)
            SELECT m.unit_id, s.unit_id, 3, 4, 3000, 305 FROM wip.units m, wip.units s WHERE m.unit_code = 'MR-C-000001' AND s.unit_code = 'SLIT-C-000777'
            """);
        var (body, _) = await p.SendAsync(CoatOut(p, P03(loading: 19.3)));
        Assert.Equal(TxnDecision.Reject, body.Decision);
        Assert.Contains(body.Reasons, r => (r.Code, r.Observed, r.Expected) == (ReasonCodes.CheckFailed, "summary_ng_descendant_lots=1", "summary_ng_descendant_lots=0"));
        Assert.Empty(await ActiveHolds(p));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM qual.run_measurements WHERE op_id = 3"));
        await p.OutOkAsync(CoatOut(p, P03()));
    }

    /// <summary>the four electrode values MES judges, with their seed rows and Hold reasons (0017), and every other electrode summary recorded.</summary>
    [Fact]
    public async Task Electrode_summaries_judged_by_mes_have_seed_rows_and_hold_reasons()
    {
        await using var p = await Line1.CreateAsync();
        Assert.Equal(new[] { "1|solid_pct|70|75|SLURRY_QC|hold", "3|loading_mg_cm2|19.6|20.4|LOADING_OOS|hold", "4|thickness_um|55.91|61.91|THICKNESS_OOS|hold", "6|moisture_ppm||400|DRY_MOISTURE|hold" },
            await p.Rows<string>("""
                SELECT oc.op_id || '|' || oc.characteristic || '|' || coalesce(s.lsl::text, '') || '|' || coalesce(s.usl::text, '') || '|' || oc.ng_reason || '|' || r.category
                FROM mdm.op_characteristics oc JOIN mdm.spec_limits s USING (op_id, characteristic) JOIN mdm.reason_codes r ON r.reason_code = oc.ng_reason
                WHERE oc.area = 'summary' AND oc.judged_by = 'mes' AND oc.op_id <= 7 ORDER BY oc.op_id
                """));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM mdm.op_characteristics WHERE area = 'summary' AND op_id <= 7 AND judged_by NOT IN ('mes', 'record')"));
    }

    [Fact]
    public async Task Peel_sample_below_40_holds_the_tray_lot()
    {
        // P11's peel sample (one tray in ten, 95 ± 5 N/15mm [E]) against the seed's MES lower limit 40 N/15mm: 35 holds the tray lot as SEAL_PEEL_LOW, the
        // cells stay (the sample is virtual, no cell is torn off) and P12 refuses the lot
        await using var p = await PackagingStartedAsync();
        await p.OutOkAsync(PackOut(p, [new("peel_n_15mm", 35)]));
        Assert.Equal(["LOT-T-00001|SEAL_PEEL_LOW|quality|1610"], await ActiveHolds(p));
        Assert.Equal("peel_n_15mm|35|NG|40", await p.Sql<string>(
            "SELECT m.characteristic || '|' || m.value_num || '|' || m.result || '|' || s.lsl FROM qual.run_measurements m JOIN mdm.spec_limits s USING (spec_limit_id) WHERE m.op_id = 11"));
        Assert.Equal(24, await p.Sql<long>("SELECT count(*) FROM wip.carrier_bindings b JOIN wip.units u USING (unit_id) WHERE b.to_at IS NULL AND u.unit_rank = 7"));
        Assert.Equal("hold", await p.Sql<string>("SELECT category FROM mdm.reason_codes WHERE reason_code = 'SEAL_PEEL_LOW'"));
        await AssertHoldRefusal(p, "FILL-1", "LOT-T-00001", 12, 1700, inputs: ["ML-ELECTROLYTE-01"]);
        Assert.Equal(0, await p.Sql<long>("SELECT violations FROM ops.run_invariants() WHERE invariant_id = 'INV-M7'"));
    }

    [Fact]
    public async Task Peel_sample_in_spec_is_stored_ok_with_its_spec_row()
    {
        await using var p = await PackagingStartedAsync();
        await p.OutOkAsync(PackOut(p, [new("peel_n_15mm", 95.5)]));
        Assert.Equal("peel_n_15mm|95.5|OK|40", await p.Sql<string>(
            "SELECT m.characteristic || '|' || m.value_num || '|' || m.result || '|' || s.lsl FROM qual.run_measurements m JOIN mdm.spec_limits s USING (spec_limit_id) WHERE m.op_id = 11"));
        Assert.Empty(await ActiveHolds(p));
        // exactly on the limit is OK, as for a cell (CellJudge.Judge)
        Assert.Equal("OK", Assert.Single(Plant.Mes.TrackOut.SummaryJudge.Judge([new("peel_n_15mm", 40)], [new(1, "peel_n_15mm", 40, null, 1)])).Result);
        Assert.Equal("OK", Assert.Single(Plant.Mes.TrackOut.SummaryJudge.Judge([new("peel_n_15mm", 1)], [])).Result); // no MES row: recorded, OK
    }

    [Fact]
    public async Task Summary_the_operation_does_not_have_is_refused()
    {
        // a characteristic with no summary row at the operation (an unnamed PLC slot decodes as "summary.k") is refused, never stored or dropped
        await using var p = await PackagingStartedAsync();
        var (body, _) = await p.SendAsync(PackOut(p, [new("summary.2", 0.007)]));
        var reason = Assert.Single(body.Reasons);
        Assert.Equal((ReasonCodes.CheckFailed, "summary=summary.2;characteristic=none", "summary=peel_n_15mm"), (reason.Code, reason.Observed, reason.Expected));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM qual.run_measurements WHERE op_id = 11"));
        // the same characteristic twice is no request at all
        var twice = await p.SendOutcomeAsync(PackOut(p, [new("peel_n_15mm", 95), new("peel_n_15mm", 96)]));
        Assert.IsType<TxnOutcome.Invalid>(twice);
    }

    // ───────────── required summaries (final review item 2, 0024) ─────────────

    /// <summary>
    /// A required MES-judged summary missing from the Track-out is no OK: P08's dew point (every_run) absent places a quality Hold SUMMARY_MISSING on the tray lot,
    /// the run itself goes on (nothing scrapped, nothing stored), and the lot's next Track-in is refused HOLD. The same Track-out with the dew point places none.
    /// </summary>
    [Fact]
    public async Task Required_summary_absent_holds_the_lot()
    {
        await using var p = await Line1.CreateAsync();
        await p.CoilAsync("C", 1, 100);
        await p.CoilAsync("A", 1, 120);
        await p.InOkAsync("STK-1", "LOT-T-00001", 8, 200, carrier: "T-00001", inputs: ["COIL-C-000001", "COIL-A-000001", "ML-SEPARATOR-01"]);
        await p.StartOkAsync("STK-1", "LOT-T-00001", 8, 201);
        await p.OutOkAsync(p.Out("STK-1", "LOT-T-00001", 8, 210, 24, first: 1, cells: Line1.Cells(8, Line1.All())) with { Summary = null });
        Assert.Equal(["LOT-T-00001|SUMMARY_MISSING|quality|210"], await ActiveHolds(p));
        Assert.Equal("hold", await p.Sql<string>("SELECT category FROM mdm.reason_codes WHERE reason_code = 'SUMMARY_MISSING'"));
        Assert.Equal("TrackOut|MES", await p.Sql<string>("SELECT t.txn_kind || '|' || h.placed_by FROM qual.holds h JOIN audit.txn_log t ON t.txn_no = h.placed_txn_no"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM qual.run_measurements"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM wip.unit_scraps"));
        await AssertHoldRefusal(p, "HIPOT-1", "LOT-T-00001", 9, 1200);
    }

    [Fact]
    public async Task Required_summary_present_and_ok_places_no_hold()
    {
        await using var p = await Line1.CreateAsync();
        await p.CoilAsync("C", 1, 100);
        await p.CoilAsync("A", 1, 120);
        await p.InOkAsync("STK-1", "LOT-T-00001", 8, 200, carrier: "T-00001", inputs: ["COIL-C-000001", "COIL-A-000001", "ML-SEPARATOR-01"]);
        await p.StartOkAsync("STK-1", "LOT-T-00001", 8, 201);
        await p.OutOkAsync(p.Out("STK-1", "LOT-T-00001", 8, 210, 24, first: 1, cells: Line1.Cells(8, Line1.All())) with { Summary = [new("dew_point_c", -45)] });
        Assert.Empty(await ActiveHolds(p));
        Assert.Equal("dew_point_c|OK", await p.Sql<string>("SELECT characteristic || '|' || result FROM qual.run_measurements"));
    }

    /// <summary>P11's peel sample is MES-judged but not required (one tray in ten): a Track-out without it places no Hold (Absent_summary_slot_is_not_stored too).</summary>
    [Fact]
    public async Task Peel_sample_is_not_required()
    {
        await using var p = await PackagingStartedAsync();
        await p.OutOkAsync(PackOut(p, null));
        Assert.Empty(await ActiveHolds(p));
        Assert.Equal(["1|solid_pct|cathode", "3|loading_mg_cm2|cathode", "4|thickness_um|cathode", "6|moisture_ppm|group_first", "8|dew_point_c|every_run", "16|temp_avg_c|every_run"],
            await p.Rows<string>("SELECT op_id || '|' || characteristic || '|' || required FROM mdm.op_characteristics WHERE required IS NOT NULL ORDER BY op_id"));
    }

    /// <summary>
    /// P03's loading is required on cathode equipment only (0024 'cathode'): an anode roll reports the line speed alone (FactorySim, no sourced anode loading), and
    /// COAT-A1's Track-out without the loading places no Hold. The cathode coater's Track-out without it is held SUMMARY_MISSING.
    /// </summary>
    [Fact]
    public async Task Anode_coating_without_loading_places_no_hold()
    {
        await using var p = await Line1.CreateAsync();
        await p.RollLotAt("MR-A-000001", 3, 4, 3000);
        await p.RollLotAt("MR-C-000001", 3, 4, 3000);
        await p.InOkAsync("CAL-A1", "LOT-MR-A-000001", 4, 100);
        await p.StartOkAsync("CAL-A1", "LOT-MR-A-000001", 4, 101);
        await p.OutOkAsync(p.Out("CAL-A1", "LOT-MR-A-000001", 4, 110, 3000) with { Summary = [new("line_speed_m_min", 80)] });
        Assert.Empty(await ActiveHolds(p));
        await p.InOkAsync("CAL-C1", "LOT-MR-C-000001", 4, 200);
        await p.StartOkAsync("CAL-C1", "LOT-MR-C-000001", 4, 201);
        await p.OutOkAsync(p.Out("CAL-C1", "LOT-MR-C-000001", 4, 210, 3000) with { Summary = [new("line_speed_m_min", 80)] });
        Assert.Equal(["LOT-MR-C-000001|SUMMARY_MISSING|quality|210"], await ActiveHolds(p));

        // and the coater itself: COAT-A1 sends no loading, no Hold
        await using var q = await Line1.CreateAsync();
        await q.InOkAsync("MIX-A1", "LOT-BATCH-A-000001", 1, 100, inputs: AnodeSlurry.Select(x => x.UnitCode).ToArray(), newUnit: "BATCH-A-000001");
        await q.StartOkAsync("MIX-A1", "LOT-BATCH-A-000001", 1, 101);
        await q.OutOkAsync(q.Out("MIX-A1", "LOT-BATCH-A-000001", 1, 110, NewLots.SlurryBatchKg, inputs: AnodeSlurry, toEquipment: "TANK-1") with { Summary = null });
        await q.InOkAsync("COAT-A1", "LOT-MR-A-000001", 3, 300, inputs: ["BATCH-A-000001", AnodeFoil], newUnit: "MR-A-000001");
        await q.StartOkAsync("COAT-A1", "LOT-MR-A-000001", 3, 301);
        await q.OutOkAsync(q.Out("COAT-A1", "LOT-MR-A-000001", 3, 310, NewLots.MotherRollM, inputs: [new("BATCH-A-000001", 2500), new(AnodeFoil, 3000)])
            with { Summary = [new("line_speed_m_min", 60)] });
        Assert.Empty(await ActiveHolds(q));
    }
}
