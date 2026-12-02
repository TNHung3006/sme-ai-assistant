-- ============================================================================
-- 03_analytical_views.sql
-- Provisions 10 security-barrier analytical views owned by analytics_view_owner
-- (NOSUPERUSER NOBYPASSRLS) and enforces strict role-scoped SELECT grants
-- across the 4 read-only AI DB roles (ai_ro_owner, ai_ro_accountant,
-- ai_ro_warehouse, ai_ro_sales) with zero base-table grants to AI roles.
-- Safe to run multiple times (idempotent).
-- ============================================================================

-- 1. Grant SELECT on ERP base tables ONLY to analytics_view_owner (which has NOBYPASSRLS)
GRANT SELECT ON
    sales_orders,
    sales_order_items,
    products,
    warehouses,
    inventory_balances,
    inventory_transactions,
    customers,
    suppliers,
    invoices,
    contracts
TO analytics_view_owner;

REVOKE ALL ON
    sales_orders,
    sales_order_items,
    products,
    warehouses,
    inventory_balances,
    inventory_transactions,
    customers,
    suppliers,
    invoices,
    contracts
FROM ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;

-- 2. Analytical Views (security_invoker = false, security_barrier = true)

-- View 1: Daily revenue & order metrics (Owner, Accountant)
CREATE OR REPLACE VIEW vw_revenue_daily
WITH (security_invoker = false, security_barrier = true)
AS
SELECT
    so.order_date,
    COUNT(*)::bigint AS order_count,
    COALESCE(SUM(so.subtotal), 0)::numeric(18, 2) AS gross_subtotal,
    COALESCE(SUM(so.discount_amount), 0)::numeric(18, 2) AS discount_amount,
    COALESCE(SUM(so.tax_amount), 0)::numeric(18, 2) AS tax_amount,
    COALESCE(SUM(so.total_amount), 0)::numeric(18, 2) AS total_revenue,
    ROUND(COALESCE(AVG(so.total_amount), 0), 2)::numeric(18, 2) AS avg_order_value
FROM sales_orders so
WHERE so.status IN ('Confirmed', 'Completed')
GROUP BY so.order_date;

ALTER VIEW vw_revenue_daily OWNER TO analytics_view_owner;

-- View 2: Product & category gross profit margin (Owner, Accountant)
CREATE OR REPLACE VIEW vw_profit_margin
WITH (security_invoker = false, security_barrier = true)
AS
SELECT
    so.order_date,
    p.id AS product_id,
    p.sku,
    p.name AS product_name,
    p.category,
    COALESCE(SUM(soi.qty), 0)::numeric(18, 4) AS qty_sold,
    COALESCE(SUM(soi.line_total), 0)::numeric(18, 2) AS revenue,
    COALESCE(SUM(soi.qty * soi.unit_cost), 0)::numeric(18, 2) AS total_cost,
    COALESCE(SUM(soi.line_total - (soi.qty * soi.unit_cost)), 0)::numeric(18, 2) AS gross_profit,
    CASE
        WHEN COALESCE(SUM(soi.line_total), 0) > 0
        THEN ROUND((SUM(soi.line_total - (soi.qty * soi.unit_cost)) / SUM(soi.line_total)) * 100.0, 2)::numeric(10, 2)
        ELSE 0::numeric(10, 2)
    END AS margin_pct
FROM sales_order_items soi
INNER JOIN sales_orders so ON so.id = soi.sales_order_id
INNER JOIN products p ON p.id = soi.product_id
WHERE so.status IN ('Confirmed', 'Completed')
GROUP BY so.order_date, p.id, p.sku, p.name, p.category;

ALTER VIEW vw_profit_margin OWNER TO analytics_view_owner;

-- View 3: Operational inventory health (Owner, WarehouseManager — NO cost/revenue/profit fields)
CREATE OR REPLACE VIEW vw_inventory_health
WITH (security_invoker = false, security_barrier = true)
AS
SELECT
    w.id AS warehouse_id,
    w.code AS warehouse_code,
    w.name AS warehouse_name,
    p.id AS product_id,
    p.sku,
    p.name AS product_name,
    p.category,
    p.unit,
    ib.qty_on_hand,
    ib.qty_reserved,
    (ib.qty_on_hand - ib.qty_reserved)::numeric(18, 4) AS qty_available,
    p.reorder_point,
    p.lead_time_days,
    ((ib.qty_on_hand - ib.qty_reserved) <= p.reorder_point) AS is_low_stock,
    CASE
        WHEN (ib.qty_on_hand - ib.qty_reserved) <= 0 THEN 'OutOfStock'
        WHEN (ib.qty_on_hand - ib.qty_reserved) <= p.reorder_point THEN 'LowStock'
        ELSE 'Healthy'
    END AS stock_status,
    p.is_active
FROM inventory_balances ib
INNER JOIN warehouses w ON w.id = ib.warehouse_id
INNER JOIN products p ON p.id = ib.product_id;

ALTER VIEW vw_inventory_health OWNER TO analytics_view_owner;

-- View 4: Physical stock movements (Owner, WarehouseManager — NO unit_cost/cost/revenue/profit fields)
CREATE OR REPLACE VIEW vw_stock_movements
WITH (security_invoker = false, security_barrier = true)
AS
SELECT
    it.id AS transaction_id,
    it.occurred_at,
    w.id AS warehouse_id,
    w.code AS warehouse_code,
    w.name AS warehouse_name,
    p.id AS product_id,
    p.sku,
    p.name AS product_name,
    p.unit,
    it.txn_type,
    it.qty_delta,
    it.ref_type,
    it.ref_id
FROM inventory_transactions it
INNER JOIN warehouses w ON w.id = it.warehouse_id
INNER JOIN products p ON p.id = it.product_id;

ALTER VIEW vw_stock_movements OWNER TO analytics_view_owner;

-- View 5: Product sales velocity & stock days remaining (Owner, WarehouseManager — NO cost/revenue/profit fields)
CREATE OR REPLACE VIEW vw_product_velocity
WITH (security_invoker = false, security_barrier = true)
AS
WITH inv_agg AS (
    SELECT
        ib.product_id,
        COALESCE(SUM(ib.qty_on_hand - ib.qty_reserved), 0)::numeric(18, 4) AS qty_available
    FROM inventory_balances ib
    GROUP BY ib.product_id
),
sales_agg AS (
    SELECT
        soi.product_id,
        COALESCE(SUM(CASE WHEN so.order_date >= (CURRENT_DATE - 14) THEN soi.qty ELSE 0 END), 0)::numeric(18, 4) AS qty_sold_14d,
        COALESCE(SUM(CASE WHEN so.order_date >= (CURRENT_DATE - 30) THEN soi.qty ELSE 0 END), 0)::numeric(18, 4) AS qty_sold_30d,
        COALESCE(SUM(CASE WHEN so.order_date >= (CURRENT_DATE - 60) THEN soi.qty ELSE 0 END), 0)::numeric(18, 4) AS qty_sold_60d,
        MAX(so.order_date) AS last_sold_date
    FROM sales_order_items soi
    INNER JOIN sales_orders so ON so.id = soi.sales_order_id
    WHERE so.status IN ('Confirmed', 'Completed')
    GROUP BY soi.product_id
)
SELECT
    p.id AS product_id,
    p.sku,
    p.name AS product_name,
    p.category,
    p.unit,
    COALESCE(inv.qty_available, 0)::numeric(18, 4) AS qty_available,
    COALESCE(sa.qty_sold_14d, 0)::numeric(18, 4) AS qty_sold_14d,
    COALESCE(sa.qty_sold_30d, 0)::numeric(18, 4) AS qty_sold_30d,
    COALESCE(sa.qty_sold_60d, 0)::numeric(18, 4) AS qty_sold_60d,
    ROUND(COALESCE(sa.qty_sold_14d, 0) / 14.0, 4)::numeric(18, 4) AS avg_daily_sales_14d,
    CASE
        WHEN COALESCE(sa.qty_sold_14d, 0) > 0
        THEN ROUND(COALESCE(inv.qty_available, 0) / (sa.qty_sold_14d / 14.0), 1)::numeric(18, 1)
        ELSE NULL
    END AS estimated_days_remaining,
    sa.last_sold_date,
    p.reorder_point,
    p.lead_time_days
FROM products p
LEFT JOIN inv_agg inv ON inv.product_id = p.id
LEFT JOIN sales_agg sa ON sa.product_id = p.id;

ALTER VIEW vw_product_velocity OWNER TO analytics_view_owner;

-- View 6: Accounts receivable aging (Owner, Accountant)
CREATE OR REPLACE VIEW vw_ar_aging
WITH (security_invoker = false, security_barrier = true)
AS
SELECT
    i.id AS invoice_id,
    i.invoice_no,
    c.id AS customer_id,
    c.code AS customer_code,
    c.name AS customer_name,
    c.segment AS customer_segment,
    i.issue_date,
    i.due_date,
    i.status,
    i.total_amount,
    i.paid_amount,
    (i.total_amount - i.paid_amount)::numeric(18, 2) AS outstanding_amount,
    CASE
        WHEN i.due_date < CURRENT_DATE THEN (CURRENT_DATE - i.due_date)
        ELSE 0
    END AS days_overdue,
    CASE
        WHEN i.due_date >= CURRENT_DATE THEN 'Current'
        WHEN (CURRENT_DATE - i.due_date) <= 30 THEN '1-30 days'
        WHEN (CURRENT_DATE - i.due_date) <= 60 THEN '31-60 days'
        WHEN (CURRENT_DATE - i.due_date) <= 90 THEN '61-90 days'
        ELSE '90+ days'
    END AS aging_bucket
FROM invoices i
INNER JOIN customers c ON c.id = i.customer_id
WHERE i.status IN ('Unpaid', 'PartiallyPaid', 'Overdue')
  AND (i.total_amount - i.paid_amount) > 0;

ALTER VIEW vw_ar_aging OWNER TO analytics_view_owner;

-- View 7: Contracts status & expiration countdown (Owner, Accountant)
CREATE OR REPLACE VIEW vw_contracts_status
WITH (security_invoker = false, security_barrier = true)
AS
SELECT
    c.id AS contract_id,
    c.contract_no,
    c.title,
    c.counterparty_type,
    c.counterparty_name,
    c.counterparty_email,
    c.start_date,
    c.end_date,
    c.contract_value,
    c.status,
    (c.end_date - CURRENT_DATE) AS days_until_expiry,
    c.document_id
FROM contracts c;

ALTER VIEW vw_contracts_status OWNER TO analytics_view_owner;

-- View 8: Sales performance by representative (Owner only)
CREATE OR REPLACE VIEW vw_sales_by_rep
WITH (security_invoker = false, security_barrier = true)
AS
SELECT
    so.sales_rep_id,
    so.order_date,
    COUNT(*)::bigint AS order_count,
    COALESCE(SUM(so.total_amount), 0)::numeric(18, 2) AS total_revenue,
    COALESCE(SUM(so.total_cost), 0)::numeric(18, 2) AS total_cost,
    COALESCE(SUM(so.total_amount - so.total_cost), 0)::numeric(18, 2) AS gross_profit
FROM sales_orders so
WHERE so.status IN ('Confirmed', 'Completed')
GROUP BY so.sales_rep_id, so.order_date;

ALTER VIEW vw_sales_by_rep OWNER TO analytics_view_owner;

-- View 9: Sales rep's own orders (Owner, SalesStaff — hard-filtered by current_user_id, NO cost columns)
CREATE OR REPLACE VIEW vw_my_sales_orders
WITH (security_invoker = false, security_barrier = true)
AS
SELECT
    so.id AS order_id,
    so.order_no,
    so.order_date,
    so.sales_rep_id,
    c.id AS customer_id,
    c.name AS customer_name,
    w.id AS warehouse_id,
    w.name AS warehouse_name,
    so.status,
    so.origin,
    so.subtotal,
    so.discount_amount,
    so.tax_amount,
    so.total_amount
FROM sales_orders so
INNER JOIN customers c ON c.id = so.customer_id
INNER JOIN warehouses w ON w.id = so.warehouse_id
WHERE so.sales_rep_id = NULLIF(current_setting('app.current_user_id', true), '')::uuid;

ALTER VIEW vw_my_sales_orders OWNER TO analytics_view_owner;

-- View 10: Product catalog & sellable availability (Owner, SalesStaff — ONLY sale_price & qty_available, NO cost_price)
CREATE OR REPLACE VIEW vw_product_catalog_stock
WITH (security_invoker = false, security_barrier = true)
AS
SELECT
    p.id AS product_id,
    p.sku,
    p.name AS product_name,
    p.category,
    p.unit,
    p.sale_price,
    COALESCE(SUM(ib.qty_on_hand - ib.qty_reserved), 0)::numeric(18, 4) AS qty_available,
    p.is_active
FROM products p
LEFT JOIN inventory_balances ib ON ib.product_id = p.id
GROUP BY p.id, p.sku, p.name, p.category, p.unit, p.sale_price, p.is_active;

ALTER VIEW vw_product_catalog_stock OWNER TO analytics_view_owner;

-- 3. Revoke all defaults and grant strictly role-scoped SELECT privileges on analytical views
REVOKE ALL ON
    vw_revenue_daily,
    vw_profit_margin,
    vw_inventory_health,
    vw_stock_movements,
    vw_product_velocity,
    vw_ar_aging,
    vw_contracts_status,
    vw_sales_by_rep,
    vw_my_sales_orders,
    vw_product_catalog_stock
FROM PUBLIC, ai_connector, ai_ro_owner, ai_ro_accountant, ai_ro_warehouse, ai_ro_sales;

GRANT SELECT ON
    vw_revenue_daily,
    vw_profit_margin,
    vw_inventory_health,
    vw_stock_movements,
    vw_product_velocity,
    vw_ar_aging,
    vw_contracts_status,
    vw_sales_by_rep,
    vw_my_sales_orders,
    vw_product_catalog_stock
TO ai_ro_owner;

GRANT SELECT ON
    vw_revenue_daily,
    vw_profit_margin,
    vw_ar_aging,
    vw_contracts_status
TO ai_ro_accountant;

GRANT SELECT ON
    vw_inventory_health,
    vw_stock_movements,
    vw_product_velocity
TO ai_ro_warehouse;

GRANT SELECT ON
    vw_my_sales_orders,
    vw_product_catalog_stock
TO ai_ro_sales;
