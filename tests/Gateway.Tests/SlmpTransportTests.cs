using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Eap.Gateway;
using Microsoft.Extensions.Logging.Abstractions;
using ProvingLine.Contracts.Plc;

namespace Gateway.Tests;

/// <summary>
/// SlmpTransport reads are asynchronous (P2 Task 9, ruling G10): a read waits for the wire without holding a thread, the caller's cancellation ends it at once,
/// and a server that never answers is a link failure after the SLMP monitoring time, not a read that hangs.
/// </summary>
public class SlmpTransportTests
{
    /// <summary>Accepts connections and never answers, like a PLC whose CPU stopped.</summary>
    sealed class SilentServer : IAsyncDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly List<TcpClient> _clients = [];
        readonly Task _accepting;

        public SilentServer()
        {
            _listener.Start();
            _accepting = Task.Run(async () =>
            {
                try { while (true) { var c = await _listener.AcceptTcpClientAsync(); lock (_clients) _clients.Add(c); } }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            });
        }

        public string Endpoint => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _accepting;
            lock (_clients) foreach (var c in _clients) c.Dispose();
        }
    }

    static SlmpTransport Transport(SilentServer server) =>
        new(server.Endpoint, 1, PlcMap.StackerV1, () => { }, NullLogger.Instance, poll: TimeSpan.FromHours(1));

    [Fact]
    public async Task A_read_ends_at_the_callers_cancellation()
    {
        await using var server = new SilentServer();
        await using var t = Transport(server);
        await t.ConnectAsync(TestContext.Current.CancellationToken);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t.ReadWordsAsync(cancel.Token));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"취소 뒤 {clock.Elapsed.TotalMilliseconds}ms 동안 읽기가 끝나지 않았습니다.");
        Assert.False(t.Connected); // the answer may still come; the stream is out of step, so the link is not used again
    }

    [Fact]
    public async Task A_silent_server_is_a_link_failure_after_the_monitoring_time()
    {
        await using var server = new SilentServer();
        await using var t = Transport(server);
        await t.ConnectAsync(TestContext.Current.CancellationToken);
        var clock = Stopwatch.StartNew();
        var e = await Assert.ThrowsAsync<TimeoutException>(() => t.ReadBitsAsync(TestContext.Current.CancellationToken));
        Assert.True(t.IsLinkFailure(e));
        Assert.InRange(clock.Elapsed, Slmp.MonitoringTime - TimeSpan.FromMilliseconds(100), Slmp.MonitoringTime + TimeSpan.FromSeconds(3));
    }
}
