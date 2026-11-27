-- ProvingLine 0014: P11 sealing reports its temperature, pressure and time, P23 final inspection a visual NG code, the thickness and the weight, and MES grades every
-- OK cell from mdm.grade_bins (P1 realism Task 6, report item 3).
-- The old values were a "seal score" (N(95, 2.02), lower limit 89.8) and a "final score" (N(98, 0.98), lower limit 95.4): nobody could say what such a score measured,
-- so the limits judged nothing a plant would recognise. Now:
--   P11 seal_temp_c (degC, slot 0, 185~195), seal_pressure_mpa (MPa, slot 1, 0.5~1.0) and seal_time_s (s, slot 2, 2.5~3.5): all three judged by the equipment, SEAL_LEAK.
--       The temperature carries the 0.5 %; pressure and time sit 12 sd and more inside their windows (config/line1.json measure[] _src).
--   P23 vis_ng_code (code, slot 0, upper limit 0: 0 good, 1 DENT, 2 SCRATCH, 3 SEAL_EDGE, 4 TAB_DAMAGE [가정]): judged by the equipment, FINAL_VIS.
--       thickness_mm (mm, slot 1) and weight_g (g, slot 2) are recorded: no public tolerance was found for either [미확인], so they have no spec row.
--   The grade (A, B, C) is no characteristic and sits in no PLC word: MES writes it into the P23 reading's values_extra under "grade" with "grade_bin_id"
--       (Plant.Mes GradeRule). It fails closed: a cell without a P18 discharge gets "grade_withheld": "no_discharge", never a grade; a missing ACIR or K passes only
--       until Task 7 turns GradeRule.AcirKRequired on (then no_acir, no_k).
-- The peel strength sample (peel_n_15mm, lot or shift sample, MES-judged) waits for P2 Task 1, which gives the tray Summary slots a per-operation meaning.
-- The two scrap codes stay (stored scraps and the ledger point at them); their labels now say what is measured. No new code.
-- Old characteristic rows seal_score and final_score stay (stored readings and spec rows may name them); only their mapping to P11/P23 goes.
-- Old spec rows (carry notes N2, N7, controller ruling at Task 5): this file does not close them and does not insert the new ones. mdm.spec_limits is guarded by
-- mdm.guard_versioned (a close needs an approved change request whose effective_at is the valid_to, and a migration cannot know the factory clock); a stale row is inert
-- because the Track-in answer, MES CellJudge, INV-M7 and the trace page reach a spec row through mdm.op_characteristics, which no longer names it. The new spec rows
-- and the three grade bins come from the seed (db/seed/line1.sql): a database seeded before this file has neither. A fresh database is migrated first and seeded after.
-- Seeding such a database again does not repair it (the seed back-dates the new rows over readings made against the old ones, INV-M7, and cannot change
-- rows it already has): ./demo start refuses it (db/checks/seeded-before-upgrade.sql) and ./demo reset --yes rebuilds it.
-- INV-M7 needs no change: every new judged row is area 'cell' with rule 'limit' (carry note N1 concerns 'summary' and 'derived' only).
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

INSERT INTO mdm.characteristics (characteristic, uom, label_ko) VALUES
  ('seal_temp_c',       'degC', '실링 온도(양측 판정)'),
  ('seal_pressure_mpa', 'MPa',  '실링 압력(양측 판정)'),
  ('seal_time_s',       's',    '실링 시간(양측 판정)'),
  ('vis_ng_code',       'code', '외관 NG 코드(0 정상)'),
  ('thickness_mm',      'mm',   '셀 두께(기록만)'),
  ('weight_g',          'g',    '셀 무게(기록만)');

UPDATE mdm.characteristics SET label_ko = label_ko || ' (폐기, 0012~0014)'
WHERE characteristic IN ('seal_score', 'final_score') AND label_ko NOT LIKE '%(폐기, 0012~0014)';

UPDATE mdm.reason_codes SET label_ko = '실링 조건 이탈' WHERE reason_code = 'SEAL_LEAK';
UPDATE mdm.reason_codes SET label_ko = '외관 불량' WHERE reason_code = 'FINAL_VIS';

DELETE FROM mdm.op_characteristics WHERE (op_id, characteristic) IN ((11, 'seal_score'), (23, 'final_score'));
INSERT INTO mdm.op_characteristics (op_id, characteristic, area, slot, judged_by, rule, ng_reason) VALUES
  (11, 'seal_temp_c',       'cell', 0, 'equipment', 'limit', 'SEAL_LEAK'),
  (11, 'seal_pressure_mpa', 'cell', 1, 'equipment', 'limit', 'SEAL_LEAK'),
  (11, 'seal_time_s',       'cell', 2, 'equipment', 'limit', 'SEAL_LEAK'),
  (23, 'vis_ng_code',       'cell', 0, 'equipment', 'limit', 'FINAL_VIS'),
  (23, 'thickness_mm',      'cell', 1, 'record',    NULL,    NULL),
  (23, 'weight_g',          'cell', 2, 'record',    NULL,    NULL);

-- Grade bins: versioned master data like spec_limits (approval, no backdating, rows only closed), one bin per grade and one per rank at a time (a rank shared by two
-- bins would make the order ambiguous). MES writes the grade and the bin row (grade_bin_id) into the P23 reading, or grade_withheld with the reason when an input is missing.
CREATE TABLE mdm.grade_bins (
  grade_bin_id     integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  grade            char(1) NOT NULL CONSTRAINT ck_grade_bins_grade CHECK (grade IN ('A','B','C')),
  rank             smallint NOT NULL CONSTRAINT ck_grade_bins_rank CHECK (rank >= 1),
  min_discharge_ah double precision,
  max_acir_mohm    double precision,
  max_k_value      double precision,
  valid_from       ops.factory_ts NOT NULL,
  valid_to         ops.factory_ts,
  valid            int8range GENERATED ALWAYS AS (int8range(valid_from, valid_to, '[)')) STORED,
  change_request_id        bigint NOT NULL CONSTRAINT fk_grade_bins_change_request REFERENCES mdm.master_change_requests,
  closed_change_request_id bigint CONSTRAINT fk_grade_bins_closed_change_request REFERENCES mdm.master_change_requests,
  CONSTRAINT ck_grade_bins_range CHECK (valid_to IS NULL OR valid_to > valid_from),
  CONSTRAINT ex_grade_bins_no_overlap EXCLUDE USING gist (grade WITH =, valid WITH &&),
  CONSTRAINT ex_grade_bins_rank_no_overlap EXCLUDE USING gist (rank WITH =, valid WITH &&)
);
CREATE TRIGGER tg_grade_bins_versioned BEFORE INSERT OR UPDATE OR DELETE ON mdm.grade_bins FOR EACH ROW EXECUTE FUNCTION mdm.guard_versioned();
SELECT ops.doc('mdm.grade_bins', '셀 등급 구간 버전. P23 Track-out 에서 MES 가 합격 셀마다 용량, ACIR, K 로 등급을 매깁니다. 시점 조회로 그때의 구간을 재현합니다.',
  'MES', 'mes', 'update', 'valid_to,closed_change_request_id', 3, 3, '영구. 등급 재현 근거', '안 함. 소량', $c$
grade_bin_id             | 버전 행 키. 등급 구간 한 버전을 가리킵니다
grade                    | 등급 글자 A, B, C. 같은 등급의 유효 버전은 하나뿐입니다
rank                     | 판정 순서. 낮은 순서부터 조건을 모두 만족하는 첫 등급을 줍니다. 아무것도 맞지 않으면 마지막 순서
min_discharge_ah         | 방전 용량 하한(Ah, P18 최신 값). NULL 이면 이 조건이 없습니다. P18 값이 없는 셀은 등급을 받지 않고 보류됩니다(values_extra.grade_withheld)
max_acir_mohm            | ACIR 상한(mOhm, P22 최신 값). NULL 이면 이 조건이 없습니다. 값이 없는 셀은 Task 7 전까지만 통과하고, 그 뒤에는 등급을 보류합니다(GradeRule.AcirKRequired)
max_k_value              | K 값 상한(mV/day, P22 최신 값). NULL 이면 이 조건이 없습니다. 값이 없는 셀은 Task 7 전까지만 통과하고, 그 뒤에는 등급을 보류합니다(GradeRule.AcirKRequired)
valid_from               | 이 시각부터 유효합니다. 변경 건 시행일과 같아야 하고 시점 조회의 아래 경계입니다
valid_to                 | 이 시각에 효력이 끝납니다. NULL이면 현재 버전이고 닫기에도 승인 건이 필요합니다
valid                    | 겹침 검사와 시점 조회용 범위
change_request_id        | 이 버전을 만든 승인 건. 누가 왜 바꿨는지 찾는 근거입니다
closed_change_request_id | 이 버전을 닫은 승인 건. 닫기도 승인 없이 못 하게 합니다
$c$);

-- INV-M1 counts the exclusion constraints of the versioned mdm tables: eight with grade_bins' two (grade, rank). INV-M2 and INV-M4 list the guard trigger of each versioned table.
UPDATE ops.invariant_checks SET check_sql = $$SELECT 1 FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace WHERE n.nspname = 'mdm' AND c.contype = 'x' HAVING count(*) < 8$$
WHERE invariant_id = 'INV-M1';
UPDATE ops.invariant_checks SET check_sql = $$/* 같은 생존 확인: INV-M2와 INV-M4는 mdm.guard_versioned 트리거 하나가 지킵니다 */ SELECT v.t FROM (VALUES ('mdm.equipment_capabilities','tg_equipment_capabilities_versioned'),('mdm.boms','tg_boms_versioned'),('mdm.recipes','tg_recipes_versioned'),('mdm.spec_limits','tg_spec_limits_versioned'),('mdm.control_plans','tg_control_plans_versioned'),('mdm.control_plan_links','tg_control_plan_links_versioned'),('mdm.grade_bins','tg_grade_bins_versioned')) v(r, t) WHERE NOT EXISTS (SELECT 1 FROM pg_trigger g WHERE g.tgrelid = to_regclass(v.r) AND g.tgname = v.t AND g.tgenabled <> 'D')$$
WHERE invariant_id IN ('INV-M2', 'INV-M4');

SELECT ops.apply_catalog_grants();
