-- ProvingLine 0002: 표 목록(ops.table_catalog), 권한 생성, 기준정보 15표와 금형 대장. spikes/db/schema.sql 에서 옮겼습니다(M1 Task 1).
-- 옮기면서 바꾼 것은 둘뿐입니다: (1) 모든 CHECK, UNIQUE, FK, EXCLUDE 에 이름을 붙였습니다(린트 L8, 판단 J31).
-- (2) eqp.tools 의 stroke_limit, ck_tools_limit, ck_tools_within_limit 를 뺐습니다(S11): 타수 한도는 관리계획 연결의 tool_strokes 규격 usl 입니다.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

-- 새 스키마. 표는 0003부터 들어옵니다. 린트(SchemaLint.ProductSchemas)가 처음부터 이 스키마를 봅니다.
CREATE SCHEMA mcs;
CREATE SCHEMA inv;
CREATE SCHEMA ui;
COMMENT ON SCHEMA mcs IS '물류. 물리 위치와 운반 작업.';
COMMENT ON SCHEMA inv IS '재고. 출하와 출하 항목(할당과 대사는 M2).';
COMMENT ON SCHEMA ui  IS '관리자 화면과 진단용 뷰와 함수. 저장 데이터 없음.';

-- 구간 겹침 EXCLUDE 가 smallint, text, bigint 의 같음(=)을 gist 로 비교하는 데 씁니다.
CREATE EXTENSION btree_gist WITH SCHEMA ops;

-- ───────────── 표 목록 ─────────────
CREATE TABLE ops.table_catalog (
  table_name     text PRIMARY KEY,
  owner_module   text   NOT NULL,
  writers        text   NOT NULL,
  write_mode     text   NOT NULL CONSTRAINT ck_table_catalog_mode CHECK (write_mode IN ('none','append','update')),
  update_columns text,
  rows_demo      bigint NOT NULL,
  rows_1m        bigint NOT NULL,
  retention      text   NOT NULL,
  partitioning   text   NOT NULL
);

-- 표마다 호출합니다. 표 COMMENT + 칸 COMMENT + 표 메타. 쓰기 권한은 이 메타에서 생성됩니다(ops.apply_catalog_grants).
CREATE FUNCTION ops.doc(p_table text, p_why text, p_owner text, p_writers text, p_mode text, p_update text,
                        p_demo bigint, p_1m bigint, p_retention text, p_partition text, p_cols text)
RETURNS void LANGUAGE plpgsql AS $$
DECLARE v_line text;
BEGIN
  EXECUTE format('COMMENT ON TABLE %s IS %L', p_table, p_why);
  INSERT INTO ops.table_catalog VALUES (p_table, p_owner, p_writers, p_mode, p_update, p_demo, p_1m, p_retention, p_partition);
  FOR v_line IN SELECT l FROM regexp_split_to_table(p_cols, E'\n') l WHERE btrim(l) <> '' LOOP
    EXECUTE format('COMMENT ON COLUMN %s.%I IS %L', p_table,
                   btrim(split_part(v_line, '|', 1)), btrim(substr(v_line, strpos(v_line, '|') + 1)));
  END LOOP;
END $$;
COMMENT ON FUNCTION ops.doc IS '표와 칸 설명, 표 메타를 한 번에 등록합니다. 없는 칸을 적으면 실패해 오타를 잡습니다.';

SELECT ops.doc('ops.table_catalog', '표마다 소유 모듈, 쓰는 주체, 행 수, 보존, 파티션을 둡니다. GRANT와 문서가 이 표에서 나와 서로 어긋나지 않습니다.',
  'OPS', 'migration', 'none', NULL, 105, 105, '스키마와 같은 수명', '안 함. 소량', $c$
table_name     | 스키마 포함 표 이름. COMMENT 검사와 린트 L3가 대조하는 키
owner_module   | 이 표의 뜻을 정하고 바꿀 책임이 있는 모듈. 장애 때 누구에게 물을지 정합니다
writers        | 쓰기 권한을 받는 역할 약칭(쉼표 목록). 이 값에서 GRANT가 생성됩니다. migration 은 앱이 쓰지 않는다는 뜻입니다
write_mode     | none, append, update. 추가 전용 표에 UPDATE가 나가지 않게 합니다
update_columns | update 모드에서 고쳐도 되는 칸 목록. 칸 단위 GRANT로 바뀌어 키 칸 변경을 막습니다
rows_demo      | 시연 데이터 예상 행 수. ops.table_catalog 자신의 105는 전체 설계 기준 예상이고 M1 실제는 51표입니다
rows_1m        | 합성 100만 셀 기준 예상 행 수. 실제 행 수와 대조합니다
retention      | 보존 기간과 삭제 방식. 정리 작업의 근거입니다
partitioning   | 파티션 여부와 이유. 안 한다는 판단도 근거를 남깁니다
$c$);

-- M0 표 10개의 카탈로그 행. 값은 0001 의 GRANT 와 같습니다(표 COMMENT 는 0001 에서 이미 달렸으므로 ops.doc 대신 직접 넣습니다).
INSERT INTO ops.table_catalog (table_name, owner_module, writers, write_mode, update_columns, rows_demo, rows_1m, retention, partitioning) VALUES
  ('mdm.equipment',           'MES',   'migration',   'none',   NULL, 60, 60, '영구', '안 함. 소량'),
  ('eqp.equipment_states',    'EQP',   'mes',         'update', 'status,comm_status,control_mode,since_at,last_seq', 60, 60, '현재값만', '안 함. 설비 수만큼'),
  ('mdm.route_steps',         'MES',   'migration',   'none',   NULL, 50, 50, '영구', '안 함. 소량'),
  ('mdm.state_transitions',   'MES',   'migration',   'none',   NULL, 60, 60, '스키마와 같은 수명', '안 함. 소량'),
  ('audit.txn_log',           'AUDIT', 'mes,wms,mcs', 'append', NULL, 330000, 2100000, '데모 전체 보존. 실공장 가정 10년, 아카이브는 별도 설계', '안 함. txn_id 전역 유일이 파티션 키 없이 필요합니다'),
  ('wip.lots',                'MES',   'mes',         'update', 'step_no,status,qty,closed_at', 9000, 47000, '데모 전체 보존', '안 함. 수만 행, 열린 lot은 부분 인덱스로 찾습니다'),
  ('wip.step_results',        'MES',   'mes',         'update', 'run_state,started_at,track_out_at,qty_good,qty_ng,qty_abort,start_txn_no,out_txn_no', 112000, 672000, '데모 전체 보존', '안 함. 67만 행이고 F1 인덱스로 충분합니다'),
  ('qual.hold_release_roles', 'QUAL',  'migration',   'none',   NULL, 6, 6, '영구', '안 함. 소량'),
  ('qual.holds',              'QUAL',  'mes',         'update', 'status,released_by,released_role,released_at,released_txn_no', 30, 150, '데모 전체 보존', '안 함. 소량'),
  ('ops.schema_migrations',   'OPS',   'migration',   'none',   NULL, 30, 30, '영구', '안 함. 소량');

-- 권한을 카탈로그에서 생성합니다. 여러 번 불러도 같은 결과입니다(먼저 앱의 쓰기 권한을 거둔 뒤 카탈로그대로 다시 줍니다). 새 표를 더하는 마이그레이션이 끝에서 부릅니다.
-- M1 은 모든 writers 를 vgf_app 하나에 풉니다(J27). 모듈 역할은 M2 WMS 와 함께 들어옵니다. DELETE 와 TRUNCATE 는 누구에게도 주지 않습니다.
CREATE FUNCTION ops.apply_catalog_grants() RETURNS void LANGUAGE plpgsql AS $$
DECLARE s text; c record; w text; v_cols text; v_col text;
BEGIN
  FOREACH s IN ARRAY ARRAY['ops','mdm','wip','qual','eqp','audit','mcs','inv','ui'] LOOP
    EXECUTE format('GRANT USAGE ON SCHEMA %I TO vgf_app, vgf_readonly', s);
    EXECUTE format('GRANT SELECT ON ALL TABLES IN SCHEMA %I TO vgf_app, vgf_readonly', s);
  END LOOP;
  FOR c IN SELECT * FROM ops.table_catalog ORDER BY table_name LOOP
    IF to_regclass(c.table_name) IS NULL THEN
      RAISE EXCEPTION '카탈로그 행 %에 해당하는 표가 없습니다', c.table_name;
    END IF;
    EXECUTE format('REVOKE INSERT, UPDATE ON %s FROM vgf_app', c.table_name);
    IF c.write_mode = 'none' OR c.writers = 'migration' THEN CONTINUE; END IF;
    FOREACH w IN ARRAY string_to_array(c.writers, ',') LOOP
      IF w NOT IN ('mes','wms','mcs','ops') THEN
        RAISE EXCEPTION '표 %의 알 수 없는 writer % (M1 에서 허용: mes, wms, mcs, ops, migration)', c.table_name, w;
      END IF;
    END LOOP;
    EXECUTE format('GRANT INSERT ON %s TO vgf_app', c.table_name);
    IF c.write_mode = 'update' THEN
      IF c.update_columns IS NULL THEN RAISE EXCEPTION '표 %는 update 모드인데 update_columns 가 비었습니다', c.table_name; END IF;
      SELECT string_agg(quote_ident(btrim(x)), ', ') INTO v_cols FROM unnest(string_to_array(c.update_columns, ',')) x;
      EXECUTE format('GRANT UPDATE (%s) ON %s TO vgf_app', v_cols, c.table_name);
    END IF;
    FOR v_col IN SELECT a.attname FROM pg_attribute a WHERE a.attrelid = to_regclass(c.table_name) AND a.attidentity <> '' AND NOT a.attisdropped LOOP
      EXECUTE format('GRANT USAGE ON SEQUENCE %s TO vgf_app', pg_get_serial_sequence(c.table_name, v_col));
    END LOOP;
  END LOOP;
END $$;
COMMENT ON FUNCTION ops.apply_catalog_grants IS 'ops.table_catalog 의 writers, write_mode, update_columns 에서 vgf_app 의 쓰기 권한을 다시 만듭니다. 문서와 권한이 한 원본에서 나와 어긋나지 않습니다.';

-- ───────────── 상태 전이 추가 ─────────────
INSERT INTO mdm.state_transitions VALUES
  ('master_change','*','draft','요청 작성'),('master_change','draft','submitted','승인 요청'),
  ('master_change','submitted','approved','승인'),('master_change','submitted','rejected','반려'),
  ('tool','*','stock','금형 등록'),('tool','stock','mounted','장착'),('tool','mounted','stock','탈착'),
  ('tool','mounted','retired','폐기'),('tool','stock','retired','폐기'),
  ('transport_job','*','queued','요청'),('transport_job','queued','assigned','배정'),('transport_job','assigned','moving','집기'),('transport_job','moving','done','내려놓기'),
  ('transport_job','queued','cancelled','취소'),('transport_job','assigned','cancelled','취소'),('transport_job','moving','failed','고장'),('transport_job','failed','queued','재배정');

-- ───────────── mdm: 기준정보 ─────────────
CREATE TABLE mdm.reason_codes (
  reason_code    text PRIMARY KEY,
  category       text NOT NULL CONSTRAINT ck_reason_codes_category CHECK (category IN ('hold','release','scrap','abort','reversal','ng','master','other')),
  label_ko       text NOT NULL,
  needs_approval boolean NOT NULL DEFAULT false
);
SELECT ops.doc('mdm.reason_codes', '거래 사유 코드. 자유 입력을 막아 사유별 집계와 해제 권한 규칙이 가능해집니다.',
  'MES', 'migration', 'none', NULL, 40, 40, '스키마와 같은 수명', '안 함. 소량', $c$
reason_code    | 거래와 Hold에 저장되는 코드. 예 REC-QUAR
category       | 사유 묶음. 거래 종류에 맞는 코드만 화면에 보입니다
label_ko       | 작업자가 고를 때 보는 이름
needs_approval | 승인 없이 쓰면 안 되는 사유 표시. 폐기처럼 위험한 사유에 켭니다
$c$);

CREATE TABLE mdm.unit_kinds (
  unit_rank smallint PRIMARY KEY CONSTRAINT ck_unit_kinds_rank CHECK (unit_rank BETWEEN 1 AND 9),
  unit_kind text NOT NULL CONSTRAINT uq_unit_kinds_kind UNIQUE,
  uom       text NOT NULL
);
SELECT ops.doc('mdm.unit_kinds', '계보에 들어가는 물건 종류와 공정 순서 등급. 등급이 계보 비순환 증명의 근거입니다. 트레이는 여기 없습니다.',
  'MES', 'migration', 'none', NULL, 7, 7, '스키마와 같은 수명', '안 함. 7행', $c$
unit_rank | 공정 앞쪽일수록 작은 번호. 간선은 이 값이 커지는 방향으로만 갑니다
unit_kind | 사람이 읽는 종류 이름. material_lot부터 cell까지
uom       | 수량 단위. kg, m, 장, 개가 섞이지 않게 종류별로 고정합니다
$c$);

CREATE TABLE mdm.edge_rules (
  parent_rank smallint NOT NULL CONSTRAINT fk_edge_rules_parent REFERENCES mdm.unit_kinds,
  child_rank  smallint NOT NULL CONSTRAINT fk_edge_rules_child REFERENCES mdm.unit_kinds,
  PRIMARY KEY (parent_rank, child_rank),
  CONSTRAINT ck_edge_rules_forward CHECK (parent_rank < child_rank)
);
SELECT ops.doc('mdm.edge_rules', '허용 계보 문법. process-units 3장의 경로만 등록합니다. 코일이 셀로 바로 가는 잘못된 간선을 FK로 막습니다.',
  'MES', 'migration', 'none', NULL, 9, 9, '스키마와 같은 수명', '안 함. 9행', $c$
parent_rank | 부모 종류. CHECK로 항상 자식보다 앞 공정입니다
child_rank  | 자식 종류. material_edges가 복합 FK로 이 표를 참조합니다
$c$);

CREATE TABLE mdm.master_change_requests (
  change_request_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  object_type  text NOT NULL,
  object_ref   text NOT NULL,
  requested_by text NOT NULL,
  requested_at ops.factory_ts NOT NULL,
  impact_json  jsonb NOT NULL DEFAULT '{}',
  approved_by  text,
  approved_at  ops.factory_ts,
  effective_at ops.factory_ts,
  status       text NOT NULL DEFAULT 'draft'
               CONSTRAINT ck_mcr_status CHECK (status IN ('draft','submitted','approved','rejected')),
  CONSTRAINT ck_mcr_approved_fields CHECK ((status = 'approved') = (approved_by IS NOT NULL AND approved_at IS NOT NULL AND effective_at IS NOT NULL)),
  CONSTRAINT ck_mcr_four_eyes  CHECK (approved_by <> requested_by),
  CONSTRAINT ck_mcr_no_backdate CHECK (effective_at >= approved_at)
);
SELECT ops.doc('mdm.master_change_requests', '기준정보 변경 요청과 승인. F1 유출 원인을 막는 재발 방지 장치이고, 소급 시행을 막아 과거 판정을 재현할 수 있게 합니다.',
  'MES', 'mes', 'update', 'approved_by,approved_at,effective_at,status,impact_json', 200, 200, '영구. 기준정보 이력의 근거', '안 함. 소량', $c$
change_request_id | 변경 건 번호. 버전 행이 이 값을 참조해 누가 승인했는지 찾습니다
object_type       | 바꾸는 기준정보 종류. 영향 검사 규칙을 고르는 값입니다
object_ref        | 바꾸는 대상의 코드. 예 DIE-C2-B
requested_by      | 요청자. 승인자와 같으면 CHECK로 막습니다
requested_at      | 요청 공장 시각. 대기 시간 계산에 씁니다
impact_json       | 영향 설비 목록과 누락 검사 결과. 형태가 변경 종류마다 달라 jsonb입니다
approved_by       | 승인자. 승인 상태와 함께만 값이 있습니다
approved_at       | 승인 공장 시각. 시행일이 이보다 앞서면 CHECK로 막습니다
effective_at      | 시행 공장 시각. 버전 행의 valid_from과 같아야 합니다
status            | 요청 상태. approved만 버전 행을 만들 수 있습니다
$c$);
CREATE TRIGGER tg_mcr_status BEFORE INSERT OR UPDATE ON mdm.master_change_requests FOR EACH ROW EXECUTE FUNCTION ops.guard_status('master_change', 'status');

CREATE TABLE mdm.products (
  product_id   smallint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  product_code text NOT NULL CONSTRAINT uq_products_code UNIQUE,
  name_ko      text NOT NULL,
  capacity_ah  numeric(6,2) NOT NULL CONSTRAINT ck_products_capacity CHECK (capacity_ah > 0),
  voltage_v    numeric(4,2) NOT NULL CONSTRAINT ck_products_voltage CHECK (voltage_v > 0)
);
SELECT ops.doc('mdm.products', '제품 대장. 라우트, BOM, lot이 어떤 제품인지 정합니다.',
  'MES', 'migration', 'none', NULL, 1, 1, '영구', '안 함. 소량', $c$
product_id   | 내부 키. lot과 BOM이 가리킵니다
product_code | 화면과 작업 지시 파일에 쓰는 코드
name_ko      | 화면에 보이는 한국어 이름. 코드만 보여 주지 않으려고 둡니다
capacity_ah  | 공칭 용량. 용량 판정 기준이 제품마다 달라서 둡니다
voltage_v    | 공칭 전압. Wh 계산에 씁니다
$c$);

-- P24 는 equipment_type 이 logistics 이지만 창고 위치에 머무는 장시간 공정이라 설비 대장에서는 long 유형의 WH-1 이 맡습니다. 두 칸 사이에 제약은 없습니다.
CREATE TABLE mdm.operations (
  op_id          smallint PRIMARY KEY,
  op_code        text NOT NULL CONSTRAINT uq_operations_code UNIQUE,
  name_ko        text NOT NULL,
  equipment_type text NOT NULL CONSTRAINT ck_operations_equipment_type CHECK (equipment_type IN ('roll','batch','single','long','logistics')),
  process_unit   text NOT NULL CONSTRAINT ck_operations_process_unit CHECK (process_unit IN ('batch','roll','coil','tray','shipment'))
);
SELECT ops.doc('mdm.operations', '공정 25개. process-units 2장과 1:1입니다.',
  'MES', 'migration', 'none', NULL, 25, 25, '영구', '안 함. 25행', $c$
op_id          | P 번호의 숫자. P07이면 7. 코드와 번호가 어긋나지 않게 자동 번호를 쓰지 않습니다
op_code        | 전문과 화면에 쓰는 코드. 예 P07
name_ko        | 화면에 보이는 한국어 이름. 코드만 보여 주지 않으려고 둡니다
equipment_type | 5유형. 다운 정책과 시나리오를 고릅니다
process_unit   | Track-in 대상 단위. 메시지 검증에 씁니다
$c$);

CREATE TABLE mdm.equipment_capabilities (
  equipment_id smallint NOT NULL CONSTRAINT fk_equipment_capabilities_equipment REFERENCES mdm.equipment,
  op_id        smallint NOT NULL CONSTRAINT fk_equipment_capabilities_operation REFERENCES mdm.operations,
  valid_from   ops.factory_ts NOT NULL,
  valid_to     ops.factory_ts,
  valid        int8range GENERATED ALWAYS AS (int8range(valid_from, valid_to, '[)')) STORED,
  change_request_id        bigint NOT NULL CONSTRAINT fk_equipment_capabilities_change_request REFERENCES mdm.master_change_requests,
  closed_change_request_id bigint CONSTRAINT fk_equipment_capabilities_closed_change_request REFERENCES mdm.master_change_requests,
  PRIMARY KEY (equipment_id, op_id, valid_from),
  CONSTRAINT ck_equipment_capabilities_range CHECK (valid_to IS NULL OR valid_to > valid_from),
  CONSTRAINT ex_equipment_capabilities_no_overlap EXCLUDE USING gist (equipment_id WITH =, op_id WITH =, valid WITH &&)
);
SELECT ops.doc('mdm.equipment_capabilities', '설비 자격. 어떤 설비가 언제부터 어떤 공정을 할 수 있는지. Track-in 설비 자격 조건과 누락 검사의 입력입니다.',
  'MES', 'mes', 'update', 'valid_to,closed_change_request_id', 70, 70, '영구. 과거 판정 재현에 필요', '안 함. 소량', $c$
equipment_id             | 자격을 가진 설비. Track-in이 이 설비로 찾습니다
op_id                    | 수행 가능한 공정. 누락 검사가 공정에서 설비로 펼칠 때 씁니다
valid_from               | 시행 공장 시각. 변경 요청의 effective_at과 같아야 합니다
valid_to                 | 종료 공장 시각. NULL이면 현재 유효
valid                    | 겹침 검사와 시점 조회용 범위. 두 값에서 자동 계산해 어긋나지 않습니다
change_request_id        | 이 버전을 만든 승인 건. 누가 왜 바꿨는지 찾는 근거입니다
closed_change_request_id | 이 버전을 닫은 승인 건. 닫기도 승인 없이 못 하게 합니다
$c$);

CREATE TABLE mdm.materials (
  material_id     smallint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  material_code   text NOT NULL CONSTRAINT uq_materials_code UNIQUE,
  material_kind   text NOT NULL,
  shelf_life_days integer CONSTRAINT ck_materials_shelf CHECK (shelf_life_days > 0),
  uom             text NOT NULL
);
SELECT ops.doc('mdm.materials', '자재 대장. BOM과 입고 lot이 참조합니다.',
  'MES', 'migration', 'none', NULL, 12, 12, '영구', '안 함. 소량', $c$
material_id     | 내부 키. BOM과 입고 lot이 가리킵니다
material_code   | 자재 코드. 공급사 문서와 BOM을 잇는 외부 값입니다
material_kind   | 활물질, 분리막처럼 BOM 자재 일치 검사가 쓰는 구분
shelf_life_days | 유효 기간. FEFO와 만료 자재 투입 금지에 씁니다
uom             | 단위. 숫자만 보고 kg과 m를 혼동하지 않게 합니다
$c$);

CREATE TABLE mdm.boms (
  product_id  smallint NOT NULL CONSTRAINT fk_boms_product REFERENCES mdm.products,
  op_id       smallint NOT NULL CONSTRAINT fk_boms_operation REFERENCES mdm.operations,
  material_id smallint NOT NULL CONSTRAINT fk_boms_material REFERENCES mdm.materials,
  qty_per     numeric(12,4) NOT NULL CONSTRAINT ck_boms_qty CHECK (qty_per > 0),
  valid_from  ops.factory_ts NOT NULL,
  valid_to    ops.factory_ts,
  valid       int8range GENERATED ALWAYS AS (int8range(valid_from, valid_to, '[)')) STORED,
  change_request_id        bigint NOT NULL CONSTRAINT fk_boms_change_request REFERENCES mdm.master_change_requests,
  closed_change_request_id bigint CONSTRAINT fk_boms_closed_change_request REFERENCES mdm.master_change_requests,
  PRIMARY KEY (product_id, op_id, material_id, valid_from),
  CONSTRAINT ck_boms_range CHECK (valid_to IS NULL OR valid_to > valid_from),
  CONSTRAINT ex_boms_no_overlap EXCLUDE USING gist (product_id WITH =, op_id WITH =, material_id WITH =, valid WITH &&)
);
SELECT ops.doc('mdm.boms', '공정별 투입 자재. Track-in의 BOM 자재 일치 조건이 여기서 나옵니다.',
  'MES', 'mes', 'update', 'valid_to,closed_change_request_id', 15, 15, '영구', '안 함. 소량', $c$
product_id               | 대상 제품. 제품마다 자재가 다릅니다
op_id                    | 자재를 넣는 공정. Track-in이 공정별 필요 자재를 찾습니다
material_id              | 넣어야 하는 자재. 투입 lot의 자재와 대조합니다
qty_per                  | 단위당 사용량. 소비 수량 검증에 씁니다
valid_from               | 이 시각부터 유효합니다. 변경 건 시행일과 같아야 하고 시점 조회의 아래 경계입니다
valid_to                 | 이 시각에 효력이 끝납니다. NULL이면 현재 버전이고 닫기에도 승인 건이 필요합니다
valid                    | 겹침 검사와 시점 조회용 범위
change_request_id        | 이 버전을 만든 승인 건. 누가 왜 바꿨는지 찾는 근거입니다
closed_change_request_id | 이 버전을 닫은 승인 건. 닫기도 승인 없이 못 하게 합니다
$c$);

CREATE TABLE mdm.recipes (
  recipe_id   integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  recipe_code text NOT NULL,
  version     integer NOT NULL,
  op_id       smallint NOT NULL CONSTRAINT fk_recipes_operation REFERENCES mdm.operations,
  valid_from  ops.factory_ts NOT NULL,
  valid_to    ops.factory_ts,
  valid       int8range GENERATED ALWAYS AS (int8range(valid_from, valid_to, '[)')) STORED,
  change_request_id        bigint NOT NULL CONSTRAINT fk_recipes_change_request REFERENCES mdm.master_change_requests,
  closed_change_request_id bigint CONSTRAINT fk_recipes_closed_change_request REFERENCES mdm.master_change_requests,
  CONSTRAINT uq_recipes_code_version UNIQUE (recipe_code, version),
  CONSTRAINT ck_recipes_range CHECK (valid_to IS NULL OR valid_to > valid_from),
  CONSTRAINT ex_recipes_no_overlap EXCLUDE USING gist (recipe_code WITH =, valid WITH &&)
);
SELECT ops.doc('mdm.recipes', '레시피 버전. 허가 응답에 레시피 번호를 담고, 실적이 어떤 버전으로 돌았는지 남깁니다.',
  'MES', 'mes', 'update', 'valid_to,closed_change_request_id', 30, 30, '영구', '안 함. 소량', $c$
recipe_id                | 버전 하나의 키. 실적 행이 가집니다
recipe_code              | 버전을 넘어 같은 레시피를 묶는 코드
version                  | 변경 때 올라가는 번호. 메시지의 recipe_version과 대조합니다
op_id                    | 대상 공정. Track-in이 공정의 유효 레시피를 찾습니다
valid_from               | 이 시각부터 유효합니다. 변경 건 시행일과 같아야 하고 시점 조회의 아래 경계입니다
valid_to                 | 이 시각에 효력이 끝납니다. NULL이면 현재 버전이고 닫기에도 승인 건이 필요합니다
valid                    | 같은 레시피의 유효 버전을 하나로 강제합니다
change_request_id        | 이 버전을 만든 승인 건. 누가 왜 바꿨는지 찾는 근거입니다
closed_change_request_id | 이 버전을 닫은 승인 건. 닫기도 승인 없이 못 하게 합니다
$c$);

CREATE TABLE mdm.characteristics (
  characteristic text PRIMARY KEY,
  uom            text NOT NULL,
  label_ko       text NOT NULL
);
SELECT ops.doc('mdm.characteristics', '측정 항목 대장. 규격, 표본 계획, 측정값이 같은 이름을 쓰게 FK로 묶습니다. burr_um 오타가 조용한 표본 누락이 되는 일을 막습니다.',
  'MES', 'migration', 'none', NULL, 25, 25, '영구', '안 함. 소량', $c$
characteristic | 측정 항목 코드. 예 burr_um
uom            | 측정 단위. 규격값 해석이 단위에 달려 있습니다
label_ko       | 화면에 보이는 한국어 이름. 코드만 보여 주지 않으려고 둡니다
$c$);

CREATE TABLE mdm.spec_limits (
  spec_limit_id  integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  op_id          smallint NOT NULL CONSTRAINT fk_spec_limits_operation REFERENCES mdm.operations,
  characteristic text NOT NULL CONSTRAINT fk_spec_limits_characteristic REFERENCES mdm.characteristics,
  lsl            double precision,
  usl            double precision,
  valid_from     ops.factory_ts NOT NULL,
  valid_to       ops.factory_ts,
  valid          int8range GENERATED ALWAYS AS (int8range(valid_from, valid_to, '[)')) STORED,
  change_request_id        bigint NOT NULL CONSTRAINT fk_spec_limits_change_request REFERENCES mdm.master_change_requests,
  closed_change_request_id bigint CONSTRAINT fk_spec_limits_closed_change_request REFERENCES mdm.master_change_requests,
  CONSTRAINT ck_spec_limits_bound CHECK (num_nonnulls(lsl, usl) >= 1 AND (lsl IS NULL OR usl IS NULL OR lsl < usl)),
  CONSTRAINT ck_spec_limits_range CHECK (valid_to IS NULL OR valid_to > valid_from),
  CONSTRAINT ex_spec_limits_no_overlap EXCLUDE USING gist (op_id WITH =, characteristic WITH =, valid WITH &&)
);
CREATE INDEX ix_spec_limits_lookup ON mdm.spec_limits (op_id, characteristic, valid_from);
SELECT ops.doc('mdm.spec_limits', '공정별 규격 버전. 시점 조회로 판정 당시 규격을 재현합니다. 겹침은 EXCLUDE가 막습니다.',
  'MES', 'mes', 'update', 'valid_to,closed_change_request_id', 40, 40, '영구. 재판정 근거', '안 함. 소량', $c$
spec_limit_id            | 버전 행 키. 재판정 결과가 어떤 규격인지 가리킵니다
op_id                    | 측정 공정. 같은 항목도 공정마다 규격이 다를 수 있습니다
characteristic           | 측정 항목. 측정값과 규격을 잇는 키입니다
lsl                      | 하한. 상한만 있는 항목은 NULL
usl                      | 상한. burr 8µm가 여기 있습니다. 금형 타수 한도도 tool_strokes 항목의 이 칸입니다(S11)
valid_from               | 이 시각부터 유효합니다. 변경 건 시행일과 같아야 하고 시점 조회의 아래 경계입니다
valid_to                 | 이 시각에 효력이 끝납니다. NULL이면 현재 버전이고 닫기에도 승인 건이 필요합니다
valid                    | 겹침 검사와 시점 조회용 범위
change_request_id        | 이 버전을 만든 승인 건. 누가 왜 바꿨는지 찾는 근거입니다
closed_change_request_id | 이 버전을 닫은 승인 건. 닫기도 승인 없이 못 하게 합니다
$c$);

CREATE TABLE mdm.control_plans (
  plan_id        integer GENERATED ALWAYS AS IDENTITY,
  op_id          smallint NOT NULL CONSTRAINT fk_control_plans_operation REFERENCES mdm.operations,
  characteristic text NOT NULL CONSTRAINT fk_control_plans_characteristic REFERENCES mdm.characteristics,
  version        integer NOT NULL,
  valid_from     ops.factory_ts NOT NULL,
  valid_to       ops.factory_ts,
  valid          int8range GENERATED ALWAYS AS (int8range(valid_from, valid_to, '[)')) STORED NOT NULL,
  change_request_id        bigint NOT NULL CONSTRAINT fk_control_plans_change_request REFERENCES mdm.master_change_requests,
  closed_change_request_id bigint CONSTRAINT fk_control_plans_closed_change_request REFERENCES mdm.master_change_requests,
  PRIMARY KEY (plan_id, valid WITHOUT OVERLAPS),
  CONSTRAINT ck_control_plans_range CHECK (valid_to IS NULL OR valid_to > valid_from),
  CONSTRAINT ex_control_plans_no_overlap EXCLUDE USING gist (op_id WITH =, characteristic WITH =, valid WITH &&)
);
SELECT ops.doc('mdm.control_plans', '표본 계획 버전. 무엇을 잴지 정합니다. 설비와 금형 연결은 control_plan_links에 있습니다.',
  'MES', 'mes', 'update', 'valid_to,closed_change_request_id', 15, 15, '영구', '안 함. 소량', $c$
plan_id                  | 계획 키. 시간 PK의 앞 칸이고 연결 행의 시간 FK 대상입니다
op_id                    | 대상 공정. 공정 요구 표와 대조해 계획 누락을 찾습니다
characteristic           | 측정 항목. 공정마다 재는 값이 다릅니다
version                  | 변경 때 올라가는 번호. 사람이 버전을 구분하는 값입니다
valid_from               | 이 시각부터 유효합니다. 변경 건 시행일과 같아야 하고 시점 조회의 아래 경계입니다
valid_to                 | 이 시각에 효력이 끝납니다. NULL이면 현재 버전이고 닫기에도 승인 건이 필요합니다
valid                    | 겹침 검사와 시간 FK용 범위
change_request_id        | 이 버전을 만든 승인 건. 누가 왜 바꿨는지 찾는 근거입니다
closed_change_request_id | 이 버전을 닫은 승인 건. 닫기도 승인 없이 못 하게 합니다
$c$);

-- ───────────── eqp: 금형 대장 ─────────────
-- stroke_limit 칸과 그 CHECK 두 개는 없습니다(S11). 한도는 금형에 닿는 관리계획 연결의 tool_strokes 규격 usl 에 있어서, 연결이 빠지면 한도도 함께 빠지는 일이 금형 행에 숨지 않습니다.
CREATE TABLE eqp.tools (
  tool_id      integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  tool_code    text NOT NULL CONSTRAINT uq_tools_code UNIQUE,
  tool_type    text NOT NULL,
  strokes_used bigint NOT NULL DEFAULT 0 CONSTRAINT ck_tools_used CHECK (strokes_used >= 0),
  status       text NOT NULL DEFAULT 'stock' CONSTRAINT ck_tools_status CHECK (status IN ('stock','mounted','retired'))
);
CREATE TRIGGER tg_tools_status BEFORE INSERT OR UPDATE ON eqp.tools FOR EACH ROW EXECUTE FUNCTION ops.guard_status('tool', 'status');
SELECT ops.doc('eqp.tools', '금형 대장과 누적 타수. 타수가 계속 바뀌는 운영 자산이라 기준정보가 아니라 설비 스키마에 둡니다. 타수 한도는 이 표가 아니라 관리계획 연결에 있습니다.',
  'EQP', 'mes', 'update', 'strokes_used,status', 12, 40, '영구', '안 함. 소량', $c$
tool_id      | 내부 키. 실적과 표본이 금형을 가리켜 교체 전후 측정을 구분합니다
tool_code    | 금형 번호. 예 DIE-C2-B
tool_type    | 금형 종류. 표본 계획 대상 판단에 씁니다
strokes_used | 누적 타수. Track-out 때 코일 시트 수만큼 늘고 금형 행 잠금 안에서만 바뀝니다
status       | 보관, 장착, 폐기. 폐기 금형의 장착을 전이표가 막습니다
$c$);

CREATE TABLE mdm.control_plan_links (
  link_id      integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  plan_id      integer NOT NULL,
  equipment_id smallint NOT NULL CONSTRAINT fk_control_plan_links_equipment REFERENCES mdm.equipment,
  tool_id      integer CONSTRAINT fk_control_plan_links_tool REFERENCES eqp.tools,
  valid_from   ops.factory_ts NOT NULL,
  valid_to     ops.factory_ts,
  valid        int8range GENERATED ALWAYS AS (int8range(valid_from, valid_to, '[)')) STORED NOT NULL,
  change_request_id        bigint NOT NULL CONSTRAINT fk_control_plan_links_change_request REFERENCES mdm.master_change_requests,
  closed_change_request_id bigint CONSTRAINT fk_control_plan_links_closed_change_request REFERENCES mdm.master_change_requests,
  CONSTRAINT ck_control_plan_links_range CHECK (valid_to IS NULL OR valid_to > valid_from),
  CONSTRAINT ex_control_plan_links_no_overlap EXCLUDE USING gist (plan_id WITH =, equipment_id WITH =, (COALESCE(tool_id, 0)) WITH =, valid WITH &&),
  CONSTRAINT fk_control_plan_links_plan_period FOREIGN KEY (plan_id, PERIOD valid) REFERENCES mdm.control_plans (plan_id, PERIOD valid)
);
CREATE INDEX ix_control_plan_links_tool ON mdm.control_plan_links (tool_id);
SELECT ops.doc('mdm.control_plan_links', '표본 일정을 만드는 설비-금형 연결. F1에서 빠지는 행입니다. 시간 FK가 계획보다 오래 사는 연결을 막습니다.',
  'MES', 'mes', 'update', 'valid_to,closed_change_request_id', 12, 40, '영구', '안 함. 소량', $c$
link_id                  | 내부 키. tool_id가 NULL일 수 있어 자연키를 PK로 못 씁니다
plan_id                  | 연결할 표본 계획. 시간 FK의 대상입니다
equipment_id             | 표본을 받을 설비. 이 행이 없으면 일정이 생기지 않습니다
tool_id                  | 대상 금형. 금형이 없는 공정은 NULL. 금형 교체 때 이 행이 있어야 정기 표본이 생깁니다
valid_from               | 이 시각부터 유효합니다. 변경 건 시행일과 같아야 하고 시점 조회의 아래 경계입니다
valid_to                 | 이 시각에 효력이 끝납니다. NULL이면 현재 버전이고 닫기에도 승인 건이 필요합니다
valid                    | 겹침 검사와 시간 FK용 범위
change_request_id        | 이 버전을 만든 승인 건. 누가 왜 바꿨는지 찾는 근거입니다
closed_change_request_id | 이 버전을 닫은 승인 건. 닫기도 승인 없이 못 하게 합니다
$c$);

CREATE TABLE mdm.customers (
  customer_id   smallint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  customer_code text NOT NULL CONSTRAINT uq_customers_code UNIQUE,
  name_ko       text NOT NULL
);
SELECT ops.doc('mdm.customers', '가상 고객. 출하와 고객 통보가 참조합니다. 실제 회사 이름을 넣지 않습니다.',
  'MES', 'migration', 'none', NULL, 3, 3, '영구', '안 함. 소량', $c$
customer_id   | 내부 키. 출하와 통보가 가리킵니다
customer_code | 출하 문서 코드. 작업 지시 파일에 쓰이는 외부 값입니다
name_ko       | 표시 이름. 가상 이름만 씁니다
$c$);

-- 버전 행 공통 보호: 승인 없는 시행, 소급 시행, 내용 변경, 삭제를 막습니다.
CREATE FUNCTION mdm.guard_versioned() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE v_status text; v_eff bigint;
BEGIN
  IF TG_OP = 'DELETE' THEN
    RAISE EXCEPTION '기준정보 버전 행은 지우지 못합니다' USING ERRCODE = 'VG004', CONSTRAINT = 'master_immutable';
  END IF;
  IF TG_OP = 'INSERT' THEN
    SELECT status, effective_at INTO v_status, v_eff
    FROM mdm.master_change_requests WHERE change_request_id = NEW.change_request_id;
    IF v_status IS DISTINCT FROM 'approved' THEN
      RAISE EXCEPTION '승인되지 않은 변경 건 %', NEW.change_request_id USING ERRCODE = 'VG004', CONSTRAINT = 'master_needs_approval';
    END IF;
    IF NEW.valid_from <> v_eff THEN
      RAISE EXCEPTION 'valid_from %은 변경 건 시행일 %과 같아야 합니다', NEW.valid_from, v_eff USING ERRCODE = 'VG004', CONSTRAINT = 'master_effective_mismatch';
    END IF;
    IF NEW.valid_to IS NOT NULL OR NEW.closed_change_request_id IS NOT NULL THEN
      RAISE EXCEPTION '새 버전은 열린 상태로만 만듭니다' USING ERRCODE = 'VG004', CONSTRAINT = 'master_effective_mismatch';
    END IF;
    RETURN NEW;
  END IF;
  IF OLD.valid_to IS NOT NULL THEN
    RAISE EXCEPTION '닫힌 버전은 고치지 못합니다' USING ERRCODE = 'VG004', CONSTRAINT = 'master_immutable';
  END IF;
  IF (to_jsonb(NEW) - 'valid_to' - 'valid' - 'closed_change_request_id') <> (to_jsonb(OLD) - 'valid_to' - 'valid' - 'closed_change_request_id') THEN
    RAISE EXCEPTION '버전 행은 닫기만 할 수 있습니다' USING ERRCODE = 'VG004', CONSTRAINT = 'master_immutable';
  END IF;
  SELECT status, effective_at INTO v_status, v_eff
  FROM mdm.master_change_requests WHERE change_request_id = NEW.closed_change_request_id;
  IF v_status IS DISTINCT FROM 'approved' OR NEW.valid_to IS DISTINCT FROM v_eff THEN
    RAISE EXCEPTION '닫기는 승인 건의 시행일로만 합니다' USING ERRCODE = 'VG004', CONSTRAINT = 'master_needs_approval';
  END IF;
  RETURN NEW;
END $$;
COMMENT ON FUNCTION mdm.guard_versioned IS '기준정보 버전 행의 승인, 소급 금지, 불변을 강제합니다. 과거 구간이 바뀌지 않으므로 시점 조회가 곧 판정 당시 규칙입니다.';

-- 버전 표 6개. routes 와 operation_sampling_requirements 는 M1 에 없습니다(J16).
DO $$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['equipment_capabilities','boms','recipes','spec_limits','control_plans','control_plan_links'] LOOP
    EXECUTE format('CREATE TRIGGER tg_%1$s_versioned BEFORE INSERT OR UPDATE OR DELETE ON mdm.%1$I FOR EACH ROW EXECUTE FUNCTION mdm.guard_versioned()', t);
  END LOOP;
END $$;

-- ───────────── 고정 기준정보 ─────────────
-- 표 구조에 속하는 값입니다. 값은 전부 가상 공장 설정값입니다.
INSERT INTO mdm.reason_codes VALUES
 ('Q-BURR','hold','burr 의심',false),('Q-YIELD','hold','수율 이탈',false),('REC-QUAR','hold','복구 격리',false),('EQ-FAULT','hold','설비 이상',false),
 ('REL-OK','release','재측정 합격',true),('REL-RETEST','release','재검 합격',true),
 ('SCR-BURR','scrap','burr 초과 폐기',true),('SCR-NG','scrap','공정 불량',false),
 ('NO_START','abort','허가 뒤 시작 안 함',false),('ABT-EQ','abort','설비 고장 중단',false),
 ('REV-ERR','reversal','입력 오류 보정',true),('TOOL-PM','other','정기 금형 교체',false),('TOOL-BRK','other','금형 파손',false),
 ('DOWN-BRK','other','고장 정지',false),('DOWN-PM','other','계획 정비',false),
 -- S21: Q-time 초과 자동 Hold(M1). 나머지 S21 코드(우회, 정정)는 M3 입니다.
 ('Q-TIME','hold','Q-time 초과',false),
 -- 셀 불량 원인 코드. 공정별 규격 이탈 셀을 폐기할 때 Track-out 이 이 코드를 남깁니다.
 ('STK_MISALIGN','scrap','적층 정렬 불량',false),('HIPOT_FAIL','scrap','Hi-pot 누설 불량',false),('WELD_R_HIGH','scrap','용접 저항 초과',false),
 ('SEAL_LEAK','scrap','실링 누설',false),('FILL_QTY','scrap','주입량 이탈',false),('FORM_V_FAULT','scrap','화성 전압 이상',false),
 ('DEGAS_SEAL','scrap','디가스 실링 불량',false),('CAP_LOW','scrap','용량 부족',false),('OCV_NG','scrap','OCV 불량',false),('FINAL_VIS','scrap','최종 외관 불량',false);

INSERT INTO mdm.unit_kinds VALUES (1,'material_lot','kg'),(2,'slurry_batch','kg'),(3,'mother_roll','m'),(4,'slit_roll','m'),(5,'notched_coil','sheet'),(6,'stack','ea'),(7,'cell','ea');
INSERT INTO mdm.edge_rules VALUES (1,2),(1,3),(2,3),(3,4),(4,5),(5,6),(1,6),(6,7),(1,7);

INSERT INTO mdm.operations (op_id, op_code, name_ko, equipment_type, process_unit) VALUES
 (1,'P01','Mixing','batch','batch'),(2,'P02','탱크 이송과 대기','batch','batch'),(3,'P03','Coating+Drying','roll','roll'),
 (4,'P04','Calendering','roll','roll'),(5,'P05','Slitting','roll','roll'),(6,'P06','Vacuum drying','batch','roll'),
 (7,'P07','Notching','roll','coil'),(8,'P08','Stacking','single','tray'),(9,'P09','Hi-pot','single','tray'),
 (10,'P10','Tab welding','single','tray'),(11,'P11','Packaging','single','tray'),(12,'P12','Filling','single','tray'),
 (13,'P13','Pre-aging','long','tray'),(14,'P14','Pre-charge','long','tray'),(15,'P15','Formation','long','tray'),
 (16,'P16','HT aging','long','tray'),(17,'P17','Degassing','single','tray'),(18,'P18','Capacity','long','tray'),
 (19,'P19','Shipping SoC','long','tray'),(20,'P20','OCV1','single','tray'),(21,'P21','RT aging','long','tray'),
 (22,'P22','OCV2','single','tray'),(23,'P23','최종 검사, 포장','single','tray'),(24,'P24','창고 보관','logistics','tray'),(25,'P25','출하','logistics','shipment');

-- tool_strokes: 금형 타수 한도를 담는 측정 항목(S11). 한도는 이 항목의 spec_limits.usl 입니다.
INSERT INTO mdm.characteristics VALUES
 ('burr_um','um','노칭 burr'),('stack_error_um','um','적층 오차'),('hipot_leak_ma','mA','Hi-pot 누설'),('weld_mohm','mOhm','용접 저항'),
 ('seal_score','score','실링 점수'),('fill_g','g','주입량'),('charge_ah','Ah','충전 용량'),('weight_loss_g','g','무게 변화'),
 ('discharge_ah','Ah','방전 용량'),('soc_ah','Ah','SoC 충전량'),('ocv1_v','V','OCV1'),('ocv2_v','V','OCV2'),('k_value','mV/day','k-value'),('final_score','score','최종 검사'),
 ('tool_strokes','strokes','금형 타수');

INSERT INTO mdm.products (product_code, name_ko, capacity_ah, voltage_v) VALUES ('VG-80P','가상 80Ah 파우치',80,3.70);
INSERT INTO mdm.customers (customer_code, name_ko) VALUES ('CUST-A','가상 고객 A'),('CUST-B','가상 고객 B'),('CUST-C','가상 고객 C');

-- 시드 변경 건: 공장 -500시간. 이후 기준정보 행(config 의 line1.sql)은 이 건을 참조합니다. 요청자와 승인자는 다릅니다.
INSERT INTO mdm.master_change_requests (object_type, object_ref, requested_by, requested_at) VALUES ('seed','initial','seed-author',-1800000);
UPDATE mdm.master_change_requests SET status = 'submitted' WHERE object_type = 'seed' AND object_ref = 'initial';
UPDATE mdm.master_change_requests SET status = 'approved', approved_by = 'seed-approver', approved_at = -1800000, effective_at = -1800000
  WHERE object_type = 'seed' AND object_ref = 'initial';

-- ───────────── 권한 ─────────────
SELECT ops.apply_catalog_grants();
