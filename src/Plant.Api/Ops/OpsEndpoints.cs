using System.Data;
using Dapper;
using Npgsql;
using Plant.Mes.Ops;
using ProvingLine.Contracts;

namespace Plant.Api.Ops;

/// <summary>The read-only connection of the operations screens: the vgf_readonly role (no write privilege, read-only transactions), never the one the MES rules write with.</summary>
public sealed class OpsData(NpgsqlDataSource readOnly)
{
    public NpgsqlDataSource ReadOnly { get; } = readOnly;
}

public static class OpsEndpoints
{
    public const int RowLimit = 200;

    /// <summary>The newest factory second the ledger holds: the "as of" of every number on the band.</summary>
    const string AsOfSql = "SELECT coalesce(max(factory_at)::bigint, 0) FROM audit.txn_log";

    // The rows behind a number on the screens. Every value is a parameter: the screens show this text with a header line naming the values,
    // so the statement a person copies is the one that ran, and nothing from the request is ever spliced into SQL.
    const string RowsWipSql = """
        SELECT l.lot_code, l.lot_kind, l.status, l.qty, l.opened_at AS opened_factory_s
        FROM wip.lots l JOIN mdm.route_steps r USING (route_id, step_no)
        WHERE l.closed_at IS NULL AND r.op_id = @op ORDER BY l.lot_id LIMIT @limit
        """;

    const string RowsBlockedSql = """
        SELECT 'lot 마지막 판단 거부' AS why, l.lot_code AS item, d.primary_code AS code, d.factory_at AS factory_s
        FROM wip.lots l JOIN mdm.route_steps r USING (route_id, step_no)
        JOIN LATERAL (SELECT * FROM audit.track_in_decisions x WHERE x.lot_id = l.lot_id ORDER BY x.decision_id DESC LIMIT 1) d ON true
        WHERE l.closed_at IS NULL AND l.status = 'wait' AND r.op_id = @op AND d.result = 'REJECT'
        UNION ALL
        SELECT '설비 정지', e.equipment_code, s.status, s.since_at::bigint
        FROM mdm.equipment_capabilities c JOIN mdm.equipment e USING (equipment_id) JOIN eqp.equipment_states s USING (equipment_id)
        WHERE c.op_id = @op AND c.valid_to IS NULL AND s.status IN ('scheduled_down', 'unscheduled_down')
        ORDER BY 1, 2 LIMIT @limit
        """;

    /// <summary>Equipment that can work the operation now (an open capability row).</summary>
    const string RowsEquipmentSql = """
        SELECT b.equipment_code, b.equipment_type, b.status, b.status_code, b.comm_status, b.since_at AS since_factory_s, b.active_runs, b.open_alarms, b.holds
        FROM ui.v_equipment_board b
        WHERE b.equipment_code IN (SELECT e.equipment_code FROM mdm.equipment e JOIN mdm.equipment_capabilities c USING (equipment_id) WHERE c.op_id = @op AND c.valid_to IS NULL)
        ORDER BY b.equipment_code LIMIT @limit
        """;

    const string AsOfWipSql = "SELECT op_code, runs, qty FROM ui.wip_as_of(@t)";

    const string AsOfSpecSql = """
        SELECT o.op_code, s.characteristic, s.lsl, s.usl FROM mdm.spec_limits s JOIN mdm.operations o USING (op_id)
        WHERE s.valid @> @t::bigint ORDER BY o.op_id, s.characteristic
        """;

    /// <summary>"-- @op = 7, @limit = 201": the values of a parameterised statement, as the first line of the text the screens show.</summary>
    internal static string Header(params (string Name, object Value)[] values) =>
        "-- " + string.Join(", ", values.Select(v => $"@{v.Name} = {Convert.ToString(v.Value, System.Globalization.CultureInfo.InvariantCulture)}")) + "  (psql 에서는 이 값을 넣어 실행하세요)\n";

    const string BandSql = """
        SELECT o.op_id AS OpId, o.op_code AS OpCode, o.name_ko AS NameKo,
               coalesce(w.open_lots, 0) AS WipLots, coalesce(w.qty, 0) AS WipCells, coalesce(w.running_lots, 0) AS Running,
               (SELECT count(*) FROM wip.lots l JOIN mdm.route_steps r USING (route_id, step_no)
                 WHERE l.closed_at IS NULL AND l.status = 'wait' AND r.op_id = o.op_id
                   AND (SELECT d.result FROM audit.track_in_decisions d WHERE d.lot_id = l.lot_id ORDER BY d.decision_id DESC LIMIT 1) = 'REJECT') AS RejectedLots,
               (SELECT count(*) FROM mdm.equipment_capabilities c JOIN eqp.equipment_states s USING (equipment_id)
                 WHERE c.op_id = o.op_id AND c.valid_to IS NULL AND s.status IN ('scheduled_down', 'unscheduled_down')) AS StoppedEquipment
        FROM mdm.operations o LEFT JOIN ui.v_wip_by_step w USING (op_code) ORDER BY o.op_id
        """;

    const string StatusSql = """
        SELECT c.op_id AS OpId, s.status AS Status, count(*) AS N
        FROM mdm.equipment_capabilities c JOIN eqp.equipment_states s USING (equipment_id)
        WHERE c.valid_to IS NULL GROUP BY c.op_id, s.status
        """;


    // ───────────── cell trace (/trace page). MES tables only: never the simulator's hidden state. Every statement binds @cell; no SQL is built from the text. ─────────────

    /// <summary>
    /// P08 to P10 are measured on the stack, P11 on the cell: the cell and its stack are one body, so both unit rows are read. One line per reading and cell
    /// characteristic (mdm.op_characteristics area cell): slot 0 is value_num, an extra slot the value values_extra holds under its name (a slot the reading did
    /// not carry gives no line). Each line takes the spec row of its own (op_id, characteristic) valid at the measurement, so two rows at one operation never
    /// repeat a line. A reading at an operation with no characteristic row is one line with no characteristic. Grade is the MES grade P23 stored in values_extra
    /// (report item 3), on the cell-value line only, as is CurveUri, the P15 reading's charge curve file.
    /// </summary>
    public const string TraceMeasuresSql = """
        WITH own AS (
          SELECT u.unit_id, c1.stack_id AS stack_id, c2.cell_id AS cell_id
          FROM wip.units u LEFT JOIN wip.cells c1 ON c1.cell_id = u.unit_id LEFT JOIN wip.cells c2 ON c2.stack_id = u.unit_id
          WHERE u.unit_code = @cell AND u.unit_rank IN (6, 7)
        )
        SELECT o.op_code AS OpCode, o.name_ko AS NameKo, r.measured_at::bigint AS MeasuredAt, r.result AS Result,
               CASE WHEN coalesce(oc.slot, 0) = 0 THEN r.value_num ELSE (r.values_extra ->> oc.characteristic)::float8 END AS Value,
               oc.characteristic AS Characteristic, c.uom AS Uom, s.lsl AS Lsl, s.usl AS Usl,
               CASE WHEN coalesce(oc.slot, 0) = 0 THEN r.values_extra ->> 'grade' END AS Grade,
               CASE WHEN coalesce(oc.slot, 0) = 0 THEN r.curve_uri END AS CurveUri, c.label_ko AS LabelKo
        FROM own CROSS JOIN LATERAL (VALUES (own.unit_id), (own.stack_id), (own.cell_id)) ids (uid)
        JOIN wip.cell_results r ON r.unit_id = ids.uid
        JOIN mdm.operations o ON o.op_id = r.op_id
        LEFT JOIN mdm.op_characteristics oc ON oc.op_id = r.op_id AND oc.area = 'cell'
        LEFT JOIN mdm.spec_limits s ON s.op_id = r.op_id AND s.characteristic = oc.characteristic AND s.valid @> r.measured_at::bigint
        LEFT JOIN mdm.characteristics c ON c.characteristic = oc.characteristic
        WHERE coalesce(oc.slot, 0) = 0 OR (r.values_extra ->> oc.characteristic) IS NOT NULL
        ORDER BY r.measured_at, r.op_id, oc.slot
        """;

    const string TraceChainSql = """
        WITH RECURSIVE up AS (
          SELECT u.unit_id, u.unit_code, u.unit_rank, u.born_at, 0 AS depth, NULL::text AS feeds, NULL::numeric AS qty, ARRAY[u.unit_code] AS path
          FROM wip.units u WHERE u.unit_code = @cell AND u.unit_rank IN (6, 7)
          UNION ALL
          SELECT p.unit_id, p.unit_code, p.unit_rank, p.born_at, up.depth + 1, up.unit_code, e.qty, up.path || p.unit_code
          FROM up
          JOIN wip.material_edges e ON e.child_id = up.unit_id AND e.reversed_txn_no IS NULL
          JOIN wip.units p ON p.unit_id = e.parent_id
          WHERE p.unit_rank >= 2
        )
        SELECT up.depth AS Depth, up.unit_rank::int AS Rank, k.unit_kind AS Kind, up.unit_code AS Code, up.feeds AS FeedsCode, up.qty::float8 AS Qty, up.born_at::bigint AS BornAt,
               (SELECT q.pole FROM wip.lots l
                  JOIN wip.step_results r ON r.lot_id = l.lot_id AND r.op_id = 7
                  JOIN mdm.equipment q ON q.equipment_id = r.equipment_id
                 WHERE l.unit_id = up.unit_id AND up.unit_rank = 5 ORDER BY r.run_id DESC LIMIT 1) AS Pole
        FROM up JOIN mdm.unit_kinds k ON k.unit_rank = up.unit_rank
        ORDER BY up.path
        """;

    /// <summary>Strokes after a coil's Track-out = the die's strokes_used now minus the sheets of the notching runs that finished after it (Track-out adds qty_in to strokes_used).</summary>
    const string TraceDiesSql = """
        SELECT cu.unit_code AS CoilCode, q.pole AS Pole, q.equipment_code AS EquipmentCode, t.tool_code AS ToolCode,
               r.track_in_at::bigint AS TrackInAt, r.track_out_at::bigint AS TrackOutAt, r.qty_in::bigint AS SheetsNotched,
               t.strokes_used - coalesce((SELECT sum(x.qty_in) FROM wip.step_results x
                                           WHERE x.tool_id = r.tool_id AND x.op_id = 7 AND x.track_out_at IS NOT NULL
                                             AND (x.track_out_at, x.run_id) > (r.track_out_at, r.run_id)), 0) AS StrokesAfter,
               lim.usl::bigint AS StrokeLimit, tc.changed_at::bigint AS MountedAt, tc.reason_code AS MountReason,
               fa.burr_um AS FirstArticleBurrUm, fa.measured_at::bigint AS FirstArticleAt
        FROM wip.units cell
        CROSS JOIN LATERAL (SELECT coalesce((SELECT k.stack_id FROM wip.cells k WHERE k.cell_id = cell.unit_id), cell.unit_id) AS stack_id) s
        JOIN wip.material_edges ce ON ce.child_id = s.stack_id AND ce.parent_rank = 5 AND ce.reversed_txn_no IS NULL
        JOIN wip.units cu ON cu.unit_id = ce.parent_id
        JOIN wip.lots l ON l.unit_id = cu.unit_id
        JOIN LATERAL (SELECT * FROM wip.step_results x WHERE x.lot_id = l.lot_id AND x.op_id = 7 AND x.track_out_at IS NOT NULL ORDER BY x.run_id DESC LIMIT 1) r ON true
        JOIN mdm.equipment q ON q.equipment_id = r.equipment_id
        JOIN eqp.tools t ON t.tool_id = r.tool_id
        LEFT JOIN LATERAL (SELECT sl.usl FROM mdm.spec_limits sl WHERE sl.op_id = 7 AND sl.characteristic = 'tool_strokes' AND sl.valid @> r.track_out_at::bigint LIMIT 1) lim ON true
        LEFT JOIN LATERAL (SELECT c.changed_at, c.reason_code FROM eqp.tool_changes c WHERE c.tool_id = r.tool_id AND c.equipment_id = r.equipment_id AND c.valid @> r.track_in_at::bigint LIMIT 1) tc ON true
        LEFT JOIN LATERAL (SELECT f.burr_um, f.measured_at FROM qual.first_article_results f WHERE f.tool_id = r.tool_id AND f.measured_at <= r.track_in_at ORDER BY f.measured_at DESC LIMIT 1) fa ON true
        WHERE cell.unit_code = @cell AND cell.unit_rank IN (6, 7)
        ORDER BY q.pole, cu.unit_code
        """;

    /// <summary>
    /// The P22 run of the cell and every cell measured in it: OCV2 (P22 value), OCV1 (the unit's latest P20 value, the one Track-out judged with), the drop, and the
    /// spec row's usl. The same arithmetic as INV-M7. K (mV/day) and its limit are what MES stored with the reading (values_extra k_value, k_limit_mv_per_day, Task 7).
    /// </summary>
    const string TraceTraySql = """
        WITH me AS (
          SELECT r.run_id, r.measured_at FROM wip.units u JOIN wip.cell_results r ON r.unit_id = u.unit_id AND r.op_id = 22
          WHERE u.unit_code = @cell AND u.unit_rank = 7 ORDER BY r.measured_at DESC, r.run_id DESC LIMIT 1
        ), mates AS (
          SELECT mu.unit_code, r.result, r.value_num AS ocv2, o.value_num AS ocv1, o.value_num - r.value_num AS drop_v,
                 (r.values_extra ->> 'k_value')::float8 AS k_value, (r.values_extra ->> 'k_limit_mv_per_day')::float8 AS k_limit
          FROM me JOIN wip.cell_results r ON r.run_id = me.run_id AND r.op_id = 22
          JOIN wip.units mu ON mu.unit_id = r.unit_id
          LEFT JOIN LATERAL (SELECT c.value_num FROM wip.cell_results c WHERE c.unit_id = r.unit_id AND c.op_id = 20 AND c.value_num IS NOT NULL
                             ORDER BY c.measured_at DESC, c.run_id DESC LIMIT 1) o ON true
        ), st AS (
          SELECT count(drop_v) AS judged, percentile_disc(0.5) WITHIN GROUP (ORDER BY drop_v) AS med FROM mates
        )
        SELECT me.run_id AS RunId, (SELECT l.lot_code FROM wip.step_results sr JOIN wip.lots l ON l.lot_id = sr.lot_id WHERE sr.run_id = me.run_id) AS LotCode,
               me.measured_at::bigint AS MeasuredAt, m.unit_code AS Code, m.unit_code = @cell AS IsSelf, m.ocv1 AS Ocv1V, m.ocv2 AS Ocv2V,
               m.drop_v * 1000 AS DropMv, (m.drop_v - st.med) * 1000 AS OverMedianMv, m.result AS Result, st.judged AS Judged, st.med * 1000 AS MedianMv,
               (SELECT s.usl * 1000 FROM mdm.spec_limits s WHERE s.op_id = 22 AND s.characteristic = 'ocv_drop_v' AND s.valid @> me.measured_at::bigint LIMIT 1) AS UslMv,
               m.k_value AS KMvPerDay, m.k_limit AS KLimitMvPerDay
        FROM me CROSS JOIN st JOIN mates m ON true
        ORDER BY m.drop_v DESC NULLS LAST, m.unit_code
        """;

    const string NgCellsSql = """
        SELECT u.unit_code AS Cell, o.op_code AS OpCode, o.name_ko AS NameKo, r.measured_at::bigint AS MeasuredAt, r.value_num AS Value, sc.reason_code AS ReasonCode
        FROM wip.cell_results r
        JOIN wip.units u ON u.unit_id = r.unit_id
        JOIN mdm.operations o ON o.op_id = r.op_id
        LEFT JOIN wip.unit_scraps sc ON sc.unit_id = r.unit_id
        WHERE r.result = 'NG' AND (@op::smallint IS NULL OR r.op_id = @op::smallint)
        ORDER BY r.measured_at DESC, r.run_id DESC, r.unit_id DESC LIMIT 30
        """;

    public static IServiceCollection AddOps(this IServiceCollection services)
    {
        services.AddSingleton(sp => new OpsData(NpgsqlDataSource.Create(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PlantConnections>>().Value.Readonly)));
        services.AddSingleton(sp => new InvariantWatch(sp.GetRequiredService<NpgsqlDataSource>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<InvariantWatchService>();
        services.AddHostedService(sp => sp.GetRequiredService<InvariantWatchService>());
        return services;
    }

    public static IEndpointRouteBuilder MapOps(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/ops");
        CauseEndpoints.Map(g);
        RejectEndpoints.Map(g);

        g.MapGet("/band", async (OpsData data, CancellationToken ct) =>
        {
            await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
            var asOf = await c.ExecuteScalarAsync<long>(new CommandDefinition(AsOfSql, cancellationToken: ct));
            var ops = (await c.QueryAsync<(short OpId, string OpCode, string NameKo, long WipLots, long WipCells, long Running, long RejectedLots, long StoppedEquipment)>(new CommandDefinition(BandSql, cancellationToken: ct))).ToList();
            var byStatus = (await c.QueryAsync<(short OpId, string Status, long N)>(new CommandDefinition(StatusSql, cancellationToken: ct))).ToLookup(r => r.OpId);
            return Results.Ok(ops.Select(o => new BandCell(o.OpCode, o.NameKo, o.WipLots, o.WipCells, o.Running,
                byStatus[o.OpId].ToDictionary(r => r.Status, r => r.N), o.RejectedLots + o.StoppedEquipment, asOf)));
        });

        g.MapGet("/rows", async (string view, int op, OpsData data, CancellationToken ct) =>
        {
            if (op is < 1 or > 25) return Results.BadRequest("op 는 공정 번호(1~25)입니다. 예: /api/v1/ops/rows?view=wip&op=7");
            var (title, sql) = view switch
            {
                "wip" => ($"공정 {op} 에 열려 있는 lot", RowsWipSql),
                "blocked" => ($"공정 {op} 의 막힌 칸", RowsBlockedSql),
                "equipment" => ($"공정 {op} 를 할 수 있는 설비", RowsEquipmentSql),
                _ => ((string?)null, (string?)null),
            };
            if (sql is null) return Results.BadRequest("view 는 wip, blocked, equipment 중 하나입니다.");
            return Results.Ok(await Run(data, title!, sql, new() { ["op"] = (short)op, ["limit"] = RowLimit + 1 }, ct));
        });

        g.MapGet("/invariants", async (OpsData data, InvariantWatchService watch, TimeProvider time, CancellationToken ct) =>
        {
            await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
            var rows = await c.QueryAsync<(string Id, string NameKo, string EnforcedBy, string Cadence, long? Violations, decimal? ElapsedMs, DateTime? CheckedWall)>(new CommandDefinition("""
                SELECT invariant_id, name_ko, enforced_by, cadence, violations, elapsed_ms, checked_wall
                FROM ui.v_invariant_board ORDER BY (violations IS DISTINCT FROM 0) DESC, invariant_id
                """, cancellationToken: ct));
            return Results.Ok(new InvariantBoard(rows.Select(r => new InvariantRow(r.Id, r.NameKo, r.EnforcedBy, r.Cadence, r.Violations, r.ElapsedMs,
                r.CheckedWall is { } w ? new DateTimeOffset(DateTime.SpecifyKind(w, DateTimeKind.Utc)) : null)).ToList(), watch.Status, time.GetUtcNow(),
                await c.ExecuteScalarAsync<long>(new CommandDefinition(AsOfSql, cancellationToken: ct))));
        });

        g.MapGet("/invariants/{id}/rows", async (string id, OpsData data, CancellationToken ct) =>
        {
            await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
            var check = await c.QueryFirstOrDefaultAsync<string>(new CommandDefinition("SELECT check_sql FROM ops.invariant_checks WHERE invariant_id = @id", new { id }, cancellationToken: ct));
            if (check is null) return Results.NotFound($"불변식 '{id}' 가 없습니다. 목록은 /api/v1/ops/invariants 입니다.");
            // The check's own text, run in the read-only role: the rows that violate it, at most RowLimit.
            return Results.Ok(await Run(data, $"{id} 위반 행", $"SELECT * FROM ({check.TrimEnd().TrimEnd(';')}) x LIMIT @limit", new() { ["limit"] = RowLimit + 1 }, ct));
        });

        g.MapGet("/as-of", async (long t, OpsData data, CancellationToken ct) =>
        {
            if (t < 0) return Results.BadRequest("t 는 공장 시각(초, 0 이상)입니다. 예: /api/v1/ops/as-of?t=86400");
            await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
            var wip = await c.QueryAsync<(string OpCode, long Runs, long Qty)>(new CommandDefinition(AsOfWipSql, new { t }, cancellationToken: ct));
            var specs = await c.QueryAsync<(string OpCode, string Characteristic, double? Lsl, double? Usl)>(new CommandDefinition(AsOfSpecSql, new { t }, cancellationToken: ct));
            var header = Header(("t", t));
            var recorded = await c.ExecuteScalarAsync<long>(new CommandDefinition(AsOfSql, cancellationToken: ct));
            return Results.Ok(new AsOfAnswer(t, recorded, wip.Select(w => new AsOfWip(w.OpCode, w.Runs, w.Qty)).ToList(),
                specs.Select(x => new AsOfSpec(x.OpCode, x.Characteristic, x.Lsl, x.Usl)).ToList(), header + AsOfWipSql, header + AsOfSpecSql));
        });


        g.MapGet("/trace", async (string? cell, OpsData data, CurveReader curves, CancellationToken ct) =>
        {
            cell = cell?.Trim();
            if (string.IsNullOrEmpty(cell) || cell.Length > 64) return Results.BadRequest("cell 은 셀 코드입니다. 예: /api/v1/ops/trace?cell=CELL-00000063");
            await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
            var p = new { cell };
            // a curve is offered only when its file is there now (deleted, or a root set elsewhere: the line stays, without the link)
            var measures = (await c.QueryAsync<TraceMeasure>(new CommandDefinition(TraceMeasuresSql, p, cancellationToken: ct)))
                .Select(m => m.CurveUri is null ? m : m with { CurveAvailable = curves.Exists(m.CurveUri) }).ToList();
            var chain = (await c.QueryAsync<TraceNode>(new CommandDefinition(TraceChainSql, p, cancellationToken: ct))).ToList();
            if (chain.Count == 0) return Results.NotFound($"셀 '{cell}' 이 없습니다. 최근 NG 셀 목록은 /api/v1/ops/ng-cells 입니다.");
            var dies = (await c.QueryAsync<TraceDie>(new CommandDefinition(TraceDiesSql, p, cancellationToken: ct))).ToList();
            var mates = (await c.QueryAsync<TrayRow>(new CommandDefinition(TraceTraySql, p, cancellationToken: ct))).ToList();
            var asOf = await c.ExecuteScalarAsync<long>(new CommandDefinition(AsOfSql, cancellationToken: ct));
            TrayView? tray = null;
            if (mates.Count > 0)
            {
                var m = mates[0];
                var fixedRule = m.Judged < OcvDropRule.MinCells;
                var fixedMv = OcvDropRule.FixedLimitV * 1000;
                double? threshold = fixedRule ? fixedMv : m is { MedianMv: { } med, UslMv: { } usl } ? med + usl : null;
                tray = new TrayView(m.RunId, m.LotCode, m.MeasuredAt, (int)m.Judged, m.MedianMv, m.UslMv, fixedRule, threshold, fixedMv, OcvDropRule.MinCells,
                    mates.Select(x => new TrayMate(x.Code, x.IsSelf, x.Ocv1V, x.Ocv2V, x.DropMv, x.OverMedianMv, x.Result, x.KMvPerDay, x.KLimitMvPerDay)).ToList());
            }
            var note = $"-- @cell = '{cell.Replace("'", "''")}'  (psql 에서는 이 값을 @cell 자리에 넣어 실행하세요)\n";
            return Results.Ok(new TraceAnswer(cell, asOf, measures, chain, dies, tray, [
                new("① 공정별 측정값과 규격", note + TraceMeasuresSql), new("② 계보: 셀에서 슬러리 배치까지", note + TraceChainSql),
                new("③ 노칭 금형과 그 코일을 찍은 때의 타수", note + TraceDiesSql), new("④ 같은 트레이(P22 한 번)의 OCV 강하", note + TraceTraySql)]));
        });

        g.MapGet("/ng-cells", async (int? op, OpsData data, CancellationToken ct) =>
        {
            if (op is < 1 or > 25) return Results.BadRequest("op 는 공정 번호(1~25)입니다. 비우면 모든 공정입니다.");
            await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
            var asOf = await c.ExecuteScalarAsync<long>(new CommandDefinition(AsOfSql, cancellationToken: ct));
            var cells = (await c.QueryAsync<NgCell>(new CommandDefinition(NgCellsSql, new { op = (short?)op }, cancellationToken: ct))).ToList();
            return Results.Ok(new NgCellList(cells, asOf, NgCellsSql));
        });

        g.MapGet("/dictionary", async (string? q, OpsData data, CancellationToken ct) =>
        {
            await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
            const string sql = """
                SELECT schema_name AS Schema, table_name AS "Table", column_no AS ColumnNo, column_name AS "Column", data_type AS DataType, not_null AS NotNull,
                       why AS Why, table_why AS TableWhy, owner_module AS OwnerModule, writers AS Writers, retention AS Retention
                FROM ui.v_data_dictionary
                WHERE @q::text IS NULL OR concat_ws(' ', schema_name || '.' || table_name, column_name, why, table_why, owner_module, writers) ILIKE '%' || replace(replace(replace(@q, '\', '\\'), '%', '\%'), '_', '\_') || '%' ESCAPE '\'
                ORDER BY schema_name, table_name, column_no LIMIT @limit
                """;
            var rows = (await c.QueryAsync<(string Schema, string Table, int ColumnNo, string Column, string DataType, bool NotNull, string? Why, string? TableWhy, string? OwnerModule, string? Writers, string? Retention)>(
                new CommandDefinition(sql, new { q = string.IsNullOrWhiteSpace(q) ? null : q.Trim(), limit = RowLimit + 1 }, cancellationToken: ct)))
                .Select(r => new DictionaryRow(r.Schema, r.Table, r.ColumnNo, r.Column, r.DataType, r.NotNull, r.Why, r.TableWhy, r.OwnerModule, r.Writers, r.Retention)).ToList();
            return Results.Ok(new DictionaryAnswer(rows.Take(RowLimit).ToList(), rows.Count > RowLimit, sql));
        });
        return app;
    }

    sealed record TrayRow(long RunId, string? LotCode, long MeasuredAt, string Code, bool IsSelf, double? Ocv1V, double? Ocv2V, double? DropMv, double? OverMedianMv, string Result, long Judged, double? MedianMv, double? UslMv,
        double? KMvPerDay, double? KLimitMvPerDay);

    /// <summary>Numbers, text and booleans as they are; anything else (times, ranges, arrays) as its text, so the JSON never fails on a type.</summary>
    static object Cell(object v) => v is string or bool or byte or short or int or long or float or double or decimal ? v : v.ToString() ?? "";

    /// <summary>Runs sql with its parameters and returns the cells as they came, plus the text with the values on its first line. Reads one more row than the limit to know whether it was cut.</summary>
    static async Task<RowsAnswer> Run(OpsData data, string title, string sql, Dictionary<string, object> parameters, CancellationToken ct)
    {
        await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
        var asOf = await c.ExecuteScalarAsync<long>(new CommandDefinition(AsOfSql, cancellationToken: ct));
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var columns = Enumerable.Range(0, r.FieldCount).Select(r.GetName).ToList();
        var rows = new List<IReadOnlyList<object?>>();
        while (await r.ReadAsync(ct))
        {
            var row = new object?[r.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = r.IsDBNull(i) ? null : Cell(r.GetValue(i));
            rows.Add(row);
        }
        var shown = Header([.. parameters.Select(p => (p.Key, p.Value))]) + sql;
        return new RowsAnswer(title, shown, columns, rows.Take(RowLimit).ToList(), rows.Count > RowLimit, asOf);
    }
}
