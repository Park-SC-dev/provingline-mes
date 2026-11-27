-- ProvingLine 0008: 당직 근무표. 사람마다 구역, 2교대 근무 시간표, 마지막 동기화 기록. 설계는 spec/oncall-voice.md 12절 D10, D11.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.
-- 근무표는 외부 근무표 시스템의 내보내기 파일(config/oncall-roster.json)에서 OnCall 이 10분마다 읽어 맞춥니다. 담당 범위(coverage)의 shift 칸은 더 읽지 않습니다.

-- 구역: 쉬는 사람 대신 같은 구역의 근무 중인 사람이 받습니다. 시드가 채웁니다. 비어 있으면 대체를 찾지 않습니다.
ALTER TABLE oncall.people ADD COLUMN zone text
  CONSTRAINT ck_people_zone CHECK (zone IN ('electrode','assembly','formation','shipping','line'));
COMMENT ON COLUMN oncall.people.zone IS '근무 구역. electrode, assembly, formation, shipping 은 설비 담당, line 은 MES 관리자입니다. 쉬는 사람은 같은 구역의 근무자가 대신 받습니다';
COMMENT ON COLUMN oncall.coverage.shift IS 'day, night, all. 0008 부터 누가 근무하는지는 근무표(oncall.roster_shifts)가 정하고 이 칸은 읽지 않습니다';

CREATE TABLE oncall.roster_shifts (
  shift_id   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  person_id  smallint NOT NULL CONSTRAINT fk_roster_shifts_person REFERENCES oncall.people,
  shift_kind text NOT NULL CONSTRAINT ck_roster_shifts_kind CHECK (shift_kind IN ('day','night')),
  start_wall timestamptz NOT NULL,
  end_wall   timestamptz NOT NULL,
  source_ref text NOT NULL,
  seen_wall  timestamptz NOT NULL,
  CONSTRAINT ck_roster_shifts_span CHECK (end_wall > start_wall),
  CONSTRAINT uq_roster_person_start UNIQUE (person_id, start_wall)
);
CREATE INDEX ix_roster_shifts_window ON oncall.roster_shifts (start_wall, end_wall);
CREATE TABLE oncall.roster_sync (
  sync_id     smallint PRIMARY KEY CONSTRAINT ck_roster_sync_one CHECK (sync_id = 1),
  synced_wall timestamptz NOT NULL,
  source_file text NOT NULL,
  shift_count integer NOT NULL CONSTRAINT ck_roster_sync_count CHECK (shift_count >= 0)
);

SELECT ops.doc('oncall.roster_shifts', '누가 언제 근무하는지. 외부 근무표 시스템의 내보내기 파일을 사람과 시작 시각 기준으로 맞춰 둡니다.',
  'ONCALL', 'oncall', 'update', 'shift_kind,end_wall,source_ref,seen_wall', 420, 420, '데모 전체 보존', '안 함. 소량', $c$
shift_id   | 근무 행의 일련 번호. 사람이 읽을 의미는 없습니다
person_id  | 이 시간에 근무하는 사람의 번호
shift_kind | day 는 주간 07:00~19:00, night 는 야간 19:00~다음 날 07:00 입니다(호스트 현지 시각)
start_wall | 근무가 시작되는 실제 시각(벽시계, UTC 로 저장). 사람과 함께 행을 찾는 열쇠입니다
end_wall   | 근무가 끝나는 실제 시각. 이 시각부터는 근무가 아닙니다
source_ref | 근무표 시스템이 이 근무에 붙인 번호. 원본과 대조할 때 씁니다
seen_wall  | 이 근무가 마지막으로 들어 있던 동기화 시각. roster_sync.synced_wall 과 같을 때만 근무로 셉니다. 최신 파일에서 빠진 근무는 지우지 않고 이렇게 꺼집니다
$c$);
SELECT ops.doc('oncall.roster_sync', '근무표를 마지막으로 읽어 맞춘 기록 한 줄. 화면에 동기화 시각을 보여 근무표가 낡았는지 알게 합니다.',
  'ONCALL', 'oncall', 'update', 'synced_wall,source_file,shift_count', 1, 1, '현재값만', '안 함. 한 행', $c$
sync_id     | 항상 1 인 행 번호. 이 표는 한 행만 둡니다
synced_wall | 근무표 파일을 마지막으로 읽어 맞춘 실제 시각(벽시계)
source_file | 읽은 근무표 파일의 경로. 어느 파일을 읽었는지 확인합니다
shift_count | 그때 파일에 있던 근무 수. 파일이 비었는지 가늠합니다
$c$);

SELECT ops.apply_catalog_grants();
