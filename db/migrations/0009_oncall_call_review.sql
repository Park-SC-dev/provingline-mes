-- ProvingLine 0009: 통화 확인. AI 가 건 통화가 끝나면 사람(관리자)이 요약을 보고 '확인'을 누릅니다. 확인하지 않은 통화는 운영 화면을 열자마자 알림으로 뜹니다.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

ALTER TABLE oncall.calls ADD COLUMN reviewed_wall timestamptz;
ALTER TABLE oncall.calls ADD CONSTRAINT ck_calls_reviewed_after_end CHECK (reviewed_wall IS NULL OR (ended_wall IS NOT NULL AND reviewed_wall >= ended_wall));
COMMENT ON COLUMN oncall.calls.reviewed_wall IS '사람이 통화 요약을 확인한 벽시계 시각. NULL 이면 아직 확인 전이라 운영 화면 알림에 뜹니다. 끝난 통화만 확인할 수 있습니다';
CREATE INDEX ix_calls_unreviewed ON oncall.calls (ended_wall DESC) WHERE reviewed_wall IS NULL AND ended_wall IS NOT NULL;

UPDATE ops.table_catalog SET update_columns = 'ended_wall,outcome,turn_count,reviewed_wall' WHERE table_name = 'oncall.calls';
SELECT ops.apply_catalog_grants();
