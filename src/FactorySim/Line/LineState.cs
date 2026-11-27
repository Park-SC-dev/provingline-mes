using FactorySim.Equipment;
using ProvingLine.Contracts;

namespace FactorySim.Line;

/// <summary>
/// Everything the line knows besides the machines' handshakes and PLC memory: where each tray and electrode item is, what waits for which machine, which lots
/// and coils are left. Plain data with settable members, written as canonical JSON into a checkpoint (FactoryState.Line) and read back as it was.
/// Collections that code walks are lists or sorted dictionaries, so the walk order is the stored order on every run.
/// </summary>
public sealed class LineState
{
    /// <summary>Empty trays released to the stackers so far (the M0 "fed" count).</summary>
    public long Released { get; set; }
    /// <summary>Empty trays not in use, oldest first (line 1). The seeded-lot line names its trays by release number and keeps none here.</summary>
    public List<string> EmptyTrays { get; set; } = [];
    public SortedDictionary<string, TrayState> Trays { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Slurry batches, mother rolls, slit rolls and coils, by unit code.</summary>
    public SortedDictionary<string, ItemState> Items { get; set; } = new(StringComparer.Ordinal);
    /// <summary>
    /// What waits for a machine, oldest first, by operation (trays: "9") or operation and pole (electrode: "3:C"). Conveyor trays and electrode items only:
    /// a tray a crane put down waits on that machine's port or position instead (J34).
    /// </summary>
    public SortedDictionary<string, List<string>> Queues { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Slurry batches released but not yet mixed, by pole.</summary>
    public SortedDictionary<string, int> PendingBatches { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Material → what is left in each of its lots, in lot order (exact use, J6).</summary>
    public SortedDictionary<string, List<double>> MaterialLeft { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Notched coils of each pole that no stacker holds yet, oldest first.</summary>
    public SortedDictionary<string, List<string>> CoilStock { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Tank → the batch in it (null: empty).</summary>
    public SortedDictionary<string, string?> Tanks { get; set; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, long> Ids { get; set; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, MachineModel> Machines { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Crane → its moves to do, oldest first (CraneQueue).</summary>
    public SortedDictionary<string, List<MoveTask>> Cranes { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Ticks a wake event is planned for, so a second one is not planned.</summary>
    public SortedSet<long> Wakes { get; set; } = [];
    /// <summary>Trays shipped at the dock and trays that left empty (every cell NG).</summary>
    public long Shipped { get; set; }
    public long Emptied { get; set; }
    /// <summary>Trays MCS refused to take on because they are held, in the order they were parked. They stay where they stand; M1 has no release.</summary>
    public List<string> Parked { get; set; } = [];
    /// <summary>The physical truth the cell physics needs (FactorySim.Physics): never sent, never read by MES. Empty on a line without physics (stacker-only).</summary>
    public PhysicsState Physics { get; set; } = new();
}

/// <summary>
/// What the cell physics keeps between events (spec 3, 9장). Die strokes: FactorySim's own count of each die's strokes (the true wear; MES keeps its own count in
/// eqp.tools from the Track-outs). Coils: each notched cathode coil's die, the die's stroke count at its first sheet, and its loading. Stacks: each stack on the
/// line, its burr, coil loading and stacking time; the rest of its hidden state is drawn again from its own stream when needed (cell:{stack_code}, Fresh), so it
/// is not stored. A stack leaves when its cell leaves the line (NG, shipped). Doubles are kept to six places, the checkpoint's precision.
/// </summary>
public sealed class PhysicsState
{
    public SortedDictionary<string, long> DieStrokes { get; set; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, CoilTruthState> Coils { get; set; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, StackTruthState> Stacks { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>A notched cathode coil: the die that cut it (null: a coil from stock, not made on this line), the die's strokes before its first sheet, its loading (mg/cm²/side).</summary>
public sealed record CoilTruthState(string? Die, long FirstStroke, double Loading);

/// <summary>
/// A stack: the burr of the stroke that cut its last cathode sheet (µm), its cathode coil's loading, the factory second it was stacked, and, only when its
/// separator came from a lot of config defects[], that defect's particle short probability (null otherwise and then not written, so a line without defects
/// keeps the state bytes it always had).
/// </summary>
public sealed record StackTruthState(double Burr, double Loading, long At,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] double? ParticleP = null);

/// <summary>
/// The measured facts of a tray the physics uses later: the stack number of position 1 (P08), the electrolyte lot (P12), when formation (P15) and Shipping SoC (P19)
/// ended, when OCV1 was read and what each position read (P20; the values sent, as MES stored them, so the OCV tester judges P22 with what MES has).
/// </summary>
public sealed class TrayPhysics
{
    public long? FirstStack { get; set; }
    public string? Electrolyte { get; set; }
    public long? FormEndAt { get; set; }
    public long? SocEndAt { get; set; }
    public long? Ocv1At { get; set; }
    public SortedDictionary<int, double> Ocv1 { get; set; } = [];
}

/// <summary>One tray in use. Positions are the occupied tray positions (1..24, ascending): NG cells leave and the place stays empty (process-units 공통 규칙 6).</summary>
public sealed class TrayState
{
    public string Code { get; set; } = "";
    public string? Lot { get; set; }
    /// <summary>The operation the tray waits for or is in.</summary>
    public int Op { get; set; }
    public List<int> Positions { get; set; } = [];
    /// <summary>The MES location the tray stands on (a port, a position, REST-nn), null on a conveyor or still on the stacker's feed.</summary>
    public string? Location { get; set; }
    /// <summary>The Track-out time of its last operation: the start of the next wait window.</summary>
    public long LastOutAt { get; set; }
    /// <summary>Not before this factory second (a refused Track-in waits, a rest runs).</summary>
    public long ReadyAt { get; set; }
    /// <summary>A stacker's plan for this tray while its Track-in is out: what it declared and where the coils switch (kept to undo a refusal).</summary>
    public TrayPlan? Plan { get; set; }
    /// <summary>What the cell physics recorded of this tray (null on a line without physics).</summary>
    public TrayPhysics? Phys { get; set; }
}

/// <summary>What a stacker reserved for one tray at its Track-in.</summary>
public sealed class TrayPlan
{
    public List<string> Inputs { get; set; } = [];
    public List<CoilSwitch> Switches { get; set; } = [];
    /// <summary>The coil holders before the plan, by pole, to put back on a refusal; and the coils taken from stock for it.</summary>
    public SortedDictionary<string, CoilHold?> HeldBefore { get; set; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, string> TakenFromStock { get; set; } = new(StringComparer.Ordinal);
    public List<MaterialUse> Uses { get; set; } = [];
    /// <summary>Position → the cathode coil and the stack number within it (1..750) of the stack made there: where the burr comes from.</summary>
    public List<CoilStack> Cathode { get; set; } = [];
}

/// <summary>One stack's cathode: the coil and which of its 750 stacks.</summary>
public sealed record CoilStack(string Coil, int Index);

/// <summary>A coil on a stacker's unwinder and how many stacks it still gives (750 when new: 30,000 sheets / 40).</summary>
public sealed record CoilHold(string Coil, int StacksLeft);

/// <summary>What one request drew from one material lot.</summary>
public sealed record MaterialUse(string Material, int LotIndex, string LotCode, double Qty);

/// <summary>An electrode item. Kind: batch, roll, slit, coil. Lot is the MES lot the item is worked as; NewCode the unit a lot-making Track-in asks MES to create.</summary>
public sealed class ItemState
{
    public string Code { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Pole { get; set; } = "";
    public string Lot { get; set; } = "";
    public int Op { get; set; }
    public long ReadyAt { get; set; }
    public long LastOutAt { get; set; }
    public string? Tank { get; set; }
    public string? NewCode { get; set; }
    public List<MaterialUse> Uses { get; set; } = [];
    /// <summary>The cathode loading this item carries (mg/cm²/side): a mother roll's, kept by its slit rolls. Null for the anode and before P03.</summary>
    public double? Loading { get; set; }
}

/// <summary>
/// What one machine is doing, beyond its handshake. Current: the item or tray in it (or held on a single machine's port after its Track-out, Holding).
/// Port: a tray a crane put on a single machine's port, not yet tracked in. Slots: a long machine's or dryer's places. Coils: a stacker's unwinders.
/// </summary>
public sealed class MachineModel
{
    public string? Current { get; set; }
    public string? Port { get; set; }
    public bool Holding { get; set; }
    /// <summary>A Track-in refused for a tray that stays on this machine (its port, or a position): ask again at this factory second.</summary>
    public long RetryAt { get; set; }
    public SortedDictionary<int, SlotModel> Slots { get; set; } = [];
    /// <summary>Slots in the order trays arrived in them, for Track-in.</summary>
    public List<int> Loads { get; set; } = [];
    public SortedDictionary<string, CoilHold?> Coils { get; set; } = new(StringComparer.Ordinal);
    /// <summary>A dryer's batch: its code and pole, the rolls it is tracking in, and how far it got.</summary>
    public string? Group { get; set; }
    public string? GroupPole { get; set; }
    public List<string> GroupRolls { get; set; } = [];
    public int GroupNext { get; set; }
    public MoveTask? Task { get; set; }

    // Realism events (Line/Events). Down: why the machine is stopped (LineMachine.DownAlarm, DownPm, DownTool, DownNoTool), null when it works.
    // EndDue: the alarm, PM or die change time is over and its end report is still to go out. FailDue, PmDue, ToolDue: a breakdown is due, MES refused
    // with PM_DUE, MES refused with TOOL_LIMIT; each starts when nothing is in process (J22). Tool: the die a notcher changed to (null: config's mounted one).
    public string? Down { get; set; }
    public string? AlarmCode { get; set; }
    public bool EndDue { get; set; }
    public bool FailDue { get; set; }
    public bool PmDue { get; set; }
    public bool ToolDue { get; set; }
    public string? Tool { get; set; }
    /// <summary>
    /// Cells this machine has measured since its last PM: LineMachine.Read adds one per reading, Maintenance.TryFinish sets it back to
    /// 0. P10's weld time rises with it (horn wear, kind wear); no other value reads it. Kept in the state (StateSerializer format 5).
    /// </summary>
    public long Uses { get; set; }
}

/// <summary>One place of a long machine or a dryer. State: load (tray placed, no Track-in yet), run, done (Track-out due), pick (out, waiting for a crane).</summary>
public sealed class SlotModel
{
    public string Item { get; set; } = "";
    public int Op { get; set; }
    public string State { get; set; } = "load";
    public long RetryAt { get; set; }
    public Answered? Answer { get; set; }
    /// <summary>The factory second the slot's Track-in was allowed (LongMachine.Allowed): an aging Track-out reports its stay from here (P2 Task 8, StateSerializer format 6).</summary>
    public long StartedAt { get; set; }
}

/// <summary>
/// One crane move (J20). Tray null: the warehouse crane's FIFO outbound, MES picks the tray (J21) and From names the zone (WH-1). Op: the operation the tray goes
/// to; Rest: to a REST place first (the P20 window). RetryAt: a refused request asks again then.
/// </summary>
public sealed record MoveTask(string? Tray, string From, int Op, bool Rest, long RetryAt = 0);
