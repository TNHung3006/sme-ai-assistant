import { useEffect, useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useSearchParams } from 'react-router-dom';
import {
  CheckCircle2,
  CheckSquare,
  RefreshCw,
  Sparkles,
  XCircle,
} from 'lucide-react';
import { useAuth } from '../../app/AuthContext';
import { apiClient, ApiError } from '../../shared/api/apiClient';
import type { ApprovalProposalDto, PolishDraftResponse } from '../../shared/api/types';
import { formatDateTime, formatVnd } from '../../shared/utils/format';

const ACTION_LABELS: Record<string, string> = {
  CreatePurchaseRequest: 'Tạo phiếu đề xuất mua hàng (PR)',
  SendDebtReminderEmail: 'Gửi email nhắc thanh toán công nợ',
  SendContractRenewalEmail: 'Gửi email gia hạn hợp đồng',
  GenerateAndSendReport: 'Xuất & gửi báo cáo',
};

const STATUS_META: Record<string, { label: string; classes: string }> = {
  PendingApproval: { label: 'Chờ duyệt', classes: 'bg-amber-100 text-amber-800 border-amber-200' },
  Approved: { label: 'Đã duyệt', classes: 'bg-sky-100 text-sky-700 border-sky-200' },
  Executing: { label: 'Đang thực thi', classes: 'bg-indigo-100 text-indigo-700 border-indigo-200' },
  Executed: { label: 'Đã thực thi', classes: 'bg-emerald-100 text-emerald-700 border-emerald-200' },
  Failed: { label: 'Thực thi lỗi', classes: 'bg-red-100 text-red-700 border-red-200' },
  Rejected: { label: 'Đã từ chối', classes: 'bg-slate-100 text-slate-600 border-slate-200' },
  Expired: { label: 'Hết hạn', classes: 'bg-slate-100 text-slate-500 border-slate-200' },
};

interface EditablePurchaseItem {
  productId?: string;
  sku?: string;
  productName?: string;
  qtyRequested: number;
  unitCost?: number;
}

interface ProposalDraftState {
  reason: string;
  prItems: EditablePurchaseItem[];
  toEmail: string;
  subject: string;
  body: string;
  aiPolishedNote: boolean;
}

function parsePayloadObject(rawJson: string): Record<string, unknown> {
  try {
    const parsed = JSON.parse(rawJson || '{}');
    return parsed && typeof parsed === 'object' && !Array.isArray(parsed)
      ? (parsed as Record<string, unknown>)
      : {};
  } catch {
    return {};
  }
}

function buildInitialDraft(proposal: ApprovalProposalDto, hideCostFields: boolean): ProposalDraftState {
  const obj = parsePayloadObject(proposal.payloadJson);
  const rawItems = Array.isArray(obj.items) ? obj.items : [];

  const prItems: EditablePurchaseItem[] = rawItems.map((it) => {
    const item = (it && typeof it === 'object' ? it : {}) as Record<string, unknown>;
    return {
      productId: typeof item.productId === 'string' ? item.productId : undefined,
      sku: typeof item.sku === 'string' ? item.sku : undefined,
      productName: typeof item.productName === 'string' ? item.productName : undefined,
      qtyRequested: Number(item.qtyRequested ?? item.qty_requested ?? item.qty ?? 0),
      unitCost: !hideCostFields && typeof item.unitCost === 'number' ? item.unitCost : undefined,
    };
  });

  return {
    reason: typeof obj.reason === 'string' ? obj.reason : proposal.summary,
    prItems,
    toEmail:
      (typeof obj.toEmail === 'string' && obj.toEmail) ||
      (typeof obj.recipientEmail === 'string' && obj.recipientEmail) ||
      '',
    subject: typeof obj.subject === 'string' ? obj.subject : proposal.title,
    body: typeof obj.body === 'string' ? obj.body : proposal.summary,
    aiPolishedNote: false,
  };
}

export function ApprovalsInboxPage() {
  const { tenantId, role } = useAuth();
  const [searchParams, setSearchParams] = useSearchParams();
  const queryClient = useQueryClient();

  const highlightId = searchParams.get('highlight');
  const [statusFilter, setStatusFilter] = useState<string>('');
  const [selectedId, setSelectedId] = useState<string | null>(highlightId);
  const [rejectReason, setRejectReason] = useState('');
  const [showRejectBox, setShowRejectBox] = useState(false);
  const [bannerMessage, setBannerMessage] = useState<string | null>(null);
  const [errorMessage, setErrorMessage] = useState<string | null>(null);
  const [draft, setDraft] = useState<ProposalDraftState | null>(null);

  const proposalsQuery = useQuery({
    queryKey: ['approvals', tenantId, statusFilter],
    queryFn: () => {
      const qs = statusFilter ? `?status=${encodeURIComponent(statusFilter)}` : '';
      return apiClient.get<ApprovalProposalDto[]>(`/api/v1/approvals${qs}`);
    },
    enabled: Boolean(tenantId),
  });

  const proposals = proposalsQuery.data ?? [];

  useEffect(() => {
    if (highlightId) {
      setSelectedId(highlightId);
    } else if (!selectedId && proposals.length > 0) {
      setSelectedId(proposals[0].id);
    }
  }, [highlightId, proposals, selectedId]);

  const selectedProposal = useMemo(
    () => proposals.find((p) => p.id === selectedId) ?? proposals[0] ?? null,
    [proposals, selectedId],
  );

  const isWarehouseManager = role === 'WarehouseManager';
  const hideCostFields =
    isWarehouseManager && selectedProposal?.actionType === 'CreatePurchaseRequest';

  useEffect(() => {
    if (!selectedProposal) {
      setDraft(null);
      return;
    }
    setDraft(buildInitialDraft(selectedProposal, hideCostFields));
    setShowRejectBox(false);
    setRejectReason('');
  }, [selectedProposal?.id, selectedProposal?.payloadJson, hideCostFields]);

  const invalidate = () => {
    queryClient.invalidateQueries({ queryKey: ['approvals'] });
    queryClient.invalidateQueries({ queryKey: ['dashboard', 'summary'] });
  };

  const buildEditedPayload = (proposal: ApprovalProposalDto, currentDraft: ProposalDraftState) => {
    const base = parsePayloadObject(proposal.payloadJson);
    if (proposal.actionType === 'CreatePurchaseRequest') {
      const sanitizedBase = { ...base };
      if (hideCostFields) {
        delete sanitizedBase.estimatedAmount;
        delete sanitizedBase.estimated_amount;
        delete sanitizedBase.unitCost;
        delete sanitizedBase.unit_cost;
        delete sanitizedBase.lineTotal;
        delete sanitizedBase.line_total;
      }

      return {
        ...sanitizedBase,
        reason: currentDraft.reason,
        items: currentDraft.prItems.map((item) => {
          const entry: Record<string, unknown> = {
            productId: item.productId,
            sku: item.sku,
            qtyRequested: Number(item.qtyRequested),
          };
          if (!hideCostFields && item.unitCost !== undefined) {
            entry.unitCost = item.unitCost;
          }
          return entry;
        }),
      };
    }

    return {
      ...base,
      ...(currentDraft.toEmail.trim() ? { toEmail: currentDraft.toEmail.trim() } : {}),
      subject: currentDraft.subject,
      body: currentDraft.body,
    };
  };

  const approveMutation = useMutation({
    mutationFn: ({ id, editedPayload }: { id: string; editedPayload: Record<string, unknown> }) =>
      apiClient.post<ApprovalProposalDto>(`/api/v1/approvals/${id}/approve`, { editedPayload }),
    onSuccess: () => {
      setErrorMessage(null);
      setBannerMessage('Đã phê duyệt và đưa đề xuất vào hàng đợi thực thi.');
      invalidate();
    },
    onError: (err) => setErrorMessage(err instanceof ApiError ? err.message : 'Không thể phê duyệt đề xuất.'),
  });

  const retryMutation = useMutation({
    mutationFn: ({ id, editedPayload }: { id: string; editedPayload: Record<string, unknown> }) =>
      apiClient.post<ApprovalProposalDto>(`/api/v1/approvals/${id}/retry`, { editedPayload }),
    onSuccess: () => {
      setErrorMessage(null);
      setBannerMessage('Đã gửi yêu cầu thử lại thực thi.');
      invalidate();
    },
    onError: (err) => setErrorMessage(err instanceof ApiError ? err.message : 'Không thể thử lại đề xuất.'),
  });

  const rejectMutation = useMutation({
    mutationFn: ({ id, reason }: { id: string; reason: string }) =>
      apiClient.post<ApprovalProposalDto>(`/api/v1/approvals/${id}/reject`, { reason }),
    onSuccess: () => {
      setErrorMessage(null);
      setBannerMessage('Đã từ chối đề xuất.');
      setShowRejectBox(false);
      setRejectReason('');
      invalidate();
    },
    onError: (err) => setErrorMessage(err instanceof ApiError ? err.message : 'Không thể từ chối đề xuất.'),
  });

  const polishMutation = useMutation({
    mutationFn: ({ id, subject, body }: { id: string; subject: string; body: string }) =>
      apiClient.post<PolishDraftResponse>(`/api/v1/approvals/${id}/polish-draft`, { subject, body }),
    onSuccess: (res) => {
      setErrorMessage(null);
      setDraft((prev) =>
        prev
          ? {
              ...prev,
              subject: res.subject,
              body: res.body,
              aiPolishedNote: true,
            }
          : prev,
      );
    },
    onError: (err) => {
      setErrorMessage(
        err instanceof ApiError
          ? err.message
          : 'Không thể kết nối AI viết lại câu chữ. Bạn vẫn có thể chỉnh sửa thủ công và phê duyệt bình thường.',
      );
    },
  });

  const canModify =
    selectedProposal &&
    (selectedProposal.status === 'PendingApproval' || selectedProposal.status === 'Failed') &&
    !(selectedProposal.isEscalated && isWarehouseManager);

  const isEmailOrReportProposal =
    selectedProposal &&
    selectedProposal.actionType !== 'CreatePurchaseRequest';

  return (
    <div className="space-y-5">
      <div className="flex flex-wrap items-center justify-between gap-4 rounded-xl border border-slate-200 bg-white p-5">
        <div>
          <h1 className="flex items-center gap-2 text-xl font-bold text-slate-900">
            <CheckSquare className="h-5 w-5 text-brand-600" />
            Hộp thư Phê duyệt (Human-in-the-Loop)
          </h1>
          <p className="mt-1 text-sm text-slate-600">
            Kiểm tra, chỉnh sửa nội dung đề xuất từ AI Copilot hoặc bộ quét tự động trước khi hệ thống thực thi.
          </p>
        </div>

        <label className="text-xs font-semibold text-slate-600">
          Trạng thái:
          <select
            aria-label="Lọc đề xuất theo trạng thái"
            value={statusFilter}
            onChange={(e) => setStatusFilter(e.target.value)}
            className="ml-2 rounded-lg border border-slate-200 bg-slate-50 px-3 py-1.5 text-sm text-slate-800"
          >
            <option value="">Tất cả</option>
            <option value="PendingApproval">Chờ duyệt</option>
            <option value="Approved">Đã duyệt</option>
            <option value="Executed">Đã thực thi</option>
            <option value="Failed">Thực thi lỗi</option>
            <option value="Rejected">Đã từ chối</option>
            <option value="Expired">Hết hạn</option>
          </select>
        </label>
      </div>

      {bannerMessage && (
        <div className="rounded-lg border border-emerald-200 bg-emerald-50 px-4 py-3 text-sm text-emerald-800">
          {bannerMessage}
        </div>
      )}

      {errorMessage && (
        <div role="alert" className="rounded-lg border border-red-200 bg-red-50 px-4 py-3 text-sm text-red-700">
          {errorMessage}
        </div>
      )}

      {proposalsQuery.isLoading ? (
        <div className="rounded-xl border border-slate-200 bg-white p-8 text-center text-sm text-slate-500">
          Đang tải hàng đợi phê duyệt...
        </div>
      ) : proposals.length === 0 ? (
        <div className="rounded-xl border border-dashed border-slate-300 bg-white p-8 text-center text-sm text-slate-500">
          Chưa có đề xuất nào trong hàng đợi phê duyệt.
        </div>
      ) : (
        <div className="grid gap-5 lg:grid-cols-12">
          <div className="space-y-2.5 lg:col-span-5">
            {proposals.map((p) => {
              const statusMeta = STATUS_META[p.status] ?? {
                label: p.status,
                classes: 'bg-slate-100 text-slate-700 border-slate-200',
              };
              const isSelected = selectedProposal?.id === p.id;
              const isHighlighted = highlightId === p.id;

              return (
                <button
                  key={p.id}
                  type="button"
                  onClick={() => {
                    setSelectedId(p.id);
                    if (highlightId) {
                      setSearchParams({});
                    }
                  }}
                  className={`w-full rounded-xl border p-4 text-left transition ${
                    isSelected
                      ? 'border-brand-500 bg-brand-50/50 ring-2 ring-brand-200'
                      : isHighlighted
                        ? 'border-amber-400 bg-amber-50/40'
                        : 'border-slate-200 bg-white hover:border-slate-300'
                  }`}
                >
                  <div className="flex items-center justify-between gap-2">
                    <span className="text-xs font-semibold text-brand-700">
                      {ACTION_LABELS[p.actionType] ?? p.actionType}
                    </span>
                    <span className={`rounded-full border px-2 py-0.5 text-[11px] font-semibold ${statusMeta.classes}`}>
                      {statusMeta.label}
                    </span>
                  </div>
                  <div className="mt-1.5 text-sm font-bold text-slate-900">{p.title}</div>
                  <p className="mt-1 line-clamp-2 text-xs text-slate-600">{p.summary}</p>
                  {p.isEscalated && (
                    <div className="mt-2 inline-flex rounded bg-amber-100 px-2 py-0.5 text-[11px] font-semibold text-amber-800">
                      Vượt hạn mức kho — Cần Chủ DN duyệt
                    </div>
                  )}
                </button>
              );
            })}
          </div>

          {selectedProposal && draft && (
            <div className="rounded-xl border border-slate-200 bg-white p-6 lg:col-span-7">
              <div className="flex flex-wrap items-start justify-between gap-2 border-b border-slate-100 pb-4">
                <div>
                  <div className="text-xs font-semibold text-brand-700">
                    {ACTION_LABELS[selectedProposal.actionType] ?? selectedProposal.actionType}
                  </div>
                  <h2 className="mt-1 text-lg font-bold text-slate-900">{selectedProposal.title}</h2>
                  <p className="mt-1 text-sm text-slate-600">{selectedProposal.summary}</p>
                </div>
                <div className="text-right text-xs text-slate-400">
                  <div>Nguồn: {selectedProposal.source}</div>
                  <div>Hết hạn: {formatDateTime(selectedProposal.expiresAt)}</div>
                </div>
              </div>

              {selectedProposal.isEscalated && isWarehouseManager && (
                <div className="mt-4 rounded-lg border border-amber-200 bg-amber-50 p-3 text-xs font-medium text-amber-900">
                  Đề xuất này vượt hạn mức số lượng của Thủ kho và đã được chuyển lên Chủ doanh nghiệp phê duyệt.
                </div>
              )}

              {selectedProposal.failureReason && (
                <div className="mt-4 rounded-lg border border-red-200 bg-red-50 p-3 text-xs text-red-700">
                  <strong>Lỗi thực thi:</strong> {selectedProposal.failureReason}
                </div>
              )}

              <div className="mt-5 space-y-4">
                {selectedProposal.actionType === 'CreatePurchaseRequest' ? (
                  <>
                    <div>
                      <label className="block text-xs font-semibold text-slate-700">
                        Lý do đề xuất mua hàng
                        <input
                          type="text"
                          disabled={!canModify}
                          value={draft.reason}
                          onChange={(e) => setDraft({ ...draft, reason: e.target.value })}
                          className="mt-1 w-full rounded-lg border border-slate-200 px-3 py-2 text-sm text-slate-900 disabled:bg-slate-50"
                        />
                      </label>
                    </div>

                    <div className="space-y-2">
                      <div className="text-xs font-semibold text-slate-700">Danh sách mặt hàng đề xuất</div>
                      <div className="overflow-x-auto rounded-lg border border-slate-200">
                        <table className="w-full text-left text-sm">
                          <thead className="bg-slate-50 text-xs text-slate-500">
                            <tr>
                              <th className="px-3 py-2">SKU / Sản phẩm</th>
                              <th className="px-3 py-2">Số lượng yêu cầu</th>
                              {!hideCostFields && <th className="px-3 py-2">Đơn giá ước tính</th>}
                            </tr>
                          </thead>
                          <tbody className="divide-y divide-slate-100">
                            {draft.prItems.map((item, idx) => {
                              const skuLabel = item.sku || item.productId || `item-${idx + 1}`;
                              return (
                                <tr key={skuLabel}>
                                  <td className="px-3 py-2">
                                    <div className="font-medium text-slate-900">{item.sku ?? item.productId}</div>
                                    {item.productName && (
                                      <div className="text-xs text-slate-500">{item.productName}</div>
                                    )}
                                  </td>
                                  <td className="px-3 py-2">
                                    <input
                                      type="number"
                                      min={1}
                                      step="any"
                                      disabled={!canModify}
                                      aria-label={`Số lượng yêu cầu ${skuLabel}`}
                                      value={item.qtyRequested}
                                      onChange={(e) => {
                                        const val = Number(e.target.value);
                                        const nextItems = [...draft.prItems];
                                        nextItems[idx] = { ...item, qtyRequested: Number.isNaN(val) ? 0 : val };
                                        setDraft({ ...draft, prItems: nextItems });
                                      }}
                                      className="w-28 rounded-lg border border-slate-200 px-2.5 py-1 text-sm text-slate-900 disabled:bg-slate-50"
                                    />
                                  </td>
                                  {!hideCostFields && (
                                    <td className="px-3 py-2 text-slate-700">
                                      {item.unitCost !== undefined ? formatVnd(item.unitCost) : '—'}
                                    </td>
                                  )}
                                </tr>
                              );
                            })}
                          </tbody>
                        </table>
                      </div>
                    </div>
                  </>
                ) : (
                  <>
                    <div>
                      <label className="block text-xs font-semibold text-slate-700">
                        Email người nhận
                        <input
                          type="email"
                          disabled={!canModify}
                          value={draft.toEmail}
                          onChange={(e) => setDraft({ ...draft, toEmail: e.target.value })}
                          placeholder="Mặc định lấy từ hồ sơ khách hàng/đối tác nếu để trống"
                          className="mt-1 w-full rounded-lg border border-slate-200 px-3 py-2 text-sm text-slate-900 disabled:bg-slate-50"
                        />
                      </label>
                    </div>

                    <div>
                      <label className="block text-xs font-semibold text-slate-700">
                        Tiêu đề email
                        <input
                          type="text"
                          disabled={!canModify}
                          value={draft.subject}
                          onChange={(e) => setDraft({ ...draft, subject: e.target.value })}
                          className="mt-1 w-full rounded-lg border border-slate-200 px-3 py-2 text-sm text-slate-900 disabled:bg-slate-50"
                        />
                      </label>
                    </div>

                    <div>
                      <div className="flex items-center justify-between">
                        <label htmlFor="proposal-email-body" className="text-xs font-semibold text-slate-700">
                          Nội dung email
                        </label>
                        {canModify && isEmailOrReportProposal && (
                          <button
                            type="button"
                            disabled={polishMutation.isPending}
                            onClick={() =>
                              polishMutation.mutate({
                                id: selectedProposal.id,
                                subject: draft.subject,
                                body: draft.body,
                              })
                            }
                            className="inline-flex items-center gap-1.5 rounded-lg border border-brand-200 bg-brand-50 px-3 py-1 text-xs font-semibold text-brand-700 hover:bg-brand-100 disabled:opacity-60"
                          >
                            <Sparkles className="h-3.5 w-3.5" />
                            {polishMutation.isPending ? 'Đang viết lại...' : 'Nhờ AI viết lại câu chữ'}
                          </button>
                        )}
                      </div>

                      {draft.aiPolishedNote && (
                        <div className="mt-1.5 text-xs font-medium text-brand-700">
                          Gợi ý từ AI — Vui lòng kiểm tra lại trước khi bấm Phê duyệt.
                        </div>
                      )}

                      <textarea
                        id="proposal-email-body"
                        rows={6}
                        disabled={!canModify}
                        value={draft.body}
                        onChange={(e) => setDraft({ ...draft, body: e.target.value })}
                        className="mt-1.5 w-full rounded-lg border border-slate-200 px-3 py-2 text-sm text-slate-900 disabled:bg-slate-50"
                      />
                    </div>
                  </>
                )}
              </div>

              {selectedProposal.executionResultJson && (
                <div className="mt-4 rounded-lg border border-emerald-200 bg-emerald-50/60 p-3 text-xs text-emerald-900">
                  <strong>Kết quả thực thi:</strong>{' '}
                  <code className="break-all">{selectedProposal.executionResultJson}</code>
                </div>
              )}

              {canModify && (
                <div className="mt-6 space-y-3 border-t border-slate-100 pt-4">
                  <div className="flex flex-wrap items-center gap-3">
                    {selectedProposal.status === 'PendingApproval' && (
                      <button
                        type="button"
                        disabled={approveMutation.isPending}
                        onClick={() =>
                          approveMutation.mutate({
                            id: selectedProposal.id,
                            editedPayload: buildEditedPayload(selectedProposal, draft),
                          })
                        }
                        className="inline-flex items-center gap-1.5 rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700 disabled:opacity-60"
                      >
                        <CheckCircle2 className="h-4 w-4" />
                        Phê duyệt &amp; Thực thi
                      </button>
                    )}

                    {selectedProposal.status === 'Failed' && (
                      <button
                        type="button"
                        disabled={retryMutation.isPending}
                        onClick={() =>
                          retryMutation.mutate({
                            id: selectedProposal.id,
                            editedPayload: buildEditedPayload(selectedProposal, draft),
                          })
                        }
                        className="inline-flex items-center gap-1.5 rounded-lg bg-amber-600 px-4 py-2 text-sm font-semibold text-white hover:bg-amber-700 disabled:opacity-60"
                      >
                        <RefreshCw className="h-4 w-4" />
                        Thử lại thực thi
                      </button>
                    )}

                    {selectedProposal.status === 'PendingApproval' && (
                      <button
                        type="button"
                        onClick={() => setShowRejectBox((v) => !v)}
                        className="inline-flex items-center gap-1.5 rounded-lg border border-red-200 bg-white px-4 py-2 text-sm font-semibold text-red-700 hover:bg-red-50"
                      >
                        <XCircle className="h-4 w-4" />
                        Từ chối
                      </button>
                    )}
                  </div>

                  {showRejectBox && (
                    <div className="flex flex-col gap-2 rounded-lg border border-red-200 bg-red-50/40 p-3 sm:flex-row">
                      <input
                        type="text"
                        placeholder="Nhập lý do từ chối..."
                        value={rejectReason}
                        onChange={(e) => setRejectReason(e.target.value)}
                        className="flex-1 rounded-lg border border-slate-200 bg-white px-3 py-1.5 text-sm"
                      />
                      <button
                        type="button"
                        disabled={rejectMutation.isPending || !rejectReason.trim()}
                        onClick={() =>
                          rejectMutation.mutate({ id: selectedProposal.id, reason: rejectReason.trim() })
                        }
                        className="rounded-lg bg-red-600 px-4 py-1.5 text-xs font-semibold text-white hover:bg-red-700 disabled:opacity-50"
                      >
                        Xác nhận từ chối
                      </button>
                    </div>
                  )}
                </div>
              )}
            </div>
          )}
        </div>
      )}
    </div>
  );
}
