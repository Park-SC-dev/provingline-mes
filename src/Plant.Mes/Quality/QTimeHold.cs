using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using Plant.Mes.TrackIn;
using ProvingLine.Contracts;

namespace Plant.Mes.Quality;

/// <summary>
/// The Q-TIME Hold (J8, J29): placed by a MAX_TIME refusal in the Track-in's own transaction (the Track-in blocks even when the watch has stopped) and by the
/// Q-time watch (QTimeWatch). One SYS Hold transaction per target, numbered SYS-Hold-{target}-{op}-{factory_ts} (J37), so the same tray can be held again at a
/// later step after a release. An existing lot is held at lot scope, and only while it waits. A lot-making Track-in (P03) has no lot yet, so the declared batch
/// units whose tank transfer started the clock are held at unit scope (the new-lot path hands only input units to qual.active_holds);
/// the watch holds an overdue slurry batch the same way, where that Track-in will look. A target that already has an active Q-TIME Hold gets none.
/// The same number twice (the watch and a refusal in the same second, two refusals on one batch at once) is one Hold: the second insert does nothing.
/// The watch places at most one per overdue episode (HeldInWindowAsync): a released Hold is a person's decision and the watch does not undo it.
/// </summary>
public static class QTimeHold
{
    public const string Reason = "Q-TIME";
    public const string Actor = "MES";

    /// <summary>Track-in's MAX_TIME refusal: the lot, or for a new lot the declared batch units with a tank transfer. By is the refused transaction.</summary>
    public static async Task PlaceAsync(NpgsqlConnection c, NpgsqlTransaction tx, TrackInRequest r, TrackInInputs i, CancellationToken ct)
    {
        if (i.LotId is { } lot)
        {
            await OnLotAsync(c, tx, lot, r.LotCode, i.LotStatus, i.CheckedOp, r.FactoryTs, r.TxnId, ct);
            return;
        }
        // The batch units among the declared inputs that have a tank transfer: the ones whose clock ran out.
        var batches = await c.QueryAsync<(long Id, string Code)>(new CommandDefinition("""
            SELECT u.unit_id, u.unit_code FROM wip.units u
            WHERE u.unit_code = ANY (@codes) AND EXISTS (SELECT 1 FROM wip.vessel_transfers t WHERE t.batch_unit_id = u.unit_id)
            ORDER BY u.unit_id
            """, new { codes = (r.InputCodes ?? []).Distinct().ToArray() }, tx, cancellationToken: ct));
        foreach (var (id, code) in batches) await OnUnitAsync(c, tx, id, code, i.CheckedOp, r.FactoryTs, r.TxnId, ct);
    }

    /// <summary>
    /// Holds a lot at lot scope for overstaying the window of operation op. Only a lot that is waiting for the step overstayed it: a running lot started inside it,
    /// and a second Track-in with a new number (ALREADY_RUNNING) must not hold it after the fact. True when this call placed the Hold.
    /// </summary>
    public static async Task<bool> OnLotAsync(NpgsqlConnection c, NpgsqlTransaction tx, long lotId, string lotCode, string? lotStatus, int op, long at, string by, CancellationToken ct) =>
        lotStatus == "wait" && !await HasActiveAsync(c, tx, null, lotId, ct) && await HoldAsync(c, tx, "lot", null, lotId, lotCode, op, at, by, ct);

    /// <summary>Holds one unit (a slurry batch) at unit scope for overstaying the window of operation op. True when this call placed the Hold.</summary>
    public static async Task<bool> OnUnitAsync(NpgsqlConnection c, NpgsqlTransaction tx, long unitId, string unitCode, int op, long at, string by, CancellationToken ct) =>
        !await HasActiveAsync(c, tx, unitId, null, ct) && await HoldAsync(c, tx, "unit", unitId, null, unitCode, op, at, by, ct);

    /// <summary>J37: the target's code, the operation whose window ran out, and the factory second; the same three always give the same number.</summary>
    public static string TxnId(string targetCode, int op, long at) => $"{TxnPrefix(targetCode, op)}{at}";

    static string TxnPrefix(string targetCode, int op) => $"SYS-Hold-{targetCode}-{op}-";

    /// <summary>
    /// The watch's own rule: one Q-TIME Hold per overdue episode, never again after a person released it. True when the
    /// target already had a Q-TIME Hold, in any status, for this operation's window: placed at or after the window began (windowFrom: the wait_from Track-out
    /// for a lot, the tank transfer for a batch) under this target's and operation's number. This reads the Hold history, not whether the target is blocked
    /// now; that stays qual.active_holds. Track-in's MAX_TIME refusal does not ask it: the refusal still holds a lot that has no active Hold.
    /// </summary>
    public static Task<bool> HeldInWindowAsync(NpgsqlConnection c, NpgsqlTransaction tx, long? unit, long? lot, string targetCode, int op, long windowFrom, CancellationToken ct) =>
        c.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM qual.holds h JOIN audit.txn_log t ON t.txn_no = h.placed_txn_no
                           WHERE h.reason_code = @reason AND h.placed_at >= @windowFrom AND starts_with(t.txn_id, @prefix)
                             AND CASE WHEN @lot::bigint IS NULL THEN h.scope_kind = 'unit' AND h.unit_id = @unit::bigint
                                      ELSE h.scope_kind = 'lot' AND h.lot_id = @lot::bigint END)
            """, new { reason = Reason, windowFrom, prefix = TxnPrefix(targetCode, op), unit, lot }, tx, cancellationToken: ct));

    /// <summary>Whether the target already has an active Q-TIME Hold. Asked of qual.active_holds, the one Hold rule.</summary>
    static Task<bool> HasActiveAsync(NpgsqlConnection c, NpgsqlTransaction tx, long? unit, long? lot, CancellationToken ct) =>
        c.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM qual.active_holds(@units::bigint[], @lot::bigint, NULL::smallint) h
                           WHERE h.reason_code = @reason AND h.scope_kind = CASE WHEN @lot::bigint IS NULL THEN 'unit' ELSE 'lot' END)
            """, new { units = unit is { } u ? new[] { u } : Array.Empty<long>(), lot, reason = Reason }, tx, cancellationToken: ct));

    /// <summary>
    /// The SYS Hold transaction and its Hold row. A number already in the ledger means this Hold was placed already (or is being placed by a transaction this
    /// insert waits for): nothing is written and false comes back, instead of a duplicate txn_id (23505 on uq_txn_log_txn_id, a 500).
    /// </summary>
    static async Task<bool> HoldAsync(NpgsqlConnection c, NpgsqlTransaction tx, string scope, long? unit, long? lot, string targetCode, int op, long at, string by, CancellationToken ct)
    {
        var txnId = TxnId(targetCode, op, at);
        var response = JsonSerializer.Serialize(new { holdKind = "quality", scope, target = targetCode, reason = Reason, by });
        var txnNo = await c.ExecuteScalarAsync<long?>(new CommandDefinition("""
            INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, unit_ref, actor, actor_role, reason_code, factory_at)
            VALUES (@txnId, 'Hold', 'SYS', @hash, CAST(@response AS jsonb), @target, @actor, 'system', @reason, @at)
            ON CONFLICT DO NOTHING
            RETURNING txn_no
            """, new { txnId, hash = SHA256.HashData(Encoding.UTF8.GetBytes(txnId)), response, target = targetCode, actor = Actor, reason = Reason, at },
            tx, cancellationToken: ct));
        if (txnNo is null) return false;
        await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO qual.holds (hold_kind, scope_kind, unit_id, lot_id, reason_code, placed_by, placed_at, placed_txn_no)
            VALUES ('quality', @scope, @unit, @lot, @reason, @actor, @at, @txnNo)
            """, new { scope, unit, lot, reason = Reason, actor = Actor, at, txnNo }, tx, cancellationToken: ct));
        return true;
    }
}
