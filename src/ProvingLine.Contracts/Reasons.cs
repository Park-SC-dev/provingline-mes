namespace ProvingLine.Contracts;

/// <summary>One failed condition of any equipment transaction: stable Code for machines, Target what was checked, Observed/Expected as readable values.</summary>
public sealed record Reason(string Code, string Target, string Observed, string Expected);

/// <summary>
/// The answer to a handshake: a Track-in (TrackInResponse) or a crane's MoveRequest (MoveResponse). The equipment waits for it on the TrackInReq bit
/// and acts only on ALLOW; both carry the same three leading fields, so the Gateway and the PLC writer read them alike.
/// </summary>
public interface IHandshakeAnswer
{
    string TxnId { get; }
    string Decision { get; }
    IReadOnlyList<Reason> Reasons { get; }
}

/// <summary>Decision words of a handshake answer (IHandshakeAnswer). The equipment has not acted yet, so REJECT stops it.</summary>
public static class HandshakeDecision
{
    public const string Allow = "ALLOW";
    public const string Reject = "REJECT";
}

/// <summary>Decision words of a report answer (TxnResponse: Start, Track-out, MoveStart, MoveDone, equipment report). The equipment has already acted.</summary>
public static class TxnDecision
{
    public const string Accept = "ACCEPT";
    public const string Reject = "REJECT";
}

/// <summary>
/// Every refusal code, one list for all transactions: a code means the same thing wherever it appears (NO_LOT on a Track-in and on a MoveDone).
/// Codes are never renamed; new ones are only added. HostAnswer.Numbers gives each its PLC number.
/// </summary>
public static class ReasonCodes
{
    // The twelve Track-in conditions of the Track-in rule set, in display rank order (TrackInEvaluator.Ranked).
    public const string StepMismatch = "STEP_MISMATCH";
    public const string Hold = "HOLD";
    public const string EqpHold = "EQP_HOLD";
    public const string MaxTime = "MAX_TIME";
    public const string NotQualified = "NOT_QUALIFIED";
    public const string NoRecipe = "NO_RECIPE";
    public const string BomMismatch = "BOM_MISMATCH";
    public const string CarrierInvalid = "CARRIER_INVALID";
    /// <summary>Track-in: lot qty differs from the bound cells. Track-out: qty_in differs from good + bad (INV-Q1).</summary>
    public const string QtyMismatch = "QTY_MISMATCH";
    public const string ToolLimit = "TOOL_LIMIT";
    public const string PmDue = "PM_DUE";
    public const string MinTime = "MIN_TIME";

    // Outside the twelve (A1 "조건 밖 거부"; EQUIPMENT_STATE is the M0 code J28 keeps there): no failed_mask bit.
    public const string AlreadyRunning = "ALREADY_RUNNING";
    /// <summary>
    /// Track-in only: the lot is closed (every unit left it, e.g. MES made every cell NG at P22). It never runs again, so the equipment takes the tray off
    /// the line instead of asking again (FactorySim pulls it, Task 8 review). STEP_MISMATCH fails as well and comes after it.
    /// </summary>
    public const string LotClosed = "LOT_CLOSED";
    /// <summary>Same txn_id, different request hash. Any transaction kind.</summary>
    public const string TxnConflict = "TXN_CONFLICT";
    public const string NoLot = "NO_LOT";
    /// <summary>MES could not gather what it needs to judge, so it refuses (operator-features R4).</summary>
    public const string CheckFailed = "CHECK_FAILED";
    public const string EquipmentState = "EQUIPMENT_STATE";
    /// <summary>
    /// Track-in only: the recipe the equipment holds (version and RecipeChecksum of its parameters) is not the version MES grants with its parameters'
    /// checksum. Fails closed: 0 and 0 at an operation with a recipe is a mismatch too; only a crane and an operation without a recipe are not compared.
    /// </summary>
    public const string RecipeMismatch = "RECIPE_MISMATCH";

    // Start and Track-out.
    /// <summary>Start only: no run in state A for this lot on this equipment (recovery-matrix W×P, D×P, X×P; M3 adds the Hold).</summary>
    public const string NoGrantedRun = "NO_GRANTED_RUN";
    /// <summary>Track-out only: no run in state A or R for this lot on this equipment (recovery-matrix W×F, W×B, X×F, X×B end here; M3 adds the Hold or the proposal).</summary>
    public const string NoActiveRun = "NO_ACTIVE_RUN";
    /// <summary>The event is older than what it follows (the run's Track-in, the job's request). The database CHECK would refuse the row, so this is answered as a decision instead of a 500.</summary>
    public const string TimeOrder = "TIME_ORDER";
    /// <summary>Track-out only: a cell's reported OK/NG differs from MES's judgment with the same spec row (J19). The Gateway quarantines the record.</summary>
    public const string JudgeMismatch = "JUDGE_MISMATCH";

    // Moves and equipment reports [가정: the names; J36 gives each a PLC RejectNumber in docs/plc-map.md].
    /// <summary>MoveRequest: no free location for the tray's next step in this crane's zone, or the next step needs no move (same rack). Ask again later.</summary>
    public const string NoDestination = "NO_DESTINATION";
    /// <summary>MoveRequest, MoveDone: the tray stands, or the crane put it, outside the crane's serves (J40, both ends of a move in one crane's zone).</summary>
    public const string OutOfZone = "OUT_OF_ZONE";
    /// <summary>MoveStart, MoveDone: no job of this crane for the tray in the state the report needs (assigned for start, moving for done).</summary>
    public const string NoActiveJob = "NO_ACTIVE_JOB";
    /// <summary>The tray is not where the request says, the crane put it elsewhere than assigned, or another tray stands on the destination.</summary>
    public const string LocationMismatch = "LOCATION_MISMATCH";
    /// <summary>AlarmCleared or PmDone with nothing open to close (no open alarm of that code, no open PM schedule).</summary>
    public const string NothingOpen = "NOTHING_OPEN";
    /// <summary>ToolChanged names a die that is not registered or not in stock (mounted elsewhere or retired).</summary>
    public const string ToolInvalid = "TOOL_INVALID";

    // WMS (0026, D7): a raw material lot declared at a Track-in. Outside the twelve conditions, so they carry no failed_mask bit.
    /// <summary>Track-in: a declared raw lot is not released by WMS (still in incoming inspection, blocked by it, returned, or unknown to WMS).</summary>
    public const string MaterialNotReleased = "MATERIAL_NOT_RELEASED";
    /// <summary>Track-in: a declared raw lot is past its expiry at the Track-in time.</summary>
    public const string MaterialExpired = "MATERIAL_EXPIRED";
    /// <summary>Track-in: a lot still in the warehouse is declared while another available lot of the same material expires earlier and is not declared too.</summary>
    public const string FefoViolation = "FEFO_VIOLATION";
}
