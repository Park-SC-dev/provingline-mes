using Eap.Gateway;
using ProvingLine.Contracts.Plc;

namespace Gateway.Tests;

public class HostAnswerTests
{
    static readonly PlcMap Map = PlcMap.StackerV1;

    sealed class Spy(PlcMemory m) : PlcView(m, PlcWriter.Host)
    {
        public readonly List<string> Order = [];
        public override void SetBit(int address, bool value)
        {
            base.SetBit(address, value);
            Order.Add($"{Map.Entries.Single(e => e.Area == PlcArea.HostBits && e.Address == address).Name}={value}");
        }
        public override void SetWords(int address, ReadOnlySpan<ushort> values)
        {
            base.SetWords(address, values);
            var end = address + values.Length;
            foreach (var e in Map.Entries.Where(e => e.Area == PlcArea.HostWords && e.Address >= address && e.Address < end))
                Order.Add(e.Name);
        }
    }

    static (PlcMemory m, Spy host) Rig()
    {
        var m = new PlcMemory(Map.BitCount, Map.WordCount);
        return (m, new Spy(m));
    }

    [Fact]
    public void Allow_writes_result_words_reject_code_echo_checksum_then_ack_last()
    {
        var (m, host) = Rig();
        HostAnswer.Write(host, Map, 184, new TrackInAnswer(true, 7, 0));
        Assert.Equal(new[] { "RecipeNo", "HostResultCode", "HostRejectCode", "HostSeqEcho", "HostChecksum", "TrackInNg=False", "TrackInAck=True" }, host.Order);
        Assert.True(Map.CanStart(m, 184));
        Assert.Equal(7, m.GetWord(Map.Word("RecipeNo").Address));
    }

    [Fact]
    public void Reject_raises_ng_before_ack_and_never_passes_CanStart()
    {
        var (m, host) = Rig();
        HostAnswer.Write(host, Map, 184, new TrackInAnswer(false, 0, 3));
        Assert.Equal(new[] { "TrackInNg=True", "TrackInAck=True" }, host.Order.TakeLast(2));
        Assert.False(Map.CanStart(m, 184));
        Assert.Equal(PlcMap.HostResultReject, m.GetWord(Map.Word("HostResultCode").Address));
        Assert.Equal(3, m.GetWord(Map.Word("HostRejectCode").Address));
        Assert.True(Map.IsHostRecordConsistent(m));
        Assert.Equal(184L, Map.ReadHostSeq(m));
    }

    [Fact]
    public void A_leftover_ng_from_an_interrupted_lowering_cannot_turn_an_allow_into_a_reject()
    {
        var (m, host) = Rig();
        host.SetBit(Map.Bit("TrackInNg").Address, true);
        HostAnswer.Write(host, Map, 5, new TrackInAnswer(true, 0, 0));
        Assert.True(Map.CanStart(m, 5));
    }

    [Fact]
    public void Seq_echo_keeps_the_high_word()
    {
        var (m, host) = Rig();
        HostAnswer.Write(host, Map, 0x0001_0002, new TrackInAnswer(true, 0, 0));
        Assert.Equal(0x0001_0002L, Map.ReadHostSeq(m));
    }

    [Fact]
    public void Lower_takes_ack_down_before_ng()
    {
        var (m, host) = Rig();
        HostAnswer.Write(host, Map, 1, new TrackInAnswer(false, 0, 1));
        host.Order.Clear();
        HostAnswer.Lower(host, Map);
        Assert.Equal(new[] { "TrackInAck=False", "TrackInNg=False" }, host.Order);
    }

    [Fact]
    public void Allow_answer_carries_the_recipe()
    {
        var a = TrackInAnswer.FromResponse("""{"txnId":"S:000001","decision":"ALLOW","reasons":[],"recipeNo":12}""");
        Assert.Equal(new TrackInAnswer(true, 12, 0), a);
    }

    [Fact]
    public void Allow_without_recipe_is_recipe_zero()
    {
        Assert.Equal(new TrackInAnswer(true, 0, 0), TrackInAnswer.FromResponse("""{"txnId":"S:000001","decision":"ALLOW","reasons":[],"recipeNo":null}"""));
    }

    [Theory]
    [InlineData("STEP_MISMATCH", 1)]
    [InlineData("ALREADY_RUNNING", 2)]
    [InlineData("HOLD", 3)]
    [InlineData("EQUIPMENT_STATE", 4)]
    [InlineData("NO_LOT", 5)]
    [InlineData("TXN_CONFLICT", 6)]
    [InlineData("SOMETHING_NEW", 99)]
    public void Reject_uses_the_code_of_the_first_reason(string code, ushort number)
    {
        var a = TrackInAnswer.FromResponse($$"""{"txnId":"S:000001","decision":"REJECT","reasons":[{"code":"{{code}}","target":"t","observed":"o","expected":"e"},{"code":"HOLD","target":"t","observed":"o","expected":"e"}],"recipeNo":null}""");
        Assert.Equal(new TrackInAnswer(false, 0, number), a);
    }

    [Fact]
    public void Revoked_allow_is_a_refusal()
    {
        var a = TrackInAnswer.FromResponse("""{"txnId":"S:000001","decision":"ALLOW","reasons":[],"recipeNo":3,"revoked":true,"revokedBy":"S:000002"}""");
        Assert.Equal(new TrackInAnswer(false, 0, HostAnswer.RevokedCode), a);
    }

    [Fact]
    public void A_bad_request_on_one_lane_is_left_unanswered_and_does_not_stop_another_lane()
    {
        var crane = PlcMap.Crane;
        var badMemory = new PlcMemory(crane.BitCount, crane.WordCount);
        var goodMemory = new PlcMemory(crane.BitCount, crane.WordCount);
        var tooLong = new TrackInAnswer(true, 1, 0) { DestLocation = "THIRTEEN-CHRS" }; // 13 chars into a 12-char area: ArgumentException
        var fine = new TrackInAnswer(true, 1, 0) { DestLocation = "RACK-01" };

        Assert.False(HandshakeWorker.TryWriteAnswer(new PlcView(badMemory, PlcWriter.Host, crane), crane, 5, tooLong, out var why));
        Assert.NotEmpty(why);
        Assert.False(badMemory.GetBit(crane.Bit("TrackInAck").Address)); // no Ack: the equipment stays waiting
        Assert.True(HandshakeWorker.TryWriteAnswer(new PlcView(goodMemory, PlcWriter.Host, crane), crane, 6, fine, out _));
        Assert.True(goodMemory.GetBit(crane.Bit("TrackInAck").Address));
    }
}
