using System.Text.Json.Nodes;
using Plant.Mes.Wms;
using ProvingLine.Contracts;

namespace Plant.Mes.TrackIn;

/// <summary>
/// The decision on one Track-in. FailedMask has one bit per failed condition of the twelve (bit = display rank − 1), never the out-of-condition codes.
/// Reasons come primary first: the out-of-condition codes in their fixed order, then the conditions by display rank. InputsJson is what the decision was made on.
/// </summary>
public sealed record TrackInVerdict(bool Allow, string? PrimaryCode, int FailedMask, IReadOnlyList<Reason> Reasons, JsonObject InputsJson);

/// <summary>
/// The twelve conditions of the Track-in rule set as one pure function. Every condition is judged; the first failure does not stop the others.
/// Holds are not judged here: the rows come from qual.active_holds and this only sorts them into product (unit, lot) and equipment Holds.
/// ui.why_blocked is the read-only SQL copy of the same rules; a test compares the two over random states, so a rule changed here changes there too.
/// Observed/Expected carry codes and values, never prose: wording belongs to the display layer (mdm.block_reasons, M2).
/// </summary>
public static class TrackInEvaluator
{
    /// <summary>
    /// Stored with every decision. Change it whenever a rule changes, so an old decision can still be explained by the rules it was made with. TI-2: LOT_CLOSED.
    /// TI-3: RECIPE_MISMATCH, the recipe the equipment holds compared with the version granted and its parameters' checksum.
    /// TI-4 (WMS Task 2): MATERIAL_NOT_RELEASED, MATERIAL_EXPIRED and FEFO_VIOLATION for the raw material lots a Track-in declares (MaterialIssue.Judge); lots WMS released decide as before.
    /// </summary>
    public const string RuleVersion = "TI-4";

    /// <summary>The twelve codes in display rank order: the order in which they have to be solved for the next one to mean anything (A1).</summary>
    public static readonly IReadOnlyList<string> Ranked =
    [
        ReasonCodes.StepMismatch, ReasonCodes.Hold, ReasonCodes.EqpHold, ReasonCodes.MaxTime, ReasonCodes.NotQualified, ReasonCodes.NoRecipe,
        ReasonCodes.BomMismatch, ReasonCodes.CarrierInvalid, ReasonCodes.QtyMismatch, ReasonCodes.ToolLimit, ReasonCodes.PmDue, ReasonCodes.MinTime,
    ];

    /// <summary>
    /// Outside the twelve, these lead in this order. TXN_CONFLICT is decided by the ledger before any evaluation and is listed for the order only.
    /// RECIPE_MISMATCH (TI-3) is about what the machine holds, which ui.why_blocked cannot know, so it has no failed_mask bit; it comes after EQUIPMENT_STATE.
    /// </summary>
    static readonly string[] Outside = [ReasonCodes.AlreadyRunning, ReasonCodes.LotClosed, ReasonCodes.TxnConflict, ReasonCodes.NoLot, ReasonCodes.CheckFailed, ReasonCodes.EquipmentState, ReasonCodes.RecipeMismatch,
        ReasonCodes.MaterialNotReleased, ReasonCodes.MaterialExpired, ReasonCodes.FefoViolation];

    static readonly string[] Ready = ["standby", "productive"];

    /// <summary>The die strokes characteristic of the notching control plan (S11). Not a cell measurement, so never the spec of an answer.</summary>
    public const string ToolStrokes = "tool_strokes";

    public static int Bit(string code)
    {
        for (var i = 0; i < Ranked.Count; i++) if (Ranked[i] == code) return 1 << i;
        return 0;
    }

    public static TrackInVerdict Evaluate(TrackInInputs i)
    {
        var reasons = new List<Reason>();
        var json = Inputs(i);
        var lot = $"lot:{i.LotCode}";
        var equipment = $"equipment:{i.EquipmentCode}";
        var op = i.CheckedOp;

        // ── the equipment can take work: status, the slot asked for, the port of a single machine (outside the twelve, M0) ──
        if (i.EquipmentStatus is null || !Ready.Contains(i.EquipmentStatus))
            reasons.Add(new(ReasonCodes.EquipmentState, equipment, $"status={i.EquipmentStatus ?? "none"}", "status=standby|productive"));
        if (i.SlotNo > i.SlotCount)
            reasons.Add(new(ReasonCodes.EquipmentState, equipment, $"slot_no={i.SlotNo};slot_count={i.SlotCount}", $"slot_no<={i.SlotCount}"));
        else if (i.BusySlots.Contains(i.SlotNo))
            reasons.Add(new(ReasonCodes.EquipmentState, equipment, $"slot_no={i.SlotNo};slot=busy", $"slot_no={i.SlotNo};slot=free"));
        if (i.PortHeldBy is { } other)
            reasons.Add(new(ReasonCodes.EquipmentState, equipment, $"port_held_by={other}", "port=free"));

        // ── unknown lot at an operation that makes none: nothing to judge the twelve on (ui.why_blocked returns NO_LOT alone) ──
        if (!i.LotFound && !i.NewLot)
        {
            reasons.Add(new(ReasonCodes.NoLot, lot, $"lot_code={i.LotCode}", "lot_registered"));
            return Verdict(reasons, json);
        }

        // ── what a new lot needs to be made (J18), and declared inputs: missing means MES cannot judge (R4) ──
        if (i.NewLot)
        {
            if (i.NewLotProductId is null) reasons.Add(Unjudged(lot, "new_lot_product=none", "new_lot_product=only_one"));
            if (i.NewLotRouteId is null) reasons.Add(Unjudged(lot, $"new_lot_route=none;op_id={i.RequestedOp}", "new_lot_route=only_one"));
            if (op is Op.Mixing or Op.Coating or Op.Notching)
            {
                if (i.NewUnitCode is null) reasons.Add(Unjudged(lot, "new_unit_code=none", "new_unit_code=given"));
                else if (i.NewUnitTaken) reasons.Add(Unjudged(lot, $"new_unit_code=taken;unit={i.NewUnitCode}", "new_unit_code=unused"));
            }
            if (op == Op.Stacking && i.CarrierCode is null) reasons.Add(Unjudged(lot, "carrier_code=none", "carrier_code=given"));
            if (i.CarrierOpenLot is { } open) reasons.Add(Unjudged($"carrier:{i.CarrierCode}", $"carrier_open_lot={open}", "carrier_open_lot=none"));
        }
        if (i.UnknownInputs.Count > 0)
            reasons.Add(Unjudged(lot, $"unknown_inputs={string.Join(',', i.UnknownInputs)}", "inputs=registered"));

        // 1 STEP_MISMATCH. A new lot: the operation must make lots. An existing lot: waiting, and at the step whose operation is the one asked for.
        if (i.NewLot)
        {
            if (!NewLots.MakesLot(i.RequestedOp))
                reasons.Add(new(ReasonCodes.StepMismatch, lot, $"new_lot_op={i.RequestedOp}", $"new_lot_op={string.Join('|', NewLots.Ops)}"));
        }
        else
        {
            // A running lot is not waiting for this step: ALREADY_RUNNING leads, and the step condition fails as well (ui.why_blocked: STEP false).
            if (i.LotStatus == "running") reasons.Add(new(ReasonCodes.AlreadyRunning, lot, "status=running", "status=wait"));
            // A closed lot never runs again (TI-2): LOT_CLOSED leads so the equipment can tell it from a lot that is only not at this step yet.
            if (i.LotStatus == "closed") reasons.Add(new(ReasonCodes.LotClosed, lot, "status=closed", "status=wait"));
            var facts = new List<string>();
            if (i.LotStatus != "wait") facts.Add($"status={i.LotStatus}");
            if (i.RequestedOp != i.NextOp) facts.Add($"op_id={i.RequestedOp}");
            if (facts.Count > 0) reasons.Add(new(ReasonCodes.StepMismatch, lot, string.Join(';', facts), $"status=wait;op_id={i.NextOp?.ToString() ?? "none"}"));
        }

        // 2 HOLD, 3 EQP_HOLD. Rows of qual.active_holds; one reason per kind of target, listing every row.
        var product = i.Holds.Where(h => h.ScopeKind != "equipment").ToList();
        var machine = i.Holds.Where(h => h.ScopeKind == "equipment").ToList();
        if (product.Count > 0) reasons.Add(new(ReasonCodes.Hold, lot, HoldList(product), "active_holds=0"));
        if (machine.Count > 0) reasons.Add(new(ReasonCodes.EqpHold, equipment, HoldList(machine), "active_holds=0"));

        // 4 MAX_TIME and 12 MIN_TIME. Measured from the wait_from_op_id Track-out (P03: the tank transfer). A window without its start time cannot be judged.
        long? elapsed = null;
        if (i.MinWaitS is not null || i.MaxWaitS is not null)
        {
            if (i.ReferenceAt is not { } from)
                reasons.Add(Unjudged(lot, $"reference_at=none;wait_from_op={i.WaitFromOp?.ToString() ?? "none"}", "reference_at=found"));
            else
            {
                elapsed = i.At - from;
                if (i.MaxWaitS is { } max && elapsed > max)
                    reasons.Add(new(ReasonCodes.MaxTime, lot, $"elapsed_s={elapsed};from_op={i.WaitFromOp}", $"elapsed_s<={max}"));
                if (i.MinWaitS is { } min && elapsed < min)
                    reasons.Add(new(ReasonCodes.MinTime, lot, $"elapsed_s={elapsed};from_op={i.WaitFromOp}", $"elapsed_s>={min}"));
            }
        }

        // 5 NOT_QUALIFIED, 6 NO_RECIPE. Master data valid at At for the checked operation.
        if (!i.Qualified)
            reasons.Add(new(ReasonCodes.NotQualified, equipment, $"capability=none;op_id={op}", $"capability=valid;op_id={op}"));
        if (i.RecipeId is null)
            reasons.Add(new(ReasonCodes.NoRecipe, $"op:{op}", "recipe=none", "recipe=valid"));

        // RECIPE_MISMATCH (TI-3, outside the twelve). The equipment's recipe must be the version granted with that version's parameters (RecipeChecksum). Fails
        // closed (ruling G13): 0 and 0 is a mismatch, and so is a request that reports no recipe at all (version and checksum "none"); only an operation without
        // a recipe (NO_RECIPE above) and a crane are not compared. The one exception is the host option Mes:TrackIn:AcceptUnreportedRecipe (off by default,
        // on only where M0 equipment is served: the StackerV1 map has no recipe words), and the decision records it (recipe_unreported_accepted).
        var unreported = i.RecipeHeld is null && i.RecipeChecksumHeld is null;
        if (RecipeCompared(i) && !(unreported && i.AcceptUnreportedRecipe)
            && (i.RecipeHeld != i.RecipeVersion || i.RecipeChecksumHeld != i.RecipeChecksum))
            reasons.Add(new(ReasonCodes.RecipeMismatch, equipment, RecipeText(i.RecipeHeld, i.RecipeChecksumHeld), RecipeText(i.RecipeVersion, i.RecipeChecksum)));

        // 7 BOM_MISMATCH. Applies when the BOM has rows. Inputs not declared at all cannot be judged; declared but short is a mismatch.
        if (i.BomMaterials.Count > 0)
        {
            if (i.InputCodes is null)
                reasons.Add(Unjudged(lot, $"input_codes=none;bom={string.Join(',', i.BomMaterials)}", "input_codes=declared"));
            else if (i.BomMaterials.Except(i.InputMaterials).ToList() is { Count: > 0 } missing)
                reasons.Add(new(ReasonCodes.BomMismatch, lot, $"scanned={string.Join(',', i.InputMaterials.Distinct())}", $"need={string.Join(',', i.BomMaterials)};missing={string.Join(',', missing)}"));
        }

        // MATERIAL_NOT_RELEASED, MATERIAL_EXPIRED, FEFO_VIOLATION (TI-4, outside the twelve: WMS owns the raw stock, MES refuses what WMS has not released). One reason per lot
        // and kind, in the lots' order. A lot WMS released and has not expired, with no earlier-expiring available lot left out, adds nothing.
        reasons.AddRange(MaterialIssue.Judge(i.RawLots, i.At));

        // 8 CARRIER_INVALID. The lot's tray (a new lot: the request's tray). No tray: does not apply. A tray code that names no carrier is invalid too.
        if (i.CarrierCode is { } tray && i.CarrierUsable != true)
            reasons.Add(new(ReasonCodes.CarrierInvalid, $"carrier:{tray}", i.CarrierUsable is null ? "carrier=unknown" : "is_usable=false", "is_usable=true"));

        // 9 QTY_MISMATCH. An existing tray lot after stacking (P09 on): its quantity equals the cells bound to the tray now.
        if (!i.NewLot && i.CarrierCode is not null && op > Op.Stacking && i.LotQty != i.BoundQty)
            reasons.Add(new(ReasonCodes.QtyMismatch, lot, $"qty={i.LotQty};bound={i.BoundQty}", "qty=bound"));

        // 10 TOOL_LIMIT. Notching only. The die mounted at At must be the one the request names; its limit comes only through a link of this equipment and this die.
        // No link: not evaluated (the F1 path), recorded as "none". Judged against the mounted die even when the request named another, as ui.why_blocked does.
        if (op == Op.Notching)
        {
            var toolTarget = $"tool:{i.MountedTool ?? "none"}";
            if (i.MountedTool is null)
                reasons.Add(Unjudged(equipment, "mounted_tool=none", "mounted_tool=one"));
            else
            {
                if (i.RequestToolCode != i.MountedTool)
                    reasons.Add(Unjudged(toolTarget, $"tool_code={i.RequestToolCode ?? "none"}", $"tool_code={i.MountedTool}"));
                if (i.ToolLimit is { } limit && (i.StrokesUsed ?? 0) + i.ToolAdd > limit)
                    reasons.Add(new(ReasonCodes.ToolLimit, toolTarget, $"strokes_used={i.StrokesUsed};add={i.ToolAdd}", $"strokes<={limit}"));
            }
        }

        // 11 PM_DUE.
        if (i.PmDueAt is { } due)
            reasons.Add(new(ReasonCodes.PmDue, equipment, $"pm_due_at={due};overdue_s={i.At - due}", $"pm_due_at>{i.At}"));

        if (elapsed is not null) json["elapsed_s"] = elapsed;
        return Verdict(reasons, json);
    }

    /// <summary>The answer the equipment gets. Recipe, limits and the P23 sort-out positions only with a permission; the seconds still to wait only when MIN_TIME refused.</summary>
    public static TrackInResponse Answer(string txnId, TrackInInputs i, TrackInVerdict v)
    {
        long? retry = null;
        if (v.Reasons.Any(r => r.Code == ReasonCodes.MinTime) && i.ReferenceAt is { } from && i.MinWaitS is { } min) retry = min - (i.At - from);
        return new TrackInResponse(txnId, v.Allow ? HandshakeDecision.Allow : HandshakeDecision.Reject, v.Reasons,
            RecipeNo: v.Allow ? i.RecipeVersion : null, Limits: v.Allow ? i.Limits : null, RetryAfterS: retry, SortOut: v.Allow ? i.SortOut : null);
    }

    static Reason Unjudged(string target, string observed, string expected) => new(ReasonCodes.CheckFailed, target, observed, expected);

    /// <summary>The recipe is compared at all: the operation has one and the equipment is no crane.</summary>
    static bool RecipeCompared(TrackInInputs i) => i.RecipeId is not null && !ProvingLine.Contracts.Plc.PlcMap.IsCraneType(i.EquipmentType);

    static string RecipeText(int? version, int? checksum) => $"recipe_version={version?.ToString() ?? "none"};checksum={(checksum is { } c ? $"0x{c:X4}" : "none")}";

    static string HoldList(IEnumerable<HoldRef> holds) =>
        string.Join(";", holds.Select(h => $"hold_id={h.HoldId},kind={h.HoldKind},scope={h.ScopeKind},reason={h.ReasonCode}"));

    static TrackInVerdict Verdict(List<Reason> reasons, JsonObject json)
    {
        int Order(Reason r)
        {
            var outside = Array.IndexOf(Outside, r.Code);
            if (outside >= 0) return outside;
            for (var k = 0; k < Ranked.Count; k++) if (Ranked[k] == r.Code) return Outside.Length + k;
            return int.MaxValue;
        }
        var ordered = reasons.Select((r, n) => (r, n)).OrderBy(x => Order(x.r)).ThenBy(x => x.n).Select(x => x.r).ToList(); // stable: same-code reasons keep their order
        var mask = ordered.Aggregate(0, (m, r) => m | Bit(r.Code));
        return new TrackInVerdict(ordered.Count == 0, ordered.FirstOrDefault()?.Code, mask, ordered, json);
    }

    /// <summary>The values the conditions were judged on, for the decision record (A1 "값" layer, the A2 rehearsal input). Keys are stable; values are facts, not wording.</summary>
    static JsonObject Inputs(TrackInInputs i)
    {
        var o = new JsonObject
        {
            ["lot_code"] = i.LotCode,
            ["equipment"] = i.EquipmentCode,
            ["requested_op"] = i.RequestedOp,
            ["checked_op"] = i.CheckedOp,
            ["at"] = i.At,
            ["new_lot"] = i.NewLot,
            ["lot_found"] = i.LotFound,
            ["lot_status"] = i.LotStatus,
            ["lot_qty"] = i.LotQty,
            ["equipment_status"] = i.EquipmentStatus,
            ["slot_no"] = i.SlotNo,
            ["slot_count"] = i.SlotCount,
            ["busy_slots"] = new JsonArray(i.BusySlots.Select(s => (JsonNode)s).ToArray()),
            ["holds"] = new JsonArray(i.Holds.Select(h => (JsonNode)new JsonObject { ["hold_id"] = h.HoldId, ["kind"] = h.HoldKind, ["scope"] = h.ScopeKind, ["reason"] = h.ReasonCode }).ToArray()),
            ["wait_from_op"] = i.WaitFromOp,
            ["min_wait_s"] = i.MinWaitS,
            ["max_wait_s"] = i.MaxWaitS,
            ["reference_at"] = i.ReferenceAt,
            ["qualified"] = i.Qualified,
            ["recipe_id"] = i.RecipeId,
            ["recipe_version"] = i.RecipeVersion,
            ["bom"] = new JsonArray(i.BomMaterials.Select(m => (JsonNode)m).ToArray()),
            ["inputs"] = i.InputCodes is null ? null : new JsonArray(i.InputCodes.Select(c => (JsonNode)c).ToArray()),
            ["input_materials"] = new JsonArray(i.InputMaterials.Select(m => (JsonNode)m).ToArray()),
            ["carrier"] = i.CarrierCode,
            ["carrier_usable"] = i.CarrierUsable,
            ["bound_qty"] = i.BoundQty,
            ["pm_due_at"] = i.PmDueAt,
        };
        // What WMS said of each declared raw lot (TI-4); absent when none was declared, so decisions without raw lots keep their bytes.
        if (i.RawLots.Count > 0)
            o["raw_lots"] = new JsonArray(i.RawLots.Select(l => (JsonNode)new JsonObject { ["lot"] = l.UnitCode, ["stock"] = l.StockStatus, ["expires_at"] = l.ExpiresAt }).ToArray());
        if (i.NewLot)
        {
            o["new_unit_code"] = i.NewUnitCode;
            o["new_lot_product"] = i.NewLotProductId;
            o["new_lot_route"] = i.NewLotRouteId;
        }
        // What the equipment held and what MES expected (TI-3), when the request reports a recipe or the comparison applies to it; a decision the comparison never
        // concerned (no report, no recipe or a crane) keeps the TI-2 shape. A skip because of Mes:TrackIn:AcceptUnreportedRecipe says so.
        var reported = i.RecipeHeld is not null || i.RecipeChecksumHeld is not null;
        if (reported || RecipeCompared(i))
        {
            o["recipe_held"] = i.RecipeHeld;
            o["recipe_checksum_held"] = i.RecipeChecksumHeld;
            o["recipe_checksum"] = i.RecipeChecksum is { } sum ? (int)sum : null;
            if (!reported && i.AcceptUnreportedRecipe && RecipeCompared(i)) o["recipe_unreported_accepted"] = true;
        }
        if (i.CheckedOp == Op.Notching)
        {
            o["tool"] = i.MountedTool;
            o["request_tool"] = i.RequestToolCode;
            o["tool_used"] = i.StrokesUsed;
            o["tool_add"] = i.ToolAdd;
            o["tool_limit"] = i.ToolLimit is { } limit ? JsonValue.Create(limit) : JsonValue.Create("none");
        }
        // One row: its id under spec_limit_id, the shape of every decision stored before Task 3 (replayed decisions keep their bytes). More rows: every id, slot
        // order, as one array under spec_limit_ids, never both keys. Nothing reads these keys back in SQL; a reader takes spec_limit_ids, else [spec_limit_id].
        if (i.SortOut is { Count: > 0 } sortOut) o["sort_out"] = new JsonArray([.. sortOut.Select(p => (JsonNode)p)]); // P23 only, absent elsewhere (old decisions keep their bytes)
        if (i.Limits is [var spec]) o["spec_limit_id"] = spec.SpecLimitId;
        else if (i.Limits is { Count: > 1 } specs) o["spec_limit_ids"] = new JsonArray([.. specs.Select(l => (JsonNode)l.SpecLimitId)]);
        return o;
    }
}
