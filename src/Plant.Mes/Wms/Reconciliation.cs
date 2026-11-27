using Dapper;
using Npgsql;
using Plant.Mes.Transactions;
using ProvingLine.Contracts;

namespace Plant.Mes.Wms;

/// <summary>
/// Stock reconciliation (D10, R8, INV-L7): WMS's books are compared with the other two systems that know the same things, and every difference is written for a person to
/// judge (the run in inv.reconciliation_runs, one row per difference in inv.reconciliation_diffs). It compares
/// (1) the location of every open finished-goods unit with MCS's current placement of its tray (location_mismatch; the lost-completion-signal case, F-W2), and
/// (2) the raw lots: a unit WMS says is issued must have been declared in some run (issued_without_use), and a unit a run declared must be issued in WMS (use_without_issue).
/// The kind column is the code; the note is written in Korean for the screen. It writes nothing but the run, and only a txn_id-keyed call writes at all: SYS-WMS-RECON-{factoryTs} is idempotent, so the same boundary asked twice is one run.
/// Callers: lockstep every 8 factory hours (the sim's MesTick boundary, Task 3), live mode a background service, and after a fault recovery.
/// </summary>
public sealed class Reconciliation(NpgsqlDataSource dataSource, ILogger<Reconciliation> log)
{
    /// <summary>Factory seconds between periodic runs (8 hours).</summary>
    public const long PeriodS = 8 * 3600;

    /// <summary>Factory second of the newest run in inv.reconciliation_runs; 0 when there is none.</summary>
    public async Task<long> LastRunAtAsync(CancellationToken ct)
    {
        await using var c = await dataSource.OpenConnectionAsync(ct);
        return await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT coalesce(max(run_at), 0)::bigint FROM inv.reconciliation_runs", cancellationToken: ct));
    }

    /// <summary>
    /// Runs one reconciliation. A RunId of 0 in the answer means no run was written (a conflicting txn, or WMS could not decide): the caller must try again, see
    /// <see cref="ReconciliationAnswer.Done"/>.
    /// </summary>
    public async Task<ReconciliationAnswer> RunAsync(long factoryTs, string trigger, CancellationToken ct)
    {
        var txnId = WmsTxnIds.Reconcile(factoryTs);
        if (factoryTs is < TxnChecks.MinFactoryTs or > TxnChecks.MaxFactoryTs) return new(txnId, 0, 0, 0);
        var hash = WmsTxn.Hash("Reconcile", txnId, factoryTs);
        return await WmsTxn.RunAsync<ReconciliationAnswer>(dataSource, log, "wms-reconcile", TxnKinds.Reconcile, txnId, null, factoryTs, hash, async (c, tx) =>
        {
            CommandDefinition Q(string sql, object? args = null) => new(sql, args, tx, cancellationToken: ct);
            var run = await c.ExecuteScalarAsync<long>(Q("INSERT INTO inv.reconciliation_runs (run_at, trigger_kind) VALUES (@at, @trigger) RETURNING run_id", new { at = factoryTs, trigger }));
            var checkedFg = await c.ExecuteScalarAsync<int>(Q("SELECT count(*)::int FROM inv.inventory_units WHERE unit_kind = 'fg' AND closed_at IS NULL"));
            var checkedRaw = await c.ExecuteScalarAsync<int>(Q("""
                SELECT count(*)::int FROM inv.inventory_units u
                WHERE u.unit_kind = 'raw' AND (u.stock_status = 'issued' OR EXISTS (SELECT 1 FROM wip.run_inputs ri WHERE ri.input_unit_id = u.unit_id))
                """));
            var diffs = await c.ExecuteAsync(Q("""
                INSERT INTO inv.reconciliation_diffs (run_id, inv_unit_id, kind, wms_location_id, mcs_location_id, note)
                SELECT @run, u.inv_unit_id, 'location_mismatch', u.location_id, p.location_id,
                       '트레이 lot ' || l.lot_code || ': WMS 장부 위치는 ' || coalesce(wl.location_code, '없음') || ', MCS(크레인) 기록 위치는 ' || coalesce(ml.location_code, '없음') || '입니다'
                FROM inv.inventory_units u
                JOIN wip.lots l ON l.lot_id = u.lot_id
                LEFT JOIN mcs.carrier_placements p ON p.carrier_id = l.carrier_id AND p.to_at IS NULL
                LEFT JOIN mcs.locations wl ON wl.location_id = u.location_id
                LEFT JOIN mcs.locations ml ON ml.location_id = p.location_id
                WHERE u.unit_kind = 'fg' AND u.closed_at IS NULL AND u.location_id IS DISTINCT FROM p.location_id
                ORDER BY u.inv_unit_id
                """, new { run }));
            diffs += await c.ExecuteAsync(Q("""
                INSERT INTO inv.reconciliation_diffs (run_id, inv_unit_id, kind, note)
                SELECT @run, u.inv_unit_id, 'issued_without_use', '자재 lot ' || x.unit_code || ': 장부는 라인으로 나갔다고 하는데 이 lot을 쓴 기록(투입 선언)이 없습니다'
                FROM inv.inventory_units u JOIN wip.units x ON x.unit_id = u.unit_id
                WHERE u.unit_kind = 'raw' AND u.stock_status = 'issued' AND NOT EXISTS (SELECT 1 FROM wip.run_inputs ri WHERE ri.input_unit_id = u.unit_id)
                ORDER BY u.inv_unit_id
                """, new { run }));
            diffs += await c.ExecuteAsync(Q("""
                INSERT INTO inv.reconciliation_diffs (run_id, inv_unit_id, kind, note)
                SELECT @run, u.inv_unit_id, 'use_without_issue', '자재 lot ' || x.unit_code || ': 쓴 기록(투입 선언)은 있는데 장부 상태는 ' || CASE u.stock_status WHEN 'available' THEN '쓸 수 있음(창고)' WHEN 'quality' THEN '검사 중' WHEN 'blocked' THEN '막힘' ELSE u.stock_status END || '입니다'
                FROM inv.inventory_units u JOIN wip.units x ON x.unit_id = u.unit_id
                WHERE u.unit_kind = 'raw' AND u.stock_status <> 'issued' AND EXISTS (SELECT 1 FROM wip.run_inputs ri WHERE ri.input_unit_id = u.unit_id)
                ORDER BY u.inv_unit_id
                """, new { run }));
            await c.ExecuteAsync(Q("UPDATE inv.reconciliation_runs SET checked = @total, diffs = @diffs WHERE run_id = @run", new { total = checkedFg + checkedRaw, diffs, run }));
            return new WmsVerdict<ReconciliationAnswer>(new(txnId, run, checkedFg + checkedRaw, diffs));
        }, a => a with { Replayed = true }, () => new(txnId, 0, 0, 0), m => new(txnId, 0, 0, 0), ct);
    }
}
