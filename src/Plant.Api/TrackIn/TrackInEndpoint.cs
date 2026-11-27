using Plant.Api.Transactions;
using Plant.Mes.TrackIn;
using ProvingLine.Contracts;

namespace Plant.Api.TrackIn;

public static class TrackInEndpoint
{
    public static IEndpointRouteBuilder MapTrackIn(this IEndpointRouteBuilder app) =>
        app.MapEquipmentTxn<TrackInRequest, TrackInService>("/api/v1/track-in", "txnId, equipmentCode, seq, lotCode, opId, factoryTs (slotNo, carrierCode, toolCode, inputCodes, newUnitCode, groupCode 는 선택)",
            (service, request, ct) => service.ExecuteAsync(request, ct));
}
