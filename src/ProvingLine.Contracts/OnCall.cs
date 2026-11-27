namespace ProvingLine.Contracts;

// Read models of the AI on-call service (src/OnCall). Times named Wall or At here are wall-clock times, not factory seconds.

/// <summary>One page: a single equipment stop and how far the escalation has gone. CurrentPerson is the last person messaged.</summary>
public sealed record PageSummary(long PageId, string EquipmentCode, string OpCode, string Status, int CurrentRank, string? CurrentPerson,
    DateTimeOffset StartedWall, DateTimeOffset? ClosedWall);

/// <summary>Something that happened on a page, oldest first. Kind is messenger_sent, ack, call_started, call_ended, escalated or resolved.</summary>
public sealed record PageEvent(DateTimeOffset At, string Kind, string? Person, string? Detail);

public sealed record PageDetail(PageSummary Page, IReadOnlyList<PageEvent> Events, IReadOnlyList<CallSummary> Calls);

/// <summary>One call of a page. Outcome is null while the call is open. ReviewedWall is when a person marked its summary as read (null: not yet).</summary>
public sealed record CallSummary(long CallId, string Person, string Language, DateTimeOffset StartedWall, DateTimeOffset? EndedWall, string? Outcome,
    IReadOnlyList<CallTurnView> Turns, DateTimeOffset? ReviewedWall = null);

/// <summary>
/// One ended AI call at a glance, for the notice a person sees on opening the screens (GET /api/oncall/reviews). Built only from what the log holds,
/// never written by the LLM: the stop, who answered in which language, how it ended, the ETA the AI recorded (EtaMinutes), what MES data the AI read
/// (Tools, "tool target"), what the AI told the person in Korean (AiSaidKo, greeting left out; each passed the grounding guard), and how many answers
/// the guard replaced with 확인 불가 (GuardReplaced). ReviewedWall null: nobody has marked it read yet.
/// </summary>
public sealed record CallReview(long CallId, long PageId, string EquipmentCode, string OpCode, string Person, string Language, DateTimeOffset StartedWall,
    DateTimeOffset EndedWall, string Outcome, int? EtaMinutes, IReadOnlyList<string> Tools, IReadOnlyList<string> AiSaidKo, int GuardReplaced,
    DateTimeOffset? ReviewedWall);

/// <summary>
/// One spoken turn, shown in Korean only (the original is never served). Turn 0 is the AI greeting; then each exchange is a person turn and an
/// AI turn. TextKo is null when the translation failed, or while it is still running (Translating: the screen says 번역 중, not 번역 실패).
/// Tools are "tool target", e.g. "get_equipment_status NOTCH-C2".
/// </summary>
public sealed record CallTurnView(int TurnNo, string Speaker, string? TextKo, IReadOnlyList<string> Tools, bool GuardReplaced, bool Translating = false);

/// <summary>A messenger message one person received, with where its page stands now.</summary>
public sealed record InboxItem(long PageId, string Text, DateTimeOffset At, string PageStatus);

/// <summary>Someone who can be paged. Phone numbers are not served.</summary>
public sealed record OnCallPerson(short PersonId, string Name, string Role, string Language, string MessengerHandle);

/// <summary>
/// The person who takes a page at one rank now (spec D10, D11). Substitute is true when the owner is off and a person on shift in the same zone
/// stands in; ForPersonId is then the owner. Phone is the made-up demo number (+00-0000-00NN); Messenger is the messenger handle.
/// </summary>
public sealed record Duty(short PersonId, string Name, string Language, string Phone, string Messenger, bool Substitute, short? ForPersonId);

/// <summary>
/// Who answers first right now, for the screens beside each machine (spec D11): rank 1 of every operation (ByOp, by op code) and of every
/// equipment rule (ByEquipment, by equipment code), and the MES manager on shift. A scope with nobody on shift is left out.
/// RosterSyncedWall is when the roster file was last read in; null before the first sync.
/// </summary>
public sealed record DutyBoard(DateTimeOffset NowWall, DateTimeOffset? RosterSyncedWall, IReadOnlyDictionary<string, Duty> ByOp,
    IReadOnlyDictionary<string, Duty> ByEquipment, Duty? Manager);

/// <summary>A call answered (POST /api/oncall/pages/{id}/calls). The greeting audio is GET /api/oncall/calls/{CallId}/audio/0.</summary>
public sealed record CallStarted(long CallId, string Language, string GreetingText);

/// <summary>
/// The AI's answer to one spoken turn (POST /api/oncall/calls/{id}/turns). TurnNo is the AI turn's number in the log; its audio is
/// GET /api/oncall/calls/{id}/audio/{TurnNo}. Ended means the call is over; Outcome is then how it ended.
/// </summary>
public sealed record CallTurnResult(int TurnNo, string ReplyText, bool Ended, string? Outcome);

/// <summary>
/// How much OnCall asked Gemini today (host's local date, Day): call answers (each tool round is one request) and translations of the call log,
/// with the failed or late ones among them; AllDaysRequests counts every day kept. LastWall is the newest request. Counts only: no text, no key.
/// </summary>
public sealed record LlmUsage(DateOnly Day, string Model, int AnswerRequests, int TranslationRequests, int Failures, int AllDaysRequests, DateTimeOffset? LastWall);
