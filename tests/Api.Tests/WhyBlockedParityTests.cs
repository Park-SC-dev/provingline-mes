using System.Text;
using Dapper;
using Db.Tests;
using Npgsql;
using Plant.Mes.TrackIn;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>
/// ui.why_blocked (SQL) and TrackInEvaluator (C#) are two copies of the twelve conditions of the Track-in rule set. This test makes them answer the same
/// 1,000 random Track-ins over the real line 1 seed and requires the same set of failed conditions: the codes in FailedMask equal the codes with ok = false.
/// A NULL ok (does not apply, or cannot be judged) is not a failure; the states where the evaluator answers CHECK_FAILED are ones where SQL answers ok or NULL.
/// Every state is built inside a transaction and rolled back. The conditions are also dropped one at a time in scripts/mutation-check.py (ti-drop-*), so this test is seen to fail.
/// </summary>
public class WhyBlockedParityTests
{
    const int Seed = 20261108;
    const int Count = 1000;

    sealed record Row(short RankNo, string Code, bool? Ok, string? Detail);

    static string RepoFile(params string[] parts)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = Path.Combine([d.FullName, .. parts]);
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException(Path.Combine(parts));
    }

    [Fact]
    public async Task Ti_WhyBlockedMatchesEvaluator()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync(File.ReadAllText(RepoFile("db", "seed", "line1.sql")));
        await c.ExecuteAsync("DELETE FROM eqp.pm_schedules"); // the states place their own PM
        await c.ExecuteAsync(RandomTrackInStates.HelperSql);

        var failed = Codes();
        var passed = Codes();
        var skipped = Codes(); // ok IS NULL: does not apply or cannot be judged
        int newLots = 0, noLot = 0, noLink = 0, toolPass = 0, toolFail = 0, bomNewTrayFail = 0, checkFailed = 0, allow = 0, existing = 0, noLinkExisting = 0, toolPassExisting = 0, toolFailExisting = 0;
        var byOp = new SortedDictionary<int, int>();
        var n = 0;

        foreach (var state in RandomTrackInStates.Generate(Seed, Count))
        {
            var r = state.Request;
            var label = $"state {n++}: {r.LotCode} op {r.OpId} on {r.EquipmentCode} at {r.FactoryTs}";
            await using var tx = await c.BeginTransactionAsync(ct);
            try
            {
                try { await c.ExecuteAsync(state.SetupSql, transaction: tx); }
                catch (PostgresException e) { Assert.Fail($"{label}: the setup SQL failed: {e.MessageText}\n{state.SetupSql}"); }

                // the random requests carry no recipe (M0 bodies), served as an M0 host serves them: the recipe is outside the twelve this test compares
                var inputs = await TrackInInputCollector.CollectAsync(c, tx, r, ct) with { AcceptUnreportedRecipe = true };
                var verdict = TrackInEvaluator.Evaluate(inputs);
                var csFailed = TrackInEvaluator.Ranked.Where(code => (verdict.FailedMask & TrackInEvaluator.Bit(code)) != 0).ToHashSet();

                var lotExists = await c.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM wip.lots WHERE lot_code = @code)", new { code = r.LotCode }, tx);
                var newLot = !lotExists && NewLots.MakesLot(r.OpId);
                // p_inputs: NULL exactly when the request declared none; otherwise only the codes that name a unit.
                long[]? known = r.InputCodes is null ? null
                    : (await c.QueryAsync<long>("SELECT unit_id FROM wip.units WHERE unit_code = ANY (@codes)", new { codes = r.InputCodes.ToArray() }, tx)).ToArray();
                var rows = (await c.QueryAsync<Row>(
                    "SELECT rank_no AS RankNo, code AS Code, ok AS Ok, detail AS Detail FROM ui.why_blocked(@lot::text, @at::bigint, @eq::text, @inputs::bigint[], @op::smallint, @carrier::text)",
                    new { lot = newLot ? null : r.LotCode, at = r.FactoryTs, eq = r.EquipmentCode, inputs = known, op = (short)r.OpId, carrier = r.CarrierCode }, tx)).ToList();

                string Explain() => $"{label}\nsetup:\n{state.SetupSql}\nrequest: {r}\nC# reasons: {string.Join(", ", verdict.Reasons.Select(x => $"{x.Code}({x.Observed})"))}\nSQL: " +
                                    string.Join(" | ", rows.Select(x => $"{x.Code}={x.Ok?.ToString() ?? "null"} [{x.Detail}]"));

                if (!lotExists && !newLot)
                {
                    // An unknown lot at an operation that makes none: both sides say NO_LOT and judge nothing else (the twelve conditions have nothing to look at).
                    Assert.True(verdict.PrimaryCode == ReasonCodes.NoLot && verdict.FailedMask == 0, "C# should answer NO_LOT with no condition bit.\n" + Explain());
                    Assert.True(rows.Count == 1 && rows[0].Code == ReasonCodes.NoLot, "SQL should answer NO_LOT alone.\n" + Explain());
                    noLot++;
                    continue;
                }

                Assert.True(rows.Count == 12, "why_blocked should return 12 rows.\n" + Explain());
                Assert.Equal(TrackInEvaluator.Ranked, rows.Select(x => x.Code));
                var sqlFailed = rows.Where(x => x.Ok == false).Select(x => x.Code).ToHashSet();
                Assert.True(sqlFailed.SetEquals(csFailed), $"C# {{{string.Join(",", csFailed)}}} != SQL {{{string.Join(",", sqlFailed)}}}\n" + Explain());

                foreach (var row in rows)
                {
                    if (row.Ok == false) failed[row.Code]++;
                    else if (row.Ok == true) passed[row.Code]++;
                    else skipped[row.Code]++;
                }
                if (newLot) { newLots++; byOp[r.OpId] = byOp.GetValueOrDefault(r.OpId) + 1; } else existing++;
                if (verdict.Allow) allow++;
                if (verdict.Reasons.Any(x => x.Code == ReasonCodes.CheckFailed)) checkFailed++;
                // TOOL_LIMIT of a new coil lot (P07, the J33 branch of ui.why_blocked) is counted apart from existing coil lots.
                var tool = rows[9];
                var isNewP07 = newLot && r.OpId == 7;
                if (tool.Detail?.Contains("연결 없음") == true) { if (isNewP07) noLink++; else noLinkExisting++; }
                else if (tool.Ok == true && tool.Detail?.Contains("한도") == true) { if (isNewP07) toolPass++; else toolPassExisting++; }
                else if (tool.Ok == false) { if (isNewP07) toolFail++; else toolFailExisting++; }
                if (newLot && r.OpId == 8 && rows[6].Ok == false) bomNewTrayFail++;
            }
            finally
            {
                await tx.RollbackAsync(ct);
            }
        }

        // The states must exercise every condition both ways, or the equality above proves little (J15).
        var report = new StringBuilder();
        report.AppendLine($"seed {Seed}, {Count} states: {existing} existing lots, {newLots} new-lot Track-ins (by operation: {string.Join(", ", byOp.Select(kv => $"P{kv.Key:00}={kv.Value}"))}), {noLot} NO_LOT (unknown lot at an operation that makes none)");
        report.AppendLine($"allowed by C#: {allow}; with a CHECK_FAILED reason (not judgeable, no bit): {checkFailed}");
        report.AppendLine("condition | fails | passes | not applicable");
        foreach (var code in TrackInEvaluator.Ranked) report.AppendLine($"{code} | {failed[code]} | {passed[code]} | {skipped[code]}");
        report.AppendLine($"TOOL_LIMIT new P07 lots: fails {toolFail}, passes with a link {toolPass}, no control plan link {noLink}; existing coil lots: {toolFailExisting}/{toolPassExisting}/{noLinkExisting}; P08 new tray with BOM_MISMATCH: {bomNewTrayFail}");
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "why-blocked-parity-coverage.txt"), report.ToString());
        TestContext.Current.SendDiagnosticMessage(report.ToString());

        foreach (var code in TrackInEvaluator.Ranked)
        {
            Assert.True(failed[code] >= 5, $"{code} fails in only {failed[code]} states\n{report}");
            Assert.True(passed[code] >= 5, $"{code} passes in only {passed[code]} states\n{report}");
        }
        Assert.True(newLots >= 200, $"new-lot Track-ins: {newLots}\n{report}");
        Assert.True(byOp.Count == 4 && byOp.Values.All(v => v >= 20), $"new-lot operations: {string.Join(", ", byOp)}\n{report}");
        Assert.True(noLot >= 10, $"NO_LOT states: {noLot}\n{report}");
        Assert.True(toolFail >= 5 && toolPass >= 5 && noLink >= 5, $"new-lot P07 TOOL_LIMIT coverage (fail {toolFail}, pass {toolPass}, no link {noLink})\n{report}");
        Assert.True(bomNewTrayFail >= 5, $"P08 BOM_MISMATCH coverage\n{report}");
        Assert.True(allow >= 20, $"too few allowed states ({allow}): everything fails, so one failure can hide another\n{report}");
    }

    static Dictionary<string, int> Codes() => TrackInEvaluator.Ranked.ToDictionary(code => code, _ => 0);
}
