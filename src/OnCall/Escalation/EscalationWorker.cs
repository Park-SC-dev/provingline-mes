using Microsoft.Extensions.Options;

namespace OnCall.Escalation;

/// <summary>
/// Runs the escalation every OnCall:PollSeconds of wall time. With OnCall:AutoDetect it also pages each new breakdown alert of the overview;
/// the demo leaves that off and pages only from the demo button (spec D2). One failed pass is logged and the next one runs as usual.
/// </summary>
public sealed class EscalationWorker(EscalationEngine engine, IMesReader mes, TimeProvider time, IOptions<OnCallOptions> options, ILogger<EscalationWorker> log)
    : BackgroundService
{
    readonly HashSet<(string Code, long Since)> _paged = [];

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.PollSeconds), time);
        do
        {
            try
            {
                if (options.Value.AutoDetect) await DetectAsync(ct);
                await engine.TickAsync(ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogWarning(e, "호출 진행 한 차례를 건너뜁니다. 다음 차례에 다시 확인합니다.");
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    async Task DetectAsync(CancellationToken ct)
    {
        var overview = await mes.OverviewAsync(ct);
        foreach (var alert in overview.Alerts.Where(EscalationEngine.IsBreakdown))
        {
            var stop = (alert.Subject, alert.Since!.Value);
            if (_paged.Contains(stop)) continue;
            await engine.StartAsync(alert.Subject, ct); // idempotent per stop, so a restart pages nothing twice
            _paged.Add(stop);
        }
    }
}
