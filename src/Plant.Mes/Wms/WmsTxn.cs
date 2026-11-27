using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using Plant.Mes.Transactions;
using ProvingLine.Contracts;

namespace Plant.Mes.Wms;

/// <summary>What a WMS decision answers, and what it writes once the ledger row exists (its txn_no, for the stock ledger). Write null: everything was written while deciding.</summary>
internal sealed record WmsVerdict<T>(T Answer, Func<long, Task>? Write = null);

/// <summary>
/// The idempotent skeleton of every WMS system transaction (the pattern of ShipService's SYS-Ship-{lot}): one database transaction, the audit.txn_log row keyed by txn_id
/// is the ledger. A txn_id seen before answers its stored answer and writes nothing (<c>Replayed</c>); the same id with different content is refused by <c>conflict</c>.
/// Two requests with the same new id race on uq_txn_log_txn_id: the loser re-reads the winner's answer. The answer is stored as JSON, refusals too, so a replay of a refusal
/// is the same refusal.
/// </summary>
internal static class WmsTxn
{
    public const string Actor = "WMS";
    const int Attempts = 4;

    sealed record Stored(byte[] RequestHash, string Json);

    public static byte[] Hash(params object?[] parts) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts.Select(p => p is null ? "\0" : Convert.ToString(p, CultureInfo.InvariantCulture)))));

    /// <summary>The request checks common to the WMS calls: ids without control characters, a factory second inside the ops.factory_ts domain.</summary>
    public static string? Check(string txnId, long factoryTs, params (string Name, string? Value)[] required)
    {
        if (string.IsNullOrWhiteSpace(txnId) || txnId.Any(char.IsControl)) return "txnId 가 비었거나 제어 문자가 있습니다. SYS-WMS- 로 시작하는 거래 번호를 넣으세요.";
        foreach (var (name, value) in required)
            if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)) return $"{name} 가 비었거나 제어 문자가 있습니다. 눈에 보이는 코드를 넣으세요.";
        if (factoryTs is < TxnChecks.MinFactoryTs or > TxnChecks.MaxFactoryTs) return $"factoryTs {factoryTs} 는 공장 시각 범위({TxnChecks.MinFactoryTs}~{TxnChecks.MaxFactoryTs}) 밖입니다.";
        return null;
    }

    public static async Task<T> RunAsync<T>(NpgsqlDataSource dataSource, ILogger log, string label, string kind, string txnId, string? unitRef, long factoryTs, byte[] hash,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<WmsVerdict<T>>> decide, Func<T, T> replayed, Func<T> conflict, Func<string, T> unavailable, CancellationToken ct)
        where T : class =>
        await TxnRetry.RunAsync<T>(label, txnId, log, async () =>
        {
            for (var attempt = 0; ; attempt++)
            {
                await using var c = await dataSource.OpenConnectionAsync(ct);
                await using var tx = await c.BeginTransactionAsync(ct);
                var stored = await c.QuerySingleOrDefaultAsync<Stored>(new CommandDefinition(
                    "SELECT request_hash AS RequestHash, response_json::text AS Json FROM audit.txn_log WHERE txn_id = @txnId", new { txnId }, tx, cancellationToken: ct));
                if (stored is not null)
                    return stored.RequestHash.AsSpan().SequenceEqual(hash) ? replayed(JsonSerializer.Deserialize<T>(stored.Json, MesJson.Options)!) : conflict();
                try
                {
                    var verdict = await decide(c, tx);
                    var txnNo = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                        INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, unit_ref, actor, actor_role, factory_at)
                        VALUES (@txnId, @kind, 'SYS', @hash, CAST(@json AS jsonb), @unitRef, @actor, 'system', @at)
                        RETURNING txn_no
                        """, new { txnId, kind, hash, json = MesJson.Serialize(verdict.Answer), unitRef, actor = Actor, at = factoryTs }, tx, cancellationToken: ct));
                    if (verdict.Write is { } write) await write(txnNo);
                    await tx.CommitAsync(ct);
                    return verdict.Answer;
                }
                catch (PostgresException e) when (e.SqlState == "23505" && e.ConstraintName == "uq_txn_log_txn_id" && attempt < Attempts) { }
            }
        }, unavailable, ct);
}
