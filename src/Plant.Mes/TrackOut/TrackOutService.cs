using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Plant.Mes.TrackIn;
using Plant.Mes.Transactions;
using ProvingLine.Contracts;

namespace Plant.Mes.TrackOut;

/// <summary>
/// Track-out: in one transaction (LotRunTxn), the run's checks (the three base checks, then the operation's: TrackOutEffects.Check and CellJudge), the ledger row,
/// and for an accepted record the operation's effect, the lot's progress, the port and the equipment state (TrackOutEffects.ApplyAsync).
/// A refusal is stored and changes nothing; the Gateway quarantines it, because the equipment has already acted.
/// </summary>
public sealed class TrackOutService(NpgsqlDataSource dataSource, ILogger<TrackOutService> log, ITxnFeed live)
{
    /// <summary>Tray positions (process-units chapter 3: 1..24) and the PLC's input slots (J36).</summary>
    const int TrayPositions = NewLots.TrayCells, MaxInputs = TrackInService.MaxInputs;

    public static bool TryValidate([NotNullWhen(true)] TrackOutRequest? r, [NotNullWhen(false)] out string? error) => TxnChecks.TryValidate(r, Check, out error);

    static string? Check(TrackOutRequest r)
    {
        if (TxnChecks.Lot(r.TxnId, r.EquipmentCode, r.Seq, r.LotCode, r.OpId, r.FactoryTs) is { } bad) return bad;
        if (r.QtyGood < 0) return "qtyGood 는 0 이상이어야 합니다. 양품 수량을 넣으세요.";
        if (r.QtyBad < 0) return "qtyBad 는 0 이상이어야 합니다. 불량 수량을 넣으세요.";
        if (r.QtyAbort < 0) return "qtyAbort 는 0 이상이어야 합니다. 중단 수량을 넣거나 칸을 빼세요.";
        return ValidateM1(r);
    }

    /// <summary>The operation-specific fields: their form, and what the operation the request names needs. A request for another operation than the run's is STEP_MISMATCH anyway.</summary>
    static string? ValidateM1(TrackOutRequest r)
    {
        static bool HasNull<T>(IReadOnlyList<T>? list) where T : class => list?.Any(x => x is null) == true;
        foreach (var (list, hasNull) in new[] { ("cells", HasNull(r.Cells)), ("inputs", HasNull(r.Inputs)), ("coilSwitches", HasNull(r.CoilSwitches)), ("summary", HasNull(r.Summary)) })
            if (hasNull) return $"{list} 목록에 빈 항목(null)이 있습니다. 항목을 채우거나 목록에서 빼세요.";
        // Codes inside list items are required (JSON can still leave them null); the two single codes are optional. None may hold blanks or control characters.
        List<(string Name, string? Value)> required =
        [
            .. (r.Cells ?? []).Select((x, n) => ($"cells[{n}].result", (string?)x.Result)),
            .. (r.Inputs ?? []).Select((x, n) => ($"inputs[{n}].unitCode", (string?)x.UnitCode)),
            .. (r.CoilSwitches ?? []).Select((x, n) => ($"coilSwitches[{n}].pole", (string?)x.Pole)),
            .. (r.Summary ?? []).Select((x, n) => ($"summary[{n}].characteristic", (string?)x.Characteristic)),
        ];
        if (required.FirstOrDefault(x => x.Value is null) is ({ } missing, null)) return $"{missing} 가 비어 있습니다. 값을 넣으세요.";
        if (TxnChecks.Codes(required.Append(("toolCode", r.ToolCode)).Append(("toEquipmentCode", r.ToEquipmentCode))) is { } badCode) return badCode;
        if (r.FirstUnitNo is <= 0) return "firstUnitNo 는 1 이상이어야 합니다. 설비가 발급한 첫 번호를 넣으세요.";

        if (r.Cells is { } cells)
        {
            if (cells.Count > TrayPositions) return $"cells 는 트레이 자리 수({TrayPositions})까지입니다. 받은 개수: {cells.Count}";
            for (var n = 0; n < cells.Count; n++)
            {
                var x = cells[n];
                if (x.Pos is < 1 or > TrayPositions) return $"cells[{n}].pos 는 1~{TrayPositions} 사이 트레이 자리 번호여야 합니다. 받은 값: {x.Pos}";
                if (x.Result is not (CellJudge.Ok or CellJudge.Ng)) return $"cells[{n}].result 는 'OK' 또는 'NG' 여야 합니다. 받은 값: '{x.Result}'";
                foreach (var (field, v) in new[] { ("valueNum", x.ValueNum), ("extra1", x.Extra1), ("extra2", x.Extra2), ("extra3", x.Extra3), ("extra4", x.Extra4) })
                    if (v is { } d && !double.IsFinite(d)) return $"cells[{n}].{field} 는 유한한 숫자여야 합니다(NaN, 무한대 불가).";
            }
            if (cells.GroupBy(x => x.Pos).FirstOrDefault(g => g.Count() > 1) is { } twice) return $"cells 에 pos {twice.Key} 가 두 번 있습니다. 자리마다 측정값은 하나입니다.";
        }
        if (r.Inputs is { } inputs)
        {
            if (inputs.Count > MaxInputs) return $"inputs 는 {MaxInputs}개까지입니다. 받은 개수: {inputs.Count}";
            for (var n = 0; n < inputs.Count; n++)
                if (!(inputs[n].Qty > 0) || !double.IsFinite(inputs[n].Qty)) return $"inputs[{n}].qty 는 0보다 큰 유한한 수량이어야 합니다. 받은 값: {inputs[n].Qty.ToString(CultureInfo.InvariantCulture)}";
            if (inputs.GroupBy(x => x.UnitCode).FirstOrDefault(g => g.Count() > 1) is { } twice) return $"inputs 에 unitCode '{twice.Key}' 가 두 번 있습니다. 투입 물건마다 한 줄로 합치세요.";
        }
        if (r.CoilSwitches is { } switches)
        {
            for (var n = 0; n < switches.Count; n++)
            {
                var x = switches[n];
                if (x.Pole is not ("C" or "A")) return $"coilSwitches[{n}].pole 은 'C' 또는 'A' 여야 합니다. 받은 값: '{x.Pole}'";
                if (x.Pos is < 1 or > TrayPositions) return $"coilSwitches[{n}].pos 는 1~{TrayPositions} 사이 트레이 자리 번호여야 합니다. 받은 값: {x.Pos}";
                // 0 = the switch falls on the stack boundary: the stack at pos is wholly from the second coil. 40 would mean no switch in this stack at all.
                if (x.SheetsFromFirst is < 0 or >= TrackOutUnits.SheetsPerStack)
                    return $"coilSwitches[{n}].sheetsFromFirst 는 0~{TrackOutUnits.SheetsPerStack - 1} 이어야 합니다(0 = 스택 경계에서 교체, 그 스택은 전부 두 번째 코일). 받은 값: {x.SheetsFromFirst}";
            }
            if (switches.GroupBy(x => x.Pole).FirstOrDefault(g => g.Count() > 1) is { } twice) return $"coilSwitches 에 극 {twice.Key} 가 두 번 있습니다. 트레이 하나에 극마다 교체는 한 번입니다.";
        }
        if (r.Summary?.FirstOrDefault(x => !double.IsFinite(x.Value)) is { } inf) return $"summary 의 {inf.Characteristic} 값은 유한한 숫자여야 합니다.";
        if (r.Summary?.GroupBy(x => x.Characteristic).FirstOrDefault(g => g.Count() > 1) is { } twiceSummary)
            return $"summary 에 {twiceSummary.Key} 가 두 번 있습니다. 실행마다 특성 하나에 값은 하나입니다.";

        // What belongs to which operation (process-units chapters 3 and 4). An empty list counts as absent (a PLC record with nothing in that area).
        var op = r.OpId;
        var tray = op is >= Op.TrayFirst and <= Op.TrayLast;
        if (r.Cells is { Count: > 0 } && op is < Op.Stacking or > Op.TrayLast - 1) return "cells 는 트레이 공정(P08~P23)의 셀별 측정값입니다. 이 공정에서는 빼세요.";
        if (r.CoilSwitches is { Count: > 0 } && op != Op.Stacking) return "coilSwitches 는 스태킹(P08)의 코일 교체 자리입니다. 이 공정에서는 빼세요.";
        if (r.Inputs is { Count: > 0 } && op is not (Op.Mixing or Op.Coating)) return "inputs 는 투입량을 BOM이 정하지 않는 공정(P01, P03)의 투입량입니다. 이 공정에서는 빼세요.";
        if (r.ToEquipmentCode is not null && op != Op.Mixing) return "toEquipmentCode 는 믹서(P01)가 슬러리를 보낸 탱크입니다. 이 공정에서는 빼세요.";
        if (r.FirstUnitNo is not null && op is not (Op.Slitting or Op.Stacking or Op.Packaging)) return "firstUnitNo 는 물건을 만드는 공정(P05 자롤, P08 스택, P11 셀)의 첫 번호입니다. 이 공정에서는 빼세요.";
        if (tray && r.QtyAbort != 0) return "qtyAbort 는 트레이 공정(P08~P24)에서 0이어야 합니다. 셀 단위 중단은 M3 복구 거래입니다.";
        if (op is Op.Mixing or Op.Coating && r.Inputs is not { Count: > 0 }) return "inputs 가 필요합니다. 이 공정(P01, P03)은 Track-in 이 선언한 투입 물건마다 쓴 양을 보냅니다.";
        if (op == Op.Mixing && r.ToEquipmentCode is null) return "toEquipmentCode 가 필요합니다. 믹서가 슬러리를 보낸 탱크 설비 코드를 넣으세요.";
        if (op == Op.Notching && r.ToolCode is null) return "toolCode 가 필요합니다. 노칭(P07) Track-out 에는 사용한 금형 코드를 넣으세요(INV-R5).";
        // P08 always names its stacks (a quantity-only stacking Track-out would leave the tray without bindings (INV-Q3).
        if (op is Op.Slitting or Op.Stacking or Op.Packaging && r.FirstUnitNo is null) return "firstUnitNo 가 필요합니다. 설비가 발급한 첫 번호(P05 자롤, P08 스택, P11 셀)를 넣으세요.";
        // The codes must keep their width (process-units chapter 7): SLIT-극-6자리, STACK-7자리, CELL-8자리.
        var (lastNo, width) = op switch { 5 => (r.FirstUnitNo + TrackOutUnits.SlitLanes - 1, 999_999L), 8 => (r.FirstUnitNo + TrayPositions - 1, 9_999_999L), _ => (r.FirstUnitNo + TrayPositions - 1, 99_999_999L) };
        if (lastNo > width) return $"firstUnitNo 가 너무 큽니다. 이 공정의 번호는 {width} 까지이고 마지막 번호는 {lastNo} 가 됩니다.";
        return null;
    }

    /// <summary>Every field, one per line; an absent field or list is a NUL, which TryValidate keeps out of every code, so absent and empty never hash alike.</summary>
    public static byte[] RequestHash(TrackOutRequest r)
    {
        static string F(string? v) => v ?? "\0";
        static string D(double? v) => v is { } d ? d.ToString("R", CultureInfo.InvariantCulture) : "\0";
        static string L<T>(IReadOnlyList<T>? list, Func<T, string> line) => list is null ? "\0" : $"{list.Count}\n{string.Join('\n', list.Select(line))}";
        return SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            TxnKinds.TrackOut, r.TxnId, r.EquipmentCode, r.Seq.ToString(CultureInfo.InvariantCulture), r.LotCode, r.OpId.ToString(CultureInfo.InvariantCulture),
            r.QtyGood.ToString(CultureInfo.InvariantCulture), r.QtyBad.ToString(CultureInfo.InvariantCulture), r.FactoryTs.ToString(CultureInfo.InvariantCulture),
            r.QtyAbort.ToString(CultureInfo.InvariantCulture), F(r.ToolCode), r.FirstUnitNo?.ToString(CultureInfo.InvariantCulture) ?? "\0",
            // Extra3 and Extra4 follow only when either is there, so a reading without them hashes as it did before they existed
            L(r.Cells, c => $"{c.Pos}|{c.Result}|{D(c.ValueNum)}|{D(c.Extra1)}|{D(c.Extra2)}" + (c.Extra3 is null && c.Extra4 is null ? "" : $"|{D(c.Extra3)}|{D(c.Extra4)}")),
            L(r.Inputs, i => $"{i.UnitCode}|{D(i.Qty)}"),
            L(r.CoilSwitches, s => $"{s.Pole}|{s.Pos}|{s.SheetsFromFirst}"),
            F(r.ToEquipmentCode),
            L(r.Summary, s => $"{s.Characteristic}|{D(s.Value)}"))));
    }

    public async Task<TxnOutcome> ExecuteAsync(TrackOutRequest? request, CancellationToken ct)
    {
        if (!TryValidate(request, out var bad)) return new TxnOutcome.Invalid(bad);
        var r = request;
        TrackOutFacts? facts = null; // what this attempt judged with, written with by the same attempt (a retry reads them again)
        var work = new LotRunWork(TxnKinds.TrackOut, r.TxnId, r.EquipmentCode, r.Seq, r.LotCode, r.FactoryTs, RequestHash(r),
            async (conn, tx, lot, run, last) =>
            {
                facts = null;
                var reasons = Evaluate(r, lot, run, last);
                // The operation's own checks judge the run's operation; a request for another one is already STEP_MISMATCH.
                if (lot is null || run is null || run.OpId != r.OpId) return reasons;
                facts = await TrackOutEffects.LoadAsync(conn, tx, lot, run, r, ct);
                reasons.AddRange(TrackOutEffects.Check(r, run, facts));
                return reasons;
            },
            (conn, tx, lot, run, txnNo, token) => TrackOutEffects.ApplyAsync(conn, tx, lot, run, r, txnNo, facts!, token));
        return await TxnRetry.RunAsync<TxnOutcome>("track-out", r.TxnId, log, () => LotRunTxn.RunOnceAsync(dataSource, work, live, ct), message => new TxnOutcome.Unavailable(message), ct);
    }

    /// <summary>The base checks. Every independent failure is reported, as in Track-in. Observed/Expected carry codes and values, never prose; qty_abort shows only when sent.</summary>
    static List<Reason> Evaluate(TrackOutRequest r, LotRef? lot, RunRef? run, string? lastState)
    {
        var target = $"lot:{r.LotCode}";
        if (lot is null) return [new(ReasonCodes.NoLot, target, $"lot_code={r.LotCode}", "lot_registered")];
        if (run is null) return [new(ReasonCodes.NoActiveRun, target, $"run_state={lastState ?? "none"}", "run_state=A|R")];
        var reasons = new List<Reason>();
        if (run.OpId != r.OpId) reasons.Add(new(ReasonCodes.StepMismatch, target, $"op_id={r.OpId}", $"op_id={run.OpId}"));
        if (run.QtyIn != r.QtyGood + r.QtyBad + r.QtyAbort)
            reasons.Add(new(ReasonCodes.QtyMismatch, target, $"qty_good={r.QtyGood};qty_bad={r.QtyBad}" + (r.QtyAbort == 0 ? "" : $";qty_abort={r.QtyAbort}"), $"qty_in={run.QtyIn}"));
        if (r.FactoryTs < run.TrackInAt) reasons.Add(new(ReasonCodes.TimeOrder, target, $"factory_ts={r.FactoryTs}", $"factory_ts>={run.TrackInAt}"));
        return reasons;
    }
}
