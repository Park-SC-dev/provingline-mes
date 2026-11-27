using ProvingLine.Contracts;

namespace OnCall.Escalation;

/// <summary>Everything OnCall knows about the factory comes through here: Plant.Api GET only, never the MES tables.</summary>
public interface IMesReader
{
    Task<FloorOverview> OverviewAsync(CancellationToken ct);

    /// <summary>Null when Plant.Api does not know the machine.</summary>
    Task<FloorEquipmentDetail?> EquipmentAsync(string code, CancellationToken ct);

    /// <summary>Null when the operation code is not P01..P25 or Plant.Api does not know it.</summary>
    Task<FloorOpDetail?> OpAsync(string opCode, CancellationToken ct);
}
