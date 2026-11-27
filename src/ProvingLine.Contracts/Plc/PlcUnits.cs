namespace ProvingLine.Contracts.Plc;

/// <summary>
/// Tag units (J9, J36, process-units chapter 9): each machine reports a value in its own tag unit and scale, and both readers of PLC memory (the Gateway and lockstep's
/// DirectChannel) turn the raw integer into the characteristic's canonical unit with the one function here. The canonical unit of a measured characteristic is its
/// mdm.characteristics.uom; FactorySim judges a cell with the value this function gives back from the integer it wrote (Quantize), because MES judges exactly that
/// value with an exact double comparison (CellJudge) and anything else is a JUDGE_MISMATCH at a limit.
/// A raw value is turned back by one division by a power of ten (raw / 10.0, never raw × 0.1: 2062 × 0.1 is 206.20000000000002), after an exact integer multiplication
/// where the tag unit needs one (m/s to m/min is × 60).
/// </summary>
public static class PlcUnits
{
    /// <summary>The raw value meaning "no value" in an int32 area (a cell without a reading, an open limit). The usable range is ±2,147,483,647.</summary>
    public const int NoInt32 = int.MinValue;

    /// <summary>The raw value meaning "no value" in an int16 area (an empty extra). The usable range is ±32,767.</summary>
    public const short NoInt16 = short.MinValue;

    /// <summary>Raw counts per unit where nothing else is said: three decimals [가정, J36].</summary>
    public const double DefaultScale = 1000;

    /// <summary>OCV keeps five decimals of a volt, 10 µV (P2 Task 3; J36 had four): the resolution of the Hioki BT3562A's 6 V range [V]. 3.55 V is 355,000 counts, so the value sits in an int32 cell word, never an int16 extra.</summary>
    public const double OcvScale = 100_000;

    /// <summary>The units of mdm.characteristics (0002_master_data.sql), the same rows; Line1_seed_units_limits_and_codes_fit_the_maps compares them with the database.</summary>
    static readonly Dictionary<string, string> Mdm = new(StringComparer.Ordinal)
    {
        ["burr_um"] = "um", ["stack_error_um"] = "um", ["align_mean_um"] = "um", ["align_max_abs_um"] = "um", ["sep_tension_n"] = "N", ["hipot_leak_ma"] = "mA", ["ir_mohm"] = "MOhm", ["test_voltage_v"] = "V", ["leak_ua"] = "uA", ["overhang_min_um"] = "um", ["weld_mohm"] = "mOhm", ["seal_score"] = "score", ["fill_g"] = "g",
        ["charge_ah"] = "Ah", ["weight_loss_g"] = "g", ["discharge_ah"] = "Ah", ["soc_ah"] = "Ah", ["ocv1_v"] = "V", ["ocv2_v"] = "V", ["ocv_drop_v"] = "V", ["k_value"] = "mV/day",
        ["final_score"] = "score", ["tool_strokes"] = "strokes",
        ["seal_temp_c"] = "degC", ["seal_pressure_mpa"] = "MPa", ["seal_time_s"] = "s", ["vis_ng_code"] = "code", ["thickness_mm"] = "mm", ["weight_g"] = "g",
        ["acir_mohm"] = "mOhm", ["t_c"] = "degC",
        ["end_v"] = "V", ["max_temp_c"] = "degC", ["coulombic_eff"] = "ratio",
        // P2 Task 6 (0021): the weld window of P10, the weighing of P12, the vacuum and second seal of P17
        ["weld_time_ms"] = "ms", ["weld_energy_j"] = "J", ["amplitude_um"] = "um", ["post_height_mm"] = "mm",
        ["pre_weight_g"] = "g", ["post_weight_g"] = "g", ["vacuum_kpa"] = "kPa", ["seal2_temp_c"] = "degC",
        // the Summary values (SummarySlots, process-units chapter 4): in mdm.characteristics since 0016, so qual.run_measurements and op_characteristics can name
        // them. Names and units are this project's [가정]; N/15mm is the peel force per 15 mm strip width
        ["line_speed_m_min"] = "m/min", ["thickness_um"] = "um", ["width_mm"] = "mm",
        ["loading_mg_cm2"] = "mg/cm2", ["loading_min_mg_cm2"] = "mg/cm2", ["loading_max_mg_cm2"] = "mg/cm2", ["loading_sd_mg_cm2"] = "mg/cm2",
        ["loading_profiles"] = "count", ["ng_length_m"] = "m", ["porosity_pct"] = "%", ["density_g_cm3"] = "g/cm3", ["tab_ng_count"] = "count",
        ["solid_pct"] = "%", ["viscosity_cp"] = "cP", ["moisture_ppm"] = "ppm", ["dew_point_c"] = "degC", ["peel_n_15mm"] = "N/15mm",
        ["temp_avg_c"] = "degC", ["temp_min_c"] = "degC", ["temp_max_c"] = "degC", ["duration_s"] = "s",
        // P15's count of charge curve files written for the Track-out (P2 Task 5, 0020): the flag MES links curve_uri by
        ["curve_count"] = "count",
    };

    static readonly Dictionary<string, string> All = Mdm;

    /// <summary>Every characteristic a PLC field can carry and its canonical unit.</summary>
    public static IReadOnlyDictionary<string, string> CanonicalUnits => All;

    /// <summary>The mdm.characteristics codes (the Summary values among them since 0016).</summary>
    public static IReadOnlyCollection<string> MdmCharacteristics => Mdm.Keys;

    public static string? CanonicalUnit(string? characteristic) => characteristic is not null && All.TryGetValue(characteristic, out var u) ? u : null;

    /// <summary>
    /// What a tray operation reports per cell, slot by slot (config/line1.json measure[], keyed by op and characteristic, each with its slot;
    /// Cell_characteristics_are_the_config_measurements keeps the two equal). [0] is the cell value (CellReading.ValueNum, the int32 of the cell block), [k] extra k
    /// (int16, k = 1..PlcMap.MaxCellExtras). A slot's spec row, when it has one, is a limit slot of the Track-in answer (J19). Aging operations (P13, P16, P21) report
    /// no cell value. P08 reports three (align_mean_um, align_max_abs_um, sep_tension_n), P09 four (ir_mohm, test_voltage_v, leak_ua, overhang_min_um: the X-ray
    /// head of the combined Hi-pot station [가정] reads the stack's smallest overhang, judged from below), P11 three (seal_temp_c,
    /// seal_pressure_mpa, seal_time_s), P20 three (ocv1_v, acir_mohm, t_c: the OCV1 reading with the cell's ACIR and the measuring temperature T1), P22 three
    /// (ocv2_v, acir_mohm, t_c: the OCV2 tester's single reading; MES derives the drop and K, OcvJudge), P23 three (vis_ng_code, thickness_mm, weight_g), P15 four
    /// (charge_ah, end_v, max_temp_c, coulombic_eff: the formation step summary; the charge stays in slot 0 because RACK-07 sends it in mAh ×10, which
    /// no int16 extra holds at 92 Ah), P10 four (weld_time_ms, weld_energy_j, amplitude_um, post_height_mm: the ultrasonic weld's signature; the weld
    /// resistance weld_mohm is retired), P12 four (fill_g, pre_weight_g, post_weight_g = pre + fill, vacuum_kpa), P17 three (weight_loss_g, vacuum_kpa,
    /// seal2_temp_c); the others have the cell value only.
    /// </summary>
    public static IReadOnlyDictionary<int, IReadOnlyList<string>> CellSlots { get; } = new Dictionary<int, IReadOnlyList<string>>
    {
        [8] = ["align_mean_um", "align_max_abs_um", "sep_tension_n"], [9] = ["ir_mohm", "test_voltage_v", "leak_ua", "overhang_min_um"], [10] = ["weld_time_ms", "weld_energy_j", "amplitude_um", "post_height_mm"], [11] = ["seal_temp_c", "seal_pressure_mpa", "seal_time_s"], [12] = ["fill_g", "pre_weight_g", "post_weight_g", "vacuum_kpa"], [14] = ["charge_ah"], [15] = ["charge_ah", "end_v", "max_temp_c", "coulombic_eff"],
        [17] = ["weight_loss_g", "vacuum_kpa", "seal2_temp_c"], [18] = ["discharge_ah"], [19] = ["soc_ah"], [20] = ["ocv1_v", "acir_mohm", "t_c"], [22] = ["ocv2_v", "acir_mohm", "t_c"], [23] = ["vis_ng_code", "thickness_mm", "weight_g"],
    };

    /// <summary>
    /// What an operation reports once per run in the Summary words of its map (P2 Task 1, process-units chapter 4), slot by slot: [0] is Summary slot 1. The same
    /// characteristic can sit in another slot at another operation (line_speed_m_min is P03 slot 7, P04 slot 4, P05 slot 2), so a Summary slot is read by its
    /// operation, never by its map alone. mdm.op_characteristics holds the same rows (area 'summary', Op_characteristics_match_summary_slots); MES stores every
    /// value in qual.run_measurements and judges the ones it has a 'mes' row for (SummaryJudge). Values: P03/P04/P05 Task 2, P08's dew point and the aging temperatures
    /// (P13, P16, P21: average, minimum, maximum, stay) Task 8; in Task 1 only P11's peel sample is produced (FactorySim TrayMachine). P15 slot 1 is curve_count (P2 Task 5, ruling G6): how many charge curve files
    /// the Track-out wrote, every reading's or 0, sent only with curves on (FactorySim:Curves:Root), recorded only.
    /// </summary>
    public static IReadOnlyDictionary<int, IReadOnlyList<string>> SummarySlots { get; } = new Dictionary<int, IReadOnlyList<string>>
    {
        [1] = ["solid_pct", "viscosity_cp"],
        [3] = ["loading_mg_cm2", "loading_min_mg_cm2", "loading_max_mg_cm2", "loading_sd_mg_cm2", "loading_profiles", "thickness_um", "line_speed_m_min", "ng_length_m"],
        [4] = ["thickness_um", "porosity_pct", "density_g_cm3", "line_speed_m_min"],
        [5] = ["width_mm", "line_speed_m_min"],
        [6] = ["moisture_ppm"],
        [7] = ["tab_ng_count"],
        [8] = ["dew_point_c"],
        [11] = ["peel_n_15mm"],
        [13] = ["temp_avg_c", "temp_min_c", "temp_max_c", "duration_s"],
        [15] = ["curve_count"],
        [16] = ["temp_avg_c", "temp_min_c", "temp_max_c", "duration_s"],
        [21] = ["temp_avg_c", "temp_min_c", "temp_max_c", "duration_s"],
    };

    /// <summary>The characteristic op reports in Summary slot (1-based); null where it has no such slot.</summary>
    public static string? SummarySlotCharacteristic(int op, int slot) =>
        SummarySlots.TryGetValue(op, out var slots) && slot >= 1 && slot <= slots.Count ? slots[slot - 1] : null;

    /// <summary>The characteristic of op's cell value (slot 0); null where op reports none.</summary>
    public static string? CellCharacteristic(int op) => CellSlotCharacteristic(op, 0);

    /// <summary>The characteristic slot carries at op (0 the cell value, k extra k); null where op has no such slot.</summary>
    public static string? CellSlotCharacteristic(int op, int slot) =>
        CellSlots.TryGetValue(op, out var slots) && slot >= 0 && slot < slots.Count ? slots[slot] : null;

    /// <summary>
    /// The scale a map starts with for every characteristic: three decimals in the canonical unit, OCV five (the drop ocv_drop_v too, in the volts of the values it
    /// is the difference of; MES judges it since Task 7, so no PLC word carries it). config/line1.json scales[] changes it per machine.</summary>
    public static IReadOnlyDictionary<string, PlcScale> DefaultScales { get; } =
        All.ToDictionary(x => x.Key, x => new PlcScale(x.Key is "ocv1_v" or "ocv2_v" or "ocv_drop_v" ? OcvScale : DefaultScale, x.Value), StringComparer.Ordinal);

    /// <summary>Tag unit → canonical unit as an exact fraction: value = raw × Mul / (Scale × Div). Only these conversions exist; a map with any other is refused.</summary>
    static readonly Dictionary<(string From, string To), (long Mul, long Div)> Factors = new()
    {
        [("m/s", "m/min")] = (60, 1),
        [("mm/s", "m/min")] = (60, 1000),
        [("mV", "V")] = (1, 1_000),
        [("uV", "V")] = (1, 1_000_000),
        [("uA", "mA")] = (1, 1_000),
        [("mAh", "Ah")] = (1, 1_000),
        [("mg", "g")] = (1, 1_000),
        [("min", "s")] = (60, 1),
        [("ms", "s")] = (1, 1_000),
        [("s", "ms")] = (1_000, 1),
    };

    /// <summary>The conversions in Factors, for docs/plc-map.md.</summary>
    public static IEnumerable<(string From, string To, long Mul, long Div)> Conversions => Factors.Select(x => (x.Key.From, x.Key.To, x.Value.Mul, x.Value.Div));

    public static bool CanConvert(string from, string to) => from == to || Factors.ContainsKey((from, to));

    /// <summary>1, 10, 100, ... 10^9: a scale decoding can divide by exactly.</summary>
    public static bool IsPowerOfTen(double scale)
    {
        for (double p = 1; p <= 1e9; p *= 10) if (scale == p) return true;
        return false;
    }

    static (long Mul, long Den) Fraction(PlcEntry entry)
    {
        if (!IsPowerOfTen(entry.Scale)) throw new InvalidOperationException($"{entry.Name}: 배율 {entry.Scale} 은 10의 거듭제곱이 아닙니다.");
        var scale = (long)entry.Scale;
        var canonical = CanonicalUnit(entry.Characteristic) ?? entry.Unit;
        var from = entry.Unit ?? canonical;
        if (from is null || canonical is null || from == canonical) return (1, scale);
        return Factors.TryGetValue((from, canonical), out var f) ? (f.Mul, scale * f.Div)
            : throw new InvalidOperationException($"{entry.Name}: 태그 단위 {from} 을(를) 기준 단위 {canonical} 로 바꾸는 규칙이 없습니다.");
    }

    /// <summary>The raw integer of a field in the canonical unit: one exact multiplication, one division by an exact integer (one rounding).</summary>
    public static double ToCanonical(long raw, PlcEntry entry)
    {
        var (mul, den) = Fraction(entry);
        return (double)(raw * mul) / den;
    }

    /// <summary>The raw integer the equipment writes for a canonical value: the nearest step, half away from zero. A value outside the field's range is refused, never clipped.</summary>
    public static long ToRaw(double canonical, PlcEntry entry)
    {
        if (!double.IsFinite(canonical)) throw new ArgumentOutOfRangeException(nameof(canonical), canonical, $"{entry.Name}: 유한한 숫자만 쓸 수 있습니다.");
        var (mul, den) = Fraction(entry);
        var raw = Math.Round(canonical * den / mul, MidpointRounding.AwayFromZero);
        var (min, max) = entry.Type switch
        {
            PlcType.Int16 => (-(double)short.MaxValue, (double)short.MaxValue),
            PlcType.UInt16 => (0d, (double)ushort.MaxValue),
            PlcType.UInt32 => (0d, (double)uint.MaxValue),
            _ => (-(double)int.MaxValue, (double)int.MaxValue),
        };
        if (raw < min || raw > max)
            throw new ArgumentOutOfRangeException(nameof(canonical), canonical, $"{entry.Name}: {canonical} 은(는) ×{entry.Scale} {entry.Unit} 칸에 들어가지 않습니다(원값 {min}~{max}).");
        return (long)raw;
    }

    /// <summary>What a reader of the PLC gets back for a value the equipment writes. FactorySim judges cells with this (J36), so MES and the machine judge the same double.</summary>
    public static double Quantize(double canonical, PlcEntry entry) => ToCanonical(ToRaw(canonical, entry), entry);
}
