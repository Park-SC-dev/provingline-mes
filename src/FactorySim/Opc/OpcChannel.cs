using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Opc;

/// <summary>Live transport: PLC memory exposed over OPC UA. The Gateway reads and answers on its own clock, so the equipment never waits here.</summary>
public sealed class OpcChannel(PlcMemory memory, OpcServerOptions options) : IEquipmentChannel
{
    readonly PlcOpcServer _server = new(memory, options);

    public string Mode => ChannelModes.Live;
    public string EndpointUrl => _server.EndpointUrl;
    public long RefreshErrors => _server.RefreshErrors;

    /// <summary>Unknown here: what is in flight sits in the Gateway. Live mode never saves a checkpoint, so nothing asks.</summary>
    public int InFlight => 0;

    public Task OpenAsync(CancellationToken ct = default) => _server.StartAsync();

    public ValueTask ExchangeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}
