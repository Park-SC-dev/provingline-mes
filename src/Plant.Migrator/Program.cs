using Npgsql;
using Plant.Migrator;

// Usage: Plant.Migrator <bootstrap|migrate|lint> <connection string> [migrations dir]
if (args.Length < 2 || args[0] is not ("bootstrap" or "migrate" or "lint"))
{
    Console.Error.WriteLine("사용법: Plant.Migrator bootstrap|migrate|lint <연결 문자열> [roles.sql 또는 마이그레이션 폴더]");
    return 2;
}
try
{
    if (args[0] == "bootstrap")
    {
        await MigrationRunner.BootstrapRolesAsync(args[1], args.Length > 2 ? args[2] : "db/bootstrap/roles.sql");
        Console.WriteLine("역할 준비 완료.");
        return 0;
    }
    if (args[0] == "migrate")
    {
        var done = await MigrationRunner.ApplyAsync(args[1], args.Length > 2 ? args[2] : "db/migrations");
        Console.WriteLine(done.Count == 0 ? "적용할 마이그레이션이 없습니다." : "적용: " + string.Join(", ", done));
        return 0;
    }
    await using var conn = new NpgsqlConnection(args[1]);
    await conn.OpenAsync();
    var violations = await SchemaLint.RunAsync(conn);
    foreach (var x in violations) Console.WriteLine(x);
    Console.WriteLine(violations.Count == 0 ? "린트 통과" : $"린트 실패 {violations.Count}건");
    return violations.Count == 0 ? 0 : 1;
}
catch (Exception e) when (e is MigrationHashMismatchException or MigrationOrderException) { Console.Error.WriteLine(e.Message); return 3; }
