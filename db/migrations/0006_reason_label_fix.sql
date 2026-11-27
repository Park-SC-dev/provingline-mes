-- ProvingLine 0006: FORM_V_FAULT is the P15 scrap reason, and P15 judges the formation charge (charge_ah, lsl 89.3 Ah), not a voltage.
-- The label said "화성 전압 이상"; it now says what is measured. The code stays: stored scraps and the ledger keep pointing at it.
-- 이 파일을 적용한 뒤에는 고치지 않습니다(Plant.Migrator 가 해시로 확인). 바꿀 일은 새 번호 파일로 합니다.

UPDATE mdm.reason_codes SET label_ko = '화성 충전량 미달' WHERE reason_code = 'FORM_V_FAULT';
