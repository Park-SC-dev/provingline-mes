-- 0027 WMS MVP, Task 2: what the services need that 0026 did not give.
--
-- 1. audit.txn_log kinds Notice, Receive, Inspect, Reconcile. The physical world tells WMS something (a supplier notice, a truck's lot, the lab's verdict, a reconciliation run)
--    as a SYS transaction with its own txn_id, so the same call twice answers the same and writes nothing (like ShipService's SYS-Ship-{lot}). Issue (at Track-in), putaway
--    (at MoveDone) and allocation (at the dock request) happen inside a transaction that already has a kind, and their ledger rows point at that transaction.
-- 2. D8 / INV-H7: Hold is MES's, the stock is WMS's. One trigger on qual.holds keeps the finished-goods stock unit of the held tray in step in the same transaction
--    (the design allows an outbox lag of 5 minutes; same database, so it is immediate here). A placed Hold blocks the open fg unit of the lot (or of the lot whose tray
--    carries the held cell), cancels its active or picked allocations (INV-A3, INV-H3) and writes a block ledger row. A released Hold unblocks it only when
--    qual.active_holds, the one Hold rule, finds nothing else on that tray. The rule is not restated here: the question "is it still held" is that function's.
-- 3. inv.inbound_notices.lots_received: how many of the notice's lots have arrived, so the notice closes itself (status received) when the last one does and the
--    screen can say "2 of 3 lots arrived". It is a counter WMS moves in the same transaction as the receipt.
-- Applied files are never edited; this is a new file.

ALTER TABLE audit.txn_log DROP CONSTRAINT ck_txn_log_kind;
ALTER TABLE audit.txn_log ADD CONSTRAINT ck_txn_log_kind CHECK (txn_kind IN
  ('LotStart','TrackIn','Start','TrackOut','Hold','Release','Split','Merge','Scrap','Rework','Ship','Abort','Reversal','Disposition','MasterChange','ToolChange',
   'MoveRequest','MoveStart','MoveDone','EquipmentReport','Notice','Receive','Inspect','Reconcile'));

CREATE FUNCTION inv.sync_fg_hold() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
  r record;
  v_bound bigint[];
  v_at bigint;
BEGIN
  IF NEW.scope_kind = 'equipment' THEN RETURN NEW; END IF;
  v_at := CASE WHEN NEW.status = 'active' THEN NEW.placed_at ELSE NEW.released_at END;
  FOR r IN
    SELECT u.inv_unit_id, u.stock_status, l.lot_id, l.carrier_id
    FROM inv.inventory_units u JOIN wip.lots l ON l.lot_id = u.lot_id
    WHERE u.unit_kind = 'fg' AND u.closed_at IS NULL
      AND ((NEW.scope_kind = 'lot' AND l.lot_id = NEW.lot_id)
        OR (NEW.scope_kind = 'unit' AND NEW.unit_id IN (SELECT b.unit_id FROM wip.carrier_bindings b WHERE b.carrier_id = l.carrier_id AND b.to_at IS NULL)))
    ORDER BY u.inv_unit_id
    FOR NO KEY UPDATE OF u
  LOOP
    IF NEW.status = 'active' THEN
      IF r.stock_status <> 'blocked' THEN
        UPDATE inv.inventory_units SET stock_status = 'blocked' WHERE inv_unit_id = r.inv_unit_id;
        INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, occurred_at, txn_no)
        VALUES (r.inv_unit_id, 'block', 0, r.stock_status, 'blocked', v_at, NEW.placed_txn_no);
      END IF;
      UPDATE inv.allocations SET status = 'cancelled', updated_at = v_at WHERE inv_unit_id = r.inv_unit_id AND status IN ('active', 'picked');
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
COMMENT ON FUNCTION inv.sync_fg_hold IS 'Hold 가 걸리거나 풀리면 그 트레이의 완제품 재고 단위를 같은 트랜잭션에서 맞춥니다(D8, INV-H7). 걸리면 blocked 로 막고 할당을 취소하며, 풀 때는 qual.active_holds 가 다른 Hold 를 더 안 찾을 때만 available 로 되돌립니다.';
CREATE TRIGGER tg_holds_sync_stock AFTER INSERT OR UPDATE OF status ON qual.holds FOR EACH ROW EXECUTE FUNCTION inv.sync_fg_hold();

ALTER TABLE inv.inbound_notices ADD COLUMN lots_received integer NOT NULL DEFAULT 0 CONSTRAINT ck_inbound_notices_received CHECK (lots_received >= 0);
COMMENT ON COLUMN inv.inbound_notices.lots_received IS '지금까지 도착해 입고 처리된 lot 수. lot_count 에 닿으면 상태가 received 로 바뀝니다. 화면의 3개 중 2개 도착이 이 값입니다';
UPDATE ops.table_catalog SET update_columns = 'status,lots_received' WHERE table_name = 'inv.inbound_notices';
SELECT ops.apply_catalog_grants();
