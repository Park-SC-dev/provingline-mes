-- ProvingLine 0024: a MES-judged summary that must be in the Track-out, and the Hold when it is not (final review item 2).
-- Until now a MES-judged summary (0016~0023) that a Track-out did not carry was judged nothing and the run went on: the only judgment left that failed open.
-- mdm.op_characteristics.required says which summaries every run (or every group) must report; a Track-out without one, while its spec row is in force at the
-- run's Track-in, places a quality Hold SUMMARY_MISSING on the run's lot, as a summary NG does (its descendants and, at P06, the dry batch's lots too).
-- A summary with no spec row in force is not judged, so it is not required either: the stacker-only scenario and the test fixtures, which seed no summary row,
-- see no change.
--   every_run    P08 dew_point_c, P16 temp_avg_c: every tray reports them (one dew point per factory hour, the chamber average of its stay)
--   cathode      P01 solid_pct, P03 loading_mg_cm2, P04 thickness_um: on cathode equipment only (mdm.equipment.pole 'C'); the anode slurry and graphite have no
--                sourced coefficients, so an anode batch or roll reports none of them (FactorySim LinePhysics) [미확인]
--   group_first  P06 moisture_ppm: one Karl Fischer value per dry batch, sent with the batch's first Track-out; a later run of the group needs none when one run of
--                the same run_group_id on the same equipment already stored it
-- Not required: P11 peel_n_15mm (one tray in ten is peeled, spec 4장) and every recorded value.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

ALTER TABLE mdm.op_characteristics ADD COLUMN required text
  CONSTRAINT ck_op_characteristics_required CHECK (required IN ('every_run','cathode','group_first'));
ALTER TABLE mdm.op_characteristics ADD CONSTRAINT ck_op_characteristics_required_summary
  CHECK (required IS NULL OR (area = 'summary' AND judged_by = 'mes' AND rule = 'limit'));
COMMENT ON COLUMN mdm.op_characteristics.required IS 'MES 판정 요약이 Track-out 에 꼭 있어야 하는지. every_run 은 실행마다, cathode 는 양극 설비(pole C)에서만, group_first 는 건조 묶음에서 처음 한 번. 규격 행이 있는데 빠지면 lot 에 SUMMARY_MISSING Hold(0024). NULL 은 없어도 됨';

INSERT INTO mdm.reason_codes (reason_code, category, label_ko, needs_approval) VALUES
  ('SUMMARY_MISSING', 'hold', '필수 요약 값 없음(MES 판정 불가)', false);

UPDATE mdm.op_characteristics SET required = x.required
FROM (VALUES (1, 'solid_pct', 'cathode'), (3, 'loading_mg_cm2', 'cathode'), (4, 'thickness_um', 'cathode'), (6, 'moisture_ppm', 'group_first'),
             (8, 'dew_point_c', 'every_run'), (16, 'temp_avg_c', 'every_run')) AS x(op_id, characteristic, required)
WHERE op_characteristics.op_id = x.op_id AND op_characteristics.characteristic = x.characteristic AND op_characteristics.area = 'summary';

SELECT ops.apply_catalog_grants();
