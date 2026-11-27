using System.Text.Json.Serialization;

namespace ProvingLine.Contracts;

/// <summary>
/// Equipment asks permission to start a lot. TxnId must equal "{EquipmentCode}:{Seq:D6}" (6 digits is a minimum width).
/// The optional fields are M1 (J18, J36): the slot the lot goes into, the tray (P08 makes a tray lot on it), the mounted die (P07, required there),
/// the declared input units (run_inputs, at most six), the code of the unit a lot-making Track-in creates (P01 batch, P03 mother roll, P07 coil),
/// and the dry batch of a vacuum dryer (P06). Every field goes into the request hash.
/// RecipeHeld and RecipeChecksum are the recipe the equipment holds: its version and RecipeChecksum.Of its parameters, 0~65,535 each (PLC head words
/// 22 and 23). MES refuses a Track-in whose recipe is not the version it grants with that version's checksum (RECIPE_MISMATCH), 0 and 0 included. Both or
/// neither: every M1 map sends both. A request without them (the M0 contract: the StackerV1 map has no recipe words) is refused too at an operation with a
/// recipe, unless the MES host turned on Mes:TrackIn:AcceptUnreportedRecipe (off by default; on only where M0 equipment is served). Absent, they are left out
/// of the JSON and of the request hash, so an M0 request hashes as it did before they existed.
/// </summary>
public sealed record TrackInRequest(string TxnId, string EquipmentCode, long Seq, string LotCode, int OpId, long FactoryTs,
    int SlotNo = 1, string? CarrierCode = null, string? ToolCode = null, IReadOnlyList<string>? InputCodes = null, string? NewUnitCode = null, string? GroupCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RecipeHeld = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RecipeChecksum = null);

/// <summary>
/// Decision is "ALLOW" or "REJECT". A rejection is a normal decided answer (HTTP 200), never an error.
/// RecipeNo is the version of the recipe in force (ALLOW only). Limits are the spec rows of the operation's judged characteristics, one per cell slot
/// (SpecLimit.Slot), so the equipment judges each cell with the rows MES will judge it with at Track-out (J19); null when the operation judges nothing (P07).
/// A tray machine's answer holds at most three, a roll or batch machine's one (PlcMap.MaxLimitSlots). SortOut is the tray positions P23 must take out of the
/// tray (filled from Task 7 on; null until then and everywhere else). RetryAfterS is the factory seconds still missing when MIN_TIME refused (J36).
/// Revoked/RevokedBy appear only on a replay of an earlier ALLOW whose run has since ended (D or X, recovery-matrix 4): the equipment must treat it as a refusal.
/// RevokedBy is the txn_id of the ending transaction when one is recorded.
/// </summary>
public sealed record TrackInResponse(
    string TxnId, string Decision, IReadOnlyList<Reason> Reasons, int? RecipeNo,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Revoked = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RevokedBy = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SpecLimit>? Limits = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? RetryAfterS = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<int>? SortOut = null) : IHandshakeAnswer;

/// <summary>
/// One mdm.spec_limits row: its id, the characteristic, and the bounds in the characteristic's own unit (mdm.characteristics.uom). Slot is the cell slot the row
/// judges: 0 the cell value (CellReading.ValueNum), 1~4 extra k (CellReading.Extra1..Extra4); PlcUnits.CellSlots says which characteristic each slot carries.
/// </summary>
public sealed record SpecLimit(int SpecLimitId, string Characteristic, double? Lsl, double? Usl, int Slot = 0);

/// <summary>
/// What a lot-making Track-in creates (J18): the operations, and the size of the lot each one starts with. FactorySim reports Track-out quantities against
/// the same numbers, so they live here, beside the contract.
/// </summary>
public static class NewLots
{
    /// <summary>P01 batch, P03 mother roll, P07 coil, P08 tray. The same list as c_new_lot_ops in ui.why_blocked.</summary>
    public static readonly IReadOnlyList<int> Ops = [1, 3, 7, 8];

    /// <summary>Sheets in one notched coil = die strokes per coil (process-units chapter 2, P07). The same value as c_coil_sheets in ui.why_blocked.</summary>
    public const int CoilSheets = 30_000;

    /// <summary>Cells in one tray (process-units chapter 2, P08).</summary>
    public const int TrayCells = 24;

    /// <summary>Metres in one mother roll (process-units chapter 2, P03).</summary>
    public const int MotherRollM = 3_000;

    /// <summary>
    /// Kilograms in one slurry batch [가정]: one batch feeds one mother roll of about 3,000 cells, and the cathode recipe is about 0.83 kg per cell
    /// (config/line1.json materialLots: NCM 0.45 + CB 0.015 + PVDF 0.015 + NMP 0.35) = about 2,490 kg [계산], rounded. Both poles use it.
    /// </summary>
    public const int SlurryBatchKg = 2_500;

    public static bool MakesLot(int op) => Ops.Contains(op);

    /// <summary>initial_qty of the lot op creates.</summary>
    public static int InitialQty(int op) => op switch
    {
        1 => SlurryBatchKg,
        3 => MotherRollM,
        7 => CoilSheets,
        8 => TrayCells,
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "이 공정은 lot을 만들지 않습니다"),
    };
}
