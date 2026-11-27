using Plant.Api.Transactions;
using Plant.Mes;
using Plant.Mes.Equipment;
using Plant.Mes.Mcs;
using ProvingLine.Contracts;

namespace Plant.Api.Logistics;

/// <summary>
/// The crane and equipment report transactions over HTTP: 200 a decision, 400 malformed with a Korean message, 503 retry the same request.
/// The crane zones and the alarm table come from config/line1.json, read once when the API starts (J40); Line:Config names another file.
/// </summary>
public static class LogisticsEndpoints
{
    public static IEndpointRouteBuilder MapLogistics(this IEndpointRouteBuilder app)
    {
        // Read now, at start: a missing or broken file stops the API here instead of at the first crane request.
        _ = app.ServiceProvider.GetRequiredService<LineConfig>();
        app.MapEquipmentTxn<MoveRequest, MoveService>("/api/v1/move-request", "txnId, equipmentCode, seq, fromLocation, factoryTs (carrierCode 는 선택: 비우면 FIFO 출고)",
            (service, request, ct) => service.RequestAsync(request, ct));
        app.MapEquipmentTxn<MoveStartRequest, MoveService>("/api/v1/move-start", "txnId, equipmentCode, seq, carrierCode, factoryTs",
            (service, request, ct) => service.StartAsync(request, ct));
        app.MapEquipmentTxn<MoveDoneRequest, MoveService>("/api/v1/move-done", "txnId, equipmentCode, seq, carrierCode, toLocation, factoryTs",
            (service, request, ct) => service.DoneAsync(request, ct));
        app.MapEquipmentTxn<EquipmentReport, EquipmentReportService>("/api/v1/equipment-report", "txnId, equipmentCode, seq, kind, factoryTs (code, toolCode, firstArticleBurrUm 은 종류별)",
            (service, request, ct) => service.ExecuteAsync(request, ct));
        return app;
    }
}
