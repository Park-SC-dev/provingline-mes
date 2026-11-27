using Eap.Gateway;
using Microsoft.Extensions.Options;

WebApplication app;
try { app = GatewayHost.Build(args); }
catch (Exception e) when (e is InvalidOperationException or OptionsValidationException)
{
    Console.Error.WriteLine("[오류] " + e.Message);
    return 1;
}
var runtime = app.Services.GetRequiredService<GatewayRuntime>(); // taken before Run: the container is gone afterwards
app.Run();
return Math.Max(Environment.ExitCode, runtime.ExitCode);
