namespace ProvingLine.Contracts;

/// <summary>
/// A crane asks where to take a tray (J20: the M0 handshake, the answer is the destination MCS chose). TxnId must equal "{EquipmentCode}:{Seq:D6}".
/// CarrierCode is the tray the crane is told to move, FromLocation the location code it stands on (FILL-1-PORT, PRE-0001, ...).
/// CarrierCode null is the warehouse crane's FIFO outbound (J21): MCS picks the tray, and FromLocation names the zone it is taken from, one entry of the
/// crane's serves (WH-1) [가정]. FactoryTs is the time the crane wrote into the record; a move takes no time (J2), so request, start and done carry the same second.
/// </summary>
public sealed record MoveRequest(string TxnId, string EquipmentCode, long Seq, string? CarrierCode, string FromLocation, long FactoryTs);

/// <summary>
/// Decision is "ALLOW" (the crane may take the tray to ToLocation; JobId is the mcs.transport_jobs row) or "REJECT" (Reasons say why, nothing was assigned).
/// CarrierCode is the tray the answer is about (the FIFO choice for an outbound request). A rejection is a normal decided answer (HTTP 200) and is stored.
/// </summary>
public sealed record MoveResponse(string TxnId, string Decision, IReadOnlyList<Reason> Reasons, string? CarrierCode, string? ToLocation, long? JobId)
    : IHandshakeAnswer;

/// <summary>The crane picked the tray up: its assigned job becomes moving. Answered with a TxnResponse (ACCEPT or REJECT).</summary>
public sealed record MoveStartRequest(string TxnId, string EquipmentCode, long Seq, string CarrierCode, long FactoryTs);

/// <summary>
/// The crane put the tray down at ToLocation: the job is done, the old placement closes and the new one opens in the same second (J2, J34).
/// ToLocation DOCK-1 is the exit: the same transaction ships the tray (J21, J35) and opens no placement. Answered with a TxnResponse (ACCEPT or REJECT).
/// </summary>
public sealed record MoveDoneRequest(string TxnId, string EquipmentCode, long Seq, string CarrierCode, string ToLocation, long FactoryTs);

/// <summary>
/// An equipment event that is not a run (J9, J22): an alarm raised or cleared (Code is the alarm code of config/line1.json alarms for the equipment's type),
/// a PM started or done, a notching die changed (ToolCode is the new die, FirstArticleBurrUm its first-article burr; Code may name the change reason,
/// TOOL-PM or TOOL-BRK, default TOOL-PM). Answered with a TxnResponse (ACCEPT or REJECT). Every field goes into the request hash.
/// </summary>
public sealed record EquipmentReport(string TxnId, string EquipmentCode, long Seq, string Kind, string? Code, long FactoryTs, string? ToolCode = null, double? FirstArticleBurrUm = null);

/// <summary>The kinds of EquipmentReport. Kinds are never renamed; new ones are only added.</summary>
public static class ReportKinds
{
    public const string AlarmRaised = "AlarmRaised";
    public const string AlarmCleared = "AlarmCleared";
    public const string PmStarted = "PmStarted";
    public const string PmDone = "PmDone";
    public const string ToolChanged = "ToolChanged";

    public static readonly IReadOnlyList<string> All = [AlarmRaised, AlarmCleared, PmStarted, PmDone, ToolChanged];
}
