import React, { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Copy, KeyRound, Plus, ScrollText, ShieldAlert, Trash2, X } from 'lucide-react';
import { apiClient, ApiError } from '../../shared/api/apiClient';
import type {
  ApiSyncKeyDto,
  ApiSyncScope,
  AuditLogDto,
  CreateApiSyncKeyRequest,
  CreateApiSyncKeyResponse,
} from '../../shared/api/types';
import { formatDateTime } from '../../shared/utils/format';

type SettingsTab = 'keys' | 'audit';

const ALL_SYNC_SCOPES: { value: ApiSyncScope; label: string; description: string }[] = [
  { value: 'sync:products', label: 'sync:products', description: 'Đồng bộ danh mục sản phẩm' },
  { value: 'sync:inventory', label: 'sync:inventory', description: 'Cập nhật tồn kho theo kho' },
  { value: 'sync:orders', label: 'sync:orders', description: 'Đồng bộ đơn hàng bán ngoài' },
  { value: 'sync:invoices', label: 'sync:invoices', description: 'Đồng bộ hóa đơn & công nợ' },
];

const ACTOR_TYPE_OPTIONS = [
  { value: '', label: 'Tất cả tác nhân' },
  { value: 'Human', label: 'Human (Người dùng)' },
  { value: 'ApiSync', label: 'ApiSync (Đồng bộ ngoài)' },
  { value: 'AiSystem', label: 'AiSystem (AI Agent)' },
  { value: 'System', label: 'System (Hệ thống)' },
  { value: 'PlatformAdmin', label: 'PlatformAdmin' },
];

function summarizePayload(beforeJson: string | null, afterJson: string | null): string {
  const raw = afterJson || beforeJson;
  if (!raw) return '—';
  return raw.length > 140 ? `${raw.slice(0, 140)}…` : raw;
}

function getKeyStatusBadge(key: ApiSyncKeyDto): { label: string; className: string } {
  if (key.revokedAt) {
    return { label: 'Đã thu hồi', className: 'bg-slate-200 text-slate-700' };
  }
  if (!key.isActive) {
    return { label: 'Hết hạn', className: 'bg-amber-100 text-amber-800' };
  }
  return { label: 'Đang hoạt động', className: 'bg-emerald-100 text-emerald-700' };
}

export function ApiKeysAndAuditPage() {
  const queryClient = useQueryClient();
  const [activeTab, setActiveTab] = useState<SettingsTab>('keys');

  // API Keys state
  const [showCreateModal, setShowCreateModal] = useState(false);
  const [keyName, setKeyName] = useState('');
  const [selectedScopes, setSelectedScopes] = useState<ApiSyncScope[]>([]);
  const [expiresAtInput, setExpiresAtInput] = useState('');
  const [createdKey, setCreatedKey] = useState<CreateApiSyncKeyResponse | null>(null);
  const [copiedKey, setCopiedKey] = useState(false);
  const [keyError, setKeyError] = useState<string | null>(null);
  const [modalError, setModalError] = useState<string | null>(null);

  // Audit Log filter state
  const [draftActorType, setDraftActorType] = useState('');
  const [draftAction, setDraftAction] = useState('');
  const [draftEntityType, setDraftEntityType] = useState('');
  const [appliedFilters, setAppliedFilters] = useState({
    actorType: '',
    action: '',
    entityType: '',
  });

  const keysQuery = useQuery({
    queryKey: ['workspace', 'api-keys'],
    queryFn: () => apiClient.get<ApiSyncKeyDto[]>('/api/v1/workspace/api-keys'),
  });

  const auditQuery = useQuery({
    queryKey: ['audit-logs', appliedFilters],
    enabled: activeTab === 'audit',
    queryFn: () => {
      const params = new URLSearchParams();
      if (appliedFilters.actorType) params.set('actorType', appliedFilters.actorType);
      if (appliedFilters.action) params.set('action', appliedFilters.action);
      if (appliedFilters.entityType) params.set('entityType', appliedFilters.entityType);
      params.set('pageSize', '50');
      const qs = params.toString();
      return apiClient.get<AuditLogDto[]>(`/api/v1/audit-logs${qs ? `?${qs}` : ''}`);
    },
  });

  const createKeyMutation = useMutation({
    mutationFn: (payload: CreateApiSyncKeyRequest) =>
      apiClient.post<CreateApiSyncKeyResponse>('/api/v1/workspace/api-keys', payload),
    onSuccess: (res) => {
      setCreatedKey(res);
      setShowCreateModal(false);
      setKeyName('');
      setSelectedScopes([]);
      setExpiresAtInput('');
      setModalError(null);
      setKeyError(null);
      queryClient.invalidateQueries({ queryKey: ['workspace', 'api-keys'] });
    },
    onError: (err) => {
      setModalError(err instanceof ApiError ? err.message : 'Không thể tạo API Sync Key.');
    },
  });

  const revokeKeyMutation = useMutation({
    mutationFn: (id: string) => apiClient.delete(`/api/v1/workspace/api-keys/${id}`),
    onSuccess: () => {
      setKeyError(null);
      queryClient.invalidateQueries({ queryKey: ['workspace', 'api-keys'] });
    },
    onError: (err) => {
      setKeyError(err instanceof ApiError ? err.message : 'Không thể thu hồi API Sync Key.');
    },
  });

  const toggleScope = (scope: ApiSyncScope) => {
    setSelectedScopes((prev) =>
      prev.includes(scope) ? prev.filter((item) => item !== scope) : [...prev, scope],
    );
  };

  const openCreateModal = () => {
    setModalError(null);
    setKeyError(null);
    setShowCreateModal(true);
  };

  const closeCreateModal = () => {
    setModalError(null);
    setShowCreateModal(false);
  };

  const handleCreateSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    setModalError(null);

    if (!keyName.trim()) {
      setModalError('Vui lòng nhập tên khóa tích hợp.');
      return;
    }
    if (selectedScopes.length === 0) {
      setModalError('Vui lòng chọn ít nhất một phạm vi đồng bộ (scope).');
      return;
    }

    let expiresAt: string | null = null;
    if (expiresAtInput) {
      const parsed = new Date(expiresAtInput);
      if (Number.isNaN(parsed.getTime())) {
        setModalError('Ngày hết hạn không hợp lệ.');
        return;
      }
      expiresAt = parsed.toISOString();
    }

    createKeyMutation.mutate({
      name: keyName.trim(),
      scopes: selectedScopes,
      expiresAt,
    });
  };

  const handleCopyPlaintextKey = async (plaintext: string) => {
    await navigator.clipboard?.writeText(plaintext);
    setCopiedKey(true);
    setTimeout(() => setCopiedKey(false), 2000);
  };

  const handleApplyAuditFilter = (e: React.FormEvent) => {
    e.preventDefault();
    setAppliedFilters({
      actorType: draftActorType.trim(),
      action: draftAction.trim(),
      entityType: draftEntityType.trim(),
    });
  };

  return (
    <div className="space-y-5">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-xl font-bold text-slate-900">Tích hợp API &amp; Nhật ký kiểm toán</h1>
          <p className="text-sm text-slate-500">
            Quản lý khóa đồng bộ POS/ERP bên ngoài theo scope và theo dõi nhật ký thao tác hệ thống.
          </p>
        </div>

        {activeTab === 'keys' && (
          <button
            type="button"
            onClick={openCreateModal}
            className="inline-flex items-center gap-2 rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700"
          >
            <Plus className="h-4 w-4" />
            Tạo API Key
          </button>
        )}
      </div>

      <div role="tablist" className="flex gap-2 border-b border-slate-200">
        <button
          type="button"
          role="tab"
          aria-selected={activeTab === 'keys'}
          onClick={() => setActiveTab('keys')}
          className={`inline-flex items-center gap-2 border-b-2 px-4 py-2.5 text-sm font-semibold transition-colors ${
            activeTab === 'keys'
              ? 'border-brand-600 text-brand-700'
              : 'border-transparent text-slate-500 hover:text-slate-800'
          }`}
        >
          <KeyRound className="h-4 w-4" />
          API Sync Keys
        </button>
        <button
          type="button"
          role="tab"
          aria-selected={activeTab === 'audit'}
          onClick={() => setActiveTab('audit')}
          className={`inline-flex items-center gap-2 border-b-2 px-4 py-2.5 text-sm font-semibold transition-colors ${
            activeTab === 'audit'
              ? 'border-brand-600 text-brand-700'
              : 'border-transparent text-slate-500 hover:text-slate-800'
          }`}
        >
          <ScrollText className="h-4 w-4" />
          Nhật ký kiểm toán
        </button>
      </div>

      {activeTab === 'keys' && (
        <div className="space-y-4">
          {keyError && (
            <div className="rounded-lg border border-red-200 bg-red-50 px-4 py-3 text-sm text-red-700">
              {keyError}
            </div>
          )}

          {createdKey && (
            <div className="rounded-xl border border-emerald-200 bg-emerald-50 p-4">
              <div className="flex items-start justify-between gap-3">
                <div className="space-y-2">
                  <div className="flex items-center gap-2 text-sm font-semibold text-emerald-900">
                    <ShieldAlert className="h-4 w-4" />
                    Đã tạo API Key "{createdKey.name}" — Chỉ hiển thị một lần duy nhất!
                  </div>
                  <p className="text-xs text-emerald-800">
                    Hãy sao chép và lưu khóa này vào hệ thống POS/ERP của bạn ngay bây giờ. Vì lý do bảo mật,
                    hệ thống chỉ lưu mã băm SHA-256 và không thể hiển thị lại khóa đầy đủ.
                  </p>
                  <div className="flex flex-wrap items-center gap-2">
                    <code className="rounded border border-emerald-200 bg-white px-3 py-1.5 font-mono text-xs text-slate-900 select-all">
                      {createdKey.plaintextKey}
                    </code>
                    <button
                      type="button"
                      onClick={() => handleCopyPlaintextKey(createdKey.plaintextKey)}
                      className="inline-flex items-center gap-1.5 rounded-lg bg-emerald-700 px-3 py-1.5 text-xs font-medium text-white hover:bg-emerald-800"
                    >
                      <Copy className="h-3.5 w-3.5" />
                      {copiedKey ? 'Đã sao chép!' : 'Sao chép API Key'}
                    </button>
                  </div>
                </div>
                <button
                  type="button"
                  aria-label="Đóng thông báo API Key"
                  onClick={() => setCreatedKey(null)}
                  className="text-emerald-700 hover:text-emerald-900"
                >
                  <X className="h-4 w-4" />
                </button>
              </div>
            </div>
          )}

          <div className="overflow-hidden rounded-xl border border-slate-200 bg-white">
            <div className="overflow-x-auto">
              <table className="min-w-full divide-y divide-slate-200 text-sm">
                <thead className="bg-slate-50 text-left text-xs font-semibold uppercase tracking-wider text-slate-500">
                  <tr>
                    <th className="px-4 py-3">Tên khóa</th>
                    <th className="px-4 py-3">Tiền tố (Prefix)</th>
                    <th className="px-4 py-3">Phạm vi (Scopes)</th>
                    <th className="px-4 py-3">Trạng thái</th>
                    <th className="px-4 py-3">Lần dùng cuối</th>
                    <th className="px-4 py-3">Hết hạn</th>
                    <th className="px-4 py-3 text-right">Thao tác</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-slate-200">
                  {keysQuery.isLoading ? (
                    <tr>
                      <td colSpan={7} className="px-4 py-8 text-center text-slate-500">
                        Đang tải danh sách API Sync Keys...
                      </td>
                    </tr>
                  ) : (keysQuery.data?.length ?? 0) === 0 ? (
                    <tr>
                      <td colSpan={7} className="px-4 py-8 text-center text-slate-500">
                        Chưa có API Sync Key nào. Nhấn &quot;Tạo API Key&quot; để cấp khóa tích hợp POS/ERP.
                      </td>
                    </tr>
                  ) : (
                    keysQuery.data?.map((key) => {
                      const status = getKeyStatusBadge(key);
                      return (
                        <tr key={key.id} className="hover:bg-slate-50">
                          <td className="px-4 py-3 font-medium text-slate-900">{key.name}</td>
                          <td className="px-4 py-3">
                            <code className="rounded bg-slate-100 px-2 py-0.5 font-mono text-xs text-slate-700">
                              {key.keyPrefix}...
                            </code>
                          </td>
                          <td className="px-4 py-3">
                            <div className="flex flex-wrap gap-1">
                              {key.scopes.map((scope) => (
                                <span
                                  key={scope}
                                  className="rounded-md bg-brand-50 px-2 py-0.5 font-mono text-xs font-medium text-brand-700"
                                >
                                  {scope}
                                </span>
                              ))}
                            </div>
                          </td>
                          <td className="px-4 py-3">
                            <span
                              className={`inline-flex rounded-full px-2.5 py-0.5 text-xs font-medium ${status.className}`}
                            >
                              {status.label}
                            </span>
                          </td>
                          <td className="px-4 py-3 text-slate-500">{formatDateTime(key.lastUsedAt)}</td>
                          <td className="px-4 py-3 text-slate-500">
                            {key.expiresAt ? formatDateTime(key.expiresAt) : 'Không giới hạn'}
                          </td>
                          <td className="px-4 py-3 text-right">
                            {!key.revokedAt && (
                              <button
                                type="button"
                                disabled={revokeKeyMutation.isPending}
                                onClick={() => revokeKeyMutation.mutate(key.id)}
                                className="inline-flex items-center gap-1 rounded-lg border border-red-200 px-2.5 py-1 text-xs font-medium text-red-700 hover:bg-red-50"
                              >
                                <Trash2 className="h-3.5 w-3.5" />
                                Thu hồi
                              </button>
                            )}
                          </td>
                        </tr>
                      );
                    })
                  )}
                </tbody>
              </table>
            </div>
          </div>
        </div>
      )}

      {activeTab === 'audit' && (
        <div className="space-y-4">
          <form
            onSubmit={handleApplyAuditFilter}
            className="grid grid-cols-1 gap-3 rounded-xl border border-slate-200 bg-white p-4 sm:grid-cols-4"
          >
            <div>
              <label htmlFor="audit-actor-type" className="mb-1 block text-xs font-medium text-slate-700">
                Loại tác nhân
              </label>
              <select
                id="audit-actor-type"
                value={draftActorType}
                onChange={(e) => setDraftActorType(e.target.value)}
                className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
              >
                {ACTOR_TYPE_OPTIONS.map((opt) => (
                  <option key={opt.value} value={opt.value}>
                    {opt.label}
                  </option>
                ))}
              </select>
            </div>
            <div>
              <label htmlFor="audit-action" className="mb-1 block text-xs font-medium text-slate-700">
                Hành động
              </label>
              <input
                id="audit-action"
                type="text"
                value={draftAction}
                onChange={(e) => setDraftAction(e.target.value)}
                placeholder="VD: ExternalSync.Orders"
                className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
              />
            </div>
            <div>
              <label htmlFor="audit-entity-type" className="mb-1 block text-xs font-medium text-slate-700">
                Đối tượng
              </label>
              <input
                id="audit-entity-type"
                type="text"
                value={draftEntityType}
                onChange={(e) => setDraftEntityType(e.target.value)}
                placeholder="VD: SalesOrder"
                className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
              />
            </div>
            <div className="flex items-end">
              <button
                type="submit"
                className="w-full rounded-lg bg-slate-900 px-4 py-2 text-sm font-semibold text-white hover:bg-slate-800"
              >
                Lọc nhật ký
              </button>
            </div>
          </form>

          <div className="overflow-hidden rounded-xl border border-slate-200 bg-white">
            <div className="overflow-x-auto">
              <table className="min-w-full divide-y divide-slate-200 text-sm">
                <thead className="bg-slate-50 text-left text-xs font-semibold uppercase tracking-wider text-slate-500">
                  <tr>
                    <th className="px-4 py-3">Thời gian</th>
                    <th className="px-4 py-3">Tác nhân</th>
                    <th className="px-4 py-3">Hành động</th>
                    <th className="px-4 py-3">Đối tượng</th>
                    <th className="px-4 py-3">Tóm tắt dữ liệu</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-slate-200">
                  {auditQuery.isLoading ? (
                    <tr>
                      <td colSpan={5} className="px-4 py-8 text-center text-slate-500">
                        Đang tải nhật ký kiểm toán...
                      </td>
                    </tr>
                  ) : auditQuery.isError ? (
                    <tr>
                      <td colSpan={5} className="px-4 py-8 text-center text-red-600">
                        Không thể tải nhật ký kiểm toán.
                      </td>
                    </tr>
                  ) : (auditQuery.data?.length ?? 0) === 0 ? (
                    <tr>
                      <td colSpan={5} className="px-4 py-8 text-center text-slate-500">
                        Không có bản ghi nhật ký phù hợp bộ lọc.
                      </td>
                    </tr>
                  ) : (
                    auditQuery.data?.map((log) => (
                      <tr key={log.id} className="hover:bg-slate-50">
                        <td className="whitespace-nowrap px-4 py-3 text-slate-600">
                          {formatDateTime(log.occurredAt)}
                        </td>
                        <td className="px-4 py-3">
                          <span className="inline-flex rounded-full bg-slate-100 px-2.5 py-0.5 text-xs font-medium text-slate-700">
                            {log.actorType}
                          </span>
                        </td>
                        <td className="px-4 py-3 font-mono text-xs font-semibold text-slate-900">
                          {log.action}
                        </td>
                        <td className="px-4 py-3 text-slate-700">
                          <div>{log.entityType}</div>
                          {log.entityId && (
                            <div className="font-mono text-[11px] text-slate-400">{log.entityId}</div>
                          )}
                        </td>
                        <td className="max-w-md truncate px-4 py-3 font-mono text-xs text-slate-600">
                          {summarizePayload(log.payloadBeforeJson, log.payloadAfterJson)}
                        </td>
                      </tr>
                    ))
                  )}
                </tbody>
              </table>
            </div>
          </div>
        </div>
      )}

      {showCreateModal && (
        <div
          role="dialog"
          aria-modal="true"
          aria-labelledby="create-api-key-title"
          className="fixed inset-0 z-50 flex items-center justify-center bg-slate-900/50 p-4"
        >
          <div className="w-full max-w-md rounded-2xl bg-white p-6 shadow-xl">
            <div className="mb-4 flex items-center justify-between">
              <h2 id="create-api-key-title" className="text-lg font-bold text-slate-900">
                Tạo API Sync Key mới
              </h2>
              <button
                type="button"
                aria-label="Đóng hộp thoại"
                onClick={closeCreateModal}
                className="text-slate-400 hover:text-slate-600"
              >
                <X className="h-5 w-5" />
              </button>
            </div>

            {modalError && (
              <div
                role="alert"
                className="mb-4 rounded-lg border border-red-200 bg-red-50 px-3 py-2.5 text-sm text-red-700"
              >
                {modalError}
              </div>
            )}

            <form onSubmit={handleCreateSubmit} className="space-y-4">
              <div>
                <label htmlFor="api-key-name" className="mb-1 block text-xs font-medium text-slate-700">
                  Tên khóa tích hợp *
                </label>
                <input
                  id="api-key-name"
                  type="text"
                  required
                  value={keyName}
                  onChange={(e) => setKeyName(e.target.value)}
                  placeholder="VD: KiotViet POS Sync"
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                />
              </div>

              <div>
                <span className="mb-1.5 block text-xs font-medium text-slate-700">
                  Phạm vi đồng bộ (Scopes) *
                </span>
                <div className="space-y-2 rounded-lg border border-slate-200 p-3">
                  {ALL_SYNC_SCOPES.map((scope) => (
                    <label
                      key={scope.value}
                      className="flex cursor-pointer items-start gap-2.5 text-sm text-slate-800"
                    >
                      <input
                        type="checkbox"
                        checked={selectedScopes.includes(scope.value)}
                        onChange={() => toggleScope(scope.value)}
                        className="mt-0.5 rounded border-slate-300 text-brand-600"
                      />
                      <span>
                        <span className="font-mono text-xs font-semibold text-slate-900">
                          {scope.label}
                        </span>
                        <span className="block text-xs text-slate-500">{scope.description}</span>
                      </span>
                    </label>
                  ))}
                </div>
              </div>

              <div>
                <label htmlFor="api-key-expiry" className="mb-1 block text-xs font-medium text-slate-700">
                  Ngày hết hạn (tùy chọn)
                </label>
                <input
                  id="api-key-expiry"
                  type="datetime-local"
                  value={expiresAtInput}
                  onChange={(e) => setExpiresAtInput(e.target.value)}
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                />
              </div>

              <div className="flex justify-end gap-2 pt-2">
                <button
                  type="button"
                  onClick={closeCreateModal}
                  className="rounded-lg border border-slate-300 px-4 py-2 text-sm font-medium text-slate-700"
                >
                  Hủy
                </button>
                <button
                  type="submit"
                  disabled={createKeyMutation.isPending}
                  className="rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700"
                >
                  {createKeyMutation.isPending ? 'Đang tạo...' : 'Xác nhận tạo'}
                </button>
              </div>
            </form>
          </div>
        </div>
      )}
    </div>
  );
}
