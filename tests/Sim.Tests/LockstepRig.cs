using Dapper;
using Db.Tests;
using FactorySim.Kernel;
using FactorySim.Line;
using FactorySim.Lockstep;
using Plant.Checkpoint;
using ProvingLine.Contracts;

namespace Sim.Tests;

/// <summary>A lockstep factory on its own throw-away database with the demo seed, the real MES rules, and a folder of its own. Every path and database name differs from run to run.</summary>
public sealed class LockstepRig : IAsyncDisposable
{
    /// <summary>
    /// Chosen, not arbitrary: few seeds reach MidRun within Units, and this one also has two events on one tick. It was found by a search that is not kept.
    /// Tests fail, rather than pass on nothing, if that stops being true: a run that never reaches MidRun has no unit in process and an empty tail.
    /// Task 10 (J24): the M1 kernel draws the stacker-only gaps and times from other streams, so the M0 seed 20261201 lost both properties. 20261969 has them,
    /// and its shared tick is a process end that comes after the next tray's Track-in on that tick (what Every_lot_that_arrived_has_exactly_one_process_done_line
    /// guards), and over 50 lines after MidRun; 20261263, the first seed tried, had MidRun but no such tick, so a process end could name the wrong lot unseen
    /// (found by scripts/mutation-check.py).
    /// </summary>
    public const long Seed = 20261969;
    public const int Units = 24;

    public static readonly PgServer Pg = PgServer.Default;

    /// <summary>config/stacker-only.json, the M0 path's line: its release gaps stand where StackerPhysics' did.</summary>
    public static readonly LineConfig StackerConfig = LineConfig.Load(LineConfig.PathFor("stacker-only"));
    public static readonly CheckpointIdentity Identity = CheckpointIdentity.Current(TestDb.MigrationsDir, "test-commit", "stacker-only");

    LockstepRig(TestDb db, string dir, LockstepHost host)
    {
        Db = db; Dir = dir; Host = host;
    }

    public TestDb Db { get; }
    public string Dir { get; }
    public LockstepHost Host { get; }
    public LockstepFactory Factory => Host.Factory;
    public string Root => Path.Combine(Dir, "checkpoints");
    public string LedgerPath => LedgerIn(Dir);
    public IReadOnlyList<string> Lines => Factory.Events.Lines;
    public string Hash => Factory.Events.Hash;

    static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vgf-lockstep-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static string LedgerIn(string dir) => Path.Combine(dir, "ledger.jsonl");
    public static string App(TestDb db) => db.ConnectionString.Replace("Username=provingline", "Username=vgf_app");

    /// <param name="seed">The scenario whose seed file db/seed/{seed}.sql fills the database: stacker-only (the M0 path, J24), line1-ci.</param>
    public static async Task<TestDb> SeededDbAsync(string seed = "stacker-only")
    {
        var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync(File.ReadAllText(Path.Combine(Path.GetDirectoryName(TestDb.MigrationsDir)!, "seed", seed + ".sql")), commandTimeout: 300);
        return db;
    }

    /// <summary>The M0 one-stacker path on the M1 kernel (config/stacker-only.json): units trays, then the line runs dry.</summary>
    public static ScenarioConfig Scenario(long seed = Seed, int units = Units) => ScenarioConfig.Named("stacker-only", seed, trays: units);

    public static async Task<LockstepRig> StartAsync(long seed = Seed, int units = Units, IComparer<ScheduledEvent>? order = null,
        Func<IEquipmentMes, IEquipmentMes>? wrap = null, Func<FactorySim.Line.Machines.LineMachine, IEquipmentChannel>? channel = null)
    {
        var db = await SeededDbAsync();
        var dir = NewDir();
        return new LockstepRig(db, dir, LockstepHost.Start(App(db), Scenario(seed, units), LedgerIn(dir), order, wrap, channel));
    }

    /// <summary>Line 1 with the test-only short waits (line1-ci, J38), its own seed, run until factory second until.</summary>
    /// <param name="physics">Other physics coefficients than config/physics.v2.json (a worn die).</param>
    /// <param name="wrap">Around the real MES rules (a recorder of what the equipment sent).</param>
    /// <param name="trays">The empty trays released (ScenarioConfig.Trays); null releases on.</param>
    public static async Task<LockstepRig> StartLineAsync(long seed, long until, string scenario = "line1-ci", FactorySim.Physics.PhysicsConfig? physics = null,
        Func<IEquipmentMes, IEquipmentMes>? wrap = null, long? trays = null)
    {
        var db = await SeededDbAsync(scenario);
        var dir = NewDir();
        return new LockstepRig(db, dir, LockstepHost.Start(App(db), ScenarioConfig.Named(scenario, seed, until, trays) with { PhysicsOverride = physics }, LedgerIn(dir), wrap: wrap));
    }

    /// <summary>The one stacker of the M0 path.</summary>
    public FactorySim.Line.Machines.LineMachine Stacker => Factory.Line.MachineOf("STK-01");

    /// <summary>Through the real path: verify the bundle, replace a database, put the ledger back, load the state and the lines. change is how a test breaks a restore on purpose.</summary>
    public static async Task<LockstepRig> ResumeAsync(string bundleDir, Func<FactoryState, FactoryState>? change = null)
    {
        var bundle = CheckpointVerifier.Verify(bundleDir, Identity);
        var restorer = new CheckpointRestorer(Pg);
        var db = await TestDb.CreateAsync();
        await restorer.ReplaceDatabaseAsync(bundle, db.Name);
        var dir = NewDir();
        restorer.ReplaceLedger(bundle, LedgerIn(dir));
        var state = restorer.ReadState(bundle);
        return new LockstepRig(db, dir, LockstepHost.Resume(change?.Invoke(state) ?? state, restorer.ReadLines(bundle), App(db), LedgerIn(dir)));
    }

    public Task RunToEndAsync() => Factory.RunAsync(ct: TestContext.Current.CancellationToken);

    public Task RunUntilAsync(Func<LockstepFactory, bool> stop) => Factory.RunAsync(stop, TestContext.Current.CancellationToken);

    /// <summary>
    /// A unit on the machine, one waiting, and the next event an arrival, so the unit's end is still ahead with something happening before it. If the next event were the end of the unit,
    /// a restore that lost the process time left would finish it at the same tick by luck and match anyway.
    /// </summary>
    public static bool MidRun(LockstepFactory f) =>
        f.Line.Trays >= 9 && f.Line.Machine.State == FactorySim.Equipment.EquipmentState.Running && f.Line.Queue("8").Count >= 1
        && f.Line.Scheduler.Peek()?.Kind == FactoryLine.Arrive && f.Line.Scheduler.Pending.Any(e => e.Kind == FactoryLine.ProcessDone);

    public Task<SaveResult> SaveAsync(string name = "mid", bool template = false, TimeSpan? quiet = null) =>
        new CheckpointSaver(Pg, Identity).SaveAsync(Factory, new SaveRequest(Root, name, Db.Name, LedgerPath, quiet, template), () =>
        {
            Npgsql.NpgsqlConnection.ClearAllPools(); // the test's own pooled connection from seeding the database
            return Host.CloseConnectionsAsync();
        }, TestContext.Current.CancellationToken);

    /// <summary>Everything MES decided, without any wall-clock column or internal number.</summary>
    public Task<string> MesDigestAsync() => DigestAsync(Db);

    public static async Task<string> DigestAsync(TestDb db)
    {
        await using var c = await db.OpenAsync();
        return await c.ExecuteScalarAsync<string>("""
            SELECT md5(string_agg(row, E'\n' ORDER BY row)) FROM (
              SELECT concat_ws('|', 'txn', txn_id, txn_kind, seq, encode(request_hash, 'hex'), response_json::text, unit_ref, factory_at) AS row FROM audit.txn_log
              UNION ALL
              SELECT concat_ws('|', 'run', l.lot_code, s.op_id, s.run_state::text, s.slot_no, s.track_in_at, s.started_at, s.track_out_at, s.qty_in, s.qty_good, s.qty_ng, s.qty_abort)
              FROM wip.step_results s JOIN wip.lots l USING (lot_id)
              UNION ALL
              SELECT concat_ws('|', 'lot', lot_code, status, step_no, qty, closed_at) FROM wip.lots
            ) t
            """) ?? "";
    }

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
        await Db.DisposeAsync();
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}
