using Dapper;
using Npgsql;
using ProvingLine.Contracts;

namespace Plant.Mes.TrackIn;

/// <summary>
/// audit.track_in_decisions: one row per decided Track-in, permission or refusal, in the transaction of its ledger row (A1 "기록 없는 허가는 만들지 않습니다").
/// A replay adds nothing: it never gets here. Wording version and bypass stay NULL until mdm.block_reasons and A6 exist (J28).
/// </summary>
public static class DecisionLog
{
    const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ"; // the alphabet of ck_track_in_decisions_code_format
    const long Space = 2_176_782_336;   // 36^6 codes
    const long Stride = 477_653_425;    // odd and not a multiple of 3, so coprime to 36^6 = 2^12 x 3^12: n -> n x Stride is a bijection of the code space
    const long Offset = 1_048_583;

    /// <summary>
    /// The phone number of a decision, "D-" + 6 characters [가정, J28]. A bijection of the ledger number, so it is unique while txn_no stays below 36^6
    /// (about 2.2 billion) and the same number always gives the same code: no clock, no random source, a lockstep run reproduces it.
    /// Consecutive decisions get codes that do not look alike, so a misheard digit does not land on the neighbour.
    /// </summary>
    public static string CodeFor(long txnNo)
    {
        var x = ((txnNo % Space + Space) % Space * Stride + Offset) % Space;
        Span<char> s = stackalloc char[8];
        s[0] = 'D';
        s[1] = '-';
        for (var i = 7; i >= 2; i--)
        {
            s[i] = Alphabet[(int)(x % 36)];
            x /= 36;
        }
        return new string(s);
    }

    public static async Task<long> InsertAsync(NpgsqlConnection c, NpgsqlTransaction tx, TrackInVerdict v, long txnNo, TrackInRequest r, long? lotId, CancellationToken ct) =>
        await c.ExecuteScalarAsync<long?>(new CommandDefinition("""
            INSERT INTO audit.track_in_decisions (decision_code, txn_no, lot_id, equipment_id, op_id, factory_at, result, primary_code, failed_mask, rule_version, inputs_json)
            SELECT @code, @txnNo, @lotId, equipment_id, @op, @at, @result, @primary, @mask, @rule, CAST(@json AS jsonb) FROM mdm.equipment WHERE equipment_code = @eq
            RETURNING decision_id
            """, new
        {
            code = CodeFor(txnNo), txnNo, lotId, op = (short)r.OpId, at = r.FactoryTs, result = v.Allow ? "OK" : "REJECT", primary = v.PrimaryCode, mask = v.FailedMask,
            rule = TrackInEvaluator.RuleVersion, json = v.InputsJson.ToJsonString(), eq = r.EquipmentCode,
        }, tx, cancellationToken: ct)) ?? throw new InvalidOperationException($"설비 {r.EquipmentCode}가 없어 판단 기록을 남기지 못했습니다.");
}
