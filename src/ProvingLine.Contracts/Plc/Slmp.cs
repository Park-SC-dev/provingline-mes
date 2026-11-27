using System.Buffers.Binary;

namespace ProvingLine.Contracts.Plc;

/// <summary>One batch read or write as the SLMP server receives it. Head is the device number (B10 = 0x10), Data the write data as sent.</summary>
public sealed record SlmpRequest(byte Station, ushort Command, ushort Subcommand, byte Device, int Head, int Points)
{
    public byte[] Data { get; init; } = [];
}

/// <summary>The server answered with an end code other than 0. Not a link failure: the Gateway asked for something the PLC refuses, which is a bug to report.</summary>
public sealed class SlmpEndCodeException(ushort endCode, string what) : Exception($"SLMP 끝 코드 0x{endCode:X4}: {what}")
{
    public ushort EndCode { get; } = endCode;
}

/// <summary>
/// SLMP (MC protocol) 3E frames, binary, batch read 0401 and batch write 1401 on B (bits) and W (words): the second transport of the Gateway.
/// Gateway.SlmpTransport sends these and FactorySim.Slmp.SlmpServer answers them, so both sides use this one encoder.
/// Request: subheader 50 00, network 00, PC FF, module I/O 03FF, station, data length, monitoring timer 0010 (x 250 ms = 4 s), command, subcommand,
/// head device (3 bytes), device code, points, write data. Response: D0 00, the same routing, data length, end code, data. Every number is little-endian.
/// Bit-unit data is one nibble per point, the first point in the high nibble, ON = 1. Word-unit data is two bytes per word.
/// The end codes are what our server means by them [가정: 실제 MELSEC 끝 코드 의미와 다를 수 있음].
/// SECURITY: SLMP has no authentication. FactorySim binds it to 127.0.0.1 only; never expose the port to another network.
/// </summary>
public static class Slmp
{
    public const ushort RequestSubheader = 0x0050, ResponseSubheader = 0x00D0;
    public const byte DeviceB = 0xA0, DeviceW = 0xB4;
    public const ushort CmdBatchRead = 0x0401, CmdBatchWrite = 0x1401, SubWord = 0x0000, SubBit = 0x0001;
    /// <summary>EndOutOfRange: no such station or the points run past the memory. EndWriteRefused: a host write into an equipment-owned bit or word. [가정]</summary>
    public const ushort EndOk = 0x0000, EndOutOfRange = 0xC056, EndWriteRefused = 0xC05F;
    /// <summary>A command, subcommand or device this server does not serve. [가정: our server's meaning, chosen beside the three above]</summary>
    public const ushort EndUnsupported = 0xC059;

    /// <summary>Subheader to data length: what is read before the length says how much follows.</summary>
    public const int HeaderLength = 9;
    /// <summary>Monitoring timer in 250 ms units: 0x0010 = 4 s.</summary>
    public const ushort MonitoringTimer = 0x0010;
    public static readonly TimeSpan MonitoringTime = TimeSpan.FromMilliseconds(250 * MonitoringTimer);
    /// <summary>Batch limits of the 3E frame for word units and bit units.</summary>
    public const int MaxWordPoints = 960, MaxBitPoints = 7168;
    /// <summary>Station numbers a host may name.</summary>
    public const int MaxStation = 120;

    const byte Network = 0x00, Pc = 0xFF;
    const ushort ModuleIo = 0x03FF;

    public static byte[] Request(byte station, ushort command, ushort subcommand, byte device, int head, int points, ReadOnlySpan<byte> data = default)
    {
        if (head is < 0 or > 0xFFFFFF) throw new ArgumentOutOfRangeException(nameof(head), $"선두 디바이스 {head} 는 3바이트에 들어가지 않습니다.");
        if (points is < 0 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(points));
        var body = 12 + data.Length; // monitoring timer onward
        var f = new byte[HeaderLength + body];
        Routing(f, RequestSubheader, station, body);
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(9), MonitoringTimer);
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(11), command);
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(13), subcommand);
        f[15] = (byte)head; f[16] = (byte)(head >> 8); f[17] = (byte)(head >> 16);
        f[18] = device;
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(19), (ushort)points);
        data.CopyTo(f.AsSpan(21));
        return f;
    }

    public static SlmpRequest ParseRequest(ReadOnlySpan<byte> frame)
    {
        var body = CheckHeader(frame, RequestSubheader);
        if (body < 12) throw new FormatException($"SLMP 요청이 짧습니다: 본문 {body}바이트.");
        return new SlmpRequest(frame[6],
            BinaryPrimitives.ReadUInt16LittleEndian(frame[11..]), BinaryPrimitives.ReadUInt16LittleEndian(frame[13..]),
            frame[18], frame[15] | frame[16] << 8 | frame[17] << 16, BinaryPrimitives.ReadUInt16LittleEndian(frame[19..]))
        { Data = frame[21..].ToArray() };
    }

    public static byte[] Response(byte station, ushort endCode, ReadOnlySpan<byte> data = default)
    {
        var f = new byte[HeaderLength + 2 + data.Length];
        Routing(f, ResponseSubheader, station, 2 + data.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(9), endCode);
        data.CopyTo(f.AsSpan(11));
        return f;
    }

    /// <summary>An answer with an end code other than 0: the error information (the request's routing, command and subcommand) follows the end code.</summary>
    public static byte[] ErrorResponse(SlmpRequest request, ushort endCode)
    {
        Span<byte> info = stackalloc byte[9];
        info[0] = Network; info[1] = Pc;
        BinaryPrimitives.WriteUInt16LittleEndian(info[2..], ModuleIo);
        info[4] = request.Station;
        BinaryPrimitives.WriteUInt16LittleEndian(info[5..], request.Command);
        BinaryPrimitives.WriteUInt16LittleEndian(info[7..], request.Subcommand);
        return Response(request.Station, endCode, info);
    }

    /// <summary>The end code and, when it is 0, the data. The error information after a non-zero end code is not data.</summary>
    public static (ushort EndCode, byte[] Data) ParseResponse(ReadOnlySpan<byte> frame)
    {
        var body = CheckHeader(frame, ResponseSubheader);
        if (body < 2) throw new FormatException("SLMP 응답에 끝 코드가 없습니다.");
        var endCode = BinaryPrimitives.ReadUInt16LittleEndian(frame[9..]);
        return (endCode, endCode == EndOk ? frame[11..].ToArray() : []);
    }

    public static byte[] PackBits(ReadOnlySpan<bool> bits)
    {
        var data = new byte[(bits.Length + 1) / 2];
        for (var i = 0; i < bits.Length; i++)
            if (bits[i]) data[i / 2] |= (byte)(i % 2 == 0 ? 0x10 : 0x01);
        return data;
    }

    public static bool[] UnpackBits(ReadOnlySpan<byte> data, int points)
    {
        if (data.Length < (points + 1) / 2) throw new FormatException($"비트 {points}점에 데이터 {data.Length}바이트는 모자랍니다.");
        var bits = new bool[points];
        for (var i = 0; i < points; i++)
        {
            var nibble = i % 2 == 0 ? data[i / 2] >> 4 : data[i / 2] & 0x0F;
            bits[i] = nibble switch { 0 => false, 1 => true, _ => throw new FormatException($"비트 {i} 의 니블 {nibble} 은 0 도 1 도 아닙니다.") };
        }
        return bits;
    }

    public static byte[] PackWords(ReadOnlySpan<ushort> words)
    {
        var data = new byte[words.Length * 2];
        for (var i = 0; i < words.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 2), words[i]);
        return data;
    }

    public static ushort[] UnpackWords(ReadOnlySpan<byte> data)
    {
        if (data.Length % 2 != 0) throw new FormatException($"워드 데이터 {data.Length}바이트는 짝수가 아닙니다.");
        var words = new ushort[data.Length / 2];
        for (var i = 0; i < words.Length; i++) words[i] = BinaryPrimitives.ReadUInt16LittleEndian(data[(i * 2)..]);
        return words;
    }

    /// <summary>One whole frame: the header, then as many bytes as its data length says. A link closed part way throws EndOfStreamException (an IOException).</summary>
    public static byte[] ReadFrame(Stream stream)
    {
        var header = new byte[HeaderLength];
        stream.ReadExactly(header);
        var frame = new byte[HeaderLength + BodyLength(header)];
        header.CopyTo(frame, 0);
        stream.ReadExactly(frame, HeaderLength, frame.Length - HeaderLength);
        return frame;
    }

    public static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[HeaderLength];
        await stream.ReadExactlyAsync(header, ct);
        var frame = new byte[HeaderLength + BodyLength(header)];
        header.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(HeaderLength), ct);
        return frame;
    }

    /// <summary>
    /// Station numbers by configuration order: the handshake machines of a line file, in file order, from 1 [가정]. The Gateway and FactorySim both number
    /// the same file this way, so they agree without a table of their own. One station per machine on one port is this repo's simplification: a real 3E
    /// link normally names station 0x00 and reaches each PLC at its own IP (docs/plc-map.md).
    /// </summary>
    public static IReadOnlyDictionary<string, byte> StationsInOrder(IEnumerable<string> codes)
    {
        var stations = new Dictionary<string, byte>(StringComparer.Ordinal);
        foreach (var code in codes)
        {
            if (stations.Count == MaxStation) throw new InvalidOperationException($"SLMP 국번은 1~{MaxStation} 입니다. 설비가 그보다 많습니다.");
            stations[code] = (byte)(stations.Count + 1);
        }
        return stations;
    }

    static void Routing(Span<byte> f, ushort subheader, byte station, int body)
    {
        if (body > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(body), "SLMP 프레임이 너무 깁니다.");
        BinaryPrimitives.WriteUInt16LittleEndian(f, subheader);
        f[2] = Network; f[3] = Pc;
        BinaryPrimitives.WriteUInt16LittleEndian(f[4..], ModuleIo);
        f[6] = station;
        BinaryPrimitives.WriteUInt16LittleEndian(f[7..], (ushort)body);
    }

    static int BodyLength(ReadOnlySpan<byte> header) => BinaryPrimitives.ReadUInt16LittleEndian(header[7..]);

    static int CheckHeader(ReadOnlySpan<byte> frame, ushort subheader)
    {
        if (frame.Length < HeaderLength) throw new FormatException($"SLMP 프레임이 짧습니다: {frame.Length}바이트.");
        var got = BinaryPrimitives.ReadUInt16LittleEndian(frame);
        if (got != subheader) throw new FormatException($"SLMP 부헤더 0x{got:X4} 는 3E 바이너리 0x{subheader:X4} 가 아닙니다.");
        var body = BodyLength(frame);
        if (frame.Length != HeaderLength + body) throw new FormatException($"SLMP 데이터 길이 {body} 와 프레임 {frame.Length}바이트가 맞지 않습니다.");
        return body;
    }
}
