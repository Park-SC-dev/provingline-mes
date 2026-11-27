-- Is this database seeded before an upgrade that a re-seed cannot repair? One row, true or false. ./demo start runs it after the migrations and before the seed
-- (migrate_db) and refuses to go on when it is true (final review item 1).
-- Why: a migration that adds a judged characteristic (0012~0023: align_mean_um, ir_mohm, seal_temp_c, vis_ng_code, end_v, weld_time_ms, overhang_min_um, ...)
-- leaves its spec row to the seed, and the seed back-dates every row to the initial seed change. Run over a database that already holds readings, the new rows
-- would judge readings made against the old characteristic (INV-M7), and rows the seed cannot change (fill_g window, route wait minimums, AGE-PRE slot count) keep
-- their old values. The only clean way is ./demo reset --yes.
-- The sign: cell readings at an operation one of whose judged cell characteristics has no spec row at all. A fresh database has no readings; one seeded by this
-- checkout has every row of its scenario. The stacker-only scenario judges P08 alone, and its line makes no readings at the operations whose rows it does not seed.
-- Summary characteristics (MES-judged run values) are left out: a scenario may report a summary it does not judge (no spec row = recorded OK), and every seed
-- older than 0023 already lacks overhang_min_um, a cell characteristic of P09.
SELECT EXISTS (
  SELECT 1
  FROM mdm.op_characteristics oc
  WHERE oc.area = 'cell' AND oc.judged_by IN ('equipment','mes') AND oc.rule IS NOT NULL
    AND NOT EXISTS (SELECT 1 FROM mdm.spec_limits s WHERE s.op_id = oc.op_id AND s.characteristic = oc.characteristic)
    AND EXISTS (SELECT 1 FROM wip.cell_results r WHERE r.op_id = oc.op_id)
) AS seeded_before_upgrade;
