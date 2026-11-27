using System.Diagnostics;
using System.Net;
using System.Text;

namespace E2E.Tests;

/// <summary>
/// Ops.Console in its own process: /api/oncall/* goes to OnCall with any method and its body (spec 3, D4), while every other /api path stays GET-only.
/// OnCall and Plant.Api are stand-ins (HttpListener) that record what reached them.
/// </summary>
public class OpsConsoleOnCallForwardTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Post_to_oncall_is_forwarded_and_other_api_posts_still_405()
    {
        using var oncall = new StandIn("{\"pageId\":7}");
        using var api = new StandIn("{}");
        using var console = await ConsoleProcess.StartAsync(api.Url, oncall.Url);
        using var http = new HttpClient();

        var r = await http.PostAsync(console.Url + "/api/oncall/pages", new StringContent("{\"equipmentCode\":\"COAT-A1\"}", Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("{\"pageId\":7}", await r.Content.ReadAsStringAsync(Ct));
        var seen = Assert.Single(oncall.Requests);
        Assert.Equal(("POST", "/api/oncall/pages", "{\"equipmentCode\":\"COAT-A1\"}"), (seen.Method, seen.Path, seen.Body));
        Assert.StartsWith("application/json", seen.ContentType);

        var get = await http.GetAsync(console.Url + "/api/oncall/inbox/1?x=2", Ct);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal(("GET", "/api/oncall/inbox/1?x=2"), (oncall.Requests[1].Method, oncall.Requests[1].Path));

        var refused = await http.PostAsync(console.Url + "/api/v1/floor/overview", new StringContent("{}", Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, refused.StatusCode);
        Assert.Empty(api.Requests);
    }

    // A web page on another site posting to the local console is refused before it reaches OnCall (security review NV1).
    [Fact]
    public async Task Cross_site_write_is_refused_before_oncall()
    {
        using var oncall = new StandIn("{}");
        using var api = new StandIn("{}");
        using var console = await ConsoleProcess.StartAsync(api.Url, oncall.Url);
        using var http = new HttpClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, console.Url + "/api/oncall/calls/1/end") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        request.Headers.Add("Origin", "https://evil.example");
        var r = await http.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Equal("다른 사이트에서 온 요청은 받지 않습니다.", await r.Content.ReadAsStringAsync(Ct));
        Assert.Empty(oncall.Requests);
    }

    [Fact]
    public async Task OnCall_down_gives_502_with_a_sentence()
    {
        using var api = new StandIn("{}");
        using var console = await ConsoleProcess.StartAsync(api.Url, $"http://127.0.0.1:{FreePort()}");
        using var http = new HttpClient();

        var r = await http.PostAsync(console.Url + "/api/oncall/pages", new StringContent("{}", Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.BadGateway, r.StatusCode);
        Assert.Equal("AI 당직 호출 서버가 응답하지 않습니다.", await r.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Slow_oncall_gives_504_with_a_sentence()
    {
        using var oncall = new StandIn("{}", delay: TimeSpan.FromSeconds(5)); // a call turn longer than the forward timeout
        using var api = new StandIn("{}");
        using var console = await ConsoleProcess.StartAsync(api.Url, oncall.Url, new Dictionary<string, string> { ["OpsConsole__OnCallTimeoutSeconds"] = "1" });
        using var http = new HttpClient();

        var r = await http.PostAsync(console.Url + "/api/oncall/calls/1/turns", new StringContent("{}", Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.GatewayTimeout, r.StatusCode);
        Assert.Equal("호출 서버가 제시간에 답하지 않았습니다. 잠시 뒤 다시 시도하세요.", await r.Content.ReadAsStringAsync(Ct));
    }

    static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    sealed record Seen(string Method, string Path, string Body, string? ContentType);

    /// <summary>Answers every request with 200 and a fixed JSON body, after <c>delay</c> when one is given, and records it.</summary>
    sealed class StandIn : IDisposable
    {
        readonly HttpListener _listener = new();
        readonly List<Seen> _seen = [];
        public string Url { get; }
        public IReadOnlyList<Seen> Requests { get { lock (_seen) return _seen.ToList(); } }

        public StandIn(string answer, TimeSpan? delay = null)
        {
            Url = $"http://127.0.0.1:{FreePort()}";
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); } catch (Exception) { return; }
                    using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    var body = await reader.ReadToEndAsync();
                    lock (_seen) _seen.Add(new Seen(ctx.Request.HttpMethod, ctx.Request.RawUrl ?? "", body, ctx.Request.ContentType));
                    if (delay is { } wait) await Task.Delay(wait);
                    var bytes = Encoding.UTF8.GetBytes(answer);
                    ctx.Response.ContentType = "application/json; charset=utf-8";
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
            });
        }

        public void Dispose() => _listener.Close();
    }

    sealed class ConsoleProcess : IDisposable
    {
        readonly Process _p;
        public string Url { get; }
        ConsoleProcess(Process p, string url) { _p = p; Url = url; }

        public static async Task<ConsoleProcess> StartAsync(string apiUrl, string oncallUrl, IReadOnlyDictionary<string, string>? environment = null)
        {
            var url = $"http://127.0.0.1:{FreePort()}";
            var dll = Line.BuiltDll("Ops.Console");
            var start = new ProcessStartInfo("dotnet", $"\"{dll}\"") { WorkingDirectory = Path.GetDirectoryName(dll)!, RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["OPS_CONSOLE_URL"] = url;
            start.Environment["PLANT_API_URL"] = apiUrl;
            start.Environment["ONCALL_URL"] = oncallUrl;
            foreach (var (name, value) in environment ?? new Dictionary<string, string>()) start.Environment[name] = value;
            var p = Process.Start(start) ?? throw new InvalidOperationException("Ops.Console 프로세스를 시작하지 못했습니다.");
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            var console = new ConsoleProcess(p, url);
            using var http = new HttpClient();
            await Line.Until(async () =>
            {
                if (p.HasExited) throw new InvalidOperationException($"Ops.Console 프로세스가 바로 끝났습니다(종료 코드 {p.ExitCode}).");
                try { return (await http.GetAsync(url + "/health", Ct)).IsSuccessStatusCode; } catch (HttpRequestException) { return false; }
            }, "Ops.Console 이 /health 에 답함", 30);
            return console;
        }

        public void Dispose()
        {
            _p.Kill(entireProcessTree: true);
            _p.WaitForExit();
            _p.Dispose();
        }
    }
}
