# M0 서버 예산 측정과 CI

## 요약

아래 문장만 그대로 인용합니다. 범위를 빼고 숫자만 말하지 않습니다.

- 예산 측정 (Apple M1 Max 한 기계, macOS, 60배속 30분, Release publish, Workstation GC, 빌드 `d863fba`, 설비 1대, 브라우저 없음, 다른 세션이 함께 돌아 1분 평균 부하 시작 13.1, 끝 7.2): 프로그램 5개의 CPU 합은 평균 코어 1개의 8.2%, p95 9.4%입니다. 2코어 서버에 옮기면 평균 4.1%, p95 4.7%입니다. 시작 직후 첫 5초 구간만 52%(2코어의 26%)였습니다. 메모리(RSS) 합은 평균 805MiB, 최대 815MiB(12GiB의 6.6%)이고 10분 뒤부터 기울기가 0.3MiB/분입니다. 프로세스별 최대 RSS는 `MemoryMax`의 약 60% 이하(Gateway 60.3%가 최대)입니다. 판단은 [추정]이고 Arm Linux 값이 아닙니다.
- 이전 측정(빌드 `c6058a4`, Server GC)에서 FactorySim 메모리가 분당 16MiB로 늘던 것은 **누수가 아니라 GC 설정**이었습니다 [확인]. 서비스 4개가 Web SDK의 기본값인 Server GC로 publish되고 있었고, 20분 동안 런타임이 스스로 GC를 한 번도 하지 않았습니다. 강제 GC를 하면 살아 있는 힙은 매번 42.5MiB로 돌아갑니다. `Directory.Build.props`에 `ServerGarbageCollection=false`를 넣어 고쳤고, 같은 측정을 다시 해서 FactorySim이 228MiB에서 평평함을 확인했습니다.
- CI: `ubuntu-24.04` x64에서 빌드, 시험 570개(통과 556, 건너뜀 14), guard, Release 표식 검색, GC 설정 시험, gitleaks 전체 이력이 통과했습니다. 강제 종료 시험과 `demo_test`는 CI에 없습니다.

재지 않은 것은 맨 뒤 [측정하지 않은 것](#측정하지-않은-것)에 모았습니다. 원본 로그(표본 CSV, 카운터, gcdump 보고서, vmmap)는 공개본에 넣지 않았습니다. 아래 숫자와 근거 칸은 그 로그에서 뽑은 요약입니다.

단위: 메모리는 MiB(2^20 B)로 적습니다. 계획의 `MemoryMax` "1.0GB" 등은 systemd 표기(`1G` = 1024³ B)로 읽어 MiB로 바꿨습니다(0.7G = 716.8MiB, 0.3G = 307.2MiB). 십진 GB(10^9)로 읽으면 한도가 더 낮아져(0.7GB = 667.6MiB, 0.3GB = 286.1MiB) 아래 판단이 달라지는지 같이 적었습니다.

## 예산의 출처

기준은 공개 데모 서버를 계획할 때 정해 둔 값입니다. 서버는 2 OCPU, 12GB, 블록 200GB, Ubuntu 24.04 arm64, systemd, Docker 없음이고, 계획에서 가장 큰 위험은 "2코어에서 프로그램이 도는지 재지 않았다"는 점이었습니다. 프로세스별 `MemoryMax`(PostgreSQL 3.5GB, Plant.Api 1.0GB, Ops.Console 0.8GB, FactorySim 0.7GB, Eap.Gateway 0.3GB 등)는 [가정]으로 정해 두고 측정으로 바꾸기로 했습니다. 계획은 "전 프로그램에 `DOTNET_gcServer=0`과 힙 상한을 시험한다. 웹 앱 기본 Server GC는 2코어 다중 프로세스에 불리할 수 있다 [추정]"고도 이미 적어 두었습니다. CPU 통과 기준 [가정]은 두 가지입니다. 시연 구성(60배속, 회로 1개, 방송 재생)은 CPU 평균 70% 이하, Track-in p95 200ms 이내이고, 공개 순환(6배속, 방문자 0)은 CPU 평균 30% 이하입니다. 2코어 측정은 M0 근처에 하고, 안 되면 구성을 줄이기로 했습니다. arm64 러너에서 재려고 했지만 당시 저장소가 비공개라 무료 Arm Linux 러너를 쓸 수 없어 이번에는 Mac에서 쟀습니다.

## 측정

상태: 2026-11-08 직접 측정. 30분 2회(고치기 전, 고친 뒤).

### 조건

| 항목 | 고치기 전 (before) | 고친 뒤 (after) |
|---|---|---|
| 날짜 (KST) | 2026-11-08 08:21:40~08:51:55 | 2026-11-08 10:08:44~10:39:01 |
| 빌드 | `c6058a4d01254e268c5b14b260ee30a98dd8e2e4` | `d863fbad3cbb3ecb150f46032dc02c8821fe53e9` |
| GC | Server GC (Sdk.Web 기본값) | Workstation GC (`ServerGarbageCollection=false`) |
| 코드 차이 | | GC 설정, OPC UA 발견 서버 등록 끔(`MaxRegistrationInterval = 0`), 시험 추가. 그 밖의 `src/` 변경 없음 |
| 기계 | Apple M1 Max, 코어 10개, 메모리 32GB, macOS 26.6.2, AC 전원. **Arm Linux가 아니고 2코어도 아닙니다** | 같음 |
| 시작 | `./demo reset --yes` 뒤 `FACTORYSIM_SPEED=60 ./demo start`. 트리 깨끗(스크립트가 확인). 측정 뒤 `./demo stop` | 같음 |
| 구성 | PostgreSQL 18, Plant.Api, Eap.Gateway, FactorySim, Ops.Console 각각 별도 프로세스, process-compose가 감독. 스태커 STK-01 1대 자동 투입. Release publish, .NET SDK 10.0.403 | 같음 |
| 브라우저 | **붙은 브라우저 없음** | 같음 |
| 1분 평균 부하 | 시작 7.20, 끝 3.90, 측정 중 1.63~10.49. 다른 세션이 함께 돌았습니다 | 시작 13.07, 끝 7.17 (다른 세션이 함께 돌았습니다) |
| 표본 | 5초마다 360구간, 버린 값 없음, 백분위는 최근접 순위 | 같음 |
| 한 일 | 808사이클, 갭 0, dropped 0, dead letter 0, 스풀 깊이 0 | 807사이클(Track-in 807, Track-out 806), 같은 값 |

CPU 정의: 프로세스가 구간 동안 쓴 CPU 시간 ÷ 실제 시간, 코어 1개 = 100%. macOS `ps`의 `%cpu`는 감쇠 평균이라 쓰지 않았습니다. 메모리 정의: RSS. PostgreSQL은 주 프로세스와 모든 자식의 합이고 공유 메모리가 프로세스마다 중복 집계되어 **상한 쪽 값**입니다. 정확도: CPU는 구간당 ±0.2%p 안팎 [추정], RSS는 정확하지만 macOS와 Linux의 RSS 계산이 다릅니다.

### 결과: 고친 뒤 (Workstation GC)

CPU는 코어 1개 기준 %, 메모리는 MiB입니다.

| 프로세스 | CPU 평균 | CPU p95 | CPU 최대 | RSS 평균 | RSS p95 | RSS 최대 |
|---|---:|---:|---:|---:|---:|---:|
| Plant.Api | 0.97 | 1.20 | 13.17 | 149.2 | 150.3 | 150.3 |
| Eap.Gateway | 2.23 | 2.60 | 17.37 | 184.1 | 185.2 | 185.3 |
| FactorySim | 3.97 | 4.59 | 16.77 | 228.8 | 231.9 | 232.6 |
| Ops.Console | 0.51 | 1.00 | 4.59 | 139.0 | 140.4 | 140.5 |
| PostgreSQL (전부 합) | 0.50 | 0.80 | 1.00 | 103.9 | 108.7 | 111.6 |
| **합 (위 5개)** | **8.17 (2코어의 4.1)** | **9.38 (4.7)** | **52.10 (26.1)** | **805** | **813** | **815** |
| process-compose (합에 안 넣음) | 0.61 | 0.80 | 1.00 | 57.1 | 57.5 | 57.5 |

CPU 합의 최대 52%는 첫 표본 구간(시작 직후 5초)입니다. 각 프로세스의 최대 CPU도 같은 구간입니다.

### 고치기 전과 후: Server GC 대 Workstation GC

| 항목 | Server GC (before) | Workstation GC (after) |
|---|---:|---:|
| FactorySim RSS 평균 / 최대 | 499.9 / 740.5 | 228.8 / 232.6 |
| Eap.Gateway RSS 평균 / 최대 | 247.0 / 257.8 | 184.1 / 185.3 |
| Plant.Api RSS 평균 / 최대 | 182.9 / 217.5 | 149.2 / 150.3 |
| Ops.Console RSS 평균 / 최대 | 145.4 / 153.7 | 139.0 / 140.5 |
| PostgreSQL 합 RSS 최대 | 108.8 | 111.6 |
| 5개 합 RSS 평균 / 최대 | 1,181 / 1,477 | 805 / 815 |
| CPU 합 평균 / p95 (코어 1개 %) | 8.35 / 9.79 | 8.17 / 9.38 |
| FactorySim CPU 평균 | 4.27 | 3.97 |
| Eap.Gateway CPU 평균 | 2.15 | 2.23 |
| Track-in 설비 왕복 p95 (첫 10사이클 제외, ms) | 146.4 | 104.7 |

CPU 차이는 평균 8.35 → 8.17로 작고, 두 측정의 부하가 달라(시작 7.2 대 13.1) 이 차이를 GC 때문이라고 말할 수 없습니다 [미확인]. 메모리 차이는 큽니다. 한 기계, 각 1회라 반복 오차는 모릅니다. Track-in p95는 100~146ms 사이에서 움직입니다. 부하가 더 높았던 쪽이 더 낮아서 `m0.md`의 100ms대와의 차이를 부하로 설명한 이전 문장은 취소합니다 [미확인]. 둘 다 통과 기준 "Track-in p95 200ms 이내" 안에 있습니다.

### 메모리 기울기 (최소제곱, MiB/분)

`scripts/budget-sample.py slopes`로 구간별 최소제곱 직선의 기울기를 구했습니다(끝점 차이가 아닙니다). 구간은 측정 시작 후 분입니다. 괄호는 그 구간 처음과 끝의 RSS(MiB)입니다.

| 프로세스 | before 0~30분 | before 10~30분 | after 0~30분 | after 10~30분 |
|---|---|---|---|---|
| FactorySim | **16.06** (258→741) | **16.05** (419→741) | -0.12 (230→228) | 0.01 (228→228) |
| Eap.Gateway | 1.60 (174→258) | 0.22 (253→258) | 0.12 (173→185) | 0.06 (184→185) |
| Plant.Api | 2.32 (140→218) | 2.30 (172→218) | 0.13 (134→150) | 0.06 (149→150) |
| Ops.Console | 0.59 (126→154) | 0.54 (143→154) | 0.19 (121→140) | 0.09 (139→140) |
| PostgreSQL 합 | 0.14 (104→91) | 0.09 (104→91) | 0.62 (89→109) | 0.12 (107→109) |
| 5개 합 | 20.71 | 19.19 | 0.94 | 0.34 |

- Server GC에서 Eap.Gateway는 처음 약 10분(173→253MiB) 올랐다가 평평해졌습니다. 10~30분 기울기 0.22MiB/분이고 이 구간은 253→258MiB입니다. 첫 gen0 GC가 약 8분(할당 약 85MiB)에 오고, 그 뒤 평평하기 때문입니다(진단 C4). 이전 판의 "분당 2.8MiB로 약 17분 뒤 0.3GB 초과"는 끝점 차이를 기울기로 쓴 오류였고 취소합니다.
- Server GC에서 FactorySim은 30분 내내 직선(16.05MiB/분)이었습니다. Plant.Api도 2.3MiB/분으로 끝까지 올랐고, Ops.Console은 0.5MiB/분입니다. 같은 원인(Web SDK 기본 Server GC)으로 봅니다 [추정: 이 둘은 gcdump나 GC 카운터를 보지 않았고, Workstation GC에서 평평해진 것으로 갈음].
- Workstation GC에서는 10~30분 구간의 기울기가 프로세스마다 0.1MiB/분 아래입니다(PostgreSQL 합 0.12). 30분 측정이라 이 0.1MiB/분이 멈추는지는 가리지 못합니다 [미확인]. 직선으로 연장하면 0.1MiB/분은 하루 약 144MiB입니다(추정, 직선 연장). 하루 단위의 값은 측정한 적이 없습니다.
- before의 PostgreSQL 합이 줄어든 것(104→91)은 마지막 표본의 자식 프로세스 수 차이이고 추세가 아닙니다(OLS +0.14).

## 메모리 증가 진단

before 측정에서 FactorySim이 분당 16MiB로 늘었습니다. 이 증가가 누수인지 가리려고 별도 실행 3회로 진단했습니다. 실행 스크립트는 당시 경로가 박혀 있는 일회성 코드라 유지하지 않고, 원본 출력도 공개본에 넣지 않았습니다.

| 실행 | 설정 | 길이 | 빌드 |
|---|---|---|---|
| run1 | Server GC 기본값, 60배속 | 20.3분 | `75f6298` (`c6058a4`와 `src/` 차이 없음, 문서만) |
| run2 | `DOTNET_gcServer=0`, 60배속 | 15.2분 | `75f6298` |
| run3 | Server GC 기본값, 6배속 | 9.3분 | `75f6298` |

도구는 `dotnet-counters`, `dotnet-gcdump` 10.0.750501, `vmmap`입니다. 관찰자 영향: 표본기가 10초마다 `GET /counters`를 불러 FactorySim에 요청과 작은 할당이 더해지고, gcdump가 전체 GC를 일으킵니다. gcdump는 "lossy buffering, may be incomplete" 경고를 냈습니다. 형식별 합이 보고된 힙의 92%라 비교에는 충분하다고 봤습니다 [추정].

| 발견 | 등급 | 근거 |
|---|---|---|
| FactorySim의 살아 있는 힙은 늘지 않는다. 강제 GC 뒤 2분 / 10분 / 20분에 42.5 / 42.6 / 42.5MiB, 설비 seq는 164 / 809 / 1,610 | 확인 | run1 FactorySim gcdump 3개(2·10·20분)의 보고서: 힙 44,531,856B 등, 객체 수 779,928 / 782,380 / 782,088. 상위 형식은 전부 OPC UA 표준 주소 공간이고 세 시점이 같음. 강제 GC 직후 `heap.size` 합 42.7MiB는 counters로도 확인 |
| Server GC에서 20.3분 동안 런타임이 스스로 한 GC는 0회 (gen2 3회는 gcdump가 일으킨 시점과 같음) | 확인 | run1 `dotnet.gc.collections` |
| RSS 기울기는 할당 속도와 같다. FactorySim RSS 16.06MiB/분, 할당 16.29MiB/분 | 확인 | run1 counters, before 최소제곱 |
| 늘어난 RSS는 GC 힙 영역이다. 5.8분→20.3분에 RSS +89.4MiB 중 `VM_ALLOCATE` +89.0MiB, 네이티브 malloc +0.3MiB | 확인 | run1 `vmmap` 출력 |
| 강제 GC는 힙을 42.7MiB로 되돌리지만 RSS는 줄지 않고 다음 할당이 비운 영역을 재사용한다 | 확인 | run1 counters, RSS 표본 |
| before의 30분 내내 자연 GC가 없었다 | 추정 (강한 근거) | counters 없이 RSS가 할당량대로 직선이었음 |
| Gateway의 살아 있는 힙은 3.1 / 3.3 / 3.2MiB로 늘지 않고, 첫 gen0 GC가 약 8분에 와서 그 뒤 RSS가 평평하다 | 확인 | run1 Gateway gcdump 보고서 3개(2·10·20분) (힙 3,249,570 / 3,483,929 / 3,307,800B = 3.10 / 3.32 / 3.15MiB), counters |
| Gateway가 평평해진 뒤 남은 0.25MiB/분(gen0 GC마다 `committed`가 한 칸씩 오름)이 멈추는지 | 미확인 | 20분으로 가리지 못함 |
| Workstation GC(run2)에서 같은 할당 속도로 GC가 FactorySim 25초, Gateway 38초마다 돌고, 3분 뒤 RSS가 FactorySim 218.5→220.6MiB, Gateway 184.2→188.3MiB로 평평 | 확인 (15분) | run2 counters, RSS 표본. 이후 after 30분 측정이 같은 값을 보임(228MiB, 185MiB). 살아 있는 힙은 run2 FactorySim gcdump 보고서 2개(3·15분) (44,426,028 / 44,669,550B) |
| 6배속에서도 같은 모양(할당 6.53MiB/분, 자연 GC 0회, 살아 있는 힙 42MiB). 이 구성은 0.7GiB에 약 67분에 닿을 직선 | 확인 / 추정 (연장) | run3 FactorySim gcdump 보고서 2개(6·9분) (44,349,126 / 44,489,142B), counters |
| 뿌리는 컬렉션이 아니라 GC 설정이다: 서비스 4개가 `Microsoft.NET.Sdk.Web`을 쓰고 저장소에 GC 설정이 없어 `runtimeconfig.json`이 `"System.GC.Server": true` | 확인 | `src/FactorySim/FactorySim.csproj:1`, `src/Eap.Gateway/Eap.Gateway.csproj:1`, publish 결과. `tests/ops/gc_config_test.sh`가 75f6298에서 4개 모두 실패 |
| Server GC의 gen0 예산 크기 자체(왜 480MiB가 넘는지), 다음 GC가 언제 오는지 | 미확인 | GC 이벤트 추적(`dotnet-trace`)을 하지 않음 |

의심했다가 배제한 컬렉션(라이브 프로세스에서 사건 수에 비례해 자라는 것은 없음, 확인):

| 후보 | 위치 | 왜 배제하나 |
|---|---|---|
| 사건 줄 목록 `EventLog._lines` | `src/FactorySim/Kernel/EventLog.cs:46`, 추가 `:52` | 설계상 줄마다 자라지만 만드는 곳이 `src/FactorySim/Lockstep/LockstepFactory.cs:54, :65`(체크포인트 프로세스 전용)뿐. 라이브 `Program.cs:32`는 `NoEvents.Instance`. FactorySim gcdump에 `EventLog` 0개. 잠금 모드의 이 증가는 새 시험이 지킴(아래) |
| 스케줄러 큐 | `src/FactorySim/Kernel/Scheduler.cs:19`, 추가 `:32`, 제거 `:45` | 라이브 프로세스는 쓰지 않음. 쓰는 쪽도 `Take()`가 지움 |
| 물건 큐 | `src/FactorySim/Equipment/HandshakeMachine.cs:80, :112, :167` | `Program.cs:64`가 큐가 비었을 때만 넣어 최대 1개. gcdump `WorkUnit` 1개 |
| OPC UA 구독·재전송 큐 | `src/FactorySim/Opc/PlcOpcServer.cs:78-79` (상한 100000) | gcdump에 `Session` 1, `Subscription` 1, `MonitoredItem` 1, 재전송 목록 빈 배열. 클라이언트 감시 항목 `QueueSize = 1` (`src/Eap.Gateway/PlcClient.cs:75`) |
| 원장 버퍼 | `src/FactorySim/Equipment/EquipmentLedger.cs:41` (`bufferSize: 0`), `:54` | 메모리 버퍼 없음. 파일만 자람(디스크 절 참고) |
| 노드 갱신 캐시 | `src/FactorySim/Opc/PlcNodeManager.cs:29-30, :132, :137` | 바꿔 끼울 뿐 쌓지 않음 |
| Gateway 스풀 쓰기 대기열 | `src/Eap.Gateway/Spool.cs:65` | 작성 스레드가 매번 비움. gcdump에 `WriteOp<T>` 0개, `/status` `spoolDepth` 0 |
| Gateway 응답 맵 / 처리기 | `src/Eap.Gateway/Spool.cs`, `src/Eap.Gateway/GatewayHost.cs:14` | 응답은 SQLite 행에 있고 메모리 맵 없음. `HttpClient`/`SocketsHttpHandler` 각 1개 |
| Gateway 깨우기 신호 | `src/Eap.Gateway/Forwarder.cs:29, :34`, `HandshakeWorker.cs:28` | 설비 수(1)로 유한 |

gcdump 파일(저장소에 넣지 않았습니다): run1 `sim-m02/m10/m20.gcdump` 각 14.9~15.0MB, `gw-m02/m10/m20.gcdump` 각 2.6MB. run2 `sim-m03/m15.gcdump` 14.8~14.9MB, `gw-m03/m15.gcdump` 2.5~2.6MB. run3 `sim-m06/m09.gcdump` 14.9~15.0MB, `gw-m06/m09.gcdump` 2.5~2.6MB.

### 고친 것

- `Directory.Build.props`: `<ServerGarbageCollection>false</ServerGarbageCollection>`. 서비스 4개 모두 Workstation GC로 publish됩니다. 동시 GC(concurrent)는 기본값 그대로 둡니다.
- 시험 `tests/ops/gc_config_test.sh`(CI에서도 돕니다): Release로 publish해서 네 서비스의 `runtimeconfig.json`에 `"System.GC.Server": true`가 있으면 실패합니다. 75f6298에서 4개 모두 실패(FAIL), 고친 뒤 4개 모두 통과했습니다.
- 시험 `tests/Sim.Tests/LockstepHeapTests.cs`(전용 xunit 컬렉션에 병렬 실행 끔, `GC.GetTotalMemory`가 프로세스 전체를 세기 때문): 잠금 모드로 물건 8,200개(73,397줄)를 돌리고, 워밍업 뒤와 끝에 강제 GC 직후 힙을 재서 증가가 `줄 수 × 600B + 3MiB` 이하인지 봅니다. 줄 하나의 비용은 480~595B로 재졌습니다(격리 실행에서 15,000줄 뒤 목록을 비웠더니 542B).
  - 잡음은 프로세스 안에서 옵니다 [확인: 분포 비교]. 데모 스택을 켜 두고 Sim.Tests 전체를 돌리면 물건 2,000개 구간의 증가가 20회에 8.7~13.0MB로 퍼졌습니다(허용 11.9MB였던 판은 20회 중 5회 실패). 같은 구간을 시험 하나만 따로 돌리면 9.98MB가 5회 중 4회, 12.1MB가 1회였습니다. 원인(다른 시험이 남긴 것, JIT, Npgsql, 타이머 중 무엇인지)은 가리지 않았습니다 [미확인].
  - 구간을 넷으로 나눠 가운데 값을 쓰는 설계는 버렸습니다: 중간의 강제 GC가 증가를 키우고 같은 4,000줄이 구간마다 2.1~4.4MB로 들쭉날쭉했습니다.
  - 잡음은 몇 MB로 일정하고 누수는 길이에 비례하므로, 구간을 4배로 늘리고 허용 여유를 3MiB로 잡았습니다. 기록된 분포(8,200개, 전체 프로젝트, 20회): 증가 최소 35.2MB, 중앙값 41.3MB, 최대 43.7MB, 허용 47.2MB, 20회 모두 통과.
  - **검출력**: 사건마다 24바이트 배열 하나(객체 48B + 목록 칸 8B)를 쌓아도, 64바이트, 150바이트 배열도 시험이 실패합니다(격리 실행 각 1회: 52.0 / 55.5 / 74.0MB 증가, 허용 47.2MB). 가장 큰 기록값과 허용 사이 여유는 3.5MB로 사건당 약 48B, 중앙값과는 5.9MB로 약 80B입니다. 이보다 작은 쌓임은 잡지 못합니다. 주입 코드는 되돌렸고 커밋하지 않았습니다. E2E 500사이클 힙 시험은 M3로 미뤘습니다.
- `src/FactorySim/Opc/PlcOpcServer.cs`: `MaxRegistrationInterval = 0`. 발견 서버(localhost:4840) 등록 시도를 끕니다. 진단에서 분당 약 44개의 `SocketException`이 이것 때문이었습니다 [확인: 4840을 열어 두자 FactorySim이 30초 간격으로 접속]. SDK 문서는 0의 뜻을 적지 않아, 효과는 관찰로만 압니다. 전후 `dotnet.exceptions` 카운터(FactorySim, macOS): 고치기 전 run1 20.3분 동안 SocketException 924건, 분당 약 45건. 고친 뒤(빌드 `789c49c`의 `src/`, `d863fba`와 같음) 60배속 스택을 띄워 두고 190초(10초 표본 19개) 동안 `dotnet.exceptions` 행이 하나도 나오지 않았습니다(같은 카운터 파일에 다른 카운터 538행은 있음). 예상은 같은 시간에 약 140건입니다 [확인: 190초 창]. 핸드셰이크 시험과 E2E 시험은 통과했습니다(570개 중 실패 0). 더 긴 시간의 수는 재지 않았습니다.

## 디스크 증가

메모리가 아니라 디스크가 설계상 끝없이 자랍니다. 60배속 30분(after 실행)에서 잰 값입니다.

| 파일 | 크기 | 증가 | 비고 |
|---|---:|---:|---|
| `~/vgf/factorysim/ledger.jsonl` | 413,086B, 3,226줄 | 약 14KB/분 | 줄 파일. 정리 규칙 없음 |
| `~/vgf/gateway/spool.db` (`spool` 표) | 892,928B, 2,420행 | 약 30KB/분 | 사이클당 3행. `src/Eap.Gateway/Spool.cs:193`은 INSERT만 있고 지우는 문장이 없습니다. 보관 규칙은 M3로 미뤘습니다 |

하루로 직선 연장하면 원장 약 20MB, 스풀 약 43MB입니다(추정, 직선 연장, 60배속 기준). PostgreSQL 쪽 증가(`audit.txn_log` 등)는 이 측정에서 재지 않았습니다.

## 판단

**2코어 12GB 예산과 비교 [추정, Arm Linux 값이 아님].**

| 항목 | 기준 | 측정 (after) | 여유 |
|---|---|---|---|
| CPU 평균 (2코어 기준) | 70% 이하 (시연 구성), 30% 이하 (공개 순환) | 4.1% (60배속. 공개 순환 6배속은 이보다 낮을 것) | 시연 구성 기준의 6% 사용, 약 94% 여유 |
| CPU p95 | - | 4.7% | - |
| CPU 시작 직후 최대 | - | 26.1% (첫 5초) | 74% 여유 |
| 메모리 합 최대 | 12GiB = 12,288MiB | 815MiB | 93% 여유 (30분 시점, 6.6% 사용) |
| FactorySim | `MemoryMax` 0.7G = 716.8MiB (십진 0.7GB = 667.6MiB) | 최대 232.6MiB | 한도의 32% (십진 한도에서도 35%) |
| Eap.Gateway | 0.3G = 307.2MiB (십진 286.1MiB) | 최대 185.3MiB | 한도의 60.3% (십진 한도에서도 64.8%) |
| Plant.Api | 1.0G = 1,024MiB | 최대 150.3MiB | 15% |
| Ops.Console | 0.8G = 819.2MiB | 최대 140.5MiB | 17% |
| PostgreSQL | 3.5G = 3,584MiB | 최대 111.6MiB (상한 쪽 값) | 3% |

판단: 이 측정이 닿는 범위에서는 CPU도 메모리도 2코어 12GB 예산 안에 넉넉히 들어옵니다. 프로세스별 `MemoryMax` [가정]도 모두 넘지 않습니다. 이전 판의 "FactorySim이 이미 `MemoryMax` 초과"는 Server GC 때문이었고 고쳐졌습니다. 그래도 아래 이유로 "서버에서 돈다"를 확정하지 않습니다.

1. **Arm Linux 2코어가 아닙니다.** Apple M1 Max 성능 코어는 Ampere A1(Neoverse N1)보다 단일 코어가 훨씬 빠릅니다. 같은 일이 A1에서는 CPU를 몇 배 더 쓸 수 있습니다(배수는 모릅니다 [미확인]). 4.1%가 몇 배가 되어도 70%에는 많이 못 미치지만, 몇 배인지는 이 측정이 말해 주지 않습니다.
2. **Linux에서 `MemoryMax`(cgroup) 아래의 동작은 다릅니다.** 런타임이 cgroup 한도를 읽어 GC 힙 한도를 그 비율(기본 75%)로 잡습니다. Workstation GC에서는 한도에 가까워질수록 더 자주 걷으니 안전한 쪽이지만, 이 경로는 macOS에서 시험할 수 없어 측정하지 않았습니다 [미확인]. 힙 상한(`DOTNET_GCHeapHardLimit` 등)은 Linux 측정 뒤에 정합니다.
3. **30분입니다.** Workstation GC에서도 기울기가 0이 아닌 프로세스(0.1MiB/분 안팎)가 있어 몇 시간 단위 추세는 모릅니다 [미확인].

**M0 부하에 아직 들어 있지 않은 것.** 설비 1대뿐입니다(M1+ 라인 크기는 설비 수와 틱 수가 늘어납니다). 점수를 매기는 작업자(scorer), 3D 화면, 브라우저가 붙은 Ops.Console 회로, 방송 재생, 방문자, Cloudflare Tunnel과 `cloudflared`, 감독 프로세스, 공개 순환(6배속) 데이터 증가, DB가 커진 뒤의 쿼리 비용도 없습니다. 다음 마일스톤에서 이것들이 더해지면 이 표는 다시 재야 합니다.

## CI

`.github/workflows/ci.yml`. 러너는 `ubuntu-24.04` x64 하나입니다. Arm Linux 러너는 당시 비공개 저장소에서 무료가 아니라서 쓰지 않았습니다. 따라서 **CI 숫자(시험 시간 등)도 로컬 숫자도 Arm Linux 값이 아닙니다.**

| 항목 | 내용 |
|---|---|
| 작업 | `verify`(PostgreSQL 18 설치, 빌드, Playwright chromium, `dotnet test`, `scripts/guard.sh`, `scripts/guard.test.sh`, Release 표식 검색, GC 설정 시험), `gitleaks`(전체 이력) |
| PostgreSQL | PGDG apt 저장소의 `postgresql-18`. 서명 키 지문을 확인한 뒤 신뢰. **주 버전만 고정**합니다(PGDG가 옛 부 버전을 지워서 정확한 부 버전 고정은 나중에 CI를 깨뜨립니다). 설치된 버전은 로그에 찍습니다(18.6-1.pgdg24.04+2). 클러스터는 `127.0.0.1:55440`, 사용자 `provingline`, trust 인증. 시험이 그 주소로 접속하고 `pg_dump`/`pg_restore`가 필요해서 컨테이너 대신 이 방식을 골랐습니다 |
| gitleaks | v8.30.1 릴리스 바이너리, 게시된 sha256 확인 후 실행. `fetch-depth: 0` |
| 고정 | 모든 `uses:`를 40자 커밋 SHA로 고정, 뒤에 버전 주석. `permissions: contents: read`. 두 checkout 모두 `persist-credentials: false` |
| Playwright | chromium 빌드는 `Microsoft.Playwright` 패키지 버전(1.64.1, `Directory.Packages.props`)이 정합니다. 패키지 안의 CLI가 그 버전에 맞는 리비전을 받습니다. 내려받는 파일의 별도 체크섬은 없고, 그 신뢰는 받아들입니다 |
| 비용 | 작업마다 `timeout-minutes`, 같은 ref의 이전 실행을 취소하는 `concurrency` |
| 제외 (의도) | 강제 종료 주입(`scripts/crash-injection.sh`, 약 25분 + 음성 대조 약 10분, Fault 빌드와 전체 프로세스 스택 필요), `tests/ops/demo_test.sh`(process-compose와 Homebrew 경로 필요), 측정 스크립트. 강제 종료 시험 14개는 로컬과 같이 환경 변수가 없어 스스로 건너뜁니다. 시험을 CI 때문에 건너뛰게 바꾼 것은 없습니다 |

실행 기록:

| 실행 | 커밋 | 결과 | 비고 |
|---|---|---|---|
| 42424664049 | `c043d90` | 실패 | 패키지가 기본 클러스터를 만들지 않아 `pg_dropcluster`가 실패. 워크플로 오류 |
| 42424762552 | `c6058a4` | 성공 | 시험 569, 통과 555, 건너뜀 14, 실패 0 (2분 44초). guard 통과. Release 표식 검색 9항목 통과. gitleaks 누출 없음. 전체 5분 |
| 42427750073 | `75f6298` | 성공 | 위와 같은 숫자 (문서만 바뀐 커밋) |
| 42432945045 | `d863fba` | 성공 | 시험 570, 통과 556, 건너뜀 14, 실패 0. GC 설정 시험 4개 통과. PostgreSQL 18.6-1.pgdg24.04+2 |
| 42435340813 | `789c49c` | 성공 | 같은 숫자 (570/556/14) |
| 42437198078 | `e062de7` | 성공 | 같은 숫자 (570/556/14). 이 커밋은 Sim.Tests 전체를 연속 5회 돌려 201/201 통과 확인 |
| 42443633973 | `fccad2a` | 성공 | 같은 숫자 (570/556/14). 힙 시험을 8,200개로 늘린 판 |

실행 번호는 당시 (비공개) 저장소의 GitHub Actions 번호이고 공개본에서는 열리지 않습니다. 이 표 뒤의 실행은 적지 않았습니다. 러너의 코어 수와 메모리는 기록하지 않았습니다 [미확인].

## 재현

```bash
scripts/measure-budget.sh <폴더> [초=1800] [간격=5]      # ./demo reset --yes 포함. 깨끗한 트리에서만 실행. 끝나면 스택을 멈춥니다
scripts/budget-sample.py stats <폴더>/samples.csv         # 평균, p95, 최대
scripts/budget-sample.py slopes <폴더>/samples.csv 0 31 10 31   # 구간별 RSS 기울기 (최소제곱)
tests/ops/gc_config_test.sh                               # 서비스가 Server GC로 publish되지 않는지
```

## 측정하지 않은 것

- Arm Linux, 2코어, 12GiB 제한, systemd `MemoryMax`(cgroup) 아래의 값. 이 문서의 모든 판단은 Mac에서 얻은 [추정]입니다.
- 30분보다 긴 시간. Workstation GC에서 남은 0.1MiB/분 기울기가 멈추는지.
- 6배속 공개 순환(Workstation GC), 방문자와 브라우저가 붙은 값, 설비 2대 이상, 점수 작업자, 3D 화면.
- `DOTNET_GCHeapHardLimit` 같은 힙 상한을 건 값.
- Server GC의 gen0 예산이 왜 이렇게 큰지, 다음 자연 GC 시점.
- PostgreSQL의 RSS 중 공유 메모리를 따로 뺀 값, PostgreSQL 쪽 디스크 증가.
- CI 러너의 CPU와 메모리 사양, CI에서 도는 라이브 스택.
- E2E 500사이클 힙 시험(M3).
