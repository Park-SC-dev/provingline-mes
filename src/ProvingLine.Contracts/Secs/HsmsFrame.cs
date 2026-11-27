using System.Buffers.Binary;

namespace ProvingLine.Contracts.Secs;

/// <summary>
/// The ten header bytes of an HSMS message (SEMI E37): session ID, byte 2 (W bit + stream for data), byte 3 (function for data), PType, SType, system bytes.
/// For control messages bytes 2 and 3 carry the select status or the reject reason.
/// </summary>
public readonly record struct HsmsHeader(ushort SessionId, byte Byte2, byte Byte3, byte PType, byte SType, uint SystemBytes)
{
    public int Stream => Byte2 & 0x7F;
    public int Function => Byte3;
    public bool ReplyExpected => (Byte2 & 0x80) != 0;
    public bool IsData => SType == Hsms.STypeData;
    public override string ToString() => IsData ? $"S{Stream}F{Function}{(ReplyExpected ? " W" : "")} session {SessionId} sys {SystemBytes}" : $"SType {SType} sys {SystemBytes}";
}

/// <summary>One HSMS message: the header and, for a data message with a body, its SECS-II item.</summary>
public sealed record HsmsMessage(HsmsHeader Header, SecsItem? Body);

/// <summary>The equipment answered a remote command with HCACK other than 0, or aborted it (function 0). Not a link failure: the host asked for something wrong, a bug to report.</summary>
public sealed class SecsCommandRefusedException(int hcack, string what) : Exception($"HSMS 원격 명령 거부(HCACK {hcack}): {what}")
{
    /// <summary>The HCACK the equipment sent, or -1 when it aborted the transaction (function 0).</summary>
    public int Hcack { get; } = hcack;
}

/// <summary>
/// HSMS (SEMI E37) framing: a four-byte big-endian length (header 10 + body), the ten-byte header, the SECS-II body. HSMS-SS over one TCP connection.
/// This is the session layer only, with the timers below, Select, Linktest, Reject and Separate. Deselect is not served (Reject, SType not supported).
/// Not GEM: no communication or control state model, no collection event or report definitions, no alarms, traces or spooling (docs/plc-map.md).
/// SECURITY: HSMS has no authentication. FactorySim binds it to 127.0.0.1 only and it is off by default; never expose the port to another network.
/// </summary>
public static class Hsms
{
    public const int LengthBytes = 4, HeaderLength = 10;
    /// <summary>Messages longer than this are refused and end the connection: this repo's largest is one PLC image, a few KB [가정].</summary>
    public const int MaxMessageLength = 64 * 1024;

    public const byte STypeData = 0, STypeSelectReq = 1, STypeSelectRsp = 2, STypeDeselectReq = 3, STypeDeselectRsp = 4,
        STypeLinktestReq = 5, STypeLinktestRsp = 6, STypeRejectReq = 7, STypeSeparateReq = 9;
    /// <summary>Control messages name no device: session ID 0xFFFF.</summary>
    public const ushort ControlSession = 0xFFFF;
    /// <summary>Select.rsp status: 0 established, 1 already active.</summary>
    public const byte SelectOk = 0, SelectAlreadyActive = 1;
    /// <summary>Reject.req reasons: 1 SType not supported, 2 PType not supported, 3 transaction not open, 4 entity not selected.</summary>
    public const byte RejectSTypeNotSupported = 1, RejectPTypeNotSupported = 2, RejectTransactionNotOpen = 3, RejectNotSelected = 4;

    /// <summary>
    /// T3 reply, T5 connect separation, T6 control transaction, T7 not selected, T8 network intercharacter [E: E37 관행값, 원문 미확인]. Linktest every 60 s [가정].
    /// T5 is the Gateway's reconnect delay here (Gateway:ReconnectDelay), not enforced by the transport. T8 bounds the rest of a message once its length arrived.
    /// </summary>
    public static readonly TimeSpan T3 = TimeSpan.FromSeconds(45), T5 = TimeSpan.FromSeconds(10), T6 = TimeSpan.FromSeconds(5),
        T7 = TimeSpan.FromSeconds(10), T8 = TimeSpan.FromSeconds(5), LinktestPeriod = TimeSpan.FromSeconds(60);

    /// <summary>A data message, framed. replyExpected sets the W bit of a primary message.</summary>
    public static byte[] Data(ushort sessionId, int stream, int function, bool replyExpected, uint systemBytes, SecsItem? body)
    {
        if (stream is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(stream));
        if (function is < 0 or > 255) throw new ArgumentOutOfRangeException(nameof(function));
        return Frame(new HsmsHeader(sessionId, (byte)(stream | (replyExpected ? 0x80 : 0)), (byte)function, 0, STypeData, systemBytes), body?.Encode() ?? []);
    }

    /// <summary>The reply to a primary message: same session and system bytes, function + 1, no W bit.</summary>
    public static byte[] Reply(HsmsHeader primary, SecsItem? body) =>
        Data(primary.SessionId, primary.Stream, primary.Function + 1, false, primary.SystemBytes, body);

    /// <summary>A control message, framed; status is byte 3 (Select.rsp status).</summary>
    public static byte[] Control(byte sType, uint systemBytes, byte status = 0) =>
        Frame(new HsmsHeader(ControlSession, 0, status, 0, sType, systemBytes), []);

    /// <summary>Reject.req for a received message: byte 2 its SType (or PType when that is the reason), byte 3 the reason, its system bytes.</summary>
    public static byte[] Reject(HsmsHeader rejected, byte reason) =>
        Frame(new HsmsHeader(rejected.SessionId, reason == RejectPTypeNotSupported ? rejected.PType : rejected.SType, reason, 0, STypeRejectReq, rejected.SystemBytes), []);

    static byte[] Frame(HsmsHeader h, byte[] body)
    {
        var length = HeaderLength + body.Length;
        CheckLength(length);
        var f = new byte[LengthBytes + length];
        BinaryPrimitives.WriteUInt32BigEndian(f, (uint)length);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(4), h.SessionId);
        f[6] = h.Byte2; f[7] = h.Byte3; f[8] = h.PType; f[9] = h.SType;
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(10), h.SystemBytes);
        body.CopyTo(f, LengthBytes + HeaderLength);
        return f;
    }

    /// <summary>The length a frame announces must hold a header and stay within MaxMessageLength; anything else ends the connection.</summary>
    public static void CheckLength(long length)
    {
        if (length < HeaderLength) throw new FormatException($"HSMS 메시지 길이 {length} 는 헤더 {HeaderLength}바이트보다 짧습니다.");
        if (length > MaxMessageLength) throw new FormatException($"HSMS 메시지 길이 {length} 는 한도 {MaxMessageLength}바이트를 넘습니다.");
    }

    /// <summary>One message after its length bytes: the header and, if any bytes follow it, exactly one SECS-II item. A control message must have no body.</summary>
    public static HsmsMessage Parse(ReadOnlySpan<byte> message)
    {
        CheckLength(message.Length);
        var h = new HsmsHeader(BinaryPrimitives.ReadUInt16BigEndian(message), message[2], message[3], message[4], message[5], BinaryPrimitives.ReadUInt32BigEndian(message[6..]));
        var body = message[HeaderLength..];
        if (body.IsEmpty) return new HsmsMessage(h, null);
        if (h.PType != 0 || !h.IsData) throw new FormatException($"HSMS 제어 메시지({h})에 본문 {body.Length}바이트가 붙었습니다.");
        var item = SecsItem.Parse(body, out var used);
        if (used != body.Length) throw new FormatException($"HSMS 본문 {body.Length}바이트 중 {used}바이트만 아이템입니다.");
        return new HsmsMessage(h, item);
    }

    /// <summary>
    /// One message from the stream, without its length bytes. Waiting for the next message has no limit (Linktest finds a dead link); once the length arrived the
    /// rest must arrive within T8, or TimeoutException. A link closed part way throws EndOfStreamException (an IOException), a bad length FormatException.
    /// </summary>
    public static async Task<byte[]> ReadMessageAsync(Stream stream, TimeSpan t8, CancellationToken ct)
    {
        var prefix = new byte[LengthBytes];
        await stream.ReadExactlyAsync(prefix.AsMemory(0, 1), ct);
        using var intercharacter = CancellationTokenSource.CreateLinkedTokenSource(ct);
        intercharacter.CancelAfter(t8);
        try
        {
            await stream.ReadExactlyAsync(prefix.AsMemory(1), intercharacter.Token);
            var length = BinaryPrimitives.ReadUInt32BigEndian(prefix);
            CheckLength(length);
            var message = new byte[length];
            await stream.ReadExactlyAsync(message, intercharacter.Token);
            return message;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"HSMS 메시지가 T8 {t8.TotalSeconds}초 안에 다 오지 않았습니다.");
        }
    }

    /// <summary>A PLC bit image as B data: eight bits to a byte, bit 0 in the low bit of the first byte [가정].</summary>
    public static byte[] PackBits(ReadOnlySpan<bool> bits)
    {
        var data = new byte[(bits.Length + 7) / 8];
        for (var i = 0; i < bits.Length; i++) if (bits[i]) data[i / 8] |= (byte)(1 << (i % 8));
        return data;
    }

    public static bool[] UnpackBits(ReadOnlySpan<byte> data, int count)
    {
        if (data.Length != (count + 7) / 8) throw new FormatException($"비트 {count}개에 {data.Length}바이트는 맞지 않습니다.");
        var bits = new bool[count];
        for (var i = 0; i < count; i++) bits[i] = (data[i / 8] >> (i % 8) & 1) != 0;
        return bits;
    }

    /// <summary>A PLC word image as B data: two bytes per word, big-endian like the rest of SECS.</summary>
    public static byte[] PackWords(ReadOnlySpan<ushort> words)
    {
        var data = new byte[words.Length * 2];
        for (var i = 0; i < words.Length; i++) BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(i * 2), words[i]);
        return data;
    }

    public static ushort[] UnpackWords(ReadOnlySpan<byte> data)
    {
        if (data.Length % 2 != 0) throw new FormatException($"워드 데이터 {data.Length}바이트는 짝수가 아닙니다.");
        var words = new ushort[data.Length / 2];
        for (var i = 0; i < words.Length; i++) words[i] = BinaryPrimitives.ReadUInt16BigEndian(data[(i * 2)..]);
        return words;
    }

    /// <summary>Device IDs by configuration order: the handshake machines of a line file, in file order, from 1 [가정], as Slmp.StationsInOrder numbers stations.</summary>
    public static IReadOnlyDictionary<string, ushort> DeviceIdsInOrder(IEnumerable<string> codes)
    {
        var ids = new Dictionary<string, ushort>(StringComparer.Ordinal);
        foreach (var code in codes)
        {
            if (ids.Count == ControlSession - 1) throw new InvalidOperationException("HSMS 장치 ID 가 모자랍니다.");
            ids[code] = (ushort)(ids.Count + 1);
        }
        return ids;
    }
}
