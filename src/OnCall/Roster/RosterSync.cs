using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using OnCall.Escalation;

namespace OnCall.Roster;

/// <summary>
/// Reads the roster export of the (assumed) external rostering system every OnCall:RosterSyncSeconds and upserts oncall.roster_shifts by
/// (person_id, start_wall), then records the sync in oncall.roster_sync (spec D10). The file is scripts/oncall-roster.py's format:
/// { "source", "generatedWall", "shifts": [ { "personId", "kind", "start", "end", "ref" } ] }. Times without an offset are the host's local
/// time (TimeProvider.LocalTimeZone); everything is stored in UTC. A missing or bad file is logged and the last roster stays.
/// </summary>
public sealed class RosterSync(PageStore store, TimeProvider time, IOptions<OnCallOptions> options, ILogger<RosterSync> log) : BackgroundService
{
    static readonly string[] Kinds = ["day", "night"];
    static readonly string[] LocalFormats = ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm"];

    /// <summary>
    /// Wait after a failed sync. ./demo start runs the services before it migrates, so the very first pass can meet a database without the
    /// oncall tables; it then retries soon instead of leaving the duty board empty for a whole RosterSyncSeconds.
    /// </summary>
    public const int RetrySeconds = 15;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var period = TimeSpan.FromSeconds(options.Value.RosterSyncSeconds);
        var retry = TimeSpan.FromSeconds(Math.Min(RetrySeconds, options.Value.RosterSyncSeconds));
        while (!ct.IsCancellationRequested)
        {
            bool ok;
            try { ok = await SyncOnceAsync(ct); }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("근무표 동기화 한 차례를 건너뜁니다. 지난 근무표를 그대로 쓰고 {Retry}초 뒤 다시 시도합니다({Error}).", (int)retry.TotalSeconds, e.GetType().Name);
                ok = false;
            }
            try { await Task.Delay(ok ? period : retry, time, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One read of the roster file. False, with a Korean warning, when the file is missing or bad; the roster in the database is then unchanged.</summary>
    public async Task<bool> SyncOnceAsync(CancellationToken ct)
    {
        var configured = options.Value.RosterFile;
        if (Locate(configured) is not { } path)
        {
            log.LogWarning("근무표 파일 {File}을(를) 찾지 못해 지난 근무표를 그대로 씁니다.", configured);
            return false;
        }
        IReadOnlyList<(RosterShift Shift, string Ref)> parsed;
        try
        {
            parsed = ParseWithRefs(await File.ReadAllTextAsync(path, ct), time.LocalTimeZone);
        }
        catch (Exception e) when (e is IOException or JsonException or FormatException or InvalidDataException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            log.LogWarning("근무표 파일 {File}을(를) 읽지 못해 지난 근무표를 그대로 씁니다({Error}).", path, e.GetType().Name);
            return false;
        }
        try
        {
            await store.UpsertRosterAsync(parsed.Select(x => x.Shift).ToList(), parsed.Select(x => x.Ref).ToList(), path, time.GetUtcNow(), ct);
        }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.CheckViolation)
        {
            log.LogWarning("근무표 파일 {File}에 명단에 없는 사람이나 맞지 않는 근무가 있어 지난 근무표를 그대로 씁니다({Constraint}).", path, e.ConstraintName);
            return false;
        }
        log.LogInformation("근무표 {Count}건을 맞췄습니다({File}).", parsed.Count, path);
        return true;
    }

    /// <summary>The shifts of a roster file. A bad file throws (JsonException, FormatException, InvalidDataException, KeyNotFoundException, InvalidOperationException, ArgumentException).</summary>
    public static IReadOnlyList<RosterShift> Parse(string json, TimeZoneInfo local) => ParseWithRefs(json, local).Select(x => x.Shift).ToList();

    static List<(RosterShift Shift, string Ref)> ParseWithRefs(string json, TimeZoneInfo local)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("shifts", out var shifts) || shifts.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("shifts 배열이 없습니다.");
        var result = new List<(RosterShift, string)>();
        foreach (var s in shifts.EnumerateArray())
        {
            var personId = s.GetProperty("personId").GetInt16();
            var kind = s.GetProperty("kind").GetString() ?? "";
            if (!Kinds.Contains(kind)) throw new InvalidDataException($"근무 종류 {kind}는 day 또는 night 여야 합니다.");
            var start = Wall(s.GetProperty("start").GetString(), local);
            var end = Wall(s.GetProperty("end").GetString(), local);
            if (end <= start) throw new InvalidDataException("근무 끝이 시작보다 빠릅니다.");
            var reference = s.TryGetProperty("ref", out var r) ? r.GetString() ?? "" : "";
            result.Add((new RosterShift(personId, kind, start, end), reference));
        }
        return result;
    }

    /// <summary>A roster time: with an offset as written, without one in the host's local time zone.</summary>
    static DateTimeOffset Wall(string? text, TimeZoneInfo local)
    {
        if (text is null) throw new FormatException("근무 시각이 비었습니다.");
        if (DateTime.TryParseExact(text, LocalFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var naive))
            return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(naive, local), TimeSpan.Zero);
        return DateTimeOffset.Parse(text, CultureInfo.InvariantCulture).ToUniversalTime();
    }

    /// <summary>An absolute path as is; a relative one beside the binaries, else the first match walking up from them (the repository in a build).</summary>
    static string? Locate(string configured)
    {
        if (Path.IsPathRooted(configured)) return File.Exists(configured) ? configured : null;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, configured);
            if (File.Exists(p)) return p;
        }
        return null;
    }
}
