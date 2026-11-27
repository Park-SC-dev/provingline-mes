-- ProvingLine 0026: WMS MVP 스키마. 재고 단위, 할당, 재고 변동 장부, 입고 예정, 재고 대사, 위치 종류 4개, 거부 사유 3개, 불변식 8개.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.
--
-- 재고 단위(inv.inventory_units) 한 행은 두 가지 중 하나입니다 [판단: 계획 D6, D8].
--   raw : 입고한 자재 lot 하나. unit_id = wip.material_lots 의 unit_id(wip.units 의 계보 물건), material_id 가 있고 lot_id 는 NULL.
--   fg  : 창고 슬롯(P24)에 놓인 완성 트레이 lot 하나. lot_id = wip.lots, unit_id 와 material_id 는 NULL.
--   (계획 문서의 칸 설명은 unit_id/lot_id 가 반대로 적혀 있었지만, INV-L5 "lot당 열린 재고 단위 1개"와 자재 lot 이 wip.units 라는 사실에 맞춰 위처럼 둡니다.)
-- 상태는 quality -> available -> issued/blocked 입니다. 만들 때는 늘 quality 입니다(전이표 '*'->quality 하나). 서비스는 quality 로 넣은 뒤 같은 트랜잭션에서 올립니다.
-- 위치는 한 칸(location_id)이라 재고 단위당 위치 1개가 구조로 보장됩니다. 불출(issued) 뒤에는 라인 사이드 위치이고, NULL 도 허용합니다.
-- 한 위치에 재고 단위 여럿이 놓일 수 있습니다(원료 슬롯 RM-* 은 여러 lot 이 함께 있습니다).
--
-- 불변식 번호: 계획 문서의 INV-R1, INV-R2 는 0004 에 이미 다른 뜻으로 있어(lot당 활성 실행 1건, 설비 자리당 활성 실행 1건) INV-W1, INV-W2 로 둡니다.
-- 0004 머리말에 M2 WMS 로 미뤄 둔 INV-L5, L7, A1, A2, A3 와 Hold 쪽 INV-H7 을 여기서 넣습니다. 합계 37 + 8 = 45.

-- ───────────── mcs.locations: 위치 종류 4개 ─────────────
-- raw_slot(원료 창고 칸, 구역 raw), qc_slot(입고 검사 대기 칸, 구역 quality_wait), quarantine_slot(격리 칸, 구역 quarantine), line_side(라인 사이드, 구역 없음).
-- 구역 이름은 0003 이 정한 4개(raw, finished, quality_wait, quarantine)를 그대로 씁니다. 위치 행 자체는 시드 파일이 넣습니다.
ALTER TABLE mcs.locations DROP CONSTRAINT ck_locations_kind;
ALTER TABLE mcs.locations ADD CONSTRAINT ck_locations_kind CHECK (location_kind IN
  ('rack_position','aging_position','warehouse_slot','port','equipment_port','raw_slot','qc_slot','quarantine_slot','line_side'));
ALTER TABLE mcs.locations DROP CONSTRAINT ck_locations_zone_kind;
ALTER TABLE mcs.locations ADD CONSTRAINT ck_locations_zone_kind CHECK (COALESCE(CASE location_kind
  WHEN 'warehouse_slot'   THEN wms_zone IS NOT NULL
  WHEN 'raw_slot'         THEN wms_zone = 'raw'
  WHEN 'qc_slot'          THEN wms_zone = 'quality_wait'
  WHEN 'quarantine_slot'  THEN wms_zone = 'quarantine'
  ELSE wms_zone IS NULL END, false));
COMMENT ON COLUMN mcs.locations.location_kind IS '위치 종류. 재고로 셀지 공정 위치인지 가릅니다. 0026 에서 원료 칸, 검사 대기 칸, 격리 칸, 라인 사이드가 더해졌습니다';
COMMENT ON COLUMN mcs.locations.wms_zone IS '창고 구역 4종. 창고 슬롯과 원료, 검사 대기, 격리 칸에만 값이 있고 종류와 구역이 짝을 이룹니다';

-- ───────────── 상태 전이 ─────────────
INSERT INTO mdm.state_transitions VALUES
  ('inventory_unit','*','quality','재고 단위 생성'),('inventory_unit','quality','available','입고 검사 합격, 출하 가능'),('inventory_unit','quality','blocked','검사 불합격이나 Hold'),
  ('inventory_unit','available','blocked','Hold 나 유효기간으로 막음'),('inventory_unit','blocked','available','막음 해제'),('inventory_unit','blocked','quality','다시 검사'),
  ('inventory_unit','available','issued','라인에 불출'),
  ('allocation','*','active','출고 할당'),('allocation','active','picked','피킹'),('allocation','active','cancelled','할당 취소'),
  ('allocation','picked','shipped','출하'),('allocation','picked','cancelled','피킹 취소');

-- ───────────── 거부 사유 3개 (Track-in, 계획 D7) ─────────────
INSERT INTO mdm.reason_codes (reason_code, category, label_ko, needs_approval) VALUES
  ('MATERIAL_NOT_RELEASED', 'other', '입고 검사 전 자재', false),
  ('MATERIAL_EXPIRED', 'other', '유효기간 지난 자재', false),
  ('FEFO_VIOLATION', 'other', '먼저 써야 할 자재가 있음', false);

-- ───────────── inv.inbound_notices ─────────────
CREATE TABLE inv.inbound_notices (
  notice_id    bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  notice_code  text NOT NULL CONSTRAINT uq_inbound_notices_code UNIQUE,
  material_id  smallint NOT NULL CONSTRAINT fk_inbound_notices_material REFERENCES mdm.materials,
  lot_count    integer NOT NULL CONSTRAINT ck_inbound_notices_lots CHECK (lot_count > 0),
  qty_per_lot  numeric(14,3) NOT NULL CONSTRAINT ck_inbound_notices_qty CHECK (qty_per_lot > 0),
  eta          ops.factory_ts NOT NULL,
  created_at   ops.factory_ts NOT NULL,
  status       text NOT NULL DEFAULT 'open' CONSTRAINT ck_inbound_notices_status CHECK (status IN ('open','received','cancelled'))
);
CREATE INDEX ix_inbound_notices_status ON inv.inbound_notices (status, eta);
SELECT ops.doc('inv.inbound_notices', '입고 예정(ASN). 공급사가 트럭이 오기 전날 알려 주는 자재, lot 수, 수량, 도착 예정 시각입니다. 실제 입고 때 이 예정과 대조합니다.',
  'WMS', 'wms', 'update', 'status', 300, 1500, '데모 전체 보존', '안 함. 소량', $c$
notice_id   | 내부 키. 입고 거래가 이 번호로 예정을 닫습니다
notice_code | 예정 번호. 외부 문서와 대조하는 값이고 중복 접수를 막습니다
material_id | 들어올 자재. 입고 lot 의 자재가 이 값과 같아야 합니다
lot_count   | 들어올 lot 수. 실제로 받은 lot 수와 비교합니다
qty_per_lot | lot 하나의 수량. 실제 수량과 비교합니다
eta         | 도착 예정 공장 시각. 입고 예정 화면이 이 순서로 보여 줍니다
created_at  | 예정을 받은 공장 시각. 하루 전 통보인지 확인합니다
status      | open(기다리는 중), received(입고 완료), cancelled(취소). 열린 예정만 화면에 보입니다
$c$);

-- ───────────── inv.inventory_units ─────────────
CREATE TABLE inv.inventory_units (
  inv_unit_id     bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  unit_kind       text NOT NULL CONSTRAINT ck_inventory_units_kind CHECK (unit_kind IN ('raw','fg')),
  unit_id         bigint CONSTRAINT fk_inventory_units_unit REFERENCES wip.material_lots,
  lot_id          bigint CONSTRAINT fk_inventory_units_lot REFERENCES wip.lots,
  material_id     smallint CONSTRAINT fk_inventory_units_material REFERENCES mdm.materials,
  qty             numeric(14,3) NOT NULL CONSTRAINT ck_inventory_units_qty CHECK (qty > 0),
  uom             text NOT NULL,
  stock_status    text NOT NULL CONSTRAINT ck_inventory_units_status CHECK (stock_status IN ('quality','available','blocked','issued')),
  location_id     integer CONSTRAINT fk_inventory_units_location REFERENCES mcs.locations,
  available_since ops.factory_ts,
  opened_at       ops.factory_ts NOT NULL,
  closed_at       ops.factory_ts,
  close_reason    text CONSTRAINT ck_inventory_units_close_reason CHECK (close_reason IN ('shipped','returned','consumed','scrapped','adjusted')),
  CONSTRAINT ck_inventory_units_one_owner CHECK (
       (unit_kind = 'raw' AND unit_id IS NOT NULL AND lot_id IS NULL AND material_id IS NOT NULL)
    OR (unit_kind = 'fg'  AND lot_id IS NOT NULL AND unit_id IS NULL AND material_id IS NULL)),
  CONSTRAINT ck_inventory_units_closed CHECK ((closed_at IS NULL) = (close_reason IS NULL)),
  CONSTRAINT ck_inventory_units_place CHECK (stock_status = 'issued' OR location_id IS NOT NULL)
);
-- INV-L5: lot 당 열린 재고 단위 1개. 닫힌 이력은 남기고 열린 행만 유일합니다. 자재 lot 도 같은 규칙입니다.
CREATE UNIQUE INDEX uq_inventory_units_open_lot  ON inv.inventory_units (lot_id)  WHERE closed_at IS NULL AND lot_id IS NOT NULL;
CREATE UNIQUE INDEX uq_inventory_units_open_unit ON inv.inventory_units (unit_id) WHERE closed_at IS NULL AND unit_id IS NOT NULL;
CREATE INDEX ix_inventory_units_material ON inv.inventory_units (material_id, stock_status) WHERE closed_at IS NULL AND material_id IS NOT NULL;
CREATE INDEX ix_inventory_units_open_status ON inv.inventory_units (unit_kind, stock_status) WHERE closed_at IS NULL;
CREATE TRIGGER tg_inventory_units_status BEFORE INSERT OR UPDATE ON inv.inventory_units FOR EACH ROW EXECUTE FUNCTION ops.guard_status('inventory_unit', 'stock_status');
SELECT ops.doc('inv.inventory_units', '창고 재고 단위. 입고한 자재 lot(raw)과 창고 슬롯의 완성 트레이 lot(fg) 하나가 한 행이고, 위치는 한 칸이라 재고 단위당 위치 1개가 구조로 보장됩니다. 에이징 랙은 재고로 세지 않습니다.',
  'WMS', 'wms', 'update', 'stock_status,location_id,available_since,closed_at,close_reason', 8000, 42000, '데모 전체 보존', '안 함. 열린 행은 부분 인덱스로 찾습니다', $c$
inv_unit_id     | 내부 키. 할당과 장부가 가리킵니다
unit_kind       | raw(입고 자재 lot) 또는 fg(완성 트레이 lot). 어느 칸이 채워지는지 정합니다
unit_id         | raw 의 자재 lot(wip.material_lots). fg 는 NULL 이고 열린 행은 자재 lot 당 하나입니다
lot_id          | fg 의 트레이 lot(wip.lots). raw 는 NULL 이고 열린 행은 lot 당 하나입니다(INV-L5)
material_id     | raw 의 자재. 먼저 만료되는 lot 부터 쓰는(FEFO) 목록을 자재별로 찾습니다. fg 는 NULL
qty             | 수량. 자재 lot 은 통째로 한 단위로 다루고 트레이는 셀 수입니다
uom             | 수량 단위. 자재 대장의 단위나 셀 개수(ea)입니다
stock_status    | quality(검사 중), available(쓸 수 있음), blocked(막힘), issued(라인에 불출). 전이는 상태 전이표가 정합니다
location_id     | 지금 놓인 위치 한 곳. 불출된 자재는 라인 사이드이거나 NULL 입니다
available_since | 쓸 수 있게 된 공장 시각. 같은 만료일 사이의 순서에 씁니다
opened_at       | 재고로 잡힌 공장 시각. 입고나 창고 슬롯 도착 시각입니다
closed_at       | 재고에서 빠진 공장 시각. 열린 행만 부분 인덱스에 남습니다
close_reason    | 닫은 이유(shipped, returned, consumed, scrapped, adjusted). 닫은 행에만 값이 있습니다
$c$);

-- ───────────── inv.allocations ─────────────
CREATE TABLE inv.allocations (
  allocation_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  inv_unit_id   bigint NOT NULL CONSTRAINT fk_allocations_unit REFERENCES inv.inventory_units,
  order_id      bigint NOT NULL CONSTRAINT fk_allocations_order REFERENCES inv.outbound_orders,
  status        text NOT NULL DEFAULT 'active' CONSTRAINT ck_allocations_status CHECK (status IN ('active','picked','shipped','cancelled')),
  created_at    ops.factory_ts NOT NULL,
  updated_at    ops.factory_ts NOT NULL
);
-- INV-A1: 재고 단위당 점유 중인 할당 1건. 11장 동시 시험에서 앱 잠금만으로는 경쟁이 남았고, 끝을 지키는 것은 이 인덱스입니다. picked 도 아직 그 재고를 잡고 있습니다.
CREATE UNIQUE INDEX uq_allocations_one_active ON inv.allocations (inv_unit_id) WHERE status IN ('active','picked');
CREATE INDEX ix_allocations_order ON inv.allocations (order_id, status);
CREATE TRIGGER tg_allocations_status BEFORE INSERT OR UPDATE ON inv.allocations FOR EACH ROW EXECUTE FUNCTION ops.guard_status('allocation', 'status');

-- INV-A2: available 재고만 할당합니다. 재고 행에 공유 잠금(FOR SHARE)을 걸어 blocked 로 바꾸는 쪽(NO KEY UPDATE)과 순서를 세웁니다.
-- 호출 쪽이 먼저 같은 행을 NO KEY UPDATE SKIP LOCKED 로 잡았다면(잠금 순서 4번) 같은 트랜잭션이라 기다리지 않습니다.
CREATE FUNCTION inv.guard_allocation_available() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE v_status text; v_closed ops.factory_ts;
BEGIN
  SELECT u.stock_status, u.closed_at INTO v_status, v_closed FROM inv.inventory_units u WHERE u.inv_unit_id = NEW.inv_unit_id FOR SHARE;
  IF FOUND AND (v_status <> 'available' OR v_closed IS NOT NULL) THEN
    RAISE EXCEPTION '재고 단위 %는 available 이 아니라 할당하지 못합니다(상태 %)', NEW.inv_unit_id, v_status
      USING ERRCODE = 'VG005', CONSTRAINT = 'allocation_needs_available';
  END IF;
  RETURN NEW;
END $$;
COMMENT ON FUNCTION inv.guard_allocation_available IS '할당을 만들 때 재고가 available 이고 열려 있는지 공유 잠금 아래에서 봅니다. 없는 재고는 FK 가 거부합니다.';
CREATE TRIGGER tg_allocations_available BEFORE INSERT ON inv.allocations FOR EACH ROW EXECUTE FUNCTION inv.guard_allocation_available();
SELECT ops.doc('inv.allocations', '출고 할당. 재고 단위당 점유 중인 할당 1건을 부분 UNIQUE로 강제해 이중 점유를 막습니다.',
  'WMS', 'wms', 'update', 'status,updated_at', 8000, 42000, '데모 전체 보존', '안 함. 수만 행', $c$
allocation_id | 내부 키. 출하 확정이 이 번호를 가리킵니다
inv_unit_id   | 할당된 재고 단위. active 나 picked 행은 단위당 하나뿐입니다(INV-A1)
order_id      | 어느 출고 요청을 위한 할당인지. 요청이 닫히기 전까지 묶입니다
status        | active(잡음), picked(피킹), shipped(출하), cancelled(취소). 전이는 상태 전이표가 정합니다
created_at    | 할당한 공장 시각. 오래된 할당이 풀리지 않는지 봅니다
updated_at    | 마지막으로 바뀐 공장 시각. 피킹과 출하 시각을 찾는 기준입니다
$c$);

-- ───────────── inv.stock_ledger ─────────────
CREATE TABLE inv.stock_ledger (
  ledger_id        bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  inv_unit_id      bigint NOT NULL CONSTRAINT fk_stock_ledger_unit REFERENCES inv.inventory_units,
  kind             text NOT NULL CONSTRAINT ck_stock_ledger_kind CHECK (kind IN
                   ('receipt','qc_pass','qc_fail','issue','putaway','block','unblock','allocate','ship','adjust')),
  qty_delta        numeric(14,3) NOT NULL,
  from_status      text CONSTRAINT ck_stock_ledger_from_status CHECK (from_status IN ('quality','available','blocked','issued')),
  to_status        text CONSTRAINT ck_stock_ledger_to_status CHECK (to_status IN ('quality','available','blocked','issued')),
  from_location_id integer CONSTRAINT fk_stock_ledger_from_location REFERENCES mcs.locations,
  to_location_id   integer CONSTRAINT fk_stock_ledger_to_location REFERENCES mcs.locations,
  occurred_at      ops.factory_ts NOT NULL,
  txn_no           bigint CONSTRAINT fk_stock_ledger_txn REFERENCES audit.txn_log
);
CREATE INDEX ix_stock_ledger_unit ON inv.stock_ledger (inv_unit_id, occurred_at);
CREATE INDEX ix_stock_ledger_kind ON inv.stock_ledger (kind, occurred_at);
CREATE TRIGGER tg_stock_ledger_immutable BEFORE UPDATE OR DELETE ON inv.stock_ledger FOR EACH ROW EXECUTE FUNCTION ops.forbid_mutation();
CREATE TRIGGER tg_stock_ledger_no_truncate BEFORE TRUNCATE ON inv.stock_ledger FOR EACH STATEMENT EXECUTE FUNCTION ops.forbid_mutation();
SELECT ops.doc('inv.stock_ledger', '재고 변동 장부. 재고 단위의 과거 위치와 상태를 재현합니다. 추가 전용이고 같은 트랜잭션에서 재고 행과 함께 쓰입니다.',
  'WMS', 'wms', 'append', NULL, 24000, 126000, '데모 전체 보존', '안 함. 수십만 행', $c$
ledger_id        | 내부 순번. 같은 시각 안의 순서를 정합니다
inv_unit_id      | 변동이 난 재고 단위. 단위별 이력의 앞 칸입니다
kind             | receipt, qc_pass, qc_fail, issue, putaway, block, unblock, allocate, ship, adjust. 무슨 일이 있었는지 가릅니다
qty_delta        | 수량 변화. 상태나 위치만 바뀌면 0 입니다
from_status      | 변동 전 재고 상태. 상태가 안 바뀌거나 처음이면 NULL 입니다
to_status        | 변동 뒤 재고 상태. 그 시각의 상태를 되짚는 값입니다
from_location_id | 변동 전 위치. 처음이거나 위치가 안 바뀌면 NULL 입니다
to_location_id   | 변동 뒤 위치. 위치 이력을 되짚는 값입니다
occurred_at      | 변동 공장 시각. 과거 재고 조회와 선입선출(FEFO) 사후 점검이 이 시각을 씁니다
txn_no           | 이 변동을 만든 거래. 장부와 잇고 시스템 변동은 NULL 일 수 있습니다
$c$);

-- ───────────── 재고 대사 ─────────────
CREATE TABLE inv.reconciliation_runs (
  run_id       bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  run_at       ops.factory_ts NOT NULL,
  trigger_kind text NOT NULL DEFAULT 'periodic' CONSTRAINT ck_reconciliation_runs_trigger CHECK (trigger_kind IN ('periodic','recovery','manual')),
  checked      integer NOT NULL DEFAULT 0 CONSTRAINT ck_reconciliation_runs_checked CHECK (checked >= 0),
  diffs        integer NOT NULL DEFAULT 0 CONSTRAINT ck_reconciliation_runs_diffs CHECK (diffs >= 0)
);
CREATE INDEX ix_reconciliation_runs_at ON inv.reconciliation_runs (run_at);
SELECT ops.doc('inv.reconciliation_runs', '재고 대사 실행. 8 공장 시간마다, 그리고 장애 복구 뒤에 반드시 돕니다(WMS 판정표 R8).',
  'WMS', 'wms', 'update', 'checked,diffs', 80, 300, '데모 전체 보존', '안 함. 소량', $c$
run_id       | 내부 키. 불일치 목록이 가리킵니다
run_at       | 대사를 시작한 공장 시각. 다음 대사 시각을 구하는 기준입니다
trigger_kind | periodic(정기), recovery(장애 복구 뒤), manual(사람이 시작). 복구 뒤 대사가 빠지지 않았는지 봅니다
checked      | 비교한 재고 단위 수. 0건 통과와 안 돈 것을 구분합니다
diffs        | 찾은 불일치 수. 불일치 목록의 행 수와 같아야 합니다
$c$);

CREATE TABLE inv.reconciliation_diffs (
  diff_id         bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  run_id          bigint NOT NULL CONSTRAINT fk_reconciliation_diffs_run REFERENCES inv.reconciliation_runs,
  inv_unit_id     bigint NOT NULL CONSTRAINT fk_reconciliation_diffs_unit REFERENCES inv.inventory_units,
  kind            text NOT NULL CONSTRAINT ck_reconciliation_diffs_kind CHECK (kind IN ('location_mismatch','issued_without_use','use_without_issue','other')),
  wms_location_id integer CONSTRAINT fk_reconciliation_diffs_wms_location REFERENCES mcs.locations,
  mcs_location_id integer CONSTRAINT fk_reconciliation_diffs_mcs_location REFERENCES mcs.locations,
  note            text NOT NULL
);
CREATE INDEX ix_reconciliation_diffs_run ON inv.reconciliation_diffs (run_id);
CREATE INDEX ix_reconciliation_diffs_unit ON inv.reconciliation_diffs (inv_unit_id);
SELECT ops.doc('inv.reconciliation_diffs', '재고 대사 불일치 목록. WMS 위치와 MCS 위치를 나란히 두어 누가 틀렸는지 사람이 판단합니다.',
  'WMS', 'wms', 'append', NULL, 30, 100, '데모 전체 보존', '안 함. 소량', $c$
diff_id         | 내부 키. 화면 목록의 순서입니다
run_id          | 어느 대사에서 찾았는지. 같은 문제가 매번 다시 나오는지 봅니다
inv_unit_id     | 어긋난 재고 단위. 단위 이력 화면으로 이어집니다
kind            | location_mismatch(위치 다름), issued_without_use(불출했는데 쓴 기록 없음), use_without_issue(쓴 기록은 있는데 불출 없음), other
wms_location_id | WMS 가 알던 위치. 두 위치를 나란히 보여 줍니다
mcs_location_id | MCS 가 알던 위치. 자재 비교에는 NULL 입니다
note            | 사람이 읽을 설명. 어느 쪽이 틀렸을 가능성이 큰지 적습니다
$c$);

-- ───────────── 불변식 8개 ─────────────
-- L5, A1 은 부분 UNIQUE 이므로 "중복 행"과 "인덱스 생존"을 함께 봅니다(인덱스를 떨구면 중복이 없어도 위반으로 셉니다). A2 는 트리거 생존입니다.
-- L7 은 일부러 두 곳에 둔 위치를 8시간마다 맞춰 봅니다(완료 신호 유실 F-W2). 막지 않고 찾는 것이 목적입니다.
-- W1, W2 는 계획의 INV-R1, INV-R2 입니다(0004 의 R1, R2 와 번호가 겹쳐 이름을 바꿈).
INSERT INTO ops.invariant_checks (invariant_id, name_ko, enforced_by, cadence, check_sql) VALUES
('INV-L5','lot당 열린 재고 단위 1개','constraint','항상', $$SELECT lot_id FROM inv.inventory_units WHERE closed_at IS NULL AND lot_id IS NOT NULL GROUP BY 1 HAVING count(*) > 1 UNION ALL SELECT unit_id FROM inv.inventory_units WHERE closed_at IS NULL AND unit_id IS NOT NULL GROUP BY 1 HAVING count(*) > 1 UNION ALL SELECT 0 FROM (VALUES ('uq_inventory_units_open_lot'),('uq_inventory_units_open_unit')) v(i) WHERE to_regclass('inv.' || v.i) IS NULL$$),
('INV-L7','WMS 위치와 MCS 위치 일치','periodic','8시간', $$SELECT u.inv_unit_id FROM inv.inventory_units u JOIN wip.lots l ON l.lot_id = u.lot_id LEFT JOIN mcs.carrier_placements p ON p.carrier_id = l.carrier_id AND p.to_at IS NULL WHERE u.unit_kind = 'fg' AND u.closed_at IS NULL AND u.location_id IS DISTINCT FROM p.location_id$$),
('INV-A1','재고 단위당 활성 할당 1건','constraint','항상', $$SELECT inv_unit_id FROM inv.allocations WHERE status IN ('active','picked') GROUP BY 1 HAVING count(*) > 1 UNION ALL SELECT 0 WHERE to_regclass('inv.uq_allocations_one_active') IS NULL$$),
('INV-A2','available 재고만 할당','trigger','항상', $$SELECT v.t FROM (VALUES ('inv.allocations','tg_allocations_available')) v(r, t) WHERE NOT EXISTS (SELECT 1 FROM pg_trigger g WHERE g.tgrelid = to_regclass(v.r) AND g.tgname = v.t AND g.tgenabled <> 'D')$$),
('INV-A3','차단 재고에 활성 할당 없음','periodic','5분', $$SELECT a.allocation_id FROM inv.allocations a JOIN inv.inventory_units u ON u.inv_unit_id = a.inv_unit_id WHERE a.status IN ('active','picked') AND u.stock_status = 'blocked'$$),
('INV-H7','Hold 걸린 트레이 재고는 blocked','periodic','5분', $$SELECT u.inv_unit_id FROM inv.inventory_units u JOIN wip.lots l ON l.lot_id = u.lot_id WHERE u.unit_kind = 'fg' AND u.closed_at IS NULL AND u.stock_status <> 'blocked' AND EXISTS (SELECT 1 FROM qual.holds h WHERE h.status = 'active' AND ((h.scope_kind = 'lot' AND h.lot_id = u.lot_id) OR (h.scope_kind = 'unit' AND h.unit_id IN (SELECT b.unit_id FROM wip.carrier_bindings b WHERE b.carrier_id = l.carrier_id AND b.to_at IS NULL))))$$),
('INV-W1','검사 통과한 자재만 투입','periodic','1시간', $$SELECT DISTINCT ri.input_unit_id FROM wip.run_inputs ri JOIN wip.material_lots m ON m.unit_id = ri.input_unit_id WHERE NOT EXISTS (SELECT 1 FROM inv.inventory_units u WHERE u.unit_id = ri.input_unit_id AND u.stock_status = 'issued') OR NOT EXISTS (SELECT 1 FROM inv.inventory_units u JOIN inv.stock_ledger s ON s.inv_unit_id = u.inv_unit_id WHERE u.unit_id = ri.input_unit_id AND s.kind = 'qc_pass')$$),
('INV-W2','먼저 만료되는 자재부터 불출','periodic','1시간', $$SELECT s.ledger_id FROM inv.stock_ledger s JOIN inv.inventory_units u ON u.inv_unit_id = s.inv_unit_id AND u.unit_kind = 'raw' JOIN wip.material_lots mu ON mu.unit_id = u.unit_id WHERE s.kind = 'issue' AND EXISTS (SELECT 1 FROM inv.inventory_units v JOIN wip.material_lots mv ON mv.unit_id = v.unit_id WHERE v.unit_kind = 'raw' AND v.inv_unit_id <> u.inv_unit_id AND mv.material_id = mu.material_id AND mv.expires_at < mu.expires_at AND (SELECT l.to_status FROM inv.stock_ledger l WHERE l.inv_unit_id = v.inv_unit_id AND (l.occurred_at, l.ledger_id) < (s.occurred_at, s.ledger_id) ORDER BY l.occurred_at DESC, l.ledger_id DESC LIMIT 1) = 'available')$$);

-- ───────────── 권한 ─────────────
SELECT ops.apply_catalog_grants();
