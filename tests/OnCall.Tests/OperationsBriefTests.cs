using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using OnCall.Providers;

namespace OnCall.Tests;

public class OperationsBriefTests
{
    sealed class Reader(string json) : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Paths { get; } = [];
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("http://plant.test") };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    static Task<IResult> Brief(string topic, Reader reader, FakeChat chat, string? key = "dummy", string? cell = "CELL-1", string? code = null) =>
        OperationsBrief.GenerateAsync(topic, cell, code, new ProviderKeys(null, key), reader, chat, Options.Create(new OnCallOptions { GeminiModel = "test" }),
            TestContext.Current.CancellationToken);

    const string Compare = """
        {"cell":"CELL-1","opCode":"P22","judgedAt":1696219,"windowFrom":1566619,"windowTo":1728000,"windowHalfSeconds":129600,"checked":20000,"ng":50,
         "minChecked":300,"minNg":5,"minRatio":2,"samePercent":95,
         "factors":[{"rank":1,"kind":"equipment","scope":"P14","label":"P14 예비 충전 설비","value":"RACK-02","lotCode":null,"checked":1700,"ng":12,"restChecked":18300,"restNg":38,
                     "ratio":3.3988,"status":"stands_out","sameAs":["P15 화성 설비 RACK-02"]},
                    {"rank":2,"kind":"material","scope":"POUCH-FILM","label":"파우치 필름 lot","value":"ML-PF-6","lotCode":null,"checked":4000,"ng":20,"restChecked":16000,"restNg":30,
                     "ratio":2.67,"status":"explained","sameAs":[],"explainedBy":["P14 예비 충전 설비 RACK-02"],"without":{"checked":1100,"ng":1}},
                    {"rank":3,"kind":"material","scope":"ELECTROLYTE","label":"전해액 lot","value":"ML-ELE-3","lotCode":null,"checked":120,"ng":1,"restChecked":19880,"restNg":49,
                     "ratio":3.38,"status":"too_few","sameAs":[]}],
         "pairs":[{"equipmentLabel":"P14 예비 충전 설비","equipmentValue":"RACK-02","materialLabel":"노칭 코일(음극)","materialValue":"COIL-A-1",
                   "both":{"checked":400,"ng":3},"equipmentOnly":{"checked":1300,"ng":9},"materialOnly":{"checked":350,"ng":1},"neither":{"checked":17950,"ng":37},"inseparable":false}],
         "summary":"MES_SUMMARY_SENTENCE","asOf":1728000,"sql":"PRIVATE_SQL"}
        """;

    const string Rejects = """
        {"asOf":1728000,"recentSeconds":86400,"total":78,"recent":4,"equipment":38,"soonHours":24,"toolPercent":90,
         "reasons":[{"code":"PM_DUE","labelKo":"정비 시기 지남","count":72,"recent":4},{"code":"TOOL_LIMIT","labelKo":"금형 수명 한도","count":6,"recent":0}],
         "rows":[{"rank":1,"equipment":"SLIT-A1","opCode":"P05","reason":"PM_DUE","reasonKo":"정비 시기 지남","count":2,"recent":1,"lots":2,"firstAt":789210,"lastAt":1647198,
                  "status":"standby","statusSince":1713795,"nextPmDueAt":2505600,"hoursToPm":216.0000000001,"lastPmDoneAt":1654398,"tool":null,"toolStrokes":null,"toolLimit":null,
                  "toolRemaining":null,"toolUsedPercent":null,"cleared":true,"attention":"cleared"},
                 {"rank":2,"equipment":"NOTCH-A1","opCode":"P07","reason":"TOOL_LIMIT","reasonKo":"금형 수명 한도","count":1,"recent":0,"lots":0,"firstAt":741252,"lastAt":741252,
                  "status":"productive","statusSince":1723067,"nextPmDueAt":1900800,"hoursToPm":48,"lastPmDoneAt":1459345,"tool":"DIE-A1-B","toolStrokes":1740000,"toolLimit":2000000,
                  "toolRemaining":260000,"toolUsedPercent":87,"cleared":true,"attention":"cleared"}],
         "summary":"MES_REJECT_SUMMARY","sql":"PRIVATE_SQL"}
        """;

    const string Warehouse = """
        {"asOf":1728000,"planCellsPerHour":340,"nextTruck":{"eta":1810800,"clock":"06:00","dayOffset":1,"materials":12,"lots":23},"truckInfoMissing":false,
         "materials":[{"code":"NCM","uom":"kg","availableLots":22,"availableQty":22000.0,"qualityLots":4,"qualityQty":4000.0,"blockedLots":0,"blockedQty":0,"issuedLots":3,"issuedQty":3000.0,
                       "dailyNeed":3672,"coverDays":7,"nextNotice":{"noticeCode":"ASN-021-NCM","lotCount":3,"qtyPerLot":1000.0,"eta":1810800},"readyDays":5.9},
                      {"code":"CB","uom":"kg","availableLots":8,"availableQty":720.0,"qualityLots":2,"qualityQty":180.0,"blockedLots":0,"blockedQty":0,"issuedLots":1,"issuedQty":90.0,
                       "dailyNeed":122.39999999999999,"coverDays":7.3,"nextNotice":{"noticeCode":"ASN-021-CB","lotCount":1,"qtyPerLot":90.0,"eta":1810800},"readyDays":5.8000000000001}],
         "receipts":[{"lotCode":"ML-CB-9","material":"CB","qty":90,"receivedAt":1724400,"iqc":"pending","inspectedAt":null},{"lotCode":"ML-NCM-9","material":"NCM","qty":1000,"receivedAt":1638000,"iqc":"pass","inspectedAt":1650000}],
         "finished":{"availableUnits":1,"availableCells":23,"blockedUnits":0,"blockedCells":0,"slotsTotal":100,"slotsUsed":1,"activeAllocations":0,"shipments":[]},
         "reconciliation":{"last":{"runId":7,"at":1699200,"trigger":"timer","checked":321,"diffs":0},"recent":[],"diffs":[],"runs":7}}
        """;

    const string Equipment = """
        {"asOf":1728000,"code":"COAT-A1","opCode":"P03","pole":"A","status":"unscheduled_down","commStatus":"online","since":1725993,"stateSeconds":2007,"stateReason":"DOWN-BRK",
         "currentLot":null,"windowSeconds":259200,"downCount":3,"downSeconds":9207,
         "states":[{"status":"unscheduled_down","reason":"DOWN-BRK","from":1725993,"to":null,"seconds":2007},{"status":"standby","reason":null,"from":1709745,"to":1725993,"seconds":16248}],
         "openAlarms":1,"alarmsInWindow":3,"alarms":[{"code":"TENSION_LOW","labelKo":"장력 낮음","priority":2,"raisedAt":1725993,"ackedAt":null,"clearedAt":null,"withStop":true},
                                                    {"code":"THICKNESS_OOS","labelKo":"두께 규격 밖","priority":2,"raisedAt":1606684,"ackedAt":null,"clearedAt":1610284,"withStop":false}],
         "rejectsInWindow":0,"rejects":[],"activeHolds":0,"holds":[],"nextPmDueAt":2160000,"lastPmDoneAt":1331165,"pmOverdue":false,
         "sameOpEquipment":0,"sameOpAvailable":0,"opWaitingLots":9,"summary":"MES_EQUIPMENT_SUMMARY","sql":"PRIVATE_SQL"}
        """;

    [Theory]
    [InlineData("equipment", Equipment)]
    [InlineData("warehouse", Warehouse)]
    [InlineData("rejects", Rejects)]
    [InlineData("quality", """{"cell":"CELL-1","asOf":42,"measures":[{"opCode":"P22","nameKo":"OCV2","measuredAt":42,"result":"NG","value":3.549839000001,"characteristic":"ocv2_v","uom":"V","lsl":null,"usl":null}],"dies":[],"statements":[{"title":"private","sql":"PRIVATE_SQL"}]}""")]
    [InlineData("handover", """{"asOf":42,"equipmentByStatus":{"productive":2},"alerts":[],"longestWaiting":[]}""")]
    [InlineData("cause", Compare)]
    public async Task Brief_uses_one_bounded_read_only_completion(string topic, string source)
    {
        using var reader = new Reader(source);
        var chat = new FakeChat();
        var result = await Brief(topic, reader, chat, code: "COAT-A1");
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        var request = Assert.Single(chat.TranslationRequests);
        Assert.Empty(request.Tools);
        Assert.Equal(1200, request.MaxOutputTokens);
        var evidence = Assert.Single(request.Messages).Text;
        Assert.Matches(@"공장 \d+일차 \d\d:\d\d", evidence);
        Assert.DoesNotContain("PRIVATE_SQL", evidence);
        Assert.DoesNotContain("asOf", evidence);
        Assert.Contains("새로 계산하지 마세요", request.System);
    }

    /// <summary>Item 1: Korean names, rounded numbers, factory day and clock; no field names or float tails.</summary>
    [Fact]
    public async Task Quality_evidence_is_readable()
    {
        using var reader = new Reader("""
            {"cell":"CELL-1","asOf":1728000,"measures":[{"opCode":"P22","nameKo":"OCV2","measuredAt":1696219,"result":"NG","value":3.54369000001,"characteristic":"ocv2_v","uom":"V","lsl":3.4,"usl":3.7,"labelKo":"OCV2 전압"}],
             "chain":[],"dies":[{"coilCode":"COIL-C-1","pole":"C","equipmentCode":"NOTCH-C2","toolCode":"DIE-C2-B","trackInAt":1,"trackOutAt":2,"sheetsNotched":3,"strokesAfter":270000,"strokeLimit":2000000,"firstArticleBurrUm":5.0361}],
             "tray":{"runId":1,"lotCode":"LOT-T-1","measuredAt":1696219,"judged":23,"medianDropMv":3.2519999999998106,"uslMv":2.4,"fixedRule":false,"thresholdMv":5.651999999999811,"fixedMv":5.4,"minCells":12,
                     "mates":[{"code":"CELL-1","isSelf":true,"ocv1V":3.549839,"ocv2V":3.54369,"dropMv":6.149000000000182,"overMedianMv":2.8970000000003715,"result":"NG","kMvPerDay":0.8780801269337823,"kLimitMvPerDay":0.8071082903609407}]},
             "statements":[]}
            """);
        var chat = new FakeChat();
        await Brief("quality", reader, chat);
        var evidence = Assert.Single(Assert.Single(chat.TranslationRequests).Messages).Text!;
        foreach (var expected in new[] { "\"이 셀 강하(mV)\":6.149", "\"NG 한계(mV)\":5.652", "\"트레이 중앙 강하(mV)\":3.252", "\"이 셀 K(mV/일)\":0.878", "공장 20일차 15:10", "공장 21일차 00:00", "P22 OCV2", "OCV2 전압", "\"값\":3.5437", "양극" })
            Assert.Contains(expected, evidence);
        foreach (var leaked in new[] { "0000000", "DropMv", "KMvPerDay", "ThresholdMv", "operationResults", "1728000", "measuredAt" })
            Assert.DoesNotContain(leaked, evidence);
    }

    /// <summary>The cause topic reads the compare endpoint and passes its counts, rule and verdicts in Korean; the statement text never goes to Gemini.</summary>
    [Fact]
    public async Task Cause_sends_the_mes_ranking_with_its_rule()
    {
        using var reader = new Reader(Compare);
        var chat = new FakeChat();
        var result = await Brief("cause", reader, chat, cell: "CELL-00053114");
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal("/api/v1/ops/trace/compare?cell=CELL-00053114", Assert.Single(reader.Paths));
        var request = Assert.Single(chat.TranslationRequests);
        var evidence = Assert.Single(request.Messages).Text!;
        foreach (var expected in new[] { "MES_SUMMARY_SENTENCE", "\"판단\":\"눈에 띔\"", "\"판단\":\"표본 부족\"", "\"몇 배\":3.4", "\"NG 비율(%)\":0.71", "P15 화성 설비 RACK-02", "셀 400개 중 NG 3개", "표본 부족", "구분 불가", "NG 판정 앞뒤 36시간", "\"판단별 후보 수\":{\"눈에 띔\":1,\"앞 후보와 겹침\":1,\"차이 작음\":0,\"표본 부족\":1}",
                     "먼저 P14 예비 충전 설비 RACK-02의 기록을 여세요. 이것을 거친 셀 1,700개 중 NG가 12개로", "P15 화성 설비 RACK-02도 거의 같은 셀들을 거쳐",
                     "처음에 함께 높아 보인 후보 1개는 같은 시기에 쓰였을 뿐입니다. 예를 들어 파우치 필름 lot ML-PF-6는 P14 예비 충전 설비 RACK-02을(를) 거친 셀을 빼면 셀 1,100개 중 NG 1개로" })
            Assert.Contains(expected, evidence);
        Assert.DoesNotContain("PRIVATE_SQL", evidence);
        Assert.Contains("읽는 순서", request.System);
        Assert.Contains("원인을 확정하지 마세요", request.System);
        Assert.Contains("보류·정지·폐기", request.System);
    }

    /// <summary>Item 3: the refusals go as MES counted them, with the verdict rule in words and the nearest PM and most worn die picked by the code.</summary>
    [Fact]
    public async Task Rejects_send_the_mes_counts_and_rule()
    {
        using var reader = new Reader(Rejects);
        var chat = new FakeChat();
        var result = await Brief("rejects", reader, chat, cell: null);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal("/api/v1/ops/rejects", Assert.Single(reader.Paths));
        var request = Assert.Single(chat.TranslationRequests);
        var evidence = Assert.Single(request.Messages).Text!;
        foreach (var expected in new[] { "MES_REJECT_SUMMARY", "\"거부 전체\":78", "\"최근 24시간 거부\":4", "\"판단별 줄 수\":{\"지금 막힘\":0,\"곧 다시\":0,\"해소됨\":2}",
                     "\"사유\":\"정비 시기 지남\"", "\"다음 정비까지(시간)\":216", "공장 20일차 01:33", "\"남은 타수\":260000", "\"설비\":\"NOTCH-A1\",\"다음 정비 예정\":\"공장 23일차 00:00\",\"남은 시간\":\"48시간\"", "\"한도 대비 사용률\":\"87%\"", "P07 노칭", "대기" })
            Assert.Contains(expected, evidence);
        foreach (var leaked in new[] { "PRIVATE_SQL", "0000000", "hoursToPm", "PM_DUE", "attention", "1728000", "\\u0027" })
            Assert.DoesNotContain(leaked, evidence);
        Assert.Contains("막혀 있는 설비는 없다", request.System);
        Assert.Contains("앞당기거나 설비를 세우라고 권하지 마세요", request.System);
    }

    /// <summary>Item 4: days of cover as Plant.Api computed them, lowest first, with the lowest material and the under-3/under-5 counts picked by the code.</summary>
    [Fact]
    public async Task Warehouse_sends_cover_days_truck_and_checks()
    {
        using var reader = new Reader(Warehouse);
        var chat = new FakeChat();
        var result = await Brief("warehouse", reader, chat, cell: null);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal("/api/v1/warehouse/summary", Assert.Single(reader.Paths));
        var request = Assert.Single(chat.TranslationRequests);
        var evidence = Assert.Single(request.Messages).Text!;
        foreach (var expected in new[] { "\"가장 적은 자재\":{\"자재\":\"도전재(CB)\",\"즉시 투입 가능\":\"5.8일치\"}", "\"3일 아래 자재 수\":0", "\"5일 아래 자재 수\":0", "\"도착까지(시간)\":23",
                     "\"하루 필요량\":122.4", "시간당 셀 340개", "\"검사 대기\":1", "\"어긋난 수\":0", "공장 21일차 23:00", "양극 활물질(NCM)" })
            Assert.Contains(expected, evidence);
        Assert.True(evidence.IndexOf("도전재(CB)\",\"코드", StringComparison.Ordinal) < evidence.IndexOf("양극 활물질(NCM)\",\"코드", StringComparison.Ordinal), "lowest cover first");
        foreach (var leaked in new[] { "0000000", "99999", "readyDays", "1810800", "\\u0027" })
            Assert.DoesNotContain(leaked, evidence);
        Assert.Contains("부족 경보(3일 아래)에 걸린 자재는 없다", request.System);
        Assert.Contains("발주나 입고 일정을 바꾸라고 권하거나", request.System);
    }

    /// <summary>Item 5: one machine's records with durations in words; the alarm raised with the stop is marked by MES, not guessed.</summary>
    [Fact]
    public async Task Equipment_sends_state_history_alarms_and_counts()
    {
        using var reader = new Reader(Equipment);
        var chat = new FakeChat();
        var result = await Brief("equipment", reader, chat, cell: null, code: "COAT-A1");
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal("/api/v1/floor/equipment/COAT-A1/check", Assert.Single(reader.Paths));
        var request = Assert.Single(chat.TranslationRequests);
        var evidence = Assert.Single(request.Messages).Text!;
        foreach (var expected in new[] { "MES_EQUIPMENT_SUMMARY", "\"지금 상태\":\"고장 정지\"", "\"지금 상태 지속\":\"33분\"", "\"최근 72시간 고장 정지 시작 횟수\":3",
                     "\"최근 72시간 고장 정지 시간 합계\":\"2시간 33분\"", "\"지금 상태와 함께 올라옴\":\"예\"", "\"해제 시각\":\"아직 열림\"", "장력 낮음", "\"최근 72시간 Track-in 거부 수\":0",
                     "\"이 설비와 그 lot에 걸린 Hold 수\":0", "\"다음 정비까지\":\"5일\"", "\"같은 공정·같은 극의 다른 설비 수\":0", "\"극\":\"음극\"", "\"끝\":\"지금\"", "P03 코팅·건조" })
            Assert.Contains(expected, evidence);
        foreach (var leaked in new[] { "PRIVATE_SQL", "unscheduled_down", "withStop", "1728000", "DOWN-BRK", "\\u0027" })
            Assert.DoesNotContain(leaked, evidence);
        Assert.Contains("Hold를 걸고 풀라고 권하지 마세요", request.System);
        Assert.Contains("모두 0이면 그렇다고 분명히", request.System);

        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await Brief("equipment", reader, chat, cell: null, code: null)).StatusCode);
        Assert.Single(chat.TranslationRequests);
    }

    [Theory]
    [InlineData("quality")]
    [InlineData("cause")]
    [InlineData("handover")]
    [InlineData("rejects")]
    [InlineData("warehouse")]
    [InlineData("equipment")]
    public async Task Without_a_key_nothing_is_read_or_sent(string topic)
    {
        using var reader = new Reader(Compare);
        var chat = new FakeChat();
        var result = await Brief(topic, reader, chat, key: null, code: "COAT-A1");
        Assert.Equal(503, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Empty(reader.Paths);
        Assert.Empty(chat.TranslationRequests);
    }

    [Fact]
    public async Task Cause_for_a_cell_without_ng_does_not_call_gemini()
    {
        using var reader = new Reader("""{"cell":"CELL-1","opCode":null,"windowHalfSeconds":129600,"checked":0,"ng":0,"minChecked":300,"minNg":5,"minRatio":2,"samePercent":95,"factors":[],"pairs":[],"summary":"x","asOf":5,"sql":""}""");
        var chat = new FakeChat();
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await Brief("cause", reader, chat)).StatusCode);
        Assert.Empty(chat.TranslationRequests);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await Brief("cause", reader, chat, cell: null)).StatusCode);
    }
}
