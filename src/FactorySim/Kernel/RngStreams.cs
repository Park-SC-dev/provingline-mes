using System.Security.Cryptography;
using System.Text;

namespace FactorySim.Kernel;

/// <summary>
/// xoshiro256** written out here, because System.Random may change between .NET versions and a stored run must not. checkpoint.md section 1.
/// One stream belongs to one thing. Nothing else draws from it, so an extra event on one equipment leaves every other equipment's numbers where they were.
/// </summary>
public sealed class RngStream : FactorySim.Physics.IUniformSource
{
    ulong _a, _b, _c, _d;

    internal RngStream(ulong[] state, long drawn)
    {
        (_a, _b, _c, _d) = (state[0], state[1], state[2], state[3]);
        Drawn = drawn;
    }

    /// <summary>How many values were taken. A restored run that drew a different number of values shows here first.</summary>
    public long Drawn { get; private set; }

    public ulong NextUInt64()
    {
        var result = ulong.RotateLeft(_b * 5, 7) * 9;
        var t = _b << 17;
        _c ^= _a;
        _d ^= _b;
        _b ^= _c;
        _a ^= _d;
        _c ^= t;
        _d = ulong.RotateLeft(_d, 45);
        Drawn++;
        return result;
    }

    /// <summary>An integer in [0, bound). The top bits, scaled: no division whose result depends on the platform, and the same one draw every time.</summary>
    public int NextInt(int bound)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bound);
        return (int)(((NextUInt64() >> 32) * (ulong)bound) >> 32);
    }

    /// <summary>A fraction in [0, 1).</summary>
    public double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));

    internal RngState Capture() => new([_a, _b, _c, _d], Drawn);
}

/// <summary>A stream as a checkpoint stores it.</summary>
public sealed record RngState(ulong[] State, long Drawn);

/// <summary>
/// The streams of one run: one per equipment, one for fault injection, one for coil assignment, one per stack's cells. Each is derived from the scenario seed and its own name,
/// never from another stream, so the order in which streams are first used changes nothing.
/// Names: equipment:{code} the machine's instrument (the cell value, slot 0: two draws per value, and its process-time spread); equipment:{code}:aux its extra cell
/// slots 1~4 (two draws per extra value), so adding an extra slot moves no value of slot 0; cell:{stack_code} a stack's hidden state (Fresh, 26 draws in a fixed
/// order; a new hidden value takes its own cell:{stack_code}:x stream); fault; coil.
/// </summary>
public sealed class RngStreams(long seed)
{
    readonly SortedDictionary<string, RngStream> _streams = new(StringComparer.Ordinal);

    public long Seed { get; } = seed;

    public RngStream Equipment(string code) => Get("equipment:" + code);
    /// <summary>The machine's stream for extra cell slots (equipment:{code}:aux): kept like Equipment, and only a machine with an extra slot ever draws from it.</summary>
    public RngStream EquipmentAux(string code) => Get("equipment:" + code + ":aux");
    /// <summary>A stack's own stream (spec 9장 CellRng, key stack_code), from its start: Fresh, never kept.</summary>
    public RngStream Cell(string stackCode) => Fresh("cell:" + stackCode);
    public RngStream FaultInjection => Get("fault");
    public RngStream CoilAssignment => Get("coil");

    /// <summary>
    /// A stream derived like the others but not kept: the physics' per-stack (cell:{stack_code}), per-tray and per-electrode streams. Their values are a function of
    /// the seed and the name alone and each is read from its start every time, so no checkpoint has to carry tens of thousands of stream positions.
    /// </summary>
    public RngStream Fresh(string name) => new(Derive(Seed, name), 0);

    /// <summary>A stream of the line's own (release:tray: the M0 path's drawn arrival gaps). The name is its identity, as for the others.</summary>
    public RngStream Get(string name)
    {
        if (_streams.TryGetValue(name, out var s)) return s;
        s = new RngStream(Derive(Seed, name), 0);
        _streams[name] = s;
        return s;
    }

    /// <summary>SHA-256 of seed and name: stable across runtimes, and unrelated names give unrelated states.</summary>
    static ulong[] Derive(long seed, string name)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{seed}|{name}"));
        var state = new[] { BitConverter.ToUInt64(bytes, 0), BitConverter.ToUInt64(bytes, 8), BitConverter.ToUInt64(bytes, 16), BitConverter.ToUInt64(bytes, 24) };
        if (state.All(v => v == 0)) state[0] = 1; // the one state the generator cannot leave
        return state;
    }

    /// <summary>Only streams that were used. Ordered by name, so the same state gives the same bytes.</summary>
    public SortedDictionary<string, RngState> Capture() => new(_streams.ToDictionary(p => p.Key, p => p.Value.Capture()), StringComparer.Ordinal);

    public static RngStreams Restore(long seed, IReadOnlyDictionary<string, RngState> states)
    {
        var r = new RngStreams(seed);
        foreach (var (name, s) in states) r._streams[name] = new RngStream(s.State, s.Drawn);
        return r;
    }
}
