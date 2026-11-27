using FactorySim.Equipment;
using FactorySim.Kernel;
using FactorySim.Lockstep;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Plant.Mes;
using ProvingLine.Contracts;

namespace Plant.Checkpoint;

/// <summary>Lockstep mode put together: the factory, the real MES rules on a database of its own, the independent ledger. One simulator thread, no OPC UA, no Gateway, no HTTP.</summary>
public sealed class LockstepHost : IAsyncDisposable
{
    readonly ServiceProvider _rules;
    readonly EquipmentLedgerFile _ledger;

    LockstepHost(ServiceProvider rules, EquipmentLedgerFile ledger, LockstepFactory factory)
    {
        _rules = rules; _ledger = ledger; Factory = factory;
    }

    public LockstepFactory Factory { get; }

    /// <summary>The rules, their clock (J29) and the warehouse (WMS) unwrapped: a test that stands between the factory and the rules does not stop the Q-time watch.</summary>
    static (ServiceProvider, IEquipmentMes, IMesClock, IWarehouseMes) Rules(string appConnection, Func<IEquipmentMes, IEquipmentMes>? wrap)
    {
        // Composed as Plant.Api composes them (AddMesRules), without log output or a live feed.
        var provider = new ServiceCollection().AddLogging().AddMesRules(_ => NpgsqlDataSource.Create(appConnection)).BuildServiceProvider();
        var rules = provider.GetRequiredService<MesRules>();
        return (provider, wrap?.Invoke(rules) ?? rules, rules, provider.GetRequiredService<IWarehouseMes>());
    }

    /// <param name="order">Passed to the scheduler. Only a test sets it.</param>
    /// <param name="wrap">Only a test sets it, to stand between the factory and the rules.</param>
    /// <param name="channel">Only a test sets it. Null is DirectChannel.</param>
    public static LockstepHost Start(string appConnection, ScenarioConfig scenario, string ledgerPath, IComparer<ScheduledEvent>? order = null,
        Func<IEquipmentMes, IEquipmentMes>? wrap = null, Func<FactorySim.Line.Machines.LineMachine, IEquipmentChannel>? channel = null)
    {
        var (data, mes, clock, wms) = Rules(appConnection, wrap);
        var ledger = new EquipmentLedgerFile(ledgerPath, EventLedger.DefaultEquipment);
        return new LockstepHost(data, ledger, LockstepFactory.Start(scenario, mes, ledger, order, channel, clock, wms));
    }

    /// <summary>The ledger at ledgerPath has to be the one this state was saved with; its line count is checked before anything appends to it.</summary>
    public static LockstepHost Resume(FactoryState state, IReadOnlyList<string> earlierLines, string appConnection, string ledgerPath)
    {
        if (LedgerCount.Mismatch(ledgerPath, state.Ledger.Lines) is { } wrong) throw new CheckpointRefusedException(wrong);
        var (data, mes, clock, wms) = Rules(appConnection, null);
        var ledger = new EquipmentLedgerFile(ledgerPath, EventLedger.DefaultEquipment);
        return new LockstepHost(data, ledger, LockstepFactory.Resume(state, earlierLines, mes, ledger, clock, wms));
    }

    /// <summary>Lets go of every pooled connection, so the database can be cloned. The next call opens new ones.</summary>
    public Task CloseConnectionsAsync()
    {
        _rules.GetRequiredService<NpgsqlDataSource>().Clear();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        _ledger.Dispose();
        await _rules.DisposeAsync(); // the data source with it
    }
}
