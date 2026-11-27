-- ProvingLine 0005: the M2 cell physics' OCV2 rule (spec/cell-physics.md 5.3, process-units P22).
-- P22 is judged on the drop OCV1 − OCV2 against the median drop of its tray, not on the OCV2 value: NG when drop − median > usl (2.4 mV), or, with fewer
-- than 12 judged cells, when drop > 5.4 mV. The usl lives in the P22 spec row of the new characteristic ocv_drop_v; 12 and 5.4 mV are the rule's own [가정]
-- constants (ProvingLine.Contracts.OcvDropRule). MES CellJudge, the equipment and INV-M7 below compute it the same way: one subtraction of the stored doubles,
-- the lower median (percentile_disc(0.5)), no average, so they agree at the limit.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

INSERT INTO mdm.characteristics VALUES ('ocv_drop_v','V','OCV 강하(OCV1 - OCV2), 트레이 중앙값 대비 판정')
ON CONFLICT DO NOTHING;

-- INV-M7: stored OK cells that the spec row valid at their measurement makes NG. P22 rows (ocv_drop_v) are re-judged with the tray rule over the run's cells,
-- each cell's OCV1 being its unit's latest P20 reading (the one Track-out judged with).
UPDATE ops.invariant_checks SET check_sql = $$WITH j AS (SELECT r.run_id, r.unit_id, r.result, r.value_num, s.characteristic, s.lsl, s.usl FROM wip.cell_results r JOIN mdm.spec_limits s ON s.op_id = r.op_id AND s.characteristic <> 'tool_strokes' AND s.valid @> r.measured_at::bigint), d AS (SELECT j.run_id, j.unit_id, j.result, j.usl, o.value_num - j.value_num AS drop_v FROM j CROSS JOIN LATERAL (SELECT c.value_num FROM wip.cell_results c WHERE c.unit_id = j.unit_id AND c.op_id = 20 AND c.value_num IS NOT NULL ORDER BY c.measured_at DESC, c.run_id DESC LIMIT 1) o WHERE j.characteristic = 'ocv_drop_v'), m AS (SELECT run_id, count(*) AS n, percentile_disc(0.5) WITHIN GROUP (ORDER BY drop_v) AS med FROM d GROUP BY run_id) SELECT j.run_id, j.unit_id FROM j WHERE j.characteristic <> 'ocv_drop_v' AND j.result = 'OK' AND (j.value_num < j.lsl OR j.value_num > j.usl) UNION ALL SELECT d.run_id, d.unit_id FROM d JOIN m USING (run_id) WHERE d.result = 'OK' AND CASE WHEN m.n < 12 THEN d.drop_v > 0.0054::float8 ELSE d.drop_v - m.med > d.usl END$$
WHERE invariant_id = 'INV-M7';
