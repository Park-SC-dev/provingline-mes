namespace E2E.Tests;

/// <summary>A comparison that can only say "equal" proves nothing, so each way of being wrong is planted here. No database, no processes.</summary>
public class LedgerReconcilerTests
{
    /// <summary>The route of these units: step 1, then step 2 waits.</summary>
    static readonly RouteAfter Route = new(1, 2);

    static Reconciliation Compare(List<LedgerRow> ledger, List<MesTxn> txns, List<MesRun> runs, List<MesLot>? lots = null) =>
        LedgerReconciler.Compare(ledger, txns, runs, lots ?? LotsFor(ledger), Route);

    /// <summary>The lot rows a correct MES would hold for this ledger, so a test that plants something else in another table is not also failing on lots.</summary>
    static List<MesLot> LotsFor(List<LedgerRow> ledger) => ledger.Select(l => l.Lot).Distinct().Select(lot =>
    {
        var end = ledger.LastOrDefault(l => l.Lot == lot && l.Kind == "finish");
        var started = ledger.Any(l => l.Lot == lot && l.Kind == "start");
        return end is null ? new MesLot(lot, started ? "running" : "wait", 1, 10, 10, null)
            : end.Good == 0 ? new MesLot(lot, "closed", 1, 10, 0, end.FactoryTs)
            : new MesLot(lot, "wait", 2, 10, end.Good, null);
    }).ToList();

    /// <summary>Two clean units, the second one NG, in the numbering the equipment would use.</summary>
    static (List<LedgerRow> Ledger, List<MesTxn> Txns, List<MesRun> Runs) Clean() => (
        [
            new("request", 1, "LOT-1", 10, 0, 0), new("start", 2, "LOT-1", 11, 0, 0), new("finish", 3, "LOT-1", 131, 10, 0), new("eject", 3, "LOT-1", 131, 0, 0),
            new("request", 4, "LOT-2", 132, 0, 0), new("start", 5, "LOT-2", 133, 0, 0), new("finish", 6, "LOT-2", 253, 0, 10), new("eject", 6, "LOT-2", 253, 0, 0),
        ],
        [
            new(1, "TrackIn", "LOT-1", 10, "ALLOW"), new(2, "Start", "LOT-1", 11, "ACCEPT"), new(3, "TrackOut", "LOT-1", 131, "ACCEPT"),
            new(4, "TrackIn", "LOT-2", 132, "ALLOW"), new(5, "Start", "LOT-2", 133, "ACCEPT"), new(6, "TrackOut", "LOT-2", 253, "ACCEPT"),
        ],
        [
            new("LOT-1", "D", 11, 131, 10, 10, 0, 0, 1, 2, 3),
            new("LOT-2", "D", 133, 253, 10, 0, 10, 0, 4, 5, 6),
        ]);

    [Fact]
    public void Clean_records_are_equal()
    {
        var (ledger, txns, runs) = Clean();
        var r = Compare(ledger, txns, runs);
        Assert.True(r.Equal, string.Join("; ", r.Findings));
        Assert.Equal(2, r.Units);
    }

    [Fact]
    public void A_record_mes_lost_is_counted()
    {
        var (ledger, txns, runs) = Clean();
        txns.RemoveAt(2);
        var r = Compare(ledger, txns, runs);
        Assert.False(r.Equal);
        Assert.Equal(1, r.Lost);
    }

    [Fact]
    public void Lost_records_are_counted_one_by_one()
    {
        var (ledger, txns, runs) = Clean();
        txns.Clear();
        Assert.Equal(6, Compare(ledger, txns, runs).Lost);
    }

    [Fact]
    public void A_record_the_equipment_never_made_is_a_phantom()
    {
        var (ledger, txns, runs) = Clean();
        txns.Add(new(7, "TrackIn", "LOT-3", 300, "ALLOW"));
        Assert.Equal(1, Compare(ledger, txns, runs).Phantom);
    }

    [Fact]
    public void A_run_the_equipment_never_started_is_a_phantom()
    {
        var (ledger, txns, runs) = Clean();
        runs.Add(new("LOT-3", "A", null, null, 10, null, null, 0, 7, null, null));
        Assert.Equal(1, Compare(ledger, txns, runs).Phantom);
    }

    [Fact]
    public void The_same_unit_started_twice_is_a_duplicate()
    {
        var (ledger, txns, runs) = Clean();
        ledger.Add(new("start", 7, "LOT-2", 254, 0, 0));
        txns.Add(new(7, "Start", "LOT-2", 254, "ACCEPT"));
        Assert.Equal(1, Compare(ledger, txns, runs).Duplicated);
    }

    [Fact]
    public void Two_runs_for_one_unit_are_a_duplicate()
    {
        var (ledger, txns, runs) = Clean();
        runs.Add(runs[0]);
        Assert.Equal(1, Compare(ledger, txns, runs).Duplicated);
    }

    [Fact]
    public void A_number_used_twice_by_the_equipment_is_a_duplicate()
    {
        var (ledger, txns, runs) = Clean();
        ledger.Add(new("request", 6, "LOT-3", 260, 0, 0));
        Assert.True(Compare(ledger, txns, runs).Duplicated >= 1);
    }

    [Fact]
    public void A_skipped_number_is_a_gap()
    {
        var (ledger, txns, runs) = Clean();
        ledger.RemoveAll(l => l.Seq == 2);
        txns.RemoveAll(t => t.Seq == 2);
        runs[0] = runs[0] with { StartSeq = null, StartedAt = null };
        Assert.Equal(1, Compare(ledger, txns, runs).Gaps);
    }

    [Theory]
    [InlineData("kind")]
    [InlineData("lot")]
    [InlineData("time")]
    [InlineData("decision")]
    public void A_transaction_that_says_something_else_is_a_mismatch(string field)
    {
        var (ledger, txns, runs) = Clean();
        txns[1] = field switch
        {
            "kind" => txns[1] with { Kind = "TrackOut" },
            "lot" => txns[1] with { Lot = "LOT-9" },
            "time" => txns[1] with { FactoryAt = 99 },
            _ => txns[1] with { Decision = "REJECT" },
        };
        Assert.Equal(1, Compare(ledger, txns, runs).Mismatched);
    }

    [Theory]
    [InlineData("state")]
    [InlineData("started")]
    [InlineData("finished")]
    [InlineData("good")]
    [InlineData("bad")]
    [InlineData("balance")]
    [InlineData("startTxn")]
    public void A_run_that_says_something_else_is_a_mismatch(string field)
    {
        var (ledger, txns, runs) = Clean();
        runs[0] = field switch
        {
            "state" => runs[0] with { State = "R" },
            "started" => runs[0] with { StartedAt = 12 },
            "finished" => runs[0] with { TrackOutAt = 132 },
            "good" => runs[0] with { QtyGood = 9 },
            "bad" => runs[0] with { QtyNg = 1 },
            "balance" => runs[0] with { QtyIn = 11 },
            _ => runs[0] with { StartSeq = 5 },
        };
        Assert.True(Compare(ledger, txns, runs).Mismatched >= 1);
    }

    [Fact]
    public void A_refusal_on_both_sides_is_equal_and_a_refusal_on_one_side_is_not()
    {
        List<LedgerRow> ledger = [new("request", 1, "LOT-1", 10, 0, 0), new("refused", 1, "LOT-1", 10, 0, 0)];
        Assert.True(Compare(ledger, [new(1, "TrackIn", "LOT-1", 10, "REJECT")], []).Equal);
        Assert.Equal(1, Compare(ledger, [new(1, "TrackIn", "LOT-1", 10, "ALLOW")], []).Mismatched);
    }

    [Fact]
    public void A_unit_that_never_finished_on_the_equipment_but_has_no_end_in_mes_is_named()
    {
        var (ledger, txns, runs) = Clean();
        ledger.RemoveAll(l => l.Seq is 6);
        txns.RemoveAll(t => t.Seq is 6);
        runs[1] = new("LOT-2", "R", 133, null, 10, null, null, 0, 4, 5, null);
        var r = Compare(ledger, txns, runs);
        Assert.Contains(r.Findings, f => f.Contains("LOT-2"));
    }

    [Fact]
    public void A_grant_the_equipment_never_used_is_named()
    {
        List<LedgerRow> ledger = [new("request", 1, "LOT-1", 10, 0, 0)];
        var r = Compare(ledger, [new(1, "TrackIn", "LOT-1", 10, "ALLOW")], [new("LOT-1", "A", null, null, 10, null, null, 0, 1, null, null)]);
        Assert.Equal(1, r.Mismatched);
    }

    [Fact]
    public void A_lot_moved_one_step_too_far_shows_though_every_answer_and_run_row_agree()
    {
        var (ledger, txns, runs) = Clean();
        var lots = LotsFor(ledger);
        lots[0] = lots[0] with { StepNo = 3 }; // Track-out applied twice
        var r = Compare(ledger, txns, runs, lots);
        Assert.Equal(1, r.LotRows);
        Assert.Contains(r.Findings, f => f.Contains("LOT-1"));
    }

    [Theory]
    [InlineData("status", "wait")]
    [InlineData("qty", "9")]
    [InlineData("closed", "null")]
    public void A_closed_lot_that_says_something_else_is_a_lot_row_finding(string field, string value)
    {
        var (ledger, txns, runs) = Clean();
        var lots = LotsFor(ledger);
        lots[1] = field switch
        {
            "status" => lots[1] with { Status = value },
            "qty" => lots[1] with { Qty = int.Parse(value) },
            _ => lots[1] with { ClosedAt = null },
        };
        Assert.Equal(1, Compare(ledger, txns, runs, lots).LotRows);
    }

    [Fact]
    public void A_wrong_closing_time_is_a_lot_row_finding()
    {
        var (ledger, txns, runs) = Clean();
        var lots = LotsFor(ledger);
        lots[1] = lots[1] with { ClosedAt = 999 };
        Assert.Equal(1, Compare(ledger, txns, runs, lots).LotRows);
    }

    [Fact]
    public void A_good_unit_at_the_last_step_is_done_and_closed_at_its_finish()
    {
        var (ledger, txns, runs) = Clean();
        var lots = LotsFor(ledger);
        lots[0] = new MesLot("LOT-1", "done", 1, 10, 10, 131);
        Assert.True(LedgerReconciler.Compare(ledger, txns, runs, lots, new RouteAfter(1, null)).Equal);
        Assert.Equal(1, LedgerReconciler.Compare(ledger, txns, runs, lots, new RouteAfter(1, 2)).LotRows);
    }

    [Fact]
    public void A_refused_unit_whose_lot_is_running_is_a_lot_row_finding()
    {
        List<LedgerRow> ledger = [new("request", 1, "LOT-1", 10, 0, 0), new("refused", 1, "LOT-1", 10, 0, 0)];
        List<MesLot> lots = [new("LOT-1", "running", 1, 10, 10, null)];
        Assert.Equal(1, Compare(ledger, [new(1, "TrackIn", "LOT-1", 10, "REJECT")], [], lots).LotRows);
    }

    [Fact]
    public void A_started_unit_whose_lot_is_not_running_is_a_lot_row_finding()
    {
        var (ledger, txns, runs) = Clean();
        ledger.RemoveAll(l => l.Lot == "LOT-2" && l.Kind is "finish" or "eject");
        txns.RemoveAll(t => t.Seq == 6);
        runs[1] = new("LOT-2", "R", 133, null, 10, null, null, 0, 4, 5, null);
        var lots = LotsFor(ledger);
        lots[1] = lots[1] with { Status = "wait" };
        Assert.Equal(1, Compare(ledger, txns, runs, lots).LotRows);
    }

    [Fact]
    public void A_lot_row_with_no_ledger_behind_it_is_lost_and_a_lot_changed_by_nobody_is_a_phantom()
    {
        var (ledger, txns, runs) = Clean();
        var lots = LotsFor(ledger);
        Assert.Equal(1, Compare(ledger, txns, runs, lots.Skip(1).ToList()).Lost);
        Assert.Equal(1, Compare(ledger, txns, runs, [.. lots, new MesLot("LOT-9", "running", 1, 10, 10, null)]).Phantom);
        Assert.True(Compare(ledger, txns, runs, [.. lots, new MesLot("LOT-9", "wait", 1, 10, 10, null)]).Equal); // untouched lots are nobody's business
    }

    [Fact]
    public void Every_finished_unit_needs_exactly_one_eject_with_its_own_number()
    {
        var (ledger, txns, runs) = Clean();
        var missing = ledger.Where(l => !(l.Kind == "eject" && l.Lot == "LOT-1")).ToList();
        Assert.Equal(1, Compare(missing, txns, runs).Mismatched);

        var twice = ledger.Append(new LedgerRow("eject", 3, "LOT-1", 131, 0, 0)).ToList();
        Assert.Equal(1, Compare(twice, txns, runs).Duplicated);

        var wrong = ledger.Select(l => l.Kind == "eject" && l.Lot == "LOT-2" ? l with { Seq = 5 } : l).ToList();
        Assert.Equal(1, Compare(wrong, txns, runs).Mismatched);
    }

    [Fact]
    public void An_eject_with_nothing_finished_is_a_mismatch()
    {
        var (ledger, txns, runs) = Clean();
        ledger.RemoveAll(l => l.Lot == "LOT-2" && l.Kind == "finish");
        txns.RemoveAll(t => t.Seq == 6);
        runs[1] = new("LOT-2", "R", 133, null, 10, null, null, 0, 4, 5, null);
        Assert.Contains(Compare(ledger, txns, runs).Findings, f => f.Contains("배출"));
    }

    [Fact]
    public void Reads_the_file_the_simulator_writes()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(path, [
                """{"equipment":"STK-01","kind":"request","seq":1,"lot":"LOT-1","factoryTs":10,"good":0,"bad":0}""",
                """{"equipment":"STK-01","kind":"finish","seq":3,"lot":"LOT-1","factoryTs":131,"good":9,"bad":1,"roundTripMs":12.5}""",
            ]);
            var rows = LedgerReconciler.Read(path);
            Assert.Equal(new LedgerRow("request", 1, "LOT-1", 10, 0, 0), rows[0]);
            Assert.Equal(new LedgerRow("finish", 3, "LOT-1", 131, 9, 1), rows[1]);
        }
        finally { File.Delete(path); }
    }
}
