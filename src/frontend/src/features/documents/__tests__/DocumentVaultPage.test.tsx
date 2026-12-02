import React from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { DocumentVaultPage } from '../DocumentVaultPage';
import { UploadDocumentModal } from '../UploadDocumentModal';
import { PdfCitationDrawer } from '../../../shared/components/PdfCitationDrawer';
import type {
  ContractMetadataSuggestion,
  DocumentDto,
  RagChunkHit,
} from '../../../shared/api/types';

const mockUseAuth = vi.fn();

vi.mock('../../../app/AuthContext', () => ({
  useAuth: () => mockUseAuth(),
}));

function makeJsonResponse(payload: unknown, status = 200): Response {
  return new Response(JSON.stringify(payload), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

function renderWithQuery(ui: React.ReactElement) {
  const queryClient = new QueryClient({
    defaultOptions: {
      queries: { retry: false },
      mutations: { retry: false },
    },
  });
  return render(<QueryClientProvider client={queryClient}>{ui}</QueryClientProvider>);
}

function makeAuth(role: string) {
  return {
    isLoading: false,
    isAuthenticated: true,
    user: {
      id: 'user-1',
      email: 'tester@sme.vn',
      fullName: 'Người dùng Test',
      systemRole: 'User',
    },
    tenantId: 'tenant-1',
    role,
    workspaces: [{ tenantId: 'tenant-1', tenantName: 'SME Corp', tenantSlug: 'sme', role }],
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

const SAMPLE_DOCUMENTS: DocumentDto[] = [
  {
    id: 'doc-pending',
    versionGroupId: 'vg-1',
    versionNumber: 1,
    isLatest: true,
    title: 'Tài liệu chờ xử lý',
    fileName: 'pending.pdf',
    mimeType: 'application/pdf',
    fileSizeBytes: 102400,
    sha256Hash: 'hash1',
    docType: 'Other',
    accessLevel: 'PublicInternal',
    status: 'Pending',
    forceVisionOcr: false,
    errorMessage: null,
    pageCount: 0,
    chunkCount: 0,
    uploadedBy: 'user-1',
    createdAt: '2026-12-01T08:00:00Z',
    updatedAt: '2026-12-01T08:00:00Z',
    indexedAt: null,
  },
  {
    id: 'doc-indexing',
    versionGroupId: 'vg-2',
    versionNumber: 1,
    isLatest: true,
    title: 'Quy trình nhập kho',
    fileName: 'sop-kho.docx',
    mimeType: 'application/vnd.openxmlformats-officedocument.wordprocessingml.document',
    fileSizeBytes: 204800,
    sha256Hash: 'hash2',
    docType: 'Sop',
    accessLevel: 'Warehouse',
    status: 'Indexing',
    forceVisionOcr: false,
    errorMessage: null,
    pageCount: 4,
    chunkCount: 0,
    uploadedBy: 'user-1',
    createdAt: '2026-12-01T08:10:00Z',
    updatedAt: '2026-12-01T08:11:00Z',
    indexedAt: null,
  },
  {
    id: 'doc-ready-contract',
    versionGroupId: 'vg-3',
    versionNumber: 2,
    isLatest: true,
    title: 'Hợp đồng cung cấp thiết bị ABC',
    fileName: 'hop-dong-abc.pdf',
    mimeType: 'application/pdf',
    fileSizeBytes: 512000,
    sha256Hash: 'hash3',
    docType: 'Contract',
    accessLevel: 'Finance',
    status: 'Ready',
    forceVisionOcr: false,
    errorMessage: null,
    pageCount: 8,
    chunkCount: 24,
    uploadedBy: 'user-1',
    createdAt: '2026-12-01T09:00:00Z',
    updatedAt: '2026-12-01T09:05:00Z',
    indexedAt: '2026-12-01T09:05:00Z',
  },
  {
    id: 'doc-paused',
    versionGroupId: 'vg-4',
    versionNumber: 1,
    isLatest: true,
    title: 'Chính sách thưởng quý 4',
    fileName: 'policy-q4.pdf',
    mimeType: 'application/pdf',
    fileSizeBytes: 300000,
    sha256Hash: 'hash4',
    docType: 'Policy',
    accessLevel: 'PublicInternal',
    status: 'PausedQuota',
    forceVisionOcr: false,
    errorMessage: 'Workspace đã đạt giới hạn token tháng.',
    pageCount: 3,
    chunkCount: 0,
    uploadedBy: 'user-1',
    createdAt: '2026-12-01T09:30:00Z',
    updatedAt: '2026-12-01T09:31:00Z',
    indexedAt: null,
  },
  {
    id: 'doc-failed',
    versionGroupId: 'vg-5',
    versionNumber: 1,
    isLatest: true,
    title: 'Hóa đơn lỗi mật khẩu',
    fileName: 'invoice-locked.pdf',
    mimeType: 'application/pdf',
    fileSizeBytes: 150000,
    sha256Hash: 'hash5',
    docType: 'Invoice',
    accessLevel: 'Finance',
    status: 'Failed',
    forceVisionOcr: true,
    errorMessage: 'Tệp PDF bị mã hóa mật khẩu, không thể đọc nội dung.',
    pageCount: 0,
    chunkCount: 0,
    uploadedBy: 'user-1',
    createdAt: '2026-12-01T10:00:00Z',
    updatedAt: '2026-12-01T10:01:00Z',
    indexedAt: null,
  },
];

describe('DocumentVaultPage & Phase 2 Document UI', () => {
  beforeEach(() => {
    mockUseAuth.mockReturnValue(makeAuth('Owner'));
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('renders all 5 status badges, Vietnamese error message, Owner ACL editor, and ContractSuggestionBanner saving to ERP contracts', async () => {
    const user = userEvent.setup();
    mockUseAuth.mockReturnValue(makeAuth('Owner'));

    const suggestion: ContractMetadataSuggestion = {
      documentId: 'doc-ready-contract',
      contractNo: 'HD-2026-009',
      title: 'Hợp đồng cung cấp thiết bị ABC',
      counterpartyName: 'Công ty TNHH ABC',
      counterpartyEmail: 'contact@abc.vn',
      startDate: '2026-01-01',
      endDate: '2026-12-31',
      contractValue: 250000000,
    };

    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method ?? 'GET';

      if (url.startsWith('/api/v1/documents?') || url === '/api/v1/documents') {
        return makeJsonResponse(SAMPLE_DOCUMENTS);
      }
      if (url === '/api/v1/documents/doc-ready-contract/contract-suggestion') {
        return makeJsonResponse(suggestion);
      }
      if (url === '/api/v1/erp/contracts' && method === 'POST') {
        return makeJsonResponse(
          {
            id: 'contract-1',
            tenantId: 'tenant-1',
            contractNo: 'HD-2026-009',
            title: 'Hợp đồng cung cấp thiết bị ABC',
            counterpartyType: 'Supplier',
            counterpartyName: 'Công ty TNHH ABC',
            counterpartyEmail: 'contact@abc.vn',
            startDate: '2026-01-01',
            endDate: '2026-12-31',
            contractValue: 250000000,
            status: 'Active',
            documentId: 'doc-ready-contract',
            createdAt: '2026-12-02T10:00:00Z',
            updatedAt: '2026-12-02T10:00:00Z',
          },
          201,
        );
      }
      if (url === '/api/v1/documents/doc-pending/access-level' && method === 'PATCH') {
        return makeJsonResponse({ ...SAMPLE_DOCUMENTS[0], accessLevel: 'Finance' });
      }
      return makeJsonResponse({}, 404);
    });

    renderWithQuery(<DocumentVaultPage />);

    // All 5 document titles & status badges (scoped to each document card)
    const pendingCard = (await screen.findByText('Tài liệu chờ xử lý')).closest('article')!;
    expect(within(pendingCard).getByText('Chờ xử lý')).toBeInTheDocument();

    const indexingCard = screen.getByText('Quy trình nhập kho').closest('article')!;
    expect(within(indexingCard).getByText('Đang lập chỉ mục')).toBeInTheDocument();

    const readyCard = screen.getByText('Hợp đồng cung cấp thiết bị ABC').closest('article')!;
    expect(within(readyCard).getByText('Sẵn sàng')).toBeInTheDocument();

    const pausedCard = screen.getByText('Chính sách thưởng quý 4').closest('article')!;
    expect(within(pausedCard).getByText('Tạm dừng (Hết hạn mức)')).toBeInTheDocument();

    const failedCard = screen.getByText('Hóa đơn lỗi mật khẩu').closest('article')!;
    expect(within(failedCard).getByText('Lỗi xử lý')).toBeInTheDocument();
    expect(
      within(failedCard).getByText('Tệp PDF bị mã hóa mật khẩu, không thể đọc nội dung.'),
    ).toBeInTheDocument();

    // Owner sees ACL select control
    const aclSelect = screen.getByLabelText('Phân quyền cho Tài liệu chờ xử lý');
    expect(aclSelect).toBeInTheDocument();
    await user.selectOptions(aclSelect, 'Finance');

    await waitFor(() => {
      const patchCall = fetchMock.mock.calls.find(
        ([u, opts]) =>
          u === '/api/v1/documents/doc-pending/access-level' && opts?.method === 'PATCH',
      );
      expect(patchCall).toBeDefined();
      expect(JSON.parse(String(patchCall?.[1]?.body))).toEqual({ accessLevel: 'Finance' });
    });

    // ContractSuggestionBanner visible on Ready Contract doc
    expect(await screen.findByDisplayValue('HD-2026-009')).toBeInTheDocument();
    expect(screen.getByDisplayValue('Công ty TNHH ABC')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: /Lưu thành Hợp đồng/i }));

    await waitFor(() => {
      const postCall = fetchMock.mock.calls.find(
        ([u, opts]) => u === '/api/v1/erp/contracts' && opts?.method === 'POST',
      );
      expect(postCall).toBeDefined();
      const body = JSON.parse(String(postCall?.[1]?.body));
      expect(body).toMatchObject({
        contractNo: 'HD-2026-009',
        title: 'Hợp đồng cung cấp thiết bị ABC',
        counterpartyName: 'Công ty TNHH ABC',
        documentId: 'doc-ready-contract',
      });
    });

    expect(await screen.findByText(/Đã lưu hợp đồng/i)).toBeInTheDocument();
  });

  it('hides ACL editor and ContractSuggestionBanner for SalesStaff, and supports Hybrid RAG search opening PdfCitationDrawer', async () => {
    const user = userEvent.setup();
    mockUseAuth.mockReturnValue(makeAuth('SalesStaff'));

    const searchHits: RagChunkHit[] = [
      {
        documentId: 'doc-ready-contract',
        fileName: 'hop-dong-abc.pdf',
        title: 'Hợp đồng cung cấp thiết bị ABC',
        pageNumber: 3,
        sectionTitle: 'Điều 4: Thanh toán',
        excerpt: 'Thanh toán trong vòng 30 ngày kể từ ngày nghiệm thu.',
        rrfScore: 0.042,
        vectorScore: 0.89,
        keywordScore: 0.72,
      },
    ];

    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method ?? 'GET';

      if (url.startsWith('/api/v1/documents?') || url === '/api/v1/documents') {
        return makeJsonResponse([SAMPLE_DOCUMENTS[0], SAMPLE_DOCUMENTS[2]]);
      }
      if (url === '/api/v1/documents/search' && method === 'POST') {
        return makeJsonResponse(searchHits);
      }
      if (url === '/api/v1/documents/doc-ready-contract/download') {
        return new Response(new Blob(['%PDF-1.4'], { type: 'application/pdf' }), {
          status: 200,
          headers: { 'Content-Type': 'application/pdf' },
        });
      }
      return makeJsonResponse({}, 404);
    });

    renderWithQuery(<DocumentVaultPage />);

    expect(await screen.findByText('Hợp đồng cung cấp thiết bị ABC')).toBeInTheDocument();

    // Non-Owner must NOT see ACL editor <select>
    expect(screen.queryByLabelText(/Phân quyền cho/i)).not.toBeInTheDocument();
    // SalesStaff must NOT see ContractSuggestionBanner or trigger contract-suggestion fetch
    expect(screen.queryByRole('button', { name: /Lưu thành Hợp đồng/i })).not.toBeInTheDocument();
    expect(
      fetchMock.mock.calls.some(([u]) => String(u).includes('contract-suggestion')),
    ).toBe(false);

    // Hybrid RAG search
    const searchInput = screen.getByPlaceholderText(/Tìm kiếm ngữ nghĩa/i);
    await user.type(searchInput, 'thanh toán 30 ngày');
    await user.click(screen.getByRole('button', { name: /Tìm kiếm/i }));

    expect(
      await screen.findByText('Thanh toán trong vòng 30 ngày kể từ ngày nghiệm thu.'),
    ).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: /Xem trích dẫn/i }));

    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText(/^Trang 3$/i)).toBeInTheDocument();
    expect(within(dialog).getByText(/Điều 4: Thanh toán/i)).toBeInTheDocument();
  });

  it('shows ContractSuggestionBanner for Accountant on Ready Contract document', async () => {
    mockUseAuth.mockReturnValue(makeAuth('Accountant'));

    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const url = typeof input === 'string' ? input : input.toString();
      if (url.startsWith('/api/v1/documents?') || url === '/api/v1/documents') {
        return makeJsonResponse([SAMPLE_DOCUMENTS[2]]);
      }
      if (url === '/api/v1/documents/doc-ready-contract/contract-suggestion') {
        return makeJsonResponse({
          documentId: 'doc-ready-contract',
          contractNo: 'HD-ACC-01',
          title: 'Hợp đồng cung cấp thiết bị ABC',
          counterpartyName: 'Đối tác Kế toán',
          counterpartyEmail: null,
          startDate: '2026-02-01',
          endDate: '2026-12-31',
          contractValue: 100000000,
        } satisfies ContractMetadataSuggestion);
      }
      return makeJsonResponse({}, 404);
    });

    renderWithQuery(<DocumentVaultPage />);

    expect(await screen.findByDisplayValue('HD-ACC-01')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Lưu thành Hợp đồng/i })).toBeInTheDocument();
  });

  describe('PdfCitationDrawer', () => {
    it('renders page number, excerpt, and triggers authenticated download fetch when accessible', async () => {
      const originalCreateObjectURL = URL.createObjectURL;
      const originalRevokeObjectURL = URL.revokeObjectURL;
      Object.defineProperty(URL, 'createObjectURL', {
        writable: true,
        configurable: true,
        value: vi.fn(() => 'blob:http://localhost/pdf-preview'),
      });
      Object.defineProperty(URL, 'revokeObjectURL', {
        writable: true,
        configurable: true,
        value: vi.fn(),
      });

      const fetchMock = vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
        new Response(new Blob(['%PDF-1.4'], { type: 'application/pdf' }), {
          status: 200,
          headers: { 'Content-Type': 'application/pdf' },
        }),
      );

      try {
        render(
          <PdfCitationDrawer
            open={true}
            documentId="doc-123"
            fileName="hop-dong.pdf"
            pageNumber={5}
            sectionTitle="Điều 2: Giá trị hợp đồng"
            excerpt="Tổng giá trị hợp đồng là 500.000.000 VNĐ."
            isRedacted={false}
            onClose={vi.fn()}
          />,
        );

        expect(screen.getByText('hop-dong.pdf')).toBeInTheDocument();
        expect(screen.getByText(/^Trang 5$/i)).toBeInTheDocument();
        expect(screen.getByText('Điều 2: Giá trị hợp đồng')).toBeInTheDocument();
        expect(screen.getByText('Tổng giá trị hợp đồng là 500.000.000 VNĐ.')).toBeInTheDocument();

        await waitFor(() => {
          expect(fetchMock).toHaveBeenCalledWith(
            '/api/v1/documents/doc-123/download',
            expect.any(Object),
          );
        });

        expect(await screen.findByRole('link', { name: /Tải xuống/i })).toHaveAttribute(
          'href',
          'blob:http://localhost/pdf-preview',
        );
      } finally {
        Object.defineProperty(URL, 'createObjectURL', {
          writable: true,
          configurable: true,
          value: originalCreateObjectURL,
        });
        Object.defineProperty(URL, 'revokeObjectURL', {
          writable: true,
          configurable: true,
          value: originalRevokeObjectURL,
        });
      }
    });

    it('renders exact redaction message with zero download links and zero network calls when isRedacted is true', () => {
      const fetchMock = vi.spyOn(globalThis, 'fetch');

      render(
        <PdfCitationDrawer
          open={true}
          documentId="doc-secret"
          fileName="secret.pdf"
          pageNumber={2}
          sectionTitle="Mật"
          excerpt="Nội dung đã bị ẩn"
          downloadUrl="/api/v1/documents/doc-secret/download"
          isRedacted={true}
          onClose={vi.fn()}
        />,
      );

      expect(
        screen.getByText('[Tài liệu đã bị xóa hoặc bạn không còn quyền truy cập]'),
      ).toBeInTheDocument();
      expect(screen.queryByRole('link', { name: /Tải xuống/i })).not.toBeInTheDocument();
      expect(screen.queryByRole('button', { name: /Tải xuống/i })).not.toBeInTheDocument();
      expect(fetchMock).not.toHaveBeenCalled();
    });
  });

  describe('UploadDocumentModal', () => {
    it('rejects non-PDF/DOCX and >25MB files client-side and restricts accessLevel options for SalesStaff', async () => {
      const user = userEvent.setup({ applyAccept: false });
      mockUseAuth.mockReturnValue(makeAuth('SalesStaff'));
      const fetchMock = vi.spyOn(globalThis, 'fetch');

      render(
        <UploadDocumentModal
          isOpen={true}
          onClose={vi.fn()}
          onUploaded={vi.fn()}
        />,
      );

      // SalesStaff only gets PublicInternal and Sales
      const accessSelect = screen.getByLabelText(/Phân quyền truy cập/i) as HTMLSelectElement;
      const optionValues = Array.from(accessSelect.options).map((o) => o.value);
      expect(optionValues).toEqual(['PublicInternal', 'Sales']);

      const fileInput = screen.getByLabelText(/Chọn tệp tài liệu/i) as HTMLInputElement;

      // Reject non-PDF/DOCX
      const badExtFile = new File(['hello'], 'malware.exe', { type: 'application/octet-stream' });
      await user.upload(fileInput, badExtFile);
      expect(
        await screen.findByText(/Chỉ hỗ trợ tệp định dạng \.pdf hoặc \.docx/i),
      ).toBeInTheDocument();
      expect(fetchMock).not.toHaveBeenCalled();

      // Reject > 25MB
      const oversizedFile = new File(['x'], 'big.pdf', { type: 'application/pdf' });
      Object.defineProperty(oversizedFile, 'size', { value: 26 * 1024 * 1024 });
      await user.upload(fileInput, oversizedFile);
      expect(
        await screen.findByText(/Kích thước tệp vượt quá giới hạn tối đa 25 MB/i),
      ).toBeInTheDocument();
      expect(fetchMock).not.toHaveBeenCalled();
    });

    it('offers all 5 accessLevel options for Owner and uploads a new version to versionGroupId', async () => {
      const user = userEvent.setup();
      mockUseAuth.mockReturnValue(makeAuth('Owner'));

      const uploadedVersion: DocumentDto = {
        ...SAMPLE_DOCUMENTS[2],
        id: 'doc-v3',
        versionNumber: 3,
      };

      const fetchMock = vi
        .spyOn(globalThis, 'fetch')
        .mockResolvedValueOnce(makeJsonResponse(uploadedVersion, 201));

      const onUploaded = vi.fn();
      const onClose = vi.fn();

      render(
        <UploadDocumentModal
          isOpen={true}
          onClose={onClose}
          onUploaded={onUploaded}
          targetDocument={SAMPLE_DOCUMENTS[2]}
        />,
      );

      const accessSelect = screen.getByLabelText(/Phân quyền truy cập/i) as HTMLSelectElement;
      expect(Array.from(accessSelect.options).map((o) => o.value)).toEqual([
        'PublicInternal',
        'Sales',
        'Warehouse',
        'Finance',
        'ExecutiveConfidential',
      ]);

      const fileInput = screen.getByLabelText(/Chọn tệp tài liệu/i) as HTMLInputElement;
      const validFile = new File(['%PDF-1.4 content'], 'hop-dong-v3.pdf', {
        type: 'application/pdf',
      });
      await user.upload(fileInput, validFile);

      await user.click(screen.getByRole('button', { name: /Tải phiên bản mới/i }));

      await waitFor(() => {
        expect(fetchMock).toHaveBeenCalledWith(
          '/api/v1/documents/vg-3/versions',
          expect.objectContaining({ method: 'POST' }),
        );
      });
      expect(onUploaded).toHaveBeenCalledWith(uploadedVersion);
      expect(onClose).toHaveBeenCalled();
    });
  });

  it('triggers soft-delete via DELETE /api/v1/documents/{id}', async () => {
    const user = userEvent.setup();
    mockUseAuth.mockReturnValue(makeAuth('Owner'));

    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      const url = typeof input === 'string' ? input : input.toString();
      const method = init?.method ?? 'GET';
      if (url.startsWith('/api/v1/documents?') || url === '/api/v1/documents') {
        return makeJsonResponse([SAMPLE_DOCUMENTS[0]]);
      }
      if (url === '/api/v1/documents/doc-pending' && method === 'DELETE') {
        return new Response(null, { status: 204 });
      }
      return makeJsonResponse({}, 404);
    });

    renderWithQuery(<DocumentVaultPage />);
    expect(await screen.findByText('Tài liệu chờ xử lý')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: /^Xóa$/i }));

    await waitFor(() => {
      expect(fetchMock).toHaveBeenCalledWith(
        '/api/v1/documents/doc-pending',
        expect.objectContaining({ method: 'DELETE' }),
      );
    });
  });
});
