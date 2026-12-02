import React, { useState } from 'react';
import { NavLink, Outlet, useNavigate } from 'react-router-dom';
import {
  AlertTriangle,
  Bot,
  Building2,
  CheckSquare,
  ChevronDown,
  FileText,
  KeyRound,
  LayoutDashboard,
  LogOut,
  Menu,
  Package,
  Settings,
  ShieldCheck,
  ShoppingCart,
  Truck,
  X,
} from 'lucide-react';
import { useAuth } from './AuthContext';
import { getRoleLabel } from '../shared/utils/format';

interface NavItem {
  to: string;
  label: string;
  icon: React.ComponentType<{ className?: string }>;
  visible: boolean;
  badge?: string;
}

export function AppShell() {
  const { user, tenantId, role, workspaces, isPlatformAdmin, switchTenant, logout } = useAuth();
  const navigate = useNavigate();
  const [mobileOpen, setMobileOpen] = useState(false);
  const [switching, setSwitching] = useState(false);

  const hasWorkspace = Boolean(tenantId);

  const primaryLinks: NavItem[] = [
    { to: '/', label: 'Tổng quan', icon: LayoutDashboard, visible: true },
    { to: '/assistant', label: 'Trợ lý AI', icon: Bot, visible: hasWorkspace },
    { to: '/documents', label: 'Kho tài liệu', icon: FileText, visible: hasWorkspace },
    { to: '/alerts', label: 'Cảnh báo', icon: AlertTriangle, visible: hasWorkspace },
    { to: '/approvals', label: 'Chờ duyệt', icon: CheckSquare, visible: hasWorkspace },
  ];

  const erpLinks: NavItem[] = [
    { to: '/erp/products', label: 'Sản phẩm & Tồn kho', icon: Package, visible: hasWorkspace },
    { to: '/erp/orders', label: 'Đơn hàng bán', icon: ShoppingCart, visible: hasWorkspace },
    {
      to: '/erp/procurement',
      label: 'Mua hàng & Nhập kho',
      icon: Truck,
      visible: hasWorkspace && (role === 'Owner' || role === 'Accountant' || role === 'WarehouseManager'),
    },
  ];

  const systemLinks: NavItem[] = [
    {
      to: '/settings/members',
      label: 'Cài đặt thành viên',
      icon: Settings,
      visible: hasWorkspace && role === 'Owner',
    },
    {
      to: '/settings/integrations',
      label: 'Tích hợp API & Kiểm toán',
      icon: KeyRound,
      visible: hasWorkspace && role === 'Owner',
    },
    {
      to: '/admin',
      label: 'Quản trị nền tảng',
      icon: ShieldCheck,
      visible: isPlatformAdmin,
    },
  ];

  const handleTenantChange = async (e: React.ChangeEvent<HTMLSelectElement>) => {
    const nextTenantId = e.target.value;
    if (!nextTenantId || nextTenantId === tenantId) return;
    setSwitching(true);
    try {
      await switchTenant(nextTenantId);
      navigate('/');
    } finally {
      setSwitching(false);
    }
  };

  const handleLogout = async () => {
    await logout();
    navigate('/login');
  };

  const renderLinks = (items: NavItem[]) =>
    items
      .filter((item) => item.visible)
      .map((item) => {
        const Icon = item.icon;
        return (
          <NavLink
            key={item.to}
            to={item.to}
            end={item.to === '/'}
            onClick={() => setMobileOpen(false)}
            className={({ isActive }) =>
              `flex items-center justify-between gap-2 rounded-lg px-3 py-2 text-sm font-medium transition-colors ${
                isActive
                  ? 'bg-brand-50 text-brand-700'
                  : 'text-slate-600 hover:bg-slate-100 hover:text-slate-900'
              }`
            }
          >
            <span className="flex items-center gap-2.5 truncate">
              <Icon className="h-4 w-4 shrink-0" />
              <span className="truncate">{item.label}</span>
            </span>
            {item.badge && (
              <span className="rounded-full bg-slate-100 px-2 py-0.5 text-[10px] font-medium text-slate-500">
                {item.badge}
              </span>
            )}
          </NavLink>
        );
      });

  const sidebarContent = (
    <div className="flex h-full flex-col border-r border-slate-200 bg-white">
      <div className="flex h-16 items-center gap-2.5 border-b border-slate-200 px-5">
        <div className="flex h-9 w-9 items-center justify-center rounded-lg bg-brand-600 text-white font-bold">
          S
        </div>
        <div className="min-w-0">
          <div className="truncate text-sm font-semibold text-slate-900">SME Assistant</div>
          <div className="truncate text-xs text-slate-500">ERP &amp; AI Nghiệp vụ</div>
        </div>
      </div>

      <nav className="flex-1 space-y-5 overflow-y-auto px-3 py-4">
        <div className="space-y-1">{renderLinks(primaryLinks)}</div>

        {erpLinks.some((i) => i.visible) && (
          <div>
            <div className="px-3 pb-1.5 text-xs font-semibold uppercase tracking-wider text-slate-400">
              Kho &amp; Bán hàng
            </div>
            <div className="space-y-1">{renderLinks(erpLinks)}</div>
          </div>
        )}

        {systemLinks.some((i) => i.visible) && (
          <div>
            <div className="px-3 pb-1.5 text-xs font-semibold uppercase tracking-wider text-slate-400">
              Quản trị &amp; Cài đặt
            </div>
            <div className="space-y-1">{renderLinks(systemLinks)}</div>
          </div>
        )}
      </nav>

      <div className="border-t border-slate-200 p-4">
        <div className="mb-3 rounded-lg bg-slate-50 p-2.5">
          <div className="truncate text-sm font-medium text-slate-900">{user?.fullName}</div>
          <div className="truncate text-xs text-slate-500">{user?.email}</div>
          <div className="mt-1.5 inline-flex items-center rounded-full bg-brand-100 px-2 py-0.5 text-xs font-medium text-brand-700">
            {isPlatformAdmin && !hasWorkspace ? getRoleLabel('PlatformAdmin') : getRoleLabel(role)}
          </div>
        </div>
        <button
          type="button"
          onClick={handleLogout}
          className="flex w-full items-center justify-center gap-2 rounded-lg border border-slate-200 bg-white px-3 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50"
        >
          <LogOut className="h-4 w-4" />
          Đăng xuất
        </button>
      </div>
    </div>
  );

  return (
    <div className="flex min-h-screen bg-slate-50">
      <aside className="hidden w-64 shrink-0 lg:block">{sidebarContent}</aside>

      {mobileOpen && (
        <div className="fixed inset-0 z-40 flex lg:hidden">
          <div className="fixed inset-0 bg-slate-900/40" onClick={() => setMobileOpen(false)} />
          <div className="relative z-50 w-72 max-w-full bg-white">{sidebarContent}</div>
          <button
            type="button"
            aria-label="Đóng menu"
            onClick={() => setMobileOpen(false)}
            className="relative z-50 m-3 flex h-9 w-9 items-center justify-center rounded-full bg-white text-slate-700 shadow"
          >
            <X className="h-5 w-5" />
          </button>
        </div>
      )}

      <div className="flex min-w-0 flex-1 flex-col">
        <header className="sticky top-0 z-20 flex h-16 items-center justify-between border-b border-slate-200 bg-white px-4 sm:px-6">
          <div className="flex items-center gap-3">
            <button
              type="button"
              aria-label="Mở menu"
              onClick={() => setMobileOpen(true)}
              className="rounded-lg p-2 text-slate-600 hover:bg-slate-100 lg:hidden"
            >
              <Menu className="h-5 w-5" />
            </button>

            {workspaces.length > 0 ? (
              <div className="flex items-center gap-2">
                <Building2 className="h-4 w-4 text-slate-400" />
                <div className="relative">
                  <select
                    aria-label="Chuyển đổi Workspace"
                    value={tenantId ?? ''}
                    disabled={switching}
                    onChange={handleTenantChange}
                    className="appearance-none rounded-lg border border-slate-200 bg-slate-50 py-1.5 pl-3 pr-8 text-sm font-medium text-slate-800 focus:border-brand-500 focus:outline-none"
                  >
                    {workspaces.map((ws) => (
                      <option key={ws.tenantId} value={ws.tenantId}>
                        {ws.tenantName} ({getRoleLabel(ws.role)})
                      </option>
                    ))}
                  </select>
                  <ChevronDown className="pointer-events-none absolute right-2.5 top-2.5 h-4 w-4 text-slate-400" />
                </div>
              </div>
            ) : (
              <span className="text-sm font-medium text-slate-600">
                {isPlatformAdmin ? 'Chế độ Quản trị nền tảng' : 'Chưa chọn workspace'}
              </span>
            )}
          </div>

          <div className="flex items-center gap-3 text-sm text-slate-600">
            {isPlatformAdmin && (
              <NavLink
                to="/admin"
                className="hidden rounded-lg bg-slate-900 px-3 py-1.5 text-xs font-medium text-white hover:bg-slate-800 sm:inline-flex"
              >
                Quản trị Platform
              </NavLink>
            )}
          </div>
        </header>

        <main className="flex-1 p-4 sm:p-6">
          <Outlet />
        </main>
      </div>
    </div>
  );
}
