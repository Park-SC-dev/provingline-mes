-- ProvingLine 0011: what each operation measures, keyed by (op_id, characteristic) (P1 realism Task 3).
-- Until now an operation judged one characteristic, so spec_limits, INV-M7 and MES CellJudge found the spec row by op_id alone. A tray machine now reports a cell
-- value and four extras (PLC TrayV2, Task 2); this table names the characteristic of every cell slot, who judges it and by what rule, so that every query joins
-- on (op_id, characteristic) and an extra is stored in wip.cell_results.values_extra under its characteristic's name.
-- Static reference owned by migrations (not a versioned master row): Tasks 4~7 add their characteristics in their own files and 0015 updates the P20/P22 rows.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

CREATE TABLE mdm.op_characteristics (
  op_id          smallint NOT NULL CONSTRAINT fk_op_characteristics_operation REFERENCES mdm.operations,
  characteristic text     NOT NULL CONSTRAINT fk_op_characteristics_characteristic REFERENCES mdm.characteristics,
  area           text     NOT NULL CONSTRAINT ck_op_characteristics_area CHECK (area IN ('cell','summary','derived')),
  slot           smallint,
  judged_by      text     NOT NULL CONSTRAINT ck_op_characteristics_judged_by CHECK (judged_by IN ('equipment','mes','record')),
  rule           text     CONSTRAINT ck_op_characteristics_rule CHECK (rule IN ('limit','ocv_drop')),
  ng_reason      text     CONSTRAINT fk_op_characteristics_ng_reason REFERENCES mdm.reason_codes,
  PRIMARY KEY (op_id, characteristic),
  CONSTRAINT uq_op_characteristics_slot UNIQUE (op_id, area, slot),
  -- a cell slot is 0 (the value) to 4 (extra 4, PlcMap.MaxCellExtras), a Summary slot 1~8, a derived value (computed from stored readings) sits in no PLC word
  CONSTRAINT ck_op_characteristics_slot CHECK (CASE area WHEN 'cell' THEN coalesce(slot BETWEEN 0 AND 4, false) WHEN 'summary' THEN coalesce(slot BETWEEN 1 AND 8, false)
                                                ELSE slot IS NULL END),
  -- a recorded value has no rule and makes no NG; a judged one has a rule (a null scrap cause scraps with the generic process NG, LotProgress.ScrapReason)
  CONSTRAINT ck_op_characteristics_judged CHECK (CASE WHEN judged_by = 'record' THEN rule IS NULL AND ng_reason IS NULL ELSE rule IS NOT NULL END)
);
SELECT ops.doc('mdm.op_characteristics', '공정마다 무엇을 재는지와 누가 어떤 규칙으로 판정하는지. 측정값, 규격, INV-M7 이 (공정, 특성) 쌍으로 만나게 합니다. 공정당 측정 하나라는 옛 가정을 풉니다.',
  'MES', 'migration', 'none', NULL, 14, 14, '스키마와 같은 수명', '안 함. 소량', $c$
op_id          | 공정. 셀 측정이 있는 공정만 행이 있습니다
characteristic | 특성 이름. 보조 슬롯 값은 cell_results.values_extra 에 이 이름을 키로 저장합니다
area           | 값이 있는 곳. cell 은 셀 블록 슬롯, summary 는 트레이 Summary 칸, derived 는 PLC 에 없고 MES 가 계산하는 값
slot           | area 안의 자리. cell 은 0(값)~4(보조4), summary 는 1~8, derived 는 NULL. PlcUnits.CellSlots 와 같아야 합니다
judged_by      | 판정 주체. equipment 는 Track-in 응답의 규격으로 설비가, mes 는 Track-out 에서 MES 가, record 는 판정 없이 기록만
rule           | 판정 규칙. limit 은 규격 하한·상한, ocv_drop 은 트레이 중앙값 대비 OCV 강하. record 는 NULL
ng_reason      | 이 특성이 셀을 NG 로 만들 때의 폐기 사유(mdm.reason_codes 의 scrap). record 는 NULL
$c$);

-- The cell characteristic of each of the 13 operations that report one (PlcUnits.CellSlots, config/line1.json measure[]), on slot 0. P14, P19 and P20 are
-- record-only (J25). P22's cell value is OCV2, recorded; the equipment judges the derived drop OCV1 - OCV2 with the tray rule (OcvDropRule, 0005) until Task 7
-- moves that judgment to MES. Its spec row answers on cell slot 0 meanwhile (CellJudge.LimitsAsync), in the scale of ocv2_v.
INSERT INTO mdm.op_characteristics (op_id, characteristic, area, slot, judged_by, rule, ng_reason) VALUES
  (8,  'stack_error_um', 'cell',    0,    'equipment', 'limit',    'STK_MISALIGN'),
  (9,  'hipot_leak_ma',  'cell',    0,    'equipment', 'limit',    'HIPOT_FAIL'),
  (10, 'weld_mohm',      'cell',    0,    'equipment', 'limit',    'WELD_R_HIGH'),
  (11, 'seal_score',     'cell',    0,    'equipment', 'limit',    'SEAL_LEAK'),
  (12, 'fill_g',         'cell',    0,    'equipment', 'limit',    'FILL_QTY'),
  (14, 'charge_ah',      'cell',    0,    'record',    NULL,       NULL),
  (15, 'charge_ah',      'cell',    0,    'equipment', 'limit',    'FORM_V_FAULT'),
  (17, 'weight_loss_g',  'cell',    0,    'equipment', 'limit',    'DEGAS_SEAL'),
  (18, 'discharge_ah',   'cell',    0,    'equipment', 'limit',    'CAP_LOW'),
  (19, 'soc_ah',         'cell',    0,    'record',    NULL,       NULL),
  (20, 'ocv1_v',         'cell',    0,    'record',    NULL,       NULL),
  (22, 'ocv2_v',         'cell',    0,    'record',    NULL,       NULL),
  (22, 'ocv_drop_v',     'derived', NULL, 'equipment', 'ocv_drop', 'OCV_NG'),
  (23, 'final_score',    'cell',    0,    'equipment', 'limit',    'FINAL_VIS');

-- INV-M7: stored OK cells that the spec row valid at their measurement makes NG, now per judged characteristic. Slot 0 is value_num, an extra slot is
-- values_extra under the characteristic's name; an OK cell with no value on a judged slot is a violation too (nothing shows it was in spec).
-- rule ocv_drop (P22) is the arithmetic of 0005: OCV1 = the unit's latest P20 value_num, drop = OCV1 - the P22 value_num, the lower median (percentile_disc(0.5))
-- of the run, and the fixed 5.4 mV below 12 judged cells.
UPDATE ops.invariant_checks SET check_sql = $$WITH j AS (SELECT r.run_id, r.unit_id, r.result, r.value_num, s.characteristic, s.lsl, s.usl, oc.rule, CASE WHEN oc.area = 'cell' AND oc.slot = 0 THEN r.value_num WHEN oc.area = 'cell' THEN (r.values_extra ->> oc.characteristic)::float8 END AS v FROM wip.cell_results r JOIN mdm.op_characteristics oc ON oc.op_id = r.op_id AND oc.judged_by IN ('equipment','mes') AND oc.rule IS NOT NULL JOIN mdm.spec_limits s ON s.op_id = r.op_id AND s.characteristic = oc.characteristic AND s.valid @> r.measured_at::bigint), d AS (SELECT j.run_id, j.unit_id, j.result, j.usl, o.value_num - j.value_num AS drop_v FROM j CROSS JOIN LATERAL (SELECT c.value_num FROM wip.cell_results c WHERE c.unit_id = j.unit_id AND c.op_id = 20 AND c.value_num IS NOT NULL ORDER BY c.measured_at DESC, c.run_id DESC LIMIT 1) o WHERE j.rule = 'ocv_drop'), m AS (SELECT run_id, count(*) AS n, percentile_disc(0.5) WITHIN GROUP (ORDER BY drop_v) AS med FROM d GROUP BY run_id) SELECT j.run_id, j.unit_id FROM j WHERE j.rule = 'limit' AND j.result = 'OK' AND (j.v IS NULL OR j.v < j.lsl OR j.v > j.usl) UNION ALL SELECT d.run_id, d.unit_id FROM d JOIN m USING (run_id) WHERE d.result = 'OK' AND CASE WHEN m.n < 12 THEN d.drop_v > 0.0054::float8 ELSE d.drop_v - m.med > d.usl END$$
WHERE invariant_id = 'INV-M7';

SELECT ops.apply_catalog_grants();
