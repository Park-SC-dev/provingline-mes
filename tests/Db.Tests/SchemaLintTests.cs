using Dapper;
using Plant.Migrator;

namespace Db.Tests;

public class SchemaLintTests
{
    [Fact]
    public async Task Migrated_schema_has_no_lint_violations()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var v = await SchemaLint.RunAsync(c);
        Assert.True(v.Count == 0, string.Join("\n", v));
    }

    [Fact]
    public async Task Migrated_schema_contains_the_expected_objects()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        // pg_class, not information_schema: the seven-day partitions of wip.cell_results are tables too, and only the parent is a table of the design.
        var tables = (await c.QueryAsync<string>(
            "SELECT n.nspname || '.' || c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname IN ('mdm','wip','qual','eqp','audit','ops','mcs','inv','ui') AND c.relkind IN ('r','p') AND NOT c.relispartition")).ToHashSet();
        var expected = new[] { "mdm.equipment", "mdm.route_steps", "mdm.state_transitions", "wip.lots", "wip.step_results", "audit.txn_log",
                               "qual.holds", "qual.hold_release_roles", "eqp.equipment_states", "ops.schema_migrations",
                               // 0002 (Task 1 of M1): the catalog, master data and the tool register
                               "ops.table_catalog", "eqp.tools", "mdm.reason_codes", "mdm.master_change_requests", "mdm.products", "mdm.operations",
                               "mdm.equipment_capabilities", "mdm.materials", "mdm.boms", "mdm.recipes", "mdm.characteristics", "mdm.spec_limits",
                               "mdm.control_plans", "mdm.control_plan_links", "mdm.unit_kinds", "mdm.edge_rules", "mdm.customers",
                               // 0003 (Task 2 of M1): wip, eqp, mcs, qual, audit, inv. ui holds views and functions only, so it adds no table.
                               "wip.units", "wip.material_lots", "wip.cells", "wip.material_edges", "wip.carriers", "wip.carrier_bindings", "wip.cell_results",
                               "wip.run_inputs", "wip.unit_scraps", "wip.vessel_transfers", "eqp.tool_changes", "eqp.state_events", "eqp.alarms", "eqp.pm_schedules",
                               "mcs.locations", "mcs.carrier_placements", "mcs.transport_jobs", "qual.first_article_results", "audit.track_in_decisions",
                               "inv.outbound_orders", "inv.shipments", "inv.shipment_items",
                               // 0004 (Task 3 of M1): the invariant registry and its results. The ui views and functions are not tables.
                               "ops.invariant_checks", "ops.invariant_results",
                               // 0011 (P1 realism Task 3): what each operation measures, keyed by (op_id, characteristic)
                               "mdm.op_characteristics",
                               // 0014 (P1 realism Task 6): the grade bins MES grades an OK cell with at P23, versioned master data
                               "mdm.grade_bins",
                               // 0016 (P2 realism Task 1): each run's Summary values per characteristic, MES-judged where a mes row says so
                               "qual.run_measurements",
                               // 0022 (P2 realism Task 7): each recipe version's parameters, which the equipment's recipe checksum is compared against at Track-in
                               "mdm.recipe_parameters",
                               // 0026 (WMS MVP Task 1): the WMS stock tables of the inv schema
                               "inv.inbound_notices", "inv.inventory_units", "inv.allocations", "inv.stock_ledger", "inv.reconciliation_runs", "inv.reconciliation_diffs" };
        Assert.Empty(expected.Except(tables));
        Assert.Empty(tables.Except(expected)); // a table added without updating this list (and its reason) fails here
        Assert.True(await c.ExecuteScalarAsync<bool>("SELECT to_regprocedure('qual.active_holds(bigint[],bigint,smallint)') IS NOT NULL"));
        Assert.Equal(2, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM pg_roles WHERE rolname IN ('vgf_app','vgf_readonly')"));
    }

    // Lint is checked against a scratch schema so the failing shapes never touch the product schemas.
    static async Task<IReadOnlyList<LintViolation>> LintProbe(string ddl)
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("CREATE SCHEMA probe;" + ddl);
        return await SchemaLint.RunAsync(c, ["probe"]);
    }

    const string Good = """
        CREATE TABLE probe.things (thing_id bigint PRIMARY KEY, thing_code text NOT NULL CONSTRAINT uq_things_code UNIQUE);
        COMMENT ON TABLE probe.things IS '린트 통과 예시 표. 규칙을 지키면 위반이 0건이어야 합니다.';
        COMMENT ON COLUMN probe.things.thing_id IS '내부 키. 다른 표가 이 값으로 가리킵니다';
        COMMENT ON COLUMN probe.things.thing_code IS '외부 번호. 화면에 보이는 값이라 유일해야 합니다';
        INSERT INTO ops.table_catalog VALUES ('probe.things', 'PROBE', 'migration', 'none', NULL, 0, 0, '시험용', '안 함');
        """;

    [Fact]
    public async Task Well_formed_table_passes() => Assert.Empty(await LintProbe(Good));

    [Fact]
    public async Task Missing_table_comment_fails()
    {
        var v = await LintProbe("CREATE TABLE probe.t (id bigint PRIMARY KEY); COMMENT ON COLUMN probe.t.id IS '내부 키. 다른 표가 이 값으로 가리킵니다';");
        Assert.Contains(v, x => x.Rule == "L1-table-comment" && x.Object == "probe.t");
    }

    [Fact]
    public async Task Missing_column_comment_fails()
    {
        var v = await LintProbe("CREATE TABLE probe.t (id bigint PRIMARY KEY, name text); COMMENT ON TABLE probe.t IS '컬럼 설명 누락 시험용 표입니다.'; COMMENT ON COLUMN probe.t.id IS '내부 키. 다른 표가 이 값으로 가리킵니다';");
        Assert.Contains(v, x => x.Rule == "L2-column-comment" && x.Object == "probe.t.name");
        Assert.DoesNotContain(v, x => x.Object == "probe.t.id");
    }

    [Fact]
    public async Task Comment_shorter_than_14_characters_fails()
    {
        const string short13 = "가나다라마바사아자차카타파";
        const string ok14 = "가나다라마바사아자차카타파하";
        Assert.Equal(13, short13.Length);
        Assert.Equal(14, ok14.Length);
        var v = await LintProbe($"""
            CREATE TABLE probe.t (a bigint PRIMARY KEY, b bigint);
            COMMENT ON TABLE probe.t IS '길이 하한 시험용 표입니다. 이 설명은 충분합니다.';
            COMMENT ON COLUMN probe.t.a IS '{short13}';
            COMMENT ON COLUMN probe.t.b IS '{ok14}';
            """);
        Assert.Contains(v, x => x.Rule == "L2-column-comment" && x.Object == "probe.t.a");
        Assert.DoesNotContain(v, x => x.Object == "probe.t.b");
    }

    [Fact]
    public async Task Table_without_primary_key_fails()
    {
        var v = await LintProbe("CREATE TABLE probe.t (a bigint); COMMENT ON TABLE probe.t IS 'PK 없는 표 시험용입니다. 린트가 잡아야 합니다.'; COMMENT ON COLUMN probe.t.a IS '키가 없는 칸. 린트 시험을 위해 둡니다';");
        Assert.Contains(v, x => x.Rule == "L4-primary-key" && x.Object == "probe.t");
    }

    [Fact]
    public async Task Constraint_without_prefix_fails()
    {
        var v = await LintProbe("""
            CREATE TABLE probe.t (a bigint PRIMARY KEY, b int CONSTRAINT positive_b CHECK (b > 0));
            COMMENT ON TABLE probe.t IS '제약 이름 규칙 시험용 표입니다. 접두사가 없으면 실패합니다.';
            COMMENT ON COLUMN probe.t.a IS '키 칸. 린트 시험을 위해 둡니다 정상 설명';
            COMMENT ON COLUMN probe.t.b IS '양수 칸. 제약 이름 시험을 위해 둡니다';
            """);
        Assert.Contains(v, x => x.Rule == "L8-constraint-name" && x.Object.Contains("positive_b"));
    }

    [Fact]
    public async Task Naming_rules_for_identifiers_and_time_columns_fail()
    {
        var v = await LintProbe("""
            CREATE TABLE probe.t (a bigint PRIMARY KEY, "BadName" int, created_at timestamptz, seen_wall bigint, status text);
            COMMENT ON TABLE probe.t IS '이름 규칙 시험용 표입니다. 여러 위반을 한 번에 냅니다.';
            COMMENT ON COLUMN probe.t.a IS '키 칸. 린트 시험을 위해 둡니다 정상 설명';
            COMMENT ON COLUMN probe.t."BadName" IS '대문자 이름 칸. 이름 규칙 위반 시험입니다';
            COMMENT ON COLUMN probe.t.created_at IS '실제 시각을 _at 으로 쓴 위반 시험 칸입니다';
            COMMENT ON COLUMN probe.t.seen_wall IS '_wall 인데 시각 타입이 아닌 위반 시험입니다';
            COMMENT ON COLUMN probe.t.status IS '상태 칸에 CHECK가 없는 위반 시험입니다';
            """);
        Assert.Contains(v, x => x.Rule == "L5-identifier" && x.Object == "probe.t.BadName");
        Assert.Contains(v, x => x.Rule == "L5-time-columns" && x.Object == "probe.t.created_at");
        Assert.Contains(v, x => x.Rule == "L5-time-columns" && x.Object == "probe.t.seen_wall");
        Assert.Contains(v, x => x.Rule == "L6-status-check" && x.Object == "probe.t.status");
    }

    [Fact]
    public async Task PostgreSQL_default_constraint_names_fail()
    {
        var v = await LintProbe("""
            CREATE TABLE probe.t (a bigint PRIMARY KEY, b int CHECK (b > 0), c text UNIQUE);
            COMMENT ON TABLE probe.t IS '기본 제약 이름 시험용 표입니다. 이름을 직접 붙이지 않으면 실패합니다.';
            COMMENT ON COLUMN probe.t.a IS '키 칸. 린트 시험을 위해 둡니다 정상 설명';
            COMMENT ON COLUMN probe.t.b IS '양수 칸. 기본 CHECK 이름 시험을 위해 둡니다';
            COMMENT ON COLUMN probe.t.c IS '유일 칸. 기본 UNIQUE 이름 시험을 위해 둡니다';
            """);
        Assert.Contains(v, x => x.Rule == "L8-constraint-name" && x.Object.Contains("t_b_check"));
        Assert.Contains(v, x => x.Rule == "L8-constraint-name" && x.Object.Contains("t_c_key"));
    }

    [Fact]
    public async Task Table_without_catalog_row_fails_and_so_does_a_catalog_row_without_table()
    {
        var v = await LintProbe("""
            CREATE TABLE probe.t (a bigint PRIMARY KEY);
            COMMENT ON TABLE probe.t IS '카탈로그 행 없는 표 시험입니다. L3가 잡아야 합니다.';
            COMMENT ON COLUMN probe.t.a IS '키 칸. 린트 시험을 위해 둡니다 정상 설명';
            INSERT INTO ops.table_catalog VALUES ('probe.ghost', 'PROBE', 'migration', 'none', NULL, 0, 0, '시험용', '안 함');
            """);
        Assert.Contains(v, x => x.Rule == "L3-table-meta" && x.Object == "probe.t");
        Assert.Contains(v, x => x.Rule == "L3-table-meta" && x.Object == "probe.ghost");
        // The product tables' own catalog rows are outside the probe schema and must not be reported.
        Assert.DoesNotContain(v, x => x.Rule == "L3-table-meta" && x.Object.StartsWith("mdm."));
    }

    [Fact]
    public async Task Foreign_key_without_leading_index_fails_unless_the_target_is_exempt()
    {
        var v = await LintProbe("""
            CREATE TABLE probe.parent (id bigint PRIMARY KEY);
            CREATE TABLE probe.child (
              id bigint PRIMARY KEY,
              parent_id bigint NOT NULL CONSTRAINT fk_child_parent REFERENCES probe.parent,
              product_id smallint NOT NULL CONSTRAINT fk_child_product REFERENCES mdm.products,
              tool_id integer CONSTRAINT fk_child_tool REFERENCES eqp.tools,
              role_hold_kind text, role_actor text,
              CONSTRAINT fk_child_role FOREIGN KEY (role_hold_kind, role_actor) REFERENCES qual.hold_release_roles (hold_kind, actor_role));
            CREATE TABLE probe.indexed (
              id bigint PRIMARY KEY,
              parent_id bigint NOT NULL CONSTRAINT fk_indexed_parent REFERENCES probe.parent);
            CREATE INDEX ix_indexed_parent ON probe.indexed (parent_id);
            """);
        Assert.Contains(v, x => x.Rule == "L7-fk-index" && x.Object.Contains("probe.child") && x.Object.Contains("fk_child_parent"));
        Assert.DoesNotContain(v, x => x.Rule == "L7-fk-index" && x.Object.Contains("fk_child_product")); // mdm target
        Assert.DoesNotContain(v, x => x.Rule == "L7-fk-index" && x.Object.Contains("fk_child_tool"));    // eqp.tools target
        Assert.DoesNotContain(v, x => x.Rule == "L7-fk-index" && x.Object.Contains("fk_child_role"));    // qual.hold_release_roles target
        Assert.DoesNotContain(v, x => x.Rule == "L7-fk-index" && x.Object.Contains("probe.indexed"));    // negative control: an index on the FK column passes
    }

    // The exemption list is a closed set. mcs.locations is exempt because its rows never change in operation (only the migration writes it);
    // a composite FK is judged by its first column, and a parent that is not on the list is not exempt even when the child is a new table.
    [Fact]
    public async Task Composite_foreign_key_is_judged_by_its_first_column_and_mcs_locations_is_exempt()
    {
        var v = await LintProbe("""
            CREATE TABLE probe.pair (a int, b int, PRIMARY KEY (a, b));
            CREATE TABLE probe.no_index (id bigint PRIMARY KEY, x int, y int,
              CONSTRAINT fk_no_index_pair FOREIGN KEY (x, y) REFERENCES probe.pair (a, b));
            CREATE TABLE probe.wrong_lead (id bigint PRIMARY KEY, x int, y int,
              CONSTRAINT fk_wrong_lead_pair FOREIGN KEY (x, y) REFERENCES probe.pair (a, b));
            CREATE INDEX ix_wrong_lead ON probe.wrong_lead (y, x);
            CREATE TABLE probe.right_lead (id bigint PRIMARY KEY, x int, y int,
              CONSTRAINT fk_right_lead_pair FOREIGN KEY (x, y) REFERENCES probe.pair (a, b));
            CREATE INDEX ix_right_lead ON probe.right_lead (x, y);
            CREATE TABLE probe.at_location (id bigint PRIMARY KEY, location_id integer NOT NULL CONSTRAINT fk_at_location_location REFERENCES mcs.locations);
            CREATE TABLE probe.at_carrier (id bigint PRIMARY KEY, carrier_id integer NOT NULL CONSTRAINT fk_at_carrier_carrier REFERENCES wip.carriers);
            """);
        Assert.Contains(v, x => x.Rule == "L7-fk-index" && x.Object.Contains("probe.no_index") && x.Object.Contains("fk_no_index_pair"));
        Assert.Contains(v, x => x.Rule == "L7-fk-index" && x.Object.Contains("probe.wrong_lead") && x.Object.Contains("fk_wrong_lead_pair"));
        Assert.DoesNotContain(v, x => x.Rule == "L7-fk-index" && x.Object.Contains("probe.right_lead"));
        Assert.DoesNotContain(v, x => x.Rule == "L7-fk-index" && x.Object.Contains("fk_at_location_location")); // mcs.locations is on the exempt list
        Assert.Contains(v, x => x.Rule == "L7-fk-index" && x.Object.Contains("fk_at_carrier_carrier"));          // wip.carriers is a changing table, so it is not
    }

    [Fact]
    public async Task Security_definer_function_without_search_path_fails()
    {
        var v = await LintProbe("""
            CREATE FUNCTION probe.bad() RETURNS int LANGUAGE sql SECURITY DEFINER AS 'SELECT 1';
            CREATE FUNCTION probe.good() RETURNS int LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog AS 'SELECT 1';
            CREATE FUNCTION probe.invoker() RETURNS int LANGUAGE sql AS 'SELECT 1';
            """);
        Assert.Contains(v, x => x.Rule == "L10-definer-search-path" && x.Object.Contains("probe.bad"));
        Assert.DoesNotContain(v, x => x.Rule == "L10-definer-search-path" && (x.Object.Contains("probe.good") || x.Object.Contains("probe.invoker")));
    }

    // mcs, inv and ui are inside the default lint, so a table or function added there later cannot slip past the rules.
    [Fact]
    public async Task New_schemas_are_linted()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("""
            CREATE TABLE mcs.no_comment (id bigint PRIMARY KEY);
            CREATE TABLE inv.no_comment (id bigint PRIMARY KEY);
            CREATE FUNCTION ui.definer_without_path() RETURNS int LANGUAGE sql SECURITY DEFINER AS 'SELECT 1';
            """);
        var v = await SchemaLint.RunAsync(c);
        Assert.Contains(v, x => x.Rule == "L1-table-comment" && x.Object == "mcs.no_comment");
        Assert.Contains(v, x => x.Rule == "L1-table-comment" && x.Object == "inv.no_comment");
        Assert.Contains(v, x => x.Rule == "L3-table-meta" && x.Object == "mcs.no_comment");
        Assert.Contains(v, x => x.Rule == "L10-definer-search-path" && x.Object.Contains("ui.definer_without_path"));
    }
}
