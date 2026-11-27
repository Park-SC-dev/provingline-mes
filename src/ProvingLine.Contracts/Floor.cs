namespace ProvingLine.Contracts;

// Read models of the operator floor screens (ops-web). Times are factory seconds unless the name says Wall.

/// <summary>
/// One line overview: every operation with its queue, the equipment that needs a person, the last 24 factory hours against the 24 before,
/// how the machines are split by state, and the lots that have waited longest.
/// </summary>
public sealed record FloorOverview(long AsOf, IReadOnlyList<FloorOp> Ops, IReadOnlyList<FloorAlert> Alerts, FloorKpis Kpis, IReadOnlyList<FloorHour> Hours,
    FloorKpis Previous, IReadOnlyDictionary<string, int> EquipmentByStatus, IReadOnlyList<FloorWaitingLot> LongestWaiting);

/// <summary>A lot that is neither running nor held, with how long it has waited at its operation.</summary>
public sealed record FloorWaitingLot(string LotCode, string OpCode, long Qty, long Since, string? Location, string? LocationKind, string? LastReject);

/// <summary>Lots at an operation split by what they are doing; equipment counted by state.</summary>
public sealed record FloorOp(
    int OpId, string OpCode, string NameKo, string Zone, long Lots, long Cells, long Running, long Waiting, long Held,
    int Equipment, int EquipmentRunning, int EquipmentStopped, long? OldestWaitSince);

/// <summary>Something a person should look at. Kind is equipment_down, material_low, queue or held (material_low: Subject is the material code, OpId 0).</summary>
public sealed record FloorAlert(string Kind, string Severity, int OpId, string OpCode, string Subject, string Detail, long? Since);

public sealed record FloorKpis(long TrackOuts24h, long CellsJudged24h, long CellsNg24h, long WipCells, long ActiveHolds);

/// <summary>One factory hour: judged cells, NG cells and finished runs (Track-outs), oldest first.</summary>
public sealed record FloorHour(long HourStart, long Judged, long Ng, long TrackOuts);

/// <summary>Everything at one operation: its equipment and the lots there, with where each lot physically is.</summary>
public sealed record FloorOpDetail(long AsOf, FloorOp Op, IReadOnlyList<FloorEquipment> Equipment, IReadOnlyList<FloorLot> Lots, bool LotsTruncated);

public sealed record FloorEquipment(string Code, string Type, string? Pole, string Status, string CommStatus, long Since, string? CurrentLot, long? CurrentSince);

/// <summary>One machine: its state, the operation it serves and the lot on it now. AsOf is factory time of the newest transaction, as in FloorOverview.</summary>
public sealed record FloorEquipmentDetail(long AsOf, string Code, string Type, int OpId, string OpCode, string OpNameKo, string Status, string CommStatus, long Since, string? CurrentLot, long? CurrentSince);

public sealed record FloorLot(
    string LotCode, string Status, long Qty, string? Carrier, string? Location, string? LocationKind, string? Equipment,
    long Since, string? HoldReason, string? LastReject);

/// <summary>One lot: where it is now and every operation it went through.</summary>
public sealed record FloorLotDetail(
    long AsOf, string LotCode, string Kind, string Status, long Qty, long InitialQty, string? Carrier, string? Location, string? LocationKind,
    int? CurrentOpId, string? CurrentOpCode, string? CurrentOpName, long OpenedAt, long? ClosedAt,
    IReadOnlyList<FloorRun> Runs, IReadOnlyList<FloorHold> Holds);

public sealed record FloorRun(string OpCode, string NameKo, string Equipment, string RunState, long TrackInAt, long? TrackOutAt, long QtyIn, long? QtyGood, long? QtyNg);

public sealed record FloorHold(string Kind, string Status, string Reason, long PlacedAt, long? ReleasedAt);
