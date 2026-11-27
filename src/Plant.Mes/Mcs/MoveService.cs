using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;
using Plant.Mes.Transactions;
using Plant.Mes.Wms;
using ProvingLine.Contracts;

namespace Plant.Mes.Mcs;

/// <summary>
/// The crane handshake (J20): MoveRequest (MCS chooses the destination, Dispatch), MoveStart (the job is moving), MoveDone (the job is done, the placement moves,
/// or at the dock the tray ships, ShipService). Each is one equipment transaction in the shared skeleton (EquipmentTxn.RunOnceAsync: lot lock, ledger re-read,
/// decide, ledger row, business rows), so a resend gets the stored bytes. A move takes no time (J2): the job's finished_at is its requested_at.
/// Lock order (data-model 10장): the tray's lot row first, then location advisory locks (Dispatch, or MoveDone's destination), then the job row.
/// A FIFO outbound request has no lot to lock before it chooses: it locks the chosen tray's lot, still before any location lock.
/// The MoveRequest's job is inserted while deciding, because its number is in the answer; it has no ledger reference, and a lost race on txn_id rolls it back.
/// </summary>
public sealed class MoveService(NpgsqlDataSource dataSource, LineConfig line, ILogger<MoveService> log, ITxnFeed live)
{
    /// <summary>FIFO outbound: each extra pick happens only when another transaction took the candidate tray between our two looks; eight rounds of that means something is wrong.</summary>
    const int MaxOutboundPicks = 8;
    readonly Dispatch _dispatch = new(line);

    sealed record JobRow(long JobId, string Status, short? Vehicle, string? VehicleCode, long RequestedAt, int FromId, string FromCode, int ToId, string ToCode, string ToKind, bool ToIsExit);

    // ───────────── request checks (400) ─────────────

    public bool TryValidate([NotNullWhen(true)] MoveRequest? r, [NotNullWhen(false)] out string? error) => TxnChecks.TryValidate(r, Check, out error);
    public bool TryValidate([NotNullWhen(true)] MoveStartRequest? r, [NotNullWhen(false)] out string? error) => TxnChecks.TryValidate(r, Check, out error);
    public bool TryValidate([NotNullWhen(true)] MoveDoneRequest? r, [NotNullWhen(false)] out string? error) => TxnChecks.TryValidate(r, Check, out error);

    string? Check(MoveRequest r)
    {
        if (TxnChecks.Header(r.TxnId, r.EquipmentCode, r.Seq, r.FactoryTs, ("carrierCode", r.CarrierCode), ("fromLocation", r.FromLocation)) is { } bad) return bad;
        if (r.FromLocation is null) return "fromLocation 이 비어 있습니다. 트레이가 있는 위치 코드(FIFO 출고는 구역 이름, 예 WH-1)를 넣으세요.";
        return NotACrane(r.EquipmentCode);
    }

    string? Check(MoveStartRequest r)
    {
        if (TxnChecks.Header(r.TxnId, r.EquipmentCode, r.Seq, r.FactoryTs, ("carrierCode", r.CarrierCode)) is { } bad) return bad;
        if (r.CarrierCode is null) return "carrierCode 가 비어 있습니다. 집은 트레이 코드를 넣으세요.";
        return NotACrane(r.EquipmentCode);
    }

    string? Check(MoveDoneRequest r)
    {
        if (TxnChecks.Header(r.TxnId, r.EquipmentCode, r.Seq, r.FactoryTs, ("carrierCode", r.CarrierCode), ("toLocation", r.ToLocation)) is { } bad) return bad;
        if (r.CarrierCode is null) return "carrierCode 가 비어 있습니다. 내려놓은 트레이 코드를 넣으세요.";
        if (r.ToLocation is null) return "toLocation 이 비어 있습니다. 트레이를 내려놓은 위치 코드를 넣으세요.";
        return NotACrane(r.EquipmentCode);
    }

    string? NotACrane(string equipmentCode) => line.IsCrane(equipmentCode) ? null
        : $"'{equipmentCode}' 은(는) 크레인이 아닙니다. 운반 거래는 config/line1.json cranes 의 크레인({string.Join(", ", line.Cranes.Order(StringComparer.Ordinal))})만 보냅니다.";

    /// <summary>Every field, one per line; an absent field is a NUL, which the checks keep out of every value, so absent and empty never hash alike.</summary>
    static byte[] Hash(string kind, params object?[] fields) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(kind + "\n" + string.Join('\n', fields.Select(f => f is IFormattable x ? x.ToString(null, CultureInfo.InvariantCulture) : f?.ToString() ?? "\0"))));

    // ───────────── MoveRequest ─────────────

    public Task<TxnOutcome> RequestAsync(MoveRequest? request, CancellationToken ct)
    {
        if (!TryValidate(request, out var bad)) return Task.FromResult<TxnOutcome>(new TxnOutcome.Invalid(bad));
        var r = request;
        var hash = Hash(TxnKinds.MoveRequest, r.TxnId, r.EquipmentCode, r.Seq, r.CarrierCode, r.FromLocation, r.FactoryTs);
        return TxnRetry.RunAsync<TxnOutcome>("move-request", r.TxnId, log, async () =>
        {
            var lot = r.CarrierCode is { } tray ? await OpenLotCodeAsync(tray, ct) : null;
            var work = new LotTxn(TxnKinds.MoveRequest, r.TxnId, r.EquipmentCode, r.Seq, lot ?? r.CarrierCode ?? r.EquipmentCode, r.FactoryTs, hash,
                (_, _, stored) => Task.FromResult(TxnAnswers.ReplayByHash(stored, hash, r.TxnId, conflict => MoveJson(r, null, HandshakeDecision.Reject, conflict))),
                (conn, tx, crane, lotId) => DecideRequestAsync(conn, tx, crane, lotId, r, ct),
                LockLot: lot is not null);
            return await EquipmentTxn.RunOnceAsync(dataSource, live, work, ct);
        }, m => new TxnOutcome.Unavailable(m), ct);
    }

    async Task<TxnVerdict> DecideRequestAsync(NpgsqlConnection c, NpgsqlTransaction tx, short craneId, long? lockedLot, MoveRequest r, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object args) => new(sql, args, tx, cancellationToken: ct);
        var crane = r.EquipmentCode;
        TxnVerdict Refuse(string? carrier, string? unitRef, string code, string target, string observed, string expected) =>
            Verdict(MoveJson(r, carrier, HandshakeDecision.Reject, new Reason(code, target, observed, expected)), HandshakeDecision.Reject, unitRef);

        int carrierId;
        if (r.CarrierCode is null)
        {
            // FIFO outbound (J21): the request names the zone; MCS names the tray, locking its lot before anything else, then asking again in a new statement.
            if (line.Serves(crane) is not { } serves || !serves.Contains(r.FromLocation))
                return Refuse(null, null, ReasonCodes.OutOfZone, $"crane:{crane}", $"zone={r.FromLocation};crane={crane}", "zone=in_serves");
            int? chosen = null;
            for (var tries = 0; tries < MaxOutboundPicks && chosen is null; tries++)
            {
                if (await _dispatch.NextOutboundAsync(c, tx, crane, r.FactoryTs, r.FromLocation, ct) is not { } candidate) break;
                await c.ExecuteAsync(Q("SELECT 1 FROM wip.lots WHERE carrier_id = @candidate AND closed_at IS NULL FOR NO KEY UPDATE", new { candidate }));
                if (await _dispatch.NextOutboundAsync(c, tx, crane, r.FactoryTs, r.FromLocation, ct) == candidate) chosen = candidate;
            }
            if (chosen is not { } picked) return Refuse(null, null, ReasonCodes.NoLot, $"crane:{crane}", $"outbound=none;zone={r.FromLocation}", "outbound=ready");
            carrierId = picked;
        }
        else if (await c.ExecuteScalarAsync<int?>(Q("SELECT carrier_id FROM wip.carriers WHERE carrier_code = @code", new { code = r.CarrierCode })) is { } known)
            carrierId = known;
        else
            return Refuse(r.CarrierCode, null, ReasonCodes.CarrierInvalid, $"carrier:{r.CarrierCode}", "carrier=unknown", "carrier=registered");

        var t = await TrayAfterLockAsync(c, tx, carrierId, lockedLot, ct);
        var target = $"carrier:{t.CarrierCode}";
        var unitRef = t.LotCode ?? t.CarrierCode;
        TxnVerdict No(string code, string observed, string expected, string? on = null) => Refuse(t.CarrierCode, unitRef, code, on ?? target, observed, expected);

        if (await ActiveJobAsync(c, tx, carrierId, ct) is { } job)
            return No(ReasonCodes.AlreadyRunning, $"job_id={job.JobId};status={job.Status}", "job=none");
        if (r.CarrierCode is not null && t.LocationCode != r.FromLocation)
            return No(ReasonCodes.LocationMismatch, $"location={t.LocationCode ?? "none"}", $"location={r.FromLocation}");
        if (t.LocationCode is not { } here) return No(ReasonCodes.LocationMismatch, "location=none", "location=placed");
        if (!_dispatch.Serves(crane, here, t.LocationEquipment)) return No(ReasonCodes.OutOfZone, $"location={here};crane={crane}", $"location=in_serves({crane})");
        // A tray put down in this very second cannot be taken in it: its placement would end where it began (ck_carrier_placements_range, J34).
        if (t.PlacedAt >= r.FactoryTs) return No(ReasonCodes.TimeOrder, $"factory_ts={r.FactoryTs};placed_at={t.PlacedAt}", $"factory_ts>{t.PlacedAt}");
        if (t.LotId is not { } lotId) return No(ReasonCodes.NoLot, "lot=none", "lot=open");
        if (t.LotStatus != "wait") return No(ReasonCodes.StepMismatch, $"status={t.LotStatus}", "status=wait", $"lot:{t.LotCode}");

        // A held tray is not taken to equipment that works it. M1 has no Hold release, so a held tray on a process port or position would hold
        // it for good; it stays where it stands. The same rule (qual.active_holds) that keeps it off the dock (J35). REST and the dock are not process moves.
        if (Dispatch.ToProcess(t) && await ShipService.HoldAsync(c, tx, carrierId, lotId, $"lot:{t.LotCode}", ct) is { } held)
            return No(held.Code, held.Observed, held.Expected, held.Target);

        var plan = await _dispatch.PlanAsync(c, tx, t, crane, r.FactoryTs, ct);
        if (plan.LocationId is not { } to) return No(ReasonCodes.NoDestination, plan.Observed, plan.Expected);
        if (plan.Exit && await ShipService.CheckAsync(c, tx, lotId, r.FactoryTs, ct) is { Count: > 0 } refusals)
            return Verdict(MoveJson(r, t.CarrierCode, HandshakeDecision.Reject, [.. refusals]),
                HandshakeDecision.Reject, unitRef);
        // WMS (D9, R5): the tray's stock unit is allocated to the standing order that will take it. Not possible (the unit is locked by another request, not available):
        // the dock is refused and the tray stays, asked again later. An allocation the unit already has (the request is repeated) is reused.
        if (plan.Exit)
        {
            var alloc = await FinishedStock.AllocateForShipmentAsync(c, tx, lotId, r.FactoryTs, ct);
            if (alloc.Outcome is not (AllocationOutcome.Allocated or AllocationOutcome.AlreadyAllocated))
                return Verdict(MoveJson(r, t.CarrierCode, HandshakeDecision.Reject, new Reason(ReasonCodes.CheckFailed, $"lot:{t.LotCode}", alloc.Observed, "allocation=made")),
                    HandshakeDecision.Reject, unitRef);
        }

        // In-process moves are MES's, warehouse in and out are WMS's (mcs.transport_jobs.requested_by).
        var by = plan.Exit || t.LocationKind == "warehouse_slot" || plan.LocationKind == "warehouse_slot" ? "WMS" : "MES";
        var jobId = await c.ExecuteScalarAsync<long>(Q("""
            INSERT INTO mcs.transport_jobs (carrier_id, from_location_id, to_location_id, requested_by, requested_at)
            VALUES (@carrierId, @from, @to, @by, @at) RETURNING job_id
            """, new { carrierId, from = t.LocationId, to, by, at = r.FactoryTs }));
        await c.ExecuteAsync(Q("UPDATE mcs.transport_jobs SET status = 'assigned', vehicle_equipment_id = @craneId WHERE job_id = @jobId", new { craneId, jobId }));
        return Verdict(MesJson.Serialize(new MoveResponse(r.TxnId, HandshakeDecision.Allow, [], t.CarrierCode, plan.LocationCode, jobId)), HandshakeDecision.Allow, unitRef);
    }

    // ───────────── MoveStart ─────────────

    public Task<TxnOutcome> StartAsync(MoveStartRequest? request, CancellationToken ct)
    {
        if (!TryValidate(request, out var bad)) return Task.FromResult<TxnOutcome>(new TxnOutcome.Invalid(bad));
        var r = request;
        var hash = Hash(TxnKinds.MoveStart, r.TxnId, r.EquipmentCode, r.Seq, r.CarrierCode, r.FactoryTs);
        return RunJobTxnAsync(TxnKinds.MoveStart, r.TxnId, r.EquipmentCode, r.Seq, r.CarrierCode, r.FactoryTs, hash, async (c, tx, craneId, t, job) =>
        {
            if (job is null || job.Vehicle != craneId)
                return Reject(r.TxnId, ReasonCodes.NoActiveJob, $"carrier:{r.CarrierCode}", JobObserved(job), $"job_vehicle={r.EquipmentCode};status=assigned");
            if (job.Status != "assigned") return Reject(r.TxnId, ReasonCodes.NoActiveJob, $"carrier:{r.CarrierCode}", $"job_id={job.JobId};status={job.Status}", "status=assigned");
            if (r.FactoryTs < job.RequestedAt) return Reject(r.TxnId, ReasonCodes.TimeOrder, $"carrier:{r.CarrierCode}", $"factory_ts={r.FactoryTs}", $"factory_ts>={job.RequestedAt}");
            return Accept(r.TxnId, () => c.ExecuteAsync(new CommandDefinition(
                "UPDATE mcs.transport_jobs SET status = 'moving' WHERE job_id = @id", new { id = job.JobId }, tx, cancellationToken: ct)));
        }, ct);
    }

    // ───────────── MoveDone ─────────────

    public Task<TxnOutcome> DoneAsync(MoveDoneRequest? request, CancellationToken ct)
    {
        if (!TryValidate(request, out var bad)) return Task.FromResult<TxnOutcome>(new TxnOutcome.Invalid(bad));
        var r = request;
        var hash = Hash(TxnKinds.MoveDone, r.TxnId, r.EquipmentCode, r.Seq, r.CarrierCode, r.ToLocation, r.FactoryTs);
        return RunJobTxnAsync(TxnKinds.MoveDone, r.TxnId, r.EquipmentCode, r.Seq, r.CarrierCode, r.FactoryTs, hash, async (c, tx, craneId, t, job) =>
        {
            CommandDefinition Q(string sql, object args) => new(sql, args, tx, cancellationToken: ct);
            var target = $"carrier:{r.CarrierCode}";
            if (job is null || job.Vehicle != craneId)
                return Reject(r.TxnId, ReasonCodes.NoActiveJob, target, JobObserved(job), $"job_vehicle={r.EquipmentCode};status=moving");
            if (job.Status != "moving") return Reject(r.TxnId, ReasonCodes.NoActiveJob, target, $"job_id={job.JobId};status={job.Status}", "status=moving");
            if (r.ToLocation != job.ToCode) return Reject(r.TxnId, ReasonCodes.LocationMismatch, target, $"to_location={r.ToLocation}", $"to_location={job.ToCode}");
            if (r.FactoryTs < job.RequestedAt) return Reject(r.TxnId, ReasonCodes.TimeOrder, target, $"factory_ts={r.FactoryTs}", $"factory_ts>={job.RequestedAt}");
            // Where the tray stands now: still at the pick location (close it), or already at the destination (a Track-in on that port came first, live mode).
            var atFrom = t.LocationId == job.FromId;
            if (!atFrom && t.LocationId != job.ToId)
                return Reject(r.TxnId, ReasonCodes.LocationMismatch, target, $"location={t.LocationCode ?? "none"}", $"location={job.FromCode}");
            Task CloseSource() => atFrom
                ? c.ExecuteAsync(Q("UPDATE mcs.carrier_placements SET to_at = @at WHERE placement_id = @id", new { at = r.FactoryTs, id = t.PlacementId }))
                : Task.CompletedTask;
            Task Finish(string status, long finishedAt) => c.ExecuteAsync(Q(
                "UPDATE mcs.transport_jobs SET status = @status, finished_at = @finishedAt WHERE job_id = @id", new { status, finishedAt, id = job.JobId }));

            if (job.ToIsExit)
            {
                // The dock (J21, J35): ship in this transaction, no placement. Refused: the move did not happen, the tray stays in the warehouse and the job ends as
                // failed, so the tray can be asked for again (a stuck moving job would refuse every later request for it) [가정].
                if (t.LotId is not { } lotId) return Reject(r.TxnId, ReasonCodes.NoLot, target, "lot=none", "lot=open");
                var refusals = await ShipService.CheckAsync(c, tx, lotId, r.FactoryTs, ct);
                if (refusals.Count > 0)
                    return new JobVerdict(TxnAnswers.Report(r.TxnId, [.. refusals]),
                        TxnDecision.Reject, () => Finish("failed", r.FactoryTs));
                return Accept(r.TxnId, async () =>
                {
                    await ShipService.ShipAsync(c, tx, lotId, r.FactoryTs, r.TxnId, ct);
                    await CloseSource();
                    await Finish("done", job.RequestedAt);
                });
            }

            // A place that holds trays: lock it (after the lot, lock order 5a) and make sure no other tray got there (a Track-in that put one on the port).
            await c.ExecuteAsync(Q("SELECT pg_advisory_xact_lock(@id::bigint)", new { id = job.ToId }));
            var occupant = await c.ExecuteScalarAsync<string?>(Q("""
                SELECT c.carrier_code FROM mcs.carrier_placements p JOIN wip.carriers c USING (carrier_id) WHERE p.location_id = @to AND p.to_at IS NULL AND p.carrier_id <> @carrier
                """, new { to = job.ToId, carrier = t.CarrierId }));
            if (occupant is not null) return Reject(r.TxnId, ReasonCodes.LocationMismatch, target, $"occupied_by={occupant}", $"location={job.ToCode};free");
            return Accept(r.TxnId, async () =>
            {
                if (atFrom)
                {
                    await CloseSource();
                    await c.ExecuteAsync(Q("INSERT INTO mcs.carrier_placements (carrier_id, location_id, from_at) VALUES (@carrier, @to, @at)",
                        new { carrier = t.CarrierId, to = job.ToId, at = r.FactoryTs }));
                }
                // WMS stock (D8): a finished tray put into a warehouse slot becomes (or moves) its stock unit; a tray leaving for a process place closes it.
                if (t.LotId is { } stockLot)
                {
                    var txnNo = await c.ExecuteScalarAsync<long?>(Q("SELECT txn_no FROM audit.txn_log WHERE txn_id = @id", new { id = r.TxnId }));
                    if (job.ToKind == "warehouse_slot") await FinishedStock.PlaceAsync(c, tx, stockLot, job.ToId, r.FactoryTs, txnNo, ct);
                    else await FinishedStock.LeaveAsync(c, tx, stockLot, r.FactoryTs, txnNo, ct);
                }
                await Finish("done", job.RequestedAt);
            });
        }, ct);
    }

    // ───────────── shared ─────────────

    /// <summary>
    /// MoveStart and MoveDone: the skeleton around a decision about the tray's active job. Decide gets the crane id, the tray (read after the lot lock) and its
    /// active job, and returns the answer and what to write once the ledger row exists.
    /// </summary>
    Task<TxnOutcome> RunJobTxnAsync(string kind, string txnId, string crane, long seq, string carrier, long factoryTs, byte[] hash,
        Func<NpgsqlConnection, NpgsqlTransaction, short, Dispatch.TrayFacts, JobRow?, Task<JobVerdict>> decide, CancellationToken ct) =>
        TxnRetry.RunAsync<TxnOutcome>(kind == TxnKinds.MoveStart ? "move-start" : "move-done", txnId, log, async () =>
        {
            var lot = await OpenLotCodeAsync(carrier, ct);
            var work = new LotTxn(kind, txnId, crane, seq, lot ?? carrier, factoryTs, hash,
                (_, _, stored) => Task.FromResult(TxnAnswers.ReplayReport(stored, hash, txnId)),
                async (c, tx, craneId, lotId) =>
                {
                    if (await c.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT carrier_id FROM wip.carriers WHERE carrier_code = @carrier", new { carrier }, tx, cancellationToken: ct)) is not { } carrierId)
                    {
                        var unknown = TxnAnswers.Report(txnId, [new Reason(ReasonCodes.CarrierInvalid, $"carrier:{carrier}", "carrier=unknown", "carrier=registered")]);
                        return Verdict(unknown, TxnDecision.Reject, carrier);
                    }
                    var t = await TrayAfterLockAsync(c, tx, carrierId, lotId, ct);
                    var v = await decide(c, tx, craneId, t, await ActiveJobAsync(c, tx, carrierId, ct));
                    return new TxnVerdict(v.Json, v.Decision, _ => v.Write(), UnitRef: t.LotCode ?? carrier);
                },
                LockLot: lot is not null);
            return await EquipmentTxn.RunOnceAsync(dataSource, live, work, ct);
        }, m => new TxnOutcome.Unavailable(m), ct);

    /// <summary>The tray's open lot, read before the transaction so the skeleton can lock it first. Null: no open lot (an empty tray, or a shipped one).</summary>
    async Task<string?> OpenLotCodeAsync(string carrierCode, CancellationToken ct)
    {
        await using var c = await dataSource.OpenConnectionAsync(ct);
        return await c.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT l.lot_code FROM wip.lots l JOIN wip.carriers c USING (carrier_id) WHERE c.carrier_code = @carrierCode AND l.closed_at IS NULL", new { carrierCode }, cancellationToken: ct));
    }

    /// <summary>
    /// The tray's facts after the lot lock. Should its open lot not be the one locked (it changed between the read before the transaction and the lock), that lot
    /// is locked too and the facts read again: still lot rows only, before any location lock.
    /// </summary>
    static async Task<Dispatch.TrayFacts> TrayAfterLockAsync(NpgsqlConnection c, NpgsqlTransaction tx, int carrierId, long? lockedLot, CancellationToken ct)
    {
        var t = (await Dispatch.TrayAsync(c, tx, carrierId, ct))!;
        if (t.LotId is not { } lot || lot == lockedLot) return t;
        await c.ExecuteAsync(new CommandDefinition("SELECT 1 FROM wip.lots WHERE lot_id = @lot FOR NO KEY UPDATE", new { lot }, tx, cancellationToken: ct));
        return (await Dispatch.TrayAsync(c, tx, carrierId, ct))!;
    }

    /// <summary>The tray's active (queued, assigned, moving) job; at most one (uq_transport_jobs_active).</summary>
    static Task<JobRow?> ActiveJobAsync(NpgsqlConnection c, NpgsqlTransaction tx, int carrierId, CancellationToken ct) =>
        c.QuerySingleOrDefaultAsync<JobRow?>(new CommandDefinition($"""
            SELECT j.job_id AS JobId, j.status AS Status, j.vehicle_equipment_id AS Vehicle, v.equipment_code AS VehicleCode, j.requested_at AS RequestedAt,
                   f.location_id AS FromId, f.location_code AS FromCode, t.location_id AS ToId, t.location_code AS ToCode, t.location_kind AS ToKind,
                   {Dispatch.IsExit("t")} AS ToIsExit
            FROM mcs.transport_jobs j JOIN mcs.locations f ON f.location_id = j.from_location_id JOIN mcs.locations t ON t.location_id = j.to_location_id
            LEFT JOIN mdm.equipment v ON v.equipment_id = j.vehicle_equipment_id
            WHERE j.carrier_id = @carrierId AND j.status IN ('queued','assigned','moving')
            """, new { carrierId }, tx, cancellationToken: ct));

    static string JobObserved(JobRow? job) => job is null ? "job=none" : $"job_id={job.JobId};job_vehicle={job.VehicleCode ?? "none"};status={job.Status}";

    static TxnVerdict Verdict(string json, string decision, string? unitRef) => new(json, decision, _ => Task.CompletedTask, UnitRef: unitRef);

    static string MoveJson(MoveRequest r, string? carrier, string decision, params Reason[] reasons) =>
        MesJson.Serialize(new MoveResponse(r.TxnId, decision, reasons, carrier, null, null));

    /// <summary>A MoveStart or MoveDone answer and what it writes once the ledger row exists (a refusal may write too: the dock refusal ends its job).</summary>
    sealed record JobVerdict(string Json, string Decision, Func<Task> Write);

    static JobVerdict Accept(string txnId, Func<Task> write) => new(TxnAnswers.Report(txnId, []), TxnDecision.Accept, write);

    static JobVerdict Reject(string txnId, string code, string target, string observed, string expected) =>
        new(TxnAnswers.Report(txnId, [new Reason(code, target, observed, expected)]), TxnDecision.Reject, () => Task.CompletedTask);
}
