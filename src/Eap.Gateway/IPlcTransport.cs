using ProvingLine.Contracts.Plc;

namespace Eap.Gateway;

/// <summary>
/// How the Gateway reaches one machine's PLC memory. The handshake (HandshakeWorker) is the same over every transport: it reads bits, then words, into Mirror
/// and writes only through Host. Host writes are synchronous because their order is the protocol (payload, checksum, request bit); PlcView checks ownership first.
/// </summary>
public interface IPlcTransport : IAsyncDisposable
{
    PlcMap Map { get; }
    /// <summary>The last values read. Written only by the read methods and, for host addresses, by Host.</summary>
    PlcMemory Mirror { get; }
    /// <summary>The only way the Gateway writes.</summary>
    PlcView Host { get; }
    bool Connected { get; }
    /// <summary>Opens a new link. The caller reads current state right after; it must not wait for a notification.</summary>
    Task ConnectAsync(CancellationToken ct);
    /// <summary>Forgets the link. Never throws: it runs when the link is already gone.</summary>
    void Drop();
    Task<bool[]> ReadBitsAsync(CancellationToken ct);
    Task<ushort[]> ReadWordsAsync(CancellationToken ct);
    /// <summary>Failures that mean "the link is gone, connect again", as opposed to a bug.</summary>
    bool IsLinkFailure(Exception e);
}

public enum PlcTransportKind { OpcUa, Slmp, Hsms }

public static class PlcTransports
{
    public static IPlcTransport Create(GatewayOptions o, string code, PlcMap map, Action wake, ILoggerFactory logs) => o.Transport switch
    {
        PlcTransportKind.OpcUa => new PlcClient(o.OpcUrl, code, o.PkiRoot, map, wake, logs.CreateLogger<PlcClient>()),
        PlcTransportKind.Slmp => new SlmpTransport(o.SlmpEndpoint,
            o.SlmpStations.TryGetValue(code, out var station) ? station
                : throw new InvalidOperationException($"설비 {code} 의 SLMP 국번이 없습니다. Gateway 설정의 설비 목록과 SlmpStations 를 맞추세요."),
            map, wake, logs.CreateLogger<SlmpTransport>(), SlmpTransport.DefaultPoll),
        PlcTransportKind.Hsms => new HsmsTransport(o.HsmsEndpoint,
            o.HsmsDeviceIds.TryGetValue(code, out var device) ? device
                : throw new InvalidOperationException($"설비 {code} 의 HSMS 장치 ID 가 없습니다. Gateway 설정의 설비 목록과 HsmsDeviceIds 를 맞추세요."),
            map, wake, logs.CreateLogger<HsmsTransport>()),
        _ => throw new ArgumentOutOfRangeException(nameof(o), $"전송 {o.Transport} 을 모릅니다."),
    };
}
