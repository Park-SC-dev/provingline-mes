using System.Globalization;
using System.Text;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>One Track-in to judge: the SQL that builds the world around it (run inside a transaction that is rolled back) and the request.</summary>
public sealed record StateChange(string SetupSql, TrackInRequest Request);

/// <summary>
/// Random states over the real line 1 seed (db/seed/line1.sql, no PM rows), for the parity test of ui.why_blocked against the C# evaluator.
/// The same seed and count always give the same states. Every state is a Track-in request plus the SQL that moves the seed world around it:
/// Holds of every scope, qualification / recipe / BOM periods that end before, at or after the request, open and done PM, an unusable tray, a quantity that
/// does not match the cells on the tray, a wait window hit at its edges, a running or finished lot, a busy slot, notching dies near the stroke limit with and without a control plan link,
/// and the four operations that make a lot at Track-in (P01, P03, P07, P08). Values are made up (virtual factory).
/// </summary>
public static class RandomTrackInStates
{
    /// <summary>Helper functions the setup SQL calls. Run once in the test database, before any state. Everything else is plain INSERT / UPDATE.</summary>
    public const string HelperSql = """
        CREATE SCHEMA tt;
        CREATE SEQUENCE tt.n;

        CREATE FUNCTION tt.txn(p_kind text, p_reason text DEFAULT NULL) RETURNS bigint LANGUAGE sql AS $$
          INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, factory_at)
          VALUES ('SYS-TT-' || p_kind || '-' || nextval('tt.n'), p_kind, 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'tt', 'system', p_reason, 0) RETURNING txn_no
        $$;

        CREATE FUNCTION tt.unit(p_code text, p_rank integer) RETURNS bigint LANGUAGE sql AS $$
          INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES (p_code, p_rank, 0) RETURNING unit_id
        $$;

        -- A lot of route 1 at step = operation. A lot without a tray owns a unit of its kind. 'running' and 'done' are reached through the allowed transitions.
        CREATE FUNCTION tt.lot(p_code text, p_kind text, p_op integer, p_qty integer, p_carrier text DEFAULT NULL, p_status text DEFAULT 'wait') RETURNS bigint
        LANGUAGE plpgsql AS $$
        DECLARE v_unit bigint; v_carrier integer; v_id bigint;
        BEGIN
          IF p_carrier IS NULL THEN
            v_unit := tt.unit('U-' || p_code, CASE p_kind WHEN 'batch' THEN 2 WHEN 'roll' THEN 3 ELSE 5 END);
          ELSE
            SELECT carrier_id INTO v_carrier FROM wip.carriers WHERE carrier_code = p_carrier;
          END IF;
          INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id, carrier_id)
          VALUES (p_code, p_kind, (SELECT product_id FROM mdm.products WHERE product_code = 'VG-80P'), 1, p_op, greatest(p_qty, 1), p_qty, 0, v_unit, v_carrier)
          RETURNING lot_id INTO v_id;
          IF p_status = 'running' THEN UPDATE wip.lots SET status = 'running' WHERE lot_id = v_id; END IF;
          IF p_status = 'done' THEN UPDATE wip.lots SET status = 'done', closed_at = 0 WHERE lot_id = v_id; END IF;
          RETURN v_id;
        END $$;

        -- n cells on a tray, positions 1..n, codes {tray}-C1..
        CREATE FUNCTION tt.bind(p_carrier text, p_n integer) RETURNS void LANGUAGE sql AS $$
          WITH u AS (INSERT INTO wip.units (unit_code, unit_rank, born_at) SELECT p_carrier || '-C' || g, 7, 0 FROM generate_series(1, p_n) g RETURNING unit_id, unit_code)
          INSERT INTO wip.carrier_bindings (carrier_id, position, unit_id, from_at)
          SELECT (SELECT carrier_id FROM wip.carriers WHERE carrier_code = p_carrier), substr(u.unit_code, length(p_carrier) + 3)::smallint, u.unit_id, 0 FROM u
        $$;

        -- One run through its states. 'A' stops after the permission, 'R' after the start, 'D' is finished at p_out.
        CREATE FUNCTION tt.run(p_lot text, p_op integer, p_equipment text, p_in bigint, p_out bigint, p_state text DEFAULT 'D') RETURNS bigint LANGUAGE plpgsql AS $$
        DECLARE v_lot bigint; v_eq smallint; v_qty integer; v_run bigint;
        BEGIN
          SELECT lot_id, qty INTO v_lot, v_qty FROM wip.lots WHERE lot_code = p_lot;
          SELECT equipment_id INTO v_eq FROM mdm.equipment WHERE equipment_code = p_equipment;
          INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, qty_in, in_txn_no, track_in_at)
          VALUES (v_lot, p_op, v_eq, (SELECT min(recipe_id) FROM mdm.recipes WHERE op_id = p_op), v_qty, tt.txn('TrackIn'), p_in) RETURNING run_id INTO v_run;
          IF p_state IN ('R', 'D') THEN UPDATE wip.step_results SET run_state = 'R', started_at = p_in, start_txn_no = tt.txn('Start') WHERE run_id = v_run; END IF;
          IF p_state = 'D' THEN
            UPDATE wip.step_results SET run_state = 'D', track_out_at = p_out, qty_good = v_qty, qty_ng = 0, out_txn_no = tt.txn('TrackOut') WHERE run_id = v_run;
          END IF;
          RETURN v_run;
        END $$;

        -- Another lot holds slot 1 of the machine.
        CREATE FUNCTION tt.busy(p_equipment text, p_at bigint) RETURNS void LANGUAGE plpgsql AS $$
        BEGIN
          PERFORM tt.lot('LOT-BUSY', 'batch', 1, 10);
          PERFORM tt.run('LOT-BUSY', 1, p_equipment, p_at - 50, NULL, 'A');
        END $$;

        -- A Hold on a unit, a lot or an equipment, active or already released.
        CREATE FUNCTION tt.hold(p_scope text, p_target text, p_released boolean DEFAULT false) RETURNS void LANGUAGE plpgsql AS $$
        DECLARE v_kind text := CASE WHEN p_scope = 'equipment' THEN 'equipment' ELSE 'quality' END; v_reason text := CASE WHEN p_scope = 'equipment' THEN 'EQ-FAULT' ELSE 'Q-BURR' END; v_id bigint;
        BEGIN
          INSERT INTO qual.holds (hold_kind, scope_kind, unit_id, lot_id, equipment_id, reason_code, placed_by, placed_at, placed_txn_no)
          VALUES (v_kind, p_scope,
                  CASE WHEN p_scope = 'unit' THEN (SELECT unit_id FROM wip.units WHERE unit_code = p_target) END,
                  CASE WHEN p_scope = 'lot' THEN (SELECT lot_id FROM wip.lots WHERE lot_code = p_target) END,
                  CASE WHEN p_scope = 'equipment' THEN (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = p_target) END,
                  v_reason, 'tt', 1, tt.txn('Hold', v_reason)) RETURNING hold_id INTO v_id;
          IF p_released THEN
            UPDATE qual.holds SET status = 'released', released_by = 'tt', released_role = CASE v_kind WHEN 'equipment' THEN 'process' ELSE 'quality' END, released_at = 2,
              released_txn_no = tt.txn('Release', 'REL-OK') WHERE hold_id = v_id;
          END IF;
        END $$;

        -- An approved change request that takes effect at p_eff.
        CREATE FUNCTION tt.cr(p_eff bigint) RETURNS bigint LANGUAGE plpgsql AS $$
        DECLARE v bigint;
        BEGIN
          INSERT INTO mdm.master_change_requests (object_type, object_ref, requested_by, requested_at) VALUES ('spec', 'tt', 'requester', p_eff) RETURNING change_request_id INTO v;
          UPDATE mdm.master_change_requests SET status = 'submitted' WHERE change_request_id = v;
          UPDATE mdm.master_change_requests SET status = 'approved', approved_by = 'approver', approved_at = p_eff, effective_at = p_eff WHERE change_request_id = v;
          RETURN v;
        END $$;

        -- Version closers: the open version ends at p_close; with p_reopen a new one starts there (a gap when p_reopen > p_close).
        CREATE FUNCTION tt.close_cap(p_equipment text, p_op integer, p_close bigint, p_reopen bigint DEFAULT NULL) RETURNS void LANGUAGE plpgsql AS $$
        DECLARE v_eq smallint; v_cr bigint;
        BEGIN
          SELECT equipment_id INTO v_eq FROM mdm.equipment WHERE equipment_code = p_equipment;
          v_cr := tt.cr(p_close);
          UPDATE mdm.equipment_capabilities SET valid_to = p_close, closed_change_request_id = v_cr WHERE equipment_id = v_eq AND op_id = p_op AND valid_to IS NULL;
          IF FOUND AND p_reopen IS NOT NULL THEN
            INSERT INTO mdm.equipment_capabilities (equipment_id, op_id, valid_from, change_request_id) VALUES (v_eq, p_op, p_reopen, tt.cr(p_reopen));
          END IF;
        END $$;

        CREATE FUNCTION tt.close_recipe(p_op integer, p_close bigint, p_reopen bigint DEFAULT NULL) RETURNS void LANGUAGE plpgsql AS $$
        DECLARE v_code text; v_version integer;
        BEGIN
          SELECT recipe_code, version INTO v_code, v_version FROM mdm.recipes WHERE op_id = p_op AND valid_to IS NULL;
          UPDATE mdm.recipes SET valid_to = p_close, closed_change_request_id = tt.cr(p_close) WHERE op_id = p_op AND valid_to IS NULL;
          IF FOUND AND p_reopen IS NOT NULL THEN
            INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id) VALUES (v_code, v_version + 1, p_op, p_reopen, tt.cr(p_reopen));
          END IF;
        END $$;

        CREATE FUNCTION tt.close_bom(p_op integer, p_close bigint) RETURNS void LANGUAGE sql AS $$
          UPDATE mdm.boms SET valid_to = p_close, closed_change_request_id = tt.cr(p_close) WHERE op_id = p_op AND valid_to IS NULL
        $$;

        CREATE FUNCTION tt.close_links(p_equipment text, p_close bigint) RETURNS void LANGUAGE sql AS $$
          UPDATE mdm.control_plan_links SET valid_to = p_close, closed_change_request_id = tt.cr(p_close)
          WHERE valid_to IS NULL AND equipment_id = (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = p_equipment)
        $$;

        -- Notching dies. A die that is not in the seed has no control plan link (the F1 path).
        CREATE FUNCTION tt.unmount(p_equipment text, p_at bigint) RETURNS void LANGUAGE sql AS $$
          UPDATE eqp.tool_changes SET removed_at = p_at WHERE removed_at IS NULL AND equipment_id = (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = p_equipment)
        $$;

        CREATE FUNCTION tt.mount(p_equipment text, p_tool text, p_at bigint) RETURNS void LANGUAGE plpgsql AS $$
        BEGIN
          PERFORM tt.unmount(p_equipment, p_at);
          INSERT INTO eqp.tools (tool_code, tool_type) VALUES (p_tool, 'notching_die') ON CONFLICT (tool_code) DO NOTHING;
          INSERT INTO eqp.tool_changes (equipment_id, tool_id, changed_at, actor, reason_code)
          SELECT e.equipment_id, t.tool_id, p_at, 'tt', 'TOOL-PM' FROM mdm.equipment e, eqp.tools t WHERE e.equipment_code = p_equipment AND t.tool_code = p_tool;
        END $$;

        CREATE FUNCTION tt.strokes(p_tool text, p_used bigint) RETURNS void LANGUAGE sql AS $$
          UPDATE eqp.tools SET strokes_used = p_used WHERE tool_code = p_tool
        $$;

        CREATE FUNCTION tt.transfer(p_batch text, p_at bigint) RETURNS void LANGUAGE sql AS $$
          INSERT INTO wip.vessel_transfers (batch_unit_id, from_equipment_id, to_equipment_id, transferred_at, qty_kg, txn_no)
          SELECT (SELECT unit_id FROM wip.units WHERE unit_code = p_batch), f.equipment_id, t.equipment_id, p_at, 3000, tt.txn('TrackOut')
          FROM mdm.equipment f, mdm.equipment t WHERE f.equipment_code = 'MIX-C1' AND t.equipment_code = 'TANK-1'
        $$;
        """;

    const long StrokeLimit = 2_000_000;

    /// <summary>Machines qualified for each operation in db/seed/line1.sql (a subset of the racks and of the identical machines).</summary>
    static readonly Dictionary<int, string[]> Machines = new()
    {
        [1] = ["MIX-C1", "MIX-A1"], [2] = ["TANK-1", "TANK-2"], [3] = ["COAT-C1", "COAT-A1"], [7] = ["NOTCH-C1", "NOTCH-C2", "NOTCH-A1", "NOTCH-A2"],
        [8] = ["STK-1", "STK-2", "STK-3", "STK-4"], [9] = ["HIPOT-1", "HIPOT-2"], [10] = ["TAB-1", "TAB-2"], [11] = ["PKG-1", "PKG-2"], [12] = ["FILL-1", "FILL-2", "FILL-3", "FILL-4"],
        [13] = ["AGE-PRE"], [14] = ["RACK-01", "RACK-02", "RACK-03"], [15] = ["RACK-01", "RACK-04"], [16] = ["AGE-HT"], [17] = ["DEG-1", "DEG-2", "DEG-3", "DEG-4"],
        [18] = ["RACK-05", "RACK-06"], [19] = ["RACK-05", "RACK-07"], [20] = ["OCV-1", "OCV-2"], [21] = ["AGE-RT"], [22] = ["OCV-1", "OCV-2"], [23] = ["FIN-1", "FIN-2"],
        [24] = ["WH-1"], [25] = ["CRN-W1"],
    };

    static readonly string[] AnyMachine =
        ["STK-1", "HIPOT-1", "TAB-1", "PKG-1", "FILL-1", "DEG-1", "OCV-1", "FIN-1", "RACK-01", "COAT-C1", "NOTCH-C1", "VD-1", "CAL-C1", "SLIT-C1", "AGE-PRE", "WH-1", "CRN-W1", "MIX-C1"];

    /// <summary>The wait windows of route 1: operation -> (measured from, minimum s, maximum s).</summary>
    static readonly Dictionary<int, (int From, int Min, int? Max)> Waits = new()
    {
        [3] = (2, 7200, 43200), [14] = (12, 86400, 259200), [17] = (15, 86400, 259200), [20] = (19, 14400, 86400), [22] = (20, 604800, 691200), [25] = (23, 86400, null),
    };

    static readonly Dictionary<int, string> Boms = new() { [8] = "SEPARATOR", [10] = "TAB", [11] = "POUCH-FILM", [12] = "ELECTROLYTE" };
    static readonly string[] OtherMaterials = ["NCM", "GRAPHITE", "CB", "PVDF", "CMC"];

    /// <summary>Operations an existing tray lot waits at; the repeats weight the ones with a wait window.</summary>
    static readonly int[] TrayOps = [8, 9, 10, 10, 11, 11, 12, 12, 13, 14, 14, 15, 16, 17, 17, 18, 19, 20, 20, 21, 22, 22, 23, 24, 25, 25];

    sealed class Ctx(Random rng, int n, long at)
    {
        public readonly Random Rng = rng;
        public readonly int N = n;
        public readonly long At = at;
        readonly StringBuilder _sql = new();
        public bool Chance(double p) => Rng.NextDouble() < p;
        public T Pick<T>(IReadOnlyList<T> items) => items[Rng.Next(items.Count)];
        public void Add(string sql) => _sql.Append(sql.TrimEnd().TrimEnd(';')).AppendLine(";");
        public void Call(string function, params object?[] args) => Add($"SELECT {function}({string.Join(", ", args.Select(Lit))})");
        public string Sql => _sql.Length == 0 ? "SELECT 1;" : _sql.ToString();
    }

    static string Lit(object? v) => v switch
    {
        null => "NULL",
        string s => "'" + s.Replace("'", "''") + "'",
        bool b => b ? "true" : "false",
        int or long or short => Convert.ToString(v, CultureInfo.InvariantCulture)!,
        _ => throw new ArgumentException("literal type " + v.GetType()),
    };

    public static IEnumerable<StateChange> Generate(int seed, int count)
    {
        var rng = new Random(seed);
        for (var n = 0; n < count; n++)
        {
            var c = new Ctx(rng, n, 1_000_000 + rng.Next(0, 1_000_000));
            var kind = rng.Next(100);
            yield return kind switch
            {
                < 44 => ExistingTray(c),
                < 49 => ExistingCoil(c),
                < 52 => ExistingRoll(c),
                < 62 => NewCoil(c),
                < 74 => NewTray(c),
                < 83 => NewRoll(c),
                < 90 => NewBatch(c),
                _ => UnknownLot(c),
            };
        }
    }

    // ───────────── pieces shared by the states ─────────────

    /// <summary>Lots per material the draws may name: the smallest seeded count (CMC, 8 since the 7-day seed of WMS plan D4), so every drawn ML code exists.</summary>
    const int MlLots = 8;
    static string Ml(string material, int n) => $"ML-{material}-{n:00}";

    static string Foreign(Ctx c, int op) => c.Pick(AnyMachine.Where(m => !Machines[op].Contains(m)).ToList());

    /// <summary>Seconds since the wait started, around the edges of the window.</summary>
    static long Delta(Ctx c, int min, int? max)
    {
        var top = max ?? min * 3;
        long[] options = [min - 1, min, min + 1, (min + top) / 2, top - 1, top, top + 1, top * 2L, 0, 1, 100];
        return Math.Max(0, c.Pick(options));
    }

    /// <summary>The run that starts the wait of <paramref name="op"/>'s step, sometimes preceded by an older one (a rework), sometimes missing.</summary>
    static void WaitReference(Ctx c, string lot, int op)
    {
        if (!Waits.TryGetValue(op, out var w) || c.Chance(0.12)) return;
        var fromMachine = Machines.TryGetValue(w.From, out var m) ? m[0] : "STK-1";
        var delta = Delta(c, w.Min, w.Max);
        if (c.Chance(0.15)) c.Call("tt.run", lot, w.From, fromMachine, c.At - delta - 9100, c.At - delta - 9000);
        c.Call("tt.run", lot, w.From, fromMachine, c.At - delta - 100, c.At - delta);
    }

    static void Qualification(Ctx c, string eq, int op)
    {
        if (!c.Chance(0.12)) return;
        var r = c.Rng;
        switch (r.Next(5))
        {
            case 0: c.Call("tt.close_cap", eq, op, c.At - 1 - r.Next(5000), null); break;                                      // ended before
            case 1: c.Call("tt.close_cap", eq, op, c.At, null); break;                                                         // ends exactly now: [from, to) excludes it
            case 2: c.Call("tt.close_cap", eq, op, c.At + 1 + r.Next(5000), null); break;                                      // ends later
            case 3: c.Call("tt.close_cap", eq, op, c.At - 1 - r.Next(5000), c.At + 1 + r.Next(5000)); break;                   // a gap around now
            default: { var close = c.At - 5000 - r.Next(5000); c.Call("tt.close_cap", eq, op, close, close + r.Next(0, 5000)); break; } // renewed before now
        }
    }

    static void Recipe(Ctx c, int op)
    {
        if (!c.Chance(0.08)) return;
        var r = c.Rng;
        switch (r.Next(4))
        {
            case 0: c.Call("tt.close_recipe", op, c.At - 1 - r.Next(5000), null); break;
            case 1: c.Call("tt.close_recipe", op, c.At, null); break;
            case 2: c.Call("tt.close_recipe", op, c.At + 1 + r.Next(5000), null); break;
            default: c.Call("tt.close_recipe", op, c.At - 1 - r.Next(5000), c.At + 1 + r.Next(5000)); break;
        }
    }

    static void BomPeriod(Ctx c, int op)
    {
        if (Boms.ContainsKey(op) && c.Chance(0.06)) c.Call("tt.close_bom", op, c.Chance(0.5) ? c.At - 1 - c.Rng.Next(5000) : c.At + 1 + c.Rng.Next(5000));
    }

    static void Pm(Ctx c, string eq)
    {
        if (!c.Chance(0.14)) return;
        var r = c.Rng;
        string Insert(long due, long? done) =>
            $"INSERT INTO eqp.pm_schedules (equipment_id, due_at, done_at) SELECT equipment_id, {due}, {(done is { } d ? d.ToString(CultureInfo.InvariantCulture) : "NULL")} FROM mdm.equipment WHERE equipment_code = {Lit(eq)}";
        switch (r.Next(5))
        {
            case 0: c.Add(Insert(c.At - 1 - r.Next(100_000), null)); break;       // overdue
            case 1: c.Add(Insert(c.At, null)); break;                              // due this very second
            case 2: c.Add(Insert(c.At + 1, null)); break;                          // due next second
            case 3: c.Add(Insert(c.At + 1 + r.Next(100_000), null)); break;        // later
            default: c.Add(Insert(c.At - 5000, c.At - 100)); break;                // done
        }
        if (c.Chance(0.3)) c.Add(Insert(c.At - 200_000, c.At - 190_000));
    }

    static void MachineState(Ctx c, string eq)
    {
        if (c.Chance(0.05))
            c.Add($"UPDATE eqp.equipment_states SET status = {Lit(c.Pick(new[] { "scheduled_down", "unscheduled_down", "engineering" }))} WHERE equipment_id = (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = {Lit(eq)})");
        if (c.Chance(0.03)) c.Call("tt.busy", eq, c.At);
    }

    /// <summary>Holds go in last: an active Hold on the lot or the machine refuses a new run row.</summary>
    static void Holds(Ctx c, string eq, string? lot, IReadOnlyList<string> units)
    {
        if (lot is not null && c.Chance(0.10)) c.Call("tt.hold", "lot", lot);
        if (units.Count > 0 && c.Chance(0.10)) c.Call("tt.hold", "unit", c.Pick(units));
        if (c.Chance(0.07)) c.Call("tt.hold", "equipment", eq);
        if (units.Count > 0 && c.Chance(0.04)) c.Call("tt.hold", "unit", c.Pick(units), true);                                         // released: blocks nothing
        if (c.Chance(0.03)) c.Call("tt.hold", "equipment", "STK-4", true);
        if (c.Chance(0.03)) c.Call("tt.hold", "equipment", eq == "TAB-2" ? "TAB-1" : "TAB-2");                                        // another machine's Hold: blocks nothing
    }

    /// <summary>Declared inputs of an operation: right material, wrong material, both, none declared, empty, with a code that names no unit.</summary>
    static List<string>? Inputs(Ctx c, int op)
    {
        var r = c.Rng.NextDouble();
        if (!Boms.TryGetValue(op, out var material))
            return r < 0.5 ? null : [Ml("NCM", 1 + c.Rng.Next(MlLots))];
        var wrong = c.Pick(OtherMaterials);
        var right = Ml(material, 1 + c.Rng.Next(MlLots));
        var other = Ml(wrong, 1 + c.Rng.Next(MlLots));
        if (r < 0.12) return null;
        if (r < 0.60) return [right];
        if (r < 0.80) return [other];
        if (r < 0.86) return [];
        if (r < 0.93) return [right, "ML-NOPE-99"];
        return [other, right];
    }

    static string? TrayHoldTarget(IReadOnlyList<string>? inputs) => inputs?.FirstOrDefault(code => code != "ML-NOPE-99");

    static int? Slot(Ctx c) => c.Chance(0.02) ? 2 : null;

    // ───────────── existing lots ─────────────

    static StateChange ExistingTray(Ctx c)
    {
        var op = c.Pick(TrayOps);
        var lot = $"LOT-E-{c.N:0000}";
        var carrier = $"T-{c.N + 1:00000}";
        var bound = 1 + c.Rng.Next(5);
        var qty = c.Chance(0.8) ? bound : c.Pick(new[] { bound + 1, Math.Max(1, bound - 1), 3 });
        var machine = c.Chance(0.07) ? Foreign(c, op) : c.Pick(Machines[op]);
        var status = c.Chance(0.05) ? "running" : c.Chance(0.02) ? "done" : "wait";

        c.Call("tt.lot", lot, "tray", op, qty, carrier, status);
        c.Call("tt.bind", carrier, bound);
        if (c.Chance(0.08)) c.Add($"UPDATE wip.carriers SET is_usable = false WHERE carrier_code = {Lit(carrier)}");
        WaitReference(c, lot, op);
        MachineState(c, machine);
        Pm(c, machine);
        Qualification(c, machine, op);
        Recipe(c, op);
        BomPeriod(c, op);
        var inputs = Inputs(c, op);
        var units = Enumerable.Range(1, bound).Select(k => $"{carrier}-C{k}").ToList();
        if (TrayHoldTarget(inputs) is { } input && c.Chance(0.04)) c.Call("tt.hold", "unit", input);
        Holds(c, machine, lot, units);

        var requestOp = c.Chance(0.07) ? c.Pick(TrayOps) : op;
        return Build(c, machine, lot, requestOp, carrier: c.Chance(0.5) ? carrier : null, inputs: inputs);
    }

    static StateChange ExistingCoil(Ctx c)
    {
        var lot = $"LOT-EC-{c.N:0000}";
        var machine = c.Chance(0.05) ? Foreign(c, 7) : c.Pick(Machines[7]);
        var qty = c.Pick(new[] { 30_000, 30_000, 30_000, 20_000, 40_000 });
        c.Call("tt.lot", lot, "coil", 7, qty, null, c.Chance(0.05) ? "running" : "wait");
        var tool = Die(c, machine, qty);
        MachineState(c, machine);
        Pm(c, machine);
        Qualification(c, machine, 7);
        Recipe(c, 7);
        Holds(c, machine, lot, ["U-" + lot]);
        return Build(c, machine, lot, c.Chance(0.05) ? 8 : 7, tool: tool, inputs: c.Chance(0.5) ? null : [Ml("NCM", 1)]);
    }

    static StateChange ExistingRoll(Ctx c)
    {
        var lot = $"LOT-ER-{c.N:0000}";
        var machine = c.Chance(0.05) ? Foreign(c, 3) : c.Pick(Machines[3]);
        c.Call("tt.lot", lot, "roll", 3, 1000, null, "wait");
        WaitReference(c, lot, 3);
        MachineState(c, machine);
        Pm(c, machine);
        Qualification(c, machine, 3);
        Recipe(c, 3);
        Holds(c, machine, lot, ["U-" + lot]);
        return Build(c, machine, lot, 3, inputs: c.Chance(0.5) ? null : [Ml("CB", 1)]);
    }

    // ───────────── lots a Track-in makes (J18) ─────────────

    static StateChange NewCoil(Ctx c)
    {
        var machine = c.Chance(0.04) ? Foreign(c, 7) : c.Pick(Machines[7]);
        var slit = $"SLIT-N{c.N}";
        c.Call("tt.unit", slit, 4);
        var tool = Die(c, machine, 30_000);
        MachineState(c, machine);
        Pm(c, machine);
        Qualification(c, machine, 7);
        Recipe(c, 7);
        Holds(c, machine, null, [slit]);
        var inputs = c.Chance(0.15) ? null : new List<string> { slit };
        return Build(c, machine, $"LOT-COIL-N{c.N}", 7, tool: tool, inputs: inputs, newUnit: c.Chance(0.05) ? null : $"COIL-N{c.N}");
    }

    static StateChange NewTray(Ctx c)
    {
        var machine = c.Chance(0.04) ? Foreign(c, 8) : c.Pick(Machines[8]);
        var carrier = $"T-{c.N + 1:00000}";
        var coil1 = $"COIL-T{c.N}-1";
        var coil2 = $"COIL-T{c.N}-2";
        c.Call("tt.unit", coil1, 5);
        c.Call("tt.unit", coil2, 5);
        var units = new List<string> { coil1, coil2 };
        if (c.Chance(0.10)) { c.Call("tt.bind", carrier, 2); units.AddRange([$"{carrier}-C1", $"{carrier}-C2"]); } // cells still on the tray
        if (c.Chance(0.08)) c.Add($"UPDATE wip.carriers SET is_usable = false WHERE carrier_code = {Lit(carrier)}");
        if (c.Chance(0.05)) c.Call("tt.lot", $"LOT-OPEN-{c.N}", "tray", 8, 24, carrier, "wait");                          // the tray still holds an open lot
        MachineState(c, machine);
        Pm(c, machine);
        Qualification(c, machine, 8);
        Recipe(c, 8);
        BomPeriod(c, 8);
        var scanned = Inputs(c, 8);
        var inputs = scanned is null ? null : new List<string>(scanned) { coil1, coil2 };
        if (TrayHoldTarget(scanned) is { } input && c.Chance(0.05)) c.Call("tt.hold", "unit", input);
        Holds(c, machine, null, units);
        var trayCode = c.Rng.NextDouble() switch { < 0.05 => "T-NOPE", < 0.08 => null, _ => carrier };
        return Build(c, machine, $"LOT-TRAY-N{c.N}", 8, carrier: trayCode, inputs: inputs);
    }

    static StateChange NewRoll(Ctx c)
    {
        var machine = c.Chance(0.04) ? Foreign(c, 3) : c.Pick(Machines[3]);
        var batch = $"BATCH-N{c.N}";
        c.Call("tt.unit", batch, 2);
        var w = Waits[3];
        if (!c.Chance(0.10))
        {
            var delta = Delta(c, w.Min, w.Max);
            if (c.Chance(0.10)) c.Call("tt.transfer", batch, c.At - delta - 9000);
            c.Call("tt.transfer", batch, c.At - delta);
        }
        MachineState(c, machine);
        Pm(c, machine);
        Qualification(c, machine, 3);
        Recipe(c, 3);
        Holds(c, machine, null, [batch]);
        var r = c.Rng.NextDouble();
        List<string>? inputs = r < 0.06 ? null : r < 0.12 ? [] : [batch];
        return Build(c, machine, $"LOT-ROLL-N{c.N}", 3, inputs: inputs, newUnit: c.Chance(0.05) ? null : c.Chance(0.03) ? "MAT-0001" : $"ROLL-N{c.N}");
    }

    static StateChange NewBatch(Ctx c)
    {
        var machine = c.Chance(0.04) ? Foreign(c, 1) : c.Pick(Machines[1]);
        MachineState(c, machine);
        Pm(c, machine);
        Qualification(c, machine, 1);
        Recipe(c, 1);
        var inputs = c.Chance(0.1) ? null : new List<string> { Ml("NCM", 1 + c.Rng.Next(MlLots)), Ml("PVDF", 1 + c.Rng.Next(MlLots)) };
        Holds(c, machine, null, inputs ?? []);
        return Build(c, machine, $"LOT-BATCH-N{c.N}", 1, inputs: inputs, newUnit: c.Chance(0.05) ? null : $"BATCH-N{c.N}");
    }

    static StateChange UnknownLot(Ctx c)
    {
        var op = c.Pick(new[] { 9, 10, 12, 20, 22, 23 });
        return Build(c, c.Pick(Machines[op]), $"LOT-NONE-{c.N}", op);
    }

    // ───────────── notching dies ─────────────

    /// <summary>Sets up the die on a notcher and returns the die code the request will name (or not). 'add' is what this run adds to the strokes.</summary>
    static string? Die(Ctx c, string machine, long add)
    {
        if (!machine.StartsWith("NOTCH-", StringComparison.Ordinal)) return null;
        var pole = machine["NOTCH-".Length..];
        var mounted = $"DIE-{pole}-A";
        var r = c.Rng.NextDouble();
        if (r < 0.10) { mounted = $"DIE-{pole}-B"; c.Call("tt.mount", machine, mounted, c.At - 1000); }                      // another die of the seed, linked
        else if (r < 0.28) { mounted = $"DIE-X-{c.N}"; c.Call("tt.mount", machine, mounted, c.At - 1000); }                  // a die with no link: the F1 path
        else if (r < 0.33) { c.Call("tt.unmount", machine, c.At - 10); return $"DIE-{pole}-A"; }                              // no die at all
        else if (r < 0.41) c.Call("tt.close_links", machine, c.At - 1 - c.Rng.Next(1000));                                    // the link ended before
        else if (r < 0.45) c.Call("tt.close_links", machine, c.At + 1 + c.Rng.Next(1000));                                    // the link ends later
        var boundary = StrokeLimit - add;
        long[] used = [boundary, boundary + 1, boundary - 1, 0, c.Rng.NextInt64(0, StrokeLimit), StrokeLimit + c.Rng.NextInt64(0, 500_000), boundary + 1, boundary];
        c.Call("tt.strokes", mounted, c.Pick(used));
        var q = c.Rng.NextDouble();
        return q < 0.78 ? mounted : q < 0.86 ? null : "DIE-ZZ";
    }

    // ───────────── the request ─────────────

    static StateChange Build(Ctx c, string machine, string lot, int op, string? carrier = null, string? tool = null, List<string>? inputs = null, string? newUnit = null)
    {
        var seq = c.N + 1;
        var eq = c.Chance(0.015) ? "NOPE-1" : machine;
        var request = new TrackInRequest($"{eq}:{seq:D6}", eq, seq, lot, op, c.At, SlotNo: Slot(c) ?? 1, CarrierCode: carrier, ToolCode: tool, InputCodes: inputs, NewUnitCode: newUnit);
        return new StateChange(c.Sql, request);
    }
}
