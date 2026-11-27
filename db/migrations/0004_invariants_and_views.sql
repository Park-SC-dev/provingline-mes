-- ProvingLine 0004: 불변식 37개와 점검 함수, 관리자 화면 뷰와 함수(ui), 시점 규격 조회, 교대 함수. spikes/db/invariants.sql, views.sql 에서 옮겼습니다(M1 Task 3).
-- 옮기면서 바꾼 것은 판단 J32(불변식), J33(화면 SQL), J23(교대), J28(검사 못 함) 에 적은 것뿐이고 바꾼 자리마다 주석을 달았습니다.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.
--
-- 스파이크 53개 중 대상 표가 M1 에 없어 넣지 않은 16개와 넣는 단계 [판단: J16, J26, J27, J4, 설계 16장 단계표]:
--   INV-Q2 (wip.lot_splits)                                   M2, Split 처분과 함께
--   INV-L5, INV-L7 (inv.inventory_units)                      M2 WMS(J5)
--   INV-A1, INV-A2, INV-A3 (inv.allocations)                  M2 WMS(J5)
--   INV-H4, INV-H6, INV-H7, INV-H8 (hold_marks, hold_scopes)  M2 Mass Hold(J26)
--   INV-H5 (fk_holds_release_role)                            M2. 제약은 0001 에 있지만 계획의 37개 목록 밖이고, hold_scopes 분리(J26) 때 qual.holds 가 바뀌므로 그때 넣습니다
--   INV-X6 (eqp.gap_records)                                  M3 대사
--   INV-X7 (audit.ledger_seals)                               M3 독립 원장
--   INV-P1, INV-P3 (sim 스키마, vgf_mod_* 역할)              M2(J4, J27)
--   INV-P2 (vgf_public, pub 스키마)                           M5 공개 서버

-- ───────────── 불변식 목록과 결과 ─────────────
CREATE TABLE ops.invariant_checks (
  invariant_id text PRIMARY KEY,
  name_ko      text NOT NULL,
  enforced_by  text NOT NULL CONSTRAINT ck_invariant_checks_kind CHECK (enforced_by IN ('constraint','trigger','periodic','privilege')),
  cadence      text NOT NULL,
  check_sql    text
);
-- 시연 예상 53행은 S27(data-model 20장)의 전체 설계 기준이고 M1 은 37행입니다. 표 목록 칸 설명(rows_demo)의 105와 같은 방식입니다.
SELECT ops.doc('ops.invariant_checks', '불변식 목록. DB가 직접 막는 것과 주기 점검으로 찾는 것을 한 곳에 둡니다. check_sql은 위반 행을 돌려줍니다. 시연 예상 53행은 전체 설계 기준 예상이고 M1 실제는 37행입니다.',
  'OPS', 'migration', 'none', NULL, 53, 53, '영구', '안 함. 소량', $c$
invariant_id | 불변식 번호. 문서와 시험이 같은 번호를 씁니다
name_ko      | 불변식 이름. 관리자 화면과 경보 문구에 그대로 씁니다
enforced_by  | 막는 수단. 제약, 트리거, 주기 점검, 권한 중 무엇이 책임지는지 밝힙니다
cadence      | 점검 주기. 위반을 얼마나 늦게 알 수 있는지 정합니다
check_sql    | 위반을 찾는 쿼리. 제약으로 막는 항목도 제약 생존 확인용으로 둡니다
$c$);

-- violations 는 NULL 을 받습니다(J28): 시간 초과나 오류로 검사하지 못한 점검이 0(통과)으로 보이지 않게 합니다(B1).
CREATE TABLE ops.invariant_results (
  result_id    bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  invariant_id text NOT NULL CONSTRAINT fk_invariant_results_check REFERENCES ops.invariant_checks,
  checked_wall timestamptz NOT NULL DEFAULT clock_timestamp(),
  violations   bigint CONSTRAINT ck_invariant_results_violations CHECK (violations >= 0),
  elapsed_ms   numeric(12,1) NOT NULL CONSTRAINT ck_invariant_results_elapsed CHECK (elapsed_ms >= 0)
);
CREATE INDEX ix_invariant_results_recent ON ops.invariant_results (invariant_id, checked_wall DESC);
SELECT ops.doc('ops.invariant_results', '주기 점검 결과. 관리자 화면 첫 줄과 야간 경보의 입력입니다.',
  'OPS', 'ops', 'append', NULL, 20000, 20000, '30일', '안 함. 소량', $c$
result_id    | 결과 번호. 시간순 조회와 삭제 정리에 씁니다
invariant_id | 어떤 불변식 결과인지. 추이를 불변식별로 봅니다
checked_wall | 점검 실제 시각. 최근 결과 선택과 주기 준수 확인에 씁니다
violations   | 위반 수. 0이 정상이고 NULL은 시간 초과나 오류로 검사하지 못했다는 뜻입니다
elapsed_ms   | 점검 소요 시간. 점검 주기 판단 근거이고 검사 못 한 점검도 쓴 시간을 남깁니다
$c$);

-- ───────────── 불변식 37개 ─────────────
-- 스파이크와 다른 것(J32): Q3, Q6, M1, M7, G4, O1 과 생존 확인 6개(X3, H1, H2, H3, M2·M4, R3). 나머지는 스파이크 문장 그대로입니다.
-- 생존 확인은 기대한 트리거가 꺼졌거나(tgenabled = 'D') 아예 없을 때 위반입니다. 스파이크는 꺼진 경우만 봐서 DROP 한 트리거가 정상으로 보였습니다.
INSERT INTO ops.invariant_checks (invariant_id, name_ko, enforced_by, cadence, check_sql) VALUES
-- 수량 보존
('INV-Q1','Track-out 수량 보존','constraint','항상', $$SELECT run_id FROM wip.step_results WHERE run_state IN ('D','X') AND qty_in <> qty_good + qty_ng + qty_abort$$),
-- J32: op 8 활성 실행이 있는 lot 은 뺍니다. P08 Track-in 이 24로 lot 을 만들고 묶음은 Track-out 에 생기므로(J18) 스태킹 중인 트레이는 늘 어긋납니다.
('INV-Q3','lot 수량과 활성 묶음 수 일치','periodic','1시간', $$SELECT l.lot_id FROM wip.lots l CROSS JOIN LATERAL (SELECT count(*) n FROM wip.carrier_bindings b WHERE b.carrier_id = l.carrier_id AND b.to_at IS NULL) x WHERE l.closed_at IS NULL AND l.carrier_id IS NOT NULL AND l.qty <> x.n AND NOT EXISTS (SELECT 1 FROM wip.step_results s WHERE s.lot_id = l.lot_id AND s.op_id = 8 AND s.run_state IN ('A','R'))$$),
('INV-Q4','코일 소비 수량이 생산 수량 이하','periodic','1시간', $$WITH c AS (SELECT parent_id, sum(qty) q FROM wip.material_edges WHERE parent_rank = 5 AND reversed_txn_no IS NULL GROUP BY 1), p AS (SELECT l.unit_id, sum(s.qty_good) q FROM wip.step_results s JOIN wip.lots l USING (lot_id) WHERE s.op_id = 7 AND s.run_state = 'D' GROUP BY 1) SELECT c.parent_id FROM c LEFT JOIN p ON p.unit_id = c.parent_id WHERE c.q > COALESCE(p.q, 0)$$),
('INV-Q5','셀은 재공, 출하, 폐기 중 정확히 한 곳','periodic','하루', $$SELECT c.cell_id FROM wip.cells c LEFT JOIN (SELECT unit_id FROM wip.carrier_bindings WHERE to_at IS NULL) b ON b.unit_id = c.cell_id LEFT JOIN inv.shipment_items s ON s.cell_id = c.cell_id LEFT JOIN wip.unit_scraps x ON x.unit_id = c.cell_id WHERE (b.unit_id IS NOT NULL)::int + (s.cell_id IS NOT NULL)::int + (x.unit_id IS NOT NULL)::int <> 1$$),
-- J32, S11: 한도 칸이 금형 행에서 빠져 CHECK 가 아니라 주기 점검입니다. 한도는 금형에 닿는 관리계획 연결의 tool_strokes 규격 usl 이고, 지금 열린 버전을 봅니다.
-- 연결이 없는 금형은 비교할 한도가 없어 잡지 못합니다. 그 빈틈이 F1 유출 경로이고(data-model 9장), Track-in 의 TOOL_LIMIT 도 같은 이유로 건너뜁니다(A1).
-- 막는 곳은 Track-in 이고 이 점검은 뒤에서 찾는 그물입니다. 주기 1시간은 Q3, Q4 와 같게 둔 값입니다 [가정].
('INV-Q6','금형 타수 한도 이내','periodic','Track-in 때, 1시간', $$SELECT DISTINCT t.tool_id FROM eqp.tools t JOIN mdm.control_plan_links k ON k.tool_id = t.tool_id AND k.valid_to IS NULL JOIN mdm.control_plans p ON p.plan_id = k.plan_id AND p.characteristic = 'tool_strokes' AND p.valid_to IS NULL JOIN mdm.spec_limits s ON s.op_id = p.op_id AND s.characteristic = p.characteristic AND s.valid_to IS NULL WHERE t.strokes_used > s.usl$$),
-- 위치
('INV-L1','물건 위치 1개','constraint','항상', $$SELECT 1 FROM pg_constraint WHERE conname = 'ex_carrier_bindings_unit' HAVING count(*) = 0$$),
('INV-L2','트레이 자리당 물건 1개','constraint','항상', $$SELECT 1 FROM pg_constraint WHERE conname = 'ex_carrier_bindings_slot' HAVING count(*) = 0$$),
('INV-L3','트레이 위치 1개','constraint','항상', $$SELECT 1 FROM pg_constraint WHERE conname = 'ex_carrier_placements_carrier' HAVING count(*) = 0$$),
('INV-L4','위치당 트레이 1개','constraint','항상', $$SELECT 1 FROM pg_constraint WHERE conname = 'ex_carrier_placements_location' HAVING count(*) = 0$$),
('INV-L6','금형과 설비 장착 1:1','constraint','항상', $$SELECT 1 FROM pg_constraint WHERE conname IN ('ex_tool_changes_equipment','ex_tool_changes_tool') HAVING count(*) < 2$$),
-- 출하
('INV-A4','셀 출하 1회','constraint','항상', $$SELECT cell_id FROM inv.shipment_items GROUP BY 1 HAVING count(*) > 1$$),
-- Hold 집행 트리거 생존 확인(J32)
('INV-H1','Hold 대상 Track-in 금지','trigger','항상', $$SELECT v.t FROM (VALUES ('wip.step_results','tg_step_results_hold')) v(r, t) WHERE NOT EXISTS (SELECT 1 FROM pg_trigger g WHERE g.tgrelid = to_regclass(v.r) AND g.tgname = v.t AND g.tgenabled <> 'D')$$),
('INV-H2','Hold 대상 투입 금지','trigger','항상', $$SELECT v.t FROM (VALUES ('wip.run_inputs','tg_run_inputs_hold')) v(r, t) WHERE NOT EXISTS (SELECT 1 FROM pg_trigger g WHERE g.tgrelid = to_regclass(v.r) AND g.tgname = v.t AND g.tgenabled <> 'D')$$),
('INV-H3','Hold 대상 출하 금지','trigger','항상', $$SELECT v.t FROM (VALUES ('inv.shipment_items','tg_shipment_items_hold')) v(r, t) WHERE NOT EXISTS (SELECT 1 FROM pg_trigger g WHERE g.tgrelid = to_regclass(v.r) AND g.tgname = v.t AND g.tgenabled <> 'D')$$),
-- 계보
('INV-G1','계보 비순환','constraint','항상', $$SELECT v.c FROM (VALUES ('ck_material_edges_forward'),('fk_material_edges_grammar'),('fk_material_edges_parent_rank'),('fk_material_edges_child_rank')) v(c) WHERE NOT EXISTS (SELECT 1 FROM pg_constraint k WHERE k.conname = v.c AND k.convalidated) UNION ALL SELECT 'edge' FROM wip.material_edges WHERE parent_rank >= child_rank$$),
('INV-G2','계보 문법','constraint','항상', $$SELECT e.parent_id FROM wip.material_edges e LEFT JOIN mdm.edge_rules r USING (parent_rank, child_rank) WHERE r.parent_rank IS NULL$$),
('INV-G3','셀과 스택 1:1','constraint','항상', $$SELECT stack_id FROM wip.cells GROUP BY 1 HAVING count(*) > 1$$),
-- J32: wip.notched_coils 가 M1 에 없어(J16) 코일 극은 코일 lot 의 P07 실행 설비 극(lots.unit_id → step_results(op 7) → mdm.equipment.pole)입니다.
('INV-G4','계보 구멍: 양극과 음극 코일 없는 스택','periodic','하루', $$SELECT s.unit_id FROM wip.units s LEFT JOIN (SELECT e.child_id FROM wip.material_edges e JOIN wip.lots l ON l.unit_id = e.parent_id JOIN wip.step_results r ON r.lot_id = l.lot_id AND r.op_id = 7 JOIN mdm.equipment q ON q.equipment_id = r.equipment_id WHERE e.parent_rank = 5 AND e.reversed_txn_no IS NULL GROUP BY 1 HAVING count(DISTINCT q.pole) = 2) ok ON ok.child_id = s.unit_id WHERE s.unit_rank = 6 AND ok.child_id IS NULL$$),
-- 실행
('INV-R1','lot당 활성 실행 1건','constraint','항상', $$SELECT lot_id FROM wip.step_results WHERE run_state IN ('A','R') GROUP BY 1 HAVING count(*) > 1$$),
('INV-R2','설비 자리당 활성 실행 1건','constraint','항상', $$SELECT equipment_id, slot_no FROM wip.step_results WHERE run_state IN ('A','R') GROUP BY 1,2 HAVING count(*) > 1$$),
-- J32: inv.allocations 가 M1 에 없어 tg_allocations_status 를 뺍니다. 생존 확인입니다.
('INV-R3','상태 전이표 준수','trigger','항상', $$SELECT v.t FROM (VALUES ('wip.step_results','tg_step_results_state'),('wip.lots','tg_lots_status'),('qual.holds','tg_holds_status')) v(r, t) WHERE NOT EXISTS (SELECT 1 FROM pg_trigger g WHERE g.tgrelid = to_regclass(v.r) AND g.tgname = v.t AND g.tgenabled <> 'D')$$),
('INV-R4','실행 시간 순서','constraint','항상', $$SELECT run_id FROM wip.step_results WHERE started_at < track_in_at OR track_out_at < track_in_at$$),
('INV-R5','노칭 실행에 금형 필수','constraint','항상', $$SELECT run_id FROM wip.step_results WHERE op_id = 7 AND tool_id IS NULL$$),
('INV-R6','공정 순서 역행 사후 검출','periodic','하루', $$SELECT run_id FROM (SELECT run_id, op_id, rework_no, lag(op_id) OVER (PARTITION BY lot_id ORDER BY track_in_at, run_id) p FROM wip.step_results WHERE run_state = 'D') x WHERE p IS NOT NULL AND op_id < p AND rework_no = 0$$),
-- 기준정보
-- J32: M1 의 버전 표는 6개라(routes, operation_sampling_requirements 는 J16 으로 M2) EXCLUDE 도 6개가 기준입니다.
('INV-M1','기준정보 유효 기간 겹침 금지','constraint','항상', $$SELECT 1 FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace WHERE n.nspname = 'mdm' AND c.contype = 'x' HAVING count(*) < 6$$),
-- J32: M2 와 M4 는 같은 트리거(mdm.guard_versioned)가 지켜 같은 생존 확인 문장을 두 번호로 둡니다. 문장 안 주석이 그 사실을 화면에도 보입니다.
('INV-M2','승인 없는 기준정보 시행 금지','trigger','항상', $$/* 같은 생존 확인: INV-M2와 INV-M4는 mdm.guard_versioned 트리거 하나가 지킵니다 */ SELECT v.t FROM (VALUES ('mdm.equipment_capabilities','tg_equipment_capabilities_versioned'),('mdm.boms','tg_boms_versioned'),('mdm.recipes','tg_recipes_versioned'),('mdm.spec_limits','tg_spec_limits_versioned'),('mdm.control_plans','tg_control_plans_versioned'),('mdm.control_plan_links','tg_control_plan_links_versioned')) v(r, t) WHERE NOT EXISTS (SELECT 1 FROM pg_trigger g WHERE g.tgrelid = to_regclass(v.r) AND g.tgname = v.t AND g.tgenabled <> 'D')$$),
('INV-M3','소급 시행 금지','constraint','항상', $$SELECT change_request_id FROM mdm.master_change_requests WHERE effective_at < approved_at$$),
('INV-M4','기준정보 버전 행 불변','trigger','항상', $$/* 같은 생존 확인: INV-M2와 INV-M4는 mdm.guard_versioned 트리거 하나가 지킵니다 */ SELECT v.t FROM (VALUES ('mdm.equipment_capabilities','tg_equipment_capabilities_versioned'),('mdm.boms','tg_boms_versioned'),('mdm.recipes','tg_recipes_versioned'),('mdm.spec_limits','tg_spec_limits_versioned'),('mdm.control_plans','tg_control_plans_versioned'),('mdm.control_plan_links','tg_control_plan_links_versioned')) v(r, t) WHERE NOT EXISTS (SELECT 1 FROM pg_trigger g WHERE g.tgrelid = to_regclass(v.r) AND g.tgname = v.t AND g.tgenabled <> 'D')$$),
('INV-M5','요청자와 승인자 분리','constraint','항상', $$SELECT change_request_id FROM mdm.master_change_requests WHERE approved_by = requested_by$$),
('INV-M6','연결 유효 기간은 표본 계획 안','constraint','항상', $$SELECT 1 FROM pg_constraint WHERE conname = 'fk_control_plan_links_plan_period' HAVING count(*) = 0$$),
-- J32: 스파이크는 OCV2(op 22, ocv2_v)만 봤습니다. M1 은 셀 규격 전체(공정별 측정 항목, J4 표)를 측정 시각의 규격으로 재판정합니다.
-- tool_strokes 는 셀 측정이 아니라 금형 한도라 뺍니다. M1 은 공정마다 셀 규격 항목이 하나이고, 둘이 되면(M2 의 P22 k_value) 항목을 구분해야 합니다.
('INV-M7','셀 저장 판정과 당시 규격 재판정 일치','periodic','하루', $$SELECT r.run_id, r.unit_id FROM wip.cell_results r JOIN mdm.spec_limits s ON s.op_id = r.op_id AND s.characteristic <> 'tool_strokes' AND s.valid @> r.measured_at::bigint WHERE r.result = 'OK' AND (r.value_num < s.lsl OR r.value_num > s.usl)$$),
-- 장부
('INV-X1','txn_id 유일','constraint','항상', $$SELECT txn_id FROM audit.txn_log GROUP BY 1 HAVING count(*) > 1$$),
('INV-X2','설비 일련번호 유일','constraint','항상', $$SELECT equipment_id, seq FROM audit.txn_log WHERE equipment_id IS NOT NULL GROUP BY 1,2 HAVING count(*) > 1$$),
('INV-X3','장부 추가 전용 트리거 생존','trigger','항상', $$SELECT v.t FROM (VALUES ('audit.txn_log','tg_txn_log_immutable'),('audit.txn_log','tg_txn_log_no_truncate')) v(r, t) WHERE NOT EXISTS (SELECT 1 FROM pg_trigger g WHERE g.tgrelid = to_regclass(v.r) AND g.tgname = v.t AND g.tgenabled <> 'D')$$),
('INV-X4','거래당 Reversal 1건','constraint','항상', $$SELECT reverses_txn_no FROM audit.txn_log WHERE reverses_txn_no IS NOT NULL GROUP BY 1 HAVING count(*) > 1$$),
('INV-X5','위험 거래 사유 필수','constraint','항상', $$SELECT txn_no FROM audit.txn_log WHERE txn_kind IN ('Hold','Release','Scrap','Abort','Reversal','Disposition') AND reason_code IS NULL$$),
-- 파티션. J32: 앱 역할은 파티션에 권한이 없어(권한은 표 목록에서만 생성, data-model 12장) 부모 표를 tableoid 로 거릅니다.
-- tableoid 조건은 파티션 제거가 되지 않아 기본 파티션이 비어 있으면(정상) 모든 주 파티션을 끝까지 훑습니다. 주기가 하루라 비용을 받아들입니다.
('INV-O1','cell_results 기본 파티션 비어 있음','periodic','하루', $$SELECT 1 FROM wip.cell_results WHERE tableoid = 'wip.cell_results_default'::regclass LIMIT 1$$);

-- 점검 하나에 p_timeout_ms 를 넘기면 그 점검은 "검사 못 함"(violations NULL)입니다(B1, J28). 막는 방법은 둘입니다.
-- 잠금 대기는 lock_timeout 으로 제한 시간에 끊고, 끝까지 돈 점검이 제한보다 오래 걸렸으면 결과를 버립니다.
-- PL/pgSQL 안에서 statement_timeout 을 바꿔도 이미 도는 문장에는 걸리지 않아 계산이 느린 점검을 중간에 끊지는 못합니다. 전체 호출의 상한은 부르는 쪽 statement_timeout 입니다.
-- 오류가 난 점검도 NULL 로 남기고 다음 점검으로 갑니다(WARNING 으로 이유를 남김). 취소(57014)는 잡지 않아 부르는 쪽 취소가 그대로 먹습니다.
-- SET lock_timeout 절은 함수 안에서 바꾼 값을 함수가 끝날 때 원래대로 돌려놓기 위한 것입니다.
CREATE FUNCTION ops.run_invariants(p_timeout_ms integer DEFAULT 5000) RETURNS TABLE (invariant_id text, violations bigint, elapsed_ms numeric)
LANGUAGE plpgsql SET lock_timeout = 0 AS $$
DECLARE c record; v_n bigint; v_t timestamptz; v_ms numeric;
BEGIN
  IF p_timeout_ms IS NULL OR p_timeout_ms <= 0 THEN
    RAISE EXCEPTION '제한 시간은 1ms 이상이어야 합니다: %', p_timeout_ms USING ERRCODE = '22023';
  END IF;
  PERFORM set_config('lock_timeout', p_timeout_ms || 'ms', true);
  FOR c IN SELECT k.invariant_id, k.check_sql FROM ops.invariant_checks k ORDER BY k.invariant_id LOOP
    v_t := clock_timestamp();
    BEGIN
      EXECUTE format('SELECT count(*) FROM (%s) x', c.check_sql) INTO v_n;
    EXCEPTION WHEN OTHERS THEN
      RAISE WARNING '불변식 % 검사 못 함: % %', c.invariant_id, SQLSTATE, SQLERRM;
      v_n := NULL;
    END;
    v_ms := round(extract(epoch FROM clock_timestamp() - v_t)::numeric * 1000, 1);
    IF v_ms > p_timeout_ms THEN v_n := NULL; END IF;
    INSERT INTO ops.invariant_results (invariant_id, violations, elapsed_ms) VALUES (c.invariant_id, v_n, v_ms);
    invariant_id := c.invariant_id; violations := v_n; elapsed_ms := v_ms;
    RETURN NEXT;
  END LOOP;
END $$;
COMMENT ON FUNCTION ops.run_invariants IS '등록된 불변식을 모두 돌려 결과를 남깁니다. 제한 시간을 넘기거나 실패한 점검은 0이 아니라 NULL(검사 못 함)입니다.';

-- ───────────── 교대와 시점 조회 ─────────────
-- J23: 공장 0초 = 1일차 07:00 [가정], 12시간 2교대(B2 [가정]). A조가 0초(07:00)에, B조가 43,200초(19:00)에 시작합니다.
-- 조는 칸으로 저장하지 않고 이 함수로 구해 같은 사실을 두 곳에 두지 않습니다. 시계 표시 "07:00" 은 설정(config shiftStartClock)에 있고 여기서는 경계만 씁니다.
CREATE FUNCTION ops.shift_of(p_at ops.factory_ts) RETURNS text LANGUAGE sql IMMUTABLE AS $$
  SELECT CASE WHEN ((p_at % 86400) + 86400) % 86400 < 43200 THEN 'A' ELSE 'B' END
$$;
COMMENT ON FUNCTION ops.shift_of IS '공장 시각의 교대조(A, B). 0초와 43,200초가 경계이고 음수 시각도 같은 주기로 셉니다.';

CREATE FUNCTION mdm.spec_as_of(p_op smallint, p_characteristic text, p_at bigint)
RETURNS TABLE (spec_limit_id integer, lsl double precision, usl double precision) LANGUAGE sql STABLE AS $$
  SELECT spec_limit_id, lsl, usl FROM mdm.spec_limits
  WHERE op_id = p_op AND characteristic = p_characteristic AND valid @> p_at
$$;
COMMENT ON FUNCTION mdm.spec_as_of IS '판정 당시 규격. 버전 행이 불변이라 시점 조회 결과가 시간이 지나도 같습니다.';

-- ───────────── ui: 관리자 화면 ─────────────
CREATE VIEW ui.v_wip_by_step AS
SELECT o.op_code, o.name_ko, count(*) AS open_lots, sum(l.qty) AS qty,
       count(*) FILTER (WHERE l.status = 'running') AS running_lots
FROM wip.lots l JOIN mdm.route_steps r USING (route_id, step_no) JOIN mdm.operations o USING (op_id)
WHERE l.closed_at IS NULL GROUP BY o.op_id, o.op_code, o.name_ko ORDER BY o.op_id;
COMMENT ON VIEW ui.v_wip_by_step IS '공장 현황 첫 화면. 공정별 열린 lot과 수량.';

-- J33: mdm.common_codes 와 qual.hold_scopes 가 M1 에 없어(J16, J26) 상태 이름은 스파이크 seed 의 표시 이름을 직접 쓰고, Hold 는 qual.active_holds 의 설비 행을 셉니다.
-- status_code 는 화면이 색과 모양을 고르는 데 쓰는 원래 값입니다(표시 이름으로 분기하지 않게).
CREATE VIEW ui.v_equipment_board AS
SELECT e.equipment_code, e.equipment_type,
       CASE st.status WHEN 'productive' THEN '생산' WHEN 'standby' THEN '대기' WHEN 'engineering' THEN '기술 작업'
                      WHEN 'scheduled_down' THEN '계획 정지' WHEN 'unscheduled_down' THEN '고장 정지' WHEN 'nonscheduled' THEN '비계획' END AS status,
       st.status AS status_code, st.comm_status, st.control_mode, st.since_at, st.last_seq,
       (SELECT count(*) FROM wip.step_results s WHERE s.equipment_id = e.equipment_id AND s.run_state IN ('A','R')) AS active_runs,
       (SELECT count(*) FROM eqp.alarms a WHERE a.equipment_id = e.equipment_id AND a.cleared_at IS NULL) AS open_alarms,
       (SELECT count(*) FROM qual.active_holds(NULL::bigint[], NULL::bigint, e.equipment_id) h) AS holds
FROM mdm.equipment e JOIN eqp.equipment_states st USING (equipment_id);
COMMENT ON VIEW ui.v_equipment_board IS '설비 현황. 상태, 통신, 활성 실행, 경보, Hold. Hold 수는 qual.active_holds 한 곳에서 셉니다.';

-- J33: audit.txn_revocations 가 M1 에 없고(M3), 저장 응답의 키는 M0 그대로 decision 과 reasons 입니다. code 는 첫 거부 사유의 코드입니다.
CREATE VIEW ui.v_txn_recent AS
SELECT t.txn_no, t.txn_id, t.txn_kind, t.unit_ref, t.actor, t.actor_role, rc.label_ko AS reason, t.factory_at, t.committed_wall,
       t.response_json ->> 'decision' AS decision, t.response_json -> 'reasons' -> 0 ->> 'code' AS code
FROM audit.txn_log t LEFT JOIN mdm.reason_codes rc USING (reason_code);
COMMENT ON VIEW ui.v_txn_recent IS '거래 조회. txn_no 내림차순 또는 unit_ref 조건으로 씁니다.';

CREATE VIEW ui.v_invariant_board AS
SELECT c.invariant_id, c.name_ko, c.enforced_by, c.cadence, r.violations, r.elapsed_ms, r.checked_wall
FROM ops.invariant_checks c
LEFT JOIN LATERAL (SELECT * FROM ops.invariant_results x WHERE x.invariant_id = c.invariant_id ORDER BY checked_wall DESC LIMIT 1) r ON true;
COMMENT ON VIEW ui.v_invariant_board IS '불변식별 최근 점검 결과. 위반이 0이 아니면 맨 위로 정렬해 보여 줍니다. violations NULL은 검사 못 함입니다.';

-- J33: 표 목록(ops.table_catalog)의 소유 모듈, 쓰는 주체, 보존을 붙여 B5 사전 화면이 한 뷰에서 읽습니다.
CREATE VIEW ui.v_data_dictionary AS
SELECT n.nspname AS schema_name, c.relname AS table_name, a.attnum AS column_no, a.attname AS column_name,
       format_type(a.atttypid, a.atttypmod) AS data_type, a.attnotnull AS not_null,
       col_description(c.oid, a.attnum) AS why, obj_description(c.oid, 'pg_class') AS table_why,
       k.owner_module, k.writers, k.retention
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
LEFT JOIN ops.table_catalog k ON k.table_name = n.nspname || '.' || c.relname
WHERE n.nspname IN ('ops','mdm','audit','eqp','wip','mcs','qual','inv','sim') AND c.relkind IN ('r','p') AND NOT c.relispartition;
COMMENT ON VIEW ui.v_data_dictionary IS '데이터 사전. 카탈로그와 표 목록에서 바로 만들어 문서와 어긋나지 않습니다.';

CREATE FUNCTION ui.wip_as_of(p_at bigint) RETURNS TABLE (op_code text, runs bigint, qty bigint) LANGUAGE sql STABLE AS $$
  SELECT o.op_code, count(*), sum(s.qty_in)
  FROM wip.step_results s JOIN mdm.operations o USING (op_id)
  WHERE s.track_in_at <= p_at AND (s.track_out_at IS NULL OR s.track_out_at > p_at)
  GROUP BY 1 ORDER BY 1
$$;
COMMENT ON FUNCTION ui.wip_as_of IS '과거 시점 진행 중 실행. 실적 구간에서 계산합니다.';

-- 새벽 3시 질문의 답: 이 lot의 Track-in 12조건을 전부 평가합니다. 첫 실패에서 멈추지 않습니다.
-- 조건, 코드, 표시 순서의 정본은 spec/operator-features.md A1입니다. 이 함수는 읽기 전용 SQL 판이고, 판정 정본인 C# 평가기와 Task 6 대조 시험이 비교합니다.
-- ok: 참 통과, 거짓 막음, NULL 해당 없음. p_inputs(투입 선언 물건 unit_id)를 주지 않으면 BOM 조건은 평가하지 않습니다.
-- 스파이크에서 바꾼 것(J33):
--   HOLD, EQP_HOLD: qual.active_holds(묶음 물건 ∪ lot 물건 ∪ p_inputs, lot, 설비) 한 번. 제품 행은 물건과 lot 범위, 설비 행은 설비 범위입니다. 코일 펼침(coils_of_units)과 hold_marks 는 M2(J26).
--   TOOL_LIMIT: 그 시각 장착 금형(tool_changes.valid @> p_at)과, 이 설비-금형 연결로 닿는 tool_strokes 관리계획의 spec_limits.usl(S11).
--               연결이 없으면 평가하지 않고 통과(ok 참, A1 "금형 한도를 못 찾을 때"). 장착 금형이 없으면 해당 없음(평가기는 CHECK_FAILED, Task 5).
--   새 lot: p_lot_code NULL 은 lot을 만드는 Track-in(J18: P01, P03, P07, P08)이고 p_op, p_carrier_code, p_inputs 로 12행을 평가합니다.
--           공정 순서는 p_op 가 lot 을 만드는 공정인지, 시간은 P03 만 투입 배치의 탱크 이송 시각에서 잽니다(process-units 5장).
--           제품과 경로는 각각 하나뿐일 때 그것을 씁니다(M1 은 VG-80P, route 1). 여럿이면 정할 입력이 없어 BOM 은 해당 없음, 시간 제약은 없는 것으로 봅니다.
--   공정 순서: p_op 를 주면 lot 의 다음 공정과 같아야 합니다(A1 "다음 공정은 {expected_op}, 이 설비는 {actual_op}"). 주지 않으면 스파이크처럼 상태만 봅니다.
CREATE FUNCTION ui.why_blocked(p_lot_code text, p_at bigint, p_equipment_code text, p_inputs bigint[] DEFAULT NULL,
                               p_op smallint DEFAULT NULL, p_carrier_code text DEFAULT NULL)
RETURNS TABLE (rank_no smallint, code text, condition_ko text, ok boolean, detail text) LANGUAGE plpgsql STABLE AS $$
DECLARE
  c_new_lot_ops constant smallint[] := '{1,3,7,8}'; -- J18: Track-in 이 새 lot 을 만드는 공정
  c_coil_sheets constant bigint := 30000;           -- 노칭 코일 1개의 장 수 = 금형 타수(process-units 2장 P07). C# 평가기와 같은 값이어야 합니다
  l wip.lots; v_new boolean := p_lot_code IS NULL;
  v_op smallint; v_route integer; v_product smallint; v_carrier integer; v_from smallint; v_prev bigint; v_min int; v_max int; v_eq smallint;
  v_units bigint[]; v_bound int; v_add bigint; v_needs_bom boolean; v_tool integer; v_used bigint; v_limit double precision;
  v_holds text; v_eq_holds text;
BEGIN
  IF v_new THEN
    IF p_op IS NULL THEN
      RAISE EXCEPTION 'p_lot_code 가 NULL 이면 새 lot Track-in 이라 p_op 가 필요합니다' USING ERRCODE = '22023';
    END IF;
    v_op := p_op; v_add := c_coil_sheets;
    SELECT CASE WHEN count(*) = 1 THEN min(product_id) END INTO v_product FROM mdm.products;
    SELECT CASE WHEN count(DISTINCT route_id) = 1 THEN min(route_id) END INTO v_route FROM mdm.route_steps WHERE op_id = p_op;
    SELECT carrier_id INTO v_carrier FROM wip.carriers WHERE carrier_code = p_carrier_code;
  ELSE
    SELECT * INTO l FROM wip.lots WHERE lot_code = p_lot_code;
    IF NOT FOUND THEN RETURN QUERY SELECT 0::smallint, 'NO_LOT'::text, 'lot 존재'::text, false, p_lot_code || ' 없음'; RETURN; END IF;
    v_route := l.route_id; v_product := l.product_id; v_carrier := l.carrier_id; v_add := l.qty;
    SELECT op_id INTO v_op FROM mdm.route_steps WHERE route_id = l.route_id AND step_no = l.step_no;
  END IF;
  SELECT equipment_id INTO v_eq FROM mdm.equipment WHERE equipment_code = p_equipment_code;
  SELECT wait_from_op_id, min_wait_s, max_wait_s INTO v_from, v_min, v_max FROM mdm.route_steps WHERE route_id = v_route AND op_id = v_op;
  IF v_from IS NOT NULL THEN
    IF NOT v_new THEN
      SELECT max(track_out_at) INTO v_prev FROM wip.step_results WHERE lot_id = l.lot_id AND op_id = v_from AND run_state = 'D';
    ELSIF v_from = 2 THEN
      -- P02 탱크 대기는 Track-out 이 없어 투입 배치의 탱크 이송 시각에서 잽니다. 새 lot 공정 중 시간 제약은 P03 하나입니다.
      SELECT max(t.transferred_at) INTO v_prev FROM wip.vessel_transfers t WHERE t.batch_unit_id = ANY (p_inputs);
    END IF;
  END IF;

  SELECT COALESCE(array_agg(b.unit_id), '{}') INTO v_units FROM wip.carrier_bindings b WHERE b.carrier_id = v_carrier AND b.to_at IS NULL;
  v_bound := cardinality(v_units);
  v_units := v_units || CASE WHEN l.unit_id IS NULL THEN '{}'::bigint[] ELSE ARRAY[l.unit_id] END || COALESCE(p_inputs, '{}');
  SELECT string_agg(h.hold_id::text, ', ' ORDER BY h.hold_id) FILTER (WHERE h.scope_kind <> 'equipment'),
         string_agg(h.hold_id::text, ', ' ORDER BY h.hold_id) FILTER (WHERE h.scope_kind = 'equipment')
    INTO v_holds, v_eq_holds FROM qual.active_holds(v_units, l.lot_id, v_eq) h;

  v_needs_bom := EXISTS (SELECT 1 FROM mdm.boms b WHERE b.product_id = v_product AND b.op_id = v_op AND b.valid @> p_at);
  IF v_op = 7 THEN
    SELECT tc.tool_id INTO v_tool FROM eqp.tool_changes tc WHERE tc.equipment_id = v_eq AND tc.valid @> p_at;
    IF v_tool IS NOT NULL THEN
      SELECT t.strokes_used INTO v_used FROM eqp.tools t WHERE t.tool_id = v_tool;
      SELECT min(s.usl) INTO v_limit
      FROM mdm.control_plan_links k
      JOIN mdm.control_plans p ON p.plan_id = k.plan_id AND p.characteristic = 'tool_strokes' AND p.valid @> p_at
      JOIN mdm.spec_limits s ON s.op_id = p.op_id AND s.characteristic = p.characteristic AND s.valid @> p_at
      WHERE k.tool_id = v_tool AND k.equipment_id = v_eq AND k.valid @> p_at;
    END IF;
  END IF;

  RETURN QUERY SELECT 1::smallint, 'STEP_MISMATCH'::text, '공정 순서'::text,
    CASE WHEN v_new THEN v_op = ANY (c_new_lot_ops) ELSE l.status = 'wait' AND (p_op IS NULL OR p_op = v_op) END,
    CASE WHEN v_new THEN CASE WHEN v_op = ANY (c_new_lot_ops) THEN '새 lot 공정 ' || v_op ELSE '공정 ' || v_op || '은 새 lot을 만들지 않음' END
         ELSE '다음 공정 ' || COALESCE(v_op::text, '없음') || ', 상태 ' || l.status || COALESCE(', 요청 공정 ' || p_op, '') END;
  RETURN QUERY SELECT 2::smallint, 'HOLD'::text, '제품 Hold'::text, v_holds IS NULL, COALESCE(v_holds, '없음');
  RETURN QUERY SELECT 3::smallint, 'EQP_HOLD'::text, '설비 Hold'::text, v_eq_holds IS NULL, COALESCE(v_eq_holds, '없음');
  RETURN QUERY SELECT 4::smallint, 'MAX_TIME'::text, '최대 시간'::text, v_max IS NULL OR v_prev IS NULL OR p_at - v_prev <= v_max, COALESCE((p_at - v_prev)::text, '-') || '초 경과, 최대 ' || COALESCE(v_max::text, '없음');
  RETURN QUERY SELECT 5::smallint, 'NOT_QUALIFIED'::text, '설비 자격'::text, EXISTS (SELECT 1 FROM mdm.equipment_capabilities c WHERE c.equipment_id = v_eq AND c.op_id = v_op AND c.valid @> p_at), COALESCE(p_equipment_code, '-') || ' / ' || COALESCE(v_op::text, '없음');
  RETURN QUERY SELECT 6::smallint, 'NO_RECIPE'::text, '레시피 버전'::text, EXISTS (SELECT 1 FROM mdm.recipes r WHERE r.op_id = v_op AND r.valid @> p_at), '';
  RETURN QUERY SELECT 7::smallint, 'BOM_MISMATCH'::text, '투입 자재'::text,
    CASE WHEN NOT v_needs_bom OR p_inputs IS NULL THEN NULL
         ELSE NOT EXISTS (SELECT 1 FROM mdm.boms b WHERE b.product_id = v_product AND b.op_id = v_op AND b.valid @> p_at
                AND NOT EXISTS (SELECT 1 FROM unnest(p_inputs) i(u) JOIN wip.material_lots m ON m.unit_id = i.u WHERE m.material_id = b.material_id)) END,
    CASE WHEN NOT v_needs_bom THEN '해당 없음' WHEN p_inputs IS NULL THEN '투입 스캔 전' ELSE '' END;
  RETURN QUERY SELECT 8::smallint, 'CARRIER_INVALID'::text, '캐리어 유효성'::text,
    CASE WHEN (v_new AND p_carrier_code IS NULL) OR (NOT v_new AND l.carrier_id IS NULL) THEN NULL
         ELSE EXISTS (SELECT 1 FROM wip.carriers c WHERE c.carrier_id = v_carrier AND c.is_usable) END,
    CASE WHEN (v_new AND p_carrier_code IS NULL) OR (NOT v_new AND l.carrier_id IS NULL) THEN '해당 없음' WHEN v_carrier IS NULL THEN p_carrier_code || ' 없음' ELSE '' END;
  RETURN QUERY SELECT 9::smallint, 'QTY_MISMATCH'::text, '수량 일치'::text,
    CASE WHEN v_new OR l.carrier_id IS NULL OR v_op <= 8 THEN NULL ELSE l.qty = v_bound END,
    CASE WHEN v_new OR l.carrier_id IS NULL OR v_op <= 8 THEN '해당 없음' ELSE l.qty || ' / ' || v_bound END;
  RETURN QUERY SELECT 10::smallint, 'TOOL_LIMIT'::text, '금형 타수'::text,
    CASE WHEN v_op IS DISTINCT FROM 7 OR v_tool IS NULL THEN NULL WHEN v_limit IS NULL THEN true ELSE v_used + v_add <= v_limit END,
    CASE WHEN v_op IS DISTINCT FROM 7 THEN '해당 없음' WHEN v_tool IS NULL THEN '장착 금형 없음'
         WHEN v_limit IS NULL THEN '한도 연결 없음. 평가하지 않음' ELSE '현재 ' || v_used || ' + 코일 ' || v_add || ', 한도 ' || v_limit END;
  RETURN QUERY SELECT 11::smallint, 'PM_DUE'::text, 'PM 도래'::text, NOT EXISTS (SELECT 1 FROM eqp.pm_schedules p WHERE p.equipment_id = v_eq AND p.done_at IS NULL AND p.due_at <= p_at), '';
  RETURN QUERY SELECT 12::smallint, 'MIN_TIME'::text, '최소 시간'::text, v_min IS NULL OR v_prev IS NULL OR p_at - v_prev >= v_min, COALESCE((p_at - v_prev)::text, '-') || '초 경과, 최소 ' || COALESCE(v_min::text, '없음');
END $$;
COMMENT ON FUNCTION ui.why_blocked IS 'Track-in 12조건을 전부 평가해 어떤 조건이 막는지 보여 줍니다. 첫 실패에서 멈추지 않습니다. 새 lot Track-in은 lot 코드 NULL과 공정, 캐리어, 투입으로 평가합니다. 운영 티켓 첫 쿼리입니다.';

-- ───────────── 권한 ─────────────
-- ui 뷰의 SELECT 는 아래 apply_catalog_grants 가 스키마 단위로 줍니다. 함수 실행은 PUBLIC 기본값에 기대지 않고 명시합니다.
GRANT EXECUTE ON ALL FUNCTIONS IN SCHEMA ui TO vgf_app, vgf_readonly;
GRANT EXECUTE ON FUNCTION mdm.spec_as_of(smallint, text, bigint), ops.shift_of(ops.factory_ts) TO vgf_app, vgf_readonly;
GRANT EXECUTE ON FUNCTION ops.run_invariants(integer) TO vgf_app;
SELECT ops.apply_catalog_grants();
