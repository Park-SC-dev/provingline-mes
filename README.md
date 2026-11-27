# ProvingLine

**가상 리튬이온 배터리 공장과, 그 공장을 돌리는 C# MES·WMS.** 설비 59대·공정 25개짜리 가상 공장이 실제 설비처럼 PLC 신호로 MES와 주고받고, MES는 투입 판정부터 품질 판정, 추적, 창고, 출하까지 처리합니다. 모든 판단이 맞았는지는 데이터베이스 불변식 45개와 시험으로 확인합니다.

> *A virtual lithium-ion battery plant (59 machines, 25 operations) talking PLC handshakes to a C# MES and WMS on PostgreSQL, with React operator screens, a 3D plant view, and Gemini explanations that never compute numbers. The plant, company, people and data are fictional. The code is written with AI (Claude Code); the owner directs, reviews and tests it.*

![라인 현황 화면](docs/images/overview.png)

- **가상입니다.** 공장, 회사, 사람, 데이터는 모두 지어낸 것이고 실제 공장이나 기업과 관계가 없습니다. 공정 값은 공개 자료를 참고한 가정입니다.
- **AI로 작성했습니다.** 코드는 Claude Code가 씁니다. 소유자가 무엇을 만들지 정하고, 검토하고, 시험을 요구합니다.

## 무엇을 보여 주나

| MES 영역 | 이 저장소에서 하는 일 |
|---|---|
| 설비 연동(EAP) | Gateway가 설비 55대와 PLC 핸드셰이크를 합니다. 전송은 OPC UA가 기본이고, 같은 핸드셰이크가 SLMP 3E와 최소 HSMS(SEMI E37, GEM 아님)에서도 돕니다. 서버가 죽어도 요청을 SQLite 스풀에 보관했다가 한 번씩만 보냅니다 |
| 공정 제어 | Track-in 12개 조건을 한 번에 판정하고(규칙 버전 TI-4), Start, Track-out, Q-time Hold, 크레인 반송, 출하까지 처리합니다. 모든 거래는 응답과 함께 장부에 남고, 같은 요청을 다시 보내면 같은 답을 줍니다 |
| 품질 | 측정값을 그 시각에 유효했던 규격으로 판정합니다. 출하 전 OCV 검사는 같은 트레이 셀들의 중앙값과 비교해 판정합니다. SPC 관리도는 처음 25점의 평균 ± 3σ를 관리 한계로 씁니다 |
| 추적 | 셀 → 스택 → 코일 → 슬릿 롤 → 모롤 → 슬러리 배치까지 거꾸로 올라가고, 어느 금형으로 몇 번째 찍었는지까지 봅니다. 과거 어느 시점의 상태도 다시 볼 수 있습니다 |
| 원인 후보 | 불량 셀 하나를 고르면, 같은 기간에 같은 검사를 받은 셀을 거쳐 간 설비·재료 lot별로 나눠 NG 비율을 비교합니다. 1위 후보를 거친 셀을 빼고 다시 세어, 같은 시기에 함께 쓰여 높아 보였을 뿐인 후보를 가려냅니다 |
| WMS | 입고 예정(ASN), 입고 검사, 먼저 만료되는 것부터 불출(FEFO), 완제품 재고, 출하 할당, 8시간마다 재고 대사. 같은 트레이를 32곳이 동시에 할당해도 한 곳만 성공합니다 |
| 데이터 무결성 | 스키마를 SQL로 먼저 쓰고(마이그레이션 30개), 열마다 존재 이유를 COMMENT로 남깁니다(표 70개, 열 491개). 불변식 45개를 DB 제약·트리거·주기 점검으로 지킵니다 |
| 운영 화면 | React 19 + TypeScript. 메뉴 12개, 3D 공장, 화면마다 도움말. 숫자 옆의 "개발자 보기"를 켜면 그 숫자를 만든 SQL이 보입니다 |
| AI 보조 | Gemini가 MES가 센 숫자를 사람이 읽을 문장으로 풀어 줍니다(설명 6종). 설비가 멈추면 AI가 근무 중인 담당자에게 메신저로 알리고, 답이 없으면 담당자의 언어로 전화를 겁니다 |

### 데모에 심어 둔 원인

데모 데이터에는 분리막 lot `ML-SEPARATOR-08`에 미세 구멍(pinhole)이 있다는 원인을 일부러 넣었습니다. 셀 추적 화면의 원인 후보 표가 이 lot을 1위로 찾습니다.

- 이 lot을 거친 셀은 3,255개이고 그중 NG가 32개(0.98%)입니다. 20일 전체의 나머지 셀 50,640개와 비교하면 약 3.9배이고 [계산], 화면이 비교하는 NG 판정 앞뒤 36시간 안에서는 4.0배입니다.
- 처음에는 같은 시기에 쓰인 전해액·파우치·슬러리·코일 lot도 함께 높아 보였습니다. 분리막 08을 거친 셀을 빼고 다시 세면 이들의 NG는 0~1개만 남아, "앞 후보와 겹침"으로 내려갑니다.
- 원인을 끄려면 `config/line1.json`의 `defects`를 비우면 됩니다.

![셀 추적의 원인 후보 표](docs/images/trace-cause.png)

## 화면

| 그룹 | 메뉴 | 내용 |
|---|---|---|
| 운영 | 라인 현황 | 공정 25칸의 작업 중·대기 lot, 멈춘 설비, 확인할 일. AI 교대 요약, 작업 거부 표 |
| | 3D 공장 | 멈춘 설비는 빨간 경광등. 설비를 고르면 근무자와 연락처 |
| | 창고 | 원자재가 며칠치 남았는지, 다음 트럭, 입고 검사, 재고 대사 |
| | 호출 | AI 당번 호출 기록, 메신저 알림함, 통화 시연, 한국어 통화 기록 |
| 추적 | Lot 조회 | lot이 지나온 공정·설비·시각·불량 수 |
| | 셀 추적 | 측정값의 규격 안 위치, 계보, 금형, 같은 트레이 비교, 원인 후보 순위 |
| 품질·시스템 | 불변식 점검 | 45개 규칙의 위반 건수 |
| | SPC 관리도 | 롤과 배치마다 저장한 값의 관리도 |
| | 과거 시점 | 정한 시각의 진행 상태와 그때 규격 |
| | 데이터 사전 | DB 표와 열마다 왜 있는지, 누가 쓰는지 |
| 안내 | Gemini 연결 | 본인 키를 등록하고 연결 확인 |
| | 도움말 | 화면별 도움말 17편 |

| 3D 공장 | 창고 |
|---|---|
| ![3D 공장](docs/images/factory-3d.png) | ![창고](docs/images/warehouse.png) |

## AI가 하는 일과 하지 않는 일

- **숫자는 MES가 셉니다.** Gemini에는 MES가 계산한 근거와 읽는 순서를 넘기고, Gemini는 그것을 문장으로 옮기기만 합니다. 화면에는 근거 원본을 같이 보여 줍니다.
- **결정은 사람이 합니다.** AI 답에는 "AI 초안 · 숫자는 MES 기준, 보류·정지·폐기는 사람이 정합니다"가 붙습니다. AI가 쓸 수 있는 도구는 MES 읽기 전용 조회뿐이라, 설비를 바꾸거나 Hold를 걸거나 거래를 만들 수 없습니다.
- **설명 6종.** 교대 요약, 셀 품질, 원인 후보, 작업 거부, 창고 자재, 멈춘 설비 점검(`POST /api/oncall/brief/{topic}`).
- **통화.** 설비가 고장으로 멈추면 그 구역의 근무 중인 담당자에게 메신저로 먼저 알리고, 정해진 시간 안에 확인이 없으면 AI가 전화를 겁니다. 통화는 담당자의 언어(한국어·영어·헝가리어)로 하고, 기록은 한국어로 남습니다. 음성 인식과 합성은 ElevenLabs, 대답은 Gemini가 맡습니다.
- **통화의 근거 검사.** 통화에서 AI 문장에 나온 숫자와 설비 코드가 이번 통화의 조회 결과에 없으면, 서버 코드가 그 문장을 "확인할 수 없습니다"로 바꿉니다. 이 검사는 통화에만 있고, 설명 6종에는 없습니다.
- **실제 전화망은 쓰지 않습니다.** 통화는 브라우저의 통화 시연 화면(데스크톱 Chrome)에서 합니다. ElevenLabs 키가 없어도, 미리 녹음한 헝가리어 통화를 재생하고 Gemini가 쓴 한국어 통화 기록 초안까지 볼 수 있습니다.

## 구조

```
FactorySim ──OPC UA / SLMP / HSMS──> Eap.Gateway ──HTTP──> Plant.Api ──> PostgreSQL 18
 (가상 PLC 59대)                      (스풀, 재전송)          (Plant.Mes 규칙)     ▲
                                                                                   │ 읽기 전용
                                          OnCall (Gemini, ElevenLabs) ──> Ops.Console + ops-web (React)
```

| 경로 | 역할 |
|---|---|
| `src/FactorySim` | 가상 PLC와 공장. 결정론 커널, 잠금 모드(OPC UA 없이 같은 MES 규칙을 직접 불러 같은 시드면 같은 결과), OPC UA 서버 |
| `src/FactorySim.Physics` | 셀의 숨은 상태. 금형 마모 → burr → 내부 단락 → 자가방전처럼 측정값이 원인에서 나오게 합니다. MES는 이 상태를 모릅니다 |
| `src/Eap.Gateway` | 설비 게이트웨이. 설비마다 따로 읽고, SQLite 스풀로 한 번씩만 전달 |
| `src/Plant.Mes` | MES·WMS 규칙. API와 잠금 모드가 같은 코드를 부릅니다 |
| `src/Plant.Api` | MES API(5180) |
| `src/Plant.Migrator` | SQL 마이그레이션 적용과 검사 |
| `src/Plant.Checkpoint` | 공장 상태 저장·검증·복원 |
| `src/Ops.Console` | 운영 화면 호스트(5181). `/api`는 읽기만 Plant.Api로 넘기고, `/api/oncall`은 OnCall로 넘깁니다 |
| `src/ops-web` | 운영 화면(React). 디자인 규칙은 `docs/DESIGN.md` |
| `src/OnCall` | AI 당번 호출과 AI 설명(5186) |
| `db/` | 마이그레이션, 기준정보, 불변식 |
| `tests/` | 단위·통합·E2E 시험 |

## 실행

macOS(Apple Silicon)와 Homebrew 기준입니다. CI는 Ubuntu에서 빌드와 시험만 돌리고, 데모 스크립트는 macOS에서만 확인했습니다.

### 준비

```bash
brew install dotnet@10 postgresql@18 node f1bonacc1/tap/process-compose
git clone https://github.com/Park-SC-dev/provingline-mes.git && cd provingline-mes
./demo doctor        # 빠진 것을 알려 줍니다
```

- .NET SDK는 10이어야 합니다(`global.json`). `brew install dotnet`은 지금 11을 설치하니 `dotnet@10`을 쓰세요.
- Node.js는 20.19 이상 또는 22.12 이상이 필요합니다.

### 데모 데이터 받기 (권장, 약 1분)

공장 20일을 돌린 데이터베이스를 릴리스에 올려 두었습니다. 받아서 복원하면 바로 화면이 켜집니다.

```bash
./demo restore release:demo-data-20d --yes   # gh(GitHub CLI) 로그인 필요
```

gh가 없으면 [릴리스 페이지](https://github.com/Park-SC-dev/provingline-mes/releases)에서 `.dump`와 `.dump.json` 두 파일을 받아 `./demo restore <받은 .dump 파일> --yes`로 복원하세요.

http://localhost:5181 을 여세요. 이 데이터는 시간이 흐르지 않는 기록이라 라인 현황의 설비 불빛은 "확인 필요"로 보입니다.

직접 채우려면 `scripts/demo-busy.sh 20`을 실행합니다. 공장 20일을 잠금 모드로 돌리고, 약 4시간 걸립니다.

### Gemini 연결 (선택)

왼쪽 메뉴의 **Gemini 연결**에서 Google AI Studio 키를 붙여 넣고 **확인하고 연결**을 누르세요. 키는 `~/.config/provingline/gemini.env`에 저장되고 저장소에는 들어가지 않습니다. 실시간 통화에는 ElevenLabs 키(`~/.config/elevenlabs/.env`)도 필요합니다. Gemini 무료 등급은 보낸 내용을 Google이 제품 개선에 쓸 수 있으니, 실제 공장 데이터에는 쓰지 마세요.

### 시험

```bash
./demo start --no-line     # 시험이 쓸 PostgreSQL(55440)을 켭니다
dotnet test
```

화면 시험(Playwright)은 브라우저를 한 번 받아야 합니다. `./demo doctor`가 명령을 알려 줍니다.

## 시험과 측정

- 시험은 xUnit 메서드 1,073개, 실행 단위로 1,459개입니다. 2026-11-27 CI(Ubuntu)에서 1,442개 통과, 17개 건너뜀(긴 시험과 강제 종료 시험), 실패 0개였습니다. CI는 빌드, 시험, 금지 표현 검사, 비밀 검사(gitleaks)를 돌립니다.
- 강제 종료 시험: 커밋 직후 응답 전에 API를 196번, Gateway를 51번 강제로 죽여도 장부와 설비 원장이 모두 맞았습니다(설비 1대 경로).
- 측정 문서
  - [`docs/measurements/m0.md`](docs/measurements/m0.md): 설비 1대의 왕복 시간, 강제 종료, 체크포인트
  - [`docs/measurements/m1.md`](docs/measurements/m1.md): 라인 전체, 셀 물리, 원인 후보
  - [`docs/measurements/m2-wms.md`](docs/measurements/m2-wms.md): 창고

## 하지 않은 것

- 실제 전화망 연결, Hold 해제 절차, 사람이 하는 재고 실사, 등급별 분류 포장.
- 화면의 데이터는 잠금 모드로 돌린 기록입니다. 빈 라인에서 시작한 라이브 가동으로 첫 출하까지 가는 연속 운전은 시험하지 않았습니다.
- 설비 55대가 붙은 라이브 상태의 지연 시간은 재지 않았습니다. 왕복 시간은 설비 1대 값뿐입니다.
- 체크포인트 저장은 설비 1대 시나리오만 됩니다. 라인 전체 체크포인트는 만들지 않았습니다.
- 셀 물리 계수 대부분은 가정입니다. 결과에 맞춰 계수를 고치지 않았습니다.

## 더 읽을 것

- [`docs/DESIGN.md`](docs/DESIGN.md): 운영 화면 디자인 규칙
- [`docs/plc-map.md`](docs/plc-map.md): PLC 주소와 핸드셰이크
- [`docs/data-dictionary.md`](docs/data-dictionary.md): DB 표와 열
- [`docs/configuration.md`](docs/configuration.md): 설정 키
- [`docs/adr/`](docs/adr/): 설계 결정 기록
