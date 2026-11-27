# PLC 맵 (M0 스태커 V1, M1 설비 5유형)

> **이 문서의 주소는 모두 가상의 예시입니다.** 실제 벤더 맵이 아닙니다. 맵의 구성 방식(비트와 워드 영역, 쓰는 쪽, handshake)은 공개 자료와 현장 조사에서 재구성한 것이고 [추정], 숫자는 이 저장소의 `PlcMap`이 정의한 값입니다. 코드와 이 표가 다르면 코드가 맞고, 시험이 둘을 맞춥니다. M0 맵은 `PlcTests`가, M1 맵의 표 줄과 거부 번호표는 `PlcMapV2Tests.Docs_tables_match_the_maps`, `Docs_reject_table_matches_the_numbers`가 이 문서와 코드를 글자 그대로 비교합니다.

> **출처 표기**: `[N]` 보도·공개 기사, `[V]` 장비·소재 업체 자료나 업계 글(`[V 2차]`는 그것을 다시 옮긴 2차 자료), `[P]` 논문·특허, `[E]` 작성자 추정(`[E 계산]`은 공개 값에서 계산한 추정), `[가정]` 근거 없이 이 저장소가 정한 값, `[추정]` 간접 근거로 짐작한 것, `[미확인]` 공개 근거를 찾지 못한 것, `[확인]` 자료에서 직접 확인한 것. 표기는 사용례에서 정리한 것입니다.

**현장 관행과 같은 모양입니다.** 한국 배터리 설비의 PLC는 미쓰비시 MELSEC이 70~99 %라는 보도가 있습니다 [N, 보도 기준]. 이 맵의 네 영역(설비 비트, 호스트 비트, 설비 워드, 호스트 워드), 영역마다 쓰는 쪽 하나, 워드당 ASCII 2자, Req → 응답 쓰기 → Ack → Req 내림 → Ack 내림 핸드셰이크는 MELSEC 메모리 맵 관행(B 비트 영역의 요청·응답 비트, W 워드 영역의 데이터)과 같은 모양입니다 [추정, 배터리 전용 공개 사양 없음]. 그래서 표마다 `MELSEC` 열에 같은 주소를 디바이스 표기로 적습니다. 비트는 B + 16진 주소(비트 16 = `B10`), 워드는 W + 16진 시작 주소, 두 워드 이상이면 `W5E~WED`처럼 범위입니다(`MelsecNotation.Of`). 설비(국번)마다 B0·W0부터 센다고 둡니다 [가정: 실제 B/W 배치는 비공개]. 주소는 여전히 가상의 예시입니다.

현장에서 상위 시스템은 MELSEC과 MC 프로토콜/SLMP로 직접 붙거나, EAP를 거쳐 HSMS·메시지 버스로 MES와 이어지는 것으로 알려져 있습니다 [추정]. 이 저장소의 Gateway가 그 **EAP(Equipment Automation Program) 계층**입니다. 설비 메모리를 읽어 MES 요청으로 바꾸고, 응답을 다시 메모리에 쓰고, 스풀로 exactly-once를 지킵니다. 전송은 OPC UA입니다(`{code}.B` Boolean[32], `{code}.W` UInt16[]). 개인 개발 환경에서 시험하고 관찰하기 쉬워서 고른 전송이고, "실제 공장도 OPC UA로 통신한다"는 뜻이 아닙니다. 핸드셰이크 비트를 100~500 ms로 폴링한다는 관행 수치는 출처가 없고 [E], 우리 50 ms 구독이 틀렸다는 근거도 없습니다. 전송 계층을 분리해 SLMP 3E 어댑터로 바꿔도 같은 핸드셰이크가 돈다(`Same_cycle_over_each_transport`). SLMP는 인증이 없어 외부망에 노출하지 않는다 `[V 2차]`. 그래서 FactorySim의 SLMP 서버는 127.0.0.1에만 붙고 기본은 꺼져 있습니다(`FactorySim:Slmp:Port` 0, `docs/configuration.md`). SLMP 전송은 일괄 읽기 0401·일괄 쓰기 1401로 비트 `B0`부터 32점(비트 단위), 워드 `W0`부터 맵의 워드 수만큼(워드 단위) 읽고, 구독이 없어 비트를 50 ms마다 폴링합니다 [가정]. 읽기와 폴링은 비동기이고 SLMP 감시 시간(4초) 안에 응답이 없으면 링크 실패로 끊고 다시 붙습니다. 호스트 쓰기는 순서가 프로토콜이라 동기로 남습니다. 설비마다 3E 프레임의 국번(station) 바이트를 1부터 매겨 한 포트에서 여러 설비를 가리는 방식도 [가정]입니다. 실제 3E 연결에서 국번은 보통 0x00(자국)이고 PLC마다 IP·포트를 따로 둡니다 [추정]. 다른 국으로 가는 경로는 네트워크 번호·국번 라우팅이라 이 저장소의 쓰임과 다릅니다 [추정]. 시뮬레이터가 라인의 설비 전부를 포트 하나로 내려고 고른 단순화입니다.

OPC UA(기본), SLMP 3E, HSMS 세 전송에서 같은 핸드셰이크가 돈다(`Same_cycle_over_each_transport`). HSMS 구현은 E37 세션과 SECS-II 메시지 S1F3/4, S1F13/14, S2F41/42, S6F11/12뿐이고 GEM 준수가 아니다. 배터리 장비의 SECS/GEM 채택 비율은 공개 근거가 없다 `[미확인]`. SECS는 "PLC 이미지 터널"로 씁니다. 4영역·Req/Ack/Ng 비트·체크섬·쓰기 순서는 OPC UA·SLMP와 같고, S1F3(SVID 1 비트, 2 워드)과 S6F11(CEID 1001 "PlcImageChanged", RPTID 1 하나에 `<B 비트> <B 워드>`)이 이미지를 호스트로, S2F41(`WRITE_B`·`WRITE_W`, 파라미터 `ADDR` U2·`DATA` B)이 호스트 쓰기를 설비로 나릅니다. 설비 칸 쓰기는 HCACK 3, 없는 명령은 HCACK 1이고 아무것도 쓰이지 않습니다. 호스트 쓰기는 S2F41 하나마다 S2F42를 기다리므로(T3 45 s가 아니라 `CommandTimeout` 5 s [가정]: 송신 잠금, 소켓 쓰기 `WriteTimeout`, 답 모두 이 안에 끝나야 하고 넘기면 링크 실패로 다시 접속하므로 멈춘 설비가 스레드를 45초 잡지 못함) 페이로드 → 체크섬 → 요청 비트 순서가 선 위에서도 지켜집니다. 설비 쪽은 메모리에 변경 이벤트가 없어 20 ms마다 스냅샷(비트와 워드를 한 잠금 안에서 함께 뜸, `PlcMemory.Snapshot`)을 비교해 바뀐 때만 S6F11을 보내고 [가정], 호스트 쓰기 적용·S2F42와 같은 송신 잠금 안에서 스냅샷을 떠서 이미지가 뜬 순서대로 호스트에 닿습니다. 비트 이미지는 8비트를 한 바이트에 낮은 비트부터, 워드는 2바이트 빅엔디언입니다 [가정]. GEM의 수집 이벤트·리포트 정의(S2F33/35/37), 통신·제어 상태 모델, 알람(S5), 트레이스(S2F23), 스풀링은 없고, 실제 화성 설비의 HSMS 리포트가 이런 모양이라는 근거도 없습니다 `[미확인]`. 세션은 HSMS-SS 하나에 장치 ID = 세션 ID(설정의 handshake 설비 파일 순서로 1부터, SLMP 국번과 같은 규칙 [가정])이고, NOT CONNECTED → NOT SELECTED → SELECTED 상태, Select 전 데이터 메시지는 Reject.req(이유 4), T7 안에 Select가 없으면 연결을 닫고, Linktest는 60초마다 [가정], 타이머는 T3 45 s·T5 10 s·T6 5 s·T7 10 s·T8 5 s `[E: E37 관행값, 원문 미확인]`입니다(T5는 Gateway의 재접속 간격 `ReconnectDelay`가 대신하고 전송이 따로 지키지 않음). Deselect는 받지 않습니다(Reject, SType 미지원). 의도는 화성 랙(RACK-01~12) 같은 PC 기반 설비 [추정]이지만 시험은 E2E 한 설비(STK-01, 장치 ID 1)로 같은 핸드셰이크를 증명합니다. HSMS도 인증이 없어 FactorySim 서버는 127.0.0.1에만 붙고 기본은 꺼져 있으며(`FactorySim:Hsms:Port` 0), 길이가 헤더보다 짧거나 64 KB [가정]를 넘는 프레임, T8 안에 다 오지 않는 메시지, SECS-II 아이템이 아닌 본문은 그 연결만 닫고 서버는 계속 받습니다. 연결이 끊기거나 T3·T6 안에 답이 없거나 Reject.req·Separate.req가 오면 Gateway는 `IsLinkFailure`로 다시 접속하고(`Hsms_link_loss_reconnects_and_cycle_completes`), HCACK ≠ 0은 링크 실패가 아니라 버그(`SecsCommandRefusedException`)로 보고합니다.

맵은 다섯 개입니다. `StackerV1`은 M0 호환 맵입니다. M0 PLC, OPC, handshake 시험과 `stacker-only` 경로가 그대로 쓰고, 이 맵의 요청은 M0 칸만 싣습니다(J39). M1 맵 네 개는 설비 유형별입니다. 단품과 장시간 설비는 같은 트레이 맵을 씁니다. 제품 경로는 `PlcMap.For(설비 유형)`으로 맵을 고르고 `WithScales`로 그 설비의 태그 배율을 얹습니다(J12, J36).

| 맵 | `PlcMap.For` 유형 | 공정 | 설비 영역 | 호스트 영역 | MELSEC (설비 / 호스트) | 워드 수 |
|---|---|---|---|---|---|---|
| `StackerV1` | (M0 호환) | M0 스태커 STK-01 | 0~27 | 32~37 | W0~W1B / W20~W25 | 38 |
| `RollV3` | `roll` | P03, P04, P05, P07 | 0~147 | 160~174 | W0~W93 / WA0~WAE | 175 |
| `BatchV2` | `batch` | P01, P06 (P02 탱크는 Track-in 없음, J30) | 0~146 | 160~174 | W0~W92 / WA0~WAE | 175 |
| `TrayV2` | `single`, `long` | 단품 P08~P12, P17, P20, P22, P23, 장시간 P13~P16, P18, P19, P21 | 0~261 | 272~302 | W0~W105 / W110~W12E | 303 |
| `CraneV1` | `logistics` | 크레인 CRN-A01, CRN-A02, CRN-W1 (J20) | 0~49 | 64~78 | W0~W31 / W40~W4E | 79 |

비트는 다섯 맵 모두 32개, 주소와 뜻이 같습니다(2절). V2(롤, 배치, 트레이)는 Track-in 응답이 규격 행을 슬롯별로 싣고(트레이 3칸, 롤·배치 1칸), 트레이는 셀마다 보조 값 4개와 P23 골라냄 마스크를 둡니다(P1 Task 2). V1 맵은 그 이전 커밋에만 있습니다.

## 1. 큰 원칙

| 규칙 | 이유 |
|---|---|
| 신호는 `PlcMemory` 한 곳에만 있다 | OPC UA는 이 배열만 노출합니다. 신호가 두 곳에 있으면 어느 쪽이 맞는지 다툼이 생깁니다 |
| 주소마다 쓰는 쪽은 하나다 | 두 쪽이 같은 비트를 쓰면 누가 마지막에 썼는지로 결과가 갈립니다. 영역을 설비 쓰기와 호스트 쓰기로 나눕니다 |
| 데이터 먼저, 체크섬 다음, 요청 비트 마지막 | 읽는 쪽은 비트를 본 뒤 데이터를 읽습니다. 비트가 올라온 시점에 데이터가 이미 완성돼 있어야 합니다 |
| 요청 비트는 상대가 응답한 뒤에만 내린다 | 응답 전에 내리면 상대가 요청을 놓칠 수 있습니다. Gateway가 죽었다 살아나도 비트가 남아 있어 다시 읽습니다 |
| 허가가 없으면 설비는 시작하지 않는다 | 서버나 Gateway가 죽었을 때 설비가 멋대로 시작하지 않게 합니다 (fail-closed) |
| 설비마다 태그 단위와 배율이 다르다. 읽는 쪽이 기준 단위로 바꾼다 | 현장 자료가 그렇게 나옵니다 [확인: FFB 그림 설명]. 바꾸는 함수는 `PlcUnits` 하나이고 Gateway와 잠금 모드가 같이 씁니다(3.7절) |
| 체크섬은 설비 영역의 마지막 워드다 | 그 앞의 모든 설비 워드를 덮습니다. 칸이 늘어도 체크섬 밖으로 나가는 칸이 없습니다 |

## 2. 비트 영역

주소는 비트 번호입니다. 다섯 맵이 같습니다.

| 이름 | 주소 | MELSEC | 쓰는 쪽 | 뜻 |
|---|---|---|---|---|
| TrackInReq | 0 | B0 | 설비 | 시작 허가 요청. 응답을 읽고 시작 기록을 쓴 뒤에 내림. 내려가는 것이 시작 이벤트의 알림. 크레인은 이동 요청, 내려가는 것이 집기 알림 |
| TrackOutReq | 1 | B1 | 설비 | 결과 보고. Ack까지 유지. 설비 보고(ResultCode 4~8)와 크레인의 내려놓음 보고도 이 비트 |
| Heartbeat | 2 | B2 | 설비 | 생존 신호, 1초마다 반전 [가정] |
| Alarm | 3 | B3 | 설비 | 설비 경보 |
| TrackInAck | 16 | B10 | 호스트 | 허가 결과를 써 둔 뒤 올림. 시작 기록을 스풀에 커밋한 뒤 내림 |
| TrackInNg | 17 | B11 | 호스트 | 거부. TrackInAck와 함께 올라가면 시작 금지 |
| TrackOutAck | 18 | B12 | 호스트 | 결과를 SQLite에 커밋한 직후 올림. MES 인정이 아니라 "보관했다"는 뜻 |
| HostHeartbeat | 19 | B13 | 호스트 | 호스트 생존 신호, 1초마다 반전 [가정] |

## 3. 워드 영역

한 워드는 16비트 부호 없는 정수입니다. 두 워드 값은 모두 **상위 워드 먼저**입니다.

### 3.1 M0 호환 맵 StackerV1

설비 쓰기 영역은 0~27, 호스트 쓰기 영역은 32~37입니다.

#### 설비가 쓰는 워드

| 이름 | 주소 | MELSEC | 길이 | 인코딩 | 뜻 |
|---|---|---|---|---|---|
| Seq | 0~1 | W0~W1 | 2 | uint32, **상위 워드 먼저** | 설비 일련번호. `txn_id`의 `seq`. **요청마다 1씩 올립니다.** Track-in, 시작, Track-out은 서로 다른 `seq`를 씁니다(n, n+1, n+2). 같은 요청의 재시도는 `seq`를 바꾸지 않습니다 |
| CarrierCode | 2~5 | W2~W5 | 4 | ASCII 8자 | 트레이 코드 예 `T-00412` |
| LotCode | 6~15 | W6~WF | 10 | ASCII 20자 | lot 코드 |
| StepCode | 16~17 | W10~W11 | 2 | ASCII 4자 | 공정 단계 예 `P08` |
| ResultCode | 18 | W12 | 1 | uint16 | 기록 종류. 0 Track-in 요청, 1 OK, 2 NG, 3 시작 |
| RejectCode | 19 | W13 | 1 | uint16 | NG 사유. OK면 0 |
| QtyGood | 20 | W14 | 1 | uint16 | 양품 스택 수 |
| QtyBad | 21 | W15 | 1 | uint16 | 불량 스택 수 |
| ToolCode | 22~24 | W16~W18 | 3 | ASCII 6자 | 툴 코드 |
| FactoryTs | 25~26 | W19~W1A | 2 | uint32, **상위 워드 먼저** | 요청을 쓴 공장 시각(초). 공장 시계의 주인은 시뮬레이터입니다. 재시도는 같은 값입니다 |
| EquipmentChecksum | 27 | W1B | 1 | uint16 | 워드 0~26의 합 mod 65536 [가정] |

이 맵의 요청은 M0 그대로 `seq`, lot, 공정, 수량, 공장 시각만 싣습니다. CarrierCode와 ToolCode는 M0 때처럼 읽기만 하고 보내지 않습니다.

#### 호스트가 쓰는 워드

| 이름 | 주소 | MELSEC | 길이 | 인코딩 | 뜻 |
|---|---|---|---|---|---|
| HostSeqEcho | 32~33 | W20~W21 | 2 | uint32, 상위 워드 먼저 | 응답하는 요청의 `seq`를 되돌려 씀 |
| RecipeNo | 34 | W22 | 1 | uint16 | 허가 응답에 담긴 레시피 번호 |
| HostResultCode | 35 | W23 | 1 | uint16 | 0 허가, 1 거부 |
| HostRejectCode | 36 | W24 | 1 | uint16 | 거부 번호(3.5절). 허가면 0 |
| HostChecksum | 37 | W25 | 1 | uint16 | 워드 32~36의 합 mod 65536 [가정] |

모든 값의 배율은 1입니다. 이 스태커는 정수만 씁니다.

`FactoryTs`가 기록 안에 있는 이유: `factoryTs`는 `request_hash`에 들어갑니다. 같은 요청을 다시 읽어도 값이 같아야 하고, Gateway가 멈춘 동안 끝난 결과도 끝난 시각을 그대로 가져야 합니다. Gateway가 읽는 시점에 찍으면 둘 다 깨집니다.

### 3.2 M1 맵의 짜임

| 영역 | 주소 | 내용 |
|---|---|---|
| 머리 | 0~26 | M0와 같은 주소(3.3절). 22~24는 M0 ToolCode 자리였습니다. 레시피 칸을 넣으면서 맵 이름(RollV3, BatchV2, TrayV2)은 그대로 두었습니다: 어느 칸의 주소도 움직이지 않았고 비어 있던 워드에 뜻만 생겼기 때문입니다. ToolCode는 10자로 넓혀 롤 맵의 유형 영역으로 옮겼고(`DIE-C2-B` 8자가 M0 3워드에 안 들어감), 롤·배치·트레이 맵은 22, 23에 설비가 가진 레시피(버전, 체크섬)를 싣습니다(P2 Task 7). 24와 크레인의 22~24는 비워 둡니다 |
| 유형 영역 | 27~ | 유형마다 다름(3.4절) |
| 설비 체크섬 | 설비 영역의 마지막 워드 | 워드 0부터 체크섬 앞까지의 합 mod 65536 [가정] |
| 호스트 영역 | 설비 영역 다음 16의 배수부터 | 응답. 롤, 배치, 트레이는 같은 짜임(규격 칸, 남은 시간, 트레이는 골라냄 마스크까지), 크레인은 목적지 |

빈 칸은 없음으로 읽습니다. 빈 글자 칸은 null, 아무것도 없는 목록은 null, 0인 첫 번호는 null입니다(Track-out 검사는 빈 목록과 없음을 같게 봅니다). 숫자 칸의 "없음"은 마스크(PresentMask, SummaryMask)나 최솟값(int32 −2,147,483,648, int16 −32,768)으로 적습니다.

표의 단위·배율 열: `-`는 원값이 곧 값, `×1000`은 원값 = 값 × 1000, `특성별(3.7절)`은 그 칸이 싣는 특성의 배율과 태그 단위(설비마다 다름)입니다.

### 3.3 머리 영역 (M1 맵 네 개 공통, 22~24만 크레인이 다름)

| 이름 | 주소 | MELSEC | 길이 | 쓰는 쪽 | 인코딩 | 단위·배율 | 뜻 |
|---|---|---|---|---|---|---|---|
| Seq | 0~1 | W0~W1 | 2 | 설비 | uint32, 상위 워드 먼저 | - | 설비 일련번호. txn_id의 seq. 요청마다 1씩 올림 |
| CarrierCode | 2~5 | W2~W5 | 4 | 설비 | ASCII 8자 | - | 트레이 코드 예 T-00412. 트레이가 없는 기록은 빈칸 |
| LotCode | 6~15 | W6~WF | 10 | 설비 | ASCII 20자 | - | lot 코드 예 LOT-T-00412-07. 크레인과 보고 기록은 빈칸 |
| StepCode | 16~17 | W10~W11 | 2 | 설비 | ASCII 4자 | - | 공정 단계 예 P08. 크레인과 보고 기록은 빈칸 |
| ResultCode | 18 | W12 | 1 | 설비 | uint16 | - | 기록 종류. 0 요청, 1 OK(크레인은 내려놓음), 2 NG, 3 시작, 4~8 보고(3.6절) |
| RejectCode | 19 | W13 | 1 | 설비 | uint16 | - | 설비 쪽 NG 사유 번호. 요청에는 싣지 않음 [가정] |
| QtyGood | 20 | W14 | 1 | 설비 | uint16 | - | 양품 수량. 롤 m, 코일 장, 배치 kg, 트레이 셀 |
| QtyBad | 21 | W15 | 1 | 설비 | uint16 | - | 불량 수량. 단위는 QtyGood과 같음 |
| RecipeHeld | 22 | W16 | 1 | 설비 | uint16 | - | 설비가 가진 레시피 버전. Track-in 요청에 실음. MES가 허가할 버전과 다르면 RECIPE_MISMATCH(23) |
| RecipeChecksum | 23 | W17 | 1 | 설비 | uint16, CRC-16/CCITT-FALSE [가정] | - | 설비가 가진 레시피 파라미터의 체크섬(RecipeChecksum, 3.3절 아래). MES가 그 버전 파라미터로 낸 값과 다르면 RECIPE_MISMATCH(23) |
| Spare | 24 | W18 | 1 | 설비 | uint16, 0 | - | 비움. M0 ToolCode 자리의 남은 한 워드 |
| FactoryTs | 25~26 | W19~W1A | 2 | 설비 | uint32, 상위 워드 먼저 | - | 기록을 쓴 공장 시각(초). 재시도는 같은 값 |

크레인 `CraneV1`은 머리가 그대로입니다: 22~24가 한 칸 `Spare`(W16~W18, 3워드, uint16 × 3, 0)이고 레시피 칸이 없습니다. 크레인에는 레시피가 없습니다.

**레시피 비교 (P2 Task 7, 보고서 13번).** 롤·배치·트레이 설비는 Track-in 요청 기록의 22, 23에 자기가 가진 레시피를 쓰고(다른 기록은 0), 그 요청이 그것을 `TrackInRequest.RecipeHeld`, `RecipeChecksum`으로 MES에 보냅니다. 체크섬은 그 버전 파라미터를 이름 순서(ordinal)로 `이름=값;`(값은 .NET "R" 형식, 즉 왕복 가능한 가장 짧은 십진을 불변 문화권으로 씀. 예 `seal_temp_c=190;`, `0.75`. 아주 작거나 큰 값은 지수 표기 `1E-07`, `1E+21`이 되며 다른 구현도 똑같이 써야 합니다. −0은 0으로 씀) ASCII로 이어 붙인 글의 CRC-16/CCITT-FALSE(다항식 0x1021, 초기값 0xFFFF, 반사와 최종 xor 없음, "123456789"는 0x29B1)입니다 [가정: 실제 공장의 레시피 본문 체크섬 방식은 공개 자료 없음]. 파라미터가 없는 레시피는 빈 글의 CRC인 0xFFFF입니다. MES는 허가할 버전(`mdm.recipes`)과 그 버전 파라미터(`mdm.recipe_parameters`)로 같은 값을 계산해, 버전이나 체크섬이 다르면 `RECIPE_MISMATCH`(23)로 거부합니다. 실패 쪽으로 닫힙니다: 레시피가 있는 공정에 0과 0을 보내도 거부이고, 비교하지 않는 경우는 레시피가 없는 공정(`NO_RECIPE`)과 크레인뿐입니다. 레시피를 아예 보내지 않은 요청도 버전·체크섬 `none`으로 거부합니다. 예외는 MES 서버 설정 `Mes:TrackIn:AcceptUnreportedRecipe`(기본 꺼짐)뿐이고, 레시피 칸이 없는 M0 맵 `StackerV1` 설비를 받는 호스트(M0 종단 시험 라인, Api 시험 호스트)만 켭니다. 그때 건너뛴 결정은 `inputs_json.recipe_unreported_accepted = true`로 남습니다. 버전의 파라미터 묶음은 한 문장으로 한 번만 씁니다(`tg_recipe_parameters_one_set`). 아직 파라미터가 없는 버전에 처음 채우는 것은 허용합니다(업그레이드한 DB를 시드로 채우려면 필요). FactorySim 설비가 가진 레시피는 `config/line1.json` `recipes[]`이고 정본은 MES 시드입니다(`SeedTests.Line_recipes_match_seed`). 진행 중인 실행은 새 버전의 영향을 받지 않습니다: Track-out은 레시피를 보지 않고, 실행은 허가받은 `recipe_id`를 그대로 가집니다. 16비트 체크섬은 낡거나 손으로 바꾼 레시피를 잡는 장치이고 위조를 막지는 못합니다(65,536분의 1로 놓침).

### 3.4 유형 영역과 호스트 영역

#### 롤 RollV3 (P03 코팅, P04 압연, P05 슬리팅, P07 노칭)

P2 Task 1에서 Summary가 4칸에서 8칸이 되어 맵 이름을 RollV2에서 RollV3로 올렸습니다. Summary 뒤의 칸(ReportCode, FirstArticleBurr, 체크섬)과 호스트 영역이 8워드·16워드 뒤로 옮겨졌고, 머리와 Summary 앞 칸의 주소는 그대로입니다.

| 이름 | 주소 | MELSEC | 길이 | 쓰는 쪽 | 인코딩 | 단위·배율 | 뜻 |
|---|---|---|---|---|---|---|---|
| SlotNo | 27 | W1B | 1 | 설비 | uint16 | - | 설비 안 자리 번호. 롤은 1 |
| NewUnitCode | 28~37 | W1C~W25 | 10 | 설비 | ASCII 20자 | - | Track-in이 만드는 물건 번호. P03 모롤, P07 코일 예 COIL-C-000231. 없으면 빈칸 |
| ToolCode | 38~42 | W26~W2A | 5 | 설비 | ASCII 10자 | - | 장착 금형 예 DIE-C2-B. P07 Track-in과 Track-out, 금형 교체 보고의 새 금형 |
| InputCodes | 43~102 | W2B~W66 | 60 | 설비 | ASCII 20자 × 6, 칸마다 10워드 | - | 투입 선언(run_inputs). P03 슬러리 배치와 집전체 lot, P07 자롤. 앞 칸부터 채우고 남는 칸은 빈칸 |
| InputQty | 103~114 | W67~W72 | 12 | 설비 | uint32 × 6, 상위 워드 먼저 | ×1000 | InputCodes 같은 칸의 사용량(P03 Track-out). 투입 물건의 단위 |
| FirstUnitNo | 115~116 | W73~W74 | 2 | 설비 | uint32, 상위 워드 먼저, 0 = 없음 | - | Track-out이 만드는 첫 번호. P05 자롤 SLIT-극-6자리, 차로 1~4 |
| QtyAbort | 117 | W75 | 1 | 설비 | uint16 | - | 중단 수량(qty_abort) |
| Summary | 118~133 | W76~W85 | 16 | 설비 | int32 × 8, 상위 워드 먼저 | 특성별(3.7절) | 롤 요약 8값. 칸의 특성은 공정별(3.7절): P03 로딩 8값, P04 두께·공극률·밀도·속도, P05 폭·속도, P07 탭 NG 수 [가정] |
| SummaryMask | 134 | W86 | 1 | 설비 | uint16, 비트 k−1 = 칸 k | - | 1 = 그 Summary 칸에 값이 있음. 0인 칸은 보내지 않음 |
| ReportCode | 135~144 | W87~W90 | 10 | 설비 | ASCII 20자 | - | 보고 코드. 경보 코드(3.8절) 또는 금형 교체 사유 TOOL-PM, TOOL-BRK |
| FirstArticleBurr | 145~146 | W91~W92 | 2 | 설비 | int32, 상위 워드 먼저, 없음 = -2147483648 | burr_um ×1000 um | 금형 교체 보고의 초품 burr |
| EquipmentChecksum | 147 | W93 | 1 | 설비 | uint16, 워드 0~146 합 mod 65536 [가정] | - | 설비 영역 체크섬. 반쯤 쓰인 기록 감지용 |
| HostSeqEcho | 160~161 | WA0~WA1 | 2 | 호스트 | uint32, 상위 워드 먼저 | - | 응답하는 요청의 seq를 되돌려 씀 |
| RecipeNo | 162 | WA2 | 1 | 호스트 | uint16 | - | 허가 응답의 레시피 번호 |
| HostResultCode | 163 | WA3 | 1 | 호스트 | uint16 | - | 0 허가, 1 거부 |
| HostRejectCode | 164 | WA4 | 1 | 호스트 | uint16 | - | 거부 번호(3.5절). 허가면 0 |
| Limits | 165~171 | WA5~WAB | 7 | 호스트 | 칸 1 × 7워드: SpecLimitId uint32(0 = 빈 칸), Slot uint16, Lsl int32, Usl int32. 상위 워드 먼저, 없는 한계 = -2147483648 | 특성별(3.7절) | 허가 응답의 규격 행(mdm.spec_limits). 칸 k는 165 + 7(k − 1), 슬롯 순서로 앞 칸부터. Slot 0 = 셀 값, 1~4 = 보조. 한계는 그 슬롯 특성의 태그 단위와 배율. 설비가 셀 판정에 씀(J19) |
| RetryAfterS | 172~173 | WAC~WAD | 2 | 호스트 | uint32, 상위 워드 먼저 | - | MIN_TIME 거부의 남은 공장초. 그 밖은 0 |
| HostChecksum | 174 | WAE | 1 | 호스트 | uint16, 워드 160~173 합 mod 65536 [가정] | - | 호스트 영역 체크섬 |

- P03은 P01처럼 Track-out에 투입량을 보냅니다(InputCodes와 같은 칸의 InputQty). 다른 롤 공정은 InputQty를 비웁니다.
- 롤 맵에는 코일 교체 칸이 없습니다. 교체는 P08 트레이 맵의 CoilSwitches입니다.

#### 배치 BatchV2 (P01 믹싱, P06 진공 건조)

| 이름 | 주소 | MELSEC | 길이 | 쓰는 쪽 | 인코딩 | 단위·배율 | 뜻 |
|---|---|---|---|---|---|---|---|
| SlotNo | 27 | W1B | 1 | 설비 | uint16 | - | 설비 안 자리 번호. P06 진공 건조기 1~16, 믹서 1 |
| NewUnitCode | 28~37 | W1C~W25 | 10 | 설비 | ASCII 20자 | - | Track-in이 만드는 물건 번호. P01 슬러리 배치 예 SLY-C-000012. 없으면 빈칸 |
| GroupCode | 38~47 | W26~W2F | 10 | 설비 | ASCII 20자 | - | P06 건조 배치 번호 예 DRY-000012. 숫자로 끝남 |
| InputCodes | 48~107 | W30~W6B | 60 | 설비 | ASCII 20자 × 6, 칸마다 10워드 | - | 투입 선언(run_inputs). P01 자재 lot 예 ML-NCM-01. 앞 칸부터 채우고 남는 칸은 빈칸 |
| InputQty | 108~119 | W6C~W77 | 12 | 설비 | uint32 × 6, 상위 워드 먼저 | ×1000 | InputCodes 같은 칸의 사용량(P01 Track-out, kg) |
| ToEquipmentCode | 120~125 | W78~W7D | 6 | 설비 | ASCII 12자 | - | P01이 슬러리를 보낸 탱크 예 TANK-2 |
| QtyAbort | 126 | W7E | 1 | 설비 | uint16 | - | 중단 수량(qty_abort) |
| Summary | 127~134 | W7F~W86 | 8 | 설비 | int32 × 4, 상위 워드 먼저 | 특성별(3.7절) | 배치 요약 4값. 칸의 특성은 공정별(3.7절): P01 고형분·점도, P06 수분 [가정] |
| SummaryMask | 135 | W87 | 1 | 설비 | uint16, 비트 k−1 = 칸 k | - | 1 = 그 Summary 칸에 값이 있음. 0인 칸은 보내지 않음 |
| ReportCode | 136~145 | W88~W91 | 10 | 설비 | ASCII 20자 | - | 보고 코드. 경보 코드(3.8절) |
| EquipmentChecksum | 146 | W92 | 1 | 설비 | uint16, 워드 0~145 합 mod 65536 [가정] | - | 설비 영역 체크섬. 반쯤 쓰인 기록 감지용 |
| HostSeqEcho | 160~161 | WA0~WA1 | 2 | 호스트 | uint32, 상위 워드 먼저 | - | 응답하는 요청의 seq를 되돌려 씀 |
| RecipeNo | 162 | WA2 | 1 | 호스트 | uint16 | - | 허가 응답의 레시피 번호 |
| HostResultCode | 163 | WA3 | 1 | 호스트 | uint16 | - | 0 허가, 1 거부 |
| HostRejectCode | 164 | WA4 | 1 | 호스트 | uint16 | - | 거부 번호(3.5절). 허가면 0 |
| Limits | 165~171 | WA5~WAB | 7 | 호스트 | 칸 1 × 7워드: SpecLimitId uint32(0 = 빈 칸), Slot uint16, Lsl int32, Usl int32. 상위 워드 먼저, 없는 한계 = -2147483648 | 특성별(3.7절) | 허가 응답의 규격 행(mdm.spec_limits). 칸 k는 165 + 7(k − 1), 슬롯 순서로 앞 칸부터. Slot 0 = 셀 값, 1~4 = 보조. 한계는 그 슬롯 특성의 태그 단위와 배율. 설비가 셀 판정에 씀(J19) |
| RetryAfterS | 172~173 | WAC~WAD | 2 | 호스트 | uint32, 상위 워드 먼저 | - | MIN_TIME 거부의 남은 공장초. 그 밖은 0 |
| HostChecksum | 174 | WAE | 1 | 호스트 | uint16, 워드 160~173 합 mod 65536 [가정] | - | 호스트 영역 체크섬 |

#### 트레이 TrayV2 (단품과 장시간 설비)

| 이름 | 주소 | MELSEC | 길이 | 쓰는 쪽 | 인코딩 | 단위·배율 | 뜻 |
|---|---|---|---|---|---|---|---|
| SlotNo | 27 | W1B | 1 | 설비 | uint16 | - | 설비 안 자리 번호. 단품 1, 장시간은 랙·챔버 자리 1~슬롯 수 |
| InputCodes | 28~87 | W1C~W57 | 60 | 설비 | ASCII 20자 × 6, 칸마다 10워드 | - | 투입 선언(run_inputs). P08 양극·음극 코일(교체 중이면 극마다 2개)과 분리막 lot, P10 탭, P11 파우치, P12 전해액 lot |
| FirstUnitNo | 88~89 | W58~W59 | 2 | 설비 | uint32, 상위 워드 먼저, 0 = 없음 | - | Track-out이 만드는 첫 번호. P08 STACK-7자리, P11 CELL-8자리. 자리 p는 첫 번호 + p − 1 |
| CoilSwitches | 90~93 | W5A~W5D | 4 | 설비 | uint16 × 4: 양극 자리, 양극 장 수, 음극 자리, 음극 장 수 | - | P08 코일 교체 스택(CoilSwitch). 자리 0 = 교체 없음, 장 수 0~39(0은 스택 경계 교체) |
| Cells | 94~237 | W5E~WED | 144 | 설비 | 자리 24 × 6워드: 값 int32(상위 워드 먼저), 보조1~4 int16. 없음 = 최솟값 | 특성별(3.7절) | 셀별 측정. 자리 p는 94 + 6(p − 1), 보조 k는 그 주소 + 1 + k. 값과 보조는 공정이 그 슬롯에 싣는 특성(3.7절), 특성이 없는 보조는 ×1000 [가정] |
| ResultMask | 238~239 | WEE~WEF | 2 | 설비 | uint32, 상위 워드 먼저, 비트 p−1 = 자리 p | - | 1 = NG. 설비가 허가 응답의 규격으로 판정(J19) |
| PresentMask | 240~241 | WF0~WF1 | 2 | 설비 | uint32, 상위 워드 먼저, 비트 p−1 = 자리 p | - | 1 = 그 자리에 측정이 있음. 0인 자리는 보내지 않음 |
| Summary | 242~249 | WF2~WF9 | 8 | 설비 | int32 × 4, 상위 워드 먼저 | 특성별(3.7절) | 트레이 요약 4값. 칸의 특성은 공정별(3.7절): P08 이슬점, P11 박리 표본, P13·P16·P21 온도 평균·최소·최대·시간 [가정] |
| SummaryMask | 250 | WFA | 1 | 설비 | uint16, 비트 k−1 = 칸 k | - | 1 = 그 Summary 칸에 값이 있음. 0인 칸은 보내지 않음 |
| ReportCode | 251~260 | WFB~W104 | 10 | 설비 | ASCII 20자 | - | 보고 코드. 경보 코드(3.8절) |
| EquipmentChecksum | 261 | W105 | 1 | 설비 | uint16, 워드 0~260 합 mod 65536 [가정] | - | 설비 영역 체크섬. 반쯤 쓰인 기록 감지용 |
| HostSeqEcho | 272~273 | W110~W111 | 2 | 호스트 | uint32, 상위 워드 먼저 | - | 응답하는 요청의 seq를 되돌려 씀 |
| RecipeNo | 274 | W112 | 1 | 호스트 | uint16 | - | 허가 응답의 레시피 번호 |
| HostResultCode | 275 | W113 | 1 | 호스트 | uint16 | - | 0 허가, 1 거부 |
| HostRejectCode | 276 | W114 | 1 | 호스트 | uint16 | - | 거부 번호(3.5절). 허가면 0 |
| Limits | 277~297 | W115~W129 | 21 | 호스트 | 칸 3 × 7워드: SpecLimitId uint32(0 = 빈 칸), Slot uint16, Lsl int32, Usl int32. 상위 워드 먼저, 없는 한계 = -2147483648 | 특성별(3.7절) | 허가 응답의 규격 행(mdm.spec_limits). 칸 k는 277 + 7(k − 1), 슬롯 순서로 앞 칸부터. Slot 0 = 셀 값, 1~4 = 보조. 한계는 그 슬롯 특성의 태그 단위와 배율. 설비가 셀 판정에 씀(J19) |
| RetryAfterS | 298~299 | W12A~W12B | 2 | 호스트 | uint32, 상위 워드 먼저 | - | MIN_TIME 거부의 남은 공장초. 그 밖은 0 |
| SortOutMask | 300~301 | W12C~W12D | 2 | 호스트 | uint32, 상위 워드 먼저, 비트 p−1 = 자리 p | - | 1 = P23이 트레이에서 골라낼 자리(MES 판정 NG, Task 7). 허가 응답에만. 그 밖은 0 |
| HostChecksum | 302 | W12E | 1 | 호스트 | uint16, 워드 272~301 합 mod 65536 [가정] | - | 호스트 영역 체크섬 |

- 셀 블록: 자리 p의 값은 워드 94 + 6(p − 1)과 그다음(int32), 보조 k(1~4)는 + 1 + k(int16)입니다. 값이 없는 자리는 int32 최솟값, 보조가 없으면 int16 최솟값입니다. 보조 k는 그 공정이 슬롯 k에 싣는 특성의 배율로 씁니다(3.7절, `PlcMap.CellExtraEntry(op, k)`).
- 마스크 비트 순서: uint32를 상위 워드 먼저 읽은 값의 비트 p − 1이 자리 p입니다. 자리 1~16은 아래 워드(239, 241), 17~24는 위 워드(238, 240)에 있습니다. SortOutMask(300~301)도 같습니다.
- 규격 칸: 칸 k는 277 + 7(k − 1)이고 SpecLimitId(uint32), Slot(uint16), Lsl, Usl(int32) 순서입니다. 호스트는 규격 행을 슬롯 순서로 칸 1부터 채우고 남는 칸은 행 0, 한계는 없음으로 씁니다. 설비는 Slot 워드로 그 슬롯의 특성을 찾아(`PlcUnits.CellSlotCharacteristic(op, slot)`) 한계를 그 배율로 읽습니다. 칸보다 많은 행, 한 슬롯에 두 행, 슬롯 0~4 밖의 행은 `HostAnswer.Write`가 아무것도 쓰지 않고 거부합니다.
- SortOutMask: P23 허가 응답에서, 그 lot의 최신 P22 실행에서 MES만 NG로 본 셀(강하 판정, `values_extra.mes_ng`)이 앉아 있던 자리를 비트로 싣습니다(Task 7). P23 설비는 그 자리를 트레이에서 빼고 남은 셀만 검사합니다. 거부 응답, 골라낼 자리가 없는 응답, P22를 거치지 않은 lot은 0입니다.
- 트레이 Track-out에는 중단 수량 칸이 없습니다. 0으로 읽습니다(셀 단위 중단은 M3 복구 거래, Task 7).
- P08 Track-out은 FirstUnitNo를 싣습니다. 코일 교체는 극마다 한 번까지이고 장 수 0은 스택 경계 교체(그 스택은 전부 두 번째 코일)입니다. 극마다 첫 코일은 InputCodes에 선언한 그 극의 코일 중 unit id가 작은 쪽입니다 [가정, Task 7 규칙]. 그래서 InputCodes의 칸 순서는 뜻이 없습니다.
- 장시간 설비는 슬롯을 병렬로 돌리지만 handshake는 한 번에 하나이고 기록마다 SlotNo를 싣습니다.

#### 크레인 CraneV1 (J20)

| 이름 | 주소 | MELSEC | 길이 | 쓰는 쪽 | 인코딩 | 단위·배율 | 뜻 |
|---|---|---|---|---|---|---|---|
| FromLocation | 27~32 | W1B~W20 | 6 | 설비 | ASCII 12자 | - | 이동 요청의 집는 위치 예 FILL-1-PORT. FIFO 출고는 구역 이름 WH-1 |
| ToLocation | 33~38 | W21~W26 | 6 | 설비 | ASCII 12자 | - | 내려놓음 보고의 위치 예 RACK-01-P03, DOCK-1 |
| ReportCode | 39~48 | W27~W30 | 10 | 설비 | ASCII 20자 | - | 보고 코드. 경보 코드(3.8절) |
| EquipmentChecksum | 49 | W31 | 1 | 설비 | uint16, 워드 0~48 합 mod 65536 [가정] | - | 설비 영역 체크섬. 반쯤 쓰인 기록 감지용 |
| HostSeqEcho | 64~65 | W40~W41 | 2 | 호스트 | uint32, 상위 워드 먼저 | - | 응답하는 요청의 seq를 되돌려 씀 |
| HostResultCode | 66 | W42 | 1 | 호스트 | uint16 | - | 0 허가, 1 거부 |
| HostRejectCode | 67 | W43 | 1 | 호스트 | uint16 | - | 거부 번호(3.5절). 허가면 0 |
| DestLocation | 68~73 | W44~W49 | 6 | 호스트 | ASCII 12자 | - | 허가 응답의 목적지(MCS가 고른 빈 위치). 거부면 빈칸 |
| DestCarrierCode | 74~77 | W4A~W4D | 4 | 호스트 | ASCII 8자 | - | 허가 응답의 트레이. FIFO 출고에서 MCS가 고른 트레이 |
| HostChecksum | 78 | W4E | 1 | 호스트 | uint16, 워드 64~77 합 mod 65536 [가정] | - | 호스트 영역 체크섬 |

- 크레인은 M0 handshake를 그대로 씁니다. TrackInReq 기록(ResultCode 0)이 `MoveRequest`, 그 비트가 내려갈 때의 시작 기록(ResultCode 3, 집은 트레이)이 `MoveStart`, TrackOutReq 기록(ResultCode 1, 내려놓은 위치)이 `MoveDone`입니다. 이동은 0초입니다(J2).
- CarrierCode가 빈 이동 요청은 창고 크레인의 FIFO 출고입니다(J21). FromLocation은 구역 이름이고, 응답의 DestCarrierCode가 MCS가 고른 트레이입니다.
- 위치 코드는 12자까지입니다. 가장 긴 것은 `HIPOT-1-PORT`(12자)입니다.

### 3.5 거부 번호 (HostRejectCode)

계약의 거부 코드마다 PLC 번호가 하나씩입니다(J36). 글자 코드는 `audit.txn_log`에 남고, PLC 워드에는 번호가 갑니다. 번호표의 정본은 `HostAnswer.Numbers`이고 이 표와 글자 그대로 같아야 합니다. `ReasonCodes`의 모든 코드가 99가 아닌 서로 다른 번호를 가집니다(`Every_reject_code_has_a_number`).

| 번호 | 응답 코드 | 뜻 |
|---|---|---|
| 0 | | 허가 |
| 1 | `STEP_MISMATCH` | 공정 불일치 (A1 1위) |
| 2 | `ALREADY_RUNNING` | 이미 진행 중 (조건 밖) |
| 3 | `HOLD` | 제품 Hold (A1 2위) |
| 4 | `EQUIPMENT_STATE` | 설비 상태 또는 빈 자리 없음 (조건 밖, J28) |
| 5 | `NO_LOT` | 없는 lot (조건 밖) |
| 6 | `TXN_CONFLICT` | 같은 번호 다른 내용 (조건 밖) |
| 7 | `revoked=true` | 이미 끝난 실행의 허가 재전송. 설비는 거부로 처리합니다 |
| 8 | `CHECK_FAILED` | MES가 판단에 필요한 것을 모으지 못해 거부 (조건 밖, R4) |
| 9 | `LOT_CLOSED` | 닫힌 lot(모든 단위가 빠짐, 예: P22에서 MES가 전 셀 NG). 다시 열리지 않으므로 설비는 재요청하지 않고 트레이를 뺍니다. `STEP_MISMATCH`도 함께 실패하며 그 뒤에 옵니다 (조건 밖, Task 8) |
| 13 | `EQP_HOLD` | 설비 Hold (A1 3위) |
| 14 | `MAX_TIME` | 최대 시간 초과. 같은 거래로 Q-TIME Hold (A1 4위) |
| 15 | `NOT_QUALIFIED` | 설비 자격 없음 (A1 5위) |
| 16 | `NO_RECIPE` | 유효한 레시피 없음 (A1 6위) |
| 17 | `BOM_MISMATCH` | 투입 자재가 BOM과 다름 (A1 7위) |
| 18 | `CARRIER_INVALID` | 캐리어가 맞지 않음 (A1 8위) |
| 19 | `QTY_MISMATCH` | 수량 불일치 (A1 9위, Track-out 수량 검사도 같은 코드) |
| 20 | `TOOL_LIMIT` | 금형 타수 한도. 설비는 금형 교체로 반응 (A1 10위) |
| 21 | `PM_DUE` | PM 도래. 설비는 PM으로 반응 (A1 11위) |
| 22 | `MIN_TIME` | 최소 시간 미달. RetryAfterS 공장초 뒤 다시 요청 (A1 12위) |
| 23 | `RECIPE_MISMATCH` | 설비가 가진 레시피 버전이나 파라미터 체크섬이 MES가 허가할 버전과 다름(3.3절). 0과 0도 거부(실패 쪽으로 닫힘). 설비 쪽 거부라 설비 전체가 기다렸다 다시 요청 (조건 밖, P2 Task 7) |
| 31 | `NO_GRANTED_RUN` | 시작: 허가된 실행이 없음 |
| 32 | `NO_ACTIVE_RUN` | Track-out: 진행 중인 실행이 없음 |
| 33 | `TIME_ORDER` | 앞 사건보다 이른 시각 |
| 34 | `JUDGE_MISMATCH` | 셀 판정이 MES 판정과 다름(J19). Gateway가 격리 |
| 41 | `NO_DESTINATION` | 이동 요청: 크레인 구역 안에 빈 목적지가 없음. 나중에 다시 요청 |
| 42 | `OUT_OF_ZONE` | 크레인 구역 밖 위치(J40) |
| 43 | `NO_ACTIVE_JOB` | 그 상태의 운반 작업이 없음 |
| 44 | `LOCATION_MISMATCH` | 트레이 위치, 내려놓은 위치, 목적지 점유가 맞지 않음 |
| 45 | `NOTHING_OPEN` | 닫을 경보나 PM이 없음 |
| 46 | `TOOL_INVALID` | 등록되지 않았거나 재고가 아닌 금형 |
| 51 | `MATERIAL_NOT_RELEASED` | Track-in: 선언한 자재 lot이 입고 검사 전이거나 막힘, 또는 창고에 없음 (WMS, TI-4) |
| 52 | `MATERIAL_EXPIRED` | Track-in: 선언한 자재 lot의 유효기간이 지남 (WMS, TI-4) |
| 53 | `FEFO_VIOLATION` | Track-in: 더 일찍 만료되는 같은 자재 lot이 창고에 남아 있음 (WMS, TI-4) |
| 99 | 그 외 | 표에 없는 코드 |

- 번호 짓기: M0 번호(1~7)는 자리를 지킵니다. 조건 밖 코드는 그다음 8, 9입니다. A1 12조건은 10 + 표시 순위이고, M0가 이미 번호를 준 1위(`STEP_MISMATCH`)와 2위(`HOLD`)는 1과 3이라 11, 12는 비워 둡니다. 나중에 생긴 조건 밖 코드 `RECIPE_MISMATCH`는 12조건 다음 빈 번호 23입니다. 시작·Track-out 거부는 30번대, 운반·보고 거부는 40번대, 창고(WMS) 자재 때문인 Track-in 거부는 50번대입니다.
- PLC에 실제로 쓰이는 것은 Track-in 응답과 크레인 이동 요청 응답뿐입니다. 시작, Track-out, 내려놓음, 보고의 거부는 설비로 돌려보내지 않고 Gateway가 격리합니다. 그래도 번호를 주는 이유는 코드가 PLC로 갈 경로가 생길 때 99로 뭉치지 않게 하려는 것입니다.
- 여러 사유면 응답의 첫 사유(평가기의 정렬 순서)를 씁니다. 전체 사유는 `audit.txn_log`에 있습니다.

### 3.6 보고 코드 (ResultCode)

| ResultCode | 기록 | 올리는 비트 | 롤·배치·트레이 요청 | 크레인 요청 |
|---|---|---|---|---|
| 0 | 요청 | TrackInReq | `TrackIn` | `MoveRequest` |
| 1 | OK 결과 | TrackOutReq | `TrackOut` | `MoveDone`(내려놓음) |
| 2 | NG가 있는 결과 | TrackOutReq | `TrackOut` | (없음) |
| 3 | 시작 | TrackInReq를 내리며 | `Start` | `MoveStart`(집기) |
| 4 | 경보 발생 | TrackOutReq | `EquipmentReport` AlarmRaised, ReportCode = 경보 코드 | 같음 |
| 5 | 경보 복귀 | TrackOutReq | `EquipmentReport` AlarmCleared, ReportCode = 경보 코드 | 같음 |
| 6 | PM 시작 | TrackOutReq | `EquipmentReport` PmStarted, ReportCode 빈칸 | 같음 |
| 7 | PM 끝 | TrackOutReq | `EquipmentReport` PmDone, ReportCode 빈칸 | 같음 |
| 8 | 금형 교체 | TrackOutReq | `EquipmentReport` ToolChanged, ToolCode = 새 금형, FirstArticleBurr = 초품 burr, ReportCode = TOOL-PM 또는 TOOL-BRK(빈칸이면 TOOL-PM) | (없음) |

- 보고는 설비가 유휴일 때만 일어납니다 [가정, J22]. PM과 금형 교체는 MES의 `PM_DUE`, `TOOL_LIMIT` 거부가 계기입니다.
- 금형과 초품 burr는 금형 교체 보고에만 실립니다. 다른 보고에서는 그 칸을 읽지 않습니다.
- TrackOutReq 기록의 ResultCode가 이 표에 없으면 Gateway는 덜 쓴 기록으로 보고 다시 읽고, 잠금 모드는 시뮬레이터 결함으로 멈춥니다. M0 맵은 1과 2만 받습니다.

### 3.7 단위와 배율

설비마다 같은 값을 다른 태그 단위와 배율로 냅니다(J9). 읽는 쪽은 `PlcUnits.ToCanonical` 하나로 기준 단위로 바꿉니다.

```text
원값(raw)  = 값(태그 단위) × 배율            배율은 1, 10, 100, ... 10의 거듭제곱
기준 값    = raw × Mul / (배율 × Div)        Mul/Div 는 태그 단위 → 기준 단위의 정확한 분수
```

- **나눗셈 한 번입니다.** `raw / 10.0`처럼 10의 거듭제곱으로 나눠 복원합니다. `raw * 0.1`은 쓰지 않습니다(2062 × 0.1 = 206.20000000000002, 2062 / 10.0 = 206.2).
- **기준 단위는 `mdm.characteristics.uom`입니다**(J36). OCV는 V입니다. 요약 항목도 0016부터 `mdm.characteristics`에 있고, 그 단위는 이 프로젝트가 정한 것입니다 [가정].
- **시뮬레이터는 PLC에 쓰는 양자화 값으로 판정합니다.** MES `CellJudge`는 double을 정확히 비교하므로, 설비는 `PlcUnits.Quantize`(쓰고 다시 읽은 값)로 OK/NG를 정합니다. 그러지 않으면 한계 ½ 칸 안의 값이 무작위 `JUDGE_MISMATCH`가 됩니다.
- **규격 한계는 태그 배율에 정확히 들어가야 합니다.** 호스트는 Lsl, Usl을 그 설비의 태그 단위로 씁니다. 한계가 태그 칸 사이에 떨어지면(예: ×10 칸에 206.25) 설비와 MES의 판정이 갈리므로 `HostAnswer.Write`가 아무것도 쓰지 않고 예외를 냅니다. line 1 seed의 한계가 모든 설비의 배율에 들어가는지는 `Line1_seed_units_limits_and_codes_fit_the_maps`가 봅니다.
- 배율이 10의 거듭제곱이 아니거나, 태그 단위를 기준 단위로 바꾸는 규칙이 없거나, 모르는 특성이면 `WithScales`가 맵을 만들지 않습니다.

#### 기본 배율과 설비별 배율

맵의 기본은 기준 단위 ×1000(소수 3자리), OCV는 ×100,000(10 µV, P2 Task 3부터; 그 전에는 ×10,000, 0.1 mV)입니다. 10 µV는 Hioki BT3562A 6 V 레인지의 분해능입니다 [V]. 3.55 V가 355,000칸이라 int16 보조 칸에는 들어가지 않고 int32 셀 값 칸(슬롯 0)에만 둡니다. 정확도 ±0.01 % rdg ±3 dgt는 3.55 V에서 약 ±0.39 mV이고 [E 계산], 시뮬레이터의 읽기 잡음은 0.20 mV 그대로입니다 [가정]. `config/line1.json` `equipment[].scales`가 설비마다 배율과 **태그 단위**를 정합니다(`{characteristic, scale, unit}`). 설비의 맵은 `PlcMap.ForConfig(설비 항목)` 한 곳에서 만들고(`For(type).WithScales(ScalesFromConfig(scales))`), unit이 빠진 항목은 받지 않습니다. 시험이 이 함수를 쓰고, FactorySim(Task 10)과 Gateway(Task 14)가 설정에서 설비의 맵을 만들 곳도 이 함수입니다.

대부분의 설비는 기준 단위로 냅니다. 세 대(OCV-2 µV, TAB-2 용접 시간 s, RACK-07 mAh)는 일부러 다른 태그 단위로 냅니다 [가정, J9]: 같은 공정의 짝 설비와 값의 뜻은 같고 원값과 단위만 다릅니다. 짝보다 칸이 같거나 더 촘촘하게 골라 seed의 모든 규격 한계가 정확히 들어갑니다.

| 특성 | 기준 단위 | 기본 | 설정 배율, 태그 단위 | 설비 |
|---|---|---|---|---|
| `align_mean_um`, `align_max_abs_um` | um | ×1000 | ×10, um (int16 보조는 ±3,276.7 µm까지) | STK-1~4 |
| `sep_tension_n` | N | ×1000 | ×100, N | STK-1~4 |
| `ir_mohm` | MOhm | ×1000 | ×10, MOhm | HIPOT-1, 2 |
| `test_voltage_v` | V | ×1000 | ×10, V | HIPOT-1, 2 |
| `leak_ua` | uA | ×1000 | ×1000, uA (int16 보조는 ±32.767 µA까지, 250 V에서 IR 7.6 MΩ 이상) | HIPOT-1, 2 |
| `overhang_min_um` | um | ×1000 | ×10, um (int16 보조는 ±3,276.7 µm까지; 물리의 극단 약 −142 µm, P2 Task 8) | HIPOT-1, 2 |
| `weld_time_ms` | ms | ×1000 | ×10, ms (0.1 ms, P10 슬롯 0, P2 Task 6) | TAB-1 |
| | | | **×100,000, s** (0.01 ms; 원값이 TAB-1과 다르도록 한 칸 더 촘촘 [가정]) | **TAB-2** |
| `weld_energy_j` | J | ×1000 | ×10, J (int16 보조는 ±3,276.7 J까지) | TAB-1, 2 |
| `amplitude_um` | um | ×1000 | ×100, um (int16 보조는 ±327.67 µm까지) | TAB-1, 2 |
| `post_height_mm` | mm | ×1000 | ×1000, mm (int16 보조는 ±32.767 mm까지) | TAB-1, 2 |
| `seal_temp_c` | degC | ×1000 | ×10, degC | PKG-1, 2 |
| `seal_pressure_mpa` | MPa | ×1000 | ×1000, MPa (int16 보조는 ±32.767 MPa까지) | PKG-1, 2 |
| `seal_time_s` | s | ×1000 | ×100, s (int16 보조는 ±327.67 s까지) | PKG-1, 2 |
| `fill_g` | g | ×1000 | ×100, g | FILL-1~4 |
| `pre_weight_g`, `post_weight_g` | g | ×1000 | ×10, g (int16 보조는 ±3,276.7 g까지) | FILL-1~4 |
| `vacuum_kpa` | kPa | ×1000 | ×10, kPa (P12, P17) | FILL-1~4, DEG-1~4 |
| `charge_ah`, `discharge_ah`, `soc_ah` | Ah | ×1000 | ×1000, Ah | RACK-01~06, RACK-08~12 |
| | | | **×10, mAh** (0.1 mAh) | **RACK-07** |
| `end_v` | V | ×1000 | ×1000, V (1 mV, int16 보조는 ±32.767 V까지, P15) | RACK-01~12 |
| `max_temp_c` | degC | ×1000 | ×100, degC (int16 보조는 ±327.67 °C까지, P15) | RACK-01~12 |
| `coulombic_eff` | ratio | ×1000 | ×10000, ratio (1.0 = 10,000, int16 보조는 3.2767까지, P15) | RACK-01~12 |
| `weight_loss_g` | g | ×1000 | ×1000, g | DEG-1~4 |
| `seal2_temp_c` | degC | ×1000 | ×10, degC | DEG-1~4 |
| `ocv1_v`, `ocv2_v` | V | ×100,000 | ×100,000, V (10 µV) | OCV-1 |
| | | | **×1, uV** | **OCV-2** |
| `acir_mohm` | mOhm | ×1000 | ×1000, mOhm (int16 보조는 ±32.767 mΩ까지, P20·P22) | OCV-1, OCV-2 |
| `t_c` | degC | ×1000 | ×100, degC (int16 보조는 ±327.67 °C까지, P20 T1·P22 T2) | OCV-1, OCV-2 |
| `vis_ng_code` | code | ×1000 | ×1, code (0 정상, 1~4 외관 NG) | FIN-1, 2 |
| `thickness_mm` | mm | ×1000 | ×1000, mm (int16 보조는 ±32.767 mm까지) | FIN-1, 2 |
| `weight_g` | g | ×1000 | ×10, g (int16 보조는 ±3,276.7 g까지) | FIN-1, 2 |
| `burr_um` | um | ×1000 | | 노칭 금형 교체 초품 |

같은 값이 짝 설비에서 다른 원값으로 나오고 같은 기준 값으로 돌아옵니다(`Line_config_machines_in_other_tag_units_decode_to_the_canonical_value`). 이 세 대도 MES와 같은 판정을 합니다: 호스트가 한계를 그 설비의 태그 단위로 쓰고, 설비가 그것을 MES의 한계 그대로 읽고, 쓴 값(양자화 값)으로 판정하고, MES는 Gateway가 읽은 값으로 DB 규격 행에서 판정해 한계 위, 반 칸 옆, 한 칸 옆 어디서도 `JUDGE_MISMATCH`가 나지 않습니다(`Machines_in_other_tag_units_judge_as_MES_does`).

#### 셀 값이 싣는 특성 (`PlcUnits.CellSlots`, `config/line1.json` `measure[]`와 같음)

슬롯 0은 셀 값(int32), 슬롯 k(1~4)는 보조 k(int16)입니다. `measure[]`는 (공정, 특성)마다 한 줄이고 `slot`을 적습니다(없으면 0). 보조 슬롯의 값은 설비의 보조 난수열 `equipment:{code}:aux`에서 뽑으므로, 보조를 더해도 슬롯 0 값은 비트 하나 바뀌지 않습니다(`Extra_slots_draw_from_the_aux_stream`).

| 공정 | 슬롯 0 | 슬롯 1~4 |
|---|---|---|
| P08 | `align_mean_um` | 보조 1 `align_max_abs_um`, 보조 2 `sep_tension_n` (기록만) |
| P09 | `ir_mohm` | 보조 1 `test_voltage_v`, 보조 2 `leak_ua` (기록만), 보조 3 `overhang_min_um` (스택 최소 오버행, 설비 판정 하한 100 µm, `OVERHANG_LOW`, P2 Task 8, 0023). Hi-pot 스테이션에 X선 검사가 붙은 결합 설비로 봅니다 [가정; 실제 라인은 별도 검사 공정 V Nikon, Zeiss]. 규격 칸 2개(`ir_mohm`, `overhang_min_um`) |
| P10 | `weld_time_ms` (설비 판정, 상한 441.2 ms, `WELD_WINDOW`. 평균이 설비의 PM 뒤 측정 셀 수 1,000개마다 0.1 ms 오름, 혼 마모) | 보조 1 `weld_energy_j`, 보조 2 `amplitude_um` (기록만), 보조 3 `post_height_mm` (설비 판정, 1.10~1.30 mm, `WELD_WINDOW`). 옛 `weld_mohm`은 폐기(0021) |
| P11 | `seal_temp_c` | 보조 1 `seal_pressure_mpa`, 보조 2 `seal_time_s` (셋 다 설비 판정, 규격 칸 3개를 다 씀) |
| P12 | `fill_g` (설비 판정, 198.45~201.55 g, `FILL_QTY`) | 보조 1 `pre_weight_g`, 보조 2 `post_weight_g` (= 주액 전 무게 + 주액량, 난수 없음), 보조 3 `vacuum_kpa` (기록만, 0021) |
| P14 | `charge_ah` (값에 충방전 채널의 고정 편차가 들어 있음, P2 Task 3) | 없음 |
| P15 | `charge_ah` (채널 편차 포함, 0019부터 기록만. RACK-07이 mAh ×10으로 내므로 int16 보조에 92 Ah가 들어가지 않아 슬롯 0에 남음) | 화성 스텝 요약(P2 Task 4, 0019): 보조 1 `end_v` (설비 판정, 하한 4.191 V, `FORM_V_FAULT`. 채널 편차를 뺀 충전량에서 계산하고 난수 없음), 보조 2 `max_temp_c` (설비 판정, 상한 28.0 °C, `FORM_TEMP_HIGH`), 보조 3 `coulombic_eff` (기록만) |
| P17 | `weight_loss_g` (설비 판정, 상한 2.72 g, `DEGAS_SEAL`) | 보조 1 `vacuum_kpa`, 보조 2 `seal2_temp_c` (기록만, 0021) |
| P18 | `discharge_ah` (채널 편차 포함) | 없음 |
| P19 | `soc_ah` (채널 편차 포함) | 없음 |
| P20 | `ocv1_v` | 보조 1 `acir_mohm`, 보조 2 `t_c` (기록만, P2 Task 3, 0018). ACIR은 P22와 같은 셀 참값을 읽고 측정기 잡음만 다릅니다 |
| P22 | `ocv2_v` (설비는 범위 3.40~3.70 V만 판정) | 보조 1 `acir_mohm`, 보조 2 `t_c` (기록만). 강하 `ocv_drop_v`와 K `k_value`는 PLC에 없고 MES가 계산해 `values_extra`에 씁니다 |
| P23 | `vis_ng_code` | 보조 1 `thickness_mm`, 보조 2 `weight_g` (기록만). 등급은 PLC에 없고 MES가 `values_extra.grade`에 씁니다 |

에이징(P13, P16, P21)은 셀 값을 내지 않습니다. 특성이 없는 보조 슬롯은 ×1000으로 읽습니다 [가정]. P22의 규격 칸은 `ocv2_v` 범위 행 하나입니다(Task 7). 강하 행 `ocv_drop_v`는 MES만 쓰므로 PLC에 실리지 않습니다. 모든 설비 판정 행은 자기 슬롯의 특성 이름을 씁니다(`Spec_rows_share_the_plc_scale_of_their_slot`).

**셀 슬롯 ↔ `mdm.op_characteristics`(마이그레이션 0011).** DB는 같은 표를 `(op_id, characteristic)` 키로 둡니다: `area='cell'` 행의 `slot`이 이 표의 슬롯이고(`Op_characteristics_match_cell_slots`가 `PlcUnits.CellSlots`, `measure[]`와 대조), `judged_by`가 판정 주체, `ng_reason`이 NG 셀의 폐기 사유입니다. MES는 Track-in 응답의 규격 칸을 이 표로 찾고(`CellJudge.LimitsAsync`, 설비가 판정하는 특성만, 슬롯 순서), 보조 값은 `wip.cell_results.values_extra`에 **슬롯 번호가 아니라 특성 이름**을 키로 저장합니다(예 `{"leak_ua": 0.52}`). 이름 없는 슬롯에 값이 오면 Track-out을 `CHECK_FAILED`로 거부합니다.

#### 요약 칸의 특성 [가정]

P2 Task 1부터 Summary 칸의 특성은 **맵이 아니라 공정이** 정합니다(`PlcUnits.SummarySlots`). 같은 특성이 공정마다 다른 칸에 있을 수 있어(`line_speed_m_min`은 P03 칸 7, P04 칸 4, P05 칸 2) Gateway와 lockstep은 기록의 공정(StepCode)으로 칸을 읽습니다. 칸 수는 `PlcMap.SummarySlotCount`: 롤 8, 배치 4, 트레이 4. DB는 같은 표를 `mdm.op_characteristics`의 `area='summary'` 행으로 둡니다(`Op_characteristics_match_summary_slots`). MES는 값을 모두 `qual.run_measurements`에 특성별 한 행으로 저장하고, `judged_by='mes'` 행이 있는 특성은 Track-in 시각의 규격으로 판정합니다(`SummaryJudge`). 요약 NG는 셀을 폐기하지 않고 그 lot과 그 lot에서 나온 열린 lot(계보 `wip.material_edges`)에 Hold를 겁니다(사유는 그 행의 `ng_reason`, Hold 사유). 실행 자신의 lot은 그 Track-out으로 이미 닫혔어도(P05 모롤 lot은 슬리팅 뒤 `done`) Hold를 받습니다. 어느 lot에서 NG가 났는지 남기는 기록이고, 풀기는 사람이 합니다. 계보상 아래 lot은 공정 순서상 그 Track-out이 만든 lot뿐이며(P05 자롤), 그보다 먼저 만들어진 열린 lot이 있으면 MES는 Hold를 걸지 않고 거부합니다.

| 공정 | 맵 | 칸 1 | 칸 2 | 칸 3 | 칸 4 | 칸 5 | 칸 6 | 칸 7 | 칸 8 |
|---|---|---|---|---|---|---|---|---|---|
| P01 | BatchV2 | `solid_pct` (%), MES 판정 | `viscosity_cp` (cP) | | | | | | |
| P03 | RollV3 | `loading_mg_cm2` (mg/cm2), MES 판정 | `loading_min_mg_cm2` (mg/cm2) | `loading_max_mg_cm2` (mg/cm2) | `loading_sd_mg_cm2` (mg/cm2) | `loading_profiles` (count) | `thickness_um` (um) | `line_speed_m_min` (m/min) | `ng_length_m` (m) |
| P04 | RollV3 | `thickness_um` (um), MES 판정 | `porosity_pct` (%) | `density_g_cm3` (g/cm3) | `line_speed_m_min` (m/min) | | | | |
| P05 | RollV3 | `width_mm` (mm) | `line_speed_m_min` (m/min) | | | | | | |
| P06 | BatchV2 | `moisture_ppm` (ppm), MES 판정 | | | | | | | |
| P07 | RollV3 | `tab_ng_count` (count) | | | | | | | |
| P08 | TrayV2 | `dew_point_c` (degC), MES 판정 | | | | | | | |
| P11 | TrayV2 | `peel_n_15mm` (N/15mm), MES 판정 | | | | | | | |
| P13, P16, P21 | TrayV2 | `temp_avg_c` (degC), P16만 MES 판정 | `temp_min_c` (degC) | `temp_max_c` (degC) | `duration_s` (s) | | | | |
| P15 | TrayV2 | `curve_count` (count), 기록만 (P2 Task 5, 0020) | | | | | | | |

- 값을 실제로 내는 것은 Task 1에서는 P11 박리 표본뿐입니다. 트레이 10개마다 1개(셀 번호 첫 값 기준 [가정]), 평균 95 sd 5 N/15mm [E], MES 하한 40 N/15mm [V Pengjin 디개싱 실링 강도 ≥40 N/15mm 준용, 가정], NG면 그 트레이 lot에 `SEAL_PEEL_LOW` Hold. 파괴 시험이지만 가상 표본이라 표본 셀을 트레이에서 빼지 않습니다 [가정]. 표본 셀을 따로 빼는 흐름은 범위 밖입니다. P2 Task 2부터 전극 칸(P01, P03~P07)도 물리가 켜진 라인이 냅니다(`LinePhysics`). P01 고형분·점도, P03 로딩 다섯 칸·두께·NG 길이, P04 두께·공극률·밀도는 양극만 보냅니다. 음극은 숨은 로딩도, 공개 근거가 있는 계수도 없어 이 값들을 만들지 않고(마스크 0, 판정 G7과 수정 1차 판정) P03·P04 속도만 보냅니다 [미확인]. P05는 폭만 보내고 속도 칸은 비웁니다(슬리터 속도 근거 없음 [미확인]). P06 수분은 건조 배치의 첫 Track-out 한 번만 싣고(다른 칸 마스크 0, 판정 G7b), NG면 MES가 그 건조 배치(`run_group_id`)의 lot 전부를 Hold합니다. 묶음 전체에 거는 것은 요약이 묶음의 값인 공정(지금은 P06, `GroupValueOps`)뿐이고, `run_group_id`가 있는 다른 공정(예: 뒤에 올 에이징 랙)의 요약은 그 실행의 lot만 잡습니다. P01 배치는 다시 lot으로 Track-in하지 않고 P03이 투입(물건)으로 선언하므로, `SLURRY_QC`는 배치 lot과 함께 배치 물건(scope unit)에도 Hold를 겁니다(P03 Track-in이 투입 물건의 Hold만 보기 때문). 요약 NG가 이 Track-out 전에 만들어진 열린 하위 lot을 잡게 되면 MES는 `CHECK_FAILED`(`summary_ng_descendant_lots=N`)로 거부합니다. MES 판정은 P01 고형분 70~75 %(`SLURRY_QC`), P03 로딩 평균 19.6~20.4 mg/cm2(`LOADING_OOS`), P04 두께 58.91 ± 3 um(`THICKNESS_OOS`), P06 수분 400 ppm 이하(`DRY_MOISTURE`)이고 나머지는 기록만입니다(0017).
- P2 Task 8부터 P08(스태커)은 Track-out마다 드라이룸 이슬점을 칸 1에 싣습니다. 값은 −45 + 0.8·z이고 공장 1시간 칸마다 하나(`phys:env:dry:{floor(t/3600)}`)라 같은 시간의 Track-out은 같은 값입니다 [−45 ± 0.8 °C 가정; OU 대신 시간 칸 상수로 단순화, 가정]. MES는 상한 −40 °C로 판정하고 [P 드라이룸 −40 °C 이하], NG면 그 트레이 lot에 `DRYROOM_DEW` Hold를 겁니다(0023). 경보선 −35 °C는 문서에만 있습니다 [가정]. 에이징(P13, P16, P21)은 칸 1~4에 트레이 온도 평균·최소·최대와 체류 공장초(그 자리의 Track-in 허가부터 Track-out까지)를 싣습니다. 평균은 P13 25 + N(0, 0.5) [E], P16 챔버 60 + N(0, 0.5) [가정; V LGES 60–70 °C], P21 트레이의 숨은 랙 온도(OCV2 강하가 쓰는 값)이고, 최소·최대는 평균 ∓ 0.3 °C [E]입니다. MES는 P16 평균만 58~62 °C로 판정하고 [가정] NG면 그 트레이 lot에 `AGING_TEMP` Hold를 겁니다(묶음 공정이 아니므로 랙 전체가 아니라 그 lot만). P13·P21은 기록만입니다(P21 평균은 OCV 재계산 근거 [추정]). 체류 시간 칸(×1000, int32)은 약 24.8일까지 담습니다.
- P15 칸 1 `curve_count`는 충전 곡선 파일을 켰을 때만(`FactorySim:Curves:Root`) 보냅니다. 그 Track-out이 쓴 곡선 파일 수이고, 하나라도 쓰지 못하면 0입니다(일부 성공은 표현하지 않음 [가정]). MES는 이 값이 보낸 셀 측정값 수와 같을 때만 측정값마다 `curve_uri`를 채웁니다. 곡선 원본은 DB 밖 파일에 둡니다. 곡선을 끄면 P15는 Summary를 보내지 않아 Track-out이 Task 5 전과 같습니다.
- SummaryMask 비트가 0인 칸은 값이 없는 것이고 그 워드는 읽지 않습니다(표본이 없는 9트레이). 비트가 1인데 그 공정이 이름을 두지 않은 칸은 버리지 않고 `summary.{k}`라는 이름(어떤 특성도 아님, ×1000)으로 MES에 보내고, MES가 Track-out을 `CHECK_FAILED`로 거부합니다(이름 없는 셀 보조 슬롯과 같은 규칙). 설비 쪽 쓰기(`EquipmentRecord.Encode`)는 그 공정에 칸이 없는 특성을 거부합니다.
- **꼭 있어야 하는 요약 (최종 검토 2번, 0024).** MES 판정 요약 중 `mdm.op_characteristics.required`가 있는 것은 Track-out에 빠지면 통과가 아니라 Hold입니다: 실행의 Track-in 시각에 규격 행이 있는데 값이 없으면 MES가 그 lot(과 계보상 아래 lot, P06이면 같은 건조 묶음 lot 전부)에 품질 Hold `SUMMARY_MISSING`(분류 hold)을 겁니다. 판정 요약 중 실패 쪽으로 열려 있던 마지막 판정을 닫은 것입니다. `every_run`: P08 `dew_point_c`, P16 `temp_avg_c`. `cathode`(양극 설비 `pole = 'C'`에서만): P01 `solid_pct`, P03 `loading_mg_cm2`, P04 `thickness_um` — 음극 슬러리·흑연은 근거 계수가 없어 FactorySim이 그 값을 보내지 않습니다 [미확인]. `group_first`: P06 `moisture_ppm`, 건조 묶음의 첫 Track-out만(같은 설비·`run_group_id`의 다른 실행이 이미 저장했으면 필요 없음). P11 박리 표본(트레이 10개에 1개)은 판정하지만 필수가 아닙니다. 규격 행이 없는 요약은 판정하지 않으므로 필수도 아닙니다(stacker-only 시나리오·시험 고정 자료는 변화 없음). **판정 시각 차이(받아들인 N2 간극).** MES의 요약 판정(`SummaryJudge`)은 실행의 Track-in 시각에 유효한 규격 행으로 판정하고, INV-M7의 요약 부분은 `qual.run_measurements.measured_at`(Track-out 시각)에 유효한 행으로 다시 판정합니다. 실행 도중에 규격이 바뀌면 둘이 다른 행을 볼 수 있고 그때 INV-M7이 위반을 셉니다. 셀 판정과 같은 간극이며(N2) 고치지 않고 받아들였습니다.

#### 태그 단위 변환

| 태그 단위 | 기준 단위 | 기준 값 |
|---|---|---|
| m/s | m/min | raw × 60 / 배율 |
| mm/s | m/min | raw × 60 / (배율 × 1000) |
| mV | V | raw / (배율 × 1000) |
| uV | V | raw / (배율 × 1,000,000) |
| uA | mA | raw / (배율 × 1000) |
| mAh | Ah | raw / (배율 × 1000) |
| mg | g | raw / (배율 × 1000) |
| min | s | raw × 60 / 배율 |
| ms | s | raw / (배율 × 1000) |
| s | ms | raw × 1000 / 배율 (TAB-2의 용접 시간, P2 Task 6) |

#### 예 (시험 `Gateway_converts_raw_words_to_canonical_units`)

| 설비 태그 | 원값 | 배율, 태그 단위 | 기준 값 |
|---|---|---|---|
| 코터 라인 속도 | 9000 | ×100, m/min (9000 × 0.01) | 90.00 m/min |
| 코터 라인 속도 | 15 | ×10, m/s (15 × 0.1 m/s = 1.5 m/s) | 90 m/min |
| OCV-1 전압 | 365,123 | ×100,000, V (10 µV 단위) | 3.65123 V |
| OCV-2 전압 | 3,651,200 | ×1, uV (line 1 설정) | 3.6512 V |
| TAB-1 용접 시간 | 4,412 | ×10, ms | 441.2 ms (P10 상한, 0021) |
| TAB-2 용접 시간 | 44,120 | ×100,000, s (line 1 설정) | 441.2 ms |
| RACK-07 충전 용량 | 893,000 | ×10, mAh (line 1 설정) | 89.3 Ah (0019 전 P15 하한) |
| RACK 화성 종료 전압 | 4,191 | ×1000, V (보조 1) | 4.191 V (P15 하한, 0019) |

#### 칸별 표현 범위

| 칸 | 원값 범위 | ×1000일 때 | ×100,000일 때 |
|---|---|---|---|
| 셀 값, Summary, 규격 칸 Lsl·Usl, FirstArticleBurr (int32) | ±2,147,483,647 (−2,147,483,648은 없음) | ±2,147,483.647 | ±21,474.83647 |
| 셀 보조1~4 (int16) | ±32,767 (−32,768은 없음) | ±32.767 | ±0.32767 (OCV는 보조 칸에 두지 않음) |
| InputQty (uint32) | 0~4,294,967,295 | 0~4,294,967.295 | |
| QtyGood, QtyBad, QtyAbort, SlotNo (uint16) | 0~65,535 | | |

범위를 넘는 값은 자르지 않고 쓰기 전에 오류로 막습니다(`PlcUnits.ToRaw`).

### 3.8 경보 코드표

경보는 ResultCode 4(발생), 5(복귀)의 ReportCode에 코드 글자로 실립니다 [가정: 번호 대신 글자. 글자 칸 20자에 모든 코드가 들어감]. 표의 정본은 `config/line1.json` `alarms`이고 MES가 유형별로 받는 코드인지 확인합니다. 값은 전부 가상입니다 [가정].

| 유형 | 코드 (우선순위) |
|---|---|
| roll | `WEB_BREAK` (1), `TENSION_HIGH` (2), `TENSION_LOW` (2), `SPEED_DEVIATION` (3), `DRYER_TEMP_DEV` (2), `THICKNESS_OOS` (2), `UNWIND_EMPTY` (3), `DOOR_OPEN` (4) |
| batch | `MIXER_OVERLOAD` (1), `VISCOSITY_HIGH` (2), `VACUUM_LOW` (2), `TEMP_DEVIATION` (2), `LEVEL_LOW` (3), `VALVE_FAULT` (2), `AGITATOR_STOP` (1), `LID_OPEN` (4) |
| single | `TI_TIMEOUT` (3), `TRAY_JAM` (2), `VISION_FAIL` (3), `PROBE_CONTACT_FAIL` (2), `VACUUM_LOSS` (2), `SERVO_FAULT` (1), `BARCODE_NOREAD` (3), `DOOR_OPEN` (4), `RECIPE_MISMATCH` (2) |
| long | `CHANNEL_FAULT` (2), `OVER_TEMP` (1), `CONTACT_FAIL` (2), `POWER_DIP` (1), `CHAMBER_DOOR` (4), `TRAY_MISPLACED` (3), `COMM_LOSS` (2), `SENSOR_DRIFT` (3) |
| logistics | `FORK_JAM` (1), `POSITION_ERROR` (2), `LOAD_NOT_PRESENT` (2), `DOUBLE_LOAD` (1), `AISLE_OBSTRUCTED` (2), `DRIVE_FAULT` (1), `ENCODER_ERROR` (3), `SAFETY_SCAN` (4) |

## 4. 문자열 인코딩: "lot ID 20자를 워드 몇 개에 어떤 순서로 넣었습니까"

**10워드(주소 6~15)입니다. 한 워드에 2글자, 앞 글자가 상위 바이트(big-endian)입니다. 남는 칸은 0x0000입니다.**

예 `LOT-2026-11-08-00042` (20자):

```text
워드 6  = 'L''O' = 0x4C4F
워드 7  = 'T''-' = 0x542D
 ...
워드 15 = '4''2' = 0x3432
```

짧은 문자열은 앞에서부터 채우고 나머지를 0으로 둡니다. `T-00412`(7자)를 4워드에 넣으면 `0x542D 0x3030 0x3431 0x3200`입니다. 마지막 글자 `2`는 상위 바이트, 하위 바이트는 0입니다. 읽을 때는 첫 0x00 바이트에서 멈춥니다.

| 이유 | 설명 |
|---|---|
| 상위 바이트 먼저 | 맵 문서와 메모리 덤프를 눈으로 읽으면 글자 순서대로 보입니다 [가정: 벤더마다 다름] |
| 빈칸을 0으로 | 공백 문자와 "비어 있음"을 구분합니다 |
| 길이를 넘으면 거부 | 21자를 20자 칸에 넣으면 잘리는 대신 쓰기 전에 오류로 막습니다. 잘린 lot 코드가 다른 lot와 맞물리는 사고를 막습니다 |
| 비 ASCII 거부 | 한글은 바이트 수가 인코딩마다 달라 칸 계산이 깨집니다 |

글자 칸 너비(M1): 물건·lot·자재 코드 20자(`COIL-C-000231`, `STACK-0098123`, `CELL-00098123`, `ML-ELECTROLYTE-58`), 금형 10자(`DIE-C2-B`), 위치와 설비 12자(`RACK-01-P03`, `HIPOT-1-PORT`, `WH-0001`, `TANK-2`), 트레이 8자(`T-00412`), 보고 코드 20자(`PROBE_CONTACT_FAIL`). `Codes_fit_their_areas`와 `Line1_seed_units_limits_and_codes_fit_the_maps`(seed의 가장 긴 코드)가 확인합니다.

숫자 인코딩: 두 워드 값은 상위 워드 먼저입니다. int32와 int16은 2의 보수이고 최솟값이 "없음"입니다.

## 5. 쓰기 순서와 반쯤 쓰인 기록 감지

설비는 Track-in/out 요청 때 다음 순서로 씁니다. (M1 맵도 같습니다. 체크섬은 각 맵 설비 영역의 마지막 워드이고, `EquipmentRecord.Write`가 이 순서로 씁니다.)

```text
1 페이로드 워드 0~26 (Seq, 코드, 수량, 공장 시각 ...)
2 체크섬 워드 27
3 요청 비트 (TrackInReq 또는 TrackOutReq) = 1      <- 마지막
```

호스트도 같은 순서입니다. (요청마다 `Seq`를 새로 발행합니다. Track-in, 시작, Track-out은 서로 다른 `Seq`입니다.) **결과 워드, 거부 코드, seq 에코, 체크섬(32~37)을 쓰고, 거부면 `TrackInNg`, 마지막에 `TrackInAck`를 올립니다.** Ack는 "응답이 완성됐다"는 뜻입니다. Ng가 Ack보다 늦으면 설비가 Ack만 보고 허가로 읽는 틈이 생기므로 Ack를 맨 뒤에 둡니다. 비트는 상대가 응답한 뒤에만 내립니다. (M1 맵의 호스트는 응답 워드를 주소 순서로 씁니다: 레시피, 결과, 거부 번호, 규격 칸(칸마다 행, 슬롯, 하한, 상한), 남은 시간, 골라냄 마스크(트레이) 또는 목적지, 트레이. 그다음 seq 에코, 체크섬, Ng, Ack입니다. 모든 워드를 먼저 계산해 두고, 계산이 실패하면 아무것도 쓰지 않습니다.)

**설비가 시작해도 되는 조건 (`PlcMap.CanStart`)**: 네 가지가 모두 참이어야 합니다.

1. `TrackInAck`가 켜져 있다
2. `HostSeqEcho`가 자신이 보낸 `Seq`와 같다 (이전 요청의 낡은 응답을 거른다)
3. 호스트 체크섬이 맞다 (반쯤 쓰인 응답을 거른다)
4. `HostResultCode`가 허가(0)이고 `TrackInNg`가 꺼져 있다

하나라도 틀리면 시작하지 않습니다. 시험이 조건마다 하나씩 실패 경우를 확인합니다.

### 중단 지점별 읽는 쪽 동작

| 끊긴 지점 | 상태 | 읽는 쪽이 하는 일 | 이유 |
|---|---|---|---|
| 체크섬 쓰기 전 | 페이로드 일부 또는 전부, 체크섬 옛 값, 요청 비트 꺼짐 | 아무것도 읽지 않는다 | 비트가 꺼져 있으니 아직 요청이 아닙니다. 비트가 켜지기 전에는 데이터를 보지 않는 것이 규칙입니다 |
| 체크섬 쓴 뒤, 비트 쓰기 전 | 데이터와 체크섬 완성, 비트 꺼짐 | 아무것도 읽지 않는다. 쓰는 쪽이 재시작하면 같은 `Seq`로 비트만 올린다 | 데이터는 완성돼도 요청은 비트가 알리는 것입니다. 재시도가 같은 `Seq`이므로 `txn_id`가 같아 중복이 안 됩니다 |
| 비트가 이미 켜짐 | 완성된 기록 | 데이터를 읽고 체크섬을 확인한다. 맞으면 처리, 틀리면 버리고 다시 읽는다. 응답 전에는 비트를 내리지 않는다 | 비트가 켜졌다는 것은 데이터가 완성됐다는 약속이지만, 다음 기록이 덮어쓰는 중일 수 있어 체크섬과 `Seq`로 한 번 더 확인합니다 |

- 읽는 쪽은 비트가 올라온 것을 본 뒤에만 데이터를 읽습니다.
- 읽은 뒤 체크섬을 다시 계산해 맞는지 봅니다. 안 맞으면 쓰는 중이었다는 뜻이므로 버리고 다시 읽습니다.
- `Seq`를 두 번 읽어(읽기 전, 후) 같은지 봅니다. 사이에 새 기록이 덮어썼다면 다릅니다.
- **한계:** 합 체크섬은 한 워드가 올라가고 다른 워드가 같은 만큼 내려가면 놓칩니다. 반쯤 쓰인 기록을 잡는 용도이고 변조 방지가 아닙니다 [가정]. 필요하면 CRC-16으로 바꿀 수 있고 바꿔도 맵 구조는 같습니다.

### 시작 이벤트

시작 이벤트에는 자기 비트가 없습니다. `TrackInReq`가 내려가는 것이 알림입니다. 그래서 설비는 시작 기록을 먼저 쓰고 비트를 내리며, 호스트는 비트가 내려간 것을 본 뒤 기록을 읽습니다.

| `TrackInReq`가 내려갔을 때 기록 | 호스트가 하는 일 |
|---|---|
| `ResultCode` 3 (시작) | 시작 기록을 스풀에 커밋하고, Track-in 행을 닫고, Ack를 내리고, `POST /api/v1/start` |
| 그 외, 응답이 거부였음 | Track-in 행을 닫고 Ack를 내림. 거부에는 시작이 없습니다 |
| 그 외, 응답이 허가였음 | 허가를 아무도 쓰지 않았습니다. `dropped`를 세고 행을 닫고 Ack를 내림 (복구표 A×I, M3가 Abort) |

- **Track-in 행은 Ack가 아니라 시작에서 닫힙니다.** Ack는 응답을 썼다는 뜻이고, 시작은 설비가 그 응답을 썼다는 뜻입니다.
- **설비는 `TrackInAck`가 올라가 있는 동안 새 기록을 쓰지 않습니다.** Track-out 기록도, 다음 Track-in 요청도 마찬가지입니다. 호스트가 시작 기록을 읽기 전에 덮어쓰지 않기 위해서입니다. 호스트가 없으면 어차피 다음 응답도 받지 못합니다. Track-out 쪽 제한 시간과 경보는 낡은 `TrackOutAck`와 같습니다 (6장). 유휴 상태에서 기다릴 때는 경보가 없습니다 [가정].
- **호스트가 낡은 응답으로 판단하려면 완성된 Track-in 요청 기록이 있어야 합니다.** 비트와 워드는 OPC 읽기 두 번이라 한 시점의 값이 아닙니다. `TrackInReq=1`을 읽은 뒤 워드를 읽으면 설비가 그 사이에 쓴 시작 기록이 보일 수 있습니다. 이때 `Seq`만 비교하면 낡은 응답으로 오판해 Ack를 내리고 시작을 잃습니다. 그래서 시작 기록이면 처리하고 Ack는 유지합니다. 또 워드를 읽은 뒤 비트를 다시 읽어 바뀌었으면 그 패스를 버리고 다시 읽습니다.
- 그래도 시작이 사라지면(설비 재시작) Track-out이 A에서 R을 거쳐 D로 갑니다 (복구표 A×F). 이때 `started_at`과 `start_txn_no`는 비어 있습니다. 모르는 시각을 지어내지 않습니다.
- MES가 시작을 거부하면 Track-out과 같이 스풀에 격리합니다. 설비는 이미 시작했으므로 돌려보내지 않습니다.

### 같은 기록으로 다시 요청할 때

설비가 재시작해 같은 기록으로 `TrackInReq`를 다시 올리면 호스트는 지난 응답을 다시 쓰지 않습니다. 닫힌 행을 같은 바이트로 `pending`에 되돌려 **MES가 다시 판단하게 합니다.** 끝난 실행이면 `revoked`(HostRejectCode 7), 진행 중이면 `ALREADY_RUNNING`입니다.

MES가 판단하려면 시작이 MES에 도착해 있어야 합니다. 도착하지 않았으면 MES는 허가(A) 상태로 답하고, 이미 시작한 물건이 두 번 시작됩니다.

| 그 뒤의 시작 행 | 호스트가 하는 일 |
|---|---|
| 아직 스풀에 있음 | 도착할 때까지 기다린 뒤 되돌립니다 |
| `dead` 또는 `quarantine` | 도착할 일이 없습니다. 행을 `held`로 두고 응답하지 않습니다. 설비는 대기하고 `/status`의 `heldRequests`에 보입니다. 담당자가 판단합니다 |

### 비트 흐름

```text
Track-in:  설비 페이로드 -> 체크섬 -> TrackInReq=1
           호스트 결과/거부코드/seq 에코 -> 체크섬 -> (거부면 TrackInNg=1) -> TrackInAck=1 (마지막)
           설비 시작 기록(새 Seq, ResultCode 3) -> 체크섬 -> TrackInReq=0
           호스트 시작 기록을 SQLite에 커밋 -> TrackInAck=0, TrackInNg=0 -> POST /api/v1/start (A->R)
Track-out: (TrackInAck가 내려간 뒤에만) 설비 결과 -> 체크섬 -> TrackOutReq=1
           호스트 SQLite 커밋 -> TrackOutAck=1
           설비 TrackOutReq=0, 배출 -> 호스트 TrackOutAck=0
```

크레인과 설비 보고도 같은 비트 흐름입니다. 크레인은 Track-in 자리에 이동 요청과 집기, Track-out 자리에 내려놓음을 싣고(3.4절 크레인), 설비 보고는 Track-out 자리에 ResultCode 4~8로 싣습니다(3.6절). 잠금 모드의 `DirectChannel`과 라이브의 Gateway `HandshakeWorker`는 같은 `EquipmentRecord`로 읽어 같은 요청 바이트를 만들고 같은 응답 워드를 씁니다(`DecodeParityTests`).

## 6. 제한 시간

요청 비트를 올린 뒤 응답이 제한 시간 안에 오지 않으면 설비는 대기하고 `Alarm`을 올립니다. 시간 값은 설정이고 이 문서가 정하지 않습니다. 시뮬레이터의 기본값은 실제 시간 기준입니다 [가정].

| 경보 | 조건 | 기본값 | 설비 동작 |
|---|---|---|---|
| `TI_TIMEOUT` | TrackInReq 뒤 유효한 Ack가 없음 | 10초 | Blocked. 요청 비트 유지. 늦게 유효한 응답이 오면 경보를 내리고 시작 |
| `TO_TIMEOUT` | TrackOutReq 뒤 TrackOutAck가 없음, 또는 공정이 끝났는데 낡은 TrackOutAck나 시작 기록을 기다리는 TrackInAck가 안 내려감 | 10초 | Blocked. 결과와 비트 유지(Ack가 남아 있으면 요청을 아직 올리지 않음). Ack가 오거나 남은 Ack가 내려가면 경보를 내리고 진행 |

공정 시간은 공장 시간(배속 적용)이고 제한 시간은 실제 시간입니다.

## 7. 코드 위치

- `ProvingLine.Contracts/Plc/PlcMemory.cs` 비트·워드 배열, 범위 검사
- `ProvingLine.Contracts/Plc/PlcMap.cs` 위 표(M0 호환 맵과 M1 맵 네 개), `PlcMap.For`, `WithScales`, 체크섬, `CanStart`
- `ProvingLine.Contracts/Plc/PlcUnits.cs` 기준 단위, 기본 배율, 태그 단위 변환, 양자화
- `ProvingLine.Contracts/Plc/EquipmentRecord.cs` 기록 읽기(`Decode`)와 쓰기(`Encode`, `Write`), 기록에서 요청 만들기
- `ProvingLine.Contracts/Plc/HostAnswer.cs` 호스트 쓰기 순서, 거부 번호표, 설비 쪽 응답 읽기(`Read`)
- `ProvingLine.Contracts/Plc/PlcView.cs` 쓰는 쪽별 창. 상대 영역을 쓰면 예외
- `ProvingLine.Contracts/Plc/AsciiWords.cs` 문자열 인코딩
- `ProvingLine.Contracts/Plc/MelsecNotation.cs` 표의 `MELSEC` 열(B·W 디바이스 표기, 16진)
- `src/Eap.Gateway/HandshakeWorker.cs` 읽는 쪽 규칙(비트 먼저, 체크섬, 두 번 읽기), Ack 시점
- `src/Eap.Gateway/IPlcTransport.cs` 전송 인터페이스와 `PlcTransports.Create`. `PlcClient.cs`(OPC UA), `SlmpTransport.cs`(SLMP 3E 바이너리), `HsmsTransport.cs`(HSMS, PLC 이미지 터널)가 구현
- `ProvingLine.Contracts/Plc/Slmp.cs` SLMP 3E 바이너리 프레임 부호화·해독, 끝 코드, 국번 번호 규칙(양쪽이 같이 씀)
- `src/FactorySim/Slmp/SlmpServer.cs` SLMP 서버. OPC 노드 관리자와 같은 소유권 규칙(설비 칸 쓰기는 `EndWriteRefused`)
- `ProvingLine.Contracts/Secs/SecsItem.cs`·`HsmsFrame.cs`·`PlcImageTunnel.cs` SECS-II 아이템, E37 프레임·제어 메시지·타이머, 터널 메시지 본문(양쪽이 같이 씀)
- `src/FactorySim/Secs/HsmsEquipmentServer.cs` HSMS 서버(Passive). 같은 소유권 규칙(설비 칸 쓰기는 HCACK 3)
- `src/FactorySim/Lockstep/DirectChannel.cs` 잠금 모드의 호스트. 같은 기록 번역, 같은 쓰기 순서
- `tests/Contracts.Tests/PlcTests.cs` M0 맵: 라운드트립, 길이 초과, 부분 쓰기 감지, 비트 소유권
- `tests/Contracts.Tests/PlcMapV2Tests.cs` M1 맵: 칸 겹침, 체크섬 범위, 유형별 라운드트립, 코드 길이, 단위 변환, 거부 번호, 이 문서와의 대조
- `tests/Contracts.Tests/SlmpFrameTests.cs` SLMP 프레임 바이트, 니블 비트, 끝 코드
- `tests/Contracts.Tests/SecsTests.cs` E37 프레임·SECS-II 아이템 바이트, 잘못된 아이템·길이 거부
- `tests/Sim.Tests/HsmsServerTests.cs` `Data_before_select_is_rejected`, `Linktest_is_answered`, 변경 보고, HCACK, 잘못된 프레임은 그 연결만 닫음, T7, Separate
- `tests/Gateway.Tests/HsmsTransportTests.cs` 호스트 쪽 실패: 답 없는 호스트 쓰기(`CommandTimeout`), Reject.req 수신, 읽을 수 없는 S6F11 → 링크 실패, 워커 깨움, 다시 접속
- `tests/E2E.Tests/HandshakeE2ETests.cs` `Same_cycle_over_each_transport`(OPC UA·SLMP·HSMS 같은 사이클), `Slmp_link_loss_reconnects_and_cycle_completes`, `Slmp_server_refuses_a_host_write_to_equipment_words`, `Hsms_host_write_to_equipment_words_is_refused`, `Hsms_link_loss_reconnects_and_cycle_completes`
- `tests/Gateway.Tests/SlmpTransportTests.cs` SLMP 읽기의 호출자 취소와 감시 시간 초과(링크 실패)
- `tests/E2E.Tests/DecodeParityTests.cs` 잠금 모드와 Gateway가 같은 PLC 워드에서 같은 요청 바이트와 같은 응답 워드를 만드는지, seed의 단위·한계·코드가 맵에 맞는지
