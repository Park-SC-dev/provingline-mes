using Dapper;
using Npgsql;
using ProvingLine.Contracts;

namespace Plant.Mes.Ops;

/// <summary>What a screen needs to start or to catch up: every equipment's current state and the newest ledger rows, newest first.</summary>
public static class LiveSnapshotQuery
{
    public const int RecentCount = 20;

    public static async Task<(List<EquipmentLive> Equipment, List<TxnEvent> Recent)> ReadAsync(NpgsqlDataSource ds, CancellationToken ct)
    {
        await using var conn = await ds.OpenConnectionAsync(ct);
        var equipment = (await conn.QueryAsync<EquipmentLive>(new CommandDefinition("""
            SELECT e.equipment_code AS Code, s.status AS Status, s.comm_status AS CommStatus, s.since_at AS SinceAt, s.last_seq AS LastSeq
            FROM eqp.equipment_states s JOIN mdm.equipment e USING (equipment_id) ORDER BY e.equipment_code
            """, cancellationToken: ct))).ToList();
        var rows = await conn.QueryAsync<(long TxnNo, string TxnId, string Kind, string? Decision, string? Lot, string Equipment, long FactoryAt, DateTime Wall)>(new CommandDefinition($"""
            SELECT t.txn_no, t.txn_id, t.txn_kind, t.response_json->>'decision', t.unit_ref, COALESCE(e.equipment_code, t.actor), t.factory_at::bigint, t.committed_wall
            FROM audit.txn_log t LEFT JOIN mdm.equipment e USING (equipment_id) ORDER BY t.txn_no DESC LIMIT {RecentCount}
            """, cancellationToken: ct));
        var recent = rows.Select(r => new TxnEvent(r.TxnNo, r.TxnId, r.Kind, r.Decision ?? "", r.Lot, r.Equipment, r.FactoryAt, new DateTimeOffset(DateTime.SpecifyKind(r.Wall, DateTimeKind.Utc)))).ToList();
        return (equipment, recent);
    }
}
