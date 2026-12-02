import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { setAccessToken } from '../../../shared/api/apiClient';
import { ApiKeysAndAuditPage } from '../ApiKeysAndAuditPage';

const mockUseAuth = vi.fn();

vi.mock('../../../app/AuthContext', () => ({
  useAuth: () => mockUseAuth(),
}));

function makeAuth(role = 'Owner') {
  return {
    isLoading: false,
    isAuthenticated: true,
    user: {
      id: 'user-owner',
      email: 'owner@sme.vn',
      fullName: 'Nguyễn Chủ Doanh Nghiệp',
      systemRole: 'User',
    },
    tenantId: 'tenant-1',
    role,
    workspaces: [
      { tenantId: 'tenant-1', tenantName: 'Công ty SME Minh Phát', tenantSlug: 'minh-phat', role },
    ],
    isPlatformAdmin: false,
    login: vi.fn(),
    acceptInvitation: vi.fn(),
    switchTenant: vi.fn(),
    logout: vi.fn(),
    hasRole: (...roles: string[]) => roles.includes(role),
    canImport: () => true,
    allowedImportEntityTypes: () => [],
  };
}

function makeJsonResponse(payload: unknown, status = 200): Response {
  return new Response(JSON.stringify(payload), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

function renderPage() {
  const queryClient = new QueryClient({
    defaultOptions: {
      queries: { retry: false },
      mutations: { retry: false },
    },
  });

  return render(
    <QueryClientProvider client={queryClient}>
      <MemoryRouter initialEntries={['/settings/integrations']}>
        <Routes>
          <Route path="/settings/integrations" element={<ApiKeysAndAuditPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('ApiKeysAndAuditPage', () => {
  beforeEach(() => {
    setAccessToken('owner-jwt-token');
    mockUseAuth.mockReturnValue(makeAuth('Owner'));
  });

  afterEach(() => {
    vi.restoreAllMocks();
    setAccessToken(null);
  });

  it('creates an API sync key with selected scopes, shows one-time plaintext copy box, and revokes keys', async () => {
    const initialKeys = [
      {
        id: 'key-1',
        tenantId: 'tenant-1',
        name: 'POS Quầy 1',
        keyPrefix: 'sme_sync_11111',
        scopes: ['sync:orders'],
        expiresAt: null,
        revokedAt: null,
        lastUsedAt: '2026-12-02T08:00:00Z',
        createdBy: 'user-owner',
        createdAt: '2026-12-01T08:00:00Z',
        isActive: true,
      },
    ];

    const createdResponse = {
      id: 'key-2',
      tenantId: 'tenant-1',
      name: 'ERP Kho Hàng',
      keyPrefix: 'sme_sync_99999',
      scopes: ['sync:products', 'sync:inventory'],
      expiresAt: null,
      createdAt: '2026-12-02T10:00:00Z',
      plaintextKey: 'sme_sync_99999secretPlaintextValueXYZ',
    };

    const keysAfterCreate = [
      {
        ...createdResponse,
        revokedAt: null,
        lastUsedAt: null,
        createdBy: 'user-owner',
        isActive: true,
      },
      ...initialKeys,
    ];

    const keysAfterRevoke = [
      {
        ...createdResponse,
        revokedAt: null,
        lastUsedAt: null,
        createdBy: 'user-owner',
        isActive: true,
      },
      {
        ...initialKeys[0],
        revokedAt: '2026-12-02T10:05:00Z',
        isActive: false,
      },
    ];

    const fetchSpy = vi
      .spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(makeJsonResponse(initialKeys))
      .mockResolvedValueOnce(makeJsonResponse(createdResponse, 201))
      .mockResolvedValueOnce(makeJsonResponse(keysAfterCreate))
      .mockResolvedValueOnce(new Response(null, { status: 204 }))
      .mockResolvedValueOnce(makeJsonResponse(keysAfterRevoke));

    const user = userEvent.setup();
    renderPage();

    expect(await screen.findByText('POS Quầy 1')).toBeInTheDocument();
    expect(screen.getByText('sme_sync_11111...')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: /Tạo API Key/i }));

    const dialog = screen.getByRole('dialog');
    await user.type(within(dialog).getByLabelText(/Tên khóa tích hợp/i), 'ERP Kho Hàng');
    await user.click(within(dialog).getByLabelText(/sync:products/i));
    await user.click(within(dialog).getByLabelText(/sync:inventory/i));
    await user.click(within(dialog).getByRole('button', { name: /Xác nhận tạo/i }));

    expect(await screen.findByText('sme_sync_99999secretPlaintextValueXYZ')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Sao chép API Key/i })).toBeInTheDocument();

    await waitFor(() => {
      expect(screen.getByText('ERP Kho Hàng')).toBeInTheDocument();
    });

    const posRow = screen.getByText('POS Quầy 1').closest('tr')!;
    await user.click(within(posRow).getByRole('button', { name: /Thu hồi/i }));

    await waitFor(() => {
      expect(screen.getByText('Đã thu hồi')).toBeInTheDocument();
    });

    const postCall = fetchSpy.mock.calls[1];
    expect(postCall[0]).toBe('/api/v1/workspace/api-keys');
    const postBody = JSON.parse(String(postCall[1]?.body));
    expect(postBody).toMatchObject({
      name: 'ERP Kho Hàng',
      scopes: ['sync:products', 'sync:inventory'],
    });
  });

  it('switches to Audit Log tab and filters GET /api/v1/audit-logs by actorType, action, and entityType', async () => {
    const fetchSpy = vi
      .spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(makeJsonResponse([]))
      .mockResolvedValueOnce(
        makeJsonResponse([
          {
            id: 'aud-1',
            tenantId: 'tenant-1',
            actorUserId: null,
            actorType: 'ApiSync',
            action: 'ExternalSync.Orders',
            entityType: 'SalesOrder',
            entityId: null,
            payloadBeforeJson: null,
            payloadAfterJson: '{"EntityType":"Orders","TotalReceived":2,"Inserted":2}',
            ipAddress: null,
            occurredAt: '2026-12-02T09:15:00Z',
            createdAt: '2026-12-02T09:15:00Z',
          },
        ]),
      )
      .mockResolvedValueOnce(
        makeJsonResponse([
          {
            id: 'aud-1',
            tenantId: 'tenant-1',
            actorUserId: null,
            actorType: 'ApiSync',
            action: 'ExternalSync.Orders',
            entityType: 'SalesOrder',
            entityId: null,
            payloadBeforeJson: null,
            payloadAfterJson: '{"EntityType":"Orders","TotalReceived":2,"Inserted":2}',
            ipAddress: null,
            occurredAt: '2026-12-02T09:15:00Z',
            createdAt: '2026-12-02T09:15:00Z',
          },
        ]),
      );

    const user = userEvent.setup();
    renderPage();

    await screen.findByText(/Chưa có API Sync Key nào/i);
    await user.click(screen.getByRole('tab', { name: /Nhật ký kiểm toán/i }));

    expect(await screen.findByText('ExternalSync.Orders')).toBeInTheDocument();
    expect(screen.getByText('SalesOrder')).toBeInTheDocument();

    await user.selectOptions(screen.getByLabelText(/Loại tác nhân/i), 'ApiSync');
    await user.type(screen.getByLabelText(/Hành động/i), 'ExternalSync.Orders');
    await user.type(screen.getByLabelText(/Đối tượng/i), 'SalesOrder');
    await user.click(screen.getByRole('button', { name: /Lọc nhật ký/i }));

    await waitFor(() => {
      const lastCall = fetchSpy.mock.calls[fetchSpy.mock.calls.length - 1];
      const lastUrl = String(lastCall?.[0]);
      expect(lastUrl).toContain('/api/v1/audit-logs');
      expect(lastUrl).toContain('actorType=ApiSync');
      expect(lastUrl).toContain('action=ExternalSync.Orders');
      expect(lastUrl).toContain('entityType=SalesOrder');
    });
  });

  it('displays create-key validation and API errors visibly inside the open modal and clears them on close/reopen', async () => {
    vi.spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(makeJsonResponse([]))
      .mockResolvedValueOnce(
        makeJsonResponse(
          { code: 'INVALID_API_KEY_EXPIRY', message: 'Expiration timestamp must be in the future.' },
          400,
        ),
      );

    const user = userEvent.setup();
    renderPage();

    await screen.findByText(/Chưa có API Sync Key nào/i);

    await user.click(screen.getByRole('button', { name: /Tạo API Key/i }));
    const dialog = screen.getByRole('dialog');

    // Validation error (no scopes selected) renders inside the open modal dialog
    await user.type(within(dialog).getByLabelText(/Tên khóa tích hợp/i), 'POS Error Test');
    await user.click(within(dialog).getByRole('button', { name: /Xác nhận tạo/i }));

    const validationAlert = within(dialog).getByRole('alert');
    expect(validationAlert).toHaveTextContent(/Vui lòng chọn ít nhất một phạm vi đồng bộ/i);

    // Select a scope and submit -> API 400 error renders visibly inside the open modal dialog
    await user.click(within(dialog).getByLabelText(/sync:orders/i));
    await user.click(within(dialog).getByRole('button', { name: /Xác nhận tạo/i }));

    const apiAlert = await within(dialog).findByRole('alert');
    expect(apiAlert).toHaveTextContent(/Thời điểm hết hạn phải lớn hơn thời điểm hiện tại/i);

    // Closing and reopening clears modalError
    await user.click(within(dialog).getByRole('button', { name: /Hủy/i }));
    await user.click(screen.getByRole('button', { name: /Tạo API Key/i }));

    const reopenedDialog = screen.getByRole('dialog');
    expect(within(reopenedDialog).queryByRole('alert')).not.toBeInTheDocument();
  });
});
