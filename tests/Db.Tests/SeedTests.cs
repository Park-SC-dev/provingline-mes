using System.Text.Json;
using Dapper;
using Npgsql;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace Db.Tests;

/// <summary>
/// Task 4: the line 1 seed (db/seed/line1.sql, its test-only small variant line1-ci.sql) and config/line1.json (J3, J20, J25, J30, J36, J38, J40).
/// The seed is plain SQL for the database and the config is the same line for FactorySim, Gateway and Plant.Api; these tests keep the two from drifting apart.
/// </summary>
public sealed class SeedTests
{
    static string Root { get; } = FindRoot();

    static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "config", "line1.json")) || Directory.Exists(Path.Combine(d.FullName, "db", "seed"))) return d.FullName;
        throw new DirectoryNotFoundException("저장소 루트(db/seed)를 찾지 못했습니다.");
    }

    static JsonElement Config(string name) => JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "config", name + ".json"))).RootElement;
    static string SeedPath(string name) => Path.Combine(Root, "db", "seed", name + ".sql");

    static async Task<TestDb> SeededAsync(string seed = "line1")
    {
        var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync(File.ReadAllText(SeedPath(seed)));
        return db;
    }

    static double Phi(double z) => 0.5 * (1 + Erf(z / Math.Sqrt(2)));

    // Abramowitz and Stegun 7.1.26, absolute error below 1.5e-7: enough for a tolerance of 1e-3.
    static double Erf(double x)
    {
        var sign = Math.Sign(x); x = Math.Abs(x);
        var t = 1 / (1 + 0.3275911 * x);
        var y = 1 - (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * Math.Exp(-x * x);
        return sign * y;
    }

    [Fact]
    public async Task Seed_counts_match_factory_visual()
    {
        await using var db = await SeededAsync();
        await using var c = await db.OpenAsync();
        Task<long> N(string sql) => c.ExecuteScalarAsync<long>(sql);

        Assert.Equal(540, await N("SELECT count(*) FROM mcs.locations WHERE location_code LIKE 'PRE-%'"));                       // P13: 510 needed at 36 h + about 6 %
        Assert.Equal(336, await N("SELECT count(*) FROM mcs.locations WHERE location_kind = 'rack_position'"));                  // 12 racks x 28
        Assert.Equal(336, await N("SELECT count(*) FROM mcs.locations WHERE location_code LIKE 'RACK-__-P__'"));
        Assert.Equal(360, await N("SELECT count(*) FROM mcs.locations WHERE location_code LIKE 'HT-%'"));                        // P16
        Assert.Equal(2880, await N("SELECT count(*) FROM mcs.locations WHERE location_code LIKE 'RT-%'"));                       // P21
        Assert.Equal(80, await N("SELECT count(*) FROM mcs.locations WHERE location_code LIKE 'REST-%'"));                       // rest
        Assert.Equal(360, await N("SELECT count(*) FROM mcs.locations WHERE location_kind = 'warehouse_slot'"));                 // P24
        Assert.Equal(22, await N("SELECT count(*) FROM mcs.locations WHERE location_kind = 'equipment_port'"));                  // J20 (DEG-4: Task 11 ruling b)
        Assert.Equal(1, await N("SELECT count(*) FROM mcs.locations WHERE location_kind = 'port'"));                             // DOCK-1
        Assert.Equal(1, await N("SELECT count(*) FROM mcs.locations WHERE location_code = 'DOCK-1' AND location_kind = 'port'"));
        Assert.Equal(4579 + 57, await N("SELECT count(*) FROM mcs.locations"));                       // + WMS: 40 raw, 10 inspection wait, 5 quarantine, 2 line side (0026)
        Assert.Equal(0, await N("SELECT count(*) FROM mcs.locations WHERE location_kind = 'equipment_port' AND (equipment_id IS NULL OR location_code <> (SELECT equipment_code FROM mdm.equipment e WHERE e.equipment_id = locations.equipment_id) || '-PORT')"));

        Assert.Equal(59, await N("SELECT count(*) FROM mdm.equipment"));                                                          // J30 + DEG-4 (Task 11 ruling b)
        Assert.Equal(59, await N("SELECT count(*) FROM eqp.equipment_states WHERE status = 'standby' AND comm_status = 'online'"));
        // 55 machines do the equipment handshake: every machine except the four tanks (P02 has no Track-in).
        Assert.Equal(55, await N("SELECT count(*) FROM mdm.equipment e WHERE NOT EXISTS (SELECT 1 FROM mdm.equipment_capabilities k WHERE k.equipment_id = e.equipment_id AND k.op_id = 2)"));
        Assert.Equal(4, await N("SELECT count(*) FROM mdm.equipment WHERE equipment_code LIKE 'TANK-%'"));
        Assert.Equal(3, await N("SELECT count(*) FROM mdm.equipment WHERE equipment_code LIKE 'CRN-%'"));
        Assert.DoesNotContain("WH-CRANE-1", await c.QueryAsync<string>("SELECT equipment_code FROM mdm.equipment"));

        // slot counts equal the locations each long bundle owns
        Assert.Equal(0, await N("SELECT count(*) FROM mdm.equipment e JOIN (SELECT equipment_id, count(*) n FROM mcs.locations WHERE location_kind IN ('aging_position','rack_position','warehouse_slot') GROUP BY 1) l USING (equipment_id) WHERE e.slot_count <> l.n"));

        Assert.Equal(25, await N("SELECT count(*) FROM mdm.route_steps WHERE route_id = 1 AND step_no = op_id"));                 // one step per operation
        Assert.Equal(25, await N("SELECT count(*) FROM mdm.recipes WHERE version = 1 AND valid_to IS NULL"));
        Assert.Equal(4, await N("SELECT count(*) FROM mdm.boms"));                                                                 // J25: P08, P10, P11, P12
        Assert.Equal(new[] { 8, 10, 11, 12 }, (await c.QueryAsync<int>("SELECT op_id FROM mdm.boms ORDER BY 1")).ToArray());
        Assert.Equal(4400, await N("SELECT count(*) FROM wip.carriers WHERE carrier_code ~ '^T-0[0-4][0-9]{3}$' AND carrier_code <= 'T-04400'"));
        Assert.Equal("T-00001", await c.ExecuteScalarAsync<string>("SELECT min(carrier_code) FROM wip.carriers"));
        Assert.Equal("T-04400", await c.ExecuteScalarAsync<string>("SELECT max(carrier_code) FROM wip.carriers"));
        Assert.Equal(3, await N("SELECT count(*) FROM inv.outbound_orders WHERE status = 'open'"));
        Assert.Equal(12, await N("SELECT count(*) FROM mdm.materials"));
        Assert.Equal(39 * 3, await N("SELECT count(*) FROM eqp.pm_schedules"));                                                    // J41 population, 30 factory days
        Assert.Equal(0, await N("SELECT count(*) FROM wip.lots"));                                                                  // lots come from the run, not the seed
    }

    [Theory]
    [InlineData("line1", 1)]
    [InlineData("line1-ci", 100)]
    public async Task Route_has_six_wait_windows(string seed, int divisor)
    {
        await using var db = await SeededAsync(seed);
        await using var c = await db.OpenAsync();
        // process-units chapter 5: checked operation, wait measured from, minimum s, maximum s (P25 has no maximum)
        (int Op, int From, int Min, int? Max)[] expected =
        [
            (3, 2, 7200, 43200), (14, 12, 129600, 259200), (17, 15, 86400, 259200), // P14 after P12: pre-aging 36 h minimum
            (20, 19, 14400, 86400), (22, 20, 604800, 691200), (25, 23, 86400, null),
        ];
        var rows = (await c.QueryAsync<(int Op, int From, int Min, int? Max)>(
            "SELECT op_id, wait_from_op_id, min_wait_s, max_wait_s FROM mdm.route_steps WHERE route_id = 1 AND wait_from_op_id IS NOT NULL ORDER BY op_id")).ToArray();
        Assert.Equal(expected.Select(e => (e.Op, e.From, e.Min / divisor, e.Max / divisor)).ToArray(), rows.Select(r => (r.Op, r.From, r.Min, r.Max)).ToArray());
        Assert.Equal(25, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM mdm.route_steps WHERE route_id = 1"));
        // the six checked operations are P03, P14, P17, P20, P22, P25 and no other step carries a window
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM mdm.route_steps WHERE wait_from_op_id IS NULL AND (min_wait_s IS NOT NULL OR max_wait_s IS NOT NULL)"));
    }

    [Fact]
    public async Task Ci_variant_differs_from_line1_only_in_the_wait_seconds()
    {
        var a = File.ReadAllLines(SeedPath("line1"));
        var b = File.ReadAllLines(SeedPath("line1-ci")).Skip(1).ToArray();   // line 1 of the generated file is its own header
        Assert.StartsWith("-- line1-ci.sql: generated", File.ReadAllLines(SeedPath("line1-ci"))[0]);
        Assert.Equal(a.Length, b.Length);
        var diff = a.Zip(b).Select((p, i) => (p.First, p.Second, i)).Where(p => p.First != p.Second).ToList();
        // six wait rows, and the two lines of 7-day material lot counts that CI replaces with its 16-day ones (WMS plan D4, scripts/gen-ci-variants.py)
        Assert.Equal(6 + 2, diff.Count);
        Assert.All(diff, d => Assert.Matches(@"^\s+(\(\d+, \d+, \d+, (NULL::integer|\d+)\),?|\('[A-Z-]+',\d+\),.*)$", d.First));

        var one = Config("line1"); var ci = Config("line1-ci");
        Assert.Equal("line1-ci", ci.GetProperty("scenario").GetString());
        foreach (var name in new[] { "equipment", "measure", "alarms", "tools", "cranes", "locations", "release", "shiftStartClock" })
            Assert.Equal(one.GetProperty(name).GetRawText(), ci.GetProperty(name).GetRawText());
        // material lots: the same materials and sizes, CI keeps the 16-day lot counts (no supplier trucks) where line 1 seeds 7 days
        Assert.Equal(one.GetProperty("materialLots").EnumerateArray().Select(m => (m.GetProperty("material").GetString(), m.GetProperty("perCell").GetDouble(), m.GetProperty("lotQty").GetDouble(), m.GetProperty("shelfLifeDays").GetInt32())),
                     ci.GetProperty("materialLots").EnumerateArray().Select(m => (m.GetProperty("material").GetString(), m.GetProperty("perCell").GetDouble(), m.GetProperty("lotQty").GetDouble(), m.GetProperty("shelfLifeDays").GetInt32())));
        Assert.Equal([65, 38, 24, 24, 18, 48, 22, 25, 44, 29, 33, 58], ci.GetProperty("materialLots").EnumerateArray().Select(m => m.GetProperty("lots").GetInt32()).ToArray());
        var longOps = new HashSet<string> { "13", "14", "15", "16", "18", "19", "21", "24" };
        foreach (var p in one.GetProperty("processSeconds").EnumerateObject())
            Assert.Equal(longOps.Contains(p.Name) ? p.Value.GetInt32() / 100 : p.Value.GetInt32(), ci.GetProperty("processSeconds").GetProperty(p.Name).GetInt32());
        var w1 = one.GetProperty("routeWaits").EnumerateArray().ToArray(); var w2 = ci.GetProperty("routeWaits").EnumerateArray().ToArray();
        for (var i = 0; i < w1.Length; i++)
        {
            Assert.Equal(w1[i].GetProperty("minS").GetInt32() / 100, w2[i].GetProperty("minS").GetInt32());
            Assert.Equal(w1[i].GetProperty("maxS").ValueKind == JsonValueKind.Null ? (int?)null : w1[i].GetProperty("maxS").GetInt32() / 100,
                         w2[i].GetProperty("maxS").ValueKind == JsonValueKind.Null ? null : w2[i].GetProperty("maxS").GetInt32());
        }
    }

    /// <summary>
    /// P2 Task 8 (report item 17): pre-aging lasts 36 h on line 1, as its process time and as the P14 Track-in's minimum wait after P12 (129,600 s; maximum
    /// 72 h unchanged) [P US10794960B2 24–72 h, V LGES 1.5–3일]. line1-ci divides both by 100 (QTimeTests checks 1,296 s there, ruling G14).
    /// </summary>
    [Fact]
    public void Pre_aging_is_36_hours_on_line1()
    {
        var one = Config("line1");
        Assert.Equal(129_600, one.GetProperty("processSeconds").GetProperty("13").GetInt32());
        var p14 = one.GetProperty("routeWaits").EnumerateArray().Single(w => w.GetProperty("op").GetInt32() == 14);
        Assert.Equal((12, 129_600, 259_200), (p14.GetProperty("waitFromOp").GetInt32(), p14.GetProperty("minS").GetInt32(), p14.GetProperty("maxS").GetInt32()));
    }

    [Fact]
    public async Task Seed_matches_line_config()
    {
        var cfg = Config("line1");
        await using var db = await SeededAsync();
        await using var c = await db.OpenAsync();

        var dbEq = (await c.QueryAsync<(string Code, string Type, int Slots, string? Pole)>("SELECT equipment_code, equipment_type, slot_count, pole FROM mdm.equipment")).ToDictionary(r => r.Code);
        var cfgEq = cfg.GetProperty("equipment").EnumerateArray().ToList();
        Assert.Equal(cfgEq.Select(e => e.GetProperty("code").GetString()!).Order().ToArray(), dbEq.Keys.Order().ToArray());   // both directions
        var caps = (await c.QueryAsync<(string Code, int Op)>("SELECT e.equipment_code, k.op_id FROM mdm.equipment_capabilities k JOIN mdm.equipment e USING (equipment_id) WHERE k.valid_to IS NULL"))
            .GroupBy(r => r.Code).ToDictionary(g => g.Key, g => g.Select(r => r.Op).Order().ToArray());
        var chars = (await c.QueryAsync<string>("SELECT characteristic FROM mdm.characteristics")).ToHashSet();
        foreach (var e in cfgEq)
        {
            var code = e.GetProperty("code").GetString()!;
            var d = dbEq[code];
            Assert.Equal(e.GetProperty("type").GetString(), d.Type);
            Assert.Equal(e.GetProperty("slots").GetInt32(), d.Slots);
            Assert.Equal(e.GetProperty("pole").GetString(), d.Pole);
            Assert.Equal(e.GetProperty("ops").EnumerateArray().Select(x => x.GetInt32()).Order().ToArray(), caps.GetValueOrDefault(code, []));
            Assert.False(string.IsNullOrEmpty(e.GetProperty("area").GetString()));
            foreach (var s in e.GetProperty("scales").EnumerateArray())
            {
                Assert.Contains(s.GetProperty("characteristic").GetString()!, chars);
                Assert.True(s.GetProperty("scale").GetInt32() > 0);
                Assert.False(string.IsNullOrEmpty(s.GetProperty("unit").GetString()), $"{code} {s.GetProperty("characteristic").GetString()}: 태그 단위(unit)가 없습니다"); // J9: the tag unit is part of the scale
            }
        }
        // OCV is carried in volts with a x100,000 scale, 10 uV per count (P2 Task 3; J36 had x10,000)
        var ocv = cfgEq.First(e => e.GetProperty("code").GetString() == "OCV-1").GetProperty("scales").EnumerateArray().First(s => s.GetProperty("characteristic").GetString() == "ocv2_v");
        Assert.Equal(100000, ocv.GetProperty("scale").GetInt32());
        Assert.Equal("V", await c.ExecuteScalarAsync<string>("SELECT uom FROM mdm.characteristics WHERE characteristic = 'ocv2_v'"));
        // every OCV limit of the seed sits exactly on a step of that scale (HostAnswer refuses one that does not): ocv2_v 3.40/3.70 V -> 340,000/370,000 counts,
        // and the MES drop limit ocv_drop_v 0.0024 V -> 240 counts (arithmetic only: no PLC word carries it since 0015)
        var scale = ocv.GetProperty("scale").GetInt32();
        var ocvMap = PlcMap.Tray.WithScales(new Dictionary<string, (double, string)> { ["ocv1_v"] = (scale, "V"), ["ocv2_v"] = (scale, "V"), ["ocv_drop_v"] = (scale, "V") });
        var ocvLimits = (await c.QueryAsync<(string Ch, double X)>("SELECT s.characteristic, x FROM mdm.spec_limits s, LATERAL (VALUES (s.lsl), (s.usl)) v(x) WHERE s.characteristic IN ('ocv1_v', 'ocv2_v', 'ocv_drop_v') AND s.valid_to IS NULL AND x IS NOT NULL")).ToList();
        Assert.Equal(3, ocvLimits.Count);
        Assert.All(ocvLimits, l => Assert.Equal(l.X, PlcUnits.ToCanonical(PlcUnits.ToRaw(l.X, ocvMap.LimitEntry(l.Ch)), ocvMap.LimitEntry(l.Ch))));
        Assert.Equal([240L, 340_000L, 370_000L], ocvLimits.Select(l => PlcUnits.ToRaw(l.X, ocvMap.LimitEntry(l.Ch))).Order());

        // locations: the rule counts in the config are what the database holds
        foreach (var l in cfg.GetProperty("locations").EnumerateArray())
        {
            var n = await c.ExecuteScalarAsync<long>("SELECT count(*) FROM mcs.locations WHERE location_code LIKE @p AND location_kind = @k", new { p = l.GetProperty("pattern").GetString(), k = l.GetProperty("kind").GetString() });
            Assert.Equal(l.GetProperty("count").GetInt32(), n);
        }
        Assert.Equal(cfg.GetProperty("locations").EnumerateArray().Sum(l => l.GetProperty("count").GetInt32()), await c.ExecuteScalarAsync<long>("SELECT count(*) FROM mcs.locations"));

        // cranes (J40): three cranes in the equipment table, every serves entry is an equipment code or a location group
        var cranes = cfg.GetProperty("cranes").EnumerateArray().ToList();
        Assert.Equal(new[] { "CRN-A01", "CRN-A02", "CRN-W1" }, cranes.Select(x => x.GetProperty("code").GetString()!).Order().ToArray());
        foreach (var crane in cranes)
            foreach (var s in crane.GetProperty("serves").EnumerateArray().Select(x => x.GetString()!))
                Assert.True(dbEq.ContainsKey(s) || await c.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM mcs.locations WHERE location_code = @s OR location_code LIKE @s || '-%')", new { s }), $"{crane.GetProperty("code")} serves unknown {s}");
        Assert.All(new[] { "CRN-A01", "CRN-A02", "CRN-W1" }, code => Assert.Equal("logistics", dbEq[code].Type));

        // release interval, shifts, process times, alarms
        Assert.Equal(254, cfg.GetProperty("release").GetProperty("trayIntervalS").GetInt32());
        Assert.Equal(31765, cfg.GetProperty("release").GetProperty("batchIntervalS").GetInt32());
        Assert.Equal("07:00", cfg.GetProperty("shiftStartClock").GetString());
        Assert.Equal("A", await c.ExecuteScalarAsync<string>("SELECT ops.shift_of(0)"));      // factory second 0 = 07:00, A shift starts (J23)
        Assert.Equal("B", await c.ExecuteScalarAsync<string>("SELECT ops.shift_of(43200)"));
        var ps = cfg.GetProperty("processSeconds").EnumerateObject().ToDictionary(p => int.Parse(p.Name), p => p.Value.GetInt32());
        Assert.Equal(Enumerable.Range(1, 25), ps.Keys.Order());
        var alarmTypes = cfg.GetProperty("alarms").EnumerateArray().GroupBy(a => a.GetProperty("type").GetString()!).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(new[] { "batch", "logistics", "long", "roll", "single" }, alarmTypes.Keys.Order().ToArray());
        Assert.All(alarmTypes.Values, n => Assert.InRange(n, 8, 12));                                                           // process-units chapter 9: 8~12 per type
        Assert.All(cfg.GetProperty("alarms").EnumerateArray(), a => Assert.InRange(a.GetProperty("priority").GetInt32(), 1, 4));
        Assert.Equal(41, cfg.GetProperty("alarms").GetArrayLength());                                                       // 8 + 8 + 9 + 8 + 8 [가정]
    }

    static Dictionary<string, HashSet<string>> CraneServes() => Config("line1").GetProperty("cranes").EnumerateArray()
        .ToDictionary(c => c.GetProperty("code").GetString()!, c => c.GetProperty("serves").EnumerateArray().Select(x => x.GetString()!).ToHashSet());

    static IEnumerable<string> Numbered(string prefix, int n, string fmt = "0") => Enumerable.Range(1, n).Select(i => prefix + i.ToString(fmt));

    [Fact]
    public void Crane_zones_match_plan()
    {
        var serves = CraneServes();
        Assert.Equal(new[] { "CRN-A01", "CRN-A02", "CRN-W1" }, serves.Keys.Order().ToArray());
        Assert.Equal(Numbered("FILL-", 4).Concat(["AGE-PRE"]).Concat(Numbered("RACK-", 12, "00")).Concat(["AGE-HT"]).Concat(Numbered("DEG-", 4)).Concat(["REST"]).Concat(Numbered("OCV-", 2)).Order().ToArray(), serves["CRN-A01"].Order().ToArray());
        Assert.Equal(Numbered("OCV-", 2).Concat(["AGE-RT"]).Order().ToArray(), serves["CRN-A02"].Order().ToArray());
        Assert.Equal(Numbered("FIN-", 2).Concat(["WH-1", "DOCK-1"]).Order().ToArray(), serves["CRN-W1"].Order().ToArray());
        Assert.All(serves["CRN-A01"].Intersect(serves["CRN-A02"]), x => Assert.StartsWith("OCV-", x));        // only the OCV ports are shared
        Assert.Contains("both its pick and its put", Config("line1").GetProperty("cranesNote").GetString());
    }

    [Fact]
    public void Every_crane_move_has_exactly_one_crane()
    {
        var serves = CraneServes();
        // the crane hops of the line 1 route (J20, J40): a move belongs to a crane only when BOTH ends are in its serves
        var groups = new Dictionary<string, string[]>
        {
            ["FILL"] = Numbered("FILL-", 4).ToArray(), ["PRE"] = ["AGE-PRE"], ["RACK"] = Numbered("RACK-", 12, "00").ToArray(), ["HT"] = ["AGE-HT"],
            ["DEG"] = Numbered("DEG-", 3).ToArray(), ["REST"] = ["REST"], ["OCV"] = Numbered("OCV-", 2).ToArray(), ["RT"] = ["AGE-RT"],
            ["FIN"] = Numbered("FIN-", 2).ToArray(), ["WH"] = ["WH-1"], ["DOCK"] = ["DOCK-1"],
        };
        (string From, string To)[] hops = [("FILL", "PRE"), ("PRE", "RACK"), ("RACK", "HT"), ("HT", "DEG"), ("DEG", "RACK"), ("RACK", "REST"), ("REST", "OCV"),
                                           ("OCV", "RT"), ("RT", "OCV"), ("FIN", "WH"), ("WH", "DOCK")];
        foreach (var (from, to) in hops)
            foreach (var a in groups[from])
                foreach (var b in groups[to])
                {
                    var owners = serves.Where(c => c.Value.Contains(a) && c.Value.Contains(b)).Select(c => c.Key).ToArray();
                    Assert.True(owners.Length == 1, $"{from}->{to} ({a} -> {b}): {owners.Length} cranes ({string.Join(",", owners)})");
                }
    }

    [Fact]
    public async Task Spec_limits_match_measure_targets()
    {
        var cfg = Config("line1");
        await using var db = await SeededAsync();
        await using var c = await db.OpenAsync();
        var specs = (await c.QueryAsync<(int Op, string Ch, double? Lsl, double? Usl)>("SELECT op_id, characteristic, lsl, usl FROM mdm.spec_limits WHERE valid_to IS NULL")).ToDictionary(r => (r.Op, r.Ch));

        double total = 0; var judged = 0;
        // P15 end_v (0019): its sd (0.00422 V) is a few tag steps, so the 1 mV tag's rounding matters: a value is NG when it is written below 4.191, i.e. below
        // 4.1905 V. Elsewhere the step is far below the sd and the limit itself is used.
        static double LowerRoundingStep(int op, string ch) => op == 15 && ch == "end_v" ? 0.0005 : 0;
        // summary rows (area "summary") are judged by MES on the run, not per cell: checked after the loop
        static bool IsSummary(JsonElement m) => m.TryGetProperty("area", out var a) && a.GetString() == "summary";
        foreach (var m in cfg.GetProperty("measure").EnumerateArray().Where(m => !IsSummary(m)))
        {
            var op = m.GetProperty("op").GetInt32(); var ch = m.GetProperty("characteristic").GetString()!;
            var mean = m.GetProperty("mean").GetDouble(); var sd = m.GetProperty("sd").GetDouble();
            var side = m.GetProperty("side").GetString()!; var target = m.GetProperty("ngRate").GetDouble();
            var extra = m.TryGetProperty("slot", out var sl) && sl.GetInt32() > 0;
            // record-only operations (J25); extras record only, except P11's (0014), P15's end voltage and temperature (0019, whose charge is recorded only),
            // P10's post-weld height (0021, the weld window's second row) and P09's smallest overhang (0023, the X-ray head's row)
            if (op is 14 or 19 or 20 || (op == 15 ? ch is "charge_ah" or "coulombic_eff" : extra && op != 11 && !(op == 10 && ch == "post_height_mm") && !(op == 9 && ch == "overhang_min_um"))) Assert.Equal("none", side);
            else Assert.NotEqual("none", side);
            if (side == "none")
            {
                Assert.False(specs.ContainsKey((op, ch)), $"P{op:00} {ch} is record-only but has a spec");                      // P14, P19, P20: no NG
                Assert.Equal(0, target);
                continue;
            }
            judged++;
            if (op == 22)
            {                                                                                                                  // 0015: the tester judges the OCV2 range (about 0 NG), MES the tray-relative drop (the 0.2 %)
                Assert.Equal((3.40, 3.70), (specs[(22, ch)].Lsl!.Value, specs[(22, ch)].Usl!.Value));
                Assert.Equal(0.0024, specs[(22, "ocv_drop_v")].Usl);
                Assert.Equal((0d, "OCV_RANGE"), (target, m.GetProperty("reason").GetString()));                             // the tester's own range NG: about 0
                Assert.Equal((0.002, "OCV_NG"), (m.GetProperty("mesNgRate").GetDouble(), m.GetProperty("mesReason").GetString())); // MES's drop NG, kept apart
                total += target + m.GetProperty("mesNgRate").GetDouble();
                continue;
            }
            var s = specs[(op, ch)];
            Assert.Equal(side is "lower" or "both", s.Lsl.HasValue);
            Assert.Equal(side is "upper" or "both", s.Usl.HasValue);
            // kind "wear" (P10 weld_time_ms, 0021): the mean rises with the welder's uses since its PM, so the target is the new horn's (uses 0, the config mean)
            // kind "code" (P23 vis_ng_code, 0014): 0 is good, a code above usl 0 is NG, so the NG rate is the code rate itself
            var p = m.TryGetProperty("kind", out var kind) && kind.GetString() == "code"
                ? (s.Usl == 0 ? m.GetProperty("codeRate").GetDouble() : double.NaN)
                : (s.Lsl is { } lo ? Phi((lo - LowerRoundingStep(op, ch) - mean) / sd) : 0) + (s.Usl is { } hi ? 1 - Phi((hi - mean) / sd) : 0);
            Assert.True(Math.Abs(p - target) < 1e-3, $"P{op:00} {ch}: spec gives {p:P3}, target {target:P3}");
            Assert.False(string.IsNullOrEmpty(m.GetProperty("reason").GetString()));
            total += target;
        }
        Assert.Equal((-250d, 250d), (specs[(8, "align_mean_um")].Lsl!.Value, specs[(8, "align_mean_um")].Usl!.Value));              // P08 signed two-sided (0012)
        Assert.False(specs.ContainsKey((8, "align_max_abs_um")) || specs.ContainsKey((8, "sep_tension_n")));                         // recorded, never judged
        Assert.False(specs.ContainsKey((8, "stack_error_um")));
        Assert.Equal((200d, (double?)null), (specs[(9, "ir_mohm")].Lsl!.Value, specs[(9, "ir_mohm")].Usl));                                  // P09 insulation resistance, lower limit only (0013)
        Assert.False(specs.ContainsKey((9, "test_voltage_v")) || specs.ContainsKey((9, "leak_ua")) || specs.ContainsKey((9, "hipot_leak_ma")));  // recorded, never judged; the old leak limit is gone
        Assert.Equal((100d, (double?)null), (specs[(9, "overhang_min_um")].Lsl!.Value, specs[(9, "overhang_min_um")].Usl));                  // P09 X-ray head: smallest overhang from 100 um (0023), about 0 NG
        // P11 seals on three conditions (0014): temperature 185~195 degC carries the 0.5 %, pressure 0.5~1.0 MPa and time 2.5~3.5 s are 12 sd and more away
        Assert.Equal((185d, 195d), (specs[(11, "seal_temp_c")].Lsl!.Value, specs[(11, "seal_temp_c")].Usl!.Value));
        Assert.Equal((0.5, 1.0), (specs[(11, "seal_pressure_mpa")].Lsl!.Value, specs[(11, "seal_pressure_mpa")].Usl!.Value));
        Assert.Equal((2.5, 3.5), (specs[(11, "seal_time_s")].Lsl!.Value, specs[(11, "seal_time_s")].Usl!.Value));
        Assert.Equal(((double?)null, 0d), (specs[(23, "vis_ng_code")].Lsl, specs[(23, "vis_ng_code")].Usl!.Value));                 // P23 visual NG code: 0 is good
        Assert.False(specs.ContainsKey((23, "thickness_mm")) || specs.ContainsKey((23, "weight_g")));                                 // recorded: no public tolerance
        Assert.False(specs.ContainsKey((11, "seal_score")) || specs.ContainsKey((23, "final_score")));                                // the made-up scores are gone
        // P10 judges the weld window (0021): weld time above 441.2 ms (0.3 % at a new horn) and the post-weld height outside 1.10~1.30 mm (5 sd, about 0);
        // energy and amplitude are recorded, and the old weld resistance has no row (no public basis for an inline resistance measurement)
        Assert.Equal(((double?)null, 441.2), (specs[(10, "weld_time_ms")].Lsl, specs[(10, "weld_time_ms")].Usl!.Value));
        Assert.Equal((1.10, 1.30), (specs[(10, "post_height_mm")].Lsl!.Value, specs[(10, "post_height_mm")].Usl!.Value));
        Assert.False(specs.ContainsKey((10, "weld_mohm")) || specs.ContainsKey((10, "weld_energy_j")) || specs.ContainsKey((10, "amplitude_um")));
        // P12 fill 200 g +-1.545 (3.09 sd of 0.5 g, FILL_QTY 0.2 %); the weights and the vacuum are recorded. P17 keeps its weight-loss row; vacuum and seal recorded
        Assert.Equal((198.45, 201.55), (specs[(12, "fill_g")].Lsl!.Value, specs[(12, "fill_g")].Usl!.Value));
        Assert.False(specs.ContainsKey((12, "pre_weight_g")) || specs.ContainsKey((12, "post_weight_g")) || specs.ContainsKey((12, "vacuum_kpa")));
        Assert.Equal(((double?)null, 2.72), (specs[(17, "weight_loss_g")].Lsl, specs[(17, "weight_loss_g")].Usl!.Value));
        Assert.False(specs.ContainsKey((17, "vacuum_kpa")) || specs.ContainsKey((17, "seal2_temp_c")));
        Assert.Equal(15, judged);                                                                                                     // + P09's overhang row (0023), about 0 NG
        Assert.Equal(0.0431, total, 6);                                                                                               // 4.3% in series-free sum (J25), + P15's 0.01 % temperature row (0019)
        // P15 judges the formation step summary (0019): the end voltage from below on extra 1 (FORM_V_FAULT, 4.191 V = 4191 counts of the 1 mV tag on every rack),
        // the highest temperature from above on extra 2 (FORM_TEMP_HIGH, 28.0 degC); the charge and the coulombic efficiency are recorded, so no charge_ah row
        Assert.Equal((4.191, (double?)null), (specs[(15, "end_v")].Lsl!.Value, specs[(15, "end_v")].Usl));
        Assert.Equal(((double?)null, 28.0), (specs[(15, "max_temp_c")].Lsl, specs[(15, "max_temp_c")].Usl!.Value));
        Assert.False(specs.ContainsKey((15, "charge_ah")) || specs.ContainsKey((15, "coulombic_eff")));
        foreach (var rack in cfg.GetProperty("equipment").EnumerateArray().Where(e => e.GetProperty("code").GetString()!.StartsWith("RACK-", StringComparison.Ordinal)))
        {
            var scales = rack.GetProperty("scales").EnumerateArray().ToDictionary(x => x.GetProperty("characteristic").GetString()!, x => (x.GetProperty("scale").GetInt32(), x.GetProperty("unit").GetString()!));
            Assert.Equal([(1000, "V"), (100, "degC"), (10000, "ratio")], new[] { scales["end_v"], scales["max_temp_c"], scales["coulombic_eff"] });
            var map = PlcMap.Tray.WithScales(scales.ToDictionary(x => x.Key, x => ((double)x.Value.Item1, x.Value.Item2)));
            Assert.Equal(4191L, PlcUnits.ToRaw(4.191, map.LimitEntry("end_v")));
            Assert.Equal(2800L, PlcUnits.ToRaw(28.0, map.LimitEntry("max_temp_c")));
        }
        Assert.Equal(["end_v|1|equipment|FORM_V_FAULT", "max_temp_c|2|equipment|FORM_TEMP_HIGH"], (await c.QueryAsync<string>(
            "SELECT characteristic || '|' || slot || '|' || judged_by || '|' || ng_reason FROM mdm.op_characteristics WHERE op_id = 15 AND rule = 'limit' ORDER BY slot")).ToArray());
        Assert.Equal(78, specs[(18, "discharge_ah")].Lsl);                                                                            // P18 lower limit 78 Ah
        Assert.False(specs.ContainsKey((22, "k_value")));                                                                             // M2
        Assert.Equal(2_000_000, specs[(7, "tool_strokes")].Usl);                                                                      // S11
        // every spec row (except tool_strokes) names an op_characteristics row, and every judged cell characteristic with rule 'limit' has a spec row
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM mdm.spec_limits s LEFT JOIN mdm.op_characteristics oc USING (op_id, characteristic) WHERE s.characteristic <> 'tool_strokes' AND s.valid_to IS NULL AND oc.op_id IS NULL"));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM mdm.op_characteristics oc WHERE oc.rule IS NOT NULL AND NOT EXISTS (SELECT 1 FROM mdm.spec_limits s WHERE s.op_id = oc.op_id AND s.characteristic = oc.characteristic AND s.valid_to IS NULL)"));
        // every NG reason code of the config's cell rows is a scrap reason that migration 0002 knows
        foreach (var reason in cfg.GetProperty("measure").EnumerateArray().Where(m => !IsSummary(m)).Select(m => m.GetProperty("reason").GetString()).Where(r => r != null))
            Assert.Equal("scrap", await c.ExecuteScalarAsync<string>("SELECT category FROM mdm.reason_codes WHERE reason_code = @reason", new { reason }));
        // P11's peel sample (0016): MES judges it on its lower limit 40 N/15mm, about 0 below it (95 ± 5 [E], 11 sd away); an NG holds the lot, so its cause is a Hold reason
        var peel = cfg.GetProperty("measure").EnumerateArray().Single(m => IsSummary(m) && m.GetProperty("characteristic").GetString() == "peel_n_15mm");
        Assert.Equal((40d, (double?)null), (specs[(11, "peel_n_15mm")].Lsl!.Value, specs[(11, "peel_n_15mm")].Usl));
        Assert.True(Phi((40 - peel.GetProperty("mean").GetDouble()) / peel.GetProperty("sd").GetDouble()) < 1e-9);
        Assert.Equal("mes|limit|SEAL_PEEL_LOW|hold", await c.ExecuteScalarAsync<string>("""
            SELECT oc.judged_by || '|' || oc.rule || '|' || oc.ng_reason || '|' || r.category FROM mdm.op_characteristics oc JOIN mdm.reason_codes r ON r.reason_code = oc.ng_reason
            WHERE oc.op_id = 11 AND oc.characteristic = 'peel_n_15mm' AND oc.area = 'summary'
            """));
        foreach (var reason in cfg.GetProperty("measure").EnumerateArray().Where(IsSummary).Select(m => m.GetProperty("reason").GetString()).Where(r => r != null))
            Assert.Equal("hold", await c.ExecuteScalarAsync<string>("SELECT category FROM mdm.reason_codes WHERE reason_code = @reason", new { reason }));
        // P2 Task 8 (0023): MES judges the dry room's dew point (at most -40 degC, DRYROOM_DEW) and the HT chamber's average (58~62 degC, AGING_TEMP), both Hold
        // reasons; the values are made by the cell physics (physics.v2 env), not by measure[] rows
        Assert.Equal(((double?)null, -40d), (specs[(8, "dew_point_c")].Lsl, specs[(8, "dew_point_c")].Usl!.Value));
        Assert.Equal((58d, 62d), (specs[(16, "temp_avg_c")].Lsl!.Value, specs[(16, "temp_avg_c")].Usl!.Value));
        Assert.Equal(["8|dew_point_c|mes|limit|DRYROOM_DEW|hold", "16|temp_avg_c|mes|limit|AGING_TEMP|hold"], (await c.QueryAsync<string>("""
            SELECT oc.op_id || '|' || oc.characteristic || '|' || oc.judged_by || '|' || oc.rule || '|' || oc.ng_reason || '|' || r.category
            FROM mdm.op_characteristics oc JOIN mdm.reason_codes r ON r.reason_code = oc.ng_reason WHERE oc.op_id IN (8, 16) AND oc.area = 'summary' ORDER BY oc.op_id
            """)).ToArray());
        Assert.False(specs.ContainsKey((13, "temp_avg_c")) || specs.ContainsKey((21, "temp_avg_c")));                                // P13, P21: recorded
    }

    /// <summary>The seed's grade bins (0014, [가정]): A rank 1 (80 Ah, 0.55 mOhm, 0.60 mV/day), B rank 2 (79, 0.65, 0.80), C rank 3 takes the rest; open, from the seed's change request.</summary>
    [Fact]
    public async Task Grade_bins_are_seeded()
    {
        await using var db = await SeededAsync();
        await using var c = await db.OpenAsync();
        var bins = (await c.QueryAsync<(string Grade, short Rank, double? Ah, double? Acir, double? K)>(
            "SELECT grade, rank, min_discharge_ah, max_acir_mohm, max_k_value FROM mdm.grade_bins WHERE valid_to IS NULL ORDER BY rank")).ToList();
        Assert.Equal([("A", (short)1, 80.0, 0.55, 0.60), ("B", (short)2, 79.0, 0.65, 0.80), ("C", (short)3, (double?)null, (double?)null, (double?)null)], bins);
        Assert.Equal(3, await c.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM mdm.grade_bins g JOIN mdm.master_change_requests r USING (change_request_id) WHERE r.object_type = 'seed' AND g.valid_from = r.effective_at
            """));
    }

    /// <summary>
    /// P2 Task 7 (report item 13): config/line1.json recipes[] is FactorySim's copy of the recipes the equipment holds. For every operation of the route the copy
    /// names the version in force in the seeded database and the same parameters and targets, so its CRC-16 (RecipeChecksum.Of) is the one MES works out from
    /// mdm.recipe_parameters: an operation without parameters on both sides (the empty set, 0xFFFF). The parameter rows sit on recipe v1, with the seed's change
    /// request, inside their lsl/usl, in the unit config gives them. line1-ci carries the same copy; stacker-only names its two recipes without parameters.
    /// </summary>
    [Theory]
    [InlineData("line1")]
    [InlineData("line1-ci")]
    [InlineData("stacker-only")]
    public async Task Line_recipes_match_seed(string seed)
    {
        await using var db = await SeededAsync(seed);
        await using var c = await db.OpenAsync();
        var cfg = Config(seed).GetProperty("recipes").EnumerateArray().ToList();
        var ops = (await c.QueryAsync<int>("SELECT op_id FROM mdm.recipes WHERE valid_to IS NULL ORDER BY op_id")).ToList();
        Assert.Equal(ops, cfg.Select(r => r.GetProperty("op").GetInt32()).Order());
        foreach (var r in cfg)
        {
            var op = r.GetProperty("op").GetInt32();
            var version = await c.ExecuteScalarAsync<int>("SELECT version FROM mdm.recipes WHERE op_id = @op AND valid_to IS NULL", new { op = (short)op });
            Assert.Equal(version, r.GetProperty("version").GetInt32());
            var db1 = (await c.QueryAsync<(string Parameter, double Target, double? Lsl, double? Usl, string Uom)>("""
                SELECT p.parameter, p.target, p.lsl, p.usl, p.uom FROM mdm.recipe_parameters p JOIN mdm.recipes r USING (recipe_id)
                WHERE r.op_id = @op AND r.valid_to IS NULL ORDER BY p.parameter COLLATE "C"
                """, new { op = (short)op })).ToList(); // byte order, as the config list below: en_US.UTF-8 orders '_' differently on Linux (glibc) than on macOS
            var config = r.GetProperty("parameters").EnumerateArray()
                .Select(p => (p.GetProperty("parameter").GetString()!, p.GetProperty("target").GetDouble(), p.GetProperty("uom").GetString()!)).OrderBy(p => p.Item1, StringComparer.Ordinal).ToList();
            Assert.Equal(config.Select(p => (p.Item1, p.Item2, p.Item3)), db1.Select(p => (p.Parameter, p.Target, p.Uom)));
            Assert.Equal(RecipeChecksum.Of(config.Select(p => (p.Item1, p.Item2))), RecipeChecksum.Of(db1.Select(p => (p.Parameter, p.Target))));
            Assert.All(db1, p => Assert.True((p.Lsl is null || p.Lsl <= p.Target) && (p.Usl is null || p.Target <= p.Usl), $"P{op:00} {p.Parameter}"));
        }
        if (seed == "stacker-only") return;   // R-07, R-08 without parameters (its STK-01 is on the tray map, so it reports them too)
        // the parameters of the brief (report item 13); every other operation has none
        Assert.Equal(new[] { 3, 4, 10, 11, 12, 14, 15, 16, 21 }, (await c.QueryAsync<int>(
            "SELECT DISTINCT r.op_id FROM mdm.recipe_parameters p JOIN mdm.recipes r USING (recipe_id) ORDER BY 1")).ToArray());
        Assert.Equal(17, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM mdm.recipe_parameters"));
        Assert.Equal((60.0, 30.0, 100.0), await c.QuerySingleAsync<(double, double, double)>("""
            SELECT p.target, p.lsl, p.usl FROM mdm.recipe_parameters p JOIN mdm.recipes r USING (recipe_id) WHERE r.op_id = 3 AND p.parameter = 'line_speed_m_min'
            """));
        Assert.Equal((ushort)0xFFFF, RecipeChecksum.Of([]));
    }

    [Fact]
    public async Task Op_characteristics_match_cell_slots()
    {   // DB의 area='cell' 행 = PlcUnits.CellSlots, 슬롯까지 같음; config measure[] (op, characteristic, slot) 도 같음
        await using var db = await SeededAsync();
        await using var c = await db.OpenAsync();
        var dbRows = (await c.QueryAsync<(short Op, string Ch, short Slot)>("SELECT op_id, characteristic, slot FROM mdm.op_characteristics WHERE area = 'cell'")).ToHashSet();
        var code = PlcUnits.CellSlots.SelectMany(x => x.Value.Select((ch, i) => ((short)x.Key, ch, (short)i))).ToHashSet();
        Assert.Equal(code, dbRows);
        var config = Config("line1").GetProperty("measure").EnumerateArray()
            .Where(m => !m.TryGetProperty("area", out var a) || a.GetString() == "cell")
            .Select(m => ((short)m.GetProperty("op").GetInt32(), m.GetProperty("characteristic").GetString()!, (short)(m.TryGetProperty("slot", out var s) ? s.GetInt32() : 0))).ToHashSet();
        Assert.Equal(code, config);
    }

    [Fact]
    public async Task Op_characteristics_match_summary_slots()
    {   // DB의 area='summary' 행 = PlcUnits.SummarySlots, 칸 번호까지 같음(0016). MES 판정은 P11 박리(0016)와 전극 네 값(0017), P08 이슬점·P16 챔버 온도(0023), 나머지는 기록만
        await using var db = await SeededAsync();
        await using var c = await db.OpenAsync();
        var dbRows = (await c.QueryAsync<(short Op, string Ch, short Slot)>("SELECT op_id, characteristic, slot FROM mdm.op_characteristics WHERE area = 'summary'")).ToHashSet();
        var code = PlcUnits.SummarySlots.SelectMany(x => x.Value.Select((ch, i) => ((short)x.Key, ch, (short)(i + 1)))).ToHashSet();
        Assert.Equal(code, dbRows);
        Assert.Equal(["1|solid_pct", "3|loading_mg_cm2", "4|thickness_um", "6|moisture_ppm", "8|dew_point_c", "11|peel_n_15mm", "16|temp_avg_c"],
            await c.QueryAsync<string>("SELECT op_id || '|' || characteristic FROM mdm.op_characteristics WHERE area = 'summary' AND judged_by <> 'record' ORDER BY op_id"));
    }

    /// <summary>
    /// HostAnswer.Write puts a limit in the scale of its row's characteristic, HostAnswer.Read takes it back in the scale of the characteristic its slot carries
    /// (PlcUnits.CellSlotCharacteristic). The two must be one scale on every machine of the operation, or the equipment would judge with another limit than MES:
    /// every seed spec row names the slot's own characteristic or one with the same tag scale and unit. Since Task 7 every equipment row names its slot's own.
    /// </summary>
    [Fact]
    public async Task Spec_rows_share_the_plc_scale_of_their_slot()
    {
        await using var db = await SeededAsync();
        await using var c = await db.OpenAsync();
        // the slot CellJudge.LimitsAsync answers each row on: the cell slot (no derived characteristic is equipment-judged since Task 7)
        var rows = (await c.QueryAsync<(short Op, string Ch, short Slot)>("""
            SELECT s.op_id, s.characteristic, coalesce(oc.slot, 0::smallint) FROM mdm.spec_limits s JOIN mdm.op_characteristics oc USING (op_id, characteristic)
            WHERE oc.judged_by = 'equipment' AND s.valid_to IS NULL
            """)).ToList();
        Assert.Equal(15, rows.Count);                                                                                                // P11 three rows since 0014; P15 two (end_v, max_temp_c) instead of charge_ah since 0019; P10 two (weld time, post-weld height) since 0021; P09 overhang since 0023
        var machines = Config("line1").GetProperty("equipment").EnumerateArray()
            .Select(e => (Code: e.GetProperty("code").GetString()!, Ops: e.GetProperty("ops").EnumerateArray().Select(o => o.GetInt32()).ToList(), Map: PlcMap.ForConfig(e))).ToList();
        foreach (var (op, ch, slot) in rows)
        {
            var slotCh = PlcUnits.CellSlotCharacteristic(op, slot);
            Assert.NotNull(slotCh);
            var judges = machines.Where(m => m.Ops.Contains(op) && m.Map.Has("Limits")).ToList();
            Assert.NotEmpty(judges);
            foreach (var m in judges)
            {
                var (written, read) = (m.Map.LimitEntry(ch), m.Map.LimitEntry(slotCh));
                Assert.True(ch == slotCh || (written.Scale == read.Scale && written.Unit == read.Unit),
                    $"{m.Code} P{op:D2} slot {slot}: {ch} ×{written.Scale} {written.Unit} vs {slotCh} ×{read.Scale} {read.Unit}");
            }
        }
    }

    [Fact]
    public async Task Every_notcher_tool_has_link()
    {
        var cfg = Config("line1");
        await using var db = await SeededAsync();
        await using var c = await db.OpenAsync();
        Assert.Equal(12, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM eqp.tools"));
        var linked = (await c.QueryAsync<(string Tool, string Equipment)>(
            """
            SELECT t.tool_code, e.equipment_code
            FROM eqp.tools t
            JOIN mdm.control_plan_links k ON k.tool_id = t.tool_id AND k.valid_to IS NULL
            JOIN mdm.control_plans p ON p.plan_id = k.plan_id AND p.characteristic = 'tool_strokes' AND p.valid_to IS NULL
            JOIN mdm.equipment e ON e.equipment_id = k.equipment_id
            ORDER BY 1
            """)).ToList();
        Assert.Equal(12, linked.Count);
        Assert.Equal(12, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM mdm.control_plan_links"));
        foreach (var notcher in new[] { "NOTCH-C1", "NOTCH-C2", "NOTCH-A1", "NOTCH-A2" })
            Assert.Equal(3, linked.Count(l => l.Equipment == notcher));
        Assert.Equal(1, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM mdm.control_plans"));
        // one die is mounted per notcher and the config says which and how worn
        Assert.Equal(4, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM eqp.current_tools"));
        Assert.Equal(4, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM eqp.tools WHERE status = 'mounted'"));
        var cfgTools = cfg.GetProperty("tools").EnumerateArray().ToList();
        Assert.Equal(12, cfgTools.Count);
        foreach (var t in cfgTools)
        {
            var code = t.GetProperty("code").GetString()!;
            var row = await c.QuerySingleAsync<(string Equipment, long Strokes, string Status)>(
                "SELECT e.equipment_code, t.strokes_used, t.status FROM eqp.tools t JOIN mdm.control_plan_links k USING (tool_id) JOIN mdm.equipment e ON e.equipment_id = k.equipment_id WHERE t.tool_code = @code", new { code });
            Assert.Equal(t.GetProperty("notcher").GetString(), row.Equipment);
            Assert.Equal(t.GetProperty("initialStrokes").GetInt64(), row.Strokes);
            Assert.Equal(t.GetProperty("mounted").GetBoolean() ? "mounted" : "stock", row.Status);
        }
        // every tool starts below the limit, so INV-Q6 is quiet and a fresh die lasts about 294 factory hours (J22 figure)
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM eqp.tools t, mdm.spec_limits s WHERE s.characteristic = 'tool_strokes' AND t.strokes_used > s.usl"));
    }

    [Fact]
    public async Task Material_lots_cover_prerun()
    {
        var cfg = Config("line1");
        await using var db = await SeededAsync();
        await using var c = await db.OpenAsync();
        const double cellsIn7Days = 340.0 * 24 * 7;                        // WMS plan D4: 7 factory days of seed material, 340 cells/hour; trucks bring the rest
        var bom = (await c.QueryAsync<(string Code, double Qty)>("SELECT m.material_code, b.qty_per FROM mdm.boms b JOIN mdm.materials m USING (material_id)")).ToDictionary(r => r.Code, r => r.Qty);
        var mats = cfg.GetProperty("materialLots").EnumerateArray().ToList();
        Assert.Equal(12, mats.Count);
        Assert.Equal(mats.Where(m => m.GetProperty("inBom").GetBoolean()).Select(m => m.GetProperty("material").GetString()!).Order().ToArray(), bom.Keys.Order().ToArray());
        foreach (var m in mats)
        {
            var code = m.GetProperty("material").GetString()!;
            var lots = await c.ExecuteScalarAsync<long>("SELECT count(*) FROM wip.material_lots l JOIN mdm.materials x USING (material_id) WHERE x.material_code = @code", new { code });
            Assert.True(m.GetProperty("lots").GetInt32() == lots, $"{code}: config says {m.GetProperty("lots").GetInt32()} lots, database has {lots}");
            Assert.True(lots * m.GetProperty("lotQty").GetDouble() >= cellsIn7Days * 1.1 * m.GetProperty("perCell").GetDouble(), $"{code}: {lots} lots do not cover 7 factory days plus 10 %");
            if (bom.TryGetValue(code, out var qty)) Assert.Equal(m.GetProperty("perCell").GetDouble(), qty, 6);
            var db1 = await c.QuerySingleAsync<(string Kind, int Shelf, string Uom)>("SELECT material_kind, shelf_life_days, uom FROM mdm.materials WHERE material_code = @code", new { code });
            Assert.Equal((m.GetProperty("kind").GetString(), m.GetProperty("shelfLifeDays").GetInt32(), m.GetProperty("uom").GetString()), db1);
        }
        // lot unit codes are ML-{material}-{nn}, they carry no creating transaction (initial stock), and they expire after the pre-run
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM wip.units u JOIN wip.material_lots l USING (unit_id) WHERE u.unit_code !~ '^ML-[A-Z-]+-[0-9]{2,3}$' OR u.born_txn_no IS NOT NULL OR u.unit_rank <> 1"));
        Assert.Equal("ML-NCM-01", await c.ExecuteScalarAsync<string>("SELECT min(unit_code) FROM wip.units WHERE unit_code LIKE 'ML-NCM-%'"));
        Assert.True(await c.ExecuteScalarAsync<long>("SELECT min(expires_at - 30 * 86400) FROM wip.material_lots") > 0);
        Assert.Equal(mats.Sum(m => m.GetProperty("lots").GetInt32()), await c.ExecuteScalarAsync<long>("SELECT count(*) FROM wip.units"));
    }

    /// <summary>
    /// WMS (0026): every seeded raw lot is released stock: one open stock row, available, in a raw slot of its material, with the config's lot size, a receipt and a qc_pass row
    /// in the ledger at the receipt time. line1-ci keeps its 16-day counts and gets the same rows. The WMS invariants are 0 on both seeded lines.
    /// </summary>
    [Theory]
    [InlineData("line1")]
    [InlineData("line1-ci")]
    public async Task Seeded_raw_lots_are_released_stock(string seed)
    {
        await using var db = await SeededAsync(seed);
        await using var c = await db.OpenAsync();
        var lots = await c.ExecuteScalarAsync<long>("SELECT count(*) FROM wip.material_lots");
        Assert.True(lots > 0);
        Assert.Equal(lots, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM inv.inventory_units WHERE unit_kind = 'raw' AND stock_status = 'available' AND closed_at IS NULL AND available_since = -1800000 AND opened_at = -1800000"));
        Assert.Equal(lots, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM inv.inventory_units"));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM inv.inventory_units i JOIN mcs.locations l USING (location_id) WHERE l.location_kind <> 'raw_slot' OR l.wms_zone <> 'raw'"));
        Assert.Equal(lots, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM inv.stock_ledger WHERE kind = 'receipt' AND from_status IS NULL AND to_status = 'quality' AND occurred_at = -1800000"));
        Assert.Equal(lots, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM inv.stock_ledger WHERE kind = 'qc_pass' AND from_status = 'quality' AND to_status = 'available' AND occurred_at = -1800000"));
        Assert.Equal(2 * lots, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM inv.stock_ledger"));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM inv.inventory_units i JOIN wip.material_lots m ON m.unit_id = i.unit_id WHERE i.material_id <> m.material_id"));
        if (seed == "line1")
            foreach (var m in Config("line1").GetProperty("materialLots").EnumerateArray())
            {
                var code = m.GetProperty("material").GetString()!;
                Assert.Equal(m.GetProperty("lots").GetInt32(), await c.ExecuteScalarAsync<long>("SELECT count(*) FROM inv.inventory_units i JOIN mdm.materials x USING (material_id) WHERE x.material_code = @code AND i.qty = @qty", new { code, qty = m.GetProperty("lotQty").GetDecimal() }));
                Assert.Equal(m.GetProperty("uom").GetString(), await c.ExecuteScalarAsync<string>("SELECT min(i.uom) FROM inv.inventory_units i JOIN mdm.materials x USING (material_id) WHERE x.material_code = @code", new { code }));
            }
        // no raw slot is shared between two materials
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM (SELECT location_id FROM inv.inventory_units GROUP BY 1 HAVING count(DISTINCT material_id) > 1) x"));
        foreach (var id in new[] { "INV-L5", "INV-W1", "INV-W2", "INV-L7", "INV-A1", "INV-A3", "INV-H7" })
            Assert.Equal(0, await c.ExecuteScalarAsync<long>($"SELECT count(*) FROM ({await c.ExecuteScalarAsync<string>("SELECT check_sql FROM ops.invariant_checks WHERE invariant_id = @id", new { id })}) x"));
    }

    [Theory]
    [InlineData("line1")]
    [InlineData("line1-ci")]
    [InlineData("stacker-only")]
    public async Task Seed_is_rerunnable(string seed)
    {
        await using var db = await SeededAsync(seed);
        await using var c = await db.OpenAsync();
        string[] tables =
        [
            "mdm.equipment", "eqp.equipment_states", "mdm.equipment_capabilities", "mdm.recipes", "mdm.route_steps", "mdm.spec_limits", "mdm.control_plans",
            "mdm.control_plan_links", "mdm.grade_bins", "mdm.recipe_parameters", "eqp.tools", "eqp.tool_changes", "eqp.pm_schedules", "mdm.materials", "mdm.boms", "wip.units", "wip.material_lots",
            "mcs.locations", "wip.carriers", "wip.lots", "inv.outbound_orders", "inv.inventory_units", "inv.stock_ledger",
        ];
        async Task<long[]> Counts() { var r = new List<long>(); foreach (var t in tables) r.Add(await c.ExecuteScalarAsync<long>($"SELECT count(*) FROM {t}")); return r.ToArray(); }
        var before = await Counts();
        await c.ExecuteAsync(File.ReadAllText(SeedPath(seed)));
        Assert.Equal(before, await Counts());
        if (seed != "stacker-only") Assert.True(before[0] == 59 && before[^3] == 3);
    }

    /// <summary>
    /// Final review item 1: ./demo start runs db/checks/seeded-before-upgrade.sql after the migrations and before the seed. A database that already holds cell
    /// readings at an operation whose judged cell characteristic has no spec row was seeded before the migration that added that characteristic; seeding it now
    /// would back-date the new rows over readings made against the old ones (INV-M7). The check says yes only then, and never for a clean or freshly seeded line.
    /// </summary>
    [Fact]
    public async Task Seeded_before_upgrade_check_flags_readings_without_their_spec_rows()
    {
        var check = File.ReadAllText(Path.Combine(Root, "db", "checks", "seeded-before-upgrade.sql"));
        async Task<bool> Stale(NpgsqlConnection c) => await c.ExecuteScalarAsync<bool>(check);
        async Task Reading(NpgsqlConnection c, short op)
        {
            var txn = await c.ExecuteScalarAsync<long>($"""
                INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at)
                VALUES ('SYS:stale-{op}', 'TrackIn', 'SYS', decode(repeat('00', 32), 'hex'), '{"{}"}', 't', 'system', 0) RETURNING txn_no
                """);
            var unit = await c.ExecuteScalarAsync<long>("INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES (@code, 7, 0) RETURNING unit_id", new { code = $"U-STALE-{op}" });
            var lot = await c.ExecuteScalarAsync<long>("""
                INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id)
                VALUES (@code, 'batch', 1, 1, 1, 1, 1, 0, @unit) RETURNING lot_id
                """, new { code = $"LOT-STALE-{op}", unit });
            var run = await c.ExecuteScalarAsync<long>("""
                INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, qty_in, in_txn_no, track_in_at)
                VALUES (@lot, @op, (SELECT equipment_id FROM mdm.equipment ORDER BY equipment_id OFFSET @op % (SELECT count(*) FROM mdm.equipment) LIMIT 1), (SELECT min(recipe_id) FROM mdm.recipes), 1, @txn, 1) RETURNING run_id
                """, new { lot, op, txn });
            await c.ExecuteAsync("INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num) VALUES (10, @run, @unit, @op, 'OK', 1)", new { run, unit, op });
        }

        await using (var db = await TestDb.CreateAsync())
        await using (var c = await db.OpenAsync())
            Assert.False(await Stale(c));   // migrated, not seeded, no readings: a fresh database

        await using (var db = await SeededAsync("line1"))
        await using (var c = await db.OpenAsync())
        {
            Assert.False(await Stale(c));
            await Reading(c, 9);
            Assert.False(await Stale(c));   // seeded with this checkout's rows: every judged cell characteristic of P09 has its spec row
        }

        await using (var db = await SeededAsync("stacker-only"))
        await using (var c = await db.OpenAsync())
        {
            await Reading(c, 8);
            Assert.False(await Stale(c));   // the stacker-only line judges P08 alignment only and seeds its row; its missing P09+ rows are not a sign of an old seed
            await Reading(c, 9);
            Assert.True(await Stale(c));    // P09 readings with no ir_mohm / overhang_min_um row: a seed older than 0013 / 0023
        }

        Assert.Contains("db/checks/seeded-before-upgrade.sql", File.ReadAllText(Path.Combine(Root, "demo")));
    }

    // stacker-only (the M0 path, J24) is left out on purpose: it pre-creates 20,000 trays lots with no carrier binding, which INV-Q3 counts. It is a test rig, not a clean line.
    [Theory]
    [InlineData("line1")]
    [InlineData("line1-ci")]
    public async Task A_seeded_line_has_no_invariant_violations(string seed)
    {
        await using var db = await SeededAsync(seed);
        await using var c = await db.OpenAsync();
        var rows = (await c.QueryAsync<(string Id, long? Violations)>("SELECT invariant_id, violations FROM ops.run_invariants()")).ToList();
        Assert.Equal(45, rows.Count);
        Assert.All(rows, r => Assert.True(r.Violations == 0, $"{r.Id}: {(r.Violations?.ToString() ?? "NULL (not checked)")}"));
    }
}
