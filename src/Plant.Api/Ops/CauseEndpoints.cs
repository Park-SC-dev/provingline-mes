using System.Globalization;
using Dapper;
using ProvingLine.Contracts;

namespace Plant.Api.Ops;

/// <summary>
/// GET /api/v1/ops/trace/compare?cell=: where to look first for an NG cell (원인 후보 순위). MES counts, the screen and Gemini only read them.
///
/// The cell's first NG reading names the operation and the time. The cells compared are every unit judged at that operation within WindowHalfSeconds (36 factory
/// hours) either side of it: three factory days, wide enough that each machine, die and material lot in use then has hundreds of cells, narrow enough that the
/// line ran the same way (same recipes, the same dies mounted) for all of them.
///
/// The factors are the things MES genealogy records for every cell, so each can be counted exactly:
/// <list type="bullet">
/// <item>equipment: the machine of each judged step the cell or its stack went through up to the failing operation (cell_results.run_id → step_results). Steps
/// without a per-cell reading (P13, P16, P21 aging) are left out: one machine serves them, so there is nothing to compare.</item>
/// <item>P07 per pole: the notching machine and die of the stack's coil (the coil's last P07 run, as on the trace page), the coil itself and its slurry batch
/// (coil ← slit roll ← mother roll ← batch).</item>
/// <item>material: the material lots consumed straight into the stack (separator, tab) or the cell (pouch film, electrolyte). Active materials and foils reach
/// the cell only through a batch or mother roll, which the batch factor already covers.</item>
/// </list>
/// The rule is the one the screen states in words: a factor stands out when its cells have at least MinNg NG and an NG rate at least MinRatio times that of the
/// other cells; either side under MinChecked cells is "표본 부족"; two factors that went together in at least SamePercent of their cells cannot be told apart
/// from the records ("구분 불가"). Lots used in the same days ride along with the real cause, so each further factor that stands out is counted again without the
/// cells of the better-ranked ones that still stand out: if it no longer passes the rule there, it is "explained" (앞 후보와 겹침). No test statistic: a person
/// can redo every number from the counts.
/// </summary>
public static class CauseEndpoints
{
    public const long WindowHalfSeconds = 36 * 3600;
    public const int MinChecked = 300;
    public const int MinNg = 5;
    public const double MinRatio = 2.0;
    public const int SamePercent = 95;

    const string FirstNgSql = """
        SELECT r.unit_id AS UnitId, r.op_id AS OpId, o.op_code AS OpCode, r.measured_at::bigint AS At
        FROM wip.units u
        LEFT JOIN wip.cells kc ON kc.cell_id = u.unit_id
        LEFT JOIN wip.cells ks ON ks.stack_id = u.unit_id
        JOIN wip.cell_results r ON r.unit_id IN (u.unit_id, kc.stack_id, ks.cell_id) AND r.result = 'NG'
        JOIN mdm.operations o ON o.op_id = r.op_id
        WHERE u.unit_code = @cell AND u.unit_rank IN (6, 7)
        ORDER BY r.measured_at, r.op_id LIMIT 1
        """;

    /// <summary>
    /// Part 0 is the factors of the NG unit (@unit), numbered; part 1 is the units judged at @op in [@from, @to] grouped by which of those factors each went
    /// through (comma-separated indexes) and whether its (latest) reading there is NG. A unit is a stack (P08–P10 measure the stack) or a cell; both bodies' readings are read.
    /// </summary>
    public const string CompareSql = """
        WITH pop AS (
          SELECT DISTINCT ON (r.unit_id) r.unit_id, r.result = 'NG' AS ng,
                 coalesce(kc.stack_id, r.unit_id) AS stack_id, coalesce(kc.cell_id, ks.cell_id) AS cell_id
          FROM wip.cell_results r
          LEFT JOIN wip.cells kc ON kc.cell_id = r.unit_id
          LEFT JOIN wip.cells ks ON ks.stack_id = r.unit_id
          WHERE r.op_id = @op AND r.measured_at BETWEEN @from AND @to
          ORDER BY r.unit_id, r.measured_at DESC
        ), coil AS (
          SELECT DISTINCT e.parent_id AS coil_id FROM pop p JOIN wip.material_edges e ON e.child_id = p.stack_id AND e.parent_rank = 5 AND e.reversed_txn_no IS NULL
        ), notch AS (
          SELECT c.coil_id, cu.unit_code, q.pole, q.equipment_code, t.tool_code
          FROM coil c JOIN wip.units cu ON cu.unit_id = c.coil_id JOIN wip.lots l ON l.unit_id = c.coil_id
          JOIN LATERAL (SELECT * FROM wip.step_results s WHERE s.lot_id = l.lot_id AND s.op_id = 7 AND s.track_out_at IS NOT NULL ORDER BY s.run_id DESC LIMIT 1) s ON true
          JOIN mdm.equipment q ON q.equipment_id = s.equipment_id
          LEFT JOIN eqp.tools t ON t.tool_id = s.tool_id
        ), coil_f AS (
          SELECT n.coil_id, x.kind, x.scope, x.value
          FROM notch n CROSS JOIN LATERAL (VALUES ('equipment', 'P07-' || n.pole, n.equipment_code), ('tool', n.pole, n.tool_code), ('coil', n.pole, n.unit_code)) x (kind, scope, value)
          WHERE x.value IS NOT NULL
          UNION ALL
          SELECT n.coil_id, 'batch', n.pole, b.unit_code
          FROM notch n
          JOIN wip.material_edges e4 ON e4.child_id = n.coil_id AND e4.parent_rank = 4 AND e4.reversed_txn_no IS NULL
          JOIN wip.material_edges e3 ON e3.child_id = e4.parent_id AND e3.parent_rank = 3 AND e3.reversed_txn_no IS NULL
          JOIN wip.material_edges e2 ON e2.child_id = e3.parent_id AND e2.parent_rank = 2 AND e2.reversed_txn_no IS NULL
          JOIN wip.units b ON b.unit_id = e2.parent_id
        ), feat AS (
          SELECT p.unit_id, 'equipment' AS kind, o.op_code AS scope, q.equipment_code AS value
          FROM pop p JOIN wip.cell_results r ON r.unit_id IN (p.stack_id, p.cell_id) AND r.op_id <= @op
          JOIN wip.step_results s ON s.run_id = r.run_id JOIN mdm.equipment q ON q.equipment_id = s.equipment_id JOIN mdm.operations o ON o.op_id = r.op_id
          UNION ALL
          SELECT p.unit_id, f.kind, f.scope, f.value
          FROM pop p JOIN wip.material_edges e ON e.child_id = p.stack_id AND e.parent_rank = 5 AND e.reversed_txn_no IS NULL JOIN coil_f f ON f.coil_id = e.parent_id
          UNION ALL
          SELECT p.unit_id, 'material', m.material_code, u.unit_code
          FROM pop p JOIN wip.material_edges e ON e.child_id IN (p.stack_id, p.cell_id) AND e.parent_rank = 1 AND e.reversed_txn_no IS NULL
          JOIN wip.material_lots ml ON ml.unit_id = e.parent_id JOIN mdm.materials m ON m.material_id = ml.material_id JOIN wip.units u ON u.unit_id = e.parent_id
        ), mine AS (
          SELECT row_number() OVER (ORDER BY d.kind, d.scope, d.value)::int AS idx, d.kind, d.scope, d.value,
                 (SELECT l.lot_code FROM wip.units u JOIN wip.lots l ON l.unit_id = u.unit_id WHERE u.unit_code = d.value AND d.kind IN ('coil', 'batch') LIMIT 1) AS lot_code
          FROM (SELECT DISTINCT kind, scope, value FROM feat WHERE unit_id = @unit) d
        ), hit AS (
          SELECT f.unit_id, array_agg(DISTINCT m.idx ORDER BY m.idx) AS idxs FROM feat f JOIN mine m USING (kind, scope, value) GROUP BY f.unit_id
        )
        SELECT 0 AS Part, m.idx AS Idx, m.kind AS Kind, m.scope AS Scope, m.value AS Value, m.lot_code AS LotCode, NULL::bool AS Ng, NULL::text AS Matched, NULL::bigint AS N FROM mine m
        UNION ALL
        SELECT 1, NULL, NULL, NULL, NULL, NULL, p.ng, array_to_string(h.idxs, ','), count(*) FROM pop p LEFT JOIN hit h USING (unit_id) GROUP BY p.ng, h.idxs
        ORDER BY 1, 2
        """;

    const string AsOfSql = "SELECT coalesce(max(factory_at)::bigint, 0) FROM audit.txn_log";

    sealed record FirstNg(long UnitId, short OpId, string OpCode, long At);

    sealed record Row(int Part, int? Idx, string? Kind, string? Scope, string? Value, string? LotCode, bool? Ng, string? Matched, long? N);

    public static void Map(RouteGroupBuilder g) => g.MapGet("/trace/compare", async (string? cell, OpsData data, CancellationToken ct) =>
    {
        cell = cell?.Trim();
        if (string.IsNullOrEmpty(cell) || cell.Length > 64) return Results.BadRequest("cell 은 셀 코드입니다. 예: /api/v1/ops/trace/compare?cell=CELL-00000063");
        await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
        if (!await c.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT EXISTS (SELECT 1 FROM wip.units WHERE unit_code = @cell AND unit_rank IN (6, 7))", new { cell }, cancellationToken: ct)))
            return Results.NotFound($"셀 '{cell}' 이 없습니다. 최근 NG 셀 목록은 /api/v1/ops/ng-cells 입니다.");
        var asOf = await c.ExecuteScalarAsync<long>(new CommandDefinition(AsOfSql, cancellationToken: ct));
        var first = await c.QueryFirstOrDefaultAsync<FirstNg>(new CommandDefinition(FirstNgSql, new { cell }, cancellationToken: ct));
        if (first is null)
            return Results.Ok(new CauseCompare(cell, null, null, null, null, WindowHalfSeconds, 0, 0, MinChecked, MinNg, MinRatio, SamePercent, [], [],
                "이 셀에는 NG 판정이 없어 비교하지 않았습니다.", asOf, FirstNgSql));
        var from = Math.Max(0, first.At - WindowHalfSeconds);
        var to = Math.Min(first.At + WindowHalfSeconds, Math.Max(asOf, first.At));
        var args = new { unit = first.UnitId, op = first.OpId, from, to };
        var rows = (await c.QueryAsync<Row>(new CommandDefinition(CompareSql, args, cancellationToken: ct, commandTimeout: 60))).ToList();
        var answer = Rank(cell, first.OpCode, first.At, from, to,
            [.. rows.Where(r => r.Part == 0).Select(r => new Factor(r.Kind!, r.Scope!, r.Value!, r.LotCode))],
            [.. rows.Where(r => r.Part == 1).Select(r => new Group(r.Ng!.Value, string.IsNullOrEmpty(r.Matched) ? [] : [.. r.Matched.Split(',').Select(int.Parse)], r.N!.Value))], asOf,
            OpsEndpoints.Header(("unit", first.UnitId), ("op", first.OpId), ("from", from), ("to", to)) + CompareSql);
        return Results.Ok(answer);
    });

    /// <summary>One factor of the NG cell: Kind, Scope and Value as the statement returned them.</summary>
    public sealed record Factor(string Kind, string Scope, string Value, string? LotCode);

    /// <summary>N units with the same NG flag that went through the same factors (1-based indexes into the factor list).</summary>
    public sealed record Group(bool Ng, int[] Matched, long N);

    /// <summary>The counting and the rule, apart from SQL so a test can feed it groups directly.</summary>
    public static CauseCompare Rank(string cell, string opCode, long judgedAt, long from, long to, IReadOnlyList<Factor> factors, IReadOnlyList<Group> groups, long asOf, string sql)
    {
        var f = factors.Count;
        long total = 0, totalNg = 0;
        var n = new long[f];
        var ng = new long[f];
        var both = new long[f, f];
        var bothNg = new long[f, f];
        foreach (var g in groups)
        {
            total += g.N;
            if (g.Ng) totalNg += g.N;
            var idx = g.Matched.Select(i => i - 1).Where(i => i >= 0 && i < f).Distinct().ToArray();
            foreach (var i in idx)
            {
                n[i] += g.N;
                if (g.Ng) ng[i] += g.N;
                foreach (var j in idx)
                {
                    both[i, j] += g.N;
                    if (g.Ng) bothNg[i, j] += g.N;
                }
            }
        }

        string Name(int i) => $"{Label(factors[i])} {factors[i].Value}";
        bool Same(int i, int j)
        {
            var union = n[i] + n[j] - both[i, j];
            return union > 0 && both[i, j] * 100 >= union * SamePercent;
        }

        var first = Enumerable.Range(0, f).Select(i =>
        {
            var restN = total - n[i];
            var restNg = totalNg - ng[i];
            double? ratio = restNg > 0 && n[i] > 0 ? (double)ng[i] / n[i] / ((double)restNg / restN) : null;
            var status = n[i] < MinChecked || restN < MinChecked ? "too_few" : StandsOut(ng[i], n[i], restNg, restN) ? "stands_out" : "normal";
            var same = Enumerable.Range(0, f).Where(j => j != i && Same(i, j)).Select(Name).ToList();
            return (i, row: new CauseFactor(0, factors[i].Kind, factors[i].Scope, Label(factors[i]), factors[i].Value, factors[i].LotCode, n[i], ng[i], restN, restNg, ratio, status, same));
        }).ToList();

        // In ranking order, each factor that stands out is counted again on the cells that went through none of the factors kept so far. A twin of a kept factor
        // (구분 불가) stays as it is: the records cannot split them, so removing one would remove the other.
        var kept = new List<int>();
        foreach (var x in Order(first).Where(x => x.row.Status == "stands_out").ToList())
        {
            if (kept.Count == 0) { kept.Add(x.i); continue; }
            if (kept.Any(k => Same(k, x.i))) continue;
            long wn = 0, wng = 0, on = 0, ong = 0;
            foreach (var g in groups)
            {
                var idx = g.Matched.Select(m => m - 1).ToHashSet();
                if (kept.Any(idx.Contains)) continue;
                if (idx.Contains(x.i)) { wn += g.N; if (g.Ng) wng += g.N; }
                else { on += g.N; if (g.Ng) ong += g.N; }
            }
            if (wn >= MinChecked && on >= MinChecked && StandsOut(wng, wn, ong, on)) { kept.Add(x.i); continue; }
            var k = first.FindIndex(y => y.i == x.i);
            first[k] = (x.i, x.row with { Status = "explained", ExplainedBy = [.. kept.Where(k => both[k, x.i] > 0).Select(Name)], Without = new(wn, wng) });
        }

        var rows = Order(first).Select((x, k) => (x.i, row: x.row with { Rank = k + 1 })).ToList();

        // The 2x2 splits: the two best-ranked equipment-side factors against the two best-ranked material-side ones (groups with enough cells only). A factor that
        // cannot be told apart from one already taken (P14 and P15 on the same rack) is skipped: its split would repeat the other's.
        static bool EquipmentSide(string kind) => kind is "equipment" or "tool";
        List<(int i, CauseFactor row)> Top(bool equipmentSide)
        {
            var taken = new List<(int i, CauseFactor row)>();
            foreach (var x in rows.Where(x => x.row.Status != "too_few" && EquipmentSide(x.row.Kind) == equipmentSide))
                if (taken.Count < 2 && !taken.Any(t => Same(t.i, x.i))) taken.Add(x);
            return taken;
        }
        var eq = Top(true);
        var mat = Top(false);
        var pairs = (from a in eq
                     from b in mat
                     let i = a.i
                     let j = b.i
                     select new CausePair(a.row.Label, a.row.Value, b.row.Label, b.row.Value,
                         new(both[i, j], bothNg[i, j]), new(n[i] - both[i, j], ng[i] - bothNg[i, j]), new(n[j] - both[i, j], ng[j] - bothNg[i, j]),
                         new(total - n[i] - n[j] + both[i, j], totalNg - ng[i] - ng[j] + bothNg[i, j]), Same(i, j))).ToList();

        var list = rows.Select(x => x.row).ToList();
        return new CauseCompare(cell, opCode, judgedAt, from, to, WindowHalfSeconds, total, totalNg, MinChecked, MinNg, MinRatio, SamePercent, list, pairs,
            Summary(opCode, from, to, total, totalNg, list), asOf, sql);
    }

    static bool StandsOut(long ng, long n, long restNg, long restN) => ng >= MinNg && (restNg == 0 || (double)ng / n >= MinRatio * restNg / restN);

    static int Tier(string status) => status switch { "stands_out" => 0, "explained" => 1, "normal" => 2, _ => 3 };

    static IEnumerable<(int i, CauseFactor row)> Order(IEnumerable<(int i, CauseFactor row)> rows) => rows
        .OrderBy(x => Tier(x.row.Status))
        .ThenByDescending(x => x.row.Ratio ?? (x.row.Ng > 0 ? double.MaxValue : 0))
        .ThenByDescending(x => x.row.Ng)
        .ThenBy(x => x.row.Label, StringComparer.Ordinal).ThenBy(x => x.row.Value, StringComparer.Ordinal);

    static string Summary(string opCode, long from, long to, long total, long totalNg, IReadOnlyList<CauseFactor> rows)
    {
        var scope = $"{FactoryDay.Format(from)}부터 {FactoryDay.Format(to)}까지 {OpNames.Label(opCode)}에서 판정한 셀 {total:N0}개(NG {totalNg:N0}개)";
        var top = rows.FirstOrDefault(r => r.Status == "stands_out");
        if (top is null)
            return $"{scope}를 비교했지만 뚜렷하게 튀는 설비·재료가 없습니다. 현재 기록으로는 우선순위를 정할 수 없습니다.";
        var times = top.Ratio is { } r ? $"{r.ToString("0.0", CultureInfo.InvariantCulture)}배" : "훨씬";
        var text = $"{scope} 가운데 {top.Label} {top.Value}을(를) 거친 셀은 {top.Checked:N0}개 중 {top.Ng:N0}개가 NG로, 나머지({top.RestChecked:N0}개 중 {top.RestNg:N0}개)보다 NG 비율이 {times} 높아 먼저 볼 후보입니다.";
        if (top.SameAs.Count > 0) text += $" 다만 함께 쓰인 {string.Join(", ", top.SameAs)}도 거의 같은 셀들을 거쳐 기록만으로는 둘을 가를 수 없습니다.";
        var more = rows.Count(x => x.Status == "stands_out") - 1;
        if (more > 0) text += $" 이 후보를 거친 셀을 빼고 세어도 눈에 띄는 후보가 {more}개 더 있습니다.";
        var riders = rows.Count(x => x.Status == "explained");
        if (riders > 0) text += $" 처음에 함께 튀어 보인 후보 {riders}개는 같은 시기에 쓰였을 뿐, 앞 후보를 거친 셀을 빼면 차이가 사라집니다.";
        return text + " 원인 확정이 아니라 확인 순서입니다.";
    }

    static string Pole(string p) => p switch { "A" => "음극", "C" => "양극", _ => p };

    static readonly Dictionary<string, string> Materials = new()
    {
        ["SEPARATOR"] = "분리막", ["TAB"] = "탭", ["POUCH-FILM"] = "파우치 필름", ["ELECTROLYTE"] = "전해액",
    };

    /// <summary>"P08 스태킹 설비", "P07 노칭 설비(양극)", "노칭 금형(양극)", "노칭 코일(음극)", "슬러리 배치(음극)", "전해액 lot".</summary>
    public static string Label(Factor f) => f.Kind switch
    {
        "equipment" when f.Scope.StartsWith("P07-", StringComparison.Ordinal) => $"P07 노칭 설비({Pole(f.Scope[4..])})",
        "equipment" => $"{OpNames.Label(f.Scope)} 설비",
        "tool" => $"노칭 금형({Pole(f.Scope)})",
        "coil" => $"노칭 코일({Pole(f.Scope)})",
        "batch" => $"슬러리 배치({Pole(f.Scope)})",
        "material" => $"{(Materials.TryGetValue(f.Scope, out var m) ? m : f.Scope)} lot",
        _ => f.Scope,
    };
}
