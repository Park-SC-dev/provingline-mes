namespace ProvingLine.Contracts;

/// <summary>
/// One committed ledger row, pushed through the /live hub after the commit. Decision is the stored answer: ALLOW or REJECT for Track-in, ACCEPT or REJECT for the rest.
/// FactoryAt is the equipment's factory second; CommittedWall is the real time the database stored it (for latency and display only).
/// </summary>
public sealed record TxnEvent(long TxnNo, string TxnId, string Kind, string Decision, string? Lot, string Equipment, long FactoryAt, DateTimeOffset CommittedWall);

/// <summary>Current state of one equipment as the database holds it.</summary>
public sealed record EquipmentLive(string Code, string Status, string CommStatus, long SinceAt, long LastSeq);

/// <summary>GET /api/v1/live/snapshot: what a screen needs to start, or to catch up after a gap. Recent is newest first.</summary>
public sealed record LiveSnapshot(IReadOnlyList<EquipmentLive> Equipment, IReadOnlyList<TxnEvent> Recent, DateTimeOffset At);

public static class LiveHubNames
{
    public const string Path = "/live";
    public const string Txn = "txn";
}
