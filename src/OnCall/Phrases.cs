using System.Globalization;

namespace OnCall;

/// <summary>
/// Every fixed sentence OnCall says or sends, in the three call languages (ko, en, hu). Numbers are always digits, so the grounding check can compare them.
/// The call phrases are spoken without the LLM; the messenger text goes to the inbox (and Slack when set).
/// </summary>
public static class Phrases
{
    sealed record Book(
        string Greeting,      // {0} equipment, {1} stop kind, {2} how long ago it stopped (see Units)
        string Breakdown,
        string NotInMes,
        string FieldDecision,
        string LlmDown,
        string SayAgain,
        string Resolved,
        string Goodbye,
        string MessengerText, // {0} equipment, {1} operation, {2} how long ago it stopped (see Units)
        string[] Units);      // minute, minutes, hour, hours, day, days: "{0}" is the number

    static readonly IReadOnlyDictionary<string, Book> Books = new Dictionary<string, Book>(StringComparer.Ordinal)
    {
        ["ko"] = new(
            Greeting: "ProvingLine MES입니다. {0} 설비가 멈춘 지 {2} 됐습니다. 정지 사유는 {1}입니다. 확인 부탁드립니다.",
            Breakdown: "고장",
            NotInMes: "MES에서 확인할 수 없는 내용입니다.",
            FieldDecision: "현장에서 판단해 주세요.",
            LlmDown: "지금 확인이 어렵습니다. 메신저로 내용을 보내 드리겠습니다.",
            SayAgain: "다시 말씀해 주세요.",
            Resolved: "설비가 다시 가동되어 호출을 마칩니다.",
            Goodbye: "통화를 마칩니다. 감사합니다.",
            MessengerText: "[ProvingLine MES] {0} 설비가 고장으로 멈췄습니다. 공정 {1}, 멈춘 지 {2}입니다. 확인해 주세요.",
            Units: ["{0}분", "{0}분", "{0}시간", "{0}시간", "{0}일", "{0}일"]),
        ["en"] = new(
            Greeting: "This is ProvingLine MES. Equipment {0} stopped {2} ago. The reason is {1}. Please check it.",
            Breakdown: "a breakdown",
            NotInMes: "I cannot confirm that in the MES.",
            FieldDecision: "Please decide on site.",
            LlmDown: "I cannot check that right now. I will send the details by messenger.",
            SayAgain: "Please say that again.",
            Resolved: "The equipment is running again, so I am ending this call.",
            Goodbye: "I am ending the call now. Thank you.",
            MessengerText: "[ProvingLine MES] Equipment {0} has stopped with a breakdown. Operation {1}, stopped {2} ago. Please acknowledge.",
            Units: ["{0} minute", "{0} minutes", "{0} hour", "{0} hours", "{0} day", "{0} days"]),
        ["hu"] = new(
            Greeting: "Itt a ProvingLine MES. A(z) {0} berendezés {2} állt le. A leállás oka: {1}. Kérem, nézze meg.",
            Breakdown: "meghibásodás",
            NotInMes: "Ezt az MES-ben nem tudom ellenőrizni.",
            FieldDecision: "Kérem, a helyszínen döntsön.",
            LlmDown: "Ezt most nem tudom ellenőrizni. A részleteket üzenetben elküldöm.",
            SayAgain: "Kérem, mondja el újra.",
            Resolved: "A berendezés újra működik, ezért befejezem a hívást.",
            Goodbye: "Befejezem a hívást. Köszönöm.",
            MessengerText: "[ProvingLine MES] A(z) {0} berendezés meghibásodás miatt leállt. Művelet: {1}, {2} áll. Kérem, igazolja vissza.",
            Units: ["{0} perce", "{0} perce", "{0} órája", "{0} órája", "{0} napja", "{0} napja"]),
    };

    /// <summary>The first sentence of a call: which machine, how long ago it stopped (elapsed time in minutes, hours or days, never a clock time, spec D1) and why.</summary>
    public static string Greeting(string lang, string equipmentCode, string kindText, int minutesDown) =>
        Format(lang, Of(lang).Greeting, equipmentCode, kindText, minutesDown);

    /// <summary>The stop kind of an unscheduled stop, for <see cref="Greeting"/>.</summary>
    public static string Breakdown(string lang) => Of(lang).Breakdown;
    public static string NotInMes(string lang) => Of(lang).NotInMes;
    public static string FieldDecision(string lang) => Of(lang).FieldDecision;
    public static string LlmDown(string lang) => Of(lang).LlmDown;
    public static string SayAgain(string lang) => Of(lang).SayAgain;
    public static string Resolved(string lang) => Of(lang).Resolved;
    public static string Goodbye(string lang) => Of(lang).Goodbye;

    /// <summary>The messenger message of a page: the machine, its operation and how long ago it stopped.</summary>
    public static string MessengerText(string lang, string equipmentCode, string opName, int minutesDown) =>
        Format(lang, Of(lang).MessengerText, equipmentCode, opName, minutesDown);

    static string Format(string lang, string template, string a, string b, int minutes) =>
        string.Format(CultureInfo.InvariantCulture, template, a, b, Elapsed(lang, minutes));

    /// <summary>
    /// How long ago, as a person says it: minutes below two hours, whole hours below two days, then whole days ("106일", not "153850분").
    /// Always digits, so the grounding check can still find the number.
    /// </summary>
    static string Elapsed(string lang, int minutes)
    {
        var (n, unit) = minutes < 120 ? (minutes, 0) : minutes < 48 * 60 ? (minutes / 60, 2) : (minutes / (24 * 60), 4);
        return string.Format(CultureInfo.InvariantCulture, Of(lang).Units[unit + (n == 1 ? 0 : 1)], n);
    }

    static Book Of(string lang) =>
        Books.TryGetValue(lang, out var b) ? b : throw new ArgumentOutOfRangeException(nameof(lang), lang, "Phrases know ko, en and hu only.");

    static readonly IReadOnlyDictionary<string, string[]> Fillers = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["ko"] = ["확인해 보겠습니다. 잠시만 기다려 주세요.", "네, 지금 MES에서 찾아볼게요.", "잠시만요, 확인하고 있습니다."],
        ["en"] = ["Let me check. One moment, please.", "Okay, I'll look it up in the MES now.", "Just a moment, I'm checking."],
        ["hu"] = ["Utánanézek. Egy pillanat türelmet kérek.", "Rendben, megnézem az MES-ben.", "Egy pillanat, éppen ellenőrzöm."],
    };

    /// <summary>The number of hold lines per language (1..FillerCount).</summary>
    public const int FillerCount = 3;

    /// <summary>Hold line n (1..3): said while the person waits for the answer, in the call's own voice. Same meaning in every language.</summary>
    public static string Filler(string lang, int n) => (Fillers.TryGetValue(lang, out var f) ? f : Fillers["en"])[n - 1];
}
