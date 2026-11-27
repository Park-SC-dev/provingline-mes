-- Smallest seed that the tests share (J17). Every test helper that needs a line reads this one file through Db.Tests.MiniLine.
-- It is the master data the M0 tests used to insert inline, plus what the 0003 constraints now demand of it:
-- equipment STK-3 and STK-01 with their states, a capability and a recipe v1 for ops 8, 10 and 20, a pool of empty trays,
-- 77 material units (some M0 tests point at unit ids such as 5 and 77), and the reason codes Q1 and E1.
-- Routes, lots and Holds stay in the tests that use them; their values differ from test to test.
-- All values are made up. Q1 and E1 exist for the tests only; the product seed (db/seed/line1.sql) never carries them.
--
-- Two session settings narrow the seed, both optional (set them with set_config before running this file):
--   vgf.mini_equipment  comma list of equipment codes to create, default 'STK-3,STK-01'; '-' creates none (a line whose equipment is not registered)
--   vgf.mini_carriers   how many trays T-0001.. to create, default 400

INSERT INTO mdm.reason_codes (reason_code, category, label_ko) VALUES
  ('Q1', 'hold', '시험 전용 품질 Hold'),
  ('E1', 'hold', '시험 전용 설비 Hold');

INSERT INTO mdm.equipment (equipment_code, equipment_type, slot_count)
SELECT code, 'single', 1 FROM unnest(string_to_array(coalesce(nullif(current_setting('vgf.mini_equipment', true), ''), 'STK-3,STK-01'), ',')) AS code WHERE code <> '-';

INSERT INTO eqp.equipment_states (equipment_id, status, comm_status, since_at)
SELECT equipment_id, 'standby', 'online', 0 FROM mdm.equipment;

-- Capability and recipe versions begin at the seed change request (approved, effective -1,800,000 s).
INSERT INTO mdm.equipment_capabilities (equipment_id, op_id, valid_from, change_request_id)
SELECT e.equipment_id, o.op_id, c.effective_at, c.change_request_id
FROM mdm.equipment e
CROSS JOIN (VALUES (8::smallint), (10::smallint), (20::smallint)) AS o(op_id)
CROSS JOIN (SELECT change_request_id, effective_at FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial') c;

INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id)
SELECT 'R-' || lpad(o.op_id::text, 2, '0'), 1, o.op_id, c.effective_at, c.change_request_id
FROM (VALUES (8::smallint), (10::smallint), (20::smallint)) AS o(op_id)
CROSS JOIN (SELECT change_request_id, effective_at FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial') c;

INSERT INTO wip.units (unit_code, unit_rank, born_at)
SELECT 'MAT-' || lpad(g::text, 4, '0'), 1, 0 FROM generate_series(1, 77) g;

INSERT INTO wip.carriers (carrier_code, carrier_kind)
SELECT 'T-' || lpad(g::text, 4, '0'), 'tray'
FROM generate_series(1, coalesce(nullif(current_setting('vgf.mini_carriers', true), '')::int, 400)) g;
