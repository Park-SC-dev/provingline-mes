using System.Text.Json;

namespace ProvingLine.Contracts;

/// <summary>A material the supplier delivers: per-cell use, lot size and the lots already in the warehouse at factory second 0 (the seed).</summary>
public sealed record SupplyMaterial(string Code, double PerCell, double LotQty, int SeedLots);

/// <summary>
/// config `supply` block (line 1 only; a line without it gets no trucks): one truck a day at DeliveryHourOfDay (factory clock), order-up-to CoverDays of the plan rate
/// times Margin, whole lots, incoming-inspection lab time IqcS, a fail rate of IqcFailPerMille out of 1000. Every number is [가정] (config supply._note).
/// ZeroClockS is the factory clock at factory second 0 (shiftStartClock), so "06:00" has a factory second.
/// </summary>
public sealed record SupplyConfig(int DeliveryHourOfDay, int CoverDays, double Margin, double PlanCellsPerHour, int IqcS, int IqcFailPerMille, int ZeroClockS,
    IReadOnlyList<SupplyMaterial> Materials);

/// <summary>
/// The supplier's schedule and the lab's verdicts as pure functions of the config (D1-D3): FactorySim (the physical truck, the lot entering its stock) and the live
/// dock service (the same truck told to WMS) both call these, so the two sides agree by construction. Nothing here reads a clock, a database or a random generator.
/// Day k (k = 1, 2, ...) is the k-th truck: ASN one day before it, the truck at factory second TruckAt(k), the lab verdict IqcS later.
/// </summary>
public static class Supply
{
    public const int DayS = 86_400;

    /// <summary>The config's supply block read from the whole file; null when the file has none. Materials come from materialLots[] (perCell, lotQty, lots = the seed).</summary>
    public static SupplyConfig? From(JsonElement root)
    {
        if (!root.TryGetProperty("supply", out var s) || s.ValueKind != JsonValueKind.Object) return null;
        var zero = 7 * 3600;
        if (root.TryGetProperty("shiftStartClock", out var clock) && clock.GetString() is { } text
            && TimeOnly.TryParseExact(text, "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t))
            zero = (int)t.ToTimeSpan().TotalSeconds;
        var materials = root.GetProperty("materialLots").EnumerateArray()
            .Select(m => new SupplyMaterial(m.GetProperty("material").GetString()!, m.GetProperty("perCell").GetDouble(), m.GetProperty("lotQty").GetDouble(), m.GetProperty("lots").GetInt32())).ToList();
        var c = new SupplyConfig(s.GetProperty("deliveryHourOfDay").GetInt32(), s.GetProperty("coverDays").GetInt32(), s.GetProperty("margin").GetDouble(),
            s.GetProperty("planCellsPerHour").GetDouble(), s.GetProperty("iqcS").GetInt32(), s.GetProperty("iqcFailPerMille").GetInt32(), zero, materials);
        if (c.DeliveryHourOfDay is < 0 or > 23 || c.CoverDays < 1 || c.Margin < 1 || c.PlanCellsPerHour <= 0 || c.IqcS < 0 || c.IqcFailPerMille is < 0 or > 1000)
            throw new InvalidDataException("config supply 값이 맞지 않습니다(시각 0~23, 보유 일수 ≥ 1, 여유 계수 ≥ 1, 계획 셀/시간 > 0, 검사 시간 ≥ 0, 불합격 0~1000‰).");
        return c;
    }

    /// <summary>The supply block of a config file; null when the file has none.</summary>
    public static SupplyConfig? Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        return From(doc.RootElement);
    }

    /// <summary>The seed's lot code too: ML-{material}-{nn}, two digits below 100, the plain number from 100 on.</summary>
    public static string LotCode(string material, int n) => $"ML-{material}-{(n < 100 ? n.ToString("D2") : n.ToString())}";

    /// <summary>Factory second of truck k (day k at DeliveryHourOfDay on the factory clock).</summary>
    public static long TruckAt(SupplyConfig c, int day) => (long)day * DayS - c.ZeroClockS + c.DeliveryHourOfDay * 3600L;

    /// <summary>The ASN of truck k goes out one day before the truck; the first one at second 0.</summary>
    public static long AsnAt(SupplyConfig c, int day) => Math.Max(0, TruckAt(c, day) - DayS);

    public static long IqcAt(SupplyConfig c, int day) => TruckAt(c, day) + c.IqcS;

    /// <summary>
    /// Lots the warehouse has received in all after truck k, the seed included (order-up-to, D1): enough that, at the plan rate, what has been used by the truck's
    /// arrival plus CoverDays x Margin more is covered. Never below the seed and never falling.
    /// </summary>
    public static int TotalLots(SupplyConfig c, SupplyMaterial m, int day)
    {
        if (day <= 0) return m.SeedLots;
        var usedByTruck = c.PlanCellsPerHour * (TruckAt(c, day) / 3600.0) * m.PerCell;
        var buffer = c.PlanCellsPerHour * 24 * c.CoverDays * m.PerCell * c.Margin;
        return Math.Max(m.SeedLots, (int)Math.Ceiling((usedByTruck + buffer) / m.LotQty - 1e-9));
    }

    /// <summary>Lots truck k brings of a material (D1, a pure function of k): the order-up-to total after k minus the total after k-1.</summary>
    public static int LotsForDay(SupplyConfig c, SupplyMaterial m, int day) => TotalLots(c, m, day) - TotalLots(c, m, day - 1);

    /// <summary>The number of the first lot truck k brings (numbering continues after the seed and the earlier trucks).</summary>
    public static int FirstLot(SupplyConfig c, SupplyMaterial m, int day) => TotalLots(c, m, day - 1) + 1;

    public static string NoticeCode(int day, string material) => $"ASN-{day:D3}-{material}";

    /// <summary>The ASNs of truck k: one per material that has lots in it.</summary>
    public static IEnumerable<InboundNotice> Notices(SupplyConfig c, int day)
    {
        foreach (var m in c.Materials)
            if (LotsForDay(c, m, day) is > 0 and var n)
            {
                var code = NoticeCode(day, m.Code);
                yield return new InboundNotice(WmsTxnIds.Notice(code), code, m.Code, n, (decimal)m.LotQty, TruckAt(c, day), AsnAt(c, day));
            }
    }

    /// <summary>The receipts of truck k, one per lot, materials in config order and lots in number order.</summary>
    public static IEnumerable<Receipt> Receipts(SupplyConfig c, int day)
    {
        foreach (var m in c.Materials)
        {
            var first = FirstLot(c, m, day);
            for (var i = 0; i < LotsForDay(c, m, day); i++)
            {
                var lot = LotCode(m.Code, first + i);
                yield return new Receipt(WmsTxnIds.Receive(lot), NoticeCode(day, m.Code), lot, "SUP-" + lot, m.Code, (decimal)m.LotQty, TruckAt(c, day));
            }
        }
    }

    /// <summary>The lab's verdicts for truck k, same order as <see cref="Receipts"/>, at TruckAt + IqcS.</summary>
    public static IEnumerable<IqcReport> Reports(SupplyConfig c, int day)
    {
        foreach (var r in Receipts(c, day))
            yield return new IqcReport(WmsTxnIds.Inspect(r.LotCode), r.LotCode, IqcResult.Of(r.LotCode, c.IqcFailPerMille).Passed, IqcAt(c, day));
    }

    /// <summary>The 8-hour reconciliation boundary at or before a factory second (D10).</summary>
    public const int ReconcileEveryS = 8 * 3600;
    public static long ReconcileBoundary(long factoryTs) => factoryTs / ReconcileEveryS * ReconcileEveryS;
}
