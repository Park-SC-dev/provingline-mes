using System.Text.RegularExpressions;
using Dapper;
using Plant.Api.Ops;
using Plant.Mes;

namespace Plant.Api.Wms;

/// <summary>One material lot a cell's genealogy reaches: the material code (mdm.materials) and the lot's unit code (ML-{material}-{nn}).</summary>
public sealed record PassportMaterialLot(string Material, string LotCode);

/// <summary>
/// The data package of one cell. Null where MES has no such value yet: a cell before P18 has no capacity, before P22 no ACIR,
/// before P23 no final inspection and no grade. Grade is set only when P23 graded the cell; when P23 withheld it (an input missing) Grade is null and
/// GradeWithheld says why (no_discharge, no_acir, no_k), so a withheld grade is never shown as a grade. FinalInspection is the P23 result (OK, NG).
/// Sources names, per field, the MES table and operation the value comes from.
/// </summary>
public sealed record CellPassport(
    string Cell, string Plant, string Line, long MadeAt, string? MadeMonth, double? CapacityAh, double? AcirMohm, string? FinalInspection, string? Grade,
    string? GradeWithheld, bool Shipped, string? ShipmentCode, IReadOnlyList<PassportMaterialLot> MaterialLots, IReadOnlyDictionary<string, string> Sources);

/// <summary>
/// GET /api/v1/cells/{code}/passport: what a cell plant's MES hands over with a shipped cell, read from MES tables on the read-only connection (OpsData,
/// vgf_readonly), never from the simulator's hidden state. 200 the package (CellPassport), 400 for a code that is not a cell code (CELL- and 8 digits,
/// process-units chapter 7; nothing from the request reaches SQL except as the bound @cell), 404 with a sentence for a cell MES does not have.
/// Scope, said honestly: this is the factory's own data package (cell ID, plant and month made, initial capacity, ACIR, grade, material lots), the part a cell
/// maker's MES would reasonably supply [추정, 2차 요약: ComplianceGate's summary of the EU battery passport]. It is not an EU battery passport, and the
/// passport's required data (EUR-Lex Annex XIII) was read only in secondary summaries, never in the original [추정, 2차 요약]. Saying the EU battery passport
/// requires per-cell process curves would be wrong [추정, 2차 요약]; this answer carries none. Plant and line are fictional [가정].
/// </summary>
public static class PassportEndpoints
{
    /// <summary>The fictional plant and its one line [가정].</summary>
    public const string PlantCode = "VGF-1", LineCode = "line1";

    /// <summary>A cell code as P11 issues it: CELL- and exactly 8 digits (process-units chapter 7). \z, not $: a trailing newline is not a cell code.</summary>
    static readonly Regex CellCode = new(@"^CELL-[0-9]{8}\z", RegexOptions.CultureInvariant);

    /// <summary>Where each value comes from (the answer's Sources).</summary>
    public static readonly IReadOnlyDictionary<string, string> Sources = new Dictionary<string, string>
    {
        ["plant"] = "가상 공장 이름 [가정]. 실제 회사나 공장이 아닙니다",
        ["madeAt"] = "P11 Packaging Track-out 공장 초: 셀이 생긴 시각(wip.units.born_at)",
        ["madeMonth"] = "madeAt 을 공장 달력으로 바꾼 달: config factoryEpochDate(공장 0초의 날짜) + shiftStartClock + madeAt [가정]",
        ["capacityAh"] = "P18 Capacity 의 마지막 방전 용량(wip.cell_results.value_num, discharge_ah)",
        ["acirMohm"] = "P22 OCV2 측정기의 ACIR, 등급이 쓴 값(wip.cell_results.values_extra.acir_mohm)",
        ["finalInspection"] = "P23 최종 검사 결과(wip.cell_results.result)",
        ["grade"] = "P23 Track-out 의 MES 등급(values_extra.grade, mdm.grade_bins). 입력이 빠지면 등급 대신 gradeWithheld(values_extra.grade_withheld)",
        ["shipped"] = "출하 셀 목록(inv.shipment_items)과 출하 머리(inv.shipments.shipment_code)",
        ["materialLots"] = "계보 간선(wip.material_edges, 되돌린 간선 제외)을 따라 올라간 입고 자재 lot(wip.material_lots, mdm.materials)",
    };

    /// <summary>The cell's values, each its unit's latest reading of that operation (as P23 grading reads them). Only rank 7: a stack's code is not a cell.</summary>
    public const string PassportSql = """
        SELECT u.unit_code AS Cell, u.born_at::bigint AS MadeAt, p18.value_num AS CapacityAh, (p22.values_extra ->> 'acir_mohm')::float8 AS AcirMohm,
               p23.result AS FinalInspection, p23.values_extra ->> 'grade' AS Grade, p23.values_extra ->> 'grade_withheld' AS GradeWithheld,
               s.shipment_code AS ShipmentCode
        FROM wip.units u
        LEFT JOIN LATERAL (SELECT r.value_num FROM wip.cell_results r WHERE r.unit_id = u.unit_id AND r.op_id = 18 AND r.value_num IS NOT NULL
                           ORDER BY r.measured_at DESC, r.run_id DESC LIMIT 1) p18 ON true
        LEFT JOIN LATERAL (SELECT r.values_extra FROM wip.cell_results r WHERE r.unit_id = u.unit_id AND r.op_id = 22
                           ORDER BY r.measured_at DESC, r.run_id DESC LIMIT 1) p22 ON true
        LEFT JOIN LATERAL (SELECT r.result, r.values_extra FROM wip.cell_results r WHERE r.unit_id = u.unit_id AND r.op_id = 23
                           ORDER BY r.measured_at DESC, r.run_id DESC LIMIT 1) p23 ON true
        LEFT JOIN inv.shipment_items i ON i.cell_id = u.unit_id
        LEFT JOIN inv.shipments s ON s.shipment_id = i.shipment_id
        WHERE u.unit_code = @cell AND u.unit_rank = 7
        """;

    /// <summary>Every material lot (rank 1) above the cell through edges that were not reversed, once each, by material then lot.</summary>
    public const string MaterialLotsSql = """
        WITH RECURSIVE up AS (
          SELECT u.unit_id, u.unit_rank FROM wip.units u WHERE u.unit_code = @cell AND u.unit_rank = 7
          UNION
          SELECT e.parent_id, e.parent_rank FROM up JOIN wip.material_edges e ON e.child_id = up.unit_id AND e.reversed_txn_no IS NULL
        )
        SELECT m.material_code AS Material, u.unit_code AS LotCode
        FROM up JOIN wip.material_lots ml ON ml.unit_id = up.unit_id JOIN mdm.materials m ON m.material_id = ml.material_id JOIN wip.units u ON u.unit_id = up.unit_id
        WHERE up.unit_rank = 1
        ORDER BY m.material_code, u.unit_code
        """;

    sealed record Row(string Cell, long MadeAt, double? CapacityAh, double? AcirMohm, string? FinalInspection, string? Grade, string? GradeWithheld, string? ShipmentCode);

    public static IEndpointRouteBuilder MapPassport(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/cells/{code}/passport", async (string code, OpsData data, LineConfig line, CancellationToken ct) =>
        {
            if (!CellCode.IsMatch(code))
                return Results.BadRequest("셀 코드는 CELL- 와 숫자 8자리입니다. 예: /api/v1/cells/CELL-00000063/passport");
            await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
            var row = await c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(PassportSql, new { cell = code }, cancellationToken: ct));
            if (row is null) return Results.NotFound($"{code} 는 MES에 없습니다. 셀 코드는 P11 포장 Track-out 에서 생깁니다.");
            var lots = (await c.QueryAsync<PassportMaterialLot>(new CommandDefinition(MaterialLotsSql, new { cell = code }, cancellationToken: ct))).ToList();
            // a withheld grade is no grade (fails closed): only a cell P23 graded has one
            var grade = row.GradeWithheld is null ? row.Grade : null;
            return Results.Ok(new CellPassport(row.Cell, PlantCode, LineCode, row.MadeAt, line.MonthOf(row.MadeAt), row.CapacityAh, row.AcirMohm, row.FinalInspection,
                grade, row.GradeWithheld, row.ShipmentCode is not null, row.ShipmentCode, lots, Sources));
        });
        return app;
    }
}
