#!/usr/bin/env python3
"""Rebuilds the Gateway landing tables of docs/measurements/m0.md from the crash reports. Standard library only.

Usage: scripts/gateway-landings.py docs/measurements/m0-raw/crash
Each round in a report carries the two things a kill leaves (newest spool row, PLC bits) and the landing that
tests/E2E.Tests/GatewayLanding.cs gave them. GatewayLandingTests checks the committed reports against that classifier.
"""
import collections
import glob
import json
import os
import sys

WHERE = {
    ("TrackIn/pending", "1000"): "Track-in이 스풀에 있고 MES 응답 전",
    ("TrackIn/answered+answer", "1000"): "허가가 스풀에 있고 TrackInAck를 쓰기 전",
    ("TrackIn/answered+answer", "1100"): "허가를 PLC에 쓴 뒤, 설비가 읽기 전",
    ("Start/pending", "0100"): "시작을 스풀에 넣은 뒤, TrackInAck를 내리기 전",
    ("TrackOut/stored", "0010"): "Track-out을 SQLite에 커밋한 뒤, Ack 전 (KP5 자리)",
    ("TrackOut/stored", "0011"): "Ack를 쓴 뒤, 전달 표시 전",
    ("TrackOut/pending", "0011"): "Track-out이 전달을 기다리는 중, Ack 올라감",
    ("TrackOut/done+answer", "0011"): "Ack를 쓰고 전달도 끝남, 설비가 요청을 내리기 전",
    ("TrackOut/done+answer", "0001"): "TrackOutAck를 내리기 전",
    ("TrackOut/done+answer", "1001"): "TrackOutAck를 내리기 전, 다음 Track-in 요청이 올라옴",
    ("TrackIn/answered+answer", "0100"): "시작 기록이 나왔고 스풀 저장 전",
    ("Start/done+answer", "0010"): "Track-out 요청이 올라갔고 스풀 저장 전",
    ("TrackOut/done+answer", "1000"): "Track-in 요청이 올라갔고 스풀 저장 전",
    ("Start/done+answer", "0000"): "공정 중, Gateway 할 일 없음",
}
ORDER = ["partway", "before-store", "outside"]


def main(folder):
    for path in sorted(glob.glob(os.path.join(folder, "*gateway*.json"))):
        with open(path, encoding="utf-8") as f:
            report = json.load(f)
        rounds = report["rounds"]
        by_landing = collections.Counter(r["landing"] for r in rounds)
        print(f"{os.path.basename(path)}: seed {report['seed']}, 회차 {len(rounds)}, 창 안 {len(rounds) - by_landing['outside']}, 일하는 도중 {by_landing['partway']}, 저장 전 {by_landing['before-store']}, 창 밖 {by_landing['outside']}")
        rows = collections.Counter((r["landing"], r["newestRow"], r["bits"]) for r in rounds)
        for (landing, row, bits), n in sorted(rows.items(), key=lambda t: (ORDER.index(t[0][0]), -t[1])):
            print(f"  | {landing} | {WHERE.get((row, bits), row + ' ' + bits)} | {row} | {bits} | {n} |")


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit("사용법: scripts/gateway-landings.py <crash 보고서 폴더>")
    main(sys.argv[1])
