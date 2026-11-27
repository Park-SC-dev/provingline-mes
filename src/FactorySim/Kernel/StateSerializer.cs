using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using FactorySim.Equipment;

namespace FactorySim.Kernel;

/// <summary>The one writer of JSON that gets hashed or stored: keys sorted, fractions with six places, nothing that depends on the order a dictionary was filled in.</summary>
public static class Canonical
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Json(object? value) => Encoding.UTF8.GetString(Bytes(value));

    public static byte[] Bytes(object? value)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = Options.Encoder, SkipValidation = true }))
            Write(w, JsonSerializer.SerializeToElement(value, Options));
        return buffer.ToArray();
    }

    static void Write(Utf8JsonWriter w, JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                foreach (var p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    w.WritePropertyName(p.Name);
                    Write(w, p.Value);
                }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var item in e.EnumerateArray()) Write(w, item);
                w.WriteEndArray();
                break;
            case JsonValueKind.Number when e.GetRawText().AsSpan().IndexOfAny('.', 'e', 'E') >= 0:
                w.WriteRawValue(e.GetDouble().ToString("F6", CultureInfo.InvariantCulture), skipInputValidation: true);
                break;
            default:
                e.WriteTo(w);
                break;
        }
    }
}

/// <summary>A PLC as a checkpoint stores it: the raw arrays. This is the retained memory of the real thing.</summary>
public sealed record PlcImage(bool[] Bits, ushort[] Words);

public sealed record EquipmentSnapshot(string Code, MachineState Machine, PlcImage Plc);

/// <summary>Where the global numbers stand: trays released, and the next coil, stack and cell number, null where none was ever issued. LineState.Ids has every kind.</summary>
public sealed record IdPositions(long Tray, long? Coil, long? Stack, long? Cell);

public sealed record LedgerPosition(long Lines);

public sealed record EventPosition(long Lines, string Hash);

/// <summary>
/// Everything the simulator holds (checkpoint.md section 2). Absent names what the spec lists and this milestone does not have, with the reason, so nobody reads a missing section as an empty factory.
/// Line is where every tray and electrode item is, the queues, the lots and coils left.
/// </summary>
public sealed record FactoryState(
    int Format, ScenarioConfig Scenario, SchedulerState Clock, IReadOnlyList<EquipmentSnapshot> Equipment, IdPositions Ids,
    IReadOnlyDictionary<string, RngState> Rng, LedgerPosition Ledger, EventPosition Events, IReadOnlyDictionary<string, string> Absent, FactorySim.Line.LineState? Line = null);

/// <summary>Not this format, or not a state at all. There is no converter on purpose: an old checkpoint is made again.</summary>
public sealed class StateFormatException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>factorysim.state.json.gz: canonical JSON, gzip. The same state gives the same bytes.</summary>
public static class StateSerializer
{
    /// <summary>
    /// Raise this when the shape or the meaning changes. Old checkpoints are then refused and made again (checkpoint.md section 4).
    /// 2: the machine stores its start time, and a planned process end names its lot.
    /// 3: the M1 line: every machine of the scenario, the line state (trays, items, queues, lots, coils, numbers), the scenario by name and configuration hash.
    /// 4: the cell physics (M2): line_state.physics (die strokes, coil and stack truth), a tray's phys record, an item's loading, the physics configuration hash.
    /// 5: a machine's uses since its last PM (line_state.machines.*.uses, P10's horn wear).
    /// 6: a long machine's slot keeps when its Track-in was allowed (line_state.machines.*.slots.*.started_at, the aging Track-out's stay).
    /// </summary>
    public const int Format = 6;

    public static string ToJson(FactoryState state) => Canonical.Json(state);

    public static byte[] Pack(FactoryState state) => Gzip(Canonical.Bytes(state));

    public static FactoryState Unpack(byte[] packed)
    {
        FactoryState? state;
        try { state = JsonSerializer.Deserialize<FactoryState>(Gunzip(packed), Canonical.Options); }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
            throw new StateFormatException("시뮬레이터 상태 파일을 읽지 못했습니다. 체크포인트를 다시 만드세요.", e);
        }
        if (state is null) throw new StateFormatException("시뮬레이터 상태 파일을 읽지 못했습니다. 체크포인트를 다시 만드세요.");
        if (state.Format != Format)
            throw new StateFormatException($"시뮬레이터 상태 형식이 {state.Format}판이라 이 코드({Format}판)가 읽지 않습니다. 변환하지 않습니다. 체크포인트를 다시 만드세요.");
        return state;
    }

    /// <summary>Gzip with a fixed header: no file name and no time in it.</summary>
    public static byte[] Gzip(byte[] data)
    {
        using var buffer = new MemoryStream();
        using (var gz = new GZipStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true)) gz.Write(data);
        return buffer.ToArray();
    }

    public static byte[] Gunzip(byte[] packed)
    {
        using var input = new GZipStream(new MemoryStream(packed), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }
}
