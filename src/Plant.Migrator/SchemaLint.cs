using Dapper;
using Npgsql;

namespace Plant.Migrator;

public sealed record LintViolation(string Rule, string Object, string Detail)
{
    public override string ToString() => $"{Rule} {Object} {Detail}".TrimEnd();
}

/// <summary>Schema rules (naming) and the data dictionary lint. Reads the catalog; does not change anything.</summary>
public static class SchemaLint
{
    public static readonly string[] ProductSchemas = ["ops", "mdm", "wip", "qual", "eqp", "audit", "mcs", "inv", "ui", "oncall"];
    public const int MinCommentLength = 14;

    const string Tables = """
        SELECT c.oid, n.nspname || '.' || c.relname AS name, c.relname
        FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = ANY(@schemas) AND c.relkind IN ('r','p') AND NOT c.relispartition
        """;

    public static async Task<IReadOnlyList<LintViolation>> RunAsync(NpgsqlConnection conn, IEnumerable<string>? schemas = null)
    {
        var p = new { schemas = (schemas ?? ProductSchemas).ToArray(), min = MinCommentLength };
        var v = new List<LintViolation>();
        async Task Add(string rule, string sql)
        {
            foreach (var r in await conn.QueryAsync<(string obj, string detail)>(sql, p)) v.Add(new LintViolation(rule, r.obj, r.detail));
        }

        await Add("L1-table-comment", $"""
            SELECT t.name, 'COMMENT 없음 또는 {MinCommentLength}자 미만' FROM ({Tables}) t
            WHERE length(coalesce(obj_description(t.oid, 'pg_class'), '')) < @min
            """);
        await Add("L2-column-comment", $"""
            SELECT t.name || '.' || a.attname, 'COMMENT 없음 또는 {MinCommentLength}자 미만' FROM ({Tables}) t
            JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum > 0 AND NOT a.attisdropped
            WHERE length(coalesce(col_description(t.oid, a.attnum), '')) < @min
            """);
        // Every table is described in ops.table_catalog (the grants and the data dictionary come from it), and every catalog row of a linted schema names a real table.
        await Add("L3-table-meta", $"""
            SELECT t.name, 'ops.table_catalog 행 없음' FROM ({Tables}) t
            WHERE NOT EXISTS (SELECT 1 FROM ops.table_catalog k WHERE k.table_name = t.name)
            UNION ALL
            SELECT k.table_name, '카탈로그 행이 가리키는 표가 없음' FROM ops.table_catalog k
            WHERE split_part(k.table_name, '.', 1) = ANY(@schemas) AND NOT EXISTS (SELECT 1 FROM ({Tables}) t WHERE t.name = k.table_name)
            """);
        await Add("L4-primary-key", $"""
            SELECT t.name, 'PK 없음' FROM ({Tables}) t
            WHERE NOT EXISTS (SELECT 1 FROM pg_constraint c WHERE c.conrelid = t.oid AND c.contype = 'p')
            """);
        await Add("L5-identifier", $"""
            SELECT t.name, '표 이름은 소문자 snake_case' FROM ({Tables}) t WHERE t.relname !~ '^[a-z][a-z0-9_]*$'
            UNION ALL
            SELECT t.name || '.' || a.attname, '칸 이름은 소문자 snake_case' FROM ({Tables}) t
            JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum > 0 AND NOT a.attisdropped
            WHERE a.attname !~ '^[a-z][a-z0-9_]*$'
            """);
        await Add("L5-time-columns", $"""
            SELECT t.name || '.' || a.attname, format_type(a.atttypid, a.atttypmod) || ' : _at, _from, _to 는 ops.factory_ts, _wall 은 timestamptz 이고 timestamp, json, money, date 는 금지'
            FROM ({Tables}) t JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum > 0 AND NOT a.attisdropped
            WHERE (a.attname ~ '(_at|_from|_to)$' AND format_type(a.atttypid, a.atttypmod) NOT IN ('ops.factory_ts'))
               OR (a.attname ~ '_wall$' AND a.atttypid <> 'timestamptz'::regtype)
               OR (a.atttypid = 'timestamptz'::regtype AND a.attname !~ '_wall$')
               OR a.atttypid IN ('timestamp'::regtype, 'json'::regtype, 'money'::regtype, 'date'::regtype)
            """);
        await Add("L6-status-check", $"""
            SELECT t.name || '.' || a.attname, '상태 칸에 CHECK 없음' FROM ({Tables}) t
            JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum > 0 AND NOT a.attisdropped
            WHERE a.attname ~ '(^status$|_status$|_state$)' AND t.relname <> 'state_transitions' -- the transition table holds the allowed values itself
              AND NOT EXISTS (SELECT 1 FROM pg_constraint c WHERE c.conrelid = t.oid AND c.contype = 'c' AND a.attnum = ANY(c.conkey))
            """);
        // FK columns need a leading index so a parent delete or update does not scan the child. Parents that never change in operation are exempt:
        // master data (mdm), the ledger (audit), the physical location list, the tool register and the release-role list.
        await Add("L7-fk-index", $"""
            SELECT t.name || ' ' || c.conname, 'FK 칸 앞쪽 인덱스 없음' FROM ({Tables}) t
            JOIN pg_constraint c ON c.conrelid = t.oid AND c.contype = 'f'
            JOIN pg_class p ON p.oid = c.confrelid JOIN pg_namespace pn ON pn.oid = p.relnamespace
            WHERE pn.nspname NOT IN ('mdm', 'audit')
              AND pn.nspname || '.' || p.relname NOT IN ('mcs.locations', 'eqp.tools', 'qual.hold_release_roles')
              AND NOT EXISTS (SELECT 1 FROM pg_index i WHERE i.indrelid = t.oid AND i.indkey[0] = c.conkey[1])
            """);
        // Every CHECK, UNIQUE, FOREIGN KEY and EXCLUDE needs an explicit prefixed name so an error message names the rule. Primary keys keep the default name.
        await Add("L8-constraint-name", $"""
            SELECT t.name || ' ' || c.conname, 'ck_, uq_, fk_, ex_ 접두사 필요' FROM ({Tables}) t
            JOIN pg_constraint c ON c.conrelid = t.oid
            WHERE c.contype IN ('c','u','f','x')
              AND c.conname !~ '^(ck|uq|fk|ex)_'
            """);
        await Add("L9-no-delete-grant", $"""
            SELECT t.name, g.grantee || ' 에 ' || g.privilege_type || ' 권한' FROM ({Tables}) t
            JOIN information_schema.role_table_grants g ON g.table_schema || '.' || g.table_name = t.name
            WHERE g.grantee LIKE 'vgf\_%' AND g.privilege_type IN ('DELETE','TRUNCATE')
            """);
        // SECURITY DEFINER runs with the owner's rights, so a caller-controlled search_path would let a look-alike object take over.
        await Add("L10-definer-search-path", $"""
            SELECT p.oid::regprocedure::text, 'SECURITY DEFINER 함수에 search_path 고정 없음' FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE p.prosecdef AND n.nspname = ANY(@schemas)
              AND (p.proconfig IS NULL OR NOT EXISTS (SELECT 1 FROM unnest(p.proconfig) x WHERE x LIKE 'search_path=%'))
            """);
        return v;
    }
}
