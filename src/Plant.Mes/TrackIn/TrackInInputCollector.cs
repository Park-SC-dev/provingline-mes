using Dapper;
using Npgsql;
using Plant.Mes.Wms;
using ProvingLine.Contracts;

namespace Plant.Mes.TrackIn;

/// <summary>
/// Reads what the twelve conditions need, inside the Track-in transaction, after the lot lock and the ledger re-read, each value in its own new statement
/// (data-model 10장 "잠금 먼저, 읽기 나중"), so a request that waited for the lock sees what the winner committed.
/// The rules follow ui.why_blocked (0004) wherever it decides something: the checked operation, the Hold set, the time reference, the die link.
/// It only reads and takes the port's advisory lock (J34); it never writes. A value it cannot find is left empty and the evaluator answers CHECK_FAILED for it (R4).
/// </summary>
public static class TrackInInputCollector
{
    sealed record EquipmentRow(short Id, string Type, int Slots, string? Status);
    sealed record LotRow(long LotId, string Status, int Qty, long? UnitId, int? CarrierId, short ProductId, short NextOp, short? WaitFrom, int? MinWait, int? MaxWait);
    sealed record InputRow(long UnitId, string UnitCode, string? MaterialCode);
    sealed record ToolRow(int ToolId, string ToolCode, long StrokesUsed);

    public static async Task<TrackInInputs> CollectAsync(NpgsqlConnection c, NpgsqlTransaction tx, TrackInRequest r, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object? args = null) => new(sql, args, tx, cancellationToken: ct);
        var at = r.FactoryTs;

        var eq = await c.QuerySingleOrDefaultAsync<EquipmentRow>(Q("""
            SELECT e.equipment_id AS Id, e.equipment_type AS Type, e.slot_count AS Slots, s.status AS Status
            FROM mdm.equipment e LEFT JOIN eqp.equipment_states s USING (equipment_id) WHERE e.equipment_code = @code
            """, new { code = r.EquipmentCode }));
        short? eqId = eq?.Id;
        List<int> busy = eq is null ? [] : (await c.QueryAsync<int>(Q(
            "SELECT slot_no FROM wip.step_results WHERE equipment_id = @id AND run_state IN ('A','R') ORDER BY slot_no", new { id = eq.Id }))).ToList();

        // The lot and the route step it waits at. The wait window belongs to that step (ui.why_blocked reads it by route and operation, the same row).
        var lot = await c.QuerySingleOrDefaultAsync<LotRow>(Q("""
            SELECT l.lot_id AS LotId, l.status AS Status, l.qty AS Qty, l.unit_id AS UnitId, l.carrier_id AS CarrierId, l.product_id AS ProductId,
                   rs.op_id AS NextOp, rs.wait_from_op_id AS WaitFrom, rs.min_wait_s AS MinWait, rs.max_wait_s AS MaxWait
            FROM wip.lots l JOIN mdm.route_steps rs USING (route_id, step_no) WHERE l.lot_code = @lot
            """, new { lot = r.LotCode }));
        var newLot = lot is null && NewLots.MakesLot(r.OpId);
        if (lot is null && !newLot)
            return new TrackInInputs
            {
                LotCode = r.LotCode, EquipmentCode = r.EquipmentCode, RequestedOp = r.OpId, At = at, SlotNo = r.SlotNo, RequestToolCode = r.ToolCode,
                EquipmentStatus = eq?.Status, SlotCount = eq?.Slots ?? 0, BusySlots = busy, InputCodes = r.InputCodes,
            };

        int op = lot?.NextOp ?? r.OpId;
        int? productId = lot?.ProductId, routeId = null, waitFrom = lot?.WaitFrom, minWait = lot?.MinWait, maxWait = lot?.MaxWait;
        if (newLot)
        {
            (productId, routeId) = await NewLot.ProductAndRouteAsync(c, tx, op, ct);
            if (routeId is not null)
                (waitFrom, minWait, maxWait) = await c.QuerySingleAsync<(int?, int?, int?)>(Q(
                    "SELECT wait_from_op_id::int, min_wait_s, max_wait_s FROM mdm.route_steps WHERE route_id = @route AND op_id = @op", new { route = routeId, op = (short)op }));
        }

        // The tray: the lot's own, or the one a new lot asks for. An unknown tray code stays as code with no carrier (CARRIER_INVALID).
        int? carrierId = lot?.CarrierId;
        string? carrierCode = null;
        bool? usable = null;
        if (lot?.CarrierId is { } owned)
            (carrierCode, usable) = await c.QuerySingleAsync<(string, bool?)>(Q("SELECT carrier_code, is_usable FROM wip.carriers WHERE carrier_id = @id", new { id = owned }));
        else if (newLot && r.CarrierCode is { } asked)
        {
            carrierCode = asked;
            var row = await c.QuerySingleOrDefaultAsync<(int Id, bool Usable)?>(Q("SELECT carrier_id, is_usable FROM wip.carriers WHERE carrier_code = @code", new { code = asked }));
            if (row is { } found) (carrierId, usable) = (found.Id, found.Usable);
        }
        string? openLot = null;
        if (newLot && carrierId is { } trayForNew)
            openLot = await c.ExecuteScalarAsync<string?>(Q("SELECT lot_code FROM wip.lots WHERE carrier_id = @id AND closed_at IS NULL ORDER BY lot_id LIMIT 1", new { id = trayForNew }));
        List<long> bound = carrierId is null ? [] : (await c.QueryAsync<long>(Q(
            "SELECT unit_id FROM wip.carrier_bindings WHERE carrier_id = @id AND to_at IS NULL ORDER BY position", new { id = carrierId }))).ToList();

        // Declared inputs (run_inputs, S10), and which of them are material lots of which material.
        List<InputRow> inputs = r.InputCodes is null ? [] : (await c.QueryAsync<InputRow>(Q("""
            SELECT u.unit_id AS UnitId, u.unit_code AS UnitCode, m.material_code AS MaterialCode
            FROM wip.units u LEFT JOIN wip.material_lots ml USING (unit_id) LEFT JOIN mdm.materials m USING (material_id)
            WHERE u.unit_code = ANY (@codes) ORDER BY u.unit_id
            """, new { codes = r.InputCodes.ToArray() }))).ToList();
        List<string> unknown = r.InputCodes is null ? [] : r.InputCodes.Where(code => inputs.All(x => x.UnitCode != code)).Distinct().ToList();
        var inputIds = inputs.Select(x => x.UnitId).ToArray();
        // WMS (D7): what it knows about the declared raw material lots (released, expiry, FEFO). Read after the lot lock like everything else.
        var rawIds = inputs.Where(x => x.MaterialCode is not null).Select(x => x.UnitId).ToArray();
        var rawLots = rawIds.Length == 0 ? [] : await MaterialIssue.ReadAsync(c, tx, rawIds, at, ct);

        // Hold: one call of the one rule (data-model 10장, J26): tray bindings ∪ the lot's unit ∪ declared inputs, the lot, the equipment.
        var holdUnits = bound.Concat(lot?.UnitId is { } own ? new[] { own } : []).Concat(inputIds).Distinct().ToArray();
        var holds = (await c.QueryAsync<HoldRef>(Q("""
            SELECT hold_id AS HoldId, hold_kind AS HoldKind, scope_kind AS ScopeKind, reason_code AS ReasonCode
            FROM qual.active_holds(@units::bigint[], @lot::bigint, @eq::smallint)
            """, new { units = holdUnits, lot = lot?.LotId, eq = eqId }))).ToList();

        // When the wait began: the last Track-out at the wait_from operation; for P03 (no lot yet) the input batch's tank transfer (process-units 5장).
        long? reference = null;
        if (waitFrom is { } from)
        {
            if (lot is not null)
                reference = await c.ExecuteScalarAsync<long?>(Q(
                    "SELECT max(track_out_at) FROM wip.step_results WHERE lot_id = @lot AND op_id = @from AND run_state = 'D'", new { lot = lot.LotId, from = (short)from }));
            else if (from == 2)
                reference = await c.ExecuteScalarAsync<long?>(Q(
                    "SELECT max(transferred_at) FROM wip.vessel_transfers WHERE batch_unit_id = ANY (@units)", new { units = inputIds }));
        }

        var qualified = eqId is not null && await c.ExecuteScalarAsync<bool>(Q(
            "SELECT EXISTS (SELECT 1 FROM mdm.equipment_capabilities WHERE equipment_id = @eq AND op_id = @op AND valid @> @at::bigint)", new { eq = eqId, op = (short)op, at }));
        var recipe = await c.QuerySingleOrDefaultAsync<(int Id, int Version)?>(Q(
            "SELECT recipe_id, version FROM mdm.recipes WHERE op_id = @op AND valid @> @at::bigint ORDER BY version DESC, recipe_id LIMIT 1", new { op = (short)op, at }));
        // The checksum the equipment must hold for that version: its parameter rows, fixed with the version (0022).
        ushort? recipeChecksum = recipe is { } granted
            ? ProvingLine.Contracts.RecipeChecksum.Of(await c.QueryAsync<(string, double)>(Q(
                "SELECT parameter, target FROM mdm.recipe_parameters WHERE recipe_id = @id", new { id = granted.Id })))
            : null;
        // The same rows Track-out judges the cells with (J19), one per judged cell slot: one query for both, in CellJudge.
        var limits = await TrackOut.CellJudge.LimitsAsync(c, tx, op, at, ct);
        List<string> bom = productId is null ? [] : (await c.QueryAsync<string>(Q("""
            SELECT m.material_code FROM mdm.boms b JOIN mdm.materials m USING (material_id)
            WHERE b.product_id = @product AND b.op_id = @op AND b.valid @> @at::bigint ORDER BY m.material_code
            """, new { product = (short)productId.Value, op = (short)op, at }))).ToList();

        // Notching die: the one mounted at that time, and its limit only through a link of this equipment and this die (S11). No link: no limit.
        ToolRow? tool = null;
        double? toolLimit = null;
        if (op == Op.Notching && eqId is not null)
        {
            tool = await c.QuerySingleOrDefaultAsync<ToolRow>(Q("""
                SELECT t.tool_id AS ToolId, t.tool_code AS ToolCode, t.strokes_used AS StrokesUsed
                FROM eqp.tool_changes tc JOIN eqp.tools t USING (tool_id) WHERE tc.equipment_id = @eq AND tc.valid @> @at::bigint
                """, new { eq = eqId, at }));
            if (tool is not null)
                toolLimit = await c.ExecuteScalarAsync<double?>(Q("""
                    SELECT min(s.usl)
                    FROM mdm.control_plan_links k
                    JOIN mdm.control_plans p ON p.plan_id = k.plan_id AND p.characteristic = @strokes AND p.valid @> @at::bigint
                    JOIN mdm.spec_limits s ON s.op_id = p.op_id AND s.characteristic = p.characteristic AND s.valid @> @at::bigint
                    WHERE k.tool_id = @tool AND k.equipment_id = @eq AND k.valid @> @at::bigint
                    """, new { tool = tool.ToolId, eq = eqId, at, strokes = TrackInEvaluator.ToolStrokes }));
        }

        var pmDue = eqId is null ? null : await c.ExecuteScalarAsync<long?>(Q(
            "SELECT min(due_at) FROM eqp.pm_schedules WHERE equipment_id = @eq AND done_at IS NULL AND due_at <= @at", new { eq = eqId, at }));

        // A single machine's port (J20, J34): lock it the way the crane dispatch does, then see whether another tray holds it.
        string? portHeldBy = null;
        if (eq?.Type == "single" && carrierId is { } trayHere)
        {
            var port = await c.ExecuteScalarAsync<int?>(Q("SELECT location_id FROM mcs.locations WHERE location_code = @code", new { code = PortCode(r.EquipmentCode) }));
            if (port is { } portId)
            {
                await c.ExecuteAsync(Q("SELECT pg_advisory_xact_lock(@id::bigint)", new { id = portId }));
                portHeldBy = await c.ExecuteScalarAsync<string?>(Q("""
                    SELECT c.carrier_code FROM mcs.carrier_placements p JOIN wip.carriers c USING (carrier_id)
                    WHERE p.location_id = @port AND p.to_at IS NULL AND p.carrier_id <> @tray
                    """, new { port = portId, tray = trayHere }));
            }
        }

        // P23 takes out the cells MES alone made NG at the lot's latest P22 run: the tray did not drop them itself, its tester called them OK. Their
        // bindings ended at that Track-out (to_at = the readings' measured_at), on the positions they held.
        List<int>? sortOut = null;
        if (op == Op.FinalInspection && lot is not null && carrierId is { } sortTray)
        {
            var positions = (await c.QueryAsync<int>(Q("""
                SELECT b.position::int FROM wip.step_results s
                JOIN wip.cell_results r ON r.run_id = s.run_id AND r.op_id = 22 AND r.values_extra ->> 'mes_ng' = 'true'
                JOIN wip.carrier_bindings b ON b.unit_id = r.unit_id AND b.carrier_id = @tray AND b.to_at = r.measured_at
                WHERE s.run_id = (SELECT max(x.run_id) FROM wip.step_results x WHERE x.lot_id = @lot AND x.op_id = 22 AND x.run_state = 'D')
                ORDER BY 1
                """, new { lot = lot.LotId, tray = sortTray }))).ToList();
            if (positions.Count > 0) sortOut = positions;
        }

        var unitTaken = newLot && r.NewUnitCode is { } newUnit && (op is Op.Mixing or Op.Coating or Op.Notching)
            && await c.ExecuteScalarAsync<bool>(Q("SELECT EXISTS (SELECT 1 FROM wip.units WHERE unit_code = @code)", new { code = newUnit }));

        return new TrackInInputs
        {
            LotCode = r.LotCode, EquipmentCode = r.EquipmentCode, RequestedOp = r.OpId, At = at, SlotNo = r.SlotNo, RequestToolCode = r.ToolCode,
            RecipeHeld = r.RecipeHeld, RecipeChecksumHeld = r.RecipeChecksum, EquipmentType = eq?.Type,
            NewLot = newLot, LotFound = lot is not null, LotId = lot?.LotId, LotStatus = lot?.Status, NextOp = lot?.NextOp, LotQty = lot?.Qty,
            NewLotProductId = newLot ? productId : null, NewLotRouteId = routeId, NewUnitCode = newLot ? r.NewUnitCode : null, NewUnitTaken = unitTaken, CarrierOpenLot = openLot,
            EquipmentStatus = eq?.Status, SlotCount = eq?.Slots ?? 0, BusySlots = busy, PortHeldBy = portHeldBy,
            Holds = holds,
            WaitFromOp = waitFrom, MinWaitS = minWait, MaxWaitS = maxWait, ReferenceAt = reference,
            Qualified = qualified, RecipeId = recipe?.Id, RecipeVersion = recipe?.Version, RecipeChecksum = recipeChecksum, Limits = limits.Count == 0 ? null : limits, SortOut = sortOut,
            BomMaterials = bom, InputCodes = r.InputCodes, UnknownInputs = unknown, InputMaterials = inputs.Where(x => x.MaterialCode is not null).Select(x => x.MaterialCode!).Distinct().ToList(), RawLots = rawLots,
            CarrierCode = carrierCode, CarrierUsable = usable, BoundQty = bound.Count,
            MountedTool = tool?.ToolCode, StrokesUsed = tool?.StrokesUsed, ToolLimit = toolLimit, ToolAdd = newLot ? NewLots.CoilSheets : lot?.Qty ?? 0,
            PmDueAt = pmDue,
        };
    }

    /// <summary>The one port of a single machine (J20).</summary>
    public static string PortCode(string equipmentCode) => equipmentCode + "-PORT";
}
