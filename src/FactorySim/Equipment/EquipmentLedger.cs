using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FactorySim.Equipment;

public static class LedgerKinds
{
    /// <summary>Request bit raised, Start record written, result written (Track-out request), unit ejected after TrackOutAck, refusal read.</summary>
    public const string Request = "request", Start = "start", Finish = "finish", Eject = "eject", Refused = "refused";
}

/// <summary>
/// One thing the equipment really did. FactoryTs is the value written into the PLC record. RoundTripMs is real time, never scaled by the clock speed:
/// on start and refused it runs from the request bit to the control tick that read the answer, on eject from TrackOutReq to the tick that read TrackOutAck.
/// It moves in steps of the control tick. The file adds answerMs, the same span ending where the Ack landed in PLC memory, which a tick cannot see.
/// Equipment names the machine on a line of many (M1); null is the file's own machine (M0, one machine per file).
/// </summary>
public sealed record LedgerEntry(string Kind, long Seq, string Lot, long FactoryTs, int Good = 0, int Bad = 0, double? RoundTripMs = null, string? Equipment = null);

public interface IEquipmentLedger
{
    void Record(LedgerEntry entry);
}

/// <summary>
/// The independent ledger (recovery-matrix sections 6 and 8): an append-only file, one JSON object per line, written by the simulator from the equipment's own state.
/// It reads nothing from MES, the Gateway or the host area beyond what the equipment itself sees, so a comparison against MES tables can find what MES lost.
/// Each line is handed to the operating system at once and survives a process kill. There is no fsync: a power loss may cost the last lines, and power loss is not tested.
/// </summary>
public sealed class EquipmentLedgerFile : IEquipmentLedger, IDisposable
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    readonly string _equipment;
    readonly FileStream _file;
    long _requestedAt, _answeredAt;

    public EquipmentLedgerFile(string path, string equipment)
    {
        _equipment = equipment;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, bufferSize: 0);
    }

    /// <summary>The host's Ack just landed in PLC memory. Called on the OPC write thread.</summary>
    public void HostAnswered() => Volatile.Write(ref _answeredAt, Stopwatch.GetTimestamp());

    public void Record(LedgerEntry e)
    {
        if (e.Kind is LedgerKinds.Request or LedgerKinds.Finish) _requestedAt = Stopwatch.GetTimestamp(); // called right after the request bit went up
        var answered = Volatile.Read(ref _answeredAt);
        double? answerMs = e.Kind is LedgerKinds.Start or LedgerKinds.Refused or LedgerKinds.Eject && answered >= _requestedAt
            ? Stopwatch.GetElapsedTime(_requestedAt, answered).TotalMilliseconds : null; // no stamp when nothing came through OPC UA
        var line = JsonSerializer.Serialize(new { equipment = e.Equipment ?? _equipment, e.Kind, e.Seq, e.Lot, e.FactoryTs, e.Good, e.Bad, e.RoundTripMs, answerMs }, Json) + "\n";
        _file.Write(System.Text.Encoding.UTF8.GetBytes(line)); // one write, so a line is never split by a kill
    }

    public void Dispose() => _file.Dispose();
}

/// <summary>The default for a machine nobody is watching.</summary>
public sealed class NoLedger : IEquipmentLedger
{
    public static readonly NoLedger Instance = new();
    public void Record(LedgerEntry entry) { }
}
