-- ProvingLine 0017: the electrode summaries are judged by MES (P2 realism Task 2, report items 7 and 19), and a stored summary belongs to its run's operation.
-- FactorySim now sends P01 solids and viscosity, P03 the coating gauge's loading statistics over 1,000 profiles (cathode rolls; ruling G7), P04 thickness,
-- porosity and density, P05 the width, P06 one Karl Fischer moisture per dry batch, P07 the coil's tab CCD NG count. Four of them get a MES limit here; the rest stay
-- recorded (0016). A NG places a quality Hold (0016), with these Hold reasons (ruling G1: category 'hold'):
--   P01 solid_pct      70–75 %          SLURRY_QC     [P Chalmers]
--   P03 loading_mg_cm2 19.6–20.4 mg/cm2 LOADING_OOS   [P Yourey 2020 ±0.4 mg/cm2 모델링 가정, 원문 미열람]
--   P04 thickness_um   58.91 ±3 um      THICKNESS_OOS [P Yourey 모델링 가정, 원문 미열람; 공칭 = 10 × 20 / (4.85 × 0.70) E 계산]
--   P06 moisture_ppm   ≤ 400 ppm        DRY_MOISTURE  [가정: NCM 약 300 ppm 양호 P KIT, LFP 약 500 ppm P KIT 사이]
-- Spec rows (carry note N7, ruling G15): this file inserts none. They come from the seed; a database seeded before this file stores these values unjudged
-- (OK, no spec row).
-- Seeding such a database again does not repair it (the seed back-dates the new rows over readings made against the old ones, INV-M7, and cannot change
-- rows it already has): ./demo start refuses it (db/checks/seeded-before-upgrade.sql) and ./demo reset --yes rebuilds it.
-- Carry note C3: qual.run_measurements.op_id must be its run's operation. A composite foreign key on (run_id, op_id) says it; step_results gets the unique key it
-- needs (run_id alone is already its key, so the pair is unique by construction).
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

INSERT INTO mdm.reason_codes (reason_code, category, label_ko, needs_approval) VALUES
  ('SLURRY_QC',     'hold', '슬러리 고형분 규격 밖', false),
  ('LOADING_OOS',   'hold', '코팅 로딩 롤 평균 규격 밖', false),
  ('THICKNESS_OOS', 'hold', '압연 두께 규격 밖', false),
  ('DRY_MOISTURE',  'hold', '건조 뒤 수분 상한 초과', false);

UPDATE mdm.op_characteristics SET judged_by = 'mes', rule = 'limit', ng_reason = x.reason
FROM (VALUES (1, 'solid_pct', 'SLURRY_QC'), (3, 'loading_mg_cm2', 'LOADING_OOS'), (4, 'thickness_um', 'THICKNESS_OOS'), (6, 'moisture_ppm', 'DRY_MOISTURE'))
  AS x(op_id, characteristic, reason)
WHERE op_characteristics.op_id = x.op_id AND op_characteristics.characteristic = x.characteristic AND op_characteristics.area = 'summary';

ALTER TABLE wip.step_results ADD CONSTRAINT uq_step_results_run_op UNIQUE (run_id, op_id);
ALTER TABLE qual.run_measurements ADD CONSTRAINT fk_run_measurements_run_op FOREIGN KEY (run_id, op_id) REFERENCES wip.step_results (run_id, op_id);
COMMENT ON COLUMN qual.run_measurements.op_id IS '공정. 실행의 공정과 같아야 합니다(fk_run_measurements_run_op, 0017). 특성과 시각을 붙인 인덱스의 앞 칸이라 SPC 조회가 빠릅니다';

SELECT ops.apply_catalog_grants();
