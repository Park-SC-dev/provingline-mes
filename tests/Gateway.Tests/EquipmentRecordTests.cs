using System.Text.Json;
using Eap.Gateway;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace Gateway.Tests;

public class EquipmentRecordTests
{
    static readonly PlcMap Map = PlcMap.StackerV1;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    static ushort[] Words(uint seq = 0x0001_0002, string lot = "LOT-2026-11-08-00042", string step = "P08", ushort result = 1, ushort good = 9, ushort bad = 1, uint ts = 90_000)
    {
        var w = new ushort[Map.WordCount];
        void Put(string name, ReadOnlySpan<ushort> v) => v.CopyTo(w.AsSpan(Map.Word(name).Address));
        Put("Seq", new[] { (ushort)(seq >> 16), (ushort)seq });
        Put("CarrierCode", AsciiWords.Encode("T-00412", 4));
        Put("LotCode", AsciiWords.Encode(lot, 10));
        Put("StepCode", AsciiWords.Encode(step, 2));
        Put("ResultCode", new[] { result });
        Put("QtyGood", new[] { good });
        Put("QtyBad", new[] { bad });
        Put("ToolCode", AsciiWords.Encode("LAM-01", 3));
        Put("FactoryTs", new[] { (ushort)(ts >> 16), (ushort)ts });
        return w;
    }

    [Fact]
    public void Decodes_every_field_the_requests_need()
    {
        var r = EquipmentRecord.Decode(Map, Words());
        Assert.Equal(0x0001_0002L, r.Seq);
        Assert.Equal("LOT-2026-11-08-00042", r.LotCode);
        Assert.Equal(8, r.OpId);
        Assert.Equal((ushort)1, r.ResultCode);
        Assert.Equal((ushort)9, r.QtyGood);
        Assert.Equal((ushort)1, r.QtyBad);
        Assert.Equal(90_000L, r.FactoryTs);
    }

    [Fact]
    public void Track_in_body_is_the_api_contract()
    {
        var q = JsonSerializer.Deserialize<TrackInRequest>(EquipmentRecord.Decode(Map, Words(seq: 7)).TrackInBody("STK-01"), Json)!;
        Assert.Equal(new TrackInRequest("STK-01:000007", "STK-01", 7, "LOT-2026-11-08-00042", 8, 90_000), q);
    }

    [Fact]
    public void Track_out_body_is_the_api_contract()
    {
        var q = JsonSerializer.Deserialize<TrackOutRequest>(EquipmentRecord.Decode(Map, Words(seq: 8)).TrackOutBody("STK-01"), Json)!;
        Assert.Equal(new TrackOutRequest("STK-01:000008", "STK-01", 8, "LOT-2026-11-08-00042", 8, 9, 1, 90_000), q);
    }

    [Fact]
    public void Start_body_is_the_api_contract()
    {
        var q = JsonSerializer.Deserialize<StartRequest>(EquipmentRecord.Decode(Map, Words(seq: 2, result: PlcMap.ResultStarted)).StartBody("STK-01"), Json)!;
        Assert.Equal(new StartRequest("STK-01:000002", "STK-01", 2, "LOT-2026-11-08-00042", 8, 90_000), q);
    }

    [Fact]
    public void Seven_digit_numbers_keep_every_digit()
    {
        var q = JsonSerializer.Deserialize<TrackInRequest>(EquipmentRecord.Decode(Map, Words(seq: 1234567)).TrackInBody("STK-01"), Json)!;
        Assert.Equal("STK-01:1234567", q.TxnId);
    }

    [Theory]
    [InlineData("P08", 8)]
    [InlineData("P14", 14)]
    [InlineData("XX", 0)]     // the Gateway does not judge: MES answers 400 and the row is dead-lettered
    [InlineData("", 0)]
    public void Step_code_becomes_the_op_number(string step, int op)
    {
        Assert.Equal(op, EquipmentRecord.Decode(Map, Words(step: step)).OpId);
    }

    [Fact]
    public void Same_record_has_the_same_fingerprint_and_body_every_read()
    {
        var a = EquipmentRecord.Decode(Map, Words());
        var b = EquipmentRecord.Decode(Map, Words());
        Assert.Equal(a.Fingerprint, b.Fingerprint);
        Assert.Equal(a.TrackOutBody("STK-01"), b.TrackOutBody("STK-01"));
    }

    [Fact]
    public void Any_changed_word_changes_the_fingerprint_but_host_words_do_not()
    {
        var a = Words();
        var changed = Words(good: 8);
        var hostOnly = Words();
        hostOnly[Map.HostWords.Start] = 77;
        Assert.NotEqual(EquipmentRecord.Decode(Map, a).Fingerprint, EquipmentRecord.Decode(Map, changed).Fingerprint);
        Assert.Equal(EquipmentRecord.Decode(Map, a).Fingerprint, EquipmentRecord.Decode(Map, hostOnly).Fingerprint);
    }
}
