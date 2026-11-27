#!/usr/bin/env bash
# Voices of the AI call demo . The hold lines ("one moment") are no longer files: OnCall says them in each call's
# own voice (GET /api/oncall/calls/{id}/filler/{n}, Phrases.Filler), so they match the voice of the answers.
#  - db/seed/oncall-voices.sql: people.voice_id per person (./demo loads it right after oncall.sql)
#  - prints the per-language default voice ids for appsettings.json OnCall:DefaultVoiceByLanguage
# Calls the ElevenLabs API only to look up the Korean voice by name (no speech, no credit). The key comes from ELEVENLABS_API_KEY or ~/.config/elevenlabs/.env and is never printed.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
export ROOT
exec python3 - <<'PY'
import json, os, sys, urllib.parse, urllib.request, urllib.error

ROOT = os.environ["ROOT"]
SQL = f"{ROOT}/db/seed/oncall-voices.sql"
API = "https://api.elevenlabs.io"

def read_key():
    key = os.environ.get("ELEVENLABS_API_KEY", "").strip()
    path = os.path.expanduser("~/.config/elevenlabs/.env")
    if not key and os.path.exists(path):
        for line in open(path, encoding="utf-8"):
            line = line.strip().removeprefix("export ").strip()
            if line.startswith("ELEVENLABS_API_KEY="):
                key = line.split("=", 1)[1].strip().strip("\"'")
                break
    if not key:
        sys.exit("ELEVENLABS_API_KEY가 없습니다. 환경변수나 ~/.config/elevenlabs/.env 에 넣고 다시 실행하세요.")
    return key

KEY = read_key()

def call(method, path, body=None):
    req = urllib.request.Request(API + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"xi-api-key": KEY, "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            return r.read()
    except urllib.error.HTTPError as e:  # status only: the body can echo the request
        sys.exit(f"ElevenLabs {method} {path.split('?')[0]} 가 {e.code} 를 돌려줬습니다.")

# Korean voice: "Han - Conversational", looked up by name in this account's voices.
q = urllib.parse.urlencode({"search": "Han - Conversational", "page_size": 20})
han = next((v["voice_id"] for v in json.loads(call("GET", f"/v2/voices?{q}"))["voices"] if v["name"] == "Han - Conversational"), None)
if not han:
    sys.exit("계정에서 'Han - Conversational' 보이스를 찾지 못했습니다.")

# Default voice per language: ko Han, en Jessica (account), hu Vera (shared library, native Hungarian; usable by id without adding it).
DEFAULT = {"ko": han, "en": "cG2STrgPqih9Cw8EwnaA", "hu": "xjlfQQ3ynqiEyRpArrT8"}

# Voice per person, by gender and language (picked by name). ko women: Han / Yuna / Dana; ko men: Wooyul / Harry Kim / saja / Sanggyu / Theo.
# en: Jessica (women), Brian - Natural, Warm (men). hu: Vera (women), Gabor (men, Budapest).
PEOPLE = [
    (1, "김도윤", "UjF6kxJCZC3onlKnoLoJ"), (2, "이서준", "pb3lVZVjdFWbkhPKlelB"), (3, "Kovács Bence", "7B7mSWflzRSaO1yGeJH6"),
    (4, "Nagy Eszter", "xjlfQQ3ynqiEyRpArrT8"), (5, "Daniel Reyes", "n8kTUi6dVrplENT9Un56"), (6, "박지현", han),
    (7, "최하은", "raTcx22daiyhuIriH0Vf"), (8, "Emily Carter", "cG2STrgPqih9Cw8EwnaA"), (9, "Szabó Márton", "7B7mSWflzRSaO1yGeJH6"),
    (10, "정우진", "73ENO2aN4xtELrDLhdTV"), (11, "한소라", "irJHeORKVxkHBaSIch3V"), (12, "윤태호", "nbUV0COSeBNcyu0Dr8z0"),
    (13, "Liam Brooks", "n8kTUi6dVrplENT9Un56"), (14, "정민호", "CxErO97xpQgQXYmapDKX"),
]

with open(SQL, "w", encoding="utf-8") as f:
    f.write("-- Voices of the demo on-call people (made by scripts/oncall-fillers.sh; ./demo loads this right after oncall.sql).\n")
    f.write("-- ElevenLabs voice ids, picked by gender and language. Safe to run again.\n")
    for pid, name, voice in PEOPLE:
        f.write(f"UPDATE oncall.people SET voice_id = '{voice}' WHERE person_id = {pid}; -- {name}\n")
print("씀: db/seed/oncall-voices.sql\n\nappsettings.json OnCall:DefaultVoiceByLanguage:")
for lang, v in DEFAULT.items():
    print(f'  "{lang}": "{v}"')
PY
