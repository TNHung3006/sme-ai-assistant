import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { setAccessToken } from '../../../shared/api/apiClient';
import type { AnomalyDto } from '../../../shared/api/types';
import { DashboardPage } from '../../dashboard/DashboardPage';
import { AlertsPage } from '../../alerts/AlertsPage';
import { ApprovalsInboxPage } from '../ApprovalsInboxPage';

const mockUseAuth = vi.fn();

vi.mock('../../../app/AuthContext', () => ({
  useAuth: () => mockUseAuth(),
}));

function makeAuth(role = 'Owner') {
  return {
    isLoading: false,
    isAuthenticated: true,
    user: {
      id: 'user-1',
      email: 'user@sme.vn',
      fullName: 'Nguyễn Văn Quản Lý',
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
    canImport: () => ['Owner', 'Accountant', 'WarehouseManager'].includes(role),
    allowedImportEntityTypes: () => [],
  };
}

function makeJsonResponse(payload: unknown, status = 200): Response {
  return new Response(JSON.stringify(payload), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

function renderWithRouter(initialEntry: string) {
  const queryClient = new QueryClient({
    defaultOptions: {
      queries: { retry: false },
      mutations: { retry: false },
    },
  });

  return render(
    <QueryClientProvider client={queryClient}>
      <MemoryRouter initialEntries={[initialEntry]}>
        <Routes>
          <Route path="/" element={<DashboardPage />} />
          <Route path="/dashboard" element={<DashboardPage />} />
          <Route path="/alerts" element={<AlertsPage />} />
          <Route path="/approvals" element={<ApprovalsInboxPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('Phase 4 UI — DashboardPage, AlertsPage & ApprovalsInboxPage', () => {
  beforeEach(() => {
    setAccessToken('valid-token');
  });

  afterEach(() => {
    vi.restoreAllMocks();
    setAccessToken(null);
  });

  it('DashboardPage renders role-aware KPIs for Owner and hides financial KPIs for WarehouseManager', async () => {
    mockUseAuth.mockReturnValue(makeAuth('Owner'));

    const ownerSummary = {
      tenantId: 'tenant-1',
      role: 'Owner',
      currencyCode: 'VND',
      revenue30d: 150000000,
      ordersCount30d: 24,
      lowStockCount: 3,
      deadStockCount: 2,
      overdueInvoicesCount: 4,
      overdueAmount: 45000000,
      expiringContractsCount: 1,
      openAnomaliesCount: 2,
      pendingApprovalsCount: 5,
      topAnomalies: [
        {
          id: 'anom-1',
          ruleCode: 'INVOICE_OVERDUE',
          severity: 'Critical',
          title: 'Hóa đơn INV-001 quá hạn 18 ngày',
          description: 'Khách hàng A quá hạn thanh toán 15,000,000 VND.',
          status: 'Open',
          detectedAt: '2026-12-02T03:00:00Z',
          suggestedActionType: 'SendDebtReminderEmail',
        },
      ],
    };

    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(makeJsonResponse(ownerSummary));
    const { unmount } = renderWithRouter('/dashboard');

    expect(await screen.findByText('Hóa đơn INV-001 quá hạn 18 ngày')).toBeInTheDocument();
    expect(screen.getByText('Doanh thu 30 ngày')).toBeInTheDocument();
    expect(screen.getByText('Hóa đơn quá hạn')).toBeInTheDocument();
    expect(screen.getByText('Tồn kho thấp')).toBeInTheDocument();
    expect(screen.getByText('5')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: /Mở hàng đợi phê duyệt/i })).toHaveAttribute('href', '/approvals');

    unmount();

    // Now test WarehouseManager: financial KPIs are null -> hidden
    mockUseAuth.mockReturnValue(makeAuth('WarehouseManager'));
    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      makeJsonResponse({
        tenantId: 'tenant-1',
        role: 'WarehouseManager',
        currencyCode: 'VND',
        revenue30d: null,
        ordersCount30d: null,
        lowStockCount: 4,
        deadStockCount: 1,
        overdueInvoicesCount: null,
        overdueAmount: null,
        expiringContractsCount: null,
        openAnomaliesCount: 1,
        pendingApprovalsCount: 2,
        topAnomalies: [],
      }),
    );

    renderWithRouter('/');
    expect(await screen.findByText('Tồn kho thấp')).toBeInTheDocument();
    expect(screen.getByText('Tồn chậm 60 ngày')).toBeInTheDocument();
    expect(screen.queryByText('Doanh thu 30 ngày')).not.toBeInTheDocument();
    expect(screen.queryByText('Hóa đơn quá hạn')).not.toBeInTheDocument();
  });

  it('AlertsPage supports snooze 7 days, acknowledge, Owner rule threshold editing, and hides Owner controls for Accountant', async () => {
    mockUseAuth.mockReturnValue(makeAuth('Owner'));
    const user = userEvent.setup();

    let anomalies: AnomalyDto[] = [
      {
        id: 'anom-1',
        tenantId: 'tenant-1',
        ruleCode: 'INVOICE_OVERDUE',
        dedupKey: 'INVOICE_OVERDUE:inv-1:2026-W49',
        severity: 'Critical',
        title: 'Hóa đơn INV-888 quá hạn 16 ngày',
        description: 'Công nợ 30,000,000 VND quá hạn.',
        status: 'Open',
        snoozedUntil: null,
        detectedAt: '2026-12-02T03:00:00Z',
        acknowledgedAt: null,
        acknowledgedByUserId: null,
        resolvedAt: null,
        resolvedByUserId: null,
        visibleRoles: ['Owner', 'Accountant'],
        suggestedActionType: 'SendDebtReminderEmail',
        suggestedProposalId: 'prop-99',
        entityType: 'Invoice',
        entityId: 'inv-1',
        metadataJson: '{}',
        createdAt: '2026-12-02T03:00:00Z',
        updatedAt: '2026-12-02T03:00:00Z',
      },
    ];

    const rules = [
      {
        id: 'rule-1',
        tenantId: 'tenant-1',
        ruleType: 'DEAD_STOCK',
        displayName: 'Hàng tồn kho chậm luân chuyển',
        description: 'Cảnh báo sau N ngày không phát sinh đơn bán.',
        isEnabled: true,
        thresholdValue: 60,
        thresholdUnit: 'ngày',
        configJson: '{"lookbackDays":60}',
        visibleRoles: ['Owner', 'WarehouseManager'],
        updatedAt: '2026-12-02T03:00:00Z',
      },
    ];

    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      const url = typeof input === 'string' ? input : input instanceof Request ? input.url : String(input);
      const method = (init?.method ?? 'GET').toUpperCase();

      if (url.includes('/api/v1/anomalies/rules/DEAD_STOCK') && method === 'PUT') {
        const body = JSON.parse(String(init?.body ?? '{}'));
        rules[0] = { ...rules[0], thresholdValue: body.thresholdValue, isEnabled: body.isEnabled };
        return makeJsonResponse(rules[0]);
      }
      if (url.includes('/api/v1/anomalies/rules') && method === 'GET') {
        return makeJsonResponse(rules);
      }
      if (url.includes('/api/v1/anomalies/anom-1/snooze') && method === 'POST') {
        anomalies = [{ ...anomalies[0], status: 'Snoozed', snoozedUntil: '2026-12-09T03:00:00Z' }];
        return makeJsonResponse(anomalies[0]);
      }
      if (url.includes('/api/v1/anomalies/anom-1/acknowledge') && method === 'POST') {
        anomalies = [{ ...anomalies[0], status: 'Acknowledged' }];
        return makeJsonResponse(anomalies[0]);
      }
      if (url.includes('/api/v1/anomalies/run-now') && method === 'POST') {
        return makeJsonResponse({ tenantId: 'tenant-1', scannersExecuted: 5, anomaliesCreated: 0, proposalsDrafted: 0, skippedDuplicates: 1 });
      }
      if (url.includes('/api/v1/anomalies') && method === 'GET') {
        return makeJsonResponse(anomalies);
      }
      return makeJsonResponse({}, 404);
    });

    const { unmount } = renderWithRouter('/alerts');

    expect(await screen.findByText('Hóa đơn INV-888 quá hạn 16 ngày')).toBeInTheDocument();
    expect(screen.getAllByText('Nghiêm trọng').length).toBeGreaterThanOrEqual(2);
    expect(screen.getByRole('button', { name: /Quét ngay/i })).toBeInTheDocument();

    // Snooze 7 days
    await user.click(screen.getByRole('button', { name: /Hoãn 7 ngày/i }));
    await waitFor(() => {
      expect(fetchSpy).toHaveBeenCalledWith(
        expect.stringContaining('/api/v1/anomalies/anom-1/snooze'),
        expect.objectContaining({ method: 'POST' }),
      );
    });

    // Update threshold on DEAD_STOCK rule
    const thresholdInput = screen.getByLabelText(/Ngưỡng cảnh báo Hàng tồn kho chậm luân chuyển/i);
    await user.clear(thresholdInput);
    await user.type(thresholdInput, '90');
    await user.click(screen.getByRole('button', { name: /Lưu quy tắc/i }));

    await waitFor(() => {
      expect(fetchSpy).toHaveBeenCalledWith(
        expect.stringContaining('/api/v1/anomalies/rules/DEAD_STOCK'),
        expect.objectContaining({ method: 'PUT' }),
      );
    });

    unmount();

    // Accountant must NOT see "Quét ngay" or rule threshold editor
    mockUseAuth.mockReturnValue(makeAuth('Accountant'));
    renderWithRouter('/alerts');
    expect(await screen.findByText('Hóa đơn INV-888 quá hạn 16 ngày')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Quét ngay/i })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Lưu quy tắc/i })).not.toBeInTheDocument();
  });

  it('ApprovalsInboxPage hides cost fields for WarehouseManager when editing/approving PR and supports AI polish-draft with 429 quota handling for Accountant', async () => {
    const user = userEvent.setup();

    // 1. WarehouseManager viewing & editing a CreatePurchaseRequest proposal (no cost fields!)
    mockUseAuth.mockReturnValue(makeAuth('WarehouseManager'));
    const prProposal = {
      id: 'prop-pr-1',
      tenantId: 'tenant-1',
      actionType: 'CreatePurchaseRequest',
      title: 'Đề xuất mua bổ sung SKU-LOW-1',
      summary: 'Tồn kho xuống thấp, cần nhập bổ sung.',
      payloadJson: JSON.stringify({
        warehouseId: 'wh-1',
        supplierId: 'sup-1',
        reason: 'Tồn kho thấp',
        items: [{ productId: 'prod-1', sku: 'SKU-LOW-1', productName: 'Thép cuộn', qtyRequested: 20 }],
      }),
      source: 'AnomalyScanner',
      sourceReferenceId: 'anom-2',
      status: 'PendingApproval',
      requiredApproverRole: 'Owner,WarehouseManager',
      isEscalated: false,
      expiresAt: '2026-12-09T03:00:00Z',
      requestedByUserId: null,
      approvedByUserId: null,
      approvedAt: null,
      rejectedByUserId: null,
      rejectedAt: null,
      rejectionReason: null,
      executedAt: null,
      executionResultJson: null,
      failureReason: null,
      retryCount: 0,
      createdAt: '2026-12-02T03:00:00Z',
      updatedAt: '2026-12-02T03:00:00Z',
    };

    let lastApproveBody: string | null = null;
    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      const url = typeof input === 'string' ? input : input instanceof Request ? input.url : String(input);
      const method = (init?.method ?? 'GET').toUpperCase();

      if (url.includes('/api/v1/approvals/prop-pr-1/approve') && method === 'POST') {
        lastApproveBody = String(init?.body ?? '{}');
        return makeJsonResponse({ ...prProposal, status: 'Approved' });
      }
      if (url.includes('/api/v1/approvals') && method === 'GET') {
        return makeJsonResponse([prProposal]);
      }
      return makeJsonResponse({}, 404);
    });

    const { unmount } = renderWithRouter('/approvals?highlight=prop-pr-1');
    expect(await screen.findByText('Đề xuất mua bổ sung SKU-LOW-1')).toBeInTheDocument();
    expect(screen.queryByText(/Đơn giá vốn/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/unitCost/i)).not.toBeInTheDocument();

    const qtyInput = screen.getByLabelText(/Số lượng yêu cầu SKU-LOW-1/i);
    await user.clear(qtyInput);
    await user.type(qtyInput, '35');
    await user.click(screen.getByRole('button', { name: /Phê duyệt & Thực thi/i }));

    await waitFor(() => expect(lastApproveBody).not.toBeNull());
    const parsedApprove = JSON.parse(lastApproveBody!);
    expect(parsedApprove.editedPayload.items[0].qtyRequested).toBe(35);
    expect(parsedApprove.editedPayload.items[0].unitCost).toBeUndefined();
    expect(parsedApprove.editedPayload.estimatedAmount).toBeUndefined();

    unmount();

    // 2. Accountant viewing SendDebtReminderEmail + clicking "Nhờ AI viết lại câu chữ" (success then 429 QUOTA_EXHAUSTED)
    mockUseAuth.mockReturnValue(makeAuth('Accountant'));
    const debtProposal = {
      id: 'prop-debt-1',
      tenantId: 'tenant-1',
      actionType: 'SendDebtReminderEmail',
      title: 'Nhắc nợ hóa đơn INV-888',
      summary: 'Quá hạn 10 ngày',
      payloadJson: JSON.stringify({
        invoiceId: 'inv-1',
        customerId: 'cust-1',
        toEmail: 'ketoan@khach.vn',
        subject: 'Nhắc thanh toán INV-888',
        body: 'Hóa đơn INV-888 đã quá hạn.',
      }),
      source: 'AnomalyScanner',
      sourceReferenceId: 'anom-1',
      status: 'PendingApproval',
      requiredApproverRole: 'Owner,Accountant',
      isEscalated: false,
      expiresAt: '2026-12-09T03:00:00Z',
      requestedByUserId: null,
      approvedByUserId: null,
      approvedAt: null,
      rejectedByUserId: null,
      rejectedAt: null,
      rejectionReason: null,
      executedAt: null,
      executionResultJson: null,
      failureReason: null,
      retryCount: 0,
      createdAt: '2026-12-02T03:00:00Z',
      updatedAt: '2026-12-02T03:00:00Z',
    };

    let polishCalls = 0;
    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      const url = typeof input === 'string' ? input : input instanceof Request ? input.url : String(input);
      const method = (init?.method ?? 'GET').toUpperCase();

      if (url.includes('/api/v1/approvals/prop-debt-1/polish-draft') && method === 'POST') {
        polishCalls += 1;
        if (polishCalls === 1) {
          return makeJsonResponse({
            proposalId: 'prop-debt-1',
            subject: '[Minh Phát] Thư nhắc thanh toán hóa đơn INV-888',
            body: 'Kính gửi Quý khách, kính mong Quý khách sắp xếp thanh toán hóa đơn INV-888.',
            modelName: 'gpt-4o-mini',
            usedFallback: false,
          });
        }

        return makeJsonResponse(
          {
            code: 'QUOTA_EXHAUSTED',
            message: 'Hạn mức token AI tháng này đã hết. Bạn vẫn có thể chỉnh sửa thủ công và phê duyệt bình thường.',
          },
          429,
        );
      }

      if (url.includes('/api/v1/approvals') && method === 'GET') {
        return makeJsonResponse([debtProposal]);
      }
      return makeJsonResponse({}, 404);
    });

    renderWithRouter('/approvals?highlight=prop-debt-1');
    expect(await screen.findByText('Nhắc nợ hóa đơn INV-888')).toBeInTheDocument();

    const polishBtn = screen.getByRole('button', { name: /Nhờ AI viết lại câu chữ/i });
    await user.click(polishBtn);

    expect(await screen.findByDisplayValue('[Minh Phát] Thư nhắc thanh toán hóa đơn INV-888')).toBeInTheDocument();
    // Proposal is NOT auto-approved -> Approve button still present & enabled
    expect(screen.getByRole('button', { name: /Phê duyệt & Thực thi/i })).toBeEnabled();

    // Second click triggers 429 QUOTA_EXHAUSTED -> clear Vietnamese message, manual approve still enabled
    await user.click(polishBtn);
    const alert = await screen.findByRole('alert');
    expect(within(alert).getByText(/Hạn mức token AI tháng này đã hết/i)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Phê duyệt & Thực thi/i })).toBeEnabled();
  });
});
