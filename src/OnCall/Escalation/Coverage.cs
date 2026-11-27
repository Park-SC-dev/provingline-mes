using ProvingLine.Contracts;

namespace OnCall.Escalation;

/// <summary>
/// One row of oncall.coverage: who owns which rank for a machine, an operation or the whole line. Shift is kept from 0007 but no longer read:
/// the roster decides who works now (spec D10).
/// </summary>
public sealed record CoverageRow(string ScopeKind, string ScopeCode, short PersonId, short Rank, string Shift);

/// <summary>A person as paging needs them: how to reach them and the zone whose people stand in for them. Zone is null for nobody yet placed.</summary>
public sealed record StaffMember(short PersonId, string Name, string Role, string Language, string Phone, string MessengerHandle, string? Zone);

/// <summary>One shift of oncall.roster_shifts. It covers the half-open wall-clock interval [StartWall, EndWall), so a night shift crosses midnight.</summary>
public sealed record RosterShift(short PersonId, string Kind, DateTimeOffset StartWall, DateTimeOffset EndWall)
{
    public bool Covers(DateTimeOffset t) => StartWall <= t && t < EndWall;
}

/// <summary>Who is paged at a rank (spec 4, D10). Pure, so the rules are tested without a clock or a database.</summary>
public static class Coverage
{
    public const int LastRank = 3;

    /// <summary>
    /// The person for this machine at <paramref name="rank"/> at <paramref name="now"/>. The owner comes from the equipment rule, else the machine's
    /// operation, else the line rule (scope code "*"). An owner on shift takes it. Otherwise the person on shift in the owner's zone with the lowest
    /// person_id stands in: a substitute at ranks 1 and 2, and at rank 3 simply the MES manager on shift. Nobody in <paramref name="used"/> (already
    /// paged for this page, at any rank) is returned. Null when no one is left; the caller then moves on to the next rank.
    /// </summary>
    public static Duty? Resolve(IReadOnlyList<CoverageRow> rows, IReadOnlyList<StaffMember> people, IReadOnlyList<RosterShift> onShift,
        string equipmentCode, string opCode, int rank, DateTimeOffset now, IReadOnlySet<short>? used = null)
    {
        var atRank = rows.Where(r => r.Rank == rank).ToList();
        var row = atRank.FirstOrDefault(r => r.ScopeKind == "equipment" && r.ScopeCode == equipmentCode)
            ?? atRank.FirstOrDefault(r => r.ScopeKind == "op" && r.ScopeCode == opCode)
            ?? atRank.FirstOrDefault(r => r.ScopeKind == "line" && r.ScopeCode == "*");
        if (row is null || people.FirstOrDefault(p => p.PersonId == row.PersonId) is not { } owner) return null;

        var working = onShift.Where(s => s.Covers(now)).Select(s => s.PersonId).ToHashSet();
        bool Free(StaffMember p) => working.Contains(p.PersonId) && used?.Contains(p.PersonId) != true;
        if (Free(owner)) return ToDuty(owner, null);

        if (owner.Zone is null) return null;
        var standIn = people.Where(p => p.Zone == owner.Zone && p.PersonId != owner.PersonId && Free(p)).OrderBy(p => p.PersonId).FirstOrDefault();
        if (standIn is null) return null;
        return ToDuty(standIn, rank < LastRank ? owner.PersonId : null);
    }

    /// <summary>The first rank from <paramref name="fromRank"/> to 3 that has someone, and that person.</summary>
    public static (int Rank, Duty Duty)? FirstFrom(IReadOnlyList<CoverageRow> rows, IReadOnlyList<StaffMember> people, IReadOnlyList<RosterShift> onShift,
        string equipmentCode, string opCode, int fromRank, DateTimeOffset now, IReadOnlySet<short>? used = null)
    {
        for (var rank = fromRank; rank <= LastRank; rank++)
            if (Resolve(rows, people, onShift, equipmentCode, opCode, rank, now, used) is { } duty)
                return (rank, duty);
        return null;
    }

    /// <summary>Rank 1 of every operation and every equipment rule, and the manager on shift (spec D11). Scopes with nobody on shift are left out.</summary>
    public static DutyBoard Board(IReadOnlyList<CoverageRow> rows, IReadOnlyList<StaffMember> people, IReadOnlyList<RosterShift> onShift,
        DateTimeOffset now, DateTimeOffset? syncedWall)
    {
        Dictionary<string, Duty> Rank1(string kind) => rows
            .Where(r => r.ScopeKind == kind && r.Rank == 1)
            .Select(r => (r.ScopeCode, Duty: kind == "op" ? Resolve(rows, people, onShift, "", r.ScopeCode, 1, now) : Resolve(rows, people, onShift, r.ScopeCode, "", 1, now)))
            .Where(x => x.Duty is not null)
            .ToDictionary(x => x.ScopeCode, x => x.Duty!, StringComparer.Ordinal);
        return new DutyBoard(now, syncedWall, Rank1("op"), Rank1("equipment"), Resolve(rows, people, onShift, "", "", LastRank, now));
    }

    static Duty ToDuty(StaffMember p, short? forPersonId) =>
        new(p.PersonId, p.Name, p.Language, p.Phone, p.MessengerHandle, forPersonId is not null, forPersonId);
}
