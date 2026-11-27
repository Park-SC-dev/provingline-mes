using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using ProvingLine.Contracts;

namespace Plant.Mes.Transactions;

/// <summary>The one serializer setting for every answer MES stores. Stored answers are replayed byte for byte, so every service must write them alike.</summary>
public static class MesJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
}

/// <summary>
/// The request checks every equipment transaction shares. A check returns what to fix, in Korean, or null; the first failing check wins,
/// so the order of the checks is part of the contract (tests pin the messages).
/// </summary>
public static class TxnChecks
{
    /// <summary>Bounds of the ops.factory_ts domain (db/migrations/0001_foundation.sql): one year before the factory start to ten years after.</summary>
    public const long MinFactoryTs = -31_536_000, MaxFactoryTs = 315_360_000;

    public const string EmptyBody = "요청 본문이 비어 있습니다. JSON 객체를 보내세요.";

    /// <summary>Null body, or the first failing check of <paramref name="check"/>. True means the request may go on and is not null.</summary>
    public static bool TryValidate<T>([NotNullWhen(true)] T? request, Func<T, string?> check, [NotNullWhen(false)] out string? error) where T : class
    {
        if (request is null)
        {
            error = EmptyBody;
            return false;
        }
        error = check(request);
        return error is null;
    }

    /// <summary>The common fields of a transaction on a lot (Track-in, Start, Track-out).</summary>
    public static string? Lot(string? txnId, string? equipmentCode, long seq, string? lotCode, int opId, long factoryTs) =>
        NoControlChars(("txnId", txnId), ("equipmentCode", equipmentCode), ("lotCode", lotCode))
        ?? (string.IsNullOrWhiteSpace(equipmentCode) ? "equipmentCode 가 비어 있습니다. 설비 코드를 넣으세요." : null)
        ?? (string.IsNullOrWhiteSpace(lotCode) ? "lotCode 가 비어 있습니다. lot 코드를 넣으세요." : null)
        ?? Seq(seq)
        ?? (opId <= 0 ? "opId 는 1 이상이어야 합니다. 공정 번호를 넣으세요." : null)
        ?? FactoryTs(factoryTs)
        ?? TxnId(txnId, equipmentCode, seq);

    /// <summary>
    /// The common fields of a transaction that names no lot and no operation (moves and equipment reports), with the same messages as Lot,
    /// and the optional codes it carries (Codes).
    /// </summary>
    public static string? Header(string? txnId, string? equipmentCode, long seq, long factoryTs, params (string Name, string? Value)[] codes) =>
        NoControlChars(("txnId", txnId), ("equipmentCode", equipmentCode))
        ?? Codes(codes)
        ?? (string.IsNullOrWhiteSpace(equipmentCode) ? "equipmentCode 가 비어 있습니다. 설비 코드를 넣으세요." : null)
        ?? Seq(seq)
        ?? FactoryTs(factoryTs)
        ?? TxnId(txnId, equipmentCode, seq);

    /// <summary>Optional codes: null is fine (the field is absent); empty, blank or with control characters is not.</summary>
    public static string? Codes(IEnumerable<(string Name, string? Value)> codes)
    {
        foreach (var (name, value) in codes)
            if (value is not null && (value.Length == 0 || value.Any(char.IsControl) || value.Any(char.IsWhiteSpace)))
                return $"{name} 에 빈 값이나 공백, 제어 문자가 들어 있습니다. 눈에 보이는 코드만 넣거나 칸을 빼세요.";
        return null;
    }

    static string? NoControlChars(params (string Name, string? Value)[] fields)
    {
        foreach (var (name, value) in fields)
            if (value is not null && value.Any(char.IsControl))
                return $"{name} 에 제어 문자(NUL, 줄바꿈 등)가 들어 있습니다. 눈에 보이는 문자만 넣으세요.";
        return null;
    }

    static string? Seq(long seq) => seq <= 0 ? "seq 는 1 이상이어야 합니다. 설비가 발행한 일련번호를 넣으세요." : null;

    // A wall-clock epoch value is the classic mistake.
    static string? FactoryTs(long factoryTs) => factoryTs is < MinFactoryTs or > MaxFactoryTs
        ? "factoryTs 는 공장 시각(공장 시작 0초 기준 초)이어야 합니다. 실제 시각(epoch)을 넣지 마세요." : null;

    static string? TxnId(string? txnId, string? equipmentCode, long seq)
    {
        var expected = $"{equipmentCode}:{seq:D6}";
        return txnId == expected ? null : $"txnId 형식이 맞지 않습니다. '{expected}' 처럼 '설비코드:seq(6자리 이상, 앞을 0으로 채움)'로 보내세요. 받은 값: '{txnId}'";
    }
}

/// <summary>The answers every equipment transaction shares: the report answer, the conflict refusal, and replay by request hash.</summary>
public static class TxnAnswers
{
    /// <summary>Same txn_id, different request: refuse, store nothing, change nothing.</summary>
    public static Reason Conflict(string txnId) => new(ReasonCodes.TxnConflict, $"txn:{txnId}", "request_hash=differs", "request_hash=same");

    /// <summary>A report answer (TxnResponse) as stored text: ACCEPT when nothing failed, else REJECT with the reasons.</summary>
    public static string Report(string txnId, IReadOnlyList<Reason> reasons) =>
        MesJson.Serialize(new TxnResponse(txnId, reasons.Count == 0 ? TxnDecision.Accept : TxnDecision.Reject, reasons));

    public static bool SameRequest(StoredTxn stored, byte[] hash) => stored.Hash.AsSpan().SequenceEqual(hash);

    /// <summary>Same number, same content: the stored bytes. Same number, different content: the refusal <paramref name="answer"/> builds from the conflict reason, stored nowhere.</summary>
    public static TxnOutcome ReplayByHash(StoredTxn stored, byte[] hash, string txnId, Func<Reason, string> answer) =>
        new TxnOutcome.Decided(SameRequest(stored, hash) ? stored.Json : answer(Conflict(txnId)));

    /// <summary>ReplayByHash for a transaction answered with a TxnResponse.</summary>
    public static TxnOutcome ReplayReport(StoredTxn stored, byte[] hash, string txnId) =>
        ReplayByHash(stored, hash, txnId, conflict => Report(txnId, [conflict]));
}
