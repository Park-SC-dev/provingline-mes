using Dapper;
using Npgsql;
using Plant.Mes.Transactions;

namespace Plant.Mes.Quality;

/// <summary>
/// The Q-time watch (J8, J29, operator-features B3): at a factory time, every lot that waits past its step's max_wait_s gets one Q-TIME Hold (QTimeHold, the rule
/// Track-in's MAX_TIME refusal uses). The window and its start follow the Track-in collector: the step the lot waits at, measured from the last Track-out at the
/// step's wait_from operation; a slurry batch waiting for the coater is measured from its tank transfer (P02 has no Track-out) and held at unit scope, because
/// the coater's Track-in makes a new lot and looks only at its declared input units. Overdue means elapsed &gt; max_wait_s, as MAX_TIME (exactly max is inside).
/// Lockstep mode calls it from the kernel's tick (IMesClock), live mode from Plant.Api's watch service; it never reads the wall clock.
/// A batch that is a declared input of an unfinished run is being coated, not waiting: its lot stays at P02 until the P03 Track-out.
/// One Hold per overdue episode: a target that had a Q-TIME Hold for this window, released or not, gets none again (QTimeHold.HeldInWindowAsync).
/// Each target is its own short transaction: the lot row is locked first (lock order 1, the lock Track-in takes), the overdue check is read again after the
/// lock, so a Track-in that moved the lot on or held it meanwhile is seen. Returns the number of Holds this run placed.
/// </summary>
public sealed class QTimeWatch(NpgsqlDataSource dataSource, ILogger<QTimeWatch> log)
{
    /// <summary>The Hold's "by" in its ledger answer: no equipment transaction asked for it.</summary>
    public const string By = "QTimeWatch";

    /// <summary>One Hold to place. Ref is when the window began: the wait_from Track-out, or the batch's tank transfer.</summary>
    sealed record Overdue(string Scope, long LotId, long? UnitId, string Code, int Op, long Ref);

    /// <summary>
    /// Lots past their window at @at, one row per Hold to place: lot scope for a lot waiting at a step with a window; unit scope for a lot whose next step's
    /// window counts from P02 (the slurry batch: reference = its tank transfer) and that no unfinished run has taken as a declared input (the coater has it).
    /// @lot narrows it to one lot (the re-check after the lock).
    /// </summary>
    const string OverdueSql = """
        SELECT 'lot' AS Scope, l.lot_id AS LotId, NULL::bigint AS UnitId, l.lot_code AS Code, rs.op_id::int AS Op, r.ref AS Ref
        FROM wip.lots l
        JOIN mdm.route_steps rs USING (route_id, step_no)
        CROSS JOIN LATERAL (SELECT max(s.track_out_at) AS ref FROM wip.step_results s WHERE s.lot_id = l.lot_id AND s.op_id = rs.wait_from_op_id AND s.run_state = 'D') r
        WHERE l.status = 'wait' AND rs.max_wait_s IS NOT NULL AND r.ref IS NOT NULL AND @at - r.ref > rs.max_wait_s
          AND (@lot::bigint IS NULL OR l.lot_id = @lot)
        UNION ALL
        SELECT 'unit', l.lot_id, u.unit_id, u.unit_code, rs.op_id::int, r.ref
        FROM wip.lots l
        JOIN wip.units u ON u.unit_id = l.unit_id
        JOIN mdm.route_steps rs ON rs.route_id = l.route_id
             AND rs.step_no = (SELECT min(x.step_no) FROM mdm.route_steps x WHERE x.route_id = l.route_id AND x.step_no > l.step_no)
        CROSS JOIN LATERAL (SELECT max(t.transferred_at) AS ref FROM wip.vessel_transfers t WHERE t.batch_unit_id = u.unit_id) r
        WHERE l.status = 'wait' AND rs.wait_from_op_id = 2 AND rs.max_wait_s IS NOT NULL AND r.ref IS NOT NULL AND @at - r.ref > rs.max_wait_s
          AND NOT EXISTS (SELECT 1 FROM wip.run_inputs ri JOIN wip.step_results s USING (run_id) WHERE ri.input_unit_id = u.unit_id AND s.run_state IN ('A','R'))
          AND (@lot::bigint IS NULL OR l.lot_id = @lot)
        ORDER BY 2, 3
        """;

    /// <summary>The largest factory_ts MES has received from equipment: live mode's "now" for this watch. Null until the first equipment transaction.</summary>
    public async Task<long?> LatestEquipmentFactoryTsAsync(CancellationToken ct)
    {
        await using var c = await dataSource.OpenConnectionAsync(ct);
        return await c.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT factory_at FROM audit.txn_log WHERE source_kind = 'EQP' ORDER BY factory_at DESC LIMIT 1", cancellationToken: ct));
    }

    public async Task<int> RunAsync(long factoryAt, CancellationToken ct)
    {
        List<Overdue> due;
        await using (var c = await dataSource.OpenConnectionAsync(ct))
            due = (await c.QueryAsync<Overdue>(new CommandDefinition(OverdueSql, new { at = factoryAt, lot = (long?)null }, cancellationToken: ct))).ToList();
        var placed = 0;
        foreach (var d in due)
        {
            var txnId = QTimeHold.TxnId(d.Code, d.Op, factoryAt);
            // Lock contention or a database that is away: this target waits for the next run (the Track-in still refuses it, J29).
            if (await TxnRetry.RunAsync("q-time watch", txnId, log, () => HoldOneAsync(d, factoryAt, ct), _ => false, ct)) placed++;
        }
        if (placed > 0) log.LogInformation("Q-time 감시: 공장 {At}초에 Hold {Count}건", factoryAt, placed);
        return placed;
    }

    async Task<bool> HoldOneAsync(Overdue d, long at, CancellationToken ct)
    {
        await using var c = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var status = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT status FROM wip.lots WHERE lot_id = @id FOR NO KEY UPDATE", new { id = d.LotId }, tx, cancellationToken: ct));
        // Read again after the lock, in a new statement: a Track-in that waited on the same lot row has committed by now.
        var still = (await c.QueryAsync<Overdue>(new CommandDefinition(OverdueSql, new { at, lot = d.LotId }, tx, cancellationToken: ct)))
            .FirstOrDefault(x => x.Scope == d.Scope && x.UnitId == d.UnitId && x.Op == d.Op);
        if (still is null) return false;
        // This episode had its Q-TIME Hold already (placed by this watch or a Track-in refusal), released or not: never again.
        if (await QTimeHold.HeldInWindowAsync(c, tx, d.UnitId, d.Scope == "lot" ? d.LotId : null, d.Code, d.Op, still.Ref, ct)) return false;
        var placed = d.Scope == "lot"
            ? await QTimeHold.OnLotAsync(c, tx, d.LotId, d.Code, status, d.Op, at, By, ct)
            : await QTimeHold.OnUnitAsync(c, tx, d.UnitId!.Value, d.Code, d.Op, at, By, ct);
        await tx.CommitAsync(ct);
        return placed;
    }
}
