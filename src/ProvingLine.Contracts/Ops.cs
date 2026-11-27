namespace ProvingLine.Contracts;

// The answers of /api/v1/ops/*: Plant.Api writes them, the operator screens (src/ops-web) read them. Factory times are factory seconds since the factory's second 0.

/// <summary>What the invariants screen needs besides the table: when the watch last got an answer, how often it runs, and whether the last run failed.</summary>
public sealed record WatchStatus(int IntervalSeconds, DateTimeOffset? LastSuccessWall, DateTimeOffset? LastAttemptWall, string? LastError);

public sealed record BandCell(string OpCode, string NameKo, long WipLots, long WipCells, long Running, IReadOnlyDictionary<string, long> EquipmentByStatus, long Blocked, long AsOf);

/// <summary>Rows and the SQL that made them (U8: the person sees the statement, can paste it into psql and get the same rows).</summary>
public sealed record RowsAnswer(string Title, string Sql, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows, bool Truncated, long AsOf);

public sealed record InvariantRow(string InvariantId, string NameKo, string EnforcedBy, string Cadence, long? Violations, decimal? ElapsedMs, DateTimeOffset? CheckedWall);
public sealed record InvariantBoard(IReadOnlyList<InvariantRow> Rows, WatchStatus Watch, DateTimeOffset Now, long FactoryAsOf);

public sealed record AsOfWip(string OpCode, long Runs, long Qty);
public sealed record AsOfSpec(string OpCode, string Characteristic, double? Lsl, double? Usl);
/// <summary>RecordedUpTo is the newest factory time any transaction was stored at: what the database knows ends there, whatever T the person asks for (B8).</summary>
public sealed record AsOfAnswer(long T, long RecordedUpTo, IReadOnlyList<AsOfWip> Wip, IReadOnlyList<AsOfSpec> Specs, string WipSql, string SpecSql);

public sealed record DictionaryRow(string Schema, string Table, int ColumnNo, string Column, string DataType, bool NotNull, string? Why, string? TableWhy, string? OwnerModule, string? Writers, string? Retention);
public sealed record DictionaryAnswer(IReadOnlyList<DictionaryRow> Rows, bool Truncated, string Sql);

// /api/v1/ops/trace and /api/v1/ops/ng-cells: the cell trace page. Read from MES tables only (never the simulator's hidden state).

/// <summary>
/// One measurement of the cell with the spec row valid at its time (U3 verdict: OK or NG). CurveUri: the P15 reading's charge curve file as MES stored it (P2
/// Task 5), on the cell-value line only; CurveAvailable: that file is under the API's Curves:Root now, the only case the page offers it. LabelKo: the
/// characteristic's Korean name (mdm.characteristics), for text people and Gemini read.
/// </summary>
public sealed record TraceMeasure(string OpCode, string NameKo, long MeasuredAt, string Result, double? Value, string? Characteristic, string? Uom, double? Lsl, double? Usl, string? Grade = null,
    string? CurveUri = null, string? LabelKo = null)
{
    public bool CurveAvailable { get; init; }
}

/// <summary>GET /api/v1/ops/curves: one point of a charge curve file (seconds, V, A, degC).</summary>
public sealed record CurvePointDto(double T, double V, double I, double TC);

/// <summary>A charge curve file as points: at most CurveEndpoints.MaxPoints, evenly thinned with the first and last kept; Total is the file's own count.</summary>
public sealed record CurveAnswer(string Uri, int Total, IReadOnlyList<CurvePointDto> Points);

/// <summary>One unit of the genealogy chain. Depth 0 is the cell; FeedsCode is the unit it was consumed by; Pole (A or C) only for notched coils.</summary>
public sealed record TraceNode(int Depth, int Rank, string Kind, string Code, string? FeedsCode, double? Qty, long BornAt, string? Pole);

/// <summary>The notching die of one coil and its stroke count at the time the coil was notched (strokes after that run's Track-out).</summary>
public sealed record TraceDie(string CoilCode, string? Pole, string EquipmentCode, string ToolCode, long TrackInAt, long TrackOutAt, long SheetsNotched, long StrokesAfter,
    long? StrokeLimit, long? MountedAt, string? MountReason, double? FirstArticleBurrUm, long? FirstArticleAt);

/// <summary>
/// One cell of the tray (the P22 run) with its OCV1, OCV2 and drop in millivolts and how far the drop is above the tray median; K (mV/day) and the K limit as MES
/// stored them with the reading (the same rule as the drop, per day; null on a reading stored before Task 7).
/// </summary>
public sealed record TrayMate(string Code, bool IsSelf, double? Ocv1V, double? Ocv2V, double? DropMv, double? OverMedianMv, string Result, double? KMvPerDay = null, double? KLimitMvPerDay = null);

/// <summary>
/// The tray of the P22 measurement. The rule is OcvDropRule, applied by MES (the tester judges only the OCV2 range): NG when the drop is more than UslMv above the tray's lower median, or, with fewer than MinCells judged, when it exceeds FixedMv.
/// ThresholdMv is the line a drop must stay under for this tray (median + usl, or the fixed limit).
/// </summary>
public sealed record TrayView(long RunId, string? LotCode, long MeasuredAt, int Judged, double? MedianDropMv, double? UslMv, bool FixedRule, double? ThresholdMv, double FixedMv, int MinCells,
    IReadOnlyList<TrayMate> Mates);

public sealed record TraceStatement(string Title, string Sql);

public sealed record TraceAnswer(string Cell, long AsOf, IReadOnlyList<TraceMeasure> Measures, IReadOnlyList<TraceNode> Chain, IReadOnlyList<TraceDie> Dies, TrayView? Tray,
    IReadOnlyList<TraceStatement> Statements);

public sealed record NgCell(string Cell, string OpCode, string NameKo, long MeasuredAt, double? Value, string? ReasonCode);
public sealed record NgCellList(IReadOnlyList<NgCell> Cells, long AsOf, string Sql);

// /api/v1/ops/spc: the SPC chart of a stored summary (P2 Task 2, report items 7 and 19). Read from qual.run_measurements only.

/// <summary>One stored summary value: the run, its lot and equipment, when it was measured (factory seconds), the value as stored and MES's result.</summary>
public sealed record SpcPoint(long RunId, string LotCode, string EquipmentCode, long MeasuredAt, double Value, string Result);

/// <summary>
/// The points of one operation's characteristic, oldest first (the newest Limit of them). CenterLine, Ucl and Lcl are the mean ± 3 sample standard deviations of
/// the first BaselinePoints (25) values ever stored for the pair [가정: 관리도 관행], null while fewer than 25 exist. Lsl and Usl are the spec row valid at the newest
/// point (null without one). Sql is the statement of the points, with its values on the first line.
/// </summary>
public sealed record SpcAnswer(string Characteristic, int Op, string? Uom, IReadOnlyList<SpcPoint> Points, double? CenterLine, double? Ucl, double? Lcl, double? Lsl, double? Usl,
    int BaselinePoints, long AsOf, string Sql);

// /api/v1/ops/trace/compare: where to look first for an NG cell (원인 후보 순위). Every number is a count MES read from its own tables; nothing here is a model.

/// <summary>
/// One thing the NG cell went through (Kind equipment, tool, coil, batch or material; Scope the operation or pole or material code) and how the cells judged at the
/// same operation in the window did with and without it: Checked and Ng are the cells that went through Value, RestChecked and RestNg all the others. Ratio is the NG
/// rate with Value over the rate without it (null when the others have no NG). Status: stands_out (NG at least MinNg and Ratio at least MinRatio), normal, or
/// too_few (either side under MinChecked cells), or explained: it passed the stands_out rule, but among the cells that did not go through a better-ranked factor
/// that still stands out (ExplainedBy) it no longer does, so it only rode along with that factor in time (Without: its cells without ExplainedBy). SameAs names the
/// other factors of this cell that went with it in at least SamePercent of the cells (구분 불가). LotCode is the wip lot of a coil or slurry batch (the lot screen
/// opens it).
/// </summary>
public sealed record CauseFactor(int Rank, string Kind, string Scope, string Label, string Value, string? LotCode, long Checked, long Ng, long RestChecked, long RestNg,
    double? Ratio, string Status, IReadOnlyList<string> SameAs, IReadOnlyList<string>? ExplainedBy = null, CauseCount? Without = null);

public sealed record CauseCount(long Checked, long Ng);

/// <summary>The cells of the window split four ways by one equipment-side factor (equipment or die) and one material-side factor (coil, batch or material lot).</summary>
public sealed record CausePair(string EquipmentLabel, string EquipmentValue, string MaterialLabel, string MaterialValue,
    CauseCount Both, CauseCount EquipmentOnly, CauseCount MaterialOnly, CauseCount Neither, bool Inseparable);

/// <summary>
/// The comparison for one cell. OpCode and JudgedAt are its first NG reading (null when the cell has none: then nothing is compared). The window is JudgedAt ±
/// WindowHalfSeconds; Checked and Ng are the cells judged at OpCode in it. Summary is the sentence the code wrote from the counts (Korean). Sql is the statement
/// with its values on the first line.
/// </summary>
public sealed record CauseCompare(string Cell, string? OpCode, long? JudgedAt, long? WindowFrom, long? WindowTo, long WindowHalfSeconds, long Checked, long Ng,
    int MinChecked, int MinNg, double MinRatio, int SamePercent, IReadOnlyList<CauseFactor> Factors, IReadOnlyList<CausePair> Pairs, string Summary, long AsOf, string Sql);

/// <summary>The Korean operation names the Korean line uses (the same list as ops-web OP_NAME), for text people and Gemini read.</summary>
public static class OpNames
{
    static readonly Dictionary<string, string> Ko = new()
    {
        ["P01"] = "믹싱", ["P02"] = "탱크 이송", ["P03"] = "코팅·건조", ["P04"] = "압연", ["P05"] = "슬리팅", ["P06"] = "진공 건조", ["P07"] = "노칭",
        ["P08"] = "스태킹", ["P09"] = "절연 검사", ["P10"] = "탭 용접", ["P11"] = "파우치 실링", ["P12"] = "주액",
        ["P13"] = "사전 숙성", ["P14"] = "예비 충전", ["P15"] = "화성", ["P16"] = "고온 숙성", ["P17"] = "가스 제거", ["P18"] = "용량 측정", ["P19"] = "출하 충전",
        ["P20"] = "OCV1", ["P21"] = "상온 숙성", ["P22"] = "OCV2", ["P23"] = "최종 검사·포장", ["P24"] = "창고 보관", ["P25"] = "출하",
    };

    /// <summary>"P22 OCV2"; an unknown code as it is.</summary>
    public static string Label(string opCode) => Ko.TryGetValue(opCode, out var n) ? $"{opCode} {n}" : opCode;
}

/// <summary>Factory seconds as a person reads them: "공장 20일차 15:10" (day 1 starts at factory second 0). ops-web factoryDay (lib/format.ts) writes the same text.</summary>
public static class FactoryDay
{
    public static string Format(long s)
    {
        var t = Math.Max(0, s);
        return $"공장 {t / 86_400 + 1}일차 {t % 86_400 / 3600:00}:{t % 3600 / 60:00}";
    }

    /// <summary>A length of factory time: "2일 3시간", "1시간 33분", "33분", "1분 미만".</summary>
    public static string Duration(long seconds)
    {
        var s = Math.Max(0, seconds);
        if (s >= 86_400) return $"{s / 86_400}일" + (s % 86_400 / 3600 > 0 ? $" {s % 86_400 / 3600}시간" : "");
        if (s >= 3600) return $"{s / 3600}시간" + (s % 3600 / 60 > 0 ? $" {s % 3600 / 60}분" : "");
        return s >= 60 ? $"{s / 60}분" : "1분 미만";
    }
}
