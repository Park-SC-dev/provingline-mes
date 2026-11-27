using Dapper;
using Npgsql;

namespace Plant.Mes.Mcs;

/// <summary>
/// Where a crane takes a tray (J20, J34, J40). The assignment rule is the plan's [가정]:
/// the next step of the tray's lot decides the destination. A long process (pre-aging, racks, HT and RT aging, the warehouse) gets the first free position of the
/// equipment qualified for it, in equipment code, location code order; a single machine gets the free port of a qualified machine with the fewest active runs
/// (code order on a tie); the next step on the same equipment (P14 → P15, P18 → P19 on one rack) needs no move; a wait with no process of its own before the
/// next step (P19 → P20: the window counts from the step right before) is spent on a free REST-* position (aging positions with no equipment) first; the
/// shipping step goes to the dock, an exit that never holds a placement. Every destination must lie in the requesting crane's serves, as must the pick location.
/// A free location has no open placement and is no active (queued, assigned, moving) job's destination.
/// Locks (lock order 5a, data-model 10장: after the lot, before transport_jobs): each candidate is locked with pg_try_advisory_xact_lock(location_id) and
/// checked again in a new statement. The try form never waits, so a dispatcher holding one location never waits for another and no cycle can form however
/// the candidates are ordered; a location another transaction holds is passed over, and that transaction either takes it or finds it taken. Track-in (port)
/// and MoveDone (destination) take one location lock each, waiting, after their lot lock.
/// </summary>
public sealed class Dispatch(LineConfig line)
{
    /// <summary>How many candidates one query brings; the next query skips the ones already tried.</summary>
    const int Batch = 16;

    /// <summary>The tray as a move sees it: its open lot (if any) and where it stands, read after the lot lock.</summary>
    public sealed record TrayFacts(int CarrierId, string CarrierCode, long? LotId, string? LotCode, string? LotStatus, int? RouteId, short? ProductId, int? NextOp,
        string? ProcessUnit, int? WaitFromOp, int? MinWaitS, int? PrevOp, long? PlacementId, int? LocationId, string? LocationCode, string? LocationKind,
        string? LocationEquipment, long? PlacedAt);

    /// <summary>A chosen destination and its location kind, or none with the reason's observed and expected values. Exit: the dock (no placement, J34).</summary>
    public sealed record Plan(int? LocationId, string? LocationCode, string? LocationKind, bool Exit, string Observed, string Expected)
    {
        public static Plan None(string observed, string expected) => new(null, null, null, false, observed, expected);
    }

    /// <summary>The destination's location code for the tray, or null (NO_DESTINATION). Takes the destination's advisory lock; call after the lot lock.</summary>
    public async Task<string?> ChooseAsync(NpgsqlConnection c, NpgsqlTransaction tx, int carrierId, string craneCode, long factoryAt, CancellationToken ct) =>
        await TrayAsync(c, tx, carrierId, ct) is { } t ? (await PlanAsync(c, tx, t, craneCode, factoryAt, ct)).LocationCode : null;

    /// <summary>
    /// The warehouse crane's next outbound tray (J21, FIFO): a tray lot waiting for the shipping step, standing in the crane's zone (and in fromZone when given),
    /// with no active job and no row in qual.active_holds for its lot or its cells (J35), the one that finished its last run first (lot id on a tie). Null when none.
    /// </summary>
    public async Task<int?> NextOutboundAsync(NpgsqlConnection c, NpgsqlTransaction tx, string craneCode, long factoryAt, string? fromZone, CancellationToken ct)
    {
        if (line.Serves(craneCode) is not { } serves) return null;
        string[] zone = fromZone is null ? [.. serves] : serves.Contains(fromZone) ? [fromZone] : [];
        return await c.ExecuteScalarAsync<int?>(new CommandDefinition($$"""
            SELECT l.carrier_id
            FROM wip.lots l
            JOIN mdm.route_steps rs USING (route_id, step_no)
            JOIN mdm.operations o ON o.op_id = rs.op_id AND o.process_unit = 'shipment'
            JOIN mcs.carrier_placements p ON p.carrier_id = l.carrier_id AND p.to_at IS NULL
            JOIN mcs.locations loc ON loc.location_id = p.location_id
            LEFT JOIN mdm.equipment e ON e.equipment_id = loc.equipment_id
            CROSS JOIN LATERAL (SELECT max(s.track_out_at) AS done_at FROM wip.step_results s WHERE s.lot_id = l.lot_id AND s.run_state = 'D') d
            WHERE l.status = 'wait' AND l.carrier_id IS NOT NULL AND d.done_at <= @at AND {{InZone("loc", "e")}}
              AND NOT EXISTS (SELECT 1 FROM mcs.transport_jobs j WHERE j.carrier_id = l.carrier_id AND j.status IN ('queued','assigned','moving'))
              AND NOT EXISTS (SELECT 1 FROM qual.active_holds(
                    (SELECT coalesce(array_agg(b.unit_id), '{}') FROM wip.carrier_bindings b WHERE b.carrier_id = l.carrier_id AND b.to_at IS NULL), l.lot_id, NULL::smallint))
            ORDER BY d.done_at, l.lot_id
            LIMIT 1
            """, new { at = factoryAt, serves = zone }, tx, cancellationToken: ct));
    }

    /// <summary>The tray's facts: open lot with its waiting step, the step before it, and its open placement. Null when the carrier id is unknown.</summary>
    public static Task<TrayFacts?> TrayAsync(NpgsqlConnection c, NpgsqlTransaction tx, int carrierId, CancellationToken ct) =>
        c.QuerySingleOrDefaultAsync<TrayFacts?>(new CommandDefinition("""
            SELECT c.carrier_id AS CarrierId, c.carrier_code AS CarrierCode,
                   l.lot_id AS LotId, l.lot_code AS LotCode, l.status AS LotStatus, l.route_id AS RouteId, l.product_id AS ProductId,
                   rs.op_id::int AS NextOp, o.process_unit AS ProcessUnit, rs.wait_from_op_id::int AS WaitFromOp, rs.min_wait_s AS MinWaitS,
                   (SELECT x.op_id::int FROM mdm.route_steps x WHERE x.route_id = l.route_id AND x.step_no < l.step_no ORDER BY x.step_no DESC LIMIT 1) AS PrevOp,
                   p.placement_id AS PlacementId, loc.location_id AS LocationId, loc.location_code AS LocationCode, loc.location_kind AS LocationKind,
                   e.equipment_code AS LocationEquipment, p.from_at AS PlacedAt
            FROM wip.carriers c
            LEFT JOIN wip.lots l ON l.carrier_id = c.carrier_id AND l.closed_at IS NULL
            LEFT JOIN mdm.route_steps rs ON rs.route_id = l.route_id AND rs.step_no = l.step_no
            LEFT JOIN mdm.operations o ON o.op_id = rs.op_id
            LEFT JOIN mcs.carrier_placements p ON p.carrier_id = c.carrier_id AND p.to_at IS NULL
            LEFT JOIN mcs.locations loc ON loc.location_id = p.location_id
            LEFT JOIN mdm.equipment e ON e.equipment_id = loc.equipment_id
            WHERE c.carrier_id = @carrierId
            """, new { carrierId }, tx, cancellationToken: ct));

    /// <summary>
    /// Whether a location is in the crane's serves: a location of an equipment is named by the equipment's code (its port or its positions), one without
    /// equipment by its own code (DOCK-1) or its prefix (REST-01 → REST).
    /// </summary>
    public bool Serves(string craneCode, string locationCode, string? equipmentCode) =>
        line.Serves(craneCode) is { } s && (equipmentCode is not null ? s.Contains(equipmentCode) : s.Contains(locationCode) || s.Contains(locationCode.Split('-')[0]));

    /// <summary>The same rule in SQL over a location alias and its equipment alias, against the text[] parameter @serves.</summary>
    static string InZone(string loc, string eq) =>
        $"(CASE WHEN {eq}.equipment_code IS NOT NULL THEN {eq}.equipment_code = ANY (@serves) ELSE ({loc}.location_code = ANY (@serves) OR split_part({loc}.location_code, '-', 1) = ANY (@serves)) END)";

    /// <summary>The shipping exit (DOCK-1): a port location with no equipment. It opens no placement (J34), so it is never "occupied".</summary>
    public static string IsExit(string loc) => $"({loc}.location_kind = 'port' AND {loc}.equipment_id IS NULL)";

    const string Busy = """
        SELECT location_id FROM mcs.carrier_placements WHERE to_at IS NULL
        UNION SELECT to_location_id FROM mcs.transport_jobs WHERE status IN ('queued','assigned','moving')
        """;

    /// <summary>A wait before the next step with no process of its own (the window counts from the step right before): the tray rests on a REST-* position first.</summary>
    public static bool RestsFirst(TrayFacts t) =>
        t.WaitFromOp is not null && t.WaitFromOp == t.PrevOp && t.MinWaitS > 0 && !(t.LocationKind == "aging_position" && t.LocationEquipment is null);

    /// <summary>The move would take the tray to equipment that works it (a single machine's port or a long process's position): not a REST place, not the dock.</summary>
    public static bool ToProcess(TrayFacts t) => t.ProcessUnit != "shipment" && !RestsFirst(t);

    /// <summary>The destination for a waiting tray standing in the crane's zone (the caller has checked the lot and the pick location).</summary>
    public async Task<Plan> PlanAsync(NpgsqlConnection c, NpgsqlTransaction tx, TrayFacts t, string craneCode, long at, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object args) => new(sql, args, tx, cancellationToken: ct);
        var serves = line.Serves(craneCode)?.ToArray() ?? [];
        var op = t.NextOp!.Value;

        // The shipping step: the dock, an exit that is never occupied (J34). No lock: nothing is placed there.
        if (t.ProcessUnit == "shipment")
        {
            var dock = await c.QuerySingleOrDefaultAsync<(int Id, string Code)?>(Q($"""
                SELECT loc.location_id, loc.location_code FROM mcs.locations loc LEFT JOIN mdm.equipment e ON e.equipment_id = loc.equipment_id
                WHERE {IsExit("loc")} AND {InZone("loc", "e")} ORDER BY loc.location_code LIMIT 1
                """, new { serves }));
            return dock is { } d ? new Plan(d.Id, d.Code, "port", true, "", "") : Plan.None($"next_op={op};in_zone=0", "in_zone>=1");
        }

        var rest = RestsFirst(t);
        string candidates;
        if (rest)
        {
            candidates = $$"""
                SELECT loc.location_id AS Id, loc.location_code AS Code, loc.location_kind AS Kind
                FROM mcs.locations loc LEFT JOIN mdm.equipment e ON e.equipment_id = loc.equipment_id
                WHERE loc.location_kind = 'aging_position' AND loc.equipment_id IS NULL AND {{InZone("loc", "e")}} {0}
                ORDER BY loc.location_code
                """;
        }
        else
        {
            var qualified = (await c.QueryAsync<string>(Q(
                "SELECT e.equipment_code FROM mdm.equipment_capabilities k JOIN mdm.equipment e USING (equipment_id) WHERE k.op_id = @op AND k.valid @> @at::bigint",
                new { op = (short)op, at }))).ToList();
            if (t.LocationEquipment is { } here && qualified.Contains(here)) return Plan.None($"next_op={op};same_equipment={here}", "next_op_elsewhere");
            // A single machine works the tray on its port; a long process keeps it on one of its positions.
            candidates = $$"""
                SELECT loc.location_id AS Id, loc.location_code AS Code, loc.location_kind AS Kind
                FROM mdm.equipment_capabilities k
                JOIN mdm.equipment e ON e.equipment_id = k.equipment_id
                JOIN mcs.locations loc ON loc.equipment_id = e.equipment_id AND (e.equipment_type = 'single') = (loc.location_kind = 'equipment_port')
                WHERE k.op_id = @op AND k.valid @> @at::bigint AND {{InZone("loc", "e")}} {0}
                ORDER BY CASE WHEN e.equipment_type = 'single'
                              THEN (SELECT count(*) FROM wip.step_results s WHERE s.equipment_id = e.equipment_id AND s.run_state IN ('A','R')) ELSE 0 END,
                         e.equipment_code, loc.location_code
                """;
        }

        var tried = new List<int>();
        while (true)
        {
            var batch = (await c.QueryAsync<(int Id, string Code, string Kind)>(Q(
                string.Format(candidates, $"AND loc.location_id NOT IN ({Busy}) AND loc.location_id <> ALL (@tried)") + $" LIMIT {Batch}",
                new { op = (short)op, at, serves, tried = tried.ToArray() }))).ToList();
            if (batch.Count == 0) break;
            foreach (var (id, code, kind) in batch)
            {
                tried.Add(id);
                if (!await c.ExecuteScalarAsync<bool>(Q("SELECT pg_try_advisory_xact_lock(@id::bigint)", new { id }))) continue;
                // Locked: look again in a new statement. The candidate list may predate a commit that took the location.
                if (await c.ExecuteScalarAsync<bool>(Q($"SELECT @id NOT IN ({Busy})", new { id }))) return new Plan(id, code, kind, false, "", "");
            }
        }
        // Nothing free. Say whether the crane's zone has such locations at all (CRN-A01 at an OCV port for RT aging) or they are all taken.
        var any = await c.ExecuteScalarAsync<bool>(Q($"SELECT EXISTS ({string.Format(candidates, "")})", new { op = (short)op, at, serves }));
        return any ? Plan.None($"next_op={op};free=0", "free>=1") : Plan.None($"next_op={op};in_zone=0", "in_zone>=1");
    }
}
