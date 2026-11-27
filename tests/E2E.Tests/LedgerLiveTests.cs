using Dapper;
using FactorySim.Equipment;

namespace E2E.Tests;

/// <summary>The comparison against a real line with no kills, in every test run. The kills are in CrashInjectionTests.</summary>
public class LedgerLiveTests
{
    [Fact]
    public async Task Ledger_file_and_mes_tables_agree_on_a_quiet_line_and_a_lost_row_shows()
    {
        var path = Path.Combine(Path.GetTempPath(), "vgf-ledger-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            using var ledger = new EquipmentLedgerFile(path, Line.Equipment);
            await using var l = await Line.CreateAsync(ledger: ledger);
            l.StartSim();
            l.Feed("LOT-1");
            l.Feed("LOT-2", ng: true);
            l.Feed("LOT-3");
            await Line.Until(async () => await l.Scalar<long>("SELECT count(*) FROM wip.step_results WHERE run_state = 'D'") == 3, "세 사이클 완료");

            var txns = await MesRecords.TxnsAsync(l.Db);
            var runs = await MesRecords.RunsAsync(l.Db);
            var lots = await MesRecords.LotsAsync(l.Db);
            var rows = LedgerReconciler.Read(path);
            var same = LedgerReconciler.Compare(rows, txns, runs, lots, Line.Route);
            Assert.True(same.Equal, string.Join("\n", same.Findings));
            Assert.Equal(3, same.Units);

            var lost = LedgerReconciler.Compare(rows, txns.Where(t => t.Seq != 5).ToList(), runs, lots, Line.Route);
            Assert.Equal(1, lost.Lost);
            var moved = LedgerReconciler.Compare(rows, txns, runs, lots.Select(x => x.Lot == "LOT-1" ? x with { StepNo = 3 } : x).ToList(), Line.Route);
            Assert.Equal(1, moved.LotRows);
        }
        finally { File.Delete(path); }
    }
}
