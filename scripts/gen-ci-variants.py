#!/usr/bin/env python3
"""Makes the test-only small-pre-run variants of line 1 (J38). Run it again after editing config/line1.json or db/seed/line1.sql.

  config/line1-ci.json  = line1.json with the long operations' process seconds, every route wait and the event stop times (repair, PM, die change) divided by 100,
                        and the physics time scale multiplied by 100; its material lots keep the old 16-day counts (WMS plan D4: CI gets no supplier trucks)
  db/seed/line1-ci.sql  = line1.sql with the route wait seconds (the WAITS block) divided by 100 and the 16-day material lot counts instead of line 1's 7-day ones

The divisor is [가정] and for tests only: a full MIN_TIME run takes about 300 factory hours, which is too slow for a small pre-run.
Standard library only. Exits non-zero when a value does not divide evenly, so no value is rounded in silence.
"""
import json, re, sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DIV = 100
# Line 1's seed holds 7 factory days of material and WMS trucks bring the rest (plan D4). The CI variant has no trucks, so it keeps the 16-day counts it always had.
LOTS_16D = {"NCM": 65, "GRAPHITE": 38, "CB": 24, "PVDF": 24, "CMC": 18, "NMP": 48, "AL-FOIL": 22, "CU-FOIL": 25, "SEPARATOR": 44, "TAB": 29, "POUCH-FILM": 33, "ELECTROLYTE": 58}
LONG_OPS = {13, 14, 15, 16, 18, 19, 21, 24}  # the long-stay operations: P13 P14 P15 P16 P18 P19 P21 P24

def div(v, what):
    if v is None:
        return None
    if v % DIV:
        sys.exit(f"{what} = {v} 은 {DIV}로 나누어떨어지지 않습니다. 값을 고치거나 나누는 수를 바꾸세요.")
    return v // DIV

cfg = json.loads((ROOT / "config/line1.json").read_text(encoding="utf-8"))
cfg["scenario"] = "line1-ci"
cfg["_note"] = "시험 전용 [가정]: line1.json 과 같고 장시간 공정 시간, 경로 시간 제약, 사건 정지 시간(mttrS, pmS, toolChangeS)만 1/100. scripts/gen-ci-variants.py 가 만듭니다. 직접 고치지 마세요."
for op in LONG_OPS:
    cfg["processSeconds"][str(op)] = div(cfg["processSeconds"][str(op)], f"processSeconds[{op}]")
for w in cfg["routeWaits"]:
    w["minS"] = div(w["minS"], f"routeWaits[{w['op']}].minS")
    w["maxS"] = div(w["maxS"], f"routeWaits[{w['op']}].maxS")
# Task 11: the stops are divided too, to keep line 1's ratio of stop time to wait window (2 h PM vs a 24 h P20 window there, 72 s vs 864 s here).
# The case this still guards after the dispatch ruling (MCS takes no held tray to a process port): a tray already standing on a machine's port when the
# machine stops (a repair, a PM) runs past its window while it waits there, gets a Q-TIME Hold, and holds that port for good (M1 has no Hold release);
# a 2 h PM at OCV-2 did that to the tray on its port in a 72 h run. The breakdown interval and the shift window are not divided (how often, and the clock).
# What CI therefore no longer proves: the capacity cost of downtime (about 2.5 % availability on line 1, about 0.025 % here). It proves the report flow,
# J22 and that MES takes PM and die changes; Task 13 on line 1 must measure throughput under real stops.
for k in ("mttrS", "pmS", "toolChangeS"):
    cfg["events"][k] = div(cfg["events"][k], f"events.{k}")
# The cell physics reads real intervals (OCV1 -> OCV2 168 h, rest 4 h). The waits above are divided by DIV, so a physics hour is DIV factory hours' worth here [가정].
# Short operations are not divided, so the times they add (P08..P12, P17, cranes) count DIV times too long in physics time; the report says by how much.
cfg["physics"]["timeScale"] = cfg["physics"]["timeScale"] * DIV
for ml in cfg["materialLots"]:
    ml["lots"] = LOTS_16D[ml["material"]]
cfg.pop("supply", None)  # no supplier trucks in CI
# The injected demo root cause (a defective separator lot) is line 1's demo scenario only: CI keeps the plain physics, so its runs and numbers stay as they were.
cfg.pop("defects", None)
cfg.pop("defectsNote", None)
cfg["materialLotsNote"] = cfg["materialLotsNote"].replace("7공장일", "16공장일") + " [CI 전용: 공급 트럭이 없어 16공장일 재고]"
(ROOT / "config/line1-ci.json").write_text(json.dumps(cfg, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

sql = (ROOT / "db/seed/line1.sql").read_text(encoding="utf-8")
m = re.search(r"(-- WAITS:BEGIN\n)(.*?)(-- WAITS:END\n)", sql, re.S)
if not m:
    sys.exit("db/seed/line1.sql 에 -- WAITS:BEGIN / -- WAITS:END 표시가 없습니다.")
def row(r):
    op, frm, lo, hi = r.group(1), r.group(2), int(r.group(3)), r.group(4)
    lo2 = div(lo, f"WAITS min {lo}")
    hi2 = hi if hi.startswith("NULL") else str(div(int(hi), f"WAITS max {hi}"))
    return f"({op}, {frm}, {lo2}, {hi2})"
body = re.sub(r"\((\d+), (\d+), (\d+), (NULL::integer|\d+)\)", row, m.group(2))
v7 = re.search(r"\('NCM',\d+\),.*?\('ELECTROLYTE',\d+\)", sql, re.S)
if not v7:
    sys.exit("db/seed/line1.sql 에서 자재 lot 수 목록을 찾지 못했습니다.")
def lots16(m):  # keep line 1's own line breaks: the same tuples, the 16-day numbers
    return re.sub(r"\('([A-Z-]+)',\d+\)", lambda t: f"('{t.group(1)}',{LOTS_16D[t.group(1)]})", m.group(0))
sql = sql[:v7.start()] + lots16(v7) + sql[v7.end():]
head = "-- line1-ci.sql: generated by scripts/gen-ci-variants.py from line1.sql. The route wait seconds differ (divided by 100, tests only [가정], J38) and the raw material lots keep the 16-day counts (no supplier trucks in CI). Do not edit.\n"
(ROOT / "db/seed/line1-ci.sql").write_text(head + sql[:m.start(2)] + body + sql[m.end(2):], encoding="utf-8")
print("wrote config/line1-ci.json and db/seed/line1-ci.sql")
