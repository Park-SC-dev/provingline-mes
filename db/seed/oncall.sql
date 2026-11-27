-- Demo on-call people and who covers which operation (spec/oncall-voice.md sections 4, 5 and D10). Safe to run again: a database seeded
-- by an older version is brought to this one (people and coverage are updated, voice_id and language_note are left as they are).
-- All names, phone numbers and messenger handles are made up. language_note stays empty: Hungarian works for both speech engines (D7, measured 2026-11-17).
--
-- Zones (D10): three equipment owners each, rotating day, night and a day off (config/oncall-roster.json, scripts/oncall-roster.py),
-- so one of them works at any hour; the two MES managers (zone line) split day and night.
--   electrode P01-P06: 7, 1, 3     assembly P07-P12: 4, 2, 8     formation P13-P21: 5, 9, 10     shipping P22-P25: 11, 12, 13
-- Rank 1 is an owner of the operation's zone; COAT-A1 (at P03) has its own owner, person 1. Rank 2 is a deputy from the neighbouring zone
-- (electrode and assembly back each other up, as do formation and shipping), so the deputy is never the rank 1 person again.
-- Rank 3 is the line rule; the manager on shift takes it, whichever of the two.
INSERT INTO oncall.people (person_id, name, role, language, phone, messenger_handle, voice_id, language_note, zone) VALUES
  (1,  '김도윤',        'equipment_owner', 'ko', '+00-0000-0001', '@kim.doyoon',    NULL, NULL, 'electrode'),
  (2,  '이서준',        'equipment_owner', 'ko', '+00-0000-0002', '@lee.seojun',    NULL, NULL, 'assembly'),
  (3,  'Kovács Bence',  'equipment_owner', 'hu', '+00-0000-0003', '@kovacs.bence',  NULL, NULL, 'electrode'),
  (4,  'Nagy Eszter',   'equipment_owner', 'hu', '+00-0000-0004', '@nagy.eszter',   NULL, NULL, 'assembly'),
  (5,  'Daniel Reyes',  'equipment_owner', 'en', '+00-0000-0005', '@daniel.reyes',  NULL, NULL, 'formation'),
  (6,  '박지현',        'mes_manager',     'ko', '+00-0000-0006', '@park.jihyun',   NULL, NULL, 'line'),
  (7,  '최하은',        'equipment_owner', 'ko', '+00-0000-0007', '@choi.haeun',    NULL, NULL, 'electrode'),
  (8,  'Emily Carter',  'equipment_owner', 'en', '+00-0000-0008', '@emily.carter',  NULL, NULL, 'assembly'),
  (9,  'Szabó Márton',  'equipment_owner', 'hu', '+00-0000-0009', '@szabo.marton',  NULL, NULL, 'formation'),
  (10, '정우진',        'equipment_owner', 'ko', '+00-0000-0010', '@jung.woojin',   NULL, NULL, 'formation'),
  (11, '한소라',        'equipment_owner', 'ko', '+00-0000-0011', '@han.sora',      NULL, NULL, 'shipping'),
  (12, '윤태호',        'equipment_owner', 'ko', '+00-0000-0012', '@yoon.taeho',    NULL, NULL, 'shipping'),
  (13, 'Liam Brooks',   'equipment_owner', 'en', '+00-0000-0013', '@liam.brooks',   NULL, NULL, 'shipping'),
  (14, '정민호',        'mes_manager',     'ko', '+00-0000-0014', '@jung.minho',    NULL, NULL, 'line')
ON CONFLICT (person_id) DO UPDATE SET name = EXCLUDED.name, role = EXCLUDED.role, language = EXCLUDED.language, phone = EXCLUDED.phone,
  messenger_handle = EXCLUDED.messenger_handle, zone = EXCLUDED.zone;

INSERT INTO oncall.coverage (scope_kind, scope_code, person_id, rank, shift)
SELECT 'equipment', 'COAT-A1', 1, 1, 'all'
UNION ALL
SELECT 'op', 'P' || lpad(n::text, 2, '0'), x.person_id, x.rank, 'all'
FROM generate_series(1, 25) n
JOIN (VALUES
        -- rank 1: an owner of the operation's zone
        (1, 3, 3, 1), (4, 5, 1, 1), (6, 6, 7, 1),
        (7, 8, 4, 1), (9, 10, 2, 1), (11, 12, 8, 1),
        (13, 15, 5, 1), (16, 18, 9, 1), (19, 21, 10, 1),
        (22, 23, 11, 1), (24, 24, 12, 1), (25, 25, 13, 1),
        -- rank 2: the deputy from the neighbouring zone
        (1, 6, 2, 2), (7, 12, 1, 2), (13, 21, 11, 2), (22, 25, 5, 2))
  AS x(lo, hi, person_id, rank) ON n BETWEEN x.lo AND x.hi
UNION ALL
SELECT 'line', '*', 6, 3, 'all'
ON CONFLICT (scope_kind, scope_code, shift, rank) DO UPDATE SET person_id = EXCLUDED.person_id;
