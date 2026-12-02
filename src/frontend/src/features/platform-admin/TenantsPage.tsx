import React, { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Copy, Plus, Power, SlidersHorizontal, X } from 'lucide-react';
import { apiClient, ApiError } from '../../shared/api/apiClient';
import type {
  ProvisionTenantRequest,
  ProvisionTenantResponse,
  TenantDto,
} from '../../shared/api/types';
import { formatDateTime, formatNumber } from '../../shared/utils/format';

export function TenantsPage() {
  const queryClient = useQueryClient();
  const [showCreate, setShowCreate] = useState(false);
  const [createdInvite, setCreatedInvite] = useState<ProvisionTenantResponse | null>(null);
  const [editingQuotaTenant, setEditingQuotaTenant] = useState<TenantDto | null>(null);
  const [quotaInput, setQuotaInput] = useState('');
  const [actionError, setActionError] = useState<string | null>(null);
  const [copied, setCopied] = useState(false);

  const [form, setForm] = useState<ProvisionTenantRequest>({
    name: '',
    slug: '',
    plan: 'Pro',
    timezone: 'Asia/Ho_Chi_Minh',
    currencyCode: 'VND',
    replyToEmail: '',
    monthlyTokenQuota: 1_000_000,
    ownerEmail: '',
    warehousePrMaxQtyLimit: 100,
  });

  const tenantsQuery = useQuery({
    queryKey: ['admin', 'tenants'],
    queryFn: () => apiClient.get<TenantDto[]>('/api/v1/admin/tenants'),
  });

  const provisionMutation = useMutation({
    mutationFn: (payload: ProvisionTenantRequest) =>
      apiClient.post<ProvisionTenantResponse>('/api/v1/admin/tenants', payload),
    onSuccess: (res) => {
      queryClient.invalidateQueries({ queryKey: ['admin', 'tenants'] });
      setShowCreate(false);
      setCreatedInvite(res);
      setActionError(null);
      setForm({
        name: '',
        slug: '',
        plan: 'Pro',
        timezone: 'Asia/Ho_Chi_Minh',
        currencyCode: 'VND',
        replyToEmail: '',
        monthlyTokenQuota: 1_000_000,
        ownerEmail: '',
        warehousePrMaxQtyLimit: 100,
      });
    },
    onError: (err) => {
      setActionError(err instanceof ApiError ? err.message : 'Không thể tạo workspace.');
    },
  });

  const quotaMutation = useMutation({
    mutationFn: ({ id, monthlyTokenQuota }: { id: string; monthlyTokenQuota: number }) =>
      apiClient.patch<TenantDto>(`/api/v1/admin/tenants/${id}/quota`, { monthlyTokenQuota }),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['admin', 'tenants'] });
      setEditingQuotaTenant(null);
      setActionError(null);
    },
    onError: (err) => {
      setActionError(err instanceof ApiError ? err.message : 'Không thể cập nhật hạn mức token.');
    },
  });

  const toggleStatusMutation = useMutation({
    mutationFn: ({ id, isActive }: { id: string; isActive: boolean }) =>
      apiClient.patch<TenantDto>(`/api/v1/admin/tenants/${id}/status`, { isActive }),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['admin', 'tenants'] });
      setActionError(null);
    },
    onError: (err) => {
      setActionError(err instanceof ApiError ? err.message : 'Không thể cập nhật trạng thái.');
    },
  });

  const handleProvision = (e: React.FormEvent) => {
    e.preventDefault();
    setActionError(null);
    provisionMutation.mutate({
      ...form,
      name: form.name.trim(),
      slug: form.slug.trim().toLowerCase(),
      ownerEmail: form.ownerEmail.trim(),
      replyToEmail: form.replyToEmail?.trim() || form.ownerEmail.trim(),
    });
  };

  const handleCopyInvite = async (token: string) => {
    const url = `${window.location.origin}/accept-invitation?token=${encodeURIComponent(token)}`;
    await navigator.clipboard?.writeText(url);
    setCopied(true);
    setTimeout(() => setCopied(false), 2000);
  };

  return (
    <div className="space-y-5">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-xl font-bold text-slate-900">Quản trị nền tảng — Workspaces (Tenants)</h1>
          <p className="text-sm text-slate-500">
            Khởi tạo doanh nghiệp SME mới, điều chỉnh hạn mức token AI và kích hoạt/tạm ngưng workspace.
          </p>
        </div>
        <button
          type="button"
          onClick={() => {
            setActionError(null);
            setShowCreate(true);
          }}
          className="inline-flex items-center gap-2 rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700"
        >
          <Plus className="h-4 w-4" />
          Tạo Workspace mới
        </button>
      </div>

      {actionError && (
        <div className="rounded-lg border border-red-200 bg-red-50 px-4 py-3 text-sm text-red-700">
          {actionError}
        </div>
      )}

      {createdInvite && (
        <div className="rounded-xl border border-emerald-200 bg-emerald-50 p-4">
          <div className="flex items-start justify-between gap-3">
            <div>
              <h2 className="text-sm font-semibold text-emerald-900">
                Đã khởi tạo workspace "{createdInvite.tenant.name}"
              </h2>
              <p className="mt-1 text-xs text-emerald-800">
                Gửi mã mời dưới đây cho Chủ doanh nghiệp ({createdInvite.ownerInvitation.email}):
              </p>
              <div className="mt-2 flex flex-wrap items-center gap-2">
                <code className="rounded bg-white px-2.5 py-1 text-xs font-mono text-slate-800 border border-emerald-200">
                  {createdInvite.ownerInvitation.inviteToken}
                </code>
                <button
                  type="button"
                  onClick={() => handleCopyInvite(createdInvite.ownerInvitation.inviteToken)}
                  className="inline-flex items-center gap-1 rounded-lg bg-emerald-700 px-3 py-1 text-xs font-medium text-white hover:bg-emerald-800"
                >
                  <Copy className="h-3.5 w-3.5" />
                  {copied ? 'Đã sao chép link!' : 'Sao chép link kích hoạt'}
                </button>
              </div>
            </div>
            <button
              type="button"
              onClick={() => setCreatedInvite(null)}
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
                <th className="px-4 py-3">Doanh nghiệp</th>
                <th className="px-4 py-3">Gói</th>
                <th className="px-4 py-3">Hạn mức Token/tháng</th>
                <th className="px-4 py-3">Trạng thái</th>
                <th className="px-4 py-3">Ngày tạo</th>
                <th className="px-4 py-3 text-right">Thao tác</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-slate-200">
              {tenantsQuery.isLoading ? (
                <tr>
                  <td colSpan={6} className="px-4 py-8 text-center text-slate-500">
                    Đang tải danh sách workspace...
                  </td>
                </tr>
              ) : (tenantsQuery.data?.length ?? 0) === 0 ? (
                <tr>
                  <td colSpan={6} className="px-4 py-8 text-center text-slate-500">
                    Chưa có workspace nào.
                  </td>
                </tr>
              ) : (
                tenantsQuery.data?.map((tenant) => (
                  <tr key={tenant.id} className="hover:bg-slate-50">
                    <td className="px-4 py-3">
                      <div className="font-medium text-slate-900">{tenant.name}</div>
                      <div className="text-xs text-slate-500">{tenant.slug}</div>
                    </td>
                    <td className="px-4 py-3 text-slate-700">{tenant.plan}</td>
                    <td className="px-4 py-3 font-medium text-slate-800">
                      {formatNumber(tenant.monthlyTokenQuota)}
                    </td>
                    <td className="px-4 py-3">
                      <span
                        className={`inline-flex rounded-full px-2.5 py-0.5 text-xs font-medium ${
                          tenant.isActive
                            ? 'bg-emerald-100 text-emerald-700'
                            : 'bg-slate-200 text-slate-600'
                        }`}
                      >
                        {tenant.isActive ? 'Đang hoạt động' : 'Tạm ngưng'}
                      </span>
                    </td>
                    <td className="px-4 py-3 text-slate-500">{formatDateTime(tenant.createdAt)}</td>
                    <td className="px-4 py-3 text-right">
                      <div className="inline-flex items-center gap-2">
                        <button
                          type="button"
                          onClick={() => {
                            setEditingQuotaTenant(tenant);
                            setQuotaInput(String(tenant.monthlyTokenQuota));
                          }}
                          className="inline-flex items-center gap-1 rounded-lg border border-slate-200 px-2.5 py-1 text-xs font-medium text-slate-700 hover:bg-slate-100"
                        >
                          <SlidersHorizontal className="h-3.5 w-3.5" />
                          Sửa Quota
                        </button>
                        <button
                          type="button"
                          disabled={toggleStatusMutation.isPending}
                          onClick={() =>
                            toggleStatusMutation.mutate({ id: tenant.id, isActive: !tenant.isActive })
                          }
                          className={`inline-flex items-center gap-1 rounded-lg px-2.5 py-1 text-xs font-medium ${
                            tenant.isActive
                              ? 'border border-red-200 text-red-700 hover:bg-red-50'
                              : 'border border-emerald-200 text-emerald-700 hover:bg-emerald-50'
                          }`}
                        >
                          <Power className="h-3.5 w-3.5" />
                          {tenant.isActive ? 'Tạm ngưng' : 'Kích hoạt'}
                        </button>
                      </div>
                    </td>
                  </tr>
                ))
              )}
            </tbody>
          </table>
        </div>
      </div>

      {showCreate && (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-slate-900/50 p-4">
          <div className="w-full max-w-lg rounded-2xl bg-white p-6 shadow-xl">
            <div className="mb-4 flex items-center justify-between">
              <h2 className="text-lg font-bold text-slate-900">Khởi tạo Workspace SME</h2>
              <button type="button" onClick={() => setShowCreate(false)} className="text-slate-400 hover:text-slate-600">
                <X className="h-5 w-5" />
              </button>
            </div>
            <form onSubmit={handleProvision} className="space-y-3.5">
              <div className="grid gap-3 sm:grid-cols-2">
                <div>
                  <label className="mb-1 block text-xs font-medium text-slate-700">Tên doanh nghiệp *</label>
                  <input
                    required
                    value={form.name}
                    onChange={(e) => setForm({ ...form, name: e.target.value })}
                    placeholder="Công ty TNHH Minh Phát"
                    className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                  />
                </div>
                <div>
                  <label className="mb-1 block text-xs font-medium text-slate-700">Slug định danh *</label>
                  <input
                    required
                    value={form.slug}
                    onChange={(e) => setForm({ ...form, slug: e.target.value })}
                    placeholder="minh-phat"
                    className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                  />
                </div>
              </div>

              <div>
                <label className="mb-1 block text-xs font-medium text-slate-700">Email Chủ doanh nghiệp (Owner) *</label>
                <input
                  type="email"
                  required
                  value={form.ownerEmail}
                  onChange={(e) => setForm({ ...form, ownerEmail: e.target.value })}
                  placeholder="owner@minhphat.vn"
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                />
              </div>

              <div className="grid gap-3 sm:grid-cols-3">
                <div>
                  <label className="mb-1 block text-xs font-medium text-slate-700">Gói dịch vụ</label>
                  <select
                    value={form.plan}
                    onChange={(e) => setForm({ ...form, plan: e.target.value })}
                    className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                  >
                    <option value="Starter">Starter</option>
                    <option value="Pro">Pro</option>
                    <option value="Enterprise">Enterprise</option>
                  </select>
                </div>
                <div>
                  <label className="mb-1 block text-xs font-medium text-slate-700">Quota Token/tháng</label>
                  <input
                    type="number"
                    min={1000}
                    required
                    value={form.monthlyTokenQuota ?? 1000000}
                    onChange={(e) => setForm({ ...form, monthlyTokenQuota: Number(e.target.value) })}
                    className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                  />
                </div>
                <div>
                  <label className="mb-1 block text-xs font-medium text-slate-700">Giới hạn PR Thủ kho</label>
                  <input
                    type="number"
                    min={1}
                    value={form.warehousePrMaxQtyLimit ?? ''}
                    onChange={(e) =>
                      setForm({
                        ...form,
                        warehousePrMaxQtyLimit: e.target.value ? Number(e.target.value) : null,
                      })
                    }
                    className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                  />
                </div>
              </div>

              <div className="flex justify-end gap-2 pt-2">
                <button
                  type="button"
                  onClick={() => setShowCreate(false)}
                  className="rounded-lg border border-slate-300 px-4 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50"
                >
                  Hủy
                </button>
                <button
                  type="submit"
                  disabled={provisionMutation.isPending}
                  className="rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700 disabled:opacity-60"
                >
                  {provisionMutation.isPending ? 'Đang khởi tạo...' : 'Khởi tạo Workspace'}
                </button>
              </div>
            </form>
          </div>
        </div>
      )}

      {editingQuotaTenant && (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-slate-900/50 p-4">
          <div className="w-full max-w-sm rounded-2xl bg-white p-6 shadow-xl">
            <h2 className="text-base font-bold text-slate-900">
              Cập nhật Token Quota — {editingQuotaTenant.name}
            </h2>
            <form
              onSubmit={(e) => {
                e.preventDefault();
                quotaMutation.mutate({
                  id: editingQuotaTenant.id,
                  monthlyTokenQuota: Number(quotaInput),
                });
              }}
              className="mt-4 space-y-4"
            >
              <div>
                <label className="mb-1 block text-xs font-medium text-slate-700">Hạn mức Token / tháng</label>
                <input
                  type="number"
                  min={1}
                  required
                  value={quotaInput}
                  onChange={(e) => setQuotaInput(e.target.value)}
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                />
              </div>
              <div className="flex justify-end gap-2">
                <button
                  type="button"
                  onClick={() => setEditingQuotaTenant(null)}
                  className="rounded-lg border border-slate-300 px-3 py-1.5 text-sm text-slate-700"
                >
                  Hủy
                </button>
                <button
                  type="submit"
                  disabled={quotaMutation.isPending}
                  className="rounded-lg bg-brand-600 px-4 py-1.5 text-sm font-semibold text-white hover:bg-brand-700"
                >
                  Lưu thay đổi
                </button>
              </div>
            </form>
          </div>
        </div>
      )}
    </div>
  );
}
