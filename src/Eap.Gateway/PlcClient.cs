// The 1.5.378 SDK marks the telemetry-less overloads obsolete. The replacement needs a logging stack this demo does not have yet (same as FactorySim).
#pragma warning disable CS0618
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
using ProvingLine.Contracts.Plc;
using OpcSession = Opc.Ua.Client.Session;
using StatusCodes = Opc.Ua.StatusCodes;

namespace Eap.Gateway;

/// <summary>
/// One equipment over OPC UA. Values come from explicit reads into a local PlcMemory, so PlcMap's own checks apply to what was read.
/// The subscription only wakes the worker: it carries no data the Gateway trusts, and after a reconnect nothing depends on it.
/// SECURITY: SecurityMode None and anonymous, like the server (FactorySim.Opc.PlcOpcServer). Local demo only; M5 revisits this.
/// </summary>
public sealed class PlcClient : IPlcTransport
{
    const string NamespaceUri = "urn:provingline:factorysim";

    readonly string _endpointUrl, _code, _pkiRoot;
    readonly Action _wake;
    readonly ILogger _log;
    OpcSession? _session;
    NodeId _bitsNode = NodeId.Null, _wordsNode = NodeId.Null;
    ApplicationConfiguration? _config;
    volatile bool _linkLost = true;

    public PlcClient(string endpointUrl, string equipmentCode, string pkiRoot, PlcMap map, Action wake, ILogger log)
    {
        _endpointUrl = endpointUrl; _code = equipmentCode; _pkiRoot = pkiRoot; _wake = wake; _log = log;
        Map = map;
        Mirror = new PlcMemory(map.BitCount, map.WordCount);
        Host = new OpcHostView(this, Mirror, map);
    }

    public PlcMap Map { get; }
    /// <summary>The last values read. Written only by the read methods and, for host addresses, by Host.</summary>
    public PlcMemory Mirror { get; }
    /// <summary>The only way the Gateway writes. Ownership is checked here first, then the OPC server checks it again.</summary>
    public PlcView Host { get; }
    public bool Connected => !_linkLost && _session is { Connected: true };

    /// <summary>Failures that mean "the link is gone, connect again", as opposed to a bug.</summary>
    public static bool IsLinkFailure(Exception e) =>
        e is ServiceResultException or IOException or TimeoutException or ObjectDisposedException or System.Net.Sockets.SocketException;

    bool IPlcTransport.IsLinkFailure(Exception e) => IsLinkFailure(e);

    /// <summary>Opens a new session and subscription. The caller reads current state right after; it must not wait for a notification.</summary>
    public async Task ConnectAsync(CancellationToken ct)
    {
        Drop();
        _config ??= await BuildConfigAsync(_pkiRoot);
        var endpoint = CoreClientUtils.SelectEndpoint(_config, _endpointUrl, false);
        var session = await OpcSession.Create(_config, new ConfiguredEndpoint(null, endpoint, EndpointConfiguration.Create(_config)), false,
            $"gateway-{_code}", 60000, new UserIdentity(new AnonymousIdentityToken()), null, ct);
        try
        {
            var ns = (ushort)session.NamespaceUris.GetIndex(NamespaceUri);
            _bitsNode = new NodeId($"{_code}.B", ns);
            _wordsNode = new NodeId($"{_code}.W", ns);
            session.KeepAliveInterval = 1000;
            session.KeepAlive += (_, e) =>
            {
                if (!ServiceResult.IsBad(e.Status)) return;
                _linkLost = true;
                _wake();
            };
            var subscription = new Subscription(session.DefaultSubscription)
            {
                PublishingEnabled = true, PublishingInterval = 50, KeepAliveCount = 10, LifetimeCount = 600, MaxNotificationsPerPublish = 1000,
                FastDataChangeCallback = (_, _, _) => _wake(),
            };
            subscription.AddItem(new MonitoredItem(subscription.DefaultItem)
            {
                StartNodeId = _bitsNode, AttributeId = Attributes.Value, SamplingInterval = -1, QueueSize = 1, DiscardOldest = true,
            });
            session.AddSubscription(subscription);
            await subscription.CreateAsync(ct);
        }
        catch
        {
            session.Dispose();
            throw;
        }
        _session = session;
        _linkLost = false;
        _log.LogInformation("{Equipment}: OPC UA 연결됨 {Url}", _code, _endpointUrl);
    }

    /// <summary>
    /// The startup check: which of these machines have no {code}.B node on the server. One session, one read of every node's class.
    /// A node the server does not have answers BadNodeIdUnknown; anything else wrong with the link throws, so the caller tries again.
    /// </summary>
    public static async Task<IReadOnlyList<string>> MissingNodesAsync(string endpointUrl, string pkiRoot, IReadOnlyList<string> codes, CancellationToken ct)
    {
        var config = await BuildConfigAsync(pkiRoot);
        var endpoint = CoreClientUtils.SelectEndpoint(config, endpointUrl, false);
        using var session = await OpcSession.Create(config, new ConfiguredEndpoint(null, endpoint, EndpointConfiguration.Create(config)), false,
            "gateway-startup-check", 60000, new UserIdentity(new AnonymousIdentityToken()), null, ct);
        var ns = (ushort)session.NamespaceUris.GetIndex(NamespaceUri);
        var nodes = new ReadValueIdCollection();
        foreach (var code in codes) nodes.Add(new ReadValueId { NodeId = new NodeId($"{code}.B", ns), AttributeId = Attributes.NodeClass });
        var response = await session.ReadAsync(null, 0, TimestampsToReturn.Neither, nodes, ct);
        var missing = new List<string>();
        for (var i = 0; i < codes.Count; i++)
            if (response.Results[i].StatusCode == StatusCodes.BadNodeIdUnknown) missing.Add(codes[i]);
            else if (StatusCode.IsBad(response.Results[i].StatusCode)) throw new ServiceResultException(response.Results[i].StatusCode);
        try { await session.CloseAsync(ct); }
        catch (Exception e) when (IsLinkFailure(e)) { }
        return missing;
    }

    /// <summary>Forgets the session. Never throws: it runs when the link is already gone.</summary>
    public void Drop()
    {
        var s = _session;
        _session = null;
        _linkLost = true;
        try { s?.Dispose(); }
        catch (Exception e) when (IsLinkFailure(e)) { _log.LogDebug(e, "세션 정리 중 오류"); }
    }

    public async Task<bool[]> ReadBitsAsync(CancellationToken ct)
    {
        var bits = (bool[])await ReadNodeAsync(_bitsNode, ct);
        for (var i = 0; i < bits.Length; i++) Mirror.SetBit(i, bits[i]);
        return bits;
    }

    public async Task<ushort[]> ReadWordsAsync(CancellationToken ct)
    {
        var words = (ushort[])await ReadNodeAsync(_wordsNode, ct);
        Mirror.SetWords(0, words);
        return words;
    }

    async Task<object> ReadNodeAsync(NodeId node, CancellationToken ct)
    {
        var session = _session ?? throw new ServiceResultException(StatusCodes.BadNotConnected);
        var response = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
            new ReadValueIdCollection { new ReadValueId { NodeId = node, AttributeId = Attributes.Value } }, ct);
        var value = response.Results[0];
        if (StatusCode.IsBad(value.StatusCode)) throw new ServiceResultException(value.StatusCode);
        return value.Value;
    }

    void Write(NodeId node, int address, int length, Array values)
    {
        var session = _session ?? throw new ServiceResultException(StatusCodes.BadNotConnected);
        var range = length == 1 ? $"{address}" : $"{address}:{address + length - 1}";
        var request = new WriteValueCollection
        {
            new WriteValue { NodeId = node, AttributeId = Attributes.Value, IndexRange = range, Value = new DataValue(new Variant(values)) },
        };
        session.Write(null, request, out var results, out _);
        if (StatusCode.IsBad(results[0])) throw new ServiceResultException(results[0]);
    }

    /// <summary>Writes through OPC UA after PlcView checked ownership. Synchronous on purpose: the order of host writes is the protocol.</summary>
    sealed class OpcHostView(PlcClient client, PlcMemory mirror, PlcMap map) : PlcView(mirror, PlcWriter.Host, map)
    {
        public override void SetBit(int address, bool value)
        {
            base.SetBit(address, value);
            client.Write(client._bitsNode, address, 1, new[] { value });
        }

        public override void SetWords(int address, ReadOnlySpan<ushort> values)
        {
            base.SetWords(address, values);
            client.Write(client._wordsNode, address, values.Length, values.ToArray());
        }
    }

    static async Task<ApplicationConfiguration> BuildConfigAsync(string pkiRoot)
    {
        const string name = "EapGateway";
        var pki = Path.Combine(pkiRoot, name);
        var cfg = new ApplicationConfiguration
        {
            ApplicationName = name, ApplicationUri = $"urn:localhost:{name}", ApplicationType = ApplicationType.Client,
            SecurityConfiguration = new SecurityConfiguration
            {
                ApplicationCertificate = new CertificateIdentifier { StoreType = "Directory", StorePath = $"{pki}/own", SubjectName = $"CN={name}, O=ProvingLine" },
                TrustedIssuerCertificates = new CertificateTrustList { StoreType = "Directory", StorePath = $"{pki}/issuer" },
                TrustedPeerCertificates = new CertificateTrustList { StoreType = "Directory", StorePath = $"{pki}/trusted" },
                RejectedCertificateStore = new CertificateTrustList { StoreType = "Directory", StorePath = $"{pki}/rejected" },
                AutoAcceptUntrustedCertificates = true, AddAppCertToTrustedStore = true,
            },
            TransportConfigurations = new TransportConfigurationCollection(),
            TransportQuotas = new TransportQuotas { OperationTimeout = 5000 },
            ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = 60000 },
            TraceConfiguration = new TraceConfiguration(),
        };
        await cfg.ValidateAsync(ApplicationType.Client);
        await new ApplicationInstance { ApplicationName = name, ApplicationType = ApplicationType.Client, ApplicationConfiguration = cfg }
            .CheckApplicationInstanceCertificatesAsync(false, 0);
        return cfg;
    }

    /// <summary>Closes the session politely so the server does not keep it. If the link is already gone there is nobody to tell.</summary>
    public async ValueTask DisposeAsync()
    {
        var s = _session;
        _session = null;
        _linkLost = true;
        if (s is null) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await s.CloseAsync(limit.Token); }
        catch (Exception e) when (IsLinkFailure(e) || e is OperationCanceledException) { _log.LogDebug(e, "세션 닫기 생략"); }
        s.Dispose();
    }
}
