using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Plant.Api.Wms;
using Plant.Mes;

namespace Api.Tests;

/// <summary>
/// P2 Task 10 (report item 21): GET /api/v1/cells/{code}/passport, the data package of one cell at shipment: plant and line [가정], when it was made (P11
/// Track-out) and the month, its P18 capacity, its P22 ACIR, its P23 MES grade (or why the grade was withheld, never a withheld grade shown as a grade),
/// whether it shipped, and the material lots its genealogy reaches. MES tables only, on the read-only connection; each value names its source.
/// </summary>
public class PassportTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// A tray lot of two cells at P23 (CELL-00000001, CELL-00000002 on T-00001, each tied to its stack in wip.cells) with a real genealogy as the line leaves it:
    /// ML-NCM-01 → slurry → mother roll → slit roll → coil → both stacks (with ML-SEPARATOR-01), stack → cell, ML-ELECTROLYTE-03 → both cells. A second
    /// electrolyte edge, ML-ELECTROLYTE-02 → cell 1, was reversed (a correction): the genealogy no longer has it.
    /// </summary>
    static async Task CellTrayWithGenealogyAsync(Line1 p) => await p.Exec("""
        INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, carrier_id)
        SELECT 'LOT-P', 'tray', (SELECT product_id FROM mdm.products), 1, 23, 2, 2, 0, carrier_id FROM wip.carriers WHERE carrier_code = 'T-00001';
        INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES
          ('SLURRY-P', 2, 0), ('MROLL-P', 3, 0), ('SLIT-P', 4, 0), ('COIL-P', 5, 0), ('STACK-0000001', 6, 10), ('STACK-0000002', 6, 10),
          ('CELL-00000001', 7, 3600), ('CELL-00000002', 7, 3600);
        INSERT INTO wip.cells (cell_id, stack_id)
        SELECT c.unit_id, s.unit_id FROM (VALUES ('CELL-00000001', 'STACK-0000001'), ('CELL-00000002', 'STACK-0000002')) v(cell, stack)
        JOIN wip.units c ON c.unit_code = v.cell JOIN wip.units s ON s.unit_code = v.stack;
        INSERT INTO wip.carrier_bindings (carrier_id, position, unit_id, from_at)
        SELECT (SELECT carrier_id FROM wip.carriers WHERE carrier_code = 'T-00001'), right(u.unit_code, 1)::smallint, u.unit_id, 0 FROM wip.units u WHERE u.unit_code LIKE 'CELL-0000000_';
        INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at)
        VALUES ('SYS-T-Fill-P', 'TrackOut', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'test', 'system', 0);
        INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, reverses_txn_no, factory_at)
        SELECT 'SYS-T-Reverse-P', 'Reversal', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'test', 'system', 'REV-ERR', txn_no, 0 FROM audit.txn_log WHERE txn_id = 'SYS-T-Fill-P';
        INSERT INTO wip.material_edges (parent_id, child_id, parent_rank, child_rank, txn_no, qty, occurred_at, reversed_txn_no)
        SELECT pu.unit_id, cu.unit_id, pu.unit_rank, cu.unit_rank, CASE WHEN v.reversed THEN (SELECT txn_no FROM audit.txn_log WHERE txn_id = 'SYS-T-Fill-P') END, 1, 0,
               CASE WHEN v.reversed THEN (SELECT txn_no FROM audit.txn_log WHERE txn_id = 'SYS-T-Reverse-P') END
        FROM (VALUES ('ML-NCM-01', 'SLURRY-P', false), ('SLURRY-P', 'MROLL-P', false), ('MROLL-P', 'SLIT-P', false), ('SLIT-P', 'COIL-P', false),
                     ('COIL-P', 'STACK-0000001', false), ('COIL-P', 'STACK-0000002', false), ('ML-SEPARATOR-01', 'STACK-0000001', false), ('ML-SEPARATOR-01', 'STACK-0000002', false),
                     ('STACK-0000001', 'CELL-00000001', false), ('STACK-0000002', 'CELL-00000002', false),
                     ('ML-ELECTROLYTE-03', 'CELL-00000001', false), ('ML-ELECTROLYTE-03', 'CELL-00000002', false), ('ML-ELECTROLYTE-02', 'CELL-00000001', true)) v(parent, child, reversed)
        JOIN wip.units pu ON pu.unit_code = v.parent JOIN wip.units cu ON cu.unit_code = v.child;
        """);

    /// <summary>
    /// A finished P18 run of LOT-P with each cell's discharge, and a finished P22 run with ACIR and K as the P22 Track-out stores them (values_extra). Cell 2's P22
    /// reading has no ACIR, so P23 withholds its grade (no_acir).
    /// </summary>
    static async Task MeasuredAtP18AndP22Async(Line1 p)
    {
        await using var c = await p.Db.OpenAsync();
        Task<long> Txn(string kind, long at) => c.ExecuteScalarAsync<long>("""
            INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at)
            VALUES ('SYS-T-' || @kind || '-P-' || @at, @kind, 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'test', 'system', @at) RETURNING txn_no
            """, new { kind, at });
        async Task<long> DoneRun(int op, string equipment, long at)
        {
            var run = await c.ExecuteScalarAsync<long>("""
                INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, qty_in, in_txn_no, track_in_at)
                SELECT (SELECT lot_id FROM wip.lots WHERE lot_code = 'LOT-P'), @op, (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = @equipment),
                       (SELECT recipe_id FROM mdm.recipes WHERE op_id = @op AND valid_to IS NULL), 2, @txn, @at
                RETURNING run_id
                """, new { op = (short)op, equipment, at, txn = await Txn("TrackIn", at) });
            await c.ExecuteAsync("UPDATE wip.step_results SET run_state = 'R', started_at = @at, start_txn_no = @t WHERE run_id = @run", new { run, at = at + 1, t = await Txn("Start", at + 1) });
            await c.ExecuteAsync("UPDATE wip.step_results SET run_state = 'D', track_out_at = @at, qty_good = 2, qty_ng = 0, out_txn_no = @t WHERE run_id = @run",
                new { run, at = at + 10, t = await Txn("TrackOut", at + 10) });
            return run;
        }
        var run18 = await DoneRun(18, "RACK-02", 50);
        await c.ExecuteAsync("""
            INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num)
            SELECT 60, @run, u.unit_id, 18, 'OK', v.ah FROM (VALUES ('CELL-00000001', 80.5), ('CELL-00000002', 79.2)) v(code, ah) JOIN wip.units u ON u.unit_code = v.code
            """, new { run = run18 });
        var run22 = await DoneRun(22, "OCV-1", 70);
        await c.ExecuteAsync("""
            INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num, values_extra)
            SELECT 80, @run, u.unit_id, 22, 'OK', 3.477, v.extra::jsonb FROM (VALUES ('CELL-00000001', '{"acir_mohm": 0.5, "k_value": 0.4}'), ('CELL-00000002', '{"k_value": 0.4}')) v(code, extra)
            JOIN wip.units u ON u.unit_code = v.code
            """, new { run = run22 });
    }

    /// <summary>The API over the line's database: MES on vgf_app, the passport on vgf_readonly, line 1's configuration (factoryEpochDate 2026-11-07, shift start 07:00).</summary>
    static WebApplicationFactory<Program> Api(Line1 p) => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("ConnectionStrings:Plant", ApiHarness.AppConnection(p.Db));
        b.UseSetting("ConnectionStrings:Readonly", p.Db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly"));
        b.UseSetting("QTimeWatch:IntervalSeconds", "0");
        b.UseSetting("Wms:Dock:Enabled", "false");
    });

    static async Task<CellPassport> PassportAsync(HttpClient client, string cell)
    {
        var response = await client.GetAsync($"/api/v1/cells/{cell}/passport", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CellPassport>(Web, Ct))!;
    }

    [Fact]
    public async Task Passport_of_a_shipped_cell_has_capacity_acir_grade_and_lots()
    {
        await using var p = await Line1.CreateAsync();
        await CellTrayWithGenealogyAsync(p);
        await MeasuredAtP18AndP22Async(p);
        // P23 grades cell 1 (80.5 Ah, 0.5 mOhm, K 0.4: bin A of the seed) and withholds cell 2's grade (no ACIR); the crane stores the tray, P24 ages it, it ships
        await p.RunAsync("FIN-1", "LOT-P", 23, 100, 2, cells: Line1.Cells(23, Line1.All(2)));
        var (_, slot) = await p.MoveAsync(Logistics.W1, "T-00001", "FIN-1-PORT", 120);
        await p.InOkAsync("WH-1", "LOT-P", 24, 130, slot: int.Parse(slot["WH-".Length..]));
        await p.StartOkAsync("WH-1", "LOT-P", 24, 131);
        await p.OutOkAsync(p.Out("WH-1", "LOT-P", 24, 1300, 2));
        Assert.Equal(("T-00001", "DOCK-1"), await p.MoveAsync(Logistics.W1, null, "WH-1", 2000));

        await using var api = Api(p);
        using var client = api.CreateClient();
        var a = await PassportAsync(client, "CELL-00000001");
        Assert.Equal(("CELL-00000001", "VGF-1", "line1"), (a.Cell, a.Plant, a.Line));
        Assert.Equal((3600L, "2026-11"), (a.MadeAt, a.MadeMonth));
        Assert.Equal((80.5, 0.5), (a.CapacityAh, a.AcirMohm));
        Assert.Equal(("OK", "A", (string?)null), (a.FinalInspection, a.Grade, a.GradeWithheld));
        Assert.Equal((true, "SHP-LOT-P"), (a.Shipped, a.ShipmentCode));
        // every material lot the genealogy reaches, once each, by material; the reversed electrolyte edge is not genealogy any more
        Assert.Equal([("ELECTROLYTE", "ML-ELECTROLYTE-03"), ("NCM", "ML-NCM-01"), ("SEPARATOR", "ML-SEPARATOR-01")], a.MaterialLots.Select(m => (m.Material, m.LotCode)));
        // the package says where each value comes from
        foreach (var key in new[] { "madeAt", "madeMonth", "capacityAh", "acirMohm", "grade", "shipped", "materialLots", "plant" })
            Assert.True(a.Sources.ContainsKey(key), key);
        Assert.Contains("P18", a.Sources["capacityAh"]);
        Assert.Contains("P22", a.Sources["acirMohm"]);
        Assert.Contains("P23", a.Sources["grade"]);

        // a withheld grade is not a grade: null, and the reason beside it
        var b = await PassportAsync(client, "CELL-00000002");
        Assert.Equal((79.2, (double?)null), (b.CapacityAh, b.AcirMohm));
        Assert.Equal(("OK", (string?)null, "no_acir"), (b.FinalInspection, b.Grade, b.GradeWithheld));
        Assert.True(b.Shipped);
    }

    [Fact]
    public async Task Passport_of_unknown_cell_is_404()
    {
        await using var p = await Line1.CreateAsync();
        await using var api = Api(p);
        using var client = api.CreateClient();
        var missing = await client.GetAsync("/api/v1/cells/CELL-99999999/passport", Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var said = await missing.Content.ReadAsStringAsync(Ct);
        Assert.Contains("CELL-99999999", said);
        Assert.Contains("없습니다", said);
        // a stack, a material lot or anything not shaped like a cell code is refused before any query; no answer names a server path
        foreach (var bad in new[] { "STACK-0000001", "ML-NCM-01", "CELL-1", "cell-00000001", "CELL-000000001", "CELL-0000000A", "CELL-00000001%20", "CELL-00000001%0A", "..%2F..%2Fetc" })
        {
            var r = await client.GetAsync($"/api/v1/cells/{bad}/passport", Ct);
            Assert.True(r.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound, bad);
            var text = await r.Content.ReadAsStringAsync(Ct);
            Assert.DoesNotContain("/Users/", text);
            Assert.DoesNotContain("Exception", text);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/cells/CELL-00000001%0A/passport", Ct)).StatusCode); // a trailing newline: \z, not $
        var malformed = await client.GetAsync("/api/v1/cells/CELL-1/passport", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Contains("CELL-", await malformed.Content.ReadAsStringAsync(Ct));
        // a real unit that is not a cell (rank 1) is not a cell: 400 by its shape, never a passport
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/cells/ML-NCM-01/passport", Ct)).StatusCode);
    }

    [Fact]
    public async Task Passport_before_final_inspection_has_null_grade()
    {
        await using var p = await Line1.CreateAsync();
        await CellTrayWithGenealogyAsync(p);
        await MeasuredAtP18AndP22Async(p);
        await using var api = Api(p);
        using var client = api.CreateClient();
        // measured at P18 and P22, not yet at P23: the values it has, no grade, no withholding reason (nothing was graded yet), not shipped
        var a = await PassportAsync(client, "CELL-00000001");
        Assert.Equal((80.5, 0.5), (a.CapacityAh, a.AcirMohm));
        Assert.Equal(((string?)null, (string?)null, (string?)null), (a.FinalInspection, a.Grade, a.GradeWithheld));
        Assert.Equal((false, (string?)null), (a.Shipped, a.ShipmentCode));
        Assert.Equal(3, a.MaterialLots.Count);
    }

    [Fact]
    public void Made_month_uses_the_factory_epoch()
    {
        var line = LineConfig.Load(Line1.RepoFile("config", "line1.json"));
        Assert.Equal(new DateOnly(2026, 11, 7), line.FactoryEpochDate);
        Assert.Equal(7 * 3600, line.ShiftStartClockS);
        Assert.Equal("2026-11", line.MonthOf(0));               // factory second 0 is 2026-11-07 07:00
        Assert.Equal("2026-11", line.MonthOf(24 * 86400 - 7 * 3600 - 1)); // 2026-11-30 23:59:59
        Assert.Equal("2026-12", line.MonthOf(24 * 86400 - 7 * 3600));     // 2026-12-01 00:00
        Assert.Equal("2026-11", LineConfig.Default.MonthOf(0));
    }

    /// <summary>The package is read on ConnectionStrings:Readonly only: with that connection pointed at a role that does not exist, the read fails while MES (Plant) still works.</summary>
    [Fact]
    public async Task Passport_reads_on_the_read_only_connection()
    {
        await using var p = await Line1.CreateAsync();
        await CellTrayWithGenealogyAsync(p);
        await using var api = Api(p).WithWebHostBuilder(b =>
            b.UseSetting("ConnectionStrings:Readonly", p.Db.ConnectionString.Replace("Username=provingline", "Username=vgf_no_such_role")));
        using var client = api.CreateClient();
        HttpStatusCode? status = null;
        try { status = (await client.GetAsync("/api/v1/cells/CELL-00000001/passport", Ct)).StatusCode; }
        catch (PostgresException) { } // the test host passes the unhandled failure through
        Assert.NotEqual(HttpStatusCode.OK, status);
        // the same cell through a correct read-only connection answers
        await using var good = Api(p);
        using var ok = good.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await ok.GetAsync("/api/v1/cells/CELL-00000001/passport", Ct)).StatusCode);
    }
}
