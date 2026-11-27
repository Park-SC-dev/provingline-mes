namespace OnCall.Providers;

/// <summary>
/// The two outside keys of a call (spec D9): the environment variable first, then a <c>NAME=value</c> line of the key file under
/// ~/.config. The values are only handed to the provider clients; nothing here logs or prints them.
/// </summary>
public sealed class ProviderKeys
{
    public const string ElevenLabsVariable = "ELEVENLABS_API_KEY";
    public const string GeminiVariable = "GEMINI_API_KEY";

    public string? ElevenLabs { get; }
    string? gemini;
    string? settingsPath;
    public string? Gemini => Volatile.Read(ref gemini);

    public void SaveFirstGeminiKey(string value)
    {
        if (settingsPath is null || Gemini is not null) throw new InvalidOperationException();
        var directory = Path.GetDirectoryName(settingsPath)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var writer = new StreamWriter(new FileStream(temp, options))) writer.WriteLine($"{GeminiVariable}={value}");
            File.Move(temp, settingsPath, overwrite: false);
            Volatile.Write(ref gemini, value);
        }
        finally { File.Delete(temp); }
    }

    /// <summary>True only when both keys exist: speech without the LLM (or the reverse) cannot hold a call.</summary>
    public bool CallsConfigured => ElevenLabs is not null && Gemini is not null;

    public ProviderKeys(string? elevenLabs, string? gemini)
    {
        ElevenLabs = Clean(elevenLabs);
        this.gemini = Clean(gemini);
    }

    /// <summary>Reads both keys. <paramref name="env"/> and <paramref name="home"/> are replaceable so tests never touch the real environment.</summary>
    public static ProviderKeys Load(Func<string, string?>? env = null, string? home = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var setup = Path.Combine(home, ".config", "provingline", "gemini.env");
        return new ProviderKeys(
            Clean(env(ElevenLabsVariable)) ?? FromFile(Path.Combine(home, ".config", "elevenlabs", ".env"), ElevenLabsVariable),
            Clean(env(GeminiVariable)) ?? FromFile(Path.Combine(home, ".config", "gemini", ".env"), GeminiVariable) ?? FromFile(setup, GeminiVariable)) { settingsPath = setup };
    }

    static string? FromFile(string path, string name)
    {
        string[] lines;
        try { lines = File.ReadAllLines(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].TrimStart();
            if (line.StartsWith('#') || !line.StartsWith(name + "=", StringComparison.Ordinal)) continue;
            return Clean(line[(name.Length + 1)..]);
        }
        return null;
    }

    static string? Clean(string? value)
    {
        var v = value?.Trim();
        if (v is { Length: >= 2 } && (v[0] is '"' or '\'') && v[^1] == v[0]) v = v[1..^1].Trim();
        return string.IsNullOrEmpty(v) ? null : v;
    }
}
