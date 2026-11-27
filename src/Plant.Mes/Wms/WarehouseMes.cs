using ProvingLine.Contracts;

namespace Plant.Mes.Wms;

/// <summary>WMS as the physical world sees it (<see cref="IWarehouseMes"/>): receiving and inspection in <see cref="ReceivingService"/>, reconciliation in <see cref="Reconciliation"/>.</summary>
public sealed class WarehouseMes(ReceivingService receiving, Reconciliation reconciliation) : IWarehouseMes
{
    public Task<WmsAnswer> NoticeAsync(InboundNotice notice, CancellationToken ct) => receiving.NoticeAsync(notice, ct);
    public Task<WmsAnswer> ReceiveAsync(Receipt receipt, CancellationToken ct) => receiving.ReceiveAsync(receipt, ct);
    public Task<WmsAnswer> InspectAsync(IqcReport report, CancellationToken ct) => receiving.InspectAsync(report, ct);
    public Task<ReconciliationAnswer> ReconcileAsync(long factoryTs, CancellationToken ct) => reconciliation.RunAsync(factoryTs, "periodic", ct);
    public Task<long> LastReconciledAtAsync(CancellationToken ct) => reconciliation.LastRunAtAsync(ct);
}
