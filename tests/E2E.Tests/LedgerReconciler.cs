using System.Text.Json;

namespace E2E.Tests;

public sealed record LedgerRow(string Kind, long Seq, string Lot, long FactoryTs, int Good, int Bad);
public sealed record MesTxn(long Seq, string Kind, string? Lot, long FactoryAt, string? Decision);
public sealed record MesRun(string Lot, string State, long? StartedAt, long? TrackOutAt, int QtyIn, int? QtyGood, int? QtyNg, int QtyAbort, long? InSeq, long? StartSeq, long? OutSeq);
public sealed record MesLot(string Lot, string Status, int StepNo, int InitialQty, int Qty, long? ClosedAt);

/// <summary>Where a unit stands and where it goes next. The ledger knows nothing about routes, so whoever seeded the route says this. NextStep null: this is the last step.</summary>
public sealed record RouteAfter(int Step, int? NextStep);

/// <summary>
/// Lost: the equipment did it, MES has no record. Phantom: MES has it, the equipment never did. Duplicated: a number or a start used twice.
/// LotRows: the lot row is not where this unit's ledger says it must be, which is how an effect applied twice shows when every answer and run row agree. Findings name each case.
/// </summary>
public sealed record Reconciliation(int Units, int Lost, int Phantom, int Duplicated, int Mismatched, int Gaps, int LotRows, IReadOnlyList<string> Findings)
{
    public bool Equal => Findings.Count == 0;
}

/// <summary>
/// The independent comparison of recovery-matrix sections 6 and 8: the equipment's ledger file against MES tables. It lives outside FactorySim and outside Plant.Api and shares no type with either:
/// it parses the file and takes rows, so a bug on one side cannot agree with itself. The units, order and times all come from the ledger; MES has to match them.
/// </summary>
public static class LedgerReconciler
{
    static readonly Dictionary<string, string> Txn = new() { ["request"] = "TrackIn", ["start"] = "Start", ["finish"] = "TrackOut" };

    public static List<LedgerRow> Read(string path)
    {
        var rows = new List<LedgerRow>();
        foreach (var line in File.ReadLines(path))
        {
            using var d = JsonDocument.Parse(line);
            var r = d.RootElement;
            rows.Add(new(r.GetProperty("kind").GetString()!, r.GetProperty("seq").GetInt64(), r.GetProperty("lot").GetString()!,
                r.GetProperty("factoryTs").GetInt64(), r.GetProperty("good").GetInt32(), r.GetProperty("bad").GetInt32()));
        }
        return rows;
    }

    public static Reconciliation Compare(IReadOnlyList<LedgerRow> ledger, IReadOnlyList<MesTxn> txns, IReadOnlyList<MesRun> runs, IReadOnlyList<MesLot> lots, RouteAfter route)
    {
        int lost = 0, phantom = 0, duplicated = 0, mismatched = 0, gaps = 0, lotRows = 0;
        var findings = new List<string>();
        void Note(ref int counter, string what) { counter++; findings.Add(what); }

        var events = ledger.Where(l => Txn.ContainsKey(l.Kind)).ToList();
        var refused = ledger.Where(l => l.Kind == "refused").Select(l => l.Seq).ToHashSet();
        foreach (var g in events.GroupBy(e => e.Seq).Where(g => g.Count() > 1)) Note(ref duplicated, $"원장 번호 {g.Key} 를 {g.Count()}번 씀");
        foreach (var g in txns.GroupBy(t => t.Seq).Where(g => g.Count() > 1)) Note(ref duplicated, $"MES 번호 {g.Key} 가 {g.Count()}건");

        var numbers = events.Select(e => e.Seq).Distinct().Order().ToList();
        for (var i = 0; i < numbers.Count; i++)
        {
            var before = i == 0 ? 0 : numbers[i - 1];
            if (numbers[i] != before + 1) Note(ref gaps, $"번호 {before} 다음이 {numbers[i]}");
        }

        foreach (var e in events)
        {
            var t = txns.FirstOrDefault(x => x.Seq == e.Seq);
            if (t is null) { Note(ref lost, $"번호 {e.Seq} ({e.Kind} {e.Lot}): MES 기록 없음"); continue; }
            var decision = e.Kind == "request" ? (refused.Contains(e.Seq) ? "REJECT" : "ALLOW") : "ACCEPT";
            if (t.Kind != Txn[e.Kind]) Note(ref mismatched, $"번호 {e.Seq}: 설비 {Txn[e.Kind]}, MES {t.Kind}");
            else if (t.Lot != e.Lot) Note(ref mismatched, $"번호 {e.Seq}: 설비 {e.Lot}, MES {t.Lot}");
            else if (t.FactoryAt != e.FactoryTs) Note(ref mismatched, $"번호 {e.Seq}: 설비 시각 {e.FactoryTs}, MES 시각 {t.FactoryAt}");
            else if (t.Decision != decision) Note(ref mismatched, $"번호 {e.Seq}: 설비가 한 일은 {decision}, MES 응답은 {t.Decision}");
        }
        var known = events.Select(e => e.Seq).ToHashSet();
        foreach (var t in txns.Where(t => !known.Contains(t.Seq))) Note(ref phantom, $"번호 {t.Seq} ({t.Kind} {t.Lot}): 설비 기록 없음");

        var started = ledger.Where(l => l.Kind == "start").GroupBy(l => l.Lot).ToDictionary(g => g.Key, g => g.ToList());
        var finished = ledger.Where(l => l.Kind == "finish").GroupBy(l => l.Lot).ToDictionary(g => g.Key, g => g.Last());
        foreach (var g in ledger.Where(l => l.Kind == "finish").GroupBy(l => l.Lot).Where(g => g.Count() > 1)) Note(ref duplicated, $"{g.Key}: 설비에서 {g.Count()}번 끝남");
        var requested = ledger.Where(l => l.Kind == "request" && !refused.Contains(l.Seq)).GroupBy(l => l.Lot).ToDictionary(g => g.Key, g => g.Last());
        foreach (var (lot, starts) in started.Where(p => p.Value.Count > 1)) Note(ref duplicated, $"{lot}: 설비에서 {starts.Count}번 시작");

        foreach (var (lot, starts) in started)
        {
            var mine = runs.Where(r => r.Lot == lot).ToList();
            if (mine.Count == 0) { Note(ref lost, $"{lot}: 설비는 시작했고 MES 실행 행 없음"); continue; }
            if (mine.Count > 1) { Note(ref duplicated, $"{lot}: MES 실행 행 {mine.Count}건"); continue; }
            var run = mine[0];
            var start = starts[^1];
            void Differs(string what, object? equipment, object? mes) { if (!Equals(equipment, mes)) Note(ref mismatched, $"{lot} {what}: 설비 {equipment}, MES {mes}"); }

            Differs("시작 시각", (long?)start.FactoryTs, run.StartedAt);
            Differs("시작 거래", (long?)start.Seq, run.StartSeq);
            Differs("Track-in 거래", requested.TryGetValue(lot, out var q) ? q.Seq : null, run.InSeq);
            if (!finished.TryGetValue(lot, out var end))
            {
                Note(ref mismatched, $"{lot}: 설비에서 끝나지 않음 (MES 상태 {run.State})");
                continue;
            }
            Differs("MES 상태", "D", run.State);
            Differs("끝 시각", (long?)end.FactoryTs, run.TrackOutAt);
            Differs("Track-out 거래", (long?)end.Seq, run.OutSeq);
            Differs("양품", (int?)end.Good, run.QtyGood);
            Differs("불량", (int?)end.Bad, run.QtyNg);
            if (run.QtyIn != (run.QtyGood ?? 0) + (run.QtyNg ?? 0) + run.QtyAbort)
                Note(ref mismatched, $"{lot}: qty_in {run.QtyIn} != 양품 {run.QtyGood} + 불량 {run.QtyNg} + 중단 {run.QtyAbort}");
        }
        foreach (var run in runs.Where(r => !started.ContainsKey(r.Lot)))
            if (requested.ContainsKey(run.Lot)) Note(ref mismatched, $"{run.Lot}: 설비는 시작하지 않았고 MES 상태는 {run.State}");
            else Note(ref phantom, $"{run.Lot}: 설비 기록 없는 실행 행");

        foreach (var (lot, end) in finished)
        {
            var ejects = ledger.Where(l => l.Kind == "eject" && l.Lot == lot).ToList();
            if (ejects.Count > 1) Note(ref duplicated, $"{lot}: 배출 {ejects.Count}번");
            else if (ejects.Count == 0) Note(ref mismatched, $"{lot}: 끝났는데 배출 기록 없음");
            else if (ejects[0].Seq != end.Seq) Note(ref mismatched, $"{lot}: 끝 번호 {end.Seq}, 배출 번호 {ejects[0].Seq}");
        }
        foreach (var eject in ledger.Where(l => l.Kind == "eject" && !finished.ContainsKey(l.Lot))) Note(ref mismatched, $"{eject.Lot}: 끝 기록 없는 배출");

        foreach (var lot in ledger.Select(l => l.Lot).Distinct())
        {
            var row = lots.FirstOrDefault(l => l.Lot == lot);
            if (row is null) { Note(ref lost, $"{lot}: MES lot 행 없음"); continue; }
            if (ExpectedLot(lot, row, finished, started, refused, ledger, route) is { } expected && expected != row)
                Note(ref lotRows, $"{lot} lot 행: 설비 기록으로는 {Show(expected)}, MES 는 {Show(row)}");
        }
        var seen = ledger.Select(l => l.Lot).ToHashSet();
        foreach (var row in lots.Where(l => !seen.Contains(l.Lot) && (l.Status != "wait" || l.StepNo != route.Step || l.Qty != l.InitialQty || l.ClosedAt is not null)))
            Note(ref phantom, $"{row.Lot}: 설비 기록 없이 바뀐 lot 행 ({Show(row)})");

        return new Reconciliation(finished.Count, lost, phantom, duplicated, mismatched, gaps, lotRows, findings);
    }

    /// <summary>
    /// What the lot row must say, from the ledger alone: an NG unit closes where it stands, a good one moves to the next step with its good quantity, or finishes at the last step;
    /// a refused unit has not moved; a started one is running. Null: only a request so far, which either answer could still follow.
    /// </summary>
    static MesLot? ExpectedLot(string lot, MesLot row, Dictionary<string, LedgerRow> finished, Dictionary<string, List<LedgerRow>> started, HashSet<long> refused, IReadOnlyList<LedgerRow> ledger, RouteAfter route)
    {
        if (finished.TryGetValue(lot, out var end))
            return end.Good == 0 ? row with { Status = "closed", StepNo = route.Step, Qty = 0, ClosedAt = end.FactoryTs }
                : route.NextStep is { } next ? row with { Status = "wait", StepNo = next, Qty = end.Good, ClosedAt = null }
                : row with { Status = "done", StepNo = route.Step, Qty = end.Good, ClosedAt = end.FactoryTs };
        if (started.ContainsKey(lot)) return row with { Status = "running", StepNo = route.Step, Qty = row.InitialQty, ClosedAt = null };
        return ledger.Any(l => l.Lot == lot && l.Kind == "refused" && refused.Contains(l.Seq))
            ? row with { Status = "wait", StepNo = route.Step, Qty = row.InitialQty, ClosedAt = null } : null;
    }

    static string Show(MesLot l) => $"{l.Status}, 공정 {l.StepNo}, 수량 {l.Qty}, 종료 {(l.ClosedAt is { } at ? at : "없음")}";
}
