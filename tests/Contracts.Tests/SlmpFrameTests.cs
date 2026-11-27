using ProvingLine.Contracts.Plc;

namespace Contracts.Tests;

/// <summary>SLMP 3E binary frames: the bytes the Gateway's SlmpTransport sends and FactorySim's SlmpServer answers. Little-endian throughout.</summary>
public class SlmpFrameTests
{
    [Fact]
    public void Batch_read_words_frame_is_3e_binary()
    {
        // W5E onward, 10 points, station 3
        var f = Slmp.Request(3, Slmp.CmdBatchRead, Slmp.SubWord, Slmp.DeviceW, 0x5E, 10);
        Assert.Equal(Convert.FromHexString("500000FFFF0303" + "0C00" + "1000" + "0104" + "0000" + "5E0000" + "B4" + "0A00"), f);
    }

    [Fact]
    public void Bit_write_packs_nibbles_high_first()
    {
        // B10..B12 get 1, 0, 1: one nibble per point, the first point in the high nibble, the odd last nibble padded with 0
        var data = Slmp.PackBits([true, false, true]);
        Assert.Equal(new byte[] { 0x10, 0x10 }, data);
        var f = Slmp.Request(1, Slmp.CmdBatchWrite, Slmp.SubBit, Slmp.DeviceB, 0x10, 3, data);
        Assert.Equal(Convert.FromHexString("500000FFFF0301" + "0E00" + "1000" + "0114" + "0100" + "100000" + "A0" + "0300" + "1010"), f);
        Assert.Equal(new[] { true, false, true }, Slmp.UnpackBits(data, 3));
    }

    [Fact]
    public void Response_end_code_is_read()
    {
        // An error answer: end code 0xC056 (little-endian 56 C0), then nine bytes of error information that are not data
        var frame = Convert.FromHexString("D00000FFFF0303" + "0B00" + "56C0" + "00FFFF0303" + "0104" + "0000");
        var (endCode, data) = Slmp.ParseResponse(frame);
        Assert.Equal(Slmp.EndOutOfRange, endCode);
        Assert.Empty(data);
    }

    [Fact]
    public void Request_and_response_round_trip()
    {
        var words = Slmp.PackWords([0x1234, 0xABCD]);
        Assert.Equal(new byte[] { 0x34, 0x12, 0xCD, 0xAB }, words);
        var request = Slmp.ParseRequest(Slmp.Request(7, Slmp.CmdBatchWrite, Slmp.SubWord, Slmp.DeviceW, 0x20, 2, words));
        Assert.Equal(new SlmpRequest(7, Slmp.CmdBatchWrite, Slmp.SubWord, Slmp.DeviceW, 0x20, 2), request with { Data = [] });
        Assert.Equal(words, request.Data);

        var answer = Slmp.Response(7, Slmp.EndOk, words);
        Assert.Equal(Convert.FromHexString("D00000FFFF0307" + "0600" + "0000" + "3412CDAB"), answer);
        var (endCode, data) = Slmp.ParseResponse(answer);
        Assert.Equal(Slmp.EndOk, endCode);
        Assert.Equal(new ushort[] { 0x1234, 0xABCD }, Slmp.UnpackWords(data));
    }

    [Fact]
    public void A_frame_is_read_whole_from_a_stream()
    {
        var f = Slmp.Request(3, Slmp.CmdBatchRead, Slmp.SubBit, Slmp.DeviceB, 0, 32);
        using var s = new MemoryStream([.. f, .. f]);
        Assert.Equal(f, Slmp.ReadFrame(s));
        Assert.Equal(f, Slmp.ReadFrame(s));
        Assert.Throws<EndOfStreamException>(() => Slmp.ReadFrame(s)); // a closed link is an IOException, not a bug
    }

    [Fact]
    public void A_request_with_the_wrong_subheader_is_refused()
    {
        var f = Slmp.Request(3, Slmp.CmdBatchRead, Slmp.SubWord, Slmp.DeviceW, 0, 1);
        f[0] = 0x54; // 4E frame subheader
        Assert.Throws<FormatException>(() => Slmp.ParseRequest(f));
    }

    [Fact]
    public void Stations_follow_configuration_order_from_one()
    {
        var s = Slmp.StationsInOrder(["MIX-01", "COT-01", "STK-01"]);
        Assert.Equal(new byte[] { 1, 2, 3 }, new[] { s["MIX-01"], s["COT-01"], s["STK-01"] });
        Assert.Throws<InvalidOperationException>(() => Slmp.StationsInOrder(Enumerable.Range(0, 121).Select(i => $"E-{i}")));
    }
}
