using System.Text.Json;
using Dapper;
using Db.Tests;
using FactorySim.Equipment;
using FactorySim.Kernel;
using Plant.Checkpoint;

namespace E2E.Tests;

/// <summary>
/// checkpoint.md section 1: live mode restores what lockstep saved. A factory saved mid-run with a unit in process, restored onto real OPC UA, the real Gateway and a real API,
/// must finish that unit, go on from its own queue and numbers, and end with the independent ledger agreeing with MES across the join.
/// </summary>
public class CheckpointLiveTests
{
    static readonly PgServer Pg = PgServer.Default;
    static readonly CheckpointIdentity Identity = CheckpointIdentity.Current(TestDb.MigrationsDir, "test-commit", "stacker-only");

    [Fact]
    public async Task A_checkpoint_from_lockstep_goes_on_through_the_live_path_with_the_ledger_in_agreement()
    {
        const int units = 6;
        var dir = Path.Combine(Path.GetTempPath(), "vgf-live-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var lockstepLedger = Path.Combine(dir, "lockstep.jsonl");
        var ledgerPath = Path.Combine(dir, "ledger.jsonl");
        try
        {
            await using var saved = await TestDb.CreateAsync();
            await using (var c = await saved.OpenAsync())
                await c.ExecuteAsync(File.ReadAllText(Path.Combine(Path.GetDirectoryName(TestDb.MigrationsDir)!, "seed", "stacker-only.sql")));
            string bundleDir;
            long seqAtSave;
            await using (var host = LockstepHost.Start(saved.ConnectionString.Replace("Username=provingline", "Username=vgf_app"), ScenarioConfig.Named("stacker-only", 20261108, trays: units), lockstepLedger))
            {
                await host.Factory.RunAsync(f => f.Line.Trays >= 3 && f.Line.Machine.State == EquipmentState.Running, TestContext.Current.CancellationToken);
                seqAtSave = host.Factory.Line.Machine.Seq;
                bundleDir = (await new CheckpointSaver(Pg, Identity).SaveAsync(host.Factory, new SaveRequest(Path.Combine(dir, "checkpoints"), "live", saved.Name, lockstepLedger, MakeTemplate: false), ct: TestContext.Current.CancellationToken)).Directory;
            }

            var bundle = CheckpointVerifier.Verify(bundleDir, Identity);
            var restorer = new CheckpointRestorer(Pg);
            var db = await TestDb.CreateAsync();
            await restorer.ReplaceDatabaseAsync(bundle, db.Name, TestContext.Current.CancellationToken);
            restorer.ReplaceLedger(bundle, ledgerPath);
            using var ledger = new EquipmentLedgerFile(ledgerPath, Line.Equipment);
            await using var l = await Line.CreateRestoredAsync(db, restorer.ReadState(bundle), ledger, spoolDir => restorer.ReplaceGatewaySpool(bundle, Path.Combine(spoolDir, "gateway", "spool.db")));

            Assert.Equal(seqAtSave, l.Machine.Seq);
            Assert.Equal(EquipmentState.Running, l.Machine.State);
            // op_id = 8: the stacker-only seed's 1,400 coils have finished P07 runs of their own since Task 10, which no unit of this line is.
            await Line.Until(async () => await l.Scalar<long>("SELECT count(*) FROM wip.step_results WHERE run_state = 'D' AND op_id = 8") == 2, "저장 전에 끝난 두 물건이 그대로 있음");
            l.StartSim();

            await Line.Until(async () => await l.Scalar<long>("SELECT count(*) FROM wip.step_results WHERE run_state = 'D' AND op_id = 8") == units, "남은 물건 전부 완료", seconds: 60);
            await Line.Until(() => l.Machine.State == EquipmentState.Idle && !l.Bit("TrackOutAck") && !l.Bit("TrackInAck"), "핸드셰이크가 끝남");

            Assert.True(l.Machine.Seq > seqAtSave);
            var status = await l.StatusAsync();
            foreach (var counter in new[] { "gaps", "dropped", "deadLetters", "quarantined", "seqResets", "heldRequests" })
                Assert.Equal(0, status.GetProperty(counter).GetInt64());
            Assert.Equal(l.Machine.Seq, status.GetProperty("lastSeqByEquipment").GetProperty(Line.Equipment).GetInt64());

            var same = LedgerReconciler.Compare(LedgerReconciler.Read(ledgerPath), await MesRecords.TxnsAsync(l.Db), await MesRecords.RunsAsync(l.Db), await MesRecords.LotsAsync(l.Db), new RouteAfter(1, null));
            Assert.True(same.Equal, string.Join("\n", same.Findings));
            Assert.Equal(units, same.Units);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
