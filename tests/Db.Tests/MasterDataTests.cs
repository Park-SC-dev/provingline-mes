using Dapper;
using Npgsql;

namespace Db.Tests;

/// <summary>Master data (migration 0002): approval-gated versions, seed rows, and the table catalog that generates the app grants.</summary>
public class MasterDataTests
{
    static PostgresException Pg(Exception e) => Assert.IsType<PostgresException>(e);
    static async Task<PostgresException> Fails(NpgsqlConnection c, string sql, object? args = null)
        => Pg(await Assert.ThrowsAnyAsync<NpgsqlException>(() => c.ExecuteAsync(sql, args)));

    /// <summary>A change request that is already approved with the given effective time (approved at the same second).</summary>
    static async Task<long> Approved(NpgsqlConnection c, long effectiveAt)
    {
        var id = await Draft(c);
        await c.ExecuteAsync("UPDATE mdm.master_change_requests SET status = 'submitted' WHERE change_request_id = @id", new { id });
        await c.ExecuteAsync("""
            UPDATE mdm.master_change_requests
            SET status = 'approved', approved_by = 'approver', approved_at = @at, effective_at = @at WHERE change_request_id = @id
            """, new { id, at = effectiveAt });
        return id;
    }

    static Task<long> Draft(NpgsqlConnection c) => c.ExecuteScalarAsync<long>(
        "INSERT INTO mdm.master_change_requests (object_type, object_ref, requested_by, requested_at) VALUES ('spec_limit','ocv2_v','requester', 0) RETURNING change_request_id");

    const string InsertSpec = """
        INSERT INTO mdm.spec_limits (op_id, characteristic, lsl, usl, valid_from, change_request_id)
        VALUES (22, 'ocv2_v', 3.40, 3.85, @from, @cr) RETURNING spec_limit_id
        """;

    [Fact]
    public async Task Versioned_row_needs_approved_change_request()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var draft = await Draft(c);
        var e = await Fails(c, InsertSpec, new { from = 100L, cr = draft });
        Assert.Equal("VG004", e.SqlState);
        Assert.Equal("master_needs_approval", e.ConstraintName);
        // Negative control: the same insert is accepted once the change request is approved.
        var ok = await Approved(c, 100);
        Assert.True(await c.ExecuteScalarAsync<int>(InsertSpec, new { from = 100L, cr = ok }) > 0);
    }

    [Fact]
    public async Task Valid_from_must_equal_effective_at()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var cr = await Approved(c, 100);
        var e = await Fails(c, InsertSpec, new { from = 50L, cr });
        Assert.Equal("VG004", e.SqlState);
        Assert.Equal("master_effective_mismatch", e.ConstraintName);
    }

    [Fact]
    public async Task Closed_version_cannot_change()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var open = await Approved(c, 100);
        var id = await c.ExecuteScalarAsync<int>(InsertSpec, new { from = 100L, cr = open });

        // An open version only closes; changing its content is rejected too.
        var edit = await Fails(c, "UPDATE mdm.spec_limits SET usl = 3.9 WHERE spec_limit_id = @id", new { id });
        Assert.Equal("master_immutable", edit.ConstraintName);

        var closer = await Approved(c, 200);
        await c.ExecuteAsync("UPDATE mdm.spec_limits SET valid_to = 200, closed_change_request_id = @closer WHERE spec_limit_id = @id", new { id, closer });
        var e = await Fails(c, "UPDATE mdm.spec_limits SET usl = 3.9 WHERE spec_limit_id = @id", new { id });
        Assert.Equal("VG004", e.SqlState);
        Assert.Equal("master_immutable", e.ConstraintName);
        var del = await Fails(c, "DELETE FROM mdm.spec_limits WHERE spec_limit_id = @id", new { id });
        Assert.Equal("master_immutable", del.ConstraintName);
    }

    [Fact]
    public async Task Overlapping_spec_limits_are_rejected()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync(InsertSpec, new { from = 100L, cr = await Approved(c, 100) });
        var e = await Fails(c, InsertSpec, new { from = 150L, cr = await Approved(c, 150) });
        Assert.Equal("23P01", e.SqlState);
        Assert.Equal("ex_spec_limits_no_overlap", e.ConstraintName);
    }

    [Fact]
    public async Task Four_eyes_and_no_backdate()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var id = await Draft(c);
        await c.ExecuteAsync("UPDATE mdm.master_change_requests SET status = 'submitted' WHERE change_request_id = @id", new { id });

        var self = await Fails(c, """
            UPDATE mdm.master_change_requests SET status = 'approved', approved_by = requested_by, approved_at = 10, effective_at = 10
            WHERE change_request_id = @id
            """, new { id });
        Assert.Equal("23514", self.SqlState);
        Assert.Equal("ck_mcr_four_eyes", self.ConstraintName);

        var back = await Fails(c, """
            UPDATE mdm.master_change_requests SET status = 'approved', approved_by = 'approver', approved_at = 10, effective_at = 9
            WHERE change_request_id = @id
            """, new { id });
        Assert.Equal("23514", back.SqlState);
        Assert.Equal("ck_mcr_no_backdate", back.ConstraintName);

        // Negative control: a different approver and a non-backdated time pass.
        Assert.Equal(1, await c.ExecuteAsync("""
            UPDATE mdm.master_change_requests SET status = 'approved', approved_by = 'approver', approved_at = 10, effective_at = 10
            WHERE change_request_id = @id
            """, new { id }));
    }

    [Fact]
    public async Task Plan_link_outliving_plan_is_rejected()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var eq = await c.ExecuteScalarAsync<short>("INSERT INTO mdm.equipment (equipment_code, equipment_type) VALUES ('NOTCH-X','roll') RETURNING equipment_id");
        var plan = await c.ExecuteScalarAsync<int>("""
            INSERT INTO mdm.control_plans (op_id, characteristic, version, valid_from, change_request_id)
            VALUES (7, 'burr_um', 1, 100, @cr) RETURNING plan_id
            """, new { cr = await Approved(c, 100) });
        const string InsertLink = """
            INSERT INTO mdm.control_plan_links (plan_id, equipment_id, valid_from, change_request_id) VALUES (@plan, @eq, @from, @cr)
            """;

        // Negative control: a link inside the plan's open period is accepted.
        await c.ExecuteAsync(InsertLink, new { plan, eq, from = 150L, cr = await Approved(c, 150) });

        // The plan cannot be closed at 200 while a link still runs past it.
        var closer = await Approved(c, 200);
        var e = await Fails(c, "UPDATE mdm.control_plans SET valid_to = 200, closed_change_request_id = @closer WHERE plan_id = @plan", new { plan, closer });
        Assert.Equal("23503", e.SqlState);
        Assert.Equal("fk_control_plan_links_plan_period", e.ConstraintName);

        // A second plan closed at 200: a new open link that starts inside it is rejected on insert.
        var plan2 = await c.ExecuteScalarAsync<int>("""
            INSERT INTO mdm.control_plans (op_id, characteristic, version, valid_from, change_request_id)
            VALUES (22, 'ocv2_v', 1, 100, @cr) RETURNING plan_id
            """, new { cr = await Approved(c, 100) });
        await c.ExecuteAsync("UPDATE mdm.control_plans SET valid_to = 200, closed_change_request_id = @closer WHERE plan_id = @plan2", new { plan2, closer });
        var e2 = await Fails(c, InsertLink, new { plan = plan2, eq, from = 150L, cr = await Approved(c, 150) });
        Assert.Equal("23503", e2.SqlState);
        Assert.Equal("fk_control_plan_links_plan_period", e2.ConstraintName);
    }

    [Fact]
    public async Task Seed_rows()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        Task<int> Count(string table) => c.ExecuteScalarAsync<int>($"SELECT count(*) FROM {table}");

        Assert.Equal(25, await Count("mdm.operations"));
        Assert.Equal(("roll", "coil"), await c.QuerySingleAsync<(string, string)>("SELECT equipment_type, process_unit FROM mdm.operations WHERE op_code = 'P07' AND op_id = 7"));
        Assert.Equal(("logistics", "tray"), await c.QuerySingleAsync<(string, string)>("SELECT equipment_type, process_unit FROM mdm.operations WHERE op_code = 'P24' AND op_id = 24"));
        Assert.Equal(7, await Count("mdm.unit_kinds"));
        Assert.Equal(9, await Count("mdm.edge_rules"));

        Assert.Equal(64, await Count("mdm.characteristics"));                // + ocv_drop_v (migration 0005), + align_mean_um, align_max_abs_um, sep_tension_n (0012), + ir_mohm, test_voltage_v, leak_ua (0013),
                                                                             // + seal_temp_c, seal_pressure_mpa, seal_time_s, vis_ng_code, thickness_mm, weight_g (0014), + acir_mohm, t_c (0015),
                                                                             // + the 21 Summary values of PlcUnits.SummarySlots (0016), + end_v, max_temp_c, coulombic_eff (0019),
                                                                             // + curve_count (0020), + weld_time_ms, weld_energy_j, amplitude_um, post_height_mm,
                                                                             // pre_weight_g, post_weight_g, vacuum_kpa, seal2_temp_c (0021), + overhang_min_um (0023)
        // 0011: the cell characteristics of 13 operations (P08~P12, P14, P15, P17~P20, P22, P23) and the derived P22 ocv_drop_v. Tasks 4~7 update this count (0014: P11 and P23 three each;
        // 0015: P22 acir_mohm, t_c and the derived k_value; 0016: 32 summary rows, one per Summary slot of PlcUnits.SummarySlots; 0018: P20 acir_mohm, t_c;
        // 0019: P15 end_v, max_temp_c, coulombic_eff; 0020: P15 summary slot 1 curve_count; 0021: P10 four instead of weld_mohm, P12 three more, P17 two more; 0023: P09 overhang_min_um)
        Assert.Equal(30 + 33 + 8 + 1, await Count("mdm.op_characteristics"));
        // 0023: the Hi-pot station's X-ray head judges the smallest overhang (slot 3, OVERHANG_LOW)
        Assert.Equal(["ir_mohm|cell|0|equipment|HIPOT_FAIL", "leak_ua|cell|2|record|", "overhang_min_um|cell|3|equipment|OVERHANG_LOW", "test_voltage_v|cell|1|record|"], (await c.QueryAsync<string>(
            "SELECT characteristic || '|' || area || '|' || slot || '|' || judged_by || '|' || coalesce(ng_reason, '') FROM mdm.op_characteristics WHERE op_id = 9 ORDER BY characteristic COLLATE \"C\"")).ToArray());
        // 0021: the weld window (time and height judged, energy and amplitude recorded), the weighed fill, the degassing vacuum and second seal
        Assert.Equal(["amplitude_um|cell|2|record|", "post_height_mm|cell|3|equipment|WELD_WINDOW", "weld_energy_j|cell|1|record|", "weld_time_ms|cell|0|equipment|WELD_WINDOW"], (await c.QueryAsync<string>(
            "SELECT characteristic || '|' || area || '|' || slot || '|' || judged_by || '|' || coalesce(ng_reason, '') FROM mdm.op_characteristics WHERE op_id = 10 ORDER BY characteristic COLLATE \"C\"")).ToArray());
        Assert.Equal(["fill_g|0|equipment", "post_weight_g|2|record", "pre_weight_g|1|record", "vacuum_kpa|3|record", "seal2_temp_c|2|record", "vacuum_kpa|1|record", "weight_loss_g|0|equipment"], (await c.QueryAsync<string>(
            "SELECT characteristic || '|' || slot || '|' || judged_by FROM mdm.op_characteristics WHERE op_id IN (12, 17) ORDER BY op_id, characteristic COLLATE \"C\"")).ToArray());
        Assert.Equal("용접 저항 (폐기, 0021)", await c.ExecuteScalarAsync<string>("SELECT label_ko FROM mdm.characteristics WHERE characteristic = 'weld_mohm'"));
        // 0019: P15 reports its formation step summary; the end voltage carries FORM_V_FAULT now, the charge is recorded. 0020: the count of curve files, recorded
        Assert.Equal(["charge_ah|cell|0|record|", "coulombic_eff|cell|3|record|", "curve_count|summary|1|record|", "end_v|cell|1|equipment|FORM_V_FAULT", "max_temp_c|cell|2|equipment|FORM_TEMP_HIGH"], (await c.QueryAsync<string>(
            "SELECT characteristic || '|' || area || '|' || slot || '|' || judged_by || '|' || coalesce(ng_reason, '') FROM mdm.op_characteristics WHERE op_id = 15 ORDER BY characteristic COLLATE \"C\"")).ToArray());
        Assert.Equal(("V", "degC", "ratio"), await c.QuerySingleAsync<(string, string, string)>(
            "SELECT (SELECT uom FROM mdm.characteristics WHERE characteristic = 'end_v'), (SELECT uom FROM mdm.characteristics WHERE characteristic = 'max_temp_c'), (SELECT uom FROM mdm.characteristics WHERE characteristic = 'coulombic_eff')"));
        // 0018: the OCV1 tester records the cell's ACIR and the measuring temperature T1 like the OCV2 tester
        Assert.Equal(["acir_mohm|cell|1|record", "ocv1_v|cell|0|record", "t_c|cell|2|record"], (await c.QueryAsync<string>(
            "SELECT characteristic || '|' || area || '|' || slot || '|' || judged_by FROM mdm.op_characteristics WHERE op_id = 20 ORDER BY characteristic COLLATE \"C\"")).ToArray());
        // 0015: the OCV2 tester judges the range, MES the drop
        Assert.Equal(["acir_mohm|cell|record|", "k_value|derived|record|", "ocv2_v|cell|equipment|OCV_RANGE", "ocv_drop_v|derived|mes|OCV_NG", "t_c|cell|record|"], (await c.QueryAsync<string>(
            "SELECT characteristic || '|' || area || '|' || judged_by || '|' || coalesce(ng_reason, '') FROM mdm.op_characteristics WHERE op_id = 22 ORDER BY characteristic COLLATE \"C\"")).ToArray());
        // the made-up scores stay as rows (stored readings may name them) and say they are retired; their causes keep their codes with labels that say what is measured
        Assert.Equal(["실링 점수 (폐기, 0012~0014)", "최종 검사 (폐기, 0012~0014)"], (await c.QueryAsync<string>(
            "SELECT label_ko FROM mdm.characteristics WHERE characteristic IN ('seal_score', 'final_score') ORDER BY characteristic DESC")).ToArray());
        Assert.Equal(["실링 조건 이탈", "외관 불량"], (await c.QueryAsync<string>(
            "SELECT label_ko FROM mdm.reason_codes WHERE reason_code IN ('SEAL_LEAK', 'FINAL_VIS') ORDER BY reason_code DESC")).ToArray());
        Assert.Equal("strokes", await c.ExecuteScalarAsync<string>("SELECT uom FROM mdm.characteristics WHERE characteristic = 'tool_strokes'"));
        Assert.Equal(41, await Count("mdm.reason_codes"));                  // + SUMMARY_MISSING (0024, a Hold reason), + OCV_RANGE (0015), + SEAL_PEEL_LOW (0016, a Hold reason), + SLURRY_QC, LOADING_OOS, THICKNESS_OOS, DRY_MOISTURE (0017, Hold reasons), + FORM_TEMP_HIGH (0019), + WELD_WINDOW (0021), + OVERHANG_LOW (scrap), DRYROOM_DEW, AGING_TEMP (Hold reasons, 0023) + MATERIAL_NOT_RELEASED, MATERIAL_EXPIRED, FEFO_VIOLATION (Track-in refusals, 0026)
        Assert.Equal(["화성 종료 전압 미달", "화성 중 셀 온도 초과"], (await c.QueryAsync<string>(
            "SELECT label_ko FROM mdm.reason_codes WHERE reason_code IN ('FORM_V_FAULT', 'FORM_TEMP_HIGH') ORDER BY reason_code DESC")).ToArray());
        Assert.Equal("hold", await c.ExecuteScalarAsync<string>("SELECT category FROM mdm.reason_codes WHERE reason_code = 'Q-TIME'"));
        var causes = new[] { "STK_MISALIGN", "HIPOT_FAIL", "WELD_R_HIGH", "WELD_WINDOW", "SEAL_LEAK", "FILL_QTY", "FORM_V_FAULT", "FORM_TEMP_HIGH", "DEGAS_SEAL", "CAP_LOW", "OCV_NG", "OCV_RANGE", "FINAL_VIS" };
        Assert.Equal(causes.Length, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM mdm.reason_codes WHERE category = 'scrap' AND reason_code = ANY(@causes)", new { causes }));

        Assert.Equal(["CUST-A", "CUST-B", "CUST-C"], (await c.QueryAsync<string>("SELECT customer_code FROM mdm.customers ORDER BY 1")).ToArray());
        Assert.Equal("VG-80P", await c.ExecuteScalarAsync<string>("SELECT product_code FROM mdm.products"));
        Assert.Equal(1, await Count("mdm.products"));
        foreach (var entity in new[] { "master_change", "tool", "transport_job" })
            Assert.True(await c.ExecuteScalarAsync<int>("SELECT count(*) FROM mdm.state_transitions WHERE entity = @entity", new { entity }) > 0, entity);

        var cr = await c.QuerySingleAsync<(string status, string by, string approver, long effective)>(
            "SELECT status, requested_by, approved_by, effective_at FROM mdm.master_change_requests");
        Assert.Equal("approved", cr.status);
        Assert.NotEqual(cr.by, cr.approver);
        Assert.Equal(-1_800_000L, cr.effective);

        // The migration pins the seed to the catalog's expected-count wording so a reviewer does not read 105 as a bug.
        Assert.Contains("전체 설계 기준 예상", await c.ExecuteScalarAsync<string>("SELECT col_description('ops.table_catalog'::regclass, (SELECT attnum FROM pg_attribute WHERE attrelid = 'ops.table_catalog'::regclass AND attname = 'rows_demo'))"));
        Assert.Equal(105, await c.ExecuteScalarAsync<long>("SELECT rows_demo FROM ops.table_catalog WHERE table_name = 'ops.table_catalog'"));
    }

    [Fact]
    public async Task Tools_have_no_stroke_limit_column()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM pg_attribute WHERE attrelid = 'eqp.tools'::regclass AND attname = 'stroke_limit' AND NOT attisdropped"));
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM pg_constraint WHERE conrelid = 'eqp.tools'::regclass AND conname IN ('ck_tools_limit','ck_tools_within_limit')"));
    }

    /// <summary>
    /// a recipe's parameters (0022) belong to one recipe version row and never change: no update, no delete (ops.forbid_mutation). A new setting is a
    /// new recipe version (approved change, the old version closed) with its own rows, so the version a run used still shows what it ran with. A target outside
    /// its own lsl/usl is refused; a parameter name is snake_case ASCII (RecipeChecksum reads it as ASCII).
    /// </summary>
    [Fact]
    public async Task Recipe_parameters_are_fixed_with_their_version()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var cr = await Approved(c, 100);
        var recipe = await c.ExecuteScalarAsync<int>(
            "INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id) VALUES ('R-11', 1, 11, 100, @cr) RETURNING recipe_id", new { cr });
        await c.ExecuteAsync("INSERT INTO mdm.recipe_parameters (recipe_id, parameter, target, lsl, usl, uom) VALUES (@recipe, 'seal_temp_c', 190, 185, 195, 'degC')", new { recipe });
        var edit = await Fails(c, "UPDATE mdm.recipe_parameters SET target = 191 WHERE recipe_id = @recipe", new { recipe });
        Assert.Equal(("VG003", "append_only"), (edit.SqlState, edit.ConstraintName));
        var del = await Fails(c, "DELETE FROM mdm.recipe_parameters WHERE recipe_id = @recipe", new { recipe });
        Assert.Equal(("VG003", "append_only"), (del.SqlState, del.ConstraintName));
        var range = await Fails(c, "INSERT INTO mdm.recipe_parameters (recipe_id, parameter, target, lsl, usl, uom) VALUES (@recipe, 'seal_time_s', 4, 2.5, 3.5, 's')", new { recipe });
        Assert.Equal("ck_recipe_parameters_range", range.ConstraintName);
        var name = await Fails(c, "INSERT INTO mdm.recipe_parameters (recipe_id, parameter, target, uom) VALUES (@recipe, '실링 시간', 3, 's')", new { recipe });
        Assert.Equal("ck_recipe_parameters_name", name.ConstraintName);
        var orphan = await Fails(c, "INSERT INTO mdm.recipe_parameters (recipe_id, parameter, target, uom) VALUES (-1, 'seal_time_s', 3, 's')");
        Assert.Equal("fk_recipe_parameters_recipe", orphan.ConstraintName);
        foreach (var bad in new[] { "'NaN'", "'Infinity'", "'-Infinity'", "'-0'" })
        {
            var e = await Fails(c, $"INSERT INTO mdm.recipe_parameters (recipe_id, parameter, target, uom) VALUES (@recipe, 'x_c', {bad}::float8, 'degC')", new { recipe });
            Assert.Equal("ck_recipe_parameters_finite", e.ConstraintName);
        }
        Assert.Equal("ck_recipe_parameters_finite", (await Fails(c,
            "INSERT INTO mdm.recipe_parameters (recipe_id, parameter, target, usl, uom) VALUES (@recipe, 'x_c', 1, 'Infinity', 'degC')", new { recipe })).ConstraintName);
    }

    /// <summary>
    /// Fix round 1: a version's parameter set is written by one statement, once (tg_recipe_parameters_one_set). A second INSERT that adds a row to a version that
    /// already has rows is refused, so a version in force cannot quietly change its checksum; an empty version gets its whole set in one statement (an upgraded
    /// database's v1 from the next seed run), and a rerun that conflicts on every row (ON CONFLICT DO NOTHING) adds nothing and passes.
    /// </summary>
    [Fact]
    public async Task Recipe_parameter_set_is_written_once()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var cr = await Approved(c, 100);
        var recipe = await c.ExecuteScalarAsync<int>(
            "INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id) VALUES ('R-11', 1, 11, 100, @cr) RETURNING recipe_id", new { cr });
        const string Set = """
            INSERT INTO mdm.recipe_parameters (recipe_id, parameter, target, lsl, usl, uom)
            VALUES (@recipe, 'seal_temp_c', 190, 185, 195, 'degC'), (@recipe, 'seal_pressure_mpa', 0.75, NULL, NULL, 'MPa') ON CONFLICT DO NOTHING
            """;
        await c.ExecuteAsync(Set, new { recipe });                      // empty v1: the whole set in one statement
        await c.ExecuteAsync(Set, new { recipe });                      // rerun: every row conflicts, nothing is added
        Assert.Equal(2, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM mdm.recipe_parameters WHERE recipe_id = @recipe", new { recipe }));
        var more = await Fails(c, "INSERT INTO mdm.recipe_parameters (recipe_id, parameter, target, uom) VALUES (@recipe, 'seal_time_s', 3, 's')", new { recipe });
        Assert.Equal(("VG003", "recipe_parameters_one_set"), (more.SqlState, more.ConstraintName));
        var partial = await Fails(c, """
            INSERT INTO mdm.recipe_parameters (recipe_id, parameter, target, uom) VALUES (@recipe, 'seal_temp_c', 190, 'degC'), (@recipe, 'seal_time_s', 3, 's')
            ON CONFLICT DO NOTHING
            """, new { recipe });
        Assert.Equal("recipe_parameters_one_set", partial.ConstraintName);
        Assert.Equal(2, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM mdm.recipe_parameters WHERE recipe_id = @recipe", new { recipe }));
    }

    [Fact]
    public async Task Version_guard_is_on_exactly_the_versioned_tables()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var tables = (await c.QueryAsync<string>("""
            SELECT c.relname FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid
            WHERE NOT t.tgisinternal AND t.tgfoid = 'mdm.guard_versioned'::regproc ORDER BY 1
            """)).ToArray();
        Assert.Equal(["boms", "control_plan_links", "control_plans", "equipment_capabilities", "grade_bins", "recipes", "spec_limits"], tables); // grade_bins since 0014
    }

    [Fact]
    public async Task Catalog_matches_grants()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var catalog = (await c.QueryAsync<(string table, string writers, string mode, string? cols)>(
            "SELECT table_name, writers, write_mode, update_columns FROM ops.table_catalog ORDER BY table_name COLLATE \"C\"")).ToList();

        // Every table in the linted schemas has a catalog row (and the other way round), M0's nine tables and the migration ledger included.
        var actual = (await c.QueryAsync<string>("""
            SELECT n.nspname || '.' || c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname IN ('ops','mdm','wip','qual','eqp','audit','mcs','inv','ui','oncall') AND c.relkind IN ('r','p') AND NOT c.relispartition
            ORDER BY (n.nspname || '.' || c.relname) COLLATE "C"
            """)).ToList();
        // Both lists in byte order: the catalog's text column sorts by the database locale, and en_US.UTF-8 orders '_' differently on Linux (glibc) than on macOS.
        Assert.Equal(actual, catalog.Select(x => x.table).ToList());
        foreach (var m0 in new[] { "mdm.equipment", "eqp.equipment_states", "mdm.route_steps", "audit.txn_log", "wip.lots", "wip.step_results",
                                   "qual.hold_release_roles", "qual.holds", "mdm.state_transitions", "ops.schema_migrations" })
            Assert.Contains(m0, actual);

        var written = 0;
        foreach (var (table, writers, mode, cols) in catalog)
        {
            var role = writers == "oncall" ? "vgf_oncall" : "vgf_app"; // 0007: oncall tables are written by their own role, vgf_app must not hold any of it
            var writes = mode != "none" && writers != "migration";
            Assert.Equal(writes, await c.ExecuteScalarAsync<bool>("SELECT has_table_privilege(@role, @t, 'INSERT')", new { role, t = table }));
            if (role == "vgf_oncall") Assert.False(await c.ExecuteScalarAsync<bool>("SELECT has_table_privilege('vgf_app', @t, 'INSERT')", new { t = table }), table + " must not be writable by vgf_app");
            Assert.False(await c.ExecuteScalarAsync<bool>("SELECT has_table_privilege('vgf_app', @t, 'UPDATE')", new { t = table }), table + " table-level UPDATE");
            Assert.False(await c.ExecuteScalarAsync<bool>("SELECT has_table_privilege('vgf_app', @t, 'DELETE') OR has_table_privilege('vgf_app', @t, 'TRUNCATE')", new { t = table }), table + " delete/truncate");
            Assert.True(await c.ExecuteScalarAsync<bool>("SELECT has_table_privilege('vgf_app', @t, 'SELECT') AND has_table_privilege('vgf_readonly', @t, 'SELECT')", new { t = table }), table + " select");
            Assert.False(await c.ExecuteScalarAsync<bool>("SELECT has_table_privilege('vgf_readonly', @t, 'INSERT') OR has_table_privilege('vgf_readonly', @t, 'UPDATE')", new { t = table }), table + " readonly write");

            var granted = (await c.QueryAsync<string>("""
                SELECT a.attname FROM pg_attribute a WHERE a.attrelid = @t::regclass AND a.attnum > 0 AND NOT a.attisdropped
                  AND has_column_privilege(@role, a.attrelid, a.attnum, 'UPDATE') ORDER BY 1
                """, new { t = table, role })).ToArray();
            var expected = writes && mode == "update" ? cols!.Split(',').Select(x => x.Trim()).Order(StringComparer.Ordinal).ToArray() : [];
            Assert.Equal(expected, granted);
            if (writes) written++;
        }
        Assert.True(written >= 9, "the M0 writer tables and the new versioned tables must all be generated from the catalog");

        // The generator is idempotent: running it again changes nothing, table-level or column-level.
        const string Snapshot = """
            SELECT coalesce(string_agg(x, ';' ORDER BY x), '') FROM (
              SELECT c.oid::regclass || ':' || a.privilege_type || ':' || a.grantee::regrole AS x
              FROM pg_class c, aclexplode(c.relacl) a WHERE c.relkind IN ('r','S') AND c.relnamespace::regnamespace::text IN ('ops','mdm','wip','qual','eqp','audit','mcs','inv','ui','oncall')
              UNION ALL
              SELECT c.oid::regclass || '.' || t.attname || ':' || a.privilege_type || ':' || a.grantee::regrole
              FROM pg_class c JOIN pg_attribute t ON t.attrelid = c.oid, aclexplode(t.attacl) a
              WHERE c.relkind = 'r' AND c.relnamespace::regnamespace::text IN ('ops','mdm','wip','qual','eqp','audit','mcs','inv','ui','oncall')) s
            """;
        var before = await c.ExecuteScalarAsync<string>(Snapshot);
        Assert.Contains("vgf_app", before);
        await c.ExecuteAsync("SELECT ops.apply_catalog_grants()");
        Assert.Equal(before, await c.ExecuteScalarAsync<string>(Snapshot));
    }

    [Fact]
    public async Task App_role_cannot_write_catalog_or_open_versions_without_the_granted_columns()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var cr = await Approved(c, 100);
        var id = await c.ExecuteScalarAsync<int>(InsertSpec, new { from = 100L, cr });
        await c.ExecuteAsync("SET ROLE vgf_app");
        Assert.Equal("42501", (await Fails(c, "INSERT INTO ops.table_catalog VALUES ('x.y','a','mes','none',NULL,0,0,'x','y')")).SqlState);
        Assert.Equal("42501", (await Fails(c, "UPDATE mdm.spec_limits SET usl = 9 WHERE spec_limit_id = @id", new { id })).SqlState); // usl is not a granted column
        Assert.Equal("42501", (await Fails(c, "INSERT INTO mdm.operations (op_id, op_code, name_ko, equipment_type, process_unit) VALUES (99,'P99','x','single','tray')")).SqlState);
    }
}
