import React from 'react';
import { BrowserRouter, Navigate, Route, Routes } from 'react-router-dom';
import { AppShell } from './AppShell';
import { useAuth } from './AuthContext';
import { AcceptInvitationPage } from '../features/auth/AcceptInvitationPage';
import { LoginPage } from '../features/auth/LoginPage';
import { DashboardPage, FeatureStubPage } from '../features/dashboard/DashboardPage';
import { OrdersPage } from '../features/erp/OrdersPage';
import { ProcurementPage } from '../features/erp/ProcurementPage';
import { ProductsPage } from '../features/erp/ProductsPage';
import { TenantsPage } from '../features/platform-admin/TenantsPage';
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
            path="assistant"
            element={
              <FeatureStubPage
                title="Trợ lý AI (LangGraph & Text-to-SQL + RAG)"
                phase="Giai đoạn 3"
                description="Giao diện hội thoại đa lượt với trợ lý AI, trích dẫn tài liệu và truy vấn dữ liệu an toàn theo vai trò."
              />
            }
          />
          <Route
            path="documents"
            element={
              <FeatureStubPage
                title="Kho tài liệu & Vector RAG"
                phase="Giai đoạn 2"
                description="Tải lên hợp đồng, quy trình nội bộ (PDF/DOCX) để đánh chỉ mục ngữ nghĩa vào Qdrant."
              />
            }
          />
          <Route
            path="alerts"
            element={
              <FeatureStubPage
                title="Cảnh báo vận hành tự động"
                phase="Giai đoạn 4"
                description="Theo dõi cảnh báo tồn kho thấp, công nợ quá hạn và hợp đồng sắp hết hạn."
              />
            }
          />
          <Route
            path="approvals"
            element={
              <FeatureStubPage
                title="Hàng đợi Phê duyệt (Human-in-the-Loop)"
                phase="Giai đoạn 4"
                description="Duyệt hoặc từ chối các đề xuất mua hàng và hành động nghiệp vụ do AI khởi tạo."
              />
            }
          />
        </Route>

        <Route path="*" element={<Navigate to="/" replace />} />
      </Routes>
    </BrowserRouter>
  );
}
