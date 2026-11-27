using ProvingLine.Contracts;

namespace Plant.Mes.Transactions;

/// <summary>Told about a transaction after its commit. The API pushes it to the screens; lockstep mode has no screens.</summary>
public interface ITxnFeed
{
    Task PublishAsync(TxnEvent e, CancellationToken ct);
}

/// <summary>For a host with nobody listening.</summary>
public sealed class NoTxnFeed : ITxnFeed
{
    public static readonly NoTxnFeed Instance = new();
    public Task PublishAsync(TxnEvent e, CancellationToken ct) => Task.CompletedTask;
}
