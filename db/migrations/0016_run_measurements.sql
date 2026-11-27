-- ProvingLine 0016: per-operation Summary slots are stored and judged (P2 realism Task 1, report items 7, 15, 19; the peel sample of P1 item 3).
-- Until now a Track-out's Summary values (roll, batch and tray summaries) went into the request hash only: no table held them, and a roll whose loading was out of
-- spec could not be seen or stopped. Now:
--   Each operation names what it reports in each Summary slot (PlcUnits.SummarySlots, the PLC Summary words read by the record's operation; RollV3 has eight).
--     mdm.op_characteristics gets one area 'summary' row per slot, so the summary values become characteristics (mdm.characteristics, below).
--   qual.run_measurements stores every value per run and characteristic, append only. MES judges a value whose row says judged_by 'mes' with rule 'limit'
--     against the spec row valid at the run's Track-in (Plant.Mes SummaryJudge); every other value is recorded, OK.
--   A summary NG scraps nothing: the Track-out places a quality Hold on the run's lot and on every open lot made from it (wip.material_edges), with the row's
--     ng_reason (a Hold reason here, never a scrap reason), so the next Track-in of any of them is refused HOLD (INV-H1).
--   In this task only P11's peel sample (peel_n_15mm, one tray in ten, lower limit 40 N/15mm from the seed) is MES-judged; P03/P04/P05 values come with Task 2,
--     P08's dew point and the aging temperatures with Task 8, each with its own MES rows.
-- INV-M7 is restated whole: its cell part joins only area 'cell' and 'derived' rows (a summary row must not re-judge cells), and it re-judges stored summaries too.
-- Spec rows (carry note N7): this file inserts none. The peel row (11, peel_n_15mm, lsl 40) comes from the seed; a database seeded before this file stores the peel
-- samples unjudged (OK, no spec row).
-- Seeding such a database again does not repair it (the seed back-dates the new rows over readings made against the old ones, INV-M7, and cannot change
-- rows it already has): ./demo start refuses it (db/checks/seeded-before-upgrade.sql) and ./demo reset --yes rebuilds it.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

-- The summary values, until now names in code only (PlcUnits). Units are this project's [가정]; N/15mm is the peel force per 15 mm strip width.
INSERT INTO mdm.characteristics (characteristic, uom, label_ko) VALUES
  ('loading_mg_cm2',     'mg/cm2', '코팅 로딩 롤 평균'),
  ('loading_min_mg_cm2', 'mg/cm2', '코팅 로딩 롤 최소'),
  ('loading_max_mg_cm2', 'mg/cm2', '코팅 로딩 롤 최대'),
  ('loading_sd_mg_cm2',  'mg/cm2', '코팅 로딩 롤 표준편차'),
  ('loading_profiles',   'count',  '코팅 로딩 측정 프로파일 수'),
  ('thickness_um',       'um',     '전극 두께 롤 평균'),
  ('line_speed_m_min',   'm/min',  '라인 속도 롤 평균'),
  ('ng_length_m',        'm',      '코팅 NG 구간 길이'),
  ('porosity_pct',       '%',      '압연 공극률'),
  ('density_g_cm3',      'g/cm3',  '압연 전극 밀도'),
  ('width_mm',           'mm',     '슬릿 폭 롤 평균'),
  ('tab_ng_count',       'count',  '노칭 탭 NG 수'),
  ('solid_pct',          '%',      '슬러리 고형분'),
  ('viscosity_cp',       'cP',     '슬러리 점도'),
  ('moisture_ppm',       'ppm',    '건조 뒤 잔류 수분'),
  ('dew_point_c',        'degC',   '드라이룸 이슬점'),
  ('peel_n_15mm',        'N/15mm', '파우치 실링 박리 강도 표본'),
  ('temp_avg_c',         'degC',   '에이징 온도 평균'),
  ('temp_min_c',         'degC',   '에이징 온도 최소'),
  ('temp_max_c',         'degC',   '에이징 온도 최대'),
  ('duration_s',         's',      '에이징 시간');

-- A summary NG holds the lot, so its cause is a Hold reason (ruling G1: category 'hold'). Peel strength below the MES lower limit [V Pengjin ≥40 N/15mm, 준용 가정].
INSERT INTO mdm.reason_codes (reason_code, category, label_ko, needs_approval) VALUES ('SEAL_PEEL_LOW', 'hold', '실링 박리 강도 부족(표본)', false);

-- One row per Summary slot of PlcUnits.SummarySlots (Op_characteristics_match_summary_slots). Recorded except P11's peel sample, which MES judges.
INSERT INTO mdm.op_characteristics (op_id, characteristic, area, slot, judged_by, rule, ng_reason) VALUES
  (1,  'solid_pct',          'summary', 1, 'record', NULL,    NULL),
  (1,  'viscosity_cp',       'summary', 2, 'record', NULL,    NULL),
  (3,  'loading_mg_cm2',     'summary', 1, 'record', NULL,    NULL),
  (3,  'loading_min_mg_cm2', 'summary', 2, 'record', NULL,    NULL),
  (3,  'loading_max_mg_cm2', 'summary', 3, 'record', NULL,    NULL),
  (3,  'loading_sd_mg_cm2',  'summary', 4, 'record', NULL,    NULL),
  (3,  'loading_profiles',   'summary', 5, 'record', NULL,    NULL),
  (3,  'thickness_um',       'summary', 6, 'record', NULL,    NULL),
  (3,  'line_speed_m_min',   'summary', 7, 'record', NULL,    NULL),
  (3,  'ng_length_m',        'summary', 8, 'record', NULL,    NULL),
  (4,  'thickness_um',       'summary', 1, 'record', NULL,    NULL),
  (4,  'porosity_pct',       'summary', 2, 'record', NULL,    NULL),
  (4,  'density_g_cm3',      'summary', 3, 'record', NULL,    NULL),
  (4,  'line_speed_m_min',   'summary', 4, 'record', NULL,    NULL),
  (5,  'width_mm',           'summary', 1, 'record', NULL,    NULL),
  (5,  'line_speed_m_min',   'summary', 2, 'record', NULL,    NULL),
  (6,  'moisture_ppm',       'summary', 1, 'record', NULL,    NULL),
  (7,  'tab_ng_count',       'summary', 1, 'record', NULL,    NULL),
  (8,  'dew_point_c',        'summary', 1, 'record', NULL,    NULL),
  (11, 'peel_n_15mm',        'summary', 1, 'mes',    'limit', 'SEAL_PEEL_LOW'),
  (13, 'temp_avg_c',         'summary', 1, 'record', NULL,    NULL),
  (13, 'temp_min_c',         'summary', 2, 'record', NULL,    NULL),
  (13, 'temp_max_c',         'summary', 3, 'record', NULL,    NULL),
  (13, 'duration_s',         'summary', 4, 'record', NULL,    NULL),
  (16, 'temp_avg_c',         'summary', 1, 'record', NULL,    NULL),
  (16, 'temp_min_c',         'summary', 2, 'record', NULL,    NULL),
  (16, 'temp_max_c',         'summary', 3, 'record', NULL,    NULL),
  (16, 'duration_s',         'summary', 4, 'record', NULL,    NULL),
  (21, 'temp_avg_c',         'summary', 1, 'record', NULL,    NULL),
  (21, 'temp_min_c',         'summary', 2, 'record', NULL,    NULL),
  (21, 'temp_max_c',         'summary', 3, 'record', NULL,    NULL),
  (21, 'duration_s',         'summary', 4, 'record', NULL,    NULL);

-- A judged summary always names its Hold cause: a summary NG with no reason could place no Hold (fails closed at the master data, not at a Track-out).
ALTER TABLE mdm.op_characteristics ADD CONSTRAINT ck_op_characteristics_summary_reason CHECK (area <> 'summary' OR judged_by = 'record' OR ng_reason IS NOT NULL);
COMMENT ON COLUMN mdm.op_characteristics.ng_reason IS '이 특성이 NG 를 낼 때의 사유. cell·derived 는 셀 폐기 사유(scrap), summary 는 lot 에 거는 Hold 사유(hold, 0016). record 는 NULL';
COMMENT ON COLUMN mdm.op_characteristics.area IS '값이 있는 곳. cell 은 셀 블록 슬롯, summary 는 그 공정의 Summary 칸(실행당 한 값, qual.run_measurements), derived 는 PLC 에 없고 MES 가 계산하는 값';

CREATE TABLE qual.run_measurements (
  measured_at    ops.factory_ts NOT NULL,
  run_id         bigint   NOT NULL CONSTRAINT fk_run_measurements_run REFERENCES wip.step_results,
  op_id          smallint NOT NULL CONSTRAINT fk_run_measurements_operation REFERENCES mdm.operations,
  characteristic text     NOT NULL CONSTRAINT fk_run_measurements_characteristic REFERENCES mdm.characteristics,
  value_num      double precision NOT NULL,
  result         char(2)  NOT NULL CONSTRAINT ck_run_measurements_result CHECK (result IN ('OK','NG')),
  spec_limit_id  integer  CONSTRAINT fk_run_measurements_spec REFERENCES mdm.spec_limits,
  PRIMARY KEY (run_id, characteristic)
);
CREATE INDEX ix_run_measurements_op_time ON qual.run_measurements (op_id, characteristic, measured_at);
CREATE TRIGGER tg_run_measurements_immutable BEFORE UPDATE OR DELETE ON qual.run_measurements FOR EACH ROW EXECUTE FUNCTION ops.forbid_mutation();
SELECT ops.doc('qual.run_measurements', '공정 실행 하나의 요약 값(롤 로딩, 박리 표본, 에이징 온도 등)을 특성마다 한 행씩 둡니다. 롤 단위 품질을 조회하고 MES 판정과 Hold 근거를 남깁니다.',
  'QUAL', 'mes', 'append', NULL, 100000, 500000, '데모 전체 보존', '안 함. 실행당 최대 8행이라 셀 측정값보다 훨씬 적습니다 [E 계산]', $c$
measured_at    | 측정 공장 시각. Track-out 시각이고 INV-M7 이 이 시각의 규격으로 다시 판정합니다
run_id         | 이 값을 낸 공정 실행. 설비, lot, 금형을 여기서 찾습니다
op_id          | 공정. 특성과 시각을 붙인 인덱스의 앞 칸이라 SPC 조회가 빠릅니다
characteristic | 특성 이름. mdm.op_characteristics 의 summary 행이 정한 그 공정 Summary 칸의 특성입니다
value_num      | 값. 특성의 기준 단위(mdm.characteristics.uom)로 Track-out 이 보낸 그대로입니다
result         | MES 판정. mes 행이 있으면 그 규격으로, 없으면 기록만이라 OK입니다. NG 이면 lot 에 Hold 를 겁니다
spec_limit_id  | 판정에 쓴 규격 행. 실행의 Track-in 시각에 유효한 행이고 기록만이면 NULL입니다
$c$);

-- INV-M7, restated whole (ruling G2). The cell part is 0015's with oc.area IN ('cell','derived'): a summary row (rule limit, judged by MES) must not join the
-- cell readings of its operation, or every OK cell of P11 would be a violation. The summary part re-judges each stored summary of a characteristic judged with a
-- limit (equipment or mes) against the spec row valid at its measurement, like the cell part; it names the run only (unit_id NULL).
UPDATE ops.invariant_checks SET check_sql = $$WITH j AS (SELECT r.run_id, r.unit_id, r.result, r.value_num, s.characteristic, s.lsl, s.usl, oc.rule, CASE WHEN oc.area = 'cell' AND oc.slot = 0 THEN r.value_num WHEN oc.area IN ('cell','derived') THEN (r.values_extra ->> oc.characteristic)::float8 END AS v FROM wip.cell_results r JOIN mdm.op_characteristics oc ON oc.op_id = r.op_id AND oc.area IN ('cell','derived') AND oc.judged_by IN ('equipment','mes') AND oc.rule IS NOT NULL JOIN mdm.spec_limits s ON s.op_id = r.op_id AND s.characteristic = oc.characteristic AND s.valid @> r.measured_at::bigint), d AS (SELECT j.run_id, j.unit_id, j.result, j.usl, o.value_num - j.value_num AS drop_v FROM j LEFT JOIN LATERAL (SELECT c.value_num FROM wip.cell_results c WHERE c.unit_id = j.unit_id AND c.op_id = 20 AND c.value_num IS NOT NULL ORDER BY c.measured_at DESC, c.run_id DESC LIMIT 1) o ON true WHERE j.rule = 'ocv_drop'), m AS (SELECT run_id, count(drop_v) AS n, percentile_disc(0.5) WITHIN GROUP (ORDER BY drop_v) AS med FROM d GROUP BY run_id) SELECT j.run_id, j.unit_id FROM j WHERE j.rule = 'limit' AND j.result = 'OK' AND (j.v IS NULL OR j.v < j.lsl OR j.v > j.usl) UNION ALL SELECT d.run_id, d.unit_id FROM d JOIN m USING (run_id) WHERE d.result = 'OK' AND (d.drop_v IS NULL OR CASE WHEN m.n < 12 THEN d.drop_v > 0.0054::float8 ELSE d.drop_v - m.med > d.usl END) UNION ALL SELECT rm.run_id, NULL::bigint FROM qual.run_measurements rm JOIN mdm.op_characteristics oc ON oc.op_id = rm.op_id AND oc.characteristic = rm.characteristic AND oc.area = 'summary' AND oc.judged_by IN ('equipment','mes') AND oc.rule = 'limit' JOIN mdm.spec_limits s ON s.op_id = rm.op_id AND s.characteristic = rm.characteristic AND s.valid @> rm.measured_at::bigint WHERE rm.result = 'OK' AND (rm.value_num < s.lsl OR rm.value_num > s.usl)$$
WHERE invariant_id = 'INV-M7';

-- P1 Task 10 leftovers (ruling G12): two values the data dictionary is generated from (DB COMMENTs) and did not name.
COMMENT ON COLUMN audit.track_in_decisions.inputs_json IS '평가에 쓴 값. 판정 재평가의 입력입니다. P23 허가의 키 sort_out 은 MES 가 P22 에서 NG 로 판정해 트레이에서 골라낼 자리 목록이고(PLC SortOutMask), 골라낼 셀이 없으면 키가 없습니다';
COMMENT ON COLUMN audit.track_in_decisions.primary_code IS '대표 거부 코드. 집계 키이고 허용이면 NULL입니다. 코드는 ProvingLine.Contracts.ReasonCodes 에 있고 DB 표가 아닙니다. 예 LOT_CLOSED(PLC 거부 번호 9) 는 닫힌 lot 의 Track-in 이고 설비가 트레이를 빼는 유일한 신호입니다';

SELECT ops.apply_catalog_grants();
