-- 클러스터 역할. 역할은 데이터베이스가 아니라 클러스터에 속하므로 마이그레이션(0001)이 아니라 여기서 한 번만 만듭니다.
-- 여러 번 실행해도 같은 결과입니다. 동시 실행 방지는 Plant.Migrator bootstrap 이 advisory lock 으로 합니다.
DO $$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'vgf_app') THEN
    CREATE ROLE vgf_app LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
  END IF;
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'vgf_readonly') THEN
    CREATE ROLE vgf_readonly LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
  END IF;
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'vgf_oncall') THEN
    CREATE ROLE vgf_oncall LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
  END IF;
END $$;
-- Plant.Api. 트랜잭션이 멈춰 잠금을 쥐고 있지 못하게 시간 제한을 둡니다.
ALTER ROLE vgf_app NOINHERIT;
ALTER ROLE vgf_app SET statement_timeout = '5s';
ALTER ROLE vgf_app SET lock_timeout = '2s';
ALTER ROLE vgf_app SET idle_in_transaction_session_timeout = '10s';
-- 사람의 진단 계정. 쓰기는 권한 없음 + 읽기 전용 트랜잭션 두 겹으로 막습니다.
ALTER ROLE vgf_readonly SET default_transaction_read_only = on;
ALTER ROLE vgf_readonly SET statement_timeout = '60s';
-- AI 당직 호출 서비스. oncall 스키마만 쓰고, 다른 스키마는 읽지도 못합니다(권한은 0007 의 ops.apply_catalog_grants 가 줍니다).
ALTER ROLE vgf_oncall NOINHERIT;
ALTER ROLE vgf_oncall SET statement_timeout = '5s';
