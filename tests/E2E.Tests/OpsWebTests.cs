using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Db.Tests;
using FactorySim.Kernel;
using Microsoft.Playwright;
using Npgsql;
using Plant.Checkpoint;

namespace E2E.Tests;

/// <summary>
/// The React operator screens (src/ops-web) in a real browser, served by Ops.Console against a real Plant.Api process and real PostgreSQL.
/// The build is made once per test run from the source tree; Node.js and src/ops-web/node_modules are required (npm ci).
/// </summary>
public class OpsWebTests
{
    static readonly string Root = FindRoot();
    static readonly string WebDir = Path.Combine(Root, "src", "ops-web");
    static readonly SemaphoreSlim BuildGate = new(1, 1);
    static string? _dist;

    static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "ProvingLine.slnx"))) return d.FullName;
        throw new DirectoryNotFoundException("저장소 루트(ProvingLine.slnx)를 찾지 못했습니다.");
    }

    static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    static async Task<int> RunAsync(string file, string args, string cwd)
    {
        using var p = Process.Start(new ProcessStartInfo(file, args) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var err = p.StandardError.ReadToEndAsync();
        await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new InvalidOperationException($"{file} {args} 실패({p.ExitCode}): {await err}");
        return p.ExitCode;
    }

    /// <summary>One production build of the screens per test run.</summary>
    static async Task<string> DistAsync()
    {
        await BuildGate.WaitAsync();
        try
        {
            if (_dist is not null) return _dist;
            if (!Directory.Exists(Path.Combine(WebDir, "node_modules")))
                throw new InvalidOperationException("src/ops-web/node_modules 가 없습니다. 'cd src/ops-web && npm ci' 를 먼저 실행하세요.");
            var dist = Path.Combine(Path.GetTempPath(), "vgf-ops-web-" + Guid.NewGuid().ToString("N")[..12]);
            await RunAsync("python3", "factory3d/build.py", WebDir); // the 3D page (public/factory3d) is built, not checked in
            await RunAsync("npx", $"vite build --outDir \"{dist}\" --emptyOutDir", WebDir);
            return _dist = dist;
        }
        finally { BuildGate.Release(); }
    }

    /// <summary>
    /// The last lines a child process wrote, stdout and stderr together, so a process that ends at once says why in the failure. The CI runner once had
    /// Ops.Console end with exit code 134 (an unhandled exception, SIGABRT) and nothing else, because the output was read and dropped (2026-11-20).
    /// </summary>
    sealed class OutputTail
    {
        const int Keep = 120; // an unhandled exception with its stack, and the log lines just before it
        readonly Queue<string> _lines = new();

        public OutputTail(Process p)
        {
            p.OutputDataReceived += (_, e) => Add(e.Data);
            p.ErrorDataReceived += (_, e) => Add(e.Data);
        }

        void Add(string? line)
        {
            if (line is null) return;
            lock (_lines) { _lines.Enqueue(line); while (_lines.Count > Keep) _lines.Dequeue(); }
        }

        /// <summary>The failure for a process that has ended: its exit code and what it wrote (WaitForExit lets the readers reach the end first).</summary>
        public InvalidOperationException Ended(Process p, string name)
        {
            p.WaitForExit();
            lock (_lines) return new InvalidOperationException($"{name} 프로세스가 바로 끝났습니다(종료 코드 {p.ExitCode}). 마지막 출력:\n{string.Join("\n", _lines)}");
        }
    }

    /// <summary>Ops.Console, the host of the screens, on a free port: the build as its static files and /api forwarded to the given API. Killed on dispose.</summary>
    sealed class WebProcess : IDisposable
    {
        readonly Process _p;
        public string Url { get; }
        WebProcess(Process p, string url) { _p = p; Url = url; }

        /// <param name="oncallUrl">The OnCall service /api/oncall goes to; null gives a port nothing listens on.</param>
        public static async Task<WebProcess> StartAsync(string apiUrl, string? oncallUrl = null)
        {
            var dist = await DistAsync();
            var port = FreePort();
            var dll = Line.BuiltDll("Ops.Console");
            var start = new ProcessStartInfo("dotnet", $"\"{dll}\"") { WorkingDirectory = Path.GetDirectoryName(dll)!, RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["OPS_CONSOLE_URL"] = $"http://127.0.0.1:{port}";
            start.Environment["PLANT_API_URL"] = apiUrl;
            start.Environment["ONCALL_URL"] = oncallUrl ?? $"http://127.0.0.1:{FreePort()}";
            start.Environment["OPS_WEB_DIST"] = dist;
            var p = Process.Start(start)!;
            var output = new OutputTail(p);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            var web = new WebProcess(p, $"http://127.0.0.1:{port}");
            using var http = new HttpClient();
            await Line.Until(async () =>
            {
                if (p.HasExited) throw output.Ended(p, "Ops.Console");
                try { return (await http.GetAsync(web.Url + "/health", TestContext.Current.CancellationToken)).IsSuccessStatusCode; } catch (HttpRequestException) { return false; }
            }, "Ops.Console 이 /health 에 답함", 30);
            return web;
        }

        public void Dispose()
        {
            _p.Kill(entireProcessTree: true);
            _p.WaitForExit();
            _p.Dispose();
        }
    }

    /// <summary>Plant.Api as its own process over a database that already holds a history. Killed on dispose.</summary>
    sealed class ApiProcess : IDisposable
    {
        readonly Process _p;
        public string Url { get; }
        ApiProcess(Process p, string url) { _p = p; Url = url; }

        public static async Task<ApiProcess> StartAsync(TestDb db)
        {
            var url = $"http://127.0.0.1:{FreePort()}";
            var start = new ProcessStartInfo("dotnet", $"\"{Line.BuiltDll("Plant.Api")}\"") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["PLANT_API_URL"] = url;
            start.Environment["ConnectionStrings__Plant"] = db.ConnectionString.Replace("Username=provingline", "Username=vgf_app");
            start.Environment["ConnectionStrings__Readonly"] = db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly");
            start.Environment["INVARIANT_WATCH_S"] = "0";
            start.Environment["QTimeWatch__IntervalSeconds"] = "0";
            start.Environment["Wms__Dock__Enabled"] = "false"; // the history was made by lockstep, which made the WMS calls itself
            var p = Process.Start(start) ?? throw new InvalidOperationException("Plant.Api 프로세스를 시작하지 못했습니다.");
            var output = new OutputTail(p);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            var api = new ApiProcess(p, url);
            using var http = new HttpClient();
            await Line.Until(async () =>
            {
                if (p.HasExited) throw output.Ended(p, "Plant.Api");
                try { return (await http.GetAsync(url + "/health", TestContext.Current.CancellationToken)).IsSuccessStatusCode; } catch (HttpRequestException) { return false; }
            }, "Plant.Api 프로세스가 /health 에 답함");
            return api;
        }

        public void Dispose()
        {
            _p.Kill(entireProcessTree: true);
            _p.WaitForExit();
            _p.Dispose();
        }
    }

    /// <summary>The seed's five lots wait at P10; LOT-1 has had a Track-in, so P10 has a running lot and four waiting.</summary>
    static async Task<Line> LineWithApiAsync()
    {
        var l = await Line.CreateAsync(startApi: false, startGateway: false);
        await l.StartApiProcessAsync();
        using var http = new HttpClient();
        var r = await http.PostAsJsonAsync(l.ApiUrl + "/api/v1/track-in", new { txnId = "STK-01:000001", equipmentCode = "STK-01", seq = 1, lotCode = "LOT-1", opId = 10, factoryTs = 100 }, TestContext.Current.CancellationToken);
        Assert.Equal(200, (int)r.StatusCode);
        return l;
    }

    /// <param name="reducedMotion">The browser asks for reduced motion, as a person can in the OS: the 3D scene then draws only when something changed.</param>
    static async Task<IPage> OpenAsync(IBrowser browser, string url, bool devView = false, bool reducedMotion = false)
    {
        var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ReducedMotion = reducedMotion ? ReducedMotion.Reduce : null, // null: the browser's own default, as before
        });
        if (devView) await context.AddInitScriptAsync("localStorage.setItem('pl.dev', '1')");
        var page = await context.NewPageAsync();
        await page.GotoAsync(url);
        return page;
    }

    static readonly PageWaitForSelectorOptions Wait = new() { Timeout = 30000 };

    /// <summary>How long one load of the 3D scene may take to draw its first frame: three times the 60 s a CI load once went past (2026-11-20).</summary>
    const int SceneLoadMs = 180_000;

    [Fact]
    public async Task Line_map_shows_every_operation_and_a_process_opens_and_closes()
    {
        await using var l = await LineWithApiAsync();
        using var web = await WebProcess.StartAsync(l.ApiUrl);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();
        var page = await OpenAsync(browser, web.Url + "/");

        await page.WaitForSelectorAsync("[data-testid=stop]", Wait);
        var stops = page.Locator("[data-testid=stop]");
        Assert.Equal(25, await stops.CountAsync());
        Assert.Equal("P01", await stops.First.GetAttributeAsync("data-op"));
        Assert.Equal("P25", await stops.Last.GetAttributeAsync("data-op"));
        Assert.Equal("5", await page.InnerTextAsync("[data-testid=lots-P10]"));
        Assert.Equal("0", await page.InnerTextAsync("[data-testid=lots-P01]"));
        Assert.Contains("공장 0:01 기준", await page.InnerTextAsync("main")); // the Track-in was at factory second 100

        // A stop opens its process: the running lot first, then the waiting ones, and where each is.
        await page.ClickAsync("[data-testid=stop][data-op=P10]");
        await page.WaitForSelectorAsync("[data-testid=op-sheet] [data-testid=lot-row]", Wait);
        var rows = await page.Locator("[data-testid=lot-row]").AllInnerTextsAsync();
        Assert.Equal(5, rows.Count);
        Assert.StartsWith("LOT-1", rows[0]);
        Assert.Contains("작업 중", rows[0]);
        Assert.All(rows.Skip(1), r => Assert.Contains("대기", r));
        Assert.Contains("op=10", page.Url);

        // Every way out closes it: Escape, and the close button.
        await page.Keyboard.PressAsync("Escape");
        await page.WaitForSelectorAsync("[data-testid=op-sheet]", new PageWaitForSelectorOptions { State = WaitForSelectorState.Detached, Timeout = 10000 });
        Assert.DoesNotContain("op=10", page.Url);
        await page.ClickAsync("[data-testid=stop][data-op=P10]");
        await page.WaitForSelectorAsync("[data-testid=op-sheet]", Wait);
        await page.ClickAsync("[data-testid=op-sheet] [data-slot=sheet-close]");
        await page.WaitForSelectorAsync("[data-testid=op-sheet]", new PageWaitForSelectorOptions { State = WaitForSelectorState.Detached, Timeout = 10000 });

        // The lot page: where LOT-1 is and the run that started there.
        await page.GotoAsync(web.Url + "/lots/LOT-1");
        await page.WaitForSelectorAsync("text=공정 실행 기록", Wait);
        var body = await page.InnerTextAsync("main");
        Assert.Contains("STK-01", body);
        Assert.Contains("투입 허가", body);
    }

    [Fact]
    public async Task Host_serves_deep_links_forwards_reads_and_refuses_writes()
    {
        await using var l = await LineWithApiAsync();
        using var web = await WebProcess.StartAsync(l.ApiUrl);
        using var http = new HttpClient();
        var ct = TestContext.Current.CancellationToken;
        var page = await http.GetAsync(web.Url + "/lots/LOT-1", ct);
        Assert.Equal(200, (int)page.StatusCode);
        Assert.Contains("<div id=\"root\">", await page.Content.ReadAsStringAsync(ct));
        var health = await http.GetFromJsonAsync<System.Text.Json.JsonElement>(web.Url + "/api/v1/health", ct);
        Assert.Equal("Plant.Api", health.GetProperty("service").GetString());
        Assert.Equal("Ops.Console", (await http.GetFromJsonAsync<System.Text.Json.JsonElement>(web.Url + "/health", ct)).GetProperty("service").GetString());
        var post = await http.PostAsJsonAsync(web.Url + "/api/v1/track-in", new { txnId = "STK-01:000009" }, ct);
        Assert.Equal(405, (int)post.StatusCode);
        Assert.Equal(1, await l.Scalar<long>("SELECT count(*) FROM audit.txn_log"));
    }

    [Fact]
    public async Task Every_screen_shows_the_virtual_data_note_and_the_same_navigation()
    {
        await using var l = await LineWithApiAsync();
        using var web = await WebProcess.StartAsync(l.ApiUrl);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();
        foreach (var path in new[] { "/", "/warehouse", "/lots", "/lots/LOT-1", "/trace", "/quality", "/spc", "/as-of", "/dictionary", "/oncall", "/oncall/inbox", "/oncall/call", "/oncall/1", "/help", "/help/trace" })
        {
            var page = await OpenAsync(browser, web.Url + path);
            await page.WaitForSelectorAsync("[data-testid=virtual-note]", Wait);
            Assert.Contains("가상 공장 데이터", await page.InnerTextAsync("[data-testid=virtual-note]"));
            Assert.Equal(12, await page.Locator("[data-testid=nav] a").CountAsync()); // 10 screens (the warehouse since WMS), the Gemini key screen and the help
            if (path.StartsWith("/oncall"))
                Assert.Equal(DemoBand, (await page.InnerTextAsync("[data-testid=demo-band]")).Trim()); // even with OnCall down
            await page.CloseAsync();
        }
    }

    const string DemoBand = "시연용 화면입니다. 누구나 아무 담당자로 확인할 수 있습니다.";

    /// <summary>
    /// The on-call tour (/oncall/tour) is an animated illustration with made-up data: it renders with OnCall down, is reached from the pages list,
    /// and asks the on-call service for nothing itself.
    /// </summary>
    // The help center: the top bar opens the help of the screen in view, every article's picture loads with one marker per part, and search finds words.
    [Fact]
    public async Task Help_opens_for_the_screen_in_view_with_marked_pictures_and_search()
    {
        await using var l = await LineWithApiAsync();
        using var web = await WebProcess.StartAsync(l.ApiUrl);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();
        var page = await OpenAsync(browser, web.Url + "/trace");

        await page.ClickAsync("[data-testid=help-link]");
        await page.WaitForURLAsync("**/help/trace", new() { Timeout = 15000 });
        await page.WaitForSelectorAsync("[data-testid=help-article] h1:text('셀 추적')", Wait);

        foreach (var slug in new[] { "start", "overview", "factory-3d", "oncall", "page-detail", "call-reviews", "inbox", "call-demo", "lots", "trace", "quality", "as-of", "dev-view", "dictionary" })
        {
            await page.GotoAsync(web.Url + "/help/" + slug);
            await page.WaitForSelectorAsync("[data-testid=help-shot] img", Wait);
            await page.WaitForFunctionAsync("() => { const i = document.querySelector('[data-testid=help-shot] img'); return i && i.complete && i.naturalWidth > 0 }", null, new() { Timeout = 15000 });
            var markers = await page.Locator("[data-testid=help-marker]").CountAsync();
            var parts = await page.Locator("[id^=mark-]").CountAsync();
            Assert.True(markers > 0 && markers == parts, $"{slug}: {markers} markers for {parts} parts");
        }

        await page.GotoAsync(web.Url + "/help");
        await page.FillAsync("[aria-label='도움말 찾기']", "Hold");
        await page.WaitForSelectorAsync("[data-testid=help-results]", Wait);
        Assert.Contains("Hold", await page.InnerTextAsync("[data-testid=help-results]"));
    }

    [Fact]
    public async Task Oncall_tour_renders_the_animated_scene_without_the_oncall_service()
    {
        await using var l = await LineWithApiAsync();
        using var web = await WebProcess.StartAsync(l.ApiUrl);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();
        var page = await OpenAsync(browser, web.Url + "/oncall");
        var oncallCalls = new List<string>();
        await page.ClickAsync("[data-testid=tour-link]", new PageClickOptions { Timeout = 30000 });
        page.Request += (_, r) => { if (r.Url.Contains("/api/oncall")) oncallCalls.Add(r.Url); };
        await page.WaitForURLAsync("**/oncall/tour", new PageWaitForURLOptions { Timeout = 30000 });

        var stage = page.Locator("[data-testid=oncall-tour] .ss-stage");
        await stage.WaitForAsync(new LocatorWaitForOptions { Timeout = 30000 });
        Assert.Equal("AI 당번 호출 둘러보기", (await page.InnerTextAsync("h1")).Trim());
        var text = await stage.TextContentAsync() ?? "";
        Assert.Contains("COAT-A1", text);
        Assert.Contains("김도윤", text);
        await page.WaitForTimeoutAsync(3000); // a few beats of the loop
        Assert.Empty(oncallCalls);
    }

    /// <summary>
    /// A line with two machines stopped by breakdown, as on the demo floor: COAT-A1 at P03 (its own owner, person 1 김도윤, rank 1) and NOTCH-C2
    /// at P07 (rank 1 is person 4 Nagy Eszter, who speaks Hungarian). The mini-line seed has neither, so they are added here with the seed's change request.
    /// </summary>
    static async Task<Line> LineWithBreakdownsAsync()
    {
        var l = await LineWithApiAsync();
        await using var c = await l.Db.OpenAsync();
        await c.ExecuteAsync("""
            INSERT INTO mdm.equipment (equipment_code, equipment_type, slot_count) VALUES ('COAT-A1', 'single', 1), ('NOTCH-C2', 'single', 1);
            INSERT INTO eqp.equipment_states (equipment_id, status, comm_status, since_at)
            SELECT equipment_id, 'unscheduled_down', 'online', 0 FROM mdm.equipment WHERE equipment_code IN ('COAT-A1', 'NOTCH-C2');
            INSERT INTO mdm.equipment_capabilities (equipment_id, op_id, valid_from, change_request_id)
            SELECT e.equipment_id, x.op_id, cr.effective_at, cr.change_request_id
            FROM (VALUES ('COAT-A1', 3::smallint), ('NOTCH-C2', 7::smallint)) AS x(code, op_id)
            JOIN mdm.equipment e ON e.equipment_code = x.code
            CROSS JOIN (SELECT change_request_id, effective_at FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial') cr;
            """);
        return l;
    }

    /// <summary>A standby machine able to run one operation, registered with the seed's change request.</summary>
    static async Task AddStandbyMachineAsync(Line l, string code, short opId)
    {
        await using var c = await l.Db.OpenAsync();
        await c.ExecuteAsync("""
            INSERT INTO mdm.equipment (equipment_code, equipment_type, slot_count) VALUES (@code, 'single', 1);
            INSERT INTO eqp.equipment_states (equipment_id, status, comm_status, since_at) SELECT equipment_id, 'standby', 'online', 0 FROM mdm.equipment WHERE equipment_code = @code;
            INSERT INTO mdm.equipment_capabilities (equipment_id, op_id, valid_from, change_request_id)
            SELECT e.equipment_id, @opId, cr.effective_at, cr.change_request_id FROM mdm.equipment e
            CROSS JOIN (SELECT change_request_id, effective_at FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial') cr
            WHERE e.equipment_code = @code;
            """, new { code, opId });
    }

    static async Task<string> StatusAsync(OnCallHost oncall, long pageId) =>
        (await oncall.DetailAsync(pageId)).GetProperty("page").GetProperty("status").GetString()!;

    [Fact]
    public async Task Demo_page_button_creates_page_and_detail_shows_messenger_event()
    {
        await using var l = await LineWithBreakdownsAsync();
        await using var oncall = await OnCallHost.StartAsync(l.Db, l.ApiUrl);
        using var web = await WebProcess.StartAsync(l.ApiUrl, oncall.Url);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();
        var page = await OpenAsync(browser, web.Url + "/");

        await page.ClickAsync("[data-testid=demo-page][data-equipment=COAT-A1]", new PageClickOptions { Timeout = 30000 });
        await page.WaitForURLAsync(new System.Text.RegularExpressions.Regex(@"/oncall/\d+$"), new PageWaitForURLOptions { Timeout = 30000 });
        var pageId = long.Parse(page.Url.Split('/')[^1]);
        await page.WaitForSelectorAsync("[data-testid=timeline] li", Wait);
        var timeline = await page.InnerTextAsync("[data-testid=timeline]");
        Assert.Contains("김도윤", timeline);
        Assert.Contains("메신저", timeline);
        Assert.Equal(DemoBand, (await page.InnerTextAsync("[data-testid=demo-band]")).Trim());
        Assert.Equal("notifying", await StatusAsync(oncall, pageId));

        // Back on the overview the machine's row shows that a page is open; NOTCH-C2 has none.
        await page.GotoAsync(web.Url + "/");
        await page.WaitForSelectorAsync("[data-testid=page-dot][data-equipment=COAT-A1]", Wait);
        Assert.Equal("알림 중", (await page.InnerTextAsync("[data-testid=page-dot][data-equipment=COAT-A1]")).Trim()); // the status in words, not colour alone
        Assert.Equal(0, await page.Locator("[data-testid=page-dot][data-equipment=NOTCH-C2]").CountAsync());
    }

    [Fact]
    public async Task Inbox_ack_marks_acknowledged()
    {
        await using var l = await LineWithBreakdownsAsync();
        await using var oncall = await OnCallHost.StartAsync(l.Db, l.ApiUrl);
        var pageId = await oncall.PageAsync("COAT-A1");
        using var web = await WebProcess.StartAsync(l.ApiUrl, oncall.Url);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();
        var page = await OpenAsync(browser, web.Url + "/oncall/inbox");

        await page.WaitForSelectorAsync("[data-testid=person-select] option[value='1']", new PageWaitForSelectorOptions { State = WaitForSelectorState.Attached, Timeout = 30000 });
        await page.SelectOptionAsync("[data-testid=person-select]", "1");
        var item = page.Locator($"[data-testid=inbox-item][data-page='{pageId}']");
        await item.WaitForAsync(new LocatorWaitForOptions { Timeout = 30000 });
        Assert.Contains("COAT-A1", await item.InnerTextAsync()); // the Korean messenger text names the machine
        await item.Locator("[data-testid=inbox-ack]").ClickAsync();

        await item.Locator("text=확인함").WaitForAsync(new LocatorWaitForOptions { Timeout = 30000 });
        Assert.True(await item.Locator("[data-testid=inbox-ack]").IsDisabledAsync());
        Assert.Equal("acknowledged", await StatusAsync(oncall, pageId));
        var events = (await oncall.DetailAsync(pageId)).GetProperty("events").EnumerateArray().ToList();
        Assert.Contains(events, e => e.GetProperty("kind").GetString() == "ack" && e.GetProperty("person").GetString() == "김도윤");
    }

    [Fact]
    public async Task Detail_shows_korean_turns_tools_and_guard_badge()
    {
        await using var l = await LineWithBreakdownsAsync();
        await using var oncall = await OnCallHost.StartAsync(l.Db, l.ApiUrl, ackWaitSeconds: 1);
        var pageId = await oncall.PageAsync("NOTCH-C2");
        var callId = await oncall.AnswerWhenRingingAsync(pageId);

        // A Hungarian call: one answer with a number no tool returned (the guard replaces it), then the person says they are on the way.
        string[] hungarian = ["Mióta áll a gép?", "A NOTCH-C2 99 perce áll.", "Megyek a géphez.", "Rendben, várjuk a helyszínen."];
        string[] korean = ["기계가 언제부터 멈췄나요?", "-", "기계로 가겠습니다.", "알겠습니다, 현장에서 기다리겠습니다."];
        oncall.Chat.Translate = text => korean[Array.IndexOf(hungarian, text)];
        oncall.Stt.Hear(hungarian[0], hungarian[2]);
        oncall.Chat.CallTool("get_equipment_status", new { code = "NOTCH-C2" });
        oncall.Chat.Answer(hungarian[1]);
        oncall.Chat.CallTool("record_response", new { outcome = "en_route" });
        oncall.Chat.Answer(hungarian[3]);
        Assert.False((await oncall.SayAsync(callId)).GetProperty("ended").GetBoolean());
        Assert.True((await oncall.SayAsync(callId)).GetProperty("ended").GetBoolean());
        await Line.Until(async () =>
        {
            var turns = (await oncall.DetailAsync(pageId)).GetProperty("calls")[0].GetProperty("turns").EnumerateArray().ToList();
            if (turns.Count == 5 && turns.All(t => t.GetProperty("textKo").ValueKind == JsonValueKind.String)) return true;
            await Task.Delay(100);
            return false;
        }, "다섯 말이 모두 한국어로 번역됨", 30);

        using var web = await WebProcess.StartAsync(l.ApiUrl, oncall.Url);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();
        var page = await OpenAsync(browser, web.Url + $"/oncall/{pageId}");
        await page.WaitForSelectorAsync("[data-testid=call-card] [data-testid=turn]", Wait);

        var turnsShown = page.Locator("[data-testid=turn]");
        Assert.Equal(5, await turnsShown.CountAsync());
        Assert.Equal(["ai", "person", "ai", "person", "ai"], await Task.WhenAll((await turnsShown.AllAsync()).Select(t => t.GetAttributeAsync("data-speaker")!)));
        var card = await page.InnerTextAsync("[data-testid=call-card]");
        Assert.Contains("NOTCH-C2 설비가 멈춘 지", card);                        // the greeting's Korean
        Assert.Contains(korean[0], card);                                    // the person's turn, translated
        Assert.Contains("MES에서 확인할 수 없는 내용입니다.", card);                // the replaced answer, in Korean
        Assert.Contains(korean[3], card);
        Assert.Equal("조회: 설비 상태 NOTCH-C2", (await page.InnerTextAsync("[data-testid=turn][data-turn='2'] [data-testid=turn-tools]")).Trim());
        Assert.Equal("근거 없음 → 확인 불가로 바꿈", (await page.InnerTextAsync("[data-testid=turn][data-turn='2'] [data-testid=guard-badge]")).Trim());
        Assert.Equal(1, await page.Locator("[data-testid=guard-badge]").CountAsync());

        // Korean only: no word of the call, the Hungarian greeting or the Hungarian messenger text anywhere on the page.
        var all = await page.InnerTextAsync("body");
        foreach (var said in hungarian) Assert.DoesNotContain(said, all);
        Assert.DoesNotContain("berendezés", all);
        Assert.DoesNotContain("Kérem", all);
        Assert.Contains("Nagy Eszter", await page.InnerTextAsync("[data-testid=timeline]"));
    }

    // A person opening the screens sees the AI calls nobody has read yet, summarised from the log; 확인 clears them for everyone (0009).
    [Fact]
    public async Task Unread_call_summary_pops_up_on_opening_and_clears_when_read()
    {
        await using var l = await LineWithBreakdownsAsync();
        await using var oncall = await OnCallHost.StartAsync(l.Db, l.ApiUrl, ackWaitSeconds: 1);
        var pageId = await oncall.PageAsync("NOTCH-C2");
        var callId = await oncall.AnswerWhenRingingAsync(pageId);
        oncall.Chat.Translate = _ => "10분 뒤 도착으로 기록했습니다.";
        oncall.Stt.Hear("Megyek, 10 perc múlva ott vagyok.");
        oncall.Chat.CallTool("record_response", new { outcome = "en_route", eta_minutes = 10 });
        oncall.Chat.Answer("Rendben, 10 perc múlva várjuk.");
        Assert.True((await oncall.SayAsync(callId)).GetProperty("ended").GetBoolean());

        using var web = await WebProcess.StartAsync(l.ApiUrl, oncall.Url);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();
        var page = await OpenAsync(browser, web.Url + "/");
        await page.WaitForSelectorAsync("[data-testid=reviews-sheet] [data-testid=review]", Wait);
        var card = await page.InnerTextAsync("[data-testid=review]");
        Assert.Contains("NOTCH-C2", card);
        Assert.Contains("현장 가는 중", card);
        Assert.Contains("10분 뒤 도착 예정", card);

        await page.ClickAsync("[data-testid=review-done]");
        await page.WaitForSelectorAsync("[data-testid=reviews-sheet]", new() { State = WaitForSelectorState.Detached, Timeout = 15000 });
        Assert.Equal("AI 통화 알림", await page.GetAttributeAsync("[data-testid=reviews-button]", "aria-label"));
        Assert.Equal(JsonValueKind.String, (await oncall.DetailAsync(pageId)).GetProperty("calls")[0].GetProperty("reviewedWall").ValueKind);

        // The calls screen: today's Gemini requests (the call's one answer), and beside the machine a button to it in the 3D factory.
        await page.GotoAsync(web.Url + "/oncall");
        await page.WaitForSelectorAsync("[data-testid=llm-usage]", Wait);
        var usage = await page.InnerTextAsync("[data-testid=llm-usage]");
        Assert.Contains("오늘 Gemini 요청", usage);
        Assert.Contains("통화 답변", usage);
        Assert.Equal("/factory-3d?eq=NOTCH-C2", await page.GetAttributeAsync("[data-testid=page-row] [data-testid=jump-3d]", "href"));
        Assert.Equal("/?op=7", await page.GetAttributeAsync("[data-testid=page-row] [data-testid=jump-op]", "href"));
        await page.ClickAsync("[data-testid=page-row] [data-testid=jump-3d]");
        await page.WaitForURLAsync("**/factory-3d?eq=NOTCH-C2", new() { Timeout = 15000 });
    }

    [Fact]
    public async Task Translation_failed_turn_shows_retry()
    {
        await using var l = await LineWithBreakdownsAsync();
        await using var oncall = await OnCallHost.StartAsync(l.Db, l.ApiUrl, ackWaitSeconds: 1);
        oncall.Chat.Translate = _ => throw new HttpRequestException("translation down (test)");
        var pageId = await oncall.PageAsync("NOTCH-C2");
        var callId = await oncall.AnswerWhenRingingAsync(pageId);
        oncall.Stt.Hear("Ki van ma szolgálatban?");
        oncall.Chat.Answer("Nem tudom megmondani.");
        await oncall.SayAsync(callId);
        await Line.Until(() => oncall.Chat.Translations >= 2, "두 말의 번역 시도", 30);

        using var web = await WebProcess.StartAsync(l.ApiUrl, oncall.Url);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();
        var page = await OpenAsync(browser, web.Url + $"/oncall/{pageId}");
        await page.WaitForSelectorAsync("[data-testid=turn][data-turn='2'] [data-testid=translate-failed]", Wait);
        Assert.Equal(2, await page.Locator("[data-testid=translate-failed]").CountAsync()); // turns 1 and 2; the greeting is a fixed sentence
        Assert.Contains("번역 실패", await page.InnerTextAsync("[data-testid=turn][data-turn='2']"));

        oncall.Chat.Translate = _ => "다시 번역함: 모르겠습니다.";
        await page.ClickAsync("[data-testid=turn][data-turn='2'] [data-testid=retranslate]");
        await page.WaitForSelectorAsync("[data-testid=turn][data-turn='2'] >> text=다시 번역함: 모르겠습니다.", Wait);
        Assert.Equal(1, await page.Locator("[data-testid=translate-failed]").CountAsync());
        Assert.DoesNotContain("Nem tudom", await page.InnerTextAsync("body"));
    }

    /// <summary>
    /// The microphone of the call tests: a tone from Web Audio whose loudness the test turns up (talk) and down (silence) with window.__talk.
    /// Chromium's fake capture device hangs getUserMedia on macOS without the system microphone permission, so only getUserMedia is replaced;
    /// MediaRecorder records the stream and the page's turn detector hears it for real.
    /// </summary>
    const string TalkingMicrophone = """
        navigator.mediaDevices.getUserMedia = async () => {
          const ctx = new AudioContext(), tone = ctx.createOscillator(), gain = ctx.createGain(), out = ctx.createMediaStreamDestination();
          gain.gain.value = 0;
          tone.connect(gain).connect(out); tone.start();
          window.__talk = on => { gain.gain.value = on ? 0.5 : 0; };
          return out.stream;
        };
        """;

    static async Task<(IBrowser Browser, IPage Page)> AnswerCallAsync(IPlaywright pw, WebProcess web, OnCallHost oncall, long pageId)
    {
        var browser = await pw.Chromium.LaunchAsync();
        var context = await browser.NewContextAsync(new BrowserNewContextOptions { ViewportSize = new ViewportSize { Width = 1440, Height = 900 } });
        await context.AddInitScriptAsync(TalkingMicrophone);
        var page = await context.NewPageAsync();
        await page.GotoAsync(web.Url + "/oncall/call?person=4");
        await page.ClickAsync($"[data-testid=ringing][data-page='{pageId}'] [data-testid=answer]", new PageClickOptions { Timeout = 30000 });
        await page.WaitForSelectorAsync("[data-testid=listening][data-state=listening]", Wait); // the greeting is over: the person's turn
        return (browser, page);
    }

    static async Task<long> RingingPageAsync(OnCallHost oncall)
    {
        var pageId = await oncall.PageAsync("NOTCH-C2");
        await Line.Until(async () =>
        {
            if (await StatusAsync(oncall, pageId) == "calling") return true;
            await Task.Delay(200);
            return false;
        }, "호출이 전화 단계로 감", 30);
        return pageId;
    }

    static async Task<int[]> TurnNosAsync(OnCallHost oncall, long pageId) =>
        (await oncall.DetailAsync(pageId)).GetProperty("calls")[0].GetProperty("turns").EnumerateArray().Select(t => t.GetProperty("turnNo").GetInt32()).ToArray();

    /// <summary>
    /// No talk button (spec D13): the person talks, falls silent, and the turn goes by itself; the AI's answer comes back and the phone
    /// listens again. Silence alone, and a sound shorter than a word, send nothing.
    /// </summary>
    [Fact]
    public async Task Call_demo_sends_a_turn_when_the_person_stops_talking()
    {
        await using var l = await LineWithBreakdownsAsync();
        await using var oncall = await OnCallHost.StartAsync(l.Db, l.ApiUrl, ackWaitSeconds: 1);
        var pageId = await RingingPageAsync(oncall);
        oncall.Stt.Hear("Megyek, 10 perc múlva ott vagyok.");
        oncall.Chat.CallTool("record_response", new { outcome = "en_route", eta_minutes = 10 });
        oncall.Chat.Answer("Rendben, 10 perc múlva várjuk.");
        using var web = await WebProcess.StartAsync(l.ApiUrl, oncall.Url);
        using var pw = await Playwright.CreateAsync();
        var (browser, page) = await AnswerCallAsync(pw, web, oncall, pageId);
        await using var _ = browser;

        await Task.Delay(1500, TestContext.Current.CancellationToken); // silence: nothing is sent
        await page.EvaluateAsync("window.__talk(true)");
        await Task.Delay(150, TestContext.Current.CancellationToken); // shorter than a word (MIN_SPEECH_MS 300)
        await page.EvaluateAsync("window.__talk(false)");
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        var turns = await TurnNosAsync(oncall, pageId);
        Assert.Equal([0], turns);

        await page.EvaluateAsync("window.__talk(true)");
        await page.WaitForSelectorAsync("[data-testid=listening][data-state=talking]", Wait);
        await Task.Delay(1200, TestContext.Current.CancellationToken);
        await page.EvaluateAsync("window.__talk(false)");
        await Line.Until(async () => (await TurnNosAsync(oncall, pageId)).Length >= 3, "말이 멈추면 버튼 없이 보내짐", 30);
        await page.WaitForSelectorAsync("[data-testid=call-phase]:has-text('통화가 끝났습니다')", Wait); // the reply recorded en_route and ended the call
        Assert.Equal(0, await page.Locator("[data-testid=talk]").CountAsync());
    }

    /// <summary>
    /// Leaving the screen while the person is talking: the recording in progress is not sent and the call is hung up on the server.
    /// </summary>
    [Fact]
    public async Task Leaving_the_call_demo_mid_call_hangs_up()
    {
        await using var l = await LineWithBreakdownsAsync();
        await using var oncall = await OnCallHost.StartAsync(l.Db, l.ApiUrl, ackWaitSeconds: 1);
        var pageId = await RingingPageAsync(oncall);
        using var web = await WebProcess.StartAsync(l.ApiUrl, oncall.Url);
        using var pw = await Playwright.CreateAsync();
        var (browser, page) = await AnswerCallAsync(pw, web, oncall, pageId);
        await using var _ = browser;

        await page.EvaluateAsync("window.__talk(true)");
        await page.WaitForSelectorAsync("[data-testid=listening][data-state=talking]", Wait);
        await page.WaitForSelectorAsync("[data-testid=call-phase]:has-text('듣는 중')", Wait);
        await page.ClickAsync("[data-testid=leave-call]");

        await Line.Until(async () =>
        {
            var call = (await oncall.DetailAsync(pageId)).GetProperty("calls")[0];
            if (call.GetProperty("endedWall").ValueKind == JsonValueKind.String) return true;
            await Task.Delay(200);
            return false;
        }, "화면을 떠나면 통화가 끝남", 30);
        await Task.Delay(1000, TestContext.Current.CancellationToken); // a recording sent by mistake would have reached the server by now
        var turns = await TurnNosAsync(oncall, pageId);
        Assert.Equal([0], turns); // the greeting only
    }

    /// <summary>
    /// Every machine of an operation sheet has its on-duty person (spec D11), all on shift in the E2E roster: an equipment rule beats the operation's
    /// rule (COAT-A1 is person 1 김도윤, while P03's rank 1 is Kovács Bence), the language is a short badge, and a machine that is not in breakdown
    /// stop has no "호출 시작" in its card.
    /// </summary>
    [Fact]
    public async Task Op_sheet_shows_duty_tag_for_each_machine()
    {
        await using var l = await LineWithBreakdownsAsync();
        await AddStandbyMachineAsync(l, "STK-02", 10);
        await using var oncall = await OnCallHost.StartAsync(l.Db, l.ApiUrl);
        using var web = await WebProcess.StartAsync(l.ApiUrl, oncall.Url);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();

        var page = await OpenAsync(browser, web.Url + "/?op=3");
        await page.WaitForSelectorAsync("[data-testid=op-sheet] [data-testid=duty-tag][data-equipment=COAT-A1]:has-text('김도윤')", Wait);
        var tag = await page.InnerTextAsync("[data-testid=op-sheet] [data-testid=duty-tag][data-equipment=COAT-A1]");
        Assert.Contains("KO", tag);
        Assert.DoesNotContain("대체", tag);
        Assert.DoesNotContain("Kovács", await page.InnerTextAsync("[data-testid=op-sheet]")); // P03's own rank 1

        // P10 has two machines, both running normally, so the sheet opens on its lots; the machines are one tab away.
        await page.GotoAsync(web.Url + "/?op=10");
        await page.ClickAsync("[data-testid=op-sheet] [role=tab]:has-text('설비')", new PageClickOptions { Timeout = 30000 });
        await page.WaitForSelectorAsync("[data-testid=op-sheet] [data-testid=duty-tag]:has-text('이서준')", Wait);
        var rows = page.Locator("[data-testid=op-sheet] [role=tabpanel] tbody tr");
        Assert.Equal(2, await rows.CountAsync()); // STK-01 and STK-02
        foreach (var row in await rows.AllAsync())
            Assert.Contains("이서준", await row.Locator("[data-testid=duty-tag]").InnerTextAsync());

        await page.ClickAsync("[data-testid=op-sheet] [data-testid=duty-tag][data-equipment=STK-01]");
        var card = page.Locator("[data-testid=duty-card]");
        await card.WaitForAsync(new LocatorWaitForOptions { Timeout = 10000 });
        var text = await card.InnerTextAsync();
        Assert.Contains("@lee.seojun", text);
        Assert.Contains("+00-0000-0002", text);
        Assert.Matches(@"근무표 동기화 (방금 전|\d+분 전)", text);
        Assert.Equal(0, await card.Locator("[data-testid=duty-start-page]").CountAsync()); // standby, not a breakdown
    }

    /// <summary>The tag beside a stopped machine in "확인 필요": its card has the contact details and starts the page, as the demo button does.</summary>
    [Fact]
    public async Task Stopped_machine_duty_card_starts_page()
    {
        await using var l = await LineWithBreakdownsAsync();
        await using var oncall = await OnCallHost.StartAsync(l.Db, l.ApiUrl);
        using var web = await WebProcess.StartAsync(l.ApiUrl, oncall.Url);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();
        var page = await OpenAsync(browser, web.Url + "/");

        await page.WaitForSelectorAsync("[data-testid=duty-tag][data-equipment=NOTCH-C2]:has-text('Nagy Eszter')", Wait);
        Assert.Contains("HU", await page.InnerTextAsync("[data-testid=duty-tag][data-equipment=NOTCH-C2]"));
        Assert.Contains("김도윤", await page.InnerTextAsync("[data-testid=duty-tag][data-equipment=COAT-A1]"));

        await page.ClickAsync("[data-testid=duty-tag][data-equipment=NOTCH-C2]");
        var card = page.Locator("[data-testid=duty-card]");
        await card.WaitForAsync(new LocatorWaitForOptions { Timeout = 10000 });
        var text = await card.InnerTextAsync();
        Assert.Contains("@nagy.eszter", text);
        Assert.Contains("+00-0000-0004", text);
        await card.Locator("[data-testid=duty-start-page]").ClickAsync();

        await page.WaitForURLAsync(new System.Text.RegularExpressions.Regex(@"/oncall/\d+$"), new PageWaitForURLOptions { Timeout = 30000 });
        var pageId = long.Parse(page.Url.Split('/')[^1]);
        var detail = (await oncall.DetailAsync(pageId)).GetProperty("page");
        Assert.Equal("NOTCH-C2", detail.GetProperty("equipmentCode").GetString());
        Assert.Equal("notifying", detail.GetProperty("status").GetString());
    }

    /// <summary>
    /// The 3D page sends the on-duty names to the scene, which floats a tag over the stopped machines only (COAT-A1 is the model's COAT-A), and over
    /// the machine asked for with ?eq=. The side panel shows that machine's card, also for a machine the model does not have (STK-01).
    /// Reduced motion (carry note C19): the scene is a same-origin iframe, so it shares the page's one main thread, and its continuous redraw starved the
    /// page under a loaded full run (each frame about 4 s, a trivial script call in the page as long, so a 30 s wait expired with the element already there).
    /// What this test checks does not move, so it asks for reduced motion as a person can, and the scene draws only on change and paces slow frames (main.js).
    /// Loading the scene (its first frame, shaders included) still holds that thread for a while, so after each navigation the test first waits for the
    /// scene's own signal that it drew (the poster goes, SceneDrawnAsync) within the scene's load budget, then checks the panel and tags.
    /// Every navigation builds the scene anew (the iframe comes with the page), and the scene draws in software (SwiftShader): about 10 s a load on an
    /// M1 Max with nothing else running (2026-11-21). The 2-core CI runner, with other test projects running beside this one, went past 60 s on the third
    /// load (?eq=STK-01) in 1 run of 5 (main 3aef53a, 2026-11-20; the two loads before it had passed), so a load gets SceneLoadMs, and a load that runs out
    /// names itself, the times of the loads before it and the page's errors.
    /// </summary>
    [Fact]
    public async Task Factory_3d_shows_duty_tag_for_stopped_machine()
    {
        await using var l = await LineWithBreakdownsAsync();
        await AddStandbyMachineAsync(l, "STK-3", 10); // the model's STK-3
        await using var oncall = await OnCallHost.StartAsync(l.Db, l.ApiUrl);
        using var web = await WebProcess.StartAsync(l.ApiUrl, oncall.Url);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();
        var page = await OpenAsync(browser, web.Url + "/factory-3d", reducedMotion: true);
        var errors = new List<string>();
        page.Console += (_, m) => { if (m.Type == "error") lock (errors) errors.Add(m.Text); };
        page.PageError += (_, e) => { lock (errors) errors.Add(e); };
        var scene = page.FrameLocator("iframe");
        var tags = scene.Locator("#dutyTags [data-model]");
        // the scene drew its first frame (main.js hides the poster then): the load that holds the page's main thread is over
        var loads = new List<string>();
        async Task SceneDrawnAsync(string what)
        {
            var took = Stopwatch.StartNew();
            try
            {
                await scene.Locator("#poster.gone").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached, Timeout = SceneLoadMs });
            }
            catch (TimeoutException e)
            {
                string seen;
                lock (errors) seen = errors.Count == 0 ? "없음" : string.Join(" | ", errors);
                throw new TimeoutException($"3D 장면이 {SceneLoadMs / 1000}초 안에 첫 프레임을 그리지 못했습니다({what}). 앞선 로드: {(loads.Count == 0 ? "없음" : string.Join(", ", loads))}. 페이지 오류: {seen}", e);
            }
            loads.Add($"{what} {took.Elapsed.TotalSeconds:0.0}초");
            TestContext.Current.TestOutputHelper?.WriteLine($"3D 로드 {what}: {took.Elapsed.TotalSeconds:0.0}초");
        }
        await SceneDrawnAsync("/factory-3d");

        await scene.Locator("#dutyTags [data-model=NOTCH-C2]:has-text('Nagy Eszter')").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached, Timeout = 60000 });
        Assert.Contains("김도윤", await scene.Locator("#dutyTags [data-model=COAT-A]").TextContentAsync());
        Assert.Equal(2, await tags.CountAsync());
        Assert.Equal(0, await page.Locator("[data-testid=duty-panel]").CountAsync()); // nothing selected

        // A running machine asked for by code: its tag joins the stopped ones, and the panel has its card without "호출 시작".
        var ct = TestContext.Current.CancellationToken;
        const string name = "이서준"; // P10's rank 1
        await page.GotoAsync(web.Url + "/factory-3d?eq=STK-3");
        await SceneDrawnAsync("?eq=STK-3");
        await scene.Locator($"#dutyTags [data-model=STK-3]:has-text('{name}')").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached, Timeout = 60000 });
        Assert.Equal(3, await tags.CountAsync());
        await page.WaitForSelectorAsync($"[data-testid=duty-panel] [data-testid=duty-card]:has-text('{name}')", Wait);
        Assert.Equal(0, await page.Locator("[data-testid=duty-panel] [data-testid=duty-start-page]").CountAsync());
        if (Environment.GetEnvironmentVariable("OPS_WEB_SHOTS") is { Length: > 0 } shots)
        {
            await page.GotoAsync(web.Url + "/factory-3d?eq=NOTCH-C2");
            await SceneDrawnAsync("?eq=NOTCH-C2");
            await page.WaitForSelectorAsync("[data-testid=duty-panel] [data-testid=duty-card]:has-text('Nagy Eszter')", Wait);
            await Task.Delay(3000, ct); // the camera flies to the machine
            await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(shots, "ops-web-3d-duty.png") });
        }

        // A machine with no model counterpart: no new tag in the scene, the panel still has its card.
        await page.GotoAsync(web.Url + "/factory-3d?eq=STK-01");
        await SceneDrawnAsync("?eq=STK-01");
        await page.WaitForSelectorAsync("[data-testid=duty-panel] [data-testid=duty-card]:has-text('STK-01')", Wait);
        Assert.Contains(name, await page.InnerTextAsync("[data-testid=duty-panel]")); // STK-01 can run P08, P10 and P20; it is running LOT-1 at P10
        await scene.Locator("#dutyTags [data-model=NOTCH-C2]").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached, Timeout = 60000 });
        Assert.Equal(2, await tags.CountAsync());

        // The default (animated) scene too, once: it draws (the poster goes) and floats the stopped machine's tag. Only waits within the scene's load budget,
        // because the animated scene holds the page's main thread for a frame at a time (carry note C19).
        // The animated scene draws a frame of the whole factory on every display refresh, so it needs a machine that draws one fast enough. Headless Chromium draws
        // in software (SwiftShader) here too: about 0.7 s a frame on an M1 Max (2026-11-20), and the poster goes inside the budget. The 2-core CI runner did not
        // take the poster down in 60 s (2026-11-20), so above 1.5 s a frame (about twice the Mac [가정]) only the reduced-motion scene above is checked.
        var sceneFrame = page.Frames.First(f => f.Url.Contains("/factory3d/"));
        var gl = await sceneFrame.EvaluateAsync<string>(
            "() => { const g = window.__factory.renderer.getContext(); const i = g.getExtension('WEBGL_debug_renderer_info'); return i ? g.getParameter(i.UNMASKED_RENDERER_WEBGL) : g.getParameter(g.RENDERER); }");
        var frameMs = await sceneFrame.EvaluateAsync<double>("() => window.__factory.bench(5)");
        TestContext.Current.TestOutputHelper?.WriteLine($"3D renderer: {gl}, {frameMs} ms a frame");
        if (frameMs > 1500)
        {
            TestContext.Current.TestOutputHelper?.WriteLine("3D: a frame takes over 1.5 s here, the animated scene is not checked");
            return;
        }
        var moving = await OpenAsync(browser, web.Url + "/factory-3d");
        var movingScene = moving.FrameLocator("iframe");
        await movingScene.Locator("#poster.gone").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached, Timeout = 60000 });
        await movingScene.Locator("#dutyTags [data-model=NOTCH-C2]:has-text('Nagy Eszter')").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached, Timeout = 60000 });
    }

    [Fact]
    public async Task Overview_says_when_the_server_is_gone_and_comes_back_by_itself()
    {
        await using var l = await LineWithApiAsync();
        using var web = await WebProcess.StartAsync(l.ApiUrl);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();
        var page = await OpenAsync(browser, web.Url + "/");
        await page.WaitForSelectorAsync("[data-testid=lots-P10]", Wait);

        await l.KillApiProcessAsync();
        await page.WaitForSelectorAsync("[data-testid=api-stale]", Wait);
        Assert.Contains("마지막 값", await page.InnerTextAsync("[data-testid=api-stale]"));
        Assert.Equal("5", await page.InnerTextAsync("[data-testid=lots-P10]")); // the last values stay

        await l.StartApiProcessAsync();
        await page.WaitForSelectorAsync("[data-testid=api-stale]", new PageWaitForSelectorOptions { State = WaitForSelectorState.Detached, Timeout = 30000 });
    }

    /// <summary>
    /// /spc draws the loading chart from qual.run_measurements. 30 P03 roll summaries on the small seed (the 28th NG at 20.6 mg/cm2): one point
    /// each, the NG one marked (slot 2 of STK-01: LOT-1's Track-in holds slot 1), the control limits from the first 25 and the spec lines of the row valid at the newest point named in the summary line.
    /// Another characteristic with no values says so in words.
    /// </summary>
    [Fact]
    public async Task Spc_page_draws_the_loading_chart()
    {
        await using var l = await LineWithApiAsync();
        await using (var c = await l.Db.OpenAsync())
        {
            await c.ExecuteAsync("""
                INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id)
                SELECT 'R-03', 1, 3, effective_at, change_request_id FROM mdm.master_change_requests WHERE object_type = 'seed';
                INSERT INTO mdm.spec_limits (op_id, characteristic, lsl, usl, valid_from, change_request_id)
                SELECT 3, 'loading_mg_cm2', 19.6, 20.4, effective_at, change_request_id FROM mdm.master_change_requests WHERE object_type = 'seed';
                """);
            for (var i = 1; i <= 30; i++)
            {
                var at = 1000 + 100L * i;
                long Txn(string kind) => c.ExecuteScalar<long>(
                    "INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at) VALUES (@id, @kind, 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'test', 'system', 0) RETURNING txn_no",
                    new { id = $"SYS-SPC-{kind}-{i}", kind });
                var run = await c.ExecuteScalarAsync<long>("""
                    INSERT INTO wip.step_results (lot_id, op_id, equipment_id, slot_no, recipe_id, qty_in, in_txn_no, track_in_at)
                    VALUES ((SELECT lot_id FROM wip.lots WHERE lot_code = 'LOT-5'), 3, (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = 'STK-01'), 2,
                            (SELECT recipe_id FROM mdm.recipes WHERE recipe_code = 'R-03'), 10, @txn, @at - 50) RETURNING run_id
                    """, new { txn = Txn("TrackIn"), at });
                await c.ExecuteAsync("UPDATE wip.step_results SET run_state = 'R', started_at = @s, start_txn_no = @t WHERE run_id = @run", new { run, s = at - 40, t = Txn("Start") });
                await c.ExecuteAsync("UPDATE wip.step_results SET run_state = 'D', track_out_at = @at, qty_good = 10, qty_ng = 0, out_txn_no = @t WHERE run_id = @run", new { run, at, t = Txn("TrackOut") });
                await c.ExecuteAsync("""
                    INSERT INTO qual.run_measurements (measured_at, run_id, op_id, characteristic, value_num, result, spec_limit_id)
                    VALUES (@at, @run, 3, 'loading_mg_cm2', @v, @r, (SELECT spec_limit_id FROM mdm.spec_limits WHERE op_id = 3 AND characteristic = 'loading_mg_cm2'))
                    """, new { at, run, v = i == 28 ? 20.6 : 20.0 + 0.01 * (i % 7 - 3), r = i == 28 ? "NG" : "OK" });
            }
        }
        using var web = await WebProcess.StartAsync(l.ApiUrl);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();
        var page = await OpenAsync(browser, web.Url + "/");
        await page.ClickAsync("[data-testid=nav-spc]");
        await page.WaitForURLAsync("**/spc", new() { Timeout = 15000 });
        await page.WaitForSelectorAsync("[data-testid=spc-chart] svg .recharts-line", Wait);
        Assert.Equal(30, await page.Locator("[data-testid=spc-chart] .recharts-line-dots circle").CountAsync());
        Assert.Equal(1, await page.Locator("[data-testid=spc-chart] circle[data-ng='1']").CountAsync());
        Assert.True(await page.Locator("[data-testid=spc-chart] .recharts-reference-line").CountAsync() >= 5); // UCL, LCL, center, USL, LSL
        var summary = await page.InnerTextAsync("[data-testid=spc-summary]");
        foreach (var part in new[] { "점 30개", "규격 밖 1개", "관리 한계", "규격 19.6 ~ 20.4" }) Assert.Contains(part, summary);

        await page.ClickAsync("[data-testid=spc-moisture]");
        await page.WaitForSelectorAsync("[data-testid=spc-empty]", Wait);
        Assert.Contains("아직 저장된 값이 없습니다", await page.InnerTextAsync("[data-testid=spc-empty]"));
    }

    /// <summary>
    /// The cell trace from a small seeded run: line1-ci, seed 1, 72 factory hours in lockstep, real MES rules, real PostgreSQL.
    /// The cell is the first one P22 judged NG. Every number the page shows is checked against SQL written here, independently of the endpoint's statements.
    /// </summary>
    [Fact]
    public async Task Trace_shows_genealogy_to_notching_die()
    {
        await using var db = await TestDb.CreateAsync();
        await using (var c = await db.OpenAsync())
            await c.ExecuteAsync(File.ReadAllText(Path.Combine(Path.GetDirectoryName(TestDb.MigrationsDir)!, "seed", "line1-ci.sql")), commandTimeout: 300);
        var ledger = Path.Combine(Path.GetTempPath(), "vgf-trace-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            await using var host = LockstepHost.Start(db.ConnectionString.Replace("Username=provingline", "Username=vgf_app"), ScenarioConfig.Named("line1-ci", 1, 72 * 3600), ledger);
            await host.Factory.RunAsync(ct: TestContext.Current.CancellationToken);
        }
        finally { File.Delete(ledger); }

        string cell;
        List<(string Coil, string Tool, long StrokesAfter)> expectedDies;
        List<(string Code, double Drop)> trayDrops;
        await using (var c = await db.OpenAsync())
        {
            cell = await c.ExecuteScalarAsync<string?>("SELECT u.unit_code FROM wip.cell_results r JOIN wip.units u USING (unit_id) WHERE r.op_id = 22 AND r.result = 'NG' ORDER BY r.measured_at, r.unit_id LIMIT 1")
                ?? throw new InvalidOperationException("72시간 런에 OCV2 NG 셀이 없습니다.");
            expectedDies = [.. (await c.QueryAsync<(string, string, long)>("""
                SELECT cu.unit_code, t.tool_code,
                       t.strokes_used - coalesce((SELECT sum(x.qty_in) FROM wip.step_results x WHERE x.op_id = 7 AND x.tool_id = p.tool_id AND x.run_state = 'D' AND x.run_id > p.run_id), 0)
                FROM wip.units cell
                JOIN wip.material_edges s ON s.child_id = cell.unit_id AND s.parent_rank = 6
                JOIN wip.material_edges k ON k.child_id = s.parent_id AND k.parent_rank = 5
                JOIN wip.units cu ON cu.unit_id = k.parent_id
                JOIN wip.lots l ON l.unit_id = cu.unit_id
                JOIN wip.step_results p ON p.lot_id = l.lot_id AND p.op_id = 7 AND p.run_state = 'D'
                JOIN eqp.tools t ON t.tool_id = p.tool_id
                WHERE cell.unit_code = @cell ORDER BY cu.unit_code
                """, new { cell }))];
            trayDrops = [.. (await c.QueryAsync<(string, double)>("""
                SELECT u.unit_code, o.value_num - r.value_num
                FROM wip.cell_results me JOIN wip.units mu ON mu.unit_id = me.unit_id AND mu.unit_code = @cell
                JOIN wip.cell_results r ON r.run_id = me.run_id AND r.op_id = 22 JOIN wip.units u ON u.unit_id = r.unit_id
                JOIN LATERAL (SELECT value_num FROM wip.cell_results c WHERE c.unit_id = r.unit_id AND c.op_id = 20 ORDER BY c.measured_at DESC, c.run_id DESC LIMIT 1) o ON true
                WHERE me.op_id = 22 ORDER BY 2 DESC
                """, new { cell }))];
        }
        Assert.Equal(2, expectedDies.Count);          // a cathode and an anode coil
        Assert.True(trayDrops.Count >= 12);           // the tray rule (median + usl), not the fixed fallback
        var sortedDrops = trayDrops.Select(d => d.Drop).Order().ToList();
        var median = sortedDrops[(sortedDrops.Count - 1) / 2] * 1000;

        using var api = await ApiProcess.StartAsync(db);
        using var web = await WebProcess.StartAsync(api.Url);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();

        // The entry point: recent NG cells; a click on one opens its trace.
        var page = await OpenAsync(browser, web.Url + "/trace", devView: true);
        await page.WaitForSelectorAsync("[data-testid=ng-list] a", Wait);
        var firstNg = await page.Locator("[data-testid=ng-list] a").First.InnerTextAsync();
        await page.Locator("[data-testid=ng-list] a").First.ClickAsync();
        await page.WaitForSelectorAsync("[data-testid=trace-title]", Wait);
        Assert.Contains(firstNg, await page.InnerTextAsync("[data-testid=trace-title]"));

        // The cell with the P22 NG, in full.
        await page.GotoAsync(web.Url + "/trace?cell=" + cell);
        await page.WaitForSelectorAsync("[data-testid=trace-chain] li", Wait);

        var measures = await page.InnerTextAsync("[data-testid=trace-measures]");
        Assert.Contains("P22", measures);
        Assert.Contains("NG", measures);
        Assert.Matches(@"\d+:\d{2}", measures);

        var chain = await page.InnerTextAsync("[data-testid=trace-chain]");
        foreach (var kind in new[] { "셀", "스택", "노칭 코일 · 양극", "노칭 코일 · 음극", "슬릿 롤", "모롤", "슬러리 배치" }) Assert.Contains(kind, chain);
        Assert.Contains(cell, chain);
        foreach (var d in expectedDies) Assert.Contains(d.Coil, chain);

        foreach (var d in expectedDies)
        {
            Assert.Equal(d.Tool, (await page.InnerTextAsync($"[data-testid=die-{d.Coil}]")).Trim());
            Assert.Equal(d.StrokesAfter, long.Parse((await page.InnerTextAsync($"[data-testid=strokes-{d.Coil}]")).Replace(",", "").Trim()));
        }

        Assert.Equal(trayDrops.Count, await page.Locator("[data-testid=trace-tray] tr").CountAsync());
        Assert.Contains($"{median:0.00} mV", await page.InnerTextAsync("[data-testid=tray-summary]"));
        var self = page.Locator($"[data-testid=trace-tray] tr[data-code={cell}]");
        Assert.Contains("이 셀", await self.TextContentAsync());
        Assert.Contains("NG", await self.TextContentAsync());

        // Developer view: the SQL of each part names the parameter and splices in no user text.
        // Each part's own toggle by name: a positional list of every SQL button shifts when the cause table above loads late (CI), and one part would be toggled twice.
        foreach (var i in new[] { 0, 1, 2, 3 })
        {
            await page.ClickAsync($"[data-testid=sql-{i}-toggle]");
            var sql = await page.InnerTextAsync($"[data-testid=sql-{i}]");
            Assert.Contains("@cell", sql);
            Assert.DoesNotContain("CELL-0", sql.Split('\n').Skip(1).Aggregate("", (a, b) => a + b)); // only the comment line names the cell
        }

        // A code that is no cell is said so and runs no SQL with it.
        await page.GotoAsync(web.Url + "/trace?cell=" + Uri.EscapeDataString("x'; DROP TABLE wip.units;--"));
        await page.WaitForSelectorAsync("[data-testid=trace-message]", Wait);
        Assert.Equal(1, await new NpgsqlConnection(db.ConnectionString).ExecuteScalarAsync<int>("SELECT count(*) FROM pg_class WHERE relname = 'units' AND relnamespace = 'wip'::regnamespace"));
    }

    [Fact]
    public async Task Readonly_endpoint_cannot_write()
    {
        await using var l = await LineWithApiAsync();
        var readonlyConnection = l.Db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly") + ";Pooling=false";

        await using (var c = new NpgsqlConnection(readonlyConnection))
        {
            await c.OpenAsync(TestContext.Current.CancellationToken);
            // Two walls: the read-only transaction (25006), then, with that switched off for this session, the missing privilege (42501).
            var e = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync("INSERT INTO ops.invariant_results (invariant_id, violations, elapsed_ms) VALUES ('INV-X1', 0, 0)"));
            Assert.Equal("25006", e.SqlState);
            await c.ExecuteAsync("SET default_transaction_read_only = off");
            e = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync("INSERT INTO ops.invariant_results (invariant_id, violations, elapsed_ms) VALUES ('INV-X1', 0, 0)"));
            Assert.Equal("42501", e.SqlState);
            e = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync("UPDATE wip.lots SET qty = 0"));
            Assert.Equal("42501", e.SqlState);
        }

        using var http = new HttpClient();
        Assert.Equal(0, await l.Scalar<long>("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND usename = 'vgf_readonly'"));
        var rows = await http.GetFromJsonAsync<System.Text.Json.JsonElement>(l.ApiUrl + "/api/v1/ops/rows?view=wip&op=10", TestContext.Current.CancellationToken);
        Assert.Equal(5, rows.GetProperty("rows").GetArrayLength());
        Assert.True(await l.Scalar<long>("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND usename = 'vgf_readonly'") >= 1);
        var floor = await http.GetFromJsonAsync<System.Text.Json.JsonElement>(l.ApiUrl + "/api/v1/floor/ops/10", TestContext.Current.CancellationToken);
        Assert.Equal(5, floor.GetProperty("lots").GetArrayLength());

        var bad = await http.GetAsync(l.ApiUrl + "/api/v1/ops/rows?view=wip%3B%20DELETE%20FROM%20wip.lots&op=10", TestContext.Current.CancellationToken);
        Assert.Equal(400, (int)bad.StatusCode);
        Assert.Equal(5, await l.Scalar<long>("SELECT count(*) FROM wip.lots"));
    }
    /// <summary>
    /// The warehouse screen on a built line: line 1 (seed line1.sql, scenario line1, seed 1) in lockstep for a little over one factory day, so truck 1 (factory 06:00 of day 1)
    /// has come, its lots have been through the lab, and ASN 2 is announced for the next morning. Every number the page shows is checked against SQL written here, and the
    /// days of cover are worked out from the plan numbers in config/line1.json, independently of the endpoint. Then a material is run down to see the overview's alert.
    /// Set PL_SHOT_DIR to also save a screenshot of the page there; PL_WH_SECONDS to run longer than the default 100,000 factory seconds.
    /// </summary>
    [Fact]
    public async Task Warehouse_page_shows_stock_and_next_truck()
    {
        var seconds = long.TryParse(Environment.GetEnvironmentVariable("PL_WH_SECONDS"), out var s) ? s : 100_000;
        await using var db = await TestDb.CreateAsync();
        await using (var c = await db.OpenAsync())
            await c.ExecuteAsync(File.ReadAllText(Path.Combine(Path.GetDirectoryName(TestDb.MigrationsDir)!, "seed", "line1.sql")), commandTimeout: 300);
        var ledger = Path.Combine(Path.GetTempPath(), "vgf-wh-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            await using var host = LockstepHost.Start(db.ConnectionString.Replace("Username=provingline", "Username=vgf_app"), ScenarioConfig.Named("line1", 1, seconds), ledger);
            await host.Factory.RunAsync(ct: TestContext.Current.CancellationToken);
        }
        finally { File.Delete(ledger); }

        var plan = ProvingLine.Contracts.Supply.Load(ProvingLine.Contracts.ConfigFiles.Find("line1.json")!)!;
        List<(string Code, double Qty)> stock;
        List<(string Lot, string Iqc)> receipts;
        long asOf, trucks;
        await using (var c = await db.OpenAsync())
        {
            stock = [.. (await c.QueryAsync<(string, double)>("""
                SELECT m.material_code, coalesce(sum(i.qty) FILTER (WHERE i.stock_status = 'available' AND ml.expires_at > (SELECT max(factory_at) FROM audit.txn_log)), 0)::float8
                FROM mdm.materials m LEFT JOIN inv.inventory_units i ON i.material_id = m.material_id AND i.unit_kind = 'raw' AND i.closed_at IS NULL
                LEFT JOIN wip.material_lots ml ON ml.unit_id = i.unit_id
                GROUP BY m.material_id, m.material_code ORDER BY m.material_id
                """))];
            receipts = [.. (await c.QueryAsync<(string, string)>("""
                SELECT u.unit_code, CASE WHEN EXISTS (SELECT 1 FROM inv.stock_ledger v WHERE v.inv_unit_id = r.inv_unit_id AND v.kind = 'qc_pass') THEN 'pass'
                                         WHEN EXISTS (SELECT 1 FROM inv.stock_ledger v WHERE v.inv_unit_id = r.inv_unit_id AND v.kind = 'qc_fail') THEN 'fail' ELSE 'pending' END
                FROM inv.stock_ledger r JOIN inv.inventory_units i ON i.inv_unit_id = r.inv_unit_id JOIN wip.units u ON u.unit_id = i.unit_id
                WHERE r.kind = 'receipt' AND r.occurred_at >= 0 ORDER BY r.ledger_id DESC LIMIT 12
                """))];
            asOf = await c.ExecuteScalarAsync<long>("SELECT max(factory_at)::bigint FROM audit.txn_log");
            trucks = await c.ExecuteScalarAsync<long>("SELECT count(*) FROM inv.stock_ledger WHERE kind = 'receipt' AND occurred_at >= 0");
        }
        Assert.True(trucks > 0, "the run was too short for truck 1 (factory second 82,800)");
        Assert.True(asOf < ProvingLine.Contracts.Supply.TruckAt(plan, 2), "the run went past truck 2");
        double Cover(string code, double qty) => Math.Floor(qty / (340 * 24 * plan.Materials.Single(m => m.Code == code).PerCell) * 10) / 10;
        var covers = stock.Where(x => plan.Materials.Any(m => m.Code == x.Code)).ToDictionary(x => x.Code, x => Cover(x.Code, x.Qty));
        var lowest = covers.Values.Min();

        using var api = await ApiProcess.StartAsync(db);
        using var web = await WebProcess.StartAsync(api.Url);
        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync();
        var page = await OpenAsync(browser, web.Url + "/");
        await page.ClickAsync("[data-testid=nav-warehouse]");
        await page.WaitForSelectorAsync("[data-testid=wh-answer]", Wait);
        Assert.EndsWith("/warehouse", page.Url);

        // sentences first: the lowest cover, the next truck, the lab
        var materialsAnswer = await page.InnerTextAsync("[data-testid=wh-answer-materials]");
        Assert.Contains($"{lowest.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}일치 있습니다", materialsAnswer);
        Assert.Contains("다음 트럭은 내일 06:00 도착 예정입니다", materialsAnswer);

        // the tables: every material's cover, the truck line, the receipts with the lab's word
        foreach (var (code, cover) in covers)
            Assert.Equal($"{cover.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}일", await page.InnerTextAsync($"[data-testid=wh-cover-{code}]"));
        Assert.Contains("내일 06:00", await page.InnerTextAsync("[data-testid=wh-next-truck]"));
        var rows = page.Locator("[data-testid=wh-receipt]");
        Assert.Equal(receipts.Count, await rows.CountAsync());
        for (var i = 0; i < receipts.Count; i++)
        {
            Assert.Contains(receipts[i].Lot, await rows.Nth(i).InnerTextAsync());
            Assert.Equal(receipts[i].Iqc, await rows.Nth(i).GetAttributeAsync("data-iqc"));
        }
        Assert.Contains("어긋난 것이 없었습니다", await page.InnerTextAsync("[data-testid=wh-answer-recon]")); // the 8-hour reconciliations ran and found nothing
        Assert.True(await page.Locator("[data-testid=wh-runs] tbody tr").CountAsync() >= 3);
        Assert.Contains("창고 칸", await page.InnerTextAsync("[data-testid=wh-finished]"));

        // a word with its one-line explanation
        await page.Locator("[data-term=cover]").First.HoverAsync();
        await page.WaitForSelectorAsync("[data-slot=tooltip-content]", Wait);
        Assert.Contains("유효기간이 남은 재료", await page.InnerTextAsync("[data-slot=tooltip-content]"));
        await page.Mouse.MoveAsync(5, 400);
        await page.Keyboard.PressAsync("Escape");
        await page.WaitForSelectorAsync("[data-slot=tooltip-content]", new() { State = WaitForSelectorState.Detached, Timeout = 5000 });

        if (Environment.GetEnvironmentVariable("PL_SHOT_DIR") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            await page.SetViewportSizeAsync(1440, 900);
            await page.WaitForTimeoutAsync(600);
            await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(dir, "warehouse-page.png"), FullPage = true });
        }

        // run one material down: the overview raises material_low, and its row leads to this page
        await using (var c = await db.OpenAsync())
        {
            await c.ExecuteAsync("""
                UPDATE inv.inventory_units SET closed_at = 1, close_reason = 'adjusted'
                WHERE unit_kind = 'raw' AND closed_at IS NULL AND stock_status IN ('available', 'quality') AND material_id = (SELECT material_id FROM mdm.materials WHERE material_code = 'PVDF')
                  AND inv_unit_id <> (SELECT min(i.inv_unit_id) FROM inv.inventory_units i WHERE i.unit_kind = 'raw' AND i.closed_at IS NULL AND i.stock_status = 'available'
                                      AND i.material_id = (SELECT material_id FROM mdm.materials WHERE material_code = 'PVDF'))
                """);
        }
        await page.GotoAsync(web.Url + "/");
        var alert = page.Locator("[data-testid=alert-row][data-kind=material_low]");
        await page.WaitForSelectorAsync("[data-testid=alert-row][data-kind=material_low]", Wait);
        Assert.Contains("바인더(PVDF) 재고 부족", await alert.First.InnerTextAsync());
        Assert.Contains("일치 남음", await alert.First.InnerTextAsync());
        await alert.First.Locator("button").First.ClickAsync();
        await page.WaitForSelectorAsync("[data-testid=wh-answer]", Wait);
        Assert.EndsWith("/warehouse", page.Url);
        Assert.Contains("가장 적은 바인더(PVDF)도", await page.InnerTextAsync("[data-testid=wh-answer-materials]"));
        Assert.Contains("3일치 아래입니다", await page.InnerTextAsync("[data-testid=wh-answer-materials]"));
    }
}
