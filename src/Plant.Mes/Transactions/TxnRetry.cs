using Npgsql;

namespace Plant.Mes.Transactions;

/// <summary>
/// The retry rule shared by every equipment transaction. One attempt is one database transaction, so re-running it is safe.
/// Lock contention and lost races are retried; a database that cannot be reached is "cannot decide"; any other SQL error is a bug and surfaces as 500.
/// </summary>
public static partial class TxnRetry
{
    public const int MaxRetries = 3;
    // The lock_timeout of vgf_app is 2s (db/bootstrap/roles.sql). 40P01 deadlock, 40001 serialization, 55P03 lock timeout.
    // 23505 on the active-lot/slot indexes and VG001 (Hold trigger) mean another transaction won a race; re-deciding gives the right answer.
    // A lot-making Track-in (J18) has no lot row to lock, so two requests for the same new lot, unit or tray meet at their unique indexes instead;
    // the loser re-decides and then finds the winner's lot (ALREADY_RUNNING) or the tray's open lot (CHECK_FAILED).
    // uq_transport_jobs_active: two outbound requests that picked the same tray before either committed; the loser re-decides and picks the next tray.
    static readonly string[] RaceConstraints = ["uq_step_results_active_lot", "uq_step_results_active_slot", "uq_lots_code", "uq_units_code", "uq_lots_open_carrier", "uq_transport_jobs_active"];

    public static async Task<T> RunAsync<T>(string label, string txnId, ILogger log, Func<Task<T>> attempt, Func<string, T> unavailable, CancellationToken ct)
    {
        for (var tries = 0; ; tries++)
        {
            try { return await attempt(); }
            catch (PostgresException e) when (IsRaceOrLock(e))
            {
                if (tries >= MaxRetries)
                {
                    LogGaveUp(log, label, txnId, MaxRetries, e.SqlState);
                    return unavailable("잠시 혼잡해 결정하지 못했습니다. 같은 요청(같은 txnId)을 다시 보내세요.");
                }
                await Task.Delay(Random.Shared.Next(15, 45) * (tries + 1), ct);
            }
            catch (PostgresException e) when (e.SqlState is { } s && (s.StartsWith("08", StringComparison.Ordinal) || s.StartsWith("53", StringComparison.Ordinal) || s.StartsWith("57", StringComparison.Ordinal) || s.StartsWith("58", StringComparison.Ordinal)))
            {
                LogDbError(log, e, label, txnId, e.SqlState);
                return unavailable("데이터베이스가 응답하지 못해 결정하지 못했습니다. 같은 요청(같은 txnId)을 다시 보내세요.");
            }
            // PostgresException derives from NpgsqlException: only non-SQL failures (cannot connect, socket, timeout) are "cannot decide".
            // Any other SQL error is a bug and surfaces as 500, never as a retryable 503.
            catch (Exception e) when (e is TimeoutException or System.Net.Sockets.SocketException || (e is NpgsqlException && e is not PostgresException))
            {
                LogDbUnreachable(log, e, label, txnId);
                return unavailable("데이터베이스에 연결하지 못해 결정하지 못했습니다. 같은 요청(같은 txnId)을 다시 보내세요.");
            }
        }
    }

    // Source-generated: these run on the transaction path, so no params array or boxing per call.
    [LoggerMessage(EventId = 1001, Level = LogLevel.Warning, Message = "{Label} {Txn}: {Retries}번 다시 시도했지만 {State} 로 끝나지 못했습니다")]
    static partial void LogGaveUp(ILogger log, string label, string txn, int retries, string state);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Error, Message = "{Label} {Txn}: 데이터베이스 오류 {State}")]
    static partial void LogDbError(ILogger log, Exception e, string label, string txn, string state);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Error, Message = "{Label} {Txn}: 데이터베이스에 연결하지 못했습니다")]
    static partial void LogDbUnreachable(ILogger log, Exception e, string label, string txn);

    static bool IsRaceOrLock(PostgresException e) =>
        e.SqlState is "40P01" or "55P03" or "40001" or "VG001"
        || (e.SqlState == "23505" && e.ConstraintName is { } c && RaceConstraints.Contains(c));
}
