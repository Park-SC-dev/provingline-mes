using FactorySim.Kernel;
using FactorySim.Physics;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Measure;

/// <summary>
/// M2 measured values (process list): P08 alignment error (mean, largest sheet offset) and separator tension, P09 Hi-pot insulation resistance (with the test voltage, the leak µA and the X-ray head's smallest overhang), P14/P15/P18/P19 capacities (with the charger channel's bias), P15's formation step summary (end voltage, highest temperature, coulombic efficiency), P20 OCV1 and P22 OCV2 (each with the cell's ACIR and the measuring temperature) come from
/// the cell's hidden state plus the instrument's noise; P10, P11, P12, P17 and P23 stay SimpleDistributionModel's (with the machine's uses and the cell's earlier slots). Every value takes exactly two draws of the
/// instrument stream (one normal, Box-Muller cosine half), as before, so the instrument stream's position after n values is still 2n.
/// Values only: nothing here judges. The equipment applies the Track-in answer's spec row to what it wrote (J19) and MES judges again.
/// </summary>
public sealed class PhysicsMeasurementModel(LinePhysics physics, SimpleDistributionModel simple, Func<long> factoryNow) : IMeasurementModel
{
    /// <summary>
    /// Raise when the way a value is made changes, or what a Track-out carries: a stored run then no longer replays (checkpoint physics_hash).
    /// 5: P2 Task 2's electrode summaries (P01, P03~P07) in the roll and batch Track-outs. 6: anode P01, P03 and P04 values without a sourced basis masked.
    /// 7: ACIR from the cell's truth (cell:{stack}:x) at P20 and P22, P20's ACIR and T1 extras, the charger channel bias on P14/P15/P18/P19, OCV-1 in 10 µV.
    /// 8: P15's formation step summary (end voltage, highest temperature, coulombic efficiency) in extras 1~3 (FormationModel).
    /// 9: with curves on (FactorySim:Curves:Root), P15's Track-out carries Summary slot 1 curve_count; no value changes, and with curves off nothing does.
    /// 10: P10, P12 and P17 report their signatures (SimpleDistributionModel 5), which reads the machine's uses and the cell's earlier slots through this model.
    /// 11: P09 slot 3 the stack's smallest overhang (eight aux draws after the leak), P08's dew point and P13, P16, P21's temperatures and stay in the
    /// Summary words (LinePhysics), P14's charge at 0.32 of the capacity (physics.v2 measure.capacity.14).
    /// </summary>
    public const string Version = "cell-physics-m2-11";

    /// <summary>The OCV tester's temperature sensor noise, degC [E]: what t_c adds to the tray's hidden measuring temperature (P20 T1, P22 T2).</summary>
    public const double TempSensorSdC = 0.1;

    /// <summary>The operations whose values come from the hidden state.</summary>
    public static readonly IReadOnlySet<int> Ops = new HashSet<int> { 8, 9, 14, 15, 18, 19, 20, 22 };

    public LinePhysics Physics { get; } = physics;

    /// <summary>
    /// A derived value's input: the value of the named characteristic among the lower slots of the same cell (earlier, slot order), found by its slot in
    /// PlcUnits.CellSlots, never by a fixed index. Missing (no earlier, the characteristic not at op, or not below the derived slot): refused, never guessed.
    /// </summary>
    static double Earlier(IReadOnlyList<double>? earlier, int op, string characteristic)
    {
        var slot = PlcUnits.CellSlots.TryGetValue(op, out var slots) ? slots.ToList().IndexOf(characteristic) : -1;
        return earlier is not null && slot >= 0 && slot < earlier.Count ? earlier[slot]
            : throw new InvalidOperationException($"P{op:00} 의 계산 값은 같은 셀의 {characteristic}(슬롯 {slot}) 값이 먼저 있어야 합니다(earlier {earlier?.Count ?? 0}개).");
    }

    public double Measure(int opId, string characteristic, RngStream instrument, CellSubject? cell = null, IReadOnlyList<double>? earlier = null, long uses = 0)
    {
        if (!Ops.Contains(opId)) return simple.Measure(opId, characteristic, instrument, cell, earlier, uses); // P10's wear and P12's sum need both (ruling G5)
        // P08's extra slots come from the machine's aux stream (the caller passes it as instrument): the largest sheet offset is physics (80 draws), the separator tension a plain distribution
        if (opId == 8 && characteristic == "sep_tension_n") return simple.Measure(opId, characteristic, instrument, cell);
        if (opId == 8 && characteristic == "align_max_abs_um")
            return CellMeasures.AlignMaxAbsUm(Physics.Config, Physics.Truth(cell?.Tray ?? throw new InvalidOperationException("P08 측정에는 트레이 자리가 필요합니다(셀 물리)."), cell.Pos), instrument);
        // P09's extra slots: the applied voltage is a normal of the aux stream (two draws), the leak is arithmetic on the IR (slot 0) and the voltage (slot 1) measured before it
        if (opId == 9 && characteristic == "test_voltage_v") return CellMeasures.HipotTestVoltageV(Physics.Config, instrument);
        if (opId == 9 && characteristic == "leak_ua")
            return CellMeasures.HipotLeakUa(voltageV: Earlier(earlier, 9, "test_voltage_v"), irMohm: Earlier(earlier, 9, "ir_mohm"));
        // P09 slot 3: the X-ray head of the combined Hi-pot station [가정] reads the stack's smallest corner overhang, four corner normals of the aux stream
        if (opId == 9 && characteristic == "overhang_min_um")
            return CellMeasures.OverhangMinUm(Physics.Config, Physics.Truth(cell?.Tray ?? throw new InvalidOperationException("P09 오버행에는 트레이 자리가 필요합니다(셀 물리)."), cell.Pos), instrument);
        // P20's and P22's extra slots, from the aux stream: ACIR is the cell's truth (cell:{stack}:x, the same at both) plus the meter's own noise; the
        // measuring temperature is the tray's T1 (P20) or T2 (P22) that the OCV reading itself is corrected with (TrayConditions), as the tester's sensor reads it with
        // its own noise N(0, 0.1 degC) [E]. Two aux draws each.
        if (opId is 20 or 22 && characteristic is "acir_mohm" or "t_c")
        {
            var tray = cell?.Tray ?? throw new InvalidOperationException($"P{opId:00} {characteristic} 에는 트레이 자리가 필요합니다(셀 물리).");
            if (characteristic == "acir_mohm") return CellMeasures.AcirMohm(Physics.Config, Physics.TruthX(tray, cell.Pos), instrument);
            var conditions = Physics.Conditions(tray);
            return (opId == 20 ? conditions.T1C : conditions.T2C) + TempSensorSdC * Draws.Normal(instrument);
        }
        // P15's extra slots, the formation step summary (P2 Task 4, FormationModel): the end voltage is arithmetic on the charge measured in slot 0 less the
        // channel's bias, which is the Ah meter's error and not the cell's (ruling G8), so it is FormationModel.Step's EndV; no draw. The highest temperature and
        // the coulombic efficiency are two aux draws each, in slot order, as Step draws them.
        if (opId == 15 && characteristic == "end_v")
        {
            var charge = Earlier(earlier, 15, "charge_ah");
            if (cell?.Rack is not { } rack || cell.RackSlot < 1)
                throw new InvalidOperationException($"P15 end_v 에는 충방전 채널(랙, 랙 자리)이 필요합니다(채널 편차를 뺀 충전량에서 계산).");
            return FormationModel.EndV(Physics.Config, charge - Physics.ChannelBiasAh(rack, cell.RackSlot, cell.Pos));
        }
        if (opId == 15 && characteristic == "max_temp_c") return FormationModel.MaxTempC(Physics.Config, instrument);
        if (opId == 15 && characteristic == "coulombic_eff") return FormationModel.CoulombicEff(Physics.Config, instrument);
        var z = Draws.Normal(instrument); // the two draws, before anything can throw
        if (cell is null) throw new InvalidOperationException($"P{opId:00} 측정에는 트레이 자리가 필요합니다(셀 물리).");
        var p = Physics.Config;
        var truth = Physics.Truth(cell.Tray, cell.Pos);
        switch (opId)
        {
            case 8: return CellMeasures.AlignMeanUm(p, truth, z);
            case 9: return CellMeasures.HipotIrMohm(p, truth, z);
            case 14 or 15 or 18 or 19:
                // the charger channel's fixed bias: an instrument error on the Ah, so the hidden capacity (and FormationModel's EndV) has none
                if (cell.Rack is not { } rack || cell.RackSlot < 1)
                    throw new InvalidOperationException($"P{opId:00} 용량 측정에는 충방전 채널(랙, 랙 자리)이 필요합니다({cell.Tray.Code} 자리 {cell.Pos}).");
                return CellMeasures.CapacityAh(p, opId, truth, z) + Physics.ChannelBiasAh(rack, cell.RackSlot, cell.Pos);
            case 20:
            {
                var at = factoryNow();
                return OcvModel.Ocv1Mv(p, truth, Physics.Conditions(cell.Tray), Physics.Times(cell.Tray, at, at), z) / 1000.0;
            }
            default: // 22
            {
                var ocv1At = cell.Tray.Phys?.Ocv1At ?? throw new InvalidOperationException($"{cell.Tray.Code}: OCV1 시각이 없습니다.");
                return OcvModel.Ocv2Mv(p, truth, Physics.Conditions(cell.Tray), Physics.Times(cell.Tray, ocv1At, factoryNow()), z) / 1000.0;
            }
        }
    }
}
