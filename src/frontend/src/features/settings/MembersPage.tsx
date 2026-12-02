import React, { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Copy, UserPlus, UserX, X } from 'lucide-react';
import { apiClient, ApiError } from '../../shared/api/apiClient';
import type { InviteMemberResponse, WorkspaceMemberDto, WorkspaceRole } from '../../shared/api/types';
import { formatDateTime, getRoleLabel } from '../../shared/utils/format';

const ASSIGNABLE_ROLES: WorkspaceRole[] = ['Owner', 'Accountant', 'WarehouseManager', 'SalesStaff'];

export function MembersPage() {
  const queryClient = useQueryClient();
  const [showInvite, setShowInvite] = useState(false);
  const [inviteEmail, setInviteEmail] = useState('');
  const [inviteRole, setInviteRole] = useState<WorkspaceRole>('SalesStaff');
  const [latestInvite, setLatestInvite] = useState<InviteMemberResponse | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [copied, setCopied] = useState(false);

  const membersQuery = useQuery({
    queryKey: ['workspace', 'members'],
    queryFn: () => apiClient.get<WorkspaceMemberDto[]>('/api/v1/workspace/members'),
  });

  const inviteMutation = useMutation({
    mutationFn: (payload: { email: string; role: WorkspaceRole }) =>
      apiClient.post<InviteMemberResponse>('/api/v1/workspace/invitations', payload),
    onSuccess: (res) => {
      setShowInvite(false);
      setLatestInvite(res);
      setInviteEmail('');
      setError(null);
    },
    onError: (err) => {
      setError(err instanceof ApiError ? err.message : 'Không thể gửi lời mời.');
    },
  });

  const roleMutation = useMutation({
    mutationFn: ({ membershipId, role }: { membershipId: string; role: WorkspaceRole }) =>
      apiClient.patch<WorkspaceMemberDto>(`/api/v1/workspace/members/${membershipId}/role`, { role }),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['workspace', 'members'] });
      setError(null);
    },
    onError: (err) => {
      setError(err instanceof ApiError ? err.message : 'Không thể đổi vai trò thành viên.');
    },
  });

  const revokeMutation = useMutation({
    mutationFn: (membershipId: string) =>
      apiClient.delete(`/api/v1/workspace/members/${membershipId}`),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['workspace', 'members'] });
      setError(null);
    },
    onError: (err) => {
      setError(err instanceof ApiError ? err.message : 'Không thể thu hồi quyền thành viên.');
    },
  });

  const handleInviteSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    setError(null);
    inviteMutation.mutate({ email: inviteEmail.trim(), role: inviteRole });
  };

  const handleCopyLink = async (token: string) => {
    const url = `${window.location.origin}/accept-invitation?token=${encodeURIComponent(token)}`;
    await navigator.clipboard?.writeText(url);
    setCopied(true);
    setTimeout(() => setCopied(false), 2000);
  };

  return (
    <div className="space-y-5">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-xl font-bold text-slate-900">Thành viên &amp; Phân quyền Workspace</h1>
          <p className="text-sm text-slate-500">
            Quản lý nhân sự truy cập workspace và phân quyền RBAC theo phòng ban.
          </p>
        </div>
        <button
          type="button"
          onClick={() => {
            setError(null);
            setShowInvite(true);
          }}
          className="inline-flex items-center gap-2 rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700"
        >
          <UserPlus className="h-4 w-4" />
          Mời thành viên
        </button>
      </div>

      {error && (
        <div className="rounded-lg border border-red-200 bg-red-50 px-4 py-3 text-sm text-red-700">
          {error}
        </div>
      )}

      {latestInvite && (
        <div className="rounded-xl border border-emerald-200 bg-emerald-50 p-4">
          <div className="flex items-start justify-between gap-3">
            <div>
              <h2 className="text-sm font-semibold text-emerald-900">
                Đã tạo lời mời cho {latestInvite.email} ({getRoleLabel(latestInvite.role)})
              </h2>
              <div className="mt-2 flex flex-wrap items-center gap-2">
                <code className="rounded border border-emerald-200 bg-white px-2.5 py-1 font-mono text-xs text-slate-800">
                  {latestInvite.inviteToken}
                </code>
                <button
                  type="button"
                  onClick={() => handleCopyLink(latestInvite.inviteToken)}
                  className="inline-flex items-center gap-1 rounded-lg bg-emerald-700 px-3 py-1 text-xs font-medium text-white hover:bg-emerald-800"
                >
                  <Copy className="h-3.5 w-3.5" />
                  {copied ? 'Đã sao chép!' : 'Sao chép link mời'}
                </button>
              </div>
            </div>
            <button type="button" onClick={() => setLatestInvite(null)} className="text-emerald-700">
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
                <th className="px-4 py-3">Thành viên</th>
                <th className="px-4 py-3">Vai trò</th>
                <th className="px-4 py-3">Trạng thái</th>
                <th className="px-4 py-3">Ngày tham gia</th>
                <th className="px-4 py-3 text-right">Thao tác</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-slate-200">
              {membersQuery.isLoading ? (
                <tr>
                  <td colSpan={5} className="px-4 py-8 text-center text-slate-500">
                    Đang tải danh sách thành viên...
                  </td>
                </tr>
              ) : (membersQuery.data?.length ?? 0) === 0 ? (
                <tr>
                  <td colSpan={5} className="px-4 py-8 text-center text-slate-500">
                    Chưa có thành viên nào.
                  </td>
                </tr>
              ) : (
                membersQuery.data?.map((member) => (
                  <tr key={member.membershipId} className="hover:bg-slate-50">
                    <td className="px-4 py-3">
                      <div className="font-medium text-slate-900">{member.fullName}</div>
                      <div className="text-xs text-slate-500">{member.email}</div>
                    </td>
                    <td className="px-4 py-3">
                      <select
                        aria-label={`Vai trò của ${member.fullName}`}
                        value={member.role}
                        disabled={member.status !== 'Active' || roleMutation.isPending}
                        onChange={(e) =>
                          roleMutation.mutate({
                            membershipId: member.membershipId,
                            role: e.target.value as WorkspaceRole,
                          })
                        }
                        className="rounded-lg border border-slate-200 bg-white px-2.5 py-1 text-xs font-medium text-slate-800"
                      >
                        {ASSIGNABLE_ROLES.map((r) => (
                          <option key={r} value={r}>
                            {getRoleLabel(r)}
                          </option>
                        ))}
                      </select>
                    </td>
                    <td className="px-4 py-3">
                      <span
                        className={`inline-flex rounded-full px-2.5 py-0.5 text-xs font-medium ${
                          member.status === 'Active'
                            ? 'bg-emerald-100 text-emerald-700'
                            : 'bg-slate-200 text-slate-600'
                        }`}
                      >
                        {member.status === 'Active' ? 'Đang hoạt động' : 'Đã thu hồi'}
                      </span>
                    </td>
                    <td className="px-4 py-3 text-slate-500">{formatDateTime(member.createdAt)}</td>
                    <td className="px-4 py-3 text-right">
                      {member.status === 'Active' && (
                        <button
                          type="button"
                          disabled={revokeMutation.isPending}
                          onClick={() => revokeMutation.mutate(member.membershipId)}
                          className="inline-flex items-center gap-1 rounded-lg border border-red-200 px-2.5 py-1 text-xs font-medium text-red-700 hover:bg-red-50"
                        >
                          <UserX className="h-3.5 w-3.5" />
                          Thu hồi
                        </button>
                      )}
                    </td>
                  </tr>
                ))
              )}
            </tbody>
          </table>
        </div>
      </div>

      {showInvite && (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-slate-900/50 p-4">
          <div className="w-full max-w-md rounded-2xl bg-white p-6 shadow-xl">
            <div className="mb-4 flex items-center justify-between">
              <h2 className="text-lg font-bold text-slate-900">Mời thành viên mới</h2>
              <button type="button" onClick={() => setShowInvite(false)} className="text-slate-400">
                <X className="h-5 w-5" />
              </button>
            </div>
            <form onSubmit={handleInviteSubmit} className="space-y-4">
              <div>
                <label className="mb-1 block text-xs font-medium text-slate-700">Email nhân sự *</label>
                <input
                  type="email"
                  required
                  value={inviteEmail}
                  onChange={(e) => setInviteEmail(e.target.value)}
                  placeholder="nhanvien@congty.vn"
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                />
              </div>
              <div>
                <label className="mb-1 block text-xs font-medium text-slate-700">Vai trò *</label>
                <select
                  value={inviteRole}
                  onChange={(e) => setInviteRole(e.target.value as WorkspaceRole)}
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                >
                  {ASSIGNABLE_ROLES.map((r) => (
                    <option key={r} value={r}>
                      {getRoleLabel(r)}
                    </option>
                  ))}
                </select>
              </div>
              <div className="flex justify-end gap-2">
                <button
                  type="button"
                  onClick={() => setShowInvite(false)}
                  className="rounded-lg border border-slate-300 px-4 py-2 text-sm font-medium text-slate-700"
                >
                  Hủy
                </button>
                <button
                  type="submit"
                  disabled={inviteMutation.isPending}
                  className="rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700"
                >
                  {inviteMutation.isPending ? 'Đang gửi...' : 'Tạo lời mời'}
                </button>
              </div>
            </form>
          </div>
        </div>
      )}
    </div>
  );
}
