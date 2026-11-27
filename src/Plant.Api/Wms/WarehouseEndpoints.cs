using Dapper;
using Microsoft.Extensions.Options;
using Npgsql;
using ProvingLine.Contracts;

namespace Plant.Api.Wms;

/// <summary>The supply plan of the line file (config/line1.json, or Line:Config), read once: the plan rate days of cover are counted with. Null when the file has no supply block.</summary>
public sealed class SupplyPlan(IOptions<LineOptions> line)
{
    readonly Lazy<SupplyConfig?> _config = new(() =>
        Supply.Load(line.Value.Config is { Length: > 0 } p ? p : Plant.Mes.LineConfig.DefaultPath()));

    public SupplyConfig? Config => _config.Value;
}

/// <summary>
/// GET /api/v1/warehouse/summary: what the warehouse screen shows, read from WMS tables (inv.*) on the read-only connection. Days of cover use the plan rate of the line
/// file's supply block, the same one the supplier's trucks are sized with (Contracts Supply), so the screen and the simulator agree: cover = (available + in inspection)
/// quantity / (plan cells per hour x 24 x use per cell). Without a supply block there is no plan rate and no cover. The material_low alert on the line overview
/// uses released, unexpired stock for its three-day threshold (<see cref="MaterialsAsync"/>).
/// </summary>
public static class WarehouseEndpoints
{
    /// <summary>A material is low, and the line overview says so, when its cover is under this many days.</summary>
    public const double LowCoverDays = 3;

    const int ReceiptLimit = 12, ShipmentLimit = 8, RunLimit = 6, DiffLimit = 20;

    const string AsOfSql = "SELECT coalesce(max(factory_at)::bigint, 0) FROM audit.txn_log";

    /// <summary>Open raw stock rows per material by status. A material without any open row still gets a row of zeros.</summary>
    const string MaterialsSql = """
        SELECT m.material_code AS Code, m.uom AS Uom,
               count(*) FILTER (WHERE i.stock_status = 'available')::int AS AvailableLots, coalesce(sum(i.qty) FILTER (WHERE i.stock_status = 'available'), 0) AS AvailableQty,
               coalesce(sum(i.qty) FILTER (WHERE i.stock_status = 'available' AND ml.expires_at > @asOf), 0) AS ReadyQty,
               count(*) FILTER (WHERE i.stock_status = 'quality')::int AS QualityLots, coalesce(sum(i.qty) FILTER (WHERE i.stock_status = 'quality'), 0) AS QualityQty,
               count(*) FILTER (WHERE i.stock_status = 'blocked')::int AS BlockedLots, coalesce(sum(i.qty) FILTER (WHERE i.stock_status = 'blocked'), 0) AS BlockedQty,
               count(*) FILTER (WHERE i.stock_status = 'issued')::int AS IssuedLots, coalesce(sum(i.qty) FILTER (WHERE i.stock_status = 'issued'), 0) AS IssuedQty
        FROM mdm.materials m
        LEFT JOIN inv.inventory_units i ON i.material_id = m.material_id AND i.unit_kind = 'raw' AND i.closed_at IS NULL
        LEFT JOIN wip.material_lots ml ON ml.unit_id = i.unit_id
        GROUP BY m.material_id, m.material_code, m.uom ORDER BY m.material_id
        """;

    /// <summary>Open inbound notices (ASN), earliest first. LotCount = the lots still to come (announced minus already received).</summary>
    const string NoticesSql = """
        SELECT m.material_code AS Material, n.notice_code AS NoticeCode, (n.lot_count - n.lots_received)::int AS LotCount, n.qty_per_lot AS QtyPerLot, n.eta::bigint AS Eta
        FROM inv.inbound_notices n JOIN mdm.materials m USING (material_id)
        WHERE n.status = 'open' ORDER BY n.eta, n.notice_id
        """;

    /// <summary>The newest real receipts (a truck's lot; the seed stock was "received" before factory second 0) and the lab's verdict for each.</summary>
    const string ReceiptsSql = """
        SELECT u.unit_code AS LotCode, m.material_code AS Material, i.qty AS Qty, r.occurred_at::bigint AS ReceivedAt,
               CASE WHEN v.kind = 'qc_pass' THEN 'pass' WHEN v.kind = 'qc_fail' THEN 'fail' ELSE 'pending' END AS Iqc, v.occurred_at::bigint AS InspectedAt
        FROM inv.stock_ledger r
        JOIN inv.inventory_units i ON i.inv_unit_id = r.inv_unit_id
        JOIN wip.units u ON u.unit_id = i.unit_id
        JOIN wip.material_lots ml ON ml.unit_id = u.unit_id
        JOIN mdm.materials m ON m.material_id = ml.material_id
        LEFT JOIN LATERAL (SELECT x.kind, x.occurred_at FROM inv.stock_ledger x WHERE x.inv_unit_id = r.inv_unit_id AND x.kind IN ('qc_pass', 'qc_fail')
                           ORDER BY x.ledger_id DESC LIMIT 1) v ON true
        WHERE r.kind = 'receipt' AND r.occurred_at >= 0
        ORDER BY r.ledger_id DESC LIMIT @limit
        """;

    const string FinishedSql = """
        SELECT count(*) FILTER (WHERE stock_status = 'available') AS AvailableUnits, coalesce(sum(qty) FILTER (WHERE stock_status = 'available'), 0)::bigint AS AvailableCells,
               count(*) FILTER (WHERE stock_status = 'blocked') AS BlockedUnits, coalesce(sum(qty) FILTER (WHERE stock_status = 'blocked'), 0)::bigint AS BlockedCells,
               (SELECT count(*) FROM mcs.locations WHERE location_kind = 'warehouse_slot')::int AS SlotsTotal,
               count(*) FILTER (WHERE EXISTS (SELECT 1 FROM mcs.locations l WHERE l.location_id = i.location_id AND l.location_kind = 'warehouse_slot'))::int AS SlotsUsed,
               (SELECT count(*) FROM inv.allocations WHERE status IN ('active', 'picked'))::int AS ActiveAllocations
        FROM inv.inventory_units i WHERE i.unit_kind = 'fg' AND i.closed_at IS NULL
        """;

    const string ShipmentsSql = """
        SELECT s.shipment_code AS Code, c.name_ko AS Customer, s.shipped_at::bigint AS ShippedAt, (SELECT count(*) FROM inv.shipment_items x WHERE x.shipment_id = s.shipment_id)::int AS Cells
        FROM inv.shipments s JOIN mdm.customers c USING (customer_id) ORDER BY s.shipment_id DESC LIMIT @limit
        """;

    const string RunsSql = "SELECT run_id AS RunId, run_at::bigint AS At, trigger_kind AS Trigger, checked AS Checked, diffs AS Diffs FROM inv.reconciliation_runs ORDER BY run_id DESC LIMIT @limit";

    const string DiffsSql = """
        SELECT d.kind AS Kind, coalesce(u.unit_code, l.lot_code) AS Unit, wl.location_code AS WmsLocation, ml.location_code AS MesLocation, d.note AS Note
        FROM inv.reconciliation_diffs d
        JOIN inv.inventory_units i ON i.inv_unit_id = d.inv_unit_id
        LEFT JOIN wip.units u ON u.unit_id = i.unit_id
        LEFT JOIN wip.lots l ON l.lot_id = i.lot_id
        LEFT JOIN mcs.locations wl ON wl.location_id = d.wms_location_id
        LEFT JOIN mcs.locations ml ON ml.location_id = d.mcs_location_id
        WHERE d.run_id = @run ORDER BY d.diff_id LIMIT @limit
        """;

    sealed record MaterialRow(string Code, string Uom, int AvailableLots, decimal AvailableQty, decimal ReadyQty, int QualityLots, decimal QualityQty, int BlockedLots, decimal BlockedQty,
        int IssuedLots, decimal IssuedQty);

    sealed record NoticeRow(string Material, string NoticeCode, int LotCount, decimal QtyPerLot, long Eta);

    /// <summary>
    /// Raw materials with their stock and days of cover. A material with no stock row and no entry in the plan is left out (nothing to say about it).
    /// Cover is null for a material the plan does not list, or when there is no plan.
    /// </summary>
    public static async Task<List<WarehouseMaterial>> MaterialsAsync(NpgsqlConnection c, SupplyConfig? plan, long asOf, CancellationToken ct)
    {
        var rows = await c.QueryAsync<MaterialRow>(new CommandDefinition(MaterialsSql, new { asOf }, cancellationToken: ct));
        var notices = (await c.QueryAsync<NoticeRow>(new CommandDefinition(NoticesSql, cancellationToken: ct))).ToList();
        var result = new List<WarehouseMaterial>();
        foreach (var r in rows)
        {
            var planned = plan?.Materials.FirstOrDefault(m => m.Code == r.Code);
            var any = r.AvailableLots + r.QualityLots + r.BlockedLots + r.IssuedLots > 0;
            if (!any && planned is null) continue;
            decimal? need = planned is null ? null : (decimal)(plan!.PlanCellsPerHour * 24 * planned.PerCell);
            double? cover = need is > 0 ? Math.Floor((double)((r.AvailableQty + r.QualityQty) / need.Value) * 10) / 10 : null;
            double? readyDays = need is > 0 ? (double)(Math.Floor(r.ReadyQty / need.Value * 10) / 10) : null;
            var next = notices.FirstOrDefault(n => n.Material == r.Code);
            result.Add(new WarehouseMaterial(r.Code, r.Uom, r.AvailableLots, r.AvailableQty, r.QualityLots, r.QualityQty, r.BlockedLots, r.BlockedQty, r.IssuedLots, r.IssuedQty,
                need, cover, next is null ? null : new WarehouseNotice(next.NoticeCode, next.LotCount, next.QtyPerLot, next.Eta), readyDays));
        }
        return result;
    }

    /// <summary>The materials whose cover is under <see cref="LowCoverDays"/>, lowest first: what the line overview raises as material_low.</summary>
    public static async Task<List<(string Material, double Cover)>> LowMaterialsAsync(NpgsqlConnection c, SupplyConfig? plan, CancellationToken ct)
    {
        if (plan is null) return [];
        var asOf = await c.ExecuteScalarAsync<long>(new CommandDefinition(AsOfSql, cancellationToken: ct));
        var materials = await MaterialsAsync(c, plan, asOf, ct);
        return materials.Where(m => m.ReadyDays is < LowCoverDays).OrderBy(m => m.ReadyDays)
            .Select(m => (m.Code, m.ReadyDays!.Value)).ToList();
    }

    /// <summary>The next truck: the earliest open ASN's time, with how many materials and lots it carries. zeroClockS is the factory clock at factory second 0 (07:00 unless the file says otherwise).</summary>
    public static WarehouseTruck? NextTruck(IReadOnlyList<NoticeRowPublic> notices, long asOf, int zeroClockS)
    {
        if (notices.Count == 0) return null;
        var eta = notices.Min(n => n.Eta);
        var same = notices.Where(n => n.Eta == eta).ToList();
        var clock = (zeroClockS + eta) % 86_400;
        return new WarehouseTruck(eta, $"{clock / 3600:D2}:{clock % 3600 / 60:D2}", (int)((zeroClockS + eta) / 86_400 - (zeroClockS + asOf) / 86_400), same.Count, same.Sum(n => n.LotCount));
    }

    /// <summary>An open ASN as the truck calculation needs it.</summary>
    public sealed record NoticeRowPublic(long Eta, int LotCount);

    public static async Task<WarehouseSummary> BuildAsync(NpgsqlConnection c, SupplyConfig? plan, int zeroClockS, CancellationToken ct)
    {
        var asOf = await c.ExecuteScalarAsync<long>(new CommandDefinition(AsOfSql, cancellationToken: ct));
        var materials = await MaterialsAsync(c, plan, asOf, ct);
        var open = (await c.QueryAsync<NoticeRow>(new CommandDefinition(NoticesSql, cancellationToken: ct))).Select(n => new NoticeRowPublic(n.Eta, n.LotCount)).ToList();
        var receipts = (await c.QueryAsync<WarehouseReceipt>(new CommandDefinition(ReceiptsSql, new { limit = ReceiptLimit }, cancellationToken: ct))).ToList();
        var finished = await c.QuerySingleAsync<FinishedRow>(new CommandDefinition(FinishedSql, cancellationToken: ct));
        var shipments = (await c.QueryAsync<WarehouseShipment>(new CommandDefinition(ShipmentsSql, new { limit = ShipmentLimit }, cancellationToken: ct))).ToList();
        var runs = (await c.QueryAsync<WarehouseRun>(new CommandDefinition(RunsSql, new { limit = RunLimit }, cancellationToken: ct))).ToList();
        var diffs = runs.Count > 0
            ? (await c.QueryAsync<WarehouseDiff>(new CommandDefinition(DiffsSql, new { run = runs[0].RunId, limit = DiffLimit }, cancellationToken: ct))).ToList()
            : [];
        var total = await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM inv.reconciliation_runs", cancellationToken: ct));
        var lastNotice = await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT coalesce(max(created_at), -1)::bigint FROM inv.inbound_notices", cancellationToken: ct));
        return new WarehouseSummary(asOf, plan?.PlanCellsPerHour, materials, NextTruck(open, asOf, zeroClockS), receipts,
            new WarehouseFinished(finished.AvailableUnits, finished.AvailableCells, finished.BlockedUnits, finished.BlockedCells, finished.SlotsTotal, finished.SlotsUsed, finished.ActiveAllocations, shipments),
            new WarehouseReconciliation(runs.FirstOrDefault(), runs, diffs, total), TruckInfoMissing(plan, asOf, lastNotice));
    }

    /// <summary>Hours of factory time without a new notice after which the screen says "트럭 정보 없음".</summary>
    public const long TruckSilenceS = 30 * 3600;

    /// <summary>A line with a supply block gets an ASN every factory day. None for more than 30 factory hours (and the factory clock is past that) means the dock is not telling WMS.</summary>
    public static bool TruckInfoMissing(SupplyConfig? plan, long asOf, long lastNoticeAt) => plan is not null && asOf > TruckSilenceS && asOf - lastNoticeAt > TruckSilenceS;

    sealed record FinishedRow(long AvailableUnits, long AvailableCells, long BlockedUnits, long BlockedCells, int SlotsTotal, int SlotsUsed, int ActiveAllocations);

    public static IServiceCollection AddWarehouse(this IServiceCollection services)
    {
        services.AddSingleton<SupplyPlan>();
        return services;
    }

    public static IEndpointRouteBuilder MapWarehouse(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/warehouse/summary", async (Plant.Api.Ops.OpsData data, SupplyPlan plan, CancellationToken ct) =>
        {
            await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
            return Results.Ok(await BuildAsync(c, plan.Config, plan.Config?.ZeroClockS ?? Plant.Mes.LineConfig.DefaultShiftStartClockS, ct));
        });
        return app;
    }
}
