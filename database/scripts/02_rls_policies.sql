-- ============================================================================
-- 02_rls_policies.sql
-- Enables and forces PostgreSQL Row-Level Security (RLS) on tenant-scoped tables.
-- Safe to run multiple times (idempotent).
-- ============================================================================

-- 1. IdentityTenancy tenant-scoped tables
ALTER TABLE tenant_memberships ENABLE ROW LEVEL SECURITY;
ALTER TABLE tenant_memberships FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_tenant_memberships ON tenant_memberships;
CREATE POLICY tenant_isolation_tenant_memberships ON tenant_memberships
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE tenant_invitations ENABLE ROW LEVEL SECURITY;
ALTER TABLE tenant_invitations FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_tenant_invitations ON tenant_invitations;
CREATE POLICY tenant_isolation_tenant_invitations ON tenant_invitations
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

-- 2. Application & AI read-only role privileges
GRANT SELECT, INSERT, UPDATE, DELETE ON tenant_memberships, tenant_invitations TO app_rw_role;
REVOKE ALL ON tenant_memberships, tenant_invitations FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;

DO $$
BEGIN
    IF to_regclass('public.tenants') IS NOT NULL THEN
        GRANT SELECT, INSERT, UPDATE, DELETE ON tenants TO app_rw_role;
        REVOKE ALL ON tenants FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;
    END IF;
    IF to_regclass('public.users') IS NOT NULL THEN
        GRANT SELECT, INSERT, UPDATE, DELETE ON users TO app_rw_role;
        REVOKE ALL ON users FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;
    END IF;
    IF to_regclass('public.refresh_tokens') IS NOT NULL THEN
        GRANT SELECT, INSERT, UPDATE, DELETE ON refresh_tokens TO app_rw_role;
        REVOKE ALL ON refresh_tokens FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;
    END IF;
END
$$;
