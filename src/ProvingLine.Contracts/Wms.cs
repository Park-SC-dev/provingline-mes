namespace ProvingLine.Contracts;

/// <summary>
/// An advance ship notice (ASN, D2): the supplier will deliver <paramref name="LotCount"/> lots of <paramref name="Material"/>, each of <paramref name="QtyPerLot"/>, at
/// factory second <paramref name="Eta"/>. TxnId makes the call idempotent: the same TxnId and the same content answer the same, a second content under it is TXN_CONFLICT.
/// </summary>
public sealed record InboundNotice(string TxnId, string NoticeCode, string Material, int LotCount, decimal QtyPerLot, long Eta, long FactoryTs);

/// <summary>
/// One lot that physically arrived (the dock): WMS creates the material lot (expiry = FactoryTs + the material's shelf life), a stock row in status quality at a QC slot,
/// and counts it against the notice. NoticeCode may be null for an unannounced delivery. Qty must equal the notice's QtyPerLot when a notice is named.
/// </summary>
public sealed record Receipt(string TxnId, string? NoticeCode, string LotCode, string SupplierLot, string Material, decimal Qty, long FactoryTs);

/// <summary>The incoming-inspection lab's verdict for a received lot (D3). Passed: available in a raw slot. Failed: blocked, in quarantine, returned to the supplier (closed).</summary>
public sealed record IqcReport(string TxnId, string LotCode, bool Passed, long FactoryTs);

/// <summary>WMS's answer to a notice, receipt or inspection. Replayed: the TxnId was seen before and nothing was written. Unavailable: could not decide, send the same TxnId again.</summary>
public sealed record WmsAnswer(string TxnId, bool Accepted, string? ReasonCode, string Observed, bool Replayed = false);

/// <summary>What one reconciliation run compared (D10): <paramref name="Checked"/> units, <paramref name="Diffs"/> of them different. Replayed as <see cref="WmsAnswer"/>.</summary>
public sealed record ReconciliationAnswer(string TxnId, long RunId, int Checked, int Diffs, bool Replayed = false)
{
    /// <summary>A run exists for this call (written now or replayed). False: nothing was recorded, so the caller tries again.</summary>
    public bool Done => RunId > 0;
}

/// <summary>
/// WMS as the physical world (FactorySim in lockstep, the dock service in live mode) sees it, like <see cref="IEquipmentMes"/> for equipment: the sim says what
/// physically happened and WMS records it and enforces its rules. Every call is idempotent by TxnId (SYS-WMS-... ids, see <see cref="WmsTxnIds"/>).
/// </summary>
public interface IWarehouseMes
{
    Task<WmsAnswer> NoticeAsync(InboundNotice notice, CancellationToken ct);
    Task<WmsAnswer> ReceiveAsync(Receipt receipt, CancellationToken ct);
    Task<WmsAnswer> InspectAsync(IqcReport report, CancellationToken ct);
    /// <summary>Compare WMS with MCS and MES at factory second <paramref name="factoryTs"/> and record the run (txn id SYS-WMS-RECON-{factoryTs}).</summary>
    Task<ReconciliationAnswer> ReconcileAsync(long factoryTs, CancellationToken ct);
    /// <summary>Factory second of the newest reconciliation run WMS has recorded (inv.reconciliation_runs), 0 when there is none. A restored lockstep run starts from it, so no 8-hour boundary is skipped.</summary>
    Task<long> LastReconciledAtAsync(CancellationToken ct);
}

/// <summary>The one place the WMS transaction ids are built, so the sim, the dock service and the tests agree.</summary>
public static class WmsTxnIds
{
    public static string Notice(string noticeCode) => $"SYS-WMS-NOTICE-{noticeCode}";
    public static string Receive(string lotCode) => $"SYS-WMS-RECEIVE-{lotCode}";
    public static string Inspect(string lotCode) => $"SYS-WMS-IQC-{lotCode}";
    public static string Reconcile(long factoryTs) => $"SYS-WMS-RECON-{factoryTs}";
}

/// <summary>
/// The incoming-inspection verdict as a pure function of the lot code (D3), so lockstep and live agree without sharing a random generator:
/// FNV-1a (32 bit) of the code's UTF-8 bytes; the lot fails when hash % 1000 &lt; failPerMille.
/// </summary>
public readonly record struct IqcResult(bool Passed, uint Hash)
{
    public static IqcResult Of(string lotCode, int failPerMille)
    {
        var h = 2166136261u;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(lotCode)) h = (h ^ b) * 16777619u;
        return new IqcResult(h % 1000 >= (uint)Math.Max(0, failPerMille), h);
    }
}
