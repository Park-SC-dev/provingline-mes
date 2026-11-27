using Dapper;
using Npgsql;
using ProvingLine.Contracts;

namespace Plant.Mes.Transactions;

public sealed record LotRef(long LotId, int RouteId, int StepNo);
public sealed record RunRef(long RunId, string State, int OpId, int QtyIn, long TrackInAt);

/// <summary>
/// Everything a report about a run needs: which request, how to judge it, what to change when it is accepted.
/// Evaluate runs inside the transaction after the lot lock and the ledger re-read, so it may read what it judges with (Track-out reads the tray, the inputs, the spec row).
/// </summary>
public sealed record LotRunWork(
    string Kind, string TxnId, string EquipmentCode, long Seq, string LotCode, long FactoryTs, byte[] Hash,
    Func<NpgsqlConnection, NpgsqlTransaction, LotRef?, RunRef?, string?, Task<List<Reason>>> Evaluate,
    Func<NpgsqlConnection, NpgsqlTransaction, LotRef, RunRef, long, CancellationToken, Task> Apply);

/// <summary>
/// One Start or Track-out, in the skeleton Track-in uses (EquipmentTxn.RunOnceAsync): lot lock, ledger re-read, evaluate, ledger row, business rows, one transaction.
/// A replay returns the stored bytes. Unlike Track-in there is no table by run state: the equipment has already acted, so the first answer stays true.
/// </summary>
public static class LotRunTxn
{
    public static Task<TxnOutcome> RunOnceAsync(NpgsqlDataSource dataSource, LotRunWork w, ITxnFeed live, CancellationToken ct) =>
        EquipmentTxn.RunOnceAsync(dataSource, live, new LotTxn(w.Kind, w.TxnId, w.EquipmentCode, w.Seq, w.LotCode, w.FactoryTs, w.Hash,
            (_, _, stored) => Task.FromResult(TxnAnswers.ReplayReport(stored, w.Hash, w.TxnId)),
            (conn, tx, equipmentId, lotId) => DecideAsync(conn, tx, equipmentId, lotId, w, ct),
            ReapplyWhenNumberTaken: true), ct);

    static async Task<TxnVerdict> DecideAsync(NpgsqlConnection conn, NpgsqlTransaction tx, short equipmentId, long? lotId, LotRunWork w, CancellationToken ct)
    {
        var lot = lotId is null ? null : await conn.QuerySingleAsync<LotRef>(new CommandDefinition(
            "SELECT lot_id AS LotId, route_id AS RouteId, step_no::int AS StepNo FROM wip.lots WHERE lot_id = @id", new { id = lotId }, tx, cancellationToken: ct));
        var run = lot is null ? null : await conn.QuerySingleOrDefaultAsync<RunRef>(new CommandDefinition("""
            SELECT run_id AS RunId, run_state::text AS State, op_id::int AS OpId, qty_in AS QtyIn, track_in_at AS TrackInAt
            FROM wip.step_results WHERE lot_id = @lot AND equipment_id = @eq AND run_state IN ('A','R')
            """, new { lot = lot.LotId, eq = equipmentId }, tx, cancellationToken: ct));
#if PL_NO_STORED_RESPONSE
        // Negative control: with no stored answer a repeat cannot know it is one, so it takes the run it already ended for its own.
        run ??= lot is null ? null : await conn.QueryFirstOrDefaultAsync<RunRef>(new CommandDefinition("""
            SELECT run_id AS RunId, run_state::text AS State, op_id::int AS OpId, qty_in AS QtyIn, track_in_at AS TrackInAt
            FROM wip.step_results WHERE lot_id = @lot AND equipment_id = @eq ORDER BY run_id DESC LIMIT 1
            """, new { lot = lot.LotId, eq = equipmentId }, tx, cancellationToken: ct));
#endif
        var lastState = lot is null || run is not null ? null : await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT run_state::text FROM wip.step_results WHERE lot_id = @lot AND equipment_id = @eq ORDER BY run_id DESC LIMIT 1",
            new { lot = lot.LotId, eq = equipmentId }, tx, cancellationToken: ct));

        var reasons = await w.Evaluate(conn, tx, lot, run, lastState);
        var accept = reasons.Count == 0;
        return new TxnVerdict(TxnAnswers.Report(w.TxnId, reasons), accept ? TxnDecision.Accept : TxnDecision.Reject, async txnNo =>
        {
            if (accept) await w.Apply(conn, tx, lot!, run!, txnNo, ct);
        });
    }
}
