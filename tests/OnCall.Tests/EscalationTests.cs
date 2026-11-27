using ProvingLine.Contracts;
using System.Net;
using System.Net.Http.Json;
using OnCall.Escalation;

namespace OnCall.Tests;

/// <summary>
/// Paging on the wall clock (spec 5) with the production waits: 300 s to acknowledge, then a call that rings 60 s (240 s once answered), then
/// 120 s before the next rank.
/// The roster has everyone on shift unless a test says otherwise. COAT-A1 at P03: rank 1 is person 1 (equipment rule), rank 2 person 2
/// (the P01-P06 deputy from assembly), rank 3 person 6, the MES manager.
/// </summary>
public class EscalationTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<(OnCallHarness H, long PageId)> PagedAsync(string code = "COAT-A1", string op = "P03", short[]? onShift = null)
    {
        var h = await OnCallHarness.CreateAsync(onShift);
        h.Mes.AsOf = 100_000;
        h.Mes.Down(code, op, since: 100_000 - 37 * 60, opNameKo: "코팅");
        return (h, await h.PageAsync(code));
    }

    [Fact]
    public async Task Start_sends_messenger_to_rank1()
    {
        var (h, id) = await PagedAsync();
        await using var _ = h;

        var inbox = await h.InboxAsync(1);
        var item = Assert.Single(inbox);
        Assert.Equal(id, item.PageId);
        Assert.Equal("notifying", item.PageStatus);
        Assert.Contains("COAT-A1", item.Text);
        Assert.Contains("37분", item.Text); // minutes since the stop, Plant.Api asOf - since
        Assert.Empty(await h.InboxAsync(6));

        var detail = await h.DetailAsync(id);
        Assert.Equal("notifying", detail.Page.Status);
        Assert.Equal("P03", detail.Page.OpCode);
        Assert.Equal(1, detail.Page.CurrentRank);
        Assert.Equal("김도윤", detail.Page.CurrentPerson);
        Assert.Equal(h.Time.GetUtcNow(), detail.Page.StartedWall);
        Assert.Equal(["messenger_sent"], detail.Events.Select(e => e.Kind));
    }

    [Fact]
    public async Task Start_twice_same_alert_one_page()
    {
        await using var h = await OnCallHarness.CreateAsync();
        h.Mes.Down("COAT-A1", "P03", since: 90_000);

        var ids = await Task.WhenAll(h.PageAsync("COAT-A1"), h.PageAsync("COAT-A1"));
        var again = await h.PageAsync("COAT-A1");

        Assert.Equal(ids[0], ids[1]);
        Assert.Equal(ids[0], again);
        Assert.Equal(1L, await h.Scalar<long>("SELECT count(*) FROM oncall.pages"));
        Assert.Single(await h.InboxAsync(1)); // one messenger message, not three
    }

    [Fact]
    public async Task Page_for_a_machine_that_is_not_down_is_refused()
    {
        await using var h = await OnCallHarness.CreateAsync();
        var r = await h.Client.PostAsJsonAsync("/api/oncall/pages", new { equipmentCode = "COAT-A1" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal("설비 COAT-A1는 지금 고장 정지 상태가 아닙니다.", await r.Content.ReadAsStringAsync(Ct));
    }

    // A page on another site must not be able to start, answer or end calls on the local demo (security review NV1, 2026-11-18).
    [Theory]
    [InlineData("https://evil.example", HttpStatusCode.Forbidden)]
    [InlineData("null", HttpStatusCode.Forbidden)]
    [InlineData("http://localhost:5181", HttpStatusCode.Conflict)]
    [InlineData("http://127.0.0.1:5173", HttpStatusCode.Conflict)]
    public async Task Writes_from_another_site_are_refused(string origin, HttpStatusCode expected)
    {
        await using var h = await OnCallHarness.CreateAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/oncall/pages") { Content = JsonContent.Create(new { equipmentCode = "COAT-A1" }) };
        request.Headers.Add("Origin", origin);
        var r = await h.Client.SendAsync(request, Ct);
        Assert.Equal(expected, r.StatusCode);
        if (expected == HttpStatusCode.Forbidden) Assert.Equal("다른 사이트에서 온 요청은 받지 않습니다.", await r.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task No_ack_after_wait_starts_call()
    {
        var (h, id) = await PagedAsync();
        await using var _ = h;

        await h.AdvanceAndTickAsync(299);
        Assert.Equal("notifying", (await h.DetailAsync(id)).Page.Status);

        await h.AdvanceAndTickAsync(2);
        var detail = await h.DetailAsync(id);
        Assert.Equal("calling", detail.Page.Status);
        Assert.Contains(detail.Events, e => e.Kind == "call_started" && e.Person == "김도윤");
        var call = Assert.Single(detail.Calls);
        Assert.Equal("김도윤", call.Person);
        Assert.Equal("ko", call.Language);
        Assert.Null(call.Outcome);
        Assert.Empty(call.Turns);
    }

    [Fact]
    public async Task Ack_stops_escalation()
    {
        var (h, id) = await PagedAsync();
        await using var _ = h;

        var r = await h.Client.PostAsJsonAsync($"/api/oncall/pages/{id}/ack", new { personId = 1 }, Ct);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        await h.AdvanceAndTickAsync(1000);

        var detail = await h.DetailAsync(id);
        Assert.Equal("acknowledged", detail.Page.Status);
        Assert.Contains(detail.Events, e => e.Kind == "ack" && e.Person == "김도윤");
        Assert.Empty(detail.Calls);
        Assert.Equal("acknowledged", (await h.InboxAsync(1))[0].PageStatus);
    }

    [Fact]
    public async Task Ack_while_calling_ends_the_open_call()
    {
        var (h, id) = await PagedAsync();
        await using var _ = h;
        await h.AdvanceAndTickAsync(301);
        Assert.Equal("calling", (await h.DetailAsync(id)).Page.Status);

        var r = await h.Client.PostAsJsonAsync($"/api/oncall/pages/{id}/ack", new { personId = 1 }, Ct);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        var detail = await h.DetailAsync(id);
        Assert.Equal("acknowledged", detail.Page.Status);
        var call = Assert.Single(detail.Calls);
        Assert.Equal("acknowledged", call.Outcome);
        Assert.Equal(h.Time.GetUtcNow(), call.EndedWall);
        Assert.Contains(detail.Events, e => e.Kind == "call_ended" && e.Detail == "acknowledged");
    }

    [Fact]
    public async Task No_answer_escalates_to_rank2_then_manager_then_unanswered()
    {
        var (h, id) = await PagedAsync();
        await using var _ = h;

        await h.AdvanceAndTickAsync(301);             // rank 1 call
        Assert.Equal(("calling", 1), Short(await h.DetailAsync(id)));
        await h.AdvanceAndTickAsync(60 + 120 + 1);    // no answer: rank 2 messenger
        Assert.Equal(("notifying", 2), Short(await h.DetailAsync(id)));
        await h.AdvanceAndTickAsync(121);             // rank 2 call
        Assert.Equal(("calling", 2), Short(await h.DetailAsync(id)));
        await h.AdvanceAndTickAsync(181);             // rank 3 messenger
        Assert.Equal(("notifying", 3), Short(await h.DetailAsync(id)));
        await h.AdvanceAndTickAsync(121);             // rank 3 call
        Assert.Equal(("calling", 3), Short(await h.DetailAsync(id)));
        await h.AdvanceAndTickAsync(181);             // nobody answered
        var detail = await h.DetailAsync(id);
        Assert.Equal(("unanswered", 3), Short(detail));

        Assert.Equal(["김도윤", "이서준", "박지현"], detail.Events.Where(e => e.Kind == "messenger_sent").Select(e => e.Person));
        Assert.Equal(["2순위", "3순위", "무응답"], detail.Events.Where(e => e.Kind == "escalated").Select(e => e.Detail!.Split(' ')[0]));
        Assert.Equal(3, detail.Calls.Count);
        Assert.All(detail.Calls, c => Assert.Equal("no_answer", c.Outcome));
        Assert.Equal(["김도윤", "이서준", "박지현"], detail.Calls.Select(c => c.Person));
        Assert.Single(await h.InboxAsync(1));
        Assert.Single(await h.InboxAsync(2));
        Assert.Single(await h.InboxAsync(6));

        await h.AdvanceAndTickAsync(3600);            // stays unanswered while the machine is still down
        Assert.Equal(("unanswered", 3), Short(await h.DetailAsync(id)));

        // The call notice: one card for the page, its last ring, not one per rank that rang out.
        var reviews = (await h.Client.GetFromJsonAsync<List<CallReview>>("/api/oncall/reviews", Ct))!;
        var only = Assert.Single(reviews);
        Assert.Equal(("박지현", "no_answer"), (only.Person, only.Outcome));
    }

    [Fact]
    public async Task Unanswered_ring_hands_over_after_the_ring_time()
    {
        var (h, id) = await PagedAsync();
        await using var _ = h;
        await h.AdvanceAndTickAsync(301);

        await h.AdvanceAndTickAsync(60 + 120 - 1);
        Assert.Equal(("calling", 1), Short(await h.DetailAsync(id)));
        await h.AdvanceAndTickAsync(2);
        var detail = await h.DetailAsync(id);
        Assert.Equal(("notifying", 2), Short(detail));
        Assert.Equal("no_answer", Assert.Single(detail.Calls).Outcome);
    }

    [Fact]
    public void Demo_mode_rings_for_the_demo_ring_time()
    {
        var o = new OnCallOptions { RingSeconds = 60, DemoRingSeconds = 30 };
        Assert.Equal(TimeSpan.FromSeconds(60), o.Ring);
        o.DemoMode = true;
        Assert.Equal(TimeSpan.FromSeconds(30), o.Ring);
    }

    [Fact]
    public async Task Call_outcome_after_an_inbox_ack_changes_nothing()
    {
        var (h, id) = await PagedAsync();
        await using var _ = h;
        await h.AdvanceAndTickAsync(301);
        Assert.Equal(AckResult.Done, await h.Engine.AckAsync(id, 1, Ct)); // the inbox wins the race with record_response

        foreach (var outcome in new[] { "declined", "need_help", "no_answer", "failed" })
            Assert.False(await h.Engine.ApplyOutcomeAsync(id, outcome, Ct), outcome);

        var detail = await h.DetailAsync(id);
        Assert.Equal(("acknowledged", 1), Short(detail));
        Assert.Equal("acknowledged", Assert.Single(detail.Calls).Outcome);
        Assert.Single(await h.InboxAsync(1));
        Assert.Empty(await h.InboxAsync(2));
    }

    [Fact]
    public async Task Failed_outcome_messages_the_caller_and_hands_over_at_the_next_tick()
    {
        var (h, id) = await PagedAsync();
        await using var _ = h;
        await h.AdvanceAndTickAsync(301);

        Assert.True(await h.Engine.ApplyOutcomeAsync(id, "failed", Ct));

        var inbox = await h.InboxAsync(1);
        Assert.Equal(2, inbox.Count);
        Assert.Contains("37분", inbox[0].Text);
        await h.AdvanceAndTickAsync(1);
        Assert.Equal(("notifying", 2), Short(await h.DetailAsync(id)));
        Assert.Single(await h.InboxAsync(2));
    }

    [Fact]
    public async Task Alert_gone_resolves_page()
    {
        var (h, id) = await PagedAsync();
        await using var _ = h;
        await h.AdvanceAndTickAsync(301); // a call is open

        h.Mes.Up("COAT-A1");
        await h.AdvanceAndTickAsync(5);

        var detail = await h.DetailAsync(id);
        Assert.Equal("resolved", detail.Page.Status);
        Assert.Equal(h.Time.GetUtcNow(), detail.Page.ClosedWall);
        Assert.Contains(detail.Events, e => e.Kind == "resolved");
        Assert.Equal("resolved", Assert.Single(detail.Calls).Outcome);

        await h.AdvanceAndTickAsync(1000); // closed pages are left alone
        Assert.Equal("resolved", (await h.DetailAsync(id)).Page.Status);
    }

    [Fact]
    public async Task Declined_outcome_escalates_immediately()
    {
        var (h, id) = await PagedAsync("NOTCH-C2", "P07"); // rank 1 person 4 (hu), rank 2 person 1
        await using var _ = h;
        await h.AdvanceAndTickAsync(301);

        await h.Engine.ApplyOutcomeAsync(id, "declined", Ct);

        var detail = await h.DetailAsync(id);
        Assert.Equal(("notifying", 2), Short(detail));
        Assert.Equal("declined", Assert.Single(detail.Calls).Outcome);
        Assert.Equal("Nagy Eszter", detail.Calls[0].Person);
        Assert.Equal("hu", detail.Calls[0].Language);
        Assert.Contains("perce", (await h.InboxAsync(4))[0].Text); // the Hungarian message
        Assert.Single(await h.InboxAsync(1));

        await h.AdvanceAndTickAsync(121); // the next rank's call follows after the shorter wait
        Assert.Equal(("calling", 2), Short(await h.DetailAsync(id)));
    }

    [Fact]
    public async Task No_answer_outcome_escalates_at_the_next_tick()
    {
        var (h, id) = await PagedAsync();
        await using var _ = h;
        await h.AdvanceAndTickAsync(301);

        await h.Engine.ApplyOutcomeAsync(id, "no_answer", Ct);
        Assert.Equal(("calling", 1), Short(await h.DetailAsync(id)));

        await h.AdvanceAndTickAsync(1);
        var detail = await h.DetailAsync(id);
        Assert.Equal(("notifying", 2), Short(detail));
        Assert.Equal("no_answer", Assert.Single(detail.Calls).Outcome);
    }

    [Fact]
    public async Task En_route_outcome_stops_escalation()
    {
        var (h, id) = await PagedAsync();
        await using var _ = h;
        await h.AdvanceAndTickAsync(301);

        await h.Engine.ApplyOutcomeAsync(id, "en_route", Ct);
        await h.AdvanceAndTickAsync(1000);

        var detail = await h.DetailAsync(id);
        Assert.Equal(("en_route", 1), Short(detail));
        Assert.Equal("en_route", Assert.Single(detail.Calls).Outcome);
    }

    [Fact]
    public async Task People_and_page_list_are_served()
    {
        var (h, id) = await PagedAsync();
        await using var _ = h;

        var people = await h.Client.GetFromJsonAsync<List<ProvingLine.Contracts.OnCallPerson>>("/api/oncall/people", Ct);
        Assert.Equal(14, people!.Count);
        Assert.Equal("hu", people.Single(p => p.PersonId == 4).Language);

        var pages = await h.Client.GetFromJsonAsync<List<ProvingLine.Contracts.PageSummary>>("/api/oncall/pages", Ct);
        Assert.Equal(id, Assert.Single(pages!).PageId);

        Assert.Equal(HttpStatusCode.NotFound, (await h.Client.GetAsync("/api/oncall/pages/999999", Ct)).StatusCode);
        var health = await h.Client.GetStringAsync("/api/oncall/health", Ct);
        Assert.Contains("\"service\":\"OnCall\"", health);
    }

    [Fact]
    public async Task Owner_off_pages_the_substitute_and_never_the_same_person_twice()
    {
        // Person 1 is off. 7 works in electrode, 2 in assembly, 14 is the manager on shift.
        var (h, id) = await PagedAsync(onShift: [2, 7, 14]);
        await using var _ = h;
        Assert.Single(await h.InboxAsync(7));
        Assert.Empty(await h.InboxAsync(1));

        await h.AdvanceAndTickAsync(301);
        Assert.Equal("최하은", Assert.Single((await h.DetailAsync(id)).Calls).Person);
        await h.AdvanceAndTickAsync(361);   // rank 2 owner 2 is on shift
        await h.AdvanceAndTickAsync(121);
        await h.AdvanceAndTickAsync(361);   // rank 3: the manager on shift, not person 6
        var detail = await h.DetailAsync(id);
        Assert.Equal(("notifying", 3), Short(detail));
        Assert.Equal(["최하은", "이서준", "정민호"], detail.Events.Where(e => e.Kind == "messenger_sent").Select(e => e.Person));
    }

    [Fact]
    public async Task Rank_with_nobody_is_skipped_and_the_next_one_is_messaged_before_any_call()
    {
        // Nobody of electrode works: the page starts at rank 2 with a message, and rank 2's own person is never called without one.
        var (h, id) = await PagedAsync(onShift: [2, 6]);
        await using var _ = h;

        var detail = await h.DetailAsync(id);
        Assert.Equal(("notifying", 2), Short(detail));
        Assert.Equal(["이서준"], detail.Events.Where(e => e.Kind == "messenger_sent").Select(e => e.Person));

        await h.AdvanceAndTickAsync(301);
        detail = await h.DetailAsync(id);
        Assert.Equal(("calling", 2), Short(detail));
        Assert.Equal("이서준", Assert.Single(detail.Calls).Person);

        await h.Engine.ApplyOutcomeAsync(id, "declined", Ct);
        detail = await h.DetailAsync(id);
        Assert.Equal(("notifying", 3), Short(detail));
        Assert.Equal(["이서준", "박지현"], detail.Events.Where(e => e.Kind == "messenger_sent").Select(e => e.Person));
    }

    [Fact]
    public async Task Nobody_on_shift_leaves_the_page_unanswered()
    {
        var (h, id) = await PagedAsync(onShift: []);
        await using var _ = h;
        var detail = await h.DetailAsync(id);
        Assert.Equal("unanswered", detail.Page.Status);
        Assert.DoesNotContain(detail.Events, e => e.Kind == "messenger_sent");
    }

    static (string, int) Short(ProvingLine.Contracts.PageDetail d) => (d.Page.Status, d.Page.CurrentRank);
}
