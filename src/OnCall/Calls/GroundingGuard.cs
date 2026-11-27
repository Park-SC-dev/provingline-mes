using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OnCall.Calls;

/// <summary>The greeting's facts plus every tool result JSON of this turn: everything the AI may state.</summary>
public sealed record Evidence(IReadOnlyList<string> Texts);

/// <summary>Passed when every number and code in the answer is also in the evidence; Ungrounded lists the ones that are not.</summary>
public sealed record GuardResult(bool Passed, IReadOnlyList<string> Ungrounded);

/// <summary>
/// Spec 6.3 / D1: the spoken answer may contain only numbers and equipment/lot codes that this turn's MES results contain. Pure code, no I/O.
/// Numbers are digits only (D6: number words are a known, accepted gap). Digits inside a code belong to the code, not to the free numbers.
/// </summary>
public static class GroundingGuard
{
    // Lookarounds instead of \b: .NET counts Korean particles ("COAT-A1은") as word characters, so \b would fail after the code.
    static readonly Regex CodeRx = new(@"(?<![A-Za-z0-9])[A-Z]{2,}[A-Z0-9]*-[A-Z0-9-]+(?![A-Za-z0-9])", RegexOptions.Compiled);
    static readonly Regex NumberRx = new(@"\d+(?:[.,:]\d+)*", RegexOptions.Compiled);

    public static GuardResult Check(string answer, Evidence evidence)
    {
        var allowedNumbers = new HashSet<string>(StringComparer.Ordinal);
        var allowedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in evidence.Texts)
        {
            foreach (var code in Codes(text)) allowedCodes.Add(code);
            foreach (var n in NumberRx.Matches(CodeRx.Replace(text, " ")).Select(m => m.Value)) AddExpanded(allowedNumbers, n);
            AddSecondsFields(allowedNumbers, text);
        }

        var ungrounded = new List<string>();
        foreach (var code in Codes(answer))
            if (!allowedCodes.Contains(code) && !ungrounded.Contains(code)) ungrounded.Add(code);

        var withoutCodes = CodeRx.Replace(answer, " ");
        foreach (Match m in NumberRx.Matches(withoutCodes))
        {
            var n = Normalise(m.Value);
            if (!allowedNumbers.Contains(n) && !ungrounded.Contains(n)) ungrounded.Add(n);
        }
        return new GuardResult(ungrounded.Count == 0, ungrounded);
    }

    static IEnumerable<string> Codes(string text) => CodeRx.Matches(text).Select(m => m.Value.TrimEnd('-'));

    /// <summary>Leading zeros off the integer part of each time part ("02:14" = "2:14"), decimal comma as point ("1,5" = "1.5"); decimals keep their fraction exactly ("0.05" stays).</summary>
    static string Normalise(string n) =>
        string.Join(":", n.Replace(',', '.').Split(':').Select(part =>
        {
            var dot = part.IndexOf('.');
            var whole = dot < 0 ? part : part[..dot];
            var rest = dot < 0 ? "" : part[dot..];
            return (whole.TrimStart('0') is { Length: > 0 } t ? t : "0") + rest;
        }));

    static void AddExpanded(HashSet<string> set, string raw)
    {
        set.Add(Normalise(raw));
        if (raw.Contains(':'))
        {
            // 02:14 also as 2, 14 and 2:14 (spoken "2시 14분" yields two separate numbers).
            var parts = raw.Split(':');
            foreach (var p in parts) set.Add(Normalise(p));
            if (parts.Length >= 2) set.Add(Normalise(parts[0] + ":" + parts[1]));
        }
        else if (raw.Contains(',') || raw.Contains('.'))
        {
            set.Add(Normalise(raw.Replace(',', '.')));
        }
    }

    /// <summary>Plant.Api times are factory seconds; the AI speaks minutes and hours, so those are grounded too (minutes within 1 either way, hours too).</summary>
    static void AddSecondsFields(HashSet<string> set, string text)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); } catch (JsonException) { return; }
        using (doc) Walk(doc.RootElement);

        void Walk(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var p in e.EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.Number && IsSecondsName(p.Name) && p.Value.TryGetDouble(out var s) && s >= 0)
                        {
                            var minutes = (long)Math.Floor(s / 60);
                            for (var m = Math.Max(0, minutes - 1); m <= minutes + 1; m++) set.Add(m.ToString(CultureInfo.InvariantCulture));
                            var hours = (long)Math.Floor(s / 3600);
                            for (var h = Math.Max(0, hours - 1); h <= hours + 1; h++) set.Add(h.ToString(CultureInfo.InvariantCulture));
                        }
                        else Walk(p.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var i in e.EnumerateArray()) Walk(i);
                    break;
            }
        }
    }

    static bool IsSecondsName(string name) =>
        name.EndsWith("Seconds", StringComparison.OrdinalIgnoreCase) || name.Equals("elapsed", StringComparison.OrdinalIgnoreCase);
}
