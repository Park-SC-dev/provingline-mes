using System.Globalization;
using System.Text.RegularExpressions;

namespace OnCall.Calls;

/// <summary>
/// The numbers a sentence says in words, as digits: Hungarian ("tíz", "harminchét", "tizenkét percen") and English ("ten", "thirty-seven"),
/// 0 to 100. A translation that writes such a number in digits ("10분") is then grounded by the sentence itself, not by everything the turn read.
/// Suffixes after a Hungarian number are ignored ("tízet", "hárommal"). Over-reading ("egy" is also "a") only adds a number the sentence holds.
/// </summary>
public static class NumberWords
{
    static readonly (string Word, int Value)[] HuTens =
    [
        ("tizen", 10), ("tíz", 10), ("huszon", 20), ("húsz", 20), ("harminc", 30), ("negyven", 40), ("ötven", 50), ("hatvan", 60),
        ("hetven", 70), ("nyolcvan", 80), ("kilencven", 90), ("száz", 100),
    ];
    static readonly (string Word, int Value)[] HuUnits =
    [
        ("nulla", 0), ("egy", 1), ("kettő", 2), ("két", 2), ("három", 3), ("négy", 4), ("öt", 5), ("hat", 6), ("hét", 7), ("nyolc", 8), ("kilenc", 9),
    ];
    static readonly Dictionary<string, int> En = new(StringComparer.Ordinal)
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9,
        ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14, ["fifteen"] = 15, ["sixteen"] = 16,
        ["seventeen"] = 17, ["eighteen"] = 18, ["nineteen"] = 19, ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50,
        ["sixty"] = 60, ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90, ["hundred"] = 100,
    };
    static readonly Regex WordRx = new(@"\p{L}+", RegexOptions.Compiled);

    public static IReadOnlyList<string> Digits(string text)
    {
        var found = new List<int>();
        var words = WordRx.Matches(text.ToLowerInvariant()).Select(m => m.Value).ToList();
        for (var i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (En.TryGetValue(w, out var en))
            {
                // "thirty seven" / "thirty-seven": a ten followed by a unit is one number.
                if (en is >= 20 and < 100 && en % 10 == 0 && i + 1 < words.Count && En.TryGetValue(words[i + 1], out var unit) && unit is > 0 and < 10)
                {
                    found.Add(en + unit);
                    i++;
                }
                else found.Add(en);
                continue;
            }
            if (Hungarian(w) is { } hu) found.Add(hu);
        }
        return found.Distinct().Select(n => n.ToString(CultureInfo.InvariantCulture)).ToList();
    }

    /// <summary>A Hungarian number word at the start of w: an optional ten ("harminc", "tizen"), then an optional unit; the rest is a suffix.</summary>
    static int? Hungarian(string w)
    {
        var tens = 0;
        var needsUnit = false; // "tizen", "huszon" only come before a unit
        var rest = w;
        foreach (var (word, v) in HuTens)
            if (rest.StartsWith(word, StringComparison.Ordinal))
            {
                tens = v;
                needsUnit = word is "tizen" or "huszon";
                rest = rest[word.Length..];
                break;
            }
        foreach (var (word, v) in HuUnits)
            if (rest.StartsWith(word, StringComparison.Ordinal)) return tens + v;
        return tens > 0 && !needsUnit ? tens : null;
    }
}
