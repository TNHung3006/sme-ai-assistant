import { Link } from 'react-router-dom';
import { Package, Settings, ShieldCheck, ShoppingCart, Truck } from 'lucide-react';
import { useAuth } from '../../app/AuthContext';
import { getRoleLabel } from '../../shared/utils/format';

export function DashboardPage() {
  const { user, tenantId, role, workspaces, isPlatformAdmin } = useAuth();
  const activeWorkspace = workspaces.find((w) => w.tenantId === tenantId);

  const cards = [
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

      <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-3">
        {cards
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
