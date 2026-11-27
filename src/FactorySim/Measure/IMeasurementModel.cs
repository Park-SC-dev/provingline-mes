using FactorySim.Kernel;
using FactorySim.Line;

namespace FactorySim.Measure;

/// <summary>
/// The tray position a value is measured on: the cell physics finds the stack there (TrayState.Phys.FirstStack + pos − 1) and the tray's recorded times.
/// Rack and RackSlot: the long machine and the slot the tray sits in when it measures (a formation rack's charger channel is rack, slot and Pos); null and 0 elsewhere.
/// </summary>
public sealed record CellSubject(TrayState Tray, int Pos, string? Rack = null, int RackSlot = 0);

/// <summary>
/// Where a measured value comes from (J4). SimpleDistributionModel draws it from a distribution per operation; PhysicsMeasurementModel (M2) makes it from the cell's
/// hidden state for the operations the physics covers and hands the others to SimpleDistributionModel.
/// The value is in the characteristic's canonical unit (mdm.characteristics.uom). The equipment then writes it into PLC memory in its own tag unit and scale,
/// and judges the value a reader gets back from those words (J36), never the value drawn here.
/// </summary>
public interface IMeasurementModel
{
    /// <param name="instrument">The equipment's own stream (checkpoint.md section 1): every call takes the same number of draws (two), used or not.</param>
    /// <param name="cell">The tray position measured; null where there is none (the model then cannot use hidden state).</param>
    /// <param name="earlier">The values of the lower slots of the same cell, slot order, already measured (LineMachine.DrawSlots passes them). Only a derived value reads them (P09 leak = voltage / IR), by the slot its input has in PlcUnits.CellSlots; models and characteristics that derive nothing ignore it.</param>
    /// <param name="uses">The cells the machine has measured since its last PM (MachineModel.Uses, P2 Task 6, ruling G5): only a wearing value reads it (P10's weld time, kind wear).</param>
    double Measure(int opId, string characteristic, RngStream instrument, CellSubject? cell = null, IReadOnlyList<double>? earlier = null, long uses = 0);
}
