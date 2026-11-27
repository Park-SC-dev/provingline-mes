using System.Net;
using System.Text;
using System.Text.Json;
using Eap.Gateway;
using Microsoft.Extensions.Logging.Abstractions;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace Gateway.Tests;

/// <summary>Task 14 with a fake Plant.Api: each equipment has its own lane, and the route follows the machine's map and the record.</summary>
public class MultiEquipmentTests
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    sealed class FakeApi(Func<string, byte[], Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public readonly List<(string Path, string Body)> Calls = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = Encoding.UTF8.GetString(await request.Content!.ReadAsByteArrayAsync(ct));
            lock (Calls) Calls.Add((request.RequestUri!.AbsolutePath, body));
            return await answer(request.RequestUri.AbsolutePath, Encoding.UTF8.GetBytes(body));
        }
    }

    static HttpResponseMessage Stamped(string text)
    {
        var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        r.Headers.Add(ServiceStamp.Header, ServiceStamp.PlantApi);
        return r;
    }

    static string Accept(string equipment, long seq) => $$"""{"txnId":"{{equipment}}:{{seq:D6}}","decision":"ACCEPT","reasons":[]}""";
    static string Allow(string equipment, long seq) => $$"""{"txnId":"{{equipment}}:{{seq:D6}}","decision":"ALLOW","reasons":[],"toLocation":"RACK-01"}""";
    static byte[] Bytes<T>(T body) => JsonSerializer.SerializeToUtf8Bytes(body, Json);

    static NewEntry Row(string equipment, long seq, string kind, byte[] body) => new(equipment, seq, kind, [1, (byte)seq], body, SpoolStatus.Pending);

    static Forwarder Build(Spool spool, HttpMessageHandler handler, Func<string, PlcMapKind>? kindOf = null) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://api.test") }, spool,
            new ForwarderOptions(TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(20)), NullLogger<Forwarder>.Instance, _ => { }, kindOf);

    static async Task Until(Func<Task<bool>> ok, int ms = 5000)
    {
        var end = Environment.TickCount64 + ms;
        while (!await ok())
        {
            if (Environment.TickCount64 > end) throw new TimeoutException("조건이 제한 시간 안에 참이 되지 않았습니다");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    static async Task<string> StatusOf(Spool spool, string equipment, long seq) => (await spool.FindAsync(equipment, seq, [1, (byte)seq]))!.Status;

    static async Task WithLanes(Forwarder f, string[] lanes, Func<Task> body)
    {
        using var cts = new CancellationTokenSource();
        var run = Task.WhenAll(lanes.Select(code => f.RunLaneAsync(code, cts.Token)));
        try { await body(); }
        finally { await cts.CancelAsync(); await run; }
    }

    [Fact]
    public async Task Lanes_are_independent()
    {
        await using var t = new TempSpool();
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new FakeApi(async (_, body) =>
        {
            var text = Encoding.UTF8.GetString(body);
            if (text.Contains("\"equipmentCode\":\"SLOW-1\"")) await slow.Task; // this equipment's API call hangs until the test lets it go
            var eq = text.Contains("SLOW-1") ? "SLOW-1" : "FAST-1";
            return Stamped(Accept(eq, 1));
        });
        var f = Build(t.Spool, api);
        byte[] Body(string eq) => Bytes(new TrackOutRequest($"{eq}:000001", eq, 1, "LOT-1", 10, 5, 0, 100));
        await t.Spool.AppendAsync(Row("SLOW-1", 1, SpoolKind.TrackOut, Body("SLOW-1")));
        await t.Spool.AppendAsync(Row("FAST-1", 1, SpoolKind.TrackOut, Body("FAST-1")));
        await WithLanes(f, ["SLOW-1", "FAST-1"], async () =>
        {
            f.Kick("SLOW-1");
            await Until(() => { lock (api.Calls) return Task.FromResult(api.Calls.Any(c => c.Body.Contains("SLOW-1"))); }); // the slow call is in flight
            f.Kick("FAST-1");
            await Until(async () => await StatusOf(t.Spool, "FAST-1", 1) == SpoolStatus.Done);
            Assert.Equal(SpoolStatus.Pending, await StatusOf(t.Spool, "SLOW-1", 1)); // still waiting on its API call
            slow.SetResult();
            await Until(async () => await StatusOf(t.Spool, "SLOW-1", 1) == SpoolStatus.Done);
        });
    }

    [Fact]
    public async Task Report_goes_to_equipment_report()
    {
        await using var t = new TempSpool();
        var api = new FakeApi((path, body) =>
        {
            var seq = JsonDocument.Parse(body).RootElement.GetProperty("seq").GetInt64();
            var eq = JsonDocument.Parse(body).RootElement.GetProperty("equipmentCode").GetString()!;
            return Task.FromResult(Stamped(path == "/api/v1/move-request" ? Allow(eq, seq) : Accept(eq, seq)));
        });
        var f = Build(t.Spool, api, code => code == "CRN-A01" ? PlcMapKind.Crane : PlcMapKind.Tray);
        // A report comes on the Track-out bit, whatever the machine: the stored body says it is one.
        await t.Spool.AppendAsync(Row("FILL-1", 1, SpoolKind.TrackOut, Bytes(new EquipmentReport("FILL-1:000001", "FILL-1", 1, ReportKinds.AlarmRaised, "ALM-01", 100))));
        await t.Spool.AppendAsync(Row("FILL-1", 2, SpoolKind.TrackOut, Bytes(new TrackOutRequest("FILL-1:000002", "FILL-1", 2, "LOT-1", 20, 5, 0, 120))));
        await t.Spool.AppendAsync(Row("CRN-A01", 1, SpoolKind.TrackIn, Bytes(new MoveRequest("CRN-A01:000001", "CRN-A01", 1, "TRAY-1", "FILL-1-PORT", 130))));
        await t.Spool.AppendAsync(Row("CRN-A01", 2, SpoolKind.Start, Bytes(new MoveStartRequest("CRN-A01:000002", "CRN-A01", 2, "TRAY-1", 130))));
        await t.Spool.AppendAsync(Row("CRN-A01", 3, SpoolKind.TrackOut, Bytes(new MoveDoneRequest("CRN-A01:000003", "CRN-A01", 3, "TRAY-1", "RACK-01", 130))));
        await t.Spool.AppendAsync(Row("CRN-A01", 4, SpoolKind.TrackOut, Bytes(new EquipmentReport("CRN-A01:000004", "CRN-A01", 4, ReportKinds.PmDone, null, 140))));
        await WithLanes(f, ["FILL-1", "CRN-A01"], async () =>
        {
            f.Kick("FILL-1"); f.Kick("CRN-A01");
            await Until(() => Task.FromResult(api.Calls.Count == 6));
        });
        string PathOf(string eq, long seq) { lock (api.Calls) return api.Calls.Single(c => c.Body.Contains($"\"txnId\":\"{eq}:{seq:D6}\"")).Path; }
        Assert.Equal("/api/v1/equipment-report", PathOf("FILL-1", 1));
        Assert.Equal("/api/v1/track-out", PathOf("FILL-1", 2));
        Assert.Equal("/api/v1/move-request", PathOf("CRN-A01", 1));
        Assert.Equal("/api/v1/move-start", PathOf("CRN-A01", 2));
        Assert.Equal("/api/v1/move-done", PathOf("CRN-A01", 3));
        Assert.Equal("/api/v1/equipment-report", PathOf("CRN-A01", 4));
    }
}
