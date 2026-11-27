-- ProvingLine 0021: P10 tab welding, P12 filling and P17 degassing report the signature values a plant records for them (P2 realism Task 6, report items 10, 11, 12).
-- P10 judged a weld resistance (weld_mohm, upper 0.155 mOhm, WELD_R_HIGH); no public source describes an inline weld resistance measurement on an ultrasonic tab
-- welder, so the value is retired. An ultrasonic welder reports its own cycle: the weld time, the energy, the amplitude, and the height after the weld. Slots follow
-- PlcUnits.CellSlots:
--   P10 0 weld_time_ms   (ms, TAB-1 x10, TAB-2 in s x100000)  judged by the equipment from above, WELD_WINDOW (seed usl 441.2 ms): horn wear makes the same
--                                                              energy take longer [V Herrmann], so its mean rises with the welder's uses since the PM
--       1 weld_energy_j  (J, x10)                            recorded only (no public production energy window [미확인])
--       2 amplitude_um   (um, x100)                          recorded only
--       3 post_height_mm (mm, x1000)                         judged by the equipment both ways, WELD_WINDOW (seed 1.10~1.30 mm, 5 sd: about 0)
--   P12 0 fill_g         (g, x100)                           judged, FILL_QTY (seed 198.45~201.55 g: sd 0.5 g now, from the +-0.5~1 % dosing accuracy [V])
--       1 pre_weight_g   (g, x10)                            recorded: the cell weighed before filling
--       2 post_weight_g  (g, x10)                            recorded: weighed after filling, pre_weight_g + fill_g
--       3 vacuum_kpa     (kPa, x10)                          recorded: the filling vacuum (-95 kPa [V])
--   P17 0 weight_loss_g  (g, x1000)                          judged, DEGAS_SEAL, unchanged (2.0 +-0.25 g, usl 2.72: no public value [미확인], the code's value is canonical [가정])
--       1 vacuum_kpa     (kPa, x10)                          recorded: the degassing vacuum (-95 kPa [V Pengjin])
--       2 seal2_temp_c   (degC, x10)                         recorded: the second seal's temperature
-- WELD_WINDOW is a new scrap reason (ruling G1: cell NG reasons use 'scrap'). WELD_R_HIGH stays: stored scraps and the ledger may name it.
-- The weld_mohm characteristic row stays (stored readings and spec rows may name it) and says it is retired; its P10 mapping goes.
-- Spec rows (ruling G15, carry note N7, as 0012~0014 and 0019): this file does not close the old P10 weld_mohm or P12 fill_g rows and does not insert the new ones.
-- On a database seeded before this file the weld_mohm row stays open but inert (no op_characteristics row names it, and the Track-in answer, CellJudge and INV-M7
-- reach spec rows only through op_characteristics), P10 has no judged row and P12 keeps the old 193.8~206.2 g window. A fresh database is migrated first and seeded
-- after (db/seed/line1.sql has the new rows).
-- Seeding such a database again does not repair it (the seed back-dates the new rows over readings made against the old ones, INV-M7, and cannot change
-- rows it already has): ./demo start refuses it (db/checks/seeded-before-upgrade.sql) and ./demo reset --yes rebuilds it.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

INSERT INTO mdm.characteristics (characteristic, uom, label_ko) VALUES
  ('weld_time_ms',   'ms',   '초음파 용접 시간(상한 판정, 혼 마모로 늘어남)'),
  ('weld_energy_j',  'J',    '초음파 용접 에너지(기록만)'),
  ('amplitude_um',   'um',   '초음파 용접 진폭(기록만)'),
  ('post_height_mm', 'mm',   '용접 후 탭 높이(양측 판정)'),
  ('pre_weight_g',   'g',    '주액 전 셀 무게(기록만)'),
  ('post_weight_g',  'g',    '주액 후 셀 무게(기록만, 주액 전 무게 + 주액량)'),
  ('vacuum_kpa',     'kPa',  '진공도(기록만)'),
  ('seal2_temp_c',   'degC', '디개싱 2차 실링 온도(기록만)');

UPDATE mdm.characteristics SET label_ko = label_ko || ' (폐기, 0021)' WHERE characteristic = 'weld_mohm' AND label_ko NOT LIKE '%(폐기, 0021)';

INSERT INTO mdm.reason_codes (reason_code, category, label_ko, needs_approval) VALUES ('WELD_WINDOW', 'scrap', '용접 품질창 이탈', false);

DELETE FROM mdm.op_characteristics WHERE op_id = 10 AND characteristic = 'weld_mohm';
INSERT INTO mdm.op_characteristics (op_id, characteristic, area, slot, judged_by, rule, ng_reason) VALUES
  (10, 'weld_time_ms',   'cell', 0, 'equipment', 'limit', 'WELD_WINDOW'),
  (10, 'weld_energy_j',  'cell', 1, 'record',    NULL,    NULL),
  (10, 'amplitude_um',   'cell', 2, 'record',    NULL,    NULL),
  (10, 'post_height_mm', 'cell', 3, 'equipment', 'limit', 'WELD_WINDOW'),
  (12, 'pre_weight_g',   'cell', 1, 'record',    NULL,    NULL),
  (12, 'post_weight_g',  'cell', 2, 'record',    NULL,    NULL),
  (12, 'vacuum_kpa',     'cell', 3, 'record',    NULL,    NULL),
  (17, 'vacuum_kpa',     'cell', 1, 'record',    NULL,    NULL),
  (17, 'seal2_temp_c',   'cell', 2, 'record',    NULL,    NULL);

SELECT ops.apply_catalog_grants();
