using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;
using Plant.Mes.Equipment;
using Plant.Mes.Transactions;
using ProvingLine.Contracts;

namespace Plant.Mes.Start;

/// <summary>
/// Start event (recovery-matrix section 3 step 7): the equipment read a valid grant and began. Run A to R with the equipment's time,
/// and a standing-by machine becomes productive with one eqp.state_events row(Track-in never changes the equipment state).
/// </summary>
public sealed class StartService(NpgsqlDataSource dataSource, ILogger<StartService> log, ITxnFeed live)
{
    public static bool TryValidate([NotNullWhen(true)] StartRequest? r, [NotNullWhen(false)] out string? error) => TxnChecks.TryValidate(r, Check, out error);

    static string? Check(StartRequest r) =>
        TxnChecks.Lot(r.TxnId, r.EquipmentCode, r.Seq, r.LotCode, r.OpId, r.FactoryTs);

    public static byte[] RequestHash(StartRequest r) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"Start\n{r.TxnId}\n{r.EquipmentCode}\n{r.Seq}\n{r.LotCode}\n{r.OpId}\n{r.FactoryTs}")));

    public async Task<TxnOutcome> ExecuteAsync(StartRequest? request, CancellationToken ct)
    {
        if (!TryValidate(request, out var bad)) return new TxnOutcome.Invalid(bad);
        var r = request;
        var work = new LotRunWork(TxnKinds.Start, r.TxnId, r.EquipmentCode, r.Seq, r.LotCode, r.FactoryTs, RequestHash(r),
            (_, _, lot, run, last) => Task.FromResult(Evaluate(r, lot, run, last)),
            async (conn, tx, _, run, txnNo, token) =>
            {
                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE wip.step_results SET run_state = 'R', started_at = @ts, start_txn_no = @txnNo WHERE run_id = @id",
                    new { ts = r.FactoryTs, txnNo, id = run.RunId }, tx, cancellationToken: token));
                await EquipmentStatus.AfterStartAsync(conn, tx, r.EquipmentCode, r.FactoryTs, txnNo, token);
            });
        return await TxnRetry.RunAsync<TxnOutcome>("start", r.TxnId, log, () => LotRunTxn.RunOnceAsync(dataSource, work, live, ct), message => new TxnOutcome.Unavailable(message), ct);
    }

    static List<Reason> Evaluate(StartRequest r, LotRef? lot, RunRef? run, string? lastState)
    {
        var target = $"lot:{r.LotCode}";
        if (lot is null) return [new(ReasonCodes.NoLot, target, $"lot_code={r.LotCode}", "lot_registered")];
        if (run is not { State: RunState.Granted }) return [new(ReasonCodes.NoGrantedRun, target, $"run_state={run?.State ?? lastState ?? "none"}", "run_state=A")];
        var reasons = new List<Reason>();
        if (run.OpId != r.OpId) reasons.Add(new(ReasonCodes.StepMismatch, target, $"op_id={r.OpId}", $"op_id={run.OpId}"));
        if (r.FactoryTs < run.TrackInAt) reasons.Add(new(ReasonCodes.TimeOrder, target, $"factory_ts={r.FactoryTs}", $"factory_ts>={run.TrackInAt}"));
        return reasons;
    }
}
