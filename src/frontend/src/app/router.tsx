import React from 'react';
import { BrowserRouter, Link, Navigate, Route, Routes } from 'react-router-dom';
import { AppShell } from './AppShell';
import { useAuth } from './AuthContext';
import type { WorkspaceRole } from '../shared/api/types';
import { AcceptInvitationPage } from '../features/auth/AcceptInvitationPage';
import { LoginPage } from '../features/auth/LoginPage';
import { AlertsPage } from '../features/alerts/AlertsPage';
import { ApprovalsInboxPage } from '../features/approvals/ApprovalsInboxPage';
import { CopilotPage } from '../features/copilot/CopilotPage';
import { DashboardPage } from '../features/dashboard/DashboardPage';
import { DocumentVaultPage } from '../features/documents/DocumentVaultPage';
import { OrdersPage } from '../features/erp/OrdersPage';
import { ProcurementPage } from '../features/erp/ProcurementPage';
import { ProductsPage } from '../features/erp/ProductsPage';
import { TenantsPage } from '../features/platform-admin/TenantsPage';
import { ApiKeysAndAuditPage } from '../features/settings/ApiKeysAndAuditPage';
import { MembersPage } from '../features/settings/MembersPage';

function RequireAuth({ children }: { children: React.ReactNode }) {
  const { isLoading, isAuthenticated } = useAuth();
  if (isLoading) {
    return (
      <div className="flex min-h-screen items-center justify-center text-sm text-slate-500">
        Đang kiểm tra phiên đăng nhập...
      </div>
    );
  }
  if (!isAuthenticated) {
    return <Navigate to="/login" replace />;
  }
  return <>{children}</>;
}

function RequirePlatformAdmin({ children }: { children: React.ReactNode }) {
  const { isPlatformAdmin } = useAuth();
  if (!isPlatformAdmin) {
    return <Navigate to="/" replace />;
  }
  return <>{children}</>;
}

function RequireOwner({ children }: { children: React.ReactNode }) {
  const { role } = useAuth();
  if (role !== 'Owner') {
    return <Navigate to="/" replace />;
  }
  return <>{children}</>;
}

export function RequireRoles({
  allowedRoles,
  children,
}: {
  allowedRoles: WorkspaceRole[];
  children: React.ReactNode;
}) {
  const { role } = useAuth();
  if (!role || !allowedRoles.includes(role as WorkspaceRole)) {
    return (
      <div
        role="alert"
        className="mx-auto mt-8 max-w-lg rounded-xl border border-red-200 bg-red-50 p-6 text-center text-sm text-red-700"
      >
        <p className="font-semibold">Bạn không có quyền truy cập trang này.</p>
        <p className="mt-1 text-xs text-red-600">
          Vai trò hiện tại không được phép truy cập phân hệ Mua hàng &amp; Nhập kho.
        </p>
        <Link
          to="/"
          className="mt-4 inline-flex items-center rounded-lg bg-white px-3.5 py-2 text-xs font-medium text-slate-700 shadow-sm ring-1 ring-slate-200 hover:bg-slate-50"
        >
          Quay lại Tổng quan
        </Link>
      </div>
    );
  }
  return <>{children}</>;
}

export function AppRoutes() {
  return (
    <Routes>
      <Route path="/login" element={<LoginPage />} />
      <Route path="/accept-invitation" element={<AcceptInvitationPage />} />

      <Route
        path="/"
        element={
          <RequireAuth>
            <AppShell />
          </RequireAuth>
        }
      >
        <Route index element={<DashboardPage />} />
        <Route path="dashboard" element={<DashboardPage />} />
        <Route
          path="admin"
          element={
            <RequirePlatformAdmin>
              <TenantsPage />
            </RequirePlatformAdmin>
          }
        />
        <Route path="erp/products" element={<ProductsPage />} />
        <Route path="erp/orders" element={<OrdersPage />} />
        <Route
          path="erp/procurement"
          element={
            <RequireRoles allowedRoles={['Owner', 'WarehouseManager', 'Accountant']}>
              <ProcurementPage />
            </RequireRoles>
          }
        />
        <Route
          path="settings/members"
          element={
            <RequireOwner>
              <MembersPage />
            </RequireOwner>
          }
        />
        <Route
          path="settings/integrations"
          element={
            <RequireOwner>
              <ApiKeysAndAuditPage />
            </RequireOwner>
          }
        />
        <Route path="assistant" element={<CopilotPage />} />
        <Route path="copilot" element={<CopilotPage />} />
        <Route path="documents" element={<DocumentVaultPage />} />
        <Route path="alerts" element={<AlertsPage />} />
        <Route path="approvals" element={<ApprovalsInboxPage />} />
      </Route>

      <Route path="*" element={<Navigate to="/" replace />} />
    </Routes>
  );
}

export function AppRouter() {
  return (
    <BrowserRouter>
      <AppRoutes />
    </BrowserRouter>
  );
}
