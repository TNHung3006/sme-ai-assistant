import { useEffect, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import {
  AlertTriangle,
  BellOff,
  Check,
  CheckCircle2,
  Play,
  SlidersHorizontal,
} from 'lucide-react';
import { useAuth } from '../../app/AuthContext';
import { apiClient, ApiError } from '../../shared/api/apiClient';
import type {
  AnomalyDto,
  AnomalyScanRunResult,
  TenantAlertRuleDto,
  UpdateAlertRuleRequest,
} from '../../shared/api/types';
import { formatDateTime } from '../../shared/utils/format';

const STATUS_LABELS: Record<string, string> = {
  Open: 'Đang mở',
  Acknowledged: 'Đã xác nhận',
  Snoozed: 'Tạm hoãn',
  Resolved: 'Đã xử lý',
};

function getSeverityBadge(severity: string) {
  switch (severity) {
    case 'Critical':
      return { label: 'Nghiêm trọng', classes: 'border-red-200 bg-red-100 text-red-700' };
    case 'Warning':
      return { label: 'Cảnh báo', classes: 'border-amber-200 bg-amber-100 text-amber-800' };
    default:
      return { label: 'Thông tin', classes: 'border-sky-200 bg-sky-100 text-sky-700' };
  }
}

export function AlertsPage() {
  const { tenantId, role } = useAuth();
  const isOwner = role === 'Owner';
  const queryClient = useQueryClient();

  const [statusFilter, setStatusFilter] = useState<string>('');
  const [severityFilter, setSeverityFilter] = useState<string>('');
  const [bannerMessage, setBannerMessage] = useState<string | null>(null);
  const [errorMessage, setErrorMessage] = useState<string | null>(null);
  const [ruleDrafts, setRuleDrafts] = useState<Record<string, { isEnabled: boolean; thresholdValue: string }>>({});

  const anomaliesQuery = useQuery({
    queryKey: ['anomalies', tenantId, statusFilter, severityFilter],
    queryFn: () => {
      const params = new URLSearchParams();
      if (statusFilter) params.set('status', statusFilter);
      if (severityFilter) params.set('severity', severityFilter);
      const qs = params.toString();
      return apiClient.get<AnomalyDto[]>(`/api/v1/anomalies${qs ? `?${qs}` : ''}`);
    },
    enabled: Boolean(tenantId),
    refetchInterval: 30000,
  });

  const rulesQuery = useQuery({
    queryKey: ['anomaly-rules', tenantId],
    queryFn: () => apiClient.get<TenantAlertRuleDto[]>('/api/v1/anomalies/rules'),
    enabled: Boolean(tenantId) && isOwner,
  });

  useEffect(() => {
    if (!rulesQuery.data) return;
    const next: Record<string, { isEnabled: boolean; thresholdValue: string }> = {};
    for (const r of rulesQuery.data) {
      next[r.ruleType] = {
        isEnabled: r.isEnabled,
        thresholdValue: String(r.thresholdValue),
      };
    }
    setRuleDrafts(next);
  }, [rulesQuery.data]);

  const invalidateAll = () => {
    queryClient.invalidateQueries({ queryKey: ['anomalies'] });
    queryClient.invalidateQueries({ queryKey: ['dashboard', 'summary'] });
  };

  const acknowledgeMutation = useMutation({
    mutationFn: (id: string) => apiClient.post<AnomalyDto>(`/api/v1/anomalies/${id}/acknowledge`),
    onSuccess: () => {
      setErrorMessage(null);
      setBannerMessage('Đã xác nhận cảnh báo.');
      invalidateAll();
    },
    onError: (err) => setErrorMessage(err instanceof ApiError ? err.message : 'Không thể xác nhận cảnh báo.'),
  });

  const snoozeMutation = useMutation({
    mutationFn: (id: string) => apiClient.post<AnomalyDto>(`/api/v1/anomalies/${id}/snooze`, { days: 7 }),
    onSuccess: () => {
      setErrorMessage(null);
      setBannerMessage('Đã tạm hoãn cảnh báo trong 7 ngày.');
      invalidateAll();
    },
    onError: (err) => setErrorMessage(err instanceof ApiError ? err.message : 'Không thể tạm hoãn cảnh báo.'),
  });

  const resolveMutation = useMutation({
    mutationFn: (id: string) => apiClient.post<AnomalyDto>(`/api/v1/anomalies/${id}/resolve`),
    onSuccess: () => {
      setErrorMessage(null);
      setBannerMessage('Đã đánh dấu cảnh báo đã xử lý.');
      invalidateAll();
    },
    onError: (err) => setErrorMessage(err instanceof ApiError ? err.message : 'Không thể xử lý cảnh báo.'),
  });

  const runNowMutation = useMutation({
    mutationFn: () => apiClient.post<AnomalyScanRunResult>('/api/v1/anomalies/run-now'),
    onSuccess: (res) => {
      setErrorMessage(null);
      setBannerMessage(
        `Đã quét xong ${res.scannersExecuted} bộ quét: phát hiện ${res.anomaliesCreated} cảnh báo mới, tạo ${res.proposalsDrafted} đề xuất duyệt.`,
      );
      invalidateAll();
    },
    onError: (err) => setErrorMessage(err instanceof ApiError ? err.message : 'Không thể chạy quét bất thường.'),
  });

  const saveRuleMutation = useMutation({
    mutationFn: ({ ruleType, payload }: { ruleType: string; payload: UpdateAlertRuleRequest }) =>
      apiClient.put<TenantAlertRuleDto>(`/api/v1/anomalies/rules/${encodeURIComponent(ruleType)}`, payload),
    onSuccess: (updated) => {
      setErrorMessage(null);
      setBannerMessage(`Đã cập nhật quy tắc "${updated.displayName}".`);
      queryClient.invalidateQueries({ queryKey: ['anomaly-rules'] });
    },
    onError: (err) => setErrorMessage(err instanceof ApiError ? err.message : 'Không thể lưu cấu hình quy tắc.'),
  });

  const anomalies = anomaliesQuery.data ?? [];
  const rules = rulesQuery.data ?? [];

  return (
    <div className="space-y-6">
      <div className="flex flex-wrap items-center justify-between gap-4 rounded-xl border border-slate-200 bg-white p-5">
        <div>
          <h1 className="flex items-center gap-2 text-xl font-bold text-slate-900">
            <AlertTriangle className="h-5 w-5 text-amber-600" />
            Cảnh báo vận hành tự động
          </h1>
          <p className="mt-1 text-sm text-slate-600">
            Theo dõi các bất thường về doanh thu, tồn kho thấp, hàng tồn chậm, hợp đồng sắp hết hạn và công nợ quá hạn.
          </p>
        </div>

        {isOwner && (
          <button
            type="button"
            disabled={runNowMutation.isPending}
            onClick={() => runNowMutation.mutate()}
            className="inline-flex items-center gap-2 rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700 disabled:opacity-60"
          >
            <Play className="h-4 w-4" />
            {runNowMutation.isPending ? 'Đang quét...' : 'Quét ngay'}
          </button>
        )}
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

      <div className="flex flex-wrap items-center gap-3 rounded-xl border border-slate-200 bg-white p-4">
        <label className="text-xs font-semibold text-slate-600">
          Trạng thái:
          <select
            aria-label="Lọc theo trạng thái"
            value={statusFilter}
            onChange={(e) => setStatusFilter(e.target.value)}
            className="ml-2 rounded-lg border border-slate-200 bg-slate-50 px-3 py-1.5 text-sm text-slate-800"
          >
            <option value="">Tất cả</option>
            <option value="Open">Đang mở</option>
            <option value="Acknowledged">Đã xác nhận</option>
            <option value="Snoozed">Tạm hoãn</option>
            <option value="Resolved">Đã xử lý</option>
          </select>
        </label>

        <label className="text-xs font-semibold text-slate-600">
          Mức độ:
          <select
            aria-label="Lọc theo mức độ"
            value={severityFilter}
            onChange={(e) => setSeverityFilter(e.target.value)}
            className="ml-2 rounded-lg border border-slate-200 bg-slate-50 px-3 py-1.5 text-sm text-slate-800"
          >
            <option value="">Tất cả</option>
            <option value="Critical">Nghiêm trọng</option>
            <option value="Warning">Cảnh báo</option>
            <option value="Info">Thông tin</option>
          </select>
        </label>
      </div>

      <div className="space-y-3">
        {anomaliesQuery.isLoading ? (
          <div className="rounded-xl border border-slate-200 bg-white p-8 text-center text-sm text-slate-500">
            Đang tải danh sách cảnh báo...
          </div>
        ) : anomalies.length === 0 ? (
          <div className="rounded-xl border border-dashed border-slate-300 bg-white p-8 text-center text-sm text-slate-500">
            Không có cảnh báo nào phù hợp với bộ lọc hiện tại.
          </div>
        ) : (
          anomalies.map((item) => {
            const sev = getSeverityBadge(item.severity);
            const statusText = STATUS_LABELS[item.status] ?? item.status;
            const isResolved = item.status === 'Resolved';

            return (
              <div
                key={item.id}
                className="flex flex-col justify-between gap-4 rounded-xl border border-slate-200 bg-white p-5 lg:flex-row lg:items-center"
              >
                <div className="min-w-0 flex-1 space-y-1.5">
                  <div className="flex flex-wrap items-center gap-2">
                    <span className={`inline-flex rounded-full border px-2.5 py-0.5 text-xs font-semibold ${sev.classes}`}>
                      {sev.label}
                    </span>
                    <span className="rounded-full bg-slate-100 px-2.5 py-0.5 text-xs font-medium text-slate-700">
                      {statusText}
                    </span>
                    <span className="text-xs font-mono text-slate-400">{item.ruleCode}</span>
                  </div>
                  <h2 className="text-base font-bold text-slate-900">{item.title}</h2>
                  <p className="text-sm text-slate-600">{item.description}</p>
                  <div className="flex flex-wrap items-center gap-4 text-xs text-slate-400">
                    <span>Phát hiện: {formatDateTime(item.detectedAt)}</span>
                    {item.snoozedUntil && <span>Tạm hoãn đến: {formatDateTime(item.snoozedUntil)}</span>}
                    {item.suggestedProposalId && (
                      <Link
                        to={`/approvals?highlight=${encodeURIComponent(item.suggestedProposalId)}`}
                        className="font-semibold text-brand-600 hover:text-brand-700"
                      >
                        Xem đề xuất duyệt →
                      </Link>
                    )}
                  </div>
                </div>

                {!isResolved && (
                  <div className="flex flex-wrap items-center gap-2">
                    {item.status === 'Open' && (
                      <button
                        type="button"
                        onClick={() => acknowledgeMutation.mutate(item.id)}
                        className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 bg-white px-3 py-1.5 text-xs font-semibold text-slate-700 hover:bg-slate-50"
                      >
                        <Check className="h-3.5 w-3.5" />
                        Xác nhận
                      </button>
                    )}
                    <button
                      type="button"
                      onClick={() => snoozeMutation.mutate(item.id)}
                      className="inline-flex items-center gap-1.5 rounded-lg border border-amber-200 bg-amber-50 px-3 py-1.5 text-xs font-semibold text-amber-800 hover:bg-amber-100"
                    >
                      <BellOff className="h-3.5 w-3.5" />
                      Hoãn 7 ngày
                    </button>
                    <button
                      type="button"
                      onClick={() => resolveMutation.mutate(item.id)}
                      className="inline-flex items-center gap-1.5 rounded-lg border border-emerald-200 bg-emerald-50 px-3 py-1.5 text-xs font-semibold text-emerald-700 hover:bg-emerald-100"
                    >
                      <CheckCircle2 className="h-3.5 w-3.5" />
                      Đánh dấu đã xử lý
                    </button>
                  </div>
                )}
              </div>
            );
          })
        )}
      </div>

      {isOwner && rules.length > 0 && (
        <div className="rounded-xl border border-slate-200 bg-white p-5">
          <div className="mb-4 flex items-center gap-2">
            <SlidersHorizontal className="h-5 w-5 text-brand-600" />
            <h2 className="text-base font-bold text-slate-900">Cấu hình ngưỡng quy tắc cảnh báo (Chủ doanh nghiệp)</h2>
          </div>

          <div className="divide-y divide-slate-100">
            {rules.map((rule) => {
              const draft = ruleDrafts[rule.ruleType] ?? {
                isEnabled: rule.isEnabled,
                thresholdValue: String(rule.thresholdValue),
              };
              return (
                <div key={rule.ruleType} className="flex flex-col gap-3 py-3 sm:flex-row sm:items-center sm:justify-between">
                  <div className="min-w-0 flex-1">
                    <div className="flex items-center gap-2">
                      <span className="text-sm font-semibold text-slate-900">{rule.displayName}</span>
                      <span className="text-xs font-mono text-slate-400">{rule.ruleType}</span>
                    </div>
                    <p className="text-xs text-slate-500">{rule.description}</p>
                  </div>

                  <div className="flex flex-wrap items-center gap-3">
                    <label className="inline-flex items-center gap-1.5 text-xs font-medium text-slate-700">
                      <input
                        type="checkbox"
                        checked={draft.isEnabled}
                        onChange={(e) =>
                          setRuleDrafts((prev) => ({
                            ...prev,
                            [rule.ruleType]: { ...draft, isEnabled: e.target.checked },
                          }))
                        }
                        className="rounded border-slate-300"
                      />
                      Kích hoạt
                    </label>

                    <div className="flex items-center gap-1.5">
                      <input
                        type="number"
                        step="any"
                        aria-label={`Ngưỡng cảnh báo ${rule.displayName}`}
                        value={draft.thresholdValue}
                        onChange={(e) =>
                          setRuleDrafts((prev) => ({
                            ...prev,
                            [rule.ruleType]: { ...draft, thresholdValue: e.target.value },
                          }))
                        }
                        className="w-24 rounded-lg border border-slate-200 px-2.5 py-1 text-sm text-slate-900"
                      />
                      <span className="text-xs text-slate-500">{rule.thresholdUnit}</span>
                    </div>

                    <button
                      type="button"
                      onClick={() => {
                        const num = Number(draft.thresholdValue);
                        if (Number.isNaN(num) || num < 0) {
                          setErrorMessage('Giá trị ngưỡng không hợp lệ.');
                          return;
                        }
                        saveRuleMutation.mutate({
                          ruleType: rule.ruleType,
                          payload: { isEnabled: draft.isEnabled, thresholdValue: num },
                        });
                      }}
                      className="rounded-lg bg-slate-900 px-3 py-1.5 text-xs font-semibold text-white hover:bg-slate-800"
                    >
                      Lưu quy tắc
                    </button>
                  </div>
                </div>
              );
            })}
          </div>
        </div>
      )}
    </div>
  );
}
