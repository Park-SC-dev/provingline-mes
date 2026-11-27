-- Scenario stacker-only (was demo-line.sql; VGF_SCENARIO=stacker-only): the M0 one-machine path for the lockstep, checkpoint and crash tests (J24), now on the M1 kernel
-- (config/stacker-only.json). The one stacker FactorySim runs and the lots it feeds (LOT-DEMO-00001 upward, a full tray of 24 stacks each, step P08).
-- Without these rows every Track-in is a 400 "unknown equipment" and the stacker waits forever. All values are made up.
-- It pre-creates 20,000 tray lots with no carrier binding, so INV-Q3 counts them: this is a test rig, not a clean line (use line1 for that). Safe to run again. Tests that seed their own rows use tests/fixtures/mini-line.sql instead; the lockstep and checkpoint tests read this file.
-- Since 0003 a lot must own a tray, a run must name a recipe, and equipment must be qualified for the operation, so this seed carries those rows too.
-- Since Task 10 a P08 Track-out names its stacks (FirstUnitNo) and MES draws each stack's lineage from one coil per pole (two at a switch), so the stacker declares
-- coils: 700 per pole are seeded here as if notched before the run (COIL-C-000001.., COIL-A-000001..), each with a finished P07 run on NOTCH-C1 or NOTCH-A1, which is how
-- MES finds a coil's pole (INV-G4, J32). Their Track-ins are SYS LotStart rows, not equipment transactions [가정, test rig]. 700 coils of 750 stacks cover the 20,000 trays.
INSERT INTO mdm.equipment (equipment_code, equipment_type, pole, slot_count) VALUES ('STK-01', 'single', NULL, 1), ('NOTCH-C1', 'roll', 'C', 1), ('NOTCH-A1', 'roll', 'A', 1)
ON CONFLICT (equipment_code) DO NOTHING;

INSERT INTO eqp.equipment_states (equipment_id, status, comm_status, since_at)
SELECT equipment_id, 'standby', 'online', 0 FROM mdm.equipment WHERE equipment_code = 'STK-01'
ON CONFLICT (equipment_id) DO NOTHING;

INSERT INTO mdm.route_steps (route_id, step_no, op_id) VALUES (1, 1, 8), (2, 1, 7)
ON CONFLICT (route_id, step_no) DO NOTHING;

-- Qualification and recipe v1 for P08 (and P07 for the seeded coil runs) begin at the seed change request that migration 0002 approved (effective -1,800,000 s).
INSERT INTO mdm.equipment_capabilities (equipment_id, op_id, valid_from, change_request_id)
SELECT e.equipment_id, v.op_id, c.effective_at, c.change_request_id
FROM (VALUES ('STK-01', 8::smallint), ('NOTCH-C1', 7::smallint), ('NOTCH-A1', 7::smallint)) AS v(code, op_id)
JOIN mdm.equipment e ON e.equipment_code = v.code
CROSS JOIN (SELECT change_request_id, effective_at FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial') c
ON CONFLICT DO NOTHING;

INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id)
SELECT v.code, 1, v.op_id, c.effective_at, c.change_request_id
FROM (VALUES ('R-08', 8::smallint), ('R-07', 7::smallint)) AS v(code, op_id)
CROSS JOIN (SELECT change_request_id, effective_at FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial') c
ON CONFLICT DO NOTHING;

-- The stack alignment limit of line 1 (signed, two-sided) (db/seed/line1.sql): the Track-in answer carries it and the stacker judges each stack with it (J19), about 0.4% NG.
INSERT INTO mdm.spec_limits (op_id, characteristic, lsl, usl, valid_from, change_request_id)
SELECT 8, 'align_mean_um', -250, 250, c.effective_at, c.change_request_id
FROM (SELECT change_request_id, effective_at FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial') c
WHERE NOT EXISTS (SELECT 1 FROM mdm.spec_limits WHERE op_id = 8 AND characteristic = 'align_mean_um');

-- 20,000 lots is about 11 hours at the default 60x speed. Each lot is one filled tray, so each needs its own tray (one open lot per tray).
INSERT INTO wip.carriers (carrier_code, carrier_kind)
SELECT 'T-' || lpad(g::text, 5, '0'), 'tray' FROM generate_series(1, 20000) g
ON CONFLICT (carrier_code) DO NOTHING;

INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, carrier_id)
SELECT 'LOT-DEMO-' || lpad(g::text, 5, '0'), 'tray', 1, 1, 1, 24, 24, 0, c.carrier_id
FROM generate_series(1, 20000) g JOIN wip.carriers c ON c.carrier_code = 'T-' || lpad(g::text, 5, '0')
ON CONFLICT (lot_code) DO NOTHING;

-- ───────────── the seeded coils (see the head of this file) ─────────────
INSERT INTO eqp.tools (tool_code, tool_type, strokes_used) VALUES ('DIE-C1-S', 'notching_die', 0), ('DIE-A1-S', 'notching_die', 0)
ON CONFLICT (tool_code) DO NOTHING;

-- Unit ids follow the coil number within a pole, so the earlier coil has the lower id (carry item 3: MES takes the lower id as the first coil of a switch).
INSERT INTO wip.units (unit_code, unit_rank, born_at)
SELECT 'COIL-' || p.pole || '-' || lpad(g::text, 6, '0'), 5, -1800000 FROM (VALUES ('C'), ('A')) AS p(pole) CROSS JOIN generate_series(1, 700) g
ORDER BY p.pole DESC, g
ON CONFLICT (unit_code) DO NOTHING;

INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, unit_ref, actor, actor_role, factory_at)
SELECT 'SYS-LotStart-LOT-' || u.unit_code, 'LotStart', 'SYS', sha256(convert_to('SYS-LotStart-LOT-' || u.unit_code, 'UTF8')), '{"seed":"stacker-only"}'::jsonb,
       'LOT-' || u.unit_code, 'seed-author', 'system', -1800000
FROM wip.units u WHERE u.unit_code LIKE 'COIL-_-______' ORDER BY u.unit_id
ON CONFLICT (txn_id) DO NOTHING;

INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id)
SELECT 'LOT-' || u.unit_code, 'coil', 1, 2, 1, 30000, 30000, -1800000, u.unit_id
FROM wip.units u WHERE u.unit_code LIKE 'COIL-_-______' ORDER BY u.unit_id
ON CONFLICT (lot_code) DO NOTHING;

-- The finished P07 run of each coil, through the states the triggers allow (A → R → D), one coil at a time (one active run per slot), and the coil lot done
-- (wait → running → done).
DO $$
DECLARE c record; v_run bigint;
BEGIN
  FOR c IN
    SELECT l.lot_id, e.equipment_id, r.recipe_id, t.tool_id, x.txn_no
    FROM wip.lots l
    JOIN wip.units u ON u.unit_id = l.unit_id
    JOIN mdm.equipment e ON e.equipment_code = 'NOTCH-' || substr(u.unit_code, 6, 1) || '1'
    JOIN eqp.tools t ON t.tool_code = 'DIE-' || substr(u.unit_code, 6, 1) || '1-S'
    JOIN mdm.recipes r ON r.op_id = 7 AND r.version = 1
    JOIN audit.txn_log x ON x.txn_id = 'SYS-LotStart-' || l.lot_code
    WHERE l.lot_kind = 'coil' AND NOT EXISTS (SELECT 1 FROM wip.step_results s WHERE s.lot_id = l.lot_id)
    ORDER BY l.lot_id
  LOOP
    UPDATE wip.lots SET status = 'running' WHERE lot_id = c.lot_id;
    INSERT INTO wip.step_results (lot_id, op_id, equipment_id, slot_no, recipe_id, tool_id, track_in_at, qty_in, in_txn_no)
    VALUES (c.lot_id, 7, c.equipment_id, 1, c.recipe_id, c.tool_id, -1800000, 30000, c.txn_no) RETURNING run_id INTO v_run;
    UPDATE wip.step_results SET run_state = 'R', started_at = -1800000 WHERE run_id = v_run;
    UPDATE wip.step_results SET run_state = 'D', track_out_at = -1800000, qty_good = 30000, qty_ng = 0 WHERE run_id = v_run;
    UPDATE wip.lots SET status = 'done', closed_at = -1800000 WHERE lot_id = c.lot_id;
  END LOOP;
END $$;
