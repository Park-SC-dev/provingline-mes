using System.Security.Cryptography;

namespace FactorySim.Kernel;

/// <summary>A state taken from the drop, with the SHA-256 of its bytes: the manifest's hash of factorysim.state.json.gz, which is how the cross-check and FactorySim agree on what was restored.</summary>
public sealed record DroppedState(FactoryState State, string Sha256);

/// <summary>
/// How a restored state reaches a live FactorySim, and the two files that keep it honest.
/// The restore puts the state here; the next start loads it once and renames it.
/// The pass file is written only by a cross-check that passed, and names the state it checked: without it a restored line does not start (checkpoint.md section 5 steps 8 and 9).
/// The active file says a restored line still has work. It is written by the restore and removed only when the line is done, so a restart in between refuses instead of quietly
/// coming back as a fresh line that has lost the unit in process, the waiting units and the planned arrivals.
/// A file that cannot be read stops the start: running on as if nothing was restored would be silently wrong.
/// </summary>
public static class RestoreDrop
{
    public static string PathIn(string home) => Path.Combine(home, "factorysim", "restore.state.json.gz");
    public static string PassPath(string home) => Path.Combine(home, "factorysim", "crosscheck.passed");
    public static string ActivePath(string home) => Path.Combine(home, "factorysim", "restored-line.active");
    /// <summary>Written by scripts/demo-busy.sh after a lockstep fill (keep the two paths in step); ./demo reset deletes the folder.</summary>
    public static string LockstepPath(string home) => Path.Combine(home, "factorysim", "lockstep-history");

    public static void MarkLockstepHistory(string home)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LockstepPath(home))!);
        File.WriteAllText(LockstepPath(home), "lockstep\n");
    }

    /// <summary>Restore side. Any pass from an earlier restore goes first, so it can never be taken for this one.</summary>
    public static void Put(string home, byte[] packedState)
    {
        var path = PathIn(home);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Delete(PassPath(home));
        File.WriteAllBytes(path, packedState);
        File.WriteAllText(ActivePath(home), Sha(packedState) + "\n");
        File.Delete(LockstepPath(home)); // the restored state is the history now
    }

    public static DroppedState? Take(string home)
    {
        var path = PathIn(home);
        if (!File.Exists(path)) return null;
        var bytes = File.ReadAllBytes(path);
        var state = StateSerializer.Unpack(bytes);
        File.Move(path, path + ".loaded", overwrite: true);
        return new DroppedState(state, Sha(bytes));
    }

    /// <summary>Cross-check side, on a pass only.</summary>
    public static void Pass(string home, string stateSha256) => File.WriteAllText(PassPath(home), stateSha256 + "\n");

    public static void ClearPass(string home) => File.Delete(PassPath(home));

    /// <summary>Null when the line may start. Otherwise why not, in words.</summary>
    public static string? WhyNotStart(string home, string loadedSha256)
    {
        var path = PassPath(home);
        if (!File.Exists(path)) return "교차 검사를 통과하지 않은 복원입니다. './demo checkpoint check <이름>' 이 통과해야 시작합니다.";
        return File.ReadAllText(path).Trim() == loadedSha256 ? null : "교차 검사 통과 기록이 지금 불러온 상태의 것이 아닙니다. './demo checkpoint check <이름>' 을 다시 실행하세요.";
    }

    /// <summary>Null when a start with no drop may go on as a fresh line. Otherwise why not.</summary>
    public static string? WhyNotFreshStart(string home) =>
        File.Exists(ActivePath(home))
            ? $"복원한 라인이 일을 끝내기 전에 FactorySim이 다시 시작됐습니다. 진행 중인 물건, 대기 물건, 예정된 도착은 이어 갈 수 없습니다. 새 라인으로 조용히 바꾸지 않고 시작하지 않습니다. './demo checkpoint restore <이름> --yes' 로 다시 복원하거나 './demo reset --yes' 를 실행하세요. ({ActivePath(home)})"
            : File.Exists(LockstepPath(home))
                ? $"데이터베이스에 lockstep으로 채운 이력(scripts/demo-busy.sh)이 있어 새 라인을 시작하지 않습니다. 새 라인은 공장 시각 0부터 같은 거래 번호와 lot 번호를 다시 써서 이력과 어긋납니다. 화면만 보려면 './demo start --no-line', 라인을 돌리려면 './demo reset --yes' 후 './demo start' 를 쓰세요. ({LockstepPath(home)})"
                : null;

    /// <summary>The restored line did all it brought. From here a restart may go on as a fresh line.</summary>
    public static void Done(string home) => File.Delete(ActivePath(home));

    static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
