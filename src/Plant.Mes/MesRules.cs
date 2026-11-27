using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Plant.Mes.Equipment;
using Plant.Mes.Mcs;
using Plant.Mes.Quality;
using Plant.Mes.Start;
using Plant.Mes.TrackIn;
using Plant.Mes.TrackOut;
using Plant.Mes.Transactions;
using Plant.Mes.Wms;
using ProvingLine.Contracts;

namespace Plant.Mes;

/// <summary>
/// The equipment transactions behind one interface: the same services the API serves over HTTP, called directly in lockstep mode.
/// The crane zones and the alarm table come from config/line1.json (J40), read on the first move or report; the M0 stacker path never needs them.
/// The clock tick runs the Q-time watch only (J29).
/// </summary>
public sealed class MesRules(TrackInService trackIn, StartService start, TrackOutService trackOut, Lazy<MoveService> moves, Lazy<EquipmentReportService> reports, QTimeWatch watch)
    : IEquipmentMes, IMesClock
{
    public Task<TxnOutcome> TrackInAsync(TrackInRequest request, CancellationToken ct) => trackIn.ExecuteAsync(request, ct);
    public Task<TxnOutcome> StartAsync(StartRequest request, CancellationToken ct) => start.ExecuteAsync(request, ct);
    public Task<TxnOutcome> TrackOutAsync(TrackOutRequest request, CancellationToken ct) => trackOut.ExecuteAsync(request, ct);
    public Task<TxnOutcome> MoveRequestAsync(MoveRequest request, CancellationToken ct) => moves.Value.RequestAsync(request, ct);
    public Task<TxnOutcome> MoveStartAsync(MoveStartRequest request, CancellationToken ct) => moves.Value.StartAsync(request, ct);
    public Task<TxnOutcome> MoveDoneAsync(MoveDoneRequest request, CancellationToken ct) => moves.Value.DoneAsync(request, ct);
    public Task<TxnOutcome> ReportAsync(EquipmentReport report, CancellationToken ct) => reports.Value.ExecuteAsync(report, ct);

    /// <summary>Lockstep mode's clock (J29): the Q-time watch at that factory time.</summary>
    public Task TickAsync(long factoryTs, CancellationToken ct) => watch.RunAsync(factoryTs, ct);
}

public static class MesRulesSetup
{
    /// <summary>
    /// The one composition of the MES rules, for Plant.Api and the lockstep host alike: the data source they write with, every transaction service, the Q-time watch
    /// and MesRules over them. The live feed defaults to none (a host registers its own ITxnFeed); the line configuration defaults to config/line1.json, read on first use.
    /// </summary>
    public static IServiceCollection AddMesRules(this IServiceCollection services, Func<IServiceProvider, NpgsqlDataSource> dataSource,
        Func<IServiceProvider, LineConfig>? line = null)
    {
        services.AddSingleton(dataSource);
        services.TryAddSingleton<ITxnFeed>(NoTxnFeed.Instance);
        services.AddSingleton(line ?? (_ => LineConfig.Default));
        // No ITrackInProbe in production: TrackInService takes every registered one (tests register theirs, J39).
        services.TryAddSingleton(new TrackInOptions()); // a host binds Mes:TrackIn first (Plant.Api); otherwise every recipe is compared
        services.AddSingleton<TrackInService>();
        services.AddSingleton<StartService>();
        services.AddSingleton<TrackOutService>();
        services.AddSingleton<MoveService>();
        services.AddSingleton<EquipmentReportService>();
        services.AddSingleton<QTimeWatch>();
        services.AddSingleton<ReceivingService>();
        services.AddSingleton<Reconciliation>();
        services.AddSingleton<IWarehouseMes, WarehouseMes>();
        // Lazy, so a host that never moves a crane never reads the line configuration.
        services.AddSingleton(sp => new MesRules(sp.GetRequiredService<TrackInService>(), sp.GetRequiredService<StartService>(), sp.GetRequiredService<TrackOutService>(),
            new Lazy<MoveService>(sp.GetRequiredService<MoveService>), new Lazy<EquipmentReportService>(sp.GetRequiredService<EquipmentReportService>),
            sp.GetRequiredService<QTimeWatch>()));
        services.AddSingleton<IEquipmentMes>(sp => sp.GetRequiredService<MesRules>());
        services.AddSingleton<IMesClock>(sp => sp.GetRequiredService<MesRules>());
        return services;
    }
}
