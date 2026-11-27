using Plant.Mes.TrackIn;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>
/// The twelve-condition evaluator alone: a pure function of <see cref="TrackInInputs"/>, no database.
/// Each single-condition case starts from inputs the test first proves clean, so dropping a condition from the evaluator fails that case (J15).
/// </summary>
public class TrackInEvaluatorTests
{
    const long At = 2_000_000;

    /// <summary>The 400 message for a request, or null when it passes.</summary>
    static string? ErrorOf(TrackInRequest r) => TrackInService.TryValidate(r, out var error) ? null : error;

    /// <summary>
    /// An existing tray lot waiting for P22 (OCV2) on OCV-1, every tray condition live: a wait window (P20 -> P22, line1 seed), a tray with all cells bound,
    /// a spec row for the answer. BomMaterials is set so that the BOM condition is live too; which operations have a BOM is the collector's business, not the evaluator's.
    /// </summary>
    static TrackInInputs Tray() => new()
    {
        LotCode = "LOT-T-00412", EquipmentCode = "OCV-1", RequestedOp = 22, At = At, SlotNo = 1,
        LotFound = true, LotId = 412, LotStatus = "wait", NextOp = 22, LotQty = 24,
        EquipmentStatus = "standby", SlotCount = 1, BusySlots = [],
        WaitFromOp = 20, MinWaitS = 604_800, MaxWaitS = 691_200, ReferenceAt = At - 650_000,
        Qualified = true, RecipeId = 22, RecipeVersion = 3, Limits = [new SpecLimit(10, "ocv2_v", 3.4720, 3.4820)],
        RecipeHeld = 3, RecipeChecksumHeld = 0xFFFF, RecipeChecksum = 0xFFFF,
        BomMaterials = ["TAB"], InputCodes = ["ML-TAB-01"], InputMaterials = ["TAB"],
        CarrierCode = "T-00412", CarrierUsable = true, BoundQty = 24,
    };

    /// <summary>A coil lot about to be made on NOTCH-C1 (J18), its die mounted and linked to the tool_strokes plan (S11).</summary>
    static TrackInInputs Notch() => new()
    {
        LotCode = "LOT-COIL-C-000231", EquipmentCode = "NOTCH-C1", RequestedOp = 7, At = At, SlotNo = 1,
        NewLot = true, NewLotProductId = 1, NewLotRouteId = 1, NewUnitCode = "COIL-C-000231",
        EquipmentStatus = "standby", SlotCount = 1,
        Qualified = true, RecipeId = 7, RecipeVersion = 1, RecipeHeld = 1, RecipeChecksumHeld = 0xFFFF, RecipeChecksum = 0xFFFF,
        InputCodes = ["SLIT-C-000058"],
        RequestToolCode = "DIE-C1-A", MountedTool = "DIE-C1-A", StrokesUsed = 400_000, ToolLimit = 2_000_000, ToolAdd = NewLots.CoilSheets,
    };

    static int Bit(string code) => 1 << TrackInEvaluator.Ranked.ToList().IndexOf(code);

    static void AssertClean(TrackInInputs i)
    {
        var v = TrackInEvaluator.Evaluate(i);
        Assert.True(v.Allow, "기준 입력이 깨끗하지 않습니다: " + string.Join(", ", v.Reasons.Select(r => r.Code)));
        Assert.Equal(0, v.FailedMask);
        Assert.Null(v.PrimaryCode);
        Assert.Empty(v.Reasons);
    }

    [Fact]
    public void Ranked_is_the_A1_table_and_bit_is_rank_minus_one()
    {
        Assert.Equal(new[] { "STEP_MISMATCH", "HOLD", "EQP_HOLD", "MAX_TIME", "NOT_QUALIFIED", "NO_RECIPE", "BOM_MISMATCH", "CARRIER_INVALID", "QTY_MISMATCH", "TOOL_LIMIT", "PM_DUE", "MIN_TIME" },
            TrackInEvaluator.Ranked);
        Assert.Equal("TI-4", TrackInEvaluator.RuleVersion);
        Assert.Equal(1, Bit("STEP_MISMATCH"));
        Assert.Equal(2048, Bit("MIN_TIME"));
        Assert.Equal(4095, TrackInEvaluator.Ranked.Sum(Bit)); // the CHECK on audit.track_in_decisions.failed_mask
    }

    // ───────────── RECIPE_MISMATCH (P2 Task 7, TI-3) ─────────────

    /// <summary>
    /// The equipment reports the recipe it holds (version and RecipeChecksum of its parameters); MES compares both with the version it grants and the checksum of that
    /// version's parameters. Either differing is RECIPE_MISMATCH: outside the twelve (no failed_mask bit, ui.why_blocked does not know what a machine holds), after
    /// EQUIPMENT_STATE in the leading order. Fail closed (ruling G13): 0 and 0 at an operation with a recipe is a mismatch too, not "no recipe concept".
    /// </summary>
    [Fact]
    public void Held_recipe_must_be_the_granted_one()
    {
        var ok = Tray() with { RecipeHeld = 3, RecipeChecksumHeld = 0x1D0F, RecipeChecksum = 0x1D0F };
        AssertClean(ok);
        foreach (var (bad, observed) in new[]
                 {
                     (ok with { RecipeHeld = 2 }, "recipe_version=2;checksum=0x1D0F"),
                     (ok with { RecipeChecksumHeld = 0x1D0E }, "recipe_version=3;checksum=0x1D0E"),
                     (ok with { RecipeHeld = 0, RecipeChecksumHeld = 0 }, "recipe_version=0;checksum=0x0000"),
                 })
        {
            var v = TrackInEvaluator.Evaluate(bad);
            Assert.False(v.Allow);
            Assert.Equal("RECIPE_MISMATCH", v.PrimaryCode);
            Assert.Equal(0, v.FailedMask);
            var r = Assert.Single(v.Reasons);
            Assert.Equal(("equipment:OCV-1", observed, "recipe_version=3;checksum=0x1D0F"), (r.Target, r.Observed, r.Expected));
            Assert.Equal((bad.RecipeHeld, bad.RecipeChecksumHeld, 0x1D0F), ((int?)v.InputsJson["recipe_held"], (int?)v.InputsJson["recipe_checksum_held"], (int)v.InputsJson["recipe_checksum"]!));
        }
        // with a Hold as well: both reported, the recipe first (outside codes lead), the Hold keeps its bit
        var both = TrackInEvaluator.Evaluate(ok with { RecipeHeld = 2, Holds = [new HoldRef(9, "quality", "lot", "Q1")] });
        Assert.Equal(new[] { "RECIPE_MISMATCH", "HOLD" }, both.Reasons.Select(x => x.Code));
        Assert.Equal(Bit("HOLD"), both.FailedMask);
        Assert.Equal(new[] { "EQUIPMENT_STATE", "RECIPE_MISMATCH" }, TrackInEvaluator.Evaluate(ok with { RecipeHeld = 2, EquipmentStatus = "down" }).Reasons.Select(x => x.Code));
    }

    /// <summary>
    /// What is not checked (ruling G13): an operation with no recipe (NO_RECIPE says so, nothing to compare with) and a crane (equipment type logistics, no recipe).
    /// A Track-in that reports no recipe at all (null: the M0 contract, StackerV1 has no recipe words) is refused like 0 and 0 (version and checksum "none"),
    /// unless the host option Mes:TrackIn:AcceptUnreportedRecipe is on; then the decision says the comparison was skipped for that reason (fix round 1).
    /// </summary>
    [Fact]
    public void Recipe_is_not_compared_without_a_recipe_or_on_a_crane()
    {
        var noRecipe = TrackInEvaluator.Evaluate(Tray() with { RecipeId = null, RecipeVersion = null, RecipeHeld = 0, RecipeChecksumHeld = 0, RecipeChecksum = null });
        Assert.Equal(new[] { "NO_RECIPE" }, noRecipe.Reasons.Select(x => x.Code));
        Assert.False(noRecipe.InputsJson.ContainsKey("recipe_unreported_accepted"));
        AssertClean(Tray() with { EquipmentType = "logistics", RecipeHeld = 0, RecipeChecksumHeld = 0, RecipeChecksum = 0xFFFF });
        AssertClean(Tray() with { EquipmentType = ProvingLine.Contracts.Plc.PlcMap.CraneType, RecipeHeld = null, RecipeChecksumHeld = null });

        var m0 = Tray() with { RecipeHeld = null, RecipeChecksumHeld = null };
        var refused = TrackInEvaluator.Evaluate(m0);
        var r = Assert.Single(refused.Reasons);
        Assert.Equal(("RECIPE_MISMATCH", "recipe_version=none;checksum=none", "recipe_version=3;checksum=0xFFFF"), (r.Code, r.Observed, r.Expected));
        Assert.False(refused.InputsJson.ContainsKey("recipe_unreported_accepted"));
        Assert.True(refused.InputsJson.ContainsKey("recipe_held"));

        var accepted = m0 with { AcceptUnreportedRecipe = true };
        AssertClean(accepted);
        Assert.True((bool)TrackInEvaluator.Evaluate(accepted).InputsJson["recipe_unreported_accepted"]!);
        // the option never lets a wrong report through
        Assert.Equal("RECIPE_MISMATCH", TrackInEvaluator.Evaluate(accepted with { RecipeHeld = 0, RecipeChecksumHeld = 0 }).PrimaryCode);
    }

    [Fact]
    public void Ti_AllConditionsEvaluated()
    {
        // Three conditions broken at once: none is skipped because another failed first, and the primary code is the best ranked one.
        var i = Tray() with { BoundQty = 23, Holds = [new HoldRef(9, "quality", "lot", "Q1")], ReferenceAt = At - 604_000 };
        var v = TrackInEvaluator.Evaluate(i);
        Assert.False(v.Allow);
        Assert.Equal(Bit("HOLD") | Bit("QTY_MISMATCH") | Bit("MIN_TIME"), v.FailedMask);
        Assert.Equal("HOLD", v.PrimaryCode);
        Assert.Equal(new[] { "HOLD", "QTY_MISMATCH", "MIN_TIME" }, v.Reasons.Select(r => r.Code)); // display rank order, primary first
        Assert.All(v.Reasons, r => { Assert.NotEmpty(r.Target); Assert.NotEmpty(r.Observed); Assert.NotEmpty(r.Expected); });
    }

    static readonly Dictionary<string, Func<TrackInInputs>> Broken = new()
    {
        ["STEP_MISMATCH"] = () => Tray() with { RequestedOp = 20 },
        ["HOLD"] = () => Tray() with { Holds = [new HoldRef(9, "quality", "unit", "Q-BURR")] },
        ["EQP_HOLD"] = () => Tray() with { Holds = [new HoldRef(9, "equipment", "equipment", "E1")] },
        ["MAX_TIME"] = () => Tray() with { ReferenceAt = At - 691_201 },
        ["NOT_QUALIFIED"] = () => Tray() with { Qualified = false },
        ["NO_RECIPE"] = () => Tray() with { RecipeId = null, RecipeVersion = null },
        ["BOM_MISMATCH"] = () => Tray() with { InputMaterials = [] },
        ["CARRIER_INVALID"] = () => Tray() with { CarrierUsable = false },
        ["QTY_MISMATCH"] = () => Tray() with { BoundQty = 23 },
        ["TOOL_LIMIT"] = () => Notch() with { StrokesUsed = 1_970_001 },
        ["PM_DUE"] = () => Tray() with { PmDueAt = At - 60 },
        ["MIN_TIME"] = () => Tray() with { ReferenceAt = At - 604_799 },
    };

    public static TheoryData<string> Codes => new(Broken.Keys);

    [Theory]
    [MemberData(nameof(Codes))]
    public void Each_condition_alone_rejects_with_its_code(string code)
    {
        AssertClean(Tray());
        AssertClean(Notch());
        var v = TrackInEvaluator.Evaluate(Broken[code]());
        Assert.False(v.Allow);
        Assert.Equal(code, v.PrimaryCode);
        Assert.Equal(new[] { code }, v.Reasons.Select(r => r.Code));
        Assert.Equal(Bit(code), v.FailedMask);
    }

    [Fact]
    public void Every_condition_has_a_single_condition_case() => Assert.Equal(TrackInEvaluator.Ranked.Order(), Broken.Keys.Order());

    [Fact]
    public void Clean_inputs_allow_with_recipe_and_limit()
    {
        var i = Tray();
        var v = TrackInEvaluator.Evaluate(i);
        var a = TrackInEvaluator.Answer("OCV-1:000412", i, v);
        Assert.Equal(HandshakeDecision.Allow, a.Decision);
        Assert.Empty(a.Reasons);
        Assert.Equal(3, a.RecipeNo);
        Assert.Equal([new SpecLimit(10, "ocv2_v", 3.4720, 3.4820, 0)], a.Limits!);
        Assert.Equal(10, (int)v.InputsJson["spec_limit_id"]!);
        Assert.Null(a.RetryAfterS);
        Assert.Equal("OCV-1:000412", a.TxnId);
        // The values the decision was made on travel with it (A2 replays them).
        Assert.Equal(3, (int)v.InputsJson["recipe_version"]!);
        Assert.Equal(650_000, (long)v.InputsJson["elapsed_s"]!);
        Assert.Equal(24, (int)v.InputsJson["bound_qty"]!);

        // A refusal carries no recipe and no limit: the equipment must not start on them.
        var refused = Tray() with { Qualified = false };
        var r = TrackInEvaluator.Answer("OCV-1:000413", refused, TrackInEvaluator.Evaluate(refused));
        Assert.Equal(HandshakeDecision.Reject, r.Decision);
        Assert.Null(r.RecipeNo);
        Assert.Null(r.Limits);

        // Every row the answer carries is in the decision's inputs: one row keeps its scalar key (the bytes of every stored decision before Task 3), more rows
        // are one array in slot order under spec_limit_ids, never both keys. No row, neither key.
        var two = TrackInEvaluator.Evaluate(Tray() with { Limits = [new SpecLimit(10, "weld_mohm", null, 0.155, 0), new SpecLimit(12, "weld_extra_x", null, 1.0, 1)] });
        Assert.Equal("[10,12]", two.InputsJson["spec_limit_ids"]!.ToJsonString());
        Assert.False(two.InputsJson.ContainsKey("spec_limit_id"));
        Assert.False(v.InputsJson.ContainsKey("spec_limit_ids"));
        var none = TrackInEvaluator.Evaluate(Tray() with { Limits = null });
        Assert.False(none.InputsJson.ContainsKey("spec_limit_id") || none.InputsJson.ContainsKey("spec_limit_ids"));
    }

    [Fact]
    public void Tool_limit_skipped_when_no_link()
    {
        var linked = TrackInEvaluator.Evaluate(Notch());
        Assert.Equal(2_000_000d, (double)linked.InputsJson["tool_limit"]!);

        // F1 path (S11): no link of this equipment and this die, so no limit, so no condition. Not a refusal and no bit.
        var v = TrackInEvaluator.Evaluate(Notch() with { ToolLimit = null, StrokesUsed = 9_000_000 });
        Assert.True(v.Allow);
        Assert.Equal(0, v.FailedMask);
        Assert.Equal("none", (string)v.InputsJson["tool_limit"]!);
    }

    [Theory]
    [InlineData(1_970_000, true)]  // 1,970,000 + 30,000 = 2,000,000 = limit: allowed
    [InlineData(1_970_001, false)] // one stroke more: TOOL_LIMIT
    public void Tool_limit_boundary(long used, bool allowed)
    {
        var v = TrackInEvaluator.Evaluate(Notch() with { StrokesUsed = used });
        Assert.Equal(allowed, v.Allow);
        Assert.Equal(allowed ? 0 : Bit("TOOL_LIMIT"), v.FailedMask);
        if (!allowed) Assert.Equal("TOOL_LIMIT", Assert.Single(v.Reasons).Code);
    }

    [Theory]
    // op, min, max (line1 seed windows: P12->P14, P19->P20, P20->P22), seconds since the reference Track-out, expected code, RetryAfterS
    [InlineData(14, 86_400, 259_200, 86_400, null, null)]
    [InlineData(14, 86_400, 259_200, 86_399, "MIN_TIME", 1L)]
    [InlineData(14, 86_400, 259_200, 80_000, "MIN_TIME", 6_400L)]
    [InlineData(14, 86_400, 259_200, 259_200, null, null)]
    [InlineData(14, 86_400, 259_200, 259_201, "MAX_TIME", null)]
    [InlineData(20, 14_400, 86_400, 14_400, null, null)]
    [InlineData(20, 14_400, 86_400, 14_399, "MIN_TIME", 1L)]
    [InlineData(20, 14_400, 86_400, 86_400, null, null)]
    [InlineData(20, 14_400, 86_400, 86_401, "MAX_TIME", null)]
    [InlineData(22, 604_800, 691_200, 604_800, null, null)]
    [InlineData(22, 604_800, 691_200, 604_799, "MIN_TIME", 1L)]
    [InlineData(22, 604_800, 691_200, 691_200, null, null)]
    [InlineData(22, 604_800, 691_200, 691_201, "MAX_TIME", null)]
    public void Min_max_time_boundaries(int op, int min, int max, long elapsed, string? code, long? retryAfter)
    {
        var i = Tray() with { RequestedOp = op, NextOp = op, WaitFromOp = op - 2, MinWaitS = min, MaxWaitS = max, ReferenceAt = At - elapsed };
        var v = TrackInEvaluator.Evaluate(i);
        var a = TrackInEvaluator.Answer("X:000001", i, v);
        if (code is null)
        {
            Assert.True(v.Allow);
            Assert.Null(a.RetryAfterS);
        }
        else
        {
            Assert.Equal(code, Assert.Single(v.Reasons).Code);
            Assert.Equal(Bit(code), v.FailedMask);
            Assert.Equal(retryAfter, a.RetryAfterS);
        }
    }

    [Fact]
    public void Missing_tool_on_notching_is_check_failed()
    {
        // No die mounted at that time: the stroke count cannot be judged, so the request is refused (R4), not waved through.
        var none = TrackInEvaluator.Evaluate(Notch() with { MountedTool = null, StrokesUsed = null, ToolLimit = null });
        Assert.False(none.Allow);
        Assert.Equal("CHECK_FAILED", Assert.Single(none.Reasons).Code);
        Assert.Equal(0, none.FailedMask); // outside the twelve: no bit
        Assert.Contains("mounted_tool=none", none.Reasons[0].Observed);

        // The request names another die than the mounted one (process-units rule 8: the die is required and must be the real one).
        var other = TrackInEvaluator.Evaluate(Notch() with { RequestToolCode = "DIE-C1-B" });
        Assert.False(other.Allow);
        Assert.Equal("CHECK_FAILED", Assert.Single(other.Reasons).Code);
        Assert.Equal(0, other.FailedMask);
        Assert.Contains("DIE-C1-B", other.Reasons[0].Observed);

        // Still judged against the mounted die, as ui.why_blocked does: a wrong name does not hide a worn die.
        var worn = TrackInEvaluator.Evaluate(Notch() with { RequestToolCode = null, StrokesUsed = 1_990_000 });
        Assert.Equal(new[] { "CHECK_FAILED", "TOOL_LIMIT" }, worn.Reasons.Select(r => r.Code));
        Assert.Equal(Bit("TOOL_LIMIT"), worn.FailedMask);
    }

    [Fact]
    public void Out_of_condition_codes_rank_first()
    {
        var v = TrackInEvaluator.Evaluate(Tray() with { LotStatus = "running", ReferenceAt = At - 600_000 });
        Assert.Equal("ALREADY_RUNNING", v.PrimaryCode);
        Assert.Equal(new[] { "ALREADY_RUNNING", "STEP_MISMATCH", "MIN_TIME" }, v.Reasons.Select(r => r.Code));
        // A running lot is not waiting for this step, which is STEP false in ui.why_blocked too (controller ruling, Task 3).
        Assert.Equal(Bit("STEP_MISMATCH") | Bit("MIN_TIME"), v.FailedMask);

        // The out-of-condition codes keep their own order before the ranked ones.
        var all = TrackInEvaluator.Evaluate(Tray() with
        {
            LotStatus = "running", EquipmentStatus = "unscheduled_down", ReferenceAt = null, Holds = [new HoldRef(1, "quality", "lot", "Q1")],
        });
        Assert.Equal(new[] { "ALREADY_RUNNING", "CHECK_FAILED", "EQUIPMENT_STATE", "STEP_MISMATCH", "HOLD" }, all.Reasons.Select(r => r.Code));
    }

    /// <summary>
    /// Task 8 review (N15): a closed lot is LOT_CLOSED, outside the twelve and leading; STEP_MISMATCH still fails (the lot is not waiting) as ui.why_blocked says.
    /// A lot that is only at another step stays STEP_MISMATCH alone, so FactorySim retries it and pulls only a closed lot's tray.
    /// </summary>
    [Fact]
    public void Closed_lot_is_lot_closed_first()
    {
        var closed = TrackInEvaluator.Evaluate(Tray() with { LotStatus = "closed" });
        Assert.Equal("LOT_CLOSED", closed.PrimaryCode);
        Assert.Equal(new[] { "LOT_CLOSED", "STEP_MISMATCH" }, closed.Reasons.Select(r => r.Code));
        Assert.Equal(Bit("STEP_MISMATCH"), closed.FailedMask);
        Assert.Equal(("status=closed", "status=wait"), (closed.Reasons[0].Observed, closed.Reasons[0].Expected));

        var elsewhere = TrackInEvaluator.Evaluate(Tray() with { LotStatus = "done" });
        Assert.Equal("STEP_MISMATCH", elsewhere.PrimaryCode);
        Assert.DoesNotContain(elsewhere.Reasons, r => r.Code == "LOT_CLOSED");
    }

    [Fact]
    public void No_lot_judges_no_condition()
    {
        // Unknown lot at an operation that makes no lots: nothing to judge the twelve on (ui.why_blocked returns NO_LOT alone). The equipment is still reported.
        var i = new TrackInInputs
        {
            LotCode = "NOPE", EquipmentCode = "STK-3", RequestedOp = 10, At = At, EquipmentStatus = "scheduled_down",
            Holds = [new HoldRef(3, "equipment", "equipment", "E1")],
        };
        var v = TrackInEvaluator.Evaluate(i);
        Assert.Equal(new[] { "NO_LOT", "EQUIPMENT_STATE" }, v.Reasons.Select(r => r.Code));
        Assert.Equal(0, v.FailedMask);
        Assert.Equal("NO_LOT", v.PrimaryCode);
    }

    public static TheoryData<string, string> Ungathered => new()
    {
        { "reference", "reference_at=none" },
        { "product", "new_lot_product=none" },
        { "unit_code", "new_unit_code=none" },
        { "unit_taken", "new_unit_code=taken" },
        { "tray", "carrier_code=none" },
        { "tray_busy", "carrier_open_lot=LOT-T-00001" },
        { "unknown_input", "unknown_inputs=COIL-X" },
        { "no_inputs", "input_codes=none" },
    };

    [Theory]
    [MemberData(nameof(Ungathered))]
    public void Values_that_cannot_be_gathered_are_CHECK_FAILED(string what, string observed)
    {
        var tray = new TrackInInputs
        {
            LotCode = "LOT-T-00100", EquipmentCode = "STK-1", RequestedOp = 8, At = At, NewLot = true, NewLotProductId = 1, NewLotRouteId = 1,
            EquipmentStatus = "standby", Qualified = true, RecipeId = 8, RecipeVersion = 1, RecipeHeld = 1, RecipeChecksumHeld = 0xFFFF, RecipeChecksum = 0xFFFF,
            CarrierCode = "T-00100", CarrierUsable = true,
            BomMaterials = ["SEPARATOR"], InputCodes = ["COIL-C-000001", "COIL-A-000001", "ML-SEPARATOR-01"], InputMaterials = ["SEPARATOR"],
        };
        AssertClean(tray);
        var i = what switch
        {
            "reference" => Tray() with { ReferenceAt = null },
            "product" => tray with { NewLotProductId = null },
            "unit_code" => Notch() with { NewUnitCode = null },
            "unit_taken" => Notch() with { NewUnitTaken = true },
            "tray" => tray with { CarrierCode = null, CarrierUsable = null },
            "tray_busy" => tray with { CarrierOpenLot = "LOT-T-00001" },
            "unknown_input" => tray with { UnknownInputs = ["COIL-X"] },
            "no_inputs" => tray with { InputCodes = null, InputMaterials = [] },
            _ => throw new ArgumentOutOfRangeException(nameof(what)),
        };
        var v = TrackInEvaluator.Evaluate(i);
        Assert.False(v.Allow);
        var reason = Assert.Single(v.Reasons);
        Assert.Equal("CHECK_FAILED", reason.Code);
        Assert.Contains(observed, reason.Observed);
        Assert.Equal(0, v.FailedMask);
    }

    [Fact]
    public void Equipment_state_reports_status_slot_and_port_separately()
    {
        var v = TrackInEvaluator.Evaluate(Tray() with { EquipmentStatus = "engineering", BusySlots = [1], PortHeldBy = "T-00999" });
        Assert.Equal(new[] { "EQUIPMENT_STATE", "EQUIPMENT_STATE", "EQUIPMENT_STATE" }, v.Reasons.Select(r => r.Code));
        Assert.Equal(0, v.FailedMask);
        Assert.Contains(v.Reasons, r => r.Observed.Contains("status=engineering"));
        Assert.Contains(v.Reasons, r => r.Observed.Contains("slot_no=1"));
        Assert.Contains(v.Reasons, r => r.Observed.Contains("T-00999"));

        var outOfRange = TrackInEvaluator.Evaluate(Tray() with { SlotNo = 2 });
        Assert.Equal("EQUIPMENT_STATE", Assert.Single(outOfRange.Reasons).Code);
    }

    [Fact]
    public void A_new_lot_passes_the_step_condition_only_at_a_lot_making_operation()
    {
        AssertClean(Notch());
        // An unknown lot code at an operation that makes no lots is NO_LOT, not a new lot: the collector never marks it new, and if it did the step condition refuses it.
        var v = TrackInEvaluator.Evaluate(Notch() with { RequestedOp = 9, ToolAdd = 0 });
        Assert.Contains("STEP_MISMATCH", v.Reasons.Select(r => r.Code));
    }

    [Fact]
    public void Request_hash_covers_every_field_and_validation_names_the_fix()
    {
        var b = new TrackInRequest("STK-1:000001", "STK-1", 1, "LOT-T-00100", 8, 100);
        var variants = new[]
        {
            b with { SlotNo = 2 }, b with { CarrierCode = "T-00100" }, b with { ToolCode = "DIE-C1-A" }, b with { InputCodes = [] }, b with { InputCodes = ["COIL-C-000001"] },
            b with { InputCodes = ["COIL-C-000001", "COIL-A-000001"] }, b with { InputCodes = ["COIL-A-000001", "COIL-C-000001"] }, b with { NewUnitCode = "COIL-C-000001" }, b with { GroupCode = "DRY-1" },
            b with { FactoryTs = 101 },
        };
        var hashes = variants.Prepend(b).Select(r => Convert.ToHexString(TrackInService.RequestHash(r))).ToList();
        Assert.Equal(hashes.Count, hashes.Distinct().Count()); // absent and empty input lists differ too
        Assert.Equal(hashes[0], Convert.ToHexString(TrackInService.RequestHash(b with { })));

        Assert.Null(ErrorOf(b with { InputCodes = ["A", "B", "C", "D", "E", "F"], GroupCode = "DRY-000012", SlotNo = 28 }));
        Assert.Contains("slotNo", ErrorOf(b with { SlotNo = 0 }));
        Assert.Contains("6개까지", ErrorOf(b with { InputCodes = ["A", "B", "C", "D", "E", "F", "G"] }));
        Assert.Contains("groupCode", ErrorOf(b with { GroupCode = "DRY" }));
        Assert.Contains("inputCodes[1]", ErrorOf(b with { InputCodes = ["A", "B C"] }));
        Assert.Contains("carrierCode", ErrorOf(b with { CarrierCode = "" }));
        Assert.Equal(12, TrackInService.GroupNumber("DRY-000012"));
        Assert.Null(TrackInService.GroupNumber("DRY-"));
    }

    [Fact]
    public void Reasons_carry_values_not_prose()
    {
        var v = TrackInEvaluator.Evaluate(Tray() with
        {
            RequestedOp = 20, Holds = [new HoldRef(1, "quality", "lot", "Q1"), new HoldRef(2, "equipment", "equipment", "E1")], ReferenceAt = At - 700_000,
            Qualified = false, RecipeId = null, InputMaterials = [], CarrierUsable = false, BoundQty = 1, PmDueAt = At - 1,
        });
        Assert.Equal(4095 & ~Bit("TOOL_LIMIT") & ~Bit("MIN_TIME"), v.FailedMask);
        Assert.All(v.Reasons, r => Assert.DoesNotMatch("[가-힣]", r.Observed + r.Expected));
        Assert.Contains("hold_id=1", v.Reasons.Single(r => r.Code == "HOLD").Observed);
        Assert.Equal("equipment:OCV-1", v.Reasons.Single(r => r.Code == "EQP_HOLD").Target);
    }
}
