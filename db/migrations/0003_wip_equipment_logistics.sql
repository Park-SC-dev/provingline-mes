-- ProvingLine 0003: 재공, 계보, 캐리어, 설비 이력, 위치, 운반, 판단 기록, 출하 표와 M0 표 확장. spikes/db/schema.sql 에서 옮겼습니다(M1 Task 2).
-- 칸과 제약 논리는 스파이크 그대로이고 바꾼 것은 이름뿐입니다: 모든 CHECK, UNIQUE, FK, EXCLUDE 에 이름을 붙였습니다(린트 L8, 판단 J31).
-- 이 파일은 빈 데이터베이스에 적용합니다. 이미 시연 데이터가 있는 DB 는 ./demo reset --yes 로 새로 만듭니다(J17):
-- wip.lots 의 소유 CHECK 와 step_results.recipe_id NOT NULL 은 M0 시연 행을 받지 못합니다.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

-- 새 표의 설명은 0002 의 ops.doc 로 등록합니다. 이미 있는 M0 표에 더하는 칸의 설명은 COMMENT ON COLUMN 을 직접 씁니다.

-- ───────────── mcs: 위치 ─────────────
CREATE TABLE mcs.locations (
  location_id   integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  location_code text NOT NULL CONSTRAINT uq_locations_code UNIQUE,
  location_kind text NOT NULL CONSTRAINT ck_locations_kind CHECK (location_kind IN ('rack_position','aging_position','warehouse_slot','port','equipment_port')),
  wms_zone      text CONSTRAINT ck_locations_zone CHECK (wms_zone IN ('raw','finished','quality_wait','quarantine')),
  equipment_id  smallint CONSTRAINT fk_locations_equipment REFERENCES mdm.equipment,
  CONSTRAINT ck_locations_zone_kind CHECK ((location_kind = 'warehouse_slot') = (wms_zone IS NOT NULL))
);
CREATE INDEX ix_locations_equipment ON mcs.locations (equipment_id);
SELECT ops.doc('mcs.locations', '물리 위치 대장. 에이징 랙은 공정 위치이고 창고 슬롯만 WMS 구역을 가집니다.',
  'MCS', 'migration', 'none', NULL, 4000, 4000, '영구', '안 함. 소량', $c$
location_id   | 내부 키. 재고와 배치가 가리켜 코드 변경에 흔들리지 않습니다
location_code | 현장 표기. 스캔 값과 대조합니다
location_kind | 위치 종류. 재고로 셀지 공정 위치인지 가릅니다
wms_zone      | 창고 구역 4종. 창고 슬롯에만 값이 있습니다
equipment_id  | 이 위치를 가진 설비. 랙 위치에서 충방전 랙을 찾습니다
$c$);

-- ───────────── wip: 물건, 계보, 캐리어 ─────────────
CREATE TABLE wip.units (
  unit_id     bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  unit_code   text NOT NULL,
  unit_rank   smallint NOT NULL CONSTRAINT fk_units_rank REFERENCES mdm.unit_kinds,
  born_at     ops.factory_ts NOT NULL,
  born_txn_no bigint CONSTRAINT fk_units_born_txn REFERENCES audit.txn_log,
  CONSTRAINT uq_units_code UNIQUE (unit_code),
  CONSTRAINT uq_units_id_rank UNIQUE (unit_id, unit_rank)
);
SELECT ops.doc('wip.units', '계보에 들어가는 모든 물건의 상위 표. 코드는 여기 한 곳에만 두고 나머지는 bigint로 참조해 간선 표를 작게 유지합니다.',
  'MES', 'mes', 'append', NULL, 381000, 2010000, '데모 전체 보존. 실공장 가정 10년(EU 보존 판정 R12)', '안 함. 계보 재귀가 키 조회라 시간 파티션이 제거되지 않습니다', $c$
unit_id     | 내부 키. 시간 순서로 증가합니다
unit_code   | 외부 번호. 예 CELL-00098123. 화면과 전문에 쓰고 조인에는 쓰지 않습니다
unit_rank   | 물건 종류. 간선 복합 FK의 대상이라 계보 문법 검사에 쓰입니다
born_at     | 생성 공장 시각. 시간 범위 조회와 계보 순서 확인에 씁니다
born_txn_no | 만든 거래. 초기 시드 자재는 NULL입니다
$c$);

CREATE TABLE wip.material_lots (
  unit_id      bigint PRIMARY KEY CONSTRAINT fk_material_lots_unit REFERENCES wip.units,
  material_id  smallint NOT NULL CONSTRAINT fk_material_lots_material REFERENCES mdm.materials,
  supplier_lot text NOT NULL,
  received_at  ops.factory_ts NOT NULL,
  expires_at   ops.factory_ts
);
CREATE INDEX ix_material_lots_material ON wip.material_lots (material_id, expires_at);
SELECT ops.doc('wip.material_lots', '입고 자재 lot 부가 정보. 공급사 lot 추적과 FEFO에 필요합니다.',
  'MES', 'wms', 'append', NULL, 300, 1500, '데모 전체 보존. 실공장 가정 10년', '안 함. 소량', $c$
unit_id      | wip.units의 자재 lot
material_id  | 자재. BOM 자재 일치 검사의 입력입니다
supplier_lot | 공급사 lot 번호. 원재료 회수 때 찾는 값입니다
received_at  | 입고 공장 시각. FIFO 기준입니다
expires_at   | 유효 기한. FEFO 정렬과 만료 투입 금지에 씁니다
$c$);

CREATE TABLE wip.cells (
  cell_id  bigint PRIMARY KEY CONSTRAINT fk_cells_cell REFERENCES wip.units,
  stack_id bigint NOT NULL CONSTRAINT fk_cells_stack REFERENCES wip.units,
  CONSTRAINT uq_cells_stack UNIQUE (stack_id)
);
SELECT ops.doc('wip.cells', '셀과 스택의 1:1 연결. 포장 때 셀 ID를 발행하고 스택을 잇습니다. Q6 경로의 첫 칸이고 UNIQUE가 스택 하나에 셀 하나를 보장합니다.',
  'MES', 'mes', 'append', NULL, 190000, 1000000, '데모 전체 보존. 실공장 가정 10년', '안 함. 키 조회만 합니다', $c$
cell_id  | 셀 키. wip.units와 같은 값입니다
stack_id | 이어받은 스택. 이 값으로 코일까지 올라갑니다
$c$);

CREATE TABLE wip.material_edges (
  parent_id       bigint   NOT NULL,
  child_id        bigint   NOT NULL,
  parent_rank     smallint NOT NULL,
  child_rank      smallint NOT NULL,
  txn_no          bigint   CONSTRAINT fk_material_edges_txn REFERENCES audit.txn_log,
  qty             numeric(14,3) NOT NULL CONSTRAINT ck_material_edges_qty CHECK (qty > 0),
  occurred_at     ops.factory_ts NOT NULL,
  reversed_txn_no bigint CONSTRAINT fk_material_edges_reversed_txn REFERENCES audit.txn_log,
  PRIMARY KEY (child_id, parent_id),
  CONSTRAINT fk_material_edges_parent_rank FOREIGN KEY (parent_id, parent_rank) REFERENCES wip.units (unit_id, unit_rank),
  CONSTRAINT fk_material_edges_child_rank  FOREIGN KEY (child_id,  child_rank)  REFERENCES wip.units (unit_id, unit_rank),
  CONSTRAINT fk_material_edges_grammar     FOREIGN KEY (parent_rank, child_rank) REFERENCES mdm.edge_rules (parent_rank, child_rank),
  CONSTRAINT ck_material_edges_forward CHECK (parent_rank < child_rank)
);
CREATE INDEX ix_material_edges_parent ON wip.material_edges (parent_id, child_id);
SELECT ops.doc('wip.material_edges', '계보 간선. 소비 관계만 저장합니다. 등급이 항상 커지는 방향만 허용해 순환이 구조적으로 불가능합니다.',
  'MES', 'mes', 'update', 'reversed_txn_no', 1330000, 7010000, '데모 전체 보존. 실공장 가정 10년', '안 함. 재귀 탐색은 키 조회라 시간 파티션을 쓰면 전 파티션을 훑습니다', $c$
parent_id       | 부모 물건. 정추적 인덱스의 앞 칸
child_id        | 자식 물건. 역추적이 PK로 올라갑니다
parent_rank     | 부모 종류. 복합 FK가 실제 종류와 일치를 보장합니다
child_rank      | 자식 종류. 위와 같습니다
txn_no          | 소비를 기록한 거래. Reversal 대상을 찾습니다
qty             | 소비 수량. 코일 교체 경계의 혼합 스택에서 어느 코일이 많은지 정합니다
occurred_at     | 소비 공장 시각. 코일 소비 순서를 재현합니다
reversed_txn_no | 이 간선을 되돌린 거래. 지우지 않고 표시해 추적에서 뺍니다
$c$);

CREATE TABLE wip.carriers (
  carrier_id   integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  carrier_code text NOT NULL CONSTRAINT uq_carriers_code UNIQUE,
  carrier_kind text NOT NULL CONSTRAINT ck_carriers_kind CHECK (carrier_kind IN ('tray')),
  is_usable    boolean NOT NULL DEFAULT true
);
SELECT ops.doc('wip.carriers', '재사용 캐리어 대장. 계보가 아니라 시간 구간으로 물건과 묶입니다.',
  'MES', 'mes', 'update', 'is_usable', 4000, 4000, '영구', '안 함. 소량', $c$
carrier_id   | 내부 키. 재사용 트레이가 lot과 묶입니다
carrier_code | 외부 번호. 예 T-00412
carrier_kind | 캐리어 종류. 지금은 트레이 하나입니다
is_usable    | 사용 가능 여부. Track-in의 캐리어 유효성 조건입니다
$c$);

-- ───────────── wip.lots, wip.step_results 확장 ─────────────
ALTER TABLE wip.lots
  ADD COLUMN unit_id       bigint  CONSTRAINT fk_lots_unit REFERENCES wip.units,
  ADD COLUMN carrier_id    integer CONSTRAINT fk_lots_carrier REFERENCES wip.carriers,
  ADD COLUMN parent_lot_id bigint  CONSTRAINT fk_lots_parent REFERENCES wip.lots,
  ADD CONSTRAINT fk_lots_product FOREIGN KEY (product_id) REFERENCES mdm.products,
  ADD CONSTRAINT ck_lots_one_owner CHECK ((unit_id IS NOT NULL) <> (carrier_id IS NOT NULL)),
  ADD CONSTRAINT uq_lots_id_initial UNIQUE (lot_id, initial_qty);
CREATE UNIQUE INDEX uq_lots_open_carrier ON wip.lots (carrier_id) WHERE closed_at IS NULL AND carrier_id IS NOT NULL;
CREATE UNIQUE INDEX uq_lots_open_unit ON wip.lots (unit_id) WHERE closed_at IS NULL AND unit_id IS NOT NULL;
CREATE INDEX ix_lots_parent ON wip.lots (parent_lot_id) WHERE parent_lot_id IS NOT NULL;
COMMENT ON COLUMN wip.lots.unit_id IS '롤, 코일 lot의 물건. 트레이 lot이면 NULL이고 CHECK가 둘 중 하나를 강제합니다';
COMMENT ON COLUMN wip.lots.carrier_id IS '트레이 lot의 캐리어. 안의 셀은 carrier_bindings로 찾습니다';
COMMENT ON COLUMN wip.lots.parent_lot_id IS 'Split 원본 lot. 추적 화면에서 분기를 보여 줍니다';
COMMENT ON COLUMN wip.lots.product_id IS '제품. 제품별 재공 집계와 BOM 검사에 씁니다. 제품 대장을 FK로 가리킵니다';
COMMENT ON COLUMN wip.lots.qty IS '현재 수량. 불량과 Split으로 줄고 활성 묶음 수와 일치해야 합니다';
COMMENT ON COLUMN wip.lots.initial_qty IS '처음 수량. Split 복합 FK가 자식 수량과 일치를 검사합니다';

ALTER TABLE wip.step_results
  ADD COLUMN tool_id      integer CONSTRAINT fk_step_results_tool REFERENCES eqp.tools,
  ADD COLUMN recipe_id    integer NOT NULL CONSTRAINT fk_step_results_recipe REFERENCES mdm.recipes,
  ADD COLUMN run_group_id bigint,
  ADD CONSTRAINT fk_step_results_operation FOREIGN KEY (op_id) REFERENCES mdm.operations,
  ADD CONSTRAINT ck_step_results_notching_tool CHECK (op_id <> 7 OR tool_id IS NOT NULL);
CREATE INDEX ix_step_results_f1 ON wip.step_results (op_id, equipment_id, tool_id, track_in_at) INCLUDE (lot_id);
CREATE INDEX ix_step_results_tool ON wip.step_results (tool_id) WHERE tool_id IS NOT NULL;
COMMENT ON COLUMN wip.step_results.tool_id IS '사용 금형. 노칭은 CHECK로 필수입니다. F1 범위가 이 값으로 정해집니다';
COMMENT ON COLUMN wip.step_results.recipe_id IS '사용 레시피 버전. 공정 재현과 변경 영향 분석에 씁니다';
COMMENT ON COLUMN wip.step_results.run_group_id IS '같이 투입된 배치 묶음. 진공 건조의 dry_batch_id입니다';
COMMENT ON COLUMN wip.step_results.op_id IS '공정. F1 쿼리의 첫 조건입니다. 공정 대장을 FK로 가리킵니다';

-- M0 표에 FK 를 겁니다. 공정 대장은 0002 에 있고 물건 표는 위에서 만들었습니다.
ALTER TABLE mdm.route_steps
  ADD CONSTRAINT fk_route_steps_operation FOREIGN KEY (op_id) REFERENCES mdm.operations,
  ADD CONSTRAINT fk_route_steps_wait_from FOREIGN KEY (wait_from_op_id) REFERENCES mdm.operations;
ALTER TABLE audit.txn_log
  ADD CONSTRAINT fk_txn_log_reason FOREIGN KEY (reason_code) REFERENCES mdm.reason_codes;
ALTER TABLE qual.holds
  ADD CONSTRAINT fk_holds_reason FOREIGN KEY (reason_code) REFERENCES mdm.reason_codes,
  ADD CONSTRAINT fk_holds_unit FOREIGN KEY (unit_id) REFERENCES wip.units;
COMMENT ON COLUMN audit.txn_log.reason_code IS '사유. Hold, Release, Scrap, Abort, Reversal, 처분은 필수입니다. 사유 대장을 FK로 가리킵니다';
COMMENT ON COLUMN qual.holds.unit_id IS '막는 물건 키. 물건 표를 FK로 가리킵니다';
COMMENT ON COLUMN qual.holds.reason_code IS 'Hold 사유 코드. 사유 대장을 FK로 가리켜 자유 입력을 받지 않습니다';

-- 장부 거래 종류에 운반과 설비 보고를 더합니다(J31). 이름은 그대로 두고 바꿉니다.
ALTER TABLE audit.txn_log DROP CONSTRAINT ck_txn_log_kind;
ALTER TABLE audit.txn_log ADD CONSTRAINT ck_txn_log_kind CHECK (txn_kind IN
  ('LotStart','TrackIn','Start','TrackOut','Hold','Release','Split','Merge','Scrap','Rework','Ship','Abort','Reversal','Disposition','MasterChange','ToolChange',
   'MoveRequest','MoveStart','MoveDone','EquipmentReport'));

-- ───────────── eqp: 설비 이력 ─────────────
CREATE TABLE eqp.tool_changes (
  change_id    bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  equipment_id smallint NOT NULL CONSTRAINT fk_tool_changes_equipment REFERENCES mdm.equipment,
  tool_id      integer  NOT NULL CONSTRAINT fk_tool_changes_tool REFERENCES eqp.tools,
  changed_at   ops.factory_ts NOT NULL,
  removed_at   ops.factory_ts,
  valid        int8range GENERATED ALWAYS AS (int8range(changed_at, removed_at, '[)')) STORED,
  actor        text NOT NULL,
  reason_code  text NOT NULL CONSTRAINT fk_tool_changes_reason REFERENCES mdm.reason_codes,
  change_request_id bigint CONSTRAINT fk_tool_changes_change_request REFERENCES mdm.master_change_requests,
  CONSTRAINT ck_tool_changes_range CHECK (removed_at IS NULL OR removed_at > changed_at),
  CONSTRAINT ex_tool_changes_equipment EXCLUDE USING gist (equipment_id WITH =, valid WITH &&),
  CONSTRAINT ex_tool_changes_tool EXCLUDE USING gist (tool_id WITH =, valid WITH &&)
);
SELECT ops.doc('eqp.tool_changes', '금형 장착 이력. F1 범위 쿼리의 시작점입니다. 설비에 금형 하나, 금형은 설비 하나를 EXCLUDE로 강제합니다.',
  'EQP', 'mes', 'update', 'removed_at', 12, 60, '영구. 추적 근거', '안 함. 소량', $c$
change_id         | 교체 건 번호. 탈착 시각을 기록할 대상을 가리킵니다
equipment_id      | 장착 설비. 범위 쿼리가 설비의 현재 금형을 찾습니다
tool_id           | 장착 금형. 어느 금형으로 만든 코일인지 가르는 값입니다
changed_at        | 장착 공장 시각. 범위 시작 쿼리의 입력입니다
removed_at        | 탈착 공장 시각. NULL이면 현재 장착
valid             | 겹침 검사용 장착 구간. 설비 하나에 금형 하나를 EXCLUDE로 강제합니다
actor             | 교체 작업자. 등록 누락이 어디서 났는지 추적합니다
reason_code       | 교체 사유. 정기, 파손 구분
change_request_id | 연결된 변경 요청. 현행은 NULL 허용, 재발 방지를 켜면 필수로 검사합니다. F1 비교를 위해 NOT NULL로 두지 않습니다
$c$);

CREATE TABLE eqp.state_events (
  event_id     bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  equipment_id smallint NOT NULL CONSTRAINT fk_state_events_equipment REFERENCES mdm.equipment,
  at           ops.factory_ts NOT NULL,
  status       text NOT NULL CONSTRAINT ck_state_events_status CHECK (status IN
               ('productive','standby','engineering','scheduled_down','unscheduled_down','nonscheduled')),
  reason_code  text CONSTRAINT fk_state_events_reason REFERENCES mdm.reason_codes,
  txn_no       bigint CONSTRAINT fk_state_events_txn REFERENCES audit.txn_log
);
CREATE INDEX ix_state_events_equipment_at ON eqp.state_events (equipment_id, at);
CREATE TRIGGER tg_state_events_immutable BEFORE UPDATE OR DELETE ON eqp.state_events FOR EACH ROW EXECUTE FUNCTION ops.forbid_mutation();
SELECT ops.doc('eqp.state_events', '설비 상태 이력. 가동률과 과거 시점 설비 상태를 재현합니다.',
  'EQP', 'mes', 'append', NULL, 15000, 80000, '데모 전체 보존', '안 함. 수만 행', $c$
event_id     | 이력 순서. 같은 시각 변경의 앞뒤를 정합니다
equipment_id | 상태가 바뀐 설비. 설비별 가동률 계산의 묶음 키입니다
at           | 상태가 바뀐 공장 시각. 다음 행까지가 이 상태의 구간입니다
status       | 바뀐 뒤 상태. 다음 행까지의 구간이 이 상태입니다
reason_code  | 비가동 사유. 정지 시간을 원인별로 묶어 봅니다
txn_no       | 이 변경을 만든 거래. 없는 경우도 있습니다
$c$);

CREATE TABLE eqp.alarms (
  alarm_id     bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  equipment_id smallint NOT NULL CONSTRAINT fk_alarms_equipment REFERENCES mdm.equipment,
  alarm_code   text NOT NULL,
  priority     smallint NOT NULL CONSTRAINT ck_alarms_priority CHECK (priority BETWEEN 1 AND 4),
  raised_at    ops.factory_ts NOT NULL,
  acked_at     ops.factory_ts,
  cleared_at   ops.factory_ts,
  owner_actor  text,
  CONSTRAINT ck_alarms_order CHECK ((acked_at IS NULL OR acked_at >= raised_at) AND (cleared_at IS NULL OR cleared_at >= raised_at))
);
CREATE INDEX ix_alarms_open ON eqp.alarms (equipment_id, raised_at) WHERE cleared_at IS NULL;
SELECT ops.doc('eqp.alarms', '설비 경보. 발생, 확인, 복귀를 따로 둡니다. ISA-18.2를 참고했다고만 씁니다.',
  'EQP', 'mes', 'update', 'acked_at,cleared_at,owner_actor', 3000, 16000, '데모 전체 보존', '안 함. 수만 행', $c$
alarm_id     | 경보 번호. 확인과 복귀를 같은 행에 기록할 때 대상을 가리킵니다
equipment_id | 경보가 난 설비. 설비별 열린 경보 수를 화면에 보입니다
alarm_code   | 경보 종류. 예 TI_TIMEOUT
priority     | 우선순위 1~4. 화면 정렬과 호출 기준입니다
raised_at    | 발생 공장 시각. 대응 시간의 시작점입니다
acked_at     | 확인 공장 시각. 대응 시간을 잽니다
cleared_at   | 복귀 공장 시각. NULL이면 열린 경보
owner_actor  | 담당자. 열린 경보를 누가 보고 있는지 인수인계에 씁니다
$c$);

CREATE TABLE eqp.pm_schedules (
  pm_id        bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  equipment_id smallint NOT NULL CONSTRAINT fk_pm_schedules_equipment REFERENCES mdm.equipment,
  due_at       ops.factory_ts NOT NULL,
  done_at      ops.factory_ts,
  CONSTRAINT uq_pm_schedules UNIQUE (equipment_id, due_at)
);
CREATE INDEX ix_pm_schedules_open ON eqp.pm_schedules (equipment_id, due_at) WHERE done_at IS NULL;
SELECT ops.doc('eqp.pm_schedules', '정비 일정. Track-in의 PM 도래 조건을 여기서 읽습니다.',
  'EQP', 'mes', 'update', 'done_at', 60, 300, '데모 전체 보존', '안 함. 소량', $c$
pm_id        | 정비 건 번호. 완료 처리 대상을 가리킵니다
equipment_id | 정비 대상 설비. Track-in이 이 값으로 도래 여부를 봅니다
due_at       | 정비 기한 공장 시각. 지나면 신규 Track-in을 막습니다
done_at      | 완료 공장 시각. NULL이면 미완료
$c$);

CREATE VIEW eqp.current_tools AS
  SELECT equipment_id, tool_id, changed_at FROM eqp.tool_changes WHERE removed_at IS NULL;
COMMENT ON VIEW eqp.current_tools IS '설비별 현재 금형. 누락 검사와 표본 미도착 경보가 씁니다.';

-- ───────────── wip: 캐리어 묶음, 측정, 투입, 이송, 폐기 ─────────────
CREATE TABLE wip.carrier_bindings (
  binding_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  carrier_id integer  NOT NULL CONSTRAINT fk_carrier_bindings_carrier REFERENCES wip.carriers,
  position   smallint NOT NULL CONSTRAINT ck_carrier_bindings_position CHECK (position BETWEEN 1 AND 24),
  unit_id    bigint   NOT NULL CONSTRAINT fk_carrier_bindings_unit REFERENCES wip.units,
  from_at    ops.factory_ts NOT NULL,
  to_at      ops.factory_ts,
  valid      int8range GENERATED ALWAYS AS (int8range(from_at, to_at, '[)')) STORED,
  CONSTRAINT ck_carrier_bindings_range CHECK (to_at IS NULL OR to_at > from_at),
  CONSTRAINT ex_carrier_bindings_slot EXCLUDE USING gist (carrier_id WITH =, position WITH =, valid WITH &&),
  CONSTRAINT ex_carrier_bindings_unit EXCLUDE USING gist (unit_id WITH =, valid WITH &&)
);
CREATE UNIQUE INDEX uq_carrier_bindings_active_slot ON wip.carrier_bindings (carrier_id, position) WHERE to_at IS NULL;
CREATE INDEX ix_carrier_bindings_unit ON wip.carrier_bindings (unit_id, from_at);
SELECT ops.doc('wip.carrier_bindings', '캐리어 자리와 물건의 시간 구간. 위치 1개와 자리 1개를 EXCLUDE로 강제합니다. 채널은 여기서 빼고 트레이 배치로 구합니다(spec 변경 제안).',
  'MES', 'mes', 'update', 'to_at', 380000, 2000000, '데모 전체 보존', '안 함. EXCLUDE는 파티션 키를 포함해야 해서 전역 겹침을 막지 못합니다', $c$
binding_id | 내부 키. 자연키가 시간 구간을 포함해 길어서 둡니다
carrier_id | 담은 캐리어. EXCLUDE 앞 칸이고 Track-in이 활성 물건을 찾는 키입니다
position   | 트레이 자리 1~24. 값 24는 설정값입니다
unit_id    | 담긴 물건. 스택 또는 셀
from_at    | 담긴 공장 시각. 시점별 트레이 구성을 재현합니다
to_at      | 빠진 공장 시각. NULL이면 지금 담겨 있습니다
valid      | 겹침 검사용 구간. 두 시각 칸에서 자동 계산해 어긋나지 않습니다
$c$);

CREATE TABLE wip.cell_results (
  measured_at  ops.factory_ts NOT NULL,
  run_id       bigint   NOT NULL CONSTRAINT fk_cell_results_run REFERENCES wip.step_results,
  unit_id      bigint   NOT NULL CONSTRAINT fk_cell_results_unit REFERENCES wip.units,
  op_id        smallint NOT NULL CONSTRAINT fk_cell_results_operation REFERENCES mdm.operations,
  result       char(2)  NOT NULL CONSTRAINT ck_cell_results_result CHECK (result IN ('OK','NG')),
  value_num    double precision,
  values_extra jsonb,
  PRIMARY KEY (measured_at, run_id, unit_id)
) PARTITION BY RANGE (measured_at);
CREATE INDEX ix_cell_results_unit ON wip.cell_results (unit_id, op_id);
CREATE INDEX ix_cell_results_op_time ON wip.cell_results (op_id, measured_at) INCLUDE (result);
CREATE INDEX ix_cell_results_run ON wip.cell_results (run_id);
CREATE TABLE wip.cell_results_default PARTITION OF wip.cell_results DEFAULT;
CREATE TRIGGER tg_cell_results_immutable BEFORE UPDATE OR DELETE ON wip.cell_results FOR EACH ROW EXECUTE FUNCTION ops.forbid_mutation();
SELECT ops.doc('wip.cell_results', '셀과 스택의 공정별 측정값. 표 중 가장 큽니다. 주 값은 숫자 칸에 두고 값이 2개 이상인 공정만 jsonb를 씁니다.',
  'MES', 'mes', 'append', NULL, 2300000, 12800000, '데모 전체 보존. 정리는 파티션 DROP', '공장 시각 7일 범위. 창 쿼리 제거와 DROP 정리 때문입니다. 셀 이력 조회는 전 파티션을 봅니다. 측정값', $c$
measured_at  | 측정 공장 시각. 파티션 키입니다
run_id       | 소속 공정 실행. 설비, 금형, 공정을 여기서 찾습니다
unit_id      | 측정 대상 스택 또는 셀. 셀 이력 인덱스의 앞 칸입니다
op_id        | 공정. 인덱스 앞 칸이라 OCV2 창 조회가 빠릅니다
result       | 판정. 수율과 Commonality 입력입니다
value_num    | 주 측정값. 공정별 항목은 mdm.spec_limits가 정합니다
values_extra | 값이 2개 이상인 공정의 나머지 값. OCV2의 k-value, ACIR. 다른 공정은 NULL이라 행이 작습니다
$c$);

-- 파티션은 이 함수로만 만듭니다.
CREATE FUNCTION wip.ensure_cell_results_partition(p_from bigint, p_to bigint) RETURNS void LANGUAGE plpgsql AS $$
DECLARE v_name text := format('cell_results_p%s', lpad((p_from / 86400)::text, 5, '0'));
BEGIN
  EXECUTE format('CREATE TABLE IF NOT EXISTS wip.%I PARTITION OF wip.cell_results FOR VALUES FROM (%s) TO (%s)', v_name, p_from, p_to);
END $$;
COMMENT ON FUNCTION wip.ensure_cell_results_partition IS 'cell_results 7일 파티션을 만듭니다. 기본 파티션에 행이 쌓이면 점검이 경고합니다.';
-- 공장 0일부터 35일까지 7일 파티션 다섯 개. 사전 가동은 약 14공장일이고 라이브 1일이 이어서 돌므로 넉넉합니다.
SELECT wip.ensure_cell_results_partition(g, g + 604800) FROM generate_series(0::bigint, 4 * 604800, 604800) g;

CREATE TABLE wip.run_inputs (
  run_id bigint NOT NULL CONSTRAINT fk_run_inputs_run REFERENCES wip.step_results,
  input_unit_id bigint NOT NULL CONSTRAINT fk_run_inputs_unit REFERENCES wip.units,
  PRIMARY KEY (run_id, input_unit_id)
);
CREATE INDEX ix_run_inputs_unit ON wip.run_inputs (input_unit_id);
CREATE TRIGGER tg_run_inputs_immutable BEFORE UPDATE OR DELETE ON wip.run_inputs FOR EACH ROW EXECUTE FUNCTION ops.forbid_mutation();
SELECT ops.doc('wip.run_inputs', 'Track-in이 선언한 투입 자재. BOM 자재 일치와 Hold 코일 투입 금지를 Track-in 시점에 검사합니다. 소비 간선은 Track-out에 생기므로 그 전에 막으려면 이 표가 필요합니다.',
  'MES', 'mes', 'append', NULL, 47000, 250000, '데모 전체 보존', '안 함. 25만 행', $c$
run_id        | 공정 실행. 실행별 투입 자재를 찾습니다
input_unit_id | 투입 물건. 코일, 분리막 lot, 전해액 lot
$c$);

CREATE TABLE wip.vessel_transfers (
  transfer_id       bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  batch_unit_id     bigint   NOT NULL CONSTRAINT fk_vessel_transfers_batch REFERENCES wip.units,
  from_equipment_id smallint NOT NULL CONSTRAINT fk_vessel_transfers_from REFERENCES mdm.equipment,
  to_equipment_id   smallint NOT NULL CONSTRAINT fk_vessel_transfers_to REFERENCES mdm.equipment,
  transferred_at    ops.factory_ts NOT NULL,
  qty_kg            numeric(10,2) NOT NULL CONSTRAINT ck_vessel_transfers_qty CHECK (qty_kg > 0),
  txn_no            bigint NOT NULL CONSTRAINT fk_vessel_transfers_txn REFERENCES audit.txn_log,
  CONSTRAINT ck_vessel_transfers_diff CHECK (from_equipment_id <> to_equipment_id)
);
CREATE INDEX ix_vessel_transfers_batch ON wip.vessel_transfers (batch_unit_id);
CREATE TRIGGER tg_vessel_transfers_immutable BEFORE UPDATE OR DELETE ON wip.vessel_transfers FOR EACH ROW EXECUTE FUNCTION ops.forbid_mutation();
SELECT ops.doc('wip.vessel_transfers', '슬러리 탱크 이송. 탱크는 설비이고 계보 간선이 아닙니다. 이력 결측이 계보 구멍 리포트의 대상입니다.',
  'MES', 'mes', 'append', NULL, 50, 1400, '데모 전체 보존', '안 함. 소량', $c$
transfer_id       | 이송 번호. 이력 행 키입니다
batch_unit_id     | 옮긴 슬러리 배치. 계보 구멍 점검의 키입니다
from_equipment_id | 출발 설비. 어느 탱크를 거쳤는지 재현합니다
to_equipment_id   | 도착 설비. 탱크 체류 시간 계산의 기준입니다
transferred_at    | 이송 공장 시각. 대기 시간 시작 기준입니다
qty_kg            | 이송량. 배치 수량 대조에 씁니다
txn_no            | 기록 거래. 장부와 잇습니다
$c$);

CREATE TABLE wip.unit_scraps (
  unit_id     bigint PRIMARY KEY CONSTRAINT fk_unit_scraps_unit REFERENCES wip.units,
  scrapped_at ops.factory_ts NOT NULL,
  reason_code text   NOT NULL CONSTRAINT fk_unit_scraps_reason REFERENCES mdm.reason_codes,
  txn_no      bigint CONSTRAINT fk_unit_scraps_txn REFERENCES audit.txn_log
);
SELECT ops.doc('wip.unit_scraps', '폐기 기록. PK로 물건당 1회입니다. 물건 표에 상태 칸을 두지 않고 이 표의 존재로 폐기를 판정해 두 곳이 어긋나지 않습니다.',
  'MES', 'mes', 'append', NULL, 8000, 45000, '데모 전체 보존', '안 함. 수만 행', $c$
unit_id     | 폐기 물건. PK라 폐기는 1회입니다
scrapped_at | 폐기 공장 시각. 셀 보존 점검에 씁니다
reason_code | 폐기 사유. 코드로 받아 불량 집계에 씁니다
txn_no      | 폐기 거래. 공정 NG로 자동 처리되면 Track-out 거래입니다
$c$);

-- ───────────── mcs: 배치와 운반 ─────────────
CREATE TABLE mcs.carrier_placements (
  placement_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  carrier_id   integer NOT NULL CONSTRAINT fk_carrier_placements_carrier REFERENCES wip.carriers,
  location_id  integer NOT NULL CONSTRAINT fk_carrier_placements_location REFERENCES mcs.locations,
  from_at      ops.factory_ts NOT NULL,
  to_at        ops.factory_ts,
  valid        int8range GENERATED ALWAYS AS (int8range(from_at, to_at, '[)')) STORED,
  CONSTRAINT ck_carrier_placements_range CHECK (to_at IS NULL OR to_at > from_at),
  CONSTRAINT ex_carrier_placements_carrier EXCLUDE USING gist (carrier_id WITH =, valid WITH &&),
  CONSTRAINT ex_carrier_placements_location EXCLUDE USING gist (location_id WITH =, valid WITH &&)
);
CREATE UNIQUE INDEX uq_carrier_placements_active ON mcs.carrier_placements (carrier_id) WHERE to_at IS NULL;
CREATE INDEX ix_carrier_placements_location ON mcs.carrier_placements (location_id, from_at);
SELECT ops.doc('mcs.carrier_placements', '트레이의 물리 위치 이력. 트레이 하나는 한 곳에, 한 곳에는 트레이 하나만 EXCLUDE로 강제합니다. 채널 조회의 입력입니다.',
  'MCS', 'mcs', 'update', 'to_at', 95000, 550000, '데모 전체 보존', '안 함. EXCLUDE 때문입니다', $c$
placement_id | 내부 키. 자연키가 시간 구간을 포함해 길어서 둡니다
carrier_id   | 놓인 트레이. EXCLUDE의 앞 칸입니다
location_id  | 놓인 위치. 랙 위치면 채널을 구하는 입력입니다
from_at      | 도착 공장 시각. 트레이가 그 채널에 꽂힌 구간의 시작입니다
to_at        | 떠난 공장 시각. NULL이면 지금 있는 곳입니다
valid        | 겹침 검사용 구간. 두 시각 칸에서 자동 계산해 어긋나지 않습니다
$c$);

CREATE TABLE mcs.transport_jobs (
  job_id               bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  carrier_id           integer NOT NULL CONSTRAINT fk_transport_jobs_carrier REFERENCES wip.carriers,
  from_location_id     integer NOT NULL CONSTRAINT fk_transport_jobs_from REFERENCES mcs.locations,
  to_location_id       integer NOT NULL CONSTRAINT fk_transport_jobs_to REFERENCES mcs.locations,
  priority             smallint NOT NULL DEFAULT 5 CONSTRAINT ck_transport_jobs_priority CHECK (priority BETWEEN 1 AND 9),
  requested_by         text NOT NULL CONSTRAINT ck_transport_jobs_requester CHECK (requested_by IN ('MES','WMS')),
  vehicle_equipment_id smallint CONSTRAINT fk_transport_jobs_vehicle REFERENCES mdm.equipment,
  status               text NOT NULL DEFAULT 'queued' CONSTRAINT ck_transport_jobs_status CHECK (status IN ('queued','assigned','moving','done','cancelled','failed')),
  requested_at         ops.factory_ts NOT NULL,
  finished_at          ops.factory_ts
);
CREATE UNIQUE INDEX uq_transport_jobs_active ON mcs.transport_jobs (carrier_id) WHERE status IN ('queued','assigned','moving');
CREATE INDEX ix_transport_jobs_queue ON mcs.transport_jobs (priority, requested_at) WHERE status = 'queued';
CREATE TRIGGER tg_transport_jobs_status BEFORE INSERT OR UPDATE ON mcs.transport_jobs FOR EACH ROW EXECUTE FUNCTION ops.guard_status('transport_job', 'status');
SELECT ops.doc('mcs.transport_jobs', '운반 작업. 공정 내 이동은 MES가, 창고 입출고는 WMS가 요청하고 MCS가 배정합니다. 트레이당 활성 작업 1건입니다.',
  'MCS', 'mcs', 'update', 'to_location_id,priority,vehicle_equipment_id,status,finished_at', 20000, 120000, '데모 전체 보존', '안 함. 활성 행은 부분 인덱스로 찾습니다', $c$
job_id               | 작업 번호. 이벤트와 로봇 메시지가 가리킵니다
carrier_id           | 옮길 트레이. 활성 작업 UNIQUE의 키입니다
from_location_id     | 출발 위치. 물리 위치와 다르면 작업을 시작하지 않습니다
to_location_id       | 도착 위치. 이동 중 Hold면 격리 위치로 바뀝니다(F-W4)
priority             | 우선순위. RTD 규칙 입력입니다
requested_by         | 요청 모듈. 공정 이동과 창고 이동을 가릅니다
vehicle_equipment_id | 배정된 로봇이나 크레인. 로봇 고장 때 재배정 대상을 찾습니다
status               | 작업 상태. 전이표로 완료 뒤 되돌림을 막습니다
requested_at         | 요청 공장 시각. 대기 시간 계산에 씁니다
finished_at          | 종료 공장 시각. 운반 시간 통계에 씁니다
$c$);

-- ───────────── qual: 초품 ─────────────
CREATE TABLE qual.first_article_results (
  fa_id        bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  equipment_id smallint NOT NULL CONSTRAINT fk_first_article_equipment REFERENCES mdm.equipment,
  tool_id      integer  NOT NULL CONSTRAINT fk_first_article_tool REFERENCES eqp.tools,
  measured_at  ops.factory_ts NOT NULL,
  burr_um      double precision NOT NULL CONSTRAINT ck_fa_burr CHECK (burr_um >= 0),
  result       text NOT NULL CONSTRAINT ck_fa_result CHECK (result IN ('PASS','FAIL')),
  actor        text NOT NULL
);
CREATE INDEX ix_first_article_tool ON qual.first_article_results (tool_id, measured_at);
CREATE INDEX ix_first_article_equipment ON qual.first_article_results (equipment_id, tool_id, measured_at);
SELECT ops.doc('qual.first_article_results', '금형 교체 뒤 초품 측정. 2호기에 정기 표본이 없을 때 마지막 정상 확인은 이 표에서 나옵니다.',
  'QUAL', 'mes', 'append', NULL, 12, 60, '데모 전체 보존', '안 함. 소량', $c$
fa_id        | 측정 번호. 이력 행 키입니다
equipment_id | 측정 설비. 설비 조건으로 마지막 정상 확인을 찾습니다
tool_id      | 금형. 교체 전 측정을 빼려고 금형으로 묶습니다
measured_at  | 측정 공장 시각. F1 범위 시작 후보입니다
burr_um      | 측정 burr. 합격 판정의 근거 값입니다
result       | 판정. PASS만 정상 확인으로 칩니다
actor        | 측정자. 측정 책임을 남깁니다
$c$);

-- ───────────── audit: Track-in 판단 기록 ─────────────
-- 칸은 data-model 19장, 판단 J28: lot_id 는 NULL 을 받고(새 lot 거부, NO_LOT), bypass_id 와 reason_version 은 FK 없이 NULL 입니다.
-- failed_mask 는 12조건 비트입니다. EQUIPMENT_STATE 는 조건 밖 코드(A1 부록)라 비트가 없습니다.
CREATE TABLE audit.track_in_decisions (
  decision_id    bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  decision_code  text NOT NULL,
  txn_no         bigint NOT NULL CONSTRAINT fk_track_in_decisions_txn REFERENCES audit.txn_log,
  lot_id         bigint CONSTRAINT fk_track_in_decisions_lot REFERENCES wip.lots,
  equipment_id   smallint NOT NULL CONSTRAINT fk_track_in_decisions_equipment REFERENCES mdm.equipment,
  op_id          smallint NOT NULL CONSTRAINT fk_track_in_decisions_operation REFERENCES mdm.operations,
  factory_at     ops.factory_ts NOT NULL,
  committed_wall timestamptz NOT NULL DEFAULT clock_timestamp(),
  result         text NOT NULL CONSTRAINT ck_track_in_decisions_result CHECK (result IN ('OK','OK_BYPASS','REJECT')),
  primary_code   text,
  failed_mask    integer NOT NULL CONSTRAINT ck_track_in_decisions_mask CHECK (failed_mask BETWEEN 0 AND 4095),
  rule_version   text NOT NULL,
  reason_version smallint,
  inputs_json    jsonb NOT NULL,
  bypass_id      bigint,
  CONSTRAINT uq_track_in_decisions_code UNIQUE (decision_code),
  CONSTRAINT uq_track_in_decisions_txn UNIQUE (txn_no),
  CONSTRAINT ck_track_in_decisions_code_format CHECK (decision_code ~ '^D-[0-9A-Z]{6}$')
);
CREATE INDEX ix_track_in_decisions_lot ON audit.track_in_decisions (lot_id, factory_at);
CREATE TRIGGER tg_track_in_decisions_immutable BEFORE UPDATE OR DELETE ON audit.track_in_decisions FOR EACH ROW EXECUTE FUNCTION ops.forbid_mutation();
SELECT ops.doc('audit.track_in_decisions', 'Track-in 판단 기록. 허용과 거부 1건당 1행입니다. 12조건 결과, 입력값, 규칙 버전을 남겨 판단 번호로 조회하고 변경 리허설의 입력이 됩니다.',
  'AUDIT', 'mes', 'append', NULL, 112000, 672000, '장부와 같습니다. 데모 전체 보존. 실공장 가정 10년, 아카이브는 별도 설계', '안 함. 판단 번호 전역 유일이 필요합니다', $c$
decision_id    | 내부 키. 표시용 판단 번호의 근원입니다
decision_code  | 전화로 부를 수 있는 번호. D- 와 영문 대문자 숫자 6자 [가정]
txn_no         | 이 판단을 담은 거래. 장부와 잇고 판단 하나에 거래 하나입니다
lot_id         | 대상 lot. 새 lot Track-in 거부나 없는 lot 코드면 NULL입니다
equipment_id   | 요청한 설비. 설비별 거부 집계의 조회 기준입니다
op_id          | 요청한 공정. 공정별 거부 집계의 조회 기준입니다
factory_at     | 판단 공장 시각. 업무 판단 기준입니다
committed_wall | 기록 실제 시각. 복구 뒤 늦게 들어온 건을 구분합니다
result         | OK, OK_BYPASS, REJECT. 허용과 우회 허용과 거부를 가릅니다
primary_code   | 대표 거부 코드. 집계 키이고 허용이면 NULL입니다
failed_mask    | 12조건 비트. 첫 실패가 아니라 실패한 전부를 담습니다
rule_version   | 평가기 버전. 예 TI-3. 기준정보 값은 valid 구간으로 구합니다
reason_version | 문구표 버전. 문구표는 이후 추가되어 FK 없이 값만 둡니다
inputs_json    | 평가에 쓴 값. 판정 재평가의 입력입니다
bypass_id      | 우회가 적용된 경우의 우회 번호. 우회 표는 이후 추가되어 FK 없이 값만 둡니다
$c$);

-- ───────────── inv: 출하 ─────────────
CREATE TABLE inv.outbound_orders (
  order_id       bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  customer_id    smallint NOT NULL CONSTRAINT fk_outbound_orders_customer REFERENCES mdm.customers,
  product_id     smallint NOT NULL CONSTRAINT fk_outbound_orders_product REFERENCES mdm.products,
  required_grade text,
  qty_required   integer NOT NULL CONSTRAINT ck_outbound_orders_qty CHECK (qty_required > 0),
  status         text NOT NULL DEFAULT 'open' CONSTRAINT ck_outbound_orders_status CHECK (status IN ('open','closed','cancelled')),
  created_at     ops.factory_ts NOT NULL
);
CREATE INDEX ix_outbound_orders_customer ON inv.outbound_orders (customer_id, created_at);
SELECT ops.doc('inv.outbound_orders', '출고 요청. 할당이 무엇을 위한 것인지 묶습니다. ERP stub 파일이 입력입니다.',
  'WMS', 'wms', 'update', 'status', 40, 200, '데모 전체 보존', '안 함. 소량', $c$
order_id       | 요청 번호. 할당과 출하가 묶이는 기준입니다
customer_id    | 받는 고객. 고객 통보 목록의 묶음입니다
product_id     | 요청 제품. 제품이 다른 재고를 할당하지 않게 합니다
required_grade | 고객 요구 등급. 출고 규칙의 첫 조건입니다
qty_required   | 요구 수량. 할당 합계와 비교해 충족 여부를 봅니다
status         | 열림, 종료, 취소. 할당 대상 요청만 고릅니다
created_at     | 생성 공장 시각. 오래된 요청부터 처리하는 순서 입력입니다
$c$);

CREATE TABLE inv.shipments (
  shipment_id   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  shipment_code text NOT NULL CONSTRAINT uq_shipments_code UNIQUE,
  order_id      bigint NOT NULL CONSTRAINT fk_shipments_order REFERENCES inv.outbound_orders,
  customer_id   smallint NOT NULL CONSTRAINT fk_shipments_customer REFERENCES mdm.customers,
  shipped_at    ops.factory_ts NOT NULL,
  soc_pct       numeric(4,1) NOT NULL CONSTRAINT ck_shipments_soc CHECK (soc_pct BETWEEN 0 AND 100),
  txn_no        bigint CONSTRAINT fk_shipments_txn REFERENCES audit.txn_log
);
CREATE INDEX ix_shipments_order ON inv.shipments (order_id);
CREATE INDEX ix_shipments_customer ON inv.shipments (customer_id, shipped_at);
SELECT ops.doc('inv.shipments', '출하 머리. 고객 통보 목록의 단위입니다.',
  'WMS', 'wms', 'append', NULL, 40, 200, '데모 전체 보존. 실공장 가정 10년', '안 함. 소량', $c$
shipment_id   | 출하 번호. 셀 목록과 고객 통보가 가리킵니다
shipment_code | 출하 문서 번호. 외부 문서와 대조하는 값입니다
order_id      | 원 출고 요청. 요청과 실제 출하를 대조합니다
customer_id   | 받은 고객. 출하 뒤 Hold가 나면 통보 대상이 됩니다
shipped_at    | 출하 공장 시각. 영향 범위의 출하 구간 판단에 씁니다
soc_pct       | 출하 SOC. 출하 게이트 값입니다
txn_no        | Ship 거래. 장부에서 출하 사실을 찾습니다
$c$);

CREATE TABLE inv.shipment_items (
  shipment_id bigint NOT NULL CONSTRAINT fk_shipment_items_shipment REFERENCES inv.shipments,
  cell_id     bigint NOT NULL CONSTRAINT fk_shipment_items_cell REFERENCES wip.cells,
  PRIMARY KEY (shipment_id, cell_id),
  CONSTRAINT uq_shipment_items_cell UNIQUE (cell_id)
);
SELECT ops.doc('inv.shipment_items', '출하 셀 목록. 위치 분류의 출하 판정과 고객 통보 수량이 여기서 나옵니다. 셀은 한 번만 출하됩니다.',
  'WMS', 'wms', 'append', NULL, 140000, 840000, '데모 전체 보존. 실공장 가정 10년', '안 함. 셀 키 조회입니다', $c$
shipment_id | 소속 출하. 출하별 셀 수가 통보 수량이 됩니다
cell_id     | 출하된 셀. UNIQUE로 이중 출하를 막습니다
$c$);

-- ───────────── Hold 집행 지점 ─────────────
-- 판정은 0001 의 wip.assert_not_held 하나이고 여기서는 부르기만 합니다. 앱 사전 검사가 빠져도 DB 가 막는 마지막 선입니다.
-- 스파이크의 SECURITY DEFINER 와 코일 잠금은 쓰지 않습니다: hold_scopes 와 notched_coils 가 M2 이고(J26), 읽기만 하는 검사는 앱 권한으로 충분합니다.

-- 0001 의 단순판을 교체합니다. 트레이 lot 이면 열린 묶음의 물건 전부를, 롤과 코일 lot 이면 lot 의 물건을 넘깁니다.
CREATE OR REPLACE FUNCTION wip.guard_step_results_hold() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE v_unit bigint; v_carrier integer; v_units bigint[];
BEGIN
  SELECT l.unit_id, l.carrier_id INTO v_unit, v_carrier FROM wip.lots l WHERE l.lot_id = NEW.lot_id;
  IF v_carrier IS NOT NULL THEN
    SELECT COALESCE(array_agg(b.unit_id), '{}') INTO v_units FROM wip.carrier_bindings b WHERE b.carrier_id = v_carrier AND b.to_at IS NULL;
  ELSE
    v_units := ARRAY[v_unit];
  END IF;
  PERFORM wip.assert_not_held(v_units, NEW.lot_id, NEW.equipment_id);
  RETURN NEW;
END $$;
COMMENT ON FUNCTION wip.guard_step_results_hold IS '실행 행이 생길 때 lot 안 모든 물건의 Hold를 봅니다. 트레이 lot이면 열린 묶음의 물건 전부입니다.';

CREATE FUNCTION wip.guard_run_inputs_hold() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  PERFORM wip.assert_not_held(ARRAY[NEW.input_unit_id], NULL, NULL);
  RETURN NEW;
END $$;
COMMENT ON FUNCTION wip.guard_run_inputs_hold IS '투입 자재가 Hold 대상이면 거부합니다. 코일 재공 Hold가 스태킹에서 실제로 막히는 지점입니다.';
CREATE TRIGGER tg_run_inputs_hold BEFORE INSERT ON wip.run_inputs FOR EACH ROW EXECUTE FUNCTION wip.guard_run_inputs_hold();

CREATE FUNCTION inv.guard_shipment_items() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE v_cells bigint[];
BEGIN
  SELECT array_agg(cell_id) INTO v_cells FROM new_rows;
  PERFORM wip.assert_not_held(v_cells, NULL, NULL);
  RETURN NULL;
END $$;
COMMENT ON FUNCTION inv.guard_shipment_items IS '출고 확정 직전 재검사. 문장 단위로 셀 묶음의 활성 Hold를 봅니다.';
CREATE TRIGGER tg_shipment_items_hold AFTER INSERT ON inv.shipment_items
  REFERENCING NEW TABLE AS new_rows FOR EACH STATEMENT EXECUTE FUNCTION inv.guard_shipment_items();

-- ───────────── 권한 ─────────────
SELECT ops.apply_catalog_grants();
