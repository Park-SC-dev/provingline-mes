using Dapper;
using Npgsql;
using ProvingLine.Contracts;

namespace Plant.Mes.TrackIn;

/// <summary>
/// The lot a lot-making Track-in creates (J18): P01 slurry batch, P03 mother roll, P07 coil (each a new unit with the code the equipment issued) and P08 tray (on the request's tray).
/// Called only for a permission, after the ledger row, so a refusal never leaves a lot or a unit behind. The lot is born waiting; the Track-in then starts it like any other.
/// Product and route are the only ones there are (M1: VG-80P, route 1), the rule ui.why_blocked uses for a new lot; the evaluator refuses with CHECK_FAILED when there is not exactly one.
/// </summary>
public static class NewLot
{
    /// <summary>lot_kind and the unit rank of the unit it owns (mdm.unit_kinds); a tray lot owns its carrier instead.</summary>
    static (string Kind, short? Rank) Shape(int op) => op switch
    {
        1 => ("batch", 2),
        3 => ("roll", 3),
        7 => ("coil", 5),
        8 => ("tray", null),
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "이 공정의 Track-in은 lot을 만들지 않습니다"),
    };

    /// <summary>The only product, and the only route that has the operation. Null where there is none or more than one.</summary>
    public static async Task<(int? ProductId, int? RouteId)> ProductAndRouteAsync(NpgsqlConnection c, NpgsqlTransaction tx, int op, CancellationToken ct)
    {
        var product = await c.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT CASE WHEN count(*) = 1 THEN min(product_id)::int END FROM mdm.products", transaction: tx, cancellationToken: ct));
        var route = await c.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT CASE WHEN count(DISTINCT route_id) = 1 THEN min(route_id) END FROM mdm.route_steps WHERE op_id = @op", new { op = (short)op }, tx, cancellationToken: ct));
        return (product, route);
    }

    public static async Task<long> CreateAsync(NpgsqlConnection c, NpgsqlTransaction tx, TrackInRequest r, long txnNo, CancellationToken ct)
    {
        var (product, route) = await ProductAndRouteAsync(c, tx, r.OpId, ct);
        if (product is null || route is null)
            throw new InvalidOperationException($"공정 {r.OpId}의 새 lot에 쓸 제품이나 경로가 하나로 정해지지 않습니다. 평가기가 CHECK_FAILED로 막았어야 합니다.");
        var (kind, rank) = Shape(r.OpId);
        var qty = NewLots.InitialQty(r.OpId);

        long? unit = null;
        int? carrier = null;
        if (rank is { } unitRank)
            unit = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                "INSERT INTO wip.units (unit_code, unit_rank, born_at, born_txn_no) VALUES (@code, @rank, @at, @txnNo) RETURNING unit_id",
                new { code = r.NewUnitCode ?? throw new InvalidOperationException("새 물건 번호가 없습니다. 평가기가 CHECK_FAILED로 막았어야 합니다."), rank = unitRank, at = r.FactoryTs, txnNo },
                tx, cancellationToken: ct));
        else
            carrier = await c.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT carrier_id FROM wip.carriers WHERE carrier_code = @code", new { code = r.CarrierCode }, tx, cancellationToken: ct))
                ?? throw new InvalidOperationException($"트레이 {r.CarrierCode}가 없습니다. 평가기가 막았어야 합니다.");

        return await c.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id, carrier_id)
            SELECT @code, @kind, @product, @route, step_no, @qty, @qty, @at, @unit, @carrier FROM mdm.route_steps WHERE route_id = @route AND op_id = @op
            RETURNING lot_id
            """, new { code = r.LotCode, kind, product = (short)product.Value, route, qty, at = r.FactoryTs, unit, carrier, op = (short)r.OpId }, tx, cancellationToken: ct));
    }
}
