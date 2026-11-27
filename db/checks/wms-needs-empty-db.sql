-- Is this database filled before WMS existed? One row, true or false. ./demo start runs it after the migrations and before the seed (migrate_db) and refuses to go on
-- when it is true (WMS final review M7).
-- Why: WMS (0026~0029) keeps every raw material lot as a stock unit (inv.inventory_units), and the seed (db/seed/line1.sql) creates the seed lots' stock rows with the new lot
-- sizes. Run over a database whose runs already declared raw lots, it would mark every old lot (consumed ones too) available with sizes the old runs never used, INV-W1 would
-- fire for every declared lot, and the first supplier truck's lot codes (ML-NCM-30, ...) already exist, so WMS answers TXN_CONFLICT and a lockstep run halts. The only clean way
-- is ./demo reset --yes.
-- The sign: a run input that is a raw material lot with no stock unit of any kind. A fresh database has no run inputs; one filled by this checkout has a stock row behind every one.
SELECT EXISTS (
  SELECT 1
  FROM wip.run_inputs ri
  JOIN wip.material_lots ml ON ml.unit_id = ri.input_unit_id
  WHERE NOT EXISTS (SELECT 1 FROM inv.inventory_units u WHERE u.unit_id = ri.input_unit_id)
) AS filled_before_wms;
