using Plant.Api.Transactions;
using Plant.Mes.TrackOut;
using ProvingLine.Contracts;

namespace Plant.Api.TrackOut;

public static class TrackOutEndpoint
{
    public static IEndpointRouteBuilder MapTrackOut(this IEndpointRouteBuilder app) =>
        app.MapEquipmentTxn<TrackOutRequest, TrackOutService>("/api/v1/track-out", "txnId, equipmentCode, seq, lotCode, opId, qtyGood, qtyBad, factoryTs",
            (service, request, ct) => service.ExecuteAsync(request, ct));
}
