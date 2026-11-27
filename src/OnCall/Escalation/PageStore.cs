using Dapper;
using Npgsql;
using ProvingLine.Contracts;

namespace OnCall.Escalation;

/// <summary>A page as the engine works on it. NextStepWall is when the next escalation step is due; null means nothing is scheduled.</summary>
public sealed record PageRow(long PageId, string EquipmentCode, string OpCode, long DownAt, string Status, short CurrentRank, DateTimeOffset? NextStepWall);

public enum ReviewResult { Done, NotFound, NotEnded }

/// <summary>The newest call of a page whose outcome is still open.</summary>
public sealed record OpenCall(long CallId, short PersonId);

/// <summary>One oncall.calls row with the person's voice. Outcome null means the call is still open; StartedWall is the ring time.</summary>
public sealed record CallRow(long CallId, long PageId, short PersonId, string Language, string? VoiceId, DateTimeOffset StartedWall, DateTimeOffset? EndedWall,
    string? Outcome, int TurnCount);

/// <summary>
/// One oncall.call_turns row as the call service writes it. ToolsUsedJson is a JSON array of the tools run, plus a {"note": ...} entry when the
/// AI said NotInMes without the guard (empty_reply, tool_round_cap); null when there is neither.
/// </summary>
public sealed record TurnRow(long CallId, int TurnNo, string Speaker, string TextOriginal, string? TextKo, string? ToolsUsedJson, bool GuardReplaced, int? LatencyMs);

/// <summary>
/// Dapper SQL over the oncall tables (db/migrations/0007_oncall.sql), as vgf_oncall. Every wall time is passed in from the engine's TimeProvider,
/// never taken from the database's now(), so tests can move the clock.
/// </summary>
public sealed class PageStore(NpgsqlDataSource db)
{
    // Turns whose Korean is being written right now (CallService.TranslateLater). In memory: after a restart nothing is running, so nothing is listed.
    readonly System.Collections.Concurrent.ConcurrentDictionary<(long CallId, int TurnNo), byte> translating = new();

    public void BeginTranslating(long callId, IEnumerable<int> turnNos) { foreach (var n in turnNos) translating[(callId, n)] = 0; }
    public void EndTranslating(long callId, int turnNo) => translating.TryRemove((callId, turnNo), out _);
    public bool IsTranslating(long callId, int turnNo) => translating.ContainsKey((callId, turnNo));

    public async Task<IReadOnlyList<CoverageRow>> CoverageAsync(CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        return (await c.QueryAsync<CoverageRow>(new CommandDefinition(
            "SELECT scope_kind AS ScopeKind, scope_code AS ScopeCode, person_id AS PersonId, rank AS Rank, shift AS Shift FROM oncall.coverage ORDER BY coverage_id",
            cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<OnCallPerson>> PeopleAsync(CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        return (await c.QueryAsync<OnCallPerson>(new CommandDefinition(
            "SELECT person_id AS PersonId, name AS Name, role AS Role, language AS Language, messenger_handle AS MessengerHandle FROM oncall.people ORDER BY person_id",
            cancellationToken: ct))).ToList();
    }

    /// <summary>Everyone who can be paged, with phone and zone (the duty board and the roster rules need both).</summary>
    public async Task<IReadOnlyList<StaffMember>> StaffAsync(CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        return (await c.QueryAsync<StaffMember>(new CommandDefinition("""
            SELECT person_id AS PersonId, name AS Name, role AS Role, language AS Language, phone AS Phone, messenger_handle AS MessengerHandle, zone AS Zone
            FROM oncall.people ORDER BY person_id
            """, cancellationToken: ct))).ToList();
    }

    /// <summary>The roster shifts that cover <paramref name="now"/>, from the latest export only: a shift the last sync did not see is no longer worked.</summary>
    public async Task<IReadOnlyList<RosterShift>> ShiftsAtAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        return (await c.QueryAsync<ShiftDbRow>(new CommandDefinition("""
            SELECT person_id AS PersonId, shift_kind AS Kind, start_wall AS StartWall, end_wall AS EndWall
            FROM oncall.roster_shifts
            WHERE start_wall <= @now AND end_wall > @now AND seen_wall = (SELECT synced_wall FROM oncall.roster_sync WHERE sync_id = 1)
            ORDER BY person_id
            """, new { now }, cancellationToken: ct))).Select(r => new RosterShift(r.PersonId, r.Kind, Utc(r.StartWall), Utc(r.EndWall))).ToList();
    }

    /// <summary>When the roster file was last read in, or null before the first sync.</summary>
    public async Task<DateTimeOffset?> RosterSyncedAsync(CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        return Utc(await c.ExecuteScalarAsync<DateTime?>(new CommandDefinition("SELECT synced_wall FROM oncall.roster_sync WHERE sync_id = 1", cancellationToken: ct)));
    }

    /// <summary>
    /// Writes the shifts of one roster file by (person_id, start_wall), stamps each with this sync's time (seen_wall) and records the sync, all in
    /// one transaction. Rows the file no longer has keep an older stamp and stop counting, without a DELETE. A shift that fails (an unknown person,
    /// a bad span) leaves the last roster as it was.
    /// </summary>
    public async Task UpsertRosterAsync(IReadOnlyList<RosterShift> shifts, IReadOnlyList<string> refs, string sourceFile, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO oncall.roster_shifts (person_id, shift_kind, start_wall, end_wall, source_ref, seen_wall)
            VALUES (@PersonId, @Kind, @StartWall, @EndWall, @Ref, @Now)
            ON CONFLICT ON CONSTRAINT uq_roster_person_start
            DO UPDATE SET shift_kind = EXCLUDED.shift_kind, end_wall = EXCLUDED.end_wall, source_ref = EXCLUDED.source_ref, seen_wall = EXCLUDED.seen_wall
            """, shifts.Select((s, i) => new { s.PersonId, s.Kind, StartWall = s.StartWall.UtcDateTime, EndWall = s.EndWall.UtcDateTime, Ref = refs[i], Now = now.UtcDateTime }),
            tx, cancellationToken: ct));
        await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO oncall.roster_sync (sync_id, synced_wall, source_file, shift_count) VALUES (1, @now, @sourceFile, @count)
            ON CONFLICT (sync_id) DO UPDATE SET synced_wall = EXCLUDED.synced_wall, source_file = EXCLUDED.source_file, shift_count = EXCLUDED.shift_count
            """, new { now, sourceFile, count = shifts.Count }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    /// <summary>Everyone who got a messenger message for this page, oldest first: no one is paged twice, and the last one is who the call goes to.</summary>
    public async Task<IReadOnlyList<short>> MessagedAsync(long pageId, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        return (await c.QueryAsync<short>(new CommandDefinition(
            "SELECT person_id FROM oncall.page_events WHERE page_id = @pageId AND kind = 'messenger_sent' AND person_id IS NOT NULL ORDER BY event_id",
            new { pageId }, cancellationToken: ct))).ToList();
    }

    /// <summary>Creates the page of one stop, or returns the page that stop already has (uq_pages_alert). Created is false for the second.</summary>
    public async Task<(long PageId, bool Created)> InsertPageAsync(string equipmentCode, string opCode, long downAt, DateTimeOffset now, DateTimeOffset nextStep, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        var created = await c.ExecuteScalarAsync<long?>(new CommandDefinition("""
            INSERT INTO oncall.pages (equipment_code, op_code, down_at, started_wall, status, current_rank, next_step_wall)
            VALUES (@equipmentCode, @opCode, @downAt, @now, 'notifying', 1, @nextStep)
            ON CONFLICT ON CONSTRAINT uq_pages_alert DO NOTHING
            RETURNING page_id
            """, new { equipmentCode, opCode, downAt, now, nextStep }, cancellationToken: ct));
        if (created is { } id) return (id, true);
        return (await c.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT page_id FROM oncall.pages WHERE equipment_code = @equipmentCode AND down_at = @downAt",
            new { equipmentCode, downAt }, cancellationToken: ct)), false);
    }

    public async Task<PageRow?> PageAsync(long pageId, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        var row = await c.QuerySingleOrDefaultAsync<PageDbRow>(new CommandDefinition(PageSql + " WHERE page_id = @pageId", new { pageId }, cancellationToken: ct));
        return row?.ToPage();
    }

    /// <summary>Pages not closed yet (resolved closes a page). Acknowledged and unanswered pages stay open so a running machine still resolves them.</summary>
    public async Task<IReadOnlyList<PageRow>> OpenPagesAsync(CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        return (await c.QueryAsync<PageDbRow>(new CommandDefinition(PageSql + " WHERE closed_wall IS NULL ORDER BY page_id", cancellationToken: ct)))
            .Select(r => r.ToPage()).ToList();
    }

    /// <summary>Moves a page on, but only from the status the caller saw, so a step never overwrites a change made in between. False when it had moved.</summary>
    public async Task<bool> MoveAsync(long pageId, string fromStatus, string status, int rank, DateTimeOffset? nextStep, DateTimeOffset? closed, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        return await c.ExecuteAsync(new CommandDefinition("""
            UPDATE oncall.pages SET status = @status, current_rank = @rank, next_step_wall = @nextStep, closed_wall = @closed
            WHERE page_id = @pageId AND status = @fromStatus AND closed_wall IS NULL
            """, new { pageId, fromStatus, status, rank = (short)rank, nextStep, closed }, cancellationToken: ct)) == 1;
    }

    public async Task AddEventAsync(long pageId, DateTimeOffset at, string kind, short? personId, string? detail, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await c.ExecuteAsync(new CommandDefinition(
            "INSERT INTO oncall.page_events (page_id, event_wall, kind, person_id, detail) VALUES (@pageId, @at, @kind, @personId, @detail)",
            new { pageId, at, kind, personId, detail }, cancellationToken: ct));
    }

    /// <summary>The ring of a call: an open calls row (outcome null, no turns yet) that the call task picks up.</summary>
    public async Task<long> InsertCallAsync(long pageId, short personId, string language, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        return await c.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO oncall.calls (page_id, person_id, language, started_wall, outcome, turn_count)
            VALUES (@pageId, @personId, @language, @now, NULL, 0) RETURNING call_id
            """, new { pageId, personId, language, now }, cancellationToken: ct));
    }

    public async Task<OpenCall?> OpenCallAsync(long pageId, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        return await c.QuerySingleOrDefaultAsync<OpenCall>(new CommandDefinition(
            "SELECT call_id AS CallId, person_id AS PersonId FROM oncall.calls WHERE page_id = @pageId AND outcome IS NULL ORDER BY call_id DESC LIMIT 1",
            new { pageId }, cancellationToken: ct));
    }

    /// <summary>Ends an open call with its outcome. False when it was already ended.</summary>
    public async Task<bool> EndCallAsync(long callId, string outcome, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        return await c.ExecuteAsync(new CommandDefinition(
            "UPDATE oncall.calls SET outcome = @outcome, ended_wall = @now WHERE call_id = @callId AND outcome IS NULL",
            new { callId, outcome, now }, cancellationToken: ct)) == 1;
    }

    public async Task<CallRow?> CallAsync(long callId, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        var row = await c.QuerySingleOrDefaultAsync<CallFullDbRow>(new CommandDefinition("""
            SELECT k.call_id AS CallId, k.page_id AS PageId, k.person_id AS PersonId, k.language AS Language, pe.voice_id AS VoiceId,
                   k.started_wall AS StartedWall, k.ended_wall AS EndedWall, k.outcome AS Outcome, k.turn_count AS TurnCount
            FROM oncall.calls k JOIN oncall.people pe ON pe.person_id = k.person_id WHERE k.call_id = @callId
            """, new { callId }, cancellationToken: ct));
        return row is null ? null : new CallRow(row.CallId, row.PageId, row.PersonId, row.Language, row.VoiceId, Utc(row.StartedWall), Utc(row.EndedWall), row.Outcome, row.TurnCount);
    }

    /// <summary>Writes the turns of one exchange and the call's exchange count together, so the log never has half an exchange.</summary>
    public async Task AddTurnsAsync(long callId, IReadOnlyList<TurnRow> turns, int? turnCount, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO oncall.call_turns (call_id, turn_no, speaker, text_original, text_ko, tools_used, guard_replaced, latency_ms)
            VALUES (@CallId, @TurnNo, @Speaker, @TextOriginal, @TextKo, CAST(@ToolsUsedJson AS jsonb), @GuardReplaced, @LatencyMs)
            ON CONFLICT (call_id, turn_no) DO NOTHING
            """, turns, tx, cancellationToken: ct));
        if (turnCount is { } n)
            await c.ExecuteAsync(new CommandDefinition("UPDATE oncall.calls SET turn_count = @n WHERE call_id = @callId", new { n, callId }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    public async Task<TurnRow?> TurnAsync(long callId, int turnNo, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        return await c.QuerySingleOrDefaultAsync<TurnRow>(new CommandDefinition(TurnSql + " WHERE call_id = @callId AND turn_no = @turnNo",
            new { callId, turnNo }, cancellationToken: ct));
    }

    public async Task SetTextKoAsync(long callId, int turnNo, string textKo, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("UPDATE oncall.call_turns SET text_ko = @textKo WHERE call_id = @callId AND turn_no = @turnNo",
            new { callId, turnNo, textKo }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PageSummary>> SummariesAsync(int limit, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        return (await c.QueryAsync<SummaryDbRow>(new CommandDefinition(SummarySql + " ORDER BY p.page_id DESC LIMIT @limit", new { limit }, cancellationToken: ct)))
            .Select(r => r.ToSummary()).ToList();
    }

    public async Task<PageDetail?> DetailAsync(long pageId, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        var page = await c.QuerySingleOrDefaultAsync<SummaryDbRow>(new CommandDefinition(SummarySql + " WHERE p.page_id = @pageId", new { pageId }, cancellationToken: ct));
        if (page is null) return null;
        var events = await c.QueryAsync<EventDbRow>(new CommandDefinition("""
            SELECT e.event_wall AS At, e.kind AS Kind, pe.name AS Person, e.detail AS Detail
            FROM oncall.page_events e LEFT JOIN oncall.people pe ON pe.person_id = e.person_id
            WHERE e.page_id = @pageId ORDER BY e.event_id
            """, new { pageId }, cancellationToken: ct));
        var calls = await c.QueryAsync<CallDbRow>(new CommandDefinition("""
            SELECT k.call_id AS CallId, pe.name AS Person, k.language AS Language, k.started_wall AS StartedWall, k.ended_wall AS EndedWall, k.outcome AS Outcome,
                   k.reviewed_wall AS ReviewedWall
            FROM oncall.calls k JOIN oncall.people pe ON pe.person_id = k.person_id
            WHERE k.page_id = @pageId ORDER BY k.call_id
            """, new { pageId }, cancellationToken: ct));
        // Korean only (spec 7): text_original never leaves the database.
        var turns = (await c.QueryAsync<TurnRow>(new CommandDefinition(
            TurnSql + " WHERE call_id IN (SELECT call_id FROM oncall.calls WHERE page_id = @pageId) ORDER BY call_id, turn_no",
            new { pageId }, cancellationToken: ct))).ToLookup(t => t.CallId);
        return new PageDetail(page.ToSummary(),
            events.Select(e => new PageEvent(Utc(e.At), e.Kind, e.Person, e.Detail)).ToList(),
            calls.Select(k => new CallSummary(k.CallId, k.Person, k.Language, Utc(k.StartedWall), Utc(k.EndedWall), k.Outcome,
                turns[k.CallId].Select(t => new CallTurnView(t.TurnNo, t.Speaker, t.TextKo, ToolCaptions(t.ToolsUsedJson), t.GuardReplaced, t.TextKo is null && translating.ContainsKey((t.CallId, t.TurnNo)))).ToList(),
                Utc(k.ReviewedWall))).ToList());
    }

    /// <summary>Ended calls, newest first (answered ones, and a page's last call when nobody answered it): only the unread when unreviewedOnly. See <see cref="CallReview"/>.</summary>
    public async Task<IReadOnlyList<CallReview>> ReviewsAsync(bool unreviewedOnly, int limit, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        var calls = (await c.QueryAsync<ReviewDbRow>(new CommandDefinition($"""
            SELECT k.call_id AS CallId, k.page_id AS PageId, p.equipment_code AS EquipmentCode, p.op_code AS OpCode, pe.name AS Person, k.language AS Language,
                   k.started_wall AS StartedWall, k.ended_wall AS EndedWall, k.outcome AS Outcome, k.reviewed_wall AS ReviewedWall
            FROM oncall.calls k JOIN oncall.pages p ON p.page_id = k.page_id JOIN oncall.people pe ON pe.person_id = k.person_id
            WHERE k.ended_wall IS NOT NULL{(unreviewedOnly ? " AND k.reviewed_wall IS NULL" : "")}
              -- A ring nobody answered says nothing on its own: only the page's last call shows it (the escalation went on otherwise).
              AND (k.turn_count > 0 OR k.call_id = (SELECT max(k2.call_id) FROM oncall.calls k2 WHERE k2.page_id = k.page_id))
            ORDER BY k.ended_wall DESC, k.call_id DESC LIMIT @limit
            """, new { limit }, cancellationToken: ct))).ToList();
        if (calls.Count == 0) return [];
        var turns = (await c.QueryAsync<TurnRow>(new CommandDefinition(TurnSql + " WHERE call_id = ANY(@ids) ORDER BY call_id, turn_no",
            new { ids = calls.Select(k => k.CallId).ToArray() }, cancellationToken: ct))).ToLookup(t => t.CallId);
        return calls.Select(k =>
        {
            var ai = turns[k.CallId].Where(t => t.Speaker == "ai").ToList();
            return new CallReview(k.CallId, k.PageId, k.EquipmentCode, k.OpCode, k.Person, k.Language, Utc(k.StartedWall), Utc(k.EndedWall), k.Outcome ?? "",
                ai.Select(t => EtaMinutes(t.ToolsUsedJson)).LastOrDefault(e => e is not null),
                ai.SelectMany(t => ToolCaptions(t.ToolsUsedJson)).Where(t => !t.StartsWith("record_response", StringComparison.Ordinal)).Distinct().ToList(),
                ai.Where(t => t.TurnNo > 0 && t.TextKo is { Length: > 0 }).Select(t => t.TextKo!).ToList(),
                ai.Count(t => t.GuardReplaced), Utc(k.ReviewedWall));
        }).ToList();
    }

    /// <summary>Marks an ended call read. Done also when it was read already (the first time stays); NotEnded while it is still going.</summary>
    public async Task<ReviewResult> MarkReviewedAsync(long callId, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        var state = await c.QuerySingleOrDefaultAsync<ReviewStateDbRow>(new CommandDefinition(
            "SELECT ended_wall AS EndedWall FROM oncall.calls WHERE call_id = @callId", new { callId }, cancellationToken: ct));
        if (state is null) return ReviewResult.NotFound;
        if (state.EndedWall is null) return ReviewResult.NotEnded;
        await c.ExecuteAsync(new CommandDefinition(
            "UPDATE oncall.calls SET reviewed_wall = GREATEST(@now, ended_wall) WHERE call_id = @callId AND reviewed_wall IS NULL",
            new { callId, now }, cancellationToken: ct));
        return ReviewResult.Done;
    }

    /// <summary>One more Gemini request for purpose ("answer" or "translation") on the local day of now; failed when it errored or was late.</summary>
    public async Task CountLlmAsync(string purpose, bool failed, DateTimeOffset now, TimeZoneInfo local, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO oncall.llm_usage (day_start_wall, purpose, requests, failures, last_wall) VALUES (@day, @purpose, 1, @f, @now)
            ON CONFLICT (day_start_wall, purpose) DO UPDATE SET requests = oncall.llm_usage.requests + 1,
                failures = oncall.llm_usage.failures + EXCLUDED.failures, last_wall = GREATEST(oncall.llm_usage.last_wall, EXCLUDED.last_wall)
            """, new { day = DayStart(now, local), purpose, f = failed ? 1 : 0, now }, cancellationToken: ct));
    }

    /// <summary>Local midnight of now's day, as a UTC instant: the key of a day's usage row.</summary>
    static DateTimeOffset DayStart(DateTimeOffset now, TimeZoneInfo local)
    {
        var day = TimeZoneInfo.ConvertTime(now, local).Date;
        return new DateTimeOffset(day, local.GetUtcOffset(day)).ToUniversalTime();
    }

    /// <summary>Today's Gemini requests by purpose and every day's total (see <see cref="LlmUsage"/>).</summary>
    public async Task<LlmUsage> LlmUsageAsync(string model, DateTimeOffset now, TimeZoneInfo local, CancellationToken ct)
    {
        var start = DayStart(now, local);
        await using var c = await db.OpenConnectionAsync(ct);
        var rows = (await c.QueryAsync<UsageDbRow>(new CommandDefinition(
            "SELECT day_start_wall AS Day, purpose AS Purpose, requests AS Requests, failures AS Failures, last_wall AS LastWall FROM oncall.llm_usage",
            cancellationToken: ct))).ToList();
        var today = rows.Where(r => Utc(r.Day) == start).ToList();
        return new LlmUsage(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, local).Date), model,
            today.Where(r => r.Purpose == "answer").Sum(r => r.Requests),
            today.Where(r => r.Purpose == "translation").Sum(r => r.Requests),
            today.Sum(r => r.Failures), rows.Sum(r => r.Requests),
            rows.Count == 0 ? null : Utc(rows.Max(r => r.LastWall)));
    }

    /// <summary>The ETA the AI recorded in this turn (record_response eta_minutes), if any.</summary>
    static int? EtaMinutes(string? toolsUsedJson)
    {
        if (toolsUsedJson is null) return null;
        using var doc = System.Text.Json.JsonDocument.Parse(toolsUsedJson);
        foreach (var t in doc.RootElement.EnumerateArray())
            if (t.TryGetProperty("name", out var n) && n.GetString() == "record_response" && t.TryGetProperty("args", out var a)
                && a.TryGetProperty("eta_minutes", out var eta) && eta.ValueKind == System.Text.Json.JsonValueKind.Number && eta.TryGetInt32(out var m))
                return m;
        return null;
    }

    /// <summary>The messenger messages a person received, newest first, each with its page's status now.</summary>
    public async Task<IReadOnlyList<InboxItem>> InboxAsync(short personId, int limit, CancellationToken ct)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        return (await c.QueryAsync<InboxDbRow>(new CommandDefinition("""
            SELECT e.page_id AS PageId, e.detail AS Text, e.event_wall AS At, p.status AS PageStatus
            FROM oncall.page_events e JOIN oncall.pages p ON p.page_id = e.page_id
            WHERE e.kind = 'messenger_sent' AND e.person_id = @personId
            ORDER BY e.event_wall DESC, e.event_id DESC LIMIT @limit
            """, new { personId, limit }, cancellationToken: ct)))
            .Select(r => new InboxItem(r.PageId, r.Text ?? "", Utc(r.At), r.PageStatus)).ToList();
    }

    /// <summary>"get_equipment_status NOTCH-C2" per tool a turn ran: the name and the machine or operation it actually read.</summary>
    static IReadOnlyList<string> ToolCaptions(string? toolsUsedJson)
    {
        if (toolsUsedJson is null) return [];
        using var doc = System.Text.Json.JsonDocument.Parse(toolsUsedJson);
        // Entries without a name are notes ({"note":"empty_reply"} / "tool_round_cap"), not tools.
        return doc.RootElement.EnumerateArray().Where(t => t.TryGetProperty("name", out _)).Select(t =>
        {
            var name = t.GetProperty("name").GetString() ?? "";
            return t.TryGetProperty("target", out var target) && target.ValueKind == System.Text.Json.JsonValueKind.String && target.GetString() is { Length: > 0 } code
                ? $"{name} {code}" : name;
        }).ToList();
    }

    const string TurnSql = """
        SELECT call_id AS CallId, turn_no AS TurnNo, speaker AS Speaker, text_original AS TextOriginal, text_ko AS TextKo,
               tools_used::text AS ToolsUsedJson, guard_replaced AS GuardReplaced, latency_ms AS LatencyMs
        FROM oncall.call_turns
        """;

    const string PageSql =
        "SELECT page_id AS PageId, equipment_code AS EquipmentCode, op_code AS OpCode, down_at AS DownAt, status AS Status, current_rank AS CurrentRank, next_step_wall AS NextStepWall FROM oncall.pages";

    const string SummarySql = """
        SELECT p.page_id AS PageId, p.equipment_code AS EquipmentCode, p.op_code AS OpCode, p.status AS Status, p.current_rank AS CurrentRank,
               (SELECT pe.name FROM oncall.page_events e JOIN oncall.people pe ON pe.person_id = e.person_id
                WHERE e.page_id = p.page_id AND e.kind = 'messenger_sent' ORDER BY e.event_id DESC LIMIT 1) AS CurrentPerson,
               p.started_wall AS StartedWall, p.closed_wall AS ClosedWall
        FROM oncall.pages p
        """;

    // Npgsql reads timestamptz as a UTC DateTime; the read models carry DateTimeOffset.
    static DateTimeOffset Utc(DateTime t) => new(DateTime.SpecifyKind(t, DateTimeKind.Utc));
    static DateTimeOffset? Utc(DateTime? t) => t is { } v ? Utc(v) : null;

    sealed class PageDbRow
    {
        public long PageId { get; init; }
        public string EquipmentCode { get; init; } = "";
        public string OpCode { get; init; } = "";
        public long DownAt { get; init; }
        public string Status { get; init; } = "";
        public short CurrentRank { get; init; }
        public DateTime? NextStepWall { get; init; }
        public PageRow ToPage() => new(PageId, EquipmentCode, OpCode, DownAt, Status, CurrentRank, Utc(NextStepWall));
    }

    sealed class SummaryDbRow
    {
        public long PageId { get; init; }
        public string EquipmentCode { get; init; } = "";
        public string OpCode { get; init; } = "";
        public string Status { get; init; } = "";
        public short CurrentRank { get; init; }
        public string? CurrentPerson { get; init; }
        public DateTime StartedWall { get; init; }
        public DateTime? ClosedWall { get; init; }
        public PageSummary ToSummary() => new(PageId, EquipmentCode, OpCode, Status, CurrentRank, CurrentPerson, Utc(StartedWall), Utc(ClosedWall));
    }

    sealed class ShiftDbRow
    {
        public short PersonId { get; init; }
        public string Kind { get; init; } = "";
        public DateTime StartWall { get; init; }
        public DateTime EndWall { get; init; }
    }

    sealed class EventDbRow
    {
        public DateTime At { get; init; }
        public string Kind { get; init; } = "";
        public string? Person { get; init; }
        public string? Detail { get; init; }
    }

    sealed class CallDbRow
    {
        public long CallId { get; init; }
        public string Person { get; init; } = "";
        public string Language { get; init; } = "";
        public DateTime StartedWall { get; init; }
        public DateTime? EndedWall { get; init; }
        public string? Outcome { get; init; }
        public DateTime? ReviewedWall { get; init; }
    }

    sealed class UsageDbRow
    {
        public DateTime Day { get; init; }
        public string Purpose { get; init; } = "";
        public int Requests { get; init; }
        public int Failures { get; init; }
        public DateTime LastWall { get; init; }
    }

    sealed class ReviewStateDbRow
    {
        public DateTime? EndedWall { get; init; }
    }

    sealed class ReviewDbRow
    {
        public long CallId { get; init; }
        public long PageId { get; init; }
        public string EquipmentCode { get; init; } = "";
        public string OpCode { get; init; } = "";
        public string Person { get; init; } = "";
        public string Language { get; init; } = "";
        public DateTime StartedWall { get; init; }
        public DateTime EndedWall { get; init; }
        public string? Outcome { get; init; }
        public DateTime? ReviewedWall { get; init; }
    }

    sealed class CallFullDbRow
    {
        public long CallId { get; init; }
        public long PageId { get; init; }
        public short PersonId { get; init; }
        public string Language { get; init; } = "";
        public string? VoiceId { get; init; }
        public DateTime StartedWall { get; init; }
        public DateTime? EndedWall { get; init; }
        public string? Outcome { get; init; }
        public int TurnCount { get; init; }
    }

    sealed class InboxDbRow
    {
        public long PageId { get; init; }
        public string? Text { get; init; }
        public DateTime At { get; init; }
        public string PageStatus { get; init; } = "";
    }
}
