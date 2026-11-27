-- ProvingLine 0019: P15 formation reports a step summary per cell, and FORM_V_FAULT is judged on the end voltage (P2 realism Task 4, report item 9).
-- Until now P15 judged the formation charge (charge_ah, lsl 89.3 Ah) under a reason that names a voltage fault (0006 relabelled it "화성 충전량 미달" to match).
-- A formation channel ends the charge step at a cut-off voltage and reports, per cell, the voltage it ended at, the charge it put in, the highest cell
-- temperature and the coulombic efficiency (spec/cell-physics.md 6.2). Slots follow PlcUnits.CellSlots[15]:
--   0 charge_ah     (Ah, int32 cell word: RACK-07 sends mAh x10, which no int16 extra holds at 92 Ah)  recorded only from now on
--   1 end_v         (V, x1000 = 1 mV)        judged by the equipment from below, FORM_V_FAULT (seed lsl 4.191 V)
--   2 max_temp_c    (degC, x100)             judged by the equipment from above, FORM_TEMP_HIGH, a new scrap reason (seed usl 28.0 degC)
--   3 coulombic_eff (ratio, x10000)          recorded only
-- FactorySim ties the end voltage to the charge (FormationModel.EndV), so the cells the voltage rule scraps are the ones the charge rule did, except near the limit.
-- Spec rows (ruling G15, carry note N7, as 0012/0013): this file does not close the old P15 charge_ah row or insert the new rows. On a database seeded before this
-- file the charge_ah row stays open but inert (its op_characteristics row is 'record' now, and the Track-in answer, CellJudge and INV-M7 read only rows with a rule),
-- and P15 has no judged row; a fresh database is migrated first and seeded after (db/seed/line1.sql has the new rows).
-- Seeding such a database again does not repair it (the seed back-dates the new rows over readings made against the old ones, INV-M7, and cannot change
-- rows it already has): ./demo start refuses it (db/checks/seeded-before-upgrade.sql) and ./demo reset --yes rebuilds it.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

INSERT INTO mdm.characteristics (characteristic, uom, label_ko) VALUES
  ('end_v',         'V',     '화성 종료 전압(하한 판정)'),
  ('max_temp_c',    'degC',  '화성 중 최고 셀 온도(상한 판정)'),
  ('coulombic_eff', 'ratio', '화성 쿨롱 효율(기록만)');

INSERT INTO mdm.reason_codes (reason_code, category, label_ko, needs_approval) VALUES ('FORM_TEMP_HIGH', 'scrap', '화성 중 셀 온도 초과', false);
UPDATE mdm.reason_codes SET label_ko = '화성 종료 전압 미달' WHERE reason_code = 'FORM_V_FAULT';

UPDATE mdm.op_characteristics SET judged_by = 'record', rule = NULL, ng_reason = NULL WHERE op_id = 15 AND characteristic = 'charge_ah';
INSERT INTO mdm.op_characteristics (op_id, characteristic, area, slot, judged_by, rule, ng_reason) VALUES
  (15, 'end_v',         'cell', 1, 'equipment', 'limit', 'FORM_V_FAULT'),
  (15, 'max_temp_c',    'cell', 2, 'equipment', 'limit', 'FORM_TEMP_HIGH'),
  (15, 'coulombic_eff', 'cell', 3, 'record',    NULL,    NULL);

SELECT ops.apply_catalog_grants();
