-- ============================================================================
-- 01_extensions_and_roles.sql
-- Bootstrap PostgreSQL 16+ extensions and security-isolated roles for SME AI Assistant.
-- Safe to run multiple times (idempotent).
-- ============================================================================

-- 1. Required extensions
CREATE EXTENSION IF NOT EXISTS vector;
CREATE EXTENSION IF NOT EXISTS pg_trgm;
CREATE EXTENSION IF NOT EXISTS unaccent;

-- 2. Application & View-Owner Roles (non-superuser, NOBYPASSRLS)
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'app_rw_role') THEN
        CREATE ROLE app_rw_role WITH LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    ELSE
        ALTER ROLE app_rw_role WITH LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    END IF;
END
$$;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'analytics_view_owner') THEN
        CREATE ROLE analytics_view_owner WITH NOLOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    ELSE
        ALTER ROLE analytics_view_owner WITH NOLOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    END IF;
END
$$;

-- 3. Text-to-SQL connector pool role (NOINHERIT ensures zero privileges until SET LOCAL ROLE)
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ai_connector') THEN
        CREATE ROLE ai_connector WITH LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    ELSE
        ALTER ROLE ai_connector WITH LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    END IF;
END
$$;

-- 4. Four strict read-only DB roles for Text-to-SQL (0 base table access, NOLOGIN)
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ai_ro_owner') THEN
        CREATE ROLE ai_ro_owner WITH NOLOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    ELSE
        ALTER ROLE ai_ro_owner WITH NOLOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    END IF;
END
$$;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ai_ro_accountant') THEN
        CREATE ROLE ai_ro_accountant WITH NOLOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    ELSE
        ALTER ROLE ai_ro_accountant WITH NOLOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    END IF;
END
$$;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ai_ro_warehouse') THEN
        CREATE ROLE ai_ro_warehouse WITH NOLOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    ELSE
        ALTER ROLE ai_ro_warehouse WITH NOLOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    END IF;
END
$$;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ai_ro_sales') THEN
        CREATE ROLE ai_ro_sales WITH NOLOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    ELSE
        ALTER ROLE ai_ro_sales WITH NOLOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    END IF;
END
$$;

-- 5. Allow ai_connector to SET LOCAL ROLE into each role-scoped read-only role
GRANT ai_ro_owner TO ai_connector;
GRANT ai_ro_accountant TO ai_connector;
GRANT ai_ro_warehouse TO ai_connector;
GRANT ai_ro_sales TO ai_connector;

-- 6. Schema usage without any base-table grants for AI read-only roles
GRANT USAGE ON SCHEMA public TO app_rw_role, analytics_view_owner, ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;

REVOKE ALL ON ALL TABLES IN SCHEMA public FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;
REVOKE ALL ON ALL SEQUENCES IN SCHEMA public FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;
ALTER DEFAULT PRIVILEGES IN SCHEMA public REVOKE ALL ON TABLES FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;

-- 7. Dedicated Hangfire schema isolated from AI read-only roles
CREATE SCHEMA IF NOT EXISTS hangfire;
GRANT USAGE, CREATE ON SCHEMA hangfire TO app_rw_role;
REVOKE ALL ON SCHEMA hangfire FROM PUBLIC, ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;
