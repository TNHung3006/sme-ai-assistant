import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, render, renderHook, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import * as echarts from 'echarts';
import { DynamicChartCard } from '../../../shared/components/DynamicChartCard';
import { useCopilotStream } from '../../../shared/hooks/useCopilotStream';
import { setAccessToken } from '../../../shared/api/apiClient';
import { CopilotPage } from '../CopilotPage';
import type {
  ChartSpecPayload,
  ChatMessageDto,
  ChatSessionDto,
  CitationDto,
  ProposalPayload,
  TableAndSqlPayload,
} from '../../../shared/api/types';

const mockUseAuth = vi.fn();

vi.mock('../../../app/AuthContext', () => ({
  useAuth: () => mockUseAuth(),
}));

const mockChartInstance = {
  setOption: vi.fn(),
  resize: vi.fn(),
  dispose: vi.fn(),
};

vi.mock('echarts', () => ({
  init: vi.fn(() => mockChartInstance),
}));

function makeAuth(role = 'Owner') {
  return {
    isLoading: false,
    isAuthenticated: true,
    user: {
      id: 'user-1',
      email: 'owner@sme.vn',
      fullName: 'Nguyễn Văn Chủ',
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

function makeChunkedSseResponse(chunks: string[], status = 200): Response {
  const encoder = new TextEncoder();
  const stream = new ReadableStream<Uint8Array>({
    start(controller) {
      for (const chunk of chunks) {
        controller.enqueue(encoder.encode(chunk));
      }
      controller.close();
    },
  });

  return new Response(stream, {
    status,
    headers: { 'Content-Type': 'text/event-stream; charset=utf-8' },
  });
}

function renderCopilot(initialRoute = '/assistant') {
  const queryClient = new QueryClient({
    defaultOptions: {
      queries: { retry: false },
      mutations: { retry: false },
    },
  });

  return render(
    <QueryClientProvider client={queryClient}>
      <MemoryRouter initialEntries={[initialRoute]}>
        <Routes>
          <Route path="/assistant" element={<CopilotPage />} />
          <Route path="/copilot" element={<CopilotPage />} />
          <Route path="/approvals" element={<div>Trang Phê Duyệt</div>} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('Phase 3 Copilot UI — useCopilotStream, DynamicChartCard & CopilotPage', () => {
  beforeEach(() => {
    mockUseAuth.mockReturnValue(makeAuth('Owner'));
    setAccessToken('valid-token');
    mockChartInstance.setOption.mockClear();
    mockChartInstance.resize.mockClear();
    mockChartInstance.dispose.mockClear();
    vi.mocked(echarts.init).mockClear();
  });

  afterEach(() => {
    vi.restoreAllMocks();
    setAccessToken(null);
  });

  describe('useCopilotStream', () => {
    it('parses chunked SSE events across arbitrary boundaries (status, citations, table_and_sql, chart, proposal, token, done)', async () => {
      const citations: CitationDto[] = [
        {
          documentId: 'doc-1',
          fileName: 'hop-dong-ncc.pdf',
          pageNumber: 4,
          sectionTitle: 'Điều 3: Thanh toán',
          excerpt: 'Thanh toán trong 30 ngày.',
          downloadUrl: '/api/v1/documents/doc-1/download',
          isRedacted: false,
        },
      ];
      const tableAndSql: TableAndSqlPayload = {
        sql: 'SELECT month, revenue FROM vw_sales_daily',
        columns: ['month', 'revenue'],
        rows: [{ month: '2026-11', revenue: 120000000 }],
        rowCount: 1,
        wasTruncated: false,
        latencyMs: 42,
      };
      const chart: ChartSpecPayload = {
        chartType: 'bar',
        title: 'Doanh thu theo tháng',
        xAxis: ['2026-11'],
        series: [{ name: 'Doanh thu', data: [120000000] }],
        unitFormat: 'VND',
      };
      const proposal: ProposalPayload = {
        proposalId: 'prop-99',
        actionType: 'CreatePurchaseRequest',
        title: 'Đề xuất nhập thêm hàng',
        summary: 'Tồn kho dưới mức tối thiểu',
        status: 'PendingApproval',
      };

      // Deliberately split JSON frames across chunks mid-line
      const rawEvents = [
        `event: status\ndata: ${JSON.stringify({ message: 'Đang truy vấn số liệu nghiệp vụ...' })}\n\n`,
        `event: citations\ndata: ${JSON.stringify({ citations })}\n\n`,
        `event: table_and_sql\ndata: ${JSON.stringify(tableAndSql)}\n\n`,
        `event: chart\ndata: ${JSON.stringify(chart)}\n\n`,
        `event: proposal\ndata: ${JSON.stringify(proposal)}\n\n`,
        `event: token\ndata: ${JSON.stringify({ text: 'Doanh thu đạt ' })}\n\n`,
        `event: token\ndata: ${JSON.stringify({ text: '120 triệu [1].' })}\n\n`,
        `event: done\ndata: ${JSON.stringify({ sessionId: 'sess-1', messageId: 'msg-1' })}\n\n`,
      ].join('');

      const splitPoint1 = Math.floor(rawEvents.length * 0.27);
      const splitPoint2 = Math.floor(rawEvents.length * 0.63);
      const chunks = [
        rawEvents.slice(0, splitPoint1),
        rawEvents.slice(splitPoint1, splitPoint2),
        rawEvents.slice(splitPoint2),
      ];

      vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(makeChunkedSseResponse(chunks));

      const onStatus = vi.fn();
      const onToken = vi.fn();
      const onCitations = vi.fn();
      const onTableAndSql = vi.fn();
      const onChart = vi.fn();
      const onProposal = vi.fn();
      const onDone = vi.fn();
      const onError = vi.fn();

      const { result } = renderHook(() => useCopilotStream());

      await act(async () => {
        await result.current.startStream(
          { sessionId: 'sess-1', message: 'Báo cáo doanh thu' },
          { onStatus, onToken, onCitations, onTableAndSql, onChart, onProposal, onDone, onError },
        );
      });

      expect(onStatus).toHaveBeenCalledWith({ message: 'Đang truy vấn số liệu nghiệp vụ...' });
      expect(onCitations).toHaveBeenCalledWith({ citations });
      expect(onTableAndSql).toHaveBeenCalledWith(tableAndSql);
      expect(onChart).toHaveBeenCalledWith(chart);
      expect(onProposal).toHaveBeenCalledWith(proposal);
      expect(onToken).toHaveBeenNthCalledWith(1, { text: 'Doanh thu đạt ' });
      expect(onToken).toHaveBeenNthCalledWith(2, { text: '120 triệu [1].' });
      expect(onDone).toHaveBeenCalledWith({ sessionId: 'sess-1', messageId: 'msg-1' });
      expect(onError).not.toHaveBeenCalled();
      expect(result.current.isStreaming).toBe(false);
    });

    it('handles SSE error events gracefully and retries 401 token refresh before stream starts', async () => {
      const fetchMock = vi
        .spyOn(globalThis, 'fetch')
        .mockResolvedValueOnce(new Response(null, { status: 401 }))
        .mockResolvedValueOnce(
          makeJsonResponse({
            accessToken: 'refreshed-token',
            expiresAt: '2026-12-03T00:00:00Z',
            user: { id: 'user-1', email: 'owner@sme.vn', fullName: 'Owner', systemRole: 'User' },
            tenantId: 'tenant-1',
            role: 'Owner',
            workspaces: [],
          }),
        )
        .mockResolvedValueOnce(
          makeChunkedSseResponse([
            `event: error\ndata: ${JSON.stringify({ code: 'QUOTA_EXCEEDED', message: 'Doanh nghiệp đã sử dụng hết hạn mức token AI hàng tháng.' })}\n\n`,
          ]),
        );

      const onError = vi.fn();
      const { result } = renderHook(() => useCopilotStream());

      await act(async () => {
        await result.current.startStream(
          { sessionId: 'sess-1', message: 'Xin chào' },
          { onError },
        );
      });

      expect(fetchMock).toHaveBeenCalledTimes(3);
      expect(onError).toHaveBeenCalledWith({
        code: 'QUOTA_EXCEEDED',
        message: 'Doanh nghiệp đã sử dụng hết hạn mức token AI hàng tháng.',
      });
      expect(result.current.error).toBe('Doanh nghiệp đã sử dụng hết hạn mức token AI hàng tháng.');
    });
  });

  describe('DynamicChartCard', () => {
    it('renders KPI cards when chartType is kpi without initializing ECharts', () => {
      const kpiSpec: ChartSpecPayload = {
        chartType: 'kpi',
        title: 'Chỉ số vận hành tháng 12',
        xAxis: ['Doanh thu thuần', 'Đơn hàng hoàn tất'],
        series: [{ name: 'Tổng hợp', data: [450000000, 128] }],
        unitFormat: 'VND',
      };

      render(<DynamicChartCard spec={kpiSpec} />);

      expect(screen.getByText('Chỉ số vận hành tháng 12')).toBeInTheDocument();
      expect(screen.getByText('Doanh thu thuần')).toBeInTheDocument();
      expect(screen.getByText('Đơn hàng hoàn tất')).toBeInTheDocument();
      expect(screen.getByText(/450\.000\.000/)).toBeInTheDocument();
      expect(echarts.init).not.toHaveBeenCalled();
    });

    it.each(['line', 'bar', 'stacked_bar', 'pie', 'area'] as const)(
      'initializes ECharts for chartType=%s and disposes on unmount',
      (chartType) => {
        const spec: ChartSpecPayload = {
          chartType,
          title: `Biểu đồ ${chartType}`,
          xAxis: ['T10', 'T11', 'T12'],
          series: [
            { name: 'Doanh thu', data: [100, 200, 300] },
            ...(chartType === 'stacked_bar' ? [{ name: 'Chi phí', data: [60, 110, 150] }] : []),
          ],
          unitFormat: 'VND',
        };

        const { unmount } = render(<DynamicChartCard spec={spec} />);

        expect(screen.getByText(`Biểu đồ ${chartType}`)).toBeInTheDocument();
        expect(echarts.init).toHaveBeenCalledTimes(1);
        expect(mockChartInstance.setOption).toHaveBeenCalledTimes(1);

        const optionArg = mockChartInstance.setOption.mock.calls[0][0] as Record<string, unknown>;
        if (chartType === 'stacked_bar') {
          const seriesArr = optionArg.series as Array<Record<string, unknown>>;
          expect(seriesArr[0].stack).toBe('total');
        }
        if (chartType === 'pie') {
          const seriesArr = optionArg.series as Array<Record<string, unknown>>;
          expect(seriesArr[0].type).toBe('pie');
        }

        unmount();
        expect(mockChartInstance.dispose).toHaveBeenCalledTimes(1);
      },
    );

    it('renders graceful Vietnamese fallback for invalid or malformed chart specs without crashing', () => {
      const malformedSpec = {
        chartType: 'radar_unsupported',
        title: 'Biểu đồ lỗi',
        xAxis: ['T1', 'T2'],
        series: [{ name: 'S1', data: [10] }], // mismatched length
      } as unknown as ChartSpecPayload;

      render(<DynamicChartCard spec={malformedSpec} />);

      expect(screen.getByText(/Không thể hiển thị biểu đồ/i)).toBeInTheDocument();
      expect(echarts.init).not.toHaveBeenCalled();
    });
  });

  describe('CopilotPage End-to-End Flow', () => {
    it('streams a reply with inline chart, SQL verification panel, proposal card, and opens PdfCitationDrawer (including redacted state)', async () => {
      const user = userEvent.setup();

      const sessions: ChatSessionDto[] = [
        {
          id: 'session-1',
          title: 'Phân tích doanh thu & hợp đồng Q4',
          lastMessageAt: '2026-12-02T10:00:00Z',
          createdAt: '2026-12-02T09:00:00Z',
        },
      ];

      const existingHistory: ChatMessageDto[] = [
        {
          id: 'msg-hist-1',
          sessionId: 'session-1',
          role: 'assistant',
          content: 'Tài liệu cũ đã bị thu hồi quyền [1].',
          citations: [
            {
              documentId: 'doc-secret',
              fileName: 'luong-giam-doc.pdf',
              pageNumber: 2,
              sectionTitle: 'Bảng lương',
              excerpt: '[Tài liệu đã bị xóa hoặc bạn không còn quyền truy cập]',
              downloadUrl: null,
              isRedacted: true,
            },
          ],
          tableAndSql: null,
          chartSpec: null,
          proposal: null,
          toolCallsCount: 1,
          createdAt: '2026-12-02T09:05:00Z',
        },
      ];

      const liveCitations: CitationDto[] = [
        {
          documentId: 'doc-contract-1',
          fileName: 'hop-dong-ncc-abc.pdf',
          pageNumber: 7,
          sectionTitle: 'Điều 5: Chiết khấu doanh số',
          excerpt: 'Nhà cung cấp ABC chiết khấu 5% khi đạt doanh số trên 500 triệu/quý.',
          downloadUrl: '/api/v1/documents/doc-contract-1/download',
          isRedacted: false,
        },
      ];

      const liveSql: TableAndSqlPayload = {
        sql: 'SELECT sku, total_revenue FROM vw_sales_daily ORDER BY total_revenue DESC LIMIT 200',
        columns: ['sku', 'total_revenue'],
        rows: [
          { sku: 'SP-001', total_revenue: 320000000 },
          { sku: 'SP-002', total_revenue: 210000000 },
        ],
        rowCount: 200,
        wasTruncated: true,
        latencyMs: 85,
      };

      const liveChart: ChartSpecPayload = {
        chartType: 'bar',
        title: 'Top sản phẩm doanh thu cao',
        xAxis: ['SP-001', 'SP-002'],
        series: [{ name: 'Doanh thu', data: [320000000, 210000000] }],
        unitFormat: 'VND',
      };

      const liveProposal: ProposalPayload = {
        proposalId: 'prop-777',
        actionType: 'CreatePurchaseRequest',
        title: 'Đề xuất nhập bổ sung SP-001',
        summary: 'Tồn kho SP-001 chỉ còn đủ bán 3 ngày.',
        status: 'PendingApproval',
      };

      const sseBody = [
        `event: status\ndata: ${JSON.stringify({ message: 'Đang tra cứu tài liệu nội bộ...' })}\n\n`,
        `event: citations\ndata: ${JSON.stringify({ citations: liveCitations })}\n\n`,
        `event: table_and_sql\ndata: ${JSON.stringify(liveSql)}\n\n`,
        `event: chart\ndata: ${JSON.stringify(liveChart)}\n\n`,
        `event: proposal\ndata: ${JSON.stringify(liveProposal)}\n\n`,
        `event: token\ndata: ${JSON.stringify({ text: 'Doanh thu SP-001 đạt 320 triệu theo hợp đồng [1].' })}\n\n`,
        `event: done\ndata: ${JSON.stringify({ sessionId: 'session-1', messageId: 'msg-live-2' })}\n\n`,
      ];

      const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
        const url = typeof input === 'string' ? input : input.toString();
        const method = init?.method ?? 'GET';

        if (url === '/api/v1/copilot/sessions' && method === 'GET') {
          return makeJsonResponse(sessions);
        }
        if (url === '/api/v1/copilot/sessions/session-1/messages' && method === 'GET') {
          return makeJsonResponse(existingHistory);
        }
        if (url === '/api/v1/copilot/sessions/session-1/messages/stream' && method === 'POST') {
          return makeChunkedSseResponse(sseBody);
        }
        if (url === '/api/v1/documents/doc-contract-1/download') {
          return new Response(new Blob(['%PDF-1.4'], { type: 'application/pdf' }), {
            status: 200,
            headers: { 'Content-Type': 'application/pdf' },
          });
        }
        return makeJsonResponse({}, 404);
      });

      renderCopilot();

      // Wait for session history and historical redacted message
      expect(await screen.findByText('Phân tích doanh thu & hợp đồng Q4')).toBeInTheDocument();
      expect(await screen.findByText(/Tài liệu cũ đã bị thu hồi quyền/i)).toBeInTheDocument();

      // Click redacted citation in historical message -> opens drawer in redacted state with ZERO download fetch
      const historyBadge = screen.getByRole('button', { name: /\[1\]/ });
      await user.click(historyBadge);

      const redactedDialog = await screen.findByRole('dialog');
      expect(within(redactedDialog).getByText('luong-giam-doc.pdf')).toBeInTheDocument();
      expect(
        within(redactedDialog).getByText('[Tài liệu đã bị xóa hoặc bạn không còn quyền truy cập]'),
      ).toBeInTheDocument();
      expect(
        fetchMock.mock.calls.some(([u]) => String(u).includes('/api/v1/documents/doc-secret/download')),
      ).toBe(false);

      await user.click(within(redactedDialog).getByLabelText('Đóng khung xem trích dẫn'));

      // Send a new streaming prompt
      const promptInput = screen.getByPlaceholderText(/Đặt câu hỏi cho Trợ lý AI/i);
      await user.type(promptInput, 'Phân tích doanh thu và chiết khấu hợp đồng ABC');
      await user.click(screen.getByRole('button', { name: /Gửi/i }));

      // Verify streamed text, inline chart, and proposal card appear
      expect(
        await screen.findByText(/Doanh thu SP-001 đạt 320 triệu theo hợp đồng/i),
      ).toBeInTheDocument();
      expect(screen.getByText('Top sản phẩm doanh thu cao')).toBeInTheDocument();
      expect(screen.getByText('Đề xuất nhập bổ sung SP-001')).toBeInTheDocument();

      // Right panel: "Nguồn & Kiểm chứng" -> Tài liệu tab shows live citation
      const rightPanel = screen.getByTestId('verification-panel');
      expect(within(rightPanel).getByText('hop-dong-ncc-abc.pdf')).toBeInTheDocument();
      expect(within(rightPanel).getByText(/Trang 7/i)).toBeInTheDocument();

      // Switch to SQL tab in right panel and verify SQL, latency, rowCount, truncated badge, and table rows
      await user.click(within(rightPanel).getByRole('tab', { name: /^SQL$/i }));
      expect(
        within(rightPanel).getByText(/SELECT sku, total_revenue FROM vw_sales_daily/i),
      ).toBeInTheDocument();
      expect(within(rightPanel).getByText(/85\s*ms/i)).toBeInTheDocument();
      expect(within(rightPanel).getByText(/^200\s*dòng$/i)).toBeInTheDocument();
      expect(within(rightPanel).getByText(/đã cắt bớt/i)).toBeInTheDocument();
      expect(within(rightPanel).getByText('SP-001')).toBeInTheDocument();

      // Switch back to Tài liệu tab and click citation to open PdfCitationDrawer at page 7
      await user.click(within(rightPanel).getByRole('tab', { name: /Tài liệu/i }));
      await user.click(within(rightPanel).getByRole('button', { name: /hop-dong-ncc-abc\.pdf/i }));

      const pdfDialog = await screen.findByRole('dialog');
      expect(within(pdfDialog).getByText('hop-dong-ncc-abc.pdf')).toBeInTheDocument();
      expect(within(pdfDialog).getByText(/^Trang 7$/i)).toBeInTheDocument();
      expect(within(pdfDialog).getByText('Điều 5: Chiết khấu doanh số')).toBeInTheDocument();

      await user.click(within(pdfDialog).getByLabelText('Đóng khung xem trích dẫn'));

      // Click Proposal card button "Xem & Duyệt ngay" -> navigates to /approvals?highlight=prop-777
      await user.click(screen.getByRole('button', { name: /Xem & Duyệt ngay/i }));
      expect(await screen.findByText('Trang Phê Duyệt')).toBeInTheDocument();
    });

    it('creates a new chat session via "+ Chat mới" and shows error alert banner on SSE error', async () => {
      const user = userEvent.setup();

      const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
        const url = typeof input === 'string' ? input : input.toString();
        const method = init?.method ?? 'GET';

        if (url === '/api/v1/copilot/sessions' && method === 'GET') {
          return makeJsonResponse([]);
        }
        if (url === '/api/v1/copilot/sessions' && method === 'POST') {
          return makeJsonResponse(
            {
              id: 'new-sess-1',
              title: 'Cuộc trò chuyện mới',
              lastMessageAt: '2026-12-02T12:00:00Z',
              createdAt: '2026-12-02T12:00:00Z',
            } satisfies ChatSessionDto,
            201,
          );
        }
        if (url === '/api/v1/copilot/sessions/new-sess-1/messages' && method === 'GET') {
          return makeJsonResponse([]);
        }
        if (url === '/api/v1/copilot/sessions/new-sess-1/messages/stream' && method === 'POST') {
          return makeChunkedSseResponse([
            `event: error\ndata: ${JSON.stringify({ code: 'STREAM_FAILED', message: 'Đã xảy ra lỗi khi xử lý phản hồi từ trợ lý AI.' })}\n\n`,
          ]);
        }
        return makeJsonResponse({}, 404);
      });

      renderCopilot('/copilot');

      await user.click(await screen.findByRole('button', { name: /\+ Chat mới/i }));
      expect(await screen.findByRole('heading', { name: 'Cuộc trò chuyện mới' })).toBeInTheDocument();

      const promptInput = screen.getByPlaceholderText(/Đặt câu hỏi cho Trợ lý AI/i);
      await user.type(promptInput, 'Kiểm tra tồn kho');
      await user.click(screen.getByRole('button', { name: /Gửi/i }));

      const alert = await screen.findByRole('alert');
      expect(alert).toHaveTextContent('Đã xảy ra lỗi khi xử lý phản hồi từ trợ lý AI.');
      expect(
        fetchMock.mock.calls.some(
          ([u, opts]) => u === '/api/v1/copilot/sessions' && opts?.method === 'POST',
        ),
      ).toBe(true);
    });

    it('reconciles local optimistic turn without duplicating user prompt when messagesQuery refetches after onDone', async () => {
      const user = userEvent.setup();

      const session: ChatSessionDto = {
        id: 'session-sync',
        title: 'Kiểm tra đồng bộ lịch sử',
        lastMessageAt: '2026-12-02T10:00:00Z',
        createdAt: '2026-12-02T09:00:00Z',
      };

      let messageFetchCount = 0;

      vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
        const url = typeof input === 'string' ? input : input.toString();
        const method = init?.method ?? 'GET';

        if (url === '/api/v1/copilot/sessions' && method === 'GET') {
          return makeJsonResponse([session]);
        }
        if (url === '/api/v1/copilot/sessions/session-sync/messages' && method === 'GET') {
          messageFetchCount += 1;
          if (messageFetchCount === 1) {
            return makeJsonResponse([]);
          }
          return makeJsonResponse([
            {
              id: 'msg-user-persisted',
              sessionId: 'session-sync',
              role: 'user',
              content: 'Doanh thu hôm nay bao nhiêu?',
              citations: [],
              tableAndSql: null,
              chartSpec: null,
              proposal: null,
              toolCallsCount: 0,
              createdAt: '2026-12-02T10:01:00Z',
            },
            {
              id: 'msg-assistant-persisted',
              sessionId: 'session-sync',
              role: 'assistant',
              content: 'Doanh thu hôm nay đạt 50 triệu đồng.',
              citations: [],
              tableAndSql: null,
              chartSpec: null,
              proposal: null,
              toolCallsCount: 1,
              createdAt: '2026-12-02T10:01:01Z',
            },
          ] satisfies ChatMessageDto[]);
        }
        if (url === '/api/v1/copilot/sessions/session-sync/messages/stream' && method === 'POST') {
          return makeChunkedSseResponse([
            `event: token\ndata: ${JSON.stringify({ text: 'Doanh thu hôm nay đạt 50 triệu đồng.' })}\n\n`,
            `event: done\ndata: ${JSON.stringify({ sessionId: 'session-sync', messageId: 'msg-assistant-persisted' })}\n\n`,
          ]);
        }
        return makeJsonResponse({}, 404);
      });

      renderCopilot();

      expect(
        await screen.findByRole('heading', { name: 'Kiểm tra đồng bộ lịch sử' }),
      ).toBeInTheDocument();

      const promptInput = screen.getByPlaceholderText(/Đặt câu hỏi cho Trợ lý AI/i);
      await user.type(promptInput, 'Doanh thu hôm nay bao nhiêu?');
      await user.click(screen.getByRole('button', { name: /Gửi/i }));

      expect(await screen.findByText('Doanh thu hôm nay đạt 50 triệu đồng.')).toBeInTheDocument();

      // Wait for messagesQuery refetch triggered by onDone
      await act(async () => {
        await new Promise((r) => setTimeout(r, 50));
      });

      expect(messageFetchCount).toBeGreaterThanOrEqual(2);
      expect(screen.getAllByText('Doanh thu hôm nay bao nhiêu?')).toHaveLength(1);
      expect(screen.getAllByText('Doanh thu hôm nay đạt 50 triệu đồng.')).toHaveLength(1);
    });

    it('clears streamingTurn and streaming indicator cleanly when clicking "Dừng" or switching sessions mid-stream', async () => {
      const user = userEvent.setup();

      const sessions: ChatSessionDto[] = [
        {
          id: 'sess-a',
          title: 'Phiên A',
          lastMessageAt: '2026-12-02T10:00:00Z',
          createdAt: '2026-12-02T09:00:00Z',
        },
        {
          id: 'sess-b',
          title: 'Phiên B',
          lastMessageAt: '2026-12-02T09:30:00Z',
          createdAt: '2026-12-02T09:00:00Z',
        },
      ];

      vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
        const url = typeof input === 'string' ? input : input.toString();
        const method = init?.method ?? 'GET';

        if (url === '/api/v1/copilot/sessions' && method === 'GET') {
          return makeJsonResponse(sessions);
        }
        if (url === '/api/v1/copilot/sessions/sess-a/messages' && method === 'GET') {
          return makeJsonResponse([]);
        }
        if (url === '/api/v1/copilot/sessions/sess-b/messages' && method === 'GET') {
          return makeJsonResponse([]);
        }
        if (url === '/api/v1/copilot/sessions/sess-a/messages/stream' && method === 'POST') {
          const encoder = new TextEncoder();
          const signal = init?.signal;
          const stream = new ReadableStream<Uint8Array>({
            start(controller) {
              controller.enqueue(
                encoder.encode(
                  `event: status\ndata: ${JSON.stringify({ message: 'Đang phân tích yêu cầu...' })}\n\n`,
                ),
              );
              signal?.addEventListener('abort', () => {
                controller.error(new DOMException('The operation was aborted.', 'AbortError'));
              });
            },
          });
          return new Response(stream, {
            status: 200,
            headers: { 'Content-Type': 'text/event-stream; charset=utf-8' },
          });
        }
        return makeJsonResponse({}, 404);
      });

      renderCopilot();

      expect(await screen.findByRole('heading', { name: 'Phiên A' })).toBeInTheDocument();

      const promptInput = screen.getByPlaceholderText(/Đặt câu hỏi cho Trợ lý AI/i);
      await user.type(promptInput, 'Câu hỏi đang chạy');
      await user.click(screen.getByRole('button', { name: /Gửi/i }));

      expect(await screen.findByRole('status')).toHaveTextContent('Đang phân tích yêu cầu...');
      expect(screen.getByText('Đang tổng hợp phản hồi...')).toBeInTheDocument();

      // Click "Dừng" mid-stream
      await user.click(screen.getByRole('button', { name: /Dừng/i }));

      expect(screen.queryByRole('status')).not.toBeInTheDocument();
      expect(screen.queryByRole('button', { name: /Dừng/i })).not.toBeInTheDocument();
      expect(screen.queryByText('Đang tổng hợp phản hồi...')).not.toBeInTheDocument();
      expect(screen.getByRole('button', { name: /Gửi/i })).toBeInTheDocument();

      // Now stream again and switch session mid-stream -> verify stale streamingTurn does not persist
      await user.type(promptInput, 'Câu hỏi chuyển phiên');
      await user.click(screen.getByRole('button', { name: /Gửi/i }));
      expect(await screen.findByRole('status')).toBeInTheDocument();

      await user.click(screen.getByRole('button', { name: /Phiên B/i }));
      expect(await screen.findByRole('heading', { name: 'Phiên B' })).toBeInTheDocument();
      expect(screen.queryByRole('status')).not.toBeInTheDocument();

      await user.click(screen.getByRole('button', { name: /Phiên A/i }));
      expect(await screen.findByRole('heading', { name: 'Phiên A' })).toBeInTheDocument();
      expect(screen.queryByText('Đang tổng hợp phản hồi...')).not.toBeInTheDocument();
    });

    it('resets activeSessionId and workspace state when tenantId changes', async () => {
      mockUseAuth.mockReturnValue(makeAuth('Owner'));

      const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
        const url = typeof input === 'string' ? input : input.toString();
        const method = init?.method ?? 'GET';
        const currentTenant = mockUseAuth().tenantId;

        if (url === '/api/v1/copilot/sessions' && method === 'GET') {
          if (currentTenant === 'tenant-1') {
            return makeJsonResponse([
              {
                id: 'sess-ws-1',
                title: 'Phiên Workspace 1',
                lastMessageAt: '2026-12-02T10:00:00Z',
                createdAt: '2026-12-02T09:00:00Z',
              } satisfies ChatSessionDto,
            ]);
          }
          return makeJsonResponse([
            {
              id: 'sess-ws-2',
              title: 'Phiên Workspace 2',
              lastMessageAt: '2026-12-02T11:00:00Z',
              createdAt: '2026-12-02T10:00:00Z',
            } satisfies ChatSessionDto,
          ]);
        }

        if (url === '/api/v1/copilot/sessions/sess-ws-1/messages' && method === 'GET') {
          return makeJsonResponse([]);
        }
        if (url === '/api/v1/copilot/sessions/sess-ws-2/messages' && method === 'GET') {
          return makeJsonResponse([]);
        }
        return makeJsonResponse({}, 404);
      });

      const queryClient = new QueryClient({
        defaultOptions: {
          queries: { retry: false },
          mutations: { retry: false },
        },
      });

      const { rerender } = render(
        <QueryClientProvider client={queryClient}>
          <MemoryRouter initialEntries={['/assistant']}>
            <CopilotPage />
          </MemoryRouter>
        </QueryClientProvider>,
      );

      expect(await screen.findByRole('heading', { name: 'Phiên Workspace 1' })).toBeInTheDocument();

      // Switch workspace to tenant-2
      mockUseAuth.mockReturnValue({
        ...makeAuth('Accountant'),
        tenantId: 'tenant-2',
        workspaces: [
          { tenantId: 'tenant-2', tenantName: 'Công ty SME Bắc Nam', tenantSlug: 'bac-nam', role: 'Accountant' },
        ],
      });

      rerender(
        <QueryClientProvider client={queryClient}>
          <MemoryRouter initialEntries={['/assistant']}>
            <CopilotPage />
          </MemoryRouter>
        </QueryClientProvider>,
      );

      expect(await screen.findByRole('heading', { name: 'Phiên Workspace 2' })).toBeInTheDocument();
      expect(screen.queryByText('Phiên Workspace 1')).not.toBeInTheDocument();
      expect(
        fetchMock.mock.calls.some(([u]) => u === '/api/v1/copilot/sessions/sess-ws-2/messages'),
      ).toBe(true);
    });
  });
});
