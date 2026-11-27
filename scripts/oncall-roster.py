#!/usr/bin/env python3
"""Writes the on-call roster export: what an external rostering system would hand over, for OnCall to read.

28 days from the start date (default today). Every zone has three equipment owners on a three-day cycle of day shift, night shift and a day off,
each person one step apart, so exactly one of them works at any hour. The two MES managers split day and night and swap every 7 days.
The cycle is counted from a fixed epoch (2026-11-17), not from the start date, so files made on different days agree on every date they share:
regenerating never moves a shift, it only adds days at the end.
Day is 07:00-19:00, night 19:00-07:00 the next morning, in the host's local time; the times are written without an offset and OnCall reads them
as the host's local time. The night before the start date is included so the early hours of the first day have someone too.

On the epoch day (and every third day from it) the daytime shift of electrode is 최하은 (person 7), so COAT-A1's owner 김도윤 (1) is off and
최하은 stands in for him, while NOTCH-C2's owner Nagy Eszter (4) works the day shift of assembly herself; 김도윤 takes the night. On any day one
person per zone works at every hour, so both demo stops always have their owner or a visible substitute.

Usage: scripts/oncall-roster.py [--start YYYY-MM-DD] [--out PATH] [--if-stale]
  --out       default config/oncall-roster.json in the repository (committed)
  --if-stale  write only when PATH is missing, unreadable, or was generated before today (./demo start uses this)
"""
import argparse
import datetime as dt
import json
import pathlib
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
DEFAULT_OUT = ROOT / "config" / "oncall-roster.json"
DAYS = 28
SOURCE = "가상 근무표 시스템 내보내기"
# Members in cycle order: the first works the day shift on the start date, the second the night, the third is off. Must match db/seed/oncall.sql.
ZONES = {
    "electrode": [7, 1, 3],
    "assembly": [4, 2, 8],
    "formation": [5, 9, 10],
    "shipping": [11, 12, 13],
}
MANAGERS = [6, 14]  # 6 works days and 14 nights in the first week, then they swap
CYCLE = ["day", "night", None]
DAY_START, NIGHT_START = dt.time(7, 0), dt.time(19, 0)
EPOCH = dt.date(2026, 11, 17)  # phase 0 of the cycle and week 0 of the managers; never change it, or regenerated files disagree with older ones


def shift(person, kind, day):
    start = dt.datetime.combine(day, DAY_START if kind == "day" else NIGHT_START)
    end = start + dt.timedelta(hours=12)
    return {
        "personId": person,
        "kind": kind,
        "start": start.isoformat(timespec="seconds"),
        "end": end.isoformat(timespec="seconds"),
        "ref": f"WFM-{day:%Y%m%d}-{person:02d}-{kind[0].upper()}",
    }


def roster(start_date):
    shifts = []
    for d in range(-1, DAYS):
        day = start_date + dt.timedelta(days=d)
        n = (day - EPOCH).days  # absolute: the same date always gets the same shifts
        kinds = ["night"] if d < 0 else ["day", "night"]  # the day before: only the night that runs into the start date
        for members in ZONES.values():
            for i, person in enumerate(members):
                kind = CYCLE[(n + i) % 3]
                if kind in kinds:
                    shifts.append(shift(person, kind, day))
        week = n // 7
        day_manager, night_manager = MANAGERS if week % 2 == 0 else MANAGERS[::-1]
        if "day" in kinds:
            shifts.append(shift(day_manager, "day", day))
        shifts.append(shift(night_manager, "night", day))
    shifts.sort(key=lambda s: (s["start"], s["personId"]))
    return {"source": SOURCE, "generatedWall": dt.datetime.now().astimezone().isoformat(timespec="seconds"), "shifts": shifts}


def dump(data):
    """JSON with one shift per line, so a regenerated file diffs line by line."""
    rows = ",\n".join("  " + json.dumps(s, ensure_ascii=False) for s in data["shifts"])
    head = json.dumps({k: v for k, v in data.items() if k != "shifts"}, ensure_ascii=False)[:-1]
    return f'{head}, "shifts": [\n{rows}\n]}}\n'


def stale(path, today):
    try:
        generated = json.loads(path.read_text(encoding="utf-8"))["generatedWall"]
        return dt.date.fromisoformat(generated[:10]) < today
    except (OSError, ValueError, KeyError, TypeError):
        return True


def main():
    ap = argparse.ArgumentParser(description="Writes the on-call roster export (28 days of two shifts and days off).")
    ap.add_argument("--start", type=dt.date.fromisoformat, default=dt.date.today(), help="first day, YYYY-MM-DD (default today)")
    ap.add_argument("--out", type=pathlib.Path, default=DEFAULT_OUT)
    ap.add_argument("--if-stale", action="store_true", help="write only when the file is missing or older than today")
    a = ap.parse_args()
    if a.if_stale and not stale(a.out, dt.date.today()):
        print(f"roster: {a.out} 는 오늘 만든 근무표라 그대로 둡니다.")
        return 0
    a.out.parent.mkdir(parents=True, exist_ok=True)
    data = roster(a.start)
    a.out.write_text(dump(data), encoding="utf-8")
    print(f"roster: {a.start} 부터 {DAYS}일 근무 {len(data['shifts'])}건을 {a.out} 에 썼습니다.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
