using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Plant.Api.Ops;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>
/// P2 Task 5 (report item 16): formation charge curves live outside PostgreSQL as gzip CSV files, one per cell, at {root}/{equipment}/{seq:D6}/{pos:D2}.csv.gz,
/// named by IDs alone. MES links them in wip.cell_results.curve_uri (curve://{equipment}/{seq:D6}/{pos:D2}, no root in it) when the P15 Track-out's Summary says
/// every curve of the Track-out was written (curve_count); the operations API reads them (GET /api/v1/ops/curves) under its own Curves:Root.
/// </summary>
public class CurveTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static string NewFolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vgf-curve-api-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>A gzip CSV of n points as FactorySim writes it: the header, then t_s, v, i_a, t_c per line.</summary>
    static void WriteCurve(string root, string equipment, long seq, int pos, int n)
    {
        var path = Path.Combine(root, CurveFiles.RelativePath(equipment, seq, pos));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var gz = new GZipStream(File.Create(path), CompressionLevel.Optimal);
        using var w = new StreamWriter(gz, new UTF8Encoding(false));
        w.Write(CurveFiles.Header + "\n");
        for (var k = 0; k < n; k++)
            w.Write(string.Create(CultureInfo.InvariantCulture, $"{k * 10.0:F1},{3.5 + k * 0.0002:F4},{16.0:F3},{25.0 + k * 0.0005:F2}\n"));
    }

    [Fact]
    public void Uri_and_path_follow_one_rule_and_refuse_anything_else()
    {
        Assert.Equal("curve://RACK-05/000123/07", CurveFiles.Uri("RACK-05", 123, 7));
        Assert.Equal(Path.Combine("RACK-05", "000123", "07.csv.gz"), CurveFiles.RelativePath("RACK-05", 123, 7));
        Assert.True(CurveFiles.TryParse("curve://RACK-05/000123/07", out var id));
        Assert.Equal(("RACK-05", 123L, 7), (id.Equipment, id.Seq, id.Pos));
        Assert.Equal(Path.Combine(Path.GetFullPath("/tmp/c"), "RACK-05", "000123", "07.csv.gz"), CurveFiles.PathOf("/tmp/c", id));
        Assert.True(CurveFiles.TryParse("curve://RACK-05/1234567/24", out var big));                          // a seq past six digits keeps its digits
        Assert.Equal(1234567, big.Seq);
        foreach (var bad in new[] { null, "", "curve://RACK-05/123/07", "curve://RACK-05/000123/7", "curve://../000123/07", "curve://RACK-05/000123/07/../../x",
                     "curve://rack-05/000123/07", "curve://RACK.05/000123/07", "file:///etc/passwd", "curve://RACK-05/000123/00", "curve:/RACK-05/000123/07",
                     "curve://RACK-05/000123/07 ", "curve://RACK-05/0001234567890123/07" })
            Assert.False(CurveFiles.TryParse(bad, out _), bad);
        Assert.Throws<ArgumentException>(() => CurveFiles.Uri("../x", 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => CurveFiles.Uri("RACK-05", 1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => CurveFiles.Uri("RACK-05", -1, 1));
        // MES's way (carry note C10): a name the rule refuses is no link, never an exception in the Track-out
        Assert.True(CurveFiles.TryUri("RACK-05", 123, 7, out var ok));
        Assert.Equal("curve://RACK-05/000123/07", ok);
        foreach (var (eq, seq, pos) in new[] { ("../x", 1L, 1), ("rack-05", 1L, 1), ("RACK-05", -1L, 1), ("RACK-05", 1_000_000_000_000L, 1), ("RACK-05", 1L, 0), ("RACK-05", 1L, 100) })
        {
            Assert.False(CurveFiles.TryUri(eq, seq, pos, out var none), $"{eq} {seq} {pos}");
            Assert.Null(none);
        }
    }

    /// <summary>
    /// A file the reader cannot handle safely (carry note C12): a line longer than any curve line, or more text than a curve can hold once unzipped (a gzip bomb), is
    /// 422 without reading on; a file the API may not read is 404 with a sentence. No answer names the server's root folder.
    /// </summary>
    [Fact, System.Runtime.Versioning.UnsupportedOSPlatform("windows")] // an unreadable file by Unix mode; the project runs on macOS and Linux
    public async Task Curve_api_caps_lines_and_size_and_hides_the_root()
    {
        var root = NewFolder();
        try
        {
            void Raw(int pos, Action<StreamWriter> body)
            {
                var path = Path.Combine(root, CurveFiles.RelativePath("RACK-05", 1, pos));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var gz = new GZipStream(File.Create(path), CompressionLevel.Optimal);
                using var w = new StreamWriter(gz, new UTF8Encoding(false));
                body(w);
            }
            Raw(1, w => { w.Write(CurveFiles.Header + "\n"); w.Write(new string('1', CurveReader.MaxLineChars + 1)); w.Write('\n'); });
            Raw(2, w => { w.Write(CurveFiles.Header + "\n"); for (var k = 0; k < CurveReader.MaxBytes / 1000 + 10; k++) w.Write(new string(' ', 1000)); }); // one line, no end
            WriteCurve(root, "RACK-05", 1, 3, 5);
            File.SetUnixFileMode(Path.Combine(root, CurveFiles.RelativePath("RACK-05", 1, 3)), UnixFileMode.None);
            await using var h = await ApiHarness.CreateAsync(services: s => s.Configure<CurveOptions>(o => o.Root = root));
            async Task<(HttpStatusCode, string)> Get(string uri)
            {
                var a = await h.Client.GetAsync("/api/v1/ops/curves?uri=" + Uri.EscapeDataString(uri), Ct);
                return (a.StatusCode, await a.Content.ReadAsStringAsync(Ct));
            }
            var (longLine, longText) = await Get("curve://RACK-05/000001/01");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, longLine);
            Assert.Contains("2번째 줄", longText);
            var (bomb, bombText) = await Get("curve://RACK-05/000001/02");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, bomb);
            Assert.Contains("MB", bombText);
            var (locked, lockedText) = await Get("curve://RACK-05/000001/03");
            Assert.Equal(HttpStatusCode.NotFound, locked);
            Assert.Contains("curve://RACK-05/000001/03", lockedText);
            var (missing, missingText) = await Get("curve://RACK-05/000001/09");
            Assert.Equal(HttpStatusCode.NotFound, missing);
            foreach (var text in new[] { longText, bombText, lockedText, missingText })
                Assert.DoesNotContain(Path.GetFileName(root), text);
        }
        finally
        {
            foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories)) File.SetUnixFileMode(f, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// MES side: a P15 Track-out whose Summary slot 1 says curve_count = the readings it sent gets curve_uri on every reading, from its own equipment, seq and
    /// position; curve_count stored as a record (no spec row, OK). curve_count 0 (a write failed) or a count that does not match the readings: no uri at all.
    /// </summary>
    [Fact]
    public async Task Track_out_links_curves_only_when_all_were_written()
    {
        await using var p = await Line1.CreateAsync();
        var cases = new[] { ("LOT-K1", "T-00001", 24.0, true), ("LOT-K2", "T-00002", 0.0, false), ("LOT-K3", "T-00003", 23.0, false) };
        var slot = 1;
        foreach (var (lot, tray, count, linked) in cases)
        {
            await p.TrayLotAt(lot, tray, 15, 24);
            await p.InOkAsync("RACK-01", lot, 15, 100 * slot, slot: slot);
            await p.StartOkAsync("RACK-01", lot, 15, 100 * slot + 1);
            var r = p.Out("RACK-01", lot, 15, 43300 + slot, 24, cells: Line1.Cells(15, Line1.All())) with { Summary = [new("curve_count", count)] };
            await p.OutOkAsync(r);
            var uris = await p.Rows<(string Code, string? Uri)>("""
                SELECT u.unit_code, r.curve_uri FROM wip.cell_results r JOIN wip.units u USING (unit_id) JOIN wip.lots l ON u.unit_code LIKE l.lot_code || '-C%'
                WHERE r.op_id = 15 AND l.lot_code = @lot ORDER BY substr(u.unit_code, length(@lot) + 3)::int
                """, new { lot });
            Assert.Equal(24, uris.Count);
            if (linked) Assert.Equal(Line1.All().Select(pos => CurveFiles.Uri("RACK-01", r.Seq, pos)), uris.Select(x => x.Uri));
            else Assert.All(uris, x => Assert.Null(x.Uri));
            Assert.Equal($"{count.ToString(CultureInfo.InvariantCulture)}|OK|", await p.Sql<string>("""
                SELECT m.value_num || '|' || m.result || '|' || coalesce(m.spec_limit_id::text, '') FROM qual.run_measurements m JOIN wip.step_results s USING (run_id)
                JOIN wip.lots l USING (lot_id) WHERE l.lot_code = @lot AND m.characteristic = 'curve_count'
                """, new { lot }));
            slot++;
        }
        Assert.Equal(0, await p.Sql<long>("SELECT violations FROM ops.run_invariants() WHERE invariant_id = 'INV-M7'"));
    }

    /// <summary>
    /// GET /api/v1/ops/curves: a file under Curves:Root comes back as points (at most 2,000, evenly thinned, the first and last kept); a well-formed uri without a
    /// file is 404 with a sentence; a malformed one (a path, another scheme) is 400 and never touches the disk; with no root set (the default) every uri is 404.
    /// </summary>
    [Fact]
    public async Task Curve_api_returns_points_or_404()
    {
        var root = NewFolder();
        try
        {
            WriteCurve(root, "RACK-05", 123, 7, 2_500);
            WriteCurve(root, "RACK-05", 123, 8, 5);
            await using var h = await ApiHarness.CreateAsync(services: s => s.Configure<CurveOptions>(o => o.Root = root));
            var big = await h.Client.GetFromJsonAsync<CurveAnswer>("/api/v1/ops/curves?uri=" + Uri.EscapeDataString("curve://RACK-05/000123/07"), Ct);
            Assert.Equal(("curve://RACK-05/000123/07", 2_500), (big!.Uri, big.Total));
            Assert.Equal(CurveEndpoints.MaxPoints, big.Points.Count);
            Assert.Equal((0.0, 3.5), (big.Points[0].T, big.Points[0].V));
            Assert.Equal(24_990.0, big.Points[^1].T);
            Assert.All(big.Points.Zip(big.Points.Skip(1)), x => Assert.True(x.Second.T > x.First.T));
            var small = await h.Client.GetFromJsonAsync<CurveAnswer>("/api/v1/ops/curves?uri=" + Uri.EscapeDataString("curve://RACK-05/000123/08"), Ct);
            Assert.Equal(5, small!.Points.Count);
            Assert.Equal(new CurvePointDto(40.0, 3.5008, 16.0, 25.0), small.Points[^1]);

            var missing = await h.Client.GetAsync("/api/v1/ops/curves?uri=" + Uri.EscapeDataString("curve://RACK-05/000123/09"), Ct);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Contains("curve://RACK-05/000123/09", await missing.Content.ReadAsStringAsync(Ct));
            foreach (var bad in new[] { "", "curve://../000123/07", "file:///etc/passwd", "curve://RACK-05/000123/07/../../../etc" })
                Assert.Equal(HttpStatusCode.BadRequest, (await h.Client.GetAsync("/api/v1/ops/curves?uri=" + Uri.EscapeDataString(bad), Ct)).StatusCode);
        }
        finally { Directory.Delete(root, true); }

        await using var off = await ApiHarness.CreateAsync();
        var none = await off.Client.GetAsync("/api/v1/ops/curves?uri=" + Uri.EscapeDataString("curve://RACK-05/000123/07"), Ct);
        Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
        Assert.Contains("Curves:Root", await none.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>
    /// The trace page's P15 cell-value line carries the reading's curve_uri, and CurveAvailable is true only when the file is there now: a curve deleted later
    /// (or a root set elsewhere) leaves the line, and its value, as it was, without a link.
    /// </summary>
    [Fact]
    public async Task Trace_offers_the_curve_only_when_its_file_exists()
    {
        var root = NewFolder();
        try
        {
            await using var h = await ApiHarness.CreateAsync(services: s => s.Configure<CurveOptions>(o => o.Root = root));
            await using (var c = await h.Db.OpenAsync())
                await c.ExecuteAsync("""
                    INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id)
                    SELECT 'R-15', 1, 15, effective_at, change_request_id FROM mdm.master_change_requests WHERE object_type = 'seed';
                    INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES ('CELL-0000001', 7, 0), ('CELL-0000002', 7, 0);
                    WITH t AS (INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at)
                               VALUES ('SYS-CURVE-1', 'TrackIn', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'test', 'system', 0) RETURNING txn_no),
                         r AS (INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, qty_in, in_txn_no, track_in_at)
                               SELECT (SELECT lot_id FROM wip.lots WHERE lot_code = 'L-001'), 15, (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = 'STK-3'),
                                      (SELECT recipe_id FROM mdm.recipes WHERE recipe_code = 'R-15'), 2, txn_no, 10 FROM t RETURNING run_id)
                    INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num, curve_uri)
                    SELECT 20, r.run_id, u.unit_id, 15, 'OK', 92.0, 'curve://STK-3/000002/0' || substr(u.unit_code, 12) FROM r, wip.units u WHERE u.unit_code LIKE 'CELL-000000_'
                    """);
            WriteCurve(root, "STK-3", 2, 1, 5);
            using var factory = h.Factory.WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Readonly", h.Db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly")));
            using var client = factory.CreateClient();
            foreach (var (cell, available) in new[] { ("CELL-0000001", true), ("CELL-0000002", false) })
            {
                var a = await client.GetFromJsonAsync<TraceAnswer>($"/api/v1/ops/trace?cell={cell}", Ct);
                var line = Assert.Single(a!.Measures, m => m.OpCode == "P15");
                Assert.Equal(CurveFiles.Uri("STK-3", 2, int.Parse(cell[^1..], CultureInfo.InvariantCulture)), line.CurveUri);
                Assert.Equal(available, line.CurveAvailable);
                Assert.Equal(92.0, line.Value);
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
