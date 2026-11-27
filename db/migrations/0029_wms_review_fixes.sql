-- 0029: WMS whole-branch review fixes (after 0028). Applied files are never edited; this is a new file.
--
-- 1. Ledger kinds 'reopen' and 'unallocate'.
--    reopen: a raw lot closed as 'consumed' (0028: the line had moved on to the next lot) is declared again, because the simulator still held some of it (a refused Track-in
--    gave material back, or parallel machines declared out of order). The row opens again (closed_at and close_reason cleared) and one 'reopen' row says so (qty delta 0,
--    status stays issued). Review C1.
--    unallocate: an allocation was cancelled (a Hold, or the unit left the warehouse), so the allocation state at a past time can be rebuilt from the ledger alone. Review M10.
-- 2. inv.sync_fg_hold replaced (0027 stays as applied):
--    - M10: each allocation it cancels gets an 'unallocate' ledger row.
--    - M4: a 'unit' Hold also finds the tray that carried the held cell when the Hold was placed (the binding that covered placed_at), so a release still finds it after
--      the cell was sorted out or scrapped.
--    - M5: it takes a per-lot advisory lock (class 4207) before looking for the unit. FinishedStock.PlaceAsync takes the same lock before it reads qual.active_holds and
--      inserts the unit, so a unit born while a Hold commits is either seen by the Hold's trigger (the Hold waited for the lock and the unit is committed) or sees the Hold.

ALTER TABLE inv.stock_ledger DROP CONSTRAINT ck_stock_ledger_kind;
ALTER TABLE inv.stock_ledger ADD CONSTRAINT ck_stock_ledger_kind CHECK (kind IN
  ('receipt','qc_pass','qc_fail','issue','putaway','block','unblock','allocate','ship','adjust','consume','reopen','unallocate'));
COMMENT ON COLUMN inv.stock_ledger.kind IS 'receipt, qc_pass, qc_fail, issue, putaway, block, unblock, allocate, ship, adjust, consume, reopen, unallocate. 무슨 일이 있었는지 가릅니다. consume 은 라인이 다음 lot 으로 넘어가 앞 lot 을 다 쓴 것으로 닫을 때, reopen 은 그렇게 닫은 lot 을 라인이 아직 갖고 있어 다시 선언해 도로 열 때, unallocate 는 출하 할당이 취소될 때입니다';

CREATE OR REPLACE FUNCTION inv.sync_fg_hold() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
  r record;
  v_bound bigint[];
  v_at bigint;
  v_lot bigint;
BEGIN
  IF NEW.scope_kind = 'equipment' THEN RETURN NEW; END IF;
  v_at := CASE WHEN NEW.status = 'active' THEN NEW.placed_at ELSE NEW.released_at END;
  -- one lock per tray lot this Hold can reach, in lot order, before the unit is looked for (M5)
  FOR v_lot IN
    SELECT DISTINCT l.lot_id FROM wip.lots l
    WHERE (NEW.scope_kind = 'lot' AND l.lot_id = NEW.lot_id)
       OR (NEW.scope_kind = 'unit' AND NEW.unit_id IN (SELECT b.unit_id FROM wip.carrier_bindings b WHERE b.carrier_id = l.carrier_id AND (b.to_at IS NULL OR b.valid @> NEW.placed_at::bigint)))
    ORDER BY l.lot_id
  LOOP
    PERFORM pg_advisory_xact_lock(4207, v_lot::int);
  END LOOP;
  FOR r IN
    SELECT u.inv_unit_id, u.stock_status, l.lot_id, l.carrier_id
    FROM inv.inventory_units u JOIN wip.lots l ON l.lot_id = u.lot_id
    WHERE u.unit_kind = 'fg' AND u.closed_at IS NULL
      AND ((NEW.scope_kind = 'lot' AND l.lot_id = NEW.lot_id)
        OR (NEW.scope_kind = 'unit' AND NEW.unit_id IN (SELECT b.unit_id FROM wip.carrier_bindings b WHERE b.carrier_id = l.carrier_id AND (b.to_at IS NULL OR b.valid @> NEW.placed_at::bigint))))
    ORDER BY u.inv_unit_id
    FOR NO KEY UPDATE OF u
  LOOP
    IF NEW.status = 'active' THEN
      IF r.stock_status <> 'blocked' THEN
        UPDATE inv.inventory_units SET stock_status = 'blocked' WHERE inv_unit_id = r.inv_unit_id;
        INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, occurred_at, txn_no)
        VALUES (r.inv_unit_id, 'block', 0, r.stock_status, 'blocked', v_at, NEW.placed_txn_no);
      END IF;
      WITH c AS (UPDATE inv.allocations SET status = 'cancelled', updated_at = v_at WHERE inv_unit_id = r.inv_unit_id AND status IN ('active', 'picked') RETURNING allocation_id)
      INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, occurred_at, txn_no)
      SELECT r.inv_unit_id, 'unallocate', 0, 'blocked', 'blocked', v_at, NEW.placed_txn_no FROM c ORDER BY c.allocation_id;
    ELSIF r.stock_status = 'blocked' THEN
      SELECT array_agg(b.unit_id) INTO v_bound FROM wip.carrier_bindings b WHERE b.carrier_id = r.carrier_id AND b.to_at IS NULL;
      IF NOT EXISTS (SELECT 1 FROM qual.active_holds(v_bound, r.lot_id, NULL::smallint)) THEN
        UPDATE inv.inventory_units SET stock_status = 'available', available_since = v_at WHERE inv_unit_id = r.inv_unit_id;
        INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, occurred_at, txn_no)
        VALUES (r.inv_unit_id, 'unblock', 0, 'blocked', 'available', v_at, NEW.released_txn_no);
      END IF;
    END IF;
  END LOOP;
  RETURN NEW;
END $$;
COMMENT ON FUNCTION inv.sync_fg_hold IS 'Hold 가 걸리거나 풀리면 그 트레이의 완제품 재고 단위를 같은 트랜잭션에서 맞춥니다(D8, INV-H7). 걸리면 blocked 로 막고 할당을 취소하며(장부에 unallocate), 풀 때는 qual.active_holds 가 다른 Hold 를 더 안 찾을 때만 available 로 되돌립니다. 단위 Hold 는 걸 때 그 셀이 들어 있던 트레이도 찾고, 트레이 lot 마다 어드바이저리 잠금(4207)을 먼저 잡아 막 입고되는 트레이를 놓치지 않습니다.';
SELECT ops.apply_catalog_grants();
