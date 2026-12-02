import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import {
  AlertTriangle,
  ArrowRight,
  CheckSquare,
  Clock,
  FileWarning,
  Package,
  PackageX,
  Settings,
  ShieldCheck,
  ShoppingCart,
  TrendingUp,
  Truck,
} from 'lucide-react';
import { useAuth } from '../../app/AuthContext';
import { apiClient } from '../../shared/api/apiClient';
import type { DashboardSummaryDto } from '../../shared/api/types';
import { formatDateTime, formatNumber, formatVnd, getRoleLabel } from '../../shared/utils/format';

function severityBadge(severity: string) {
  switch (severity) {
    case 'Critical':
      return { label: 'Nghiêm trọng', classes: 'bg-red-100 text-red-700 border-red-200' };
    case 'Warning':
      return { label: 'Cảnh báo', classes: 'bg-amber-100 text-amber-800 border-amber-200' };
    default:
      return { label: 'Thông tin', classes: 'bg-sky-100 text-sky-700 border-sky-200' };
  }
}

export function DashboardPage() {
  const { user, tenantId, role, workspaces, isPlatformAdmin } = useAuth();
  const activeWorkspace = workspaces.find((w) => w.tenantId === tenantId);

  const summaryQuery = useQuery({
    queryKey: ['dashboard', 'summary', tenantId, role],
    queryFn: () => apiClient.get<DashboardSummaryDto>('/api/v1/dashboard/summary'),
    enabled: Boolean(tenantId),
  });

  const summary = summaryQuery.data;

  const kpiCards = [
    {
      key: 'revenue30d',
      label: 'Doanh thu 30 ngày',
      value: summary?.revenue30d !== null && summary?.revenue30d !== undefined ? formatVnd(summary.revenue30d) : null,
      sub:
        summary?.ordersCount30d !== null && summary?.ordersCount30d !== undefined
          ? `${formatNumber(summary.ordersCount30d)} đơn hàng đã xác nhận`
          : undefined,
      icon: TrendingUp,
      accent: 'bg-emerald-50 text-emerald-700',
    },
    {
      key: 'overdueInvoices',
      label: 'Hóa đơn quá hạn',
      value:
        summary?.overdueInvoicesCount !== null && summary?.overdueInvoicesCount !== undefined
          ? `${formatNumber(summary.overdueInvoicesCount)}`
          : null,
      sub:
        summary?.overdueAmount !== null && summary?.overdueAmount !== undefined
          ? `Công nợ quá hạn: ${formatVnd(summary.overdueAmount)}`
          : undefined,
      icon: FileWarning,
      accent: 'bg-red-50 text-red-700',
    },
    {
      key: 'expiringContracts',
      label: 'Hợp đồng sắp hết hạn (30 ngày)',
      value:
        summary?.expiringContractsCount !== null && summary?.expiringContractsCount !== undefined
          ? `${formatNumber(summary.expiringContractsCount)}`
          : null,
      icon: Clock,
      accent: 'bg-amber-50 text-amber-700',
    },
    {
      key: 'lowStock',
      label: 'Tồn kho thấp',
      value:
        summary?.lowStockCount !== null && summary?.lowStockCount !== undefined
          ? `${formatNumber(summary.lowStockCount)}`
          : null,
      sub: 'SKU dưới hoặc bằng điểm đặt lại',
      icon: Package,
      accent: 'bg-orange-50 text-orange-700',
    },
    {
      key: 'deadStock',
      label: 'Tồn chậm 60 ngày',
      value:
        summary?.deadStockCount !== null && summary?.deadStockCount !== undefined
          ? `${formatNumber(summary.deadStockCount)}`
          : null,
      sub: 'SKU còn tồn chưa phát sinh bán',
      icon: PackageX,
      accent: 'bg-slate-100 text-slate-700',
    },
  ].filter((item) => item.value !== null);

  const quickLinks = [
    {
      title: 'Sản phẩm & Tồn kho',
      desc: 'Quản lý danh mục hàng hóa, định mức tồn kho và nhập dữ liệu Excel/CSV.',
      to: '/erp/products',
      icon: Package,
      visible: Boolean(tenantId),
    },
    {
      title: 'Đơn hàng bán',
      desc: 'Tạo đơn nháp, xác nhận giữ tồn, hoàn tất xuất kho hoặc đồng bộ đơn ngoài.',
      to: '/erp/orders',
      icon: ShoppingCart,
      visible: Boolean(tenantId),
    },
    {
      title: 'Mua hàng & Nhập kho',
      desc: 'Quản lý phiếu đề xuất mua hàng (PR) và phiếu nhập kho (Goods Receipt).',
      to: '/erp/procurement',
      icon: Truck,
      visible: Boolean(tenantId) && (role === 'Owner' || role === 'Accountant' || role === 'WarehouseManager'),
    },
    {
      title: 'Quản lý thành viên',
      desc: 'Mời nhân sự, phân quyền Owner / Kế toán / Thủ kho / Sales.',
      to: '/settings/members',
      icon: Settings,
      visible: Boolean(tenantId) && role === 'Owner',
    },
    {
      title: 'Quản trị nền tảng',
      desc: 'Khởi tạo workspace SME mới, cấp hạn mức token AI và khóa/mở tenant.',
      to: '/admin',
      icon: ShieldCheck,
      visible: isPlatformAdmin,
    },
  ];

  return (
    <div className="space-y-6">
      <div className="rounded-xl border border-slate-200 bg-white p-6">
        <h1 className="text-xl font-bold text-slate-900">
          Xin chào, {user?.fullName ?? 'Người dùng'}
        </h1>
        <p className="mt-1 text-sm text-slate-600">
          {activeWorkspace ? (
            <>
              Workspace hiện tại: <strong className="text-slate-900">{activeWorkspace.tenantName}</strong> — Vai trò:{' '}
              <span className="font-semibold text-brand-700">{getRoleLabel(role)}</span>
            </>
          ) : (
            'Bạn đang đăng nhập ở chế độ Quản trị nền tảng (Platform Admin).'
          )}
        </p>
      </div>

      {Boolean(tenantId) && (
        <>
          {summaryQuery.isLoading ? (
            <div className="rounded-xl border border-slate-200 bg-white p-6 text-sm text-slate-500">
              Đang tải chỉ số vận hành...
            </div>
          ) : summary ? (
            <div className="space-y-6">
              <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-5">
                {kpiCards.map((card) => {
                  const Icon = card.icon;
                  return (
                    <div key={card.key} className="rounded-xl border border-slate-200 bg-white p-4">
                      <div className="flex items-center justify-between">
                        <span className="text-xs font-medium text-slate-500">{card.label}</span>
                        <span className={`flex h-8 w-8 items-center justify-center rounded-lg ${card.accent}`}>
                          <Icon className="h-4 w-4" />
                        </span>
                      </div>
                      <div className="mt-2 text-2xl font-bold text-slate-900">{card.value}</div>
                      {card.sub && <div className="mt-1 text-xs text-slate-500">{card.sub}</div>}
                    </div>
                  );
                })}
              </div>

              <div className="grid gap-6 lg:grid-cols-3">
                <div className="rounded-xl border border-slate-200 bg-white p-5 lg:col-span-2">
                  <div className="mb-4 flex items-center justify-between">
                    <div className="flex items-center gap-2">
                      <AlertTriangle className="h-5 w-5 text-amber-600" />
                      <h2 className="text-base font-semibold text-slate-900">
                        Cảnh báo đang mở ({summary.openAnomaliesCount})
                      </h2>
                    </div>
                    <Link
                      to="/alerts"
                      className="inline-flex items-center gap-1 text-xs font-semibold text-brand-600 hover:text-brand-700"
                    >
                      Xem tất cả cảnh báo
                      <ArrowRight className="h-3.5 w-3.5" />
                    </Link>
                  </div>

                  {summary.topAnomalies.length === 0 ? (
                    <div className="rounded-lg border border-dashed border-slate-200 p-6 text-center text-sm text-slate-500">
                      Hiện chưa có cảnh báo bất thường nào cho vai trò của bạn.
                    </div>
                  ) : (
                    <div className="space-y-3">
                      {summary.topAnomalies.map((item) => {
                        const badge = severityBadge(item.severity);
                        return (
                          <div
                            key={item.id}
                            className="flex flex-col gap-1.5 rounded-lg border border-slate-200 p-3.5 sm:flex-row sm:items-start sm:justify-between"
                          >
                            <div className="min-w-0">
                              <div className="flex flex-wrap items-center gap-2">
                                <span
                                  className={`inline-flex rounded-full border px-2 py-0.5 text-[11px] font-semibold ${badge.classes}`}
                                >
                                  {badge.label}
                                </span>
                                <span className="text-sm font-semibold text-slate-900">{item.title}</span>
                              </div>
                              <p className="mt-1 text-xs text-slate-600">{item.description}</p>
                            </div>
                            <span className="shrink-0 text-[11px] text-slate-400">
                              {formatDateTime(item.detectedAt)}
                            </span>
                          </div>
                        );
                      })}
                    </div>
                  )}
                </div>

                <div className="flex flex-col justify-between rounded-xl border border-slate-200 bg-white p-5">
                  <div>
                    <div className="flex items-center gap-2 text-brand-700">
                      <CheckSquare className="h-5 w-5" />
                      <h2 className="text-base font-semibold text-slate-900">Hàng đợi phê duyệt</h2>
                    </div>
                    <div className="mt-4 text-4xl font-bold text-slate-900">
                      {summary.pendingApprovalsCount}
                    </div>
                    <p className="mt-2 text-sm text-slate-600">
                      Đề xuất hành động đang chờ bạn kiểm tra, chỉnh sửa và phê duyệt thực thi.
                    </p>
                  </div>

                  <Link
                    to="/approvals"
                    className="mt-6 inline-flex w-full items-center justify-center gap-2 rounded-lg bg-brand-600 px-4 py-2.5 text-sm font-semibold text-white transition hover:bg-brand-700"
                  >
                    <span>Mở hàng đợi phê duyệt</span>
                    <ArrowRight className="h-4 w-4" />
                  </Link>
                </div>
              </div>
            </div>
          ) : null}
        </>
      )}

      <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-3">
        {quickLinks
          .filter((c) => c.visible)
          .map((card) => {
            const Icon = card.icon;
            return (
              <Link
                key={card.to}
                to={card.to}
                className="group rounded-xl border border-slate-200 bg-white p-5 transition hover:border-brand-500 hover:shadow-sm"
              >
                <div className="mb-3 flex h-10 w-10 items-center justify-center rounded-lg bg-brand-50 text-brand-600 group-hover:bg-brand-600 group-hover:text-white">
                  <Icon className="h-5 w-5" />
                </div>
                <h2 className="text-base font-semibold text-slate-900">{card.title}</h2>
                <p className="mt-1 text-sm text-slate-500">{card.desc}</p>
              </Link>
            );
          })}
      </div>
    </div>
  );
}

export function FeatureStubPage({
  title,
  phase,
  description,
}: {
  title: string;
  phase: string;
  description: string;
}) {
  return (
    <div className="rounded-xl border border-dashed border-slate-300 bg-white p-10 text-center">
      <span className="inline-flex rounded-full bg-slate-100 px-3 py-1 text-xs font-semibold text-slate-600">
        {phase}
      </span>
      <h1 className="mt-3 text-xl font-bold text-slate-900">{title}</h1>
      <p className="mx-auto mt-2 max-w-lg text-sm text-slate-500">{description}</p>
    </div>
  );
}
