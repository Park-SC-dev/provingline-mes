using Dapper;
using ProvingLine.Contracts;

namespace Plant.Api.Ops;

/// <summary>
/// GET /api/v1/ops/spc (P2 Task 2, report items 7 and 19): the control chart of a summary MES stored per run (qual.run_measurements), such as P03's roll mean
/// loading. Read-only role, every value a parameter. The control limits come from the first 25 points ever stored for the operation and characteristic
/// (mean ± 3 sample standard deviations, Phase I [가정: 관리도 관행]), so they stay put while the window moves; the spec lines are the row valid at the newest point.
/// </summary>
public static class SpcEndpoints
{
    public const int BaselinePoints = 25;

    /// <summary>The newest @limit points of the pair, returned oldest first.</summary>
    const string PointsSql = """
        SELECT x.run_id AS RunId, x.lot_code AS LotCode, x.equipment_code AS EquipmentCode, x.measured_at AS MeasuredAt, x.value_num AS Value, x.result AS Result
        FROM (SELECT m.run_id, l.lot_code, e.equipment_code, m.measured_at::bigint AS measured_at, m.value_num, m.result::text AS result
              FROM qual.run_measurements m JOIN wip.step_results s USING (run_id) JOIN wip.lots l ON l.lot_id = s.lot_id JOIN mdm.equipment e ON e.equipment_id = s.equipment_id
              WHERE m.op_id = @op AND m.characteristic = @characteristic
              ORDER BY m.measured_at DESC, m.run_id DESC LIMIT @limit) x
        ORDER BY x.measured_at, x.run_id
        """;

    /// <summary>The first 25 values ever stored for the pair: the baseline of the control limits.</summary>
    const string BaselineSql = """
        SELECT value_num FROM qual.run_measurements WHERE op_id = @op AND characteristic = @characteristic ORDER BY measured_at, run_id LIMIT @n
        """;

    const string SpecSql = """
        SELECT lsl AS Lsl, usl AS Usl FROM mdm.spec_limits WHERE op_id = @op AND characteristic = @characteristic AND valid @> @at::bigint
        """;

    public static IEndpointRouteBuilder MapSpc(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/ops/spc", async (string? characteristic, int? op, int? limit, OpsData data, CancellationToken ct) =>
        {
            characteristic = characteristic?.Trim();
            if (string.IsNullOrEmpty(characteristic) || characteristic.Length > 64)
                return Results.BadRequest("characteristic 은 요약 특성 이름입니다. 예: /api/v1/ops/spc?characteristic=loading_mg_cm2&op=3");
            if (op is not (>= 1 and <= 25)) return Results.BadRequest("op 는 공정 번호(1~25)입니다. 예: /api/v1/ops/spc?characteristic=loading_mg_cm2&op=3");
            var n = limit ?? OpsEndpoints.RowLimit;
            if (n is < 1 or > OpsEndpoints.RowLimit) return Results.BadRequest($"limit 은 1~{OpsEndpoints.RowLimit} 입니다.");
            await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
            var p = new { op = (short)op, characteristic, limit = n };
            var uom = await c.QueryFirstOrDefaultAsync<string?>(new CommandDefinition("""
                SELECT ch.uom FROM mdm.op_characteristics oc JOIN mdm.characteristics ch USING (characteristic)
                WHERE oc.op_id = @op AND oc.characteristic = @characteristic AND oc.area = 'summary'
                """, p, cancellationToken: ct));
            if (uom is null) return Results.NotFound($"P{op:00} 은 '{characteristic}' 를 요약으로 보내지 않습니다. 공정별 요약 특성은 mdm.op_characteristics 의 summary 행입니다.");
            var points = (await c.QueryAsync<SpcPoint>(new CommandDefinition(PointsSql, p, cancellationToken: ct))).ToList();
            var baseline = (await c.QueryAsync<double>(new CommandDefinition(BaselineSql, new { p.op, characteristic, n = BaselinePoints }, cancellationToken: ct))).ToList();
            double? center = null, ucl = null, lcl = null;
            if (baseline.Count >= BaselinePoints)
            {
                var mean = baseline.Average();
                var sd = Math.Sqrt(baseline.Sum(v => (v - mean) * (v - mean)) / (baseline.Count - 1));
                (center, ucl, lcl) = (mean, mean + 3 * sd, mean - 3 * sd);
            }
            var spec = points.Count == 0 ? default
                : await c.QueryFirstOrDefaultAsync<(double? Lsl, double? Usl)>(new CommandDefinition(SpecSql, new { p.op, characteristic, at = points[^1].MeasuredAt }, cancellationToken: ct));
            var asOf = await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT coalesce(max(factory_at)::bigint, 0) FROM audit.txn_log", cancellationToken: ct));
            var header = $"-- @op = {op}, @characteristic = '{characteristic.Replace("'", "''")}', @limit = {n}  (psql 에서는 이 값을 넣어 실행하세요)\n";
            return Results.Ok(new SpcAnswer(characteristic, op.Value, uom, points, center, ucl, lcl, spec.Lsl, spec.Usl, baseline.Count, asOf, header + PointsSql));
        });
        return app;
    }
}
