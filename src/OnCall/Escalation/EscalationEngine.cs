using Microsoft.Extensions.Options;
using ProvingLine.Contracts;

namespace OnCall.Escalation;

/// <summary>How an acknowledgement ended.</summary>
public enum AckResult { Done, NotFound, Closed }

/// <summary>
/// The paging state machine of spec 5, on the wall clock (TimeProvider). A page is one breakdown stop (equipment code + factory down_at):
/// notifying (messenger sent, waiting AckWait) → calling (a call row is open: it rings for Ring, or runs MaxCall from the ring once answered, plus
/// NextRankWait) → the next rank, notifying again
/// after NextRankWait → ... → unanswered after rank 3. Acknowledged and en_route stop it; the alert leaving the overview resolves it.
/// Every change writes a page_events row. All steps run one at a time in this process; status moves are also compare-and-set in SQL.
/// </summary>
public sealed class EscalationEngine(TimeProvider time, PageStore store, IMesReader mes, IMessenger messenger, IOptions<OnCallOptions> options,
    ILogger<EscalationEngine> log)
{
    const int LastRank = Coverage.LastRank;

    /// <summary>Outcomes a call can report through <see cref="ApplyOutcomeAsync"/>.</summary>
    public static readonly IReadOnlySet<string> Outcomes = new HashSet<string>(StringComparer.Ordinal)
        { "acknowledged", "en_route", "declined", "need_help", "no_answer", "failed" };

    readonly SemaphoreSlim _gate = new(1, 1);
    readonly Dictionary<string, string> _opNames = new(StringComparer.Ordinal);
    long? _lastAsOf;

    OnCallOptions O => options.Value;

    /// <summary>An unscheduled stop: the only alert that pages (spec 5).</summary>
    public static bool IsBreakdown(FloorAlert a) => a is { Kind: "equipment_down", Severity: "critical", Since: not null };

    /// <summary>
    /// Pages the current breakdown of a machine and messages rank 1. The op code and down time come from the overview alert, so the page matches
    /// what the operator sees. A second call for the same stop returns the same page and sends nothing. Null when the machine is not stopped by breakdown.
    /// </summary>
    public async Task<long?> StartAsync(string equipmentCode, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var overview = await mes.OverviewAsync(ct);
            Remember(overview);
            var alert = overview.Alerts.FirstOrDefault(a => IsBreakdown(a) && a.Subject == equipmentCode);
            if (alert is null) return null;
            var now = time.GetUtcNow();
            var (pageId, created) = await store.InsertPageAsync(equipmentCode, alert.OpCode, alert.Since!.Value, now, now + O.AckWait, ct);
            if (!created) return pageId;

            if (!_opNames.ContainsKey(alert.OpCode)) await RememberOpNameAsync(equipmentCode, alert.OpCode, ct);
            var page = await store.PageAsync(pageId, ct) ?? throw new InvalidOperationException($"page {pageId} vanished");
            log.LogInformation("호출 {PageId}: {Equipment} 고장 정지, 1순위에 알립니다.", pageId, equipmentCode);
            await NotifyAsync(page, 1, null, now, ct);
            return pageId;
        }
        finally { _gate.Release(); }
    }

    /// <summary>One pass over the open pages: resolve what runs again, then take every step that is due.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow();
            FloorOverview? overview = null;
            try
            {
                overview = await mes.OverviewAsync(ct);
                Remember(overview);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                // Escalation still runs on the wall clock; only the "did it run again" check waits for the next pass.
                log.LogWarning("MES 서버가 응답하지 않아 해소 확인을 다음 차례로 미룹니다({Error}).", e.GetType().Name);
            }

            foreach (var page in await store.OpenPagesAsync(ct))
            {
                if (overview is not null && !overview.Alerts.Any(a => a.Kind == "equipment_down" && a.Subject == page.EquipmentCode))
                {
                    await ResolveAsync(page, now, ct);
                    continue;
                }
                if (page.NextStepWall is not { } due || due > now) continue;
                if (page.Status == "notifying") await CallAsync(page, now, ct);
                else if (page.Status == "calling")
                {
                    await EndOpenCallAsync(page, "no_answer", now, ct);
                    await EscalateAsync(page, "no_answer", now, ct);
                }
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>The inbox's 확인 button: the page is acknowledged and escalation stops.</summary>
    public async Task<AckResult> AckAsync(long pageId, short personId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var page = await store.PageAsync(pageId, ct);
            if (page is null) return AckResult.NotFound;
            if (page.Status == "resolved") return AckResult.Closed;
            if (page.Status is "acknowledged" or "en_route") return AckResult.Done;
            var now = time.GetUtcNow();
            if (!await store.MoveAsync(pageId, page.Status, "acknowledged", page.CurrentRank, null, null, ct)) return AckResult.Closed;
            await EndOpenCallAsync(page, "acknowledged", now, ct); // a call still ringing must not stay open for the call task
            await store.AddEventAsync(pageId, now, "ack", personId, "알림함에서 확인했습니다.", ct);
            log.LogInformation("호출 {PageId}: 사람 {PersonId}이 확인했습니다.", pageId, personId);
            return AckResult.Done;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// The ringing call was answered: from now the page waits MaxCall from the ring (plus NextRankWait) instead of the ring time. Nothing happens
    /// when the page has moved on or <paramref name="callId"/> is no longer its open call.
    /// </summary>
    public async Task AnsweredAsync(long pageId, long callId, DateTimeOffset ringWall, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (await store.PageAsync(pageId, ct) is not { Status: "calling" } page || (await store.OpenCallAsync(pageId, ct))?.CallId != callId) return;
            await store.MoveAsync(pageId, "calling", "calling", page.CurrentRank, ringWall + O.MaxCall + O.NextRankWait, null, ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// What a call ended with. The open call row gets the outcome. acknowledged and en_route set that status; declined and need_help pass the page
    /// to the next rank at once; no_answer and failed leave it calling and due now, so the next tick passes it on, and failed also sends the person
    /// the page's message (the call promised it). Those four act only on a page still calling whose open call this closes: a page acknowledged in the
    /// inbox meanwhile stays as it is. False when nothing was applied (page gone, closed or moved on).
    /// </summary>
    public async Task<bool> ApplyOutcomeAsync(long pageId, string outcome, CancellationToken ct)
    {
        if (!Outcomes.Contains(outcome)) throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown call outcome.");
        await _gate.WaitAsync(ct);
        try
        {
            var page = await store.PageAsync(pageId, ct);
            if (page is null || page.Status == "resolved") return false;
            var handsOver = outcome is not ("acknowledged" or "en_route");
            if (handsOver && page.Status != "calling") return false;
            var now = time.GetUtcNow();
            var caller = await EndOpenCallAsync(page, outcome, now, ct);
            if (handsOver && caller is null) return false;
            switch (outcome)
            {
                case "acknowledged" or "en_route":
                    if (await store.MoveAsync(pageId, page.Status, outcome, page.CurrentRank, null, null, ct))
                        await store.AddEventAsync(pageId, now, "ack", caller?.PersonId, outcome == "en_route" ? "통화에서 현장으로 간다고 답했습니다." : "통화에서 확인했습니다.", ct);
                    break;
                case "declined" or "need_help":
                    await RefreshAsOfAsync(ct);
                    await EscalateAsync(page, outcome, now, ct);
                    break;
                default: // no_answer, failed
                    await store.MoveAsync(pageId, page.Status, page.Status, page.CurrentRank, now, null, ct);
                    if (outcome == "failed" && await store.CallAsync(caller!.CallId, ct) is { } call)
                    {
                        await RefreshAsOfAsync(ct);
                        await MessageAsync(page, call.PersonId, call.Language, ct);
                    }
                    break;
            }
            return true;
        }
        finally { _gate.Release(); }
    }

    async Task ResolveAsync(PageRow page, DateTimeOffset now, CancellationToken ct)
    {
        if (!await store.MoveAsync(page.PageId, page.Status, "resolved", page.CurrentRank, null, now, ct)) return;
        await EndOpenCallAsync(page, "resolved", now, ct);
        await store.AddEventAsync(page.PageId, now, "resolved", null, "설비가 다시 가동되어 호출을 닫습니다.", ct);
        log.LogInformation("호출 {PageId}: {Equipment} 가 다시 가동되어 닫았습니다.", page.PageId, page.EquipmentCode);
    }

    /// <summary>
    /// No acknowledgement in time: ring the person who got the current rank's message, and only them, so nobody is called without a message first.
    /// The call task picks up this open row; it never creates a second one.
    /// </summary>
    async Task CallAsync(PageRow page, DateTimeOffset now, CancellationToken ct)
    {
        var messaged = await store.MessagedAsync(page.PageId, ct);
        var person = messaged.Count > 0 ? (await store.StaffAsync(ct)).FirstOrDefault(p => p.PersonId == messaged[^1]) : null;
        if (person is null)
        {
            await EscalateAsync(page, "no_answer", now, ct);
            return;
        }
        var rank = page.CurrentRank;
        // Unanswered it rings for Ring; AnsweredAsync gives an answered call MaxCall from the ring.
        if (!await store.MoveAsync(page.PageId, page.Status, "calling", rank, now + O.Ring + O.NextRankWait, null, ct)) return;
        await store.InsertCallAsync(page.PageId, person.PersonId, person.Language, now, ct);
        await store.AddEventAsync(page.PageId, now, "call_started", person.PersonId, $"{rank}순위 {person.Name}에게 전화를 겁니다.", ct);
        log.LogInformation("호출 {PageId}: {Rank}순위에게 전화를 겁니다.", page.PageId, rank);
    }

    /// <summary>Passes the page to the next rank that has someone, with a messenger message; after the last rank it stays unanswered.</summary>
    async Task EscalateAsync(PageRow page, string reason, DateTimeOffset now, CancellationToken ct)
    {
        if (page.CurrentRank < LastRank && await FindAsync(page, page.CurrentRank + 1, ct) is not null)
        {
            await NotifyAsync(page, page.CurrentRank + 1, reason, now, ct);
            return;
        }
        if (!await store.MoveAsync(page.PageId, page.Status, "unanswered", page.CurrentRank, null, null, ct)) return;
        await store.AddEventAsync(page.PageId, now, "escalated", null, "무응답 상태로 남깁니다. 3순위까지 확인한 사람이 없습니다.", ct);
        log.LogWarning("호출 {PageId}: {Equipment} 3순위까지 응답이 없습니다.", page.PageId, page.EquipmentCode);
    }

    /// <summary>
    /// Messages the person at <paramref name="fromRank"/> (or the next rank that has someone) and waits for an acknowledgement: AckWait at rank 1,
    /// NextRankWait after an escalation. <paramref name="reason"/> is null for the first message of a page.
    /// </summary>
    async Task NotifyAsync(PageRow page, int fromRank, string? reason, DateTimeOffset now, CancellationToken ct)
    {
        var target = await FindAsync(page, fromRank, ct);
        if (target is null)
        {
            if (await store.MoveAsync(page.PageId, page.Status, "unanswered", page.CurrentRank, null, null, ct))
                await store.AddEventAsync(page.PageId, now, "escalated", null, "무응답 상태로 남깁니다. 담당 범위에 근무 중인 사람이 없습니다.", ct);
            return;
        }
        var (rank, person) = target.Value;
        var wait = reason is null ? O.AckWait : O.NextRankWait;
        if (!await store.MoveAsync(page.PageId, page.Status, "notifying", rank, now + wait, null, ct)) return;
        if (reason is not null)
            await store.AddEventAsync(page.PageId, now, "escalated", person.PersonId, $"{rank}순위 {person.Name}에게 넘깁니다({ReasonKo(reason)}).", ct);
        if (person.Substitute)
            log.LogInformation("호출 {PageId}: {Rank}순위 담당 {Owner}이(가) 근무가 아니라 같은 구역의 {Person}에게 알립니다.", page.PageId, rank, person.ForPersonId, person.PersonId);
        await MessageAsync(page, person.PersonId, person.Language, ct);
    }

    /// <summary>The page's messenger message in the person's language, with the minutes since the stop by the last overview read.</summary>
    async Task MessageAsync(PageRow page, short personId, string language, CancellationToken ct)
    {
        var minutes = (int)Math.Max(0, ((_lastAsOf ?? page.DownAt) - page.DownAt) / 60);
        var opName = language == "ko" && _opNames.TryGetValue(page.OpCode, out var name) ? $"{page.OpCode} {name}" : page.OpCode;
        await messenger.SendAsync(page.PageId, personId, Phrases.MessengerText(language, page.EquipmentCode, opName, minutes), ct);
    }

    /// <summary>
    /// The first rank from <paramref name="fromRank"/> to 3 that has someone on the roster now, owner or same-zone substitute. Nobody who already
    /// got a message for this page is chosen again, at any rank.
    /// </summary>
    async Task<(int Rank, Duty Person)?> FindAsync(PageRow page, int fromRank, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var used = (await store.MessagedAsync(page.PageId, ct)).ToHashSet();
        return Coverage.FirstFrom(await store.CoverageAsync(ct), await store.StaffAsync(ct), await store.ShiftsAtAsync(now, ct),
            page.EquipmentCode, page.OpCode, fromRank, now, used);
    }

    /// <summary>Ends the page's open call, if any, with a call_ended event. Returns that call, or null when this closed none.</summary>
    async Task<OpenCall?> EndOpenCallAsync(PageRow page, string outcome, DateTimeOffset now, CancellationToken ct)
    {
        if (await store.OpenCallAsync(page.PageId, ct) is not { } call || !await store.EndCallAsync(call.CallId, outcome, now, ct)) return null;
        await store.AddEventAsync(page.PageId, now, "call_ended", call.PersonId, outcome, ct);
        return call;
    }

    async Task RefreshAsOfAsync(CancellationToken ct)
    {
        try { Remember(await mes.OverviewAsync(ct)); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning("MES 서버가 응답하지 않아 마지막으로 읽은 시각으로 경과 시간을 적습니다({Error}).", e.GetType().Name);
        }
    }

    /// <summary>The operation name for the Korean message, from the machine itself. Only a nicety: without it the message names the op code alone.</summary>
    async Task RememberOpNameAsync(string equipmentCode, string opCode, CancellationToken ct)
    {
        try
        {
            if (await mes.EquipmentAsync(equipmentCode, ct) is { } equipment && equipment.OpCode == opCode) _opNames[opCode] = equipment.OpNameKo;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning("설비 {Equipment} 정보를 읽지 못해 공정 코드만 적습니다({Error}).", equipmentCode, e.GetType().Name);
        }
    }

    void Remember(FloorOverview overview)
    {
        _lastAsOf = overview.AsOf;
        foreach (var op in overview.Ops) _opNames[op.OpCode] = op.NameKo;
    }

    static string ReasonKo(string reason) => reason switch
    {
        "declined" => "거절",
        "need_help" => "도움 요청",
        "failed" => "통화 실패",
        _ => "응답 없음",
    };
}
