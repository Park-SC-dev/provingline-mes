using Dapper;
using Npgsql;

namespace Plant.Mes.Ops;

/// <summary>One check's answer. Violations is null when the check could not be done (it failed or took longer than the limit): that is "검사 못 함", never 0.</summary>
public sealed record InvariantResult(string InvariantId, long? Violations, decimal ElapsedMs, DateTimeOffset CheckedWall);

/// <summary>
/// B1: runs every registered invariant (ops.run_invariants) and leaves the answers in ops.invariant_results, where ui.v_invariant_board reads them.
/// A check over TimeoutMs is stored as "검사 못 함" by the function itself. The call as a whole may take longer than vgf_app's 5 s statement_timeout (INV-O1 scans every partition),
/// so this session raises its own limit to CallLimit; the per-check limit stays the one the function enforces.
/// </summary>
public sealed class InvariantWatch(NpgsqlDataSource dataSource, TimeProvider time, int timeoutMs = 5000)
{
    public static readonly TimeSpan CallLimit = TimeSpan.FromMinutes(5);

    public async Task<IReadOnlyList<InvariantResult>> RunAsync(CancellationToken ct)
    {
        await using var c = await dataSource.OpenConnectionAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("SELECT set_config('statement_timeout', @ms, false)", new { ms = ((int)CallLimit.TotalMilliseconds).ToString() }, cancellationToken: ct));
        var rows = await c.QueryAsync<(string Id, long? Violations, decimal Ms)>(new CommandDefinition(
            "SELECT invariant_id, violations, elapsed_ms FROM ops.run_invariants(@timeoutMs)", new { timeoutMs }, commandTimeout: (int)CallLimit.TotalSeconds + 10, cancellationToken: ct));
        var at = time.GetUtcNow();
        return rows.Select(r => new InvariantResult(r.Id, r.Violations, r.Ms, at)).ToList();
    }
}
