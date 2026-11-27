using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>
/// Task 8: P24 and P25 at their smallest (J5, J21, J35). The warehouse crane takes the oldest finished tray out by FIFO, MoveDone at DOCK-1 ships it in the same
/// transaction (a SYS Ship, one shipment, its cells, the lot done, the tray empty again) and opens no placement; a held tray stays in the warehouse.
/// </summary>
public class ShipTests
{
    const string W1 = Logistics.W1;
    static readonly string[] StackInputs = ["COIL-C-000001", "COIL-A-000001", "ML-SEPARATOR-01"];

    /// <summary>
    /// A tray lot waiting at the operation with qty real cells (rank 7, each tied to a stack in wip.cells, as P11 leaves them) at positions 1..qty.
    /// The stacks have no coil lineage, so a line built with this is not for the invariant checks (INV-G4).
    /// </summary>
    internal static Task CellTrayAt(Line1 p, string lot, string tray, int op, int qty = 24) => p.Exec("""
        INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, carrier_id)
        SELECT @lot, 'tray', (SELECT product_id FROM mdm.products), 1, @op, @qty, @qty, 0, carrier_id FROM wip.carriers WHERE carrier_code = @tray;
        INSERT INTO wip.units (unit_code, unit_rank, born_at) SELECT @lot || '-S' || g, 6, 0 FROM generate_series(1, @qty) g;
        INSERT INTO wip.units (unit_code, unit_rank, born_at) SELECT @lot || '-C' || g, 7, 0 FROM generate_series(1, @qty) g;
        INSERT INTO wip.cells (cell_id, stack_id)
        SELECT c.unit_id, s.unit_id FROM generate_series(1, @qty) g JOIN wip.units c ON c.unit_code = @lot || '-C' || g JOIN wip.units s ON s.unit_code = @lot || '-S' || g;
        INSERT INTO wip.carrier_bindings (carrier_id, position, unit_id, from_at)
        SELECT (SELECT carrier_id FROM wip.carriers WHERE carrier_code = @tray), g, u.unit_id, 0 FROM generate_series(1, @qty) g JOIN wip.units u ON u.unit_code = @lot || '-C' || g;
        """, new { lot, tray, op = (short)op, qty });

    /// <summary>Final inspection on the FIN machine (in at, out at + 10), then the warehouse crane stores the tray. Returns the warehouse slot.</summary>
    internal static async Task<string> InspectedAndStoredAsync(Line1 p, string lot, string tray, long at, string fin = "FIN-1")
    {
        await CellTrayAt(p, lot, tray, 23);
        await p.RunAsync(fin, lot, 23, at, 24, cells: Line1.Cells(23, Line1.All()));
        Assert.Equal($"{fin}-PORT", await p.WhereAsync(tray)); // a crane picks it up after P23 (J34)
        var (_, slot) = await p.MoveAsync(W1, tray, $"{fin}-PORT", at + 10);
        return slot;
    }

    /// <summary>Warehouse aging P24 in the slot's position, in at inAt, done at outAt.</summary>
    internal static async Task AgedAsync(Line1 p, string lot, string slot, long inAt, long outAt)
    {
        await p.InOkAsync("WH-1", lot, 24, inAt, slot: int.Parse(slot["WH-".Length..]));
        await p.StartOkAsync("WH-1", lot, 24, inAt + 1);
        await p.OutOkAsync(p.Out("WH-1", lot, 24, outAt, 24));
    }

    internal static Task HoldLot(Line1 p, string lot, long at) => p.Exec("""
        WITH t AS (INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, unit_ref, actor, actor_role, reason_code, factory_at)
                   VALUES ('SYS-Hold-' || @lot || '-22-' || @at, 'Hold', 'SYS', decode(repeat('00', 32), 'hex'), '{}', @lot, 'MES', 'system', 'Q-TIME', @at) RETURNING txn_no)
        INSERT INTO qual.holds (hold_kind, scope_kind, lot_id, reason_code, placed_by, placed_at, placed_txn_no)
        SELECT 'quality', 'lot', (SELECT lot_id FROM wip.lots WHERE lot_code = @lot), 'Q-TIME', 'MES', @at, txn_no FROM t
        """, new { lot, at });

    const string Shipments = """
        SELECT s.shipment_code || '|' || l.lot_code || '|' || c.customer_code || '|' || s.shipped_at || '|' || s.soc_pct || '|' || (SELECT count(*) FROM inv.shipment_items i WHERE i.shipment_id = s.shipment_id)
        FROM inv.shipments s JOIN audit.txn_log t ON t.txn_no = s.txn_no JOIN wip.lots l ON l.lot_code = t.unit_ref JOIN mdm.customers c ON c.customer_id = s.customer_id
        ORDER BY s.shipment_id
        """;

    [Fact]
    public async Task Ship_takes_oldest_finished_tray_first()
    {
        await using var p = await Line1.CreateAsync();
        // B is inspected and stored first (smaller lot id, first slot) but finishes warehouse aging after A
        var slotB = await InspectedAndStoredAsync(p, "LOT-B", "T-00002", 100);
        var slotA = await InspectedAndStoredAsync(p, "LOT-A", "T-00001", 200);
        Assert.Equal(("WH-0001", "WH-0002"), (slotB, slotA));
        await AgedAsync(p, "LOT-B", slotB, 300, 1500);
        await AgedAsync(p, "LOT-A", slotA, 310, 1300);

        // FIFO: the tray that finished first goes first; the request names the zone, MCS names the tray
        var (first, _) = await p.AskAsync(W1, null, "WH-1", 2000);
        Assert.Equal((HandshakeDecision.Allow, "T-00001", "DOCK-1"), (first.Decision, first.CarrierCode, first.ToLocation));
        // the two storing moves came first (FIN port → warehouse, also WMS's); the outbound job is the third
        Assert.Equal($"{first.JobId}|T-00001|WH-0002|DOCK-1|assigned|CRN-W1|WMS|2000|none|5", (await p.Rows<string>(Logistics.Jobs)).Last());
        Assert.All((await p.Rows<string>(Logistics.Jobs)).Take(2), j => Assert.Contains("|FIN-1-PORT|WH-", j));
        Assert.Equal("LOT-A", await p.Sql<string>("SELECT unit_ref FROM audit.txn_log WHERE txn_id = 'CRN-W1:000007'"));
        await p.PickAsync(p.StartReq(W1, "T-00001", 2000));
        Assert.Equal(TxnDecision.Accept, (await p.PutAsync(p.DoneReq(W1, "T-00001", "DOCK-1", 2000))).Body.Decision);
        Assert.Equal(("T-00002", "DOCK-1"), await p.MoveAsync(W1, null, "WH-1", 2001));

        // nothing left: the answer says so and assigns nothing
        var (none, _) = await p.AskAsync(W1, null, "WH-1", 2002);
        var reason = Assert.Single(none.Reasons);
        Assert.Equal((ReasonCodes.NoLot, "crane:CRN-W1", "outbound=none;zone=WH-1"), (reason.Code, reason.Target, reason.Observed));
        // two shipments in FIFO order, to two of the three customers in turn (J21), 24 cells each
        Assert.Equal(new[] { "SHP-LOT-A|LOT-A|CUST-A|2000|30.0|24", "SHP-LOT-B|LOT-B|CUST-B|2001|30.0|24" }, await p.Rows<string>(Shipments));
    }

    [Fact]
    public async Task Held_tray_is_not_shipped()
    {
        await using var p = await Line1.CreateAsync();
        var slotA = await InspectedAndStoredAsync(p, "LOT-A", "T-00001", 100);
        var slotB = await InspectedAndStoredAsync(p, "LOT-B", "T-00002", 200);
        var slotC = await InspectedAndStoredAsync(p, "LOT-C", "T-00003", 300);
        await AgedAsync(p, "LOT-A", slotA, 400, 1100);
        await AgedAsync(p, "LOT-B", slotB, 410, 1200);
        await AgedAsync(p, "LOT-C", slotC, 420, 1300);
        // A, the oldest, has a lot-scope Q-TIME Hold: the cell trigger alone would not see it (J35)
        await HoldLot(p, "LOT-A", 1400);

        // FIFO skips the held tray
        var (fifo, _) = await p.AskAsync(W1, null, "WH-1", 2000);
        Assert.Equal("T-00002", fifo.CarrierCode);
        // and naming it directly is refused with the Hold
        var direct = Assert.Single((await p.AskAsync(W1, "T-00001", slotA, 2000)).Body.Reasons);
        Assert.Equal((ReasonCodes.Hold, "lot:LOT-A"), (direct.Code, direct.Target));

        // B is picked up, then one of its cells is held before the crane reports the dock: MoveDone refuses, the tray stays in the warehouse
        await p.PickAsync(p.StartReq(W1, "T-00002", 2000));
        await p.Exec("""
            WITH t AS (INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, unit_ref, actor, actor_role, reason_code, factory_at)
                       VALUES ('SYS-T-Hold-B', 'Hold', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'LOT-B-C5', 'qa', 'quality', 'Q-BURR', 2000) RETURNING txn_no)
            INSERT INTO qual.holds (hold_kind, scope_kind, unit_id, reason_code, placed_by, placed_at, placed_txn_no)
            SELECT 'quality', 'unit', (SELECT unit_id FROM wip.units WHERE unit_code = 'LOT-B-C5'), 'Q-BURR', 'qa', 2000, txn_no FROM t
            """);
        var refusedDone = p.DoneReq(W1, "T-00002", "DOCK-1", 2000);
        var (refused, json) = await p.PutAsync(refusedDone);
        Assert.Equal((TxnDecision.Reject, ReasonCodes.Hold), (refused.Decision, Assert.Single(refused.Reasons).Code));
        Assert.Equal(slotB, await p.WhereAsync("T-00002"));
        Assert.Equal("wait|25|24", await p.Sql<string>("SELECT status || '|' || step_no || '|' || qty FROM wip.lots WHERE lot_code = 'LOT-B'"));
        Assert.Equal(24, await p.Sql<long>("SELECT count(*) FROM wip.carrier_bindings b JOIN wip.carriers c USING (carrier_id) WHERE c.carrier_code = 'T-00002' AND b.to_at IS NULL"));
        // the move did not happen: its job ended as failed so the tray can be asked for again after a release
        Assert.Equal("failed|2000", await p.Sql<string>("SELECT status || '|' || finished_at FROM mcs.transport_jobs WHERE job_id = @id", new { id = fifo.JobId }));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM inv.shipments"));

        // only C is free to go now
        Assert.Equal(("T-00003", "DOCK-1"), await p.MoveAsync(W1, null, "WH-1", 2001));
        // B's Hold is released: FIFO offers B again and it ships; A stays
        await p.Exec("""
            WITH t AS (INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, factory_at)
                       VALUES ('SYS-T-Release-B', 'Release', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'qa', 'quality', 'REL-OK', 2100) RETURNING txn_no)
            UPDATE qual.holds SET status = 'released', released_by = 'qa', released_role = 'quality', released_at = 2100, released_txn_no = (SELECT txn_no FROM t)
            WHERE reason_code = 'Q-BURR'
            """);
        Assert.Equal(("T-00002", "DOCK-1"), await p.MoveAsync(W1, null, "WH-1", 2200));
        Assert.Equal(ReasonCodes.NoLot, Assert.Single((await p.AskAsync(W1, null, "WH-1", 2300)).Body.Reasons).Code);
        Assert.Equal(slotA, await p.WhereAsync("T-00001"));
        Assert.Equal(new[] { "LOT-B", "LOT-C" }, (await p.Rows<string>(Shipments)).Select(s => s.Split('|')[1]).Order());
        // the refused MoveDone sent again later is still the stored refusal: it does not ship the tray a second time
        Assert.Equal(json, (await p.PutAsync(refusedDone)).Json);
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM inv.shipments s JOIN audit.txn_log t ON t.txn_no = s.txn_no WHERE t.unit_ref = 'LOT-B'"));
    }

    [Fact]
    public async Task Second_shipment_reuses_dock()
    {
        await using var p = await Line1.CreateAsync();
        var slotA = await InspectedAndStoredAsync(p, "LOT-A", "T-00001", 100);
        var slotB = await InspectedAndStoredAsync(p, "LOT-B", "T-00002", 200);
        await AgedAsync(p, "LOT-A", slotA, 300, 1100);
        await AgedAsync(p, "LOT-B", slotB, 310, 1200);

        Assert.Equal(("T-00001", "DOCK-1"), await p.MoveAsync(W1, null, "WH-1", 2000));
        // the dock is an exit (J34): it never holds a placement, so the next shipment passes
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM mcs.carrier_placements x JOIN mcs.locations l USING (location_id) WHERE l.location_code = 'DOCK-1'"));
        Assert.Equal(("T-00002", "DOCK-1"), await p.MoveAsync(W1, null, "WH-1", 2000));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM mcs.carrier_placements x JOIN mcs.locations l USING (location_id) WHERE l.location_code = 'DOCK-1'"));

        // the shipped tray is empty and free again (J35): no placement, no open lot, nothing bound, still usable
        Assert.Equal("none", await p.WhereAsync("T-00001"));
        Assert.Equal("done|2000", await p.Sql<string>("SELECT status || '|' || closed_at FROM wip.lots WHERE lot_code = 'LOT-A'"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM wip.carrier_bindings b JOIN wip.carriers c USING (carrier_id) WHERE c.carrier_code = 'T-00001' AND b.to_at IS NULL"));
        Assert.True(await p.Sql<bool>("SELECT is_usable FROM wip.carriers WHERE carrier_code = 'T-00001'"));
        // so the stacker can fill it with a new tray lot, and puts it on its port
        await p.CoilAsync("C", 1, 3000);
        await p.CoilAsync("A", 1, 3100);
        await p.InOkAsync("STK-1", "LOT-T-00001-2", 8, 3200, carrier: "T-00001", inputs: StackInputs);
        Assert.Equal("STK-1-PORT", await p.WhereAsync("T-00001"));
    }

    [Fact]
    public async Task Ship_refuses_before_24h_after_final_inspection()
    {
        // the full line 1 windows: shipping waits 86,400 s after the P23 Track-out (route step 25, J5)
        await using var p = await Line1.CreateAsync(seed: "line1.sql");
        var slot = await InspectedAndStoredAsync(p, "LOT-A", "T-00001", 1000); // P23 out at 1,010
        await AgedAsync(p, "LOT-A", slot, 1100, 80000);

        var (early, _) = await p.AskAsync(W1, null, "WH-1", 1010 + 86_399);
        var reason = Assert.Single(early.Reasons);
        Assert.Equal((ReasonCodes.MinTime, "lot:LOT-A", "elapsed_s=86399;from_op=23", "elapsed_s>=86400"), (reason.Code, reason.Target, reason.Observed, reason.Expected));
        Assert.Equal("T-00001", early.CarrierCode);
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM mcs.transport_jobs")); // only the storing move

        Assert.Equal(("T-00001", "DOCK-1"), await p.MoveAsync(W1, null, "WH-1", 1010 + 86_400));
        Assert.Equal("SHP-LOT-A|LOT-A|CUST-A|87410|30.0|24", Assert.Single(await p.Rows<string>(Shipments)));
    }

    [Fact]
    public async Task Shipped_cells_counted_once()
    {
        // One tray through the whole line with every crane hop (J20, J40), then shipped. The invariants hold after the move/ship sequence.
        await using var p = await Line1.CreateAsync();
        await p.CoilAsync("C", 1, 100);
        await p.CoilAsync("A", 1, 120);
        const string Lot = "LOT-T-00001", Tray = "T-00001", A01 = Logistics.A01, A02 = Logistics.A02;
        await p.InOkAsync("STK-1", Lot, 8, 200, carrier: Tray, inputs: StackInputs);
        await p.StartOkAsync("STK-1", Lot, 8, 201);
        var bound = Line1.All().ToList();
        List<int> Without(int pos) { bound.Remove(pos); return bound; }

        await p.OutOkAsync(p.Out("STK-1", Lot, 8, 1160, good: 23, bad: 1, first: 1, cells: Line1.Cells(8, Line1.All(), 5)));
        Without(5);
        await p.RunAsync("HIPOT-1", Lot, 9, 1200, 23, cells: Line1.Cells(9, bound));
        await p.RunAsync("TAB-1", Lot, 10, 1300, 23, declare: ["ML-TAB-01"], cells: Line1.Cells(10, bound));
        await p.RunAsync("PKG-1", Lot, 11, 1400, 23, declare: ["ML-POUCH-FILM-01"], first: 1, cells: Line1.Cells(11, bound));
        await p.RunAsync("FILL-1", Lot, 12, 1500, 23, declare: ["ML-ELECTROLYTE-01"], cells: Line1.Cells(12, bound));
        Assert.Equal((Tray, "PRE-0001"), await p.MoveAsync(A01, Tray, "FILL-1-PORT", 1510));
        await p.RunAsync("AGE-PRE", Lot, 13, 1600, 23, slot: 1);
        Assert.Equal((Tray, "RACK-01-P01"), await p.MoveAsync(A01, Tray, "PRE-0001", 1610));
        await p.RunAsync("RACK-01", Lot, 14, 2900, 23, slot: 1, cells: Line1.Cells(14, bound));
        Assert.Equal(ReasonCodes.NoDestination, Assert.Single((await p.AskAsync(A01, Tray, "RACK-01-P01", 2910)).Body.Reasons).Code); // P15 on the same rack
        await p.RunAsync("RACK-01", Lot, 15, 3000, 22, bad: 1, slot: 1, cells: Line1.Cells(15, bound, 7));
        Without(7);
        Assert.Equal((Tray, "HT-0001"), await p.MoveAsync(A01, Tray, "RACK-01-P01", 3010));
        await p.RunAsync("AGE-HT", Lot, 16, 3100, 22, slot: 1);
        Assert.Equal((Tray, "DEG-1-PORT"), await p.MoveAsync(A01, Tray, "HT-0001", 3110));
        await p.RunAsync("DEG-1", Lot, 17, 4000, 22, cells: Line1.Cells(17, bound));
        Assert.Equal((Tray, "RACK-01-P01"), await p.MoveAsync(A01, Tray, "DEG-1-PORT", 4010));
        await p.RunAsync("RACK-01", Lot, 18, 4100, 22, slot: 1, cells: Line1.Cells(18, bound));
        await p.RunAsync("RACK-01", Lot, 19, 4200, 22, slot: 1, cells: Line1.Cells(19, bound));
        Assert.Equal((Tray, "REST-01"), await p.MoveAsync(A01, Tray, "RACK-01-P01", 4210)); // the 4-hour rest before OCV1 is a place, not a machine
        Assert.Equal((Tray, "OCV-1-PORT"), await p.MoveAsync(A01, Tray, "REST-01", 4390));
        await p.RunAsync("OCV-1", Lot, 20, 4400, 22, cells: Line1.Cells(20, bound));
        Assert.Equal((Tray, "RT-0001"), await p.MoveAsync(A02, Tray, "OCV-1-PORT", 4410));
        await p.RunAsync("AGE-RT", Lot, 21, 4500, 22, slot: 1);
        Assert.Equal((Tray, "OCV-1-PORT"), await p.MoveAsync(A02, Tray, "RT-0001", 10490));
        await p.RunAsync("OCV-1", Lot, 22, 10500, 21, bad: 1, cells: Line1.Cells(22, bound, 9));
        Without(9);
        Assert.Equal("none", await p.WhereAsync(Tray)); // P22 → P23 by conveyor: the Track-out freed the OCV port
        await p.RunAsync("FIN-1", Lot, 23, 10600, 21, cells: Line1.Cells(23, bound));
        Assert.Equal((Tray, "WH-0001"), await p.MoveAsync(W1, Tray, "FIN-1-PORT", 10610));
        await p.RunAsync("WH-1", Lot, 24, 10700, 21, slot: 1);

        var ask = p.Req(W1, null, "WH-1", 11500);
        var (fifo, _) = await p.AskAsync(ask);
        Assert.Equal((Tray, "DOCK-1"), (fifo.CarrierCode, fifo.ToLocation));
        await p.PickAsync(p.StartReq(W1, Tray, 11500));
        var done = p.DoneReq(W1, Tray, "DOCK-1", 11500);
        var (shipped, json) = await p.PutAsync(done);
        Assert.Equal(TxnDecision.Accept, shipped.Decision);

        // one shipment with the 21 cells the tray held, once, and the same answer again for the same number changes nothing
        Assert.Equal(json, (await p.PutAsync(done)).Json);
        Assert.Equal("SHP-LOT-T-00001|LOT-T-00001|CUST-A|11500|30.0|21", Assert.Single(await p.Rows<string>(Shipments)));
        Assert.Equal(bound.Select(pos => TrackOutUnits.Cell(pos)).ToList(), await p.Rows<string>(
            "SELECT u.unit_code FROM inv.shipment_items i JOIN wip.units u ON u.unit_id = i.cell_id ORDER BY u.unit_code"));
        Assert.Equal("Ship|SYS|LOT-T-00001|11500", Assert.Single(await p.Rows<string>(
            "SELECT txn_kind || '|' || source_kind || '|' || unit_ref || '|' || factory_at FROM audit.txn_log WHERE txn_id = 'SYS-Ship-LOT-T-00001'")));
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'Ship'"));
        // the lot is done, the tray empty and nowhere, every job done in zero seconds
        Assert.Equal("done|25|21|11500", await p.Sql<string>("SELECT status || '|' || step_no || '|' || qty || '|' || closed_at FROM wip.lots WHERE lot_code = @Lot", new { Lot }));
        Assert.Equal(21, await p.Sql<long>("SELECT count(*) FROM wip.carrier_bindings WHERE to_at = 11500"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM wip.carrier_bindings WHERE to_at IS NULL"));
        Assert.Equal("none", await p.WhereAsync(Tray));
        Assert.Equal("11|0", await p.Sql<string>(
            "SELECT count(*) FILTER (WHERE status = 'done') || '|' || count(*) FILTER (WHERE finished_at <> requested_at) FROM mcs.transport_jobs"));

        var results = await p.Rows<(string Id, long? Violations)>("SELECT invariant_id, violations FROM ops.run_invariants(60000) ORDER BY invariant_id");
        Assert.Equal(45, results.Count);
        Assert.All(results, r => Assert.True(r.Violations == 0, $"{r.Id}: {r.Violations?.ToString() ?? "not checked"} violations"));
        Assert.Contains(results, r => r.Id == "INV-Q5");
        Assert.Contains(results, r => r.Id == "INV-A4");
    }
}
