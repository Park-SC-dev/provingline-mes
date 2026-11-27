-- ProvingLine 0013: P09 Hi-pot judges an insulation resistance, and records the test voltage and the leak current (P1 realism Task 5, report item 2).
-- The old value was a leak of about 0.30 mA with an upper limit of 0.55 mA. At the 250 V a stack is tested with, 0.30 mA is 0.83 MOhm, about 240 times worse than the
-- 200 MOhm that a plant takes as its limit, so a good stack would have failed by thousands. ir_mohm is judged from below (lsl 200, seed line1.sql: HIPOT_FAIL, the
-- same 0.1 % + burr probability as before); test_voltage_v (V) and leak_ua (uA, = V / MOhm) are recorded and judged by nothing. Slots follow PlcUnits.CellSlots: 0, 1, 2.
-- The old characteristic row hipot_leak_ma stays (stored readings and spec rows may name it); only its mapping to P09 goes.
-- Old spec rows (carry notes N2, N7), decided together with 0012's stack_error_um: this file does not close them. mdm.spec_limits is a versioned table that mdm.guard_versioned
-- guards (a close needs an approved change request whose effective_at is the valid_to, and a migration cannot know the factory clock), so a stale row on a database seeded before
-- 0012/0013 stays open but inert: the Track-in answer, MES CellJudge, INV-M7 and the trace page reach a spec row through mdm.op_characteristics, which no longer names it.
-- The new rows (align_mean_um, ir_mohm) come from the seed (db/seed/line1.sql); a database seeded before this file has none. A fresh database is migrated first and
-- seeded after.
-- Seeding such a database again does not repair it (the seed back-dates the new rows over readings made against the old ones, INV-M7, and cannot change
-- rows it already has): ./demo start refuses it (db/checks/seeded-before-upgrade.sql) and ./demo reset --yes rebuilds it.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

INSERT INTO mdm.characteristics (characteristic, uom, label_ko) VALUES
  ('ir_mohm',        'MOhm', '절연저항(하한 판정)'),
  ('test_voltage_v', 'V',    'Hi-pot 시험 전압(기록만)'),
  ('leak_ua',        'uA',   'Hi-pot 누설 전류(기록만)');

UPDATE mdm.characteristics SET label_ko = label_ko || ' (폐기, 0012~0014)' WHERE characteristic = 'hipot_leak_ma' AND label_ko NOT LIKE '%(폐기, 0012~0014)';

DELETE FROM mdm.op_characteristics WHERE op_id = 9 AND characteristic = 'hipot_leak_ma';
INSERT INTO mdm.op_characteristics (op_id, characteristic, area, slot, judged_by, rule, ng_reason) VALUES
  (9, 'ir_mohm',        'cell', 0, 'equipment', 'limit', 'HIPOT_FAIL'),
  (9, 'test_voltage_v', 'cell', 1, 'record',    NULL,    NULL),
  (9, 'leak_ua',        'cell', 2, 'record',    NULL,    NULL);
