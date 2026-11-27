-- ProvingLine 0007: AI 당직 호출(oncall) 스키마. 사람 표, 담당 범위, 호출 건, 이벤트, 통화, 통화 턴. 설계는 spec/oncall-voice.md 4, 5, 7절.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.
-- 역할 vgf_oncall 은 클러스터 역할이라 db/bootstrap/roles.sql 이 만듭니다. 여기서는 GRANT 만 합니다.

CREATE SCHEMA oncall;
COMMENT ON SCHEMA oncall IS 'AI 당직 호출. 설비 정지 알림, 메신저와 전화 호출, 통화 기록. 쓰기는 vgf_oncall 만 합니다.';

CREATE TABLE oncall.people (
  person_id        smallint PRIMARY KEY,
  name             text NOT NULL,
  role             text NOT NULL CONSTRAINT ck_people_role CHECK (role IN ('equipment_owner','mes_manager')),
  language         text NOT NULL CONSTRAINT ck_people_language CHECK (language IN ('ko','en','hu')),
  phone            text NOT NULL,
  messenger_handle text NOT NULL,
  voice_id         text,
  language_note    text
);
CREATE TABLE oncall.coverage (
  coverage_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  scope_kind  text NOT NULL CONSTRAINT ck_coverage_scope_kind CHECK (scope_kind IN ('equipment','op','line')),
  scope_code  text NOT NULL,
  person_id   smallint NOT NULL CONSTRAINT fk_coverage_person REFERENCES oncall.people,
  rank        smallint NOT NULL CONSTRAINT ck_coverage_rank CHECK (rank BETWEEN 1 AND 3),
  shift       text NOT NULL CONSTRAINT ck_coverage_shift CHECK (shift IN ('day','night','all')),
  CONSTRAINT uq_coverage_slot UNIQUE (scope_kind, scope_code, shift, rank)
);
CREATE INDEX ix_coverage_person ON oncall.coverage (person_id);
CREATE TABLE oncall.pages (
  page_id        bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  equipment_code text NOT NULL,
  op_code        text NOT NULL,
  down_at        ops.factory_ts NOT NULL,
  started_wall   timestamptz NOT NULL DEFAULT now(),
  status         text NOT NULL CONSTRAINT ck_pages_status CHECK (status IN ('notifying','calling','acknowledged','en_route','declined','unanswered','resolved')),
  current_rank   smallint NOT NULL DEFAULT 1,
  next_step_wall timestamptz,
  closed_wall    timestamptz,
  CONSTRAINT uq_pages_alert UNIQUE (equipment_code, down_at)
);
CREATE TABLE oncall.page_events (
  event_id   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  page_id    bigint NOT NULL CONSTRAINT fk_page_events_page REFERENCES oncall.pages,
  event_wall timestamptz NOT NULL DEFAULT now(),
  kind       text NOT NULL CONSTRAINT ck_page_events_kind CHECK (kind IN ('messenger_sent','ack','call_started','call_ended','escalated','resolved')),
  person_id  smallint CONSTRAINT fk_page_events_person REFERENCES oncall.people,
  detail     text
);
CREATE INDEX ix_page_events_page ON oncall.page_events (page_id);
CREATE INDEX ix_page_events_person ON oncall.page_events (person_id);
CREATE TABLE oncall.calls (
  call_id      bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  page_id      bigint NOT NULL CONSTRAINT fk_calls_page REFERENCES oncall.pages,
  person_id    smallint NOT NULL CONSTRAINT fk_calls_person REFERENCES oncall.people,
  language     text NOT NULL CONSTRAINT ck_calls_language CHECK (language IN ('ko','en','hu')),
  started_wall timestamptz NOT NULL DEFAULT now(),
  ended_wall   timestamptz,
  outcome      text CONSTRAINT ck_calls_outcome CHECK (outcome IS NULL OR outcome IN ('acknowledged','en_route','declined','need_help','no_answer','failed','resolved')),
  turn_count   integer NOT NULL DEFAULT 0
);
CREATE INDEX ix_calls_page ON oncall.calls (page_id);
CREATE INDEX ix_calls_person ON oncall.calls (person_id);
CREATE TABLE oncall.call_turns (
  call_id        bigint NOT NULL CONSTRAINT fk_call_turns_call REFERENCES oncall.calls,
  turn_no        integer NOT NULL,
  speaker        text NOT NULL CONSTRAINT ck_call_turns_speaker CHECK (speaker IN ('ai','person')),
  text_original  text NOT NULL,
  text_ko        text,
  tools_used     jsonb,
  guard_replaced boolean NOT NULL DEFAULT false,
  latency_ms     integer,
  PRIMARY KEY (call_id, turn_no)
);

SELECT ops.doc('oncall.people', '당직 호출을 받을 수 있는 사람. 통화 언어와 메신저 계정, 음성 번호를 한 곳에서 관리합니다.',
  'ONCALL', 'migration', 'none', NULL, 6, 30, '영구', '안 함. 소량', $c$
person_id        | 사람 번호. 담당 범위와 통화 기록이 이 번호로 사람을 가리킵니다
name             | 호출 때 부르는 이름. 통화 첫 인사와 메신저 문구에 그대로 들어갑니다
role             | equipment_owner 는 설비 담당, mes_manager 는 마지막에 받는 MES 관리자입니다
language         | 통화와 메신저 언어. ko, en, hu 중 하나입니다
phone            | 전화 걸 번호. 시연에서는 가짜 번호만 넣습니다
messenger_handle | 메신저 계정 이름. 첫 알림이 여기로 나갑니다
voice_id         | 이 사람에게 쓰는 합성 음성 번호. 비면 언어별 기본 음성을 씁니다
language_note    | 언어를 바꿔 통화한 이유(예: 헝가리어 미지원으로 영어 통화). 사람 데이터는 그대로 두고 여기에만 남깁니다
$c$);
SELECT ops.doc('oncall.coverage', '누가 어느 설비나 공정을 몇 번째로 받는지 정한 표. 호출 순서를 코드가 아니라 데이터로 둡니다.',
  'ONCALL', 'migration', 'none', NULL, 14, 100, '영구', '안 함. 소량', $c$
coverage_id | 담당 범위 행의 일련 번호. 사람이 읽을 의미는 없습니다
scope_kind  | equipment 는 설비 하나, op 는 공정 하나, line 은 라인 전체입니다
scope_code  | scope_kind 에 맞는 코드. 설비 코드, 공정 코드(P01), 라인은 별표입니다
person_id   | 이 범위의 호출을 받는 사람의 번호
rank        | 호출 순서. 1 이 첫 번째, 3 이 마지막입니다
shift       | day, night, all. 시연은 all 하나만 씁니다
$c$);
SELECT ops.doc('oncall.pages', '설비 정지 하나에 호출 한 건. 같은 정지가 두 번 호출되지 않게 설비와 정지 시각이 유일합니다.',
  'ONCALL', 'oncall', 'update', 'status,current_rank,next_step_wall,closed_wall', 50, 5000, '데모 전체 보존', '안 함. 소량', $c$
page_id        | 호출 건의 일련 번호. 이벤트와 통화가 이 번호로 묶입니다
equipment_code | 멈춘 설비의 코드. 정지 알림에 실린 값 그대로입니다
op_code        | 멈춘 설비의 공정 코드. 담당 범위를 찾는 열쇠입니다
down_at        | 정지가 시작된 공장 시각. 같은 정지를 다시 호출하지 않는 기준입니다
started_wall   | 호출이 만들어진 실제 시각(벽시계)
status         | notifying, calling, acknowledged, en_route, declined, unanswered, resolved 중 하나인 현재 단계
current_rank   | 지금 호출 중인 순번. 응답이 없으면 하나씩 올라갑니다
next_step_wall | 다음 단계(전화, 다음 사람)로 넘어갈 실제 시각
closed_wall    | 호출이 끝난 실제 시각. 비어 있으면 진행 중입니다
$c$);
SELECT ops.doc('oncall.page_events', '호출 건에서 일어난 일을 시간순으로 쌓는 기록. 고치지 않고 추가만 합니다.',
  'ONCALL', 'oncall', 'append', NULL, 300, 30000, '데모 전체 보존', '안 함. 소량', $c$
event_id   | 이벤트의 일련 번호. 쌓인 순서를 보여 줍니다
page_id    | 이 일이 속한 호출 건의 번호
event_wall | 일이 일어난 실제 시각(벽시계)
kind       | messenger_sent, ack, call_started, call_ended, escalated, resolved 중 하나인 종류
person_id  | 이 일과 관련된 사람. 사람과 무관한 이벤트는 비어 있습니다
detail     | 사람이 읽을 한 줄 설명. 판단 근거를 남깁니다
$c$);
SELECT ops.doc('oncall.calls', '호출 건 안의 통화 한 통. 누구에게 어떤 언어로 걸어 어떻게 끝났는지 남깁니다.',
  'ONCALL', 'oncall', 'update', 'ended_wall,outcome,turn_count', 80, 8000, '데모 전체 보존', '안 함. 소량', $c$
call_id      | 통화의 일련 번호. 통화 턴이 이 번호로 묶입니다
page_id      | 이 통화가 속한 호출 건의 번호
person_id    | 통화로 연결된, 전화를 받은 사람의 번호
language     | 이번 통화에서 쓴 언어. 사람의 기본 언어와 다를 수 있습니다
started_wall | 통화를 건 실제 시각(벽시계)
ended_wall   | 통화가 끝난 실제 시각. 비어 있으면 통화 중입니다
outcome      | 통화 결과. 비어 있으면 아직 끝나지 않은 통화입니다
turn_count   | 오간 말 차례 수. 통화 목록에서 길이를 가늠합니다
$c$);
SELECT ops.doc('oncall.call_turns', '통화 안의 말 한 차례. 원문과 한국어 번역, 쓴 도구, 안전장치 개입을 남겨 나중에 검수합니다.',
  'ONCALL', 'oncall', 'update', 'text_ko', 400, 40000, '데모 전체 보존', '안 함. 소량', $c$
call_id        | 이 말이 속한 통화의 번호
turn_no        | 통화 안의 차례 번호. 1부터 늘어납니다
speaker        | ai 는 AI 당직 호출기, person 은 전화 받은 사람입니다
text_original  | 실제로 오간 말 그대로. 통화 언어로 적힙니다
text_ko        | 한국어 번역. 통화가 끝난 뒤 채울 수 있어 이 칸만 고칠 수 있습니다
tools_used     | 이 차례에서 AI 가 부른 도구와 결과(JSON). 도구를 안 불렀으면 비어 있습니다
guard_replaced | 안전장치가 AI 말을 대체 문장으로 바꿨는지 여부
latency_ms     | 사람 말이 끝나고 AI 말이 시작되기까지 걸린 밀리초
$c$);

-- 권한 생성기를 다시 정의합니다. 바뀐 것: (1) 스키마 목록에 oncall. (2) writers 에 oncall 을 허용하고 그 쓰기는 vgf_app 이 아니라 vgf_oncall 에 줍니다.
-- vgf_oncall 은 oncall 스키마만 읽고(USAGE, SELECT) 다른 스키마에는 아무 권한이 없습니다. 읽기 전용 역할과 앱은 oncall 도 읽을 수 있습니다.
CREATE OR REPLACE FUNCTION ops.apply_catalog_grants() RETURNS void LANGUAGE plpgsql AS $$
DECLARE s text; c record; w text; v_cols text; v_col text; v_role text;
BEGIN
  FOREACH s IN ARRAY ARRAY['ops','mdm','wip','qual','eqp','audit','mcs','inv','ui','oncall'] LOOP
    EXECUTE format('GRANT USAGE ON SCHEMA %I TO vgf_app, vgf_readonly', s);
    EXECUTE format('GRANT SELECT ON ALL TABLES IN SCHEMA %I TO vgf_app, vgf_readonly', s);
  END LOOP;
  GRANT USAGE ON SCHEMA oncall TO vgf_oncall;
  GRANT SELECT ON ALL TABLES IN SCHEMA oncall TO vgf_oncall;
  FOR c IN SELECT * FROM ops.table_catalog ORDER BY table_name LOOP
    IF to_regclass(c.table_name) IS NULL THEN
      RAISE EXCEPTION '카탈로그 행 %에 해당하는 표가 없습니다', c.table_name;
    END IF;
    EXECUTE format('REVOKE INSERT, UPDATE ON %s FROM vgf_app, vgf_oncall', c.table_name);
    IF c.write_mode = 'none' OR c.writers = 'migration' THEN CONTINUE; END IF;
    FOREACH w IN ARRAY string_to_array(c.writers, ',') LOOP
      IF w NOT IN ('mes','wms','mcs','ops','oncall') THEN
        RAISE EXCEPTION '표 %의 알 수 없는 writer % (허용: mes, wms, mcs, ops, oncall, migration)', c.table_name, w;
      END IF;
      v_role := CASE WHEN w = 'oncall' THEN 'vgf_oncall' ELSE 'vgf_app' END;
      EXECUTE format('GRANT INSERT ON %s TO %s', c.table_name, v_role);
      IF c.write_mode = 'update' THEN
        IF c.update_columns IS NULL THEN RAISE EXCEPTION '표 %는 update 모드인데 update_columns 가 비었습니다', c.table_name; END IF;
        SELECT string_agg(quote_ident(btrim(x)), ', ') INTO v_cols FROM unnest(string_to_array(c.update_columns, ',')) x;
        EXECUTE format('GRANT UPDATE (%s) ON %s TO %s', v_cols, c.table_name, v_role);
      END IF;
      FOR v_col IN SELECT a.attname FROM pg_attribute a WHERE a.attrelid = to_regclass(c.table_name) AND a.attidentity <> '' AND NOT a.attisdropped LOOP
        EXECUTE format('GRANT USAGE ON SEQUENCE %s TO %s', pg_get_serial_sequence(c.table_name, v_col), v_role);
      END LOOP;
    END LOOP;
  END LOOP;
END $$;
COMMENT ON FUNCTION ops.apply_catalog_grants IS 'ops.table_catalog 의 writers, write_mode, update_columns 에서 쓰기 권한을 다시 만듭니다. writers 가 oncall 이면 vgf_oncall, 그 밖은 vgf_app 입니다. 문서와 권한이 한 원본에서 나와 어긋나지 않습니다.';

SELECT ops.apply_catalog_grants();

-- 데이터 사전 뷰가 oncall 표도 보여 줍니다(칸과 순서는 0004 와 같고 스키마 목록만 늘었습니다).
CREATE OR REPLACE VIEW ui.v_data_dictionary AS
SELECT n.nspname AS schema_name, c.relname AS table_name, a.attnum AS column_no, a.attname AS column_name,
       format_type(a.atttypid, a.atttypmod) AS data_type, a.attnotnull AS not_null,
       col_description(c.oid, a.attnum) AS why, obj_description(c.oid, 'pg_class') AS table_why,
       k.owner_module, k.writers, k.retention
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
LEFT JOIN ops.table_catalog k ON k.table_name = n.nspname || '.' || c.relname
WHERE n.nspname IN ('ops','mdm','audit','eqp','wip','mcs','qual','inv','sim','oncall') AND c.relkind IN ('r','p') AND NOT c.relispartition;
