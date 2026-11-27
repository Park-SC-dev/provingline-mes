using Dapper;
using Npgsql;
using ProvingLine.Contracts;

namespace Plant.Mes.Wms;

/// <summary>
/// What WMS knows about one raw material lot a Track-in declared (D6, D7): its stock status (null = no open stock row: unknown to WMS, or returned; a lot whose newest row was
/// closed as 'consumed' counts as issued, because the line may still hold some of it, see <see cref="MaterialIssue.IssueAsync"/>), its expiry,
/// and the available lots of the same material that expire strictly earlier and are not declared in the same Track-in (FEFO, R7; the same "strictly earlier" as INV-W2).
/// </summary>
public sealed record RawLotFacts(string UnitCode, string MaterialCode, string? StockStatus, long? ExpiresAt, IReadOnlyList<string> EarlierAvailable);

/// <summary>
/// The MES side of raw material issue. Two halves of one rule: <see cref="ReadAsync"/> gathers the facts the Track-in evaluator judges (inside the Track-in transaction,
/// like the rest of the inputs), and <see cref="IssueAsync"/> writes the issue in the same transaction as the run's inputs: a lot that is still available leaves the
/// warehouse the first time a Track-in declares it (stock status issued, line-side, a ledger issue row), a lot already issued stays as it is (a later Track-in may use it again).
/// Consumption inside the line stays MES genealogy (material_edges); WMS tracks whole lots.
/// </summary>
public static class MaterialIssue
{
    sealed class FactsRow
    {
        public string UnitCode { get; set; } = "";
        public string MaterialCode { get; set; } = "";
        public string? StockStatus { get; set; }
        public long? ExpiresAt { get; set; }
        public string[] Earlier { get; set; } = [];
    }

    /// <summary>Electrode operations (P01 to P07) issue to the electrode line side, later ones to the assembly line side.</summary>
    public static string LineSide(int op) => op <= Op.Notching ? "LINE-SIDE-E" : "LINE-SIDE-A";

    public static async Task<List<RawLotFacts>> ReadAsync(NpgsqlConnection c, NpgsqlTransaction tx, long[] unitIds, long at, CancellationToken ct)
    {
        var rows = await c.QueryAsync<FactsRow>(new CommandDefinition("""
            SELECT u.unit_code AS UnitCode, m.material_code AS MaterialCode, i.stock_status AS StockStatus, ml.expires_at AS ExpiresAt,
                   CASE WHEN i.stock_status = 'available' THEN
                     ARRAY(SELECT eu.unit_code FROM inv.inventory_units e
                           JOIN wip.material_lots ex ON ex.unit_id = e.unit_id JOIN wip.units eu ON eu.unit_id = ex.unit_id
                           WHERE e.unit_kind = 'raw' AND e.closed_at IS NULL AND e.stock_status = 'available' AND ex.material_id = ml.material_id
                             AND ex.expires_at > @at AND ex.expires_at < ml.expires_at AND NOT (ex.unit_id = ANY (@ids))
                           ORDER BY ex.expires_at, ex.unit_id LIMIT 3)
                   ELSE ARRAY[]::text[] END AS Earlier
            FROM wip.units u
            JOIN wip.material_lots ml ON ml.unit_id = u.unit_id
            JOIN mdm.materials m ON m.material_id = ml.material_id
            LEFT JOIN LATERAL (SELECT x.stock_status, x.closed_at, x.close_reason FROM inv.inventory_units x WHERE x.unit_id = u.unit_id AND x.unit_kind = 'raw' ORDER BY x.inv_unit_id DESC LIMIT 1) i
              ON (i.closed_at IS NULL OR i.close_reason = 'consumed')
            WHERE u.unit_id = ANY (@ids)
            ORDER BY u.unit_id
            """, new { ids = unitIds, at }, tx, cancellationToken: ct));
        return rows.Select(x => new RawLotFacts(x.UnitCode, x.MaterialCode, x.StockStatus, x.ExpiresAt, x.Earlier)).ToList();
    }

    /// <summary>
    /// The reasons of the declared lots, in the evaluator's order. A lot not released (anything but available or issued, or no stock row) is MATERIAL_NOT_RELEASED; a lot
    /// at or past its expiry is MATERIAL_EXPIRED; a lot still in the warehouse (available) with an earlier-expiring available lot left out is FEFO_VIOLATION.
    /// </summary>
    public static IEnumerable<Reason> Judge(IReadOnlyList<RawLotFacts> lots, long at)
    {
        foreach (var l in lots)
        {
            var target = $"material_lot:{l.UnitCode}";
            if (l.StockStatus is not ("available" or "issued"))
                yield return new(ReasonCodes.MaterialNotReleased, target, $"stock_status={l.StockStatus ?? "none"}", "stock_status=available|issued");
            if (l.ExpiresAt is { } exp && exp <= at)
                yield return new(ReasonCodes.MaterialExpired, target, $"expires_at={exp};at={at}", $"expires_at>{at}");
            if (l.StockStatus == "available" && l.EarlierAvailable.Count > 0)
                yield return new(ReasonCodes.FefoViolation, target, $"expires_at={l.ExpiresAt};earlier_available={string.Join(',', l.EarlierAvailable)}", "earlier_available=none");
        }
    }

    /// <summary>
    /// Issues the declared raw lots that are still available, oldest expiry first (so INV-W2 sees the earlier lot already issued when the later one's row is written),
    /// at factory second <paramref name="at"/>, ledger rows pointing at the Track-in's transaction. Returns how many lots left the warehouse.
    /// </summary>
    public static async Task<int> IssueAsync(NpgsqlConnection c, NpgsqlTransaction tx, IReadOnlyList<string> unitCodes, int op, long at, long txnNo, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object args) => new(sql, args, tx, cancellationToken: ct);
        var due = (await c.QueryAsync<(long Inv, decimal Qty, int? Location)>(Q("""
            SELECT i.inv_unit_id, i.qty, i.location_id
            FROM inv.inventory_units i JOIN wip.units u ON u.unit_id = i.unit_id JOIN wip.material_lots ml ON ml.unit_id = i.unit_id
            WHERE i.unit_kind = 'raw' AND i.closed_at IS NULL AND i.stock_status = 'available' AND u.unit_code = ANY (@codes)
            ORDER BY ml.expires_at, i.inv_unit_id
            FOR NO KEY UPDATE OF i
            """, new { codes = unitCodes.ToArray() }))).ToList();
        if (due.Count > 0)
        {
            var side = await c.ExecuteScalarAsync<int?>(Q("SELECT location_id FROM mcs.locations WHERE location_code = @code", new { code = LineSide(op) }));
            foreach (var (inv, qty, from) in due)
            {
                await c.ExecuteAsync(Q("UPDATE inv.inventory_units SET stock_status = 'issued', location_id = @side WHERE inv_unit_id = @inv", new { side, inv }));
                await c.ExecuteAsync(Q("""
                    INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, from_location_id, to_location_id, occurred_at, txn_no)
                    VALUES (@inv, 'issue', @out, 'available', 'issued', @from, @side, @at, @txnNo)
                    """, new { inv, @out = -qty, from, side, at, txnNo }));
            }
        }
        await ReopenConsumedAsync(c, tx, unitCodes, at, txnNo, ct);
        await CloseConsumedAsync(c, tx, unitCodes, at, txnNo, ct);
        return due.Count;
    }

    /// <summary>
    /// A declared lot that was closed as consumed (CloseConsumedAsync inferred that the line was done with it) is declared again, so the line still holds some of it: a
    /// refused Track-in gave material back to the simulator, or machines sharing a material declared out of order (review C1). The same row opens again (closed_at and
    /// close_reason cleared, stock status stays issued, so the line-side count is honest and INV-L5 still has one row) with a 'reopen' ledger row on this transaction.
    /// Only a lot whose newest row was closed as consumed is reopened; a returned, shipped or scrapped lot never is (the Track-in refused it before it got here).
    /// </summary>
    static async Task ReopenConsumedAsync(NpgsqlConnection c, NpgsqlTransaction tx, IReadOnlyList<string> unitCodes, long at, long txnNo, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object args) => new(sql, args, tx, cancellationToken: ct);
        await c.ExecuteAsync(Q("""
            WITH r AS (
              SELECT i.inv_unit_id, i.location_id
              FROM inv.inventory_units i JOIN wip.units u ON u.unit_id = i.unit_id
              WHERE i.unit_kind = 'raw' AND i.closed_at IS NOT NULL AND i.close_reason = 'consumed' AND u.unit_code = ANY (@codes)
                AND i.inv_unit_id = (SELECT max(y.inv_unit_id) FROM inv.inventory_units y WHERE y.unit_id = i.unit_id AND y.unit_kind = 'raw')
                AND NOT EXISTS (SELECT 1 FROM inv.inventory_units o WHERE o.unit_id = i.unit_id AND o.unit_kind = 'raw' AND o.closed_at IS NULL)
              ORDER BY i.inv_unit_id
              FOR NO KEY UPDATE OF i),
            upd AS (UPDATE inv.inventory_units i SET closed_at = NULL, close_reason = NULL FROM r WHERE i.inv_unit_id = r.inv_unit_id RETURNING i.inv_unit_id, r.location_id)
            INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, from_location_id, to_location_id, occurred_at, txn_no)
            SELECT inv_unit_id, 'reopen', 0, 'issued', 'issued', location_id, location_id, @at, @txnNo FROM upd ORDER BY inv_unit_id
            """, new { codes = unitCodes.ToArray(), at, txnNo }));
    }

    /// <summary>
    /// The line usually draws each material in lot order, but not always: parallel machines share one material and take it when they plan, and a refused Track-in hands its
    /// material back (review C1). So this is a good guess, not a fact, and <see cref="ReopenConsumedAsync"/> undoes it when the guess was wrong.
    /// The rule (per pole where the material belongs to one pole: NCM, PVDF, CB, NMP, AL-FOIL cathode and GRAPHITE, CMC, CU-FOIL anode are separate materials, so "same material"
    /// already means "same pole"): when a Track-in declares lots of a material, every other open issued lot of that material that comes
    /// earlier in FEFO order than the earliest declared lot (expires_at, then inv_unit_id) and is not declared here has been used up: closed as consumed at this Track-in's factory time,
    /// stock status left at issued (INV-W1 looks for an issued lot behind every run input), one 'consume' ledger row on this transaction. Qty delta 0: the lot left the warehouse at issue.
    /// </summary>
    static async Task CloseConsumedAsync(NpgsqlConnection c, NpgsqlTransaction tx, IReadOnlyList<string> unitCodes, long at, long txnNo, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object args) => new(sql, args, tx, cancellationToken: ct);
        await c.ExecuteAsync(Q("""
            WITH declared AS (
              SELECT ml.material_id, ml.unit_id, ml.expires_at, i.inv_unit_id
              FROM wip.units u JOIN wip.material_lots ml ON ml.unit_id = u.unit_id
              JOIN inv.inventory_units i ON i.unit_id = u.unit_id AND i.unit_kind = 'raw'
              WHERE u.unit_code = ANY (@codes)),
            first AS (SELECT DISTINCT ON (material_id) material_id, expires_at AS first_exp, inv_unit_id AS first_inv FROM declared ORDER BY material_id, expires_at, inv_unit_id),
            stale AS (
              SELECT i.inv_unit_id, i.qty, i.location_id
              FROM inv.inventory_units i JOIN wip.material_lots ml ON ml.unit_id = i.unit_id
              JOIN first f ON f.material_id = ml.material_id
              WHERE i.unit_kind = 'raw' AND i.closed_at IS NULL AND i.stock_status = 'issued'
                AND ml.unit_id NOT IN (SELECT unit_id FROM declared)
                AND (ml.expires_at, i.inv_unit_id) < (f.first_exp, f.first_inv)
              ORDER BY ml.expires_at, i.inv_unit_id
              FOR NO KEY UPDATE OF i),
            upd AS (UPDATE inv.inventory_units i SET closed_at = @at, close_reason = 'consumed' FROM stale s WHERE i.inv_unit_id = s.inv_unit_id RETURNING i.inv_unit_id, s.location_id)
            INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, from_location_id, to_location_id, occurred_at, txn_no)
            SELECT inv_unit_id, 'consume', 0, 'issued', 'issued', location_id, location_id, @at, @txnNo FROM upd ORDER BY inv_unit_id
            """, new { codes = unitCodes.ToArray(), at, txnNo }));
    }
}
