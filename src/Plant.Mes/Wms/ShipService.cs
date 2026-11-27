using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using ProvingLine.Contracts;

namespace Plant.Mes.Wms;

/// <summary>
/// P25 Ship at its smallest (J5, J21, J35): the warehouse crane's MoveDone at the dock ships the tray in the same transaction. One shipment per tray, to the
/// standing order of the virtual customer whose turn it is (three customers in turn, J21), its cells as shipment_items, the bindings closed, the lot done, and
/// the carrier is an empty tray again (no placement, no open lot). Allocation, FEFO, reconciliation and the shipping gate are M2 WMS.
/// Check is asked twice: when the crane asks for the dock (MoveRequest) and again in the MoveDone that ships. The Hold rule is qual.active_holds (lot and cells,
/// J35: the shipment_items trigger sees cells only, so a lot-scope Q-TIME Hold would ship without this), and wip.assert_not_held runs before the shipment rows
/// as the database's last line (VG001 is retried by TxnRetry, and the retry's Check answers HOLD).
/// </summary>
public static class ShipService
{
    /// <summary>Shipping state of charge [추정: process-units P19 Shipping SoC 30%]; no measurement carries it in M1.</summary>
    public const decimal SocPct = 30.0m;
    public const string Actor = "WMS";

    sealed record LotRow(string LotCode, string Status, int CarrierId, short ProductId, string? ProcessUnit, int? WaitFromOp, int? MinWaitS);
    sealed record HoldRow(long HoldId, string HoldKind, string ScopeKind, string ReasonCode);

    /// <summary>Every reason the lot cannot ship at factory second at. Empty: it can.</summary>
    public static async Task<List<Reason>> CheckAsync(NpgsqlConnection c, NpgsqlTransaction tx, long lotId, long at, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object args) => new(sql, args, tx, cancellationToken: ct);
        var lot = await c.QuerySingleAsync<LotRow>(Q("""
            SELECT l.lot_code AS LotCode, l.status AS Status, l.carrier_id AS CarrierId, l.product_id AS ProductId, o.process_unit AS ProcessUnit,
                   rs.wait_from_op_id::int AS WaitFromOp, rs.min_wait_s AS MinWaitS
            FROM wip.lots l JOIN mdm.route_steps rs USING (route_id, step_no) JOIN mdm.operations o ON o.op_id = rs.op_id WHERE l.lot_id = @lotId
            """, new { lotId }));
        var target = $"lot:{lot.LotCode}";
        var refusals = new List<Reason>();
        if (lot.Status != "wait" || lot.ProcessUnit != "shipment")
        {
            refusals.Add(new(ReasonCodes.StepMismatch, target, $"status={lot.Status};process_unit={lot.ProcessUnit ?? "none"}", "status=wait;process_unit=shipment"));
            return refusals;
        }

        var (bound, cells, lastBound) = await c.QuerySingleAsync<(long, long, long?)>(Q("""
            SELECT count(*), count(x.cell_id), max(b.from_at)
            FROM wip.carrier_bindings b LEFT JOIN wip.cells x ON x.cell_id = b.unit_id WHERE b.carrier_id = @carrier AND b.to_at IS NULL
            """, new { carrier = lot.CarrierId }));
        if (bound != cells) refusals.Add(new(ReasonCodes.QtyMismatch, target, $"bound={bound};cells={cells}", "bound=cells"));
        // Closing a binding in the second it began would end where it began (ck_carrier_bindings_range): a decision, not a 500.
        if (lastBound >= at) refusals.Add(new(ReasonCodes.TimeOrder, target, $"factory_ts={at};bound_from={lastBound}", $"factory_ts>{lastBound}"));

        // The shipping step's minimum time, measured from the wait_from operation's Track-out (route step 25: 86,400 s after P23, line1-ci /100).
        if (lot.MinWaitS is { } min && lot.WaitFromOp is { } from)
        {
            var reference = await c.ExecuteScalarAsync<long?>(Q(
                "SELECT max(track_out_at) FROM wip.step_results WHERE lot_id = @lotId AND op_id = @from AND run_state = 'D'", new { lotId, from = (short)from }));
            if (reference is not { } r) refusals.Add(new(ReasonCodes.CheckFailed, target, $"reference_at=none;wait_from_op={from}", "reference_at=found"));
            else if (at - r < min) refusals.Add(new(ReasonCodes.MinTime, target, $"elapsed_s={at - r};from_op={from}", $"elapsed_s>={min}"));
        }

        if (await HoldAsync(c, tx, lot.CarrierId, lotId, target, ct) is { } held) refusals.Add(held);
        // WMS stock (D9, INV-A2): a stock unit that is not available (blocked, still in quality) cannot go. A Hold shows as HOLD above; this is the unit's own status.
        else if (await FinishedStock.OpenUnitAsync(c, tx, lotId, false, ct) is { } stock && stock.Status != "available")
            refusals.Add(new(ReasonCodes.CheckFailed, target, $"stock_status={stock.Status}", "stock_status=available"));

        if (await OrderAsync(c, tx, lot.ProductId, ct) is null) refusals.Add(new(ReasonCodes.CheckFailed, target, "outbound_order=none", "outbound_order=open"));
        return refusals;
    }

    /// <summary>
    /// The HOLD refusal for a tray lot with a row in qual.active_holds (its lot, or the cells bound to its tray: J35), or null. The one Hold rule for moves:
    /// the shipping check here and MCS's dispatch to a process destination (MoveService) both ask this; C# does not restate the rule.
    /// </summary>
    public static async Task<Reason?> HoldAsync(NpgsqlConnection c, NpgsqlTransaction tx, int carrierId, long lotId, string target, CancellationToken ct)
    {
        var holds = (await c.QueryAsync<HoldRow>(new CommandDefinition("""
            SELECT hold_id AS HoldId, hold_kind AS HoldKind, scope_kind AS ScopeKind, reason_code AS ReasonCode
            FROM qual.active_holds((SELECT coalesce(array_agg(unit_id), '{}') FROM wip.carrier_bindings WHERE carrier_id = @carrier AND to_at IS NULL), @lotId, NULL::smallint)
            ORDER BY hold_id
            """, new { carrier = carrierId, lotId }, tx, cancellationToken: ct))).ToList();
        return holds.Count == 0 ? null
            : new(ReasonCodes.Hold, target, string.Join(";", holds.Select(h => $"hold_id={h.HoldId},kind={h.HoldKind},scope={h.ScopeKind},reason={h.ReasonCode}")), "active_holds=0");
    }

    /// <summary>
    /// Ships the lot's tray at at, after CheckAsync passed in the same transaction: the SYS Ship transaction (SYS-Ship-{lot}, a lot ships once), the shipment
    /// (SHP-{lot} [가정: no shipment number format in the spec]), its cells, the bindings closed, the lot done. The caller closes the placement and the job.
    /// </summary>
    public static async Task<string> ShipAsync(NpgsqlConnection c, NpgsqlTransaction tx, long lotId, long at, string by, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object args) => new(sql, args, tx, cancellationToken: ct);
        var (lotCode, carrier, product) = await c.QuerySingleAsync<(string, int, short)>(Q("SELECT lot_code, carrier_id, product_id FROM wip.lots WHERE lot_id = @lotId", new { lotId }));
        await c.ExecuteAsync(Q("""
            SELECT wip.assert_not_held((SELECT coalesce(array_agg(unit_id), '{}') FROM wip.carrier_bindings WHERE carrier_id = @carrier AND to_at IS NULL), @lotId, NULL::smallint)
            """, new { carrier, lotId }));

        // The allocation made at the dock request (or made now, when none was) names the order, so the customer the tray was promised to is the one it ships to.
        var allocation = await FinishedStock.ActiveAllocationAsync(c, tx, lotId, ct);
        if (allocation is null)
        {
            var made = await FinishedStock.AllocateForShipmentAsync(c, tx, lotId, at, ct);
            if (made.Outcome is not (AllocationOutcome.Allocated or AllocationOutcome.AlreadyAllocated))
                throw new InvalidOperationException($"lot {lotCode} cannot be allocated: {made.Outcome} {made.Observed}");
            allocation = await FinishedStock.ActiveAllocationAsync(c, tx, lotId, ct)
                ?? throw new InvalidOperationException($"lot {lotCode} is allocated to a shipment that is already picked: {made.Observed}");
        }
        var (orderId, customerId, customerCode) = await c.QuerySingleAsync<(long, short, string)>(Q(
            "SELECT o.order_id, o.customer_id, cu.customer_code FROM inv.outbound_orders o JOIN mdm.customers cu USING (customer_id) WHERE o.order_id = @id", new { id = allocation.Value.OrderId }));
        var shipmentCode = "SHP-" + lotCode;
        var cells = await c.ExecuteScalarAsync<long>(Q(
            "SELECT count(*) FROM wip.carrier_bindings b JOIN wip.cells x ON x.cell_id = b.unit_id WHERE b.carrier_id = @carrier AND b.to_at IS NULL", new { carrier }));
        var txnId = $"SYS-Ship-{lotCode}";
        var response = JsonSerializer.Serialize(new { shipment = shipmentCode, customer = customerCode, cells, by });
        var txnNo = await c.ExecuteScalarAsync<long>(Q("""
            INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, unit_ref, actor, actor_role, factory_at)
            VALUES (@txnId, 'Ship', 'SYS', @hash, CAST(@response AS jsonb), @lotCode, @actor, 'system', @at)
            RETURNING txn_no
            """, new { txnId, hash = SHA256.HashData(Encoding.UTF8.GetBytes(txnId)), response, lotCode, actor = Actor, at }));
        var shipmentId = await c.ExecuteScalarAsync<long>(Q("""
            INSERT INTO inv.shipments (shipment_code, order_id, customer_id, shipped_at, soc_pct, txn_no)
            VALUES (@shipmentCode, @orderId, @customerId, @at, @soc, @txnNo) RETURNING shipment_id
            """, new { shipmentCode, orderId, customerId, at, soc = SocPct, txnNo }));
        // The cells first (the statement trigger checks their Holds once more), then the tray lets go of them.
        await c.ExecuteAsync(Q("""
            INSERT INTO inv.shipment_items (shipment_id, cell_id)
            SELECT @shipmentId, b.unit_id FROM wip.carrier_bindings b JOIN wip.cells x ON x.cell_id = b.unit_id WHERE b.carrier_id = @carrier AND b.to_at IS NULL ORDER BY b.position
            """, new { shipmentId, carrier }));
        await c.ExecuteAsync(Q("UPDATE wip.carrier_bindings SET to_at = @at WHERE carrier_id = @carrier AND to_at IS NULL", new { at, carrier }));
        await c.ExecuteAsync(Q("UPDATE wip.lots SET status = 'done', closed_at = @at WHERE lot_id = @lotId", new { at, lotId }));
        await FinishedStock.PickAndShipAsync(c, tx, allocation.Value.AllocationId, allocation.Value.InvUnitId, at, txnNo, ct);
        return shipmentCode;
    }

    /// <summary>
    /// The open standing order of the product whose customer has had the fewest shipments, counting trays already allocated to it and not shipped yet, customer code on
    /// a tie: CUST-A, CUST-B, CUST-C, CUST-A, ... (J21). Counting the allocations keeps the turn order when several trays are promised before the first one ships.
    /// </summary>
    internal static Task<(long OrderId, short CustomerId, string CustomerCode)?> OrderAsync(NpgsqlConnection c, NpgsqlTransaction tx, short product, CancellationToken ct) =>
        c.QuerySingleOrDefaultAsync<(long, short, string)?>(new CommandDefinition("""
            SELECT o.order_id, o.customer_id, cu.customer_code
            FROM inv.outbound_orders o JOIN mdm.customers cu USING (customer_id)
            WHERE o.status = 'open' AND o.product_id = @product
            ORDER BY (SELECT count(*) FROM inv.shipments s WHERE s.customer_id = o.customer_id)
                     + (SELECT count(*) FROM inv.allocations a JOIN inv.outbound_orders x ON x.order_id = a.order_id WHERE x.customer_id = o.customer_id AND a.status IN ('active','picked')),
                     cu.customer_code, o.order_id
            LIMIT 1
            """, new { product }, tx, cancellationToken: ct));
}
