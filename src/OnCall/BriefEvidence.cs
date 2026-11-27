using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using ProvingLine.Contracts;

namespace OnCall;

/// <summary>
/// The MES records Gemini is given, written the way a person reads them: Korean names instead of field names, numbers rounded to what the instrument means,
/// factory time as "공장 N일차 HH:MM". Every topic (quality, cause, handover, the recorded call) builds its evidence with these, so a later topic reads the same.
/// The numbers are still MES's: rounding is the only change, and the screen shows the same rounded values.
/// </summary>
public static class BriefEvidence
{
    /// <summary>Korean stays Korean in the text Gemini reads (the default encoder would write \uXXXX).</summary>
    public static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

    public static string Serialize(object evidence) => JsonSerializer.Serialize(evidence, Json);

    /// <summary>The sentence every system prompt carries: use the given Korean names, times and rounded numbers as they are.</summary>
    public const string Style = "증거의 이름(키)은 한국어로 적혀 있습니다. 답에서도 그 이름을 쓰고 영어 필드 이름은 만들지 마세요. 시각은 증거에 적힌 '공장 N일차 HH:MM' 그대로, 숫자는 적힌 자릿수와 단위 그대로 인용하고 새로 계산하지 마세요.";

    /// <summary>"공장 20일차 15:10".</summary>
    public static string Time(long factorySeconds) => FactoryDay.Format(factorySeconds);

    public static string? Time(long? factorySeconds) => factorySeconds is { } s ? FactoryDay.Format(s) : null;

    /// <summary>A fixed number of decimals (mV to 3, µm to 1): what the reading means, without the float tail (6.149000000000182 → 6.149).</summary>
    public static double? Round(double? v, int decimals) => v is { } x && double.IsFinite(x) ? Math.Round(x, decimals, MidpointRounding.AwayFromZero) : null;

    /// <summary>A measured value of unknown scale to <paramref name="digits"/> significant digits (3.549839 V → 3.5498, 1081.3 g → 1081.3, 0.774 → 0.774).</summary>
    public static double? Significant(double? v, int digits = 5)
    {
        if (v is not { } x || !double.IsFinite(x)) return null;
        if (x == 0) return 0;
        var decimals = Math.Clamp(digits - 1 - (int)Math.Floor(Math.Log10(Math.Abs(x))), 0, 10);
        return Math.Round(x, decimals, MidpointRounding.AwayFromZero);
    }

    /// <summary>"P22 OCV2".</summary>
    public static string Op(string opCode) => OpNames.Label(opCode);

    static readonly Dictionary<string, string> Status = new()
    {
        ["productive"] = "가동", ["standby"] = "대기", ["engineering"] = "엔지니어링", ["scheduled_down"] = "계획 정지", ["unscheduled_down"] = "고장 정지", ["nonscheduled"] = "비가동",
    };

    /// <summary>The equipment state as the screens name it (ops-web EQUIPMENT_STATUS).</summary>
    public static string EquipmentStatus(string s) => Status.TryGetValue(s, out var k) ? k : s;

    static readonly Dictionary<string, string> Alerts = new() { ["equipment_down"] = "설비 정지", ["material_low"] = "자재 부족", ["queue"] = "대기 적체", ["held"] = "Hold" };

    public static string AlertKind(string k) => Alerts.TryGetValue(k, out var a) ? a : k;

    static readonly Dictionary<string, string> Materials = new()
    {
        ["NCM"] = "양극 활물질(NCM)", ["GRAPHITE"] = "음극 활물질(흑연)", ["CB"] = "도전재(CB)", ["PVDF"] = "바인더(PVDF)", ["CMC"] = "음극 바인더(CMC)", ["NMP"] = "용매(NMP)",
        ["AL-FOIL"] = "알루미늄 박", ["CU-FOIL"] = "구리 박", ["SEPARATOR"] = "분리막", ["TAB"] = "탭", ["POUCH-FILM"] = "파우치 필름", ["ELECTROLYTE"] = "전해액",
    };

    /// <summary>The raw material as the warehouse screen names it (ops-web MATERIAL_NAME).</summary>
    public static string Material(string code) => Materials.TryGetValue(code, out var n) ? n : code;

    public static string Pole(string? p) => p switch { "A" => "음극", "C" => "양극", _ => p ?? "" };

    /// <summary>An ordered record that leaves out empty values, so Gemini never reads "null" as a finding.</summary>
    public sealed class Record : Dictionary<string, object?>
    {
        public Record Put(string name, object? value, bool keepEmpty = false)
        {
            if (value is not null || keepEmpty) this[name] = value;
            return this;
        }
    }
}
