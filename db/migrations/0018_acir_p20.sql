-- ProvingLine 0018: the OCV1 tester (P20) reports the cell's ACIR and its measuring temperature too (P2 realism Task 3, report item 8).
-- ACIR is now a hidden value of each cell (FactorySim cell:{stack_code}:x, true ACIR N(0.50, 0.03) mOhm [E]) that both OCV readings measure with their own meter
-- noise N(0, 0.002) mOhm [E], instead of an independent number at P22 alone. So P20 gets the same two extras P22 has had since 0015:
--   P20 acir_mohm (mOhm, cell slot 1) and t_c (degC, cell slot 2, the tray's measuring temperature T1) are recorded, nothing judges them.
-- The grade (GradeRule) keeps reading P22's ACIR (the latest reading before P23); P20's is stored in values_extra under the same name for the record.
-- t_c's label now names both readings. Spec rows: none (record-only).
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

INSERT INTO mdm.op_characteristics (op_id, characteristic, area, slot, judged_by, rule, ng_reason) VALUES
  (20, 'acir_mohm', 'cell', 1, 'record', NULL, NULL),
  (20, 't_c',       'cell', 2, 'record', NULL, NULL);

UPDATE mdm.characteristics SET label_ko = 'OCV 측정 온도(P20 T1, P22 T2, 기록만)' WHERE characteristic = 't_c';
UPDATE mdm.characteristics SET label_ko = 'ACIR 교류 내부저항(P20·P22 기록, 등급 입력)' WHERE characteristic = 'acir_mohm';

SELECT ops.apply_catalog_grants();
