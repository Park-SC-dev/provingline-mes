using System.Text.Json.Serialization;

namespace ProvingLine.Contracts;

/// <summary>What MES did with an equipment transaction. Live mode turns it into an HTTP status, lockstep mode reads it directly.</summary>
public abstract record TxnOutcome
{
    /// <summary>The server decided. Json is the stored text, byte for byte.</summary>
    public sealed record Decided(string Json) : TxnOutcome;
    /// <summary>The request is malformed. The message says in Korean what to fix.</summary>
    public sealed record Invalid(string Message) : TxnOutcome;
    /// <summary>The server could not decide (lock contention, database down). The caller should retry the same request.</summary>
    public sealed record Unavailable(string Message) : TxnOutcome;
}

/// <summary>
/// Equipment says it started the granted run. Its own number: Track-in n, Start n+1, Track-out n+2, unless a number was lost before the wire.
/// FactoryTs is the time the equipment wrote into the record, so a Start that arrives late still carries the real start time.
/// </summary>
public sealed record StartRequest(string TxnId, string EquipmentCode, long Seq, string LotCode, int OpId, long FactoryTs);

/// <summary>
/// Equipment reports the result of a run. TxnId must equal "{EquipmentCode}:{Seq:D6}". The run is found by lot and equipment.
/// FactoryTs is the time the equipment wrote into the record; a resend carries the same value. QtyGood + QtyBad + QtyAbort must equal the run's qty_in.
/// The optional fields belong to the operations of process-units chapters 3 and 4; every field goes into the request hash:
/// ToolCode is the die of a notching run (P07, required there, INV-R5). FirstUnitNo is the first number of the units this Track-out creates:
/// slit rolls SLIT-{pole}-{n:D6} lane 1..4 (P05), stacks STACK-{n:D7} by tray position (P08), cells CELL-{n:D8} by tray position (P11).
/// Cells are the per-unit readings of a tray operation (P08..P23), one per tray position, judged again by MES (J19). Inputs are the quantities consumed
/// of the declared inputs where no BOM fixes them (P01 kg, P03). CoilSwitches name the stack where a stacker changed coils (P08). ToEquipmentCode is
/// the tank a mixer emptied into (P01). Summary is the run's summary values (roll, batch or tray, PlcUnits.SummarySlots of the operation); MES stores each in qual.run_measurements and judges it
/// where mdm.op_characteristics has a 'mes' row (SummaryJudge): an NG holds the lot and the lots made from it, it scraps nothing.
/// </summary>
public sealed record TrackOutRequest(string TxnId, string EquipmentCode, long Seq, string LotCode, int OpId, int QtyGood, int QtyBad, long FactoryTs,
    int QtyAbort = 0, string? ToolCode = null, long? FirstUnitNo = null, IReadOnlyList<CellReading>? Cells = null, IReadOnlyList<InputUse>? Inputs = null,
    IReadOnlyList<CoilSwitch>? CoilSwitches = null, string? ToEquipmentCode = null, IReadOnlyList<SummaryReading>? Summary = null);

/// <summary>
/// One tray position's reading (wip.cell_results). Result is the equipment's own judgment, "OK" or "NG", made with the spec rows of the Track-in answer;
/// ValueNum is slot 0, the cell value, in the characteristic's unit (mdm.characteristics.uom), Extra1..Extra4 slots 1~4, the operation's other values
/// (values_extra), each in its own characteristic's unit (PlcUnits.CellSlots). Extra3 and Extra4 are left out of the JSON when absent, so a reading without
/// them is the same bytes it was before they existed.
/// </summary>
public sealed record CellReading(int Pos, string Result, double? ValueNum, double? Extra1, double? Extra2,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Extra3 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Extra4 = null)
{
    /// <summary>The value of a slot: 0 ValueNum, k Extra k (SpecLimit.Slot names the slot a row judges).</summary>
    public double? Slot(int slot) => slot switch
    {
        0 => ValueNum,
        1 => Extra1,
        2 => Extra2,
        3 => Extra3,
        4 => Extra4,
        _ => throw new ArgumentOutOfRangeException(nameof(slot), slot, "셀 슬롯은 0(값)~4(보조4) 입니다."),
    };
}

/// <summary>How much of a declared input unit (wip.run_inputs) the run consumed, in the unit's own measure (P01 kg).</summary>
public sealed record InputUse(string UnitCode, double Qty);

/// <summary>
/// The stacker changed coils of one pole ("C" or "A") inside the stack at tray position Pos: SheetsFromFirst sheets came from the first coil, the rest
/// of the stack's sheets from the second. Stacks before Pos are all first coil, stacks after Pos all second coil (process-units chapter 3, mixed stack).
/// SheetsFromFirst 0 is a change on the stack boundary: the stack at Pos is wholly from the second coil (a coil of 30,000 sheets is exactly 750 stacks).
/// </summary>
public sealed record CoilSwitch(string Pole, int Pos, int SheetsFromFirst);

/// <summary>One summary value of a run (process-units chapter 4, e.g. P03 loading, P11 peel sample). Characteristic is an mdm.characteristics code.</summary>
public sealed record SummaryReading(string Characteristic, double Value);

/// <summary>
/// What a Track-out creates and counts (process-units chapters 2, 3, 7): the codes of the units it issues from FirstUnitNo and the sheets of one pole in one stack.
/// FactorySim issues the numbers (checkpoint chapter 2) and reports CoilSwitch against the same sheet count, so both live here, beside the contract.
/// </summary>
public static class TrackOutUnits
{
    /// <summary>Lanes a slitter cuts a mother roll into (process-units chapter 2, P05).</summary>
    public const int SlitLanes = 4;

    /// <summary>Cells one notched coil feeds (process-units chapter 2: coil 750 cells).</summary>
    public const int CellsPerCoil = 750;

    /// <summary>Sheets of one pole in one stack [계산: 30,000 sheets / 750 cells = 40].</summary>
    public const int SheetsPerStack = NewLots.CoilSheets / CellsPerCoil;

    /// <summary>Slit roll of lane 1..4: the coil format (COIL-극-6자리) with the slitter's pole [가정: process-units chapter 7 has no slit roll format].</summary>
    public static string SlitRoll(string pole, long no) => $"SLIT-{pole}-{no:D6}";

    /// <summary>STACK-7자리 (process-units chapter 7). Tray position p gets FirstUnitNo + p − 1.</summary>
    public static string Stack(long no) => $"STACK-{no:D7}";

    /// <summary>CELL-8자리 (process-units chapter 7). Tray position p gets FirstUnitNo + p − 1.</summary>
    public static string Cell(long no) => $"CELL-{no:D8}";

    /// <summary>The lot of a slit roll a slitter creates [가정: the "LOT-" prefix the coil lots of the tests and FactorySim use].</summary>
    public static string LotOf(string unitCode) => "LOT-" + unitCode;
}

/// <summary>
/// Answer to a Start or a Track-out. Decision is "ACCEPT" or "REJECT". A rejection is a normal decided answer (HTTP 200) and is stored;
/// the Gateway quarantines it, it never goes back to the equipment, because the equipment has already acted.
/// </summary>
public sealed record TxnResponse(string TxnId, string Decision, IReadOnlyList<Reason> Reasons);

/// <summary>Plant.Api stamps every response. A verdict without the stamp came from something else on the port, and is not a verdict.</summary>
public static class ServiceStamp
{
    public const string Header = "X-PL-Service";
    public const string PlantApi = "plant-api";
}
