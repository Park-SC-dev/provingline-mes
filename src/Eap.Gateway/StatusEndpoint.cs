namespace Eap.Gateway;

public static class StatusEndpoint
{
    /// <summary>
    /// GET /status on 5182. connected: every equipment has a live OPC UA session. spoolDepth: rows MES has not received.
    /// lastSeqByEquipment, gaps (also per equipment), seqResets, tornReads: what the numbering and the reads showed. dropped: answers nobody consumed.
    /// deadLetters, quarantined: rows that wait for a person. heldRequests: repeated Track-ins refused because their Start never reached MES; the equipment waits.
    /// equipment: per machine, its own connection, numbering counters and the rows it has sent by kind and status; totals: the same added up over all machines.
    /// All of it survives a restart, so a screen never shows a problem as gone because the Gateway restarted.
    /// </summary>
    public static IEndpointRouteBuilder MapStatus(this IEndpointRouteBuilder app, GatewayRuntime gateway, Spool spool)
    {
        app.MapGet("/status", async (CancellationToken ct) =>
        {
            var s = await spool.SnapshotAsync(ct);
            var link = gateway.ConnectionStates;
            var rows = s.Rows.ToDictionary(r => r.Equipment);
            var each = s.Progress.Select(p => p.Equipment).Concat(link.Keys).Distinct().OrderBy(c => c, StringComparer.Ordinal).ToDictionary(code => code, code =>
            {
                var p = s.Progress.FirstOrDefault(x => x.Equipment == code);
                rows.TryGetValue(code, out var r);
                return new
                {
                    connected = link.TryGetValue(code, out var up) && up,
                    lastSeq = p?.LastSeq ?? 0, gaps = p?.Gaps ?? 0, dropped = p?.Dropped ?? 0, tornReads = p?.TornReads ?? 0, seqResets = p?.SeqResets ?? 0,
                    trackIn = r?.TrackIn ?? 0, start = r?.Start ?? 0, trackOut = r?.TrackOut ?? 0,
                    waiting = r?.Waiting ?? 0, answered = r?.Answered ?? 0, done = r?.Done ?? 0, held = r?.Held ?? 0, quarantine = r?.Quarantine ?? 0, dead = r?.Dead ?? 0,
                };
            });
            return Results.Json(new
            {
                equipmentCount = each.Count,
                connectedCount = each.Values.Count(e => e.connected),
                totals = new
                {
                    trackIn = s.Rows.Sum(r => r.TrackIn), start = s.Rows.Sum(r => r.Start), trackOut = s.Rows.Sum(r => r.TrackOut),
                    waiting = s.Rows.Sum(r => r.Waiting), answered = s.Rows.Sum(r => r.Answered), done = s.Rows.Sum(r => r.Done),
                    held = s.Rows.Sum(r => r.Held), quarantine = s.Rows.Sum(r => r.Quarantine), dead = s.Rows.Sum(r => r.Dead),
                },
                equipment = each,
                connected = gateway.Connected,
                spoolDepth = s.SpoolDepth,
                lastSeqByEquipment = s.Progress.ToDictionary(p => p.Equipment, p => p.LastSeq),
                gaps = s.Progress.Sum(p => p.Gaps),
                gapsByEquipment = s.Progress.ToDictionary(p => p.Equipment, p => p.Gaps),
                dropped = s.Progress.Sum(p => p.Dropped),
                deadLetters = s.DeadLetters,
                quarantined = s.Quarantined,
                heldRequests = s.Held,
                tornReads = s.Progress.Sum(p => p.TornReads),
                seqResets = s.Progress.Sum(p => p.SeqResets),
            });
        });
        return app;
    }
}
