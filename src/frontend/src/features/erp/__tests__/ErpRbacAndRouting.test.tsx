import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { AppRoutes } from '../../../app/router';
import { setAccessToken } from '../../../shared/api/apiClient';
import { OrdersPage } from '../OrdersPage';

const mockUseAuth = vi.fn();

vi.mock('../../../app/AuthContext', () => ({
  useAuth: () => mockUseAuth(),
}));

function makeAuth(role: string) {
  return {
    isLoading: false,
    isAuthenticated: true,
    user: {
      id: 'user-1',
      email: 'user@sme.vn',
      fullName: 'Nhân viên Test',
      systemRole: 'User',
    },
    tenantId: 'tenant-1',
    role,
    workspaces: [
      { tenantId: 'tenant-1', tenantName: 'Công ty Minh An', tenantSlug: 'minh-an', role },
    ],
    isPlatformAdmin: false,
    login: vi.fn(),
    acceptInvitation: vi.fn(),
    switchTenant: vi.fn(),
    logout: vi.fn(),
    hasRole: (...roles: string[]) => roles.includes(role),
    canImport: () => ['Owner', 'Accountant', 'WarehouseManager'].includes(role),
    allowedImportEntityTypes: () => (role === 'Accountant' ? ['Orders', 'Invoices'] : []),
  };
}

function makeJsonResponse(payload: unknown, status = 200): Response {
  return new Response(JSON.stringify(payload), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

describe('OrdersPage RBAC & /erp/procurement Route Guard', () => {
  beforeEach(() => {
    setAccessToken('valid-token');
  });

  afterEach(() => {
    vi.restoreAllMocks();
    setAccessToken(null);
  });

  it('OrdersPage hides create, confirm, and cancel controls for Accountant while allowing SalesStaff', async () => {
    const sampleOrders = [
      {
        id: 'ord-1',
        tenantId: 'tenant-1',
        orderNo: 'SO-001',
        customerId: 'cust-1',
        customerCode: 'KH-01',
        customerName: 'Khách hàng A',
        shippingAddress: null,
        warehouseId: 'wh-1',
        warehouseCode: 'WH-01',
        warehouseName: 'Kho chính',
        orderDate: '2026-12-01',
        origin: 'BuiltInErp',
        status: 'Draft',
        subtotal: 500000,
        discountAmount: 0,
        taxAmount: 0,
        totalAmount: 500000,
        totalCost: 300000,
        createdAt: '2026-12-01T00:00:00Z',
        updatedAt: '2026-12-01T00:00:00Z',
        items: [{ id: 'item-1', productId: 'prod-1', sku: 'SP-01', productName: 'Sản phẩm 1', qty: 2, unitPrice: 250000, lineTotal: 500000 }],
      },
    ];

    vi.spyOn(globalThis, 'fetch').mockImplementation(async () => makeJsonResponse(sampleOrders));

    const queryClient1 = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    mockUseAuth.mockReturnValue(makeAuth('Accountant'));
    const { unmount } = render(
      <QueryClientProvider client={queryClient1}>
        <MemoryRouter>
          <OrdersPage />
        </MemoryRouter>
      </QueryClientProvider>,
    );

    expect(await screen.findByText('SO-001')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Tạo đơn nháp/i })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Xác nhận/i })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /^Hủy$/i })).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Import Đơn hàng/i })).toBeInTheDocument();
    unmount();

    const queryClient2 = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    mockUseAuth.mockReturnValue(makeAuth('SalesStaff'));
    render(
      <QueryClientProvider client={queryClient2}>
        <MemoryRouter>
          <OrdersPage />
        </MemoryRouter>
      </QueryClientProvider>,
    );

    expect(await screen.findByText('SO-001')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Tạo đơn nháp/i })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Xác nhận/i })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /^Hủy$/i })).toBeInTheDocument();
  });

  it('blocks SalesStaff on /erp/procurement and allows WarehouseManager', async () => {
    vi.spyOn(globalThis, 'fetch').mockImplementation(async () => makeJsonResponse([]));

    const queryClient1 = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    mockUseAuth.mockReturnValue(makeAuth('SalesStaff'));
    const { unmount } = render(
      <QueryClientProvider client={queryClient1}>
        <MemoryRouter initialEntries={['/erp/procurement']}>
          <AppRoutes />
        </MemoryRouter>
      </QueryClientProvider>,
    );

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Bạn không có quyền truy cập trang này.');
    expect(screen.queryByText(/Phiếu đề xuất mua hàng/i)).not.toBeInTheDocument();
    unmount();

    const queryClient2 = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    mockUseAuth.mockReturnValue(makeAuth('WarehouseManager'));
    render(
      <QueryClientProvider client={queryClient2}>
        <MemoryRouter initialEntries={['/erp/procurement']}>
          <AppRoutes />
        </MemoryRouter>
      </QueryClientProvider>,
    );

    expect(await screen.findByRole('heading', { name: /Mua hàng & Nhập kho/i })).toBeInTheDocument();
  });
});
