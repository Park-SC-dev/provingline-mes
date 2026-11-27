using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using Plant.Mes.Transactions;
using ProvingLine.Contracts;

namespace Plant.Mes.TrackOut;

/// <summary>
/// Where a lot stands after its Track-out (M0 rule, J18 additions). Nothing good left: closed where it is, and the end is recorded as a system Scrap transaction
/// (SYS-Scrap-{lot}, reason SCR-NG; M0 ledger "전량 불량 lot의 Scrap 장부 행"). A lot whose output lives on elsewhere is done where it was worked:
/// the mother roll at P05 (its slit roll lots carry on) and the coil at P07 (P08 consumes it as a declared input, never as a lot). The last route step: done.
/// Otherwise the lot waits at the next route step with the good quantity. Input lots a Track-out consumes (the batch at P03, the slit roll at P07) are done too.
/// </summary>
public static class LotProgress
{
    public const string ScrapReason = "SCR-NG";
    public const string Actor = "MES";

    /// <summary>Operations whose run lot is used up by its own Track-out: its output is new lots (P05) or a unit consumed later (P07).</summary>
    public static bool UsedUpAt(int op) => op is Op.Slitting or Op.Notching;

    /// <summary>The route step after the lot's current one. Null: the current step is the last.</summary>
    public static Task<short?> NextStepAsync(NpgsqlConnection c, NpgsqlTransaction tx, LotRef lot, CancellationToken ct) =>
        c.ExecuteScalarAsync<short?>(new CommandDefinition(
            "SELECT min(step_no) FROM mdm.route_steps WHERE route_id = @route AND step_no > @step", new { route = lot.RouteId, step = lot.StepNo }, tx, cancellationToken: ct));

    /// <summary>
    /// Moves the run's lot on with good, what stays good after the Track-out: the equipment's qty_good, less the cells MES alone made NG (P22, OcvJudge), so the
    /// lot keeps the quantity of the units still bound to its tray (INV-Q3). Returns true when the lot closed with nothing good left.
    /// </summary>
    public static async Task<bool> AdvanceAsync(NpgsqlConnection c, NpgsqlTransaction tx, LotRef lot, RunRef run, TrackOutRequest r, short? nextStep, int good, CancellationToken ct)
    {
        var (status, step, closedAt) = good == 0 ? ("closed", lot.StepNo, (long?)r.FactoryTs)
            : UsedUpAt(run.OpId) || nextStep is null ? ("done", lot.StepNo, r.FactoryTs)
            : ("wait", (int)nextStep.Value, (long?)null);
        await c.ExecuteAsync(new CommandDefinition(
            "UPDATE wip.lots SET status = @status, step_no = @step, qty = @qty, closed_at = @closedAt WHERE lot_id = @id",
            new { status, step, qty = good, closedAt, id = lot.LotId }, tx, cancellationToken: ct));
        if (good != 0) return false;
        await ScrapTxnAsync(c, tx, r, r.QtyBad + (r.QtyGood - good), ct);
        return true;
    }

    /// <summary>The input lots this Track-out used up (they own one of the units): done at the Track-out time. A lot already closed stays as it is.</summary>
    public static Task FinishInputLotsAsync(NpgsqlConnection c, NpgsqlTransaction tx, IReadOnlyCollection<long> unitIds, long at, CancellationToken ct) =>
        unitIds.Count == 0 ? Task.CompletedTask : c.ExecuteAsync(new CommandDefinition(
            "UPDATE wip.lots SET status = 'done', closed_at = @at WHERE unit_id = ANY (@units) AND closed_at IS NULL",
            new { at, units = unitIds.ToArray() }, tx, cancellationToken: ct));

    /// <summary>One SYS Scrap transaction per closed lot, numbered SYS-Scrap-{lot_code} (Global Constraints: SYS-{kind}-{target}). A lot closes once.</summary>
    static Task ScrapTxnAsync(NpgsqlConnection c, NpgsqlTransaction tx, TrackOutRequest r, int qtyNg, CancellationToken ct)
    {
        var txnId = $"SYS-Scrap-{r.LotCode}";
        var response = JsonSerializer.Serialize(new { scope = "lot", target = r.LotCode, reason = ScrapReason, qtyNg, qtyAbort = r.QtyAbort, by = r.TxnId });
        return c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, unit_ref, actor, actor_role, reason_code, factory_at)
            VALUES (@txnId, 'Scrap', 'SYS', @hash, CAST(@response AS jsonb), @lot, @actor, 'system', @reason, @at)
            """, new { txnId, hash = SHA256.HashData(Encoding.UTF8.GetBytes(txnId)), response, lot = r.LotCode, actor = Actor, reason = ScrapReason, at = r.FactoryTs },
            tx, cancellationToken: ct));
    }
}
