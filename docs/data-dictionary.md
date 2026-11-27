# 데이터 사전

`scripts/gen-dictionary.sh` 가 `ui.v_data_dictionary`(카탈로그 + `ops.table_catalog`)에서 만듭니다. 손으로 고치지 마세요. 열의 이유는 DB 의 COMMENT 가 원본입니다.

표 70개, 열 491개.

## audit.track_in_decisions

Track-in 판단 기록. 허용과 거부 1건당 1행입니다. 12조건 결과, 입력값, 규칙 버전을 남겨 판단 번호로 조회하고 변경 리허설의 입력이 됩니다.

소유 모듈: AUDIT · 쓰는 주체: mes · 보존: 장부와 같습니다. 데모 전체 보존. 실공장 가정 10년, 아카이브는 별도 설계

| 열 | 형식 | 이유 |
|---|---|---|
| `decision_id` | bigint NOT NULL | 내부 키. 표시용 판단 번호의 근원입니다 |
| `decision_code` | text NOT NULL | 전화로 부를 수 있는 번호. D- 와 영문 대문자 숫자 6자 [가정] |
| `txn_no` | bigint NOT NULL | 이 판단을 담은 거래. 장부와 잇고 판단 하나에 거래 하나입니다 |
| `lot_id` | bigint | 대상 lot. 새 lot Track-in 거부나 없는 lot 코드면 NULL입니다 |
| `equipment_id` | smallint NOT NULL | 요청한 설비. 설비별 거부 집계의 조회 기준입니다 |
| `op_id` | smallint NOT NULL | 요청한 공정. 공정별 거부 집계의 조회 기준입니다 |
| `factory_at` | ops.factory_ts NOT NULL | 판단 공장 시각. 업무 판단 기준입니다 |
| `committed_wall` | timestamp with time zone NOT NULL | 기록 실제 시각. 복구 뒤 늦게 들어온 건을 구분합니다 |
| `result` | text NOT NULL | OK, OK_BYPASS, REJECT. 허용과 우회 허용과 거부를 가릅니다 |
| `primary_code` | text | 대표 거부 코드. 집계 키이고 허용이면 NULL입니다. 코드는 ProvingLine.Contracts.ReasonCodes 에 있고 DB 표가 아닙니다. 예 LOT_CLOSED(PLC 거부 번호 9) 는 닫힌 lot 의 Track-in 이고 설비가 트레이를 빼는 유일한 신호입니다. RECIPE_MISMATCH(PLC 23, TI-3) 는 설비가 가진 레시피 버전이나 파라미터 체크섬이 MES 가 허가할 버전과 다른 Track-in 입니다 |
| `failed_mask` | integer NOT NULL | 12조건 비트. 첫 실패가 아니라 실패한 전부를 담습니다 |
| `rule_version` | text NOT NULL | 평가기 버전. 예 TI-3. 기준정보 값은 valid 구간으로 구합니다 |
| `reason_version` | smallint | 문구표 버전. 문구표는 이후 추가되어 FK 없이 값만 둡니다 |
| `inputs_json` | jsonb NOT NULL | 평가에 쓴 값. 판정 재평가의 입력입니다. P23 허가의 키 sort_out 은 MES 가 P22 에서 NG 로 판정해 트레이에서 골라낼 자리 목록이고(PLC SortOutMask), 골라낼 셀이 없으면 키가 없습니다 |
| `bypass_id` | bigint | 우회가 적용된 경우의 우회 번호. 우회 표는 이후 추가되어 FK 없이 값만 둡니다 |

## audit.txn_log

거래 장부. 업무 변경과 응답을 한 트랜잭션에 함께 저장해 재요청에 같은 응답을 줍니다. 추가 전용이고 보정은 Reversal 행입니다.

소유 모듈: AUDIT · 쓰는 주체: mes,wms,mcs · 보존: 데모 전체 보존. 실공장 가정 10년, 아카이브는 별도 설계

| 열 | 형식 | 이유 |
|---|---|---|
| `txn_no` | bigint NOT NULL | 내부 순번. 표 사이 FK에 쓰고 8바이트라 작습니다 |
| `txn_id` | text NOT NULL | 외부 거래 번호. 설비는 {equipment}:{seq}(seq 6자리 이상, CHECK가 형식을 강제). 멱등의 기준이고 재요청은 같은 값을 씁니다 |
| `txn_kind` | text NOT NULL | 거래 종류. 사유 필수 여부와 집계를 정합니다 |
| `source_kind` | text NOT NULL | 설비, 작업자, 시스템 구분. 설비 행만 seq 빈틈 검사 대상입니다 |
| `equipment_id` | smallint | 거래를 낸 설비. 설비별 일련번호 유일성과 빈틈 검사의 앞 칸입니다 |
| `seq` | bigint | 설비가 발행한 일련번호. 건너뛰면 빈틈으로 기록합니다 |
| `request_hash` | bytea NOT NULL | 정규화한 요청의 SHA-256. 같은 번호에 다른 내용이면 충돌로 격리합니다 |
| `response_json` | jsonb NOT NULL | 돌려준 응답 원문. 재요청에 그대로 돌려줍니다. 거부도 저장합니다 |
| `unit_ref` | text | 대상 물건 코드 문자열. 운영자가 물건 코드로 이력을 바로 찾기 위해 둡니다 |
| `actor` | text NOT NULL | 누가 했는지. 설비 거래는 설비 코드 |
| `actor_role` | text NOT NULL | 어떤 역할로 했는지. 해제 권한 사후 점검에 씁니다 |
| `reason_code` | text | 사유. Hold, Release, Scrap, Abort, Reversal, 처분은 필수입니다. 사유 대장을 FK로 가리킵니다 |
| `factory_at` | ops.factory_ts NOT NULL | 거래 공장 시각. 업무 판단은 이 값만 씁니다 |
| `committed_wall` | timestamp with time zone NOT NULL | 저장 실제 시각. 지연 측정과 장애 분석용이고 업무 판단에 쓰지 않습니다 |
| `reverses_txn_no` | bigint | Reversal이 되돌리는 원거래. 한 거래는 한 번만 되돌립니다 |

## eqp.alarms

설비 경보. 발생, 확인, 복귀를 따로 둡니다. ISA-18.2를 참고했다고만 씁니다.

소유 모듈: EQP · 쓰는 주체: mes · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `alarm_id` | bigint NOT NULL | 경보 번호. 확인과 복귀를 같은 행에 기록할 때 대상을 가리킵니다 |
| `equipment_id` | smallint NOT NULL | 경보가 난 설비. 설비별 열린 경보 수를 화면에 보입니다 |
| `alarm_code` | text NOT NULL | 경보 종류. 예 TI_TIMEOUT |
| `priority` | smallint NOT NULL | 우선순위 1~4. 화면 정렬과 호출 기준입니다 |
| `raised_at` | ops.factory_ts NOT NULL | 발생 공장 시각. 대응 시간의 시작점입니다 |
| `acked_at` | ops.factory_ts | 확인 공장 시각. 대응 시간을 잽니다 |
| `cleared_at` | ops.factory_ts | 복귀 공장 시각. NULL이면 열린 경보 |
| `owner_actor` | text | 담당자. 열린 경보를 누가 보고 있는지 인수인계에 씁니다 |

## eqp.equipment_states

설비 현재 상태 1행. 화면과 Track-in이 빠르게 읽고, 대장(mdm.equipment)은 바뀌지 않게 상태만 따로 둡니다.

소유 모듈: EQP · 쓰는 주체: mes · 보존: 현재값만

| 열 | 형식 | 이유 |
|---|---|---|
| `equipment_id` | smallint NOT NULL | 대상 설비. PK라 설비당 현재 상태가 정확히 1행입니다 |
| `status` | text NOT NULL | 설비 가동 상태 6종. Track-in 허가 여부와 이용률 계산의 입력입니다 |
| `comm_status` | text NOT NULL | 통신 상태. 작업 상태와 다른 축이라 통신이 끊겨도 마지막 작업 상태를 잃지 않습니다 |
| `control_mode` | text NOT NULL | 원격, 로컬. 로컬이면 MES가 시작을 지시하지 않습니다 |
| `since_at` | ops.factory_ts NOT NULL | 현재 상태 시작 공장 시각. 체류 시간 표시에 씁니다 |
| `last_seq` | bigint NOT NULL | MES가 받은 마지막 일련번호. 빈틈 검사와 복구 때 어디까지 받았는지 정합니다 |

## eqp.pm_schedules

정비 일정. Track-in의 PM 도래 조건을 여기서 읽습니다.

소유 모듈: EQP · 쓰는 주체: mes · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `pm_id` | bigint NOT NULL | 정비 건 번호. 완료 처리 대상을 가리킵니다 |
| `equipment_id` | smallint NOT NULL | 정비 대상 설비. Track-in이 이 값으로 도래 여부를 봅니다 |
| `due_at` | ops.factory_ts NOT NULL | 정비 기한 공장 시각. 지나면 신규 Track-in을 막습니다 |
| `done_at` | ops.factory_ts | 완료 공장 시각. NULL이면 미완료 |

## eqp.state_events

설비 상태 이력. 가동률과 과거 시점 설비 상태를 재현합니다.

소유 모듈: EQP · 쓰는 주체: mes · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `event_id` | bigint NOT NULL | 이력 순서. 같은 시각 변경의 앞뒤를 정합니다 |
| `equipment_id` | smallint NOT NULL | 상태가 바뀐 설비. 설비별 가동률 계산의 묶음 키입니다 |
| `at` | ops.factory_ts NOT NULL | 상태가 바뀐 공장 시각. 다음 행까지가 이 상태의 구간입니다 |
| `status` | text NOT NULL | 바뀐 뒤 상태. 다음 행까지의 구간이 이 상태입니다 |
| `reason_code` | text | 비가동 사유. 정지 시간을 원인별로 묶어 봅니다 |
| `txn_no` | bigint | 이 변경을 만든 거래. 없는 경우도 있습니다 |

## eqp.tool_changes

금형 장착 이력. F1 범위 쿼리의 시작점입니다. 설비에 금형 하나, 금형은 설비 하나를 EXCLUDE로 강제합니다.

소유 모듈: EQP · 쓰는 주체: mes · 보존: 영구. 추적 근거

| 열 | 형식 | 이유 |
|---|---|---|
| `change_id` | bigint NOT NULL | 교체 건 번호. 탈착 시각을 기록할 대상을 가리킵니다 |
| `equipment_id` | smallint NOT NULL | 장착 설비. 범위 쿼리가 설비의 현재 금형을 찾습니다 |
| `tool_id` | integer NOT NULL | 장착 금형. 어느 금형으로 만든 코일인지 가르는 값입니다 |
| `changed_at` | ops.factory_ts NOT NULL | 장착 공장 시각. 범위 시작 쿼리의 입력입니다 |
| `removed_at` | ops.factory_ts | 탈착 공장 시각. NULL이면 현재 장착 |
| `valid` | int8range | 겹침 검사용 장착 구간. 설비 하나에 금형 하나를 EXCLUDE로 강제합니다 |
| `actor` | text NOT NULL | 교체 작업자. 등록 누락이 어디서 났는지 추적합니다 |
| `reason_code` | text NOT NULL | 교체 사유. 정기, 파손 구분 |
| `change_request_id` | bigint | 연결된 변경 요청. 현행은 NULL 허용, 재발 방지를 켜면 필수로 검사합니다. F1 비교를 위해 NOT NULL로 두지 않습니다 |

## eqp.tools

금형 대장과 누적 타수. 타수가 계속 바뀌는 운영 자산이라 기준정보가 아니라 설비 스키마에 둡니다. 타수 한도는 이 표가 아니라 관리계획 연결에 있습니다.

소유 모듈: EQP · 쓰는 주체: mes · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `tool_id` | integer NOT NULL | 내부 키. 실적과 표본이 금형을 가리켜 교체 전후 측정을 구분합니다 |
| `tool_code` | text NOT NULL | 금형 번호. 예 DIE-C2-B |
| `tool_type` | text NOT NULL | 금형 종류. 표본 계획 대상 판단에 씁니다 |
| `strokes_used` | bigint NOT NULL | 누적 타수. Track-out 때 코일 시트 수만큼 늘고 금형 행 잠금 안에서만 바뀝니다 |
| `status` | text NOT NULL | 보관, 장착, 폐기. 폐기 금형의 장착을 전이표가 막습니다 |

## inv.allocations

출고 할당. 재고 단위당 점유 중인 할당 1건을 부분 UNIQUE로 강제해 이중 점유를 막습니다.

소유 모듈: WMS · 쓰는 주체: wms · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `allocation_id` | bigint NOT NULL | 내부 키. 출하 확정이 이 번호를 가리킵니다 |
| `inv_unit_id` | bigint NOT NULL | 할당된 재고 단위. active 나 picked 행은 단위당 하나뿐입니다(INV-A1) |
| `order_id` | bigint NOT NULL | 어느 출고 요청을 위한 할당인지. 요청이 닫히기 전까지 묶입니다 |
| `status` | text NOT NULL | active(잡음), picked(피킹), shipped(출하), cancelled(취소). 전이는 상태 전이표가 정합니다 |
| `created_at` | ops.factory_ts NOT NULL | 할당한 공장 시각. 오래된 할당이 풀리지 않는지 봅니다 |
| `updated_at` | ops.factory_ts NOT NULL | 마지막으로 바뀐 공장 시각. 피킹과 출하 시각을 찾는 기준입니다 |

## inv.inbound_notices

입고 예정(ASN). 공급사가 트럭이 오기 전날 알려 주는 자재, lot 수, 수량, 도착 예정 시각입니다. 실제 입고 때 이 예정과 대조합니다.

소유 모듈: WMS · 쓰는 주체: wms · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `notice_id` | bigint NOT NULL | 내부 키. 입고 거래가 이 번호로 예정을 닫습니다 |
| `notice_code` | text NOT NULL | 예정 번호. 외부 문서와 대조하는 값이고 중복 접수를 막습니다 |
| `material_id` | smallint NOT NULL | 들어올 자재. 입고 lot 의 자재가 이 값과 같아야 합니다 |
| `lot_count` | integer NOT NULL | 들어올 lot 수. 실제로 받은 lot 수와 비교합니다 |
| `qty_per_lot` | numeric(14,3) NOT NULL | lot 하나의 수량. 실제 수량과 비교합니다 |
| `eta` | ops.factory_ts NOT NULL | 도착 예정 공장 시각. 입고 예정 화면이 이 순서로 보여 줍니다 |
| `created_at` | ops.factory_ts NOT NULL | 예정을 받은 공장 시각. 하루 전 통보인지 확인합니다 |
| `status` | text NOT NULL | open(기다리는 중), received(입고 완료), cancelled(취소). 열린 예정만 화면에 보입니다 |
| `lots_received` | integer NOT NULL | 지금까지 도착해 입고 처리된 lot 수. lot_count 에 닿으면 상태가 received 로 바뀝니다. 화면의 3개 중 2개 도착이 이 값입니다 |

## inv.inventory_units

창고 재고 단위. 입고한 자재 lot(raw)과 창고 슬롯의 완성 트레이 lot(fg) 하나가 한 행이고, 위치는 한 칸이라 재고 단위당 위치 1개가 구조로 보장됩니다. 에이징 랙은 재고로 세지 않습니다.

소유 모듈: WMS · 쓰는 주체: wms · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `inv_unit_id` | bigint NOT NULL | 내부 키. 할당과 장부가 가리킵니다 |
| `unit_kind` | text NOT NULL | raw(입고 자재 lot) 또는 fg(완성 트레이 lot). 어느 칸이 채워지는지 정합니다 |
| `unit_id` | bigint | raw 의 자재 lot(wip.material_lots). fg 는 NULL 이고 열린 행은 자재 lot 당 하나입니다 |
| `lot_id` | bigint | fg 의 트레이 lot(wip.lots). raw 는 NULL 이고 열린 행은 lot 당 하나입니다(INV-L5) |
| `material_id` | smallint | raw 의 자재. 먼저 만료되는 lot 부터 쓰는(FEFO) 목록을 자재별로 찾습니다. fg 는 NULL |
| `qty` | numeric(14,3) NOT NULL | 수량. 자재 lot 은 통째로 한 단위로 다루고 트레이는 셀 수입니다 |
| `uom` | text NOT NULL | 수량 단위. 자재 대장의 단위나 셀 개수(ea)입니다 |
| `stock_status` | text NOT NULL | quality(검사 중), available(쓸 수 있음), blocked(막힘), issued(라인에 불출). 전이는 상태 전이표가 정합니다 |
| `location_id` | integer | 지금 놓인 위치 한 곳. 불출된 자재는 라인 사이드이거나 NULL 입니다 |
| `available_since` | ops.factory_ts | 쓸 수 있게 된 공장 시각. 같은 만료일 사이의 순서에 씁니다 |
| `opened_at` | ops.factory_ts NOT NULL | 재고로 잡힌 공장 시각. 입고나 창고 슬롯 도착 시각입니다 |
| `closed_at` | ops.factory_ts | 재고에서 빠진 공장 시각. 열린 행만 부분 인덱스에 남습니다 |
| `close_reason` | text | 닫은 이유(shipped, returned, consumed, scrapped, adjusted). 닫은 행에만 값이 있습니다 |

## inv.outbound_orders

출고 요청. 할당이 무엇을 위한 것인지 묶습니다. ERP stub 파일이 입력입니다.

소유 모듈: WMS · 쓰는 주체: wms · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `order_id` | bigint NOT NULL | 요청 번호. 할당과 출하가 묶이는 기준입니다 |
| `customer_id` | smallint NOT NULL | 받는 고객. 고객 통보 목록의 묶음입니다 |
| `product_id` | smallint NOT NULL | 요청 제품. 제품이 다른 재고를 할당하지 않게 합니다 |
| `required_grade` | text | 고객 요구 등급. 출고 규칙의 첫 조건입니다 |
| `qty_required` | integer NOT NULL | 요구 수량. 할당 합계와 비교해 충족 여부를 봅니다 |
| `status` | text NOT NULL | 열림, 종료, 취소. 할당 대상 요청만 고릅니다 |
| `created_at` | ops.factory_ts NOT NULL | 생성 공장 시각. 오래된 요청부터 처리하는 순서 입력입니다 |

## inv.reconciliation_diffs

재고 대사 불일치 목록. WMS 위치와 MCS 위치를 나란히 두어 누가 틀렸는지 사람이 판단합니다.

소유 모듈: WMS · 쓰는 주체: wms · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `diff_id` | bigint NOT NULL | 내부 키. 화면 목록의 순서입니다 |
| `run_id` | bigint NOT NULL | 어느 대사에서 찾았는지. 같은 문제가 매번 다시 나오는지 봅니다 |
| `inv_unit_id` | bigint NOT NULL | 어긋난 재고 단위. 단위 이력 화면으로 이어집니다 |
| `kind` | text NOT NULL | location_mismatch(위치 다름), issued_without_use(불출했는데 쓴 기록 없음), use_without_issue(쓴 기록은 있는데 불출 없음), other |
| `wms_location_id` | integer | WMS 가 알던 위치. 두 위치를 나란히 보여 줍니다 |
| `mcs_location_id` | integer | MCS 가 알던 위치. 자재 비교에는 NULL 입니다 |
| `note` | text NOT NULL | 사람이 읽을 설명. 어느 쪽이 틀렸을 가능성이 큰지 적습니다 |

## inv.reconciliation_runs

재고 대사 실행. 8 공장 시간마다, 그리고 장애 복구 뒤에 반드시 돕니다(WMS 판정표 R8).

소유 모듈: WMS · 쓰는 주체: wms · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `run_id` | bigint NOT NULL | 내부 키. 불일치 목록이 가리킵니다 |
| `run_at` | ops.factory_ts NOT NULL | 대사를 시작한 공장 시각. 다음 대사 시각을 구하는 기준입니다 |
| `trigger_kind` | text NOT NULL | periodic(정기), recovery(장애 복구 뒤), manual(사람이 시작). 복구 뒤 대사가 빠지지 않았는지 봅니다 |
| `checked` | integer NOT NULL | 비교한 재고 단위 수. 0건 통과와 안 돈 것을 구분합니다 |
| `diffs` | integer NOT NULL | 찾은 불일치 수. 불일치 목록의 행 수와 같아야 합니다 |

## inv.shipment_items

출하 셀 목록. 위치 분류의 출하 판정과 고객 통보 수량이 여기서 나옵니다. 셀은 한 번만 출하됩니다.

소유 모듈: WMS · 쓰는 주체: wms · 보존: 데모 전체 보존. 실공장 가정 10년

| 열 | 형식 | 이유 |
|---|---|---|
| `shipment_id` | bigint NOT NULL | 소속 출하. 출하별 셀 수가 통보 수량이 됩니다 |
| `cell_id` | bigint NOT NULL | 출하된 셀. UNIQUE로 이중 출하를 막습니다 |

## inv.shipments

출하 머리. 고객 통보 목록의 단위입니다.

소유 모듈: WMS · 쓰는 주체: wms · 보존: 데모 전체 보존. 실공장 가정 10년

| 열 | 형식 | 이유 |
|---|---|---|
| `shipment_id` | bigint NOT NULL | 출하 번호. 셀 목록과 고객 통보가 가리킵니다 |
| `shipment_code` | text NOT NULL | 출하 문서 번호. 외부 문서와 대조하는 값입니다 |
| `order_id` | bigint NOT NULL | 원 출고 요청. 요청과 실제 출하를 대조합니다 |
| `customer_id` | smallint NOT NULL | 받은 고객. 출하 뒤 Hold가 나면 통보 대상이 됩니다 |
| `shipped_at` | ops.factory_ts NOT NULL | 출하 공장 시각. 영향 범위의 출하 구간 판단에 씁니다 |
| `soc_pct` | numeric(4,1) NOT NULL | 출하 SOC. 출하 게이트 값입니다 |
| `txn_no` | bigint | Ship 거래. 장부에서 출하 사실을 찾습니다 |

## inv.stock_ledger

재고 변동 장부. 재고 단위의 과거 위치와 상태를 재현합니다. 추가 전용이고 같은 트랜잭션에서 재고 행과 함께 쓰입니다.

소유 모듈: WMS · 쓰는 주체: wms · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `ledger_id` | bigint NOT NULL | 내부 순번. 같은 시각 안의 순서를 정합니다 |
| `inv_unit_id` | bigint NOT NULL | 변동이 난 재고 단위. 단위별 이력의 앞 칸입니다 |
| `kind` | text NOT NULL | receipt, qc_pass, qc_fail, issue, putaway, block, unblock, allocate, ship, adjust, consume, reopen, unallocate. 무슨 일이 있었는지 가릅니다. consume 은 라인이 다음 lot 으로 넘어가 앞 lot 을 다 쓴 것으로 닫을 때, reopen 은 그렇게 닫은 lot 을 라인이 아직 갖고 있어 다시 선언해 도로 열 때, unallocate 는 출하 할당이 취소될 때입니다 |
| `qty_delta` | numeric(14,3) NOT NULL | 수량 변화. 상태나 위치만 바뀌면 0 입니다 |
| `from_status` | text | 변동 전 재고 상태. 상태가 안 바뀌거나 처음이면 NULL 입니다 |
| `to_status` | text | 변동 뒤 재고 상태. 그 시각의 상태를 되짚는 값입니다 |
| `from_location_id` | integer | 변동 전 위치. 처음이거나 위치가 안 바뀌면 NULL 입니다 |
| `to_location_id` | integer | 변동 뒤 위치. 위치 이력을 되짚는 값입니다 |
| `occurred_at` | ops.factory_ts NOT NULL | 변동 공장 시각. 과거 재고 조회와 선입선출(FEFO) 사후 점검이 이 시각을 씁니다 |
| `txn_no` | bigint | 이 변동을 만든 거래. 장부와 잇고 시스템 변동은 NULL 일 수 있습니다 |

## mcs.carrier_placements

트레이의 물리 위치 이력. 트레이 하나는 한 곳에, 한 곳에는 트레이 하나만 EXCLUDE로 강제합니다. 채널 조회의 입력입니다.

소유 모듈: MCS · 쓰는 주체: mcs · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `placement_id` | bigint NOT NULL | 내부 키. 자연키가 시간 구간을 포함해 길어서 둡니다 |
| `carrier_id` | integer NOT NULL | 놓인 트레이. EXCLUDE의 앞 칸입니다 |
| `location_id` | integer NOT NULL | 놓인 위치. 랙 위치면 채널을 구하는 입력입니다 |
| `from_at` | ops.factory_ts NOT NULL | 도착 공장 시각. 트레이가 그 채널에 꽂힌 구간의 시작입니다 |
| `to_at` | ops.factory_ts | 떠난 공장 시각. NULL이면 지금 있는 곳입니다 |
| `valid` | int8range | 겹침 검사용 구간. 두 시각 칸에서 자동 계산해 어긋나지 않습니다 |

## mcs.locations

물리 위치 대장. 에이징 랙은 공정 위치이고 창고 슬롯만 WMS 구역을 가집니다.

소유 모듈: MCS · 쓰는 주체: migration · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `location_id` | integer NOT NULL | 내부 키. 재고와 배치가 가리켜 코드 변경에 흔들리지 않습니다 |
| `location_code` | text NOT NULL | 현장 표기. 스캔 값과 대조합니다 |
| `location_kind` | text NOT NULL | 위치 종류. 재고로 셀지 공정 위치인지 가릅니다. 0026 에서 원료 칸, 검사 대기 칸, 격리 칸, 라인 사이드가 더해졌습니다 |
| `wms_zone` | text | 창고 구역 4종. 창고 슬롯과 원료, 검사 대기, 격리 칸에만 값이 있고 종류와 구역이 짝을 이룹니다 |
| `equipment_id` | smallint | 이 위치를 가진 설비. 랙 위치에서 충방전 랙을 찾습니다 |

## mcs.transport_jobs

운반 작업. 공정 내 이동은 MES가, 창고 입출고는 WMS가 요청하고 MCS가 배정합니다. 트레이당 활성 작업 1건입니다.

소유 모듈: MCS · 쓰는 주체: mcs · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `job_id` | bigint NOT NULL | 작업 번호. 이벤트와 로봇 메시지가 가리킵니다 |
| `carrier_id` | integer NOT NULL | 옮길 트레이. 활성 작업 UNIQUE의 키입니다 |
| `from_location_id` | integer NOT NULL | 출발 위치. 물리 위치와 다르면 작업을 시작하지 않습니다 |
| `to_location_id` | integer NOT NULL | 도착 위치. 이동 중 Hold면 격리 위치로 바뀝니다(F-W4) |
| `priority` | smallint NOT NULL | 우선순위. RTD 규칙 입력입니다 |
| `requested_by` | text NOT NULL | 요청 모듈. 공정 이동과 창고 이동을 가릅니다 |
| `vehicle_equipment_id` | smallint | 배정된 로봇이나 크레인. 로봇 고장 때 재배정 대상을 찾습니다 |
| `status` | text NOT NULL | 작업 상태. 전이표로 완료 뒤 되돌림을 막습니다 |
| `requested_at` | ops.factory_ts NOT NULL | 요청 공장 시각. 대기 시간 계산에 씁니다 |
| `finished_at` | ops.factory_ts | 종료 공장 시각. 운반 시간 통계에 씁니다 |

## mdm.boms

공정별 투입 자재. Track-in의 BOM 자재 일치 조건이 여기서 나옵니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `product_id` | smallint NOT NULL | 대상 제품. 제품마다 자재가 다릅니다 |
| `op_id` | smallint NOT NULL | 자재를 넣는 공정. Track-in이 공정별 필요 자재를 찾습니다 |
| `material_id` | smallint NOT NULL | 넣어야 하는 자재. 투입 lot의 자재와 대조합니다 |
| `qty_per` | numeric(12,4) NOT NULL | 단위당 사용량. 소비 수량 검증에 씁니다 |
| `valid_from` | ops.factory_ts NOT NULL | 이 시각부터 유효합니다. 변경 건 시행일과 같아야 하고 시점 조회의 아래 경계입니다 |
| `valid_to` | ops.factory_ts | 이 시각에 효력이 끝납니다. NULL이면 현재 버전이고 닫기에도 승인 건이 필요합니다 |
| `valid` | int8range | 겹침 검사와 시점 조회용 범위 |
| `change_request_id` | bigint NOT NULL | 이 버전을 만든 승인 건. 누가 왜 바꿨는지 찾는 근거입니다 |
| `closed_change_request_id` | bigint | 이 버전을 닫은 승인 건. 닫기도 승인 없이 못 하게 합니다 |

## mdm.characteristics

측정 항목 대장. 규격, 표본 계획, 측정값이 같은 이름을 쓰게 FK로 묶습니다. burr_um 오타가 조용한 표본 누락이 되는 일을 막습니다.

소유 모듈: MES · 쓰는 주체: migration · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `characteristic` | text NOT NULL | 측정 항목 코드. 예 burr_um |
| `uom` | text NOT NULL | 측정 단위. 규격값 해석이 단위에 달려 있습니다 |
| `label_ko` | text NOT NULL | 화면에 보이는 한국어 이름. 코드만 보여 주지 않으려고 둡니다 |

## mdm.control_plan_links

표본 일정을 만드는 설비-금형 연결. F1에서 빠지는 행입니다. 시간 FK가 계획보다 오래 사는 연결을 막습니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `link_id` | integer NOT NULL | 내부 키. tool_id가 NULL일 수 있어 자연키를 PK로 못 씁니다 |
| `plan_id` | integer NOT NULL | 연결할 표본 계획. 시간 FK의 대상입니다 |
| `equipment_id` | smallint NOT NULL | 표본을 받을 설비. 이 행이 없으면 일정이 생기지 않습니다 |
| `tool_id` | integer | 대상 금형. 금형이 없는 공정은 NULL. 금형 교체 때 이 행이 있어야 정기 표본이 생깁니다 |
| `valid_from` | ops.factory_ts NOT NULL | 이 시각부터 유효합니다. 변경 건 시행일과 같아야 하고 시점 조회의 아래 경계입니다 |
| `valid_to` | ops.factory_ts | 이 시각에 효력이 끝납니다. NULL이면 현재 버전이고 닫기에도 승인 건이 필요합니다 |
| `valid` | int8range NOT NULL | 겹침 검사와 시간 FK용 범위 |
| `change_request_id` | bigint NOT NULL | 이 버전을 만든 승인 건. 누가 왜 바꿨는지 찾는 근거입니다 |
| `closed_change_request_id` | bigint | 이 버전을 닫은 승인 건. 닫기도 승인 없이 못 하게 합니다 |

## mdm.control_plans

표본 계획 버전. 무엇을 잴지 정합니다. 설비와 금형 연결은 control_plan_links에 있습니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `plan_id` | integer NOT NULL | 계획 키. 시간 PK의 앞 칸이고 연결 행의 시간 FK 대상입니다 |
| `op_id` | smallint NOT NULL | 대상 공정. 공정 요구 표와 대조해 계획 누락을 찾습니다 |
| `characteristic` | text NOT NULL | 측정 항목. 공정마다 재는 값이 다릅니다 |
| `version` | integer NOT NULL | 변경 때 올라가는 번호. 사람이 버전을 구분하는 값입니다 |
| `valid_from` | ops.factory_ts NOT NULL | 이 시각부터 유효합니다. 변경 건 시행일과 같아야 하고 시점 조회의 아래 경계입니다 |
| `valid_to` | ops.factory_ts | 이 시각에 효력이 끝납니다. NULL이면 현재 버전이고 닫기에도 승인 건이 필요합니다 |
| `valid` | int8range NOT NULL | 겹침 검사와 시간 FK용 범위 |
| `change_request_id` | bigint NOT NULL | 이 버전을 만든 승인 건. 누가 왜 바꿨는지 찾는 근거입니다 |
| `closed_change_request_id` | bigint | 이 버전을 닫은 승인 건. 닫기도 승인 없이 못 하게 합니다 |

## mdm.customers

가상 고객. 출하와 고객 통보가 참조합니다. 실제 회사 이름을 넣지 않습니다.

소유 모듈: MES · 쓰는 주체: migration · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `customer_id` | smallint NOT NULL | 내부 키. 출하와 통보가 가리킵니다 |
| `customer_code` | text NOT NULL | 출하 문서 코드. 작업 지시 파일에 쓰이는 외부 값입니다 |
| `name_ko` | text NOT NULL | 표시 이름. 가상 이름만 씁니다 |

## mdm.edge_rules

허용 계보 문법. process-units 3장의 경로만 등록합니다. 코일이 셀로 바로 가는 잘못된 간선을 FK로 막습니다.

소유 모듈: MES · 쓰는 주체: migration · 보존: 스키마와 같은 수명

| 열 | 형식 | 이유 |
|---|---|---|
| `parent_rank` | smallint NOT NULL | 부모 종류. CHECK로 항상 자식보다 앞 공정입니다 |
| `child_rank` | smallint NOT NULL | 자식 종류. material_edges가 복합 FK로 이 표를 참조합니다 |

## mdm.equipment

설비 대장. 탱크도 설비입니다. 상태는 eqp 스키마에 따로 두어 이 표는 바뀌지 않게 합니다.

소유 모듈: MES · 쓰는 주체: migration · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `equipment_id` | smallint NOT NULL | 내부 키. smallint로 실적 행을 줄이고 장부와 실적이 가리킵니다 |
| `equipment_code` | text NOT NULL | 설비 번호. txn_id 앞부분이고 화면에 보이는 외부 값입니다 |
| `equipment_type` | text NOT NULL | 5유형. 대수는 설정이고 코드는 유형만 알게 하려고 둡니다 |
| `pole` | text | 극별 설비의 극(C 음극, A 양극). 공용 설비는 NULL입니다 |
| `slot_count` | integer NOT NULL | 동시에 물건을 받을 수 있는 자리 수. 슬롯 범위 검증에 씁니다 |

## mdm.equipment_capabilities

설비 자격. 어떤 설비가 언제부터 어떤 공정을 할 수 있는지. Track-in 설비 자격 조건과 누락 검사의 입력입니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 영구. 과거 판정 재현에 필요

| 열 | 형식 | 이유 |
|---|---|---|
| `equipment_id` | smallint NOT NULL | 자격을 가진 설비. Track-in이 이 설비로 찾습니다 |
| `op_id` | smallint NOT NULL | 수행 가능한 공정. 누락 검사가 공정에서 설비로 펼칠 때 씁니다 |
| `valid_from` | ops.factory_ts NOT NULL | 시행 공장 시각. 변경 요청의 effective_at과 같아야 합니다 |
| `valid_to` | ops.factory_ts | 종료 공장 시각. NULL이면 현재 유효 |
| `valid` | int8range | 겹침 검사와 시점 조회용 범위. 두 값에서 자동 계산해 어긋나지 않습니다 |
| `change_request_id` | bigint NOT NULL | 이 버전을 만든 승인 건. 누가 왜 바꿨는지 찾는 근거입니다 |
| `closed_change_request_id` | bigint | 이 버전을 닫은 승인 건. 닫기도 승인 없이 못 하게 합니다 |

## mdm.grade_bins

셀 등급 구간 버전. P23 Track-out 에서 MES 가 합격 셀마다 용량, ACIR, K 로 등급을 매깁니다. 시점 조회로 그때의 구간을 재현합니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 영구. 등급 재현 근거

| 열 | 형식 | 이유 |
|---|---|---|
| `grade_bin_id` | integer NOT NULL | 버전 행 키. 등급 구간 한 버전을 가리킵니다 |
| `grade` | character(1) NOT NULL | 등급 글자 A, B, C. 같은 등급의 유효 버전은 하나뿐입니다 |
| `rank` | smallint NOT NULL | 판정 순서. 낮은 순서부터 조건을 모두 만족하는 첫 등급을 줍니다. 아무것도 맞지 않으면 마지막 순서 |
| `min_discharge_ah` | double precision | 방전 용량 하한(Ah, P18 최신 값). NULL 이면 이 조건이 없습니다. P18 값이 없는 셀은 등급을 받지 않고 보류됩니다(values_extra.grade_withheld) |
| `max_acir_mohm` | double precision | ACIR 상한(mOhm, P22 최신 값). NULL 이면 이 조건이 없습니다. 값이 없는 셀은 Task 7 전까지만 통과하고, 그 뒤에는 등급을 보류합니다(GradeRule.AcirKRequired) |
| `max_k_value` | double precision | K 값 상한(mV/day, P22 최신 값). NULL 이면 이 조건이 없습니다. 값이 없는 셀은 Task 7 전까지만 통과하고, 그 뒤에는 등급을 보류합니다(GradeRule.AcirKRequired) |
| `valid_from` | ops.factory_ts NOT NULL | 이 시각부터 유효합니다. 변경 건 시행일과 같아야 하고 시점 조회의 아래 경계입니다 |
| `valid_to` | ops.factory_ts | 이 시각에 효력이 끝납니다. NULL이면 현재 버전이고 닫기에도 승인 건이 필요합니다 |
| `valid` | int8range | 겹침 검사와 시점 조회용 범위 |
| `change_request_id` | bigint NOT NULL | 이 버전을 만든 승인 건. 누가 왜 바꿨는지 찾는 근거입니다 |
| `closed_change_request_id` | bigint | 이 버전을 닫은 승인 건. 닫기도 승인 없이 못 하게 합니다 |

## mdm.master_change_requests

기준정보 변경 요청과 승인. F1 유출 원인을 막는 재발 방지 장치이고, 소급 시행을 막아 과거 판정을 재현할 수 있게 합니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 영구. 기준정보 이력의 근거

| 열 | 형식 | 이유 |
|---|---|---|
| `change_request_id` | bigint NOT NULL | 변경 건 번호. 버전 행이 이 값을 참조해 누가 승인했는지 찾습니다 |
| `object_type` | text NOT NULL | 바꾸는 기준정보 종류. 영향 검사 규칙을 고르는 값입니다 |
| `object_ref` | text NOT NULL | 바꾸는 대상의 코드. 예 DIE-C2-B |
| `requested_by` | text NOT NULL | 요청자. 승인자와 같으면 CHECK로 막습니다 |
| `requested_at` | ops.factory_ts NOT NULL | 요청 공장 시각. 대기 시간 계산에 씁니다 |
| `impact_json` | jsonb NOT NULL | 영향 설비 목록과 누락 검사 결과. 형태가 변경 종류마다 달라 jsonb입니다 |
| `approved_by` | text | 승인자. 승인 상태와 함께만 값이 있습니다 |
| `approved_at` | ops.factory_ts | 승인 공장 시각. 시행일이 이보다 앞서면 CHECK로 막습니다 |
| `effective_at` | ops.factory_ts | 시행 공장 시각. 버전 행의 valid_from과 같아야 합니다 |
| `status` | text NOT NULL | 요청 상태. approved만 버전 행을 만들 수 있습니다 |

## mdm.materials

자재 대장. BOM과 입고 lot이 참조합니다.

소유 모듈: MES · 쓰는 주체: migration · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `material_id` | smallint NOT NULL | 내부 키. BOM과 입고 lot이 가리킵니다 |
| `material_code` | text NOT NULL | 자재 코드. 공급사 문서와 BOM을 잇는 외부 값입니다 |
| `material_kind` | text NOT NULL | 활물질, 분리막처럼 BOM 자재 일치 검사가 쓰는 구분 |
| `shelf_life_days` | integer | 유효 기간. FEFO와 만료 자재 투입 금지에 씁니다 |
| `uom` | text NOT NULL | 단위. 숫자만 보고 kg과 m를 혼동하지 않게 합니다 |

## mdm.op_characteristics

공정마다 무엇을 재는지와 누가 어떤 규칙으로 판정하는지. 측정값, 규격, INV-M7 이 (공정, 특성) 쌍으로 만나게 합니다. 공정당 측정 하나라는 옛 가정을 풉니다.

소유 모듈: MES · 쓰는 주체: migration · 보존: 스키마와 같은 수명

| 열 | 형식 | 이유 |
|---|---|---|
| `op_id` | smallint NOT NULL | 공정. 셀 측정이 있는 공정만 행이 있습니다 |
| `characteristic` | text NOT NULL | 특성 이름. 보조 슬롯 값은 cell_results.values_extra 에 이 이름을 키로 저장합니다 |
| `area` | text NOT NULL | 값이 있는 곳. cell 은 셀 블록 슬롯, summary 는 그 공정의 Summary 칸(실행당 한 값, qual.run_measurements), derived 는 PLC 에 없고 MES 가 계산하는 값 |
| `slot` | smallint | area 안의 자리. cell 은 0(값)~4(보조4), summary 는 1~8, derived 는 NULL. PlcUnits.CellSlots 와 같아야 합니다 |
| `judged_by` | text NOT NULL | 판정 주체. equipment 는 Track-in 응답의 규격으로 설비가, mes 는 Track-out 에서 MES 가, record 는 판정 없이 기록만 |
| `rule` | text | 판정 규칙. limit 은 규격 하한·상한, ocv_drop 은 트레이 중앙값 대비 OCV 강하. record 는 NULL |
| `ng_reason` | text | 이 특성이 NG 를 낼 때의 사유. cell·derived 는 셀 폐기 사유(scrap), summary 는 lot 에 거는 Hold 사유(hold, 0016). record 는 NULL |
| `required` | text | MES 판정 요약이 Track-out 에 꼭 있어야 하는지. every_run 은 실행마다, cathode 는 양극 설비(pole C)에서만, group_first 는 건조 묶음에서 처음 한 번. 규격 행이 있는데 빠지면 lot 에 SUMMARY_MISSING Hold(0024). NULL 은 없어도 됨 |

## mdm.operations

공정 25개. process-units 2장과 1:1입니다.

소유 모듈: MES · 쓰는 주체: migration · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `op_id` | smallint NOT NULL | P 번호의 숫자. P07이면 7. 코드와 번호가 어긋나지 않게 자동 번호를 쓰지 않습니다 |
| `op_code` | text NOT NULL | 전문과 화면에 쓰는 코드. 예 P07 |
| `name_ko` | text NOT NULL | 화면에 보이는 한국어 이름. 코드만 보여 주지 않으려고 둡니다 |
| `equipment_type` | text NOT NULL | 5유형. 다운 정책과 시나리오를 고릅니다 |
| `process_unit` | text NOT NULL | Track-in 대상 단위. 메시지 검증에 씁니다 |

## mdm.products

제품 대장. 라우트, BOM, lot이 어떤 제품인지 정합니다.

소유 모듈: MES · 쓰는 주체: migration · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `product_id` | smallint NOT NULL | 내부 키. lot과 BOM이 가리킵니다 |
| `product_code` | text NOT NULL | 화면과 작업 지시 파일에 쓰는 코드 |
| `name_ko` | text NOT NULL | 화면에 보이는 한국어 이름. 코드만 보여 주지 않으려고 둡니다 |
| `capacity_ah` | numeric(6,2) NOT NULL | 공칭 용량. 용량 판정 기준이 제품마다 달라서 둡니다 |
| `voltage_v` | numeric(4,2) NOT NULL | 공칭 전압. Wh 계산에 씁니다 |

## mdm.reason_codes

거래 사유 코드. 자유 입력을 막아 사유별 집계와 해제 권한 규칙이 가능해집니다.

소유 모듈: MES · 쓰는 주체: migration · 보존: 스키마와 같은 수명

| 열 | 형식 | 이유 |
|---|---|---|
| `reason_code` | text NOT NULL | 거래와 Hold에 저장되는 코드. 예 REC-QUAR |
| `category` | text NOT NULL | 사유 묶음. 거래 종류에 맞는 코드만 화면에 보입니다 |
| `label_ko` | text NOT NULL | 작업자가 고를 때 보는 이름 |
| `needs_approval` | boolean NOT NULL | 승인 없이 쓰면 안 되는 사유 표시. 폐기처럼 위험한 사유에 켭니다 |

## mdm.recipe_parameters

레시피 버전별 설정값과 허용 범위. 설비가 Track-in 때 보낸 레시피 체크섬을 MES가 이 행으로 계산해 맞춰 봅니다. 버전에 묶여 바뀌지 않습니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 영구. 실행이 어떤 설정으로 돌았는지의 근거

| 열 | 형식 | 이유 |
|---|---|---|
| `recipe_id` | integer NOT NULL | 레시피 버전 행. 새 설정은 새 버전 행과 새 파라미터 행으로 만듭니다 |
| `parameter` | text NOT NULL | 파라미터 이름. 영문 소문자 snake_case 이고 체크섬은 이름 순서로 계산합니다 |
| `target` | double precision NOT NULL | 설정값. 체크섬에 들어가는 값입니다 |
| `lsl` | double precision | 허용 하한. NULL 이면 하한이 없습니다 |
| `usl` | double precision | 허용 상한. NULL 이면 상한이 없습니다 |
| `uom` | text NOT NULL | 단위. 예 degC, MPa, m/min |

## mdm.recipes

레시피 버전. 허가 응답에 레시피 번호를 담고, 실적이 어떤 버전으로 돌았는지 남깁니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `recipe_id` | integer NOT NULL | 버전 하나의 키. 실적 행이 가집니다 |
| `recipe_code` | text NOT NULL | 버전을 넘어 같은 레시피를 묶는 코드 |
| `version` | integer NOT NULL | 변경 때 올라가는 번호. 메시지의 recipe_version과 대조합니다 |
| `op_id` | smallint NOT NULL | 대상 공정. Track-in이 공정의 유효 레시피를 찾습니다 |
| `valid_from` | ops.factory_ts NOT NULL | 이 시각부터 유효합니다. 변경 건 시행일과 같아야 하고 시점 조회의 아래 경계입니다 |
| `valid_to` | ops.factory_ts | 이 시각에 효력이 끝납니다. NULL이면 현재 버전이고 닫기에도 승인 건이 필요합니다 |
| `valid` | int8range | 같은 레시피의 유효 버전을 하나로 강제합니다 |
| `change_request_id` | bigint NOT NULL | 이 버전을 만든 승인 건. 누가 왜 바꿨는지 찾는 근거입니다 |
| `closed_change_request_id` | bigint | 이 버전을 닫은 승인 건. 닫기도 승인 없이 못 하게 합니다 |

## mdm.route_steps

경로의 공정 순서와 공정 간 시간 제약. Track-in이 공정 순서와 최소, 최대 대기 조건을 여기서 읽습니다.

소유 모듈: MES · 쓰는 주체: migration · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `route_id` | integer NOT NULL | 소속 경로 버전. 경로 표는 이후에 추가되며 그때 FK를 겁니다 |
| `step_no` | smallint NOT NULL | 경로 안 순서. 공정 번호와 다를 수 있어 따로 둡니다 |
| `op_id` | smallint NOT NULL | 이 순서의 공정(P 번호의 숫자). 같은 경로에 같은 공정은 한 번입니다 |
| `wait_from_op_id` | smallint | 대기 시간을 재기 시작하는 공정. 바로 앞 공정이 아닐 수 있어 칸이 필요합니다 |
| `min_wait_s` | integer | 기준 공정 Track-out 뒤 최소 시간(초). 에이징 시간 부족을 막습니다 |
| `max_wait_s` | integer | 기준 공정 Track-out 뒤 최대 시간(초). 넘으면 자동 Hold 대상입니다 |

## mdm.spec_limits

공정별 규격 버전. 시점 조회로 판정 당시 규격을 재현합니다. 겹침은 EXCLUDE가 막습니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 영구. 재판정 근거

| 열 | 형식 | 이유 |
|---|---|---|
| `spec_limit_id` | integer NOT NULL | 버전 행 키. 재판정 결과가 어떤 규격인지 가리킵니다 |
| `op_id` | smallint NOT NULL | 측정 공정. 같은 항목도 공정마다 규격이 다를 수 있습니다 |
| `characteristic` | text NOT NULL | 측정 항목. 측정값과 규격을 잇는 키입니다 |
| `lsl` | double precision | 하한. 상한만 있는 항목은 NULL |
| `usl` | double precision | 상한. burr 8µm가 여기 있습니다. 금형 타수 한도도 tool_strokes 항목의 이 칸입니다(S11) |
| `valid_from` | ops.factory_ts NOT NULL | 이 시각부터 유효합니다. 변경 건 시행일과 같아야 하고 시점 조회의 아래 경계입니다 |
| `valid_to` | ops.factory_ts | 이 시각에 효력이 끝납니다. NULL이면 현재 버전이고 닫기에도 승인 건이 필요합니다 |
| `valid` | int8range | 겹침 검사와 시점 조회용 범위 |
| `change_request_id` | bigint NOT NULL | 이 버전을 만든 승인 건. 누가 왜 바꿨는지 찾는 근거입니다 |
| `closed_change_request_id` | bigint | 이 버전을 닫은 승인 건. 닫기도 승인 없이 못 하게 합니다 |

## mdm.state_transitions

허용 상태 전이표. 상태 규칙을 코드가 아니라 데이터로 두어 트리거 하나로 검사하고 문서로 그대로 뽑습니다.

소유 모듈: MES · 쓰는 주체: migration · 보존: 스키마와 같은 수명

| 열 | 형식 | 이유 |
|---|---|---|
| `entity` | text NOT NULL | 상태를 가진 대상 이름(step_run, lot, hold). 대상마다 전이가 다릅니다 |
| `from_status` | text NOT NULL | 이전 상태. 최초 생성은 *로 적어 첫 상태도 같은 표로 검사합니다 |
| `to_status` | text NOT NULL | 다음 상태. 이 조합이 없으면 트리거가 거부합니다 |
| `note_ko` | text NOT NULL | 어떤 거래가 이 전이를 만드는지. 운영과 리뷰에서 그대로 읽습니다 |

## mdm.unit_kinds

계보에 들어가는 물건 종류와 공정 순서 등급. 등급이 계보 비순환 증명의 근거입니다. 트레이는 여기 없습니다.

소유 모듈: MES · 쓰는 주체: migration · 보존: 스키마와 같은 수명

| 열 | 형식 | 이유 |
|---|---|---|
| `unit_rank` | smallint NOT NULL | 공정 앞쪽일수록 작은 번호. 간선은 이 값이 커지는 방향으로만 갑니다 |
| `unit_kind` | text NOT NULL | 사람이 읽는 종류 이름. material_lot부터 cell까지 |
| `uom` | text NOT NULL | 수량 단위. kg, m, 장, 개가 섞이지 않게 종류별로 고정합니다 |

## oncall.call_turns

통화 안의 말 한 차례. 원문과 한국어 번역, 쓴 도구, 안전장치 개입을 남겨 나중에 검수합니다.

소유 모듈: ONCALL · 쓰는 주체: oncall · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `call_id` | bigint NOT NULL | 이 말이 속한 통화의 번호 |
| `turn_no` | integer NOT NULL | 통화 안의 차례 번호. 1부터 늘어납니다 |
| `speaker` | text NOT NULL | ai 는 AI 당직 호출기, person 은 전화 받은 사람입니다 |
| `text_original` | text NOT NULL | 실제로 오간 말 그대로. 통화 언어로 적힙니다 |
| `text_ko` | text | 한국어 번역. 통화가 끝난 뒤 채울 수 있어 이 칸만 고칠 수 있습니다 |
| `tools_used` | jsonb | 이 차례에서 AI 가 부른 도구와 결과(JSON). 도구를 안 불렀으면 비어 있습니다 |
| `guard_replaced` | boolean NOT NULL | 안전장치가 AI 말을 대체 문장으로 바꿨는지 여부 |
| `latency_ms` | integer | 사람 말이 끝나고 AI 말이 시작되기까지 걸린 밀리초 |

## oncall.calls

호출 건 안의 통화 한 통. 누구에게 어떤 언어로 걸어 어떻게 끝났는지 남깁니다.

소유 모듈: ONCALL · 쓰는 주체: oncall · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `call_id` | bigint NOT NULL | 통화의 일련 번호. 통화 턴이 이 번호로 묶입니다 |
| `page_id` | bigint NOT NULL | 이 통화가 속한 호출 건의 번호 |
| `person_id` | smallint NOT NULL | 통화로 연결된, 전화를 받은 사람의 번호 |
| `language` | text NOT NULL | 이번 통화에서 쓴 언어. 사람의 기본 언어와 다를 수 있습니다 |
| `started_wall` | timestamp with time zone NOT NULL | 통화를 건 실제 시각(벽시계) |
| `ended_wall` | timestamp with time zone | 통화가 끝난 실제 시각. 비어 있으면 통화 중입니다 |
| `outcome` | text | 통화 결과. 비어 있으면 아직 끝나지 않은 통화입니다 |
| `turn_count` | integer NOT NULL | 오간 말 차례 수. 통화 목록에서 길이를 가늠합니다 |
| `reviewed_wall` | timestamp with time zone | 사람이 통화 요약을 확인한 벽시계 시각. NULL 이면 아직 확인 전이라 운영 화면 알림에 뜹니다. 끝난 통화만 확인할 수 있습니다 |

## oncall.coverage

누가 어느 설비나 공정을 몇 번째로 받는지 정한 표. 호출 순서를 코드가 아니라 데이터로 둡니다.

소유 모듈: ONCALL · 쓰는 주체: migration · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `coverage_id` | bigint NOT NULL | 담당 범위 행의 일련 번호. 사람이 읽을 의미는 없습니다 |
| `scope_kind` | text NOT NULL | equipment 는 설비 하나, op 는 공정 하나, line 은 라인 전체입니다 |
| `scope_code` | text NOT NULL | scope_kind 에 맞는 코드. 설비 코드, 공정 코드(P01), 라인은 별표입니다 |
| `person_id` | smallint NOT NULL | 이 범위의 호출을 받는 사람의 번호 |
| `rank` | smallint NOT NULL | 호출 순서. 1 이 첫 번째, 3 이 마지막입니다 |
| `shift` | text NOT NULL | day, night, all. 0008 부터 누가 근무하는지는 근무표(oncall.roster_shifts)가 정하고 이 칸은 읽지 않습니다 |

## oncall.llm_usage

OnCall 이 Gemini 에 보낸 요청 수를 날짜와 용도별로 셉니다. AI 를 얼마나, 어디에 썼는지 화면에서 보여 주고 무료 한도를 가늠합니다.

소유 모듈: ONCALL · 쓰는 주체: oncall · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `day_start_wall` | timestamp with time zone NOT NULL | 요청을 보낸 날의 시작, 곧 호스트 현지 자정의 실제 시각(UTC 로 저장). 하루치를 한 행으로 셉니다 |
| `purpose` | text NOT NULL | answer 는 통화 중 AI 답변(도구 호출 왕복 포함), translation 은 통화 기록의 한국어 번역입니다 |
| `requests` | integer NOT NULL | 그날 그 용도로 보낸 요청 수. 실패한 요청도 셉니다 |
| `failures` | integer NOT NULL | 그중 실패하거나 시간 안에 답이 오지 않은 요청 수 |
| `last_wall` | timestamp with time zone NOT NULL | 그 용도로 마지막 요청을 보낸 실제 시각(벽시계) |

## oncall.page_events

호출 건에서 일어난 일을 시간순으로 쌓는 기록. 고치지 않고 추가만 합니다.

소유 모듈: ONCALL · 쓰는 주체: oncall · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `event_id` | bigint NOT NULL | 이벤트의 일련 번호. 쌓인 순서를 보여 줍니다 |
| `page_id` | bigint NOT NULL | 이 일이 속한 호출 건의 번호 |
| `event_wall` | timestamp with time zone NOT NULL | 일이 일어난 실제 시각(벽시계) |
| `kind` | text NOT NULL | messenger_sent, ack, call_started, call_ended, escalated, resolved 중 하나인 종류 |
| `person_id` | smallint | 이 일과 관련된 사람. 사람과 무관한 이벤트는 비어 있습니다 |
| `detail` | text | 사람이 읽을 한 줄 설명. 판단 근거를 남깁니다 |

## oncall.pages

설비 정지 하나에 호출 한 건. 같은 정지가 두 번 호출되지 않게 설비와 정지 시각이 유일합니다.

소유 모듈: ONCALL · 쓰는 주체: oncall · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `page_id` | bigint NOT NULL | 호출 건의 일련 번호. 이벤트와 통화가 이 번호로 묶입니다 |
| `equipment_code` | text NOT NULL | 멈춘 설비의 코드. 정지 알림에 실린 값 그대로입니다 |
| `op_code` | text NOT NULL | 멈춘 설비의 공정 코드. 담당 범위를 찾는 열쇠입니다 |
| `down_at` | ops.factory_ts NOT NULL | 정지가 시작된 공장 시각. 같은 정지를 다시 호출하지 않는 기준입니다 |
| `started_wall` | timestamp with time zone NOT NULL | 호출이 만들어진 실제 시각(벽시계) |
| `status` | text NOT NULL | notifying, calling, acknowledged, en_route, declined, unanswered, resolved 중 하나인 현재 단계 |
| `current_rank` | smallint NOT NULL | 지금 호출 중인 순번. 응답이 없으면 하나씩 올라갑니다 |
| `next_step_wall` | timestamp with time zone | 다음 단계(전화, 다음 사람)로 넘어갈 실제 시각 |
| `closed_wall` | timestamp with time zone | 호출이 끝난 실제 시각. 비어 있으면 진행 중입니다 |

## oncall.people

당직 호출을 받을 수 있는 사람. 통화 언어와 메신저 계정, 음성 번호를 한 곳에서 관리합니다.

소유 모듈: ONCALL · 쓰는 주체: migration · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `person_id` | smallint NOT NULL | 사람 번호. 담당 범위와 통화 기록이 이 번호로 사람을 가리킵니다 |
| `name` | text NOT NULL | 호출 때 부르는 이름. 통화 첫 인사와 메신저 문구에 그대로 들어갑니다 |
| `role` | text NOT NULL | equipment_owner 는 설비 담당, mes_manager 는 마지막에 받는 MES 관리자입니다 |
| `language` | text NOT NULL | 통화와 메신저 언어. ko, en, hu 중 하나입니다 |
| `phone` | text NOT NULL | 전화 걸 번호. 시연에서는 가짜 번호만 넣습니다 |
| `messenger_handle` | text NOT NULL | 메신저 계정 이름. 첫 알림이 여기로 나갑니다 |
| `voice_id` | text | 이 사람에게 쓰는 합성 음성 번호. 비면 언어별 기본 음성을 씁니다 |
| `language_note` | text | 언어를 바꿔 통화한 이유(예: 헝가리어 미지원으로 영어 통화). 사람 데이터는 그대로 두고 여기에만 남깁니다 |
| `zone` | text | 근무 구역. electrode, assembly, formation, shipping 은 설비 담당, line 은 MES 관리자입니다. 쉬는 사람은 같은 구역의 근무자가 대신 받습니다 |

## oncall.roster_shifts

누가 언제 근무하는지. 외부 근무표 시스템의 내보내기 파일을 사람과 시작 시각 기준으로 맞춰 둡니다.

소유 모듈: ONCALL · 쓰는 주체: oncall · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `shift_id` | bigint NOT NULL | 근무 행의 일련 번호. 사람이 읽을 의미는 없습니다 |
| `person_id` | smallint NOT NULL | 이 시간에 근무하는 사람의 번호 |
| `shift_kind` | text NOT NULL | day 는 주간 07:00~19:00, night 는 야간 19:00~다음 날 07:00 입니다(호스트 현지 시각) |
| `start_wall` | timestamp with time zone NOT NULL | 근무가 시작되는 실제 시각(벽시계, UTC 로 저장). 사람과 함께 행을 찾는 열쇠입니다 |
| `end_wall` | timestamp with time zone NOT NULL | 근무가 끝나는 실제 시각. 이 시각부터는 근무가 아닙니다 |
| `source_ref` | text NOT NULL | 근무표 시스템이 이 근무에 붙인 번호. 원본과 대조할 때 씁니다 |
| `seen_wall` | timestamp with time zone NOT NULL | 이 근무가 마지막으로 들어 있던 동기화 시각. roster_sync.synced_wall 과 같을 때만 근무로 셉니다. 최신 파일에서 빠진 근무는 지우지 않고 이렇게 꺼집니다 |

## oncall.roster_sync

근무표를 마지막으로 읽어 맞춘 기록 한 줄. 화면에 동기화 시각을 보여 근무표가 낡았는지 알게 합니다.

소유 모듈: ONCALL · 쓰는 주체: oncall · 보존: 현재값만

| 열 | 형식 | 이유 |
|---|---|---|
| `sync_id` | smallint NOT NULL | 항상 1 인 행 번호. 이 표는 한 행만 둡니다 |
| `synced_wall` | timestamp with time zone NOT NULL | 근무표 파일을 마지막으로 읽어 맞춘 실제 시각(벽시계) |
| `source_file` | text NOT NULL | 읽은 근무표 파일의 경로. 어느 파일을 읽었는지 확인합니다 |
| `shift_count` | integer NOT NULL | 그때 파일에 있던 근무 수. 파일이 비었는지 가늠합니다 |

## ops.invariant_checks

불변식 목록. DB가 직접 막는 것과 주기 점검으로 찾는 것을 한 곳에 둡니다. check_sql은 위반 행을 돌려줍니다. 시연 예상 53행은 전체 설계 기준 예상이고 지금은 M1의 37행에 WMS 8행(INV-L5, L7, A1, A2, A3, H7, W1, W2)을 더한 45행입니다.

소유 모듈: OPS · 쓰는 주체: migration · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `invariant_id` | text NOT NULL | 불변식 번호. 문서와 시험이 같은 번호를 씁니다 |
| `name_ko` | text NOT NULL | 불변식 이름. 관리자 화면과 경보 문구에 그대로 씁니다 |
| `enforced_by` | text NOT NULL | 막는 수단. 제약, 트리거, 주기 점검, 권한 중 무엇이 책임지는지 밝힙니다 |
| `cadence` | text NOT NULL | 점검 주기. 위반을 얼마나 늦게 알 수 있는지 정합니다 |
| `check_sql` | text | 위반을 찾는 쿼리. 제약으로 막는 항목도 제약 생존 확인용으로 둡니다 |

## ops.invariant_results

주기 점검 결과. 관리자 화면 첫 줄과 야간 경보의 입력입니다.

소유 모듈: OPS · 쓰는 주체: ops · 보존: 30일

| 열 | 형식 | 이유 |
|---|---|---|
| `result_id` | bigint NOT NULL | 결과 번호. 시간순 조회와 삭제 정리에 씁니다 |
| `invariant_id` | text NOT NULL | 어떤 불변식 결과인지. 추이를 불변식별로 봅니다 |
| `checked_wall` | timestamp with time zone NOT NULL | 점검 실제 시각. 최근 결과 선택과 주기 준수 확인에 씁니다 |
| `violations` | bigint | 위반 수. 0이 정상이고 NULL은 시간 초과나 오류로 검사하지 못했다는 뜻입니다 |
| `elapsed_ms` | numeric(12,1) NOT NULL | 점검 소요 시간. 점검 주기 판단 근거이고 검사 못 한 점검도 쓴 시간을 남깁니다 |

## ops.schema_migrations

적용한 마이그레이션 파일과 해시. 적용된 파일이 몰래 바뀌면 다음 실행에서 잡으려고 둡니다.

소유 모듈: OPS · 쓰는 주체: migration · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `version` | text NOT NULL | 마이그레이션 파일 이름. 이름 순서가 적용 순서이고 한 파일은 한 번만 적용됩니다 |
| `sha256` | text NOT NULL | 적용 당시 파일 내용의 SHA-256. 달라지면 실행기가 실패해 이력이 바뀌는 일을 막습니다 |
| `applied_wall` | timestamp with time zone NOT NULL | 적용한 실제 시각. 언제 스키마가 바뀌었는지 장애 분석에 씁니다 |

## ops.table_catalog

표마다 소유 모듈, 쓰는 주체, 행 수, 보존, 파티션을 둡니다. GRANT와 문서가 이 표에서 나와 서로 어긋나지 않습니다.

소유 모듈: OPS · 쓰는 주체: migration · 보존: 스키마와 같은 수명

| 열 | 형식 | 이유 |
|---|---|---|
| `table_name` | text NOT NULL | 스키마 포함 표 이름. COMMENT 검사와 린트 L3가 대조하는 키 |
| `owner_module` | text NOT NULL | 이 표의 뜻을 정하고 바꿀 책임이 있는 모듈. 장애 때 누구에게 물을지 정합니다 |
| `writers` | text NOT NULL | 쓰기 권한을 받는 역할 약칭(쉼표 목록). 이 값에서 GRANT가 생성됩니다. migration 은 앱이 쓰지 않는다는 뜻입니다 |
| `write_mode` | text NOT NULL | none, append, update. 추가 전용 표에 UPDATE가 나가지 않게 합니다 |
| `update_columns` | text | update 모드에서 고쳐도 되는 칸 목록. 칸 단위 GRANT로 바뀌어 키 칸 변경을 막습니다 |
| `rows_demo` | bigint NOT NULL | 시연 데이터 예상 행 수. ops.table_catalog 자신의 105는 전체 설계 기준 예상이고 M1 실제는 51표입니다 |
| `rows_1m` | bigint NOT NULL | 합성 100만 셀 기준 예상 행 수. 실제 행 수와 대조합니다 |
| `retention` | text NOT NULL | 보존 기간과 삭제 방식. 정리 작업의 근거입니다 |
| `partitioning` | text NOT NULL | 파티션 여부와 이유. 안 한다는 판단도 근거를 남깁니다 |

## qual.first_article_results

금형 교체 뒤 초품 측정. 2호기에 정기 표본이 없을 때 마지막 정상 확인은 이 표에서 나옵니다.

소유 모듈: QUAL · 쓰는 주체: mes · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `fa_id` | bigint NOT NULL | 측정 번호. 이력 행 키입니다 |
| `equipment_id` | smallint NOT NULL | 측정 설비. 설비 조건으로 마지막 정상 확인을 찾습니다 |
| `tool_id` | integer NOT NULL | 금형. 교체 전 측정을 빼려고 금형으로 묶습니다 |
| `measured_at` | ops.factory_ts NOT NULL | 측정 공장 시각. F1 범위 시작 후보입니다 |
| `burr_um` | double precision NOT NULL | 측정 burr. 합격 판정의 근거 값입니다 |
| `result` | text NOT NULL | 판정. PASS만 정상 확인으로 칩니다 |
| `actor` | text NOT NULL | 측정자. 측정 책임을 남깁니다 |

## qual.hold_release_roles

Hold 종류별 해제 가능 역할. 복합 FK로 권한 없는 역할의 해제를 DB가 거부합니다.

소유 모듈: QUAL · 쓰는 주체: migration · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `hold_kind` | text NOT NULL | Hold 종류. qual.holds와 복합 FK의 앞 칸입니다 |
| `actor_role` | text NOT NULL | 해제할 수 있는 역할. 복구 Hold는 교대 책임자도 풀 수 있어 종류마다 다릅니다 |

## qual.holds

Hold 행. 한 대상에 여럿이 걸릴 수 있고 모두 풀려야 진행합니다. 막을지 말지는 qual.active_holds 함수 한 곳에서만 판정합니다.

소유 모듈: QUAL · 쓰는 주체: mes · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `hold_id` | bigint NOT NULL | Hold 번호. 해제는 이 번호 기준입니다 |
| `hold_kind` | text NOT NULL | quality, equipment, recovery. 해제 권한 규칙의 기준이 됩니다 |
| `scope_kind` | text NOT NULL | 막는 대상 종류(unit, lot, equipment). 어느 칸이 채워지는지 정합니다 |
| `unit_id` | bigint | 막는 물건 키. 물건 표를 FK로 가리킵니다 |
| `lot_id` | bigint | 막는 lot. 트레이 하나만 막을 때 씁니다 |
| `equipment_id` | smallint | 막는 설비. 설비 Hold가 새 Track-in을 막습니다 |
| `reason_code` | text NOT NULL | Hold 사유 코드. 사유 대장을 FK로 가리켜 자유 입력을 받지 않습니다 |
| `placed_by` | text NOT NULL | 건 사람. 승인과 책임 기록입니다 |
| `placed_at` | ops.factory_ts NOT NULL | 건 공장 시각. 이 뒤의 Track-in은 사후 점검 대상입니다 |
| `placed_wall` | timestamp with time zone NOT NULL | 건 실제 시각. 동시성 시험에서 커밋 순서를 대조합니다 |
| `placed_txn_no` | bigint NOT NULL | Hold 거래. 장부와 잇습니다 |
| `status` | text NOT NULL | active, released. active인 행만 진행을 막습니다 |
| `released_by` | text | 푼 사람. 해제 책임을 남깁니다 |
| `released_role` | text | 푼 역할. 해제 권한 사후 점검에 씁니다 |
| `released_at` | ops.factory_ts | 푼 공장 시각. 격리 기간 계산에 씁니다 |
| `released_txn_no` | bigint | Release 거래. 장부와 잇습니다 |

## qual.run_measurements

공정 실행 하나의 요약 값(롤 로딩, 박리 표본, 에이징 온도 등)을 특성마다 한 행씩 둡니다. 롤 단위 품질을 조회하고 MES 판정과 Hold 근거를 남깁니다.

소유 모듈: QUAL · 쓰는 주체: mes · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `measured_at` | ops.factory_ts NOT NULL | 측정 공장 시각. Track-out 시각이고 INV-M7 이 이 시각의 규격으로 다시 판정합니다 |
| `run_id` | bigint NOT NULL | 이 값을 낸 공정 실행. 설비, lot, 금형을 여기서 찾습니다 |
| `op_id` | smallint NOT NULL | 공정. 실행의 공정과 같아야 합니다(fk_run_measurements_run_op, 0017). 특성과 시각을 붙인 인덱스의 앞 칸이라 SPC 조회가 빠릅니다 |
| `characteristic` | text NOT NULL | 특성 이름. mdm.op_characteristics 의 summary 행이 정한 그 공정 Summary 칸의 특성입니다 |
| `value_num` | double precision NOT NULL | 값. 특성의 기준 단위(mdm.characteristics.uom)로 Track-out 이 보낸 그대로입니다 |
| `result` | character(2) NOT NULL | MES 판정. mes 행이 있으면 그 규격으로, 없으면 기록만이라 OK입니다. NG 이면 lot 에 Hold 를 겁니다 |
| `spec_limit_id` | integer | 판정에 쓴 규격 행. 실행의 Track-in 시각에 유효한 행이고 기록만이면 NULL입니다 |

## wip.carrier_bindings

캐리어 자리와 물건의 시간 구간. 위치 1개와 자리 1개를 EXCLUDE로 강제합니다. 채널은 여기서 빼고 트레이 배치로 구합니다(spec 변경 제안).

소유 모듈: MES · 쓰는 주체: mes · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `binding_id` | bigint NOT NULL | 내부 키. 자연키가 시간 구간을 포함해 길어서 둡니다 |
| `carrier_id` | integer NOT NULL | 담은 캐리어. EXCLUDE 앞 칸이고 Track-in이 활성 물건을 찾는 키입니다 |
| `position` | smallint NOT NULL | 트레이 자리 1~24. 값 24는 설정값입니다 |
| `unit_id` | bigint NOT NULL | 담긴 물건. 스택 또는 셀 |
| `from_at` | ops.factory_ts NOT NULL | 담긴 공장 시각. 시점별 트레이 구성을 재현합니다 |
| `to_at` | ops.factory_ts | 빠진 공장 시각. NULL이면 지금 담겨 있습니다 |
| `valid` | int8range | 겹침 검사용 구간. 두 시각 칸에서 자동 계산해 어긋나지 않습니다 |

## wip.carriers

재사용 캐리어 대장. 계보가 아니라 시간 구간으로 물건과 묶입니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 영구

| 열 | 형식 | 이유 |
|---|---|---|
| `carrier_id` | integer NOT NULL | 내부 키. 재사용 트레이가 lot과 묶입니다 |
| `carrier_code` | text NOT NULL | 외부 번호. 예 T-00412 |
| `carrier_kind` | text NOT NULL | 캐리어 종류. 지금은 트레이 하나입니다 |
| `is_usable` | boolean NOT NULL | 사용 가능 여부. Track-in의 캐리어 유효성 조건입니다 |

## wip.cell_results

셀과 스택의 공정별 측정값. 표 중 가장 큽니다. 주 값은 숫자 칸에 두고 값이 2개 이상인 공정만 jsonb를 씁니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 데모 전체 보존. 정리는 파티션 DROP

| 열 | 형식 | 이유 |
|---|---|---|
| `measured_at` | ops.factory_ts NOT NULL | 측정 공장 시각. 파티션 키입니다 |
| `run_id` | bigint NOT NULL | 소속 공정 실행. 설비, 금형, 공정을 여기서 찾습니다 |
| `unit_id` | bigint NOT NULL | 측정 대상 스택 또는 셀. 셀 이력 인덱스의 앞 칸입니다 |
| `op_id` | smallint NOT NULL | 공정. 인덱스 앞 칸이라 OCV2 창 조회가 빠릅니다 |
| `result` | character(2) NOT NULL | 판정. 수율과 Commonality 입력입니다 |
| `value_num` | double precision | 주 측정값. 공정별 항목은 mdm.spec_limits가 정합니다 |
| `values_extra` | jsonb | 값이 2개 이상인 공정의 나머지 값. OCV2의 k-value, ACIR. 다른 공정은 NULL이라 행이 작습니다 |
| `curve_uri` | text | P15 충전 곡선 파일 이름. curve://설비/seq 6자리/자리 2자리 형식이고 파일은 DB 밖(FactorySim:Curves:Root 아래 gzip CSV)에 있습니다. 곡선을 쓰지 않았거나 하나라도 실패한 Track-out 은 NULL 입니다 |

## wip.cells

셀과 스택의 1:1 연결. 포장 때 셀 ID를 발행하고 스택을 잇습니다. Q6 경로의 첫 칸이고 UNIQUE가 스택 하나에 셀 하나를 보장합니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 데모 전체 보존. 실공장 가정 10년

| 열 | 형식 | 이유 |
|---|---|---|
| `cell_id` | bigint NOT NULL | 셀 키. wip.units와 같은 값입니다 |
| `stack_id` | bigint NOT NULL | 이어받은 스택. 이 값으로 코일까지 올라갑니다 |

## wip.lots

Track-in 대상 묶음. 롤과 코일은 물건 하나, 트레이는 한 번 채운 트레이 1건이라 재사용해도 실적이 섞이지 않습니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `lot_id` | bigint NOT NULL | 내부 키. 실적과 Hold가 가리킵니다 |
| `lot_code` | text NOT NULL | 외부 번호. 화면과 전문에 쓰고 조인에는 쓰지 않습니다 |
| `lot_kind` | text NOT NULL | 처리 단위(batch, roll, coil, tray). 공정이 받는 단위를 검증합니다 |
| `product_id` | smallint NOT NULL | 제품. 제품별 재공 집계와 BOM 검사에 씁니다. 제품 대장을 FK로 가리킵니다 |
| `route_id` | integer NOT NULL | 시작 때 고정한 경로 버전. 진행 중 경로가 바뀌어도 이 lot은 영향 없습니다 |
| `step_no` | smallint NOT NULL | 현재 경로 순서. Track-in 공정 일치를 이 값으로 검사합니다 |
| `status` | text NOT NULL | wait, running, done, closed. Hold는 별도 축이라 여기에 넣지 않습니다 |
| `initial_qty` | integer NOT NULL | 처음 수량. Split 복합 FK가 자식 수량과 일치를 검사합니다 |
| `qty` | integer NOT NULL | 현재 수량. 불량과 Split으로 줄고 활성 묶음 수와 일치해야 합니다 |
| `opened_at` | ops.factory_ts NOT NULL | 시작 공장 시각. lot 리드타임 계산의 시작입니다 |
| `closed_at` | ops.factory_ts | 종료 공장 시각. 열린 lot만 부분 인덱스에 남기는 기준입니다 |
| `unit_id` | bigint | 롤, 코일 lot의 물건. 트레이 lot이면 NULL이고 CHECK가 둘 중 하나를 강제합니다 |
| `carrier_id` | integer | 트레이 lot의 캐리어. 안의 셀은 carrier_bindings로 찾습니다 |
| `parent_lot_id` | bigint | Split 원본 lot. 추적 화면에서 분기를 보여 줍니다 |

## wip.material_edges

계보 간선. 소비 관계만 저장합니다. 등급이 항상 커지는 방향만 허용해 순환이 구조적으로 불가능합니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 데모 전체 보존. 실공장 가정 10년

| 열 | 형식 | 이유 |
|---|---|---|
| `parent_id` | bigint NOT NULL | 부모 물건. 정추적 인덱스의 앞 칸 |
| `child_id` | bigint NOT NULL | 자식 물건. 역추적이 PK로 올라갑니다 |
| `parent_rank` | smallint NOT NULL | 부모 종류. 복합 FK가 실제 종류와 일치를 보장합니다 |
| `child_rank` | smallint NOT NULL | 자식 종류. 위와 같습니다 |
| `txn_no` | bigint | 소비를 기록한 거래. Reversal 대상을 찾습니다 |
| `qty` | numeric(14,3) NOT NULL | 소비 수량. 코일 교체 경계의 혼합 스택에서 어느 코일이 많은지 정합니다 |
| `occurred_at` | ops.factory_ts NOT NULL | 소비 공장 시각. 코일 소비 순서를 재현합니다 |
| `reversed_txn_no` | bigint | 이 간선을 되돌린 거래. 지우지 않고 표시해 추적에서 뺍니다 |

## wip.material_lots

입고 자재 lot 부가 정보. 공급사 lot 추적과 FEFO에 필요합니다.

소유 모듈: MES · 쓰는 주체: wms · 보존: 데모 전체 보존. 실공장 가정 10년

| 열 | 형식 | 이유 |
|---|---|---|
| `unit_id` | bigint NOT NULL | wip.units의 자재 lot |
| `material_id` | smallint NOT NULL | 자재. BOM 자재 일치 검사의 입력입니다 |
| `supplier_lot` | text NOT NULL | 공급사 lot 번호. 원재료 회수 때 찾는 값입니다 |
| `received_at` | ops.factory_ts NOT NULL | 입고 공장 시각. FIFO 기준입니다 |
| `expires_at` | ops.factory_ts | 유효 기한. FEFO 정렬과 만료 투입 금지에 씁니다 |

## wip.run_inputs

Track-in이 선언한 투입 자재. BOM 자재 일치와 Hold 코일 투입 금지를 Track-in 시점에 검사합니다. 소비 간선은 Track-out에 생기므로 그 전에 막으려면 이 표가 필요합니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `run_id` | bigint NOT NULL | 공정 실행. 실행별 투입 자재를 찾습니다 |
| `input_unit_id` | bigint NOT NULL | 투입 물건. 코일, 분리막 lot, 전해액 lot |

## wip.step_results

Track-in부터 Track-out까지 한 번의 공정 실행. MES 상태 A, R, D, X를 이 행이 가집니다. W는 행이 없는 상태입니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `run_id` | bigint NOT NULL | 공정 실행 키. 이후 측정값 표가 이 값을 참조합니다 |
| `lot_id` | bigint NOT NULL | 대상 lot. 활성 실행 UNIQUE의 키라 lot 하나가 동시에 두 공정에 있지 못합니다 |
| `op_id` | smallint NOT NULL | 공정. F1 쿼리의 첫 조건입니다. 공정 대장을 FK로 가리킵니다 |
| `equipment_id` | smallint NOT NULL | 실행 설비. 설비별 이용률과 공통 요인 분석에 씁니다 |
| `slot_no` | integer NOT NULL | 설비 안 자리. 활성 슬롯 UNIQUE로 이중 점유를 막습니다 |
| `rework_no` | smallint NOT NULL | 재작업 회차. 같은 공정 재실행을 구분하고 한도를 CHECK로 막습니다 |
| `run_state` | character(1) NOT NULL | A 허가, R 진행, D 완료, X 중단. 복구 조합표의 MES 상태입니다 |
| `track_in_at` | ops.factory_ts NOT NULL | 허가 공장 시각. 시간 범위 조회와 대기 시간 계산에 씁니다 |
| `started_at` | ops.factory_ts | 설비 시작 공장 시각. 시작 이벤트가 늦게 와도 설비 값을 씁니다 |
| `track_out_at` | ops.factory_ts | 종료 공장 시각. 끝난 실행(D, X)에만 값이 있습니다 |
| `qty_in` | integer NOT NULL | 투입 수량. 롤은 m, 코일은 장, 트레이는 셀입니다 |
| `qty_good` | integer | 양품 수량. 다음 공정 투입과 수율 계산에 씁니다 |
| `qty_ng` | integer | 불량 수량. 수량 보존식과 수율에 씁니다 |
| `qty_abort` | integer NOT NULL | Abort로 끊긴 수량. 수량 보존식에 들어갑니다 |
| `in_txn_no` | bigint NOT NULL | 허가 거래. UNIQUE로 같은 허가가 두 실행을 만들지 못합니다 |
| `start_txn_no` | bigint | 시작 이벤트 거래. 한 실행에 허가, 시작, 종료 거래 3건이 있어 시작 유실을 복구 때 구분합니다 |
| `out_txn_no` | bigint | 종료 거래. 종료 유실을 복구 때 구분합니다 |
| `tool_id` | integer | 사용 금형. 노칭은 CHECK로 필수입니다. F1 범위가 이 값으로 정해집니다 |
| `recipe_id` | integer NOT NULL | 사용 레시피 버전. 공정 재현과 변경 영향 분석에 씁니다 |
| `run_group_id` | bigint | 같이 투입된 배치 묶음. 진공 건조의 dry_batch_id입니다 |

## wip.unit_scraps

폐기 기록. PK로 물건당 1회입니다. 물건 표에 상태 칸을 두지 않고 이 표의 존재로 폐기를 판정해 두 곳이 어긋나지 않습니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `unit_id` | bigint NOT NULL | 폐기 물건. PK라 폐기는 1회입니다 |
| `scrapped_at` | ops.factory_ts NOT NULL | 폐기 공장 시각. 셀 보존 점검에 씁니다 |
| `reason_code` | text NOT NULL | 폐기 사유. 코드로 받아 불량 집계에 씁니다 |
| `txn_no` | bigint | 폐기 거래. 공정 NG로 자동 처리되면 Track-out 거래입니다 |

## wip.units

계보에 들어가는 모든 물건의 상위 표. 코드는 여기 한 곳에만 두고 나머지는 bigint로 참조해 간선 표를 작게 유지합니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 데모 전체 보존. 실공장 가정 10년(EU 보존 판정 R12)

| 열 | 형식 | 이유 |
|---|---|---|
| `unit_id` | bigint NOT NULL | 내부 키. 시간 순서로 증가합니다 |
| `unit_code` | text NOT NULL | 외부 번호. 예 CELL-00098123. 화면과 전문에 쓰고 조인에는 쓰지 않습니다 |
| `unit_rank` | smallint NOT NULL | 물건 종류. 간선 복합 FK의 대상이라 계보 문법 검사에 쓰입니다 |
| `born_at` | ops.factory_ts NOT NULL | 생성 공장 시각. 시간 범위 조회와 계보 순서 확인에 씁니다 |
| `born_txn_no` | bigint | 만든 거래. 초기 시드 자재는 NULL입니다 |

## wip.vessel_transfers

슬러리 탱크 이송. 탱크는 설비이고 계보 간선이 아닙니다. 이력 결측이 계보 구멍 리포트의 대상입니다.

소유 모듈: MES · 쓰는 주체: mes · 보존: 데모 전체 보존

| 열 | 형식 | 이유 |
|---|---|---|
| `transfer_id` | bigint NOT NULL | 이송 번호. 이력 행 키입니다 |
| `batch_unit_id` | bigint NOT NULL | 옮긴 슬러리 배치. 계보 구멍 점검의 키입니다 |
| `from_equipment_id` | smallint NOT NULL | 출발 설비. 어느 탱크를 거쳤는지 재현합니다 |
| `to_equipment_id` | smallint NOT NULL | 도착 설비. 탱크 체류 시간 계산의 기준입니다 |
| `transferred_at` | ops.factory_ts NOT NULL | 이송 공장 시각. 대기 시간 시작 기준입니다 |
| `qty_kg` | numeric(10,2) NOT NULL | 이송량. 배치 수량 대조에 씁니다 |
| `txn_no` | bigint NOT NULL | 기록 거래. 장부와 잇습니다 |
