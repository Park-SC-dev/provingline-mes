using Dapper;
using Npgsql;
using Plant.Mes.Transactions;
using ProvingLine.Contracts;

namespace Plant.Mes.Wms;

/// <summary>
/// Receiving and incoming inspection (D2, D3, D11). FactorySim is the physical world: it says a supplier notice was sent, a lot arrived, the lab judged it;
/// WMS records that, creates the stock, and the MES Track-in refuses what WMS has not released (<see cref="MaterialIssue"/>).
/// Notice: inv.inbound_notices. Receipt: the material lot (wip.units rank 1 + wip.material_lots, expiry = receipt + shelf life), one stock row in status quality at a
/// QC slot, a receipt ledger row. Inspection: pass makes it available in a raw slot (qc_pass), fail blocks it in quarantine and returns it to the supplier (qc_fail,
/// the row closed 'returned'). Every call is a SYS transaction keyed by its txn_id (<see cref="WmsTxnIds"/>): the same id twice answers the same and writes nothing.
/// </summary>
public sealed class ReceivingService(NpgsqlDataSource dataSource, ILogger<ReceivingService> log)
{
    const int QcSlots = 10, QuarantineSlots = 5, RawSlots = 40;

    static WmsAnswer Ok(string txnId, string observed) => new(txnId, true, null, observed);
    static WmsAnswer Refuse(string txnId, string code, string observed) => new(txnId, false, code, observed);
    static WmsAnswer Invalid(string txnId, string message) => new(txnId, false, ReasonCodes.CheckFailed, "invalid_request: " + message);
    static WmsAnswer Unavailable(string txnId, string message) => new(txnId, false, WmsReasons.Unavailable, message);
    static WmsAnswer Replay(WmsAnswer a) => a with { Replayed = true };
    static Func<WmsAnswer> Conflict(string txnId) => () => Refuse(txnId, ReasonCodes.TxnConflict, "txn_id=used_with_other_content");

    /// <summary>The number a lot code ends with (ML-NCM-30 is 30), 1 when it has none. Spreads lots over the slots the way the seed does.</summary>
    internal static int LotNumber(string lotCode)
    {
        var end = lotCode.Length;
        var start = end;
        while (start > 0 && char.IsAsciiDigit(lotCode[start - 1])) start--;
        return start == end || end - start > 9 ? 1 : int.Parse(lotCode.AsSpan(start, end - start));
    }

    // ───────────── Notice (ASN) ─────────────

    public async Task<WmsAnswer> NoticeAsync(InboundNotice n, CancellationToken ct)
    {
        if (n is null) return Invalid("", "body is empty");
        if (WmsTxn.Check(n.TxnId, n.FactoryTs, ("noticeCode", n.NoticeCode), ("material", n.Material)) is { } bad) return Invalid(n.TxnId ?? "", bad);
        if (n.LotCount <= 0 || n.QtyPerLot <= 0) return Invalid(n.TxnId, "lotCount and qtyPerLot must be above 0");
        var hash = WmsTxn.Hash("Notice", n.TxnId, n.NoticeCode, n.Material, n.LotCount, n.QtyPerLot, n.Eta, n.FactoryTs);
        return await WmsTxn.RunAsync<WmsAnswer>(dataSource, log, "wms-notice", TxnKinds.Notice, n.TxnId, n.NoticeCode, n.FactoryTs, hash, async (c, tx) =>
        {
            CommandDefinition Q(string sql, object args) => new(sql, args, tx, cancellationToken: ct);
            var material = await c.ExecuteScalarAsync<short?>(Q("SELECT material_id FROM mdm.materials WHERE material_code = @m", new { m = n.Material }));
            if (material is not { } id) return new WmsVerdict<WmsAnswer>(Refuse(n.TxnId, ReasonCodes.CheckFailed, $"material={n.Material};registered=false"));
            if (await c.ExecuteScalarAsync<bool>(Q("SELECT EXISTS (SELECT 1 FROM inv.inbound_notices WHERE notice_code = @code)", new { code = n.NoticeCode })))
                return new WmsVerdict<WmsAnswer>(Refuse(n.TxnId, ReasonCodes.TxnConflict, $"notice_code={n.NoticeCode};exists=true"));
            await c.ExecuteAsync(Q("""
                INSERT INTO inv.inbound_notices (notice_code, material_id, lot_count, qty_per_lot, eta, created_at)
                VALUES (@code, @material, @lots, @qty, @eta, @at)
                """, new { code = n.NoticeCode, material = id, lots = n.LotCount, qty = n.QtyPerLot, eta = n.Eta, at = n.FactoryTs }));
            return new WmsVerdict<WmsAnswer>(Ok(n.TxnId, $"notice={n.NoticeCode};material={n.Material};lots={n.LotCount};eta={n.Eta}"));
        }, Replay, Conflict(n.TxnId), m => Unavailable(n.TxnId, m), ct);
    }

    // ───────────── Receipt ─────────────

    public async Task<WmsAnswer> ReceiveAsync(Receipt r, CancellationToken ct)
    {
        if (r is null) return Invalid("", "body is empty");
        if (WmsTxn.Check(r.TxnId, r.FactoryTs, ("lotCode", r.LotCode), ("supplierLot", r.SupplierLot), ("material", r.Material)) is { } bad) return Invalid(r.TxnId ?? "", bad);
        if (r.Qty <= 0) return Invalid(r.TxnId, "qty must be above 0");
        if (r.NoticeCode is not null && string.IsNullOrWhiteSpace(r.NoticeCode)) return Invalid(r.TxnId, "noticeCode is blank (leave it out for an unannounced delivery)");
        var hash = WmsTxn.Hash("Receive", r.TxnId, r.NoticeCode, r.LotCode, r.SupplierLot, r.Material, r.Qty, r.FactoryTs);
        return await WmsTxn.RunAsync<WmsAnswer>(dataSource, log, "wms-receive", TxnKinds.Receive, r.TxnId, r.LotCode, r.FactoryTs, hash, async (c, tx) =>
        {
            CommandDefinition Q(string sql, object? args = null) => new(sql, args, tx, cancellationToken: ct);
            WmsVerdict<WmsAnswer> No(string code, string observed) => new(Refuse(r.TxnId, code, observed));
            var material = await c.QuerySingleOrDefaultAsync<(short Id, int? ShelfDays, string Uom)?>(Q(
                "SELECT material_id, shelf_life_days, uom FROM mdm.materials WHERE material_code = @m", new { m = r.Material }));
            if (material is not { } mat) return No(ReasonCodes.CheckFailed, $"material={r.Material};registered=false");
            if (await c.ExecuteScalarAsync<bool>(Q("SELECT EXISTS (SELECT 1 FROM wip.units WHERE unit_code = @code)", new { code = r.LotCode })))
                return No(ReasonCodes.TxnConflict, $"lot_code={r.LotCode};exists=true");

            long? noticeId = null;
            if (r.NoticeCode is { } code)
            {
                var notice = await c.QuerySingleOrDefaultAsync<(long Id, short Material, decimal Qty, int Lots, int Got, string Status)?>(Q(
                    "SELECT notice_id, material_id, qty_per_lot, lot_count, lots_received, status FROM inv.inbound_notices WHERE notice_code = @code FOR NO KEY UPDATE", new { code }));
                if (notice is not { } nt) return No(ReasonCodes.CheckFailed, $"notice={code};exists=false");
                if (nt.Material != mat.Id) return No(ReasonCodes.CheckFailed, $"notice={code};material={r.Material};notice_material=other");
                if (nt.Status != "open") return No(ReasonCodes.CheckFailed, $"notice={code};status={nt.Status}");
                if (nt.Qty != r.Qty) return No(ReasonCodes.QtyMismatch, $"notice={code};qty={r.Qty}");
                noticeId = nt.Id;
            }

            var n = LotNumber(r.LotCode);
            var qc = await c.ExecuteScalarAsync<int?>(Q("SELECT location_id FROM mcs.locations WHERE location_code = @code", new { code = $"QC-{n % QcSlots + 1:00}" }));
            if (qc is not { } qcId) return No(ReasonCodes.CheckFailed, $"qc_slot=none;lot={r.LotCode}");

            return new WmsVerdict<WmsAnswer>(Ok(r.TxnId, $"lot={r.LotCode};material={r.Material};qty={r.Qty};stock_status=quality;notice={r.NoticeCode ?? "none"}"), async txnNo =>
            {
                var unit = await c.ExecuteScalarAsync<long>(Q(
                    "INSERT INTO wip.units (unit_code, unit_rank, born_at, born_txn_no) VALUES (@code, 1, @at, @txnNo) RETURNING unit_id", new { code = r.LotCode, at = r.FactoryTs, txnNo }));
                await c.ExecuteAsync(Q("""
                    INSERT INTO wip.material_lots (unit_id, material_id, supplier_lot, received_at, expires_at)
                    VALUES (@unit, @material, @supplier, @at, CASE WHEN @shelf IS NULL THEN NULL ELSE @at + @shelf::bigint * 86400 END)
                    """, new { unit, material = mat.Id, supplier = r.SupplierLot, at = r.FactoryTs, shelf = mat.ShelfDays }));
                var inv = await c.ExecuteScalarAsync<long>(Q("""
                    INSERT INTO inv.inventory_units (unit_kind, unit_id, material_id, qty, uom, stock_status, location_id, opened_at)
                    VALUES ('raw', @unit, @material, @qty, @uom, 'quality', @qc, @at) RETURNING inv_unit_id
                    """, new { unit, material = mat.Id, qty = r.Qty, uom = mat.Uom, qc = qcId, at = r.FactoryTs }));
                await c.ExecuteAsync(Q("""
                    INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, to_location_id, occurred_at, txn_no)
                    VALUES (@inv, 'receipt', @qty, NULL, 'quality', @qc, @at, @txnNo)
                    """, new { inv, qty = r.Qty, qc = qcId, at = r.FactoryTs, txnNo }));
                if (noticeId is { } nid)
                    await c.ExecuteAsync(Q("""
                        UPDATE inv.inbound_notices SET lots_received = lots_received + 1, status = CASE WHEN lots_received + 1 >= lot_count THEN 'received' ELSE status END
                        WHERE notice_id = @nid
                        """, new { nid }));
            });
        }, Replay, Conflict(r.TxnId), m => Unavailable(r.TxnId, m), ct);
    }

    // ───────────── Inspection ─────────────

    public async Task<WmsAnswer> InspectAsync(IqcReport r, CancellationToken ct)
    {
        if (r is null) return Invalid("", "body is empty");
        if (WmsTxn.Check(r.TxnId, r.FactoryTs, ("lotCode", r.LotCode)) is { } bad) return Invalid(r.TxnId ?? "", bad);
        var hash = WmsTxn.Hash("Inspect", r.TxnId, r.LotCode, r.Passed, r.FactoryTs);
        return await WmsTxn.RunAsync<WmsAnswer>(dataSource, log, "wms-inspect", TxnKinds.Inspect, r.TxnId, r.LotCode, r.FactoryTs, hash, async (c, tx) =>
        {
            CommandDefinition Q(string sql, object? args = null) => new(sql, args, tx, cancellationToken: ct);
            WmsVerdict<WmsAnswer> No(string code, string observed) => new(Refuse(r.TxnId, code, observed));
            // Lock order step 1 is the lots, step 4 the stock rows; a raw lot has no lot row, so the stock row is the first lock here.
            var row = await c.QuerySingleOrDefaultAsync<(long Inv, string Status, int? Location, decimal Qty, long OpenedAt, short Material)?>(Q("""
                SELECT i.inv_unit_id, i.stock_status, i.location_id, i.qty, i.opened_at, i.material_id
                FROM wip.units u JOIN inv.inventory_units i ON i.unit_id = u.unit_id AND i.unit_kind = 'raw' AND i.closed_at IS NULL
                WHERE u.unit_code = @code FOR NO KEY UPDATE OF i
                """, new { code = r.LotCode }));
            if (row is not { } s) return No(ReasonCodes.NoLot, $"lot={r.LotCode};stock=none");
            if (s.Status != "quality") return No(ReasonCodes.StepMismatch, $"lot={r.LotCode};stock_status={s.Status}");
            if (r.FactoryTs < s.OpenedAt) return No(ReasonCodes.TimeOrder, $"factory_ts={r.FactoryTs};received_at={s.OpenedAt}");

            var n = LotNumber(r.LotCode);
            var target = r.Passed
                ? $"RM-{((s.Material - 1) * 3 + (n - 1) % 3) % RawSlots + 1:00}"
                : $"QUAR-{n % QuarantineSlots + 1:00}";
            var to = await c.ExecuteScalarAsync<int?>(Q("SELECT location_id FROM mcs.locations WHERE location_code = @code", new { code = target }));
            if (to is not { } toId) return No(ReasonCodes.CheckFailed, $"location={target};exists=false");

            return new WmsVerdict<WmsAnswer>(Ok(r.TxnId, $"lot={r.LotCode};iqc={(r.Passed ? "pass" : "fail")};stock_status={(r.Passed ? "available" : "blocked")}"), async txnNo =>
            {
                if (r.Passed)
                {
                    await c.ExecuteAsync(Q("UPDATE inv.inventory_units SET stock_status = 'available', location_id = @to, available_since = @at WHERE inv_unit_id = @inv",
                        new { to = toId, at = r.FactoryTs, inv = s.Inv }));
                    await c.ExecuteAsync(Q("""
                        INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, from_location_id, to_location_id, occurred_at, txn_no)
                        VALUES (@inv, 'qc_pass', 0, 'quality', 'available', @from, @to, @at, @txnNo)
                        """, new { inv = s.Inv, from = s.Location, to = toId, at = r.FactoryTs, txnNo }));
                    return;
                }
                // Failed: blocked in quarantine, then returned to the supplier: the row closes and the ledger takes the quantity out.
                await c.ExecuteAsync(Q("UPDATE inv.inventory_units SET stock_status = 'blocked', location_id = @to WHERE inv_unit_id = @inv", new { to = toId, inv = s.Inv }));
                await c.ExecuteAsync(Q("""
                    INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, from_location_id, to_location_id, occurred_at, txn_no)
                    VALUES (@inv, 'qc_fail', 0, 'quality', 'blocked', @from, @to, @at, @txnNo)
                    """, new { inv = s.Inv, from = s.Location, to = toId, at = r.FactoryTs, txnNo }));
                await c.ExecuteAsync(Q("UPDATE inv.inventory_units SET closed_at = @at, close_reason = 'returned' WHERE inv_unit_id = @inv", new { at = r.FactoryTs, inv = s.Inv }));
                await c.ExecuteAsync(Q("""
                    INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, from_location_id, occurred_at, txn_no)
                    VALUES (@inv, 'adjust', @out, 'blocked', NULL, @to, @at, @txnNo)
                    """, new { inv = s.Inv, @out = -s.Qty, to = toId, at = r.FactoryTs, txnNo }));
            });
        }, Replay, Conflict(r.TxnId), m => Unavailable(r.TxnId, m), ct);
    }
}

/// <summary>Reason words WMS answers with besides ProvingLine.Contracts.ReasonCodes.</summary>
public static class WmsReasons
{
    /// <summary>The database could not be reached or was too busy; nothing was written. Send the same txn_id again.</summary>
    public const string Unavailable = "UNAVAILABLE";
}
