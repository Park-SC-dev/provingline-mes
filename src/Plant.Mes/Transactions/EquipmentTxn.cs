using Dapper;
using Npgsql;
using ProvingLine.Contracts;

namespace Plant.Mes.Transactions;

public sealed record StoredTxn(long TxnNo, string Json, byte[] Hash);

/// <summary>
/// What a transaction decided inside the shared skeleton: the answer to store, its decision word for the live feed, and what to write once the ledger row exists
/// (WriteAsync gets the new txn_no; it runs for every stored answer, so a refusal can still write its own record). Instead, when set, ends the attempt with that
/// outcome and writes nothing (a request the database shows to be malformed). UnitRef, when set, is the ledger's unit_ref and the feed's lot instead of
/// LotTxn.LotCode: what the decision itself found (the tray a FIFO outbound request chose).
/// </summary>
public sealed record TxnVerdict(string Json, string Decision, Func<long, Task> WriteAsync, TxnOutcome? Instead = null, string? UnitRef = null)
{
    public static TxnVerdict Refuse(TxnOutcome outcome) => new("", "", _ => Task.CompletedTask, outcome);
}

/// <summary>
/// One equipment transaction on a lot. Replay answers a number seen before (stored bytes or the Track-in table by run state);
/// Decide gets the equipment id and the locked lot id (null: no lot carries the code) and runs after the ledger re-read.
/// ReapplyWhenNumberTaken is the negative control's behaviour only (PL_NO_STORED_RESPONSE): Start and Track-out run their effect again, Track-in does not.
/// LockLot false: the transaction is about no lot (an equipment report) or about one it finds itself (a FIFO outbound request); LotCode is then only
/// the ledger's unit_ref, and Decide takes the lot lock itself when it finds the lot, before any location lock (lock order, data-model 10장).
/// </summary>
public sealed record LotTxn(
    string Kind, string TxnId, string EquipmentCode, long Seq, string LotCode, long FactoryTs, byte[] Hash,
    Func<NpgsqlConnection, NpgsqlTransaction?, StoredTxn, Task<TxnOutcome>> Replay,
    Func<NpgsqlConnection, NpgsqlTransaction, short, long?, Task<TxnVerdict>> Decide,
    bool ReapplyWhenNumberTaken = false, bool LockLot = true);

/// <summary>What every equipment transaction shares: the request checks, the ledger, and the skeleton around a decision.</summary>
public static class EquipmentTxn
{
    /// <summary>
    /// Track-in, Start and Track-out share this shape (M0 ledger "Track-in·LotRun 중복 골격"): lot lock, ledger re-read, decide, ledger row, business rows,
    /// one transaction; a lost race on txn_id rolls back and replays the winner; the live feed hears only about a row this call committed.
    /// </summary>
    public static async Task<TxnOutcome> RunOnceAsync(NpgsqlDataSource dataSource, ITxnFeed live, LotTxn w, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var equipmentId = await conn.ExecuteScalarAsync<short?>(new CommandDefinition(
            "SELECT equipment_id FROM mdm.equipment WHERE equipment_code = @code", new { code = w.EquipmentCode }, tx, cancellationToken: ct));
        if (equipmentId is null) return new TxnOutcome.Invalid(UnknownEquipment(w.EquipmentCode));

        // Lock order (data-model.md "잠금 순서"): the lot row alone, FOR NO KEY UPDATE, in its own statement.
        // Reads come afterwards, in later statements, so a waiter sees what the winner committed (READ COMMITTED snapshot is per statement).
        var lotId = !w.LockLot ? null : await conn.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT lot_id FROM wip.lots WHERE lot_code = @lot FOR NO KEY UPDATE", new { lot = w.LotCode }, tx, cancellationToken: ct));

        // Ledger re-read after the lot lock (data-model.md "동시 같은 번호"): a request that waited sees the earlier commit and replays it.
        if (await StoredAsync(conn, tx, w.TxnId, ct) is { } seen) return await w.Replay(conn, tx, seen);

        var verdict = await w.Decide(conn, tx, equipmentId.Value, lotId);
        if (verdict.Instead is { } instead) return instead;

        var unitRef = verdict.UnitRef ?? w.LotCode;
        var ins = await AppendAsync(conn, tx, w.Kind, w.TxnId, equipmentId.Value, w.Seq, w.Hash, verdict.Json, unitRef, w.FactoryTs, ct);
#if PL_NO_STORED_RESPONSE
        if (ins is null) // negative control: the number is taken, the new decision goes out anyway (and Start/Track-out apply their effect again)
        {
            if (!w.ReapplyWhenNumberTaken) return new TxnOutcome.Decided(await FreshAnswerAsync(conn, tx, verdict.Json, ct));
            await verdict.WriteAsync(0);
            var fresh = await FreshAnswerAsync(conn, tx, verdict.Json, ct);
            await tx.CommitAsync(ct);
            return new TxnOutcome.Decided(fresh);
        }
#endif
        if (ins is null)
        {
            // Lost the race on txn_id (only possible when the same number arrives for a different lot): undo everything, replay the winner.
            await tx.RollbackAsync(ct);
            await using var read = await dataSource.OpenConnectionAsync(ct);
            var winner = await StoredAsync(read, null, w.TxnId, ct) ?? throw new InvalidOperationException($"txn_id {w.TxnId} 충돌 뒤 저장된 응답을 찾지 못했습니다.");
            return await w.Replay(read, null, winner);
        }

        await verdict.WriteAsync(ins.Value.TxnNo);
        await tx.CommitAsync(ct);
#if PL_FAILPOINTS
        Testing.FailPoints.Hit(Testing.FailPoints.AfterCommitBeforeResponse, w.Kind, w.TxnId);
#endif
        // Only after the commit, and only for a row this call wrote: a replay changes nothing and tells no screen anything.
        // Not the request token: the row is committed, so the screens get it even when the caller has already gone.
        await live.PublishAsync(TxnEvents.Of(w.Kind, w.TxnId, verdict.Decision, unitRef, w.EquipmentCode, w.FactoryTs, ins.Value.TxnNo, ins.Value.Wall), CancellationToken.None);
        return new TxnOutcome.Decided(ins.Value.Json);
    }

    public static string UnknownEquipment(string code) => $"등록되지 않은 설비입니다: '{code}'. equipmentCode 를 확인하세요.";

    public static async Task<StoredTxn?> StoredAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, string txnId, CancellationToken ct)
    {
#if PL_NO_STORED_RESPONSE
        await Task.CompletedTask; // negative control only (configuration FaultNoStored): nothing remembers an answer, so a repeated number is decided again. The crash tests must fail on this build.
        return null;
#else
        var row = await conn.QueryFirstOrDefaultAsync<(long TxnNo, string Json, byte[] Hash)?>(new CommandDefinition(
            "SELECT txn_no, response_json::text, request_hash FROM audit.txn_log WHERE txn_id = @txnId ORDER BY txn_no LIMIT 1", new { txnId }, tx, cancellationToken: ct));
        return row is null ? null : new StoredTxn(row.Value.TxnNo, row.Value.Json, row.Value.Hash);
#endif
    }

#if PL_NO_STORED_RESPONSE
    /// <summary>Negative control only. A fresh decision in the form the ledger stores text, so what the test compares differs in content or not at all, never in spacing.</summary>
    public static async Task<string> FreshAnswerAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string json, CancellationToken ct) =>
        await conn.ExecuteScalarAsync<string>(new CommandDefinition("SELECT CAST(@json AS jsonb)::text", new { json }, tx, cancellationToken: ct)) ?? json;
#endif

    /// <summary>
    /// Ledger row first (business rows point at it). No conflict target on purpose: any unique violation means "someone else already answered", and null comes back.
    /// The returned text is what the database stored, so a first answer and a replay are the same bytes.
    /// </summary>
    public static Task<(long TxnNo, string Json, DateTime Wall)?> AppendAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string kind, string txnId, short equipmentId, long seq,
        byte[] hash, string json, string unitRef, long factoryTs, CancellationToken ct) =>
        conn.QuerySingleOrDefaultAsync<(long TxnNo, string Json, DateTime Wall)?>(new CommandDefinition("""
            INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, equipment_id, seq, request_hash, response_json, unit_ref, actor, actor_role, factory_at)
            SELECT @txnId, @kind, 'EQP', @equipmentId, @seq, @hash, CAST(@json AS jsonb), @lotCode, equipment_code, 'system', @factoryTs
            FROM mdm.equipment WHERE equipment_id = @equipmentId
            ON CONFLICT DO NOTHING
            RETURNING txn_no, response_json::text, committed_wall
            """, new { txnId, kind, equipmentId, seq, hash, json, lotCode = unitRef, factoryTs }, tx, cancellationToken: ct));
}

public static class TxnEvents
{
    /// <summary>The event for a row this call just committed. Build it from the answer that was stored, so the screen shows what the equipment was told.</summary>
    public static TxnEvent Of(string kind, string txnId, string decision, string lotCode, string equipmentCode, long factoryTs, long txnNo, DateTime wallUtc) =>
        new(txnNo, txnId, kind, decision, lotCode, equipmentCode, factoryTs, new DateTimeOffset(DateTime.SpecifyKind(wallUtc, DateTimeKind.Utc)));
}
