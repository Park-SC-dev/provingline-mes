namespace E2E.Tests;

/// <summary>
/// Sorts a Gateway kill by what the Gateway was doing, from the two things a kill leaves behind: the newest spool row and the PLC bits.
/// Outside: no bit is up, nothing is in flight. BeforeStore: a record is on the wire and the Gateway has not stored it yet, so a restart simply reads it.
/// Partway: the Gateway had started on the record in flight: a row for it exists, or a Track-out Ack is still up behind a request that has gone. Only these exercise the restart's handling of half-done work.
/// scripts/gateway-landings.py rebuilds the table in docs/measurements/m0.md from the reports.
/// </summary>
public static class GatewayLanding
{
    public const string Outside = "outside", BeforeStore = "before-store", Partway = "partway";

    /// <param name="newestRow">"Kind/status", with "+answer" if it held MES's answer, or "no row".</param>
    /// <param name="bits">TrackInReq, TrackInAck, TrackOutReq, TrackOutAck as 0 or 1.</param>
    public static string Of(string newestRow, string bits)
    {
        if (bits.Length != 4) throw new ArgumentException($"비트 네 자리가 아닙니다: '{bits}'", nameof(bits));
        var (inReq, inAck, outReq, outAck) = (bits[0] == '1', bits[1] == '1', bits[2] == '1', bits[3] == '1');
        var row = newestRow.Split('/')[0];
        if (inReq) return row == "TrackIn" || outAck ? Partway : BeforeStore; // outAck: the Track-out before it is still being closed
        if (outReq) return row == "TrackOut" ? Partway : BeforeStore;
        if (inAck) return row == "Start" ? Partway : BeforeStore;             // the request fell, so the record on the wire is the Start
        return outAck ? Partway : Outside;
    }
}
