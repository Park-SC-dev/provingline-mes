using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>
/// The crane and report calls of the line 1 test plant (Line1), as lockstep mode makes them (IEquipmentMes, no HTTP). Each crane numbers its own transactions.
/// A move takes no time (J2): MoveAsync sends request, start and done in the same second.
/// </summary>
static class Logistics
{
    public const string A01 = "CRN-A01", A02 = "CRN-A02", W1 = "CRN-W1";
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static MoveRequest Req(this Line1 p, string crane, string? carrier, string from, long ts)
    {
        var s = p.Next(crane);
        return new MoveRequest($"{crane}:{s:D6}", crane, s, carrier, from, ts);
    }

    public static async Task<(MoveResponse Body, string Json)> AskAsync(this Line1 p, MoveRequest r)
    {
        var json = Line1.Decided(await p.Mes.MoveRequestAsync(r, Ct));
        return (JsonSerializer.Deserialize<MoveResponse>(json, Web)!, json);
    }

    public static Task<(MoveResponse Body, string Json)> AskAsync(this Line1 p, string crane, string? carrier, string from, long ts) => p.AskAsync(p.Req(crane, carrier, from, ts));

    public static MoveStartRequest StartReq(this Line1 p, string crane, string carrier, long ts)
    {
        var s = p.Next(crane);
        return new MoveStartRequest($"{crane}:{s:D6}", crane, s, carrier, ts);
    }

    public static async Task<(TxnResponse Body, string Json)> PickAsync(this Line1 p, MoveStartRequest r)
    {
        var json = Line1.Decided(await p.Mes.MoveStartAsync(r, Ct));
        return (JsonSerializer.Deserialize<TxnResponse>(json, Web)!, json);
    }

    public static MoveDoneRequest DoneReq(this Line1 p, string crane, string carrier, string to, long ts)
    {
        var s = p.Next(crane);
        return new MoveDoneRequest($"{crane}:{s:D6}", crane, s, carrier, to, ts);
    }

    public static async Task<(TxnResponse Body, string Json)> PutAsync(this Line1 p, MoveDoneRequest r)
    {
        var json = Line1.Decided(await p.Mes.MoveDoneAsync(r, Ct));
        return (JsonSerializer.Deserialize<TxnResponse>(json, Web)!, json);
    }

    /// <summary>Request, start and done in one second, each accepted. Carrier null asks for the FIFO outbound tray. Returns the carrier and where it went.</summary>
    public static async Task<(string Carrier, string To)> MoveAsync(this Line1 p, string crane, string? carrier, string from, long ts)
    {
        var (ask, _) = await p.AskAsync(crane, carrier, from, ts);
        Assert.True(ask.Decision == HandshakeDecision.Allow, $"MoveRequest {carrier ?? "FIFO"} from {from} by {crane}: {string.Join("; ", ask.Reasons.Select(x => $"{x.Code} {x.Observed} / {x.Expected}"))}");
        var tray = ask.CarrierCode!;
        var (start, _) = await p.PickAsync(p.StartReq(crane, tray, ts));
        Assert.True(start.Decision == TxnDecision.Accept, $"MoveStart {tray}: {string.Join("; ", start.Reasons.Select(x => x.Code))}");
        var (done, _) = await p.PutAsync(p.DoneReq(crane, tray, ask.ToLocation!, ts));
        Assert.True(done.Decision == TxnDecision.Accept, $"MoveDone {tray} at {ask.ToLocation}: {string.Join("; ", done.Reasons.Select(x => $"{x.Code} {x.Observed} / {x.Expected}"))}");
        return (tray, ask.ToLocation!);
    }

    public static async Task<(TxnResponse Body, string Json)> ReportAsync(this Line1 p, string eq, string kind, string? code, long ts, string? tool = null, double? burr = null)
    {
        var s = p.Next(eq);
        var json = Line1.Decided(await p.Mes.ReportAsync(new EquipmentReport($"{eq}:{s:D6}", eq, s, kind, code, ts, tool, burr), Ct));
        return (JsonSerializer.Deserialize<TxnResponse>(json, Web)!, json);
    }

    /// <summary>Puts a tray on a location directly (what an earlier move would have left), from factory second at.</summary>
    public static Task PlaceAsync(this Line1 p, string tray, string location, long at = 0) => p.Exec("""
        INSERT INTO mcs.carrier_placements (carrier_id, location_id, from_at)
        SELECT c.carrier_id, l.location_id, @at FROM wip.carriers c, mcs.locations l WHERE c.carrier_code = @tray AND l.location_code = @location
        """, new { tray, location, at });

    /// <summary>A tray lot waiting for the operation (cells bound, see Line1.TrayLotAt), standing on the location.</summary>
    public static async Task TrayAtAsync(this Line1 p, string lot, string tray, int op, string location, int qty = 24, long at = 0)
    {
        await p.TrayLotAt(lot, tray, op, qty);
        await p.PlaceAsync(tray, location, at);
    }

    /// <summary>The location the tray stands on now, "none" when it has no open placement.</summary>
    public static async Task<string> WhereAsync(this Line1 p, string tray) => (await p.Rows<string>("""
        SELECT l.location_code FROM mcs.carrier_placements x JOIN mcs.locations l USING (location_id) JOIN wip.carriers c USING (carrier_id)
        WHERE c.carrier_code = @tray AND x.to_at IS NULL
        """, new { tray })).SingleOrDefault() ?? "none";

    public const string Jobs = """
        SELECT j.job_id || '|' || c.carrier_code || '|' || f.location_code || '|' || t.location_code || '|' || j.status || '|' || coalesce(e.equipment_code, 'none')
               || '|' || j.requested_by || '|' || j.requested_at || '|' || coalesce(j.finished_at::text, 'none') || '|' || j.priority
        FROM mcs.transport_jobs j JOIN wip.carriers c USING (carrier_id) JOIN mcs.locations f ON f.location_id = j.from_location_id
        JOIN mcs.locations t ON t.location_id = j.to_location_id LEFT JOIN mdm.equipment e ON e.equipment_id = j.vehicle_equipment_id
        ORDER BY j.job_id
        """;
}

/// <summary>
/// Task 8: the crane moves (J20, J34, J40). MCS answers a MoveRequest with a free location for the tray's next step inside the crane's zone, records the job
/// (queued → assigned → moving → done, zero seconds, J2) and moves the placement at MoveDone. The rules are the plan's assignment rule [가정].
/// </summary>
public class MoveTests
{
    const string A01 = Logistics.A01, A02 = Logistics.A02, W1 = Logistics.W1;
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Move_request_assigns_free_rack_position()
    {
        await using var p = await Line1.CreateAsync();
        await p.TrayAtAsync("LOT-A", "T-00001", 14, "PRE-0001");
        await p.PlaceAsync("T-00099", "RACK-01-P01"); // another tray already stands on the first rack position

        var (body, _) = await p.AskAsync(A01, "T-00001", "PRE-0001", 3000);

        Assert.Equal(HandshakeDecision.Allow, body.Decision);
        Assert.Empty(body.Reasons);
        Assert.Equal("T-00001", body.CarrierCode);
        // the first free position of the next step's equipment in equipment code, location code order: RACK-01-P02, not RACK-02-P01,
        // although RACK-02-P01 has the smaller location id (the seed numbers rack positions position-major)
        Assert.Equal("RACK-01-P02", body.ToLocation);
        Assert.True(await p.Sql<int>("SELECT location_id FROM mcs.locations WHERE location_code = 'RACK-02-P01'")
                    < await p.Sql<int>("SELECT location_id FROM mcs.locations WHERE location_code = 'RACK-01-P02'"));
        // the job: assigned to the crane that asked, from where the tray stands, an in-process move (MES), nothing finished yet
        Assert.Equal($"{body.JobId}|T-00001|PRE-0001|RACK-01-P02|assigned|CRN-A01|MES|3000|none|5", Assert.Single(await p.Rows<string>(Logistics.Jobs)));
        // nothing has moved: the tray stands where it stood until MoveDone
        Assert.Equal("PRE-0001", await p.WhereAsync("T-00001"));
        // the crane's MoveRequest is in the ledger, on the lot
        Assert.Equal("MoveRequest|EQP|LOT-A|3000", await p.Sql<string>(
            "SELECT txn_kind || '|' || source_kind || '|' || unit_ref || '|' || factory_at FROM audit.txn_log WHERE txn_id = 'CRN-A01:000001'"));
    }

    [Fact]
    public async Task Two_cranes_never_get_same_location()
    {
        await using var p = await Line1.CreateAsync();
        for (var n = 1; n <= 32; n++) await p.TrayAtAsync($"LOT-{n:D2}", $"T-{n:D5}", 14, $"PRE-{n:D4}");

        // 32 requests at the same moment: 32 different rack positions, and they are the first 32 free ones; nothing failed or waited out (Review Focus 3)
        var requests = Enumerable.Range(1, 32).Select(n => p.Req(A01, $"T-{n:D5}", $"PRE-{n:D4}", 3000)).ToList();
        var answers = await Task.WhenAll(requests.Select(r => p.AskAsync(r)));
        Assert.All(answers, a => Assert.True(a.Body.Decision == HandshakeDecision.Allow, string.Join("; ", a.Body.Reasons.Select(x => $"{x.Code} {x.Observed}"))));
        var got = answers.Select(a => a.Body.ToLocation!).ToList();
        Assert.Equal(32, got.Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 28).Select(n => $"RACK-01-P{n:D2}").Concat(Enumerable.Range(1, 4).Select(n => $"RACK-02-P{n:D2}")).Order(), got.Order());
        Assert.Equal(32, await p.Sql<long>("SELECT count(DISTINCT to_location_id) FROM mcs.transport_jobs WHERE status = 'assigned'"));

        // Two cranes reach the OCV ports: CRN-A01 from the rest positions (P20 next), CRN-A02 from RT aging (P22 next). Two ports, four trays, all at once:
        // each port goes to exactly one tray, the other two hear NO_DESTINATION.
        await p.TrayAtAsync("LOT-R1", "T-00101", 20, "REST-01");
        await p.TrayAtAsync("LOT-R2", "T-00102", 20, "REST-02");
        await p.TrayAtAsync("LOT-Q1", "T-00103", 22, "RT-0001");
        await p.TrayAtAsync("LOT-Q2", "T-00104", 22, "RT-0002");
        var four = new[] { p.Req(A01, "T-00101", "REST-01", 4000), p.Req(A02, "T-00103", "RT-0001", 4000), p.Req(A01, "T-00102", "REST-02", 4000), p.Req(A02, "T-00104", "RT-0002", 4000) };
        var res = await Task.WhenAll(four.Select(r => p.AskAsync(r)));
        Assert.Equal(new[] { "OCV-1-PORT", "OCV-2-PORT" }, res.Where(a => a.Body.Decision == HandshakeDecision.Allow).Select(a => a.Body.ToLocation!).Order());
        Assert.All(res.Where(a => a.Body.Decision == HandshakeDecision.Reject), a => Assert.Equal(ReasonCodes.NoDestination, Assert.Single(a.Body.Reasons).Code));
        Assert.Equal(34, await p.Sql<long>("SELECT count(DISTINCT to_location_id) FROM mcs.transport_jobs WHERE status = 'assigned'"));
    }

    [Fact]
    public async Task Move_done_closes_and_opens_placement_in_zero_seconds()
    {
        await using var p = await Line1.CreateAsync();
        await p.TrayLotAt("LOT-F", "T-00001", 12, 24);
        await p.RunAsync("FILL-1", "LOT-F", 12, 1000, 24, declare: ["ML-ELECTROLYTE-01"], cells: Line1.Cells(12, Line1.All()));
        // P12: a crane takes the tray on, so the Track-out left the filling port placement open (J34)
        Assert.Equal("FILL-1-PORT", await p.WhereAsync("T-00001"));

        var (ask, _) = await p.AskAsync(A01, "T-00001", "FILL-1-PORT", 1010);
        Assert.Equal("PRE-0001", ask.ToLocation);
        Assert.Equal(TxnDecision.Accept, (await p.PickAsync(p.StartReq(A01, "T-00001", 1010))).Body.Decision);
        Assert.Equal("moving", await p.Sql<string>("SELECT status FROM mcs.transport_jobs"));
        Assert.Equal("FILL-1-PORT", await p.WhereAsync("T-00001"));
        var (done, _) = await p.PutAsync(p.DoneReq(A01, "T-00001", "PRE-0001", 1010));
        Assert.Equal(TxnDecision.Accept, done.Decision);

        // zero seconds (J2): the port placement ends and the position's begins in the same second, one open placement; the job ends when it was asked for
        Assert.Equal(new[] { "FILL-1-PORT|1000|1010", "PRE-0001|1010|open" }, await p.Rows<string>("""
            SELECT l.location_code || '|' || x.from_at || '|' || coalesce(x.to_at::text, 'open') FROM mcs.carrier_placements x JOIN mcs.locations l USING (location_id)
            JOIN wip.carriers c USING (carrier_id) WHERE c.carrier_code = 'T-00001' ORDER BY x.from_at, x.placement_id
            """));
        Assert.Equal($"{ask.JobId}|T-00001|FILL-1-PORT|PRE-0001|done|CRN-A01|MES|1010|1010|5", Assert.Single(await p.Rows<string>(Logistics.Jobs)));
        // the ledger has the crane's three transactions, each on the lot
        Assert.Equal(new[] { "CRN-A01:000001|MoveRequest|LOT-F", "CRN-A01:000002|MoveStart|LOT-F", "CRN-A01:000003|MoveDone|LOT-F" }, await p.Rows<string>(
            "SELECT txn_id || '|' || txn_kind || '|' || unit_ref FROM audit.txn_log WHERE txn_id LIKE 'CRN-A01:%' ORDER BY txn_no"));
        // the tray is where its next step works it: pre-aging takes it in at once, and the placement stays
        await p.InOkAsync("AGE-PRE", "LOT-F", 13, 1010, slot: 1);
        Assert.Equal("PRE-0001", await p.WhereAsync("T-00001"));
    }

    /// <summary>A lot-scope Q-TIME Hold as the Q-time watch places it (SYS Hold transaction, qual.holds row).</summary>
    static Task HoldLot(Line1 p, string lot, long at) => p.Exec("""
        WITH t AS (INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, unit_ref, actor, actor_role, reason_code, factory_at)
                   VALUES ('SYS-Hold-' || @lot || '-17-' || @at, 'Hold', 'SYS', decode(repeat('00', 32), 'hex'), '{}', @lot, 'MES', 'system', 'Q-TIME', @at) RETURNING txn_no)
        INSERT INTO qual.holds (hold_kind, scope_kind, lot_id, reason_code, placed_by, placed_at, placed_txn_no)
        SELECT 'quality', 'lot', (SELECT lot_id FROM wip.lots WHERE lot_code = @lot), 'Q-TIME', 'MES', @at, txn_no FROM t
        """, new { lot, at });

    /// <summary>
    /// Task 11 ruling (a): a tray with a row in qual.active_holds is not taken to equipment that works it (a degasser port here; M1 has no Hold release, so it
    /// would hold the port for good). The answer is a stored REJECT HOLD, a resend gets the same bytes, no job is made and the tray stays where it stands.
    /// A move that is not to a process (REST before P20) still goes: the Hold is checked again where the tray would be worked.
    /// </summary>
    [Fact]
    public async Task Held_tray_gets_no_process_destination()
    {
        await using var p = await Line1.CreateAsync();
        await p.TrayAtAsync("LOT-H", "T-00001", 17, "HT-0001"); // after HT aging, degassing is next
        await HoldLot(p, "LOT-H", 2500);

        var r = p.Req(A01, "T-00001", "HT-0001", 3000);
        var (body, json) = await p.AskAsync(r);
        Assert.Equal(HandshakeDecision.Reject, body.Decision);
        var reason = Assert.Single(body.Reasons);
        Assert.Equal((ReasonCodes.Hold, "lot:LOT-H", "active_holds=0"), (reason.Code, reason.Target, reason.Expected));
        Assert.Contains("reason=Q-TIME", reason.Observed);
        Assert.Equal(json, (await p.AskAsync(r)).Json); // stored: the resend replays the same bytes
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'CRN-A01:000001'")); // one ledger row
        Assert.Empty(await p.Rows<string>(Logistics.Jobs));
        Assert.Equal("HT-0001", await p.WhereAsync("T-00001"));

        // Held too, but its next move is to a REST place before P20: not a process destination, so it goes as before.
        await p.TrayAtAsync("LOT-R", "T-00002", 20, "RACK-01-P01");
        await HoldLot(p, "LOT-R", 2500);
        var (rest, _) = await p.AskAsync(A01, "T-00002", "RACK-01-P01", 3000);
        Assert.Equal(HandshakeDecision.Allow, rest.Decision);
        Assert.StartsWith("REST-", rest.ToLocation);
    }

    /// <summary>The same tray without a Hold is still sent to a free degasser port.</summary>
    [Fact]
    public async Task Unheld_tray_still_dispatched()
    {
        await using var p = await Line1.CreateAsync();
        await p.TrayAtAsync("LOT-H", "T-00001", 17, "HT-0001");
        var (body, _) = await p.AskAsync(A01, "T-00001", "HT-0001", 3000);
        Assert.Equal((HandshakeDecision.Allow, "DEG-1-PORT"), (body.Decision, body.ToLocation));
        Assert.Single(await p.Rows<string>(Logistics.Jobs));
    }

    [Fact]
    public async Task Same_move_txn_replays_same_bytes()
    {
        await using var p = await Line1.CreateAsync();
        await p.TrayAtAsync("LOT-A", "T-00001", 14, "PRE-0001");
        var r = p.Req(A01, "T-00001", "PRE-0001", 3000);
        var first = await p.AskAsync(r);
        Assert.Equal(first.Json, (await p.AskAsync(r)).Json);
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM mcs.transport_jobs"));
        // the same number with other content: TXN_CONFLICT, nothing assigned twice
        var changed = await p.AskAsync(r with { FromLocation = "PRE-0002" });
        Assert.Equal((HandshakeDecision.Reject, ReasonCodes.TxnConflict), (changed.Body.Decision, Assert.Single(changed.Body.Reasons).Code));
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM mcs.transport_jobs"));

        var s = p.StartReq(A01, "T-00001", 3000);
        var started = await p.PickAsync(s);
        Assert.Equal(started.Json, (await p.PickAsync(s)).Json);
        var d = p.DoneReq(A01, "T-00001", first.Body.ToLocation!, 3000);
        var done = await p.PutAsync(d);
        Assert.Equal(TxnDecision.Accept, done.Body.Decision);
        Assert.Equal(done.Json, (await p.PutAsync(d)).Json);
        Assert.Equal(ReasonCodes.TxnConflict, Assert.Single((await p.PutAsync(d with { ToLocation = "RACK-01-P02" })).Body.Reasons).Code);
        // the request replayed after the job ended: still the stored answer
        Assert.Equal(first.Json, (await p.AskAsync(r)).Json);

        // one placement moved once: the old one closed, one open, three ledger rows
        Assert.Equal(2, await p.Sql<long>("SELECT count(*) FROM mcs.carrier_placements x JOIN wip.carriers c USING (carrier_id) WHERE c.carrier_code = 'T-00001'"));
        Assert.Equal("RACK-01-P01", await p.WhereAsync("T-00001"));
        Assert.Equal(3, await p.Sql<long>("SELECT count(*) FROM audit.txn_log WHERE txn_id LIKE 'CRN-A01:%'"));
        Assert.Equal("done", await p.Sql<string>("SELECT status FROM mcs.transport_jobs"));
    }

    [Fact]
    public async Task Full_ports_give_no_destination()
    {
        await using var p = await Line1.CreateAsync();
        await p.TrayAtAsync("LOT-H", "T-00001", 17, "HT-0001"); // after HT aging, degassing (single machines) is next
        await p.PlaceAsync("T-00002", "DEG-1-PORT");
        await p.PlaceAsync("T-00003", "DEG-2-PORT");
        await p.PlaceAsync("T-00004", "DEG-3-PORT");
        await p.PlaceAsync("T-00005", "DEG-4-PORT"); // Task 11 ruling (b): four degassers

        var r = p.Req(A01, "T-00001", "HT-0001", 3000);
        var (body, json) = await p.AskAsync(r);
        Assert.Equal(HandshakeDecision.Reject, body.Decision);
        var reason = Assert.Single(body.Reasons);
        Assert.Equal((ReasonCodes.NoDestination, "carrier:T-00001", "next_op=17;free=0", "free>=1"), (reason.Code, reason.Target, reason.Observed, reason.Expected));
        Assert.Equal(("T-00001", null, null), (body.CarrierCode, body.ToLocation, body.JobId));
        // stored like any decision: the same bytes on a resend, one ledger row, no job
        Assert.Equal(json, (await p.AskAsync(r)).Json);
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM audit.txn_log WHERE txn_id = @id AND txn_kind = 'MoveRequest'", new { id = r.TxnId }));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM mcs.transport_jobs"));

        // a port frees up: the next request (a new number) gets it
        await p.Exec("UPDATE mcs.carrier_placements SET to_at = 3100 WHERE to_at IS NULL AND carrier_id = (SELECT carrier_id FROM wip.carriers WHERE carrier_code = 'T-00003')");
        Assert.Equal("DEG-2-PORT", (await p.AskAsync(A01, "T-00001", "HT-0001", 3200)).Body.ToLocation);
    }

    [Fact]
    public async Task Assigned_location_is_not_given_twice()
    {
        await using var p = await Line1.CreateAsync();
        await p.TrayAtAsync("LOT-A", "T-00001", 14, "PRE-0001");
        await p.TrayAtAsync("LOT-B", "T-00002", 14, "PRE-0002");
        await p.TrayAtAsync("LOT-C", "T-00003", 14, "PRE-0003");

        Assert.Equal("RACK-01-P01", (await p.AskAsync(A01, "T-00001", "PRE-0001", 3000)).Body.ToLocation);
        // A's job is assigned, not done: RACK-01-P01 is still empty but promised, so B gets the next one
        Assert.Equal("RACK-01-P02", (await p.AskAsync(A01, "T-00002", "PRE-0002", 3001)).Body.ToLocation);
        // A arrives (a placement now), B is picked up but not down (moving): C gets neither
        Assert.Equal(TxnDecision.Accept, (await p.PickAsync(p.StartReq(A01, "T-00001", 3002))).Body.Decision);
        Assert.Equal(TxnDecision.Accept, (await p.PutAsync(p.DoneReq(A01, "T-00001", "RACK-01-P01", 3002))).Body.Decision);
        Assert.Equal(TxnDecision.Accept, (await p.PickAsync(p.StartReq(A01, "T-00002", 3003))).Body.Decision);
        Assert.Equal("RACK-01-P03", (await p.AskAsync(A01, "T-00003", "PRE-0003", 3004)).Body.ToLocation);

        // a second request for a tray whose job is still on its way is refused and assigns nothing
        var again = await p.AskAsync(A01, "T-00002", "PRE-0002", 3005);
        Assert.Equal(ReasonCodes.AlreadyRunning, Assert.Single(again.Body.Reasons).Code);
        Assert.Equal(3, await p.Sql<long>("SELECT count(*) FROM mcs.transport_jobs"));
    }

    [Fact]
    public async Task Crane_gets_only_its_zone()
    {
        await using var p = await Line1.CreateAsync();
        // a filled tray on FILL-1's port waits for pre-aging: only CRN-A01 reaches both ends
        await p.TrayAtAsync("LOT-F", "T-00001", 13, "FILL-1-PORT", at: 100);
        var a02 = Assert.Single((await p.AskAsync(A02, "T-00001", "FILL-1-PORT", 3000)).Body.Reasons);
        Assert.Equal((ReasonCodes.OutOfZone, "carrier:T-00001", "location=FILL-1-PORT;crane=CRN-A02"), (a02.Code, a02.Target, a02.Observed));
        Assert.Equal(ReasonCodes.OutOfZone, Assert.Single((await p.AskAsync(W1, "T-00001", "FILL-1-PORT", 3001)).Body.Reasons).Code);
        Assert.Equal("PRE-0001", (await p.AskAsync(A01, "T-00001", "FILL-1-PORT", 3002)).Body.ToLocation);

        // after OCV1 the tray goes to RT aging: CRN-A01 reaches the OCV port but not AGE-RT, CRN-A02 reaches both
        await p.TrayAtAsync("LOT-O", "T-00002", 21, "OCV-1-PORT", at: 100);
        Assert.Equal(ReasonCodes.NoDestination, Assert.Single((await p.AskAsync(A01, "T-00002", "OCV-1-PORT", 3003)).Body.Reasons).Code);
        Assert.Equal("RT-0001", (await p.AskAsync(A02, "T-00002", "OCV-1-PORT", 3004)).Body.ToLocation);
        // the crane puts the tray down somewhere else than assigned: refused, nothing moves, the job stays on its way
        Assert.Equal(TxnDecision.Accept, (await p.PickAsync(p.StartReq(A02, "T-00002", 3004))).Body.Decision);
        var wrong = Assert.Single((await p.PutAsync(p.DoneReq(A02, "T-00002", "RT-0002", 3004))).Body.Reasons);
        Assert.Equal((ReasonCodes.LocationMismatch, "to_location=RT-0002", "to_location=RT-0001"), (wrong.Code, wrong.Observed, wrong.Expected));
        Assert.Equal("OCV-1-PORT", await p.WhereAsync("T-00002"));
        // another crane cannot finish a job that is not its own
        Assert.Equal(ReasonCodes.NoActiveJob, Assert.Single((await p.PutAsync(p.DoneReq(A01, "T-00002", "RT-0001", 3004))).Body.Reasons).Code);

        // after OCV2 the tray goes on by conveyor (J20): no crane takes it to final inspection
        await p.TrayAtAsync("LOT-P", "T-00003", 23, "OCV-2-PORT", at: 100);
        Assert.Equal(ReasonCodes.NoDestination, Assert.Single((await p.AskAsync(A01, "T-00003", "OCV-2-PORT", 3005)).Body.Reasons).Code);
        Assert.Equal(ReasonCodes.OutOfZone, Assert.Single((await p.AskAsync(W1, "T-00003", "OCV-2-PORT", 3006)).Body.Reasons).Code);

        // a machine that is not a crane cannot ask for a move at all (malformed, 400 over HTTP)
        Assert.IsType<TxnOutcome.Invalid>(await p.Mes.MoveRequestAsync(p.Req("FILL-1", "T-00001", "FILL-1-PORT", 3010), Ct));
    }

    [Fact]
    public async Task Tray_not_where_the_request_says_is_refused()
    {
        await using var p = await Line1.CreateAsync();
        await p.TrayAtAsync("LOT-A", "T-00001", 14, "PRE-0001", at: 100);
        var where = Assert.Single((await p.AskAsync(A01, "T-00001", "PRE-0002", 3000)).Body.Reasons);
        Assert.Equal((ReasonCodes.LocationMismatch, "location=PRE-0001", "location=PRE-0002"), (where.Code, where.Observed, where.Expected));
        // a tray put down in this very second cannot be taken away in it: the placement would end where it began (ck_carrier_placements_range, J34)
        Assert.Equal(ReasonCodes.TimeOrder, Assert.Single((await p.AskAsync(A01, "T-00001", "PRE-0001", 100)).Body.Reasons).Code);
        // a lot that is being worked does not move, and a tray with no lot is not MES's to move
        await p.Exec("UPDATE wip.lots SET status = 'running' WHERE lot_code = 'LOT-A'");
        Assert.Equal(ReasonCodes.StepMismatch, Assert.Single((await p.AskAsync(A01, "T-00001", "PRE-0001", 3001)).Body.Reasons).Code);
        await p.PlaceAsync("T-00002", "PRE-0002", 100);
        Assert.Equal(ReasonCodes.NoLot, Assert.Single((await p.AskAsync(A01, "T-00002", "PRE-0002", 3002)).Body.Reasons).Code);
        // the same rack works the next step (P14 → P15): no move is needed
        await p.TrayAtAsync("LOT-K", "T-00003", 15, "RACK-01-P05", at: 100);
        var same = Assert.Single((await p.AskAsync(A01, "T-00003", "RACK-01-P05", 3003)).Body.Reasons);
        Assert.Equal((ReasonCodes.NoDestination, "next_op=15;same_equipment=RACK-01"), (same.Code, same.Observed));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM mcs.transport_jobs"));
    }

    [Fact]
    public async Task Logistics_endpoints_speak_http_like_m0()
    {
        await using var p = await Line1.CreateAsync();
        await p.TrayAtAsync("LOT-A", "T-00001", 14, "PRE-0001");
        await using var api = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Plant", ApiHarness.AppConnection(p.Db));
            b.UseSetting("QTimeWatch:IntervalSeconds", "0");
            b.UseSetting("Wms:Dock:Enabled", "false");
        });
        var client = api.CreateClient();
        Task<HttpResponseMessage> Post(string path, string body) => client.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"), Ct);
        static string J(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        // 200: a decision, with the service stamp
        var ask = await Post("/api/v1/move-request", J(new { txnId = "CRN-A01:000001", equipmentCode = A01, seq = 1, carrierCode = "T-00001", fromLocation = "PRE-0001", factoryTs = 3000 }));
        Assert.Equal(HttpStatusCode.OK, ask.StatusCode);
        Assert.Equal(ServiceStamp.PlantApi, Assert.Single(ask.Headers.GetValues(ServiceStamp.Header)));
        var move = JsonSerializer.Deserialize<MoveResponse>(await ask.Content.ReadAsStringAsync(Ct), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal((HandshakeDecision.Allow, "RACK-01-P01"), (move.Decision, move.ToLocation));
        var start = await Post("/api/v1/move-start", J(new { txnId = "CRN-A01:000002", equipmentCode = A01, seq = 2, carrierCode = "T-00001", factoryTs = 3000 }));
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var done = await Post("/api/v1/move-done", J(new { txnId = "CRN-A01:000003", equipmentCode = A01, seq = 3, carrierCode = "T-00001", toLocation = "RACK-01-P01", factoryTs = 3000 }));
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Contains("\"ACCEPT\"", await done.Content.ReadAsStringAsync(Ct));
        var report = await Post("/api/v1/equipment-report", J(new { txnId = "HIPOT-1:000001", equipmentCode = "HIPOT-1", seq = 1, kind = "AlarmRaised", code = "TRAY_JAM", factoryTs = 3000 }));
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        Assert.Equal("RACK-01-P01", await p.WhereAsync("T-00001"));

        // 400: not JSON, a wrong number format, a missing location, an unknown report kind (a Korean message, nothing stored)
        foreach (var (path, body) in new[]
                 {
                     ("/api/v1/move-request", "{not json"),
                     ("/api/v1/move-request", J(new { txnId = "CRN-A01:7", equipmentCode = A01, seq = 7, carrierCode = "T-00001", fromLocation = "PRE-0001", factoryTs = 3000 })),
                     ("/api/v1/move-done", J(new { txnId = "CRN-A01:000008", equipmentCode = A01, seq = 8, carrierCode = "T-00001", factoryTs = 3000 })),
                     ("/api/v1/equipment-report", J(new { txnId = "HIPOT-1:000002", equipmentCode = "HIPOT-1", seq = 2, kind = "Exploded", factoryTs = 3000 })),
                 })
        {
            var bad = await Post(path, body);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Matches("[가-힣]", await bad.Content.ReadAsStringAsync(Ct));
        }
        Assert.Equal(4, await p.Sql<long>("SELECT count(*) FROM audit.txn_log WHERE source_kind = 'EQP'"));
    }
}
