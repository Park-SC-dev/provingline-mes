using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using Plant.Mes.Quality;
using Plant.Mes.Transactions;
using Plant.Mes.Wms;
using ProvingLine.Contracts;

namespace Plant.Mes.TrackIn;

/// <summary>
/// The test seam (J39): every registered probe runs after the inputs are gathered and before anything is written, inside the Track-in transaction.
/// The M0 tests use it to commit a Hold in between (VG001 race), to break the SQL (500) and to make two requests overlap (negative control). Production registers none.
/// </summary>
public interface ITrackInProbe
{
    Task AfterCollectAsync(NpgsqlConnection c, NpgsqlTransaction tx, TrackInRequest r, CancellationToken ct);
}

/// <summary>
/// Mes:TrackIn section. AcceptUnreportedRecipe: a Track-in that reports no recipe at all (the M0 contract: the StackerV1 map has no recipe words) is
/// not compared at an operation with a recipe. Off by default, so such a request is RECIPE_MISMATCH like 0 and 0 (ruling G13, fail closed); only a host that
/// serves M0 equipment (the M0 end-to-end line, the Api test host) turns it on. The decision records when the comparison was skipped because of it.
/// </summary>
public sealed class TrackInOptions
{
    public const string Section = "Mes:TrackIn";

    public bool AcceptUnreportedRecipe { get; set; }
}

/// <summary>
/// Track-in: gather the inputs (TrackInInputCollector), judge the twelve conditions (TrackInEvaluator), then in one transaction the ledger row, the decision record,
/// and either the permission's rows (new lot, run, declared inputs, lot running, tray on the port) or, for a MAX_TIME refusal, the Q-TIME Hold.
/// Lock order (data-model 10장): lot → ledger re-read → reads (new statements, port advisory lock) → ledger → decision → new lot, run → inputs → lot.
/// Track-in never changes the equipment state; Start makes it productive.
/// </summary>
public sealed class TrackInService(NpgsqlDataSource dataSource, IEnumerable<ITrackInProbe> probes, ILogger<TrackInService> log, ITxnFeed live, TrackInOptions options)
{
    readonly ITrackInProbe[] _probes = probes.ToArray();

    /// <summary>PLC InputCodes has six slots (J36).</summary>
    public const int MaxInputs = 6;

    public static bool TryValidate([NotNullWhen(true)] TrackInRequest? r, [NotNullWhen(false)] out string? error) => TxnChecks.TryValidate(r, Check, out error);

    static string? Check(TrackInRequest r)
    {
        if (TxnChecks.Lot(r.TxnId, r.EquipmentCode, r.Seq, r.LotCode, r.OpId, r.FactoryTs) is { } bad) return bad;
        if (TxnChecks.Codes(new[] { ("carrierCode", r.CarrierCode), ("toolCode", r.ToolCode), ("newUnitCode", r.NewUnitCode), ("groupCode", r.GroupCode) }.Concat(
                (r.InputCodes ?? []).Select((v, n) => ($"inputCodes[{n}]", (string?)v)))) is { } badCode) return badCode;
        if (r.SlotNo <= 0) return "slotNo 는 1 이상이어야 합니다. 설비 안 자리 번호를 넣으세요.";
        if (r.InputCodes is { Count: > MaxInputs }) return $"inputCodes 는 {MaxInputs}개까지입니다. 받은 개수: {r.InputCodes.Count}";
        if ((r.RecipeHeld is null) != (r.RecipeChecksum is null))
            return "recipeHeld 와 recipeChecksum 은 함께 보내거나 함께 빼야 합니다. 설비가 가진 레시피 버전과 그 파라미터 체크섬입니다.";
        if (r.RecipeHeld is < 0 or > ushort.MaxValue || r.RecipeChecksum is < 0 or > ushort.MaxValue)
            return $"recipeHeld 와 recipeChecksum 은 0~{ushort.MaxValue} 입니다(PLC 워드 하나). 받은 값: {r.RecipeHeld}, {r.RecipeChecksum}";
        if (r.GroupCode is not null && GroupNumber(r.GroupCode) is null)
            return $"groupCode 는 숫자로 끝나야 합니다(진공 건조 배치 번호, 예 'DRY-000012'). 받은 값: '{r.GroupCode}'";
        return null;
    }

    /// <summary>run_group_id is a number (0003); the dry batch code ends with it [가정].</summary>
    public static long? GroupNumber(string groupCode)
    {
        var end = groupCode.Length;
        var start = end;
        while (start > 0 && char.IsAsciiDigit(groupCode[start - 1])) start--;
        return start == end || end - start > 18 ? null : long.Parse(groupCode.AsSpan(start, end - start));
    }

    /// <summary>
    /// Every field, one per line; an absent field is a NUL, which TryValidate keeps out of every value, so absent and empty never hash alike. The held recipe
    /// follows only when the request reports one, so a request without it hashes as it did before it existed (a stored M0 Track-in replays as the same).
    /// </summary>
    public static byte[] RequestHash(TrackInRequest r)
    {
        static string F(string? v) => v ?? "\0";
        var inputs = r.InputCodes is null ? "\0" : $"{r.InputCodes.Count}\n{string.Join('\n', r.InputCodes)}";
        var recipe = r.RecipeHeld is null && r.RecipeChecksum is null ? "" : string.Create(CultureInfo.InvariantCulture, $"\n{r.RecipeHeld}\n{r.RecipeChecksum}");
        return SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"TrackIn\n{r.TxnId}\n{r.EquipmentCode}\n{r.Seq}\n{r.LotCode}\n{r.OpId}\n{r.FactoryTs}\n{r.SlotNo}\n{F(r.CarrierCode)}\n{F(r.ToolCode)}\n{inputs}\n{F(r.NewUnitCode)}\n{F(r.GroupCode)}") + recipe));
    }

    public async Task<TxnOutcome> ExecuteAsync(TrackInRequest? request, CancellationToken ct)
    {
        if (!TryValidate(request, out var bad)) return new TxnOutcome.Invalid(bad);
        var r = request;
        var hash = RequestHash(r);
        var work = new LotTxn(TxnKinds.TrackIn, r.TxnId, r.EquipmentCode, r.Seq, r.LotCode, r.FactoryTs, hash,
            (conn, tx, stored) => ReplayAsync(conn, tx, stored, hash, r, ct),
            (conn, tx, _, _) => DecideAsync(conn, tx, r, ct));
        return await TxnRetry.RunAsync<TxnOutcome>("track-in", r.TxnId, log,
            () => EquipmentTxn.RunOnceAsync(dataSource, live, work, ct), message => new TxnOutcome.Unavailable(message), ct);
    }

    async Task<TxnVerdict> DecideAsync(NpgsqlConnection conn, NpgsqlTransaction tx, TrackInRequest r, CancellationToken ct)
    {
        // The decision row points at the operation, so an operation that is not in the table is a malformed request, not a decision.
        if (!await conn.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT EXISTS (SELECT 1 FROM mdm.operations WHERE op_id = @op)", new { op = (short)r.OpId }, tx, cancellationToken: ct)))
            return TxnVerdict.Refuse(new TxnOutcome.Invalid($"opId {r.OpId} 는 등록된 공정이 아닙니다. 공정 번호(P 번호의 숫자, 1~25)를 넣으세요."));

        var inputs = await TrackInInputCollector.CollectAsync(conn, tx, r, ct) with { AcceptUnreportedRecipe = options.AcceptUnreportedRecipe };
        foreach (var probe in _probes) await probe.AfterCollectAsync(conn, tx, r, ct);
        var verdict = TrackInEvaluator.Evaluate(inputs);
        var json = MesJson.Serialize(TrackInEvaluator.Answer(r.TxnId, inputs, verdict));
        return new TxnVerdict(json, verdict.Allow ? HandshakeDecision.Allow : HandshakeDecision.Reject, txnNo => WriteAsync(conn, tx, r, inputs, verdict, txnNo, ct));
    }

    async Task WriteAsync(NpgsqlConnection conn, NpgsqlTransaction tx, TrackInRequest r, TrackInInputs i, TrackInVerdict v, long txnNo, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object args) => new(sql, args, tx, cancellationToken: ct);
        var lotId = i.LotId;
        if (v.Allow && i.NewLot) lotId = await NewLot.CreateAsync(conn, tx, r, txnNo, ct);
        await DecisionLog.InsertAsync(conn, tx, v, txnNo, r, lotId, ct);

        if (!v.Allow)
        {
            // The Q-TIME Hold rule is shared with the Q-time watch (Plant.Mes.Quality.QTimeHold).
            if ((v.FailedMask & TrackInEvaluator.Bit(ReasonCodes.MaxTime)) != 0) await QTimeHold.PlaceAsync(conn, tx, r, i, ct);
            return;
        }

        var qty = i.NewLot ? NewLots.InitialQty(r.OpId) : i.LotQty!.Value;
        var runId = await conn.ExecuteScalarAsync<long>(Q("""
            INSERT INTO wip.step_results (lot_id, op_id, equipment_id, slot_no, recipe_id, tool_id, run_group_id, track_in_at, qty_in, in_txn_no)
            SELECT @lot, @op, equipment_id, @slot, @recipe, (SELECT tool_id FROM eqp.tools WHERE tool_code = @tool), @group, @at, @qty, @txnNo
            FROM mdm.equipment WHERE equipment_code = @eq
            RETURNING run_id
            """, new
        {
            lot = lotId, op = (short)r.OpId, slot = r.SlotNo, recipe = i.RecipeId, tool = i.CheckedOp == Op.Notching ? i.MountedTool : null,
            group = r.GroupCode is null ? null : GroupNumber(r.GroupCode), at = r.FactoryTs, qty, txnNo, eq = r.EquipmentCode,
        }));
        if (r.InputCodes is { Count: > 0 } codes)
            await conn.ExecuteAsync(Q(
                "INSERT INTO wip.run_inputs (run_id, input_unit_id) SELECT @run, unit_id FROM wip.units WHERE unit_code = ANY (@codes) ORDER BY unit_id",
                new { run = runId, codes = codes.Distinct().ToArray() }));
        // WMS (D6): a raw lot still in the warehouse leaves it with this Track-in, in this transaction (issued, line-side, a ledger row on this transaction).
        if (i.RawLots.Count > 0) await MaterialIssue.IssueAsync(conn, tx, i.RawLots.Select(l => l.UnitCode).ToList(), i.CheckedOp, r.FactoryTs, txnNo, ct);
        await conn.ExecuteAsync(Q("UPDATE wip.lots SET status = 'running' WHERE lot_id = @id", new { id = lotId }));
        await PlaceOnPortAsync(conn, tx, r, i, ct);
    }

    /// <summary>
    /// A single machine works the tray on its port (J20, J34). A tray a crane already put there stays as it is; a tray elsewhere is taken off that location
    /// and put on the port; a tray with no placement (off a conveyor, or a new P08 tray) is put on the port. Machines without a registered port place nothing.
    /// The port's advisory lock was taken by the collector, before it looked at the port.
    /// </summary>
    static async Task PlaceOnPortAsync(NpgsqlConnection conn, NpgsqlTransaction tx, TrackInRequest r, TrackInInputs i, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object args) => new(sql, args, tx, cancellationToken: ct);
        if (i.CarrierCode is not { } tray) return;
        var port = await conn.QuerySingleOrDefaultAsync<(int Id, string Type)?>(Q("""
            SELECT l.location_id, e.equipment_type FROM mcs.locations l JOIN mdm.equipment e ON e.equipment_code = @eq
            WHERE l.location_code = @code AND e.equipment_type = 'single'
            """, new { eq = r.EquipmentCode, code = TrackInInputCollector.PortCode(r.EquipmentCode) }));
        if (port is null) return;
        var carrier = await conn.ExecuteScalarAsync<int>(Q("SELECT carrier_id FROM wip.carriers WHERE carrier_code = @tray", new { tray }));
        var here = await conn.QuerySingleOrDefaultAsync<(long Placement, int Location)?>(Q(
            "SELECT placement_id, location_id FROM mcs.carrier_placements WHERE carrier_id = @carrier AND to_at IS NULL", new { carrier }));
        if (here?.Location == port.Value.Id) return;
        if (here is { } elsewhere)
            await conn.ExecuteAsync(Q("UPDATE mcs.carrier_placements SET to_at = @at WHERE placement_id = @id", new { at = r.FactoryTs, id = elsewhere.Placement }));
        await conn.ExecuteAsync(Q("INSERT INTO mcs.carrier_placements (carrier_id, location_id, from_at) VALUES (@carrier, @port, @at)",
            new { carrier, port = port.Value.Id, at = r.FactoryTs }));
    }

    /// <summary>
    /// Same txn_id seen before. recovery-matrix.md section 4 decides what a replay means, by the run's current state:
    /// refusal or run A (granted, not started) = stored bytes; R = ALREADY_RUNNING, no double start, stored ALLOW is not handed out;
    /// D or X = stored ALLOW plus revoked=true (the equipment treats it as a refusal). A replay writes nothing, so it adds no decision row.
    /// </summary>
    static async Task<TxnOutcome> ReplayAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, StoredTxn stored, byte[] hash, TrackInRequest r, CancellationToken ct)
    {
        // Same number, different content: a plain refusal. M3 recovery work will quarantine this case (recovery-matrix.md section 3).
        if (!TxnAnswers.SameRequest(stored, hash)) return Rejected(r, TxnAnswers.Conflict(r.TxnId));
        var original = JsonSerializer.Deserialize<TrackInResponse>(stored.Json, MesJson.Options)!;
        if (original.Decision != HandshakeDecision.Allow) return new TxnOutcome.Decided(stored.Json);

        var run = await conn.QueryFirstOrDefaultAsync<(string State, long? OutTxnNo)?>(new CommandDefinition(
            "SELECT run_state::text, out_txn_no FROM wip.step_results WHERE in_txn_no = @no", new { no = stored.TxnNo }, tx, cancellationToken: ct));
        switch (run?.State)
        {
            case RunState.Running:
                return Rejected(r, new Reason(ReasonCodes.AlreadyRunning, $"lot:{r.LotCode}", "run_state=R", "run_state=A"));
            case RunState.Done or RunState.Aborted:
                var by = run!.Value.OutTxnNo is { } no
                    ? await conn.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT txn_id FROM audit.txn_log WHERE txn_no = @no", new { no }, tx, cancellationToken: ct))
                    : null;
                return new TxnOutcome.Decided(MesJson.Serialize(original with { Revoked = true, RevokedBy = by }));
            default:
                return new TxnOutcome.Decided(stored.Json);
        }
    }

    static TxnOutcome.Decided Rejected(TrackInRequest r, Reason reason) =>
        new(MesJson.Serialize(new TrackInResponse(r.TxnId, HandshakeDecision.Reject, [reason], null)));
}
