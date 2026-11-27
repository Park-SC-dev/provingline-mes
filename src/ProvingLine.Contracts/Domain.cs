namespace ProvingLine.Contracts;

/// <summary>Process numbers of the route (mdm.operations.op_id, config/line1.json). Plant code compares against these instead of bare integers.</summary>
public static class Op
{
    public const int Mixing = 1;
    public const int Tank = 2;
    public const int Coating = 3;
    public const int Calendering = 4;
    public const int Slitting = 5;
    public const int VacuumDrying = 6;
    public const int Notching = 7;
    public const int Stacking = 8;
    public const int TabWelding = 10;
    public const int Packaging = 11;
    public const int Filling = 12;
    public const int Ocv1 = 20;
    public const int Ocv2 = 22;
    public const int FinalInspection = 23;

    /// <summary>Tray operations run from stacking to the last tray step; they carry per-cell results.</summary>
    public const int TrayFirst = Stacking;
    public const int TrayLast = 24;

    /// <summary>Highest process number on the route.</summary>
    public const int Last = 25;
}

/// <summary>wip.step_results.run_state: A = granted by Track-in, R = running (Start accepted), D = done (Track-out), X = aborted.</summary>
public static class RunState
{
    public const string Granted = "A";
    public const string Running = "R";
    public const string Done = "D";
    public const string Aborted = "X";
}

/// <summary>Per-cell judgment text of a tray operation, as carried in CellReading and stored in wip.cell_results.</summary>
public static class CellResult
{
    public const string Ok = "OK";
    public const string Ng = "NG";
}

/// <summary>Kinds of equipment transactions, as stored in audit.txn_log.kind and in the Gateway spool. Never renamed.</summary>
public static class TxnKinds
{
    public const string TrackIn = "TrackIn";
    public const string Start = "Start";
    public const string TrackOut = "TrackOut";
    public const string MoveRequest = "MoveRequest";
    public const string MoveStart = "MoveStart";
    public const string MoveDone = "MoveDone";
    public const string EquipmentReport = "EquipmentReport";
    // WMS system transactions (0027): the physical world told WMS something. SYS source, one ledger row per txn_id.
    public const string Notice = "Notice";
    public const string Receive = "Receive";
    public const string Inspect = "Inspect";
    public const string Reconcile = "Reconcile";
}
