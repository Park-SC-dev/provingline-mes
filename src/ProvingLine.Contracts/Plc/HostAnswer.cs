using System.Text.Json;
using ProvingLine.Contracts;

namespace ProvingLine.Contracts.Plc;

/// <summary>
/// What the equipment is told about a Track-in or a crane's move request. A revoked ALLOW is a refusal (recovery-matrix section 3: "설비는 거부로 처리합니다").
/// Limits are the spec rows the machine judges each cell with, one per cell slot (J19); SortOut the tray positions P23 takes out; RetryAfterS the factory
/// seconds still to wait after MIN_TIME (J36); DestLocation and DestCarrierCode the place and the tray MCS chose for a crane (J20, J21). Each is written only into
/// a map that has its area. The lists compare by reference in the record's equality: compare them item by item (HostAnswer.Read gives the limits in slot order).
/// </summary>
public readonly record struct TrackInAnswer(bool Allow, ushort RecipeNo, ushort RejectCode)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public IReadOnlyList<SpecLimit>? Limits { get; init; }
    public IReadOnlyList<int>? SortOut { get; init; }
    public long? RetryAfterS { get; init; }
    public string? DestLocation { get; init; }
    public string? DestCarrierCode { get; init; }

    /// <summary>
    /// The fields of a TrackInResponse and a MoveResponse together: both answer the TrackInReq bit. Limit is the one spec row of an answer stored before Task 2
    /// (mes response_json replayed by the Gateway): it is the slot-0 row when there is no Limits list.
    /// </summary>
    sealed record Response(string? TxnId, string? Decision, IReadOnlyList<Reason>? Reasons, int? RecipeNo, bool? Revoked, IReadOnlyList<SpecLimit>? Limits,
        IReadOnlyList<int>? SortOut, long? RetryAfterS, string? CarrierCode, string? ToLocation, SpecLimit? Limit = null);

    public static TrackInAnswer FromResponse(string json)
    {
        var r = JsonSerializer.Deserialize<Response>(json, Json) ?? throw new JsonException("빈 응답입니다");
        if (r.Revoked == true) return new(false, 0, HostAnswer.RevokedCode);
        return r.Decision == HandshakeDecision.Allow
            ? new(true, (ushort)(r.RecipeNo ?? 0), 0) { Limits = r.Limits ?? (r.Limit is { } one ? [one] : null), SortOut = r.SortOut, DestLocation = r.ToLocation, DestCarrierCode = r.CarrierCode }
            : new(false, 0, HostAnswer.RejectNumber(r.Reasons?.FirstOrDefault()?.Code)) { RetryAfterS = r.RetryAfterS };
    }
}

/// <summary>An answer that cannot be put into this machine's words as it is. Nothing was written. The Gateway logs it and leaves the request unanswered; it is not a crash.</summary>
public sealed class HostAnswerRefusedException(string message) : InvalidOperationException(message);

/// <summary>Host writes, in the order docs/plc-map.md section 5 fixes. Everything goes through a PlcView with Writer.Host, so writing an equipment address throws.</summary>
public static class HostAnswer
{
    public const ushort RevokedCode = 7, UnknownCode = 99;

    /// <summary>
    /// The PLC number of every refusal code (docs/plc-map.md section 3, J36). Text codes stay in the ledger; the PLC word carries a number. The M0 numbers keep their
    /// places (1~6, 7 revoked); the twelve conditions of A1 are 10 + their display rank, so STEP_MISMATCH and HOLD, which M0 numbered, are 1 and 3 and 11, 12 are unused;
    /// RECIPE_MISMATCH, outside the twelve, took the next free number after them, 23;
    /// the Start and Track-out refusals are in the 30s, the move and report refusals in the 40s. Only a Track-in or move answer reaches the PLC; the others are numbered
    /// so that every code has a place when one does. Every_reject_code_has_a_number checks each code of ReasonCodes has its own number here.
    /// </summary>
    public static IReadOnlyDictionary<string, ushort> Numbers { get; } = new Dictionary<string, ushort>(StringComparer.Ordinal)
    {
        // M0
        [ReasonCodes.StepMismatch] = 1,
        [ReasonCodes.AlreadyRunning] = 2,
        [ReasonCodes.Hold] = 3,
        [ReasonCodes.EquipmentState] = 4,
        [ReasonCodes.NoLot] = 5,
        [ReasonCodes.TxnConflict] = 6,
        // outside the twelve
        [ReasonCodes.CheckFailed] = 8,
        [ReasonCodes.LotClosed] = 9,
        // A1 display rank 3..12
        [ReasonCodes.EqpHold] = 13,
        [ReasonCodes.MaxTime] = 14,
        [ReasonCodes.NotQualified] = 15,
        [ReasonCodes.NoRecipe] = 16,
        [ReasonCodes.BomMismatch] = 17,
        [ReasonCodes.CarrierInvalid] = 18,
        [ReasonCodes.QtyMismatch] = 19,
        [ReasonCodes.ToolLimit] = 20,
        [ReasonCodes.PmDue] = 21,
        [ReasonCodes.MinTime] = 22,
        // outside the twelve, after them: the next free number
        [ReasonCodes.RecipeMismatch] = 23,
        // Start and Track-out
        [ReasonCodes.NoGrantedRun] = 31,
        [ReasonCodes.NoActiveRun] = 32,
        [ReasonCodes.TimeOrder] = 33,
        [ReasonCodes.JudgeMismatch] = 34,
        // moves and equipment reports
        [ReasonCodes.NoDestination] = 41,
        [ReasonCodes.OutOfZone] = 42,
        [ReasonCodes.NoActiveJob] = 43,
        [ReasonCodes.LocationMismatch] = 44,
        [ReasonCodes.NothingOpen] = 45,
        [ReasonCodes.ToolInvalid] = 46,
        // WMS (TI-4): Track-in refusals over the material the line declared.
        [ReasonCodes.MaterialNotReleased] = 51,
        [ReasonCodes.MaterialExpired] = 52,
        [ReasonCodes.FefoViolation] = 53,
    };

    /// <summary>The number of a refusal code; 99 only for a code this table does not know.</summary>
    public static ushort RejectNumber(string? code) => code is not null && Numbers.TryGetValue(code, out var n) ? n : UnknownCode;

    /// <summary>
    /// Answer words (address order: recipe, result, reject number, limit slots, wait, sort-out mask, destination), then seq echo, checksum, TrackInNg, TrackInAck last.
    /// Ack means the answer is complete. Ng is written either way: an Ng left up by an interrupted lowering would turn this allow into a refusal.
    /// Every word is worked out before the first is written, so an answer the map cannot hold (a limit off the tag's steps, more rows than limit slots, two rows
    /// for one cell slot, a sort-out position past the tray) writes nothing and raises no Ack. A map without the area (crane, the stacker-only map) ignores the field.
    /// </summary>
    public static void Write(PlcView host, PlcMap map, long seq, TrackInAnswer answer)
    {
        var words = new ushort[map.HostPayloadLength];
        var writes = new List<(int At, ushort[] Values)>();
        void Put(string name, ushort[] values)
        {
            var at = map.Word(name).Address;
            values.CopyTo(words, at - map.HostWords.Start);
            writes.Add((at, values));
        }
        foreach (var e in map.HostDataEntries) Put(e.Name, Value(map, e, answer));
        Put("HostSeqEcho", [(ushort)(seq >> 16), (ushort)seq]);

        foreach (var (at, values) in writes) host.SetWords(at, values);
        host.SetWords(map.HostChecksumAddress, new[] { PlcMap.Checksum(words) });
        host.SetBit(map.Bit("TrackInNg").Address, !answer.Allow);
        host.SetBit(map.Bit("TrackInAck").Address, true);
    }

    static ushort[] Value(PlcMap map, PlcEntry e, TrackInAnswer a) => e.Name switch
    {
        "RecipeNo" => [a.RecipeNo],
        "HostResultCode" => [a.Allow ? PlcMap.HostResultAllow : PlcMap.HostResultReject],
        "HostRejectCode" => [a.Allow ? (ushort)0 : a.RejectCode],
        "Limits" => Limits(map, e, a.Allow ? a.Limits : null),
        "RetryAfterS" => U32(!a.Allow && a.RetryAfterS is { } s && s > 0 ? (uint)Math.Min(s, uint.MaxValue) : 0u),
        "SortOutMask" => U32(SortOutMask(map, a.Allow ? a.SortOut : null)),
        "DestLocation" => AsciiWords.Encode(a.Allow ? a.DestLocation ?? "" : "", e.Length),
        "DestCarrierCode" => AsciiWords.Encode(a.Allow ? a.DestCarrierCode ?? "" : "", e.Length),
        _ => throw new InvalidOperationException($"{map.Name}.{e.Name}: 호스트가 쓸 값을 모르는 칸입니다."),
    };

    /// <summary>
    /// The limit slots, slot order from the first: SpecLimitId, Slot, Lsl, Usl; an empty slot is row 0 with both limits "none". Each row's limits go in the scale of
    /// its own characteristic (LimitEntry).
    /// </summary>
    static ushort[] Limits(PlcMap map, PlcEntry e, IReadOnlyList<SpecLimit>? limits)
    {
        var rows = (limits ?? []).OrderBy(l => l.Slot).ToList();
        if (rows.Count > e.Count)
            throw new HostAnswerRefusedException($"{map.Name}: 규격 행 {rows.Count}개를 받았지만 응답의 규격 칸은 {e.Count}칸입니다(행 {string.Join(", ", rows.Select(l => l.SpecLimitId))}).");
        if (rows.FirstOrDefault(l => l.Slot < 0 || l.Slot > PlcMap.MaxCellExtras) is { } off)
            throw new HostAnswerRefusedException($"{map.Name}: 규격 행 {off.SpecLimitId} 의 슬롯 {off.Slot} 은 셀 슬롯 0~{PlcMap.MaxCellExtras} 밖입니다.");
        if (rows.GroupBy(l => l.Slot).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new HostAnswerRefusedException($"{map.Name}: 셀 슬롯 {twice.Key} 에 규격 행이 둘 이상입니다(행 {string.Join(", ", twice.Select(l => l.SpecLimitId))}). 설비는 슬롯마다 한 행으로 판정합니다.");
        var words = new ushort[e.Length];
        for (var k = 0; k < e.Count; k++)
        {
            var l = k < rows.Count ? rows[k] : null;
            ushort[] slot = [.. U32(l is null ? 0u : checked((uint)l.SpecLimitId)), (ushort)(l?.Slot ?? 0), .. Limit(map, l, l?.Lsl), .. Limit(map, l, l?.Usl)];
            slot.CopyTo(words, k * e.ElementLength);
        }
        return words;
    }

    /// <summary>Bit p − 1 for each position P23 takes out of the tray. Positions are 1..24 (a tray, NewLots.TrayCells).</summary>
    static uint SortOutMask(PlcMap map, IReadOnlyList<int>? positions)
    {
        uint mask = 0;
        foreach (var p in positions ?? [])
        {
            if (p < 1 || p > NewLots.TrayCells) throw new HostAnswerRefusedException($"{map.Name}: 골라낼 자리 {p} 는 트레이 자리 1~{NewLots.TrayCells} 밖입니다.");
            mask |= 1u << (p - 1);
        }
        return mask;
    }

    /// <summary>A limit in the machine's tag unit. It must sit exactly on a step of the tag: otherwise the machine and MES would judge the cells next to it differently (J19, J36).</summary>
    static ushort[] Limit(PlcMap map, SpecLimit? limit, double? value)
    {
        if (limit is null || value is not { } v) return U32(unchecked((uint)PlcUnits.NoInt32));
        var entry = map.LimitEntry(limit.Characteristic);
        var raw = PlcUnits.ToRaw(v, entry);
        if (PlcUnits.ToCanonical(raw, entry) != v)
            throw new HostAnswerRefusedException($"{map.Name}: 규격 행 {limit.SpecLimitId} 의 {limit.Characteristic} 한계 {v} 가 태그 배율 ×{entry.Scale} {entry.Unit} 에 정확히 들어가지 않습니다. 설비와 MES의 판정이 갈립니다.");
        return U32(unchecked((uint)(int)raw));
    }

    static ushort[] U32(uint v) => [(ushort)(v >> 16), (ushort)v];

    /// <summary>
    /// The answer as the equipment reads it from the host words (the bits are not words: CanStart reads those). op is the operation the machine asked for: each limit
    /// slot's Slot word names the cell slot, PlcUnits.CellSlotCharacteristic(op, slot) its characteristic, and the limits come back in that characteristic's canonical
    /// unit, in slot order. No row, no positions: null. A Slot word outside 0..4 names no cell slot: the row keeps that slot and no characteristic (read in the map's
    /// default scale) and the equipment judges it as a row on an empty slot, NG (LineMachine.Judge), instead of throwing.
    /// </summary>
    public static TrackInAnswer Read(PlcMap map, ReadOnlySpan<ushort> words, int op)
    {
        var allow = W(map, words, "HostResultCode") == PlcMap.HostResultAllow;
        return new TrackInAnswer(allow, W(map, words, "RecipeNo"), W(map, words, "HostRejectCode"))
        {
            Limits = ReadLimits(map, words, op),
            SortOut = map.Has("SortOutMask") && U(map, words, "SortOutMask") is var mask and not 0
                ? [.. Enumerable.Range(1, 32).Where(p => (mask & (1u << (p - 1))) != 0)] : null,
            RetryAfterS = U(map, words, "RetryAfterS") is var s and > 0 ? s : null,
            DestLocation = T(map, words, "DestLocation"),
            DestCarrierCode = T(map, words, "DestCarrierCode"),
        };
    }

    static List<SpecLimit>? ReadLimits(PlcMap map, ReadOnlySpan<ushort> words, int op)
    {
        if (!map.Has("Limits")) return null;
        var e = map.Word("Limits");
        List<SpecLimit> list = [];
        for (var k = 0; k < e.Count; k++)
        {
            var at = e.Address + k * e.ElementLength;
            var id = ((uint)words[at] << 16) | words[at + 1];
            if (id == 0) continue;
            var slot = words[at + 2];
            var characteristic = PlcUnits.CellSlotCharacteristic(op, slot);
            var entry = map.LimitEntry(characteristic);
            var (lsl, usl) = ((int)(((uint)words[at + 3] << 16) | words[at + 4]), (int)(((uint)words[at + 5] << 16) | words[at + 6]));
            double? L(int raw) => raw == PlcUnits.NoInt32 ? null : PlcUnits.ToCanonical(raw, entry);
            list.Add(new SpecLimit((int)id, characteristic ?? "", L(lsl), L(usl), slot));
        }
        return list.Count == 0 ? null : list;
    }

    static ushort W(PlcMap map, ReadOnlySpan<ushort> words, string name) => map.Has(name) ? words[map.Word(name).Address] : (ushort)0;

    static uint U(PlcMap map, ReadOnlySpan<ushort> words, string name) =>
        map.Has(name) ? ((uint)words[map.Word(name).Address] << 16) | words[map.Word(name).Address + 1] : 0;

    static string? T(PlcMap map, ReadOnlySpan<ushort> words, string name) =>
        map.Has(name) && AsciiWords.Decode(words.Slice(map.Word(name).Address, map.Word(name).Length)) is { Length: > 0 } t ? t : null;

    /// <summary>After the equipment dropped TrackInReq. Ack first, so there is never an Ack up with the Ng already gone.</summary>
    public static void Lower(PlcView host, PlcMap map)
    {
        host.SetBit(map.Bit("TrackInAck").Address, false);
        host.SetBit(map.Bit("TrackInNg").Address, false);
    }
}
