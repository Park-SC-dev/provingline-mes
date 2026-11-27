using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace Contracts.Tests;

/// <summary>
/// Task 9: the M1 maps of the five equipment types (roll, batch, single and long on one tray map, crane), the tag unit conversion and the reject numbers (J9, J12, J19, J20, J22, J36).
/// The addresses are written once in PlcMap and once in docs/plc-map.md; Docs_tables_match_the_maps keeps the two the same.
/// </summary>
public class PlcMapV2Tests
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static readonly TheoryData<string> Types = ["roll", "batch", "single", "long", "logistics"];
    static readonly PlcMap[] M1Maps = [PlcMap.Roll, PlcMap.Batch, PlcMap.Tray, PlcMap.Crane];

    static string Root { get; } = FindRoot();

    static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "ProvingLine.slnx"))) return d.FullName;
        throw new DirectoryNotFoundException("저장소 루트(ProvingLine.slnx)를 찾지 못했습니다.");
    }

    static JsonElement Config() => JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "config", "line1.json"))).RootElement;

    // ───────────── layout ─────────────

    [Theory]
    [InlineData("roll", PlcMapKind.Roll)]
    [InlineData("batch", PlcMapKind.Batch)]
    [InlineData("single", PlcMapKind.Tray)]
    [InlineData("long", PlcMapKind.Tray)]
    [InlineData("logistics", PlcMapKind.Crane)]
    public void Each_equipment_type_has_its_map(string type, PlcMapKind kind)
    {
        Assert.Equal(kind, PlcMap.For(type).Kind);
        Assert.Throws<ArgumentException>(() => PlcMap.For("stacker"));
    }

    [Fact]
    public void Maps_have_no_overlapping_fields()
    {
        foreach (var map in M1Maps)
        {
            var bits = map.Entries.Where(e => e.Area is PlcArea.EquipmentBits or PlcArea.HostBits).ToList();
            Assert.Equal(bits.Count, bits.Select(b => b.Address).Distinct().Count());
            Assert.All(bits, b => Assert.Equal(b.Area == PlcArea.EquipmentBits ? PlcWriter.Equipment : PlcWriter.Host, b.Writer));
            Assert.All(bits, b => Assert.InRange(b.Address, 0, map.BitCount - 1));

            // Words: no two entries share a word, each sits in its writer's area, and together they cover each area word for word (no unowned hole inside a record).
            foreach (var (area, range) in new[] { (PlcArea.EquipmentWords, map.EquipmentWords), (PlcArea.HostWords, map.HostWords) })
            {
                var words = map.Entries.Where(e => e.Area == area).OrderBy(e => e.Address).ToList();
                Assert.All(words, w => Assert.Equal(area == PlcArea.EquipmentWords ? PlcWriter.Equipment : PlcWriter.Host, w.Writer));
                Assert.All(words, w => Assert.Equal(0, w.Length % w.Count));
                var next = range.Start;
                foreach (var w in words)
                {
                    Assert.True(w.Address == next, $"{map.Name}.{w.Name}: 주소 {w.Address}, 앞 칸이 끝난 다음 주소 {next}");
                    next = w.Address + w.Length;
                }
                Assert.Equal(range.Start + range.Length, next);
            }
            Assert.True(map.EquipmentWords.Start + map.EquipmentWords.Length <= map.HostWords.Start, map.Name);
            Assert.Equal(map.HostWords.Start + map.HostWords.Length, map.WordCount);

            // The head keeps the M0 addresses (brief): one decoder reads the head of every map the same way.
            foreach (var name in new[] { "Seq", "CarrierCode", "LotCode", "StepCode", "ResultCode", "RejectCode", "QtyGood", "QtyBad", "FactoryTs" })
            {
                Assert.Equal(PlcMap.StackerV1.Word(name).Address, map.Word(name).Address);
                Assert.Equal(PlcMap.StackerV1.Word(name).Length, map.Word(name).Length);
            }
            foreach (var name in new[] { "TrackInReq", "TrackOutReq", "Heartbeat", "Alarm", "TrackInAck", "TrackInNg", "TrackOutAck", "HostHeartbeat" })
                Assert.Equal(PlcMap.StackerV1.Bit(name).Address, map.Bit(name).Address);
            Assert.Equal("EquipmentChecksum", map.Entries.Single(e => e.Area == PlcArea.EquipmentWords && e.Address == map.EquipmentChecksumAddress).Name);
            Assert.Equal("HostChecksum", map.Entries.Single(e => e.Area == PlcArea.HostWords && e.Address == map.HostChecksumAddress).Name);
        }
    }

    [Fact]
    public void Type_areas_hold_what_each_type_reports()
    {
        // ToolCode is 10 characters now (DIE-C2-B does not fit the M0 three words) and only the notcher's map has it.
        Assert.Equal(5, PlcMap.Roll.Word("ToolCode").Length);
        Assert.Equal(6, PlcMap.Roll.Word("InputCodes").Count);
        Assert.Equal(60, PlcMap.Roll.Word("InputCodes").Length);
        Assert.Equal(6, PlcMap.Roll.Word("InputQty").Count);      // P03 sends input quantities like P01 (Task 7 rule)
        Assert.Equal(6, PlcMap.Batch.Word("InputQty").Count);
        Assert.Equal(24, PlcMap.Tray.Word("Cells").Count);
        Assert.Equal(144, PlcMap.Tray.Word("Cells").Length);
        Assert.Equal(6, PlcMap.Crane.Word("FromLocation").Length);
        Assert.Equal(6, PlcMap.Crane.Word("DestLocation").Length);
        Assert.False(PlcMap.Tray.Has("QtyAbort"));                // a tray Track-out has no abort quantity (Task 7: 0)
        Assert.False(PlcMap.Tray.Has("ToolCode"));
        Assert.True(PlcMap.Batch.Has("ToEquipmentCode"));
        Assert.True(PlcMap.Batch.Has("GroupCode"));
        foreach (var map in M1Maps)
        {
            Assert.True(map.Has("ReportCode"), map.Name);
            Assert.Equal(PlcType.UInt32, map.Word("HostSeqEcho").Type);
        }
        foreach (var map in new[] { PlcMap.Roll, PlcMap.Batch, PlcMap.Tray })
        {
            Assert.Equal(2, map.Word("RetryAfterS").Length);
            Assert.Equal((PlcMap.MaxLimitSlots(map.Kind), 7), (map.Word("Limits").Count, map.Word("Limits").ElementLength));
        }
        Assert.Equal((3, 1, 1, 0, 0), (PlcMap.MaxLimitSlots(PlcMapKind.Tray), PlcMap.MaxLimitSlots(PlcMapKind.Roll), PlcMap.MaxLimitSlots(PlcMapKind.Batch),
            PlcMap.MaxLimitSlots(PlcMapKind.Crane), PlcMap.MaxLimitSlots(PlcMapKind.StackerV1)));
        Assert.True(PlcMap.Tray.Has("SortOutMask"));          // only P23 sorts cells out, and only a tray machine has cells
        Assert.False(PlcMap.Roll.Has("SortOutMask"));
        Assert.False(PlcMap.Batch.Has("SortOutMask"));
    }

    [Fact]
    public void Checksum_covers_every_equipment_word()
    {
        foreach (var map in M1Maps)
        {
            var m = new PlcMemory(map.BitCount, map.WordCount);
            EquipmentRecord.Write(new PlcView(m, PlcWriter.Equipment, map), map, Sample.ResultRecord(map));
            Assert.True(map.IsEquipmentRecordConsistent(m), map.Name);
            Assert.All(map.Entries.Where(e => e.Area == PlcArea.EquipmentWords && e.Name != "EquipmentChecksum"),
                e => Assert.True(e.End < map.EquipmentChecksumAddress, $"{map.Name}.{e.Name}"));
            for (var a = map.EquipmentWords.Start; a < map.EquipmentChecksumAddress; a++)
            {
                var copy = new PlcMemory(map.BitCount, map.WordCount);
                copy.Load(m.GetBits(), m.GetWords(0, m.WordCount));
                copy.SetWords(a, new[] { (ushort)(copy.GetWord(a) ^ 0x0101) });
                Assert.False(map.IsEquipmentRecordConsistent(copy), $"{map.Name}: 워드 {a}를 바꿔도 체크섬이 맞습니다");
            }
        }
    }

    // ───────────── round trips ─────────────

    [Fact]
    public void Tray_record_roundtrip_24_cells()
    {
        // Default scales: three decimals (×1000), OCV five (×100,000, V, 10 µV since P2 Task 3). Every value below has exactly that many digits and must come back as the same double.
        foreach (var (op, characteristic, digits) in new[] { (12, "fill_g", 3), (22, "ocv2_v", 5) })
        {
            var map = PlcMap.Tray;
            var step = Math.Pow(10, -digits);
            var cells = Enumerable.Range(1, 24).Select(p => new CellReading(p, p % 7 == 0 ? "NG" : "OK",
                p == 5 ? null : Math.Round((op == 22 ? 3.47 : 200.0) + p * 13 * step, digits),
                p % 3 == 0 ? null : Math.Round(-32.767 + p * 1.001, 3), p == 24 ? 32.767 : Math.Round(p * 0.111, 3),
                p % 4 == 0 ? null : Math.Round(p * -0.507, 3), p == 1 ? -32.767 : p % 5 == 0 ? null : Math.Round(10 + p * 0.019, 3))).ToList();
            var record = Sample.Base(map, seq: 184, op: op, result: PlcMap.ResultNg) with
            {
                CarrierCode = "T-00412", QtyGood = 21, QtyBad = 3, FirstUnitNo = 98_123, Cells = cells,
                CoilSwitches = op == 12 ? null : [new("C", 7, 13), new("A", 20, 0)],
            };
            var words = Sample.Words(map, record);
            var back = EquipmentRecord.Decode(map, words);
            var q = JsonSerializer.Deserialize<TrackOutRequest>(back.ResultBody("OCV-1"), Json)!;

            Assert.Equal(characteristic, PlcUnits.CellCharacteristic(op));
            Assert.Equal(24, q.Cells!.Count);
            for (var i = 0; i < 24; i++)
            {
                Assert.Equal(cells[i].Pos, q.Cells[i].Pos);
                Assert.Equal(cells[i].Result, q.Cells[i].Result);
                Assert.Equal(cells[i].ValueNum, q.Cells[i].ValueNum); // exact, not within a tolerance
                Assert.Equal(cells[i].Extra1, q.Cells[i].Extra1);
                Assert.Equal(cells[i].Extra2, q.Cells[i].Extra2);
                Assert.Equal(cells[i].Extra3, q.Cells[i].Extra3);
                Assert.Equal(cells[i].Extra4, q.Cells[i].Extra4);
            }
            Assert.Equal(98_123L, q.FirstUnitNo);
            Assert.Equal(0, q.QtyAbort);
            Assert.Equal(op == 12 ? null : "C|7|13;A|20|0", q.CoilSwitches is null ? null : string.Join(';', q.CoilSwitches.Select(s => $"{s.Pole}|{s.Pos}|{s.SheetsFromFirst}")));
            Assert.Null(q.Summary); // P12 and P22 have no Summary slot; a tray summary's round trip is Summary_roundtrips_on_the_slots_of_its_operation
            Assert.Equal(new TrackOutRequest("OCV-1:000184", "OCV-1", 184, Sample.Lot, op, 21, 3, Sample.Ts), q with { Cells = null, CoilSwitches = null, Summary = null, FirstUnitNo = null });
        }
    }

    [Fact]
    public void Tray_cells_that_are_not_there_decode_as_absent()
    {
        var map = PlcMap.Tray;
        var record = Sample.Base(map, seq: 9, op: 12, result: PlcMap.ResultOk) with { Cells = [new(3, "OK", 200.5, null, null), new(17, "NG", 210.25, null, null)] };
        var q = JsonSerializer.Deserialize<TrackOutRequest>(EquipmentRecord.Decode(map, Sample.Words(map, record)).ResultBody("FILL-1"), Json)!;
        Assert.Equal("3|OK|200.5;17|NG|210.25", string.Join(';', q.Cells!.Select(c => $"{c.Pos}|{c.Result}|{c.ValueNum!.Value.ToString(CultureInfo.InvariantCulture)}")));
        // An empty area is absent: no cells, no switches, no summary, no first number (TrackOutService treats empty and absent the same).
        var empty = JsonSerializer.Deserialize<TrackOutRequest>(EquipmentRecord.Decode(map, Sample.Words(map, Sample.Base(map, 10, 9, PlcMap.ResultOk))).ResultBody("HIPOT-1"), Json)!;
        Assert.Null(empty.Cells);
        Assert.Null(empty.CoilSwitches);
        Assert.Null(empty.Summary);
        Assert.Null(empty.FirstUnitNo);
        Assert.Null(empty.Inputs);
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void Every_type_roundtrips_its_records(string type)
    {
        var map = PlcMap.For(type);
        var code = Sample.EquipmentOf(map);
        foreach (var (record, expected) in Sample.Exchange(map))
        {
            var back = EquipmentRecord.Decode(map, Sample.Words(map, record));
            var body = record.ResultCode switch
            {
                PlcMap.ResultRequest => back.RequestBody(code),
                PlcMap.ResultStarted => back.StartBody(code),
                _ => back.ResultBody(code),
            };
            Assert.Equal(JsonSerializer.Serialize(expected(code), expected(code).GetType(), Json), Encoding.UTF8.GetString(body));
        }
    }

    [Fact]
    public void Inputs_without_quantities_decode_as_absent()
    {
        // A roll Track-out that names its input but reports no quantity area (P07 keeps the slit roll it declared): no inputs at all, not "used 0".
        var map = PlcMap.Roll;
        var record = Sample.Base(map, 3, 7, PlcMap.ResultOk) with { QtyGood = 30_000, ToolCode = "DIE-C2-B", InputCodes = ["SLIT-C-000048"] };
        var words = Sample.Words(map, record);
        var back = EquipmentRecord.Decode(map, words);
        Assert.Null(back.InputQty);
        Assert.Equal(["SLIT-C-000048"], back.InputCodes!);
        Assert.Null(JsonSerializer.Deserialize<TrackOutRequest>(back.ResultBody("NOTCH-C2"), Json)!.Inputs);
        Assert.Equal(words, Sample.Words(map, back)); // encode → decode → encode is the same words

        // A Track-in with codes has no quantities either.
        var trackIn = EquipmentRecord.Decode(PlcMap.Batch, Sample.Words(PlcMap.Batch, Sample.Base(PlcMap.Batch, 1, 1, PlcMap.ResultRequest) with { InputCodes = ["ML-NCM-01", "ML-CB-02"] }));
        Assert.Null(trackIn.InputQty);

        // A quantity of 0 next to a real one is what the machine wrote: it goes to MES, which refuses it.
        var partial = EquipmentRecord.Decode(map, Sample.Words(map, Sample.Base(map, 5, 3, PlcMap.ResultOk) with { InputCodes = ["SLY-C-000012", "ML-AL-FOIL-07"], InputQty = [5, 0] }));
        Assert.Equal([5.0, 0.0], partial.InputQty!);
        Assert.Equal("SLY-C-000012|5;ML-AL-FOIL-07|0", string.Join(';', JsonSerializer.Deserialize<TrackOutRequest>(partial.ResultBody("COAT-C1"), Json)!.Inputs!.Select(i => $"{i.UnitCode}|{i.Qty.ToString(CultureInfo.InvariantCulture)}")));
    }

    [Fact]
    public void Writing_a_field_the_map_does_not_have_is_refused()
    {
        Assert.Throws<ArgumentException>(() => EquipmentRecord.Encode(PlcMap.Roll, Sample.Base(PlcMap.Roll, 1, 3, PlcMap.ResultOk) with { Cells = [new(1, "OK", 1, null, null)] }));
        Assert.Throws<ArgumentException>(() => EquipmentRecord.Encode(PlcMap.Tray, Sample.Base(PlcMap.Tray, 1, 8, PlcMap.ResultOk) with { ToolCode = "DIE-C2-B" }));
        Assert.Throws<ArgumentException>(() => EquipmentRecord.Encode(PlcMap.Batch, Sample.Base(PlcMap.Batch, 1, 1, PlcMap.ResultRequest) with { InputCodes = ["A", "B", "C", "D", "E", "F", "G"] }));
        Assert.Throws<ArgumentOutOfRangeException>(() => EquipmentRecord.Encode(PlcMap.Tray, Sample.Base(PlcMap.Tray, 1, 12, PlcMap.ResultOk) with { Cells = [new(1, "OK", null, 32.768, null)] })); // int16 at ×1000
        Assert.Throws<ArgumentException>(() => EquipmentRecord.Encode(PlcMap.Tray, Sample.Base(PlcMap.Tray, 1, 12, PlcMap.ResultOk) with { Summary = [new("line_speed_m_min", 1)] }));
    }

    // ───────────── codes and units ─────────────

    [Theory]
    [InlineData("STACK-0098123", "InputCodes")]
    [InlineData("CELL-00098123", "InputCodes")]
    [InlineData("COIL-C-000231", "InputCodes")]
    [InlineData("COIL-C-000231", "NewUnitCode")]
    [InlineData("ML-ELECTROLYTE-58", "InputCodes")]
    [InlineData("LOT-SLIT-C-000048", "LotCode")]
    [InlineData("DIE-C2-B", "ToolCode")]
    [InlineData("DRY-000012", "GroupCode")]
    [InlineData("TANK-1", "ToEquipmentCode")]
    [InlineData("RACK-01-P03", "FromLocation")]
    [InlineData("HIPOT-1-PORT", "FromLocation")]
    [InlineData("HIPOT-1-PORT", "ToLocation")]
    [InlineData("WH-0001", "ToLocation")]
    [InlineData("T-00412", "CarrierCode")]
    [InlineData("PROBE_CONTACT_FAIL", "ReportCode")]
    public void Codes_fit_their_areas(string code, string area)
    {
        var maps = M1Maps.Where(m => m.Has(area)).ToList();
        Assert.NotEmpty(maps);
        foreach (var map in maps)
        {
            var e = map.Word(area);
            Assert.True(code.Length <= e.ElementLength * 2, $"{map.Name}.{area}: {code}");
            var record = Sample.Base(map, 1, 8, PlcMap.ResultRequest) with { };
            record = area switch
            {
                "InputCodes" => record with { InputCodes = [code] },
                "NewUnitCode" => record with { NewUnitCode = code },
                "LotCode" => record with { LotCode = code },
                "ToolCode" => record with { ToolCode = code },
                "GroupCode" => record with { GroupCode = code },
                "ToEquipmentCode" => record with { ToEquipmentCode = code },
                "FromLocation" => record with { FromLocation = code },
                "ToLocation" => record with { ToLocation = code },
                "CarrierCode" => record with { CarrierCode = code },
                "ReportCode" => record with { ReportCode = code },
                _ => throw new ArgumentOutOfRangeException(area),
            };
            var back = EquipmentRecord.Decode(map, Sample.Words(map, record));
            var read = area switch
            {
                "InputCodes" => back.InputCodes?.Single(),
                "NewUnitCode" => back.NewUnitCode,
                "LotCode" => back.LotCode,
                "ToolCode" => back.ToolCode,
                "GroupCode" => back.GroupCode,
                "ToEquipmentCode" => back.ToEquipmentCode,
                "FromLocation" => back.FromLocation,
                "ToLocation" => back.ToLocation,
                "CarrierCode" => back.CarrierCode,
                "ReportCode" => back.ReportCode,
                _ => null,
            };
            Assert.Equal(code, read);
        }
        // One more character than the area holds is refused before anything is written, never cut.
        var widest = maps.Max(m => m.Word(area).ElementLength * 2);
        Assert.Throws<ArgumentException>(() => AsciiWords.Encode(new string('X', widest + 1), widest / 2));
    }

    [Fact]
    public void Config_alarm_codes_fit_the_report_area()
    {
        var widest = PlcMap.Tray.Word("ReportCode").Length * 2;
        foreach (var a in Config().GetProperty("alarms").EnumerateArray())
            Assert.True(a.GetProperty("code").GetString()!.Length <= widest, a.GetProperty("code").GetString());
    }

    [Fact]
    public void Gateway_converts_raw_words_to_canonical_units()
    {
        // process-units chapter 9: the same line speed reported two ways, and OCV in two different tag units. The canonical unit is mdm.characteristics.uom (V for ocv*_v).
        Assert.Equal("m/min", PlcUnits.CanonicalUnit("line_speed_m_min"));
        Assert.Equal("V", PlcUnits.CanonicalUnit("ocv1_v"));
        Assert.Equal("V", PlcUnits.CanonicalUnit("ocv2_v"));

        double Speed(double scale, string unit, int raw)
        {
            var map = PlcMap.Roll.WithScales(new Dictionary<string, (double, string)> { ["line_speed_m_min"] = (scale, unit) });
            var record = Sample.Base(map, 5, 5, PlcMap.ResultOk) with { Summary = [new("line_speed_m_min", 0)] }; // P05 slot 2 is line_speed_m_min
            var words = Sample.Words(map, record);
            var at = map.SummaryEntry(5, 2).Address;
            words[at] = (ushort)(raw >> 16); words[at + 1] = (ushort)raw; // what the machine's tag holds
            return EquipmentRecord.Decode(map, words).Summary!.Single(s => s.Characteristic == "line_speed_m_min").Value;
        }
        Assert.Equal(90.00, Speed(100, "m/min", 9000));   // 9000 × 0.01 m/min
        Assert.Equal(90.00, Speed(10, "m/s", 15));         // 15 × 0.1 m/s = 1.5 m/s = 90 m/min

        double Ocv(int op, string characteristic, double scale, string unit, int raw)
        {
            var map = PlcMap.Tray.WithScales(new Dictionary<string, (double, string)> { [characteristic] = (scale, unit) });
            var record = Sample.Base(map, 6, op, PlcMap.ResultOk) with { Cells = [new(1, "OK", 0, null, null)] };
            var words = Sample.Words(map, record);
            var at = map.Word("Cells").Address;
            words[at] = (ushort)(raw >> 16); words[at + 1] = (ushort)raw;
            return EquipmentRecord.Decode(map, words).Cells!.Single().ValueNum!.Value;
        }
        Assert.Equal(3.65123, Ocv(20, "ocv1_v", 100_000, "V", 365_123)); // OCV-1: 10 µV counts
        Assert.Equal(3.6512, Ocv(20, "ocv1_v", 10_000, "V", 36_512));   // a 0.1 mV tag (OCV-1 before P2 Task 3)
        Assert.Equal(3.6512, Ocv(20, "ocv1_v", 10, "mV", 36_512));      // the same tag read as 0.1 mV in mV
        Assert.Equal(3.6512, Ocv(22, "ocv2_v", 1, "uV", 3_651_200));    // OCV-2: µV counts
        // the weld time of TAB-1 in ms ×10, of TAB-2 in s ×100,000 (raw × 1000 / scale): both P10's upper limit 441.2 ms
        Assert.Equal(441.2, Ocv(10, "weld_time_ms", 10, "ms", 4_412));
        Assert.Equal(441.2, Ocv(10, "weld_time_ms", 100_000, "s", 44_120));

        // Decoding divides by the power of ten; multiplying by 0.1 would give 206.20000000000002.
        var stack = PlcMap.Tray.WithScales(new Dictionary<string, (double, string)> { ["align_mean_um"] = (10, "um") }).CellValueEntry(8);
        Assert.Equal(206.2, PlcUnits.ToCanonical(2062, stack));
        Assert.NotEqual(206.2, 2062 * 0.1);
        Assert.Equal(2062L, PlcUnits.ToRaw(206.2, stack));
        Assert.Equal(206.2, PlcUnits.Quantize(206.24, stack));
        Assert.Equal(206.3, PlcUnits.Quantize(206.25, stack));
    }

    [Fact]
    public void Scales_must_be_powers_of_ten_in_a_unit_that_converts()
    {
        PlcMap With(string ch, double scale, string unit) => PlcMap.Tray.WithScales(new Dictionary<string, (double, string)> { [ch] = (scale, unit) });
        Assert.Equal(new PlcScale(100_000, "V"), PlcMap.Tray.Scales["ocv2_v"]); // 10 µV
        Assert.Equal(new PlcScale(1000, "g"), PlcMap.Tray.Scales["fill_g"]);
        Assert.Equal(new PlcScale(1, "uV"), With("ocv2_v", 1, "uV").Scales["ocv2_v"]);
        Assert.Throws<ArgumentException>(() => With("ocv2_v", 0.1, "V"));
        Assert.Throws<ArgumentException>(() => With("ocv2_v", 25, "V"));
        Assert.Throws<ArgumentException>(() => With("ocv2_v", 10, "g"));     // no way from g to V
        Assert.Throws<ArgumentException>(() => With("ocv_v", 10, "V"));      // a typo is not a new characteristic
        Assert.Equal(new PlcScale(100_000, "V"), PlcMap.Tray.Scales["ocv2_v"]); // the shared map is unchanged
    }

    [Fact]
    public void Config_scales_build_a_map_for_every_equipment()
    {
        foreach (var e in Config().GetProperty("equipment").EnumerateArray())
        {
            var map = PlcMap.ForConfig(e);
            Assert.Equal(PlcMap.For(e.GetProperty("type").GetString()!).Kind, map.Kind);
            foreach (var s in e.GetProperty("scales").EnumerateArray())
                Assert.Equal(new PlcScale(s.GetProperty("scale").GetDouble(), s.GetProperty("unit").GetString()!), map.Scales[s.GetProperty("characteristic").GetString()!]);
        }
        // a scale without its tag unit is refused, not read as the canonical unit
        using var bad = JsonDocument.Parse("""{"code":"X","type":"single","scales":[{"characteristic":"fill_g","scale":100}]}""");
        Assert.Throws<ArgumentException>(() => PlcMap.ForConfig(bad.RootElement));
    }

    /// <summary>
    /// J9 at run time (controller ruling): some judging machines of line 1 report in another tag unit than the canonical one [가정]. Each such machine has a sibling
    /// (same type, same operations) in the canonical unit. The raw words of the two differ, and the same reading comes back as the same double from both:
    /// the canonical value MES judges with.
    /// </summary>
    [Fact]
    public void Line_config_machines_in_other_tag_units_decode_to_the_canonical_value()
    {
        var machines = Config().GetProperty("equipment").EnumerateArray().Select(e => (
            Code: e.GetProperty("code").GetString()!, Type: e.GetProperty("type").GetString()!,
            Ops: e.GetProperty("ops").EnumerateArray().Select(o => o.GetInt32()).ToArray(), Map: PlcMap.ForConfig(e),
            Odd: e.GetProperty("scales").EnumerateArray().Where(s => s.GetProperty("unit").GetString() != PlcUnits.CanonicalUnit(s.GetProperty("characteristic").GetString()!))
                .Select(s => s.GetProperty("characteristic").GetString()!).ToList())).ToList();
        var odd = machines.Where(m => m.Odd.Count > 0).ToList();
        Assert.True(odd.Count >= 3, $"태그 단위가 기준 단위와 다른 설비 {odd.Count}대");
        var means = Config().GetProperty("measure").EnumerateArray().Where(m => !m.TryGetProperty("slot", out var sl) || sl.GetInt32() == 0).ToDictionary(m => m.GetProperty("op").GetInt32(), m => m.GetProperty("mean").GetDouble());
        var checkedOps = 0;
        foreach (var m in odd)
        {
            var sibling = machines.First(x => x.Type == m.Type && x.Ops.SequenceEqual(m.Ops) && x.Odd.Count == 0);
            foreach (var op in m.Ops.Where(op => PlcUnits.CellCharacteristic(op) is { } ch && m.Odd.Contains(ch)))
            {
                var (mine, theirs) = (m.Map.CellValueEntry(op), sibling.Map.CellValueEntry(op));
                // a reading both tags can hold: on the coarser of the two grids, around the measurement mean
                var step = Math.Max(1 / Canonical(mine), 1 / Canonical(theirs));
                foreach (var k in new[] { -7, -1, 0, 1, 3, 250 })
                {
                    var v = PlcUnits.Quantize(means[op] + k * step, Coarser(mine, theirs));
                    var (a, b) = (Decode(m.Map, op, v), Decode(sibling.Map, op, v));
                    Assert.NotEqual(a.Raw, b.Raw);                 // the tags really differ
                    Assert.Equal(v, a.Value);                      // and both come back as the canonical value
                    Assert.Equal(b.Value, a.Value);
                }
                checkedOps++;
            }
        }
        Assert.True(checkedOps >= 3, $"확인한 공정 {checkedOps}개");

        // raw counts per canonical unit of a cell entry
        static double Canonical(PlcEntry e) => PlcUnits.ToRaw(1, e);
        static PlcEntry Coarser(PlcEntry a, PlcEntry b) => Canonical(a) <= Canonical(b) ? a : b;
        static (int Raw, double Value) Decode(PlcMap map, int op, double v)
        {
            var words = Sample.Words(map, Sample.Base(map, 1, op, PlcMap.ResultOk) with { CarrierCode = "T-00412", Cells = [new(1, "OK", v, null, null)] });
            var at = map.Word("Cells").Address;
            return ((words[at] << 16) | words[at + 1], EquipmentRecord.Decode(map, words).Cells!.Single().ValueNum!.Value);
        }
    }

    [Fact]
    public void Cell_characteristics_are_the_config_measurements()
    {
        // measure[] is keyed by (op, characteristic) and names its slot (0 = the cell value when absent); PlcUnits.CellSlots is the same table, slot k at index k.
        // only the cell rows (area "cell" or absent); summary rows are Summary_measurements_of_the_config_sit_on_their_slots
        var measure = Config().GetProperty("measure").EnumerateArray()
            .Where(m => !m.TryGetProperty("area", out var a) || a.GetString() == "cell")
            .Select(m => (Op: m.GetProperty("op").GetInt32(), Slot: m.TryGetProperty("slot", out var s) ? s.GetInt32() : 0, Ch: m.GetProperty("characteristic").GetString()!))
            .OrderBy(x => x.Op).ThenBy(x => x.Slot).ToList();
        var slots = PlcUnits.CellSlots.OrderBy(x => x.Key).SelectMany(x => x.Value.Select((ch, k) => (Op: x.Key, Slot: k, Ch: ch))).ToList();
        Assert.Equal(measure, slots);
        Assert.All(measure, m => Assert.NotNull(PlcUnits.CanonicalUnit(m.Ch)));
        Assert.All(PlcUnits.CellSlots, x => Assert.InRange(x.Value.Count, 1, 1 + PlcMap.MaxCellExtras));
        foreach (var (op, slot, ch) in measure) Assert.Equal(ch, PlcUnits.CellSlotCharacteristic(op, slot));
        Assert.All(PlcUnits.CellSlots, x => Assert.Equal(x.Value[0], PlcUnits.CellCharacteristic(x.Key)));
        Assert.Null(PlcUnits.CellSlotCharacteristic(8, PlcMap.MaxCellExtras + 1));
        Assert.Null(PlcUnits.CellSlotCharacteristic(13, 0)); // aging reports no cell value
    }

    // ───────────── host answer ─────────────

    [Fact]
    public void Host_answer_carries_the_spec_row_retry_time_and_destination()
    {
        var tray = PlcMap.Tray.WithScales(new Dictionary<string, (double, string)> { ["ocv2_v"] = (1, "uV") });
        var allow = TrackInAnswer.FromResponse("""{"txnId":"OCV-2:000007","decision":"ALLOW","reasons":[],"recipeNo":3,"limits":[{"specLimitId":11,"characteristic":"ocv2_v","lsl":3.472,"usl":3.482,"slot":0}]}""");
        Assert.Equal([new SpecLimit(11, "ocv2_v", 3.472, 3.482, 0)], allow.Limits!);
        var m = new PlcMemory(tray.BitCount, tray.WordCount);
        HostAnswer.Write(new PlcView(m, PlcWriter.Host, tray), tray, 7, allow);
        Assert.True(tray.CanStart(m, 7));
        var limits = tray.Word("Limits");
        Assert.Equal(3_472_000, Int32At(m, limits.Address + 3)); // Lsl of the first slot, in the equipment's own tag unit, µV
        SameAnswer(allow, HostAnswer.Read(tray, m.GetWords(0, tray.WordCount), 22));

        var lower = TrackInAnswer.FromResponse("""{"txnId":"SEAL:000001","decision":"ALLOW","reasons":[],"recipeNo":1,"limits":[{"specLimitId":5,"characteristic":"seal_temp_c","lsl":185,"usl":null}]}""");
        HostAnswer.Write(new PlcView(m, PlcWriter.Host, tray), tray, 8, lower);
        SameAnswer(lower, HostAnswer.Read(tray, m.GetWords(0, tray.WordCount), 11));
        Assert.Equal(PlcUnits.NoInt32, Int32At(m, limits.Address + 5));

        var wait = TrackInAnswer.FromResponse("""{"txnId":"OCV-1:000009","decision":"REJECT","reasons":[{"code":"MIN_TIME","target":"lot:L","observed":"o","expected":"e"}],"recipeNo":null,"retryAfterS":5400}""");
        HostAnswer.Write(new PlcView(m, PlcWriter.Host, tray), tray, 9, wait);
        Assert.False(tray.CanStart(m, 9));
        Assert.Equal(HostAnswer.RejectNumber(ReasonCodes.MinTime), m.GetWord(tray.Word("HostRejectCode").Address));
        SameAnswer(wait, HostAnswer.Read(tray, m.GetWords(0, tray.WordCount), 20));
        Assert.Equal(5400L, wait.RetryAfterS);

        var crane = PlcMap.Crane;
        var move = TrackInAnswer.FromResponse("""{"txnId":"CRN-W1:000003","decision":"ALLOW","reasons":[],"carrierCode":"T-00412","toLocation":"DOCK-1","jobId":42}""");
        var c = new PlcMemory(crane.BitCount, crane.WordCount);
        HostAnswer.Write(new PlcView(c, PlcWriter.Host, crane), crane, 3, move);
        Assert.True(crane.CanStart(c, 3));
        var read = HostAnswer.Read(crane, c.GetWords(0, crane.WordCount), 0);
        Assert.Equal(("DOCK-1", "T-00412"), (read.DestLocation, read.DestCarrierCode));
        SameAnswer(move, read);
    }

    [Fact]
    public void A_limit_the_tag_cannot_hold_exactly_is_refused()
    {
        var tray = PlcMap.Tray.WithScales(new Dictionary<string, (double, string)> { ["align_mean_um"] = (10, "um") });
        var bad = TrackInAnswer.FromResponse("""{"txnId":"STK-1:000001","decision":"ALLOW","reasons":[],"recipeNo":1,"limits":[{"specLimitId":2,"characteristic":"align_mean_um","lsl":null,"usl":206.25}]}""");
        var m = new PlcMemory(tray.BitCount, tray.WordCount);
        Assert.Throws<HostAnswerRefusedException>(() => HostAnswer.Write(new PlcView(m, PlcWriter.Host, tray), tray, 1, bad));
        Assert.False(m.GetBit(tray.Bit("TrackInAck").Address)); // nothing was answered
    }

    static int Int32At(PlcMemory m, int address) => (int)(((uint)m.GetWord(address) << 16) | m.GetWord(address + 1));

    /// <summary>The words a host answer leaves in a fresh memory of map.</summary>
    static ushort[] Answer(PlcMap map, long seq, TrackInAnswer a)
    {
        var m = new PlcMemory(map.BitCount, map.WordCount);
        HostAnswer.Write(new PlcView(m, PlcWriter.Host, map), map, seq, a);
        return m.GetWords(0, map.WordCount);
    }

    /// <summary>The same answer: equal fields, and equal limits and positions item by item (the record compares its lists by reference).</summary>
    static void SameAnswer(TrackInAnswer expected, TrackInAnswer actual)
    {
        Assert.Equal(expected with { Limits = null, SortOut = null }, actual with { Limits = null, SortOut = null });
        Assert.Equal(expected.Limits, actual.Limits);
        Assert.Equal(expected.SortOut, actual.SortOut);
    }

    static SpecLimit L(int slot) => new(slot + 1, "align_mean_um", null, 206, slot);

    [Fact]
    public void Tray_v2_cell_block_has_four_extras()
    {
        var cells = PlcMap.Tray.Word("Cells");
        Assert.Equal(("TrayV2", 94, 144, 6, 303), (PlcMap.Tray.Name, cells.Address, cells.Length, cells.ElementLength, PlcMap.Tray.WordCount));
        Assert.Equal(("RollV3", 175, "BatchV2", 175), (PlcMap.Roll.Name, PlcMap.Roll.WordCount, PlcMap.Batch.Name, PlcMap.Batch.WordCount));
        Assert.Equal(4, PlcMap.MaxCellExtras);
        // extra k of a cell is the word after the value's two, k − 1 on: 94 + 6(p − 1) + 1 + k
        for (var k = 1; k <= PlcMap.MaxCellExtras; k++)
        {
            var e = PlcMap.Tray.CellExtraEntry(12, k);
            Assert.Equal((94 + 1 + k, 1, PlcType.Int16), (e.Address, e.Length, e.Type));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => PlcMap.Tray.CellExtraEntry(12, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => PlcMap.Tray.CellExtraEntry(12, PlcMap.MaxCellExtras + 1));
    }

    // ───────────── summary slots ─────────────

    static PlcEntry S => PlcMap.Roll.Word("Summary");

    [Fact]
    public void Roll_v3_has_eight_summary_slots() => Assert.Equal(("RollV3", 118, 16, 8, 175), (PlcMap.Roll.Name, S.Address, S.Length, S.Count, PlcMap.Roll.WordCount));

    [Fact]
    public void Summary_slots_are_per_operation()
    {
        Assert.Equal("loading_mg_cm2", PlcMap.Roll.SummaryEntry(3, 1).Characteristic); // P04 slot 1 is thickness_um
        Assert.Equal("thickness_um", PlcMap.Roll.SummaryEntry(4, 1).Characteristic);
        Assert.Equal("line_speed_m_min", PlcMap.Roll.SummaryEntry(5, 2).Characteristic);
        Assert.Equal("peel_n_15mm", PlcMap.Tray.SummaryEntry(11, 1).Characteristic);
        Assert.Equal((8, 4, 4, 0), (PlcMap.SummarySlotCount(PlcMapKind.Roll), PlcMap.SummarySlotCount(PlcMapKind.Batch), PlcMap.SummarySlotCount(PlcMapKind.Tray), PlcMap.SummarySlotCount(PlcMapKind.Crane)));
        // slot k is the int32 at Summary + 2(k − 1); a slot past the map's count, or slot 0, is no slot
        Assert.Equal(118 + 2 * 7, PlcMap.Roll.SummaryEntry(3, 8).Address);
        Assert.Throws<ArgumentOutOfRangeException>(() => PlcMap.Batch.SummaryEntry(1, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => PlcMap.Roll.SummaryEntry(3, 0));
        // every operation's list fits its map, and every name is a characteristic with a canonical unit (mdm.characteristics since 0016)
        foreach (var (op, slots) in PlcUnits.SummarySlots)
        {
            var kind = op switch { 3 or 4 or 5 or 7 => PlcMapKind.Roll, 1 or 6 => PlcMapKind.Batch, _ => PlcMapKind.Tray };
            Assert.InRange(slots.Count, 1, PlcMap.SummarySlotCount(kind));
            Assert.All(slots, ch => Assert.Contains(ch, PlcUnits.MdmCharacteristics));
        }
        Assert.Equal(["loading_mg_cm2", "loading_min_mg_cm2", "loading_max_mg_cm2", "loading_sd_mg_cm2", "loading_profiles", "thickness_um", "line_speed_m_min", "ng_length_m"], PlcUnits.SummarySlots[3]);
        Assert.Equal(["temp_avg_c", "temp_min_c", "temp_max_c", "duration_s"], PlcUnits.SummarySlots[16]);
        Assert.Equal(["curve_count"], PlcUnits.SummarySlots[15]);                         // P2 Task 5 (ruling G6): the charge curve files the P15 Track-out wrote
        Assert.Equal("curve_count", PlcMap.Tray.SummaryEntry(15, 1).Characteristic);
        Assert.Equal(new[] { 1, 3, 4, 5, 6, 7, 8, 11, 13, 15, 16, 21 }, PlcUnits.SummarySlots.Keys.Order());
    }

    [Fact]
    public void Summary_roundtrips_on_the_slots_of_its_operation()
    {
        // P03's eight values come back under their names, in slot order, whatever order they were written in
        var map = PlcMap.Roll;
        double[] values = [20.0, 19.625, 20.375, 0.125, 1000, 58.875, 60, 1.5];
        var summary = PlcUnits.SummarySlots[3].Select((ch, i) => new SummaryReading(ch, values[i])).Reverse().ToList();
        var back = EquipmentRecord.Decode(map, Sample.Words(map, Sample.Base(map, 7, 3, PlcMap.ResultOk) with { Summary = summary })).Summary!;
        Assert.Equal(PlcUnits.SummarySlots[3].Select((ch, i) => $"{ch}|{values[i].ToString(CultureInfo.InvariantCulture)}"),
            back.Select(s => $"{s.Characteristic}|{s.Value.ToString(CultureInfo.InvariantCulture)}"));
        Assert.Equal((ushort)0xFF, Sample.Words(map, Sample.Base(map, 7, 3, PlcMap.ResultOk) with { Summary = summary })[map.Word("SummaryMask").Address]);
        // the same name at another operation sits in another slot: line_speed_m_min is P03 slot 7 and P05 slot 2
        var p05 = Sample.Words(map, Sample.Base(map, 8, 5, PlcMap.ResultOk) with { Summary = [new("line_speed_m_min", 60)] });
        Assert.Equal((ushort)0b10, p05[map.Word("SummaryMask").Address]);
        Assert.Equal(60_000, (p05[map.SummaryEntry(5, 2).Address] << 16) | p05[map.SummaryEntry(5, 2).Address + 1]);
        // a characteristic the operation has no slot for is refused, never written to some slot
        Assert.Throws<ArgumentException>(() => EquipmentRecord.Encode(map, Sample.Base(map, 9, 7, PlcMap.ResultOk) with { Summary = [new("line_speed_m_min", 60)] }));
        // a tray operation's summary (P13 aging) round trips on the tray map
        var tray = PlcMap.Tray;
        var aging = EquipmentRecord.Decode(tray, Sample.Words(tray, Sample.Base(tray, 10, 13, PlcMap.ResultOk) with { Summary = [new("temp_avg_c", 25.125), new("duration_s", 960)] })).Summary!;
        Assert.Equal("temp_avg_c|25.125;duration_s|960", string.Join(';', aging.Select(s => $"{s.Characteristic}|{s.Value.ToString(CultureInfo.InvariantCulture)}")));
    }

    [Fact]
    public void Absent_summary_slot_decodes_as_absent_and_an_unnamed_one_is_not_dropped()
    {
        var tray = PlcMap.Tray;
        // P11 without its peel sample (nine trays in ten): SummaryMask 0, no summary at all
        Assert.Null(EquipmentRecord.Decode(tray, Sample.Words(tray, Sample.Base(tray, 1, 11, PlcMap.ResultOk))).Summary);
        // a mask bit on a slot the operation names nothing for (P11 has one slot): decoded under a name no operation has, so MES refuses it (CHECK_FAILED)
        var words = Sample.Words(tray, Sample.Base(tray, 2, 11, PlcMap.ResultOk) with { Summary = [new("peel_n_15mm", 95.5)] });
        words[tray.Word("SummaryMask").Address] = 0b11;
        var at = tray.SummaryEntry(11, 2).Address;
        words[at + 1] = 7;
        var back = EquipmentRecord.Decode(tray, words).Summary!;
        Assert.Equal(["peel_n_15mm|95.5", "summary.2|0.007"], back.Select(s => $"{s.Characteristic}|{s.Value.ToString(CultureInfo.InvariantCulture)}"));
        Assert.Null(PlcUnits.CanonicalUnit(back[1].Characteristic));
    }

    [Fact]
    public void Summary_measurements_of_the_config_sit_on_their_slots()
    {
        // measure[] rows with area "summary" (P11's peel sample in Task 1) name the slot PlcUnits.SummarySlots gives the characteristic at that operation
        var rows = Config().GetProperty("measure").EnumerateArray().Where(m => m.TryGetProperty("area", out var a) && a.GetString() == "summary").ToList();
        Assert.NotEmpty(rows);
        foreach (var m in rows)
        {
            var (op, ch, slot) = (m.GetProperty("op").GetInt32(), m.GetProperty("characteristic").GetString()!, m.GetProperty("slot").GetInt32());
            Assert.Equal(ch, PlcUnits.SummarySlots[op][slot - 1]);
            Assert.True(m.GetProperty("every").GetInt32() >= 1);
        }
        var peel = Assert.Single(rows, m => m.GetProperty("characteristic").GetString() == "peel_n_15mm");
        Assert.Equal((11, 1, 10, 95.0, 5.0), (peel.GetProperty("op").GetInt32(), peel.GetProperty("slot").GetInt32(), peel.GetProperty("every").GetInt32(),
            peel.GetProperty("mean").GetDouble(), peel.GetProperty("sd").GetDouble()));
    }

    [Fact]
    public void Host_answer_carries_limit_slots_and_sort_out()
    {
        // 이 태스크 시점의 특성(공정당 1개)으로. 슬롯 1·2 왕복은 T4 의 Host_answer_roundtrips_three_slots_of_p08
        var tray = PlcMap.Tray;
        var a = new TrackInAnswer(true, 1, 0) { Limits = [new(11, "align_mean_um", null, 206, 0)], SortOut = [3, 17] };
        var words = Answer(tray, 5, a);
        var back = HostAnswer.Read(tray, words, op: 8);
        Assert.Equal(a.Limits, back.Limits!);           // 슬롯 번호, 한계, 행 번호 그대로
        Assert.Equal([3, 17], back.SortOut!);
        Assert.Equal((1L << 2) | (1L << 16), tray.ReadUInt32(words, "SortOutMask"));
        // the first slot names its slot; the other two are empty: row 0, both limits "none"
        var l = tray.Word("Limits");
        Assert.Equal((ushort)0, words[l.Address + 2]);
        for (var k = 1; k < l.Count; k++)
        {
            var at = l.Address + k * l.ElementLength;
            Assert.Equal((0L, PlcUnits.NoInt32, PlcUnits.NoInt32), (((long)words[at] << 16) | words[at + 1], (int)(((uint)words[at + 3] << 16) | words[at + 4]), (int)(((uint)words[at + 5] << 16) | words[at + 6])));
        }
        var none = Answer(tray, 6, new TrackInAnswer(true, 1, 0));
        Assert.Equal(0L, tray.ReadUInt32(none, "SortOutMask"));   // SortOut 없음 = 0
        Assert.Null(HostAnswer.Read(tray, none, 8).Limits);
        Assert.Null(HostAnswer.Read(tray, none, 8).SortOut);
        // a refusal carries neither
        var refused = Answer(tray, 7, new TrackInAnswer(false, 0, 3) { Limits = a.Limits, SortOut = a.SortOut });
        Assert.Equal(0L, tray.ReadUInt32(refused, "SortOutMask"));
        Assert.Null(HostAnswer.Read(tray, refused, 8).Limits);
        // slots come back in slot order, whatever order MES listed them in
        SameAnswer(a, HostAnswer.Read(tray, Answer(tray, 8, a), 8));
        var shuffled = new TrackInAnswer(true, 1, 0) { Limits = [L(2), L(0)] };
        var words2 = Answer(tray, 9, shuffled);
        // written in slot order: the first limit slot holds slot 0 (row 1), the second slot 2 (row 3)
        Assert.Equal((1L, (ushort)0), (tray.ReadUInt32(words2, "Limits"), words2[l.Address + 2]));
        Assert.Equal((3L, (ushort)2), ((long)words2[l.Address + l.ElementLength] << 16 | words2[l.Address + l.ElementLength + 1], words2[l.Address + l.ElementLength + 2]));
        var back2 = HostAnswer.Read(tray, words2, 8).Limits!;
        Assert.Equal([0, 2], back2.Select(x => x.Slot));
        Assert.Equal([1, 3], back2.Select(x => x.SpecLimitId));
        Assert.Equal(L(0), back2[0]);
        Assert.Equal((null, 206d), (back2[1].Lsl, back2[1].Usl));
    }

    /// <summary>P08 reports three slots (align_mean_um, align_max_abs_um, sep_tension_n); a test-only answer limits all three and each comes back on its own slot.</summary>
    [Fact]
    public void Host_answer_roundtrips_three_slots_of_p08()
    {
        var tray = PlcMap.Tray;
        var a = new TrackInAnswer(true, 1, 0)
        {
            Limits = [new(1, "align_mean_um", -250, 250, 0), new(2, "align_max_abs_um", null, 400, 1), new(3, "sep_tension_n", 2, 10, 2)],
        };
        var back = HostAnswer.Read(tray, Answer(tray, 3, a), op: 8);
        Assert.Equal(a.Limits, back.Limits!);
        Assert.Equal(["align_mean_um", "align_max_abs_um", "sep_tension_n"], back.Limits!.Select(x => x.Characteristic));
    }

    /// <summary>
    /// A stored answer from before Task 2 (mes response_json replayed by the Gateway) has one "limit" object, not a "limits" list: it is the slot-0 row.
    /// When both are present the list wins.
    /// </summary>
    [Fact]
    public void Legacy_response_with_one_limit_maps_to_a_list()
    {
        const string legacy = """{"txnId":"OCV-1:000412","decision":"ALLOW","reasons":[],"recipeNo":3,"limit":{"specLimitId":10,"characteristic":"ocv2_v","lsl":3.472,"usl":3.482}}""";
        var a = TrackInAnswer.FromResponse(legacy);
        Assert.True(a.Allow);
        Assert.Equal([new SpecLimit(10, "ocv2_v", 3.472, 3.482, 0)], a.Limits!);
        const string both = """{"decision":"ALLOW","reasons":[],"recipeNo":3,"limit":{"specLimitId":10,"characteristic":"ocv2_v","usl":3.482},"limits":[{"specLimitId":11,"characteristic":"ocv2_v","usl":3.49,"slot":0}]}""";
        Assert.Equal(11, Assert.Single(TrackInAnswer.FromResponse(both).Limits!).SpecLimitId);
        Assert.Null(TrackInAnswer.FromResponse("""{"decision":"ALLOW","reasons":[],"recipeNo":3}""").Limits);
    }

    /// <summary>
    /// A limit slot whose Slot word names no cell slot (outside 0..4: a corrupted or newer host) reads back as a row on that slot with no characteristic,
    /// without throwing inside the equipment; LineMachine.Judge then makes every cell NG on it (Sim.Tests MeasureTests.Judge_makes_a_row_on_no_cell_slot_ng).
    /// </summary>
    [Fact]
    public void Limit_on_a_slot_word_past_the_cell_slots_reads_without_throwing()
    {
        var tray = PlcMap.Tray;
        var words = Answer(tray, 1, new TrackInAnswer(true, 1, 0) { Limits = [L(0)] });
        words[tray.Word("Limits").Address + 2] = 7;
        var row = Assert.Single(HostAnswer.Read(tray, words, 8).Limits!);
        Assert.Equal((1, "", 7), (row.SpecLimitId, row.Characteristic, row.Slot));
    }

    [Fact]
    public void Roll_and_batch_answers_carry_one_limit_slot()
    {
        foreach (var map in new[] { PlcMap.Roll, PlcMap.Batch })
        {
            var m = new PlcMemory(map.BitCount, map.WordCount);
            Assert.Throws<HostAnswerRefusedException>(() => HostAnswer.Write(new PlcView(m, PlcWriter.Host, map), map, 1, new TrackInAnswer(true, 1, 0) { Limits = [L(0), L(1)] }));
            Assert.False(m.GetBit(map.Bit("TrackInAck").Address)); // nothing was answered
            var one = Answer(map, 2, new TrackInAnswer(true, 1, 0) { Limits = [new(4, "burr_um", null, 12.5)] });
            Assert.Equal(4L, map.ReadUInt32(one, "Limits"));
        }
        // the tray holds three, never four; two rows for one slot cannot both be written either; a position past the tray is no position
        var tray = PlcMap.Tray;
        Assert.Throws<HostAnswerRefusedException>(() => Answer(tray, 1, new TrackInAnswer(true, 1, 0) { Limits = [L(0), L(1), L(2), L(3)] }));
        Assert.Throws<HostAnswerRefusedException>(() => Answer(tray, 1, new TrackInAnswer(true, 1, 0) { Limits = [L(0), L(0) with { SpecLimitId = 9 }] }));
        Assert.Throws<HostAnswerRefusedException>(() => Answer(tray, 1, new TrackInAnswer(true, 1, 0) { Limits = [L(PlcMap.MaxCellExtras + 1)] }));
        Assert.Throws<HostAnswerRefusedException>(() => Answer(tray, 1, new TrackInAnswer(true, 1, 0) { SortOut = [25] }));
    }

    [Fact]
    public void Extras_roundtrip_in_their_own_scale()
    {
        // 보조1~4가 그 특성의 배율로 int16에 들어갔다 나옴, 없는 보조는 null. No operation has an extra of its own yet (T4 adds them), so each extra is in the scale
        // its entry says: three decimals where the slot names no characteristic.
        var map = PlcMap.Tray;
        const int op = 12;
        static double R(double v) => Math.Round(v, 3); // values with three decimals, as the tag holds them
        var cells = Enumerable.Range(1, 24).Select(p => new CellReading(p, "OK", R(200 + p * 0.001),
            p % 2 == 0 ? null : R(1.25 * p), p % 3 == 0 ? null : R(-0.5 * p), p == 7 ? null : R(32.767 - p), p % 5 == 0 ? null : R(-32.767 + p * 0.003))).ToList();
        var record = Sample.Base(map, 31, op, PlcMap.ResultOk) with { CarrierCode = "T-00412", QtyGood = 24, Cells = cells };
        var words = Sample.Words(map, record);
        var back = EquipmentRecord.Decode(map, words).Cells!;
        Assert.Equal(cells, back);
        var c = map.Word("Cells");
        foreach (var cell in cells)
            for (var k = 1; k <= PlcMap.MaxCellExtras; k++)
            {
                var e = map.CellExtraEntry(op, k);
                var at = c.Address + 6 * (cell.Pos - 1) + 1 + k;
                Assert.Equal(cell.Slot(k) is { } v ? (short)PlcUnits.ToRaw(v, e) : PlcUnits.NoInt16, (short)words[at]);
            }
        Assert.Equal(cells[0].ValueNum, cells[0].Slot(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => cells[0].Slot(5));
        // a value the int16 cannot hold is refused, never clipped
        Assert.Throws<ArgumentOutOfRangeException>(() => EquipmentRecord.Encode(map, record with { Cells = [new(1, "OK", 1, null, null, null, 32.768)] }));
    }

    // ───────────── reject numbers ─────────────

    static IEnumerable<string> ContractCodes() =>
        new[] { typeof(ReasonCodes) }.SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static))
            .Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!).Distinct();

    [Fact]
    public void Every_reject_code_has_a_number()
    {
        var codes = ContractCodes().ToList();
        Assert.True(codes.Count >= 27, $"계약 코드 {codes.Count}개");
        var numbers = codes.ToDictionary(c => c, HostAnswer.RejectNumber);
        Assert.All(numbers, kv => Assert.True(kv.Value is not (0 or HostAnswer.UnknownCode or HostAnswer.RevokedCode), $"{kv.Key} → {kv.Value}"));
        Assert.Equal(codes.Count, numbers.Values.Distinct().Count());
        // The M0 numbers stay where they were.
        Assert.Equal((ushort)1, numbers[ReasonCodes.StepMismatch]);
        Assert.Equal((ushort)2, numbers[ReasonCodes.AlreadyRunning]);
        Assert.Equal((ushort)3, numbers[ReasonCodes.Hold]);
        Assert.Equal((ushort)4, numbers[ReasonCodes.EquipmentState]);
        Assert.Equal((ushort)5, numbers[ReasonCodes.NoLot]);
        Assert.Equal((ushort)6, numbers[ReasonCodes.TxnConflict]);
        Assert.Equal(HostAnswer.UnknownCode, HostAnswer.RejectNumber("SOMETHING_NEW"));
        Assert.Equal(HostAnswer.UnknownCode, HostAnswer.RejectNumber(null));
    }

    // ───────────── recipe at Track-in ─────────────

    /// <summary>
    /// The checksum is CRC-16/CCITT-FALSE (poly 0x1021, init 0xFFFF, no reflection, no final xor [가정]) over "{name}={target:R};" for each parameter in ordinal name
    /// order, ASCII: the order the parameters come in does not change it, and the empty set (an operation whose recipe has no parameter) is the CRC of nothing, 0xFFFF.
    /// The CRC itself is checked on the standard test string "123456789" (0x29B1).
    /// </summary>
    [Fact]
    public void Recipe_checksum_is_order_independent_and_known()
    {
        Assert.Equal((ushort)0x29B1, RecipeChecksum.Crc16("123456789"u8));
        Assert.Equal((ushort)0x156E, RecipeChecksum.Of([("a", 1), ("b", 2)]));
        Assert.Equal((ushort)0x156E, RecipeChecksum.Of([("b", 2), ("a", 1)]));
        Assert.Equal((ushort)0xFFFF, RecipeChecksum.Of([]));
        Assert.Equal("dryer_zone1_c=80;line_speed_m_min=60;", RecipeChecksum.Text([("line_speed_m_min", 60), ("dryer_zone1_c", 80)]));
        Assert.Equal("charge_end_v=4.2;vacuum_kpa=-95;", RecipeChecksum.Text([("vacuum_kpa", -95), ("charge_end_v", 4.2)]));
        Assert.NotEqual(RecipeChecksum.Of([("seal_temp_c", 190)]), RecipeChecksum.Of([("seal_temp_c", 191)]));
        // .NET "R": an exponent for very small or large values (docs/plc-map.md 3.3), and -0 written as 0 (fix round 1)
        Assert.Equal("a=1E-07;b=1E+21;", RecipeChecksum.Text([("a", 1e-7), ("b", 1e21)]));
        Assert.Equal("a=0;", RecipeChecksum.Text([("a", -0.0)]));
        Assert.Equal(RecipeChecksum.Of([("a", 0)]), RecipeChecksum.Of([("a", -0.0)]));
        Assert.Throws<ArgumentException>(() => RecipeChecksum.Of([("a", 1), ("a", 2)]));       // one value per parameter
        Assert.Throws<ArgumentException>(() => RecipeChecksum.Of([("온도", 1)]));               // ASCII names only
        Assert.Throws<ArgumentException>(() => RecipeChecksum.Of([("a", double.NaN)]));
    }

    /// <summary>
    /// The head words 22~24, empty since M1 (the M0 ToolCode place), carry the recipe the equipment holds on the roll, batch and tray maps: RecipeHeld (word 22,
    /// the version) and RecipeChecksum (word 23, RecipeChecksum.Of its parameters); word 24 stays empty. The crane map CraneV1 does not change (no recipe).
    /// </summary>
    [Fact]
    public void Recipe_words_sit_in_the_old_spare()
    {
        foreach (var map in new[] { PlcMap.Roll, PlcMap.Batch, PlcMap.Tray })
        {
            Assert.Equal((22, 1, PlcType.UInt16, PlcWriter.Equipment), (map.Word("RecipeHeld").Address, map.Word("RecipeHeld").Length, map.Word("RecipeHeld").Type, map.Word("RecipeHeld").Writer));
            Assert.Equal((23, 1, PlcType.UInt16, PlcWriter.Equipment), (map.Word("RecipeChecksum").Address, map.Word("RecipeChecksum").Length, map.Word("RecipeChecksum").Type, map.Word("RecipeChecksum").Writer));
            Assert.Equal((24, 1), (map.Word("Spare").Address, map.Word("Spare").Length));
        }
        Assert.False(PlcMap.Crane.Has("RecipeHeld"));
        Assert.Equal((22, 3, 3), (PlcMap.Crane.Word("Spare").Address, PlcMap.Crane.Word("Spare").Length, PlcMap.Crane.Word("Spare").Count));
    }

    /// <summary>
    /// A Track-in record of a map with the recipe words always reports a recipe: the words as written, 0 and 0 when the equipment wrote none (MES then refuses it
    /// at an operation with a recipe, fail closed, ruling G13). Only the stacker-only map (StackerV1, no such words) sends a Track-in without one.
    /// </summary>
    [Fact]
    public void Track_in_carries_the_recipe_the_equipment_holds()
    {
        var map = PlcMap.Tray;
        var r = Sample.Base(map, 1, 11, PlcMap.ResultRequest) with { CarrierCode = "T-00412", RecipeHeld = 3, RecipeChecksum = 0xBEEF };
        var back = EquipmentRecord.Decode(map, Sample.Words(map, r));
        Assert.Equal(((ushort)3, (ushort)0xBEEF), (back.RecipeHeld, back.RecipeChecksum));
        var request = back.TrackIn("PKG-1");
        Assert.Equal((3, 0xBEEF), (request.RecipeHeld, request.RecipeChecksum));
        var none = EquipmentRecord.Decode(map, Sample.Words(map, Sample.Base(map, 2, 11, PlcMap.ResultRequest))).TrackIn("PKG-1");
        Assert.Equal((0, 0), (none.RecipeHeld, none.RecipeChecksum));
        var m0 = EquipmentRecord.Decode(PlcMap.StackerV1, Sample.Words(PlcMap.StackerV1, Sample.Base(PlcMap.StackerV1, 1, 8, PlcMap.ResultRequest))).TrackIn("STK-01");
        Assert.Equal(((int?)null, (int?)null), (m0.RecipeHeld, m0.RecipeChecksum));
        Assert.Throws<ArgumentException>(() => EquipmentRecord.Encode(PlcMap.Crane, Sample.Base(PlcMap.Crane, 1, 0, PlcMap.ResultRequest) with { RecipeHeld = 1 }));
    }

    // ───────────── docs ─────────────

    static string Doc() => File.ReadAllText(Path.Combine(Root, "docs", "plc-map.md"));

    [Fact]
    public void Docs_tables_match_the_maps()
    {
        var doc = Doc();
        foreach (var map in M1Maps)
            foreach (var e in map.Entries.Where(e => e.Area is PlcArea.EquipmentWords or PlcArea.HostWords && !Sample.Head.Contains(e.Name)))
            {
                var row = Sample.DocRow(e);
                Assert.True(doc.Contains(row, StringComparison.Ordinal), $"docs/plc-map.md 에 {map.Name} 의 줄이 없습니다:\n{row}");
            }
        foreach (var name in Sample.Head)
            Assert.True(doc.Contains(Sample.DocRow(PlcMap.Tray.Word(name)), StringComparison.Ordinal), $"머리 칸 {name}: {Sample.DocRow(PlcMap.Tray.Word(name))}");
    }

    // MELSEC device notation: bits B + hex address, words W + hex start address, a range when longer than one word. Each map counts from B0 and W0
    // (one station per machine) [가정: the real B/W layout is not public].
    [Theory, InlineData("TrackInReq", "B0"), InlineData("TrackInAck", "B10"), InlineData("HostHeartbeat", "B13")]
    public void Melsec_bits_are_hex(string bit, string want) => Assert.Equal(want, MelsecNotation.Of(PlcMap.Tray.Bit(bit)));

    [Fact]
    public void Melsec_word_ranges_are_hex()
    {
        Assert.Equal("W5E~WED", MelsecNotation.Of(PlcMap.Tray.Word("Cells")));   // 94~237
        Assert.Equal("W12", MelsecNotation.Of(PlcMap.Tray.Word("ResultCode")));  // 18, one word
        Assert.Equal("W110~W111", MelsecNotation.Of(PlcMap.Tray.Word("HostSeqEcho")));   // 272~273
    }

    [Fact]
    public void Docs_name_the_gateway_the_eap_layer()
    {
        // The first screen of plc-map.md and DESIGN.md say the Gateway is the EAP layer and how a real host would talk to a MELSEC PLC (MC protocol/SLMP).
        foreach (var doc in new[] { Doc(), File.ReadAllText(Path.Combine(Root, "docs", "DESIGN.md")) })
        {
            Assert.Contains("EAP", doc);
            Assert.Contains("SLMP", doc);
        }
        var head = Doc()[..Doc().IndexOf("## 1.", StringComparison.Ordinal)];
        Assert.Contains("EAP", head);
        Assert.Contains("SLMP", head);
    }

    [Fact]
    public void Docs_bit_table_shows_melsec_devices()
    {
        var doc = Doc();
        foreach (var b in PlcMap.Tray.Entries.Where(e => e.Area is PlcArea.EquipmentBits or PlcArea.HostBits))
            Assert.Contains($"| {b.Name} | {b.Address} | {MelsecNotation.Of(b)} |", doc);
    }

    /// <summary>
    /// Task 8 review: the MELSEC cells typed by hand outside the DocRow tables are derived here too, so they cannot drift: the map table's areas
    /// (W start~end per area, from MelsecNotation) and every row of the M0 StackerV1 tables (3.1).
    /// </summary>
    [Fact]
    public void Docs_melsec_cells_are_derived_from_the_maps()
    {
        var doc = Doc();
        string Area(PlcArea area, WordRange r) => MelsecNotation.Of(new PlcEntry("", area, r.Start, r.Length, PlcWriter.Equipment, PlcType.UInt16, "", 1, ""));
        foreach (var map in M1Maps.Prepend(PlcMap.StackerV1))
        {
            var cell = $"| {Area(PlcArea.EquipmentWords, map.EquipmentWords)} / {Area(PlcArea.HostWords, map.HostWords)} | {map.WordCount} |";
            Assert.True(doc.Contains($"`{map.Name}`", StringComparison.Ordinal) && doc.Split('\n').Any(l => l.StartsWith($"| `{map.Name}` |", StringComparison.Ordinal) && l.EndsWith(cell, StringComparison.Ordinal)),
                $"맵 표 {map.Name}: {cell}");
        }
        foreach (var e in PlcMap.StackerV1.Entries.Where(e => e.Area is PlcArea.EquipmentWords or PlcArea.HostWords))
        {
            var row = $"| {e.Name} | {(e.Length == 1 ? $"{e.Address}" : $"{e.Address}~{e.End}")} | {MelsecNotation.Of(e)} | {e.Length} |";
            Assert.True(doc.Contains(row, StringComparison.Ordinal), $"3.1 StackerV1: {row}");
        }
    }

    [Fact]
    public void Docs_reject_table_matches_the_numbers()
    {
        var doc = Doc();
        foreach (var code in ContractCodes())
        {
            var row = $"| {HostAnswer.RejectNumber(code)} | `{code}` |";
            Assert.True(doc.Contains(row, StringComparison.Ordinal), $"docs/plc-map.md 3절에 줄이 없습니다: {row}");
        }
    }
}

/// <summary>Records of each type, written as the equipment writes them, and the request each must turn into.</summary>
static class Sample
{
    public const string Lot = "LOT-T-00412-07";
    public const long Ts = 4_318_200;

    /// <summary>The head of every M1 map: one table in the docs (3.3). Each map's own checksum row is in its type table.</summary>
    public static readonly string[] Head = ["Seq", "CarrierCode", "LotCode", "StepCode", "ResultCode", "RejectCode", "QtyGood", "QtyBad", "RecipeHeld", "RecipeChecksum", "Spare", "FactoryTs"];

    public static EquipmentRecord Base(PlcMap map, long seq, int op, ushort result) =>
        EquipmentRecord.New(seq, map.Kind == PlcMapKind.Crane ? "" : Lot, map.Kind == PlcMapKind.Crane ? 0 : op, result, Ts);

    public static ushort[] Words(PlcMap map, EquipmentRecord r)
    {
        var all = new ushort[map.WordCount];
        EquipmentRecord.Encode(map, r).CopyTo(all, map.EquipmentWords.Start);
        return all;
    }

    public static string EquipmentOf(PlcMap map) => map.Kind switch
    {
        PlcMapKind.Roll => "NOTCH-C2", PlcMapKind.Batch => "MIX-C1", PlcMapKind.Tray => "STK-1", _ => "CRN-A01",
    };

    /// <summary>A result record that fills every area of the map, so a checksum test touches real data.</summary>
    public static EquipmentRecord ResultRecord(PlcMap map) => Exchange(map).Last(x => x.Record.ResultCode is PlcMap.ResultOk or PlcMap.ResultNg).Record;

    /// <summary>Request, start, result and an alarm report, as one equipment of the type writes them.</summary>
    public static List<(EquipmentRecord Record, Func<string, object> Expected)> Exchange(PlcMap map)
    {
        string T(string code, long seq) => $"{code}:{seq:D6}";
        var alarm = Base(map, 4, 0, PlcMap.ResultAlarmRaised) with { LotCode = "", ReportCode = "DOOR_OPEN" };
        (EquipmentRecord, Func<string, object>) Report = (alarm, c => new EquipmentReport(T(c, 4), c, 4, ReportKinds.AlarmRaised, "DOOR_OPEN", Ts));
        switch (map.Kind)
        {
            case PlcMapKind.Roll:
            {
                // P07 notching: the die and the slit roll on Track-in, the new coil's code; a die change report with its first article burr.
                var req = Base(map, 1, 7, PlcMap.ResultRequest) with { ToolCode = "DIE-C2-B", InputCodes = ["SLIT-C-000048"], NewUnitCode = "COIL-C-000231", RecipeHeld = 2, RecipeChecksum = 0x1234 };
                var start = Base(map, 2, 7, PlcMap.ResultStarted);
                var done = Base(map, 3, 7, PlcMap.ResultOk) with { QtyGood = 30_000, ToolCode = "DIE-C2-B", Summary = [new("tab_ng_count", 3)] };
                var p03 = Base(map, 5, 3, PlcMap.ResultOk) with { QtyGood = 2_990, QtyBad = 7, QtyAbort = 3, InputCodes = ["SLY-C-000012", "ML-AL-FOIL-07"], InputQty = [2_487.125, 3_000] };
                var tool = Base(map, 6, 0, PlcMap.ResultToolChanged) with { LotCode = "", ToolCode = "DIE-C2-C", ReportCode = "TOOL-PM", FirstArticleBurrUm = 6.125 };
                return
                [
                    (req, c => new TrackInRequest(T(c, 1), c, 1, Lot, 7, Ts, 1, null, "DIE-C2-B", ["SLIT-C-000048"], "COIL-C-000231", RecipeHeld: 2, RecipeChecksum: 0x1234)),
                    (start, c => new StartRequest(T(c, 2), c, 2, Lot, 7, Ts)),
                    (done, c => new TrackOutRequest(T(c, 3), c, 3, Lot, 7, 30_000, 0, Ts, 0, "DIE-C2-B", null, null, null, null, null, [new("tab_ng_count", 3)])),
                    Report,
                    (p03, c => new TrackOutRequest(T(c, 5), c, 5, Lot, 3, 2_990, 7, Ts, 3, null, null, null, [new("SLY-C-000012", 2_487.125), new("ML-AL-FOIL-07", 3_000)])),
                    (tool, c => new EquipmentReport(T(c, 6), c, 6, ReportKinds.ToolChanged, "TOOL-PM", Ts, "DIE-C2-C", 6.125)),
                ];
            }
            case PlcMapKind.Batch:
            {
                // P01 mixing: material lots in, the new batch code, kg used and the tank it went to; P06 a dry batch slot.
                var req = Base(map, 1, 1, PlcMap.ResultRequest) with { InputCodes = ["ML-NCM-01", "ML-CB-02", "ML-PVDF-03", "ML-NMP-101"], NewUnitCode = "SLY-C-000012", RecipeHeld = 1, RecipeChecksum = 0xFFFF };
                var start = Base(map, 2, 1, PlcMap.ResultStarted);
                var done = Base(map, 3, 1, PlcMap.ResultOk) with
                {
                    QtyGood = 2_500, InputCodes = ["ML-NCM-01", "ML-CB-02", "ML-PVDF-03", "ML-NMP-101"], InputQty = [1_350.125, 45, 45, 1_050.5], ToEquipmentCode = "TANK-2",
                    Summary = [new("solid_pct", 62.5), new("viscosity_cp", 5_200)],
                };
                var dry = Base(map, 5, 6, PlcMap.ResultRequest) with { LotCode = "LOT-SLIT-C-000048", SlotNo = 16, GroupCode = "DRY-000012" };
                return
                [
                    (req, c => new TrackInRequest(T(c, 1), c, 1, Lot, 1, Ts, 1, null, null, ["ML-NCM-01", "ML-CB-02", "ML-PVDF-03", "ML-NMP-101"], "SLY-C-000012", RecipeHeld: 1, RecipeChecksum: 0xFFFF)),
                    (start, c => new StartRequest(T(c, 2), c, 2, Lot, 1, Ts)),
                    (done, c => new TrackOutRequest(T(c, 3), c, 3, Lot, 1, 2_500, 0, Ts, 0, null, null, null,
                        [new("ML-NCM-01", 1_350.125), new("ML-CB-02", 45), new("ML-PVDF-03", 45), new("ML-NMP-101", 1_050.5)], null, "TANK-2",
                        [new("solid_pct", 62.5), new("viscosity_cp", 5_200)])),
                    Report,
                    (dry, c => new TrackInRequest(T(c, 5), c, 5, "LOT-SLIT-C-000048", 6, Ts, 16, null, null, null, null, "DRY-000012", RecipeHeld: 0, RecipeChecksum: 0)),
                ];
            }
            case PlcMapKind.Tray:
            {
                // P08 stacking: the tray, both coils and the separator lot in; 24 stacks out with a coil change in each pole; a long machine's slot.
                var inputs = new[] { "COIL-C-000231", "COIL-A-000117", "COIL-C-000232", "COIL-A-000118", "ML-SEPARATOR-07" };
                var req = Base(map, 1, 8, PlcMap.ResultRequest) with { CarrierCode = "T-00412", InputCodes = inputs, RecipeHeld = 65_535, RecipeChecksum = 0x8001 };
                var start = Base(map, 2, 8, PlcMap.ResultStarted) with { CarrierCode = "T-00412" };
                var cells = Enumerable.Range(1, 24).Select(p => new CellReading(p, p == 9 ? "NG" : "OK", p == 9 ? 230.5 : 100 + p * 0.25, null, null)).ToList();
                var done = Base(map, 3, 8, PlcMap.ResultNg) with
                {
                    CarrierCode = "T-00412", QtyGood = 23, QtyBad = 1, FirstUnitNo = 98_123, Cells = cells, CoilSwitches = [new("C", 12, 25), new("A", 3, 0)],
                };
                var slot = Base(map, 5, 15, PlcMap.ResultRequest) with { CarrierCode = "T-00413", SlotNo = 28 };
                var pm = Base(map, 6, 0, PlcMap.ResultPmStarted) with { LotCode = "" };
                return
                [
                    (req, c => new TrackInRequest(T(c, 1), c, 1, Lot, 8, Ts, 1, "T-00412", null, inputs, RecipeHeld: 65_535, RecipeChecksum: 0x8001)),
                    (start, c => new StartRequest(T(c, 2), c, 2, Lot, 8, Ts)),
                    (done, c => new TrackOutRequest(T(c, 3), c, 3, Lot, 8, 23, 1, Ts, 0, null, 98_123, cells, null, [new("C", 12, 25), new("A", 3, 0)])),
                    Report,
                    (slot, c => new TrackInRequest(T(c, 5), c, 5, Lot, 15, Ts, 28, "T-00413", RecipeHeld: 0, RecipeChecksum: 0)),
                    (pm, c => new EquipmentReport(T(c, 6), c, 6, ReportKinds.PmStarted, null, Ts)),
                ];
            }
            default:
            {
                // A crane: a move request (and a FIFO outbound with no tray), the pick, the put; an alarm.
                var req = Base(map, 1, 0, PlcMap.ResultRequest) with { CarrierCode = "T-00412", FromLocation = "FILL-1-PORT" };
                var start = Base(map, 2, 0, PlcMap.ResultStarted) with { CarrierCode = "T-00412" };
                var done = Base(map, 3, 0, PlcMap.ResultOk) with { CarrierCode = "T-00412", ToLocation = "RACK-01-P03" };
                var fifo = Base(map, 5, 0, PlcMap.ResultRequest) with { FromLocation = "WH-1" };
                return
                [
                    (req, c => new MoveRequest(T(c, 1), c, 1, "T-00412", "FILL-1-PORT", Ts)),
                    (start, c => new MoveStartRequest(T(c, 2), c, 2, "T-00412", Ts)),
                    (done, c => new MoveDoneRequest(T(c, 3), c, 3, "T-00412", "RACK-01-P03", Ts)),
                    Report,
                    (fifo, c => new MoveRequest(T(c, 5), c, 5, null, "WH-1", Ts)),
                ];
            }
        }
    }

    /// <summary>The row docs/plc-map.md shows for an entry: name, addresses, MELSEC device, words, writer, encoding, unit and scale, meaning.</summary>
    public static string DocRow(PlcEntry e)
    {
        var at = e.Length == 1 ? $"{e.Address}" : $"{e.Address}~{e.End}";
        var writer = e.Writer == PlcWriter.Equipment ? "설비" : "호스트";
        var scale = e.Name is "Cells" or "Summary" or "Limits" ? "특성별(3.7절)"
            : e.Characteristic is { } ch ? $"{ch} ×{e.Scale.ToString(CultureInfo.InvariantCulture)} {PlcUnits.CanonicalUnit(ch)}"
            : e.Scale != 1 ? $"×{e.Scale.ToString(CultureInfo.InvariantCulture)}{(e.Unit is null ? "" : " " + e.Unit)}"
            : "-";
        return $"| {e.Name} | {at} | {MelsecNotation.Of(e)} | {e.Length} | {writer} | {e.Encoding} | {scale} | {e.Meaning} |";
    }
}
