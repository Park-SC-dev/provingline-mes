using ProvingLine.Contracts.Plc;

namespace Contracts.Tests;

public class PlcTests
{
    [Fact]
    public void Encode_decode_roundtrip()
    {
        var words = AsciiWords.Encode("T-00412", 4);
        Assert.Equal(4, words.Length);
        Assert.Equal((ushort)0x542D, words[0]); // 'T','-' high byte first
        Assert.Equal((ushort)0x3200, words[3]); // "2" in the high byte, blank low byte 0x00
        Assert.Equal("T-00412", AsciiWords.Decode(words));
    }

    [Fact]
    public void Encode_pads_blank_with_zero_words()
    {
        var words = AsciiWords.Encode("AB", 3);
        Assert.Equal(new ushort[] { 0x4142, 0, 0 }, words);
        Assert.Equal("AB", AsciiWords.Decode(words));
    }

    [Fact]
    public void Lot_code_of_20_chars_takes_ten_words_high_byte_first()
    {
        var lot = "LOT-2026-11-08-00042"; // 20 chars
        Assert.Equal(20, lot.Length);
        var words = AsciiWords.Encode(lot, 10);
        Assert.Equal((ushort)(('L' << 8) | 'O'), words[0]);
        Assert.Equal((ushort)(('4' << 8) | '2'), words[9]);
        Assert.Equal(lot, AsciiWords.Decode(words));
    }

    [Fact]
    public void Rejects_text_longer_than_area()
    {
        Assert.Throws<ArgumentException>(() => AsciiWords.Encode("T-004123X", 4));
        Assert.Throws<ArgumentException>(() => AsciiWords.Encode("한글", 4));
    }

    [Fact]
    public void Memory_bits_and_words_are_bounds_checked()
    {
        var m = new PlcMemory(16, 8);
        m.SetBit(3, true);
        Assert.True(m.GetBit(3));
        Assert.False(m.GetBit(4));
        m.SetWords(2, new ushort[] { 1, 2, 3 });
        Assert.Equal((ushort)2, m.GetWord(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => m.GetBit(16));
        Assert.Throws<ArgumentOutOfRangeException>(() => m.SetWords(7, new ushort[] { 1, 2 }));
    }

    static void WriteEquipmentRecord(PlcMemory m, long seq, string lot, ushort good)
    {
        var map = PlcMap.StackerV1;
        var payload = new ushort[map.EquipmentPayloadLength];
        payload[0] = (ushort)(seq >> 16);
        payload[1] = (ushort)(seq & 0xFFFF);
        AsciiWords.Encode(lot, 10).CopyTo(payload, 6);
        payload[map.Word("QtyGood").Address - map.EquipmentWords.Start] = good;
        m.SetWords(map.EquipmentWords.Start, payload);
        m.SetWords(map.EquipmentChecksumAddress, new[] { PlcMap.Checksum(payload) });
    }

    [Fact]
    public void Checksum_passes_for_complete_write()
    {
        var m = new PlcMemory(PlcMap.StackerV1.BitCount, PlcMap.StackerV1.WordCount);
        WriteEquipmentRecord(m, 184, "LOT-A", 24);
        Assert.True(PlcMap.StackerV1.IsEquipmentRecordConsistent(m));
        Assert.Equal(184, PlcMap.StackerV1.ReadEquipmentSeq(m));
    }

    [Fact]
    public void Checksum_detects_partial_write()
    {
        var map = PlcMap.StackerV1;
        var m = new PlcMemory(map.BitCount, map.WordCount);
        WriteEquipmentRecord(m, 184, "LOT-A", 24);
        // a second record is being written: only seq and first lot words landed
        m.SetWords(map.EquipmentWords.Start, new ushort[] { 0, 185 });
        Assert.False(map.IsEquipmentRecordConsistent(m));
        // lot text torn in the middle while seq is unchanged
        var m2 = new PlcMemory(map.BitCount, map.WordCount);
        WriteEquipmentRecord(m2, 184, "LOT-A", 24);
        m2.SetWords(map.Word("LotCode").Address + 1, new ushort[] { 0x5858 });
        Assert.False(map.IsEquipmentRecordConsistent(m2));
    }

    [Fact]
    public void Bits_are_owned_by_one_writer()
    {
        var map = PlcMap.StackerV1;
        var bits = map.Entries.Where(e => e.Area is PlcArea.EquipmentBits or PlcArea.HostBits).ToList();
        Assert.Equal(bits.Count, bits.Select(b => b.Address).Distinct().Count());
        Assert.All(bits, b => Assert.Equal(b.Area == PlcArea.EquipmentBits ? PlcWriter.Equipment : PlcWriter.Host, b.Writer));
        foreach (var name in new[] { "TrackInReq", "TrackOutReq", "Heartbeat", "Alarm" })
            Assert.Equal(PlcWriter.Equipment, map.Bit(name).Writer);
        foreach (var name in new[] { "TrackInAck", "TrackInNg", "TrackOutAck" })
            Assert.Equal(PlcWriter.Host, map.Bit(name).Writer);
        // every address has at most one owner, and OwnerOfBit agrees
        for (var i = 0; i < map.BitCount; i++)
            Assert.Equal(bits.FirstOrDefault(b => b.Address == i)?.Writer, map.OwnerOfBit(i));
    }

    [Fact]
    public void Word_entries_do_not_overlap_and_sit_in_their_writers_area()
    {
        var map = PlcMap.StackerV1;
        var words = map.Entries.Where(e => e.Area is PlcArea.EquipmentWords or PlcArea.HostWords)
            .OrderBy(e => e.Address).ToList();
        for (var i = 1; i < words.Count; i++)
            Assert.True(words[i - 1].Address + words[i - 1].Length <= words[i].Address, words[i].Name);
        Assert.All(words, w => Assert.Equal(w.Area == PlcArea.EquipmentWords ? PlcWriter.Equipment : PlcWriter.Host, w.Writer));
        Assert.All(words, w => Assert.True(w.Address + w.Length <= map.WordCount));
        Assert.Equal(10, map.Word("LotCode").Length);
        Assert.Equal(2, map.Word("Seq").Length);
        Assert.Equal(map.Word("QtyBad").Address + 1 + 3 + 2, map.EquipmentChecksumAddress); // QtyBad, ToolCode(3), FactoryTs(2), then checksum
    }

    [Fact]
    public void Factory_time_is_inside_the_checked_record_high_word_first()
    {
        var map = PlcMap.StackerV1;
        var ts = map.Word("FactoryTs");
        Assert.Equal(2, ts.Length);
        Assert.Equal(PlcType.UInt32, ts.Type);
        Assert.Equal(PlcWriter.Equipment, ts.Writer);
        Assert.True(ts.Address + ts.Length <= map.EquipmentChecksumAddress, "FactoryTs must be covered by the checksum");
        var m = new PlcMemory(map.BitCount, map.WordCount);
        m.SetWords(ts.Address, new ushort[] { 0x0001, 0x0002 });
        Assert.Equal(0x10002L, map.ReadEquipmentFactoryTs(m));
    }

    [Fact]
    public void There_is_one_decoder_for_two_word_values()
    {
        var map = PlcMap.StackerV1;
        var m = new PlcMemory(map.BitCount, map.WordCount);
        m.SetWords(map.Word("FactoryTs").Address, new ushort[] { 0xFFFF, 0x0001 });
        m.SetWords(map.Word("Seq").Address, new ushort[] { 0x0002, 0x0003 });
        var words = m.GetWords(0, map.WordCount);
        Assert.Equal(map.ReadEquipmentFactoryTs(m), map.ReadUInt32(words, "FactoryTs"));
        Assert.Equal(0xFFFF0001L, map.ReadUInt32(words, "FactoryTs")); // unsigned: never negative
        Assert.Equal(map.ReadEquipmentSeq(m), map.ReadUInt32(words, "Seq"));
    }

    [Fact]
    public void CanStart_reads_a_seq_echo_above_16_bits()
    {
        var map = PlcMap.StackerV1;
        var m = new PlcMemory(map.BitCount, map.WordCount);
        var host = new ushort[map.HostPayloadLength];
        uint seq = 0x0001_0002;
        host[0] = (ushort)(seq >> 16); host[1] = (ushort)seq;
        m.SetWords(map.HostWords.Start, host);
        m.SetWords(map.HostChecksumAddress, new[] { PlcMap.Checksum(host) });
        m.SetBit(map.Bit("TrackInAck").Address, true);
        Assert.True(map.CanStart(m, seq));
        Assert.False(map.CanStart(m, 2));
    }

    [Theory]
    [InlineData("TrackInReq", 0, PlcWriter.Equipment)]
    [InlineData("TrackOutReq", 1, PlcWriter.Equipment)]
    [InlineData("Heartbeat", 2, PlcWriter.Equipment)]
    [InlineData("Alarm", 3, PlcWriter.Equipment)]
    [InlineData("TrackInAck", 16, PlcWriter.Host)]
    [InlineData("TrackInNg", 17, PlcWriter.Host)]
    [InlineData("TrackOutAck", 18, PlcWriter.Host)]
    [InlineData("HostHeartbeat", 19, PlcWriter.Host)]
    public void Each_bit_has_the_expected_address_and_owner(string name, int address, PlcWriter owner)
    {
        var e = PlcMap.StackerV1.Bit(name);
        Assert.Equal(address, e.Address);
        Assert.Equal(owner, e.Writer);
        Assert.Equal(owner, PlcMap.StackerV1.OwnerOfBit(address));
    }

    static void WriteHostAnswer(PlcMemory m, ulong seq, ushort result, bool ng = false, bool ack = true, bool fixChecksum = true)
    {
        var map = PlcMap.StackerV1;
        var p = new ushort[map.HostPayloadLength];
        p[0] = (ushort)(seq >> 16); p[1] = (ushort)(seq & 0xFFFF);
        p[2] = 7; p[3] = result; p[4] = result == 0 ? (ushort)0 : (ushort)9;
        m.SetWords(map.HostWords.Start, p);
        m.SetWords(map.HostChecksumAddress, new[] { (ushort)(PlcMap.Checksum(p) + (fixChecksum ? 0 : 1)) });
        m.SetBit(map.Bit("TrackInNg").Address, ng);
        m.SetBit(map.Bit("TrackInAck").Address, ack);
    }

    [Fact]
    public void Host_checksum_is_checked_by_IsHostRecordConsistent()
    {
        var map = PlcMap.StackerV1;
        var m = new PlcMemory(map.BitCount, map.WordCount);
        WriteHostAnswer(m, 184, 0);
        Assert.True(map.IsHostRecordConsistent(m));
        m.SetWords(map.Word("RecipeNo").Address, new ushort[] { 99 });
        Assert.False(map.IsHostRecordConsistent(m));
        Assert.Equal(184, map.ReadHostSeq(m));
    }

    [Fact]
    public void CanStart_true_only_when_all_four_conditions_hold()
    {
        var map = PlcMap.StackerV1;
        var m = new PlcMemory(map.BitCount, map.WordCount);
        WriteHostAnswer(m, 184, 0);
        Assert.True(map.CanStart(m, 184));
    }

    [Fact]
    public void CanStart_false_without_ack()
    {
        var map = PlcMap.StackerV1;
        var m = new PlcMemory(map.BitCount, map.WordCount);
        WriteHostAnswer(m, 184, 0, ack: false);
        Assert.False(map.CanStart(m, 184));
    }

    [Fact]
    public void CanStart_false_when_seq_echo_is_stale()
    {
        var map = PlcMap.StackerV1;
        var m = new PlcMemory(map.BitCount, map.WordCount);
        WriteHostAnswer(m, 183, 0);
        Assert.False(map.CanStart(m, 184));
        WriteHostAnswer(m, 0x1_0000 + 184, 0); // high word differs
        Assert.False(map.CanStart(m, 184));
    }

    [Fact]
    public void CanStart_false_when_host_checksum_is_wrong()
    {
        var map = PlcMap.StackerV1;
        var m = new PlcMemory(map.BitCount, map.WordCount);
        WriteHostAnswer(m, 184, 0, fixChecksum: false);
        Assert.False(map.CanStart(m, 184));
    }

    [Fact]
    public void CanStart_false_when_result_is_reject_even_with_ack()
    {
        var map = PlcMap.StackerV1;
        var m = new PlcMemory(map.BitCount, map.WordCount);
        WriteHostAnswer(m, 184, PlcMap.HostResultReject, ng: true);
        Assert.False(map.CanStart(m, 184));
        // Ng bit alone also blocks, even if the result word says allow
        WriteHostAnswer(m, 184, 0, ng: true);
        Assert.False(map.CanStart(m, 184));
    }

    [Fact]
    public void View_lets_each_side_write_only_its_own_area()
    {
        var map = PlcMap.StackerV1;
        var m = new PlcMemory(map.BitCount, map.WordCount);
        var eq = new PlcView(m, PlcWriter.Equipment);
        var host = new PlcView(m, PlcWriter.Host);

        eq.SetBit(map.Bit("TrackInReq").Address, true);
        eq.SetWords(map.EquipmentWords.Start, new ushort[] { 1, 2 });
        host.SetBit(map.Bit("TrackInAck").Address, true);
        host.SetWords(map.HostWords.Start, new ushort[] { 3, 4 });
        Assert.True(host.GetBit(map.Bit("TrackInReq").Address)); // reads are free

        Assert.Throws<InvalidOperationException>(() => eq.SetBit(map.Bit("TrackInAck").Address, true));
        Assert.Throws<InvalidOperationException>(() => host.SetBit(map.Bit("TrackInReq").Address, false));
        Assert.Throws<InvalidOperationException>(() => eq.SetWords(map.HostWords.Start, new ushort[] { 1 }));
        Assert.Throws<InvalidOperationException>(() => host.SetWords(map.EquipmentWords.Start, new ushort[] { 1 }));
        Assert.Throws<InvalidOperationException>(() => eq.SetBit(10, true)); // unowned bit
        // a span crossing out of the equipment area is refused as a whole
        Assert.Throws<InvalidOperationException>(() => eq.SetWords(map.EquipmentWords.Start + map.EquipmentWords.Length - 1, new ushort[] { 1, 2 }));
        Assert.False(m.GetBit(map.Bit("TrackInAck").Address) && !host.GetBit(map.Bit("TrackInAck").Address));
    }

    [Fact]
    public void A_stored_image_comes_back_whole()
    {
        var map = PlcMap.StackerV1;
        var a = new PlcMemory(map.BitCount, map.WordCount);
        a.SetBit(3, true);
        a.SetWords(5, new ushort[] { 7, 8 });

        var b = new PlcMemory(map.BitCount, map.WordCount);
        b.Load(a.GetBits(), a.GetWords(0, a.WordCount));

        Assert.Equal(a.GetBits(), b.GetBits());
        Assert.Equal(a.GetWords(0, a.WordCount), b.GetWords(0, b.WordCount));
    }

    [Fact]
    public void An_image_of_another_size_is_refused_and_changes_nothing()
    {
        var m = new PlcMemory(4, 4);
        m.SetBit(1, true);
        Assert.Throws<ArgumentException>(() => m.Load(new bool[3], new ushort[4]));
        Assert.Throws<ArgumentException>(() => m.Load(new bool[4], new ushort[5]));
        Assert.True(m.GetBit(1));
    }
    /// <summary>
    /// Carry note C20: Snapshot copies bits and words under one lock. A writer swaps two whole images (Load, one lock: all bits set with all words 1, or all
    /// clear with all words 0); every snapshot taken meanwhile is one of the two, never bits of one beside words of the other. The copy is the caller's.
    /// </summary>
    [Fact]
    public async Task Snapshot_is_one_image_of_bits_and_words()
    {
        var m = new PlcMemory(64, 256);
        bool[] onBits = [.. Enumerable.Repeat(true, 64)], offBits = new bool[64];
        ushort[] onWords = [.. Enumerable.Repeat((ushort)1, 256)], offWords = new ushort[256];
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(() =>
        {
            for (var k = 0; !stop.IsCancellationRequested; k++)
                if (k % 2 == 0) m.Load(onBits, onWords); else m.Load(offBits, offWords);
        }, TestContext.Current.CancellationToken);
        try
        {
            for (var k = 0; k < 20_000; k++)
            {
                var (bits, words) = m.Snapshot();
                var on = bits[0];
                Assert.True(bits.All(b => b == on) && words.All(w => w == (on ? 1 : 0)), $"snapshot {k} mixes two images");
            }
        }
        finally { stop.Cancel(); }
        await writer;
        var copy = m.Snapshot();
        copy.Bits[0] = !copy.Bits[0];
        copy.Words[0] = 42;
        Assert.NotEqual(42, m.GetWord(0));
        Assert.NotEqual(copy.Bits[0], m.GetBit(0));
    }
}
