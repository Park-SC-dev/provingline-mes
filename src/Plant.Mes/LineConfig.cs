using System.Text.Json;
using ProvingLine.Contracts;

namespace Plant.Mes;

/// <summary>
/// What MES takes from config/line1.json (J40), read once: the crane zones (cranes[].serves) and the alarm table (alarms[]: equipment type, code, priority).
/// A serves entry names an equipment (its port or its positions: FILL-1, AGE-PRE, RACK-01, WH-1) or a group of locations without equipment (REST, DOCK-1).
/// A move belongs to a crane only when both its pick and its put location are in that crane's serves (J40).
/// The file sits next to the binaries (Plant.Mes copies it to every output) and in the repository; line1-ci.json has the same cranes and alarms.
/// Also the factory calendar: factoryEpochDate is the date of factory second 0 and shiftStartClock its clock time (J23: second 0 is the start of
/// crew A), so a factory second has a date and a month (MonthOf). Both are [가정]: the factory and its calendar are fictional.
/// </summary>
public sealed class LineConfig
{
    public const string FileName = "line1.json";
    static readonly Lazy<LineConfig> DefaultConfig = new(() => Load(DefaultPath()));

    /// <summary>shiftStartClock when the file has none (J23: factory second 0 is 07:00).</summary>
    public const int DefaultShiftStartClockS = 7 * 3600;

    readonly Dictionary<string, HashSet<string>> _serves;
    readonly Dictionary<string, short> _alarms;

    LineConfig(Dictionary<string, HashSet<string>> serves, Dictionary<string, short> alarms, DateOnly? epoch, int shiftStartClockS) =>
        (_serves, _alarms, FactoryEpochDate, ShiftStartClockS) = (serves, alarms, epoch, shiftStartClockS);

    /// <summary>config factoryEpochDate: the calendar date of factory second 0 [가정]; null when the file has none (then no factory second has a month).</summary>
    public DateOnly? FactoryEpochDate { get; }

    /// <summary>config shiftStartClock as seconds after midnight: the clock time of factory second 0 (07:00 when absent, J23).</summary>
    public int ShiftStartClockS { get; }

    /// <summary>The factory clock at a factory second: factoryEpochDate at shiftStartClock, plus the seconds. Null without factoryEpochDate.</summary>
    public DateTime? ClockAt(long factoryTs) =>
        FactoryEpochDate is { } d ? d.ToDateTime(TimeOnly.MinValue).AddSeconds(ShiftStartClockS + (double)factoryTs) : null;

    /// <summary>"YYYY-MM" of a factory second on the factory clock (ClockAt); null without factoryEpochDate.</summary>
    public string? MonthOf(long factoryTs) => ClockAt(factoryTs)?.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>config/line1.json found beside the binaries or above them; read on first use.</summary>
    public static LineConfig Default => DefaultConfig.Value;

    public IReadOnlyCollection<string> Cranes => _serves.Keys;

    public bool IsCrane(string equipmentCode) => _serves.ContainsKey(equipmentCode);

    /// <summary>The crane's serves entries, or null when the code is not a crane.</summary>
    public IReadOnlyCollection<string>? Serves(string crane) => _serves.TryGetValue(crane, out var s) ? s : null;

    /// <summary>The priority (1..4) of an alarm code for an equipment type (roll, batch, single, long, logistics), or null when the table does not list it.</summary>
    public short? AlarmPriority(string equipmentType, string alarmCode) => _alarms.TryGetValue(equipmentType + "\n" + alarmCode, out var p) ? p : null;

    public static LineConfig Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        var serves = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var crane in root.GetProperty("cranes").EnumerateArray())
            serves[crane.GetProperty("code").GetString()!] = crane.GetProperty("serves").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);
        var alarms = new Dictionary<string, short>(StringComparer.Ordinal);
        foreach (var a in root.GetProperty("alarms").EnumerateArray())
            alarms[a.GetProperty("type").GetString() + "\n" + a.GetProperty("code").GetString()] = a.GetProperty("priority").GetInt16();
        DateOnly? epoch = root.TryGetProperty("factoryEpochDate", out var e)
            ? DateOnly.TryParseExact(e.GetString(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date)
                ? date : throw new InvalidDataException($"factoryEpochDate '{e}' 은 yyyy-MM-dd 형식이어야 합니다(예: 2026-11-07). 파일: {path}")
            : null;
        var shiftStart = root.TryGetProperty("shiftStartClock", out var clock)
            ? TimeOnly.TryParseExact(clock.GetString(), "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t)
                ? (int)t.ToTimeSpan().TotalSeconds : throw new InvalidDataException($"shiftStartClock '{clock}' 은 HH:mm 형식이어야 합니다(예: 07:00). 파일: {path}")
            : DefaultShiftStartClockS;
        return new LineConfig(serves, alarms, epoch, shiftStart);
    }

    /// <summary>config/line1.json beside the running binaries, else the first one found walking up from them (the repository during a build or a test).</summary>
    public static string DefaultPath() =>
        ConfigFiles.Find(FileName) ?? throw new FileNotFoundException($"config/{FileName} 을 찾지 못했습니다. 실행 파일 옆 config 폴더에 두거나 Line:Config 설정으로 경로를 지정하세요.");
}
