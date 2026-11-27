using System.Net;
using System.Net.Http.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Plant.Api.Ops;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>
/// GET /api/v1/ops/trace/compare (원인 후보 순위): for an NG cell, MES counts how the cells judged at the same operation in the window did with and without each
/// thing the cell went through. Every number is a count of rows these tests insert, so each assertion is exact.
/// </summary>
public class CauseCompareTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// 1,000 cells, each with its own stack. Stacks 1–500 were stacked on STK-3 with separator lot SEP-1, 501–1,000 on STK-01 with SEP-2 (machine and separator
    /// always together). Electrolyte: cells 501–600 lot ELE-3 (100 cells), the rest ELE-1 (odd) or ELE-2 (even). All judged at P22 on OCV-1; NG are cells 501–520
    /// and 1–2. CELL-0501 is the NG cell asked about.
    /// </summary>
    const string Seed = """
        INSERT INTO mdm.equipment (equipment_code, equipment_type, slot_count) VALUES ('STK-01', 'single', 1), ('OCV-1', 'single', 1);
        INSERT INTO mdm.materials (material_code, material_kind, uom) VALUES ('SEPARATOR', 'separator', 'm'), ('ELECTROLYTE', 'electrolyte', 'kg');
        INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id)
        SELECT 'R-22', 1, 22, effective_at, change_request_id FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial';
        INSERT INTO wip.units (unit_code, unit_rank, born_at) SELECT code, 1, 0 FROM unnest(ARRAY['SEP-1', 'SEP-2', 'ELE-1', 'ELE-2', 'ELE-3']) code;
        INSERT INTO wip.material_lots (unit_id, material_id, supplier_lot, received_at)
        SELECT u.unit_id, m.material_id, 'SUP-' || u.unit_code, 0 FROM wip.units u JOIN mdm.materials m ON m.material_code = CASE WHEN u.unit_code LIKE 'SEP-%' THEN 'SEPARATOR' ELSE 'ELECTROLYTE' END
        WHERE u.unit_code IN ('SEP-1', 'SEP-2', 'ELE-1', 'ELE-2', 'ELE-3');
        INSERT INTO wip.units (unit_code, unit_rank, born_at) SELECT 'STACK-' || lpad(g::text, 4, '0'), 6, 10 FROM generate_series(1, 1000) g;
        INSERT INTO wip.units (unit_code, unit_rank, born_at) SELECT 'CELL-' || lpad(g::text, 4, '0'), 7, 20 FROM generate_series(1, 1000) g;
        INSERT INTO wip.cells (cell_id, stack_id)
        SELECT c.unit_id, s.unit_id FROM wip.units c JOIN wip.units s ON s.unit_code = 'STACK-' || substr(c.unit_code, 6) WHERE c.unit_code LIKE 'CELL-%';
        INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at)
        SELECT 'SYS-CAUSE-' || n, 'TrackIn', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'test', 'system', 5000 FROM generate_series(1, 3) n;
        INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES ('U-L-003', 2, 0);
        INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id)
        VALUES ('L-003', 'batch', 1, 1, 1, 1000, 1000, 0, (SELECT unit_id FROM wip.units WHERE unit_code = 'U-L-003'));
        INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, qty_in, in_txn_no, track_in_at)
        SELECT (SELECT lot_id FROM wip.lots WHERE lot_code = 'L-00' || x.n), x.op, (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = x.eq),
               (SELECT recipe_id FROM mdm.recipes WHERE recipe_code = x.recipe), 500, (SELECT txn_no FROM audit.txn_log WHERE txn_id = 'SYS-CAUSE-' || x.n), x.at
        FROM (VALUES (8::smallint, 'STK-3', 'R-08', 100, 1), (8::smallint, 'STK-01', 'R-08', 110, 2), (22::smallint, 'OCV-1', 'R-22', 1000, 3)) x (op, eq, recipe, at, n);
        INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num)
        SELECT 120, (SELECT run_id FROM wip.step_results WHERE op_id = 8 AND equipment_id = (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = CASE WHEN g <= 500 THEN 'STK-3' ELSE 'STK-01' END)),
               (SELECT unit_id FROM wip.units WHERE unit_code = 'STACK-' || lpad(g::text, 4, '0')), 8, 'OK', 1.0
        FROM generate_series(1, 1000) g;
        INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num)
        SELECT 1000 + g, (SELECT run_id FROM wip.step_results WHERE op_id = 22),
               (SELECT unit_id FROM wip.units WHERE unit_code = 'CELL-' || lpad(g::text, 4, '0')), 22, CASE WHEN g BETWEEN 501 AND 520 OR g <= 2 THEN 'NG' ELSE 'OK' END, 3.5
        FROM generate_series(1, 1000) g;
        INSERT INTO wip.material_edges (parent_id, child_id, parent_rank, child_rank, qty, occurred_at)
        SELECT (SELECT unit_id FROM wip.units WHERE unit_code = CASE WHEN g <= 500 THEN 'SEP-1' ELSE 'SEP-2' END),
               (SELECT unit_id FROM wip.units WHERE unit_code = 'STACK-' || lpad(g::text, 4, '0')), 1, 6, 1, 10
        FROM generate_series(1, 1000) g;
        INSERT INTO wip.material_edges (parent_id, child_id, parent_rank, child_rank, qty, occurred_at)
        SELECT (SELECT unit_id FROM wip.units WHERE unit_code = CASE WHEN g BETWEEN 501 AND 600 THEN 'ELE-3' WHEN g % 2 = 1 THEN 'ELE-1' ELSE 'ELE-2' END),
               (SELECT unit_id FROM wip.units WHERE unit_code = 'CELL-' || lpad(g::text, 4, '0')), 1, 7, 1, 20
        FROM generate_series(1, 1000) g;
        """;

    static async Task<(ApiHarness H, HttpClient Client)> Start()
    {
        var h = await ApiHarness.CreateAsync(beforeStart: c => c.ExecuteAsync(Seed));
        var factory = h.Factory.WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Readonly", h.Db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly")));
        return (h, factory.CreateClient());
    }

    [Fact]
    public async Task Ranks_factors_marks_too_few_and_inseparable_with_exact_counts()
    {
        var (h, client) = await Start();
        await using var _ = h;
        using var __ = client;
        var a = (await client.GetFromJsonAsync<CauseCompare>("/api/v1/ops/trace/compare?cell=CELL-0501", Ct))!;
        Assert.Equal(("P22", 1501L, 1000L, 22L), (a.OpCode, a.JudgedAt!.Value, a.Checked, a.Ng));
        Assert.Equal((0L, 5000L), (a.WindowFrom!.Value, a.WindowTo!.Value)); // ±36 h, clipped to factory second 0 and to the newest record

        // the stacker and the separator lot went together for every cell: both stand out, each names the other, and their 2x2 split says so
        var stacker = Assert.Single(a.Factors, f => f is { Kind: "equipment", Scope: "P08" });
        Assert.Equal(("STK-01", "P08 스태킹 설비", 500L, 20L, 500L, 2L, "stands_out"), (stacker.Value, stacker.Label, stacker.Checked, stacker.Ng, stacker.RestChecked, stacker.RestNg, stacker.Status));
        Assert.Equal(10.0, stacker.Ratio!.Value, 9);
        Assert.Equal(["분리막 lot SEP-2"], stacker.SameAs);
        var separator = Assert.Single(a.Factors, f => f is { Kind: "material", Scope: "SEPARATOR" });
        Assert.Equal(("SEP-2", "stands_out"), (separator.Value, separator.Status));
        Assert.Equal(["P08 스태킹 설비 STK-01"], separator.SameAs);
        Assert.Equal([1, 2], a.Factors.Where(f => f.Status == "stands_out").Select(f => f.Rank).Order());

        // 100 cells on ELE-3: under the 300 a side needs
        var electrolyte = Assert.Single(a.Factors, f => f is { Kind: "material", Scope: "ELECTROLYTE" });
        Assert.Equal(("ELE-3", 100L, 20L, "too_few"), (electrolyte.Value, electrolyte.Checked, electrolyte.Ng, electrolyte.Status));
        // every cell went through the one P22 tester: no other cells to compare with
        var tester = Assert.Single(a.Factors, f => f is { Kind: "equipment", Scope: "P22" });
        Assert.Equal((1000L, 0L, "too_few"), (tester.Checked, tester.RestChecked, tester.Status));
        Assert.Equal(a.Factors.Count, a.Factors.Max(f => f.Rank));
        Assert.True(a.Factors.SkipWhile(f => f.Status != "too_few").All(f => f.Status == "too_few"), "표본 부족 rows rank last");

        var pair = Assert.Single(a.Pairs);
        Assert.Equal(("STK-01", "SEP-2", true), (pair.EquipmentValue, pair.MaterialValue, pair.Inseparable));
        Assert.Equal((new CauseCount(500, 20), new CauseCount(0, 0), new CauseCount(0, 0), new CauseCount(500, 2)), (pair.Both, pair.EquipmentOnly, pair.MaterialOnly, pair.Neither));
        Assert.Contains("P08 스태킹 설비 STK-01", a.Summary);
        Assert.Contains("가를 수 없습니다", a.Summary);
        Assert.StartsWith("-- @unit = ", a.Sql);
    }

    [Fact]
    public async Task A_cell_without_ng_is_not_compared_and_an_unknown_cell_is_404()
    {
        var (h, client) = await Start();
        await using var _ = h;
        using var __ = client;
        var ok = (await client.GetFromJsonAsync<CauseCompare>("/api/v1/ops/trace/compare?cell=CELL-0700", Ct))!;
        Assert.Null(ok.OpCode);
        Assert.Empty(ok.Factors);
        Assert.Contains("NG 판정이 없어", ok.Summary);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/ops/trace/compare?cell=CELL-9999", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/ops/trace/compare?cell=", Ct)).StatusCode);
    }

    /// <summary>
    /// A lot used in the same days as the real cause looks bad too. SEP-8 carries the NG (2.25%, against 0.33%), ELE-10 shares 500 of its 1,000 cells with SEP-8 and
    /// stands out at first (16 NG, 2.9x); without the SEP-8 cells it has 1 NG in 500, so it is "explained". STK-3 raises NG on its own (12 in 400 without SEP-8)
    /// and stays.
    /// </summary>
    [Fact]
    public void A_lot_that_only_rode_along_with_the_cause_is_explained()
    {
        CauseEndpoints.Factor[] factors = [new("material", "ELECTROLYTE", "ELE-10", null), new("material", "SEPARATOR", "SEP-8", null), new("equipment", "P08", "STK-3", null)];
        CauseEndpoints.Group[] groups =
        [
            new(true, [1, 2], 15), new(false, [1, 2], 485), new(true, [2], 30), new(false, [2], 1470),
            new(true, [1], 1), new(false, [1], 499), new(true, [3], 12), new(false, [3], 388), new(true, [], 15), new(false, [], 7485),
        ];
        var a = CauseEndpoints.Rank("CELL-1", "P22", 100_000, 0, 200_000, factors, groups, 200_000, "");
        var sep = a.Factors[0];
        Assert.Equal(("SEP-8", "stands_out", 2000L, 45L), (sep.Value, sep.Status, sep.Checked, sep.Ng));
        Assert.Null(sep.ExplainedBy);
        var stk = Assert.Single(a.Factors, x => x.Value == "STK-3");
        Assert.Equal(("stands_out", 2), (stk.Status, stk.Rank));
        var ele = Assert.Single(a.Factors, x => x.Value == "ELE-10");
        Assert.Equal(("explained", 3, 1000L, 16L), (ele.Status, ele.Rank, ele.Checked, ele.Ng));
        Assert.Equal(["분리막 lot SEP-8"], ele.ExplainedBy);
        Assert.Equal(new CauseCount(500, 1), ele.Without);
        Assert.Contains("눈에 띄는 후보가 1개 더", a.Summary);
        Assert.Contains("후보 1개는 같은 시기에 쓰였을 뿐", a.Summary);
    }

    /// <summary>The rule alone: with NG spread evenly nothing stands out, and the summary says the records cannot set an order.</summary>
    [Fact]
    public void Nothing_stands_out_when_ng_is_spread_evenly()
    {
        CauseEndpoints.Factor[] factors = [new("equipment", "P08", "STK-1", null), new("material", "ELECTROLYTE", "ELE-1", null)];
        CauseEndpoints.Group[] groups =
        [
            new(true, [1, 2], 2), new(false, [1, 2], 498), new(true, [1], 3), new(false, [1], 497),
            new(true, [2], 2), new(false, [2], 498), new(true, [], 3), new(false, [], 497),
        ];
        var a = CauseEndpoints.Rank("CELL-1", "P22", 100_000, 0, 200_000, factors, groups, 200_000, "");
        Assert.Equal((2000L, 10L), (a.Checked, a.Ng));
        Assert.All(a.Factors, f => Assert.Equal("normal", f.Status));
        Assert.All(a.Factors, f => Assert.Empty(f.SameAs));
        var eq = Assert.Single(a.Factors, f => f.Kind == "equipment");
        Assert.Equal((1000L, 5L, 1000L, 5L, 1.0), (eq.Checked, eq.Ng, eq.RestChecked, eq.RestNg, eq.Ratio!.Value));
        Assert.Contains("뚜렷하게 튀는 설비·재료가 없습니다", a.Summary);
        Assert.Contains("우선순위를 정할 수 없습니다", a.Summary);
        Assert.Contains("공장 1일차 00:00부터 공장 3일차 07:33까지", a.Summary);
        var pair = Assert.Single(a.Pairs);
        Assert.Equal((new CauseCount(500, 2), new CauseCount(500, 3), new CauseCount(500, 2), new CauseCount(500, 3), false), (pair.Both, pair.EquipmentOnly, pair.MaterialOnly, pair.Neither, pair.Inseparable));
    }
}
