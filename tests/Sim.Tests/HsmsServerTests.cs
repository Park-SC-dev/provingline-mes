using System.Buffers.Binary;
using System.Net.Sockets;
using FactorySim.Secs;
using ProvingLine.Contracts.Plc;
using ProvingLine.Contracts.Secs;

namespace Sim.Tests;

/// <summary>
/// HsmsEquipmentServer, the passive side of the E37 session: Select before data (Review Focus 5), Linktest, the image report on a change,
/// and a malformed frame ends only its own connection.
/// </summary>
public class HsmsServerTests
{
    static readonly PlcMap Map = PlcMap.StackerV1;
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    sealed class Fixture : IAsyncDisposable
    {
        public readonly PlcMemory Memory = new(Map.BitCount, Map.WordCount);
        public HsmsEquipmentServer Server = null!;

        public static async Task<Fixture> StartAsync(TimeSpan? t7 = null, TimeSpan? t8 = null)
        {
            var f = new Fixture();
            f.Server = new HsmsEquipmentServer(new Dictionary<ushort, (PlcMemory, PlcMap)> { [1] = (f.Memory, Map) }, 0)
            {
                T7 = t7 ?? Hsms.T7, T8 = t8 ?? Hsms.T8, ReportPeriod = TimeSpan.FromMilliseconds(10),
            };
            await f.Server.StartAsync();
            return f;
        }

        readonly List<TcpClient> _clients = [];

        /// <summary>A new connection; the fixture disposes its client (carry note C25).</summary>
        public async Task<NetworkStream> ConnectAsync()
        {
            var tcp = new TcpClient { NoDelay = true };
            _clients.Add(tcp);
            await tcp.ConnectAsync("127.0.0.1", Server.Port, Ct);
            return tcp.GetStream();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var c in _clients) c.Dispose();
            await Server.DisposeAsync();
        }
    }

    static async Task<HsmsMessage> ReadAsync(NetworkStream s) =>
        Hsms.Parse(await Hsms.ReadMessageAsync(s, Hsms.T8, Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct));

    /// <summary>Reads until a message other than an S6F11 report comes (a report may arrive at any time once selected).</summary>
    static async Task<HsmsMessage> ReadAnswerAsync(NetworkStream s)
    {
        while (true)
        {
            var m = await ReadAsync(s);
            if (m.Header is not { IsData: true, Stream: 6, Function: 11 }) return m;
        }
    }

    static async Task<bool> ClosedAsync(NetworkStream s, TimeSpan within)
    {
        var buffer = new byte[256];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(within);
        try { while (await s.ReadAsync(buffer, timeout.Token) > 0) { } return true; }
        catch (OperationCanceledException) { return false; }
        catch (IOException) { return true; }
    }

    static async Task SelectAsync(NetworkStream s)
    {
        await s.WriteAsync(Hsms.Control(Hsms.STypeSelectReq, 100), Ct);
        var rsp = await ReadAsync(s);
        Assert.Equal((Hsms.STypeSelectRsp, Hsms.SelectOk, 100u), (rsp.Header.SType, rsp.Header.Byte3, rsp.Header.SystemBytes));
    }

    [Fact]
    public async Task Data_before_select_is_rejected()
    {
        await using var f = await Fixture.StartAsync();
        var s = await f.ConnectAsync();
        await s.WriteAsync(Hsms.Data(1, 1, 13, true, 42, PlcImageTunnel.EstablishRequest()), Ct);
        var reject = await ReadAsync(s);
        Assert.Equal(Hsms.STypeRejectReq, reject.Header.SType);
        Assert.Equal(Hsms.RejectNotSelected, reject.Header.Byte3);
        Assert.Equal(Hsms.STypeData, reject.Header.Byte2); // the SType of the rejected message
        Assert.Equal(42u, reject.Header.SystemBytes);

        // the connection stays NOT SELECTED and usable: Select now succeeds and the same request is answered
        await SelectAsync(s);
        await s.WriteAsync(Hsms.Data(1, 1, 13, true, 43, PlcImageTunnel.EstablishRequest()), Ct);
        var established = await ReadAnswerAsync(s);
        Assert.Equal((1, 14, 43u), (established.Header.Stream, established.Header.Function, established.Header.SystemBytes));
        Assert.Equal(PlcImageTunnel.CommackOk, PlcImageTunnel.Commack(established.Body));
    }

    [Fact]
    public async Task Linktest_is_answered()
    {
        await using var f = await Fixture.StartAsync();
        var s = await f.ConnectAsync();
        await s.WriteAsync(Hsms.Control(Hsms.STypeLinktestReq, 9), Ct); // before Select too (E37)
        var rsp = await ReadAsync(s);
        Assert.Equal((Hsms.STypeLinktestRsp, 9u, Hsms.ControlSession), (rsp.Header.SType, rsp.Header.SystemBytes, rsp.Header.SessionId));
        await SelectAsync(s);
        await s.WriteAsync(Hsms.Control(Hsms.STypeLinktestReq, 10), Ct);
        Assert.Equal(Hsms.STypeLinktestRsp, (await ReadAnswerAsync(s)).Header.SType);
    }

    [Fact]
    public async Task A_selected_host_reads_the_image_and_is_told_of_each_change()
    {
        await using var f = await Fixture.StartAsync();
        var s = await f.ConnectAsync();
        await SelectAsync(s);
        await s.WriteAsync(Hsms.Data(1, 1, 13, true, 1, PlcImageTunnel.EstablishRequest()), Ct);
        Assert.Equal(14, (await ReadAnswerAsync(s)).Header.Function);

        var equipment = new PlcView(f.Memory, PlcWriter.Equipment, Map);
        equipment.SetWords(0, [0, 7]);
        await s.WriteAsync(Hsms.Data(1, 1, 3, true, 2, PlcImageTunnel.StatusRequest()), Ct);
        var status = await ReadAnswerAsync(s);
        var (bits, words) = PlcImageTunnel.StatusImage(status.Body, Map.BitCount, Map.WordCount);
        Assert.Equal((ushort)7, words[1]);
        Assert.False(bits[0]);

        equipment.SetBit(Map.Bit("TrackInReq").Address, true);
        while (true)
        {
            var m = await ReadAsync(s);
            Assert.Equal((6, 11, true), (m.Header.Stream, m.Header.Function, m.Header.ReplyExpected));
            await s.WriteAsync(Hsms.Reply(m.Header, PlcImageTunnel.ReportAck()), Ct);
            if (PlcImageTunnel.ReportImage(m.Body, Map.BitCount, Map.WordCount).Bits[Map.Bit("TrackInReq").Address]) break;
        }
    }

    [Fact]
    public async Task Unknown_command_and_foreign_address_are_refused_with_hcack()
    {
        await using var f = await Fixture.StartAsync();
        var s = await f.ConnectAsync();
        await SelectAsync(s);
        async Task<byte> Command(SecsItem body, uint sys)
        {
            await s.WriteAsync(Hsms.Data(1, 2, 41, true, sys, body), Ct);
            var m = await ReadAnswerAsync(s);
            Assert.Equal((2, 42, sys), (m.Header.Stream, m.Header.Function, m.Header.SystemBytes));
            return PlcImageTunnel.Hcack(m.Body);
        }
        var heartbeat = Map.Bit("HostHeartbeat").Address;
        Assert.Equal(PlcImageTunnel.HcackNoSuchCommand, await Command(new SecsList([new SecsAscii("ERASE"), new SecsList([])]), 1));
        Assert.Equal(PlcImageTunnel.HcackBadParameter, await Command(PlcImageTunnel.WriteBitsCommand(0, [true]), 2));          // TrackInReq is the equipment's
        Assert.Equal(PlcImageTunnel.HcackBadParameter, await Command(PlcImageTunnel.WriteWordsCommand(Map.WordCount, [1]), 3)); // past the last word
        Assert.Equal(PlcImageTunnel.HcackBadParameter, await Command(new SecsList([new SecsAscii(PlcImageTunnel.WriteBits), new SecsList([])]), 4)); // no parameters
        Assert.False(f.Memory.GetBit(0));
        Assert.Equal(PlcImageTunnel.HcackOk, await Command(PlcImageTunnel.WriteBitsCommand(heartbeat, [true]), 5));
        Assert.True(f.Memory.GetBit(heartbeat));
    }

    [Theory]
    [InlineData("FFFFFFFF")]              // a length far past the limit
    [InlineData("00000005")]              // shorter than the header
    [InlineData("0000000A" + "FFFF0000000100000001" + "00")] // a control message with a body byte that is not part of its length: the next length lies
    public async Task A_malformed_frame_ends_only_that_connection(string hex)
    {
        await using var f = await Fixture.StartAsync(t8: TimeSpan.FromMilliseconds(300));
        var bad = await f.ConnectAsync();
        await bad.WriteAsync(Convert.FromHexString(hex), Ct);
        Assert.True(await ClosedAsync(bad, TimeSpan.FromSeconds(5)), "잘못된 프레임 뒤에도 연결이 닫히지 않았습니다.");

        var good = await f.ConnectAsync();
        await good.WriteAsync(Hsms.Control(Hsms.STypeLinktestReq, 1), Ct);
        Assert.Equal(Hsms.STypeLinktestRsp, (await ReadAsync(good)).Header.SType);
    }

    [Fact]
    public async Task A_body_that_is_not_a_secs_item_ends_the_connection()
    {
        await using var f = await Fixture.StartAsync();
        var s = await f.ConnectAsync();
        await SelectAsync(s);
        var frame = new byte[Hsms.LengthBytes + Hsms.HeaderLength + 2];
        BinaryPrimitives.WriteUInt32BigEndian(frame, Hsms.HeaderLength + 2);
        frame[4] = 0; frame[5] = 1; frame[6] = 0x82; frame[7] = 41; // S2F41 W, session 1
        frame[14] = 0x01; frame[15] = 0x05;                        // L[5] with nothing after it
        await s.WriteAsync(frame, Ct);
        Assert.True(await ClosedAsync(s, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_connection_never_selected_is_closed_after_t7()
    {
        await using var f = await Fixture.StartAsync(t7: TimeSpan.FromMilliseconds(200));
        var s = await f.ConnectAsync();
        Assert.True(await ClosedAsync(s, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Separate_closes_the_connection()
    {
        await using var f = await Fixture.StartAsync();
        var s = await f.ConnectAsync();
        await SelectAsync(s);
        await s.WriteAsync(Hsms.Control(Hsms.STypeSeparateReq, 5), Ct);
        Assert.True(await ClosedAsync(s, TimeSpan.FromSeconds(5)));
    }
    /// <summary>Carry note C25: a session that ended is dropped at the next accept, so many short connections do not pile up one task each until the server stops.</summary>
    [Fact]
    public async Task Ended_sessions_are_not_kept()
    {
        await using var f = await Fixture.StartAsync();
        for (var k = 0; k < 10; k++)
        {
            using var c = new TcpClient();
            await c.ConnectAsync("127.0.0.1", f.Server.Port, Ct);
        }
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (true)
        {
            using (var probe = new TcpClient()) await probe.ConnectAsync("127.0.0.1", f.Server.Port, Ct);
            await Task.Delay(50, Ct);
            if (f.Server.SessionCount <= 2) break;
            Assert.True(DateTimeOffset.UtcNow < deadline, $"끝난 세션 {f.Server.SessionCount}개가 남아 있습니다.");
        }
    }
}
