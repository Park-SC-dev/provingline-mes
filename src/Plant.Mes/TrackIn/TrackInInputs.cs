using Plant.Mes.Wms;
using ProvingLine.Contracts;

namespace Plant.Mes.TrackIn;

/// <summary>An active Hold row as qual.active_holds returned it. The evaluator only sorts these rows into product and equipment Holds; it never decides what is held.</summary>
public sealed record HoldRef(long HoldId, string HoldKind, string ScopeKind, string ReasonCode);

/// <summary>
/// Everything the twelve conditions look at, gathered by <see cref="TrackInInputCollector"/> after the lot lock. No connection, no clock:
/// the evaluator is a function of this value alone, so live mode, lockstep mode, a pre-check and the change rehearsal (A2) can share it.
/// A value the collector could not gather stays empty (null, or the flag below says so) and the evaluator answers CHECK_FAILED for it (operator-features R4).
/// "Checked op" is the operation the conditions are judged for: the lot's next operation for an existing lot, the requested one for a new lot,
/// as in ui.why_blocked, so a wrong request still shows what the lot itself would need.
/// </summary>
public sealed record TrackInInputs
{
    // ── the request ──
    public required string LotCode { get; init; }
    public required string EquipmentCode { get; init; }
    public required int RequestedOp { get; init; }
    public required long At { get; init; }
    public int SlotNo { get; init; } = 1;
    /// <summary>The die the request names (P07). Compared with the mounted die.</summary>
    public string? RequestToolCode { get; init; }

    // ── the lot ──
    /// <summary>No lot carries the code and the requested operation makes lots (J18: P01, P03, P07, P08). Approval creates the lot.</summary>
    public bool NewLot { get; init; }
    /// <summary>An existing lot carries the code. Neither this nor NewLot: NO_LOT.</summary>
    public bool LotFound { get; init; }
    public long? LotId { get; init; }
    public string? LotStatus { get; init; }
    /// <summary>Operation of the lot's current route step (existing lot).</summary>
    public int? NextOp { get; init; }
    public int? LotQty { get; init; }

    // ── new lot only ──
    /// <summary>The only product and the only route that has the operation (M1: VG-80P, route 1). Null when there is none or more than one.</summary>
    public int? NewLotProductId { get; init; }
    public int? NewLotRouteId { get; init; }
    /// <summary>The unit code the request asks to create (P01, P03, P07).</summary>
    public string? NewUnitCode { get; init; }
    /// <summary>That unit code already exists, so the unit cannot be created.</summary>
    public bool NewUnitTaken { get; init; }
    /// <summary>The tray (P08) still holds an open lot, so a second one cannot open on it.</summary>
    public string? CarrierOpenLot { get; init; }

    /// <summary>The recipe the equipment reports it holds: version and RecipeChecksum. Null: the request reports none (the M0 contract), not compared.</summary>
    public int? RecipeHeld { get; init; }
    public int? RecipeChecksumHeld { get; init; }
    /// <summary>Mes:TrackIn:AcceptUnreportedRecipe (TrackInOptions): a request that reports no recipe is not compared. Off: it is RECIPE_MISMATCH.</summary>
    public bool AcceptUnreportedRecipe { get; init; }

    // ── equipment ──
    /// <summary>mdm.equipment.equipment_type. A crane (logistics) holds no recipe, so its recipe is never compared.</summary>
    public string? EquipmentType { get; init; }
    public string? EquipmentStatus { get; init; }
    public int SlotCount { get; init; } = 1;
    public IReadOnlyList<int> BusySlots { get; init; } = [];
    /// <summary>Another tray has an open placement on this single machine's port (J34), so this one cannot be placed there.</summary>
    public string? PortHeldBy { get; init; }

    // ── Holds: every row of qual.active_holds(bound units ∪ lot unit ∪ declared inputs, lot, equipment) ──
    public IReadOnlyList<HoldRef> Holds { get; init; } = [];

    // ── time window of the checked op's route step ──
    public int? WaitFromOp { get; init; }
    public int? MinWaitS { get; init; }
    public int? MaxWaitS { get; init; }
    /// <summary>When the wait started: the last Track-out at WaitFromOp (existing lot) or the input batch's tank transfer (P03). Null = not found.</summary>
    public long? ReferenceAt { get; init; }

    // ── master data at At ──
    public bool Qualified { get; init; }
    public int? RecipeId { get; init; }
    public int? RecipeVersion { get; init; }
    /// <summary>RecipeChecksum.Of the parameters (mdm.recipe_parameters) of RecipeId: what the equipment must report. Null when there is no recipe.</summary>
    public ushort? RecipeChecksum { get; init; }
    /// <summary>Spec rows of the checked op's judged cell slots, slot order, for the ALLOW answer (J19): CellJudge.LimitsAsync. Null: none.</summary>
    public IReadOnlyList<SpecLimit>? Limits { get; init; }
    /// <summary>
    /// P23 only: the tray positions to take out, those of the units MES alone made NG at the lot's latest P22 run (values_extra.mes_ng, OcvJudge), where the units
    /// sat until that Track-out ended their binding. Not a condition: it goes into the ALLOW answer (SortOut, PLC SortOutMask). Null: none, or not P23.
    /// </summary>
    public IReadOnlyList<int>? SortOut { get; init; }

    // ── inputs and BOM ──
    /// <summary>Material codes the BOM needs for the product and checked op at At. Empty: no BOM, the condition does not apply.</summary>
    public IReadOnlyList<string> BomMaterials { get; init; } = [];
    /// <summary>The declared input codes as sent. Null: the request declared none.</summary>
    public IReadOnlyList<string>? InputCodes { get; init; }
    /// <summary>Declared input codes that name no unit.</summary>
    public IReadOnlyList<string> UnknownInputs { get; init; } = [];
    /// <summary>Material codes of the declared inputs that are material lots.</summary>
    public IReadOnlyList<string> InputMaterials { get; init; } = [];
    /// <summary>WMS's facts about each declared raw material lot (TI-4, D7): stock status, expiry, earlier-expiring available lots left out. Empty when none was declared.</summary>
    public IReadOnlyList<RawLotFacts> RawLots { get; init; } = [];

    // ── carrier ──
    /// <summary>The tray the conditions judge: the lot's tray, or the request's tray for a new lot. Null: no tray, the carrier conditions do not apply.</summary>
    public string? CarrierCode { get; init; }
    /// <summary>Null when the tray code names no carrier.</summary>
    public bool? CarrierUsable { get; init; }
    /// <summary>Units bound to the tray now (open carrier_bindings).</summary>
    public int BoundQty { get; init; }

    // ── notching die (checked op 7 only) ──
    public string? MountedTool { get; init; }
    public long? StrokesUsed { get; init; }
    /// <summary>usl of the tool_strokes spec reached through a control plan link of this equipment and this die (S11). Null: no link, not evaluated (F1 path).</summary>
    public double? ToolLimit { get; init; }
    /// <summary>Strokes this run adds: a coil (NewLots.CoilSheets) for a new lot, the lot quantity otherwise (ui.why_blocked does the same).</summary>
    public long ToolAdd { get; init; }

    // ── PM ──
    /// <summary>Earliest open PM due at or before At.</summary>
    public long? PmDueAt { get; init; }

    public int CheckedOp => NewLot ? RequestedOp : NextOp ?? RequestedOp;
}
