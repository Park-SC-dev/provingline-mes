using FactorySim.Equipment;
using FactorySim.Kernel;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Line.Machines;

/// <summary>
/// A crane (J20): the M0 handshake on the crane map. The move request is the Track-in record (MCS answers with the destination it chose, J34), the pick is the
/// Start record, the put is the result record; a move takes no time (J2), so all three happen in one factory second. Moves come from the crane's queue
/// (CraneQueue); a refused request goes back and asks again (NO_DESTINATION after 60 s). The warehouse crane's FIFO outbound names no tray: MCS picks it.
/// </summary>
public sealed class CraneMachine(FactoryLine line, EquipmentConfig config, IEquipmentLedger ledger, IRetainedNumbers retained, EquipmentSnapshot? saved)
    : LineMachine(line, config, ledger, retained, saved)
{
    /// <summary>MES refused the put this handshake reported (set and used inside one settle, so never part of a quiet point).</summary>
    bool _putRefused;

    public override void Decided(string kind, string decision)
    {
        if (kind == "move_done") _putRefused = decision == TxnDecision.Reject;
    }

    public override bool Idle => Model.Task is null;

    static readonly int HoldNumber = HostAnswer.RejectNumber(ReasonCodes.Hold);

    public override void Poll()
    {
        if (!HandshakeFree || Model.Task is not null) return;
        if (Line.Cranes.Next(Code, Now) is not { } task) return;
        Model.Task = task;
        Handshake.Enqueue(new WorkUnit(task.Tray ?? "", task.Tray ?? task.From, "", "", false, ProcessSeconds: 0, Op: task.Op, Item: task.Tray));
    }

    MoveTask Task => Model.Task ?? throw new InvalidOperationException($"{Code}: 이동 작업 없이 크레인 기록을 씁니다.");

    static EquipmentRecord Blank() => EquipmentRecord.New(0, "", 0, PlcMap.ResultRequest, 0);

    public override EquipmentRecord Request(WorkUnit u) => Blank() with { CarrierCode = Task.Tray, FromLocation = Task.From };

    /// <summary>The pick: the tray this crane was given, or the one MCS chose for a FIFO outbound (J21).</summary>
    public override EquipmentRecord Started(WorkUnit u) => Blank() with { CarrierCode = Task.Tray ?? u.Answer?.DestCarrier, FromLocation = Task.From };

    protected override EquipmentRecord Outcome(WorkUnit u) =>
        Blank() with { CarrierCode = Task.Tray ?? u.Answer?.DestCarrier, ToLocation = u.Answer?.DestLocation };

    public override void Allowed(WorkUnit u) { }

    public override void Refused(WorkUnit u)
    {
        if (Task.Tray is { } held && u.Answer?.RejectCode == HoldNumber)
        {
            // MCS takes no held tray to equipment that works it. M1 has no Hold release, so asking again would only be refused again:
            // the tray is parked where it stands (its slot, REST place or port stays its own) and never asked for again. Counted in LineState.Parked.
            var task = Task;
            Model.Task = null;
            Line.State.Parked.Add(held);
            Line.Log(Code, "parked", held, "", "", new { Now, Tray = held, task.From, task.Op });
            return;
        }
        var retry = Now + RetryDelay(u.Answer);
        Line.Cranes.Retry(Code, Task, retry);
        Model.Task = null;
        Line.WakeAt(retry);
    }

    protected override void Done(WorkUnit u, EquipmentRecord r)
    {
        var task = Task;
        Model.Task = null;
        var refused = _putRefused;
        _putRefused = false;
        if (refused && Routing.Parse(r.ToLocation!).Dock)
        {
            // The dock refused the shipment (a Hold came in between): MES left the tray on its warehouse slot and ended the job, so the tray stays
            // where it was and the FIFO outbound asks again an hour later [가정].
            var retry = Now + 3600;
            Line.Cranes.Add(Code, task with { RetryAt = retry });
            Line.WakeAt(retry);
            return;
        }
        if (refused)
            // Anywhere else MES did not take the put, and M1 has no reaction for it: moving the tray anyway would leave FactorySim and MES disagreeing about
            // where it is. Only lockstep mode hears decisions (Decided), so this halts a lockstep run, as a reused number does.
            throw new FactorySim.Lockstep.LockstepHaltedException($"{Code}: MES가 {r.CarrierCode} 를 {r.ToLocation} 에 내려놓은 완료 보고를 거부했습니다. 출하장 밖의 거부에는 M1 대응이 없어 트레이 위치가 어긋나므로 멈춥니다. 이벤트 줄 파일의 move_done 거부 사유를 확인하세요.");
        Line.TrayPut(Code, task, r.CarrierCode!, r.ToLocation!);
    }
}
