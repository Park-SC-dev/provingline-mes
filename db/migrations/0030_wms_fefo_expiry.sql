-- Only a lot usable at issue time can take precedence over the issued lot.
UPDATE ops.invariant_checks SET check_sql = $$
SELECT s.ledger_id
FROM inv.stock_ledger s
JOIN inv.inventory_units u ON u.inv_unit_id = s.inv_unit_id AND u.unit_kind = 'raw'
JOIN wip.material_lots mu ON mu.unit_id = u.unit_id
WHERE s.kind = 'issue' AND EXISTS (
    SELECT 1 FROM inv.inventory_units v
    JOIN wip.material_lots mv ON mv.unit_id = v.unit_id
    WHERE v.unit_kind = 'raw' AND v.inv_unit_id <> u.inv_unit_id
      AND mv.material_id = mu.material_id
      AND mv.expires_at > s.occurred_at AND mv.expires_at < mu.expires_at
      AND (SELECT l.to_status FROM inv.stock_ledger l
           WHERE l.inv_unit_id = v.inv_unit_id
             AND (l.occurred_at, l.ledger_id) < (s.occurred_at, s.ledger_id)
           ORDER BY l.occurred_at DESC, l.ledger_id DESC LIMIT 1) = 'available'
)
$$ WHERE invariant_id = 'INV-W2';
