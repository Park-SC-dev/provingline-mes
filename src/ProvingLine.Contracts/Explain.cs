namespace ProvingLine.Contracts;

// Read models the operations screens show as tables and the OnCall briefs give Gemini as evidence (AI 운영 설명, plan 2026-11-27 items 3 and 5).
// MES counts every number here; the screen and Gemini only read them.

/// <summary>Track-in refusals of one reason: all of them and those of the last RecentSeconds.</summary>
public sealed record RejectReasonCount(string Code, string LabelKo, long Count, long Recent);

/// <summary>
/// Track-in refusals of one machine for one reason, with what the machine looks like now. Count, Recent (within the summary's RecentSeconds), Lots and the first and
/// last refusal are counted from audit.track_in_decisions. Cleared: after the last refusal MES recorded what removes the reason (a PM done for PM_DUE, a die change
/// for TOOL_LIMIT, a Track-in allowed on the same machine for any other reason). HoursToPm is the open PM's due time minus the summary's AsOf (negative = overdue);
/// the Tool* fields are the die mounted now, for TOOL_LIMIT rows. Attention: blocked (not cleared), soon (next PM within SoonHours or the die at ToolPercent % or
/// more of its limit), cleared.
/// </summary>
public sealed record RejectRow(int Rank, string Equipment, string OpCode, string Reason, string ReasonKo, long Count, long Recent, long Lots, long FirstAt, long LastAt,
    string Status, long? StatusSince, long? NextPmDueAt, double? HoursToPm, long? LastPmDoneAt, string? Tool, long? ToolStrokes, long? ToolLimit, long? ToolRemaining,
    double? ToolUsedPercent, bool Cleared, string Attention);

/// <summary>GET /api/v1/ops/rejects. Summary is the sentence the code wrote from the counts (Korean); Sql the statement that counted them.</summary>
public sealed record RejectSummary(long AsOf, long RecentSeconds, long Total, long Recent, int Equipment, int SoonHours, int ToolPercent,
    IReadOnlyList<RejectReasonCount> Reasons, IReadOnlyList<RejectRow> Rows, string Summary, string Sql);

/// <summary>One stretch of an equipment state: From the event, To the next event (null = still in it), Seconds up to To or AsOf.</summary>
public sealed record EquipmentStateSpan(string Status, string? Reason, long From, long? To, long Seconds);

/// <summary>An alarm of the machine. WithStop: raised within a minute of the current state's start.</summary>
public sealed record EquipmentAlarm(string Code, string LabelKo, int Priority, long RaisedAt, long? AckedAt, long? ClearedAt, bool WithStop);

public sealed record EquipmentReject(string Reason, string ReasonKo, long At, string? LotCode);

/// <summary>An active Hold on the machine itself or on a lot that ran on it.</summary>
public sealed record EquipmentHold(string Kind, string Scope, string Target, string Reason, string ReasonKo, long PlacedAt);

/// <summary>
/// GET /api/v1/floor/equipment/{code}/check: one machine's records for "설비 경보 설명". The window is the WindowSeconds before AsOf: DownCount is the breakdown
/// stops (unscheduled_down events) that started in it, DownSeconds their time inside it. States are the newest state stretches; Alarms the open ones and the newest
/// others; Rejects the Track-in refusals of the window. SameOpEquipment / SameOpAvailable: the other machines of the same operation and pole, and how many of
/// them are not stopped. OpWaitingLots: lots waiting at the operation (not running, not held).
/// </summary>
public sealed record EquipmentCheck(long AsOf, string Code, string OpCode, string? Pole, string Status, string CommStatus, long Since, long StateSeconds, string? StateReason,
    string? CurrentLot, long WindowSeconds, long DownCount, long DownSeconds, IReadOnlyList<EquipmentStateSpan> States,
    long OpenAlarms, long AlarmsInWindow, IReadOnlyList<EquipmentAlarm> Alarms, long RejectsInWindow, IReadOnlyList<EquipmentReject> Rejects,
    long ActiveHolds, IReadOnlyList<EquipmentHold> Holds, long? NextPmDueAt, long? LastPmDoneAt, bool PmOverdue,
    int SameOpEquipment, int SameOpAvailable, long OpWaitingLots, string Summary, string Sql);

/// <summary>Korean names of the refusal codes (ReasonCodes) and of the reason_codes rows the screens show, for text people and Gemini read.</summary>
public static class ReasonNames
{
    static readonly Dictionary<string, string> Ko = new()
    {
        [ReasonCodes.StepMismatch] = "공정 순서 불일치", [ReasonCodes.Hold] = "lot Hold", [ReasonCodes.EqpHold] = "설비 Hold", [ReasonCodes.MaxTime] = "대기 시간 초과",
        [ReasonCodes.NotQualified] = "설비 자격 없음", [ReasonCodes.NoRecipe] = "레시피 없음", [ReasonCodes.BomMismatch] = "투입 자재 불일치",
        [ReasonCodes.CarrierInvalid] = "트레이 사용 불가", [ReasonCodes.QtyMismatch] = "수량 불일치", [ReasonCodes.ToolLimit] = "금형 수명 한도",
        [ReasonCodes.PmDue] = "정비 시기 지남", [ReasonCodes.MinTime] = "최소 대기 시간 미달", [ReasonCodes.AlreadyRunning] = "이미 작업 중",
        [ReasonCodes.LotClosed] = "닫힌 lot", ["EQUIPMENT_STATE"] = "설비 상태",
        ["DOWN-BRK"] = "고장 정지", ["DOWN-PM"] = "계획 정비", ["EQ-FAULT"] = "설비 이상", ["Q-TIME"] = "Q-time 초과", ["Q-BURR"] = "burr 의심", ["Q-YIELD"] = "수율 이탈",
        ["REC-QUAR"] = "복구 격리",
    };

    /// <summary>"정비 시기 지남"; an unknown code as it is.</summary>
    public static string Label(string? code) => code is null ? "" : Ko.TryGetValue(code, out var n) ? n : code;
}

/// <summary>Korean names of the alarm codes the line's machines raise (eqp.alarms.alarm_code).</summary>
public static class AlarmNames
{
    static readonly Dictionary<string, string> Ko = new()
    {
        ["TENSION_LOW"] = "장력 낮음", ["TENSION_HIGH"] = "장력 높음", ["WEB_BREAK"] = "웹 끊김", ["THICKNESS_OOS"] = "두께 규격 밖", ["SPEED_DEVIATION"] = "속도 편차",
        ["DRYER_TEMP_DEV"] = "건조로 온도 편차", ["DOOR_OPEN"] = "문 열림", ["UNWIND_EMPTY"] = "풀림 롤 없음", ["DOUBLE_LOAD"] = "이중 적재", ["AISLE_OBSTRUCTED"] = "통로 막힘",
        ["LEVEL_LOW"] = "액위 낮음", ["BARCODE_NOREAD"] = "바코드 못 읽음", ["SAFETY_SCAN"] = "안전 스캐너 감지", ["VACUUM_LOSS"] = "진공 손실", ["VACUUM_LOW"] = "진공 낮음",
        ["LID_OPEN"] = "덮개 열림", ["TRAY_JAM"] = "트레이 걸림", ["FORK_JAM"] = "포크 걸림", ["AGITATOR_STOP"] = "교반기 정지", ["TEMP_DEVIATION"] = "온도 편차",
        ["MIXER_OVERLOAD"] = "믹서 과부하", ["SERVO_FAULT"] = "서보 이상", ["VISCOSITY_HIGH"] = "점도 높음", ["ENCODER_ERROR"] = "엔코더 오류", ["VISION_FAIL"] = "비전 검사 실패",
        ["VALVE_FAULT"] = "밸브 이상", ["RECIPE_MISMATCH"] = "레시피 불일치", ["POSITION_ERROR"] = "위치 오류", ["PROBE_CONTACT_FAIL"] = "프로브 접촉 불량", ["DRIVE_FAULT"] = "구동부 이상",
        ["LOAD_NOT_PRESENT"] = "적재물 없음", ["TI_TIMEOUT"] = "Track-in 응답 지연",
    };

    public static string Label(string code) => Ko.TryGetValue(code, out var n) ? n : code;
}
