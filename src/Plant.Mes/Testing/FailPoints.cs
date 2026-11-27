#if PL_FAILPOINTS
using System.Diagnostics;
using System.Globalization;

namespace Plant.Mes.Testing;

/// <summary>
/// Kill points for tests/E2E.Tests/CrashInjectionTests.cs. This file compiles only in the Fault configurations. Release has no such type and reads no such variable.
/// PL_FAILPOINT=after_commit_before_response:n kills the process at the nth commit since it started, counting only commits this process made (a replay commits nothing).
/// PL_FAILPOINT_KIND=TrackIn|Start|TrackOut counts only that kind. PL_FAILPOINT_LOG=path appends "kind txnId" just before the kill, the proof that the point was reached.
/// The kill is the process's own SIGKILL: no shutdown, no flush, no response, as with kill -9. A bad value or kind stops the process at startup instead of never firing.
/// </summary>
public static class FailPoints
{
    public const string AfterCommitBeforeResponse = "after_commit_before_response";
    static readonly string[] Kinds = [ProvingLine.Contracts.TxnKinds.TrackIn, ProvingLine.Contracts.TxnKinds.Start, ProvingLine.Contracts.TxnKinds.TrackOut];

    static string? _point, _kind, _log;
    static long _at, _hits;

    public static void Arm()
    {
        if (Environment.GetEnvironmentVariable("PL_FAILPOINT") is not { Length: > 0 } value) return;
        var parts = value.Split(':');
        if (parts is not [AfterCommitBeforeResponse, var n] || !long.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out _at) || _at < 1)
            throw new InvalidOperationException($"PL_FAILPOINT 값을 읽지 못했습니다: '{value}'. '{AfterCommitBeforeResponse}:<1 이상의 수>' 형식으로 넣으세요.");
        _kind = Environment.GetEnvironmentVariable("PL_FAILPOINT_KIND") is { Length: > 0 } k ? k : null;
        if (_kind is not null && !Kinds.Contains(_kind))
            throw new InvalidOperationException($"PL_FAILPOINT_KIND 값을 읽지 못했습니다: '{_kind}'. {string.Join(", ", Kinds)} 중 하나를 넣거나 비워 두세요.");
        _log = Environment.GetEnvironmentVariable("PL_FAILPOINT_LOG") is { Length: > 0 } l ? l : null;
        _point = parts[0];
    }

    public static void Hit(string point, string kind, string txnId)
    {
        if (point != _point || (_kind is not null && _kind != kind)) return;
        if (Interlocked.Increment(ref _hits) != _at) return;
        if (_log is not null) File.AppendAllText(_log, $"{kind} {txnId}\n");
        Process.GetCurrentProcess().Kill();
        Thread.Sleep(Timeout.Infinite); // nothing after this line may run
    }
}
#endif
