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

-- 5. ErpCore transactional tenant-scoped tables
ALTER TABLE sales_orders ENABLE ROW LEVEL SECURITY;
ALTER TABLE sales_orders FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_sales_orders ON sales_orders;
CREATE POLICY tenant_isolation_sales_orders ON sales_orders
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE sales_order_items ENABLE ROW LEVEL SECURITY;
ALTER TABLE sales_order_items FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_sales_order_items ON sales_order_items;
CREATE POLICY tenant_isolation_sales_order_items ON sales_order_items
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE invoices ENABLE ROW LEVEL SECURITY;
ALTER TABLE invoices FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_invoices ON invoices;
CREATE POLICY tenant_isolation_invoices ON invoices
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE purchase_requests ENABLE ROW LEVEL SECURITY;
ALTER TABLE purchase_requests FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_purchase_requests ON purchase_requests;
CREATE POLICY tenant_isolation_purchase_requests ON purchase_requests
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE purchase_request_items ENABLE ROW LEVEL SECURITY;
ALTER TABLE purchase_request_items FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_purchase_request_items ON purchase_request_items;
CREATE POLICY tenant_isolation_purchase_request_items ON purchase_request_items
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE goods_receipts ENABLE ROW LEVEL SECURITY;
ALTER TABLE goods_receipts FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_goods_receipts ON goods_receipts;
CREATE POLICY tenant_isolation_goods_receipts ON goods_receipts
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE goods_receipt_items ENABLE ROW LEVEL SECURITY;
ALTER TABLE goods_receipt_items FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_goods_receipt_items ON goods_receipt_items;
CREATE POLICY tenant_isolation_goods_receipt_items ON goods_receipt_items
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON sales_orders, sales_order_items, invoices, purchase_requests, purchase_request_items, goods_receipts, goods_receipt_items TO app_rw_role;
REVOKE ALL ON sales_orders, sales_order_items, invoices, purchase_requests, purchase_request_items, goods_receipts, goods_receipt_items FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;

-- 6. ErpCore 2-step Excel/CSV import jobs
ALTER TABLE import_jobs ENABLE ROW LEVEL SECURITY;
ALTER TABLE import_jobs FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_import_jobs ON import_jobs;
CREATE POLICY tenant_isolation_import_jobs ON import_jobs
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON import_jobs TO app_rw_role;
REVOKE ALL ON import_jobs FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;

-- 7. DocumentRag tenant-scoped tables, Vietnamese unaccent FTS & pgvector HNSW indexes
ALTER TABLE documents ENABLE ROW LEVEL SECURITY;
ALTER TABLE documents FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_documents ON documents;
CREATE POLICY tenant_isolation_documents ON documents
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE document_chunks ENABLE ROW LEVEL SECURITY;
ALTER TABLE document_chunks FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_document_chunks ON document_chunks;
CREATE POLICY tenant_isolation_document_chunks ON document_chunks
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON documents, document_chunks TO app_rw_role;
REVOKE ALL ON documents, document_chunks FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;

CREATE OR REPLACE FUNCTION fn_vietnamese_unaccent(p_input text)
RETURNS text
LANGUAGE sql
IMMUTABLE
PARALLEL SAFE
AS $$
    SELECT unaccent('unaccent', replace(replace(COALESCE(p_input, ''), 'đ', 'd'), 'Đ', 'D'));
$$;

ALTER TABLE document_chunks ADD COLUMN IF NOT EXISTS search_tsv tsvector;

CREATE OR REPLACE FUNCTION fn_document_chunks_update_tsv()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    NEW.search_tsv :=
        setweight(to_tsvector('simple', fn_vietnamese_unaccent(COALESCE(NEW.section_title, ''))), 'A') ||
        setweight(to_tsvector('simple', fn_vietnamese_unaccent(COALESCE(NEW.content, ''))), 'B');
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_document_chunks_search_tsv ON document_chunks;
CREATE TRIGGER trg_document_chunks_search_tsv
    BEFORE INSERT OR UPDATE OF section_title, content ON document_chunks
    FOR EACH ROW
    EXECUTE FUNCTION fn_document_chunks_update_tsv();

CREATE INDEX IF NOT EXISTS ix_document_chunks_search_tsv_gin
    ON document_chunks USING gin (search_tsv);

CREATE INDEX IF NOT EXISTS ix_document_chunks_embedding_hnsw
    ON document_chunks USING hnsw (embedding vector_cosine_ops)
    WITH (m = 16, ef_construction = 64);

-- 8. AiAgent Text-to-SQL query audit logs
ALTER TABLE ai_query_logs ENABLE ROW LEVEL SECURITY;
ALTER TABLE ai_query_logs FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_ai_query_logs ON ai_query_logs;
CREATE POLICY tenant_isolation_ai_query_logs ON ai_query_logs
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON ai_query_logs TO app_rw_role;
REVOKE ALL ON ai_query_logs FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;

-- 9. AiAgent Copilot chat sessions & messages
ALTER TABLE chat_sessions ENABLE ROW LEVEL SECURITY;
ALTER TABLE chat_sessions FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_chat_sessions ON chat_sessions;
CREATE POLICY tenant_isolation_chat_sessions ON chat_sessions
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE chat_messages ENABLE ROW LEVEL SECURITY;
ALTER TABLE chat_messages FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_chat_messages ON chat_messages;
CREATE POLICY tenant_isolation_chat_messages ON chat_messages
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON chat_sessions, chat_messages TO app_rw_role;
REVOKE ALL ON chat_sessions, chat_messages FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;


-- 10. AnomalyAutomation HITL approval queue, idempotency receipts, and immutable audit_logs
ALTER TABLE action_proposals ENABLE ROW LEVEL SECURITY;
ALTER TABLE action_proposals FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_action_proposals ON action_proposals;
CREATE POLICY tenant_isolation_action_proposals ON action_proposals
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE action_execution_receipts ENABLE ROW LEVEL SECURITY;
ALTER TABLE action_execution_receipts FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_action_execution_receipts ON action_execution_receipts;
CREATE POLICY tenant_isolation_action_execution_receipts ON action_execution_receipts
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON action_proposals, action_execution_receipts TO app_rw_role;
REVOKE ALL ON action_proposals, action_execution_receipts FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;

ALTER TABLE audit_logs ENABLE ROW LEVEL SECURITY;
ALTER TABLE audit_logs FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_audit_logs ON audit_logs;
CREATE POLICY tenant_isolation_audit_logs ON audit_logs
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

REVOKE ALL ON audit_logs FROM PUBLIC, app_rw_role, ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;
GRANT SELECT, INSERT ON audit_logs TO app_rw_role;

CREATE OR REPLACE FUNCTION fn_prevent_audit_logs_mutation()
RETURNS trigger
LANGUAGE plpgsql
AS $$
BEGIN
    RAISE EXCEPTION 'audit_logs is immutable: % operations are forbidden.', TG_OP
        USING ERRCODE = '42501';
END;
$$;

DROP TRIGGER IF EXISTS trg_audit_logs_immutable ON audit_logs;
CREATE TRIGGER trg_audit_logs_immutable
    BEFORE UPDATE OR DELETE ON audit_logs
    FOR EACH ROW
    EXECUTE FUNCTION fn_prevent_audit_logs_mutation();

CREATE OR REPLACE FUNCTION fn_list_platform_audit_logs(
    p_action text DEFAULT NULL,
    p_entity_type text DEFAULT NULL,
    p_actor_type text DEFAULT NULL,
    p_limit int DEFAULT 50,
    p_offset int DEFAULT 0
)
RETURNS TABLE (
    id uuid,
    tenant_id uuid,
    actor_user_id uuid,
    actor_type text,
    action text,
    entity_type text,
    entity_id text,
    payload_before_json text,
    payload_after_json text,
    ip_address text,
    occurred_at timestamptz,
    created_at timestamptz,
    updated_at timestamptz
)
LANGUAGE sql
STABLE
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
    SELECT
        a.id,
        a.tenant_id,
        a.actor_user_id,
        a.actor_type::text,
        a.action::text,
        a.entity_type::text,
        a.entity_id::text,
        a.payload_before_json::text,
        a.payload_after_json::text,
        a.ip_address::text,
        a.occurred_at,
        a.created_at,
        a.updated_at
    FROM public.audit_logs a
    WHERE (p_action IS NULL OR a.action = p_action)
      AND (p_entity_type IS NULL OR a.entity_type = p_entity_type)
      AND (p_actor_type IS NULL OR a.actor_type = p_actor_type)
    ORDER BY a.occurred_at DESC, a.created_at DESC
    LIMIT GREATEST(1, LEAST(COALESCE(p_limit, 50), 200))
    OFFSET GREATEST(0, COALESCE(p_offset, 0));
$$;

REVOKE ALL ON FUNCTION fn_list_platform_audit_logs(text, text, text, int, int) FROM PUBLIC, ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;
GRANT EXECUTE ON FUNCTION fn_list_platform_audit_logs(text, text, text, int, int) TO app_rw_role;

-- 11. AnomalyAutomation deterministic anomalies & tenant_alert_rules
ALTER TABLE anomalies ENABLE ROW LEVEL SECURITY;
ALTER TABLE anomalies FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_anomalies ON anomalies;
CREATE POLICY tenant_isolation_anomalies ON anomalies
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE tenant_alert_rules ENABLE ROW LEVEL SECURITY;
ALTER TABLE tenant_alert_rules FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_tenant_alert_rules ON tenant_alert_rules;
CREATE POLICY tenant_isolation_tenant_alert_rules ON tenant_alert_rules
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON anomalies, tenant_alert_rules TO app_rw_role;
REVOKE ALL ON anomalies, tenant_alert_rules FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;

-- 12. IdentityTenancy api_sync_keys (FORCE RLS + SECURITY DEFINER lookup for pre-tenant X-API-Key auth)
ALTER TABLE api_sync_keys ENABLE ROW LEVEL SECURITY;
ALTER TABLE api_sync_keys FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_api_sync_keys ON api_sync_keys;
CREATE POLICY tenant_isolation_api_sync_keys ON api_sync_keys
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON api_sync_keys TO app_rw_role;
REVOKE ALL ON api_sync_keys FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;

CREATE OR REPLACE FUNCTION fn_lookup_api_sync_key_by_hash(p_key_hash text)
RETURNS TABLE (
    id uuid,
    tenant_id uuid,
    name text,
    key_prefix text,
    key_hash text,
    scopes text,
    expires_at timestamptz,
    revoked_at timestamptz,
    last_used_at timestamptz,
    created_by uuid,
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
        k.id,
        k.tenant_id,
        k.name::text,
        k.key_prefix::text,
        k.key_hash::text,
        k.scopes::text,
        k.expires_at,
        k.revoked_at,
        k.last_used_at,
        k.created_by,
        k.created_at,
        k.updated_at,
        t.is_active AS tenant_is_active
    FROM public.api_sync_keys k
    INNER JOIN public.tenants t ON t.id = k.tenant_id
    WHERE k.key_hash = p_key_hash
    LIMIT 1;
$$;

REVOKE ALL ON FUNCTION fn_lookup_api_sync_key_by_hash(text) FROM PUBLIC, ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;
GRANT EXECUTE ON FUNCTION fn_lookup_api_sync_key_by_hash(text) TO app_rw_role;

-- 13. AiAgent token usage logs & monthly quota alert deduplication markers
ALTER TABLE ai_usage_logs ENABLE ROW LEVEL SECURITY;
ALTER TABLE ai_usage_logs FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_ai_usage_logs ON ai_usage_logs;
CREATE POLICY tenant_isolation_ai_usage_logs ON ai_usage_logs
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

ALTER TABLE tenant_quota_alerts ENABLE ROW LEVEL SECURITY;
ALTER TABLE tenant_quota_alerts FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS tenant_isolation_tenant_quota_alerts ON tenant_quota_alerts;
CREATE POLICY tenant_isolation_tenant_quota_alerts ON tenant_quota_alerts
    FOR ALL
    USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);

GRANT SELECT, INSERT, UPDATE, DELETE ON ai_usage_logs, tenant_quota_alerts TO app_rw_role;
REVOKE ALL ON ai_usage_logs, tenant_quota_alerts FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;

CREATE OR REPLACE FUNCTION fn_list_platform_ai_usage(p_usage_month text)
RETURNS TABLE (
    tenant_id uuid,
    total_tokens bigint,
    estimated_cost_usd numeric
)
LANGUAGE sql
STABLE
SECURITY DEFINER
SET search_path = public, pg_temp
AS $$
    SELECT
        u.tenant_id,
        COALESCE(SUM(u.total_tokens), 0)::bigint AS total_tokens,
        COALESCE(SUM(u.estimated_cost_usd), 0)::numeric(18, 6) AS estimated_cost_usd
    FROM public.ai_usage_logs u
    WHERE u.usage_month = p_usage_month
    GROUP BY u.tenant_id;
$$;

REVOKE ALL ON FUNCTION fn_list_platform_ai_usage(text) FROM PUBLIC, ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;
GRANT EXECUTE ON FUNCTION fn_list_platform_ai_usage(text) TO app_rw_role;
