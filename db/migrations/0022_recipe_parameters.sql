-- ProvingLine 0022: recipe parameters (setpoints and their allowed ranges) per recipe version, and RECIPE_MISMATCH at Track-in (P2 realism Task 7, report item 13).
-- Until now a recipe was only a version number: the Track-in answer told the equipment "run recipe v1" and the run recorded which version it ran, but nothing said
-- what v1 sets. Now each recipe version carries its parameters (the setpoint, an optional lsl/usl, the unit). The equipment reports at Track-in the version it holds
-- and a CRC-16 of that version's parameters (PLC head words 22 and 23 of the roll, batch and tray maps; ProvingLine.Contracts.RecipeChecksum: "name=target;" in name
-- order, CRC-16/CCITT-FALSE [가정]). MES works out the same checksum from these rows for the version it grants and refuses a Track-in whose version or checksum
-- differs (RECIPE_MISMATCH, PLC 23, outside the twelve conditions, TrackInEvaluator TI-3). It fails closed (ruling G13): 0 and 0 at an operation with a recipe is a
-- mismatch, and so is a request that reports no recipe at all unless the host option Mes:TrackIn:AcceptUnreportedRecipe is on (off by default; on only where
-- M0 equipment on the StackerV1 map, which has no recipe words, is served); only an operation without a recipe and a crane are not compared. A recipe with no
-- parameter rows has the checksum of the empty set (0xFFFF).
-- The rows belong to one recipe version and never change (ops.forbid_mutation): a new setting is a new recipe version (an approved change closes the old version,
-- mdm.guard_versioned) with its own rows, so a run's recipe_id still shows what it ran with. A version's set is written by one statement, once
-- (tg_recipe_parameters_one_set): a second INSERT that adds rows to a version that already has rows is refused, so a version in force cannot quietly change its
-- checksum. Residual, on purpose: a version with no rows yet may get its first set at any time (an upgraded database whose recipe v1 predates this file gets
-- its rows from the next seed run); a seed rerun adds nothing (ON CONFLICT DO NOTHING inserts no row, so the check has nothing to refuse).
-- Targets and limits are finite and never -0 (RecipeChecksum writes -0 as 0; the stored value says the same). mdm.recipes stays the versioned table; this one is not added to the
-- versioned table list of INV-M1/M2/M4 (decided in the P2 plan: the parent carries the version guard). Approval of a recipe change is the existing master change
-- request (mdm.master_change_requests); a real plant's recipe approval steps are [미확인].
-- A run in progress is not touched by a new version: Track-out does not look at the recipe, and the run keeps the recipe_id it was granted with. The lot's next
-- Track-in is judged against the version in force then.
-- Parameter rows come from the seed (db/seed/line1.sql, as N7: migrations insert no master rows); a database seeded before this file has recipes without
-- parameters (checksum 0xFFFF), so equipment that holds config/line1.json recipes[] is refused at P03, P04, P10~P12, P14~P16 and P21 (RECIPE_MISMATCH).
-- Seeding such a database again does not repair it (the seed back-dates the new rows over readings made against the old ones, INV-M7, and cannot change
-- rows it already has): ./demo start refuses it (db/checks/seeded-before-upgrade.sql) and ./demo reset --yes rebuilds it.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

CREATE TABLE mdm.recipe_parameters (
  recipe_id integer NOT NULL CONSTRAINT fk_recipe_parameters_recipe REFERENCES mdm.recipes,
  parameter text NOT NULL CONSTRAINT ck_recipe_parameters_name CHECK (parameter ~ '^[a-z][a-z0-9_]*$'),
  target    double precision NOT NULL,
  lsl       double precision,
  usl       double precision,
  uom       text NOT NULL,
  PRIMARY KEY (recipe_id, parameter),
  CONSTRAINT ck_recipe_parameters_range CHECK ((lsl IS NULL OR lsl <= target) AND (usl IS NULL OR target <= usl)),
  -- finite (PostgreSQL orders NaN above Infinity, so these comparisons refuse NaN too) and no -0
  CONSTRAINT ck_recipe_parameters_finite CHECK (
    target > '-Infinity'::float8 AND target < 'Infinity'::float8 AND target::text <> '-0'
    AND (lsl IS NULL OR (lsl > '-Infinity'::float8 AND lsl < 'Infinity'::float8 AND lsl::text <> '-0'))
    AND (usl IS NULL OR (usl > '-Infinity'::float8 AND usl < 'Infinity'::float8 AND usl::text <> '-0')))
);
CREATE TRIGGER tg_recipe_parameters_immutable BEFORE UPDATE OR DELETE ON mdm.recipe_parameters FOR EACH ROW EXECUTE FUNCTION ops.forbid_mutation();

CREATE FUNCTION mdm.guard_recipe_parameter_set() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF EXISTS (SELECT 1 FROM mdm.recipe_parameters p
             WHERE p.recipe_id IN (SELECT recipe_id FROM added)
               AND NOT EXISTS (SELECT 1 FROM added a WHERE a.recipe_id = p.recipe_id AND a.parameter = p.parameter)) THEN
    RAISE EXCEPTION '레시피 버전의 파라미터는 한 문장으로 한 번만 씁니다. 이미 파라미터가 있는 버전에는 더할 수 없습니다. 새 설정은 새 레시피 버전으로 만드세요'
      USING ERRCODE = 'VG003', CONSTRAINT = 'recipe_parameters_one_set';
  END IF;
  RETURN NULL;
END $$;
COMMENT ON FUNCTION mdm.guard_recipe_parameter_set IS '레시피 버전 하나의 파라미터 묶음을 한 문장, 한 번으로만 쓰게 해 시행 중인 버전의 체크섬이 조용히 바뀌지 않게 합니다.';
CREATE TRIGGER tg_recipe_parameters_one_set AFTER INSERT ON mdm.recipe_parameters REFERENCING NEW TABLE AS added
  FOR EACH STATEMENT EXECUTE FUNCTION mdm.guard_recipe_parameter_set();
SELECT ops.doc('mdm.recipe_parameters', '레시피 버전별 설정값과 허용 범위. 설비가 Track-in 때 보낸 레시피 체크섬을 MES가 이 행으로 계산해 맞춰 봅니다. 버전에 묶여 바뀌지 않습니다.',
  'MES', 'mes', 'append', NULL, 40, 40, '영구. 실행이 어떤 설정으로 돌았는지의 근거', '안 함. 소량', $c$
recipe_id | 레시피 버전 행. 새 설정은 새 버전 행과 새 파라미터 행으로 만듭니다
parameter | 파라미터 이름. 영문 소문자 snake_case 이고 체크섬은 이름 순서로 계산합니다
target    | 설정값. 체크섬에 들어가는 값입니다
lsl       | 허용 하한. NULL 이면 하한이 없습니다
usl       | 허용 상한. NULL 이면 상한이 없습니다
uom       | 단위. 예 degC, MPa, m/min
$c$);

-- The refusal code is in ProvingLine.Contracts.ReasonCodes, not a table (as LOT_CLOSED, 0016); the column comment names it.
COMMENT ON COLUMN audit.track_in_decisions.primary_code IS '대표 거부 코드. 집계 키이고 허용이면 NULL입니다. 코드는 ProvingLine.Contracts.ReasonCodes 에 있고 DB 표가 아닙니다. 예 LOT_CLOSED(PLC 거부 번호 9) 는 닫힌 lot 의 Track-in 이고 설비가 트레이를 빼는 유일한 신호입니다. RECIPE_MISMATCH(PLC 23, TI-3) 는 설비가 가진 레시피 버전이나 파라미터 체크섬이 MES 가 허가할 버전과 다른 Track-in 입니다';

SELECT ops.apply_catalog_grants();
