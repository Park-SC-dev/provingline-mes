using Dapper;
using Npgsql;
using ProvingLine.Contracts;

namespace Plant.Mes.Wms;

public enum AllocationOutcome
{
    /// <summary>A new active allocation was written.</summary>
    Allocated,
    /// <summary>The unit already has an active or picked allocation (this one or another caller's); nothing was written.</summary>
    AlreadyAllocated,
    /// <summary>The stock unit is closed or not available (blocked by a Hold, still in quality): INV-A2.</summary>
    NotAvailable,
    /// <summary>Another transaction holds the unit's row (SKIP LOCKED found nothing to lock). Ask again.</summary>
    Contended,
    /// <summary>No such stock unit.</summary>
    NoUnit,
}

public sealed record AllocationResult(AllocationOutcome Outcome, long? AllocationId, string Observed);

/// <summary>
/// Finished goods in WMS (D8, D9, D11). A tray lot that MCS puts into a warehouse slot becomes one open stock unit (quality, then available, or blocked at birth when a
/// Hold is active); when the dock is requested the unit is allocated to a standing order; the move done at the dock picks and ships it and closes the unit. A Hold placed
/// or released later is synced by the trigger tg_holds_sync_stock (0027). Every stock change appends inv.stock_ledger in the same transaction.
/// Lock order (data-model 10장): lots (the caller) → inventory_units (NO KEY UPDATE, SKIP LOCKED for allocation) → allocations.
/// </summary>
public static class FinishedStock
{
    /// <summary>The open stock unit of the lot and its status; null when the lot has none.</summary>
    public static Task<(long InvUnitId, string Status, int? LocationId, decimal Qty)?> OpenUnitAsync(NpgsqlConnection c, NpgsqlTransaction tx, long lotId, bool forUpdate, CancellationToken ct) =>
        c.QuerySingleOrDefaultAsync<(long, string, int?, decimal)?>(new CommandDefinition(
            "SELECT inv_unit_id, stock_status, location_id, qty FROM inv.inventory_units WHERE unit_kind = 'fg' AND lot_id = @lotId AND closed_at IS NULL" + (forUpdate ? " FOR NO KEY UPDATE" : ""),
            new { lotId }, tx, cancellationToken: ct));

    /// <summary>
    /// The tray lot stands in a warehouse slot at <paramref name="at"/>. No open unit: one is born (quality, then available; blocked if qual.active_holds finds a Hold,
    /// D8) with a putaway ledger row. An open unit in another slot: its location moves, with a putaway row. Returns the unit's id.
    /// </summary>
    public static async Task<long> PlaceAsync(NpgsqlConnection c, NpgsqlTransaction tx, long lotId, int locationId, long at, long? txnNo, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object args) => new(sql, args, tx, cancellationToken: ct);
        if (await OpenUnitAsync(c, tx, lotId, true, ct) is { } open)
        {
            if (open.LocationId != locationId)
            {
                await c.ExecuteAsync(Q("UPDATE inv.inventory_units SET location_id = @loc WHERE inv_unit_id = @id", new { loc = locationId, id = open.InvUnitId }));
                await c.ExecuteAsync(Q("""
                    INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, from_location_id, to_location_id, occurred_at, txn_no)
                    VALUES (@id, 'putaway', 0, NULL, NULL, @from, @loc, @at, @txnNo)
                    """, new { id = open.InvUnitId, from = open.LocationId, loc = locationId, at, txnNo }));
            }
            return open.InvUnitId;
        }

        // the same per-lot advisory lock the Hold trigger takes (0029, review M5): a Hold committing while this unit is born is either read below or finds the unit
        await c.ExecuteAsync(Q("SELECT pg_advisory_xact_lock(4207, @lotId::int)", new { lotId }));
        var qty = await c.ExecuteScalarAsync<int>(Q("SELECT qty FROM wip.lots WHERE lot_id = @lotId", new { lotId }));
        var id = await c.ExecuteScalarAsync<long>(Q("""
            INSERT INTO inv.inventory_units (unit_kind, lot_id, qty, uom, stock_status, location_id, opened_at)
            VALUES ('fg', @lotId, @qty, 'ea', 'quality', @loc, @at) RETURNING inv_unit_id
            """, new { lotId, qty, loc = locationId, at }));
        var held = await c.ExecuteScalarAsync<bool>(Q("""
            SELECT EXISTS (SELECT 1 FROM qual.active_holds(
                (SELECT coalesce(array_agg(b.unit_id), '{}') FROM wip.carrier_bindings b JOIN wip.lots l ON l.carrier_id = b.carrier_id WHERE l.lot_id = @lotId AND b.to_at IS NULL),
                @lotId, NULL::smallint))
            """, new { lotId }));
        var status = held ? "blocked" : "available";
        await c.ExecuteAsync(Q("UPDATE inv.inventory_units SET stock_status = @status, available_since = CASE WHEN @status = 'available' THEN @at END WHERE inv_unit_id = @id",
            new { status, at, id }));
        await c.ExecuteAsync(Q("""
            INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, to_location_id, occurred_at, txn_no)
            VALUES (@id, 'putaway', @qty, NULL, @status, @loc, @at, @txnNo)
            """, new { id, qty, status, loc = locationId, at, txnNo }));
        return id;
    }

    /// <summary>The tray lot left the warehouse for a process place: its open unit closes (adjusted) so no stock row points at a place the tray no longer is in.</summary>
    public static async Task LeaveAsync(NpgsqlConnection c, NpgsqlTransaction tx, long lotId, long at, long? txnNo, CancellationToken ct)
    {
        if (await OpenUnitAsync(c, tx, lotId, true, ct) is not { } open) return;
        // an allocation of a unit that is leaving without shipping is cancelled, with its ledger row; a unit never closes with an allocation still holding it
        await c.ExecuteAsync(new CommandDefinition("""
            WITH c AS (UPDATE inv.allocations SET status = 'cancelled', updated_at = @at WHERE inv_unit_id = @id AND status IN ('active', 'picked') RETURNING allocation_id)
            INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, from_location_id, occurred_at, txn_no)
            SELECT @id, 'unallocate', 0, @status, @status, @from, @at, @txnNo FROM c ORDER BY c.allocation_id
            """, new { id = open.InvUnitId, status = open.Status, from = open.LocationId, at, txnNo }, tx, cancellationToken: ct));
        await c.ExecuteAsync(new CommandDefinition("UPDATE inv.inventory_units SET closed_at = @at, close_reason = 'adjusted' WHERE inv_unit_id = @id", new { at, id = open.InvUnitId }, tx, cancellationToken: ct));
        await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, from_location_id, occurred_at, txn_no)
            VALUES (@id, 'adjust', @out, @status, NULL, @from, @at, @txnNo)
            """, new { id = open.InvUnitId, @out = -open.Qty, status = open.Status, from = open.LocationId, at, txnNo }, tx, cancellationToken: ct));
    }

    /// <summary>
    /// Allocates the stock unit to the order (D9, R5, INV-A1, INV-A2). The unit row is locked FOR NO KEY UPDATE SKIP LOCKED first (nothing found while the row exists =
    /// somebody else has it: <see cref="AllocationOutcome.Contended"/>), its status is read in a new statement after the lock, and only an open available unit with no
    /// active or picked allocation gets one. The partial UNIQUE index and the VG005 trigger stay as the last line: a race that still gets there is
    /// <see cref="AllocationOutcome.AlreadyAllocated"/> or <see cref="AllocationOutcome.NotAvailable"/>, never a second allocation, and the transaction stays usable.
    /// </summary>
    public static async Task<AllocationResult> AllocateAsync(NpgsqlConnection c, NpgsqlTransaction tx, long invUnitId, long orderId, long at, long? txnNo, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object? args = null) => new(sql, args ?? new { invUnitId }, tx, cancellationToken: ct);
        var locked = await c.ExecuteScalarAsync<long?>(Q("SELECT inv_unit_id FROM inv.inventory_units WHERE inv_unit_id = @invUnitId FOR NO KEY UPDATE SKIP LOCKED"));
        if (locked is null)
            return await c.ExecuteScalarAsync<bool>(Q("SELECT EXISTS (SELECT 1 FROM inv.inventory_units WHERE inv_unit_id = @invUnitId)"))
                ? new(AllocationOutcome.Contended, null, $"inv_unit={invUnitId};row=locked")
                : new(AllocationOutcome.NoUnit, null, $"inv_unit={invUnitId};exists=false");
        var (status, closed) = await c.QuerySingleAsync<(string, long?)>(Q("SELECT stock_status, closed_at FROM inv.inventory_units WHERE inv_unit_id = @invUnitId"));
        if (closed is not null || status != "available") return new(AllocationOutcome.NotAvailable, null, $"inv_unit={invUnitId};stock_status={status};closed={closed is not null}");
        if (await c.ExecuteScalarAsync<long?>(Q("SELECT allocation_id FROM inv.allocations WHERE inv_unit_id = @invUnitId AND status IN ('active','picked')")) is { } existing)
            return new(AllocationOutcome.AlreadyAllocated, existing, $"inv_unit={invUnitId};allocation={existing}");

        await tx.SaveAsync("wms_allocate", ct);
        try
        {
            var id = await c.ExecuteScalarAsync<long>(Q("""
                INSERT INTO inv.allocations (inv_unit_id, order_id, created_at, updated_at) VALUES (@invUnitId, @orderId, @at, @at) RETURNING allocation_id
                """, new { invUnitId, orderId, at }));
            await c.ExecuteAsync(Q("""
                INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, occurred_at, txn_no)
                VALUES (@invUnitId, 'allocate', 0, 'available', 'available', @at, @txnNo)
                """, new { invUnitId, at, txnNo }));
            await tx.ReleaseAsync("wms_allocate", ct);
            return new(AllocationOutcome.Allocated, id, $"inv_unit={invUnitId};allocation={id};order={orderId}");
        }
        catch (PostgresException e) when (e.SqlState == "23505" && e.ConstraintName == "uq_allocations_one_active")
        {
            await tx.RollbackAsync("wms_allocate", ct);
            return new(AllocationOutcome.AlreadyAllocated, null, $"inv_unit={invUnitId};allocation=taken");
        }
        catch (PostgresException e) when (e.SqlState == "VG005")
        {
            await tx.RollbackAsync("wms_allocate", ct);
            return new(AllocationOutcome.NotAvailable, null, $"inv_unit={invUnitId};stock_status=not_available");
        }
    }

    /// <summary>
    /// The dock request of a tray lot (MoveRequest, after ShipService.CheckAsync passed): makes sure the lot has an open stock unit (a tray stored before WMS existed, or by
    /// a test, gets one at the slot it stands in), then allocates it to the standing order whose customer is next (ShipService.OrderAsync counts allocations too).
    /// An allocation the unit already has (the request is asked again) is reused.
    /// </summary>
    public static async Task<AllocationResult> AllocateForShipmentAsync(NpgsqlConnection c, NpgsqlTransaction tx, long lotId, long at, CancellationToken ct)
    {
        var unit = await EnsureUnitAsync(c, tx, lotId, at, ct);
        if (unit is not { } id) return new(AllocationOutcome.NoUnit, null, $"lot={lotId};placement=none");
        var product = await c.ExecuteScalarAsync<short>(new CommandDefinition("SELECT product_id FROM wip.lots WHERE lot_id = @lotId", new { lotId }, tx, cancellationToken: ct));
        if (await ShipService.OrderAsync(c, tx, product, ct) is not { } order) return new(AllocationOutcome.NoUnit, null, $"product={product};outbound_order=none");
        return await AllocateAsync(c, tx, id, order.OrderId, at, null, ct);
    }

    /// <summary>The open stock unit of the lot, born at the tray's current placement when it has none (and stands somewhere). Null: no unit and no placement.</summary>
    public static async Task<long?> EnsureUnitAsync(NpgsqlConnection c, NpgsqlTransaction tx, long lotId, long at, CancellationToken ct)
    {
        if (await OpenUnitAsync(c, tx, lotId, false, ct) is { } open) return open.InvUnitId;
        var loc = await c.ExecuteScalarAsync<int?>(new CommandDefinition("""
            SELECT p.location_id FROM wip.lots l JOIN mcs.carrier_placements p ON p.carrier_id = l.carrier_id AND p.to_at IS NULL WHERE l.lot_id = @lotId
            """, new { lotId }, tx, cancellationToken: ct));
        return loc is { } here ? await PlaceAsync(c, tx, lotId, here, at, null, ct) : null;
    }

    /// <summary>The active allocation of the lot's open unit: its id, order and unit. Null: none.</summary>
    public static Task<(long AllocationId, long OrderId, long InvUnitId)?> ActiveAllocationAsync(NpgsqlConnection c, NpgsqlTransaction tx, long lotId, CancellationToken ct) =>
        c.QuerySingleOrDefaultAsync<(long, long, long)?>(new CommandDefinition("""
            SELECT a.allocation_id, a.order_id, a.inv_unit_id
            FROM inv.allocations a JOIN inv.inventory_units u ON u.inv_unit_id = a.inv_unit_id
            WHERE u.unit_kind = 'fg' AND u.lot_id = @lotId AND u.closed_at IS NULL AND a.status = 'active'
            """, new { lotId }, tx, cancellationToken: ct));

    /// <summary>
    /// The move done at the dock (D9): the active allocation is picked, then shipped, and the unit closes 'shipped' with a ship ledger row that takes the quantity out.
    /// Called by ShipService.ShipAsync with the allocation it found or just made.
    /// </summary>
    public static async Task PickAndShipAsync(NpgsqlConnection c, NpgsqlTransaction tx, long allocationId, long invUnitId, long at, long txnNo, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object args) => new(sql, args, tx, cancellationToken: ct);
        // lock order (review I1): the stock unit first, then its allocation, the same order the Hold trigger uses. The unit is read again after the lock.
        var (qty, status, from) = await c.QuerySingleAsync<(decimal, string, int?)>(Q("SELECT qty, stock_status, location_id FROM inv.inventory_units WHERE inv_unit_id = @id FOR NO KEY UPDATE", new { id = invUnitId }));
        await c.ExecuteAsync(Q("UPDATE inv.allocations SET status = 'picked', updated_at = @at WHERE allocation_id = @id AND status = 'active'", new { at, id = allocationId }));
        await c.ExecuteAsync(Q("UPDATE inv.allocations SET status = 'shipped', updated_at = @at WHERE allocation_id = @id AND status = 'picked'", new { at, id = allocationId }));
        await c.ExecuteAsync(Q("UPDATE inv.inventory_units SET closed_at = @at, close_reason = 'shipped' WHERE inv_unit_id = @id", new { at, id = invUnitId }));
        await c.ExecuteAsync(Q("""
            INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, from_location_id, occurred_at, txn_no)
            VALUES (@id, 'ship', @out, @status, NULL, @from, @at, @txnNo)
            """, new { id = invUnitId, @out = -qty, status, from, at, txnNo }));
    }
}
