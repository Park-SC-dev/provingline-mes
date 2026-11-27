using Plant.Api.Transactions;
using Plant.Mes.Start;
using ProvingLine.Contracts;

namespace Plant.Api.Start;

public static class StartEndpoint
{
    public static IEndpointRouteBuilder MapStart(this IEndpointRouteBuilder app) =>
        app.MapEquipmentTxn<StartRequest, StartService>("/api/v1/start", "txnId, equipmentCode, seq, lotCode, opId, factoryTs",
            (service, request, ct) => service.ExecuteAsync(request, ct));
}
