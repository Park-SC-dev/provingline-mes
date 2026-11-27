namespace FactorySim.Kernel;

/// <summary>
/// The independent ledger next to a restored state must have exactly the lines the state counted. More lines means the file is from later than the state; fewer means it lost some.
/// Either way the comparison against MES would be wrong from the first line on, so the restore stops instead (checkpoint.md section 7: nothing is fixed by hand).
/// </summary>
public static class LedgerCount
{
    public static long Of(string path)
    {
        if (!File.Exists(path)) return 0;
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new StreamReader(f);
        long n = 0;
        while (r.ReadLine() is not null) n++;
        return n;
    }

    /// <summary>Null when they agree.</summary>
    public static string? Mismatch(string path, long expected) =>
        Of(path) is var have && have == expected ? null
            : $"독립 원장 {path} 이 {have}줄인데 체크포인트는 {expected}줄을 기록했습니다. 원장과 상태가 다른 시점의 것입니다. 체크포인트를 다시 복원하세요.";
}
