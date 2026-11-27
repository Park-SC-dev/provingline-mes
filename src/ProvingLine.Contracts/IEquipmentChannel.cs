namespace ProvingLine.Contracts;

public static class ChannelModes
{
    /// <summary>checkpoint.md section 1: real time, OPC UA, Gateway, API.</summary>
    public const string Live = "live";
    /// <summary>checkpoint.md section 1: virtual clock, no OPC UA and no Gateway, MES rules called directly. The word the manifest stores as created_in_mode.</summary>
    public const string Locked = "locked";
}

/// <summary>
/// How an equipment's PLC memory reaches the host. Only this differs between the time modes: the machine that writes PLC memory and the MES rules that decide are the same code.
/// The equipment never calls this. It writes its memory and goes on; the host side reads it, in whichever way the channel provides.
/// </summary>
public interface IEquipmentChannel : IAsyncDisposable
{
    string Mode { get; }

    Task OpenAsync(CancellationToken ct = default);

    /// <summary>
    /// Gives the host its turn. Live: returns at once, the Gateway works on its own clock. Locked: returns only after MES answered what was asked and the answer is in PLC memory,
    /// which is what makes the virtual clock wait for a response.
    /// </summary>
    ValueTask ExchangeAsync(CancellationToken ct = default);

    /// <summary>Requests handed to the host with no answer yet. A checkpoint is refused while this is not 0.</summary>
    int InFlight { get; }
}

/// <summary>The MES rules as equipment meets them: one call, one decision, nothing else about the transport.</summary>
public interface IEquipmentMes
{
    Task<TxnOutcome> TrackInAsync(TrackInRequest request, CancellationToken ct);
    Task<TxnOutcome> StartAsync(StartRequest request, CancellationToken ct);
    Task<TxnOutcome> TrackOutAsync(TrackOutRequest request, CancellationToken ct);
    /// <summary>A crane asks where to take a tray (J20). Decided as a MoveResponse.</summary>
    Task<TxnOutcome> MoveRequestAsync(MoveRequest request, CancellationToken ct);
    /// <summary>A crane picked the tray up. Decided as a TxnResponse.</summary>
    Task<TxnOutcome> MoveStartAsync(MoveStartRequest request, CancellationToken ct);
    /// <summary>A crane put the tray down; at DOCK-1 this ships it (J21). Decided as a TxnResponse.</summary>
    Task<TxnOutcome> MoveDoneAsync(MoveDoneRequest request, CancellationToken ct);
    /// <summary>An alarm, PM or die change (J9, J22). Decided as a TxnResponse.</summary>
    Task<TxnOutcome> ReportAsync(EquipmentReport report, CancellationToken ct);
}

/// <summary>
/// The factory clock as MES hears it in lockstep mode (J29): the kernel calls TickAsync every 600 factory seconds and MES runs the Q-time watch at that time.
/// Live mode has no tick; Plant.Api's watch service runs on the largest factory_ts it has received.
/// </summary>
public interface IMesClock
{
    Task TickAsync(long factoryTs, CancellationToken ct);
}
