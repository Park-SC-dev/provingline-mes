using Dapper;
using FactorySim.Equipment;
using FactorySim.Kernel;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Plant.Checkpoint;

/// <summary>What the simulator says. Seq is the machine's, PlcSeq the word in PLC memory, Unit the lot on the machine.</summary>
public sealed record SimView(long Seq, long PlcSeq, string State, string? Unit);

public sealed record MesRun(string Lot, string State);

/// <summary>What MES says, counted from its own tables. MaxSeq is the last number it recorded for this equipment.</summary>
public sealed record MesView(long MaxSeq, IReadOnlyList<MesRun> ActiveRuns, long RunningLots);

/// <summary>
/// checkpoint.md section 5 step 8. Each side is read separately and counted separately, so a wrong restore shows as a disagreement before the first Track-in does.
/// A mismatch is not repaired: section 7 says the checkpoint is made again, never fixed by hand.
/// </summary>
public static class CrossCheck
{
    public static IReadOnlyList<string> Compare(SimView sim, long gatewayLastSeq, MesView mes)
    {
        var bad = new List<string>();
        if (sim.Seq != sim.PlcSeq) bad.Add($"설비 번호: 시뮬레이터 {sim.Seq}, PLC 메모리 {sim.PlcSeq}");
        if (sim.Seq != gatewayLastSeq) bad.Add($"설비 번호: 시뮬레이터 {sim.Seq}, Gateway {gatewayLastSeq}");
        if (sim.Seq != mes.MaxSeq) bad.Add($"설비 번호: 시뮬레이터 {sim.Seq}, MES {mes.MaxSeq}");

        var simWip = sim.Unit is null ? 0 : 1;
        if (simWip != mes.ActiveRuns.Count) bad.Add($"재공 수: 시뮬레이터 {simWip}, MES 실행 행 {mes.ActiveRuns.Count}");
        if (mes.RunningLots != mes.ActiveRuns.Count) bad.Add($"재공 수: MES 실행 행 {mes.ActiveRuns.Count}, running lot {mes.RunningLots}");
        if (sim.Unit is { } lot && mes.ActiveRuns.All(r => r.Lot != lot)) bad.Add($"진행 작업: 시뮬레이터는 {lot}, MES 는 {string.Join(",", mes.ActiveRuns.Select(r => r.Lot))}");

        // At a quiet point a unit on the machine has started and MES has heard about it.
        if (sim.State == nameof(EquipmentState.Running) && mes.ActiveRuns.Any(r => r.Lot == sim.Unit && r.State != "R")) bad.Add($"진행 작업: 설비는 작업 중, MES 상태 {mes.ActiveRuns.First(r => r.Lot == sim.Unit).State}");
        if (sim.State != nameof(EquipmentState.Running) && sim.Unit is not null) bad.Add($"진행 작업: 조용한 지점인데 설비 상태가 {sim.State} 입니다");
        return bad;
    }

    /// <summary>One machine of the line (one stacker today; the comparison is meant to cover every machine).</summary>
    public static SimView OfMachine(FactorySim.Line.Machines.LineMachine m) =>
        new(m.Handshake.Seq, m.Map.ReadEquipmentSeq(m.Memory), m.Handshake.State.ToString(), m.Handshake.Unit?.Lot);

    public static async Task<MesView> ReadMesAsync(string connection, string equipment, CancellationToken ct = default)
    {
        await using var c = new NpgsqlConnection(connection);
        await c.OpenAsync(ct);
        var maxSeq = await c.ExecuteScalarAsync<long?>(new CommandDefinition("""
            SELECT max(t.seq) FROM audit.txn_log t JOIN mdm.equipment e USING (equipment_id) WHERE e.equipment_code = @equipment
            """, new { equipment }, cancellationToken: ct)) ?? 0;
        var runs = (await c.QueryAsync<MesRun>(new CommandDefinition("""
            SELECT l.lot_code AS Lot, s.run_state::text AS State
            FROM wip.step_results s JOIN wip.lots l USING (lot_id) JOIN mdm.equipment e USING (equipment_id)
            WHERE e.equipment_code = @equipment AND s.run_state IN ('A','R')
            """, new { equipment }, cancellationToken: ct))).ToList();
        var running = await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM wip.lots WHERE status = 'running'", cancellationToken: ct));
        return new MesView(maxSeq, runs, running);
    }

    public static async Task<long> ReadGatewayAsync(string spoolPath, string equipment, CancellationToken ct = default)
    {
        await using var c = new SqliteConnection($"Data Source={spoolPath};Mode=ReadOnly;Pooling=False");
        await c.OpenAsync(ct);
        return await c.ExecuteScalarAsync<long?>(new CommandDefinition("SELECT last_seq FROM equipment_progress WHERE equipment = @equipment", new { equipment }, cancellationToken: ct)) ?? 0;
    }
}
