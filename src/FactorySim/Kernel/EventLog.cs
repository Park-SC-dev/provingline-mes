using System.Security.Cryptography;
using System.Text;

namespace FactorySim.Kernel;

/// <summary>checkpoint.md section 6. One SHA-256 over the lines in order, and the lines themselves, to find the first that differs.</summary>
public static class EventHash
{
    /// <summary>No wall clock, no process number, no database number, no path: only what the factory did, so a line is the same on any machine and in any folder.</summary>
    public static string Line(long tick, long seq, string equipment, string kind, string unit, string txnId, string decision, string canonicalPayload) =>
        $"{tick}|{seq}|{equipment}|{kind}|{unit}|{txnId}|{decision}|{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPayload)))}";

    public static string Of(IEnumerable<string> lines)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var line in lines) hash.AppendData(Encoding.UTF8.GetBytes(line + "\n")); // the newline keeps ["ab"] and ["a","b"] apart
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Null when equal. Otherwise the first line that differs, numbered from 1, with both sides.</summary>
    public static string? FirstDifference(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        for (var i = 0; i < Math.Min(a.Count, b.Count); i++)
            if (a[i] != b[i]) return $"{i + 1}번째 줄이 다릅니다:\n  {a[i]}\n  {b[i]}";
        if (a.Count == b.Count) return null;
        var longer = a.Count > b.Count ? a : b;
        return $"{Math.Min(a.Count, b.Count) + 1}번째 줄이 한쪽에만 있습니다 ({a.Count}줄과 {b.Count}줄):\n  {longer[Math.Min(a.Count, b.Count)]}";
    }
}

/// <summary>Where a line goes. Live mode has no event hash, so it has no log either.</summary>
public interface IEventSink
{
    void Append(string equipment, string kind, string unit, string txnId, string decision, object payload);
}

public sealed class NoEvents : IEventSink
{
    public static readonly NoEvents Instance = new();
    public void Append(string equipment, string kind, string unit, string txnId, string decision, object payload) { }
}

/// <summary>Every event of a lockstep run, as lines. Each line takes its tick and seq from the scheduler at the moment it happens.</summary>
public sealed class EventLog(Scheduler scheduler, IEnumerable<string>? earlier = null) : IEventSink
{
    readonly List<string> _lines = [.. earlier ?? []];

    public IReadOnlyList<string> Lines => _lines;
    public string Hash => EventHash.Of(_lines);

    public void Append(string equipment, string kind, string unit, string txnId, string decision, object payload) =>
        _lines.Add(EventHash.Line(scheduler.Tick, scheduler.Stamp(), equipment, kind, unit, txnId, decision, Canonical.Json(payload)));
}
