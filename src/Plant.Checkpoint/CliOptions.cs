namespace Plant.Checkpoint;

/// <summary>--name value pairs. Anything else is refused with a sentence: an option with its value missing would otherwise run with the default and look like it worked.</summary>
public static class CliOptions
{
    public static Dictionary<string, string> Parse(IReadOnlyList<string> args)
    {
        var o = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || args[i].Length == 2)
                throw new CheckpointRefusedException($"'{args[i]}' 는 옵션이 아닙니다. --이름 값 형태로 쓰세요.");
            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new CheckpointRefusedException($"{args[i]} 에 값이 없습니다. {args[i]} <값> 형태로 쓰세요.");
            if (!o.TryAdd(args[i][2..], args[i + 1]))
                throw new CheckpointRefusedException($"{args[i]} 를 두 번 썼습니다. 한 번만 쓰세요.");
        }
        return o;
    }
}
