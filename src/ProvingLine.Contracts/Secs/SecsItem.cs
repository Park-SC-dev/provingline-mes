using System.Buffers.Binary;
using System.Text;

namespace ProvingLine.Contracts.Secs;

/// <summary>
/// One SECS-II (SEMI E5) data item, the body of an HSMS data message. Only the formats this repo's messages use: L (0o00), B (0o10), Boolean (0o11),
/// A (0o20), U2 (0o52), U4 (0o54). Encoded as one format byte, (format &lt;&lt; 2) | number of length bytes (1~3), then the length big-endian (bytes, or items for L),
/// then the data, big-endian. Parse refuses anything else with FormatException, so a bad body from the wire ends in one place.
/// Items hold arrays, so record equality is by reference: compare Encode() bytes, never items (no hash override: WallClockSearchTests forbids one).
/// </summary>
public abstract record SecsItem
{
    /// <summary>The E5 format codes, written in octal there: L 00, B 10, Boolean 11, A 20, U2 52, U4 54.</summary>
    public const int FormatList = 0, FormatBinary = 8, FormatBoolean = 9, FormatAscii = 16, FormatU2 = 42, FormatU4 = 44;
    /// <summary>Lists inside lists deeper than this are refused: this repo's messages nest four deep, and a hostile body must not recurse without end [가정].</summary>
    public const int MaxDepth = 8;
    const int MaxLength = 0xFFFFFF; // three length bytes

    /// <summary>One item from the start of b; used is how many bytes it took. Anything malformed throws FormatException.</summary>
    public static SecsItem Parse(ReadOnlySpan<byte> b, out int used)
    {
        used = 0;
        return Parse(b, ref used, 0);
    }

    static SecsItem Parse(ReadOnlySpan<byte> b, ref int at, int depth)
    {
        if (at >= b.Length) throw new FormatException("SECS 아이템이 끝났는데 형식 바이트가 없습니다.");
        var formatByte = b[at++];
        var format = formatByte >> 2;
        var lengthBytes = formatByte & 0x03;
        if (lengthBytes == 0) throw new FormatException($"SECS 형식 바이트 0x{formatByte:X2} 에 길이 바이트 수가 0 입니다.");
        if (at + lengthBytes > b.Length) throw new FormatException("SECS 아이템의 길이 바이트가 잘렸습니다.");
        var length = 0;
        for (var i = 0; i < lengthBytes; i++) length = length << 8 | b[at++];
        if (format == FormatList)
        {
            if (depth >= MaxDepth) throw new FormatException($"SECS 리스트가 {MaxDepth}단보다 깊습니다.");
            // every item takes at least two bytes, so a count the rest cannot hold is a lie told before any allocation
            if (length > (b.Length - at) / 2) throw new FormatException($"SECS 리스트가 {length}개를 말하지만 남은 {b.Length - at}바이트에 들어가지 않습니다.");
            var items = new SecsItem[length];
            for (var i = 0; i < length; i++) items[i] = Parse(b, ref at, depth + 1);
            return new SecsList(items);
        }
        if (at + length > b.Length) throw new FormatException($"SECS 아이템이 {length}바이트를 말하지만 {b.Length - at}바이트만 남았습니다.");
        var data = b.Slice(at, length);
        at += length;
        return format switch
        {
            FormatBinary => new SecsBinary(data.ToArray()),
            FormatBoolean => new SecsBool(data.ToArray().Select(x => x != 0).ToArray()),
            FormatAscii => new SecsAscii(Ascii(data)),
            FormatU2 => new SecsU2(Numbers(data, 2, d => BinaryPrimitives.ReadUInt16BigEndian(d))),
            FormatU4 => new SecsU4(Numbers(data, 4, d => BinaryPrimitives.ReadUInt32BigEndian(d))),
            _ => throw new FormatException($"SECS 형식 0o{Convert.ToString(format, 8)} 은 이 저장소가 쓰지 않습니다."),
        };
    }

    static string Ascii(ReadOnlySpan<byte> data)
    {
        foreach (var c in data) if (c > 0x7F) throw new FormatException($"SECS A 아이템에 ASCII 가 아닌 바이트 0x{c:X2} 가 있습니다.");
        return Encoding.ASCII.GetString(data);
    }

    delegate T Reader<out T>(ReadOnlySpan<byte> d);

    static T[] Numbers<T>(ReadOnlySpan<byte> data, int size, Reader<T> read)
    {
        if (data.Length % size != 0) throw new FormatException($"SECS 숫자 아이템 {data.Length}바이트는 {size}의 배수가 아닙니다.");
        var values = new T[data.Length / size];
        for (var i = 0; i < values.Length; i++) values[i] = read(data.Slice(i * size, size));
        return values;
    }

    public byte[] Encode()
    {
        var w = new List<byte>();
        Write(w);
        return [.. w];
    }

    void Write(List<byte> w)
    {
        if (this is SecsList list)
        {
            Header(w, FormatList, list.Items.Count);
            foreach (var item in list.Items) item.Write(w);
            return;
        }
        var data = Data();
        Header(w, Format, data.Length);
        w.AddRange(data);
    }

    static void Header(List<byte> w, int format, int length)
    {
        if (length > MaxLength) throw new ArgumentOutOfRangeException(nameof(length), $"SECS 아이템 길이 {length} 는 3바이트에 들어가지 않습니다.");
        var lengthBytes = length <= 0xFF ? 1 : length <= 0xFFFF ? 2 : 3;
        w.Add((byte)(format << 2 | lengthBytes));
        for (var i = lengthBytes - 1; i >= 0; i--) w.Add((byte)(length >> (8 * i)));
    }

    private protected abstract int Format { get; }
    private protected abstract byte[] Data();
}

/// <summary>L: an ordered list of items.</summary>
public sealed record SecsList(IReadOnlyList<SecsItem> Items) : SecsItem
{
    private protected override int Format => FormatList;
    private protected override byte[] Data() => throw new InvalidOperationException("리스트는 아이템을 따로 씁니다.");
    public SecsItem this[int i] => Items[i];
    public int Count => Items.Count;
}

/// <summary>B: bytes.</summary>
public sealed record SecsBinary(byte[] Value) : SecsItem
{
    private protected override int Format => FormatBinary;
    private protected override byte[] Data() => Value;
}

/// <summary>Boolean: one byte per value, 0 false and anything else true (written as 1).</summary>
public sealed record SecsBool(bool[] Values) : SecsItem
{
    private protected override int Format => FormatBoolean;
    private protected override byte[] Data() => Values.Select(v => v ? (byte)1 : (byte)0).ToArray();
}

/// <summary>A: ASCII text.</summary>
public sealed record SecsAscii(string Value) : SecsItem
{
    private protected override int Format => FormatAscii;
    private protected override byte[] Data() =>
        Value.All(c => c <= 0x7F) ? Encoding.ASCII.GetBytes(Value) : throw new ArgumentException($"SECS A 아이템 '{Value}' 에 ASCII 가 아닌 글자가 있습니다.");
}

/// <summary>U2: unsigned 16-bit numbers, big-endian.</summary>
public sealed record SecsU2(ushort[] Values) : SecsItem
{
    private protected override int Format => FormatU2;
    private protected override byte[] Data()
    {
        var d = new byte[Values.Length * 2];
        for (var i = 0; i < Values.Length; i++) BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(i * 2), Values[i]);
        return d;
    }
}

/// <summary>U4: unsigned 32-bit numbers, big-endian.</summary>
public sealed record SecsU4(uint[] Values) : SecsItem
{
    private protected override int Format => FormatU4;
    private protected override byte[] Data()
    {
        var d = new byte[Values.Length * 4];
        for (var i = 0; i < Values.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(i * 4), Values[i]);
        return d;
    }
}
