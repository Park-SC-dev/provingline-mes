using System.Text.RegularExpressions;
using Db.Tests;

namespace Sim.Tests;

/// <summary>
/// checkpoint.md section 1: factory_ts is the only business time. Wall-clock reads, unseeded randomness and values that differ from process to process
/// (Guid.NewGuid, GetHashCode, HashCode: string hashing is randomized per process) are forbidden outside this list, so that a run stays reproducible and a decision never
/// depends on when it happened to run. Comments count as well: a search that reads code the way a person greps is simple and cannot be talked out of a hit.
/// </summary>
public class WallClockSearchTests
{
    static readonly string Repo = Path.GetFullPath(Path.Combine(TestDb.MigrationsDir, "..", ".."));

    /// <summary>The spec's three, and the other spellings of the same thing in C# and in SQL.</summary>
    static readonly Regex Forbidden = new(
        @"DateTime\.(Now|UtcNow|Today)\b|DateTimeOffset\.(Now|UtcNow)\b|Environment\.TickCount|\bStopwatch\b|TimeProvider\.System\b|Random\.Shared\b|\bnew Random\(|" +
        @"\bnow\(\)|\bclock_timestamp\(\)|\bcurrent_timestamp\b|\blocaltimestamp\b|\bstatement_timestamp\(\)|\btransaction_timestamp\(\)|" +
        @"\bGuid\.NewGuid\b|\bGetHashCode\b|\bHashCode\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>File, a piece of the exact line, and why this one is not business time. Every entry must still match: a stale entry fails too.</summary>
    static readonly (string File, string Line, string Reason)[] Allowed =
    [
        ("src/FactorySim/Equipment/EquipmentLedger.cs", "_answeredAt, Stopwatch.GetTimestamp()", "지연 측정용 벽시계입니다. Ack가 PLC 메모리에 닿은 실제 시각입니다"),
        ("src/FactorySim/Equipment/EquipmentLedger.cs", "_requestedAt = Stopwatch.GetTimestamp()", "지연 측정용 벽시계입니다. 요청 비트가 올라간 실제 시각입니다"),
        ("src/FactorySim/Equipment/EquipmentLedger.cs", "Stopwatch.GetElapsedTime(_requestedAt, answered)", "지연 측정용 벽시계입니다. 값은 공장 시각에 섞지 않고 원장의 답 시간 칸에만 씁니다"),
        ("src/FactorySim/Equipment/FactoryClock.cs", "_time = time ?? TimeProvider.System", "라이브 모드의 실제 시간입니다. 배속과 제한 시간의 기준이고 잠금 모드는 이 시계를 쓰지 않습니다"),
        ("src/FactorySim/Opc/PlcNodeManager.cs", "Timestamp = DateTime.UtcNow", "OPC UA 값의 표준 전송 시각입니다. 업무 값이 아니고 잠금 모드에는 없습니다"),
        ("src/FactorySim/Opc/PlcNodeManager.cs", "var now = DateTime.UtcNow", "OPC UA 값의 표준 전송 시각입니다. 업무 값이 아니고 잠금 모드에는 없습니다"),
        ("src/Eap.Gateway/HandshakeWorker.cs", "long _lastBeat = Environment.TickCount64", "호스트 생존 신호의 1초 간격입니다. 제한 시간과 같이 실제 시간입니다"),
        ("src/Eap.Gateway/HandshakeWorker.cs", "if (Environment.TickCount64 - _lastBeat < HeartbeatMs)", "호스트 생존 신호의 1초 간격입니다. 제한 시간과 같이 실제 시간입니다"),
        ("src/Eap.Gateway/HandshakeWorker.cs", "_lastBeat = Environment.TickCount64;", "호스트 생존 신호의 1초 간격입니다. 제한 시간과 같이 실제 시간입니다"),
        ("src/Plant.Mes/Transactions/TxnRetry.cs", "Task.Delay(Random.Shared.Next(15, 45)", "재시도 대기를 흩뜨립니다. 기다리는 길이만 바뀌고 판정과 거래 내용에는 들어가지 않습니다"),
        ("src/Plant.Migrator/MigrationRunner.cs", "applied_wall timestamptz NOT NULL DEFAULT clock_timestamp()", "마이그레이션을 적용한 실제 시각입니다. 공장 사건이 아닙니다"),
        ("src/Plant.Checkpoint/PgServer.cs", "var started = Stopwatch.GetTimestamp()", "복제 시간 측정용 벽시계입니다. 값은 출력과 측정 기록에만 갑니다"),
        ("src/Plant.Checkpoint/PgServer.cs", "return Stopwatch.GetElapsedTime(started)", "복제 시간 측정용 벽시계입니다. 값은 출력과 측정 기록에만 갑니다"),
        ("src/Plant.Checkpoint/Program.cs", "$\"vgf-ckpt-{Guid.NewGuid():N}.jsonl\"", "잠금 모드가 잠깐 쓰는 원장 파일의 이름입니다. 사건 줄과 판단에 들어가지 않습니다"),
        ("src/Plant.Checkpoint/Program.cs", "$\"vgf-busy-{Guid.NewGuid():N}.jsonl\"", "busy 명령이 잠깐 쓰는 원장 파일의 이름입니다. 사건 줄과 판단에 들어가지 않습니다"),
        ("src/Plant.Checkpoint/Program.cs", "var started = System.Diagnostics.Stopwatch.GetTimestamp();", "busy 명령의 실제 소요 시간 측정입니다. 콘솔 출력에만 갑니다"),
        ("src/Plant.Checkpoint/Program.cs", "System.Diagnostics.Stopwatch.GetElapsedTime(started)", "busy 명령의 실제 소요 시간 측정입니다. 콘솔 출력에만 갑니다"),
        ("src/Plant.Api/PlantApi.cs", "services.TryAddSingleton(TimeProvider.System)", "API의 유일한 실제 시계입니다. 주기 타이머와 화면의 받은 시각 표시에만 쓰고 공장 판단은 factory_ts 만 씁니다"),
        ("db/migrations/0001_foundation.sql", "committed_wall  timestamptz NOT NULL DEFAULT clock_timestamp()", "장부의 커밋 실제 시각입니다. 감사용이고 해시와 판단에 들어가지 않습니다"),
        ("db/migrations/0001_foundation.sql", "placed_wall     timestamptz NOT NULL DEFAULT clock_timestamp()", "Hold를 건 실제 시각입니다. 감사용이고 해시와 판단에 들어가지 않습니다"),
        ("db/migrations/0003_wip_equipment_logistics.sql", "committed_wall timestamptz NOT NULL DEFAULT clock_timestamp()", "Track-in 판단을 기록한 실제 시각입니다. 감사용이고 판단은 factory_at 만 씁니다"),
        ("src/OnCall/Program.cs", "builder.Services.AddSingleton(TimeProvider.System)", "당번 호출 서비스의 실제 시계입니다. 다음 단계로 넘어가는 대기 시간과 근무표 교대를 실제 시각으로 재며 공장 판단과 거래에는 들어가지 않습니다"),
        ("src/OnCall/Providers/ProviderKeys.cs", "Guid.NewGuid().ToString(\"N\") + \".tmp\"", "웹에서 등록한 키를 저장할 때 잠깐 쓰는 임시 파일 이름입니다. 공장 판단과 거래에 들어가지 않습니다"),
        ("src/OnCall/Calls/CallService.cs", "var clock = Stopwatch.StartNew();", "AI 한 턴의 응답 시간 측정용 벽시계입니다. 통화 기록의 지연 칸에만 가고 판단에 들어가지 않습니다"),
        ("src/OnCall/Escalation/PageStore.cs", "never taken from the database's now()", "시계를 DB에서 가져오지 않는다는 설명 주석이고 코드가 아닙니다"),
        ("db/migrations/0007_oncall.sql", "started_wall   timestamptz NOT NULL DEFAULT now()", "호출이 만들어진 실제 시각입니다. 감사용이고 공장 판단에 들어가지 않습니다"),
        ("db/migrations/0007_oncall.sql", "event_wall timestamptz NOT NULL DEFAULT now()", "호출 사건이 일어난 실제 시각입니다. 감사용이고 공장 판단에 들어가지 않습니다"),
        ("db/migrations/0007_oncall.sql", "started_wall timestamptz NOT NULL DEFAULT now()", "통화를 건 실제 시각입니다. 감사용이고 공장 판단에 들어가지 않습니다"),
        ("db/migrations/0004_invariants_and_views.sql", "checked_wall timestamptz NOT NULL DEFAULT clock_timestamp()", "불변식 점검을 돌린 실제 시각입니다. 화면의 최근 결과 선택용이고 공장 판단에 들어가지 않습니다"),
        ("db/migrations/0004_invariants_and_views.sql", "v_t := clock_timestamp();", "불변식 점검 하나의 소요 시간을 재는 시작점입니다. 제한 시간 판정은 점검 자체의 시간이지 공장 시각이 아닙니다"),
        ("db/migrations/0004_invariants_and_views.sql", "extract(epoch FROM clock_timestamp() - v_t)", "불변식 점검 하나의 소요 시간입니다. elapsed_ms 칸과 검사 못 함 판정에만 쓰고 공장 시각에 섞지 않습니다"),
    ];

    static IEnumerable<string> Files() =>
        new[] { "src", "db" }.SelectMany(root => Directory.EnumerateFiles(Path.Combine(Repo, root), "*", SearchOption.AllDirectories))
            .Where(f => Path.GetExtension(f) is ".cs" or ".razor" or ".sql")
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"));

    static IEnumerable<(string File, string Line)> Hits(IEnumerable<string> files) =>
        files.SelectMany(f => File.ReadLines(f).Where(l => Forbidden.IsMatch(l)).Select(l => (Path.GetRelativePath(Repo, f).Replace(Path.DirectorySeparatorChar, '/'), l)));

    static bool IsAllowed((string File, string Line) hit) => Allowed.Any(a => a.File == hit.File && hit.Line.Contains(a.Line, StringComparison.Ordinal));

    [Fact]
    public void Nothing_outside_the_list_reads_the_wall_clock()
    {
        var found = Hits(Files()).Where(h => !IsAllowed(h)).Select(h => $"{h.File}: {h.Line.Trim()}").ToList();
        Assert.True(found.Count == 0, "벽시계나 시드 없는 난수를 업무 코드에서 찾았습니다. factory_ts 를 쓰거나, 정말 업무가 아니면 사유와 함께 목록에 넣으세요:\n" + string.Join("\n", found));
    }

    [Fact]
    public void Every_entry_on_the_list_still_matches_a_line()
    {
        var hits = Hits(Files()).ToList();
        var stale = Allowed.Where(a => !hits.Any(h => h.File == a.File && h.Line.Contains(a.Line, StringComparison.Ordinal))).Select(a => $"{a.File}: {a.Line}").ToList();
        Assert.True(stale.Count == 0, "지워도 되는 항목입니다:\n" + string.Join("\n", stale));
    }

    [Fact]
    public void Every_entry_says_why()
    {
        Assert.All(Allowed, a => Assert.True(a.Reason.Length >= 14, a.Line));
    }

    [Fact]
    public void Kernel_and_lockstep_have_no_entry_at_all()
    {
        Assert.DoesNotContain(Allowed, a => a.File.StartsWith("src/FactorySim/Kernel/") || a.File.StartsWith("src/FactorySim/Lockstep/"));
    }

    [Theory]
    [InlineData("var t = DateTime.Now;")]
    [InlineData("var t = DateTime.UtcNow;")]
    [InlineData("var t = DateTimeOffset.UtcNow;")]
    [InlineData("var t = DateTimeOffset.Now;")]
    [InlineData("var t = Environment.TickCount64;")]
    [InlineData("var t = Stopwatch.GetTimestamp();")]
    [InlineData("var t = TimeProvider.System;")]
    [InlineData("var r = Random.Shared.Next();")]
    [InlineData("var r = new Random();")]
    [InlineData("INSERT INTO a VALUES (now());")]
    [InlineData("UPDATE a SET b = NOW()")]
    [InlineData("DEFAULT clock_timestamp()")]
    [InlineData("SELECT CURRENT_TIMESTAMP")]
    [InlineData("var id = Guid.NewGuid();")]
    [InlineData("var h = name.GetHashCode();")]
    [InlineData("var h = HashCode.Combine(a, b);")]
    public void The_search_finds_each_form_in_a_planted_line(string line)
    {
        var planted = Path.Combine(Path.GetTempPath(), "vgf-planted-" + Guid.NewGuid().ToString("N") + ".cs");
        File.WriteAllLines(planted, ["// nothing here", line]);
        try { Assert.Single(Hits([planted])); }
        finally { File.Delete(planted); }
    }

    [Theory]
    [InlineData("var knownow = 1;")]
    [InlineData("long factoryNow = 0; _factoryNow += x;")]
    [InlineData("machine.FactoryNow + factory")]
    public void The_search_leaves_ordinary_names_alone(string line) => Assert.DoesNotMatch(Forbidden, line);
}
