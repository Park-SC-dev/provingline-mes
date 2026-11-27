using Dapper;
using Npgsql;

namespace Plant.Mes.Equipment;

/// <summary>
/// The equipment's working state (eqp.equipment_states, SEMI E10 words) as the run transactions move it: a Start makes a standing-by machine productive,
/// and a Track-out returns it to standby once no run of it is left unfinished (a rack with 28 positions or an AGE-* bundle keeps working while any slot runs).
/// Every change writes one eqp.state_events row with the transaction that made it. Other states (down, engineering) are not the run's to change:
/// a Start or Track-out that finds one leaves it as it is (alarms and PM: EquipmentReportService; recovery, M3) [가정].
/// The equipment row is locked (FOR NO KEY UPDATE) after the lot and the die, and the runs are counted in a later statement, so two Track-outs of the same rack
/// finishing at once see each other's commit and exactly one of them writes standby.
/// </summary>
public static class EquipmentStatus
{
    public const string Productive = "productive";
    public const string Standby = "standby";

    public static async Task AfterStartAsync(NpgsqlConnection c, NpgsqlTransaction tx, string equipmentCode, long at, long txnNo, CancellationToken ct)
    {
        if (await LockAsync(c, tx, equipmentCode, ct) is { Status: Standby } e) await SetAsync(c, tx, e.Id, Productive, at, txnNo, ct);
    }

    public static async Task AfterTrackOutAsync(NpgsqlConnection c, NpgsqlTransaction tx, string equipmentCode, long at, long txnNo, CancellationToken ct)
    {
        if (await LockAsync(c, tx, equipmentCode, ct) is not { Status: Productive } e) return;
        var unfinished = await c.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM wip.step_results WHERE equipment_id = @id AND run_state IN ('A','R'))", new { id = e.Id }, tx, cancellationToken: ct));
        if (!unfinished) await SetAsync(c, tx, e.Id, Standby, at, txnNo, ct);
    }

    /// <summary>The state row, locked. None when the equipment has no state row (then there is nothing to move).</summary>
    internal static Task<(short Id, string Status)?> LockAsync(NpgsqlConnection c, NpgsqlTransaction tx, string equipmentCode, CancellationToken ct) =>
        c.QuerySingleOrDefaultAsync<(short Id, string Status)?>(new CommandDefinition("""
            SELECT s.equipment_id, s.status FROM eqp.equipment_states s JOIN mdm.equipment e USING (equipment_id)
            WHERE e.equipment_code = @equipmentCode FOR NO KEY UPDATE OF s
            """, new { equipmentCode }, tx, cancellationToken: ct));

    /// <summary>The new state and its one eqp.state_events row; reason is the down cause (DOWN-BRK, DOWN-PM), null for working states.</summary>
    internal static Task SetAsync(NpgsqlConnection c, NpgsqlTransaction tx, short id, string status, long at, long txnNo, CancellationToken ct, string? reason = null) =>
        c.ExecuteAsync(new CommandDefinition("""
            UPDATE eqp.equipment_states SET status = @status, since_at = @at WHERE equipment_id = @id;
            INSERT INTO eqp.state_events (equipment_id, at, status, reason_code, txn_no) VALUES (@id, @at, @status, @reason, @txnNo);
            """, new { id, status, at, txnNo, reason }, tx, cancellationToken: ct));
}
