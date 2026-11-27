-- ProvingLine 0023: the stack's smallest overhang at P09, the dry room's dew point at P08 and the aging temperatures at P13, P16 and P21 (P2 realism Task 8,
-- report items 14 and 17).
-- Overhang: no separate X-ray or CT operation is added. The P09 Hi-pot station is taken as a combined machine with an X-ray head [가정] (a real line has a separate
-- inspection step [V Nikon, Zeiss]); adding an operation between P08 and P09 would break route step number = operation number and the order check INV-R6.
--   P09 3 overhang_min_um (um, HIPOT x10)  judged by the equipment from below, OVERHANG_LOW (seed lsl 100 um [V 최소 오버행 100 µm 권고 — IEEE 1725 원문 미확인]):
--                                          500 - |delta| - 20 x max of four corner normals [E]; inside the +-250 um alignment limit about 0 NG [계산]
-- Summaries (rows since 0016, recorded until now), now judged by MES; a NG places a quality Hold on the run's lot (0016; P08 and the aging ops are no group operation,
-- so only that tray lot), with these Hold reasons (ruling G1: category 'hold'):
--   P08 dew_point_c  at most -40 degC  DRYROOM_DEW [P 드라이룸 -40 °C 이하]; the value is -45 + 0.8 z per factory hour (spec 6.5 simplified [가정]); alarm -35 degC is documentation only [가정]
--   P16 temp_avg_c   58~62 degC        AGING_TEMP  [가정]; the chamber is 60 + N(0, 0.5) [spec 6.5 가정; V LGES 60–70 °C]
-- P13 and P21 temperatures, the minima, maxima and stays stay recorded (P21's average is the tray's rack temperature its OCV drop is made with [추정]).
-- Spec rows and the route's P14 window (ruling G15, carry note N7, as 0012~0021): this file inserts no spec row and does not change mdm.route_steps. A database seeded
-- before this file stores the overhang, dew point and P16 temperature unjudged (no spec row: P09 then also judges no overhang) and keeps the P14 minimum wait of
-- 86,400 s; db/seed/line1.sql has the new rows and the 129,600 s (36 h) pre-aging minimum.
-- Seeding such a database again does not repair it (the seed back-dates the new rows over readings made against the old ones, INV-M7, and cannot change
-- rows it already has): ./demo start refuses it (db/checks/seeded-before-upgrade.sql) and ./demo reset --yes rebuilds it.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

INSERT INTO mdm.characteristics (characteristic, uom, label_ko) VALUES
  ('overhang_min_um', 'um', '스택 최소 오버행(코너 4개 중 최소, X선, 하한 판정)');

INSERT INTO mdm.reason_codes (reason_code, category, label_ko, needs_approval) VALUES
  ('OVERHANG_LOW', 'scrap', '스택 오버행 하한 미달', false),
  ('DRYROOM_DEW',  'hold',  '드라이룸 이슬점 상한 초과', false),
  ('AGING_TEMP',   'hold',  '고온 에이징 챔버 온도 규격 밖', false);

INSERT INTO mdm.op_characteristics (op_id, characteristic, area, slot, judged_by, rule, ng_reason) VALUES
  (9, 'overhang_min_um', 'cell', 3, 'equipment', 'limit', 'OVERHANG_LOW');

UPDATE mdm.op_characteristics SET judged_by = 'mes', rule = 'limit', ng_reason = x.reason
FROM (VALUES (8, 'dew_point_c', 'DRYROOM_DEW'), (16, 'temp_avg_c', 'AGING_TEMP')) AS x(op_id, characteristic, reason)
WHERE op_characteristics.op_id = x.op_id AND op_characteristics.characteristic = x.characteristic AND op_characteristics.area = 'summary';

SELECT ops.apply_catalog_grants();
