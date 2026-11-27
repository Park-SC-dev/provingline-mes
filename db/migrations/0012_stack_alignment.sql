-- ProvingLine 0012: P08 reports the stack alignment as a signed offset judged on both sides, plus two recorded values (P1 realism Task 4, report item 5).
-- The old stack error was N(100, 40) judged on its upper side only: a mean of 100 um is a reduction of the overhang, not an error, and a stack shifted the other way
-- passed however far it was. align_mean_um is signed (mean 0) and judged between -250 and 250 um (STK_MISALIGN, seed line1.sql); align_max_abs_um (largest sheet offset of
-- the 40 sheets) and sep_tension_n (separator tension) are recorded and judged by nothing. Slots follow PlcUnits.CellSlots: 0, 1, 2.
-- The old characteristic row stack_error_um stays (stored readings and spec rows may name it); only its mapping to P08 goes.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

INSERT INTO mdm.characteristics (characteristic, uom, label_ko) VALUES
  ('align_mean_um',    'um', '정렬 오차(부호 있음, 양측 판정)'),
  ('align_max_abs_um', 'um', '정렬 오차 최대 절댓값(40장 중, 기록만)'),
  ('sep_tension_n',    'N',  '분리막 장력(기록만)');

UPDATE mdm.characteristics SET label_ko = label_ko || ' (폐기, 0012~0014)' WHERE characteristic = 'stack_error_um' AND label_ko NOT LIKE '%(폐기, 0012~0014)';

DELETE FROM mdm.op_characteristics WHERE op_id = 8 AND characteristic = 'stack_error_um';
INSERT INTO mdm.op_characteristics (op_id, characteristic, area, slot, judged_by, rule, ng_reason) VALUES
  (8, 'align_mean_um',    'cell', 0, 'equipment', 'limit', 'STK_MISALIGN'),
  (8, 'align_max_abs_um', 'cell', 1, 'record',    NULL,    NULL),
  (8, 'sep_tension_n',    'cell', 2, 'record',    NULL,    NULL);

-- Timing (carry note N2): the spec row of align_mean_um comes from the seed (db/seed/line1.sql) with the seed's valid_from, so a database seeded before this file has
-- no limit for it. A fresh database is migrated first and seeded after.
-- Seeding such a database again does not repair it (the seed back-dates the new rows over readings made against the old ones, INV-M7, and cannot change
-- rows it already has): ./demo start refuses it (db/checks/seeded-before-upgrade.sql) and ./demo reset --yes rebuilds it.
