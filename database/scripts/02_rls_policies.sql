-- ============================================================================
-- 02_rls_policies.sql
-- Enables and forces PostgreSQL Row-Level Security (RLS) on tenant-scoped tables,
-- and provisions narrow SECURITY DEFINER lookup functions for pre-tenant auth flows.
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

-- 3. Narrow SECURITY DEFINER functions for pre-tenant & cross-workspace auth lookups
CREATE OR REPLACE FUNCTION fn_lookup_invitation_by_token_hash(p_token_hash text)
RETURNS TABLE (
    id uuid,
    tenant_id uuid,
    email text,
    role text,
    token_hash text,
    expires_at timestamptz,
    accepted_at timestamptz,
    invited_by uuid,
    created_at timestamptz,
    updated_at timestamptz,
    tenant_is_active boolean
)
LANGUAGE sql
STABLE
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
    SELECT
        i.id,
        i.tenant_id,
        i.email::text,
        i.role::text,
        i.token_hash::text,
        i.expires_at,
        i.accepted_at,
        i.invited_by,
        i.created_at,
        i.updated_at,
        t.is_active AS tenant_is_active
    FROM public.tenant_invitations i
    INNER JOIN public.tenants t ON t.id = i.tenant_id
    WHERE i.token_hash = p_token_hash
    LIMIT 1;
$$;

REVOKE ALL ON FUNCTION fn_lookup_invitation_by_token_hash(text) FROM PUBLIC, ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;
GRANT EXECUTE ON FUNCTION fn_lookup_invitation_by_token_hash(text) TO app_rw_role;

CREATE OR REPLACE FUNCTION fn_list_user_active_workspaces(p_user_id uuid)
RETURNS TABLE (
    tenant_id uuid,
    tenant_name text,
    tenant_slug text,
    role text
)
LANGUAGE sql
STABLE
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
    SELECT
        m.tenant_id,
        t.name::text AS tenant_name,
        t.slug::text AS tenant_slug,
        m.role::text AS role
    FROM public.tenant_memberships m
    INNER JOIN public.tenants t ON t.id = m.tenant_id
    WHERE m.user_id = p_user_id
      AND m.status = 'Active'
      AND t.is_active = true
    ORDER BY m.created_at;
$$;

REVOKE ALL ON FUNCTION fn_list_user_active_workspaces(uuid) FROM PUBLIC, ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;
GRANT EXECUTE ON FUNCTION fn_list_user_active_workspaces(uuid) TO app_rw_role;

-- 4. ErpCore catalog & contract tenant-scoped tables
ALTER TABLE warehouses ENABLE ROW LEVEL SECURITY;
ALTER TABLE warehouses FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_warehouses ON warehouses;
CREATE POLICY tenant_isolation_warehouses ON warehouses
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE products ENABLE ROW LEVEL SECURITY;
ALTER TABLE products FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_products ON products;
CREATE POLICY tenant_isolation_products ON products
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE inventory_balances ENABLE ROW LEVEL SECURITY;
ALTER TABLE inventory_balances FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_inventory_balances ON inventory_balances;
CREATE POLICY tenant_isolation_inventory_balances ON inventory_balances
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE inventory_transactions ENABLE ROW LEVEL SECURITY;
ALTER TABLE inventory_transactions FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_inventory_transactions ON inventory_transactions;
CREATE POLICY tenant_isolation_inventory_transactions ON inventory_transactions
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE customers ENABLE ROW LEVEL SECURITY;
ALTER TABLE customers FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_customers ON customers;
CREATE POLICY tenant_isolation_customers ON customers
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE suppliers ENABLE ROW LEVEL SECURITY;
ALTER TABLE suppliers FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_suppliers ON suppliers;
CREATE POLICY tenant_isolation_suppliers ON suppliers
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE contracts ENABLE ROW LEVEL SECURITY;
ALTER TABLE contracts FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_contracts ON contracts;
CREATE POLICY tenant_isolation_contracts ON contracts
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON warehouses, products, inventory_balances, inventory_transactions, customers, suppliers, contracts TO app_rw_role;
REVOKE ALL ON warehouses, products, inventory_balances, inventory_transactions, customers, suppliers, contracts FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;
