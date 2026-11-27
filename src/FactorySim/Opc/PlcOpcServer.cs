using Opc.Ua;
using Opc.Ua.Configuration;
using Opc.Ua.Server;
using ProvingLine.Contracts.Plc;

// The 1.5.378 SDK marks the telemetry-less constructors obsolete. The replacement needs a logging stack this demo does not have yet.
#pragma warning disable CS0618
namespace FactorySim.Opc;

public sealed record OpcServerOptions(int Port, string PkiRoot, string EquipmentCode = "STK-01")
{
    public const int DefaultPort = 48410;

    /// <summary>Must be positive. With 0 the SDK raises no error and sends no data notifications [확인: measured against the SDK].</summary>
    public int MaxNotificationsPerPublish { get; init; } = 20000;

    /// <summary>Test hook, called at the start of every refresh tick.</summary>
    public Action? RefreshProbe { get; init; }

    /// <summary>Called on the OPC write thread with each host bit, right after it landed in PlcMemory. Must return at once: it times the host's answer.</summary>
    public Action<int, bool>? HostBitWritten { get; init; }

    /// <summary>The map whose host area OPC clients may write. Null is the stacker-only map (PlcMap.StackerV1).</summary>
    public PlcMap? Map { get; init; }

    /// <summary>Every machine to serve. Null serves the one PlcMemory given to PlcOpcServer as EquipmentCode, on Map.</summary>
    public IReadOnlyList<OpcMachine>? Machines { get; init; }

    public string EndpointUrl => $"opc.tcp://localhost:{Port}/factory-sim";
}

/// <summary>One machine on the OPC UA server: nodes {Code}.B and {Code}.W over its memory, written by the host under its own map.</summary>
public sealed record OpcMachine(string Code, PlcMemory Memory, PlcMap Map, Action<int, bool>? HostBitWritten = null);

/// <summary>
/// OPC UA server for one PlcMemory.
/// SECURITY: SecurityMode None, anonymous login, auto-accepted certificates. This is for the local demo on one machine only.
/// Anything that can reach the port can read and write the host area. M5 revisits this (signed and encrypted sessions, user tokens).
/// </summary>
public sealed class PlcOpcServer : IAsyncDisposable
{
    readonly OpcServerOptions _opt;
    readonly PlcMemory _memory;
    Server? _server;
    public long RefreshErrors => _server?.Nodes?.RefreshErrors ?? 0;

    public PlcOpcServer(PlcMemory memory, OpcServerOptions options)
    {
        if (options.MaxNotificationsPerPublish <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxNotificationsPerPublish must be positive; 0 silently delivers no notifications");
        _memory = memory;
        _opt = options;
    }

    public string EndpointUrl => _opt.EndpointUrl;

    public async Task StartAsync()
    {
        var name = "FactorySimOpc";
        var pki = Path.Combine(_opt.PkiRoot, name);
        var cfg = new ApplicationConfiguration
        {
            ApplicationName = name,
            ApplicationUri = $"urn:localhost:{name}",
            ApplicationType = ApplicationType.Server,
            SecurityConfiguration = new SecurityConfiguration
            {
                ApplicationCertificate = new CertificateIdentifier { StoreType = "Directory", StorePath = $"{pki}/own", SubjectName = $"CN={name}, O=ProvingLine" },
                TrustedIssuerCertificates = new CertificateTrustList { StoreType = "Directory", StorePath = $"{pki}/issuer" },
                TrustedPeerCertificates = new CertificateTrustList { StoreType = "Directory", StorePath = $"{pki}/trusted" },
                RejectedCertificateStore = new CertificateTrustList { StoreType = "Directory", StorePath = $"{pki}/rejected" },
                AutoAcceptUntrustedCertificates = true,
                AddAppCertToTrustedStore = true,
            },
            TransportConfigurations = new TransportConfigurationCollection(),
            TransportQuotas = new TransportQuotas { OperationTimeout = 15000, MaxMessageSize = 16 * 1024 * 1024 },
            ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = 60000 },
            TraceConfiguration = new TraceConfiguration(),
            ServerConfiguration = new ServerConfiguration
            {
                BaseAddresses = { _opt.EndpointUrl },
                SecurityPolicies = { new ServerSecurityPolicy { SecurityMode = MessageSecurityMode.None, SecurityPolicyUri = SecurityPolicies.None } },
                UserTokenPolicies = { new UserTokenPolicy(UserTokenType.Anonymous) },
                MaxSubscriptionCount = 100,
                MaxNotificationsPerPublish = _opt.MaxNotificationsPerPublish,
                MinPublishingInterval = 50,
                MaxMessageQueueSize = 100000,
                MaxNotificationQueueSize = 100000,
                // Observed on macOS, 2026-11-08 (docs/measurements/m0-budget.md): with the SDK default FactorySim connected to localhost:4840 every 30 s and threw about 45 SocketExceptions a minute
                // (no discovery server there). With 0, no SocketException appeared in a 190 s window. The SDK documentation does not say what 0 means; only this observation does.
                MaxRegistrationInterval = 0,
            },
        };
        await cfg.ValidateAsync(ApplicationType.Server);
        var app = new ApplicationInstance { ApplicationName = name, ApplicationType = ApplicationType.Server, ApplicationConfiguration = cfg };
        await app.CheckApplicationInstanceCertificatesAsync(false, 0);
        _server = new Server(_opt.Machines ?? [new OpcMachine(_opt.EquipmentCode, _memory, _opt.Map ?? PlcMap.StackerV1, _opt.HostBitWritten)], _opt.RefreshProbe);
        await app.StartAsync(_server);
    }

    public async ValueTask DisposeAsync()
    {
        var s = _server;
        _server = null;
        if (s is null) return;
        await s.StopAsync(CancellationToken.None);
        s.Dispose();
    }

    sealed class Server(IReadOnlyList<OpcMachine> machines, Action? probe) : StandardServer
    {
        public PlcNodeManager? Nodes { get; private set; }

        protected override MasterNodeManager CreateMasterNodeManager(IServerInternal server, ApplicationConfiguration configuration)
        {
            Nodes = new PlcNodeManager(server, configuration, machines, refreshProbe: probe);
            return new(server, configuration, null, Nodes);
        }
    }
}
