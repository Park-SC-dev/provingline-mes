#!/usr/bin/env python3
"""Breaks one thing at a time in src/, runs Sim.Tests, says which tests noticed, puts the code back.

A test that passes proves little until it has been seen to fail. Each entry below removes one thing the kernel, the checkpoint or the retained memory must do.
CAUGHT names the tests that failed. MISSED means nothing noticed, which is a hole in the tests. HUNG and BUILD FAILED prove nothing either way and do not count.
Needs PostgreSQL (./demo start) and a clean src/, takes about 25 minutes, and changes nothing it does not put back. Nothing else may build this tree while it runs.

The twelve ti-drop-<CODE> entries drop one Track-in condition from src/Plant.Mes/TrackIn/TrackInEvaluator.cs and run only the parity test of
tests/Api.Tests (ui.why_blocked against the evaluator over 1,000 random states); each takes about 15 seconds. `scripts/mutation-check.py ti-` runs just those.

Usage: scripts/mutation-check.py [part of a name ...]     with no name, all of them
"""
import re, subprocess, sys, os
repo = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
os.chdir(repo)
env = dict(os.environ, DOTNET_CLI_UI_LANGUAGE='en')
M = [
 ('hash ignores its input', 'src/FactorySim/Kernel/EventLog.cs',
  'foreach (var line in lines) hash.AppendData(Encoding.UTF8.GetBytes(line + "\\n"));', 'hash.AppendData(new byte[1]);'),
 ('line drops the payload hash', 'src/FactorySim/Kernel/EventLog.cs',
  '{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPayload)))}"', 'x"'),
 ('line drops the decision', 'src/FactorySim/Kernel/EventLog.cs',
  '{txnId}|{decision}|', '{txnId}||'),
 ('same-tick order by nothing but insertion reversed', 'src/FactorySim/Kernel/Scheduler.cs',
  'a.Seq.CompareTo(b.Seq));', 'b.Seq.CompareTo(a.Seq));'),
 ('random stream state not restored', 'src/FactorySim/Kernel/RngStreams.cs',
  'foreach (var (name, s) in states) r._streams[name] = new RngStream(s.State, s.Drawn);', ''),
 ('queue not restored', 'src/FactorySim/Kernel/Scheduler.cs',
  'if (!s._queue.Add(e))\n', 'if (false && !s._queue.Add(e))\n'), # M0 text went stale when Restore began to check each event; Task 10 moved it
 ('process time left not restored', 'src/FactorySim/Equipment/HandshakeMachine.cs',
  '(_waited, _processLeft, _sinceBeat) = (TimeSpan.FromTicks(s.Waited), TimeSpan.FromTicks(s.ProcessLeft), TimeSpan.FromTicks(s.SinceBeat));', '(_waited, _sinceBeat) = (TimeSpan.FromTicks(s.Waited), TimeSpan.FromTicks(s.SinceBeat));'),
 ('PLC memory not restored', 'src/FactorySim/Line/Machines/LineMachine.cs',
  'if (saved is not null) Memory.Load(saved.Plc.Bits, saved.Plc.Words);', ''),
 # Task 10: the M1 machine pulls one unit at a time, so its own queue is empty at every quiet point and the M0 text (HandshakeMachine Restore) proved
 # nothing. Waiting trays live in the line state now: the entry drops the line's queues from the stored state.
 ('waiting units not restored', 'src/FactorySim/Line/LineState.cs',
  '    public SortedDictionary<string, List<string>> Queues { get; set; }', '    [System.Text.Json.Serialization.JsonIgnore] public SortedDictionary<string, List<string>> Queues { get; set; }'),
 ('line state not restored', 'src/FactorySim/Line/FactoryLine.cs',
  'RngStreams.Restore(state.Scenario.Seed, state.Rng), Copy(saved), events,', 'RngStreams.Restore(state.Scenario.Seed, state.Rng), new LineState(), events,'),
 ('seq not restored', 'src/FactorySim/Equipment/HandshakeMachine.cs',
  '        _seq = s.Seq;\n', ''),
 ('save ignores requests in flight', 'src/FactorySim/Lockstep/LockstepFactory.cs',
  'if (!await _baton.WaitAsync(limit, ct)) return Report(heldHere: false);', 'if (!await _baton.WaitAsync(limit, ct)) return new QuietReport([]);'),
 ('save ignores open handshake bits', 'src/FactorySim/Lockstep/LockstepFactory.cs',
  'is { Count: > 0 } open) blocking.Add(', 'is { Count: > 999 } open) blocking.Add('),
 ('live mode may save', 'src/Plant.Checkpoint/CheckpointSaver.cs',
  'if (factory.Mode != ChannelModes.Locked)', 'if (false)'),
 ('restore skips the file hash', 'src/Plant.Checkpoint/CheckpointRestorer.cs',
  'if (have != want) throw', 'if (false) throw'),
 ('restore skips the commit check', 'src/Plant.Checkpoint/CheckpointRestorer.cs',
  'Same("코드 커밋", config.GitCommit, current.GitCommit);', ''),
 ('restore skips the physics check', 'src/Plant.Checkpoint/CheckpointRestorer.cs',
  'Same("물리 계수", config.PhysicsHash, current.PhysicsHash);', ''),
 ('old spool -wal survives', 'src/Plant.Checkpoint/CheckpointRestorer.cs',
  'foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(spoolPath + suffix);', 'File.Delete(spoolPath);'),
 ('restore with clients connected', 'src/Plant.Checkpoint/CheckpointRestorer.cs',
  'if (await pg.ExistsAsync(target, ct) && await pg.ClientsAsync(target, ct) is var clients and > 0)', 'if (await pg.ExistsAsync(target, ct) && await pg.ClientsAsync(target, ct) is var clients and < 0)'),
 ('seq retained after the wire', 'src/FactorySim/Equipment/HandshakeMachine.cs',
  '''        _retained.KeepSeq(_seq + 1); // kept before it can reach the wire
        _seq++;
        Counters.Issue(_seq);
''', '''        _seq++;
        Counters.Issue(_seq);
'''),
 ('json keys not sorted', 'src/FactorySim/Kernel/StateSerializer.cs',
  'foreach (var p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))', 'foreach (var p in e.EnumerateObject())'),
 ('tray count not retained on a restored line', 'src/FactorySim/Line/FactoryLine.cs',
  '        _retained.KeepFed(State.Released);\n', ''),
 ('process end names the unit on the machine', 'src/FactorySim/Line/FactoryLine.cs',
  'var lot = Field(e, "lot");', 'var lot = MachineOf(e.Equipment).Handshake.Unit?.Lot ?? "";'),
 ('resume forgets the ledger count', 'src/FactorySim/Lockstep/LockstepFactory.cs',
  'counted.Restore(state.Ledger.Lines);', ''),
 ('verify skips the ledger count', 'src/Plant.Checkpoint/CheckpointRestorer.cs',
  'if (ledgerLines != state.Ledger.Lines)', 'if (ledgerLines < 0)'),
 ('state of another format accepted', 'src/FactorySim/Kernel/StateSerializer.cs',
  'if (state.Format != Format)', 'if (state.Format < 0)'),
 ('scheduler keeps going after a duplicate', 'src/FactorySim/Kernel/Scheduler.cs',
  'if (!s._queue.Add(e))', 'if (!s._queue.Add(e) && e.Seq < 0)'),
 ('start allowed without a pass', 'src/FactorySim/Kernel/RestoreDrop.cs',
  'if (!File.Exists(path)) return "', 'if (!File.Exists(path)) return null; _ = "'),
 ('a new restore keeps the old pass', 'src/FactorySim/Kernel/RestoreDrop.cs',
  '        File.Delete(PassPath(home));\n        File.WriteAllBytes(path, packedState);', '        File.WriteAllBytes(path, packedState);'),
 ('restored line restarts as a fresh line', 'src/FactorySim/Kernel/RestoreDrop.cs',
  'File.Exists(ActivePath(home))\n', 'File.Exists(ActivePath(home) + ".none")\n'),
 ('option without a value accepted', 'src/Plant.Checkpoint/CliOptions.cs',
  'if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))', 'if (i + 1 >= args.Count + 1 && args[i + 1].StartsWith("--", StringComparison.Ordinal))'),
 # Task 11 realism events (src/FactorySim/Line/Events, LineMachine.StepEvents). Judged by RealismTests and MachineLimitTests (no database).
 ('event report while a run is in', 'src/FactorySim/Line/Machines/LineMachine.cs',
  'public bool CanReport => !InProcess && HandshakeFree;', 'public bool CanReport => HandshakeFree;'),
 ('breakdowns draw from the instrument stream', 'src/FactorySim/Line/Events/Breakdowns.cs',
  'line.Rng.Get($"equipment:{code}:events");', 'line.Rng.Equipment(code);'),
 ('breakdown interval a quarter too long', 'src/FactorySim/Line/Events/Breakdowns.cs',
  'Math.Max(1, (long)Math.Round(-mean * Math.Log(', 'Math.Max(1, (long)Math.Round(-mean * 1.25 * Math.Log('),
 ('long-stay bundles and racks break too', 'src/FactorySim/Line/Events/Breakdowns.cs',
  'e.Type is "roll" or "batch" or "single" or "logistics";', 'e.Type is "roll" or "batch" or "single" or "logistics" or "long";'),
 ('next breakdown not planned after a repair', 'src/FactorySim/Line/Events/Breakdowns.cs',
  '        m.Model.AlarmCode = null;\n        Plan(m);\n', '        m.Model.AlarmCode = null;\n'),
 ('a down machine still asks for work', 'src/FactorySim/Line/Machines/LineMachine.cs',
  '            return m.Down is not null;\n', '            return false;\n'),
 ('PM_DUE waited out by the hour again', 'src/FactorySim/Line/Machines/LineMachine.cs',
  'a!.RejectCode == PmDueNumber) { Model.PmDue = true; return; }', 'a!.RejectCode == PmDueNumber && false) { Model.PmDue = true; return; }'),
 ('PM lasts the die change time', 'src/FactorySim/Line/Events/Maintenance.cs',
  'm.Line.Now + m.Line.Config.Events!.PmS, Done', 'm.Line.Now + m.Line.Config.Events!.ToolChangeS, Done'),
 ('dryer keeps its batch on PM_DUE', 'src/FactorySim/Line/Machines/BatchMachine.cs',
  '        if (Model.PmDue)\n', '        if (Model.PmDue && false)\n'),
 ('TOOL_LIMIT waited out by the hour again', 'src/FactorySim/Line/Machines/LineMachine.cs',
  'a!.RejectCode == ToolLimitNumber) { Model.ToolDue = true; return; }', 'a!.RejectCode == ToolLimitNumber && false) { Model.ToolDue = true; return; }'),
 ('die change keeps the old die', 'src/FactorySim/Line/Events/ToolChanges.cs',
  '        m.Model.Tool = next;\n', ''),
 ("die change takes the notcher's last die", 'src/FactorySim/Line/Events/ToolChanges.cs',
  'return at >= 0 && at + 1 < dies.Count ? dies[at + 1] : null;', 'return at >= 0 && at + 1 < dies.Count ? dies[^1] : null;'),
 ('shift window one second longer after a change (07:30)', 'src/FactorySim/Line/Events/Shifts.cs',
  'return sinceStart < windowS || sinceStart >= ShiftS - windowS ? factor : 1.0;', 'return sinceStart <= windowS || sinceStart >= ShiftS - windowS ? factor : 1.0;'),
 ('shift window one second shorter before a change (06:30)', 'src/FactorySim/Line/Events/Shifts.cs',
  'return sinceStart < windowS || sinceStart >= ShiftS - windowS ? factor : 1.0;', 'return sinceStart < windowS || sinceStart > ShiftS - windowS ? factor : 1.0;'),
 ('held tray retried instead of parked', 'src/FactorySim/Line/Machines/CraneMachine.cs',
  'if (Task.Tray is { } held && u.Answer?.RejectCode == HoldNumber)', 'if (Task.Tray is { } held && u.Answer?.RejectCode == HoldNumber && false)'),
 ('mixer PM leaves its hourly wake', 'src/FactorySim/Line/Machines/BatchMachine.cs',
  '            if (Model.PmDue) return;\n            Model.RetryAt = Now + delay;', '            Model.RetryAt = Now + delay;'),
 ('shift speed not applied on the line', 'src/FactorySim/Line/Machines/LineMachine.cs',
  'return Line.Config.Events is { } ev && Config.Type is "roll" or "batch" or "single"\n', 'return Line.Config.Events is { } ev && Config.Type is "none"\n'),
]
# One condition each, removed so that it never fails (A1 negative control, M1 Task 6). The guard added to each `if` can never be true for a real request.
EV = 'src/Plant.Mes/TrackIn/TrackInEvaluator.cs'
TI = [
 ('ti-drop-STEP_MISMATCH', EV, 'if (facts.Count > 0)', 'if (facts.Count > 99)'),
 ('ti-drop-HOLD', EV, 'if (product.Count > 0)', 'if (product.Count > 99)'),
 ('ti-drop-EQP_HOLD', EV, 'if (machine.Count > 0)', 'if (machine.Count > 99)'),
 ('ti-drop-MAX_TIME', EV, 'if (i.MaxWaitS is { } max && elapsed > max)', 'if (i.MaxWaitS is { } max && elapsed > max && max < 0)'),
 ('ti-drop-NOT_QUALIFIED', EV, 'if (!i.Qualified)', 'if (!i.Qualified && i.At == long.MinValue)'),
 ('ti-drop-NO_RECIPE', EV, 'if (i.RecipeId is null)', 'if (i.RecipeId is null && i.At == long.MinValue)'),
 ('ti-drop-BOM_MISMATCH', EV, '{ Count: > 0 } missing)', '{ Count: > 99 } missing)'),
 ('ti-drop-CARRIER_INVALID', EV, 'if (i.CarrierCode is { } tray && i.CarrierUsable != true)', 'if (i.CarrierCode is { } tray && i.CarrierUsable == null)'),
 ('ti-drop-QTY_MISMATCH', EV, 'op > 8 && i.LotQty != i.BoundQty)', 'op > 8 && i.LotQty != i.BoundQty && i.At == long.MinValue)'),
 ('ti-drop-TOOL_LIMIT', EV, '(i.StrokesUsed ?? 0) + i.ToolAdd > limit)', '(i.StrokesUsed ?? 0) + i.ToolAdd > limit + 1e15)'),
 ('ti-drop-PM_DUE', EV, 'if (i.PmDueAt is { } due)', 'if (i.PmDueAt is { } due && i.At == long.MinValue)'),
 ('ti-drop-MIN_TIME', EV, 'if (i.MinWaitS is { } min && elapsed < min)', 'if (i.MinWaitS is { } min && elapsed < min && min < 0)'),
]
# Which tests judge a mutation: Sim.Tests for all of M, the parity test of Api.Tests for the ti- ones.
def judge(name):
    if name.startswith('ti-'): return 'tests/Api.Tests', ['--', '--filter-method', '*Ti_WhyBlockedMatchesEvaluator*'], r'^failed Api\.Tests\.(\S+)'
    # The line1-ci runs (LineTests, MachineTypeTests: 72 factory hours each) judge the M1 line, not these M0 entries, and would outlast the limit.
    # The limit is 900 s since Task 10: the rest of Sim.Tests takes 4 min 08 s on the M1 kernel (measured 2026-11-12, this Mac), past the M0 240 s.
    # Task 11: RealismLineTests reads the same shared run, so it is left out with them.
    return 'tests/Sim.Tests', ['--', '--filter-not-class', 'Sim.Tests.LineTests', '--filter-not-class', 'Sim.Tests.MachineTypeTests',
                               '--filter-not-class', 'Sim.Tests.RealismLineTests'], r'^failed Sim\.Tests\.(\S+)'
only = sys.argv[1:]
touched = set()
for name, path, old, new in M + TI:
    if only and not any(o in name for o in only): continue
    src = open(path, encoding='utf8').read()
    if old not in src:
        print(f'NOT APPLIED: {name}', flush=True); continue
    project, extra, pattern = judge(name)
    touched.add(project)
    open(path, 'w', encoding='utf8').write(src.replace(old, new, 1))
    try:
        b = subprocess.run(['dotnet','build',project,'--nologo','-v','q'], capture_output=True, text=True, env=env)
        if 'Build succeeded' not in b.stdout:
            print(f'BUILD FAILED: {name}\n' + '\n'.join(l for l in b.stdout.splitlines() if ' error ' in l)[:600], flush=True); continue
        try:
            t = subprocess.run(['dotnet','test','--project',project,'--no-build','--nologo','-v','q'] + extra, capture_output=True, text=True, env=env, timeout=900)
        except subprocess.TimeoutExpired:
            subprocess.run(['pkill','-f',project + '/bin/Debug/net10.0/' + project.split('/')[-1]])
            print(f'HUNG (not counted): {name}', flush=True); continue
        failed = sorted(set(re.findall(pattern, t.stdout, re.M)))
        print(f'{"CAUGHT" if failed else "MISSED"}: {name}: {len(failed)} failed: {", ".join(failed[:6])}', flush=True)
    finally:
        open(path, 'w', encoding='utf8').write(src)
for project in sorted(touched):
    subprocess.run(['dotnet','build',project,'--nologo','-v','q'], capture_output=True, env=env)
print('done', flush=True)
