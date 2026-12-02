import React from 'react';
import { BrowserRouter, Navigate, Route, Routes } from 'react-router-dom';
import { AppShell } from './AppShell';
import { useAuth } from './AuthContext';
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

export function AppRouter() {
  return (
    <BrowserRouter>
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
          <Route path="erp/procurement" element={<ProcurementPage />} />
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
    </BrowserRouter>
  );
}
