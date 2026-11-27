-- ProvingLine 0001: 기초 스키마. spikes/db/schema.sql 에서 필요한 표만 옮겼습니다(M0).
-- 규칙: 모든 표와 칸에 COMMENT(14자 이상, 이름표가 아니라 이유). 시간 규칙: _at 은 공장 시각(ops.factory_ts), _wall 은 실제 시각.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

CREATE SCHEMA IF NOT EXISTS ops;
CREATE SCHEMA mdm;
CREATE SCHEMA wip;
CREATE SCHEMA qual;
CREATE SCHEMA eqp;
CREATE SCHEMA audit;
COMMENT ON SCHEMA ops   IS '운영. 마이그레이션 기록과 공통 도메인, 공통 트리거.';
COMMENT ON SCHEMA mdm   IS '기준정보. 설비, 경로처럼 승인 없이 바꾸지 않는 값.';
COMMENT ON SCHEMA wip   IS '재공. lot과 공정 실행 실적.';
COMMENT ON SCHEMA qual  IS '품질. Hold와 Hold 판정 함수.';
COMMENT ON SCHEMA eqp   IS '설비. 상태와 경보(표는 이후 마이그레이션에서 추가).';
COMMENT ON SCHEMA audit IS '감사. 거래 장부. 추가 전용입니다.';

-- 공장 시각 타입. 범위 CHECK가 벽시계 epoch 초(약 1.7e9)와 밀리초를 거부합니다.
CREATE DOMAIN ops.factory_ts AS bigint
  CONSTRAINT ck_factory_ts_range CHECK (VALUE BETWEEN -31536000 AND 315360000);
COMMENT ON DOMAIN ops.factory_ts IS '공장 시작 0초 기준 공장 시각(초). 벽시계 값이 들어오면 범위에서 거부되어 업무 시각과 실제 시각이 섞이지 않습니다.';

-- 칸 설명 등록 도우미. 한 줄에 "칸이름 | 이유". 없는 칸을 적으면 COMMENT가 실패해 오타를 잡습니다.
CREATE FUNCTION pg_temp.describe(p_table text, p_why text, p_cols text) RETURNS void LANGUAGE plpgsql AS $$
DECLARE v_line text;
BEGIN
  EXECUTE format('COMMENT ON TABLE %s IS %L', p_table, p_why);
  FOR v_line IN SELECT l FROM regexp_split_to_table(p_cols, E'\n') l WHERE btrim(l) <> '' LOOP
    EXECUTE format('COMMENT ON COLUMN %s.%I IS %L', p_table,
                   btrim(split_part(v_line, '|', 1)), btrim(substr(v_line, strpos(v_line, '|') + 1)));
  END LOOP;
END $$;

-- 추가 전용 표의 UPDATE, DELETE, TRUNCATE를 소유자와 슈퍼유저까지 거부합니다. 권한이 1차, 이 트리거가 2차입니다.
CREATE FUNCTION ops.forbid_mutation() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  RAISE EXCEPTION '%.% 는 추가 전용입니다. 보정은 Reversal 거래로 합니다', TG_TABLE_SCHEMA, TG_TABLE_NAME
    USING ERRCODE = 'VG003', CONSTRAINT = 'append_only';
END $$;
COMMENT ON FUNCTION ops.forbid_mutation IS '추가 전용 표의 UPDATE, DELETE, TRUNCATE를 거부해 장부가 조용히 고쳐지는 일을 막습니다.';

-- 상태 전이 공통 검사. 전이표에 없는 상태 변경을 거부합니다. 인자: 대상 이름, 상태 칸 이름.
CREATE TABLE mdm.state_transitions (
  entity      text NOT NULL,
  from_status text NOT NULL,
  to_status   text NOT NULL,
  note_ko     text NOT NULL,
  PRIMARY KEY (entity, from_status, to_status)
);
SELECT pg_temp.describe('mdm.state_transitions', '허용 상태 전이표. 상태 규칙을 코드가 아니라 데이터로 두어 트리거 하나로 검사하고 문서로 그대로 뽑습니다.', $c$
entity      | 상태를 가진 대상 이름(step_run, lot, hold). 대상마다 전이가 다릅니다
from_status | 이전 상태. 최초 생성은 *로 적어 첫 상태도 같은 표로 검사합니다
to_status   | 다음 상태. 이 조합이 없으면 트리거가 거부합니다
note_ko     | 어떤 거래가 이 전이를 만드는지. 운영과 리뷰에서 그대로 읽습니다
$c$);
INSERT INTO mdm.state_transitions VALUES
  ('step_run','*','A','Track-in 허가 커밋'),('step_run','A','R','시작 이벤트'),('step_run','A','X','Abort'),
  ('step_run','R','D','Track-out'),('step_run','R','X','Abort'),('step_run','X','R','Abort Reversal'),('step_run','D','R','Track-out Reversal'),
  ('lot','*','wait','Lot start, Split'),('lot','wait','running','Track-in'),('lot','running','wait','Track-out, Abort'),
  ('lot','running','done','마지막 공정 Track-out'),('lot','wait','done','출하 완료'),('lot','wait','closed','Merge, 전량 폐기'),('lot','running','closed','전량 폐기'),
  ('hold','*','active','Hold'),('hold','active','released','Release');

CREATE FUNCTION ops.guard_status() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE v_new text := to_jsonb(NEW) ->> TG_ARGV[1]; v_old text := '*';
BEGIN
  IF TG_OP = 'UPDATE' THEN
    v_old := to_jsonb(OLD) ->> TG_ARGV[1];
    IF v_old = v_new THEN RETURN NEW; END IF;
  END IF;
  IF NOT EXISTS (SELECT 1 FROM mdm.state_transitions t WHERE t.entity = TG_ARGV[0] AND t.from_status = v_old AND t.to_status = v_new) THEN
    RAISE EXCEPTION '% 상태 전이 % -> % 는 허용되지 않습니다', TG_ARGV[0], v_old, v_new
      USING ERRCODE = 'VG002', CONSTRAINT = 'state_transition';
  END IF;
  RETURN NEW;
END $$;
COMMENT ON FUNCTION ops.guard_status IS 'mdm.state_transitions에 없는 상태 변경을 거부해 상태 규칙이 코드 여러 곳에 흩어지지 않게 합니다.';

-- ───────────── mdm ─────────────
CREATE TABLE mdm.equipment (
  equipment_id   smallint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  equipment_code text NOT NULL CONSTRAINT uq_equipment_code UNIQUE,
  equipment_type text NOT NULL CONSTRAINT ck_equipment_type CHECK (equipment_type IN ('roll','batch','single','long','logistics')),
  pole           text CONSTRAINT ck_equipment_pole CHECK (pole IN ('C','A')),
  slot_count     integer NOT NULL DEFAULT 1 CONSTRAINT ck_equipment_slots CHECK (slot_count > 0)
);
SELECT pg_temp.describe('mdm.equipment', '설비 대장. 탱크도 설비입니다. 상태는 eqp 스키마에 따로 두어 이 표는 바뀌지 않게 합니다.', $c$
equipment_id   | 내부 키. smallint로 실적 행을 줄이고 장부와 실적이 가리킵니다
equipment_code | 설비 번호. txn_id 앞부분이고 화면에 보이는 외부 값입니다
equipment_type | 5유형. 대수는 설정이고 코드는 유형만 알게 하려고 둡니다
pole           | 극별 설비의 극(C 음극, A 양극). 공용 설비는 NULL입니다
slot_count     | 동시에 물건을 받을 수 있는 자리 수. 슬롯 범위 검증에 씁니다
$c$);

CREATE TABLE eqp.equipment_states (
  equipment_id smallint PRIMARY KEY CONSTRAINT fk_equipment_states_equipment REFERENCES mdm.equipment,
  status       text NOT NULL DEFAULT 'standby' CONSTRAINT ck_equipment_states_status CHECK (status IN
               ('productive','standby','engineering','scheduled_down','unscheduled_down','nonscheduled')),
  comm_status  text NOT NULL DEFAULT 'offline' CONSTRAINT ck_equipment_states_comm CHECK (comm_status IN ('online','offline','unknown')),
  control_mode text NOT NULL DEFAULT 'remote'  CONSTRAINT ck_equipment_states_mode CHECK (control_mode IN ('remote','local')),
  since_at     ops.factory_ts NOT NULL,
  last_seq     bigint NOT NULL DEFAULT 0 CONSTRAINT ck_equipment_states_seq CHECK (last_seq >= 0)
);
SELECT pg_temp.describe('eqp.equipment_states', '설비 현재 상태 1행. 화면과 Track-in이 빠르게 읽고, 대장(mdm.equipment)은 바뀌지 않게 상태만 따로 둡니다.', $c$
equipment_id | 대상 설비. PK라 설비당 현재 상태가 정확히 1행입니다
status       | 설비 가동 상태 6종. Track-in 허가 여부와 이용률 계산의 입력입니다
comm_status  | 통신 상태. 작업 상태와 다른 축이라 통신이 끊겨도 마지막 작업 상태를 잃지 않습니다
control_mode | 원격, 로컬. 로컬이면 MES가 시작을 지시하지 않습니다
since_at     | 현재 상태 시작 공장 시각. 체류 시간 표시에 씁니다
last_seq     | MES가 받은 마지막 일련번호. 빈틈 검사와 복구 때 어디까지 받았는지 정합니다
$c$);

CREATE TABLE mdm.route_steps (
  route_id        integer  NOT NULL,
  step_no         smallint NOT NULL CONSTRAINT ck_route_steps_no CHECK (step_no > 0),
  op_id           smallint NOT NULL,
  wait_from_op_id smallint,
  min_wait_s      integer CONSTRAINT ck_route_steps_min CHECK (min_wait_s >= 0),
  max_wait_s      integer,
  PRIMARY KEY (route_id, step_no),
  CONSTRAINT uq_route_steps_op UNIQUE (route_id, op_id),
  CONSTRAINT ck_route_steps_window CHECK (max_wait_s >= min_wait_s),
  CONSTRAINT ck_route_steps_wait_from CHECK ((wait_from_op_id IS NULL) = (min_wait_s IS NULL AND max_wait_s IS NULL))
);
CREATE TRIGGER tg_route_steps_immutable BEFORE UPDATE OR DELETE ON mdm.route_steps FOR EACH ROW EXECUTE FUNCTION ops.forbid_mutation();
SELECT pg_temp.describe('mdm.route_steps', '경로의 공정 순서와 공정 간 시간 제약. Track-in이 공정 순서와 최소, 최대 대기 조건을 여기서 읽습니다.', $c$
route_id        | 소속 경로 버전. 경로 표는 이후에 추가되며 그때 FK를 겁니다
step_no         | 경로 안 순서. 공정 번호와 다를 수 있어 따로 둡니다
op_id           | 이 순서의 공정(P 번호의 숫자). 같은 경로에 같은 공정은 한 번입니다
wait_from_op_id | 대기 시간을 재기 시작하는 공정. 바로 앞 공정이 아닐 수 있어 칸이 필요합니다
min_wait_s      | 기준 공정 Track-out 뒤 최소 시간(초). 에이징 시간 부족을 막습니다
max_wait_s      | 기준 공정 Track-out 뒤 최대 시간(초). 넘으면 자동 Hold 대상입니다
$c$);

-- ───────────── audit ─────────────
CREATE TABLE audit.txn_log (
  txn_no          bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  txn_id          text   NOT NULL,
  txn_kind        text   NOT NULL CONSTRAINT ck_txn_log_kind CHECK (txn_kind IN
    ('LotStart','TrackIn','Start','TrackOut','Hold','Release','Split','Merge','Scrap','Rework','Ship','Abort','Reversal','Disposition','MasterChange','ToolChange')),
  source_kind     text   NOT NULL CONSTRAINT ck_txn_log_source CHECK (source_kind IN ('EQP','OPR','SYS')),
  equipment_id    smallint CONSTRAINT fk_txn_log_equipment REFERENCES mdm.equipment,
  seq             bigint,
  request_hash    bytea  NOT NULL CONSTRAINT ck_txn_log_hash CHECK (octet_length(request_hash) = 32),
  response_json   jsonb  NOT NULL,
  unit_ref        text,
  actor           text   NOT NULL,
  actor_role      text   NOT NULL,
  reason_code     text,
  factory_at      ops.factory_ts NOT NULL,
  committed_wall  timestamptz NOT NULL DEFAULT clock_timestamp(),
  reverses_txn_no bigint CONSTRAINT fk_txn_log_reverses REFERENCES audit.txn_log,
  CONSTRAINT uq_txn_log_txn_id UNIQUE (txn_id),
  CONSTRAINT ck_txn_log_txn_id_format CHECK (source_kind <> 'EQP' OR txn_id ~ '^[^:]+:[0-9]{6,}$'),
  CONSTRAINT ck_txn_log_eqp_seq CHECK ((source_kind = 'EQP') = (equipment_id IS NOT NULL AND seq IS NOT NULL)),
  CONSTRAINT ck_txn_log_reason_required CHECK (txn_kind NOT IN ('Hold','Release','Scrap','Abort','Reversal','Disposition') OR reason_code IS NOT NULL),
  CONSTRAINT ck_txn_log_reversal CHECK ((txn_kind = 'Reversal') = (reverses_txn_no IS NOT NULL)),
  CONSTRAINT ck_txn_log_reversal_older CHECK (reverses_txn_no < txn_no)
);
CREATE UNIQUE INDEX uq_txn_log_equipment_seq ON audit.txn_log (equipment_id, seq) WHERE equipment_id IS NOT NULL;
CREATE UNIQUE INDEX uq_txn_log_one_reversal ON audit.txn_log (reverses_txn_no) WHERE reverses_txn_no IS NOT NULL;
CREATE INDEX ix_txn_log_factory_at ON audit.txn_log (factory_at);
CREATE INDEX ix_txn_log_unit_ref ON audit.txn_log (unit_ref, factory_at DESC);
CREATE TRIGGER tg_txn_log_immutable BEFORE UPDATE OR DELETE ON audit.txn_log FOR EACH ROW EXECUTE FUNCTION ops.forbid_mutation();
CREATE TRIGGER tg_txn_log_no_truncate BEFORE TRUNCATE ON audit.txn_log FOR EACH STATEMENT EXECUTE FUNCTION ops.forbid_mutation();
SELECT pg_temp.describe('audit.txn_log', '거래 장부. 업무 변경과 응답을 한 트랜잭션에 함께 저장해 재요청에 같은 응답을 줍니다. 추가 전용이고 보정은 Reversal 행입니다.', $c$
txn_no          | 내부 순번. 표 사이 FK에 쓰고 8바이트라 작습니다
txn_id          | 외부 거래 번호. 설비는 {equipment}:{seq}(seq 6자리 이상, CHECK가 형식을 강제). 멱등의 기준이고 재요청은 같은 값을 씁니다
txn_kind        | 거래 종류. 사유 필수 여부와 집계를 정합니다
source_kind     | 설비, 작업자, 시스템 구분. 설비 행만 seq 빈틈 검사 대상입니다
equipment_id    | 거래를 낸 설비. 설비별 일련번호 유일성과 빈틈 검사의 앞 칸입니다
seq             | 설비가 발행한 일련번호. 건너뛰면 빈틈으로 기록합니다
request_hash    | 정규화한 요청의 SHA-256. 같은 번호에 다른 내용이면 충돌로 격리합니다
response_json   | 돌려준 응답 원문. 재요청에 그대로 돌려줍니다. 거부도 저장합니다
unit_ref        | 대상 물건 코드 문자열. 운영자가 물건 코드로 이력을 바로 찾기 위해 둡니다
actor           | 누가 했는지. 설비 거래는 설비 코드
actor_role      | 어떤 역할로 했는지. 해제 권한 사후 점검에 씁니다
reason_code     | 사유. Hold, Release, Scrap, Abort, Reversal, 처분은 필수입니다(사유 표는 이후 추가)
factory_at      | 거래 공장 시각. 업무 판단은 이 값만 씁니다
committed_wall  | 저장 실제 시각. 지연 측정과 장애 분석용이고 업무 판단에 쓰지 않습니다
reverses_txn_no | Reversal이 되돌리는 원거래. 한 거래는 한 번만 되돌립니다
$c$);

-- ───────────── wip ─────────────
CREATE TABLE wip.lots (
  lot_id      bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  lot_code    text NOT NULL CONSTRAINT uq_lots_code UNIQUE,
  lot_kind    text NOT NULL CONSTRAINT ck_lots_kind CHECK (lot_kind IN ('batch','roll','coil','tray')),
  product_id  smallint NOT NULL,
  route_id    integer  NOT NULL,
  step_no     smallint NOT NULL,
  status      text NOT NULL DEFAULT 'wait' CONSTRAINT ck_lots_status CHECK (status IN ('wait','running','done','closed')),
  initial_qty integer NOT NULL CONSTRAINT ck_lots_initial_qty CHECK (initial_qty > 0),
  qty         integer NOT NULL CONSTRAINT ck_lots_qty CHECK (qty >= 0),
  opened_at   ops.factory_ts NOT NULL,
  closed_at   ops.factory_ts,
  CONSTRAINT fk_lots_route_step FOREIGN KEY (route_id, step_no) REFERENCES mdm.route_steps (route_id, step_no),
  CONSTRAINT ck_lots_closed CHECK ((closed_at IS NULL) = (status IN ('wait','running')))
);
CREATE INDEX ix_lots_open_step ON wip.lots (route_id, step_no) WHERE closed_at IS NULL;
CREATE TRIGGER tg_lots_status BEFORE INSERT OR UPDATE ON wip.lots FOR EACH ROW EXECUTE FUNCTION ops.guard_status('lot', 'status');
SELECT pg_temp.describe('wip.lots', 'Track-in 대상 묶음. 롤과 코일은 물건 하나, 트레이는 한 번 채운 트레이 1건이라 재사용해도 실적이 섞이지 않습니다.', $c$
lot_id      | 내부 키. 실적과 Hold가 가리킵니다
lot_code    | 외부 번호. 화면과 전문에 쓰고 조인에는 쓰지 않습니다
lot_kind    | 처리 단위(batch, roll, coil, tray). 공정이 받는 단위를 검증합니다
product_id  | 제품 번호. 제품별 재공 집계에 씁니다(제품 표는 이후 추가)
route_id    | 시작 때 고정한 경로 버전. 진행 중 경로가 바뀌어도 이 lot은 영향 없습니다
step_no     | 현재 경로 순서. Track-in 공정 일치를 이 값으로 검사합니다
status      | wait, running, done, closed. Hold는 별도 축이라 여기에 넣지 않습니다
initial_qty | 처음 수량. 분할과 불량 뒤에도 수량 보존식의 기준이 됩니다
qty         | 현재 수량. 불량과 분할로 줄어듭니다
opened_at   | 시작 공장 시각. lot 리드타임 계산의 시작입니다
closed_at   | 종료 공장 시각. 열린 lot만 부분 인덱스에 남기는 기준입니다
$c$);

CREATE TABLE wip.step_results (
  run_id       bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  lot_id       bigint   NOT NULL CONSTRAINT fk_step_results_lot REFERENCES wip.lots,
  op_id        smallint NOT NULL,
  equipment_id smallint NOT NULL CONSTRAINT fk_step_results_equipment REFERENCES mdm.equipment,
  slot_no      integer  NOT NULL DEFAULT 1 CONSTRAINT ck_step_results_slot CHECK (slot_no > 0),
  rework_no    smallint NOT NULL DEFAULT 0 CONSTRAINT ck_step_results_rework CHECK (rework_no BETWEEN 0 AND 3),
  run_state    char(1)  NOT NULL DEFAULT 'A' CONSTRAINT ck_step_results_state CHECK (run_state IN ('A','R','D','X')),
  track_in_at  ops.factory_ts NOT NULL,
  started_at   ops.factory_ts,
  track_out_at ops.factory_ts,
  qty_in       integer NOT NULL CONSTRAINT ck_step_results_qty_in CHECK (qty_in >= 0),
  qty_good     integer CONSTRAINT ck_step_results_qty_good CHECK (qty_good >= 0),
  qty_ng       integer CONSTRAINT ck_step_results_qty_ng CHECK (qty_ng >= 0),
  qty_abort    integer NOT NULL DEFAULT 0 CONSTRAINT ck_step_results_qty_abort CHECK (qty_abort >= 0),
  in_txn_no    bigint NOT NULL CONSTRAINT fk_step_results_in_txn REFERENCES audit.txn_log,
  start_txn_no bigint CONSTRAINT fk_step_results_start_txn REFERENCES audit.txn_log,
  out_txn_no   bigint CONSTRAINT fk_step_results_out_txn REFERENCES audit.txn_log,
  CONSTRAINT uq_step_results_in_txn UNIQUE (in_txn_no),
  CONSTRAINT ck_step_results_qty_balance CHECK (run_state IN ('A','R') OR qty_in = qty_good + qty_ng + qty_abort),
  CONSTRAINT ck_step_results_finished CHECK ((run_state IN ('D','X')) = (track_out_at IS NOT NULL)),
  CONSTRAINT ck_step_results_time_order CHECK (started_at >= track_in_at AND track_out_at >= track_in_at)
);
CREATE UNIQUE INDEX uq_step_results_active_lot ON wip.step_results (lot_id) WHERE run_state IN ('A','R');
CREATE UNIQUE INDEX uq_step_results_active_slot ON wip.step_results (equipment_id, slot_no) WHERE run_state IN ('A','R');
CREATE INDEX ix_step_results_lot ON wip.step_results (lot_id, op_id);
CREATE TRIGGER tg_step_results_state BEFORE INSERT OR UPDATE ON wip.step_results FOR EACH ROW EXECUTE FUNCTION ops.guard_status('step_run', 'run_state');
SELECT pg_temp.describe('wip.step_results', 'Track-in부터 Track-out까지 한 번의 공정 실행. MES 상태 A, R, D, X를 이 행이 가집니다. W는 행이 없는 상태입니다.', $c$
run_id       | 공정 실행 키. 이후 측정값 표가 이 값을 참조합니다
lot_id       | 대상 lot. 활성 실행 UNIQUE의 키라 lot 하나가 동시에 두 공정에 있지 못합니다
op_id        | 공정(P 번호의 숫자). 공정별 실적 조회의 첫 조건입니다
equipment_id | 실행 설비. 설비별 이용률과 공통 요인 분석에 씁니다
slot_no      | 설비 안 자리. 활성 슬롯 UNIQUE로 이중 점유를 막습니다
rework_no    | 재작업 회차. 같은 공정 재실행을 구분하고 한도를 CHECK로 막습니다
run_state    | A 허가, R 진행, D 완료, X 중단. 복구 조합표의 MES 상태입니다
track_in_at  | 허가 공장 시각. 시간 범위 조회와 대기 시간 계산에 씁니다
started_at   | 설비 시작 공장 시각. 시작 이벤트가 늦게 와도 설비 값을 씁니다
track_out_at | 종료 공장 시각. 끝난 실행(D, X)에만 값이 있습니다
qty_in       | 투입 수량. 롤은 m, 코일은 장, 트레이는 셀입니다
qty_good     | 양품 수량. 다음 공정 투입과 수율 계산에 씁니다
qty_ng       | 불량 수량. 수량 보존식과 수율에 씁니다
qty_abort    | Abort로 끊긴 수량. 수량 보존식에 들어갑니다
in_txn_no    | 허가 거래. UNIQUE로 같은 허가가 두 실행을 만들지 못합니다
start_txn_no | 시작 이벤트 거래. 한 실행에 허가, 시작, 종료 거래 3건이 있어 시작 유실을 복구 때 구분합니다
out_txn_no   | 종료 거래. 종료 유실을 복구 때 구분합니다
$c$);

-- ───────────── qual ─────────────
-- 스파이크의 holds + hold_scopes 두 표를 M0에서는 한 표로 둡니다: Hold 하나에 대상 하나. 한 Hold에 여러 대상은 hold_scopes 도입 때(M1) 나눕니다.
CREATE TABLE qual.hold_release_roles (
  hold_kind  text NOT NULL,
  actor_role text NOT NULL,
  PRIMARY KEY (hold_kind, actor_role)
);
SELECT pg_temp.describe('qual.hold_release_roles', 'Hold 종류별 해제 가능 역할. 복합 FK로 권한 없는 역할의 해제를 DB가 거부합니다.', $c$
hold_kind  | Hold 종류. qual.holds와 복합 FK의 앞 칸입니다
actor_role | 해제할 수 있는 역할. 복구 Hold는 교대 책임자도 풀 수 있어 종류마다 다릅니다
$c$);
INSERT INTO qual.hold_release_roles VALUES ('quality','quality'),('equipment','quality'),('equipment','process'),('recovery','quality'),('recovery','shift_lead');

CREATE TABLE qual.holds (
  hold_id         bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  hold_kind       text NOT NULL CONSTRAINT ck_holds_kind CHECK (hold_kind IN ('quality','equipment','recovery')),
  scope_kind      text NOT NULL CONSTRAINT ck_holds_scope_kind CHECK (scope_kind IN ('unit','lot','equipment')),
  unit_id         bigint,
  lot_id          bigint CONSTRAINT fk_holds_lot REFERENCES wip.lots,
  equipment_id    smallint CONSTRAINT fk_holds_equipment REFERENCES mdm.equipment,
  reason_code     text NOT NULL,
  placed_by       text NOT NULL,
  placed_at       ops.factory_ts NOT NULL,
  placed_wall     timestamptz NOT NULL DEFAULT clock_timestamp(),
  placed_txn_no   bigint NOT NULL CONSTRAINT fk_holds_placed_txn REFERENCES audit.txn_log,
  status          text NOT NULL DEFAULT 'active' CONSTRAINT ck_holds_status CHECK (status IN ('active','released')),
  released_by     text,
  released_role   text,
  released_at     ops.factory_ts,
  released_txn_no bigint CONSTRAINT fk_holds_released_txn REFERENCES audit.txn_log,
  CONSTRAINT fk_holds_release_role FOREIGN KEY (hold_kind, released_role) REFERENCES qual.hold_release_roles (hold_kind, actor_role),
  CONSTRAINT ck_holds_one_target CHECK (num_nonnulls(unit_id, lot_id, equipment_id) = 1),
  CONSTRAINT ck_holds_kind_target CHECK ((scope_kind = 'unit') = (unit_id IS NOT NULL) AND (scope_kind = 'lot') = (lot_id IS NOT NULL) AND (scope_kind = 'equipment') = (equipment_id IS NOT NULL)),
  CONSTRAINT ck_holds_released_fields CHECK ((status = 'released') = (released_by IS NOT NULL AND released_role IS NOT NULL AND released_at IS NOT NULL AND released_txn_no IS NOT NULL))
);
CREATE TRIGGER tg_holds_status BEFORE INSERT OR UPDATE ON qual.holds FOR EACH ROW EXECUTE FUNCTION ops.guard_status('hold', 'status');
CREATE INDEX ix_holds_unit_active ON qual.holds (unit_id) WHERE status = 'active' AND unit_id IS NOT NULL;
CREATE INDEX ix_holds_lot_active ON qual.holds (lot_id) WHERE status = 'active' AND lot_id IS NOT NULL;
CREATE INDEX ix_holds_equipment_active ON qual.holds (equipment_id) WHERE status = 'active' AND equipment_id IS NOT NULL;
SELECT pg_temp.describe('qual.holds', 'Hold 행. 한 대상에 여럿이 걸릴 수 있고 모두 풀려야 진행합니다. 막을지 말지는 qual.active_holds 함수 한 곳에서만 판정합니다.', $c$
hold_id         | Hold 번호. 해제는 이 번호 기준입니다
hold_kind       | quality, equipment, recovery. 해제 권한 규칙의 기준이 됩니다
scope_kind      | 막는 대상 종류(unit, lot, equipment). 어느 칸이 채워지는지 정합니다
unit_id         | 막는 물건 키. 물건 표는 이후 추가되어 지금은 FK 없이 값만 둡니다
lot_id          | 막는 lot. 트레이 하나만 막을 때 씁니다
equipment_id    | 막는 설비. 설비 Hold가 새 Track-in을 막습니다
reason_code     | Hold 사유 코드. 집계와 해제 규칙에 쓰려고 자유 입력을 받지 않습니다
placed_by       | 건 사람. 승인과 책임 기록입니다
placed_at       | 건 공장 시각. 이 뒤의 Track-in은 사후 점검 대상입니다
placed_wall     | 건 실제 시각. 동시성 시험에서 커밋 순서를 대조합니다
placed_txn_no   | Hold 거래. 장부와 잇습니다
status          | active, released. active인 행만 진행을 막습니다
released_by     | 푼 사람. 해제 책임을 남깁니다
released_role   | 푼 역할. 해제 권한 사후 점검에 씁니다
released_at     | 푼 공장 시각. 격리 기간 계산에 씁니다
released_txn_no | Release 거래. 장부와 잇습니다
$c$);

-- Hold 판정의 유일한 정본. 활성 Hold 행과 그 조건 종류를 돌려줍니다. 잠금, 예외, 문구는 이 함수의 일이 아닙니다.
CREATE FUNCTION qual.active_holds(p_units bigint[], p_lot bigint, p_equipment smallint)
RETURNS TABLE (hold_id bigint, hold_kind text, scope_kind text, reason_code text, placed_at ops.factory_ts)
LANGUAGE sql STABLE AS $$
  SELECT h.hold_id, h.hold_kind, h.scope_kind, h.reason_code, h.placed_at
  FROM qual.holds h
  WHERE h.status = 'active'
    AND ((h.scope_kind = 'unit'      AND h.unit_id = ANY (COALESCE(p_units, '{}')))
      OR (h.scope_kind = 'lot'       AND h.lot_id = p_lot)
      OR (h.scope_kind = 'equipment' AND h.equipment_id = p_equipment))
  ORDER BY h.hold_id
$$;
COMMENT ON FUNCTION qual.active_holds IS 'Hold 판정의 유일한 정본입니다. 물건, lot, 설비에 걸린 활성 Hold 행을 돌려주며 C#은 이 규칙을 다시 쓰지 않고 이 함수를 부릅니다.';

-- 집행 지점. 판정은 qual.active_holds 한 곳이고 여기서는 부르기만 합니다. 앱 사전 검사가 빠져도 DB가 막는 마지막 선입니다.
-- 코일 잠금(Track-in과 Mass Hold의 순서 보장)은 물건 계보 표가 생기는 M1에서 이 함수 앞에 추가합니다.
CREATE FUNCTION wip.assert_not_held(p_units bigint[], p_lot bigint, p_equipment smallint) RETURNS void LANGUAGE plpgsql AS $$
DECLARE v_hold bigint;
BEGIN
  SELECT a.hold_id INTO v_hold FROM qual.active_holds(p_units, p_lot, p_equipment) a LIMIT 1;
  IF v_hold IS NOT NULL THEN
    RAISE EXCEPTION '활성 Hold %가 진행을 막습니다', v_hold USING ERRCODE = 'VG001', CONSTRAINT = 'active_hold';
  END IF;
END $$;
COMMENT ON FUNCTION wip.assert_not_held IS '활성 Hold가 있으면 VG001로 거부합니다. 조건은 qual.active_holds에서만 판정하고 여기에 다시 쓰지 않습니다.';

CREATE FUNCTION wip.guard_step_results_hold() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  PERFORM wip.assert_not_held(NULL, NEW.lot_id, NEW.equipment_id);
  RETURN NEW;
END $$;
COMMENT ON FUNCTION wip.guard_step_results_hold IS '공정 실행 행이 생길 때 lot과 설비의 Hold를 검사해 앱 버그가 있어도 Hold 대상 시작을 막습니다.';
CREATE TRIGGER tg_step_results_hold BEFORE INSERT ON wip.step_results FOR EACH ROW EXECUTE FUNCTION wip.guard_step_results_hold();

-- ───────────── 권한 ─────────────
-- 역할 자체는 클러스터 전체에 속하므로 db/bootstrap/roles.sql 이 한 번만 만듭니다(Plant.Migrator bootstrap). 여기는 GRANT만 합니다.
GRANT USAGE ON SCHEMA ops, mdm, wip, qual, eqp, audit TO vgf_app, vgf_readonly;
GRANT SELECT ON ALL TABLES IN SCHEMA ops, mdm, wip, qual, eqp, audit TO vgf_app, vgf_readonly;
GRANT EXECUTE ON FUNCTION qual.active_holds(bigint[], bigint, smallint), wip.assert_not_held(bigint[], bigint, smallint) TO vgf_app, vgf_readonly;
-- 앱 쓰기: 장부는 추가만, 실적과 Hold와 설비 상태는 필요한 칸만 고칩니다. 기준정보(mdm)는 승인 경로가 생길 때까지 앱이 쓰지 못합니다.
-- DELETE와 TRUNCATE는 누구에게도 주지 않습니다.
GRANT INSERT ON audit.txn_log, wip.lots, wip.step_results, qual.holds, eqp.equipment_states TO vgf_app;
GRANT UPDATE (step_no, status, qty, closed_at) ON wip.lots TO vgf_app;
GRANT UPDATE (run_state, started_at, track_out_at, qty_good, qty_ng, qty_abort, start_txn_no, out_txn_no) ON wip.step_results TO vgf_app;
GRANT UPDATE (status, released_by, released_role, released_at, released_txn_no) ON qual.holds TO vgf_app;
GRANT UPDATE (status, comm_status, control_mode, since_at, last_seq) ON eqp.equipment_states TO vgf_app;
GRANT USAGE ON ALL SEQUENCES IN SCHEMA audit, wip, qual TO vgf_app;

DROP FUNCTION pg_temp.describe(text, text, text);
