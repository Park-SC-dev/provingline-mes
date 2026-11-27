using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OnCall.Escalation;
using ProvingLine.Contracts;

namespace OnCall.Calls;

/// <summary>
/// What a call is about: the page's machine and operation (spoken codes are often garbled, so tools fall back to these) and when it stopped.
/// </summary>
public sealed record CallContext(long CallId, long PageId, short PersonId, string Language, string EquipmentCode, string OpCode, long DownAt);

/// <summary>
/// The six tools of spec 6.2: five reads over Plant.Api GET and the roster, and record_response, which writes only the oncall tables through
/// the escalation engine. No tool operates equipment. Results are compact JSON of at most <see cref="MaxBytes"/> bytes; every since-like
/// factory time gets a matching *Seconds duration (asOf − since) so the grounding guard can check spoken minutes and hours (spec D1).
/// </summary>
public sealed partial class CallTools(IMesReader mes, PageStore store, EscalationEngine engine, TimeProvider time, ILogger<CallTools> log)
{
    public const int MaxBytes = 2048;
    const int WaitingLotLimit = 10;
    const string Unavailable = """{"error":"unavailable"}""";

    /// <summary>What record_response accepts (spec 6.2); no_answer and failed are the call's own endings, not the person's answer.</summary>
    public static readonly IReadOnlySet<string> PersonOutcomes = new HashSet<string>(StringComparer.Ordinal) { "acknowledged", "en_route", "declined", "need_help" };

    public IReadOnlyList<ToolSpec> Specs { get; } =
    [
        Spec("get_equipment_status", "State of one machine: status, how long in it (elapsedSeconds), communication state and the lot on it. Defaults to the machine this call is about.",
            """{"type":"object","properties":{"code":{"type":"string","description":"Equipment code, e.g. NOTCH-C2. Omit for the machine of this call."}}}"""),
        Spec("get_operation", "One operation: its name, lot counts (waiting, running, held) and the state of each machine. Defaults to the operation of this call.",
            """{"type":"object","properties":{"op_code":{"type":"string","description":"Operation code P01..P25. Omit for the operation of this call."}}}"""),
        Spec("get_waiting_lots", "The 10 lots that have waited longest at an operation, with how long each has waited (elapsedSeconds). Defaults to the operation of this call.",
            """{"type":"object","properties":{"op_code":{"type":"string","description":"Operation code P01..P25. Omit for the operation of this call."}}}"""),
        Spec("get_line_alerts", "Everything on the line that needs a person now (stopped machines, long queues, holds).",
            """{"type":"object","properties":{}}"""),
        Spec("get_contacts", "Who is on duty now for an operation, ranks 1 to 3: name, language and whether they stand in for the owner. Defaults to the operation of this call.",
            """{"type":"object","properties":{"op_code":{"type":"string","description":"Operation code P01..P25. Omit for the operation of this call."}}}"""),
        Spec("record_response", "Records the person's answer to this page. acknowledged: they take it; en_route: they are going to the machine; declined or need_help: the next rank is paged.",
            """{"type":"object","properties":{"outcome":{"type":"string","enum":["acknowledged","en_route","declined","need_help"]},"eta_minutes":{"type":"integer","description":"Minutes until they arrive, when they said so."}},"required":["outcome"]}"""),
    ];

    /// <summary>Runs one tool. An unknown name, bad arguments or a failing Plant.Api give {"error":"unavailable"}, never an exception.</summary>
    public async Task<ToolResult> ExecuteAsync(ToolCall call, CallContext ctx, CancellationToken ct)
    {
        try
        {
            var args = Args(call.Args);
            JsonObject? result = call.Name switch
            {
                "get_equipment_status" => await EquipmentAsync(Str(args, "code"), ctx, ct),
                "get_operation" => await OperationAsync(Str(args, "op_code"), ctx, ct),
                "get_waiting_lots" => await WaitingLotsAsync(Str(args, "op_code"), ctx, ct),
                "get_line_alerts" => await LineAlertsAsync(ct),
                "get_contacts" => await ContactsAsync(Str(args, "op_code"), ctx, ct),
                "record_response" => await RecordAsync(args, ctx, ct),
                _ => null,
            };
            return new ToolResult(call.Name, result is null ? Unavailable : Capped(result));
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("통화 {CallId}: 도구 {Tool}을(를) 실행하지 못했습니다({Error}).", ctx.CallId, call.Name, e.GetType().Name);
            return new ToolResult(call.Name, Unavailable);
        }
    }

    async Task<JsonObject?> EquipmentAsync(string? code, CallContext ctx, CancellationToken ct)
    {
        var asked = code?.Trim().ToUpperInvariant();
        var machine = (string.IsNullOrEmpty(asked) || asked == ctx.EquipmentCode ? null : await mes.EquipmentAsync(asked, ct))
            ?? await mes.EquipmentAsync(ctx.EquipmentCode, ct);
        if (machine is null) return null;
        return WithDurations(new JsonObject
        {
            ["asOf"] = machine.AsOf, ["code"] = machine.Code, ["opCode"] = machine.OpCode, ["opName"] = machine.OpNameKo,
            ["status"] = machine.Status, ["commStatus"] = machine.CommStatus, ["since"] = machine.Since,
            ["currentLot"] = machine.CurrentLot, ["currentSince"] = machine.CurrentSince,
        }, machine.AsOf);
    }

    async Task<JsonObject?> OperationAsync(string? opCode, CallContext ctx, CancellationToken ct)
    {
        if (await OpAsync(opCode, ctx, ct) is not { } d) return null;
        return WithDurations(new JsonObject
        {
            ["asOf"] = d.AsOf, ["opCode"] = d.Op.OpCode, ["name"] = d.Op.NameKo,
            ["lots"] = d.Op.Lots, ["waiting"] = d.Op.Waiting, ["running"] = d.Op.Running, ["held"] = d.Op.Held,
            ["equipmentCount"] = d.Op.Equipment, ["equipmentRunning"] = d.Op.EquipmentRunning, ["equipmentStopped"] = d.Op.EquipmentStopped,
            ["oldestWaitSince"] = d.Op.OldestWaitSince,
            ["equipment"] = new JsonArray(d.Equipment.Select(e => (JsonNode)new JsonObject
            {
                ["code"] = e.Code, ["status"] = e.Status, ["commStatus"] = e.CommStatus, ["since"] = e.Since,
                ["currentLot"] = e.CurrentLot, ["currentSince"] = e.CurrentSince,
            }).ToArray()),
        }, d.AsOf);
    }

    async Task<JsonObject?> WaitingLotsAsync(string? opCode, CallContext ctx, CancellationToken ct)
    {
        if (await OpAsync(opCode, ctx, ct) is not { } d) return null;
        var lots = d.Lots.Where(l => l.Status == "waiting").OrderBy(l => l.Since).ThenBy(l => l.LotCode, StringComparer.Ordinal).Take(WaitingLotLimit).ToList();
        return WithDurations(new JsonObject
        {
            ["asOf"] = d.AsOf, ["opCode"] = d.Op.OpCode, ["name"] = d.Op.NameKo, ["waitingCount"] = d.Op.Waiting,
            ["lots"] = new JsonArray(lots.Select(l => (JsonNode)new JsonObject
            {
                ["lotCode"] = l.LotCode, ["qty"] = l.Qty, ["location"] = l.Location, ["since"] = l.Since,
            }).ToArray()),
        }, d.AsOf);
    }

    async Task<JsonObject> LineAlertsAsync(CancellationToken ct)
    {
        var o = await mes.OverviewAsync(ct);
        return WithDurations(new JsonObject
        {
            ["asOf"] = o.AsOf,
            ["alerts"] = new JsonArray(o.Alerts.Select(a => (JsonNode)new JsonObject
            {
                ["kind"] = a.Kind, ["severity"] = a.Severity, ["opCode"] = a.OpCode, ["subject"] = a.Subject, ["detail"] = a.Detail, ["since"] = a.Since,
            }).ToArray()),
        }, o.AsOf);
    }

    /// <summary>Ranks 1 to 3 as the roster resolves them now; the page's own machine rule counts for the page's operation. Never phone numbers.</summary>
    async Task<JsonObject> ContactsAsync(string? opCode, CallContext ctx, CancellationToken ct)
    {
        var op = NormaliseOp(opCode) ?? ctx.OpCode;
        var equipment = op == ctx.OpCode ? ctx.EquipmentCode : "";
        var now = time.GetUtcNow();
        var rows = await store.CoverageAsync(ct);
        var people = await store.StaffAsync(ct);
        var shifts = await store.ShiftsAtAsync(now, ct);
        var contacts = new JsonArray();
        for (var rank = 1; rank <= Coverage.LastRank; rank++)
            if (Coverage.Resolve(rows, people, shifts, equipment, op, rank, now) is { } duty)
                contacts.Add(new JsonObject { ["rank"] = rank, ["name"] = duty.Name, ["language"] = duty.Language, ["substitute"] = duty.Substitute });
        return new JsonObject { ["opCode"] = op, ["contacts"] = contacts };
    }

    async Task<JsonObject?> RecordAsync(JsonElement args, CallContext ctx, CancellationToken ct)
    {
        var outcome = Str(args, "outcome");
        if (outcome is null || !PersonOutcomes.Contains(outcome)) throw new ArgumentException("outcome");
        int? eta = null;
        if (args.TryGetProperty("eta_minutes", out var e) && e.ValueKind != JsonValueKind.Null)
        {
            if (e.ValueKind != JsonValueKind.Number || !e.TryGetDouble(out var v) || v < 0 || v > 1_440 || v != Math.Floor(v)) throw new ArgumentException("eta_minutes");
            eta = (int)v;
        }
        // Only this call may answer for the page: once it has ended (resolved, acknowledged in the inbox, ...) nothing is recorded.
        if (await store.CallAsync(ctx.CallId, ct) is not { Outcome: null }) return null;
        // Not cancellable: once the page moves, the call service must see "recorded" so it logs the exchange (CallService.TurnAsync).
        if (!await engine.ApplyOutcomeAsync(ctx.PageId, outcome, CancellationToken.None)) return null;
        return new JsonObject { ["recorded"] = true, ["outcome"] = outcome, ["etaMinutes"] = eta };
    }

    /// <summary>The asked operation when Plant.Api knows it, else the call's operation (a garbled or missing code).</summary>
    async Task<FloorOpDetail?> OpAsync(string? opCode, CallContext ctx, CancellationToken ct)
    {
        var asked = NormaliseOp(opCode);
        return (asked is null || asked == ctx.OpCode ? null : await mes.OpAsync(asked, ct)) ?? await mes.OpAsync(ctx.OpCode, ct);
    }

    /// <summary>"p7", "P07", "P 07" → "P07"; anything that is not P01..P25 → null.</summary>
    public static string? NormaliseOp(string? opCode)
    {
        if (opCode is null) return null;
        var m = OpRx().Match(opCode.Replace(" ", "", StringComparison.Ordinal));
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) && n is >= 1 and <= 25 ? $"P{n:00}" : null;
    }

    [GeneratedRegex(@"^[Pp]0*(\d{1,2})$")]
    private static partial Regex OpRx();

    static readonly IReadOnlyDictionary<string, string> DurationNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["since"] = "elapsedSeconds",
        ["currentSince"] = "currentRunSeconds",
        ["oldestWaitSince"] = "oldestWaitSeconds",
    };

    /// <summary>Puts a *Seconds duration (asOf − since, never negative) right after every since-like field, at any depth.</summary>
    static JsonObject WithDurations(JsonObject root, long asOf)
    {
        Walk(root);
        return root;

        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (var (name, value) in o.ToList())
                    {
                        if (name.EndsWith("Since", StringComparison.Ordinal) || name == "since")
                        {
                            if (value is JsonValue v && v.TryGetValue<long>(out var since))
                            {
                                var durationName = DurationNames.TryGetValue(name, out var n) ? n : name[..^"Since".Length] + "Seconds";
                                o.Insert(o.IndexOf(name) + 1, durationName, Math.Max(0, asOf - since));
                            }
                        }
                        else Walk(value);
                    }
                    break;
                case JsonArray a:
                    foreach (var item in a) Walk(item);
                    break;
            }
        }
    }

    /// <summary>
    /// The JSON within <see cref="MaxBytes"/>, still valid: the last items of the longest array go first, and its parent gets
    /// "{name}Dropped" with how many went. Unavailable when no array is left to shorten.
    /// </summary>
    static string Capped(JsonObject root)
    {
        var json = root.ToJsonString();
        while (Encoding.UTF8.GetByteCount(json) > MaxBytes)
        {
            var longest = Arrays(root).Where(x => x.Array.Count > 0).MaxBy(x => x.Array.Count);
            if (longest.Array is null) return Unavailable;
            longest.Array.RemoveAt(longest.Array.Count - 1);
            var key = longest.Name + "Dropped";
            longest.Parent[key] = (longest.Parent[key]?.GetValue<int>() ?? 0) + 1;
            json = root.ToJsonString();
        }
        return json;
    }

    static IEnumerable<(JsonObject Parent, string Name, JsonArray Array)> Arrays(JsonObject o)
    {
        foreach (var (name, value) in o.ToList())
        {
            if (value is JsonArray a)
            {
                yield return (o, name, a);
                foreach (var child in a.OfType<JsonObject>())
                    foreach (var inner in Arrays(child)) yield return inner;
            }
            else if (value is JsonObject child)
                foreach (var inner in Arrays(child)) yield return inner;
        }
    }

    static JsonElement Args(JsonElement args) => args.ValueKind switch
    {
        JsonValueKind.Object => args,
        JsonValueKind.Undefined or JsonValueKind.Null => JsonDocument.Parse("{}").RootElement,
        _ => throw new ArgumentException("arguments must be an object"),
    };

    static string? Str(JsonElement args, string name) =>
        args.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Null => null,
            _ => throw new ArgumentException(name),
        } : null;

    static ToolSpec Spec(string name, string description, string schema) => new(name, description, JsonDocument.Parse(schema).RootElement.Clone());
}
