using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;

namespace ProvingLine.Contracts;

/// <summary>
/// How every host reads its settings: appsettings.json, then the environment (Section__Key), then the command line. The flat names the scripts have always set
/// (PLANT_API_URL, VGF_HOME, ...) stay valid as aliases of their section keys; docs/configuration.md lists them.
/// </summary>
public static class HostSettings
{
    /// <summary>
    /// Adds appsettings.json beside the binaries and the legacy aliases, then listens on the URL at <paramref name="urlKey"/>.
    /// A missing URL is left to the options check of that section, which stops the host before it binds anything.
    /// </summary>
    public static WebApplicationBuilder UseHostSettings(this WebApplicationBuilder builder, string urlKey, IReadOnlyDictionary<string, string> legacyNames)
    {
        AddBesideBinaries(builder.Configuration, builder.Environment.ContentRootPath, builder.Environment.EnvironmentName);
        AddLegacyNames(builder.Configuration, legacyNames);
        if (builder.Configuration[urlKey] is { Length: > 0 } url) builder.WebHost.UseUrls(url);
        return builder;
    }

    /// <summary>Binds a section and checks its data annotations when the host starts, so a wrong or missing value stops it at once instead of at first use.</summary>
    public static OptionsBuilder<T> AddCheckedOptions<T>(this IServiceCollection services, string section) where T : class =>
        services.AddOptions<T>().BindConfiguration(section).ValidateDataAnnotations().ValidateOnStart();

    /// <summary>"~/x" under the user's home folder; any other path as given.</summary>
    public static string ExpandHome(string path) =>
        path == "~" || path.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Length > 2 ? path[2..] : "")
            : path;

    /// <summary>
    /// A published host is started from any working directory, while the default sources look in the content root (that directory). The files beside the
    /// binaries go just below the content root's own, so a project started with dotnet run or a test host still reads its project folder's files first.
    /// </summary>
    static void AddBesideBinaries(IConfigurationBuilder config, string contentRoot, string environment)
    {
        var dir = Path.GetFullPath(AppContext.BaseDirectory);
        if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(contentRoot)), Path.TrimEndingDirectorySeparator(dir), StringComparison.Ordinal)) return;
        var sources = config.Sources;
        var at = IndexOf(sources, s => s is JsonConfigurationSource) ?? IndexOf(sources, s => s is EnvironmentVariablesConfigurationSource) ?? sources.Count;
        var files = new PhysicalFileProvider(dir);
        sources.Insert(at, new JsonConfigurationSource { FileProvider = files, Path = $"appsettings.{environment}.json", Optional = true });
        sources.Insert(at, new JsonConfigurationSource { FileProvider = files, Path = "appsettings.json", Optional = true });
    }

    /// <summary>Each legacy name that has a value sets its section key, above every other source.</summary>
    static void AddLegacyNames(IConfigurationManager config, IReadOnlyDictionary<string, string> legacyNames)
    {
        var set = legacyNames.Where(n => config[n.Key] is { Length: > 0 }).Select(n => new KeyValuePair<string, string?>(n.Value, config[n.Key])).ToList();
        if (set.Count > 0) config.AddInMemoryCollection(set);
    }

    static int? IndexOf(IList<IConfigurationSource> sources, Func<IConfigurationSource, bool> match)
    {
        for (var i = 0; i < sources.Count; i++) if (match(sources[i])) return i;
        return null;
    }
}
