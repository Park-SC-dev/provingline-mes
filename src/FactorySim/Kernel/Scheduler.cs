namespace FactorySim.Kernel;

/// <summary>One planned thing. Tick is factory_ts, in factory seconds. Payload is canonical JSON, so a queue always serializes to the same bytes.</summary>
public sealed record ScheduledEvent(long Tick, long Seq, string Kind, string Equipment, string Payload = "{}");

/// <summary>The clock and the queue as a checkpoint stores them (checkpoint.md section 2).</summary>
public sealed record SchedulerState(long Tick, long NextSeq, IReadOnlyList<ScheduledEvent> Queue);

/// <summary>
/// The event queue and the factory clock. Events run by (tick, seq), so two events at the same tick have one order, the one they were planned in.
/// The clock moves only when an event is taken: nothing here reads real time.
/// </summary>
public sealed class Scheduler
{
    /// <summary>checkpoint.md section 1: same-time events order by (tick, seq).</summary>
    public static readonly IComparer<ScheduledEvent> TickThenSeq = Comparer<ScheduledEvent>.Create((a, b) =>
        a.Tick != b.Tick ? a.Tick.CompareTo(b.Tick) : a.Seq.CompareTo(b.Seq));

    readonly SortedSet<ScheduledEvent> _queue;

    /// <param name="order">Only a test changes this: it is how a test shows that the order of same-tick events reaches the event hash.</param>
    public Scheduler(IComparer<ScheduledEvent>? order = null) => _queue = new(order ?? TickThenSeq);

    public long Tick { get; private set; }
    public long NextSeq { get; private set; } = 1;
    public IReadOnlyList<ScheduledEvent> Pending => [.. _queue];

    public ScheduledEvent Schedule(long tick, string kind, string equipment, string payload = "{}")
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(tick, Tick);
        var e = new ScheduledEvent(tick, Stamp(), kind, equipment, payload);
        if (!_queue.Add(e)) throw new InvalidOperationException($"사건 (tick {e.Tick}, seq {e.Seq})이 이미 있습니다. 번호를 두 번 발행했습니다.");
        return e;
    }

    /// <summary>A number for something that happened now. Events and log lines share the counter, so (tick, seq) is unique.</summary>
    public long Stamp() => NextSeq++;

    public ScheduledEvent? Peek() => _queue.Count == 0 ? null : _queue.Min;

    /// <summary>Takes the next event and moves the clock to it. Null when nothing is planned.</summary>
    public ScheduledEvent? Take()
    {
        if (_queue.Min is not { } e) return null;
        _queue.Remove(e);
        Tick = e.Tick;
        return e;
    }

    public SchedulerState Capture() => new(Tick, NextSeq, Pending);

    public static Scheduler Restore(SchedulerState state, IComparer<ScheduledEvent>? order = null)
    {
        var s = new Scheduler(order) { Tick = state.Tick, NextSeq = state.NextSeq };
        foreach (var e in state.Queue)
        {
            if (e.Seq >= state.NextSeq || e.Tick < state.Tick)
                throw new StateFormatException($"큐의 사건 (tick {e.Tick}, seq {e.Seq})이 시계(tick {state.Tick}, 다음 seq {state.NextSeq})와 맞지 않습니다. 체크포인트를 다시 만드세요.");
            if (!s._queue.Add(e))
                throw new StateFormatException($"큐에 같은 (tick {e.Tick}, seq {e.Seq}) 사건이 두 번 있습니다. 하나를 버리면 공장이 조용히 달라집니다. 체크포인트를 다시 만드세요.");
        }
        return s;
    }
}
