-- 0028: line-side lots close when the line has moved on to the next lot (WMS fix, after 0027).
-- The sim draws each raw material strictly in lot order. When a Track-in declares a later lot of a material and leaves an earlier issued lot out, that earlier lot is used up:
-- the MES closes it in the same transaction (closed_at = the Track-in's factory time, close_reason 'consumed', stock_status stays 'issued' so INV-W1 holds) and the ledger gets a 'consume' row.
-- The ledger kind check lacks 'consume', so it is replaced here (0026 stays as it was applied).

ALTER TABLE inv.stock_ledger DROP CONSTRAINT ck_stock_ledger_kind;
ALTER TABLE inv.stock_ledger ADD CONSTRAINT ck_stock_ledger_kind CHECK (kind IN
  ('receipt','qc_pass','qc_fail','issue','putaway','block','unblock','allocate','ship','adjust','consume'));
COMMENT ON COLUMN inv.stock_ledger.kind IS 'receipt, qc_pass, qc_fail, issue, putaway, block, unblock, allocate, ship, adjust, consume. 무슨 일이 있었는지 가릅니다. consume 은 라인이 다음 lot 으로 넘어가 앞 lot 을 다 쓴 것으로 닫을 때입니다';
COMMENT ON TABLE ops.invariant_checks IS '불변식 목록. DB가 직접 막는 것과 주기 점검으로 찾는 것을 한 곳에 둡니다. check_sql은 위반 행을 돌려줍니다. 시연 예상 53행은 전체 설계 기준 예상이고 지금은 M1의 37행에 WMS 8행(INV-L5, L7, A1, A2, A3, H7, W1, W2)을 더한 45행입니다.';
SELECT ops.apply_catalog_grants();
