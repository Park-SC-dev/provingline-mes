-- ProvingLine 0010: AI 사용량. OnCall 이 Gemini 에 보낸 요청을 날짜와 용도(답변, 번역)별로 셉니다. 호출 화면에 "오늘 Gemini 요청 N건"으로 보입니다.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.
-- 요청 내용이나 키는 남기지 않고 개수만 둡니다.

CREATE TABLE oncall.llm_usage (
  day_start_wall timestamptz NOT NULL,
  purpose    text NOT NULL CONSTRAINT ck_llm_usage_purpose CHECK (purpose IN ('answer', 'translation')),
  requests   integer NOT NULL DEFAULT 0 CONSTRAINT ck_llm_usage_requests CHECK (requests >= 0),
  failures   integer NOT NULL DEFAULT 0 CONSTRAINT ck_llm_usage_failures CHECK (failures >= 0 AND failures <= requests),
  last_wall  timestamptz NOT NULL,
  CONSTRAINT pk_llm_usage PRIMARY KEY (day_start_wall, purpose)
);

SELECT ops.doc('oncall.llm_usage', 'OnCall 이 Gemini 에 보낸 요청 수를 날짜와 용도별로 셉니다. AI 를 얼마나, 어디에 썼는지 화면에서 보여 주고 무료 한도를 가늠합니다.',
  'ONCALL', 'oncall', 'update', 'requests,failures,last_wall', 2, 730, '데모 전체 보존', '안 함. 하루 두 행', $c$
day_start_wall | 요청을 보낸 날의 시작, 곧 호스트 현지 자정의 실제 시각(UTC 로 저장). 하루치를 한 행으로 셉니다
purpose   | answer 는 통화 중 AI 답변(도구 호출 왕복 포함), translation 은 통화 기록의 한국어 번역입니다
requests  | 그날 그 용도로 보낸 요청 수. 실패한 요청도 셉니다
failures  | 그중 실패하거나 시간 안에 답이 오지 않은 요청 수
last_wall | 그 용도로 마지막 요청을 보낸 실제 시각(벽시계)
$c$);

SELECT ops.apply_catalog_grants();
