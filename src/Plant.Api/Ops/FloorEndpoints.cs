using Dapper;
using ProvingLine.Contracts;

namespace Plant.Api.Ops;

/// <summary>
/// Read models for the operator floor screens (ops-web): the line overview, one operation, one lot.
/// Read-only connection, like every /ops endpoint. Answers are shaped for the screen so the browser does no joining.
/// </summary>
public static class FloorEndpoints
{
    const long Day = 86_400;
    const int LotLimit = 300;

    /// <summary>A queue is worth a person's look when more lots wait than the operation's machines can take in this many rounds.</summary>
    const int QueueRounds = 5;

    /// <summary>Zone of an operation, as the process list groups them: electrode P01-P06, assembly P07-P12, formation P13-P21, inspection and shipping P22-P25.</summary>
    public static string Zone(int opId) => opId switch
    {
        <= 6 => "electrode",
        <= 12 => "assembly",
        <= 21 => "formation",
        _ => "shipping",
    };

    const string AsOfSql = "SELECT coalesce(max(factory_at)::bigint, 0) FROM audit.txn_log";

    /// <summary>Open lots per operation, split into running (an open run), held (an active hold) and waiting (the rest).</summary>
    const string OpsSql = """
        WITH open_lots AS (
          SELECT l.lot_id, l.qty, r.op_id,
                 EXISTS (SELECT 1 FROM wip.step_results x WHERE x.lot_id = l.lot_id AND x.run_state IN ('A', 'R')) AS running,
                 EXISTS (SELECT 1 FROM qual.holds h WHERE h.lot_id = l.lot_id AND h.status = 'active') AS held,
                 coalesce((SELECT max(x.track_out_at) FROM wip.step_results x WHERE x.lot_id = l.lot_id), l.opened_at)::bigint AS since
          FROM wip.lots l JOIN mdm.route_steps r USING (route_id, step_no)
          WHERE l.closed_at IS NULL
        ), eq AS (
          SELECT c.op_id, count(*) AS n,
                 count(*) FILTER (WHERE s.status = 'productive') AS running,
                 count(*) FILTER (WHERE s.status IN ('scheduled_down', 'unscheduled_down')) AS stopped
          FROM mdm.equipment_capabilities c JOIN eqp.equipment_states s USING (equipment_id)
          WHERE c.valid_to IS NULL GROUP BY c.op_id
        )
        SELECT o.op_id AS OpId, o.op_code AS OpCode, o.name_ko AS NameKo,
               count(ol.lot_id) AS Lots, coalesce(sum(ol.qty), 0)::bigint AS Cells,
               count(ol.lot_id) FILTER (WHERE ol.running) AS Running,
               count(ol.lot_id) FILTER (WHERE NOT ol.running AND NOT ol.held) AS Waiting,
               count(ol.lot_id) FILTER (WHERE ol.held) AS Held,
               coalesce(eq.n, 0)::int AS Equipment, coalesce(eq.running, 0)::int AS EquipmentRunning, coalesce(eq.stopped, 0)::int AS EquipmentStopped,
               min(ol.since) FILTER (WHERE NOT ol.running AND NOT ol.held) AS OldestWaitSince
        FROM mdm.operations o
        LEFT JOIN open_lots ol ON ol.op_id = o.op_id
        LEFT JOIN eq ON eq.op_id = o.op_id
        GROUP BY o.op_id, o.op_code, o.name_ko, eq.n, eq.running, eq.stopped
        ORDER BY o.op_id
        """;

    const string DownSql = """
        SELECT c.op_id AS OpId, e.equipment_code AS Code, s.status AS Status, s.since_at AS Since
        FROM mdm.equipment_capabilities c JOIN mdm.equipment e USING (equipment_id) JOIN eqp.equipment_states s USING (equipment_id)
        WHERE c.valid_to IS NULL AND s.status IN ('scheduled_down', 'unscheduled_down')
        ORDER BY s.status DESC, s.since_at
        """;

    /// <summary>A window (@from, @to] of the ledger; WipCells and ActiveHolds are always now.</summary>
    const string KpiSql = """
        SELECT (SELECT count(*) FROM wip.step_results WHERE track_out_at > @from AND track_out_at <= @to) AS TrackOuts24h,
               (SELECT count(*) FROM wip.cell_results WHERE measured_at > @from AND measured_at <= @to) AS CellsJudged24h,
               (SELECT count(*) FROM wip.cell_results WHERE measured_at > @from AND measured_at <= @to AND result = 'NG') AS CellsNg24h,
               (SELECT coalesce(sum(qty), 0) FROM wip.lots WHERE closed_at IS NULL)::bigint AS WipCells,
               (SELECT count(*) FROM qual.holds WHERE status = 'active') AS ActiveHolds
        """;

    const string HoursSql = """
        WITH h AS (SELECT generate_series((@from / 3600 + 1) * 3600, (@to / 3600) * 3600, 3600) AS hour_start),
        j AS (SELECT (measured_at::bigint / 3600) * 3600 AS hour_start, count(*) AS judged, count(*) FILTER (WHERE result = 'NG') AS ng
              FROM wip.cell_results WHERE measured_at > @from GROUP BY 1),
        t AS (SELECT (track_out_at::bigint / 3600) * 3600 AS hour_start, count(*) AS outs FROM wip.step_results WHERE track_out_at > @from GROUP BY 1)
        SELECT h.hour_start AS HourStart, coalesce(j.judged, 0) AS Judged, coalesce(j.ng, 0) AS Ng, coalesce(t.outs, 0) AS TrackOuts
        FROM h LEFT JOIN j USING (hour_start) LEFT JOIN t USING (hour_start) ORDER BY 1
        """;

    const string EquipmentMixSql = "SELECT status AS Status, count(*)::int AS N FROM eqp.equipment_states GROUP BY status";

    /// <summary>
    /// The lots that have waited longest anywhere on the line (not running, not held). RT aging (P21) and the warehouse (P24) are left out:
    /// sitting there is the operation itself, not a queue.
    /// </summary>
    const string LongestWaitingSql = """
        SELECT l.lot_code AS LotCode, o.op_code AS OpCode, l.qty::bigint AS Qty,
               coalesce((SELECT max(x.track_out_at) FROM wip.step_results x WHERE x.lot_id = l.lot_id), l.opened_at)::bigint AS Since,
               loc.location_code AS Location, loc.location_kind AS LocationKind,
               (SELECT CASE WHEN d.result = 'REJECT' THEN d.primary_code END FROM audit.track_in_decisions d WHERE d.lot_id = l.lot_id ORDER BY d.decision_id DESC LIMIT 1) AS LastReject
        FROM wip.lots l
        JOIN mdm.route_steps r USING (route_id, step_no) JOIN mdm.operations o ON o.op_id = r.op_id
        LEFT JOIN mcs.carrier_placements p ON p.carrier_id = l.carrier_id AND p.to_at IS NULL
        LEFT JOIN mcs.locations loc ON loc.location_id = p.location_id
        WHERE l.closed_at IS NULL
          AND NOT EXISTS (SELECT 1 FROM wip.step_results x WHERE x.lot_id = l.lot_id AND x.run_state IN ('A', 'R'))
          AND NOT EXISTS (SELECT 1 FROM qual.holds h WHERE h.lot_id = l.lot_id AND h.status = 'active')
          AND o.op_id NOT IN (@rtAging, @warehouse)
        ORDER BY Since, l.lot_code LIMIT 8
        """;

    const string EquipmentSql = """
        SELECT e.equipment_code AS Code, e.equipment_type AS Type, e.pole AS Pole, s.status AS Status, s.comm_status AS CommStatus, s.since_at AS Since,
               run.lot_code AS CurrentLot, run.track_in_at AS CurrentSince
        FROM mdm.equipment_capabilities c JOIN mdm.equipment e USING (equipment_id) JOIN eqp.equipment_states s USING (equipment_id)
        LEFT JOIN LATERAL (SELECT l.lot_code, x.track_in_at::bigint AS track_in_at FROM wip.step_results x JOIN wip.lots l USING (lot_id)
                           WHERE x.equipment_id = e.equipment_id AND x.run_state IN ('A', 'R') ORDER BY x.run_id DESC LIMIT 1) run ON true
        WHERE c.op_id = @op AND c.valid_to IS NULL
        ORDER BY (s.status IN ('scheduled_down', 'unscheduled_down')) DESC, e.equipment_code
        """;

    /// <summary>One machine by code: its state, the lot running on it and one operation. A machine can be qualified for several (RACK-*, the test seed's STK-3), so the operation is the one it is running now, else the one with the most open lots, else the lowest.</summary>
    internal const string EquipmentOneSql = """
        SELECT e.equipment_code AS Code, e.equipment_type AS Type, o.op_id AS OpId, o.op_code AS OpCode, o.name_ko AS OpNameKo,
               s.status AS Status, s.comm_status AS CommStatus, s.since_at AS Since,
               run.lot_code AS CurrentLot, run.track_in_at AS CurrentSince
        FROM mdm.equipment e JOIN eqp.equipment_states s USING (equipment_id)
        JOIN LATERAL (SELECT k.op_id FROM mdm.equipment_capabilities k WHERE k.equipment_id = e.equipment_id AND k.valid_to IS NULL
                      ORDER BY EXISTS (SELECT 1 FROM wip.step_results x WHERE x.equipment_id = e.equipment_id AND x.op_id = k.op_id AND x.run_state IN ('A', 'R')) DESC,
                               (SELECT count(*) FROM wip.lots l JOIN mdm.route_steps r USING (route_id, step_no) WHERE l.closed_at IS NULL AND r.op_id = k.op_id) DESC,
                               k.op_id LIMIT 1) c ON true
        JOIN mdm.operations o ON o.op_id = c.op_id
        LEFT JOIN LATERAL (SELECT l.lot_code, x.track_in_at::bigint AS track_in_at FROM wip.step_results x JOIN wip.lots l USING (lot_id)
                           WHERE x.equipment_id = e.equipment_id AND x.run_state IN ('A', 'R') ORDER BY x.run_id DESC LIMIT 1) run ON true
        WHERE e.equipment_code = @code
        """;

    /// <summary>Lots at the operation, the ones a person must act on first: held, then running, then waiting longest first. LastReject is the newest Track-in decision's code when it was a refusal.</summary>
    const string LotsSql = """
        SELECT l.lot_code AS LotCode,
               CASE WHEN h.reason_code IS NOT NULL THEN 'held' WHEN run.equipment_code IS NOT NULL THEN 'running' ELSE 'waiting' END AS Status,
               l.qty::bigint AS Qty, c.carrier_code AS Carrier, loc.location_code AS Location, loc.location_kind AS LocationKind,
               run.equipment_code AS Equipment,
               coalesce(run.track_in_at, (SELECT max(x.track_out_at) FROM wip.step_results x WHERE x.lot_id = l.lot_id), l.opened_at)::bigint AS Since,
               h.reason_code AS HoldReason,
               (SELECT CASE WHEN d.result = 'REJECT' THEN d.primary_code END FROM audit.track_in_decisions d WHERE d.lot_id = l.lot_id ORDER BY d.decision_id DESC LIMIT 1) AS LastReject
        FROM wip.lots l
        JOIN mdm.route_steps r USING (route_id, step_no)
        LEFT JOIN wip.carriers c ON c.carrier_id = l.carrier_id
        LEFT JOIN mcs.carrier_placements p ON p.carrier_id = l.carrier_id AND p.to_at IS NULL
        LEFT JOIN mcs.locations loc ON loc.location_id = p.location_id
        LEFT JOIN LATERAL (SELECT e.equipment_code, x.track_in_at::bigint AS track_in_at FROM wip.step_results x JOIN mdm.equipment e USING (equipment_id)
                           WHERE x.lot_id = l.lot_id AND x.run_state IN ('A', 'R') ORDER BY x.run_id DESC LIMIT 1) run ON true
        LEFT JOIN LATERAL (SELECT hh.reason_code FROM qual.holds hh WHERE hh.lot_id = l.lot_id AND hh.status = 'active' ORDER BY hh.hold_id DESC LIMIT 1) h ON true
        WHERE l.closed_at IS NULL AND r.op_id = @op
        ORDER BY (h.reason_code IS NOT NULL) DESC, (run.equipment_code IS NOT NULL) DESC, Since, l.lot_code
        LIMIT @limit
        """;

    const string LotSql = """
        SELECT l.lot_id AS LotId, l.lot_code AS LotCode, l.lot_kind AS Kind, l.status AS Status, l.qty::bigint AS Qty, l.initial_qty::bigint AS InitialQty,
               c.carrier_code AS Carrier, loc.location_code AS Location, loc.location_kind AS LocationKind,
               CASE WHEN l.closed_at IS NULL THEN o.op_id::int END AS CurrentOpId, CASE WHEN l.closed_at IS NULL THEN o.op_code END AS CurrentOpCode,
               CASE WHEN l.closed_at IS NULL THEN o.name_ko END AS CurrentOpName,
               l.opened_at::bigint AS OpenedAt, l.closed_at::bigint AS ClosedAt
        FROM wip.lots l
        JOIN mdm.route_steps r USING (route_id, step_no)
        JOIN mdm.operations o ON o.op_id = r.op_id
        LEFT JOIN wip.carriers c ON c.carrier_id = l.carrier_id
        LEFT JOIN mcs.carrier_placements p ON p.carrier_id = l.carrier_id AND p.to_at IS NULL
        LEFT JOIN mcs.locations loc ON loc.location_id = p.location_id
        WHERE l.lot_code = @lot
        """;

    const string RunsSql = """
        SELECT o.op_code AS OpCode, o.name_ko AS NameKo, e.equipment_code AS Equipment, x.run_state AS RunState,
               x.track_in_at::bigint AS TrackInAt, x.track_out_at::bigint AS TrackOutAt, x.qty_in::bigint AS QtyIn, x.qty_good::bigint AS QtyGood, x.qty_ng::bigint AS QtyNg
        FROM wip.step_results x JOIN mdm.operations o USING (op_id) JOIN mdm.equipment e USING (equipment_id)
        WHERE x.lot_id = @lotId ORDER BY x.track_in_at, x.run_id
        """;

    const string HoldsSql = """
        SELECT hold_kind AS Kind, status AS Status, reason_code AS Reason, placed_at::bigint AS PlacedAt, released_at::bigint AS ReleasedAt
        FROM qual.holds WHERE lot_id = @lotId ORDER BY hold_id
        """;

    sealed record OpRow(short OpId, string OpCode, string NameKo, long Lots, long Cells, long Running, long Waiting, long Held,
        int Equipment, int EquipmentRunning, int EquipmentStopped, long? OldestWaitSince);

    internal sealed record EquipmentOneRow(string Code, string Type, short OpId, string OpCode, string OpNameKo, string Status, string CommStatus, long Since, string? CurrentLot, long? CurrentSince);

    sealed record LotRow(long LotId, string LotCode, string Kind, string Status, long Qty, long InitialQty, string? Carrier, string? Location, string? LocationKind,
        int? CurrentOpId, string? CurrentOpCode, string? CurrentOpName, long OpenedAt, long? ClosedAt);

    static FloorOp ToOp(OpRow r) => new(r.OpId, r.OpCode, r.NameKo, Zone(r.OpId), r.Lots, r.Cells, r.Running, r.Waiting, r.Held,
        r.Equipment, r.EquipmentRunning, r.EquipmentStopped, r.OldestWaitSince);

    /// <summary>
    /// Equipment stopped first, then materials running low, then long queues, then held lots: the order a person handles them in.
    /// A material is low when its days of cover (Plant.Api Wms, WarehouseEndpoints) are under three; under one day it is critical. It belongs to no operation (OpId 0).
    /// </summary>
    public static IReadOnlyList<FloorAlert> Alerts(IReadOnlyList<FloorOp> ops, IEnumerable<(int OpId, string Code, string Status, long Since)> down,
        IEnumerable<(string Material, double Cover)>? lowMaterials = null)
    {
        var byId = ops.ToDictionary(o => o.OpId);
        var alerts = new List<FloorAlert>();
        foreach (var d in down)
        {
            var op = byId[d.OpId];
            var unscheduled = d.Status == "unscheduled_down";
            alerts.Add(new FloorAlert("equipment_down", unscheduled ? "critical" : "warning", op.OpId, op.OpCode, d.Code,
                unscheduled ? "고장 정지" : "계획 정지", d.Since));
        }
        foreach (var m in lowMaterials ?? [])
            alerts.Add(new FloorAlert("material_low", m.Cover < 1 ? "critical" : "warning", 0, "", m.Material,
                $"재고 {m.Cover.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}일치 남음", null));
        foreach (var op in ops.Where(o => o.Equipment > 0 && o.Waiting > Math.Max(10, (long)o.Equipment * QueueRounds)))
            alerts.Add(new FloorAlert("queue", "warning", op.OpId, op.OpCode, $"{op.OpCode} {op.NameKo}",
                $"{op.Waiting}개 lot 대기, 설비 {op.Equipment}대", op.OldestWaitSince));
        foreach (var op in ops.Where(o => o.Held > 0))
            alerts.Add(new FloorAlert("held", "warning", op.OpId, op.OpCode, $"{op.OpCode} {op.NameKo}", $"Hold {op.Held}개 lot", null));
        return alerts;
    }

    public static IEndpointRouteBuilder MapFloor(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/floor");

        g.MapGet("/overview", async (OpsData data, Plant.Api.Wms.SupplyPlan supply, CancellationToken ct) =>
        {
            await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
            var asOf = await c.ExecuteScalarAsync<long>(new CommandDefinition(AsOfSql, cancellationToken: ct));
            var ops = (await c.QueryAsync<OpRow>(new CommandDefinition(OpsSql, cancellationToken: ct))).Select(ToOp).ToList();
            var down = (await c.QueryAsync<(short OpId, string Code, string Status, long Since)>(new CommandDefinition(DownSql, cancellationToken: ct)))
                .Select(d => ((int)d.OpId, d.Code, d.Status, d.Since));
            var window = new { from = asOf - Day, to = asOf };
            var kpis = await c.QuerySingleAsync<FloorKpis>(new CommandDefinition(KpiSql, window, cancellationToken: ct));
            var previous = await c.QuerySingleAsync<FloorKpis>(new CommandDefinition(KpiSql, new { from = asOf - 2 * Day, to = asOf - Day }, cancellationToken: ct));
            var hours = (await c.QueryAsync<FloorHour>(new CommandDefinition(HoursSql, window, cancellationToken: ct))).ToList();
            var mix = (await c.QueryAsync<(string Status, int N)>(new CommandDefinition(EquipmentMixSql, cancellationToken: ct))).ToDictionary(r => r.Status, r => r.N);
            var waiting = (await c.QueryAsync<FloorWaitingLot>(new CommandDefinition(LongestWaitingSql, new { rtAging = (short)21, warehouse = (short)24 }, cancellationToken: ct))).ToList();
            var low = await Plant.Api.Wms.WarehouseEndpoints.LowMaterialsAsync(c, supply.Config, ct);
            return Results.Ok(new FloorOverview(asOf, ops, Alerts(ops, down, low), kpis, hours, previous, mix, waiting));
        });

        g.MapGet("/ops/{op:int}", async (int op, OpsData data, CancellationToken ct) =>
        {
            if (op is < 1 or > Op.Last) return Results.NotFound($"공정 {op} 이 없습니다. 공정 번호는 1~{Op.Last}입니다.");
            await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
            var asOf = await c.ExecuteScalarAsync<long>(new CommandDefinition(AsOfSql, cancellationToken: ct));
            var row = (await c.QueryAsync<OpRow>(new CommandDefinition(OpsSql, cancellationToken: ct))).Single(r => r.OpId == op);
            var equipment = (await c.QueryAsync<FloorEquipment>(new CommandDefinition(EquipmentSql, new { op = (short)op }, cancellationToken: ct))).ToList();
            var lots = (await c.QueryAsync<FloorLot>(new CommandDefinition(LotsSql, new { op = (short)op, limit = LotLimit + 1 }, cancellationToken: ct))).ToList();
            var truncated = lots.Count > LotLimit;
            return Results.Ok(new FloorOpDetail(asOf, ToOp(row), equipment, truncated ? lots[..LotLimit] : lots, truncated));
        });

        g.MapGet("/equipment/{code}", async (string code, OpsData data, CancellationToken ct) =>
        {
            await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
            var row = await c.QuerySingleOrDefaultAsync<EquipmentOneRow>(new CommandDefinition(EquipmentOneSql, new { code }, cancellationToken: ct));
            if (row is null) return Results.NotFound($"설비 {code}를 찾지 못했습니다.");
            var asOf = await c.ExecuteScalarAsync<long>(new CommandDefinition(AsOfSql, cancellationToken: ct));
            return Results.Ok(new FloorEquipmentDetail(asOf, row.Code, row.Type, row.OpId, row.OpCode, row.OpNameKo, row.Status, row.CommStatus, row.Since, row.CurrentLot, row.CurrentSince));
        });

        EquipmentCheckEndpoints.Map(g);

        g.MapGet("/lots/{code}", async (string code, OpsData data, CancellationToken ct) =>
        {
            if (code.Length is 0 or > 64) return Results.BadRequest("lot 코드를 넣으세요. 예: LOT-T-01494-005902");
            await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
            var lot = await c.QuerySingleOrDefaultAsync<LotRow>(new CommandDefinition(LotSql, new { lot = code }, cancellationToken: ct));
            if (lot is null) return Results.NotFound($"lot '{code}' 이 없습니다.");
            var asOf = await c.ExecuteScalarAsync<long>(new CommandDefinition(AsOfSql, cancellationToken: ct));
            var runs = (await c.QueryAsync<FloorRun>(new CommandDefinition(RunsSql, new { lotId = lot.LotId }, cancellationToken: ct))).ToList();
            var holds = (await c.QueryAsync<FloorHold>(new CommandDefinition(HoldsSql, new { lotId = lot.LotId }, cancellationToken: ct))).ToList();
            return Results.Ok(new FloorLotDetail(asOf, lot.LotCode, lot.Kind, lot.Status, lot.Qty, lot.InitialQty, lot.Carrier, lot.Location, lot.LocationKind,
                lot.CurrentOpId, lot.CurrentOpCode, lot.CurrentOpName, lot.OpenedAt, lot.ClosedAt, runs, holds));
        });

        return app;
    }
}
