namespace ProvingLine.Contracts.Plc;

/// <summary>The only place equipment signals live. OPC UA later exposes this array and nothing else.</summary>
public sealed class PlcMemory
{
    readonly bool[] _bits;
    readonly ushort[] _words;
    readonly object _gate = new();

    public PlcMemory(int bits, int words)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bits);
        ArgumentOutOfRangeException.ThrowIfNegative(words);
        _bits = new bool[bits];
        _words = new ushort[words];
    }

    public int BitCount => _bits.Length;
    public int WordCount => _words.Length;

    public bool GetBit(int address)
    {
        lock (_gate) return _bits[CheckBit(address)];
    }

    public void SetBit(int address, bool value)
    {
        lock (_gate) _bits[CheckBit(address)] = value;
    }

    /// <summary>One atomic snapshot of every bit.</summary>
    public bool[] GetBits()
    {
        lock (_gate) return (bool[])_bits.Clone();
    }

    /// <summary>Every bit and every word, copied under one lock: one image, never bits of one moment beside words of another (carry note C20).</summary>
    public (bool[] Bits, ushort[] Words) Snapshot()
    {
        lock (_gate) return ((bool[])_bits.Clone(), (ushort[])_words.Clone());
    }

    public ushort GetWord(int address)
    {
        lock (_gate) return _words[CheckWords(address, 1)];
    }

    public ushort[] GetWords(int address, int length)
    {
        lock (_gate)
        {
            CheckWords(address, length);
            return _words.AsSpan(address, length).ToArray();
        }
    }

    /// <summary>Writes in address order. Callers must write payload first, checksum next, request bit last.</summary>
    public void SetWords(int address, ReadOnlySpan<ushort> values)
    {
        lock (_gate)
        {
            CheckWords(address, values.Length);
            values.CopyTo(_words.AsSpan(address));
        }
    }

    /// <summary>Puts a stored image back, whole. Only a restore does this: it is the memory coming back, not a write by either side.</summary>
    public void Load(ReadOnlySpan<bool> bits, ReadOnlySpan<ushort> words)
    {
        if (bits.Length != _bits.Length || words.Length != _words.Length)
            throw new ArgumentException($"PLC 이미지 크기가 맞지 않습니다: 비트 {bits.Length}/{_bits.Length}, 워드 {words.Length}/{_words.Length}. 체크포인트를 다시 만드세요.");
        lock (_gate)
        {
            bits.CopyTo(_bits);
            words.CopyTo(_words);
        }
    }

    int CheckBit(int a) =>
        a >= 0 && a < _bits.Length ? a : throw new ArgumentOutOfRangeException(nameof(a), $"bit {a} outside 0..{_bits.Length - 1}");

    int CheckWords(int a, int len) =>
        a >= 0 && len >= 0 && a + len <= _words.Length ? a : throw new ArgumentOutOfRangeException(nameof(a), $"words {a}+{len} outside 0..{_words.Length - 1}");
}
