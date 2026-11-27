-- ProvingLine line 1 seed (M1 Task 4). The whole virtual battery factory's master data: 59 equipment, their qualifications, recipe v1 per operation,
-- route 1 with its six wait windows, measurement specs, the tool plan, locations, trays, material lots and standing shipping orders.
-- Every value is made up (virtual factory). Values without evidence are marked [가정]; values worked out from other values are marked [계산].
-- Source: spec/process-units.md chapters 2, 5, 7 and spikes/db/seed_master.sql. config/line1.json holds the same equipment, tools, lots and measure targets for FactorySim.
-- Safe to run again (every insert is ON CONFLICT DO NOTHING or guarded): the second run leaves every count unchanged.
-- Tests that need a small line use tests/fixtures/mini-line.sql instead. Migration 0002 already holds operations, characteristics, customers and the seed change request.
--
-- Not tied together on purpose: WH-1 is type 'long' (a bundle of 360 warehouse slots) while operation P24 is type 'logistics'. No constraint links an equipment
-- type to an operation type, and the seed does not add one. CRN-W1 (a crane) is qualified for P25 only; the A cranes carry no operation.

-- ───────────── equipment (59 = 51 from process-units chapter 2 + 1 more degasser [가정, Task 11] + 4 location bundles + 3 cranes, J30) ─────────────
-- Order matters only for the identity ids. Slot counts: VD 16 trays, racks 28 positions, location bundles as in factory-visual chapter 3 (J3).
INSERT INTO mdm.equipment (equipment_code, equipment_type, pole, slot_count)
SELECT * FROM (VALUES
  ('MIX-C1','batch','C',1),('MIX-A1','batch','A',1),
  ('TANK-1','batch',NULL,1),('TANK-2','batch',NULL,1),('TANK-3','batch',NULL,1),('TANK-4','batch',NULL,1),
  ('COAT-C1','roll','C',1),('COAT-A1','roll','A',1),('CAL-C1','roll','C',1),('CAL-A1','roll','A',1),('SLIT-C1','roll','C',1),('SLIT-A1','roll','A',1),
  ('VD-1','batch',NULL,16),('VD-2','batch',NULL,16),
  ('NOTCH-C1','roll','C',1),('NOTCH-C2','roll','C',1),('NOTCH-A1','roll','A',1),('NOTCH-A2','roll','A',1)
) AS v(equipment_code, equipment_type, pole, slot_count)
UNION ALL SELECT 'STK-'||g,'single',NULL,1 FROM generate_series(1,4) g
UNION ALL SELECT 'HIPOT-'||g,'single',NULL,1 FROM generate_series(1,2) g
UNION ALL SELECT 'TAB-'||g,'single',NULL,1 FROM generate_series(1,2) g
UNION ALL SELECT 'PKG-'||g,'single',NULL,1 FROM generate_series(1,2) g
UNION ALL SELECT 'FILL-'||g,'single',NULL,1 FROM generate_series(1,4) g
UNION ALL SELECT 'DEG-'||g,'single',NULL,1 FROM generate_series(1,4) g   -- 4, not process-units' 3 [가정, Task 11 ruling b: P17 load 94.5% → ~71%]
UNION ALL SELECT 'OCV-'||g,'single',NULL,1 FROM generate_series(1,2) g
UNION ALL SELECT 'FIN-'||g,'single',NULL,1 FROM generate_series(1,2) g
UNION ALL SELECT 'RACK-'||lpad(g::text,2,'0'),'long',NULL,28 FROM generate_series(1,12) g
UNION ALL SELECT * FROM (VALUES
  ('AGE-PRE','long',NULL,540),('AGE-HT','long',NULL,360),('AGE-RT','long',NULL,2880),('WH-1','long',NULL,360),
  ('CRN-A01','logistics',NULL,1),('CRN-A02','logistics',NULL,1),('CRN-W1','logistics',NULL,1)
) AS w(equipment_code, equipment_type, pole, slot_count)
ON CONFLICT (equipment_code) DO NOTHING;

-- Every machine starts standing by, online, at factory second 0.
INSERT INTO eqp.equipment_states (equipment_id, status, comm_status, since_at)
SELECT equipment_id, 'standby', 'online', 0 FROM mdm.equipment
ON CONFLICT (equipment_id) DO NOTHING;

-- ───────────── qualification, recipes, route ─────────────
-- Qualification, recipe v1, spec, plan and BOM versions all begin at the seed change request that migration 0002 approved (effective -1,800,000 s).
INSERT INTO mdm.equipment_capabilities (equipment_id, op_id, valid_from, change_request_id)
SELECT e.equipment_id, m.op_id, c.effective_at, c.change_request_id
FROM mdm.equipment e
JOIN (VALUES
  ('MIX-%',1),('TANK-%',2),('COAT-%',3),('CAL-%',4),('SLIT-%',5),('VD-%',6),('NOTCH-%',7),('STK-%',8),('HIPOT-%',9),('TAB-%',10),('PKG-%',11),('FILL-%',12),
  ('AGE-PRE',13),('RACK-%',14),('RACK-%',15),('AGE-HT',16),('DEG-%',17),('RACK-%',18),('RACK-%',19),('OCV-%',20),('AGE-RT',21),('OCV-%',22),('FIN-%',23),
  ('WH-1',24),('CRN-W1',25)
) AS m(pattern, op_id) ON e.equipment_code LIKE m.pattern
CROSS JOIN (SELECT change_request_id, effective_at FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial') c
ON CONFLICT DO NOTHING;

INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id)
SELECT 'RCP-' || o.op_code, 1, o.op_id, c.effective_at, c.change_request_id
FROM mdm.operations o
CROSS JOIN (SELECT change_request_id, effective_at FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial') c
ON CONFLICT DO NOTHING;

-- Recipe v1 parameters (P2 Task 7, report item 13, migration 0022): setpoints with their allowed range where a source gives one, grades as the report gives them.
-- The equipment holds the same values (config/line1.json recipes[]) and sends their CRC-16 at Track-in; MES refuses a different one (RECIPE_MISMATCH). The other
-- operations' recipes have no parameter (checksum of the empty set, 0xFFFF). The rows never change: a new setting is recipe v2 through a change request.
INSERT INTO mdm.recipe_parameters (recipe_id, parameter, target, lsl, usl, uom)
SELECT r.recipe_id, v.parameter, v.target, v.lsl, v.usl, v.uom
FROM (VALUES
  (3,  'line_speed_m_min',    60::float8,  30::float8,   100::float8, 'm/min'),  -- coating line speed 60 m/min, 30-100 [V Hirano]
  (3,  'dryer_zone1_c',       80,          NULL,         NULL,        'degC'),   -- dryer zones 80/100/120 degC [P MDPI Processes 9:2009, a study's example]
  (3,  'dryer_zone2_c',       100,         NULL,         NULL,        'degC'),
  (3,  'dryer_zone3_c',       120,         NULL,         NULL,        'degC'),
  (4,  'line_speed_m_min',    80,          NULL,         NULL,        'm/min'),  -- calendering line speed [가정]
  (4,  'line_pressure_ton_cm', 6.4,        NULL,         6.4,         't/cm'),   -- line pressure [V komachine, the highest value: used as the upper limit only]
  (10, 'weld_energy_j',       600,         NULL,         NULL,        'J'),      -- ultrasonic weld energy [P]
  (10, 'amplitude_um',        45,          NULL,         NULL,        'um'),     -- amplitude [P]
  (11, 'seal_temp_c',         190,         185,          195,         'degC'),   -- pouch sealing 190 degC, 3 s, 0.5-1.0 MPa [V ANR: test conditions only]; window 185-195 (+-5 degC) [가정]; 0.75 MPa = the midpoint [가정]
  (11, 'seal_pressure_mpa',   0.75,        NULL,         NULL,        'MPa'),
  (11, 'seal_time_s',         3.0,         NULL,         NULL,        's'),
  (12, 'vacuum_kpa',          -95,         NULL,         NULL,        'kPa'),    -- filling vacuum [V]
  (14, 'target_soc_pct',      32,          30,           40,          '%'),      -- pre-charge to 32 % SOC [P 30-40 %]
  (15, 'charge_end_v',        4.20,        NULL,         NULL,        'V'),      -- formation end voltage [P]
  (15, 'c_rate',              0.1,         0.05,         0.1,         'C'),      -- formation rate C/10 [V C/20-C/10]
  (16, 'chamber_temp_c',      60,          58,           62,          'degC'),   -- high-temperature aging chamber setpoint 60 degC [V LGES 60-70 degC]; window 58-62 = the MES P16 temp_avg_c spec (0023) [가정, P2 Task 8]
  (21, 'rack_temp_c',         25,          NULL,         NULL,        'degC')    -- room-temperature aging rack [가정]
) AS v(op_id, parameter, target, lsl, usl, uom)
JOIN mdm.recipes r ON r.op_id = v.op_id AND r.version = 1
ON CONFLICT DO NOTHING;

-- Route 1: step number = operation number. The six wait windows are process-units chapter 5 (all [가정], no public source, except the pre-aging minimum: P14 at least
-- 36 h after P12, P2 Task 8 [P US10794960B2 24–72 h, V LGES 1.5–3일]):
-- (checked operation, wait measured from, minimum s, maximum s). P25 has a minimum only. line1-ci.sql is this file with just these seconds divided by 100 (J38).
INSERT INTO mdm.route_steps (route_id, step_no, op_id, wait_from_op_id, min_wait_s, max_wait_s)
SELECT 1, o.op_id, o.op_id, w.wait_from, w.min_s, w.max_s
FROM mdm.operations o
LEFT JOIN (VALUES
-- WAITS:BEGIN
  (3, 2, 7200, 43200),
  (14, 12, 129600, 259200),
  (17, 15, 86400, 259200),
  (20, 19, 14400, 86400),
  (22, 20, 604800, 691200),
  (25, 23, 86400, NULL::integer)
-- WAITS:END
) AS w(op_id, wait_from, min_s, max_s) ON w.op_id = o.op_id
ON CONFLICT DO NOTHING;

-- ───────────── measurement specs (J4, J25, J36) ─────────────
-- One row per judged characteristic of mdm.op_characteristics (migration 0011; spec rows, INV-M7 and MES join on (op_id, characteristic)). P14, P19 and P20 are
-- record-only (no row); P08 its dew point's MES row (Summary, 0023); P09 two cell rows (insulation resistance, the X-ray head's smallest overhang, 0023); P16 its chamber temperature's MES row (Summary, 0023); P10 two cell rows (weld time and post-weld height, the weld window, 0021); P11 has three cell rows (temperature, pressure, time, 0014) and its peel sample's MES row (Summary, 0016); P15 two cell rows (end voltage, highest temperature, 0019; charge and coulombic efficiency are recorded). P22: the tester judges the OCV2 range (ocv2_v), MES the OCV drop over the tray median (ocv_drop_v, 0015); k-value and ACIR are recorded (the grade reads them).
-- Limits sit where the config means and standard deviations in config/line1.json give the NG rates in the comments [가정]. Total 4.3% [계산] (4.31% with P15's temperature row, 0019).
-- OCV is in volts (characteristics.uom), the PLC carries it x10,000 = 0.1 mV (J36). tool_strokes is the notching die stroke limit (S11).
INSERT INTO mdm.spec_limits (op_id, characteristic, lsl, usl, valid_from, change_request_id)
SELECT v.op_id, v.characteristic, v.lsl, v.usl, c.effective_at, c.change_request_id
FROM (VALUES
  (1,  'solid_pct',      70::float8,   75::float8),      -- SLURRY_QC, P01 slurry solids judged by MES and holding the batch lot (0017): 70-75 wt% [P Chalmers]; 72 +-0.6 [P TA Instruments, sd E] puts the lower limit 3.3 sd away, about 0.04%
  (3,  'loading_mg_cm2', 19.6,         20.4),            -- LOADING_OOS, P03 roll mean loading over 1,000 profiles judged by MES (0017): 20.0 +-0.4 mg/cm2 [P Yourey 2020 모델링 가정, 원문 미열람]; batch means 19.92/20.0/20.08 [가정] keep it about 0
  (4,  'thickness_um',   55.91,        61.91),           -- THICKNESS_OOS, P04 calendered thickness judged by MES (0017): nominal 58.91 um = 10 x 20 / (4.85 x 0.70) [E 계산] +-3 um [P Yourey 모델링 가정, 원문 미열람]; porosity sd 0.01 gives sd about 0.85 um, 3.5 sd, about 0.05%
  (6,  'moisture_ppm',   NULL,         400),             -- DRY_MOISTURE, P06 Karl Fischer moisture per dry batch judged by MES (0017): at most 400 ppm [가정: NCM ~300 good, LFP ~500 P KIT]; 250 +-30 [E] puts it 5 sd away, about 0
  (7,  'tool_strokes',   NULL,         2000000),         -- die stroke limit (S11); one die lasts about 294 factory hours [계산]
  (8,  'align_mean_um',  -250,         250),             -- 0.4% NG, STK_MISALIGN: signed alignment N(0, 87) judged two-sided +-250 um (0012); align_max_abs_um and sep_tension_n are recorded only
  (8,  'dew_point_c',    NULL,         -40),             -- DRYROOM_DEW, the dry room's dew point (P08 Summary slot 1) judged by MES and holding the tray lot (0023): at most -40 degC [P]; -45 +-0.8 [spec 6.5 가정] puts it 6 sd away, about 0
  (9,  'ir_mohm',        200,          NULL),            -- 0.1% NG, HIPOT_FAIL: insulation resistance below 200 MOhm (0013); test_voltage_v and leak_ua are recorded only
  (9,  'overhang_min_um', 100,         NULL),            -- OVERHANG_LOW, smallest corner overhang at the combined Hi-pot/X-ray station [가정] (0023): at least 100 um [V 최소 오버행 100 µm 권고 — IEEE 1725 원문 미확인]; 500 - 250 - 60 >> 100, about 0
  (10, 'weld_time_ms',   NULL,         441.2),           -- 0.3% NG at a new horn, WELD_WINDOW: ultrasonic weld time above 400 + 2.748 x 15 ms [E 계산] (0021); the mean rises 0.1 ms per 1,000 welds until the PM [E]
  (10, 'post_height_mm', 1.10,         1.30),            -- WELD_WINDOW too: height after the weld 1.20 +-0.10 mm [가정], sd 0.02 [E] puts it 5 sd away, about 0 (0021); energy and amplitude are recorded only
  (11, 'seal_temp_c',    185,          195),             -- 0.5% NG, SEAL_LEAK: sealing temperature 190 +-5 degC (0014)
  (11, 'seal_pressure_mpa', 0.5,        1.0),             -- SEAL_LEAK too, 12 sd and more away: about 0 (0014)
  (11, 'seal_time_s',    2.5,          3.5),             -- SEAL_LEAK too, 25 sd away: about 0 (0014)
  (11, 'peel_n_15mm',    40,           NULL),            -- SEAL_PEEL_LOW, the peel sample (one tray in ten, Summary slot 1) judged by MES and holding the lot (0016): lower limit 40 N/15mm [V Pengjin degassing seal >= 40 N/15mm, 준용 가정]; 95 +-5 [E] puts it 11 sd away, about 0
  (12, 'fill_g',         198.45,       201.55),          -- 0.2% NG, FILL_QTY: 200 g +-3.09 sd of 0.5 g [E 계산 from a +-0.5~1 % dosing accuracy, V] (0021); pre/post weights and vacuum recorded only
  (15, 'end_v',          4.191,        NULL),            -- 1.2% NG, FORM_V_FAULT: formation end voltage below 4.191 V (0019): 4.20 V [P] - 2.25 x 0.004 V [E 계산], exactly 4191 counts of the 1 mV tag; charge_ah is recorded only since 0019
  (15, 'max_temp_c',     NULL,         28.0),            -- about 0.01% NG, FORM_TEMP_HIGH: highest cell temperature in formation above 25 + 3 degC [V batterydesign] (0019); 26.5 +-0.4 [E] puts it 3.75 sd away; coulombic_eff is recorded only
  (16, 'temp_avg_c',     58,           62),              -- AGING_TEMP, the HT chamber's average over the tray's stay (P16 Summary slot 1) judged by MES and holding the tray lot (0023): 60 +-2 degC [가정]; 60 +-0.5 [spec 6.5 가정] puts it 4 sd away, about 0.006% of trays
  (17, 'weight_loss_g',  NULL,         2.72),            -- 0.2% NG, DEGAS_SEAL: 2.0 +-0.25 g, no public value [미확인], kept as canonical [가정] (0021); vacuum and second seal temperature recorded only
  (18, 'discharge_ah',   78,           NULL),            -- 0.8% NG, CAP_LOW (below 78 Ah)
  (22, 'ocv2_v',         3.40,         3.70),            -- OCV_RANGE, the OCV2 tester's own judgment (0015): contact and range check around SOC 30% 3.55 V [E] (NCM SOC 30-50% OCV 3.6-3.75 V [E]); about 0
  (22, 'ocv_drop_v',     NULL,         0.0024),          -- OCV_NG, judged by MES (0015, OcvJudge): drop OCV1 - OCV2 over the tray median > 2.4 mV (spec/cell-physics.md 5.3, 0005); about 0.2% [가정]
  (23, 'vis_ng_code',    NULL,         0)                -- 0.4% NG, FINAL_VIS: a visual NG code other than 0 (0014); thickness_mm and weight_g are recorded only (no public tolerance)
) AS v(op_id, characteristic, lsl, usl)
CROSS JOIN (SELECT change_request_id, effective_at FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial') c
ON CONFLICT DO NOTHING;

-- ───────────── grade bins (0014, report item 3) ─────────────
-- MES grades every OK cell at P23 Track-out: the first bin in rank order whose every condition the cell meets (Plant.Mes GradeRule). Discharge capacity is the
-- unit's latest P18 value, ACIR and K its latest P22 values (stored since Task 7; a cell missing any of the three is not graded, GradeRule). The values are [가정]: no public definition
-- of grade bins was found [미확인], and a product sets its own [V batterydesign EOL]. C takes every cell the others do not.
INSERT INTO mdm.grade_bins (grade, rank, min_discharge_ah, max_acir_mohm, max_k_value, valid_from, change_request_id)
SELECT v.grade, v.rank, v.min_ah, v.max_acir, v.max_k, c.effective_at, c.change_request_id
FROM (VALUES
  ('A', 1::smallint, 80.0::float8, 0.55::float8, 0.60::float8),   -- A from 80.0 Ah = the design capacity mean (physics.v2 capacity.designAh) [가정]: about 41 % of the cells reach it on line 1 [E 계산, model-level]
  ('B', 2::smallint, 79.0,         0.65,         0.80),
  ('C', 3::smallint, NULL,         NULL,         NULL)
) AS v(grade, rank, min_ah, max_acir, max_k)
CROSS JOIN (SELECT change_request_id, effective_at FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial') c
WHERE NOT EXISTS (SELECT 1 FROM mdm.grade_bins);

-- ───────────── notching dies: 12 dies (3 per notcher), 4 mounted, each linked to the tool_strokes plan (S11) ─────────────
-- Initial strokes are spread so the first die changes do not all fall on the same day [가정]. A fresh die reaches the 2,000,000 limit in about 12.2 days [계산].
INSERT INTO eqp.tools (tool_code, tool_type, strokes_used)
SELECT 'DIE-' || n.pole_no || '-' || d.suffix, 'notching_die', CASE WHEN d.suffix = 'A' THEN n.strokes ELSE 0 END
FROM (VALUES ('C1', 400000), ('C2', 1200000), ('A1', 800000), ('A2', 1600000)) AS n(pole_no, strokes)
CROSS JOIN (VALUES ('A'), ('B'), ('C')) AS d(suffix)
ON CONFLICT (tool_code) DO NOTHING;

-- Only the A die of each notcher is mounted at the start. The state table allows stock -> mounted.
UPDATE eqp.tools SET status = 'mounted' WHERE tool_code LIKE 'DIE-%-A' AND status = 'stock';

INSERT INTO eqp.tool_changes (equipment_id, tool_id, changed_at, actor, reason_code)
SELECT e.equipment_id, t.tool_id, -1800000, 'seed-author', 'TOOL-PM'
FROM eqp.tools t
JOIN mdm.equipment e ON e.equipment_code = 'NOTCH-' || substr(t.tool_code, 5, 2)
WHERE t.tool_code LIKE 'DIE-%-A'
  AND NOT EXISTS (SELECT 1 FROM eqp.tool_changes tc WHERE tc.tool_id = t.tool_id);

INSERT INTO mdm.control_plans (op_id, characteristic, version, valid_from, change_request_id)
SELECT 7, 'tool_strokes', 1, c.effective_at, c.change_request_id
FROM (SELECT change_request_id, effective_at FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial') c
ON CONFLICT DO NOTHING;

INSERT INTO mdm.control_plan_links (plan_id, equipment_id, tool_id, valid_from, change_request_id)
SELECT p.plan_id, e.equipment_id, t.tool_id, c.effective_at, c.change_request_id
FROM eqp.tools t
JOIN mdm.equipment e ON e.equipment_code = 'NOTCH-' || substr(t.tool_code, 5, 2)
JOIN mdm.control_plans p ON p.op_id = 7 AND p.characteristic = 'tool_strokes' AND p.valid_to IS NULL
CROSS JOIN (SELECT change_request_id, effective_at FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial') c
ON CONFLICT DO NOTHING;

-- ───────────── PM: 30 factory days [가정] ─────────────
-- The 39 machines that can fail or need service (everything except tanks and the long location bundles and racks, J41): 3 PMs each, 10 days apart,
-- first one on day 2..9 by equipment order so they do not all stop on the same day. due_at is factory seconds.
INSERT INTO eqp.pm_schedules (equipment_id, due_at)
SELECT e.equipment_id, (2 + (e.n - 1) % 8 + 10 * k.k) * 86400
FROM (SELECT equipment_id, row_number() OVER (ORDER BY equipment_id) AS n FROM mdm.equipment
      WHERE equipment_type <> 'long' AND equipment_code NOT LIKE 'TANK-%') e
CROSS JOIN generate_series(0, 2) AS k(k)
ON CONFLICT (equipment_id, due_at) DO NOTHING;

-- ───────────── materials, BOM, material lots (J6, J25) ─────────────
-- 12 materials. Shelf life and unit are [가정]. Only P08, P10, P11 and P12 have BOM rows (4 rows, the BOM table has no pole column);
-- the electrode materials feed P01 and P03 and are recorded as lineage only.
INSERT INTO mdm.materials (material_code, material_kind, shelf_life_days, uom) VALUES
  ('NCM','cathode_active',365,'kg'),('GRAPHITE','anode_active',365,'kg'),('CB','conductive',365,'kg'),('PVDF','binder',365,'kg'),
  ('CMC','binder',365,'kg'),('NMP','solvent',365,'kg'),('AL-FOIL','foil',730,'m2'),('CU-FOIL','foil',730,'m2'),
  ('SEPARATOR','separator',365,'m'),('TAB','tab',730,'ea'),('POUCH-FILM','pouch_film',365,'m2'),('ELECTROLYTE','electrolyte',180,'kg')
ON CONFLICT (material_code) DO NOTHING;

-- Per cell [가정]: separator 3.0 m (P08), tab 2 ea (P10), pouch film 0.45 m2 (P11), electrolyte 0.20 kg (P12).
INSERT INTO mdm.boms (product_id, op_id, material_id, qty_per, valid_from, change_request_id)
SELECT (SELECT product_id FROM mdm.products WHERE product_code = 'VG-80P'), v.op_id, m.material_id, v.qty_per, c.effective_at, c.change_request_id
FROM (VALUES (8,'SEPARATOR',3.0), (10,'TAB',2), (11,'POUCH-FILM',0.45), (12,'ELECTROLYTE',0.20)) AS v(op_id, material_code, qty_per)
JOIN mdm.materials m ON m.material_code = v.material_code
CROSS JOIN (SELECT change_request_id, effective_at FROM mdm.master_change_requests WHERE object_type = 'seed' AND object_ref = 'initial') c
ON CONFLICT DO NOTHING;

-- ML-{material}-{nn}: 7 factory days of demand plus 10% [계산] (WMS order-up-to cover, plan D4): lots = ceil(340 cells/h x 24 h x 7 d x qty per cell x 1.1 / lot size); WMS trucks deliver the rest. The lot size is in config/line1.json.
-- Received at the seed time; expiry is received + shelf life. born_txn_no stays NULL (initial stock).
INSERT INTO wip.units (unit_code, unit_rank, born_at)
SELECT 'ML-' || v.material_code || '-' || CASE WHEN n < 100 THEN lpad(n::text, 2, '0') ELSE n::text END, 1, -1800000   -- lpad would cut 100 to '10'
FROM (VALUES
  ('NCM',29),('GRAPHITE',17),('CB',11),('PVDF',11),('CMC',8),('NMP',21),('AL-FOIL',10),('CU-FOIL',11),
  ('SEPARATOR',19),('TAB',13),('POUCH-FILM',15),('ELECTROLYTE',26)
) AS v(material_code, lots)
CROSS JOIN LATERAL generate_series(1, v.lots) AS n
ON CONFLICT (unit_code) DO NOTHING;

INSERT INTO wip.material_lots (unit_id, material_id, supplier_lot, received_at, expires_at)
SELECT u.unit_id, m.material_id, 'SUP-' || substr(u.unit_code, 4), -1800000, -1800000 + m.shelf_life_days * 86400
FROM wip.units u
JOIN mdm.materials m ON m.material_code = regexp_replace(u.unit_code, '^ML-(.*)-[0-9]+$', '\1')
WHERE u.unit_code LIKE 'ML-%'
ON CONFLICT (unit_id) DO NOTHING;

-- ───────────── locations (J3, J20): the counts equal the 3D draft ─────────────
-- P13 540 [계산: 14.17 trays/h x 36 h = 510 needed, + about 6 % as before (360 for 340), P2 Task 8], charge racks 12 x 28 = 336, P16 360, P21 2,880 [가정: 20일 데모 최대 2,386칸 + 약 20% 여유], rest 80, P24 360, 22 single-machine ports, 1 dock. Total 4,579.
INSERT INTO mcs.locations (location_code, location_kind, equipment_id)
SELECT 'PRE-' || lpad(g::text, 4, '0'), 'aging_position', (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = 'AGE-PRE') FROM generate_series(1, 540) g
ON CONFLICT (location_code) DO NOTHING;

INSERT INTO mcs.locations (location_code, location_kind, equipment_id)
SELECT 'RACK-' || lpad(r::text, 2, '0') || '-P' || lpad(p::text, 2, '0'), 'rack_position', e.equipment_id
FROM generate_series(1, 12) r CROSS JOIN generate_series(1, 28) p
JOIN mdm.equipment e ON e.equipment_code = 'RACK-' || lpad(r::text, 2, '0')
ON CONFLICT (location_code) DO NOTHING;

INSERT INTO mcs.locations (location_code, location_kind, equipment_id)
SELECT 'HT-' || lpad(g::text, 4, '0'), 'aging_position', (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = 'AGE-HT') FROM generate_series(1, 360) g
ON CONFLICT (location_code) DO NOTHING;

INSERT INTO mcs.locations (location_code, location_kind, equipment_id)
SELECT 'RT-' || lpad(g::text, 4, '0'), 'aging_position', (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = 'AGE-RT') FROM generate_series(1, 2880) g
ON CONFLICT (location_code) DO NOTHING;

-- The 4-hour rest after P19 is a time constraint, not a machine: 80 positions near the RT rack own no equipment [가정].
INSERT INTO mcs.locations (location_code, location_kind)
SELECT 'REST-' || lpad(g::text, 2, '0'), 'aging_position' FROM generate_series(1, 80) g
ON CONFLICT (location_code) DO NOTHING;

-- Warehouse: every slot is in the finished-goods zone until the M2 WMS splits the zones [가정].
INSERT INTO mcs.locations (location_code, location_kind, wms_zone, equipment_id)
SELECT 'WH-' || lpad(g::text, 4, '0'), 'warehouse_slot', 'finished', (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = 'WH-1') FROM generate_series(1, 360) g
ON CONFLICT (location_code) DO NOTHING;

-- One port per single machine ({code}-PORT, J20) and the shipping dock, which opens no placement (J34).
INSERT INTO mcs.locations (location_code, location_kind, equipment_id)
SELECT equipment_code || '-PORT', 'equipment_port', equipment_id FROM mdm.equipment WHERE equipment_type = 'single'
ON CONFLICT (location_code) DO NOTHING;

INSERT INTO mcs.locations (location_code, location_kind) VALUES ('DOCK-1', 'port')
ON CONFLICT (location_code) DO NOTHING;

-- ───────────── WMS (migration 0026): raw warehouse, inspection and quarantine places, line side, and the seeded lots as released stock ─────────────
-- RM-01..RM-40 raw slots (zone raw), QC-01..QC-10 inspection-wait slots (zone quality_wait), QUAR-01..QUAR-05 quarantine slots (zone quarantine), one line-side place per pole [가정: counts].
INSERT INTO mcs.locations (location_code, location_kind, wms_zone)
SELECT 'RM-' || lpad(g::text, 2, '0'), 'raw_slot', 'raw' FROM generate_series(1, 40) g
ON CONFLICT (location_code) DO NOTHING;
INSERT INTO mcs.locations (location_code, location_kind, wms_zone)
SELECT 'QC-' || lpad(g::text, 2, '0'), 'qc_slot', 'quality_wait' FROM generate_series(1, 10) g
ON CONFLICT (location_code) DO NOTHING;
INSERT INTO mcs.locations (location_code, location_kind, wms_zone)
SELECT 'QUAR-' || lpad(g::text, 2, '0'), 'quarantine_slot', 'quarantine' FROM generate_series(1, 5) g
ON CONFLICT (location_code) DO NOTHING;
INSERT INTO mcs.locations (location_code, location_kind) VALUES ('LINE-SIDE-E', 'line_side'), ('LINE-SIDE-A', 'line_side')
ON CONFLICT (location_code) DO NOTHING;

-- The seeded raw lots arrived and passed inspection before the run: one stock row each, status available, in a raw slot of its material (three slots per material by lot number),
-- with a receipt ledger row (quality) and a qc_pass ledger row (available) at the receipt time. A lot that already has a stock row is left alone, so a second run of this file
-- changes nothing and never touches stock that WMS received later. The quantity is the lot size of config/line1.json materialLots (SeedTests compares them).
DO $$
DECLARE r record; v_inv bigint;
BEGIN
  FOR r IN
    SELECT ml.unit_id, ml.material_id, ml.received_at, x.uom, v.lot_qty,
           (SELECT location_id FROM mcs.locations WHERE location_code = 'RM-' || lpad((((ml.material_id - 1) * 3 + (substring(u.unit_code from '[0-9]+$')::int - 1) % 3) % 40 + 1)::text, 2, '0')) AS slot_id,
           (SELECT location_id FROM mcs.locations WHERE location_code = 'QC-01') AS qc_id
    FROM wip.material_lots ml
    JOIN wip.units u ON u.unit_id = ml.unit_id
    JOIN mdm.materials x ON x.material_id = ml.material_id
    JOIN (VALUES ('NCM',1000),('GRAPHITE',1000),('CB',90),('PVDF',90),('CMC',50),('NMP',1050),('AL-FOIL',2000),('CU-FOIL',2000),
                 ('SEPARATOR',10000),('TAB',10000),('POUCH-FILM',2000),('ELECTROLYTE',500)) AS v(material_code, lot_qty) ON v.material_code = x.material_code
    WHERE u.unit_code LIKE 'ML-%' AND ml.received_at = -1800000
      AND NOT EXISTS (SELECT 1 FROM inv.inventory_units i WHERE i.unit_id = ml.unit_id)
    ORDER BY ml.unit_id
  LOOP
    INSERT INTO inv.inventory_units (unit_kind, unit_id, material_id, qty, uom, stock_status, location_id, opened_at)
    VALUES ('raw', r.unit_id, r.material_id, r.lot_qty, r.uom, 'quality', r.qc_id, r.received_at) RETURNING inv_unit_id INTO v_inv;
    INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, to_location_id, occurred_at)
    VALUES (v_inv, 'receipt', r.lot_qty, NULL, 'quality', r.qc_id, r.received_at);
    UPDATE inv.inventory_units SET stock_status = 'available', location_id = r.slot_id, available_since = r.received_at WHERE inv_unit_id = v_inv;
    INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, from_location_id, to_location_id, occurred_at)
    VALUES (v_inv, 'qc_pass', 0, 'quality', 'available', r.qc_id, r.slot_id, r.received_at);
  END LOOP;
END $$;

-- ───────────── trays and standing orders ─────────────
-- T-00001..T-04400: about 4,000 trays in process at the line's pace (14.17 trays/h x about 280 h) plus 10% [계산]. With pre-aging at 36 h (P2 Task 8, flow about 292 h)
-- that is about 4,138 trays, and 4,400 still leaves about 6 % [계산]. Trays hold no lot until a Track-in creates one.
INSERT INTO wip.carriers (carrier_code, carrier_kind)
SELECT 'T-' || lpad(g::text, 5, '0'), 'tray' FROM generate_series(1, 4400) g
ON CONFLICT (carrier_code) DO NOTHING;

-- Three standing shipping orders, one per virtual customer (J21). The quantity is large on purpose: it never closes during a run [가정].
INSERT INTO inv.outbound_orders (customer_id, product_id, qty_required, created_at)
SELECT c.customer_id, (SELECT product_id FROM mdm.products WHERE product_code = 'VG-80P'), 1000000, -1800000
FROM mdm.customers c
WHERE NOT EXISTS (SELECT 1 FROM inv.outbound_orders o WHERE o.customer_id = c.customer_id);
