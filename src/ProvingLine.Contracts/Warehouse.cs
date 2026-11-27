namespace ProvingLine.Contracts;

// Read models of the warehouse screen (ops-web, /warehouse): raw materials, finished goods and shipping, stock reconciliation. Times are factory seconds.

/// <summary>
/// The warehouse in one answer. PlanCellsPerHour is the plan rate days of cover are counted with (config supply.planCellsPerHour); null when the line file has no
/// supply block, and then no material has CoverDays. NextTruck is the earliest open ASN (inbound notice), null when none is announced. TruckInfoMissing: the line has a
/// supply block and factory time is past 30 hours, but no notice has arrived for more than 30 factory hours (the dock is off, or reads another line file).
/// </summary>
public sealed record WarehouseSummary(long AsOf, double? PlanCellsPerHour, IReadOnlyList<WarehouseMaterial> Materials, WarehouseTruck? NextTruck,
    IReadOnlyList<WarehouseReceipt> Receipts, WarehouseFinished Finished, WarehouseReconciliation Reconciliation, bool TruckInfoMissing = false);

/// <summary>
/// One raw material: open stock rows by status (quality = waiting for incoming inspection, available = released, blocked, issued = left the warehouse for the line),
/// with the lot count and the quantity in the material's unit. DailyNeed = plan rate x 24 x use per cell; CoverDays = (available + quality) / DailyNeed, rounded
/// down to 0.1 so a shown value never overstates the stock. ReadyDays counts only released, unexpired stock. NextNotice = the material's earliest open ASN.
/// </summary>
public sealed record WarehouseMaterial(string Code, string Uom, int AvailableLots, decimal AvailableQty, int QualityLots, decimal QualityQty, int BlockedLots, decimal BlockedQty,
    int IssuedLots, decimal IssuedQty, decimal? DailyNeed, double? CoverDays, WarehouseNotice? NextNotice, double? ReadyDays = null);

/// <summary>An open ASN of one material: LotCount = lots still to come (announced minus received).</summary>
public sealed record WarehouseNotice(string NoticeCode, int LotCount, decimal QtyPerLot, long Eta);

/// <summary>The next supplier truck: Eta factory second, Clock "HH:mm" on the factory calendar, DayOffset 0 = the same factory calendar day as AsOf, 1 = the next, and so on.</summary>
public sealed record WarehouseTruck(long Eta, string Clock, int DayOffset, int Materials, int Lots);

/// <summary>A lot a truck brought and what the incoming inspection said: pass, fail or pending (still in the lab).</summary>
public sealed record WarehouseReceipt(string LotCode, string Material, decimal Qty, long ReceivedAt, string Iqc, long? InspectedAt);

/// <summary>
/// Finished goods stock: trays (one stock unit per tray lot) available or blocked by a Hold, the warehouse slots in use, allocations not yet shipped,
/// and the last shipments with their cell counts.
/// </summary>
public sealed record WarehouseFinished(long AvailableUnits, long AvailableCells, long BlockedUnits, long BlockedCells, int SlotsTotal, int SlotsUsed, int ActiveAllocations,
    IReadOnlyList<WarehouseShipment> Shipments);

public sealed record WarehouseShipment(string Code, string Customer, long ShippedAt, int Cells);

/// <summary>Stock reconciliation: the newest run, the last few runs, the differences of the newest run, and how many runs there have been.</summary>
public sealed record WarehouseReconciliation(WarehouseRun? Last, IReadOnlyList<WarehouseRun> Recent, IReadOnlyList<WarehouseDiff> Diffs, long Runs);

public sealed record WarehouseRun(long RunId, long At, string Trigger, int Checked, int Diffs);

public sealed record WarehouseDiff(string Kind, string Unit, string? WmsLocation, string? MesLocation, string Note);
