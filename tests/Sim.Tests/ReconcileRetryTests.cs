using FactorySim.Equipment;
using FactorySim.Lockstep;
using ProvingLine.Contracts;

namespace Sim.Tests;

/// <summary>WMS review M2: a reconciliation WMS could not record is said out loud and tried again at the next mes_tick, and a restored run starts from WMS's newest run.</summary>
public class ReconcileRetryTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A warehouse that records nothing but reconciliations: the first <paramref name="failFirst"/> calls answer "no run", the rest answer a run.</summary>
    sealed class FakeWms(int failFirst, long lastRun) : IWarehouseMes
    {
        public List<long> Calls { get; } = [];
        public Task<WmsAnswer> NoticeAsync(InboundNotice notice, CancellationToken ct) => Task.FromResult(new WmsAnswer(WmsTxnIds.Notice(notice.NoticeCode), true, null, ""));
        public Task<WmsAnswer> ReceiveAsync(Receipt receipt, CancellationToken ct) => Task.FromResult(new WmsAnswer(receipt.TxnId, true, null, ""));
        public Task<WmsAnswer> InspectAsync(IqcReport report, CancellationToken ct) => Task.FromResult(new WmsAnswer(report.TxnId, true, null, ""));
        public Task<long> LastReconciledAtAsync(CancellationToken ct) => Task.FromResult(lastRun);
        public Task<ReconciliationAnswer> ReconcileAsync(long factoryTs, CancellationToken ct)
        {
            Calls.Add(factoryTs);
            return Task.FromResult(Calls.Count <= failFirst ? new ReconciliationAnswer(WmsTxnIds.Reconcile(factoryTs), 0, 0, 0) : new ReconciliationAnswer(WmsTxnIds.Reconcile(factoryTs), Calls.Count, 1, 0));
        }
    }

    static async Task<(FakeWms Wms, List<string> Said, int Failures)> RunAsync(int failFirst, long lastRun, long until)
    {
        var wms = new FakeWms(failFirst, lastRun);
        var said = new List<string>();
        await using var f = LockstepFactory.Start(RealismTests.Line1ci(1, until, mtbfS: null), new ScriptedLineMes(), NoLedger.Instance, wms: wms);
        f.Warn = said.Add;
        await f.RunAsync(ct: Ct);
        return (wms, said, f.ReconcileFailures);
    }

    [Fact]
    public async Task A_reconciliation_that_was_not_recorded_is_reported_and_tried_again_at_the_next_tick()
    {
        var (wms, said, failures) = await RunAsync(failFirst: 2, lastRun: 0, until: 60_000);
        Assert.Equal(2, failures);
        Assert.Equal(2, said.Count);
        Assert.All(said, s => Assert.Contains("다시", s));
        // 28,800 asked three times (two refused, one recorded), then not again; 57,600 asked once
        Assert.Equal(new long[] { 28_800, 28_800, 28_800, 57_600 }, wms.Calls);
    }

    [Fact]
    public async Task A_restored_run_starts_from_the_newest_recorded_run_so_no_boundary_is_skipped()
    {
        // WMS has recorded nothing past second 0: the boundary of the tick the run restarts at is asked for, not skipped
        var (fresh, _, _) = await RunAsync(failFirst: 0, lastRun: 0, until: 60_000);
        Assert.Equal(new long[] { 28_800, 57_600 }, fresh.Calls);
        // WMS already has the 28,800 run: only 57,600 is asked
        var (restored, _, _) = await RunAsync(failFirst: 0, lastRun: 28_800, until: 60_000);
        Assert.Equal(new long[] { 57_600 }, restored.Calls);
    }
}
