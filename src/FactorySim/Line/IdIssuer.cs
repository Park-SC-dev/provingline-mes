using ProvingLine.Contracts;

namespace FactorySim.Line;

/// <summary>
/// The global numbers FactorySim issues (J18, checkpoint.md section 2): the equipment names what it makes, MES records the name. One counter per kind, from 1,
/// never reused: a number given to a request that MES refused is not given again (a gap, never a repeat).
/// Formats are process-units chapter 7; where chapter 7 has none [가정]: slurry batch SLY-{pole}-6, mother roll MR-{pole}-6, dry batch DRY-6, tray lot
/// LOT-{tray}-6. The slit roll, stack and cell codes are built by MES from FirstUnitNo (TrackOutUnits: SLIT-{pole}-6, STACK-7, CELL-8), so only the number is
/// issued here; a SR-C-000048 for the slit roll would disagree with the Track-out contract, which wins.
/// </summary>
public sealed class IdIssuer
{
    public const string Batch = "batch", Roll = "roll", Slit = "slit", Coil = "coil", Stack = "stack", Cell = "cell", TrayLot = "tray-lot", Dry = "dry";

    /// <summary>Every kind and the widest number its code can carry.</summary>
    public static readonly IReadOnlyDictionary<string, long> Kinds = new Dictionary<string, long>(StringComparer.Ordinal)
    {
        [Batch] = 999_999, [Roll] = 999_999, [Slit] = 999_999, [Coil] = 999_999, [Stack] = 9_999_999, [Cell] = 99_999_999, [TrayLot] = 999_999, [Dry] = 999_999,
    };

    readonly SortedDictionary<string, long> _next = new(StringComparer.Ordinal);

    public IdIssuer(IReadOnlyDictionary<string, long>? next = null)
    {
        foreach (var k in Kinds.Keys) _next[k] = 1;
        if (next is null) return;
        foreach (var (k, v) in next)
        {
            if (!Kinds.ContainsKey(k)) throw new Kernel.StateFormatException($"번호 종류 '{k}' 를 모릅니다. 체크포인트를 다시 만드세요.");
            _next[k] = v;
        }
    }

    /// <summary>The next number of a kind.</summary>
    public long Next(string kind) => Take(kind, 1);

    /// <summary>count consecutive numbers; returns the first. A tray takes 24 stack or cell numbers, position p gets first + p − 1; a slitter 4.</summary>
    public long Take(string kind, int count)
    {
        if (!_next.TryGetValue(kind, out var first)) throw new ArgumentException($"번호 종류 '{kind}' 는 없습니다. {string.Join(", ", Kinds.Keys)} 중 하나입니다.", nameof(kind));
        var last = first + count - 1;
        if (last > Kinds[kind]) throw new InvalidOperationException($"{kind} 번호가 끝({Kinds[kind]})에 닿았습니다. 번호 형식의 자리 수를 넘깁니다.");
        _next[kind] = last + 1;
        return first;
    }

    /// <summary>The next number of each kind, for a checkpoint.</summary>
    public SortedDictionary<string, long> Capture() => new(_next, StringComparer.Ordinal);

    /// <summary>
    /// A fresh live line that comes back after a restart (retained memory, M0): a seeded tray line has used one tray lot and one block of 24 stack numbers per tray
    /// it released, so its numbering goes on after that many. Only the seeded-lot line (stacker-only) resumes this way [가정]; line 1 restarts from a checkpoint.
    /// </summary>
    public void ResumeAfterTrays(long released)
    {
        if (released <= 0) return;
        _next[TrayLot] = Math.Max(_next[TrayLot], released + 1);
        _next[Stack] = Math.Max(_next[Stack], released * NewLots.TrayCells + 1);
    }

    public static string BatchCode(string pole, long n) => $"SLY-{pole}-{n:D6}";
    public static string RollCode(string pole, long n) => $"MR-{pole}-{n:D6}";
    public static string CoilCode(string pole, long n) => $"COIL-{pole}-{n:D6}";
    public static string DryCode(long n) => $"DRY-{n:D6}";
    public static string TrayLotCode(string tray, long n) => $"LOT-{tray}-{n:D6}";
}
