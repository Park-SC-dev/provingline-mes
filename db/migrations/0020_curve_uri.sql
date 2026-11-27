-- ProvingLine 0020: formation charge curves are files outside PostgreSQL, linked per cell reading (P2 realism Task 5, report item 16).
-- A formation channel records a few hundred points per cell over its P15 charge (spec/cell-physics.md 6.2). The raw curve does not go into MES: FactorySim writes
-- it as a gzip CSV under FactorySim:Curves:Root at {equipment}/{seq:D6}/{pos:D2}.csv.gz (IDs only), and MES stores only its name on the P15 reading,
-- curve://{equipment}/{seq:D6}/{pos:D2} (no root in it, so the same string names the file on another host or after a restore). Off by default.
-- MES does not know whether the equipment wrote curves, so the P15 Track-out says so in its Summary slot 1, curve_count (ruling G6): the number of curve
-- files the Track-out wrote, every reading's or 0 (a write failed; a partial set is not expressed over the PLC [가정]). MES fills curve_uri on every
-- reading only when curve_count equals the readings sent; otherwise every curve_uri of the run is NULL. curve_count is stored as a record (no spec row).
-- wip.cell_results is partitioned: a nullable column without a default is added to the parent and every partition at once, without a rewrite.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

ALTER TABLE wip.cell_results ADD COLUMN curve_uri text;
COMMENT ON COLUMN wip.cell_results.curve_uri IS 'P15 충전 곡선 파일 이름. curve://설비/seq 6자리/자리 2자리 형식이고 파일은 DB 밖(FactorySim:Curves:Root 아래 gzip CSV)에 있습니다. 곡선을 쓰지 않았거나 하나라도 실패한 Track-out 은 NULL 입니다';

INSERT INTO mdm.characteristics (characteristic, uom, label_ko) VALUES
  ('curve_count', 'count', '화성 충전 곡선 파일 수(기록만)');

INSERT INTO mdm.op_characteristics (op_id, characteristic, area, slot, judged_by, rule, ng_reason) VALUES
  (15, 'curve_count', 'summary', 1, 'record', NULL, NULL);
