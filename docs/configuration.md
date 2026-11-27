# Configuration

Each host reads, lowest priority first:

1. `appsettings.json` (and `appsettings.{Environment}.json`) of the project folder when started with `dotnet run` or a test host, and the copy beside the binaries otherwise. A published host finds its file wherever it is started from.
2. Environment variables in section form: `Section__Key` (for example `QTimeWatch__IntervalSeconds`, `ConnectionStrings__Plant`).
3. Command-line arguments (`--Section:Key=value`).
4. The flat names below, which `./demo`, `ops/` and the tests have always set. When set and not empty, a flat name wins over the section key it maps to.

Every section is checked when the host starts (`ValidateDataAnnotations` + `ValidateOnStart`): a missing or out-of-range value stops the host with the field named, instead of failing at first use. `appsettings.json` holds the defaults below; there are no fallbacks in code.

`VGF_HOME`, `PGBIN`, `DOTNET_ROOT` and the `PL_*` test switches (`PL_FAILPOINT`, `PL_FAILPOINT_KIND`, `PL_FAILPOINT_LOG`, ...) are read as before and are not part of these sections, except where `VGF_HOME` and `VGF_SCENARIO` appear below.

## Plant.Api

| Flat name | Section key | Default (appsettings.json) |
|---|---|---|
| `PLANT_API_URL` | `PlantApi:Url` | `http://localhost:5180` |
| — | `ConnectionStrings:Plant` (env `ConnectionStrings__Plant`) | `Host=127.0.0.1;Port=55440;Username=vgf_app;Database=provingline;Maximum Pool Size=50` |
| — | `ConnectionStrings:Readonly` (env `ConnectionStrings__Readonly`) | `Host=127.0.0.1;Port=55440;Username=vgf_readonly;Database=provingline;Maximum Pool Size=10` |
| — | `QTimeWatch:IntervalSeconds` (env `QTimeWatch__IntervalSeconds`) | `10`; 0 turns the live watch off |
| — | `Wms:Dock:Enabled` (env `Wms__Dock__Enabled`), `Wms:Dock:IntervalSeconds` | `true`, `10`; false (or 0 seconds) turns the live supplier dock off: truck, ASN and incoming inspection told to WMS at factory time. A lockstep host (`scripts/demo-busy.sh`) sets it false; a line file without a `supply` block does nothing either way |
| `INVARIANT_WATCH_S` | `InvariantWatch:IntervalSeconds` | `300`; 0 turns the watch off |
| — | `Line:Config` | empty: `config/line1.json` beside the binaries or above them |
| — | `Curves:Root` (env `Curves__Root`) | empty: curves off, `GET /api/v1/ops/curves` answers 404 and the trace page offers no curve. Set it to the same folder as `FactorySim:Curves:Root` (`~` is the home folder) to read the P15 charge curves |

The line file also carries the factory calendar the cell data package uses (`GET /api/v1/cells/{code}/passport`): `factoryEpochDate` (`2026-11-07` in `config/line1.json` and `line1-ci.json` [가정]) is the date of factory second 0 and `shiftStartClock` (`07:00`) its clock time, so a cell made at factory second t was made in the month of that date + 07:00 + t seconds (`madeMonth`). A line file without `factoryEpochDate` gives `madeMonth` null. The answer reads MES tables on `ConnectionStrings:Readonly` only.

`/health` and `/api/v1/health` also make a round trip on `ConnectionStrings:Plant` (1.5 s at most); when PostgreSQL does not answer they return 503 with status `failed`.

## Eap.Gateway

Eap.Gateway is the EAP (Equipment Automation Program) layer: it reads each machine's PLC memory over OPC UA (or, with `Gateway:Transport` = `Slmp`, over SLMP 3E binary, or with `Hsms`, over HSMS), sends the requests to Plant.Api and writes the answers back (`docs/plc-map.md`). The handshake is the same over all three transports (`HandshakeE2ETests.Same_cycle_over_each_transport`). HSMS here is a SEMI E37 session carrying the PLC image in a few SECS-II messages; it is not GEM-compliant.

| Flat name | Section key | Default |
|---|---|---|
| `GATEWAY_STATUS_URL` | `Gateway:StatusUrl` | `http://localhost:5182` |
| `GATEWAY_API_URL` | `Gateway:ApiUrl` | `http://localhost:5180` |
| `GATEWAY_OPC_URL` | `Gateway:OpcUrl` | `opc.tcp://localhost:48410/factory-sim` |
| — | `Gateway:Transport` | `OpcUa`; `Slmp` reads and writes over SLMP 3E binary instead, `Hsms` over HSMS (SEMI E37) (`OpcUrl` is then unused and there is no startup node check) |
| — | `Gateway:SlmpEndpoint` | `127.0.0.1:48510` [가정]. Required only when `Gateway:Transport` is `Slmp`: the shipped appsettings.json sets it, and a Gateway whose setting is blanked refuses to start rather than guess; an OPC UA Gateway may leave it empty. Station numbers are the scenario's handshake machines in file order, from 1, as FactorySim numbers them. SLMP has no authentication: point it only at a server on this machine |
| — | `Gateway:HsmsEndpoint` | `127.0.0.1:48610` [가정]. Same rule as `SlmpEndpoint`: required only when `Gateway:Transport` is `Hsms`, set by the shipped appsettings.json, and a blanked setting is refused at start rather than guessed; an OPC UA or SLMP Gateway may leave it empty. Device IDs (= HSMS session IDs) are the scenario's handshake machines in file order, from 1, as FactorySim numbers them. HSMS has no authentication: point it only at a server on this machine |
| `GATEWAY_EQUIPMENT` | `Gateway:Equipment` | empty: every handshake machine of the scenario |
| `VGF_SCENARIO` | `Gateway:Scenario` | `line1` |
| `VGF_HOME` | `Gateway:Home` | `~/vgf` (spool in `gateway/spool.db`, certificates in `pki`) |

## FactorySim

| Flat name | Section key | Default |
|---|---|---|
| `FACTORYSIM_URL` | `FactorySim:Url` | `http://127.0.0.1:5184` |
| `VGF_SCENARIO` | `FactorySim:Scenario` | `line1` |
| `FACTORYSIM_SEED` | `FactorySim:Seed` | `20261107` |
| `FACTORYSIM_SPEED` | `FactorySim:Speed` | `60` (must be above 0) |
| `FACTORYSIM_OPC_PORT` | `FactorySim:OpcPort` | `48410` |
| `FACTORYSIM_OPC_EQUIPMENT` | `FactorySim:OpcEquipment` | empty: every machine of the line |
| — | `FactorySim:Slmp:Port` (env `FactorySim__Slmp__Port`) | `0`: no SLMP server; the demo stays on OPC UA. Above 0 an SLMP 3E binary server serves the same machines (and the same `OpcEquipment` choice) on that port. It binds 127.0.0.1 only: SLMP has no authentication, do not expose the port to another network |
| — | `FactorySim:Hsms:Port` (env `FactorySim__Hsms__Port`) | `0`: no HSMS server; the demo stays on OPC UA. Above 0 an HSMS (SEMI E37) server serves the same machines (and the same `OpcEquipment` choice) on that port: Select, Linktest, S1F3/4, S1F13/14, S2F41/42, S6F11/12 only, not GEM. It binds 127.0.0.1 only and has no authentication: do not expose the port to another network. A malformed frame, a message over 64 KB [가정] or one not complete within T8 ends that connection only |
| `FACTORYSIM_AUTOFEED` | `FactorySim:AutoFeed` | `1`; 0 releases no tray |
| `FACTORYSIM_MAX_UNITS` | `FactorySim:MaxUnits` | `0`: no limit |
| `FACTORYSIM_LEDGER` | `FactorySim:Ledger` | empty: `{Home}/factorysim/ledger.jsonl` |
| `VGF_HOME` | `FactorySim:Home` | `~/vgf` |
| — | `FactorySim:Curves:Root` (env `FactorySim__Curves__Root`) | empty: no curve file, and P15 sends no Summary (the Track-out is the same as before). Set (e.g. `~/vgf/curves`): see "Formation curve files" below |

### Formation curve files

With `FactorySim:Curves:Root` set, every P15 Track-out writes one gzip CSV per cell reading at `{Root}/{equipment}/{seq:D6}/{pos:D2}.csv.gz` (first line `t_s,v,i_a,t_c`; the name is built from IDs only, never from input text) and says in its Summary slot 1 (`curve_count`) how many it wrote. MES then stores `curve://{equipment}/{seq:D6}/{pos:D2}` in `wip.cell_results.curve_uri`; Plant.Api reads the file under its own `Curves:Root`, which must name the same folder. Its answers never name that folder; a file it cannot read is 404 with a sentence, and a line over 128 characters or more than 16 MB unzipped is 422 (not a curve).

- The charge a file adds up to (the area under its current, t_s × i_a) is close to the reading's `charge_ah` but not equal: the file keeps 0.1 s and 1 mA (and the stored `charge_ah` is on the PLC grid), so the trapezoid of its rounded points differs by a little [E]. Unrounded, the curve's trapezoid is the step's charge within 1e-6 Ah [exact, `PhysicsTests.Curve_ends_at_the_step_summary`]. The last line's `v` is the stored `end_v` exactly.
- Disk: 2.6 to 3.0 KB per cell, about 400 points [exact, a 24-cell sample on 2026-11-20]; demo-busy's 20 days (142,633 cells) take about 392 MB [E 계산 from that mean] (an earlier estimate was about 430 MB at 3 KB a cell). Default off for that reason.
- Nothing removes the files: `./demo reset` leaves the folder, and a new run writes the same names again (each file is replaced atomically: a temporary file, flushed to the disk, then a rename; a temporary file a killed FactorySim left behind is deleted when it starts again). Delete the folder by hand when the database is reset.
- Where curves come from: only the live line writes them. `scripts/demo-busy.sh` and `./demo checkpoint` run the lockstep host (Plant.Checkpoint), which never sets `FactoryLine.Curves`, so a demo-busy database has no curve whatever the settings say. To see curves in the demo, start the live stack with both roots on the same folder, for example `FactorySim__Curves__Root=~/vgf/curves Curves__Root=~/vgf/curves ./demo start` (process-compose passes the shell's environment to FactorySim and Plant.Api), and let the line reach P15. This path is documented, not run in the measurements.
- A curve that cannot be built or written (full disk, no permission, any other error) never stops the line: that Track-out reports `curve_count` 0, MES links none of its cells, and FactorySim prints one warning line when writing starts failing (and one line when it works again).

## Ops.Console

| Flat name | Section key | Default |
|---|---|---|
| `OPS_CONSOLE_URL` | `OpsConsole:Url` | `http://localhost:5181` |
| `PLANT_API_URL` | `OpsConsole:ApiUrl` | `http://localhost:5180` |
| `OPS_WEB_DIST` | `OpsConsole:WebDist` | `ops-web`, relative to the binaries (an absolute path is used as given) |
| `ONCALL_URL` | `OpsConsole:OnCallUrl` | `http://127.0.0.1:5186`. `/api/oncall/*` goes there with any method; every other `/api` path stays GET-only and goes to Plant.Api |
| — | `OpsConsole:OnCallTimeoutSeconds` | `120`: how long a forwarded `/api/oncall` request may take (a call turn is speech to text, up to four LLM replies and speech). Past it the screen gets 504 with a Korean sentence; OnCall still logs the turn. Other `/api` reads wait 10 s and get the same 504 |

## OnCall

AI on-call paging and the AI explanations. It reads the factory only through Plant.Api GET (`OnCall:ApiUrl`) and writes only the `oncall` schema, as `vgf_oncall`. Waits run on the wall clock.

| Flat name | Section key | Default (appsettings.json) |
|---|---|---|
| `ONCALL_URL` | `OnCall:Url` | `http://localhost:5186` |
| `ONCALL_API_URL` | `OnCall:ApiUrl` | `http://localhost:5180` |
| — | `ConnectionStrings:OnCall` (env `ConnectionStrings__OnCall`) | `Host=127.0.0.1;Port=55440;Username=vgf_oncall;Database=provingline;Maximum Pool Size=10` |
| — | `OnCall:AckWaitSeconds` | `300`: messenger to call when nobody acknowledges |
| — | `OnCall:NextRankWaitSeconds` | `120`: after a call without an answer, and before the next rank is called |
| — | `OnCall:RingSeconds` | `60`: how long a call rings unanswered; then, after `NextRankWaitSeconds`, the next rank. Once answered, `MaxCallSeconds` applies instead |
| — | `OnCall:DemoAckWaitSeconds`, `OnCall:DemoNextRankWaitSeconds`, `OnCall:DemoRingSeconds` | `20`, `10`, `30`: used instead of the three above when `DemoMode` is on |
| `ONCALL_DEMO` | `OnCall:DemoMode` | `false`; `./demo` sets `true` |
| `ONCALL_AUTO_DETECT` | `OnCall:AutoDetect` | `false`: only the demo button pages. `true` pages every new breakdown (`equipment_down`, `critical`) alert itself |
| — | `OnCall:PollSeconds` | `15`: how often the overview is read and due steps are taken |
| — | `OnCall:RosterFile` | `config/oncall-roster.json`: the roster export, absolute or relative to the binaries like `config/*.json`. `scripts/oncall-roster.py` writes it; `./demo start` refreshes the published copy when it was made before today |
| — | `OnCall:RosterSyncSeconds` | `600`: how often the roster file is read into `oncall.roster_shifts`. A missing or bad file is logged and the last roster stays |
| — | `OnCall:MaxTurns` | `8` turns per call |
| — | `OnCall:MaxCallSeconds` | `240` from the ring, for an answered call; it is given this long plus `NextRankWaitSeconds` before the next rank |
| — | `OnCall:LlmTimeoutSeconds` | `20` (Gemini free tier measured 4–5 s per request on 2026-11-18, a turn makes two) |
| — | `OnCall:GeminiModel` | `gemini-3.5-flash-lite` (free tier, fastest 3.x; 2.5 models are closed to new users since 2026; checked in the docs 2026-11-18 and first run with a real key the same day, while recording the on-call demo) |
| — | `OnCall:SttModel` | `scribe_v2` |
| — | `OnCall:TtsModelByLanguage:{ko,en,hu}` | `eleven_v4` for all three |
| — | `OnCall:DefaultVoiceByLanguage:{ko,en,hu}` | the voice of a person without their own `voice_id`; filled by `scripts/oncall-fillers.sh` (ko Han - Conversational). Hold lines are spoken per call in the call voice (`/api/oncall/calls/{id}/filler/{n}`). Keys: see "Provider keys" below |
| — | `OnCall:SlackWebhookUrl` | empty: messages go to the inbox only. When set, each message is also posted there; a Slack failure is logged and ignored |

The flat names take `true` or `false` (not `1`). `/health` and `/api/oncall/health` answer `{ service: "OnCall", buildHash, status }`.

### Provider keys

The keys are not settings in `appsettings.json`; OnCall reads them once at start (`src/OnCall/Providers/ProviderKeys.cs`) and never logs them. The first one found wins:

| Key | 1. Environment | 2. File | 3. File |
|---|---|---|---|
| ElevenLabs | `ELEVENLABS_API_KEY` | `~/.config/elevenlabs/.env` | — |
| Gemini | `GEMINI_API_KEY` | `~/.config/gemini/.env` | `~/.config/provingline/gemini.env` |

A file holds a `NAME=value` line (an `export ` prefix, quotes around the value and `#` comment lines are allowed). The AI explanations and the recorded call need the Gemini key only; a live call needs both keys.

The screen `/settings/gemini` (`GET` and `POST /api/oncall/gemini-setup`) is the other way to set the Gemini key. It accepts a request only from the machine itself (loopback address and host, header `X-ProvingLine-Setup: local`), checks the key against the configured `GeminiModel` at Google, and only then writes `GEMINI_API_KEY=...` to `~/.config/provingline/gemini.env`, created with mode 0600. It writes once: when any Gemini key is already loaded it refuses a new one (409) and only re-checks the connection. To change the key, edit or delete the file and restart OnCall.

### AI explanation and recorded-call endpoints

All under OnCall, reached by the screens through Ops.Console `/api/oncall/*`. Each reads MES only through Plant.Api GET, answers 503 with a Korean sentence when the Gemini key is missing, and stores nothing.

| Endpoint | What it explains |
|---|---|
| `POST /api/oncall/brief/handover` | Shift handover: machine states, alerts and waiting work (overview) |
| `POST /api/oncall/brief/rejects` | Track-in refusals per machine and reason, with PM and die state (overview) |
| `POST /api/oncall/brief/warehouse` | Raw material days left and incoming trucks (warehouse) |
| `POST /api/oncall/brief/equipment?code=` | One machine's states, alarms, refusals, Holds and PM (operation sheet) |
| `POST /api/oncall/brief/quality?cell=` | One cell's measurements and history (cell trace) |
| `POST /api/oncall/brief/cause?cell=` | The cause-candidate ranking of an NG cell (`GET /api/v1/ops/trace/compare`); 400 for a cell with no NG |
| `GET /api/oncall/recorded-call/{turn}/audio` | The recorded Hungarian clip of turn 1 or 2 (embedded in the OnCall build) |
| `POST /api/oncall/recorded-call/{turn}/reply` | Gemini's Korean reply to that clip, with the current COAT-A1 and P03 records |
| `POST /api/oncall/recorded-call/summary` | Body `{ "replies": [two strings, 1 to 600 characters] }`: a four-line Korean log draft (누가, 무엇, 언제, 다음 단계), labelled "초안 · 저장은 담당자가" |

An answer carries `text`, `model`, `asOf` and the `evidence` sent to Gemini, which the screen shows beside it.

## Line file: planted cause (`defects`)

`config/line1.json` plants one demo cause (made up, not a real plant event): separator lot `ML-SEPARATOR-08` has pinholes, so a stack (P08) built with it gets a particle short with probability `particleShortP` 0.025 instead of the physics `short.particleP` 0.004; it shows up only as P22 OCV2 self-discharge NG days later. The cell trace ranking is how it is found (`docs/measurements/m1.md`).

```json
"defects": [ { "kind": "separator_pinhole", "lot": "ML-SEPARATOR-08", "particleShortP": 0.025 } ]
```

To turn it off, set `"defects": []` (or remove the key). `separator_pinhole` is the only kind. The block needs the cell physics block on, and the lot must be a seed lot or a truck lot that passes incoming inspection; anything else makes loading the line file fail with the reason. `config/line1-ci.json` has none.
