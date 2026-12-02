-- ============================================================================
-- seed_demo_tenants.sql
-- Idempotent demo seed script for SME AI Assistant:
--   * 1 PlatformAdmin user (admin@sme-assistant.vn / Demo@123456)
--   * 2 realistic Vietnamese SME workspaces:
--       1. Công ty TNHH Minh An (slug: minh-an)
--       2. Công ty CP Thịnh Phát (slug: thinh-phat)
--   * Users across all 4 workspace roles (Owner, Accountant, WarehouseManager, SalesStaff)
--   * Warehouses, products, inventory balances, customers, suppliers,
--     contracts, sales orders, sales order items, invoices, and default alert rules.
-- Safe to run multiple times (ON CONFLICT DO NOTHING + tenant RLS context per block).
-- ============================================================================

-- 1. PlatformAdmin & Demo Users (password for all demo accounts: Demo@123456)
INSERT INTO users (id, email, password_hash, full_name, system_role, is_active, created_at, updated_at)
VALUES
    ('10000000-0000-0000-0000-000000000001', 'admin@sme-assistant.vn', '$2a$11$WDqp7ss.cOp7pkuFjHymRe44Wj7bZ8njjlVVrGq2sYhr1J2Aez2/u', 'Quản Trị Nền Tảng', 'PlatformAdmin', true, NOW(), NOW()),

    -- Minh An users
    ('10000000-0000-0000-0001-000000000001', 'owner@minhan.vn', '$2a$11$WDqp7ss.cOp7pkuFjHymRe44Wj7bZ8njjlVVrGq2sYhr1J2Aez2/u', 'Nguyễn Minh An', 'User', true, NOW(), NOW()),
    ('10000000-0000-0000-0001-000000000002', 'ketoan@minhan.vn', '$2a$11$WDqp7ss.cOp7pkuFjHymRe44Wj7bZ8njjlVVrGq2sYhr1J2Aez2/u', 'Trần Thị Thu Hà', 'User', true, NOW(), NOW()),
    ('10000000-0000-0000-0001-000000000003', 'kho@minhan.vn', '$2a$11$WDqp7ss.cOp7pkuFjHymRe44Wj7bZ8njjlVVrGq2sYhr1J2Aez2/u', 'Lê Quốc Bảo', 'User', true, NOW(), NOW()),
    ('10000000-0000-0000-0001-000000000004', 'kinhdoanh@minhan.vn', '$2a$11$WDqp7ss.cOp7pkuFjHymRe44Wj7bZ8njjlVVrGq2sYhr1J2Aez2/u', 'Phạm Gia Huy', 'User', true, NOW(), NOW()),

    -- Thịnh Phát users
    ('10000000-0000-0000-0002-000000000001', 'owner@thinhphat.vn', '$2a$11$WDqp7ss.cOp7pkuFjHymRe44Wj7bZ8njjlVVrGq2sYhr1J2Aez2/u', 'Võ Thịnh Phát', 'User', true, NOW(), NOW()),
    ('10000000-0000-0000-0002-000000000002', 'ketoan@thinhphat.vn', '$2a$11$WDqp7ss.cOp7pkuFjHymRe44Wj7bZ8njjlVVrGq2sYhr1J2Aez2/u', 'Đặng Ngọc Mai', 'User', true, NOW(), NOW()),
    ('10000000-0000-0000-0002-000000000003', 'kho@thinhphat.vn', '$2a$11$WDqp7ss.cOp7pkuFjHymRe44Wj7bZ8njjlVVrGq2sYhr1J2Aez2/u', 'Hoàng Văn Dũng', 'User', true, NOW(), NOW()),
    ('10000000-0000-0000-0002-000000000004', 'kinhdoanh@thinhphat.vn', '$2a$11$WDqp7ss.cOp7pkuFjHymRe44Wj7bZ8njjlVVrGq2sYhr1J2Aez2/u', 'Bùi Thanh Tùng', 'User', true, NOW(), NOW())
ON CONFLICT (id) DO NOTHING;

-- 2. Two SME Tenant Workspaces
INSERT INTO tenants (id, name, slug, plan, timezone, currency_code, reply_to_email, monthly_token_quota, settings_json, is_active, created_at, updated_at)
VALUES
    ('20000000-0000-0000-0000-000000000001', 'Công ty TNHH Minh An', 'minh-an', 'Pro', 'Asia/Ho_Chi_Minh', 'VND', 'lienhe@minhan.vn', 2000000, '{"warehouse_pr_max_qty_limit":50}', true, NOW(), NOW()),
    ('20000000-0000-0000-0000-000000000002', 'Công ty CP Thịnh Phát', 'thinh-phat', 'Starter', 'Asia/Ho_Chi_Minh', 'VND', 'contact@thinhphat.vn', 1500000, '{"warehouse_pr_max_qty_limit":50}', true, NOW(), NOW())
ON CONFLICT (id) DO NOTHING;

-- 3. Workspace 1 Seed: Công ty TNHH Minh An
DO $$
DECLARE
    v_tenant_id uuid := '20000000-0000-0000-0000-000000000001';
BEGIN
    PERFORM set_config('app.current_tenant_id', v_tenant_id::text, true);

    INSERT INTO tenant_memberships (id, tenant_id, user_id, role, status, created_at, updated_at)
    VALUES
        ('30000000-0000-0000-0001-000000000001', v_tenant_id, '10000000-0000-0000-0001-000000000001', 'Owner', 'Active', NOW(), NOW()),
        ('30000000-0000-0000-0001-000000000002', v_tenant_id, '10000000-0000-0000-0001-000000000002', 'Accountant', 'Active', NOW(), NOW()),
        ('30000000-0000-0000-0001-000000000003', v_tenant_id, '10000000-0000-0000-0001-000000000003', 'WarehouseManager', 'Active', NOW(), NOW()),
        ('30000000-0000-0000-0001-000000000004', v_tenant_id, '10000000-0000-0000-0001-000000000004', 'SalesStaff', 'Active', NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO warehouses (id, tenant_id, code, name, address, is_default, created_at, updated_at)
    VALUES
        ('40000000-0000-0000-0001-000000000001', v_tenant_id, 'KHO-HCM-01', 'Kho Trung Tâm TP.HCM', '128 Nguyễn Văn Linh, Quận 7, TP.HCM', true, NOW(), NOW()),
        ('40000000-0000-0000-0001-000000000002', v_tenant_id, 'KHO-BD-02', 'Kho Chi Nhánh Bình Dương', 'KCN VSIP 1, Thuận An, Bình Dương', false, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO products (id, tenant_id, sku, name, category, unit, cost_price, sale_price, reorder_point, lead_time_days, is_active, external_ref_id, created_at, updated_at)
    VALUES
        ('50000000-0000-0000-0001-000000000001', v_tenant_id, 'MA-LAP-001', 'Máy trạm văn phòng Pro 15', 'Thiết bị CNTT', 'Chiếc', 14500000.00, 18900000.00, 10.0000, 7, true, NULL, NOW(), NOW()),
        ('50000000-0000-0000-0001-000000000002', v_tenant_id, 'MA-PRT-002', 'Máy in laser đa năng M404', 'Thiết bị văn phòng', 'Chiếc', 4200000.00, 5650000.00, 15.0000, 10, true, NULL, NOW(), NOW()),
        ('50000000-0000-0000-0001-000000000003', v_tenant_id, 'MA-NET-003', 'Bộ chuyển mạch PoE 24 cổng', 'Hạ tầng mạng', 'Chiếc', 2800000.00, 3950000.00, 8.0000, 14, true, NULL, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO inventory_balances (id, tenant_id, warehouse_id, product_id, qty_on_hand, qty_reserved, version, created_at, updated_at)
    VALUES
        ('60000000-0000-0000-0001-000000000001', v_tenant_id, '40000000-0000-0000-0001-000000000001', '50000000-0000-0000-0001-000000000001', 35.0000, 2.0000, 1, NOW(), NOW()),
        ('60000000-0000-0000-0001-000000000002', v_tenant_id, '40000000-0000-0000-0001-000000000001', '50000000-0000-0000-0001-000000000002', 6.0000, 0.0000, 1, NOW(), NOW()),
        ('60000000-0000-0000-0001-000000000003', v_tenant_id, '40000000-0000-0000-0001-000000000002', '50000000-0000-0000-0001-000000000003', 24.0000, 0.0000, 1, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO customers (id, tenant_id, code, name, email, phone, shipping_address, segment, external_ref_id, created_at, updated_at)
    VALUES
        ('70000000-0000-0000-0001-000000000001', v_tenant_id, 'KH-MA-001', 'Công ty TNHH Gia Định', 'muahang@giadinh.vn', '0901234567', '45 Lê Lợi, Quận 1, TP.HCM', 'Enterprise', NULL, NOW(), NOW()),
        ('70000000-0000-0000-0001-000000000002', v_tenant_id, 'KH-MA-002', 'Hệ thống Nha khoa Tâm Đức', 'ketoan@tamduc.vn', '0908765432', '210 Hai Bà Trưng, Quận 3, TP.HCM', 'SME', NULL, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO suppliers (id, tenant_id, code, name, email, phone, payment_terms_days, external_ref_id, created_at, updated_at)
    VALUES
        ('80000000-0000-0000-0001-000000000001', v_tenant_id, 'NCC-MA-001', 'Nhà phân phối Công nghệ Á Châu', 'sales@achautech.vn', '02838123456', 30, NULL, NOW(), NOW()),
        ('80000000-0000-0000-0001-000000000002', v_tenant_id, 'NCC-MA-002', 'Công ty Thiết bị Văn phòng Phương Nam', 'order@phuongnam.vn', '02839654321', 15, NULL, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO contracts (id, tenant_id, contract_no, title, counterparty_type, counterparty_name, counterparty_email, start_date, end_date, contract_value, status, document_id, created_at, updated_at)
    VALUES
        ('90000000-0000-0000-0001-000000000001', v_tenant_id, 'HD-MA-2026-01', 'Hợp đồng cung cấp thiết bị CNTT năm 2026', 'Customer', 'Công ty TNHH Gia Định', 'muahang@giadinh.vn', CURRENT_DATE - INTERVAL '340 days', CURRENT_DATE + INTERVAL '25 days', 650000000.00, 'Active', NULL, NOW(), NOW()),
        ('90000000-0000-0000-0001-000000000002', v_tenant_id, 'HD-MA-2026-02', 'Hợp đồng nguyên tắc nhập linh kiện', 'Supplier', 'Nhà phân phối Công nghệ Á Châu', 'sales@achautech.vn', CURRENT_DATE - INTERVAL '90 days', CURRENT_DATE + INTERVAL '275 days', 1200000000.00, 'Active', NULL, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO sales_orders (id, tenant_id, order_no, customer_id, sales_rep_id, warehouse_id, order_date, origin, status, subtotal, discount_amount, tax_amount, total_amount, total_cost, external_ref_id, version, created_at, updated_at)
    VALUES
        ('a0000000-0000-0000-0001-000000000001', v_tenant_id, 'SO-MA-2026-001', '70000000-0000-0000-0001-000000000001', '10000000-0000-0000-0001-000000000004', '40000000-0000-0000-0001-000000000001', CURRENT_DATE - INTERVAL '18 days', 'BuiltInErp', 'Completed', 94500000.00, 0.00, 9450000.00, 103950000.00, 72500000.00, NULL, 1, NOW(), NOW()),
        ('a0000000-0000-0000-0001-000000000002', v_tenant_id, 'SO-MA-2026-002', '70000000-0000-0000-0001-000000000002', '10000000-0000-0000-0001-000000000004', '40000000-0000-0000-0001-000000000001', CURRENT_DATE - INTERVAL '2 days', 'BuiltInErp', 'Confirmed', 37800000.00, 0.00, 3780000.00, 41580000.00, 29000000.00, NULL, 1, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO sales_order_items (id, tenant_id, sales_order_id, product_id, qty, unit_price, unit_cost, line_total, created_at, updated_at)
    VALUES
        ('b0000000-0000-0000-0001-000000000001', v_tenant_id, 'a0000000-0000-0000-0001-000000000001', '50000000-0000-0000-0001-000000000001', 5.0000, 18900000.00, 14500000.00, 94500000.00, NOW(), NOW()),
        ('b0000000-0000-0000-0001-000000000002', v_tenant_id, 'a0000000-0000-0000-0001-000000000002', '50000000-0000-0000-0001-000000000001', 2.0000, 18900000.00, 14500000.00, 37800000.00, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO invoices (id, tenant_id, invoice_no, sales_order_id, customer_id, issue_date, due_date, total_amount, paid_amount, status, origin, external_ref_id, version, created_at, updated_at)
    VALUES
        ('c0000000-0000-0000-0001-000000000001', v_tenant_id, 'INV-MA-2026-001', 'a0000000-0000-0000-0001-000000000001', '70000000-0000-0000-0001-000000000001', CURRENT_DATE - INTERVAL '18 days', CURRENT_DATE - INTERVAL '5 days', 103950000.00, 50000000.00, 'Overdue', 'BuiltInErp', NULL, 1, NOW(), NOW()),
        ('c0000000-0000-0000-0001-000000000002', v_tenant_id, 'INV-MA-2026-002', 'a0000000-0000-0000-0001-000000000002', '70000000-0000-0000-0001-000000000002', CURRENT_DATE - INTERVAL '2 days', CURRENT_DATE + INTERVAL '28 days', 41580000.00, 41580000.00, 'Paid', 'BuiltInErp', NULL, 1, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO tenant_alert_rules (id, tenant_id, rule_type, display_name, description, is_enabled, threshold_value, threshold_unit, config_json, visible_roles, created_at, updated_at)
    VALUES
        ('d0000000-0000-0000-0001-000000000001', v_tenant_id, 'RevenueDrop', 'Sụt giảm doanh thu bất thường', 'Cảnh báo khi doanh thu ngày hôm qua giảm quá ngưỡng %.', true, 30.0000, '%', '{"minBaselineDays":14,"zScoreThreshold":-2.0}', 'Owner,Accountant', NOW(), NOW()),
        ('d0000000-0000-0000-0001-000000000002', v_tenant_id, 'LowStock', 'Tồn kho thấp & Tốc độ tiêu thụ nhanh', 'Cảnh báo khi tồn kho <= điểm đặt hàng lại.', true, 1.0000, 'x điểm đặt lại', '{"salesLookbackDays":14,"targetSupplyDays":30}', 'Owner,WarehouseManager', NOW(), NOW()),
        ('d0000000-0000-0000-0001-000000000003', v_tenant_id, 'DeadStock', 'Hàng tồn kho chậm luân chuyển', 'Cảnh báo các sản phẩm còn tồn kho nhưng không phát sinh đơn bán.', true, 60.0000, 'ngày', '{"lookbackDays":60}', 'Owner,WarehouseManager', NOW(), NOW()),
        ('d0000000-0000-0000-0001-000000000004', v_tenant_id, 'ContractExpiring', 'Hợp đồng sắp hết hạn', 'Cảnh báo các hợp đồng sắp hết hạn.', true, 30.0000, 'ngày', '{"buckets":[30,15,7]}', 'Owner,Accountant', NOW(), NOW()),
        ('d0000000-0000-0000-0001-000000000005', v_tenant_id, 'InvoiceOverdue', 'Hóa đơn quá hạn thanh toán', 'Cảnh báo các hóa đơn chưa thanh toán đủ đã quá hạn.', true, 1.0000, 'ngày', '{"minDaysOverdue":1}', 'Owner,Accountant', NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;
END
$$;

-- 4. Workspace 2 Seed: Công ty CP Thịnh Phát
DO $$
DECLARE
    v_tenant_id uuid := '20000000-0000-0000-0000-000000000002';
BEGIN
    PERFORM set_config('app.current_tenant_id', v_tenant_id::text, true);

    INSERT INTO tenant_memberships (id, tenant_id, user_id, role, status, created_at, updated_at)
    VALUES
        ('30000000-0000-0000-0002-000000000001', v_tenant_id, '10000000-0000-0000-0002-000000000001', 'Owner', 'Active', NOW(), NOW()),
        ('30000000-0000-0000-0002-000000000002', v_tenant_id, '10000000-0000-0000-0002-000000000002', 'Accountant', 'Active', NOW(), NOW()),
        ('30000000-0000-0000-0002-000000000003', v_tenant_id, '10000000-0000-0000-0002-000000000003', 'WarehouseManager', 'Active', NOW(), NOW()),
        ('30000000-0000-0000-0002-000000000004', v_tenant_id, '10000000-0000-0000-0002-000000000004', 'SalesStaff', 'Active', NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO warehouses (id, tenant_id, code, name, address, is_default, created_at, updated_at)
    VALUES
        ('40000000-0000-0000-0002-000000000001', v_tenant_id, 'KHO-HN-01', 'Kho Long Biên Hà Nội', 'KCN Sài Đồng, Long Biên, Hà Nội', true, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO products (id, tenant_id, sku, name, category, unit, cost_price, sale_price, reorder_point, lead_time_days, is_active, external_ref_id, created_at, updated_at)
    VALUES
        ('50000000-0000-0000-0002-000000000001', v_tenant_id, 'TP-CF-001', 'Cà phê hạt rang xay Arabica 1kg', 'Thực phẩm & Đồ uống', 'Túi', 180000.00, 295000.00, 50.0000, 5, true, NULL, NOW(), NOW()),
        ('50000000-0000-0000-0002-000000000002', v_tenant_id, 'TP-TR-002', 'Trà Ô Long Bảo Lộc cao cấp 500g', 'Thực phẩm & Đồ uống', 'Hộp', 120000.00, 210000.00, 40.0000, 7, true, NULL, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO inventory_balances (id, tenant_id, warehouse_id, product_id, qty_on_hand, qty_reserved, version, created_at, updated_at)
    VALUES
        ('60000000-0000-0000-0002-000000000001', v_tenant_id, '40000000-0000-0000-0002-000000000001', '50000000-0000-0000-0002-000000000001', 180.0000, 10.0000, 1, NOW(), NOW()),
        ('60000000-0000-0000-0002-000000000002', v_tenant_id, '40000000-0000-0000-0002-000000000001', '50000000-0000-0000-0002-000000000002', 95.0000, 0.0000, 1, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO customers (id, tenant_id, code, name, email, phone, shipping_address, segment, external_ref_id, created_at, updated_at)
    VALUES
        ('70000000-0000-0000-0002-000000000001', v_tenant_id, 'KH-TP-001', 'Chuỗi Cà phê Phố Cổ', 'procurement@phoco.vn', '0912345678', '18 Hàng Gai, Hoàn Kiếm, Hà Nội', 'F&B Chain', NULL, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO suppliers (id, tenant_id, code, name, email, phone, payment_terms_days, external_ref_id, created_at, updated_at)
    VALUES
        ('80000000-0000-0000-0002-000000000001', v_tenant_id, 'NCC-TP-001', 'HTX Nông sản Cao Nguyên', 'sales@caonguyen.vn', '02633888999', 20, NULL, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO contracts (id, tenant_id, contract_no, title, counterparty_type, counterparty_name, counterparty_email, start_date, end_date, contract_value, status, document_id, created_at, updated_at)
    VALUES
        ('90000000-0000-0000-0002-000000000001', v_tenant_id, 'HD-TP-2026-01', 'Hợp đồng cung ứng hạt cà phê rang mộc', 'Customer', 'Chuỗi Cà phê Phố Cổ', 'procurement@phoco.vn', CURRENT_DATE - INTERVAL '180 days', CURRENT_DATE + INTERVAL '185 days', 420000000.00, 'Active', NULL, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO sales_orders (id, tenant_id, order_no, customer_id, sales_rep_id, warehouse_id, order_date, origin, status, subtotal, discount_amount, tax_amount, total_amount, total_cost, external_ref_id, version, created_at, updated_at)
    VALUES
        ('a0000000-0000-0000-0002-000000000001', v_tenant_id, 'SO-TP-2026-001', '70000000-0000-0000-0002-000000000001', '10000000-0000-0000-0002-000000000004', '40000000-0000-0000-0002-000000000001', CURRENT_DATE - INTERVAL '3 days', 'BuiltInErp', 'Completed', 29500000.00, 0.00, 2360000.00, 31860000.00, 18000000.00, NULL, 1, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO sales_order_items (id, tenant_id, sales_order_id, product_id, qty, unit_price, unit_cost, line_total, created_at, updated_at)
    VALUES
        ('b0000000-0000-0000-0002-000000000001', v_tenant_id, 'a0000000-0000-0000-0002-000000000001', '50000000-0000-0000-0002-000000000001', 100.0000, 295000.00, 180000.00, 29500000.00, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO invoices (id, tenant_id, invoice_no, sales_order_id, customer_id, issue_date, due_date, total_amount, paid_amount, status, origin, external_ref_id, version, created_at, updated_at)
    VALUES
        ('c0000000-0000-0000-0002-000000000001', v_tenant_id, 'INV-TP-2026-001', 'a0000000-0000-0000-0002-000000000001', '70000000-0000-0000-0002-000000000001', CURRENT_DATE - INTERVAL '3 days', CURRENT_DATE + INTERVAL '27 days', 31860000.00, 31860000.00, 'Paid', 'BuiltInErp', NULL, 1, NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO tenant_alert_rules (id, tenant_id, rule_type, display_name, description, is_enabled, threshold_value, threshold_unit, config_json, visible_roles, created_at, updated_at)
    VALUES
        ('d0000000-0000-0000-0002-000000000001', v_tenant_id, 'RevenueDrop', 'Sụt giảm doanh thu bất thường', 'Cảnh báo khi doanh thu ngày hôm qua giảm quá ngưỡng %.', true, 30.0000, '%', '{"minBaselineDays":14,"zScoreThreshold":-2.0}', 'Owner,Accountant', NOW(), NOW()),
        ('d0000000-0000-0000-0002-000000000002', v_tenant_id, 'LowStock', 'Tồn kho thấp & Tốc độ tiêu thụ nhanh', 'Cảnh báo khi tồn kho <= điểm đặt hàng lại.', true, 1.0000, 'x điểm đặt lại', '{"salesLookbackDays":14,"targetSupplyDays":30}', 'Owner,WarehouseManager', NOW(), NOW()),
        ('d0000000-0000-0000-0002-000000000003', v_tenant_id, 'DeadStock', 'Hàng tồn kho chậm luân chuyển', 'Cảnh báo các sản phẩm còn tồn kho nhưng không phát sinh đơn bán.', true, 60.0000, 'ngày', '{"lookbackDays":60}', 'Owner,WarehouseManager', NOW(), NOW()),
        ('d0000000-0000-0000-0002-000000000004', v_tenant_id, 'ContractExpiring', 'Hợp đồng sắp hết hạn', 'Cảnh báo các hợp đồng sắp hết hạn.', true, 30.0000, 'ngày', '{"buckets":[30,15,7]}', 'Owner,Accountant', NOW(), NOW()),
        ('d0000000-0000-0000-0002-000000000005', v_tenant_id, 'InvoiceOverdue', 'Hóa đơn quá hạn thanh toán', 'Cảnh báo các hóa đơn chưa thanh toán đủ đã quá hạn.', true, 1.0000, 'ngày', '{"minDaysOverdue":1}', 'Owner,Accountant', NOW(), NOW())
    ON CONFLICT (id) DO NOTHING;
END
$$;
