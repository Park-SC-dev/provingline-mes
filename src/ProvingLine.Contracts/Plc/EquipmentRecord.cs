using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using ProvingLine.Contracts;

namespace ProvingLine.Contracts.Plc;

/// <summary>
/// One equipment record as read from the PLC words. Only translation lives here: words to fields, fields to the API contract, and back (the equipment's writer).
/// The Gateway and lockstep's DirectChannel both read with Decode and build their requests with the same methods, so the two modes send MES the same bytes (J36).
/// A value the Gateway cannot turn into a number (a step code without a number) goes out as 0 and MES refuses it; the Gateway does not judge.
/// An empty area is absent: blank text is null, a list with nothing in it is null, a first number of 0 is null (TrackOutService treats empty and absent the same).
/// Fingerprint identifies this exact record across re-reads and restarts.
/// The stacker-only map (StackerV1) keeps the base requests: its records carry a tray and a tool code, but that map never sent them, so its requests do not either (J39).
/// </summary>
public sealed record EquipmentRecord(long Seq, string LotCode, int OpId, ushort ResultCode, ushort QtyGood, ushort QtyBad, long FactoryTs, byte[] Fingerprint)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The map the record was read with; it decides which request each bit announces.</summary>
    public PlcMapKind Kind { get; init; }
    public string? CarrierCode { get; init; }
    /// <summary>The equipment's own NG reason number (head word 19). No request carries it [가정].</summary>
    public ushort RejectCode { get; init; }
    public int SlotNo { get; init; } = 1;
    public string? NewUnitCode { get; init; }
    public string? GroupCode { get; init; }
    public string? ToolCode { get; init; }
    /// <summary>
    /// The recipe the equipment holds: its version (head word 22) and RecipeChecksum.Of its parameters (word 23), on the maps that have the words
    /// (roll, batch, tray). Only a Track-in request carries them to MES (FactorySim writes them into its Track-in records only; other records leave 0). 0 is what a
    /// machine that wrote none leaves there, and MES refuses 0 and 0 at an operation with a recipe.
    /// </summary>
    public ushort RecipeHeld { get; init; }
    public ushort RecipeChecksum { get; init; }
    /// <summary>The declared inputs, slot order, blank slots left out.</summary>
    public IReadOnlyList<string>? InputCodes { get; init; }
    /// <summary>What was used of each InputCodes entry, same order (P01 kg, P03), where the map has InputQty. Null when that area is empty (all 0).</summary>
    public IReadOnlyList<double>? InputQty { get; init; }
    public long? FirstUnitNo { get; init; }
    public int QtyAbort { get; init; }
    public IReadOnlyList<CoilSwitch>? CoilSwitches { get; init; }
    public string? ToEquipmentCode { get; init; }
    public string? FromLocation { get; init; }
    public string? ToLocation { get; init; }
    /// <summary>The cells in canonical units (PlcUnits), position order.</summary>
    public IReadOnlyList<CellReading>? Cells { get; init; }
    public IReadOnlyList<SummaryReading>? Summary { get; init; }
    public string? ReportCode { get; init; }
    public double? FirstArticleBurrUm { get; init; }

    /// <summary>A record to write: nothing in it yet but the head. Fingerprint is filled in by Decode only.</summary>
    public static EquipmentRecord New(long seq, string lotCode, int opId, ushort resultCode, long factoryTs) => new(seq, lotCode, opId, resultCode, 0, 0, factoryTs, []);

    /// <summary>An equipment report (ResultCode 4~8) on a map that has them.</summary>
    public bool IsReport => Kind != PlcMapKind.StackerV1 && PlcMap.ReportKindOf(ResultCode) is not null;

    // ───────────── read ─────────────

    /// <param name="words">The whole word area, starting at address 0.</param>
    public static EquipmentRecord Decode(PlcMap map, ReadOnlySpan<ushort> words)
    {
        var range = map.EquipmentWords;
        var op = OpNumber(Text(map, words, "StepCode") ?? "");
        return new EquipmentRecord(
            map.ReadUInt32(words, "Seq"), Text(map, words, "LotCode") ?? "", op,
            Word(map, words, "ResultCode"), Word(map, words, "QtyGood"), Word(map, words, "QtyBad"), map.ReadUInt32(words, "FactoryTs"),
            SHA256.HashData(MemoryMarshal.AsBytes(words.Slice(range.Start, range.Length))))
        {
            Kind = map.Kind,
            CarrierCode = Text(map, words, "CarrierCode"),
            RejectCode = Word(map, words, "RejectCode"),
            SlotNo = map.Has("SlotNo") ? Word(map, words, "SlotNo") : 1,
            NewUnitCode = Text(map, words, "NewUnitCode"),
            GroupCode = Text(map, words, "GroupCode"),
            ToolCode = Text(map, words, "ToolCode"),
            RecipeHeld = map.Has("RecipeHeld") ? Word(map, words, "RecipeHeld") : (ushort)0,
            RecipeChecksum = map.Has("RecipeChecksum") ? Word(map, words, "RecipeChecksum") : (ushort)0,
            ToEquipmentCode = Text(map, words, "ToEquipmentCode"),
            FromLocation = Text(map, words, "FromLocation"),
            ToLocation = Text(map, words, "ToLocation"),
            ReportCode = Text(map, words, "ReportCode"),
            InputCodes = ReadInputs(map, words, out var qty),
            InputQty = qty,
            FirstUnitNo = map.Has("FirstUnitNo") && map.ReadUInt32(words, "FirstUnitNo") is var n and > 0 ? n : null,
            QtyAbort = map.Has("QtyAbort") ? Word(map, words, "QtyAbort") : 0,
            CoilSwitches = ReadSwitches(map, words),
            Cells = ReadCells(map, words, op),
            Summary = ReadSummary(map, words, op),
            FirstArticleBurrUm = map.Has("FirstArticleBurr") && Int32(words, map.Word("FirstArticleBurr").Address) is var b and not PlcUnits.NoInt32
                ? PlcUnits.ToCanonical(b, map.BurrEntry()) : null,
        };
    }

    static ushort Word(PlcMap map, ReadOnlySpan<ushort> words, string name) => words[map.Word(name).Address];

    static string? Text(PlcMap map, ReadOnlySpan<ushort> words, string name)
    {
        if (!map.Has(name)) return null;
        var e = map.Word(name);
        return AsciiWords.Decode(words.Slice(e.Address, e.Length)) is { Length: > 0 } t ? t : null;
    }

    static uint UInt32(ReadOnlySpan<ushort> words, int at) => ((uint)words[at] << 16) | words[at + 1];
    static int Int32(ReadOnlySpan<ushort> words, int at) => (int)UInt32(words, at);

    static List<string>? ReadInputs(PlcMap map, ReadOnlySpan<ushort> words, out List<double>? qty)
    {
        qty = null;
        if (!map.Has("InputCodes")) return null;
        var codes = map.Word("InputCodes");
        var hasQty = map.Has("InputQty");
        var q = hasQty ? map.Word("InputQty") : null;
        List<string> list = [];
        List<double> used = [];
        for (var i = 0; i < codes.Count; i++)
        {
            var code = AsciiWords.Decode(words.Slice(codes.Address + i * codes.ElementLength, codes.ElementLength));
            if (code.Length == 0) continue;
            list.Add(code);
            if (q is not null) used.Add(PlcUnits.ToCanonical(UInt32(words, q.Address + 2 * i), map.InputQtyEntry()));
        }
        if (list.Count == 0) return null;
        // An InputQty area with nothing in it is no quantities (a Track-in, or a Track-out that only names its inputs), not "used 0" of each.
        // A 0 next to a real quantity is what the machine wrote and goes to MES as it is.
        if (hasQty && used.Any(x => x != 0)) qty = used;
        return list;
    }

    static List<CoilSwitch>? ReadSwitches(PlcMap map, ReadOnlySpan<ushort> words)
    {
        if (!map.Has("CoilSwitches")) return null;
        var at = map.Word("CoilSwitches").Address;
        List<CoilSwitch> list = [];
        foreach (var (pole, k) in new[] { ("C", 0), ("A", 1) })
            if (words[at + 2 * k] is var pos and > 0) list.Add(new CoilSwitch(pole, pos, words[at + 2 * k + 1]));
        return list.Count == 0 ? null : list;
    }

    static List<CellReading>? ReadCells(PlcMap map, ReadOnlySpan<ushort> words, int op)
    {
        if (!map.Has("Cells")) return null;
        var cells = map.Word("Cells");
        var present = UInt32(words, map.Word("PresentMask").Address);
        var ng = UInt32(words, map.Word("ResultMask").Address);
        var value = map.CellValueEntry(op);
        var extras = Enumerable.Range(1, PlcMap.MaxCellExtras).Select(k => map.CellExtraEntry(op, k)).ToArray();
        List<CellReading> list = [];
        for (var p = 1; p <= cells.Count; p++)
        {
            if ((present & (1u << (p - 1))) == 0) continue;
            var at = cells.Address + (p - 1) * cells.ElementLength;
            var v = Int32(words, at);
            // extra k is the word at + 1 + k, in the scale of the characteristic op carries in slot k
            var x = new double?[PlcMap.MaxCellExtras];
            for (var k = 1; k <= PlcMap.MaxCellExtras; k++)
                x[k - 1] = (short)words[at + 1 + k] is var raw && raw == PlcUnits.NoInt16 ? null : PlcUnits.ToCanonical(raw, extras[k - 1]);
            list.Add(new CellReading(p, (ng & (1u << (p - 1))) != 0 ? CellResult.Ng : CellResult.Ok,
                v == PlcUnits.NoInt32 ? null : PlcUnits.ToCanonical(v, value), x[0], x[1], x[2], x[3]));
        }
        return list.Count == 0 ? null : list;
    }

    /// <summary>
    /// The Summary slots whose SummaryMask bit is 1, slot order, each under the characteristic the record's operation reports there (PlcUnits.SummarySlots). A slot
    /// with mask 0 is no value, whatever its words hold (a P11 tray without its peel sample). A slot with mask 1 that the operation names nothing for is not
    /// dropped: it goes to MES as "summary.{k}" (no characteristic has that name, three decimals), and MES refuses the Track-out (CHECK_FAILED), as it refuses an
    /// extra on an unnamed cell slot.
    /// </summary>
    static List<SummaryReading>? ReadSummary(PlcMap map, ReadOnlySpan<ushort> words, int op)
    {
        if (!map.Has("Summary")) return null;
        var mask = Word(map, words, "SummaryMask");
        List<SummaryReading> list = [];
        for (var k = 1; k <= map.Word("Summary").Count; k++)
        {
            if ((mask & (1 << (k - 1))) == 0) continue;
            var e = map.SummaryEntry(op, k);
            list.Add(new SummaryReading(PlcUnits.SummarySlotCharacteristic(op, k) ?? UnnamedSummary(k), PlcUnits.ToCanonical(Int32(words, e.Address), e)));
        }
        return list.Count == 0 ? null : list;
    }

    /// <summary>The name a Summary value on a slot its operation names nothing for goes to MES under; never a characteristic, so MES refuses it.</summary>
    public static string UnnamedSummary(int slot) => $"summary.{slot}";

    /// <summary>Step codes are P plus the operation number (data-model: op_id is the number of the P code).</summary>
    static int OpNumber(string step) =>
        step.Length > 1 && step[0] == 'P' && int.TryParse(step.AsSpan(1), out var n) ? n : 0;

    // ───────────── write ─────────────

    /// <summary>
    /// The equipment words of a record, payload then checksum (map.EquipmentWords.Length words from map.EquipmentWords.Start). Values are quantized to the field's
    /// scale (PlcUnits.ToRaw). A field the map has no area for, text longer than its area, too many list items or a value out of range is refused, never cut.
    /// </summary>
    public static ushort[] Encode(PlcMap map, EquipmentRecord r)
    {
        var w = new ushort[map.EquipmentWords.Length];
        var start = map.EquipmentWords.Start;
        void Put(string name, ReadOnlySpan<ushort> values) => values.CopyTo(w.AsSpan(map.Word(name).Address - start));
        void PutAt(int address, ReadOnlySpan<ushort> values) => values.CopyTo(w.AsSpan(address - start));
        void Text(string name, string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            Need(map, name);
            var e = map.Word(name);
            Put(name, AsciiWords.Encode(value, e.Length));
        }

        Put("Seq", U32(checked((uint)r.Seq)));
        Text("CarrierCode", r.CarrierCode);
        Text("LotCode", r.LotCode);
        Text("StepCode", r.OpId > 0 ? $"P{r.OpId:D2}" : null);
        Put("ResultCode", [r.ResultCode]);
        Put("RejectCode", [r.RejectCode]);
        Put("QtyGood", [r.QtyGood]);
        Put("QtyBad", [r.QtyBad]);
        Put("FactoryTs", U32(checked((uint)r.FactoryTs)));
        if (map.Has("RecipeHeld"))
        {
            Put("RecipeHeld", [r.RecipeHeld]);
            Put("RecipeChecksum", [r.RecipeChecksum]);
        }
        else if (r.RecipeHeld != 0 || r.RecipeChecksum != 0) Need(map, "RecipeHeld");
        if (map.Has("SlotNo")) Put("SlotNo", [checked((ushort)r.SlotNo)]);
        else if (r.SlotNo != 1) Need(map, "SlotNo");
        Text("NewUnitCode", r.NewUnitCode);
        Text("GroupCode", r.GroupCode);
        Text("ToolCode", r.ToolCode);
        Text("ToEquipmentCode", r.ToEquipmentCode);
        Text("FromLocation", r.FromLocation);
        Text("ToLocation", r.ToLocation);
        Text("ReportCode", r.ReportCode);

        if (r.InputCodes is { Count: > 0 } codes)
        {
            var e = Need(map, "InputCodes");
            if (codes.Count > e.Count) throw new ArgumentException($"InputCodes 는 {e.Count}칸입니다. 받은 개수: {codes.Count}", nameof(r));
            for (var i = 0; i < codes.Count; i++) PutAt(e.Address + i * e.ElementLength, AsciiWords.Encode(codes[i], e.ElementLength));
        }
        if (r.InputQty is { Count: > 0 } qty)
        {
            var e = Need(map, "InputQty");
            if (qty.Count > e.Count || qty.Count > (r.InputCodes?.Count ?? 0)) throw new ArgumentException("InputQty 는 InputCodes 의 같은 칸에만 씁니다.", nameof(r));
            for (var i = 0; i < qty.Count; i++) PutAt(e.Address + 2 * i, U32((uint)PlcUnits.ToRaw(qty[i], map.InputQtyEntry())));
        }
        if (r.FirstUnitNo is { } first) Put(Need(map, "FirstUnitNo").Name, U32(checked((uint)first)));
        if (r.QtyAbort != 0) Put(Need(map, "QtyAbort").Name, [checked((ushort)r.QtyAbort)]);
        else if (map.Has("QtyAbort")) Put("QtyAbort", [0]);

        if (r.CoilSwitches is { Count: > 0 } switches)
        {
            var at = Need(map, "CoilSwitches").Address;
            foreach (var s in switches)
            {
                var k = s.Pole switch { "C" => 0, "A" => 1, _ => throw new ArgumentException($"CoilSwitch 극은 C 또는 A 입니다. 받은 값: '{s.Pole}'", nameof(r)) };
                if (s.Pos is < 1 or > NewLots.TrayCells) throw new ArgumentException($"CoilSwitch 자리는 1~{NewLots.TrayCells} 입니다. 받은 값: {s.Pos}", nameof(r));
                PutAt(at + 2 * k, [(ushort)s.Pos, checked((ushort)s.SheetsFromFirst)]);
            }
        }

        if (r.Cells is { Count: > 0 } cells)
        {
            var e = Need(map, "Cells");
            var value = map.CellValueEntry(r.OpId);
            var extras = Enumerable.Range(1, PlcMap.MaxCellExtras).Select(k => map.CellExtraEntry(r.OpId, k)).ToArray();
            uint present = 0, ng = 0;
            foreach (var c in cells)
            {
                if (c.Pos < 1 || c.Pos > e.Count) throw new ArgumentException($"셀 자리는 1~{e.Count} 입니다. 받은 값: {c.Pos}", nameof(r));
                var bit = 1u << (c.Pos - 1);
                if ((present & bit) != 0) throw new ArgumentException($"셀 자리 {c.Pos} 가 두 번 있습니다.", nameof(r));
                present |= bit;
                if (c.Result == CellResult.Ng) ng |= bit;
                else if (c.Result != CellResult.Ok) throw new ArgumentException($"셀 결과는 OK 또는 NG 입니다. 받은 값: '{c.Result}'", nameof(r));
                var v = c.ValueNum is { } d ? (int)PlcUnits.ToRaw(d, value) : PlcUnits.NoInt32;
                ushort X(int k) => (ushort)(c.Slot(k) is { } y ? (short)PlcUnits.ToRaw(y, extras[k - 1]) : PlcUnits.NoInt16);
                PutAt(e.Address + (c.Pos - 1) * e.ElementLength, [.. U32((uint)v), X(1), X(2), X(3), X(4)]);
            }
            Put("PresentMask", U32(present));
            Put("ResultMask", U32(ng));
        }

        if (r.Summary is { Count: > 0 } summary)
        {
            Need(map, "Summary");
            var named = PlcUnits.SummarySlots.GetValueOrDefault(r.OpId) ?? [];
            ushort mask = 0;
            foreach (var s in summary)
            {
                // the slot is the one the record's operation reports the characteristic in; one it has no slot for is refused, never put in another
                var k = IndexOf(named, s.Characteristic) + 1;
                if (k == 0 || k > map.Word("Summary").Count)
                    throw new ArgumentException($"P{r.OpId:D2} 의 Summary 칸에는 {s.Characteristic} 가 없습니다. 칸: {(named.Count == 0 ? "없음" : string.Join(", ", named))}", nameof(r));
                if ((mask & (1 << (k - 1))) != 0) throw new ArgumentException($"Summary 에 {s.Characteristic} 가 두 번 있습니다.", nameof(r));
                var e = map.SummaryEntry(r.OpId, k);
                PutAt(e.Address, U32((uint)(int)PlcUnits.ToRaw(s.Value, e)));
                mask |= (ushort)(1 << (k - 1));
            }
            Put("SummaryMask", [mask]);
        }

        if (map.Has("FirstArticleBurr"))
            Put("FirstArticleBurr", U32((uint)(r.FirstArticleBurrUm is { } burr ? (int)PlcUnits.ToRaw(burr, map.BurrEntry()) : PlcUnits.NoInt32)));
        else if (r.FirstArticleBurrUm is not null) Need(map, "FirstArticleBurr");

        w[^1] = PlcMap.Checksum(w.AsSpan(0, w.Length - 1));
        return w;
    }

    /// <summary>Writes a record the way the equipment does (docs/plc-map.md section 5): payload, then checksum. The request bit is the caller's, after this.</summary>
    public static void Write(PlcView equipment, PlcMap map, EquipmentRecord r)
    {
        var w = Encode(map, r);
        equipment.SetWords(map.EquipmentWords.Start, w.AsSpan(0, w.Length - 1));
        equipment.SetWords(map.EquipmentChecksumAddress, w.AsSpan(w.Length - 1));
    }

    static PlcEntry Need(PlcMap map, string name) =>
        map.Has(name) ? map.Word(name) : throw new ArgumentException($"{map.Name} 맵에는 {name} 칸이 없습니다. 이 설비 유형은 그 값을 보내지 않습니다.", nameof(name));

    static ushort[] U32(uint v) => [(ushort)(v >> 16), (ushort)v];

    static int IndexOf(IReadOnlyList<string> list, string item)
    {
        for (var i = 0; i < list.Count; i++) if (list[i] == item) return i;
        return -1;
    }

    // ───────────── requests ─────────────

    public string TxnId(string equipment) => $"{equipment}:{Seq:D6}";

    public TrackInRequest TrackIn(string equipment) => Kind == PlcMapKind.StackerV1
        ? new(TxnId(equipment), equipment, Seq, LotCode, OpId, FactoryTs)
        : new(TxnId(equipment), equipment, Seq, LotCode, OpId, FactoryTs, SlotNo, CarrierCode, ToolCode, InputCodes, NewUnitCode, GroupCode,
            HasRecipe ? RecipeHeld : null, HasRecipe ? RecipeChecksum : null);

    /// <summary>The map has the recipe words (roll, batch, tray): its Track-in always reports a recipe, 0 and 0 when none was written.</summary>
    bool HasRecipe => Kind is PlcMapKind.Roll or PlcMapKind.Batch or PlcMapKind.Tray;

    public StartRequest Start(string equipment) => new(TxnId(equipment), equipment, Seq, LotCode, OpId, FactoryTs);

    public TrackOutRequest TrackOut(string equipment) => Kind == PlcMapKind.StackerV1
        ? new(TxnId(equipment), equipment, Seq, LotCode, OpId, QtyGood, QtyBad, FactoryTs)
        : new(TxnId(equipment), equipment, Seq, LotCode, OpId, QtyGood, QtyBad, FactoryTs, QtyAbort, ToolCode, FirstUnitNo, Cells, Inputs(), CoilSwitches, ToEquipmentCode, Summary);

    /// <summary>The used quantity of each declared input; only a map with InputQty reports any (P01, P03).</summary>
    List<InputUse>? Inputs() => InputCodes is { } codes && InputQty is { } qty ? codes.Select((c, i) => new InputUse(c, qty[i])).ToList() : null;

    /// <summary>A crane's request: CarrierCode empty is the warehouse crane's FIFO outbound (J21), FromLocation then the zone.</summary>
    public MoveRequest MoveRequest(string equipment) => new(TxnId(equipment), equipment, Seq, CarrierCode, FromLocation!, FactoryTs);
    public MoveStartRequest MoveStart(string equipment) => new(TxnId(equipment), equipment, Seq, CarrierCode!, FactoryTs);
    public MoveDoneRequest MoveDone(string equipment) => new(TxnId(equipment), equipment, Seq, CarrierCode!, ToLocation!, FactoryTs);

    /// <summary>An alarm, PM or die change (ResultCode 4~8). The die and its first article belong to a die change only; on any other report the areas say nothing.</summary>
    public EquipmentReport Report(string equipment)
    {
        var kind = PlcMap.ReportKindOf(ResultCode) ?? throw new InvalidOperationException($"결과 코드 {ResultCode} 는 보고가 아닙니다.");
        var tool = kind == ReportKinds.ToolChanged;
        return new(TxnId(equipment), equipment, Seq, kind, ReportCode, FactoryTs, tool ? ToolCode : null, tool ? FirstArticleBurrUm : null);
    }

    /// <summary>The request the TrackInReq bit announced: a Track-in, or a crane's move request.</summary>
    public byte[] RequestBody(string equipment) => Kind == PlcMapKind.Crane ? Body(MoveRequest(equipment)) : TrackInBody(equipment);

    /// <summary>The Start record (TrackInReq fell): the run started, or the crane picked the tray up.</summary>
    public byte[] StartBody(string equipment) => Kind == PlcMapKind.Crane ? Body(MoveStart(equipment)) : Body(Start(equipment));

    /// <summary>The record the TrackOutReq bit announced: an equipment report, a crane's put, or a Track-out.</summary>
    public byte[] ResultBody(string equipment) => IsReport ? Body(Report(equipment)) : Kind == PlcMapKind.Crane ? Body(MoveDone(equipment)) : TrackOutBody(equipment);

    /// <summary>The bytes that go to MES, on the first attempt and on every later one.</summary>
    public byte[] TrackInBody(string equipment) => Body(TrackIn(equipment));

    /// <summary>The bytes that go to MES, on the first attempt and on every later one.</summary>
    public byte[] TrackOutBody(string equipment) => Body(TrackOut(equipment));

    static byte[] Body<T>(T request) => JsonSerializer.SerializeToUtf8Bytes(request, Json);
}
