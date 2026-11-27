using System.Text.Json;

namespace ProvingLine.Contracts.Plc;

public enum PlcArea { EquipmentBits, HostBits, EquipmentWords, HostWords }
public enum PlcWriter { Equipment, Host }

/// <summary>
/// Cell is one tray position of the cell block: the value int32 (two words, high word first), then Extra1..Extra4 int16 (PlcMap.MaxCellExtras).
/// Limit is one limit slot of a Track-in answer: SpecLimitId uint32, Slot uint16, Lsl int32, Usl int32 (seven words, high word first).
/// </summary>
public enum PlcType { Bit, UInt16, UInt32, Ascii, Int16, Int32, Cell, Limit }

/// <summary>
/// Which layout a map is (J12, J39). StackerV1 is the original stacker-only map: the PLC, OPC and handshake tests and the stacker-only path use it, and its requests
/// carry the base fields only, as they always did. Roll, Batch, Tray and Crane are the maps of the five equipment types; single and long machines share Tray.
/// </summary>
public enum PlcMapKind { StackerV1, Roll, Batch, Tray, Crane }

/// <summary>
/// One signal. Addresses are fictional examples, not a vendor map. Count is the number of equal elements in the area (Length / Count words each).
/// Scale is raw counts per one Unit, a power of ten, so reading divides (J36); 1 means the raw value is the value. Unit is the tag unit the equipment reports in and
/// Characteristic the item the field carries; both null where the item depends on the operation or the slot (PlcMap.Scaled fills them in) or the field is no measurement.
/// </summary>
public sealed record PlcEntry(string Name, PlcArea Area, int Address, int Length, PlcWriter Writer,
    PlcType Type, string Encoding, double Scale, string Meaning, int Count = 1, string? Unit = null, string? Characteristic = null)
{
    public int ElementLength => Length / Count;
    public int End => Address + Length - 1;
}

/// <summary>How a machine carries one characteristic: raw = value in Unit × Scale. Unit converts to the characteristic's canonical unit (PlcUnits).</summary>
public readonly record struct PlcScale(double Scale, string Unit);

public readonly record struct WordRange(int Start, int Length);

public sealed class PlcMap
{
    readonly Dictionary<string, PlcEntry> _byName;

    PlcMap(string name, PlcMapKind kind, IReadOnlyList<PlcEntry> entries, int bitCount, int wordCount,
        WordRange equipmentWords, WordRange hostWords, IReadOnlyDictionary<string, PlcScale>? scales = null)
    {
        Name = name; Kind = kind; Entries = entries; BitCount = bitCount; WordCount = wordCount;
        EquipmentWords = equipmentWords; HostWords = hostWords;
        Scales = scales ?? PlcUnits.DefaultScales;
        _byName = entries.ToDictionary(e => e.Name);
    }

    public string Name { get; }
    public PlcMapKind Kind { get; }
    /// <summary>How this machine carries each characteristic (cell values, limits, summary values). PlcUnits.DefaultScales until WithScales says otherwise.</summary>
    public IReadOnlyDictionary<string, PlcScale> Scales { get; }
    public IReadOnlyList<PlcEntry> Entries { get; }
    public int BitCount { get; }
    public int WordCount { get; }
    /// <summary>Equipment-written words including the checksum word (the last one).</summary>
    public WordRange EquipmentWords { get; }
    public WordRange HostWords { get; }

    public int EquipmentChecksumAddress => EquipmentWords.Start + EquipmentWords.Length - 1;
    public int EquipmentPayloadLength => EquipmentWords.Length - 1;
    public int HostChecksumAddress => HostWords.Start + HostWords.Length - 1;
    public int HostPayloadLength => HostWords.Length - 1;

    public PlcEntry Bit(string name) => Get(name, PlcArea.EquipmentBits, PlcArea.HostBits);
    public PlcEntry Word(string name) => Get(name, PlcArea.EquipmentWords, PlcArea.HostWords);

    PlcEntry Get(string name, PlcArea a, PlcArea b) =>
        _byName.TryGetValue(name, out var e) && (e.Area == a || e.Area == b) ? e : throw new KeyNotFoundException(name);

    public bool Has(string name) => _byName.ContainsKey(name);

    /// <summary>The host's answer words other than the seq echo and the checksum, in address order: the order HostAnswer writes them in.</summary>
    public IEnumerable<PlcEntry> HostDataEntries =>
        Entries.Where(e => e.Area == PlcArea.HostWords && e.Name is not ("HostSeqEcho" or "HostChecksum")).OrderBy(e => e.Address);

    /// <summary>
    /// The map of one machine: the same addresses, with this machine's tag scale and unit for the characteristics named (config/line1.json equipment[].scales,
    /// process-units chapter 9). Each scale is a power of ten and each unit converts to the characteristic's canonical unit; anything else is refused here,
    /// before a single value is read with it. Characteristics not named keep the scale they had.
    /// </summary>
    public PlcMap WithScales(IReadOnlyDictionary<string, (double Scale, string Unit)> scales)
    {
        ArgumentNullException.ThrowIfNull(scales);
        var merged = new Dictionary<string, PlcScale>(Scales, StringComparer.Ordinal);
        foreach (var (characteristic, (scale, unit)) in scales)
        {
            if (PlcUnits.CanonicalUnit(characteristic) is not { } canonical)
                throw new ArgumentException($"'{characteristic}' 는 알려진 특성이 아닙니다(mdm.characteristics). 철자를 확인하세요.", nameof(scales));
            if (!PlcUnits.IsPowerOfTen(scale))
                throw new ArgumentException($"{characteristic}: 배율 {scale} 은 1, 10, 100 ... 같은 10의 거듭제곱이어야 합니다(원값을 10의 거듭제곱으로 나눠 읽습니다, J36).", nameof(scales));
            if (string.IsNullOrWhiteSpace(unit) || !PlcUnits.CanConvert(unit, canonical))
                throw new ArgumentException($"{characteristic}: 태그 단위 '{unit}' 를 기준 단위 {canonical} 로 바꾸는 규칙이 없습니다.", nameof(scales));
            merged[characteristic] = new PlcScale(scale, unit);
        }
        return new PlcMap(Name, Kind, Entries, BitCount, WordCount, EquipmentWords, HostWords, merged);
    }

    /// <summary>The entry carrying characteristic, with this machine's scale and unit for it. An unknown or null characteristic keeps the entry's own scale and no unit.</summary>
    public PlcEntry Scaled(PlcEntry entry, string? characteristic) =>
        characteristic is not null && Scales.TryGetValue(characteristic, out var s)
            ? entry with { Scale = s.Scale, Unit = s.Unit, Characteristic = characteristic }
            : entry with { Characteristic = null, Unit = null };

    /// <summary>A cell's value (int32) of operation op, in the scale of its measured characteristic (PlcUnits.CellCharacteristic). FactorySim quantizes with this before judging (J36).</summary>
    public PlcEntry CellValueEntry(int op)
    {
        var c = Word("Cells");
        return Scaled(new PlcEntry("Cells.Value", c.Area, c.Address, 2, c.Writer, PlcType.Int32, "int32", c.Scale, c.Meaning), PlcUnits.CellCharacteristic(op));
    }

    /// <summary>Extras a cell carries beside its value: Extra1..Extra4, int16 each (the cell block's six words per position).</summary>
    public const int MaxCellExtras = 4;

    /// <summary>
    /// Extra slot (1..MaxCellExtras) of position 1's cell (int16), in the scale of the characteristic op carries in that slot (PlcUnits.CellSlotCharacteristic).
    /// A slot op names nothing for keeps three decimals [가정]. Position p is (p − 1) × the element length further on.
    /// </summary>
    public PlcEntry CellExtraEntry(int op, int slot)
    {
        if (slot < 1 || slot > MaxCellExtras) throw new ArgumentOutOfRangeException(nameof(slot), slot, $"보조 슬롯은 1~{MaxCellExtras} 입니다.");
        var c = Word("Cells");
        return Scaled(new PlcEntry($"Cells.Extra{slot}", c.Area, c.Address + 1 + slot, 1, c.Writer, PlcType.Int16, "int16", c.Scale, c.Meaning),
            PlcUnits.CellSlotCharacteristic(op, slot));
    }

    /// <summary>
    /// Summary slot 1..SummarySlotCount (int32) of operation op, in the scale of the characteristic op reports there (PlcUnits.SummarySlots). A slot op
    /// names nothing for keeps three decimals [가정], like an unnamed cell extra.
    /// </summary>
    public PlcEntry SummaryEntry(int op, int slot)
    {
        var e = Word("Summary");
        if (slot < 1 || slot > e.Count) throw new ArgumentOutOfRangeException(nameof(slot), slot, $"{Name} 의 Summary 칸은 1~{e.Count} 입니다.");
        return Scaled(e with { Name = $"Summary.{slot}", Address = e.Address + 2 * (slot - 1), Length = 2, Count = 1 }, PlcUnits.SummarySlotCharacteristic(op, slot));
    }

    /// <summary>Summary slots a map of this kind has: a roll machine eight (RollV3: P03 reports eight values per roll), a batch or tray machine four, a crane none.</summary>
    public static int SummarySlotCount(PlcMapKind kind) => kind switch
    {
        PlcMapKind.Roll => 8,
        PlcMapKind.Batch or PlcMapKind.Tray => 4,
        _ => 0,
    };

    /// <summary>
    /// Lsl or Usl of a limit slot (int32; the address is slot 1's Lsl) in the scale of the limit's characteristic. The host writes the Track-in answer's limits
    /// with it; the equipment reads them with it, naming the characteristic by the slot word (PlcUnits.CellSlotCharacteristic).
    /// </summary>
    public PlcEntry LimitEntry(string? characteristic)
    {
        var l = Word("Limits");
        return Scaled(new PlcEntry("Limits.Lsl", l.Area, l.Address + 3, 2, l.Writer, PlcType.Int32, I32, l.Scale, l.Meaning), characteristic);
    }

    /// <summary>Limit slots a Track-in answer of this kind of map holds: a tray machine three (a cell value and two extras may each have a row), a roll or batch machine one, the others none.</summary>
    public static int MaxLimitSlots(PlcMapKind kind) => kind switch
    {
        PlcMapKind.Tray => 3,
        PlcMapKind.Roll or PlcMapKind.Batch => 1,
        _ => 0,
    };

    /// <summary>One InputQty slot (uint32 ×1000, in the input unit's own measure).</summary>
    public PlcEntry InputQtyEntry()
    {
        var q = Word("InputQty");
        return q with { Length = 2, Count = 1 };
    }

    /// <summary>The first article burr of a die change report (int32, burr_um).</summary>
    public PlcEntry BurrEntry() => Scaled(Word("FirstArticleBurr"), "burr_um");

    /// <summary>A record the TrackOutReq bit may announce: a Track-out result (a crane's put), or an equipment report. Anything else is a torn or wrong record.</summary>
    public bool IsResultRecord(ushort resultCode) => Kind switch
    {
        PlcMapKind.StackerV1 => resultCode is ResultOk or ResultNg,
        PlcMapKind.Crane => resultCode == ResultOk || ReportKindOf(resultCode) is not null,
        _ => resultCode is ResultOk or ResultNg || ReportKindOf(resultCode) is not null,
    };

    public PlcWriter? OwnerOfBit(int address) =>
        Entries.FirstOrDefault(e => e.Area is PlcArea.EquipmentBits or PlcArea.HostBits && e.Address == address)?.Writer;

    /// <summary>Writer that owns every word in [address, address+length), or null if the span is unowned or crosses areas.</summary>
    public PlcWriter? OwnerOfWords(int address, int length)
    {
        if (length <= 0) return null;
        if (Inside(EquipmentWords, address, length)) return PlcWriter.Equipment;
        if (Inside(HostWords, address, length)) return PlcWriter.Host;
        return null;
    }

    static bool Inside(WordRange r, int a, int len) => a >= r.Start && a + len <= r.Start + r.Length;

    /// <summary>
    /// Track-in start rule. The host writes result words, reject code, seq echo, checksum, then TrackInNg (if rejected),
    /// then TrackInAck last, so Ack means the answer is complete. The equipment may start only when
    /// Ack is on, the seq echo equals its own seq, the host checksum is valid, and the result code says allow.
    /// A reject that has Ack on fails here by design.
    /// </summary>
    public bool CanStart(PlcMemory m, ulong seq)
    {
        if (!m.GetBit(Bit("TrackInAck").Address)) return false;
        var words = m.GetWords(0, WordCount); // one atomic snapshot
        var host = words.AsSpan(HostWords.Start, HostWords.Length);
        if (Checksum(host[..^1]) != host[^1]) return false;
        if ((ulong)ReadUInt32(words, "HostSeqEcho") != seq) return false;
        if (words[Word("HostResultCode").Address] != HostResultAllow) return false;
        return !m.GetBit(Bit("TrackInNg").Address);
    }

    public const ushort HostResultAllow = 0, HostResultReject = 1;

    /// <summary>What a record is. Request: Track-in asked for (a crane: a move). Ok and Ng: Track-out results (a crane: Ok is the put). Started: the Start event, written before TrackInReq falls.</summary>
    public const ushort ResultRequest = 0, ResultOk = 1, ResultNg = 2, ResultStarted = 3;

    /// <summary>Equipment reports (J9, J22), on the TrackOutReq bit like a result: alarm raised, alarm cleared, PM started, PM done, die changed.</summary>
    public const ushort ResultAlarmRaised = 4, ResultAlarmCleared = 5, ResultPmStarted = 6, ResultPmDone = 7, ResultToolChanged = 8;

    public static string? ReportKindOf(ushort resultCode) => resultCode switch
    {
        ResultAlarmRaised => ReportKinds.AlarmRaised,
        ResultAlarmCleared => ReportKinds.AlarmCleared,
        ResultPmStarted => ReportKinds.PmStarted,
        ResultPmDone => ReportKinds.PmDone,
        ResultToolChanged => ReportKinds.ToolChanged,
        _ => null,
    };

    /// <summary>16-bit sum of payload words, modulo 65536 [가정]. Catches a half-written record, not deliberate tampering.</summary>
    public static ushort Checksum(ReadOnlySpan<ushort> payload)
    {
        ushort sum = 0;
        foreach (var w in payload) sum = unchecked((ushort)(sum + w));
        return sum;
    }

    public bool IsEquipmentRecordConsistent(PlcMemory m) =>
        Consistent(m, EquipmentWords);

    public bool IsHostRecordConsistent(PlcMemory m) =>
        Consistent(m, HostWords);

    static bool Consistent(PlcMemory m, WordRange r)
    {
        var all = m.GetWords(r.Start, r.Length); // one atomic snapshot
        return Checksum(all.AsSpan(0, r.Length - 1)) == all[^1];
    }

    /// <summary>The one decoder for two-word values: unsigned, high word first. words starts at address 0.</summary>
    public long ReadUInt32(ReadOnlySpan<ushort> words, string name)
    {
        var e = Word(name);
        return ((long)words[e.Address] << 16) | words[e.Address + 1];
    }

    public long ReadEquipmentSeq(PlcMemory m) => ReadUInt32(m.GetWords(0, WordCount), "Seq");
    /// <summary>Factory seconds the equipment wrote into the record.</summary>
    public long ReadEquipmentFactoryTs(PlcMemory m) => ReadUInt32(m.GetWords(0, WordCount), "FactoryTs");
    public long ReadHostSeq(PlcMemory m) => ReadUInt32(m.GetWords(0, WordCount), "HostSeqEcho");

    public static PlcMap StackerV1 { get; } = BuildStackerV1();

    static PlcMap BuildStackerV1()
    {
        var e = new List<PlcEntry>();
        void Bit(string n, PlcArea a, int addr, PlcWriter w, string meaning) =>
            e.Add(new(n, a, addr, 1, w, PlcType.Bit, "bit", 1, meaning));
        void Wd(string n, PlcArea a, int addr, int len, PlcWriter w, PlcType t, string enc, string meaning, double scale = 1) =>
            e.Add(new(n, a, addr, len, w, t, enc, scale, meaning));

        const PlcArea EB = PlcArea.EquipmentBits, HB = PlcArea.HostBits, EW = PlcArea.EquipmentWords, HW = PlcArea.HostWords;
        const PlcWriter E = PlcWriter.Equipment, H = PlcWriter.Host;

        Bit("TrackInReq", EB, 0, E, "설비가 작업 시작 허가를 요청. 응답을 읽고 시작 기록을 쓴 뒤에 내림");
        Bit("TrackOutReq", EB, 1, E, "설비가 작업 결과를 보고. Ack를 받을 때까지 유지");
        Bit("Heartbeat", EB, 2, E, "설비 생존 신호. 설비가 1초마다 반전 [가정]");
        Bit("Alarm", EB, 3, E, "설비 경보. 제한 시간 초과 등에서 설비가 올림");
        Bit("TrackInAck", HB, 16, H, "호스트가 결과 워드, 거부 코드, seq 에코, 체크섬, (거부면 TrackInNg)를 쓴 뒤 마지막에 올림. 응답이 완성됐다는 뜻. 시작 기록을 스풀에 넣은 뒤 내림");
        Bit("TrackInNg", HB, 17, H, "Track-in 거부. TrackInAck보다 먼저 올림. 올라가 있으면 시작 금지");
        Bit("TrackOutAck", HB, 18, H, "Gateway가 결과를 SQLite에 커밋한 직후 올림");
        Bit("HostHeartbeat", HB, 19, H, "호스트 생존 신호. 호스트가 1초마다 반전 [가정]");

        // equipment words 0..27: payload 0..26, checksum 27
        Wd("Seq", EW, 0, 2, E, PlcType.UInt32, "uint32, 상위 워드 먼저", "설비 일련번호. txn_id의 seq가 된다");
        Wd("CarrierCode", EW, 2, 4, E, PlcType.Ascii, "ASCII 8자, 워드당 2자 상위 바이트 먼저, 빈칸 0x0000", "트레이 코드 예 T-00412");
        Wd("LotCode", EW, 6, 10, E, PlcType.Ascii, "ASCII 20자, 워드당 2자 상위 바이트 먼저, 빈칸 0x0000", "lot 코드. 첫 글자가 워드 6의 상위 바이트");
        Wd("StepCode", EW, 16, 2, E, PlcType.Ascii, "ASCII 4자", "공정 단계 코드 예 P08");
        Wd("ResultCode", EW, 18, 1, E, PlcType.UInt16, "uint16", "기록 종류. 0=Track-in 요청, 1=OK, 2=NG, 3=시작");
        Wd("RejectCode", EW, 19, 1, E, PlcType.UInt16, "uint16", "NG 사유 코드. OK면 0");
        Wd("QtyGood", EW, 20, 1, E, PlcType.UInt16, "uint16", "양품 스택 수");
        Wd("QtyBad", EW, 21, 1, E, PlcType.UInt16, "uint16", "불량 스택 수");
        Wd("ToolCode", EW, 22, 3, E, PlcType.Ascii, "ASCII 6자", "툴(라미 헤드 등) 코드");
        Wd("FactoryTs", EW, 25, 2, E, PlcType.UInt32, "uint32, 상위 워드 먼저", "요청을 쓴 공장 시각(초). 공장 시계의 주인은 시뮬레이터이고 재시도는 같은 값을 유지");
        Wd("EquipmentChecksum", EW, 27, 1, E, PlcType.UInt16, "uint16, 워드 0..26 합 mod 65536 [가정]", "페이로드 체크섬. 반쯤 쓰인 기록 감지용");

        // host words 32..37: payload 32..36, checksum 37
        Wd("HostSeqEcho", HW, 32, 2, H, PlcType.UInt32, "uint32, 상위 워드 먼저", "응답하는 요청의 seq를 되돌려 씀");
        Wd("RecipeNo", HW, 34, 1, H, PlcType.UInt16, "uint16", "허가 응답에 담긴 레시피 번호");
        Wd("HostResultCode", HW, 35, 1, H, PlcType.UInt16, "uint16", "0=허가, 1=거부");
        Wd("HostRejectCode", HW, 36, 1, H, PlcType.UInt16, "uint16", "거부 사유 코드. 허가면 0");
        Wd("HostChecksum", HW, 37, 1, H, PlcType.UInt16, "uint16, 워드 32..36 합 mod 65536 [가정]", "호스트 영역 체크섬");

        return new PlcMap("StackerV1", PlcMapKind.StackerV1, e, bitCount: 32, wordCount: 38,
            equipmentWords: new WordRange(0, 28), hostWords: new WordRange(32, 6));
    }

    // ───────────── M1: the maps of the five equipment types (docs/plc-map.md section 3) ─────────────
    // The head keeps the M0 addresses (Seq 0~1 ... FactoryTs 25~26); 22~24, where M0 had a three-word ToolCode, stays empty so that every head address is the M0 one.
    // The type area starts at 27 and the checksum is the last equipment word, so it covers all of them. The host area starts at the next multiple of 16.

    /// <summary>P03 coating, P04 calendering, P05 slitting, P07 notching (process-units chapter 8).</summary>
    public static PlcMap Roll { get; } = BuildRoll();
    /// <summary>P01 mixing, P06 vacuum drying (P02 tanks have no Track-in, J30).</summary>
    public static PlcMap Batch { get; } = BuildBatch();
    /// <summary>Single machines (P08~P12, P17, P20, P22, P23) and long machines (P13~P16, P18, P19, P21): the tray Track-in, the 24 cells, the tray Track-out.</summary>
    public static PlcMap Tray { get; } = BuildTray();
    /// <summary>The cranes (J20): move request, pick (the Start record), put (the result record).</summary>
    public static PlcMap Crane { get; } = BuildCrane();

    /// <summary>
    /// The map of one machine of config/line1.json: its type's map with its equipment[].scales, each entry {characteristic, scale, unit}. The unit is the tag unit
    /// the machine reports in (J9: some machines are not in the canonical unit [가정]); an entry without one is refused, so no reader can drop it on the way.
    /// FactorySim, the Gateway and the tests build a machine's map here and nowhere else.
    /// </summary>
    public static PlcMap ForConfig(JsonElement equipment) =>
        For(equipment.GetProperty("type").GetString() ?? "").WithScales(ScalesFromConfig(equipment.GetProperty("scales")));

    /// <summary>config/line1.json equipment[].scales as WithScales takes them.</summary>
    public static IReadOnlyDictionary<string, (double Scale, string Unit)> ScalesFromConfig(JsonElement scales)
    {
        var d = new Dictionary<string, (double, string)>(StringComparer.Ordinal);
        foreach (var s in scales.EnumerateArray())
        {
            var ch = s.GetProperty("characteristic").GetString() ?? "";
            if (!s.TryGetProperty("unit", out var unit) || unit.GetString() is not { Length: > 0 } u)
                throw new ArgumentException($"scales 의 {ch} 에 unit 이 없습니다. 설비가 그 값을 내는 태그 단위를 적으세요(예 V, mV, uV).", nameof(scales));
            d[ch] = (s.GetProperty("scale").GetDouble(), u);
        }
        return d;
    }

    /// <summary>The equipment type of a crane (config/line1.json, mdm.equipment.equipment_type): the one type on the crane map, with no recipe.</summary>
    public const string CraneType = "logistics";

    /// <summary>The type is a crane's (CraneType): its map is CraneV1, which carries no recipe words, so MES never compares a crane's recipe.</summary>
    public static bool IsCraneType(string? equipmentType) => equipmentType == CraneType;

    /// <summary>The map of an equipment type as config/line1.json and mdm.equipment name it. The product path chooses its map here (J39).</summary>
    public static PlcMap For(string equipmentType) => equipmentType switch
    {
        "roll" => Roll,
        "batch" => Batch,
        "single" or "long" => Tray,
        CraneType => Crane,
        _ => throw new ArgumentException($"설비 유형 '{equipmentType}' 의 PLC 맵이 없습니다. roll, batch, single, long, logistics 중 하나입니다.", nameof(equipmentType)),
    };

    const string U32 = "uint32, 상위 워드 먼저", I32 = "int32, 상위 워드 먼저, 없음 = -2147483648";

    /// <summary>
    /// The head every M1 map shares (docs/plc-map.md 3.3), at the M0 addresses. Words 22~24 were empty since M1 (the M0 ToolCode place); a map with a recipe
    /// (roll, batch, tray; P2 Task 7) now carries the recipe the equipment holds in 22 (version) and 23 (RecipeChecksum), 24 stays empty. The crane map keeps
    /// all three empty (CraneV1 does not change: a crane has no recipe).
    /// </summary>
    static List<PlcEntry> M1Head(bool recipe = true)
    {
        var e = new List<PlcEntry>();
        void Bit(string n, PlcArea a, int addr, PlcWriter w, string meaning) => e.Add(new(n, a, addr, 1, w, PlcType.Bit, "bit", 1, meaning));
        const PlcArea EB = PlcArea.EquipmentBits, HB = PlcArea.HostBits, EW = PlcArea.EquipmentWords;
        const PlcWriter E = PlcWriter.Equipment, H = PlcWriter.Host;

        // the bits are the M0 bits, at the M0 addresses (section 2)
        Bit("TrackInReq", EB, 0, E, "요청 비트. 기록을 다 쓴 뒤 올리고, 응답을 읽고 시작 기록을 쓴 뒤 내림. 크레인은 이동 요청");
        Bit("TrackOutReq", EB, 1, E, "결과·보고 비트. Ack를 받을 때까지 유지. 크레인은 내려놓음 보고");
        Bit("Heartbeat", EB, 2, E, "설비 생존 신호. 설비가 1초마다 반전 [가정]");
        Bit("Alarm", EB, 3, E, "설비 경보. 제한 시간 초과 등에서 설비가 올림");
        Bit("TrackInAck", HB, 16, H, "호스트가 응답 워드, seq 에코, 체크섬, (거부면 TrackInNg)를 쓴 뒤 마지막에 올림. 시작 기록을 스풀에 넣은 뒤 내림");
        Bit("TrackInNg", HB, 17, H, "거부. TrackInAck보다 먼저 올림. 올라가 있으면 시작 금지");
        Bit("TrackOutAck", HB, 18, H, "Gateway가 결과를 SQLite에 커밋한 직후 올림");
        Bit("HostHeartbeat", HB, 19, H, "호스트 생존 신호. 호스트가 1초마다 반전 [가정]");

        e.Add(new("Seq", EW, 0, 2, E, PlcType.UInt32, U32, 1, "설비 일련번호. txn_id의 seq. 요청마다 1씩 올림"));
        e.Add(new("CarrierCode", EW, 2, 4, E, PlcType.Ascii, "ASCII 8자", 1, "트레이 코드 예 T-00412. 트레이가 없는 기록은 빈칸"));
        e.Add(new("LotCode", EW, 6, 10, E, PlcType.Ascii, "ASCII 20자", 1, "lot 코드 예 LOT-T-00412-07. 크레인과 보고 기록은 빈칸"));
        e.Add(new("StepCode", EW, 16, 2, E, PlcType.Ascii, "ASCII 4자", 1, "공정 단계 예 P08. 크레인과 보고 기록은 빈칸"));
        e.Add(new("ResultCode", EW, 18, 1, E, PlcType.UInt16, "uint16", 1, "기록 종류. 0 요청, 1 OK(크레인은 내려놓음), 2 NG, 3 시작, 4~8 보고(3.6절)"));
        e.Add(new("RejectCode", EW, 19, 1, E, PlcType.UInt16, "uint16", 1, "설비 쪽 NG 사유 번호. 요청에는 싣지 않음 [가정]"));
        e.Add(new("QtyGood", EW, 20, 1, E, PlcType.UInt16, "uint16", 1, "양품 수량. 롤 m, 코일 장, 배치 kg, 트레이 셀"));
        e.Add(new("QtyBad", EW, 21, 1, E, PlcType.UInt16, "uint16", 1, "불량 수량. 단위는 QtyGood과 같음"));
        if (recipe)
        {
            e.Add(new("RecipeHeld", EW, 22, 1, E, PlcType.UInt16, "uint16", 1, "설비가 가진 레시피 버전. Track-in 요청에 실음. MES가 허가할 버전과 다르면 RECIPE_MISMATCH(23)"));
            e.Add(new("RecipeChecksum", EW, 23, 1, E, PlcType.UInt16, "uint16, CRC-16/CCITT-FALSE [가정]",
                1, "설비가 가진 레시피 파라미터의 체크섬(RecipeChecksum, 3.3절 아래). MES가 그 버전 파라미터로 낸 값과 다르면 RECIPE_MISMATCH(23)"));
            e.Add(new("Spare", EW, 24, 1, E, PlcType.UInt16, "uint16, 0", 1, "비움. M0 ToolCode 자리의 남은 한 워드"));
        }
        else e.Add(new("Spare", EW, 22, 3, E, PlcType.UInt16, "uint16 × 3, 0", 1, "비움. M0 ToolCode 자리. 머리 주소를 M0와 같게 두려고 비워 둠", Count: 3));
        e.Add(new("FactoryTs", EW, 25, 2, E, PlcType.UInt32, U32, 1, "기록을 쓴 공장 시각(초). 재시도는 같은 값"));
        return e;
    }

    static void Checksum(List<PlcEntry> e, PlcArea area, int address, int from)
    {
        var (name, writer, meaning) = area == PlcArea.EquipmentWords
            ? ("EquipmentChecksum", PlcWriter.Equipment, "설비 영역 체크섬. 반쯤 쓰인 기록 감지용")
            : ("HostChecksum", PlcWriter.Host, "호스트 영역 체크섬");
        e.Add(new(name, area, address, 1, writer, PlcType.UInt16, $"uint16, 워드 {from}~{address - 1} 합 mod 65536 [가정]", 1, meaning));
    }

    /// <summary>
    /// The host words of a roll, batch or tray machine: the M0 answer, then the spec rows (J19, MaxLimitSlots of them, seven words each), the time still to wait (J36)
    /// and, on a tray machine, the positions P23 takes out of the tray.
    /// </summary>
    static void ProcessHost(List<PlcEntry> e, int h, PlcMapKind kind)
    {
        const PlcArea HW = PlcArea.HostWords;
        const PlcWriter H = PlcWriter.Host;
        var slots = MaxLimitSlots(kind);
        e.Add(new("HostSeqEcho", HW, h, 2, H, PlcType.UInt32, U32, 1, "응답하는 요청의 seq를 되돌려 씀"));
        e.Add(new("RecipeNo", HW, h + 2, 1, H, PlcType.UInt16, "uint16", 1, "허가 응답의 레시피 번호"));
        e.Add(new("HostResultCode", HW, h + 3, 1, H, PlcType.UInt16, "uint16", 1, "0 허가, 1 거부"));
        e.Add(new("HostRejectCode", HW, h + 4, 1, H, PlcType.UInt16, "uint16", 1, "거부 번호(3.5절). 허가면 0"));
        e.Add(new("Limits", HW, h + 5, 7 * slots, H, PlcType.Limit,
            $"칸 {slots} × 7워드: SpecLimitId uint32(0 = 빈 칸), Slot uint16, Lsl int32, Usl int32. 상위 워드 먼저, 없는 한계 = -2147483648", PlcUnits.DefaultScale,
            $"허가 응답의 규격 행(mdm.spec_limits). 칸 k는 {h + 5} + 7(k − 1), 슬롯 순서로 앞 칸부터. Slot 0 = 셀 값, 1~4 = 보조. 한계는 그 슬롯 특성의 태그 단위와 배율. 설비가 셀 판정에 씀(J19)",
            Count: slots));
        var at = h + 5 + 7 * slots;
        e.Add(new("RetryAfterS", HW, at, 2, H, PlcType.UInt32, U32, 1, "MIN_TIME 거부의 남은 공장초. 그 밖은 0"));
        at += 2;
        if (kind == PlcMapKind.Tray)
        {
            e.Add(new("SortOutMask", HW, at, 2, H, PlcType.UInt32, U32 + ", 비트 p−1 = 자리 p", 1, "1 = P23이 트레이에서 골라낼 자리(MES 판정 NG, Task 7). 허가 응답에만. 그 밖은 0"));
            at += 2;
        }
        Checksum(e, HW, at, h);
    }

    static void Inputs(List<PlcEntry> e, int at, string meaning) =>
        e.Add(new("InputCodes", PlcArea.EquipmentWords, at, 60, PlcWriter.Equipment, PlcType.Ascii, "ASCII 20자 × 6, 칸마다 10워드", 1, meaning, Count: 6));

    static void InputQty(List<PlcEntry> e, int at, string meaning) =>
        e.Add(new("InputQty", PlcArea.EquipmentWords, at, 12, PlcWriter.Equipment, PlcType.UInt32, "uint32 × 6, 상위 워드 먼저", PlcUnits.DefaultScale, meaning, Count: 6));

    static void Summary(List<PlcEntry> e, int at, PlcMapKind kind, string meaning)
    {
        var n = SummarySlotCount(kind);
        e.Add(new("Summary", PlcArea.EquipmentWords, at, 2 * n, PlcWriter.Equipment, PlcType.Int32, $"int32 × {n}, 상위 워드 먼저", PlcUnits.DefaultScale, meaning, Count: n));
        e.Add(new("SummaryMask", PlcArea.EquipmentWords, at + 2 * n, 1, PlcWriter.Equipment, PlcType.UInt16, "uint16, 비트 k−1 = 칸 k", 1, "1 = 그 Summary 칸에 값이 있음. 0인 칸은 보내지 않음"));
    }

    static void Report(List<PlcEntry> e, int at, string meaning) =>
        e.Add(new("ReportCode", PlcArea.EquipmentWords, at, 10, PlcWriter.Equipment, PlcType.Ascii, "ASCII 20자", 1, meaning));

    static PlcMap BuildRoll()
    {
        const PlcArea EW = PlcArea.EquipmentWords;
        const PlcWriter E = PlcWriter.Equipment;
        var e = M1Head();
        e.Add(new("SlotNo", EW, 27, 1, E, PlcType.UInt16, "uint16", 1, "설비 안 자리 번호. 롤은 1"));
        e.Add(new("NewUnitCode", EW, 28, 10, E, PlcType.Ascii, "ASCII 20자", 1, "Track-in이 만드는 물건 번호. P03 모롤, P07 코일 예 COIL-C-000231. 없으면 빈칸"));
        e.Add(new("ToolCode", EW, 38, 5, E, PlcType.Ascii, "ASCII 10자", 1, "장착 금형 예 DIE-C2-B. P07 Track-in과 Track-out, 금형 교체 보고의 새 금형"));
        Inputs(e, 43, "투입 선언(run_inputs). P03 슬러리 배치와 집전체 lot, P07 자롤. 앞 칸부터 채우고 남는 칸은 빈칸");
        InputQty(e, 103, "InputCodes 같은 칸의 사용량(P03 Track-out). 투입 물건의 단위");
        e.Add(new("FirstUnitNo", EW, 115, 2, E, PlcType.UInt32, U32 + ", 0 = 없음", 1, "Track-out이 만드는 첫 번호. P05 자롤 SLIT-극-6자리, 차로 1~4"));
        e.Add(new("QtyAbort", EW, 117, 1, E, PlcType.UInt16, "uint16", 1, "중단 수량(qty_abort)"));
        Summary(e, 118, PlcMapKind.Roll, "롤 요약 8값. 칸의 특성은 공정별(3.7절): P03 로딩 8값, P04 두께·공극률·밀도·속도, P05 폭·속도, P07 탭 NG 수 [가정]");
        Report(e, 135, "보고 코드. 경보 코드(3.8절) 또는 금형 교체 사유 TOOL-PM, TOOL-BRK");
        e.Add(new("FirstArticleBurr", EW, 145, 2, E, PlcType.Int32, I32, PlcUnits.DefaultScale, "금형 교체 보고의 초품 burr", Characteristic: "burr_um"));
        Checksum(e, EW, 147, 0);
        ProcessHost(e, 160, PlcMapKind.Roll);
        return new PlcMap("RollV3", PlcMapKind.Roll, e, bitCount: 32, wordCount: 175, equipmentWords: new WordRange(0, 148), hostWords: new WordRange(160, 15));
    }

    static PlcMap BuildBatch()
    {
        const PlcArea EW = PlcArea.EquipmentWords;
        const PlcWriter E = PlcWriter.Equipment;
        var e = M1Head();
        e.Add(new("SlotNo", EW, 27, 1, E, PlcType.UInt16, "uint16", 1, "설비 안 자리 번호. P06 진공 건조기 1~16, 믹서 1"));
        e.Add(new("NewUnitCode", EW, 28, 10, E, PlcType.Ascii, "ASCII 20자", 1, "Track-in이 만드는 물건 번호. P01 슬러리 배치 예 SLY-C-000012. 없으면 빈칸"));
        e.Add(new("GroupCode", EW, 38, 10, E, PlcType.Ascii, "ASCII 20자", 1, "P06 건조 배치 번호 예 DRY-000012. 숫자로 끝남"));
        Inputs(e, 48, "투입 선언(run_inputs). P01 자재 lot 예 ML-NCM-01. 앞 칸부터 채우고 남는 칸은 빈칸");
        InputQty(e, 108, "InputCodes 같은 칸의 사용량(P01 Track-out, kg)");
        e.Add(new("ToEquipmentCode", EW, 120, 6, E, PlcType.Ascii, "ASCII 12자", 1, "P01이 슬러리를 보낸 탱크 예 TANK-2"));
        e.Add(new("QtyAbort", EW, 126, 1, E, PlcType.UInt16, "uint16", 1, "중단 수량(qty_abort)"));
        Summary(e, 127, PlcMapKind.Batch, "배치 요약 4값. 칸의 특성은 공정별(3.7절): P01 고형분·점도, P06 수분 [가정]");
        Report(e, 136, "보고 코드. 경보 코드(3.8절)");
        Checksum(e, EW, 146, 0);
        ProcessHost(e, 160, PlcMapKind.Batch);
        return new PlcMap("BatchV2", PlcMapKind.Batch, e, bitCount: 32, wordCount: 175, equipmentWords: new WordRange(0, 147), hostWords: new WordRange(160, 15));
    }

    static PlcMap BuildTray()
    {
        const PlcArea EW = PlcArea.EquipmentWords;
        const PlcWriter E = PlcWriter.Equipment;
        var e = M1Head();
        e.Add(new("SlotNo", EW, 27, 1, E, PlcType.UInt16, "uint16", 1, "설비 안 자리 번호. 단품 1, 장시간은 랙·챔버 자리 1~슬롯 수"));
        Inputs(e, 28, "투입 선언(run_inputs). P08 양극·음극 코일(교체 중이면 극마다 2개)과 분리막 lot, P10 탭, P11 파우치, P12 전해액 lot");
        e.Add(new("FirstUnitNo", EW, 88, 2, E, PlcType.UInt32, U32 + ", 0 = 없음", 1, "Track-out이 만드는 첫 번호. P08 STACK-7자리, P11 CELL-8자리. 자리 p는 첫 번호 + p − 1"));
        e.Add(new("CoilSwitches", EW, 90, 4, E, PlcType.UInt16, "uint16 × 4: 양극 자리, 양극 장 수, 음극 자리, 음극 장 수", 1,
            "P08 코일 교체 스택(CoilSwitch). 자리 0 = 교체 없음, 장 수 0~39(0은 스택 경계 교체)", Count: 4));
        e.Add(new("Cells", EW, 94, 144, E, PlcType.Cell, "자리 24 × 6워드: 값 int32(상위 워드 먼저), 보조1~4 int16. 없음 = 최솟값", PlcUnits.DefaultScale,
            "셀별 측정. 자리 p는 94 + 6(p − 1), 보조 k는 그 주소 + 1 + k. 값과 보조는 공정이 그 슬롯에 싣는 특성(3.7절), 특성이 없는 보조는 ×1000 [가정]", Count: 24));
        e.Add(new("ResultMask", EW, 238, 2, E, PlcType.UInt32, U32 + ", 비트 p−1 = 자리 p", 1, "1 = NG. 설비가 허가 응답의 규격으로 판정(J19)"));
        e.Add(new("PresentMask", EW, 240, 2, E, PlcType.UInt32, U32 + ", 비트 p−1 = 자리 p", 1, "1 = 그 자리에 측정이 있음. 0인 자리는 보내지 않음"));
        Summary(e, 242, PlcMapKind.Tray, "트레이 요약 4값. 칸의 특성은 공정별(3.7절): P08 이슬점, P11 박리 표본, P13·P16·P21 온도 평균·최소·최대·시간 [가정]");
        Report(e, 251, "보고 코드. 경보 코드(3.8절)");
        Checksum(e, EW, 261, 0);
        ProcessHost(e, 272, PlcMapKind.Tray);
        return new PlcMap("TrayV2", PlcMapKind.Tray, e, bitCount: 32, wordCount: 303, equipmentWords: new WordRange(0, 262), hostWords: new WordRange(272, 31));
    }

    static PlcMap BuildCrane()
    {
        const PlcArea EW = PlcArea.EquipmentWords, HW = PlcArea.HostWords;
        const PlcWriter E = PlcWriter.Equipment, H = PlcWriter.Host;
        var e = M1Head(recipe: false);
        e.Add(new("FromLocation", EW, 27, 6, E, PlcType.Ascii, "ASCII 12자", 1, "이동 요청의 집는 위치 예 FILL-1-PORT. FIFO 출고는 구역 이름 WH-1"));
        e.Add(new("ToLocation", EW, 33, 6, E, PlcType.Ascii, "ASCII 12자", 1, "내려놓음 보고의 위치 예 RACK-01-P03, DOCK-1"));
        Report(e, 39, "보고 코드. 경보 코드(3.8절)");
        Checksum(e, EW, 49, 0);
        e.Add(new("HostSeqEcho", HW, 64, 2, H, PlcType.UInt32, U32, 1, "응답하는 요청의 seq를 되돌려 씀"));
        e.Add(new("HostResultCode", HW, 66, 1, H, PlcType.UInt16, "uint16", 1, "0 허가, 1 거부"));
        e.Add(new("HostRejectCode", HW, 67, 1, H, PlcType.UInt16, "uint16", 1, "거부 번호(3.5절). 허가면 0"));
        e.Add(new("DestLocation", HW, 68, 6, H, PlcType.Ascii, "ASCII 12자", 1, "허가 응답의 목적지(MCS가 고른 빈 위치). 거부면 빈칸"));
        e.Add(new("DestCarrierCode", HW, 74, 4, H, PlcType.Ascii, "ASCII 8자", 1, "허가 응답의 트레이. FIFO 출고에서 MCS가 고른 트레이"));
        Checksum(e, HW, 78, 64);
        return new PlcMap("CraneV1", PlcMapKind.Crane, e, bitCount: 32, wordCount: 79, equipmentWords: new WordRange(0, 50), hostWords: new WordRange(64, 15));
    }
}
