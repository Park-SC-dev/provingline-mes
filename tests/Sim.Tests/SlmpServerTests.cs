using System.Net.Sockets;
using FactorySim.Slmp;
using Microsoft.Extensions.Logging;
using ProvingLine.Contracts.Plc;

namespace Sim.Tests;

/// <summary>SlmpServer stays up past one bad session, and StopAsync finishes its cleanup even when a session ended with an unexpected exception (Task 9 leftover).</summary>
public class SlmpServerTests
{
    static readonly PlcMap Map = PlcMap.StackerV1;

    static ushort Send(NetworkStream stream, byte[] frame)
    {
        stream.Write(frame);
        return Slmp.ParseResponse(Slmp.ReadFrame(stream)).EndCode;
    }

    /// <summary>Carry note C25: a session that ended is dropped at the next accept, so many short connections do not pile up one task each until the server stops.</summary>
    [Fact]
    public async Task Ended_sessions_are_not_kept()
    {
        await using var server = new SlmpServer(new Dictionary<byte, (PlcMemory, PlcMap)> { [1] = (new PlcMemory(Map.BitCount, Map.WordCount), Map) }, 0);
        await server.StartAsync();
        var ct = TestContext.Current.CancellationToken;
        for (var k = 0; k < 10; k++)
        {
            using var c = new TcpClient();
            await c.ConnectAsync("127.0.0.1", server.Port, ct);
        }
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (true)
        {
            using (var probe = new TcpClient()) await probe.ConnectAsync("127.0.0.1", server.Port, ct);
            await Task.Delay(50, ct);
            if (server.SessionCount <= 2) break;
            Assert.True(DateTimeOffset.UtcNow < deadline, $"끝난 세션 {server.SessionCount}개가 남아 있습니다.");
        }
    }

    [Fact]
    public async Task A_faulted_session_neither_stops_the_server_nor_makes_stop_throw()
    {
        var memory = new PlcMemory(Map.BitCount, Map.WordCount);
        var heartbeat = Map.Bit("HostHeartbeat").Address;
        var log = new ListLogger();
        var server = new SlmpServer(new Dictionary<byte, (PlcMemory, PlcMap)> { [1] = (memory, Map) }, 0)
        {
            // An exception none of the session's catches knows: the session task faults.
            HostBitWritten = (_, _, value) => { if (value) throw new InvalidDataException("boom"); },
            Log = log,
        };
        await server.StartAsync();
        var ct = TestContext.Current.CancellationToken;

        using (var bad = new TcpClient())
        {
            await bad.ConnectAsync("127.0.0.1", server.Port, ct);
            var stream = bad.GetStream();
            stream.Write(Slmp.Request(1, Slmp.CmdBatchWrite, Slmp.SubBit, Slmp.DeviceB, heartbeat, 1, Slmp.PackBits([true])));
            var buffer = new byte[1];
            stream.ReadTimeout = 5000;
            Assert.Equal(0, stream.Read(buffer)); // the faulted session closed the link unanswered
        }

        using (var good = new TcpClient())
        {
            await good.ConnectAsync("127.0.0.1", server.Port, ct);
            var stream = good.GetStream();
            Assert.Equal(Slmp.EndOk, Send(stream, Slmp.Request(1, Slmp.CmdBatchWrite, Slmp.SubBit, Slmp.DeviceB, heartbeat, 1, Slmp.PackBits([false]))));
        }

        // the fault is not silent (P1 Task 10 leftover, ruling G12): one warning naming the exception, when the session ended
        var fault = Assert.Single(log.Entries, e => e.Exception is InvalidDataException);
        Assert.Equal(LogLevel.Warning, fault.Level);
        Assert.Contains("SLMP", fault.Message);

        await server.StopAsync(); // must not throw the first session's exception
        await server.StartAsync(); // and the cleanup ran: the server starts again on a fresh port
        await server.DisposeAsync();
        Assert.Single(log.Entries, e => e.Exception is InvalidDataException); // StopAsync logs it no second time
    }

    /// <summary>The accept loop's retry after a transient accept error says so (the error itself is hard to induce; the message is the server's own).</summary>
    [Fact]
    public void Accept_retry_is_logged()
    {
        var log = new ListLogger();
        SlmpServer.LogAcceptRetry(log, new SocketException((int)SocketError.TooManyOpenSockets));
        var e = Assert.Single(log.Entries);
        Assert.Equal((LogLevel.Warning, true), (e.Level, e.Exception is SocketException));
        Assert.Contains("다시 받습니다", e.Message);
    }

    sealed class ListLogger : ILogger
    {
        readonly List<(LogLevel Level, string Message, Exception? Exception)> _entries = [];
        public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Entries { get { lock (_entries) return [.. _entries]; } }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_entries) _entries.Add((logLevel, formatter(state, exception), exception));
        }
    }
}
