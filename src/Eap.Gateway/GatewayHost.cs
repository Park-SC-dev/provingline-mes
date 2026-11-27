using Microsoft.Extensions.Options;
using ProvingLine.Contracts;

namespace Eap.Gateway;

public static class GatewayHost
{
    /// <summary>Builds the whole Gateway on options built by hand: tests start one on their own ports against a real OPC UA server and a real Plant.Api.</summary>
    public static WebApplication Build(GatewayOptions options)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls(options.StatusUrl);
        builder.Services.AddSingleton(options);
        return Build(builder);
    }

    /// <summary>
    /// The Gateway as Program.cs runs it: GatewaySettings from appsettings.json, the environment and the command line, checked when the options are first
    /// resolved, which this does before returning. A wrong setting throws OptionsValidationException, an unknown machine InvalidOperationException.
    /// </summary>
    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.UseHostSettings("Gateway:StatusUrl", GatewaySettings.LegacyNames);
        builder.Services.AddCheckedOptions<GatewaySettings>(GatewaySettings.Section);
        builder.Services.AddSingleton(sp => GatewayOptions.From(sp.GetRequiredService<IOptions<GatewaySettings>>().Value));
        return Build(builder);
    }

    static WebApplication Build(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton(sp => Spool.Open(sp.GetRequiredService<GatewayOptions>().SpoolPath));
        builder.Services.AddSingleton(sp => new HttpClient { BaseAddress = new Uri(sp.GetRequiredService<GatewayOptions>().ApiUrl), Timeout = ForwarderOptions.ApiCallTimeout });
        builder.Services.AddSingleton<GatewayRuntime>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<GatewayRuntime>());
        var app = builder.Build();
        var runtime = app.Services.GetRequiredService<GatewayRuntime>();
        app.MapHealth("Eap.Gateway", () => runtime.Failure);
        app.MapStatus(runtime, app.Services.GetRequiredService<Spool>());
        return app;
    }
}
