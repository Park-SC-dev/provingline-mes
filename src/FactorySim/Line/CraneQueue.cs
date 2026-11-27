namespace FactorySim.Line;

/// <summary>
/// Each crane's moves to do, oldest first (J20). A crane works one move at a time and the move takes no time (J2): request, pick and put are one handshake at one
/// factory second. A refused request goes back with the second it may ask again, and the moves behind it go first in the meantime, so a full destination
/// (NO_DESTINATION) does not stop the crane's other work. The queue is part of the line state (LineState.Cranes).
/// </summary>
public sealed class CraneQueue(LineState state)
{
    List<MoveTask> Of(string crane) => state.Cranes.TryGetValue(crane, out var q) ? q : state.Cranes[crane] = [];

    public void Add(string crane, MoveTask task) => Of(crane).Add(task);

    /// <summary>The first move the crane may ask for at now, taken off the queue. Null: none is due.</summary>
    public MoveTask? Next(string crane, long now)
    {
        var q = Of(crane);
        var i = q.FindIndex(t => t.RetryAt <= now);
        if (i < 0) return null;
        var task = q[i];
        q.RemoveAt(i);
        return task;
    }

    /// <summary>A refused move goes back to its place at the front, to be asked again at retryAt.</summary>
    public void Retry(string crane, MoveTask task, long retryAt) => Of(crane).Insert(0, task with { RetryAt = retryAt });

    public int Count(string crane) => Of(crane).Count;

    /// <summary>All moves still to do, every crane.</summary>
    public int Total => state.Cranes.Values.Sum(q => q.Count);
}
