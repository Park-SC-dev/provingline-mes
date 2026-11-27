using FactorySim.Kernel;

namespace FactorySim.Measure;

/// <summary>
/// One characteristic's distribution at one operation (config/line1.json measure[], keyed by op and characteristic): normal with this mean and standard deviation,
/// all [가정] (J4, J25). Slot is the cell slot it is reported in (0 the cell value, k extra k; PlcUnits.CellSlots), "slot" in config, 0 when absent.
/// Kind "code" (config "kind", P23's visual NG code, Task 6) is no normal: a value is 0 (no defect) or one of Codes, a listed code with probability CodeRate
/// (config "codes", "codeRate"); Mean and Sd are then unused.
/// Kind "wear" (P2 Task 6, ruling G11; P10's weld time) is a normal whose mean rises with the machine's uses since its last PM: Mean + WearPer1000 × uses / 1000
/// (config "wearPer1000"), Sd unchanged; Mean is the new tool's (uses 0). Kind "sum" (P12's post-fill weight) is no draw: the sum of the values of the lower slots of
/// the same cell named in Of (config "of"), unquantized; Mean and Sd are then unused.
/// Area "summary" (config "area") is no cell value: it is a run's Summary value in Summary slot Slot (1-based, PlcUnits.SummarySlots), reported on one
/// run in Every (config "every"; P11's peel sample one tray in ten). A cell row has Area "cell" and Every 1.
/// </summary>
public sealed record MeasureSpec(int Op, string Characteristic, double Mean, double Sd, int Slot = 0)
{
    public const string Normal = "normal";
    public const string Code = "code";
    public const string Wear = "wear";
    public const string Sum = "sum";
    public const string Cell = "cell";
    public const string Summary = "summary";

    public string Kind { get; init; } = Normal;
    public IReadOnlyList<int>? Codes { get; init; }
    public double CodeRate { get; init; }
    /// <summary>Kind wear: how much the mean rises per 1,000 uses of the machine since its last PM (config "wearPer1000"), in the characteristic's unit.</summary>
    public double WearPer1000 { get; init; }
    /// <summary>Kind sum: the characteristics of the same operation whose values it adds, each on a lower slot of the same cell (config "of").</summary>
    public IReadOnlyList<string>? Of { get; init; }
    public string Area { get; init; } = Cell;
    public int Every { get; init; } = 1;
}

/// <summary>
/// J4: measured values from a normal distribution per operation and characteristic. OK and NG are not decided here: the spec rows decide them (mdm.spec_limits), and the limits
/// sit where these distributions give the target NG rates. Every drawn value (normal, code, wear) takes exactly two draws of the instrument stream (Box-Muller,
/// the cosine half only), so the stream position after n values is 2n whatever the values were (checkpoint.md section 1: fixed number of draws in a fixed
/// order). The one exception is kind sum (ruling G11): arithmetic on earlier slots, no draw, so a stream's position is still fixed by the slots a cell has.
/// </summary>
public sealed class SimpleDistributionModel : IMeasurementModel
{
    /// <summary>
    /// Raise when the way a value is drawn changes, or what a Track-out carries (its bytes): a stored run then no longer replays (checkpoint physics_hash).
    /// 4: P2 Task 1's P11 peel sample in the tray Summary (carry note C5).
    /// 5: kinds wear (P10 weld time with horn wear) and sum (P12 post-fill weight), the P10/P12/P17 signatures in four, four and three slots.
    /// </summary>
    public const string Version = "normal-box-muller-cos-5";

    readonly Dictionary<(int Op, string Characteristic), MeasureSpec> _byKey;

    public SimpleDistributionModel(IEnumerable<MeasureSpec> specs)
    {
        _byKey = specs.ToDictionary(s => (s.Op, s.Characteristic));
        foreach (var s in _byKey.Values)
        {
            var at = $"P{s.Op:00} {s.Characteristic}";
            if (s.Kind is not (MeasureSpec.Normal or MeasureSpec.Code or MeasureSpec.Wear or MeasureSpec.Sum))
                throw new InvalidOperationException($"{at}: kind '{s.Kind}' 은(는) 없습니다(normal, code, wear, sum).");
            if (s.Kind == MeasureSpec.Code && s.Codes is not { Count: > 0 }) throw new InvalidOperationException($"{at}: kind code 에는 codes(0 이 아닌 코드 목록)가 있어야 합니다.");
            if (s.Kind == MeasureSpec.Code && s.CodeRate is not (> 0 and < 1)) throw new InvalidOperationException($"{at}: kind code 의 codeRate {s.CodeRate} 는 0 과 1 사이여야 합니다.");
            if (s.Kind != MeasureSpec.Code && (s.Codes is not null || s.CodeRate != 0)) throw new InvalidOperationException($"{at}: codes 와 codeRate 는 kind code 에만 씁니다.");
            if (s.Kind == MeasureSpec.Wear && !(s.WearPer1000 > 0)) throw new InvalidOperationException($"{at}: kind wear 에는 0 보다 큰 wearPer1000 이 있어야 합니다.");
            if (s.Kind != MeasureSpec.Wear && s.WearPer1000 != 0) throw new InvalidOperationException($"{at}: wearPer1000 은 kind wear 에만 씁니다.");
            if (s.Kind != MeasureSpec.Sum && s.Of is not null) throw new InvalidOperationException($"{at}: of 는 kind sum 에만 씁니다.");
            if (s.Kind is MeasureSpec.Wear or MeasureSpec.Sum && s.Area != MeasureSpec.Cell) throw new InvalidOperationException($"{at}: kind {s.Kind} 는 셀 값(area cell)에만 씁니다.");
            if (s.Kind == MeasureSpec.Sum)
            {
                if (s.Of is not { Count: > 0 }) throw new InvalidOperationException($"{at}: kind sum 에는 더할 특성 목록(of)이 있어야 합니다.");
                foreach (var input in s.Of)
                    if (!_byKey.TryGetValue((s.Op, input), out var x) || x.Area != MeasureSpec.Cell || x.Slot >= s.Slot)
                        throw new InvalidOperationException($"{at}: of 의 {input} 은(는) 같은 공정의 셀 값이고 슬롯이 {s.Slot} 보다 작아야 합니다(먼저 측정).");
            }
            if (s.Area is not (MeasureSpec.Cell or MeasureSpec.Summary)) throw new InvalidOperationException($"{at}: area '{s.Area}' 은(는) 없습니다(cell, summary).");
            if (s.Every < 1 || (s.Area == MeasureSpec.Cell && s.Every != 1)) throw new InvalidOperationException($"{at}: every {s.Every} 는 summary 행에서만 1 이상의 값을 씁니다(cell 은 1).");
            if (s.Area == MeasureSpec.Summary && s.Slot < 1) throw new InvalidOperationException($"{at}: summary 행의 slot 은 Summary 칸 번호(1부터)입니다.");
        }
    }

    public IReadOnlyCollection<MeasureSpec> Specs => _byKey.Values;

    public double Measure(int opId, string characteristic, RngStream instrument, CellSubject? cell = null, IReadOnlyList<double>? earlier = null, long uses = 0)
    {
        if (!_byKey.TryGetValue((opId, characteristic), out var spec))
            throw new InvalidOperationException($"P{opId:00} 의 {characteristic} 측정 분포가 설정(measure[])에 없습니다. config 의 measure 를 확인하세요.");
        if (spec.Kind == MeasureSpec.Sum) return spec.Of!.Sum(input => Earlier(spec, input, earlier)); // no draw (ruling G11)
        // u1 in (0, 1]: log(0) never happens. Both draws are taken before anything can return.
        var u1 = 1.0 - instrument.NextDouble();
        var u2 = instrument.NextDouble();
        if (spec.Kind == MeasureSpec.Code)
        {
            // the same two draws: 1 - u1 is the first draw itself, below CodeRate with probability CodeRate; u2 in [0, 1) picks one of the codes evenly
            return 1.0 - u1 < spec.CodeRate ? spec.Codes![(int)(u2 * spec.Codes.Count)] : 0; // codes and rate checked at construction
        }
        var z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        var mean = spec.Kind == MeasureSpec.Wear ? spec.Mean + spec.WearPer1000 * uses / 1000.0 : spec.Mean;
        return mean + spec.Sd * z;
    }

    /// <summary>A sum's input: the value of the lower slot it sits on, among the cell's values measured before it. Missing: refused, never guessed.</summary>
    double Earlier(MeasureSpec sum, string input, IReadOnlyList<double>? earlier)
    {
        var slot = _byKey[(sum.Op, input)].Slot; // checked at construction
        return earlier is not null && slot < earlier.Count ? earlier[slot]
            : throw new InvalidOperationException($"P{sum.Op:00} {sum.Characteristic} 는 같은 셀의 {input}(슬롯 {slot}) 값이 먼저 있어야 합니다(earlier {earlier?.Count ?? 0}개).");
    }
}
