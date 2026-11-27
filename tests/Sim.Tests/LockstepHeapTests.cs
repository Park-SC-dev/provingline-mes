using Xunit;

namespace Sim.Tests;

/// <summary>GC.GetTotalMemory counts the whole process, so no other test class may run while the heap test measures.</summary>
[CollectionDefinition("heap measurement", DisableParallelization = true)]
public sealed class HeapMeasurementCollection;

/// <summary>
/// The managed heap of a lockstep run grows only by the event lines it is designed to keep (EventLog keeps one string per event for the hash and the checkpoint).
/// Anything else that grows with each event, a list nobody trims or a cache keyed by unit, shows up here as growth above the allowance.
/// This is the regression guard for the "no leak" finding of docs/measurements/m0-budget.md; it cannot see unmanaged memory or the GC settings (tests/ops/gc_config_test.sh does that).
///
/// How it measures: one span, two reads. After a warm-up the heap is read after a full blocking GC, the run continues to its end (73,397 lines at 8,200 units), and the heap is read the same way.
/// The process is noisy: with the demo stack running and the full Sim.Tests project, the growth of 2,000 units ranged 8.7 to 13.0 MB in 20 runs (a version with an allowance of 11.9 MB failed 5 of 20).
/// The same 2,000 units alone in the process gave 9.98 MB in 4 of 5 runs and 12.1 MB in one, so the spread is in-process noise (what earlier tests leave running, JIT, Npgsql, timers), not the code.
/// Splitting the run into segments and taking a median was tried and rejected: extra forced GCs made the measured growth larger and uneven (2.1 to 4.4 MB for the same 4,000 lines).
/// The noise is a few MB and does not grow with the run, a retention does. So the run is 4x longer, and the allowance is 600 B per line + 3 MiB.
/// Recorded for 8,200 units, full project, 20 runs: growth min 35.2 MB, median 41.3 MB, max 43.7 MB (480 to 595 B per line); allowance 47.2 MB; 20 of 20 passed.
/// Power: a retention of one 24-byte array per event (48 B object + 8 B list slot) fails it; so do 64 B and 150 B arrays. The margin between the largest recorded run and the allowance is 3.5 MB,
/// about 48 B per event; against the median it is 5.9 MB, about 80 B per event.
/// Set VGF_HEAP_LOG to a file path to append "growth/lines" of every run.
/// </summary>
[Collection("heap measurement")]
public class LockstepHeapTests
{
    const int Units = 8200;   // about 72,000 lines
    const int WarmLines = 400;
    const long BytesPerLine = 600;
    const long Slack = 3 * 1024 * 1024;

    [Fact]
    public async Task Eight_thousand_more_units_grow_the_heap_by_no_more_than_the_event_lines()
    {
        await using var rig = await LockstepRig.StartAsync(units: Units);
        // Warm up: connection pool, JIT, the first lines. Then everything measured is steady state.
        await rig.RunUntilAsync(f => f.Events.Lines.Count >= WarmLines);
        var linesBefore = rig.Lines.Count;
        var before = GC.GetTotalMemory(forceFullCollection: true);

        await rig.RunToEndAsync();
        var linesAfter = rig.Lines.Count;
        var after = GC.GetTotalMemory(forceFullCollection: true);

        var added = linesAfter - linesBefore;
        var growth = after - before;
        if (Environment.GetEnvironmentVariable("VGF_HEAP_LOG") is { Length: > 0 } log)
            File.AppendAllText(log, $"{growth}/{added}{Environment.NewLine}");
        var allowance = added * BytesPerLine + Slack;
        Assert.True(added > 50_000, $"too few lines to mean anything: {added}");
        Assert.True(growth <= allowance, $"heap grew {growth:N0} B over {added:N0} lines (allowance {allowance:N0} B = {BytesPerLine} B per line + {Slack / 1024} KiB)");
    }
}
