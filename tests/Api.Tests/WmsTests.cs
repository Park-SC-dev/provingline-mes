using Dapper;
using Npgsql;
using Plant.Mes.Wms;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>
/// WMS MVP, Task 2: receiving and incoming inspection (the physical world tells WMS through IWarehouseMes), the MES Track-in refusing raw lots WMS has not released and
/// issuing the first use in the same transaction, finished-goods stock born at the warehouse slot and kept in step with Holds, allocation without double allocation,
/// reconciliation, and the idempotency of every call by its txn_id. Line 1 test plant (line1-ci seed: its raw lots are seeded as released, so every older test is unchanged).
/// </summary>
public class WmsTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    const string W1 = Logistics.W1;

    static Receipt Rcpt(string lot, string material = "TAB", long at = 1000, string? notice = null, decimal qty = 10000) =>
        new(WmsTxnIds.Receive(lot), notice, lot, "SUP-" + lot, material, qty, at);

    static IqcReport Iqc(string lot, bool pass, long at = 1000 + 14400) => new(WmsTxnIds.Inspect(lot), lot, pass, at);

    static async Task ReceivedAndPassedAsync(Line1 p, string lot, string material = "TAB", long at = 1000)
    {
        Assert.True((await p.Wms.ReceiveAsync(Rcpt(lot, material, at), Ct)).Accepted);
        Assert.True((await p.Wms.InspectAsync(Iqc(lot, true, at + 14400), Ct)).Accepted);
    }

    /// <summary>A tray lot waiting at P10 on its machine's port, ready for a Track-in that declares raw lots (BOM: TAB).</summary>
    static Task TabLotAsync(Line1 p, string lot, string tray, string machine = "TAB-1") => p.TrayAtAsync(lot, tray, 10, machine + "-PORT");

    static async Task<string> StatusAsync(Line1 p, string unitCode) => await p.Sql<string>(
        "SELECT coalesce(string_agg(i.stock_status || '|' || coalesce(i.close_reason, 'open'), ','), 'none') FROM wip.units u JOIN inv.inventory_units i ON i.unit_id = u.unit_id WHERE u.unit_code = @unitCode", new { unitCode });

    static async Task<string> LedgerAsync(Line1 p, string unitCode) => await p.Sql<string>("""
        SELECT coalesce(string_agg(s.kind, ',' ORDER BY s.ledger_id), 'none') FROM wip.units u JOIN inv.inventory_units i ON i.unit_id = u.unit_id JOIN inv.stock_ledger s ON s.inv_unit_id = i.inv_unit_id
        WHERE u.unit_code = @unitCode
        """, new { unitCode });

    static async Task<string> FgLedgerAsync(Line1 p, string lot) => await p.Sql<string>("""
        SELECT coalesce(string_agg(s.kind, ',' ORDER BY s.ledger_id), 'none') FROM wip.lots l JOIN inv.inventory_units i ON i.lot_id = l.lot_id JOIN inv.stock_ledger s ON s.inv_unit_id = i.inv_unit_id
        WHERE l.lot_code = @lot
        """, new { lot });

    static Task<string> FgAsync(Line1 p, string lot) => p.Sql<string>(
        "SELECT coalesce(string_agg(i.stock_status || '|' || coalesce(i.close_reason, 'open') || '|' || coalesce(l.location_code, 'none'), ','), 'none') FROM wip.lots w JOIN inv.inventory_units i ON i.lot_id = w.lot_id LEFT JOIN mcs.locations l ON l.location_id = i.location_id WHERE w.lot_code = @lot", new { lot });

    static Task<string> AllocationsAsync(Line1 p, string lot) => p.Sql<string>("""
        SELECT coalesce(string_agg(a.status, ',' ORDER BY a.allocation_id), 'none') FROM wip.lots w JOIN inv.inventory_units i ON i.lot_id = w.lot_id JOIN inv.allocations a ON a.inv_unit_id = i.inv_unit_id WHERE w.lot_code = @lot
        """, new { lot });

    static Task ReleaseHold(Line1 p, string reason, long at) => p.Exec("""
        WITH t AS (INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, factory_at)
                   VALUES ('SYS-T-Release-' || @reason, 'Release', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'qa', 'quality', 'REL-OK', @at) RETURNING txn_no)
        UPDATE qual.holds SET status = 'released', released_by = 'qa', released_role = 'quality', released_at = @at, released_txn_no = (SELECT txn_no FROM t) WHERE reason_code = @reason AND status = 'active'
        """, new { reason, at });

    // ───────────── IQC function ─────────────

    [Fact]
    public void IqcResult_is_a_pure_function_of_the_lot_code()
    {
        Assert.Equal(IqcResult.Of("ML-NCM-30", 10), IqcResult.Of("ML-NCM-30", 10));
        Assert.True(IqcResult.Of("ML-NCM-30", 0).Passed);
        Assert.False(IqcResult.Of("ML-NCM-30", 1000).Passed);
        var failed = Enumerable.Range(0, 20000).Count(n => !IqcResult.Of($"ML-NCM-{n:D5}", 10).Passed);
        Assert.InRange(failed, 120, 280); // about 1 % [가정: line1 failPerMille = 10]
    }

    // ───────────── receiving and inspection ─────────────

    [Fact]
    public async Task Notice_then_receipt_makes_a_quality_lot_and_counts_the_notice()
    {
        await using var p = await Line1.CreateAsync();
        var notice = new InboundNotice(WmsTxnIds.Notice("ASN-1"), "ASN-1", "TAB", 2, 10000, 1000, 500);
        Assert.True((await p.Wms.NoticeAsync(notice, Ct)).Accepted);
        Assert.Equal("open|2|0", await p.Sql<string>("SELECT status || '|' || lot_count || '|' || lots_received FROM inv.inbound_notices WHERE notice_code = 'ASN-1'"));

        var a = await p.Wms.ReceiveAsync(Rcpt("ML-TAB-90", notice: "ASN-1"), Ct);
        Assert.True(a.Accepted, a.Observed);
        Assert.Equal("quality|open", (await StatusAsync(p, "ML-TAB-90")).Replace("quality|open", "quality|open"));
        Assert.Equal("receipt", await LedgerAsync(p, "ML-TAB-90"));
        // the lot is a real material lot: unit, expiry = receipt + shelf life, in a QC slot
        Assert.Equal("QC", await p.Sql<string>("SELECT split_part(l.location_code, '-', 1) FROM inv.inventory_units i JOIN wip.units u ON u.unit_id = i.unit_id JOIN mcs.locations l ON l.location_id = i.location_id WHERE u.unit_code = 'ML-TAB-90'"));
        Assert.Equal(1000 + 86400L * await p.Sql<int>("SELECT shelf_life_days FROM mdm.materials WHERE material_code = 'TAB'"),
            await p.Sql<long>("SELECT m.expires_at FROM wip.material_lots m JOIN wip.units u USING (unit_id) WHERE u.unit_code = 'ML-TAB-90'"));
        Assert.Equal("open|1", await p.Sql<string>("SELECT status || '|' || lots_received FROM inv.inbound_notices WHERE notice_code = 'ASN-1'"));

        Assert.True((await p.Wms.ReceiveAsync(Rcpt("ML-TAB-91", notice: "ASN-1"), Ct)).Accepted);
        Assert.Equal("received|2", await p.Sql<string>("SELECT status || '|' || lots_received FROM inv.inbound_notices WHERE notice_code = 'ASN-1'"));
    }

    [Fact]
    public async Task Receipt_refusals_write_nothing_but_the_ledger_row()
    {
        await using var p = await Line1.CreateAsync();
        await p.Wms.NoticeAsync(new InboundNotice(WmsTxnIds.Notice("ASN-1"), "ASN-1", "TAB", 1, 10000, 1000, 500), Ct);
        Assert.Equal(ReasonCodes.CheckFailed, (await p.Wms.ReceiveAsync(Rcpt("ML-X-1", material: "UNOBTANIUM"), Ct)).ReasonCode);
        Assert.Equal(ReasonCodes.CheckFailed, (await p.Wms.ReceiveAsync(Rcpt("ML-TAB-90", notice: "NO-SUCH"), Ct)).ReasonCode);
        Assert.Equal(ReasonCodes.QtyMismatch, (await p.Wms.ReceiveAsync(Rcpt("ML-TAB-91", notice: "ASN-1", qty: 9999), Ct)).ReasonCode);
        Assert.Equal(ReasonCodes.TxnConflict, (await p.Wms.ReceiveAsync(Rcpt("ML-TAB-01"), Ct)).ReasonCode); // the seeded lot's code is taken
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM wip.units WHERE unit_code IN ('ML-X-1','ML-TAB-90','ML-TAB-91')"));
        Assert.Equal("open|0", await p.Sql<string>("SELECT status || '|' || lots_received FROM inv.inbound_notices WHERE notice_code = 'ASN-1'"));
    }

    [Fact]
    public async Task Inspection_pass_releases_and_fail_blocks_and_returns_the_lot()
    {
        await using var p = await Line1.CreateAsync();
        Assert.True((await p.Wms.ReceiveAsync(Rcpt("ML-TAB-90"), Ct)).Accepted);
        Assert.True((await p.Wms.ReceiveAsync(Rcpt("ML-TAB-91"), Ct)).Accepted);

        Assert.True((await p.Wms.InspectAsync(Iqc("ML-TAB-90", true), Ct)).Accepted);
        Assert.Equal("available|open", await StatusAsync(p, "ML-TAB-90"));
        Assert.Equal("receipt,qc_pass", await LedgerAsync(p, "ML-TAB-90"));
        Assert.Equal("RM", await p.Sql<string>("SELECT split_part(l.location_code, '-', 1) FROM inv.inventory_units i JOIN wip.units u ON u.unit_id = i.unit_id JOIN mcs.locations l ON l.location_id = i.location_id WHERE u.unit_code = 'ML-TAB-90'"));

        Assert.True((await p.Wms.InspectAsync(Iqc("ML-TAB-91", false), Ct)).Accepted);
        Assert.Equal("blocked|returned", await StatusAsync(p, "ML-TAB-91"));
        Assert.Equal("receipt,qc_fail,adjust", await LedgerAsync(p, "ML-TAB-91"));
        Assert.Equal("QUAR", await p.Sql<string>("SELECT split_part(l.location_code, '-', 1) FROM inv.inventory_units i JOIN wip.units u ON u.unit_id = i.unit_id JOIN mcs.locations l ON l.location_id = i.location_id WHERE u.unit_code = 'ML-TAB-91'"));
        Assert.Equal(0m, await p.Sql<decimal>("SELECT sum(s.qty_delta) FROM inv.stock_ledger s JOIN inv.inventory_units i USING (inv_unit_id) JOIN wip.units u ON u.unit_id = i.unit_id WHERE u.unit_code = 'ML-TAB-91'"));

        // not twice, not unknown, not before it arrived
        Assert.Equal(ReasonCodes.StepMismatch, (await p.Wms.InspectAsync(new IqcReport("SYS-WMS-IQC-AGAIN", "ML-TAB-90", true, 30000), Ct)).ReasonCode);
        Assert.Equal(ReasonCodes.NoLot, (await p.Wms.InspectAsync(new IqcReport("SYS-WMS-IQC-NONE", "ML-TAB-77", true, 30000), Ct)).ReasonCode);
        Assert.True((await p.Wms.ReceiveAsync(Rcpt("ML-TAB-92", at: 5000), Ct)).Accepted);
        Assert.Equal(ReasonCodes.TimeOrder, (await p.Wms.InspectAsync(new IqcReport("SYS-WMS-IQC-EARLY", "ML-TAB-92", true, 4000), Ct)).ReasonCode);
    }

    // ───────────── Track-in: release, expiry, FEFO, issue ─────────────

    [Fact]
    public async Task Track_in_refuses_a_lot_still_in_incoming_inspection_and_one_that_failed_it()
    {
        await using var p = await Line1.CreateAsync();
        await TabLotAsync(p, "LOT-X", "T-00001");
        Assert.True((await p.Wms.ReceiveAsync(Rcpt("ML-TAB-90"), Ct)).Accepted); // quality: the truck is here, the lab has not judged it
        var early = await p.InAsync("TAB-1", "LOT-X", 10, 2000, inputs: ["ML-TAB-90"]);
        Assert.Equal(HandshakeDecision.Reject, early.Decision);
        var r = Assert.Single(early.Reasons, x => x.Code == ReasonCodes.MaterialNotReleased);
        Assert.Equal(("material_lot:ML-TAB-90", "stock_status=quality"), (r.Target, r.Observed));
        Assert.Equal("quality|open", await StatusAsync(p, "ML-TAB-90")); // a refusal issues nothing

        Assert.True((await p.Wms.InspectAsync(Iqc("ML-TAB-90", false), Ct)).Accepted);
        var failed = await p.InAsync("TAB-1", "LOT-X", 10, 20000, inputs: ["ML-TAB-90"]);
        Assert.Contains(failed.Reasons, x => x.Code == ReasonCodes.MaterialNotReleased && x.Observed == "stock_status=none"); // returned to the supplier: no open stock
        // a lot code WMS never heard of (no stock row at all) is the same refusal
        await p.Exec("INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES ('ML-TAB-88', 1, 0); INSERT INTO wip.material_lots (unit_id, material_id, supplier_lot, received_at) SELECT unit_id, (SELECT material_id FROM mdm.materials WHERE material_code = 'TAB'), 'S', 0 FROM wip.units WHERE unit_code = 'ML-TAB-88'");
        Assert.Contains((await p.InAsync("TAB-1", "LOT-X", 10, 20001, inputs: ["ML-TAB-88"])).Reasons, x => x.Code == ReasonCodes.MaterialNotReleased);
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM wip.run_inputs"));
    }

    [Fact]
    public async Task Track_in_refuses_an_expired_lot()
    {
        await using var p = await Line1.CreateAsync();
        await TabLotAsync(p, "LOT-X", "T-00001");
        await p.Exec("UPDATE wip.material_lots SET expires_at = 1500 WHERE unit_id = (SELECT unit_id FROM wip.units WHERE unit_code = 'ML-TAB-01')");
        var a = await p.InAsync("TAB-1", "LOT-X", 10, 2000, inputs: ["ML-TAB-01"]);
        var r = Assert.Single(a.Reasons, x => x.Code == ReasonCodes.MaterialExpired);
        Assert.Equal(("material_lot:ML-TAB-01", "expires_at=1500;at=2000"), (r.Target, r.Observed));
        Assert.Equal(HandshakeDecision.Reject, a.Decision);
        Assert.Equal("available|open", await StatusAsync(p, "ML-TAB-01"));
        // before the expiry it is fine
        Assert.Equal(HandshakeDecision.Allow, (await p.InAsync("TAB-1", "LOT-X", 10, 1400, inputs: ["ML-TAB-01"])).Decision);
    }

    [Fact]
    public async Task Expired_stock_does_not_block_a_valid_lot()
    {
        await using var p = await Line1.CreateAsync();
        await TabLotAsync(p, "LOT-X", "T-00001");
        await ReceivedAndPassedAsync(p, "ML-TAB-90", at: 1000);
        await p.Exec("""
            UPDATE wip.material_lots SET expires_at = 30000
            WHERE unit_id IN (
              SELECT unit_id FROM wip.units WHERE unit_code LIKE 'ML-TAB-%' AND unit_code <> 'ML-TAB-90'
            )
            """);

        var result = await p.InAsync("TAB-1", "LOT-X", 10, 30000, inputs: ["ML-TAB-90"]);
        Assert.True(result.Decision == HandshakeDecision.Allow,
            string.Join("; ", result.Reasons.Select(r => $"{r.Code}: {r.Observed}")));
        Assert.Equal(0, await p.Sql<int>("SELECT violations FROM ops.run_invariants(30000) WHERE invariant_id = 'INV-W2'"));
    }

    [Fact]
    public async Task Track_in_refuses_a_later_expiry_lot_while_an_earlier_one_is_available()
    {
        await using var p = await Line1.CreateAsync();
        await TabLotAsync(p, "LOT-X", "T-00001");
        await ReceivedAndPassedAsync(p, "ML-TAB-90", at: 1000); // expires after the seeded lots (received -1,800,000)
        var a = await p.InAsync("TAB-1", "LOT-X", 10, 30000, inputs: ["ML-TAB-90"]);
        var r = Assert.Single(a.Reasons, x => x.Code == ReasonCodes.FefoViolation);
        Assert.Equal("material_lot:ML-TAB-90", r.Target);
        Assert.Contains("earlier_available=ML-TAB-01", r.Observed);
        Assert.Equal("available|open", await StatusAsync(p, "ML-TAB-90"));
        // with the other seeded lots out of the way, declaring the earlier lot in the same Track-in is fine: it is being issued with it
        await p.Exec("""
            WITH gone AS (UPDATE inv.inventory_units SET closed_at = 1, close_reason = 'adjusted'
                          WHERE unit_kind = 'raw' AND unit_id IN (SELECT unit_id FROM wip.units WHERE unit_code LIKE 'ML-TAB-%' AND unit_code NOT IN ('ML-TAB-01', 'ML-TAB-90'))
                          RETURNING inv_unit_id, qty)
            INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, occurred_at) SELECT inv_unit_id, 'adjust', -qty, 'available', NULL, 1 FROM gone
            """);
        Assert.Contains((await p.InAsync("TAB-1", "LOT-X", 10, 30001, inputs: ["ML-TAB-90"])).Reasons, x => x.Code == ReasonCodes.FefoViolation && x.Observed.EndsWith("earlier_available=ML-TAB-01", StringComparison.Ordinal));
        var both = await p.InAsync("TAB-1", "LOT-X", 10, 30002, inputs: ["ML-TAB-01", "ML-TAB-90"]);
        Assert.DoesNotContain(both.Reasons, x => x.Code == ReasonCodes.FefoViolation);
        Assert.Equal(HandshakeDecision.Allow, both.Decision);
        Assert.Equal(("issued|open", "issued|open"), (await StatusAsync(p, "ML-TAB-01"), await StatusAsync(p, "ML-TAB-90")));
        Assert.Equal("", await p.Sql<string>("SELECT coalesce(string_agg(invariant_id || '=' || violations, ','), '') FROM ops.run_invariants(60000) WHERE invariant_id = 'INV-W2' AND violations <> 0"));
    }

    [Fact]
    public async Task First_use_issues_the_lot_and_a_second_use_of_an_issued_lot_is_allowed()
    {
        await using var p = await Line1.CreateAsync();
        await TabLotAsync(p, "LOT-X", "T-00001");
        await TabLotAsync(p, "LOT-Y", "T-00002", "TAB-2");
        Assert.Equal("available|open", await StatusAsync(p, "ML-TAB-01"));
        var inId = "TAB-1:" + (1).ToString("D6");
        await p.InOkAsync("TAB-1", "LOT-X", 10, 2000, inputs: ["ML-TAB-01"]);
        Assert.Equal("issued|open", await StatusAsync(p, "ML-TAB-01"));
        Assert.Equal("receipt,qc_pass,issue", await LedgerAsync(p, "ML-TAB-01"));
        // the issue row is on the Track-in's transaction, at its factory time, taking the lot's quantity out
        Assert.Equal($"-10000.000|2000|{inId}", await p.Sql<string>("""
            SELECT s.qty_delta || '|' || s.occurred_at || '|' || t.txn_id FROM inv.stock_ledger s JOIN audit.txn_log t ON t.txn_no = s.txn_no WHERE s.kind = 'issue'
            AND s.inv_unit_id = (SELECT i.inv_unit_id FROM inv.inventory_units i JOIN wip.units u ON u.unit_id = i.unit_id WHERE u.unit_code = 'ML-TAB-01')
            """));
        Assert.StartsWith("LINE-SIDE-", await p.Sql<string>("SELECT l.location_code FROM inv.inventory_units i JOIN wip.units u ON u.unit_id = i.unit_id JOIN mcs.locations l ON l.location_id = i.location_id WHERE u.unit_code = 'ML-TAB-01'"));
        // another Track-in uses the same issued lot: allowed, nothing more issued
        await p.InOkAsync("TAB-2", "LOT-Y", 10, 2100, inputs: ["ML-TAB-01"]);
        Assert.Equal("receipt,qc_pass,issue", await LedgerAsync(p, "ML-TAB-01"));
        // the next lot of the material is still in the warehouse
        Assert.Equal("available|open", await StatusAsync(p, "ML-TAB-02"));

        var results = await p.Rows<(string Id, long? Violations)>("SELECT invariant_id, violations FROM ops.run_invariants(60000) WHERE invariant_id IN ('INV-W1','INV-W2','INV-L5') ORDER BY 1");
        Assert.Equal(3, results.Count);
        Assert.All(results, r => Assert.True(r.Violations == 0, $"{r.Id}: {r.Violations}"));
    }

    [Fact]
    public async Task A_later_lot_issued_alone_closes_the_earlier_issued_lot_as_consumed()
    {
        await using var p = await Line1.CreateAsync();
        await TabLotAsync(p, "LOT-X", "T-00001");
        await TabLotAsync(p, "LOT-Y", "T-00002", "TAB-2");
        // another material has an issued lot of its own: it must stay open whatever TAB does
        await p.Exec("""
            UPDATE inv.inventory_units SET stock_status = 'issued', location_id = (SELECT location_id FROM mcs.locations WHERE location_code = 'LINE-SIDE-A')
            WHERE inv_unit_id = (SELECT i.inv_unit_id FROM inv.inventory_units i JOIN wip.material_lots ml ON ml.unit_id = i.unit_id JOIN mdm.materials m ON m.material_id = ml.material_id
                                 WHERE m.material_code = 'POUCH-FILM' AND i.closed_at IS NULL AND i.stock_status = 'available' ORDER BY ml.expires_at, i.inv_unit_id LIMIT 1)
            """);
        await p.InOkAsync("TAB-1", "LOT-X", 10, 2000, inputs: ["ML-TAB-01"]);
        Assert.Equal("issued|open", await StatusAsync(p, "ML-TAB-01"));
        // the next Track-in declares only lot 2: lot 1 is used up at that Track-in's factory time
        await p.InOkAsync("TAB-2", "LOT-Y", 10, 2100, inputs: ["ML-TAB-02"]);
        Assert.Equal("issued|consumed", await StatusAsync(p, "ML-TAB-01"));
        Assert.Equal("issued|open", await StatusAsync(p, "ML-TAB-02"));
        Assert.Equal("receipt,qc_pass,issue,consume", await LedgerAsync(p, "ML-TAB-01"));
        Assert.Equal("2100|2100|0.000", await p.Sql<string>("""
            SELECT i.closed_at || '|' || s.occurred_at || '|' || s.qty_delta FROM inv.inventory_units i JOIN wip.units u ON u.unit_id = i.unit_id
            JOIN inv.stock_ledger s ON s.inv_unit_id = i.inv_unit_id AND s.kind = 'consume' WHERE u.unit_code = 'ML-TAB-01'
            """));
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM inv.inventory_units i JOIN mdm.materials m ON m.material_id = i.material_id WHERE m.material_code = 'POUCH-FILM' AND i.stock_status = 'issued' AND i.closed_at IS NULL"));
        // INV-W1 still holds: the closed lot stays issued
        Assert.Equal("", await p.Sql<string>("SELECT coalesce(string_agg(invariant_id || '=' || violations, ','), '') FROM ops.run_invariants(60000) WHERE invariant_id IN ('INV-W1','INV-W2') AND violations <> 0"));
    }

    /// <summary>
    /// Review C1. Two machines share TAB. The first one's Track-in is refused and its material goes back to the simulator (or the second one's request simply arrives first):
    /// the second declares only the later lot, so the earlier one is closed as consumed. The first machine's next Track-in declares the earlier lot again, because the line still
    /// holds some of it. That must be ALLOWED, the lot opens again (a 'reopen' ledger row), and nothing the invariants watch breaks.
    /// </summary>
    [Fact]
    public async Task A_consumed_lot_the_line_still_holds_is_accepted_again_and_reopened()
    {
        await using var p = await Line1.CreateAsync();
        await TabLotAsync(p, "LOT-X", "T-00001");
        await TabLotAsync(p, "LOT-Y", "T-00002", "TAB-2");
        // lot 01 left the warehouse earlier, on a Track-in that was refused afterwards (the simulator took the material and gave it back): issued, with its ledger rows
        await p.Exec("""
            WITH i AS (UPDATE inv.inventory_units SET stock_status = 'issued', location_id = (SELECT location_id FROM mcs.locations WHERE location_code = 'LINE-SIDE-A')
                       WHERE unit_id = (SELECT unit_id FROM wip.units WHERE unit_code = 'ML-TAB-01') RETURNING inv_unit_id, qty)
            INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, occurred_at)
            SELECT inv_unit_id, 'issue', -qty, 'available', 'issued', 1500 FROM i
            """);
        await p.InOkAsync("TAB-2", "LOT-Y", 10, 2100, inputs: ["ML-TAB-02"]); // the other machine declares only the later lot: 01 is closed as consumed here
        Assert.Equal("issued|consumed", await StatusAsync(p, "ML-TAB-01"));

        // this machine's Track-in declares the earlier lot again, because the line still holds some of it
        var again = await p.InAsync("TAB-1", "LOT-X", 10, 2200, inputs: ["ML-TAB-01"]);
        Assert.True(again.Decision == HandshakeDecision.Allow, string.Join(";", again.Reasons.Select(x => x.Code + " " + x.Observed)));
        Assert.Equal("issued|open", await StatusAsync(p, "ML-TAB-01"));
        Assert.Equal("receipt,qc_pass,issue,consume,reopen", await LedgerAsync(p, "ML-TAB-01"));
        Assert.Equal("0.000|issued|issued", await p.Sql<string>("""
            SELECT s.qty_delta || '|' || s.from_status || '|' || s.to_status FROM inv.stock_ledger s JOIN inv.inventory_units i ON i.inv_unit_id = s.inv_unit_id JOIN wip.units u ON u.unit_id = i.unit_id
            WHERE u.unit_code = 'ML-TAB-01' AND s.kind = 'reopen'
            """));
        Assert.Equal("issued|open", await StatusAsync(p, "ML-TAB-02")); // declaring 01 (earlier) does not close 02 (later)
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM inv.inventory_units i JOIN wip.units u ON u.unit_id = i.unit_id WHERE u.unit_code = 'ML-TAB-01'")); // reopened, not a second row
        Assert.Equal("", await p.Sql<string>("SELECT coalesce(string_agg(invariant_id || '=' || violations, ','), '') FROM ops.run_invariants(60000) WHERE invariant_id IN ('INV-W1','INV-W2','INV-L5') AND violations <> 0"));
    }

    /// <summary>A consumed lot is only reopened by a declaration: until then it counts as released for a Track-in that reads it, and a lot closed for any other reason stays refused.</summary>
    [Fact]
    public async Task Only_a_consumed_close_counts_as_released_a_returned_lot_stays_refused()
    {
        await using var p = await Line1.CreateAsync();
        await TabLotAsync(p, "LOT-X", "T-00001");
        await TabLotAsync(p, "LOT-Y", "T-00002", "TAB-2");
        await p.InOkAsync("TAB-1", "LOT-X", 10, 2000, inputs: ["ML-TAB-01"]);
        await p.InOkAsync("TAB-2", "LOT-Y", 10, 2100, inputs: ["ML-TAB-02"]);
        await p.Exec("UPDATE inv.inventory_units SET close_reason = 'returned' WHERE unit_id = (SELECT unit_id FROM wip.units WHERE unit_code = 'ML-TAB-01')");
        Assert.Contains((await p.InAsync("TAB-1", "LOT-X", 10, 2300, inputs: ["ML-TAB-01"])).Reasons, x => x.Code == ReasonCodes.MaterialNotReleased);
    }

    [Fact]
    public async Task A_Track_in_that_declares_both_lots_closes_neither()
    {
        await using var p = await Line1.CreateAsync();
        await TabLotAsync(p, "LOT-X", "T-00001");
        await TabLotAsync(p, "LOT-Y", "T-00002", "TAB-2");
        await p.InOkAsync("TAB-1", "LOT-X", 10, 2000, inputs: ["ML-TAB-01"]);
        await p.InOkAsync("TAB-2", "LOT-Y", 10, 2100, inputs: ["ML-TAB-01", "ML-TAB-02"]);
        Assert.Equal(("issued|open", "issued|open"), (await StatusAsync(p, "ML-TAB-01"), await StatusAsync(p, "ML-TAB-02")));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM inv.stock_ledger WHERE kind = 'consume'"));
    }

    [Fact]
    public async Task A_refused_Track_in_issues_nothing_and_a_replay_issues_nothing_twice()
    {
        await using var p = await Line1.CreateAsync();
        await TabLotAsync(p, "LOT-X", "T-00001");
        Assert.True((await p.Wms.ReceiveAsync(Rcpt("ML-TAB-90"), Ct)).Accepted); // still in the lab
        var refused = await p.InAsync("TAB-1", "LOT-X", 10, 2000, inputs: ["ML-TAB-01", "ML-TAB-90"]); // 90 is not released: the whole Track-in is refused
        Assert.Equal(HandshakeDecision.Reject, refused.Decision);
        Assert.Equal("available|open", await StatusAsync(p, "ML-TAB-01"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM inv.stock_ledger WHERE kind = 'issue'"));

        // an allowed Track-in sent twice with the same txn id: one issue
        var req = new TrackInRequest("TAB-1:900001", "TAB-1", 900001, "LOT-X", 10, 2500, 1, null, null, ["ML-TAB-01"], null, null);
        var first = Line1.Decided(await p.Mes.TrackInAsync(req, Ct));
        var again = Line1.Decided(await p.Mes.TrackInAsync(req, Ct));
        Assert.Contains("ALLOW", first);
        Assert.Equal(first, again);
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM inv.stock_ledger WHERE kind = 'issue'"));
    }

    // ───────────── finished stock, Hold sync, allocation, shipping ─────────────

    [Fact]
    public async Task A_tray_put_into_a_warehouse_slot_becomes_available_stock_and_a_Hold_blocks_it()
    {
        await using var p = await Line1.CreateAsync();
        var slot = await ShipTests.InspectedAndStoredAsync(p, "LOT-A", "T-00001", 100);
        Assert.Equal($"available|open|{slot}", await FgAsync(p, "LOT-A"));
        Assert.Equal("putaway", await FgLedgerAsync(p, "LOT-A"));
        Assert.Equal(24m, await p.Sql<decimal>("SELECT i.qty FROM inv.inventory_units i JOIN wip.lots l USING (lot_id) WHERE l.lot_code = 'LOT-A'"));

        await ShipTests.HoldLot(p, "LOT-A", 1400);
        Assert.Equal($"blocked|open|{slot}", await FgAsync(p, "LOT-A"));
        // a second Hold on a cell of the tray: releasing one of two keeps it blocked, releasing the last unblocks it
        await p.Exec("""
            WITH t AS (INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, unit_ref, actor, actor_role, reason_code, factory_at)
                       VALUES ('SYS-T-Hold-cell', 'Hold', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'LOT-A-C5', 'qa', 'quality', 'Q-BURR', 1500) RETURNING txn_no)
            INSERT INTO qual.holds (hold_kind, scope_kind, unit_id, reason_code, placed_by, placed_at, placed_txn_no)
            SELECT 'quality', 'unit', (SELECT unit_id FROM wip.units WHERE unit_code = 'LOT-A-C5'), 'Q-BURR', 'qa', 1500, txn_no FROM t
            """);
        await ReleaseHold(p, "Q-TIME", 1600);
        Assert.Equal($"blocked|open|{slot}", await FgAsync(p, "LOT-A"));
        await ReleaseHold(p, "Q-BURR", 1700);
        Assert.Equal($"available|open|{slot}", await FgAsync(p, "LOT-A"));
        Assert.Equal("putaway,block,unblock", await FgLedgerAsync(p, "LOT-A"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM ops.run_invariants(60000) WHERE invariant_id IN ('INV-H7','INV-A3','INV-L7') AND violations <> 0"));
    }

    [Fact]
    public async Task A_tray_held_before_it_is_stored_is_born_blocked()
    {
        await using var p = await Line1.CreateAsync();
        await ShipTests.CellTrayAt(p, "LOT-A", "T-00001", 23);
        await p.RunAsync("FIN-1", "LOT-A", 23, 200, 24, cells: Line1.Cells(23, Line1.All()));
        // the crane is on its way to store the tray when a Hold lands on the lot (a held tray is not sent to the warehouse's aging place in the first place)
        var (ask, _) = await p.AskAsync(W1, "T-00001", "FIN-1-PORT", 220);
        Assert.Equal(HandshakeDecision.Allow, ask.Decision);
        await p.PickAsync(p.StartReq(W1, "T-00001", 220));
        await ShipTests.HoldLot(p, "LOT-A", 225);
        Assert.Equal(TxnDecision.Accept, (await p.PutAsync(p.DoneReq(W1, "T-00001", ask.ToLocation!, 230))).Body.Decision);
        var slot = ask.ToLocation!;
        Assert.Equal($"blocked|open|{slot}", await FgAsync(p, "LOT-A"));
        Assert.Equal("putaway", await FgLedgerAsync(p, "LOT-A"));
        await ReleaseHold(p, "Q-TIME", 300);
        Assert.Equal($"available|open|{slot}", await FgAsync(p, "LOT-A"));
        Assert.Equal("putaway,unblock", await FgLedgerAsync(p, "LOT-A"));
    }

    [Fact]
    public async Task Ship_allocates_at_the_dock_request_picks_and_ships_and_closes_the_unit()
    {
        await using var p = await Line1.CreateAsync();
        var slot = await ShipTests.InspectedAndStoredAsync(p, "LOT-A", "T-00001", 100);
        await ShipTests.AgedAsync(p, "LOT-A", slot, 300, 1100);

        var (ask, _) = await p.AskAsync(W1, null, "WH-1", 2000);
        Assert.Equal("DOCK-1", ask.ToLocation);
        Assert.Equal("active", await AllocationsAsync(p, "LOT-A"));
        Assert.Equal($"available|open|{slot}", await FgAsync(p, "LOT-A")); // allocation does not change the stock status
        Assert.Equal("putaway,allocate", await FgLedgerAsync(p, "LOT-A"));
        // asking again for the same tray (the crane lost the answer) reuses its allocation
        var (again, _) = await p.AskAsync(W1, "T-00001", slot, 2000);
        Assert.Equal(HandshakeDecision.Reject, again.Decision); // the tray has an active job already: the old rule, not an allocation error
        Assert.Equal("active", await AllocationsAsync(p, "LOT-A"));

        await p.PickAsync(p.StartReq(W1, "T-00001", 2000));
        Assert.Equal(TxnDecision.Accept, (await p.PutAsync(p.DoneReq(W1, "T-00001", "DOCK-1", 2000))).Body.Decision);
        Assert.Equal("shipped", await AllocationsAsync(p, "LOT-A"));
        Assert.Equal($"available|shipped|{slot}", await FgAsync(p, "LOT-A"));
        Assert.Equal("putaway,allocate,ship", await FgLedgerAsync(p, "LOT-A"));
        // the shipment goes to the customer the allocation promised it to
        Assert.Equal(await p.Sql<string>("SELECT cu.customer_code FROM inv.allocations a JOIN inv.outbound_orders o USING (order_id) JOIN mdm.customers cu USING (customer_id)"),
            await p.Sql<string>("SELECT cu.customer_code FROM inv.shipments s JOIN mdm.customers cu USING (customer_id)"));
        Assert.Equal("", await p.Sql<string>("SELECT coalesce(string_agg(invariant_id || '=' || violations, ','), '') FROM ops.run_invariants(60000) WHERE violations <> 0 AND invariant_id IN ('INV-L5','INV-L7','INV-A1','INV-A2','INV-A3','INV-H7','INV-W1','INV-W2','INV-A4','INV-H3')"));
    }

    [Fact]
    public async Task A_Hold_after_allocation_cancels_it_and_the_ship_is_refused()
    {
        await using var p = await Line1.CreateAsync();
        var slot = await ShipTests.InspectedAndStoredAsync(p, "LOT-A", "T-00001", 100);
        await ShipTests.AgedAsync(p, "LOT-A", slot, 300, 1100);
        Assert.Equal("DOCK-1", (await p.AskAsync(W1, null, "WH-1", 2000)).Body.ToLocation);
        await p.PickAsync(p.StartReq(W1, "T-00001", 2000));
        Assert.Equal("active", await AllocationsAsync(p, "LOT-A"));

        await ShipTests.HoldLot(p, "LOT-A", 2000);
        Assert.Equal("cancelled", await AllocationsAsync(p, "LOT-A"));
        Assert.Equal($"blocked|open|{slot}", await FgAsync(p, "LOT-A"));
        Assert.Equal("putaway,allocate,block,unallocate", await FgLedgerAsync(p, "LOT-A")); // review M10: the cancellation is on the ledger too

        var (refused, _) = await p.PutAsync(p.DoneReq(W1, "T-00001", "DOCK-1", 2000));
        Assert.Equal((TxnDecision.Reject, ReasonCodes.Hold), (refused.Decision, refused.Reasons[0].Code));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM inv.shipments"));
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM inv.inventory_units WHERE closed_at IS NULL AND unit_kind = 'fg'"));

        // released: available again, asked again, a new allocation, shipped; the cancelled one stays as history
        await ReleaseHold(p, "Q-TIME", 2100);
        Assert.Equal($"available|open|{slot}", await FgAsync(p, "LOT-A"));
        Assert.Equal(("T-00001", "DOCK-1"), await p.MoveAsync(W1, null, "WH-1", 2200));
        Assert.Equal("cancelled,shipped", await AllocationsAsync(p, "LOT-A"));
        Assert.Equal("", await p.Sql<string>("SELECT coalesce(string_agg(invariant_id || '=' || violations, ','), '') FROM ops.run_invariants(60000) WHERE violations <> 0 AND invariant_id IN ('INV-L5','INV-L7','INV-A1','INV-A2','INV-A3','INV-H7','INV-W1','INV-W2','INV-A4','INV-H3')"));
    }

    [Fact]
    public async Task Ship_waits_for_the_stock_unit_before_locking_the_allocation()
    {
        await using var p = await Line1.CreateAsync();
        var slot = await ShipTests.InspectedAndStoredAsync(p, "LOT-A", "T-00001", 100);
        await ShipTests.AgedAsync(p, "LOT-A", slot, 300, 1100);
        await p.AskAsync(W1, null, "WH-1", 2000);
        await using var holder = await p.App.OpenConnectionAsync(Ct);
        await using var shipping = await p.App.OpenConnectionAsync(Ct);
        await using var holdTx = await holder.BeginTransactionAsync(Ct);
        await using var shipTx = await shipping.BeginTransactionAsync(Ct);
        var (allocation, unit) = await holder.QuerySingleAsync<(long, long)>(
            "SELECT allocation_id, inv_unit_id FROM inv.allocations WHERE status = 'active'", transaction: holdTx);
        var txnNo = await holder.ExecuteScalarAsync<long>("SELECT max(txn_no) FROM audit.txn_log", transaction: holdTx);
        await holder.ExecuteAsync("SELECT 1 FROM inv.inventory_units WHERE inv_unit_id = @unit FOR NO KEY UPDATE", new { unit }, holdTx);
        var ship = FinishedStock.PickAndShipAsync(shipping, shipTx, allocation, unit, 2100, txnNo, Ct);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            while (!await holder.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT pg_backend_pid() = ANY(pg_blocking_pids(@pid))", new { pid = shipping.ProcessID }, holdTx, cancellationToken: deadline.Token)))
                await Task.Delay(20, deadline.Token);

            // A Hold that already owns the stock row must still be able to lock its allocation immediately.
            await holder.ExecuteAsync("SELECT 1 FROM inv.allocations WHERE allocation_id = @allocation FOR NO KEY UPDATE NOWAIT",
                new { allocation }, holdTx);
        }
        finally
        {
            await holdTx.RollbackAsync(Ct);
            await ship;
        }
        Assert.Equal("shipped", await shipping.ExecuteScalarAsync<string>(
            "SELECT status FROM inv.allocations WHERE allocation_id = @allocation", new { allocation }, shipTx));
    }

    [Fact]
    public async Task Thirty_two_allocations_of_one_unit_have_exactly_one_winner()
    {
        await using var p = await Line1.CreateAsync();
        await ShipTests.InspectedAndStoredAsync(p, "LOT-A", "T-00001", 100);
        var inv = await p.Sql<long>("SELECT i.inv_unit_id FROM inv.inventory_units i JOIN wip.lots l USING (lot_id) WHERE l.lot_code = 'LOT-A'");
        var order = await p.Sql<long>("SELECT min(order_id) FROM inv.outbound_orders");
        var go = new TaskCompletionSource();
        var tasks = Enumerable.Range(0, 32).Select(_ => Task.Run(async () =>
        {
            await go.Task;
            await using var c = await p.App.OpenConnectionAsync(Ct);
            await using var tx = await c.BeginTransactionAsync(Ct);
            var r = await FinishedStock.AllocateAsync(c, tx, inv, order, 5000, null, Ct);
            await tx.CommitAsync(Ct);
            return r.Outcome;
        })).ToArray();
        go.SetResult();
        var outcomes = await Task.WhenAll(tasks);
        Assert.Equal(1, outcomes.Count(o => o == AllocationOutcome.Allocated));
        Assert.All(outcomes.Where(o => o != AllocationOutcome.Allocated), o => Assert.True(o is AllocationOutcome.AlreadyAllocated or AllocationOutcome.Contended, o.ToString()));
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM inv.allocations WHERE inv_unit_id = @inv AND status IN ('active','picked')", new { inv }));
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM inv.stock_ledger WHERE kind = 'allocate'"));
    }

    [Fact]
    public async Task A_blocked_unit_cannot_be_allocated()
    {
        await using var p = await Line1.CreateAsync();
        await ShipTests.InspectedAndStoredAsync(p, "LOT-A", "T-00001", 100);
        await ShipTests.HoldLot(p, "LOT-A", 400);
        var inv = await p.Sql<long>("SELECT i.inv_unit_id FROM inv.inventory_units i JOIN wip.lots l USING (lot_id) WHERE l.lot_code = 'LOT-A'");
        await using var c = await p.App.OpenConnectionAsync(Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        var r = await FinishedStock.AllocateAsync(c, tx, inv, await c.ExecuteScalarAsync<long>("SELECT min(order_id) FROM inv.outbound_orders", transaction: tx), 500, null, Ct);
        Assert.Equal(AllocationOutcome.NotAvailable, r.Outcome);
        Assert.Equal(AllocationOutcome.NoUnit, (await FinishedStock.AllocateAsync(c, tx, 999999, 1, 500, null, Ct)).Outcome);
    }

    // ───────────── review fixes: leaving the warehouse, Hold release after unbinding ─────────────

    /// <summary>Review M3 and M10: a tray that leaves the warehouse slot for a process place (not shipped) closes the unit and cancels its allocation, both on the ledger.</summary>
    [Fact]
    public async Task A_tray_that_leaves_the_warehouse_unshipped_cancels_its_allocation()
    {
        await using var p = await Line1.CreateAsync();
        var slot = await ShipTests.InspectedAndStoredAsync(p, "LOT-A", "T-00001", 100);
        await ShipTests.AgedAsync(p, "LOT-A", slot, 300, 1100);
        Assert.Equal("DOCK-1", (await p.AskAsync(W1, null, "WH-1", 2000)).Body.ToLocation);
        Assert.Equal("active", await AllocationsAsync(p, "LOT-A"));

        await using (var c = await p.Db.OpenAsync())
        {
            await using var tx = await c.BeginTransactionAsync(Ct);
            var lotId = await c.ExecuteScalarAsync<long>("SELECT lot_id FROM wip.lots WHERE lot_code = 'LOT-A'", transaction: tx);
            await FinishedStock.LeaveAsync(c, tx, lotId, 2100, null, Ct);
            await tx.CommitAsync(Ct);
        }
        Assert.Equal("cancelled", await AllocationsAsync(p, "LOT-A"));
        Assert.Equal($"available|adjusted|{slot}", await FgAsync(p, "LOT-A"));
        Assert.Equal("putaway,allocate,unallocate,adjust", await FgLedgerAsync(p, "LOT-A"));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM inv.allocations a JOIN inv.inventory_units u USING (inv_unit_id) WHERE a.status IN ('active','picked') AND u.closed_at IS NOT NULL"));
    }

    /// <summary>Review M4: a Hold on one cell blocks its tray; the cell is sorted out of the tray before the Hold is released; the release still finds the tray.</summary>
    [Fact]
    public async Task A_unit_Hold_released_after_its_cell_left_the_tray_still_unblocks_the_tray()
    {
        await using var p = await Line1.CreateAsync();
        var slot = await ShipTests.InspectedAndStoredAsync(p, "LOT-A", "T-00001", 100);
        await p.Exec("""
            WITH t AS (INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, unit_ref, actor, actor_role, reason_code, factory_at)
                       VALUES ('SYS-T-Hold-cell2', 'Hold', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'LOT-A-C5', 'qa', 'quality', 'Q-BURR', 1500) RETURNING txn_no)
            INSERT INTO qual.holds (hold_kind, scope_kind, unit_id, reason_code, placed_by, placed_at, placed_txn_no)
            SELECT 'quality', 'unit', (SELECT unit_id FROM wip.units WHERE unit_code = 'LOT-A-C5'), 'Q-BURR', 'qa', 1500, txn_no FROM t
            """);
        Assert.Equal($"blocked|open|{slot}", await FgAsync(p, "LOT-A"));
        await p.Exec("UPDATE wip.carrier_bindings SET to_at = 1550 WHERE to_at IS NULL AND unit_id = (SELECT unit_id FROM wip.units WHERE unit_code = 'LOT-A-C5')"); // the cell is sorted out
        await ReleaseHold(p, "Q-BURR", 1700);
        Assert.Equal($"available|open|{slot}", await FgAsync(p, "LOT-A"));
        Assert.Equal("putaway,block,unblock", await FgLedgerAsync(p, "LOT-A"));
    }

    // ───────────── reconciliation ─────────────

    [Fact]
    public async Task Reconciliation_finds_a_planted_location_mismatch_and_a_wrong_issue()
    {
        await using var p = await Line1.CreateAsync();
        var slot = await ShipTests.InspectedAndStoredAsync(p, "LOT-A", "T-00001", 100);
        var clean = await p.Wms.ReconcileAsync(28800, Ct);
        Assert.Equal((0, false), (clean.Diffs, clean.Replayed));
        Assert.True(clean.Checked >= 1);
        Assert.Equal($"28800|{clean.Checked}|0", await p.Sql<string>("SELECT run_at || '|' || checked || '|' || diffs FROM inv.reconciliation_runs WHERE run_id = @id", new { id = clean.RunId }));

        // WMS thinks the tray is in WH-0009; MCS has it in its slot. And a lot WMS says is issued that no run ever declared.
        await p.Exec("UPDATE inv.inventory_units SET location_id = (SELECT location_id FROM mcs.locations WHERE location_code = 'WH-0009') WHERE lot_id = (SELECT lot_id FROM wip.lots WHERE lot_code = 'LOT-A')");
        await p.Exec("UPDATE inv.inventory_units SET stock_status = 'issued' WHERE unit_id = (SELECT unit_id FROM wip.units WHERE unit_code = 'ML-TAB-03')");
        var run = await p.Wms.ReconcileAsync(57600, Ct);
        Assert.Equal(2, run.Diffs);
        var diffs = await p.Rows<string>("""
            SELECT d.kind || '|' || coalesce(w.location_code, '-') || '|' || coalesce(m.location_code, '-') FROM inv.reconciliation_diffs d
            LEFT JOIN mcs.locations w ON w.location_id = d.wms_location_id LEFT JOIN mcs.locations m ON m.location_id = d.mcs_location_id WHERE d.run_id = @id ORDER BY d.diff_id
            """, new { id = run.RunId });
        Assert.Equal(new[] { $"location_mismatch|WH-0009|{slot}", "issued_without_use|-|-" }, diffs);
        // review M8: the notes are Korean, and call MCS the crane's record (nobody counted the shelf)
        var notes = await p.Rows<string>("SELECT note FROM inv.reconciliation_diffs WHERE run_id = @id ORDER BY diff_id", new { id = run.RunId });
        Assert.Equal($"트레이 lot LOT-A: WMS 장부 위치는 WH-0009, MCS(크레인) 기록 위치는 {slot}입니다", notes[0]);
        Assert.Contains("장부는 라인으로 나갔다고 하는데", notes[1]);
        Assert.DoesNotMatch("[A-Za-z]{4,} (is|was|says) ", string.Join(" ", notes));
        Assert.Equal(2, await p.Sql<int>("SELECT diffs FROM inv.reconciliation_runs WHERE run_id = @id", new { id = run.RunId }));
        // the same boundary asked again is the same run
        var replay = await p.Wms.ReconcileAsync(57600, Ct);
        Assert.Equal((run.RunId, run.Diffs, true), (replay.RunId, replay.Diffs, replay.Replayed));
        Assert.Equal(2, await p.Sql<long>("SELECT count(*) FROM inv.reconciliation_runs"));
    }

    // ───────────── idempotency ─────────────

    [Fact]
    public async Task The_same_txn_id_twice_answers_the_same_and_writes_once()
    {
        await using var p = await Line1.CreateAsync();
        var n = new InboundNotice(WmsTxnIds.Notice("ASN-9"), "ASN-9", "TAB", 1, 10000, 1000, 500);
        var n1 = await p.Wms.NoticeAsync(n, Ct);
        var n2 = await p.Wms.NoticeAsync(n, Ct);
        Assert.Equal((true, false, true, true), (n1.Accepted, n1.Replayed, n2.Accepted, n2.Replayed));
        Assert.Equal(n1.Observed, n2.Observed);
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM inv.inbound_notices"));

        var r = Rcpt("ML-TAB-90", notice: "ASN-9");
        var r1 = await p.Wms.ReceiveAsync(r, Ct);
        var r2 = await p.Wms.ReceiveAsync(r, Ct);
        Assert.Equal((true, true), (r1.Accepted, r2.Replayed));
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM wip.units WHERE unit_code = 'ML-TAB-90'"));
        Assert.Equal("1", await p.Sql<string>("SELECT lots_received::text FROM inv.inbound_notices WHERE notice_code = 'ASN-9'"));

        var i = Iqc("ML-TAB-90", true);
        var i1 = await p.Wms.InspectAsync(i, Ct);
        var i2 = await p.Wms.InspectAsync(i, Ct);
        Assert.Equal((true, true, i1.Observed), (i1.Accepted, i2.Replayed, i2.Observed));
        Assert.Equal("receipt,qc_pass", await LedgerAsync(p, "ML-TAB-90")); // not twice

        // a refusal is stored too: the replay is the same refusal, and it did not turn into an acceptance
        var bad = new IqcReport("SYS-WMS-IQC-NONE", "ML-TAB-77", true, 30000);
        Assert.Equal((false, ReasonCodes.NoLot), ((await p.Wms.InspectAsync(bad, Ct)).Accepted, (await p.Wms.InspectAsync(bad, Ct)).ReasonCode));
        // the same id with other content is not the same call
        var other = await p.Wms.InspectAsync(i with { Passed = false }, Ct);
        Assert.Equal((false, ReasonCodes.TxnConflict), (other.Accepted, other.ReasonCode));
        Assert.Equal("available|open", await StatusAsync(p, "ML-TAB-90"));
    }

    [Fact]
    public async Task Concurrent_identical_receipts_write_one_lot()
    {
        await using var p = await Line1.CreateAsync();
        var r = Rcpt("ML-TAB-90");
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => p.Wms.ReceiveAsync(r, Ct))));
        Assert.All(answers, a => Assert.True(a.Accepted, a.Observed));
        Assert.Equal(1, answers.Count(a => !a.Replayed));
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM inv.inventory_units i JOIN wip.units u ON u.unit_id = i.unit_id WHERE u.unit_code = 'ML-TAB-90'"));
    }
}
