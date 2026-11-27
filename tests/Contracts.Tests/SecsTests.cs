using System.Text;
using ProvingLine.Contracts.Secs;

namespace Contracts.Tests;

/// <summary>
/// SECS-II items and HSMS (SEMI E37) frames: the bytes the Gateway's HsmsTransport sends and FactorySim's HsmsEquipmentServer answers.
/// Big-endian throughout. Not GEM: only S1F3/4, S1F13/14, S2F41/42, S6F11/12 and the control messages Select, Linktest, Reject, Separate.
/// </summary>
public class SecsTests
{
    static string Hex(string ascii) => Convert.ToHexString(Encoding.ASCII.GetBytes(ascii));

    [Fact]
    public void S1f13_encodes_as_e37_data_message()
    {
        var body = new SecsList([new SecsAscii("PL-RACK"), new SecsAscii("1.0")]);
        var frame = Hsms.Data(sessionId: 1, stream: 1, function: 13, replyExpected: true, systemBytes: 7, body);
        // length 26 = header 10 + body 16; session 0001; W bit + stream 1 = 0x81; function 13; PType 0; SType 0 (data); system bytes 00000007
        // body: L[2] = 01 02; A[7] = 41 07 "PL-RACK"; A[3] = 41 03 "1.0"
        Assert.Equal(Convert.FromHexString("0000001A" + "0001" + "81" + "0D" + "00" + "00" + "00000007" + "0102" + "4107" + Hex("PL-RACK") + "4103" + Hex("1.0")), frame);

        var m = Hsms.Parse(frame.AsSpan(Hsms.LengthBytes));
        Assert.Equal((ushort)1, m.Header.SessionId);
        Assert.Equal((1, 13, true), (m.Header.Stream, m.Header.Function, m.Header.ReplyExpected));
        Assert.Equal(Hsms.STypeData, m.Header.SType);
        Assert.Equal(7u, m.Header.SystemBytes);
        Assert.Equal(body.Encode(), m.Body!.Encode());
    }

    /// <summary>
    /// Carry note C24: the bytes the tunnel really sends. The host's S1F13 is an empty list (the L[2] MDLN/SOFTREV form above is the equipment's form of
    /// S1F13 in E5; this host sends none); the equipment's S1F14 is L[2] COMMACK B[1] 0, L[2] MDLN "PL-RACK", SOFTREV "1.0".
    /// </summary>
    [Fact]
    public void Establish_request_and_answer_are_the_bytes_sent()
    {
        Assert.Equal(Convert.FromHexString("0100"), PlcImageTunnel.EstablishRequest().Encode());
        Assert.Equal(Convert.FromHexString("0000000C" + "0001" + "81" + "0D" + "00" + "00" + "00000007" + "0100"),
            Hsms.Data(sessionId: 1, stream: 1, function: 13, replyExpected: true, systemBytes: 7, PlcImageTunnel.EstablishRequest()));
        Assert.Equal(Convert.FromHexString("0102" + "2101" + "00" + "0102" + "4107" + Hex("PL-RACK") + "4103" + Hex("1.0")), PlcImageTunnel.EstablishAnswer().Encode());
        Assert.Equal(PlcImageTunnel.CommackOk, PlcImageTunnel.Commack(PlcImageTunnel.EstablishAnswer()));
    }

    [Fact]
    public void Secs_items_roundtrip()
    {
        var item = new SecsList(
        [
            new SecsAscii("WRITE_W"),
            new SecsBinary(Enumerable.Range(0, 300).Select(i => (byte)i).ToArray()), // 300 bytes: a two-byte length
            new SecsU2([0, 1, 0xFFFF]),
            new SecsU4([1001, 0xFFFFFFFF]),
            new SecsBool([true, false]),
            new SecsList([]),
        ]);
        var bytes = item.Encode();
        Assert.Equal(0x01, bytes[0]);                   // L, one length byte
        Assert.Equal(6, bytes[1]);
        Assert.Equal(new byte[] { 0x22, 0x01, 0x2C }, bytes[11..14]); // B, two length bytes, 300 (after L 2 + A[7] 9 bytes)
        var back = SecsItem.Parse(bytes, out var used);
        Assert.Equal(bytes.Length, used);
        Assert.Equal(bytes, back.Encode());
        Assert.Equal(new[] { typeof(SecsAscii), typeof(SecsBinary), typeof(SecsU2), typeof(SecsU4), typeof(SecsBool), typeof(SecsList) }, ((SecsList)back).Items.Select(i => i.GetType()));
        Assert.Equal("WRITE_W", ((SecsAscii)((SecsList)back)[0]).Value);
        // the format codes of E5: B 0o10, Boolean 0o11, U2 0o52, U4 0o54, shifted left two bits with the count of length bytes
        Assert.Equal(new byte[] { 0x21, 0x25, 0xA9, 0xB1 }, new SecsItem[] { new SecsBinary([1]), new SecsBool([true]), new SecsU2([1]), new SecsU4([1]) }.Select(i => i.Encode()[0]).ToArray());
    }

    [Theory]
    [InlineData("01")]           // a list with no length byte
    [InlineData("0102" + "4101")] // two items promised, the first is cut short
    [InlineData("A903" + "000100")] // U2 of three bytes
    [InlineData("4D05")]         // format 0o23 is not one this repo knows
    [InlineData("4005")]         // no length bytes at all
    public void Malformed_items_are_refused(string hex) =>
        Assert.Throws<FormatException>(() => SecsItem.Parse(Convert.FromHexString(hex), out _));

    [Fact]
    public void Deep_nesting_is_refused()
    {
        var bytes = Enumerable.Repeat(new byte[] { 0x01, 0x01 }, SecsItem.MaxDepth + 1).SelectMany(b => b).Concat(new byte[] { 0x01, 0x00 }).ToArray();
        Assert.Throws<FormatException>(() => SecsItem.Parse(bytes, out _));
    }

    [Fact]
    public void Control_messages_use_session_ffff_and_no_body()
    {
        var select = Hsms.Control(Hsms.STypeSelectReq, systemBytes: 3);
        Assert.Equal(Convert.FromHexString("0000000A" + "FFFF" + "00" + "00" + "00" + "01" + "00000003"), select);
        var reject = Hsms.Reject(new HsmsHeader(1, 0x81, 13, 0, Hsms.STypeData, 5), Hsms.RejectNotSelected);
        var r = Hsms.Parse(reject.AsSpan(Hsms.LengthBytes));
        Assert.Equal((Hsms.STypeRejectReq, (byte)0, Hsms.RejectNotSelected, 5u), (r.Header.SType, r.Header.Byte2, r.Header.Byte3, r.Header.SystemBytes));
        Assert.Null(r.Body);
    }

    [Theory]
    [InlineData(9)]                            // shorter than the header
    [InlineData(Hsms.MaxMessageLength + 1)]    // longer than this repo accepts
    public void Message_lengths_outside_the_limits_are_refused(int length) =>
        Assert.Throws<FormatException>(() => Hsms.CheckLength(length));

    [Fact]
    public void Image_bits_pack_eight_to_a_byte_low_bit_first()
    {
        var bits = new bool[32];
        bits[0] = bits[9] = bits[31] = true;
        var packed = Hsms.PackBits(bits);
        Assert.Equal(Convert.FromHexString("01020080"), packed);
        Assert.Equal(bits, Hsms.UnpackBits(packed, 32));
        Assert.Equal(Convert.FromHexString("00010203FFFF"), Hsms.PackWords([1, 0x0203, 0xFFFF]));
        Assert.Equal(new ushort[] { 1, 0x0203, 0xFFFF }, Hsms.UnpackWords(Convert.FromHexString("00010203FFFF")));
    }
}
