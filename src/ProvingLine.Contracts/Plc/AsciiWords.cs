namespace ProvingLine.Contracts.Plc;

/// <summary>Text in PLC words: 2 ASCII bytes per word, first character in the high byte; blank = 0x0000 [가정].</summary>
public static class AsciiWords
{
    public static ushort[] Encode(string text, int wordCount)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (wordCount <= 0) throw new ArgumentOutOfRangeException(nameof(wordCount));
        if (text.Length > wordCount * 2)
            throw new ArgumentException($"text is {text.Length} chars, area holds {wordCount * 2}", nameof(text));
        foreach (var c in text)
            if (c < 0x20 || c > 0x7E) throw new ArgumentException($"non-ASCII or control char 0x{(int)c:X4}", nameof(text));
        var words = new ushort[wordCount];
        for (var i = 0; i < text.Length; i++)
        {
            var shift = i % 2 == 0 ? 8 : 0;
            words[i / 2] |= (ushort)(text[i] << shift);
        }
        return words;
    }

    /// <summary>Reads up to the first 0x00 byte; the rest is blank fill.</summary>
    public static string Decode(ReadOnlySpan<ushort> words)
    {
        Span<char> buf = stackalloc char[words.Length * 2];
        var n = 0;
        foreach (var w in words)
        {
            var hi = (byte)(w >> 8);
            var lo = (byte)(w & 0xFF);
            if (hi == 0) return new string(buf[..n]);
            buf[n++] = (char)hi;
            if (lo == 0) return new string(buf[..n]);
            buf[n++] = (char)lo;
        }
        return new string(buf[..n]);
    }
}
