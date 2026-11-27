// Client API in 1.5.378 marks the telemetry-less overloads obsolete; tests use them on purpose (same as the earlier OPC UA spike).
#pragma warning disable CS0618
using System.Net;
using System.Net.Sockets;
using FactorySim.Equipment;
using FactorySim.Opc;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
using ProvingLine.Contracts.Plc;
using ClientSession = Opc.Ua.Client.Session;

namespace Sim.Tests;

public sealed class OpcFixture : IAsyncLifetime
{
    public PlcMap Map = PlcMap.StackerV1;
    public PlcMemory Memory = null!;
    public PlcOpcServer Server = null!;
    public ClientSession Session = null!;
    public ushort NsIndex;
    public readonly System.Collections.Concurrent.ConcurrentQueue<(int Address, bool On)> HostBits = new();
    readonly string _dir = Path.Combine(Path.GetTempPath(), "vgf-opc-test-" + Guid.NewGuid().ToString("N"));

    public async ValueTask InitializeAsync()
    {
        Memory = new PlcMemory(Map.BitCount, Map.WordCount);
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        Server = new PlcOpcServer(Memory, new OpcServerOptions(port, Path.Combine(_dir, "server")) { HostBitWritten = (a, on) => HostBits.Enqueue((a, on)) });
        await Server.StartAsync();

        var cfg = new ApplicationConfiguration
        {
            ApplicationName = "SimTestClient", ApplicationUri = "urn:localhost:SimTestClient", ApplicationType = ApplicationType.Client,
            SecurityConfiguration = new SecurityConfiguration
            {
                ApplicationCertificate = new CertificateIdentifier { StoreType = "Directory", StorePath = $"{_dir}/c/own", SubjectName = "CN=SimTestClient, O=Test" },
                TrustedIssuerCertificates = new CertificateTrustList { StoreType = "Directory", StorePath = $"{_dir}/c/issuer" },
                TrustedPeerCertificates = new CertificateTrustList { StoreType = "Directory", StorePath = $"{_dir}/c/trusted" },
                RejectedCertificateStore = new CertificateTrustList { StoreType = "Directory", StorePath = $"{_dir}/c/rejected" },
                AutoAcceptUntrustedCertificates = true, AddAppCertToTrustedStore = true,
            },
            TransportConfigurations = new TransportConfigurationCollection(),
            TransportQuotas = new TransportQuotas { OperationTimeout = 15000 },
            ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = 60000 },
            TraceConfiguration = new TraceConfiguration(),
        };
        await cfg.ValidateAsync(ApplicationType.Client);
        await new ApplicationInstance { ApplicationName = "SimTestClient", ApplicationType = ApplicationType.Client, ApplicationConfiguration = cfg }
            .CheckApplicationInstanceCertificatesAsync(false, 0);
        var ep = CoreClientUtils.SelectEndpoint(cfg, Server.EndpointUrl, false);
        Session = await ClientSession.Create(cfg, new ConfiguredEndpoint(null, ep, EndpointConfiguration.Create(cfg)), false, "t", 60000,
            new UserIdentity(new AnonymousIdentityToken()), null);
        NsIndex = (ushort)Session.NamespaceUris.GetIndex(PlcNodeManager.NamespaceUri);
    }

    public async ValueTask DisposeAsync()
    {
        Session?.Dispose();
        await Server.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { }
    }

    public NodeId Node(string name) => new(name, NsIndex);

    public StatusCode Write(string node, string? range, Array values)
    {
        var req = new WriteValueCollection { new WriteValue { NodeId = Node(node), AttributeId = Attributes.Value, IndexRange = range, Value = new DataValue(new Variant(values)) } };
        Session.Write(null, req, out var results, out _);
        return results[0];
    }

    public T[] Read<T>(string node) => (T[])Session.ReadValue(Node(node)).Value;
}

public class OpcTests(OpcFixture f) : IClassFixture<OpcFixture>
{
    static readonly PlcMap Map = PlcMap.StackerV1;

    [Fact]
    public void Node_ids_are_ns2_STK_01_B_and_W()
    {
        Assert.Equal(2, f.NsIndex);
        Assert.Equal("ns=2;s=STK-01.B", f.Node("STK-01.B").ToString());
        Assert.Equal(Map.BitCount, f.Read<bool>("STK-01.B").Length);
        Assert.Equal(Map.WordCount, f.Read<ushort>("STK-01.W").Length);
    }

    [Fact]
    public async Task Reads_show_what_the_equipment_wrote()
    {
        var eq = new PlcView(f.Memory, PlcWriter.Equipment);
        var carrier = Map.Word("CarrierCode").Address;
        eq.SetWords(carrier, new ushort[] { 0x542D, 0x3030 });
        eq.SetBit(Map.Bit("Alarm").Address, true);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        var w = f.Read<ushort>("STK-01.W");
        Assert.Equal(0x542D, w[carrier]);
        Assert.True(f.Read<bool>("STK-01.B")[Map.Bit("Alarm").Address]);
        eq.SetBit(Map.Bit("Alarm").Address, false);
    }

    [Fact]
    public void Host_index_range_write_cannot_clobber_equipment_words()
    {
        var eq = new PlcView(f.Memory, PlcWriter.Equipment);
        var payload = Enumerable.Range(1, Map.EquipmentPayloadLength).Select(i => (ushort)(1000 + i)).ToArray();
        eq.SetWords(0, payload);
        eq.SetWords(Map.EquipmentChecksumAddress, new[] { PlcMap.Checksum(payload) });
        var before = f.Memory.GetWords(Map.EquipmentWords.Start, Map.EquipmentWords.Length);

        // Host answer written over OPC with an index range inside 32..37.
        var answer = new ushort[Map.HostWords.Length]; answer[1] = 5; answer[2] = 7; answer[^1] = 12;
        var h = Map.HostWords;
        var rc = f.Write("STK-01.W", $"{h.Start}:{h.Start + h.Length - 1}", answer);
        Assert.True(StatusCode.IsGood(rc), rc.ToString());
        Assert.Equal(answer, f.Memory.GetWords(h.Start, h.Length));
        Assert.Equal(before, f.Memory.GetWords(Map.EquipmentWords.Start, Map.EquipmentWords.Length)); // equipment words untouched
        Assert.Equal(answer, f.Read<ushort>("STK-01.W")[h.Start..(h.Start + h.Length)]);                                    // and the node shows it
        Assert.Equal(before, f.Read<ushort>("STK-01.W")[..Map.EquipmentWords.Length]);
    }

    [Fact]
    public void Whole_array_write_is_rejected_and_changes_nothing()
    {
        var before = f.Memory.GetWords(0, Map.WordCount);
        var rc = f.Write("STK-01.W", null, new ushort[Map.WordCount]);
        Assert.True(StatusCode.IsBad(rc), rc.ToString());
        Assert.Equal(before, f.Memory.GetWords(0, Map.WordCount));
        var bits = f.Memory.GetBits();
        rc = f.Write("STK-01.B", null, new bool[Map.BitCount]);
        Assert.True(StatusCode.IsBad(rc), rc.ToString());
        Assert.Equal(bits, f.Memory.GetBits());
    }

    [Fact]
    public void Host_write_into_equipment_area_or_across_areas_is_denied()
    {
        var before = f.Memory.GetWords(0, Map.WordCount);
        var e = Map.EquipmentWords; var h = Map.HostWords;
        var qty = Map.Word("QtyGood").Address;
        Assert.Equal(StatusCodes.BadUserAccessDenied, (uint)f.Write("STK-01.W", $"{qty}:{qty + 1}", new ushort[] { 9, 9 }).Code);
        // starts in the unowned gap just below the host area and runs into it
        Assert.Equal(StatusCodes.BadUserAccessDenied, (uint)f.Write("STK-01.W", $"{h.Start - 2}:{h.Start + 1}", new ushort[] { 9, 9, 9, 9 }).Code);
        // equipment area into host area
        var from = e.Start + e.Length - 2; var to = h.Start + 1;
        Assert.Equal(StatusCodes.BadUserAccessDenied, (uint)f.Write("STK-01.W", $"{from}:{to}", new ushort[to - from + 1]).Code);
        Assert.Equal(before, f.Memory.GetWords(0, Map.WordCount));
    }

    [Fact]
    public void Host_bit_write_goes_through_ownership_and_leaves_equipment_bits()
    {
        var eq = new PlcView(f.Memory, PlcWriter.Equipment);
        var req = Map.Bit("TrackInReq").Address;
        var ack = Map.Bit("TrackInAck").Address;
        eq.SetBit(req, true);
        var rc = f.Write("STK-01.B", $"{ack}", new[] { true });
        Assert.True(StatusCode.IsGood(rc), rc.ToString());
        Assert.True(f.Memory.GetBit(ack));
        Assert.True(f.Memory.GetBit(req));
        // Equipment bit via OPC is denied
        rc = f.Write("STK-01.B", $"{req}", new[] { false });
        Assert.Equal(StatusCodes.BadUserAccessDenied, (uint)rc.Code);
        Assert.True(f.Memory.GetBit(req));
        // a range covering an equipment bit and a host bit is all-or-nothing
        var lastEquipmentBit = Map.Entries.Where(x => x.Area == PlcArea.EquipmentBits).Max(x => x.Address);
        var firstHostBit = Map.Entries.Where(x => x.Area == PlcArea.HostBits).Min(x => x.Address);
        rc = f.Write("STK-01.B", $"{lastEquipmentBit}:{firstHostBit}", Enumerable.Repeat(true, firstHostBit - lastEquipmentBit + 1).ToArray());
        Assert.Equal(StatusCodes.BadUserAccessDenied, (uint)rc.Code);
        Assert.False(f.Memory.GetBit(firstHostBit) && firstHostBit != ack);
        eq.SetBit(req, false); new PlcView(f.Memory, PlcWriter.Host).SetBit(ack, false);
    }

    [Fact]
    public void Host_bit_writes_are_reported_once_each_and_a_refused_write_is_not()
    {
        f.HostBits.Clear();
        var outAck = Map.Bit("TrackOutAck").Address;
        Assert.True(StatusCode.IsGood(f.Write("STK-01.B", $"{outAck}", new[] { true })));
        Assert.False(StatusCode.IsGood(f.Write("STK-01.B", $"{Map.Bit("TrackInReq").Address}", new[] { true })));
        Assert.True(StatusCode.IsGood(f.Write("STK-01.B", $"{outAck}", new[] { false })));
        Assert.Equal(new[] { (outAck, true), (outAck, false) }, f.HostBits.ToArray());
    }

    [Fact]
    public async Task Subscription_delivers_changes_with_positive_MaxNotificationsPerPublish()
    {
        var tag = Map.Word("QtyGood").Address;
        var got = new TaskCompletionSource<ushort[]>();
        var sub = new Subscription(f.Session.DefaultSubscription) { PublishingEnabled = true, PublishingInterval = 100, KeepAliveCount = 10, LifetimeCount = 600, MaxNotificationsPerPublish = 1000 };
        var item = new MonitoredItem(sub.DefaultItem) { StartNodeId = f.Node("STK-01.W"), AttributeId = Attributes.Value, SamplingInterval = -1, QueueSize = 10, DiscardOldest = true };
        sub.FastDataChangeCallback = (_, n, _) =>
        {
            foreach (var it in n.MonitoredItems)
                if (it.Value.Value is ushort[] w && w[tag] == 4242) got.TrySetResult(w);
        };
        f.Session.AddSubscription(sub);
        sub.AddItem(item);
        await sub.CreateAsync(TestContext.Current.CancellationToken);
        new PlcView(f.Memory, PlcWriter.Equipment).SetWords(tag, new ushort[] { 4242 });
        var done = await Task.WhenAny(got.Task, Task.Delay(5000, TestContext.Current.CancellationToken));
        Assert.Same(got.Task, done);
        await sub.DeleteAsync(true, TestContext.Current.CancellationToken);
        await f.Session.RemoveSubscriptionAsync(sub, TestContext.Current.CancellationToken);
        new PlcView(f.Memory, PlcWriter.Equipment).SetWords(tag, new ushort[] { 0 });
    }

    [Fact]
    public void Server_refuses_zero_MaxNotificationsPerPublish()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new PlcOpcServer(f.Memory, new OpcServerOptions(1, "x") { MaxNotificationsPerPublish = 0 }));
    }
}

public class OpcRefreshTests
{
    [Fact]
    public async Task Refresh_exception_is_counted_and_does_not_stop_the_server()
    {
        var thrown = 0;
        var map = PlcMap.StackerV1;
        var mem = new PlcMemory(map.BitCount, map.WordCount);
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        var dir = Path.Combine(Path.GetTempPath(), "vgf-opc-test-" + Guid.NewGuid().ToString("N"));
        await using var server = new PlcOpcServer(mem, new OpcServerOptions(port, dir)
        {
            RefreshProbe = () => { if (Interlocked.Increment(ref thrown) <= 3) throw new InvalidOperationException("boom"); },
        });
        await server.StartAsync();
        for (int i = 0; i < 100 && server.RefreshErrors < 3; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
        // The third exception and the next tick are separate events: wait for the tick instead of assuming it already happened.
        for (int i = 0; i < 100 && Volatile.Read(ref thrown) <= 3; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.Equal(3, server.RefreshErrors);
        Assert.True(Volatile.Read(ref thrown) > 3, "timer kept ticking after the exceptions");
        try { Directory.Delete(dir, true); } catch { }
    }
}
