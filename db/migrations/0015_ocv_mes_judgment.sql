-- ProvingLine 0015: the P22 judgment is split between the OCV2 tester and MES (P1 realism Task 7, report item 4).
-- Until now the tester itself applied the tray rule (drop OCV1 - OCV2 over the tray median, OcvDropRule) with OCV1 values it had kept from P20. A tester does not
-- see the other trays' history: it measures. Now:
--   P22 ocv2_v (V, cell slot 0) is judged by the equipment on its range only, 3.40~3.70 V (seed line1.sql), and a cell outside it is scrapped as OCV_RANGE (new code).
--   acir_mohm (mOhm, slot 1) and t_c (degC, slot 2, the tray's measuring temperature T2) are recorded.
--   ocv_drop_v (derived) is judged by MES at Track-out with the same arithmetic (Plant.Mes OcvJudge -> OcvDropRule) and a cell it makes NG is scrapped as OCV_NG.
--   k_value (derived, mV/day = drop * 1000 / days from the lot's P20 readings) is recorded; the grade (GradeRule) reads it with acir_mohm.
--   MES writes both derived values, the median, the K limit, the days and mes_ng (true when only MES made the cell NG) into the P22 reading's values_extra;
--   the P23 Track-in answer's SortOut names the positions of the lot's latest P22 run that MES made NG, so P23 takes those cells out of the tray.
-- P20 ocv1_v stays record-only (cell slot 0), as 0011 made it. This file updates the 0011 rows of P22 and inserts only the new ones (ruling F5).
-- Spec rows (carry notes N2, N7, controller ruling at Task 5): this file inserts none. The ocv2_v row (3.40~3.70 V) comes from the seed: a database seeded before
-- this file has no ocv2_v row (MES keeps judging the drop with the existing ocv_drop_v row).
-- Seeding such a database again does not repair it (the seed back-dates the new rows over readings made against the old ones, INV-M7, and cannot change
-- rows it already has): ./demo start refuses it (db/checks/seeded-before-upgrade.sql) and ./demo reset --yes rebuilds it.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

INSERT INTO mdm.characteristics (characteristic, uom, label_ko) VALUES
  ('acir_mohm', 'mOhm', 'ACIR 교류 내부저항(기록만, 등급 입력)'),
  ('t_c',       'degC', 'OCV2 측정 온도 T2(기록만)');

INSERT INTO mdm.reason_codes (reason_code, category, label_ko, needs_approval) VALUES ('OCV_RANGE', 'scrap', 'OCV 측정 범위 이탈', false);

UPDATE mdm.op_characteristics SET judged_by = 'equipment', rule = 'limit', ng_reason = 'OCV_RANGE' WHERE op_id = 22 AND characteristic = 'ocv2_v';
UPDATE mdm.op_characteristics SET judged_by = 'mes' WHERE op_id = 22 AND characteristic = 'ocv_drop_v';
INSERT INTO mdm.op_characteristics (op_id, characteristic, area, slot, judged_by, rule, ng_reason) VALUES
  (22, 'acir_mohm', 'cell',    1,    'record', NULL, NULL),
  (22, 't_c',       'cell',    2,    'record', NULL, NULL),
  (22, 'k_value',   'derived', NULL, 'record', NULL, NULL);

-- INV-M7, restated whole (ruling F5): stored OK cells that the spec row valid at their measurement makes NG, per judged characteristic, whoever judges it.
-- A limit row reads slot 0 from value_num, an extra slot or a derived value from values_extra under the characteristic's name (carry note N1: a derived limit row
-- reads the value MES stored); an OK cell with no value on a judged row is a violation too. rule ocv_drop (P22, judged by MES since this file) is the arithmetic
-- of 0005 and OcvDropRule: OCV1 = the unit's latest P20 value_num, drop = OCV1 - the P22 value_num, the lower median (percentile_disc(0.5)) of the run's drops,
-- the fixed 5.4 mV below 12 judged cells; an OK P22 cell whose unit has no OCV1 is a violation (MES makes such a cell NG, it never passes it).
UPDATE ops.invariant_checks SET check_sql = $$WITH j AS (SELECT r.run_id, r.unit_id, r.result, r.value_num, s.characteristic, s.lsl, s.usl, oc.rule, CASE WHEN oc.area = 'cell' AND oc.slot = 0 THEN r.value_num WHEN oc.area IN ('cell','derived') THEN (r.values_extra ->> oc.characteristic)::float8 END AS v FROM wip.cell_results r JOIN mdm.op_characteristics oc ON oc.op_id = r.op_id AND oc.judged_by IN ('equipment','mes') AND oc.rule IS NOT NULL JOIN mdm.spec_limits s ON s.op_id = r.op_id AND s.characteristic = oc.characteristic AND s.valid @> r.measured_at::bigint), d AS (SELECT j.run_id, j.unit_id, j.result, j.usl, o.value_num - j.value_num AS drop_v FROM j LEFT JOIN LATERAL (SELECT c.value_num FROM wip.cell_results c WHERE c.unit_id = j.unit_id AND c.op_id = 20 AND c.value_num IS NOT NULL ORDER BY c.measured_at DESC, c.run_id DESC LIMIT 1) o ON true WHERE j.rule = 'ocv_drop'), m AS (SELECT run_id, count(drop_v) AS n, percentile_disc(0.5) WITHIN GROUP (ORDER BY drop_v) AS med FROM d GROUP BY run_id) SELECT j.run_id, j.unit_id FROM j WHERE j.rule = 'limit' AND j.result = 'OK' AND (j.v IS NULL OR j.v < j.lsl OR j.v > j.usl) UNION ALL SELECT d.run_id, d.unit_id FROM d JOIN m USING (run_id) WHERE d.result = 'OK' AND (d.drop_v IS NULL OR CASE WHEN m.n < 12 THEN d.drop_v > 0.0054::float8 ELSE d.drop_v - m.med > d.usl END)$$
WHERE invariant_id = 'INV-M7';

SELECT ops.apply_catalog_grants();
