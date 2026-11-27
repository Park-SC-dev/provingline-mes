using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Eap.Gateway;
using Microsoft.Extensions.Logging.Abstractions;
using ProvingLine.Contracts.Plc;
using ProvingLine.Contracts.Secs;

namespace Gateway.Tests;

/// <summary>
/// HsmsTransport's failure paths on the host side (carry notes C21, C23): a host write the equipment never answers, a Reject.req, and an S6F11 this side
/// cannot read each lose the link (a link failure, the worker is woken) and the next ConnectAsync works again. A host write waits CommandTimeout, not T3.
/// </summary>
public class HsmsTransportTests
{
    static readonly PlcMap Map = PlcMap.StackerV1;
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A scripted equipment on one device (ID 1): Select, S1F13, S1F3 with an all-zero image and Linktest are answered; an S2F41 is answered (HCACK 0) only
    /// while AnswerCommands is true. Send puts a frame on the newest connection.
    /// </summary>
    sealed class ScriptedEquipment : IAsyncDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly List<TcpClient> _clients = [];
        readonly CancellationTokenSource _stop = new();
        readonly Task _accepting;
        volatile NetworkStream? _current;
        public volatile bool AnswerCommands = true;
        public int Connections;

        public ScriptedEquipment()
        {
            _listener.Start();
            _accepting = AcceptAsync();
        }

        public string Endpoint => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        async Task AcceptAsync()
        {
            var sessions = new List<Task>();
            try
            {
                while (true)
                {
                    var c = await _listener.AcceptTcpClientAsync(_stop.Token);
                    lock (_clients) _clients.Add(c);
                    Interlocked.Increment(ref Connections);
                    var s = c.GetStream();
                    _current = s;
                    sessions.Add(ServeAsync(s));
                }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException) { }
            await Task.WhenAll(sessions);
        }

        async Task ServeAsync(NetworkStream s)
        {
            try
            {
                while (true)
                {
                    var m = Hsms.Parse(await Hsms.ReadMessageAsync(s, Hsms.T8, _stop.Token));
                    var h = m.Header;
                    byte[]? answer = (h.SType, h.Stream, h.Function) switch
                    {
                        (Hsms.STypeSelectReq, _, _) => Hsms.Control(Hsms.STypeSelectRsp, h.SystemBytes, Hsms.SelectOk),
                        (Hsms.STypeLinktestReq, _, _) => Hsms.Control(Hsms.STypeLinktestRsp, h.SystemBytes),
                        (Hsms.STypeData, 1, 13) => Hsms.Reply(h, PlcImageTunnel.EstablishAnswer()),
                        (Hsms.STypeData, 1, 3) => Hsms.Reply(h, PlcImageTunnel.StatusAnswer(m.Body, new bool[Map.BitCount], new ushort[Map.WordCount])),
                        (Hsms.STypeData, 2, 41) when AnswerCommands => Hsms.Reply(h, PlcImageTunnel.CommandAnswer(PlcImageTunnel.HcackOk)),
                        _ => null,
                    };
                    if (answer is not null) await s.WriteAsync(answer, _stop.Token);
                }
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException or TimeoutException or FormatException) { }
        }

        public Task SendAsync(byte[] frame) => _current!.WriteAsync(frame, _stop.Token).AsTask();

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            lock (_clients) foreach (var c in _clients) c.Dispose();
            await _accepting;
            _stop.Dispose();
        }
    }

    static readonly int HostBit = Enumerable.Range(0, Map.BitCount).First(a => Map.OwnerOfBit(a) == PlcWriter.Host);

    static HsmsTransport Transport(ScriptedEquipment e, Action wake, TimeSpan? command = null) =>
        new(e.Endpoint, 1, Map, wake, NullLogger.Instance) { CommandTimeout = command ?? TimeSpan.FromMilliseconds(300) };

    /// <summary>After a link failure the next ConnectAsync selects again and a host write goes through.</summary>
    static async Task ReconnectsAsync(HsmsTransport t, ScriptedEquipment e)
    {
        var before = e.Connections;
        await t.ConnectAsync(Ct);
        Assert.True(t.Connected);
        Assert.Equal(before + 1, e.Connections);
        Assert.Equal(Map.BitCount, (await t.ReadBitsAsync(Ct)).Length);
        t.Host.SetBit(HostBit, true);
        Assert.True((await t.ReadBitsAsync(Ct))[HostBit]);
    }

    [Fact]
    public async Task Unanswered_host_write_is_a_link_failure_after_the_command_timeout_not_t3()
    {
        Assert.True(new HsmsTransport("127.0.0.1:1", 1, Map, () => { }, NullLogger.Instance).CommandTimeout < Hsms.T3); // the default too
        await using var e = new ScriptedEquipment();
        await using var t = Transport(e, () => { });
        await t.ConnectAsync(Ct);
        e.AnswerCommands = false; // the equipment stalls: the S2F41 is read and never answered
        var clock = Stopwatch.StartNew();
        var x = Assert.Throws<TimeoutException>(() => t.Host.SetBit(HostBit, true));
        Assert.True(t.IsLinkFailure(x));
        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(3));
        Assert.False(t.Connected);
        await Assert.ThrowsAsync<IOException>(() => t.ReadBitsAsync(Ct)); // the image is not served from a lost link
        e.AnswerCommands = true;
        await ReconnectsAsync(t, e);
    }

    [Fact]
    public async Task Reject_req_from_the_equipment_loses_the_link_and_wakes_the_worker()
    {
        await using var e = new ScriptedEquipment();
        var woken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var t = Transport(e, () => woken.TrySetResult());
        await t.ConnectAsync(Ct);
        var refused = Hsms.Parse(Hsms.Data(1, 6, 12, false, 77, PlcImageTunnel.ReportAck()).AsSpan(Hsms.LengthBytes)).Header;
        await e.SendAsync(Hsms.Reject(refused, Hsms.RejectTransactionNotOpen));
        await woken.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(t.Connected);
        var x = await Assert.ThrowsAsync<IOException>(() => t.ReadWordsAsync(Ct));
        Assert.True(t.IsLinkFailure(x));
        await ReconnectsAsync(t, e);
    }

    [Fact]
    public async Task Malformed_report_loses_the_link_and_wakes_the_worker()
    {
        await using var e = new ScriptedEquipment();
        var woken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var t = Transport(e, () => woken.TrySetResult());
        await t.ConnectAsync(Ct);
        // an S6F11 whose body is not the image report (an empty list): this side cannot read it, so the two sides do not speak the same tunnel
        await e.SendAsync(Hsms.Data(1, 6, 11, true, 5, new SecsList([])));
        await woken.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(t.Connected);
        var x = await Assert.ThrowsAsync<IOException>(() => t.ReadBitsAsync(Ct));
        Assert.True(t.IsLinkFailure(x));
        await ReconnectsAsync(t, e);
    }
}
