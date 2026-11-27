using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ProvingLine.Contracts;

public static class HealthEndpoint
{
    /// <summary>Returns the text after '+' in an informational version (the git hash set at publish), or "unknown".</summary>
    public static string ParseBuildHash(string? informationalVersion)
    {
        if (string.IsNullOrEmpty(informationalVersion)) return "unknown";
        var i = informationalVersion.IndexOf('+');
        return i >= 0 && i < informationalVersion.Length - 1 ? informationalVersion[(i + 1)..] : "unknown";
    }

    public static string EntryBuildHash() =>
        ParseBuildHash(Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>
    /// Maps GET <paramref name="path"/> (default /health) returning { service, buildHash, status }. If <paramref name="failure"/> returns text,
    /// the endpoint answers 503 with status "failed" and that text, so a service whose worker loop died is not reported healthy.
    /// </summary>
    public static IEndpointRouteBuilder MapHealth(this IEndpointRouteBuilder app, string service, Func<string?>? failure = null, string path = "/health") =>
        app.MapHealth(service, ct => Task.FromResult(failure?.Invoke()), path);

    /// <summary>The same endpoint with a check that has to wait for something, such as a database round trip. It gets the request's cancellation.</summary>
    public static IEndpointRouteBuilder MapHealth(this IEndpointRouteBuilder app, string service, Func<CancellationToken, Task<string?>> failure, string path = "/health")
    {
        var buildHash = EntryBuildHash();
        app.MapGet(path, async (CancellationToken ct) =>
        {
            var f = await failure(ct);
            return f is null
                ? Results.Json(new { service, buildHash, status = "ok" })
                : Results.Json(new { service, buildHash, status = "failed", error = f }, statusCode: 503);
        });
        return app;
    }
}
