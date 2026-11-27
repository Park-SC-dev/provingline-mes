using System.ComponentModel.DataAnnotations;
using Eap.Gateway;

namespace Gateway.Tests;

/// <summary>Gateway:SlmpEndpoint matters only over SLMP (P1 Task 10, Task 9 leftover).</summary>
public class GatewaySettingsTests
{
    static GatewaySettings Settings(PlcTransportKind transport, string? endpoint) => new()
    {
        StatusUrl = "http://127.0.0.1:1", ApiUrl = "http://127.0.0.1:2", OpcUrl = "opc.tcp://127.0.0.1:3",
        Scenario = "no-such-scenario", Home = Path.GetTempPath(), Transport = transport, SlmpEndpoint = endpoint,
    };

    static bool Valid(GatewaySettings s) => Validator.TryValidateObject(s, new ValidationContext(s), [], validateAllProperties: true);

    [Fact]
    public void Opc_ua_gateway_starts_without_an_slmp_endpoint()
    {
        var s = Settings(PlcTransportKind.OpcUa, null);
        Assert.True(Valid(s));
        var o = GatewayOptions.From(s);
        Assert.Equal(PlcTransportKind.OpcUa, o.Transport);
        Assert.Equal(GatewayOptions.DefaultSlmpEndpoint, o.SlmpEndpoint);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Slmp_gateway_without_an_endpoint_is_refused(string? endpoint)
    {
        var e = Assert.Throws<InvalidOperationException>(() => GatewayOptions.From(Settings(PlcTransportKind.Slmp, endpoint)));
        Assert.Contains("Gateway:SlmpEndpoint", e.Message);
    }

    [Fact]
    public void Slmp_gateway_keeps_its_endpoint()
    {
        var o = GatewayOptions.From(Settings(PlcTransportKind.Slmp, "127.0.0.1:5000"));
        Assert.Equal(PlcTransportKind.Slmp, o.Transport);
        Assert.Equal("127.0.0.1:5000", o.SlmpEndpoint);
    }

    // the HSMS endpoint follows the same rule, and device IDs number the configuration like SLMP stations.

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Hsms_gateway_without_an_endpoint_is_refused(string? endpoint)
    {
        var s = Settings(PlcTransportKind.Hsms, null);
        s.HsmsEndpoint = endpoint;
        var e = Assert.Throws<InvalidOperationException>(() => GatewayOptions.From(s));
        Assert.Contains("Gateway:HsmsEndpoint", e.Message);
    }

    [Fact]
    public void Hsms_gateway_keeps_its_endpoint_and_numbers_devices_from_one()
    {
        var s = Settings(PlcTransportKind.Hsms, null);
        s.HsmsEndpoint = "127.0.0.1:5001";
        var o = GatewayOptions.From(s);
        Assert.Equal((PlcTransportKind.Hsms, "127.0.0.1:5001"), (o.Transport, o.HsmsEndpoint));
        Assert.Equal((ushort)1, o.HsmsDeviceIds["STK-01"]); // no configuration file: the M0 default, one stacker
        Assert.Equal(GatewayOptions.DefaultHsmsEndpoint, GatewayOptions.From(Settings(PlcTransportKind.OpcUa, null)).HsmsEndpoint);
    }

    /// <summary>
    /// Carry note C22, one rule for both endpoints: the shipped appsettings.json carries each default, so a Gateway switched to Slmp or Hsms starts on it;
    /// a value blanked in a setting is refused (the theories above), never silently replaced.
    /// </summary>
    [Fact]
    public void Shipped_settings_carry_both_endpoint_defaults()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "ProvingLine.slnx"))) root = root.Parent ?? throw new DirectoryNotFoundException("ProvingLine.slnx");
        var path = Path.Combine(root.FullName, "src", "Eap.Gateway", "appsettings.json");
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        var gateway = doc.RootElement.GetProperty("Gateway");
        Assert.Equal(GatewayOptions.DefaultSlmpEndpoint, gateway.GetProperty("SlmpEndpoint").GetString());
        Assert.Equal(GatewayOptions.DefaultHsmsEndpoint, gateway.GetProperty("HsmsEndpoint").GetString());
    }
}
