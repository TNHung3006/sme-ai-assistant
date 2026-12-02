import React, { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Check, CheckCircle2, FileSpreadsheet, Plus, X, XCircle } from 'lucide-react';
import { useAuth } from '../../app/AuthContext';
import { apiClient, ApiError } from '../../shared/api/apiClient';
import type {
  CreateSalesOrderRequest,
  CustomerDto,
  ProductDto,
  SalesOrderDto,
} from '../../shared/api/types';
import { formatDate, formatNumber, formatVnd, getOrderStatusLabel } from '../../shared/utils/format';
import { ImportWizardModal } from './ImportWizardModal';

export function OrdersPage() {
  const { role, hasRole, allowedImportEntityTypes } = useAuth();
  const queryClient = useQueryClient();

  const isWarehouse = role === 'WarehouseManager';
  const canSeeMoney = !isWarehouse;
  const canSeeCost = role === 'Owner' || role === 'Accountant';
  const canCreateOrCancel = hasRole('Owner', 'Accountant', 'SalesStaff');
  const canComplete = hasRole('Owner', 'WarehouseManager', 'SalesStaff');
  const canImportOrders = hasRole('Owner', 'Accountant');

  const [showCreate, setShowCreate] = useState(false);
  const [showImport, setShowImport] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [customerId, setCustomerId] = useState('');
  const [productId, setProductId] = useState('');
  const [qty, setQty] = useState(1);

  const ordersQuery = useQuery({
    queryKey: ['erp', 'orders'],
    queryFn: () => apiClient.get<SalesOrderDto[]>('/api/v1/erp/orders'),
  });

  const customersQuery = useQuery({
    queryKey: ['erp', 'customers'],
    queryFn: () => apiClient.get<CustomerDto[]>('/api/v1/erp/customers'),
    enabled: showCreate,
  });

  const productsQuery = useQuery({
    queryKey: ['erp', 'products'],
    queryFn: () => apiClient.get<ProductDto[]>('/api/v1/erp/products'),
    enabled: showCreate,
  });

  const createMutation = useMutation({
    mutationFn: (payload: CreateSalesOrderRequest) =>
      apiClient.post<SalesOrderDto>('/api/v1/erp/orders', payload),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['erp', 'orders'] });
      setShowCreate(false);
      setError(null);
      setQty(1);
    },
    onError: (err) => {
      setError(err instanceof ApiError ? err.message : 'Không thể tạo đơn hàng.');
    },
  });

  const actionMutation = useMutation({
    mutationFn: ({ id, action }: { id: string; action: 'confirm' | 'complete' | 'cancel' }) =>
      apiClient.post<SalesOrderDto>(`/api/v1/erp/orders/${id}/${action}`),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['erp', 'orders'] });
      queryClient.invalidateQueries({ queryKey: ['erp', 'inventory'] });
      setError(null);
    },
    onError: (err) => {
      setError(err instanceof ApiError ? err.message : 'Không thể cập nhật trạng thái đơn hàng.');
    },
  });

  const handleCreateSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    if (!customerId || !productId) {
      setError('Vui lòng chọn khách hàng và sản phẩm.');
      return;
    }
    setError(null);
    createMutation.mutate({
      customerId,
      items: [{ productId, qty }],
    });
  };

  return (
    <div className="space-y-5">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-xl font-bold text-slate-900">Quản lý Đơn hàng bán</h1>
          <p className="text-sm text-slate-500">
            {isWarehouse
              ? 'Theo dõi phiếu xuất kho & danh sách sản phẩm cần giao (chế độ Thủ kho).'
              : 'Quản lý vòng đời đơn hàng bán (Nháp → Xác nhận → Hoàn tất) và đồng bộ đơn ngoài.'}
          </p>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          {canImportOrders && (
            <button
              type="button"
              onClick={() => setShowImport(true)}
              className="inline-flex items-center gap-2 rounded-lg border border-slate-300 bg-white px-3.5 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50"
            >
              <FileSpreadsheet className="h-4 w-4 text-emerald-600" />
              Import Đơn hàng
            </button>
          )}
          {canCreateOrCancel && (
            <button
              type="button"
              onClick={() => {
                setError(null);
                setShowCreate(true);
              }}
              className="inline-flex items-center gap-2 rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700"
            >
              <Plus className="h-4 w-4" />
              Tạo đơn nháp
            </button>
          )}
        </div>
      </div>

      {error && (
        <div className="rounded-lg border border-red-200 bg-red-50 px-4 py-3 text-sm text-red-700">
          {error}
        </div>
      )}

      <div className="overflow-hidden rounded-xl border border-slate-200 bg-white">
        <div className="overflow-x-auto">
          <table className="min-w-full divide-y divide-slate-200 text-sm">
            <thead className="bg-slate-50 text-left text-xs font-semibold uppercase tracking-wider text-slate-500">
              <tr>
                <th className="px-4 py-3">Mã đơn</th>
                <th className="px-4 py-3">Khách hàng</th>
                <th className="px-4 py-3">Ngày đặt</th>
                {!isWarehouse && <th className="px-4 py-3">Nguồn</th>}
                <th className="px-4 py-3">Sản phẩm</th>
                {canSeeMoney && <th className="px-4 py-3 text-right">Tổng tiền</th>}
                {canSeeCost && <th className="px-4 py-3 text-right">Giá vốn</th>}
                <th className="px-4 py-3">Trạng thái</th>
                <th className="px-4 py-3 text-right">Thao tác</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-slate-200">
              {ordersQuery.isLoading ? (
                <tr>
                  <td colSpan={9} className="px-4 py-8 text-center text-slate-500">
                    Đang tải danh sách đơn hàng...
                  </td>
                </tr>
              ) : (ordersQuery.data?.length ?? 0) === 0 ? (
                <tr>
                  <td colSpan={9} className="px-4 py-8 text-center text-slate-500">
                    Chưa có đơn hàng nào.
                  </td>
                </tr>
              ) : (
                ordersQuery.data?.map((order) => (
                  <tr key={order.id} className="hover:bg-slate-50">
                    <td className="px-4 py-3 font-mono text-xs font-semibold text-slate-900">
                      {order.orderNo}
                    </td>
                    <td className="px-4 py-3">
                      <div className="font-medium text-slate-900">{order.customerName}</div>
                      {order.shippingAddress && (
                        <div className="text-xs text-slate-500">{order.shippingAddress}</div>
                      )}
                    </td>
                    <td className="px-4 py-3 text-slate-600">{formatDate(order.orderDate)}</td>
                    {!isWarehouse && (
                      <td className="px-4 py-3">
                        <span
                          className={`inline-flex rounded-full px-2 py-0.5 text-xs font-medium ${
                            order.origin === 'ExternalSync'
                              ? 'bg-purple-100 text-purple-700'
                              : 'bg-slate-100 text-slate-700'
                          }`}
                        >
                          {order.origin ?? 'BuiltInErp'}
                        </span>
                      </td>
                    )}
                    <td className="px-4 py-3 text-xs text-slate-600">
                      {order.items.map((item, idx) => (
                        <div key={item.id ?? `${item.productId}-${idx}`}>
                          {item.sku} × {formatNumber(item.qty)}
                        </div>
                      ))}
                    </td>
                    {canSeeMoney && (
                      <td className="px-4 py-3 text-right font-semibold text-slate-900">
                        {formatVnd(order.totalAmount)}
                      </td>
                    )}
                    {canSeeCost && (
                      <td className="px-4 py-3 text-right text-slate-600">
                        {formatVnd(order.totalCost)}
                      </td>
                    )}
                    <td className="px-4 py-3">
                      <span
                        className={`inline-flex rounded-full px-2.5 py-0.5 text-xs font-medium ${
                          order.status === 'Completed'
                            ? 'bg-emerald-100 text-emerald-700'
                            : order.status === 'Confirmed'
                              ? 'bg-blue-100 text-blue-700'
                              : order.status === 'Cancelled'
                                ? 'bg-red-100 text-red-700'
                                : 'bg-slate-100 text-slate-700'
                        }`}
                      >
                        {getOrderStatusLabel(order.status)}
                      </span>
                    </td>
                    <td className="px-4 py-3 text-right">
                      <div className="inline-flex flex-wrap justify-end gap-1.5">
                        {canCreateOrCancel && order.status === 'Draft' && (
                          <button
                            type="button"
                            disabled={actionMutation.isPending}
                            onClick={() => actionMutation.mutate({ id: order.id, action: 'confirm' })}
                            className="inline-flex items-center gap-1 rounded border border-blue-200 px-2 py-1 text-xs font-medium text-blue-700 hover:bg-blue-50"
                          >
                            <Check className="h-3.5 w-3.5" />
                            Xác nhận
                          </button>
                        )}
                        {canComplete && order.status === 'Confirmed' && (
                          <button
                            type="button"
                            disabled={actionMutation.isPending}
                            onClick={() => actionMutation.mutate({ id: order.id, action: 'complete' })}
                            className="inline-flex items-center gap-1 rounded border border-emerald-200 px-2 py-1 text-xs font-medium text-emerald-700 hover:bg-emerald-50"
                          >
                            <CheckCircle2 className="h-3.5 w-3.5" />
                            Hoàn tất
                          </button>
                        )}
                        {canCreateOrCancel && (order.status === 'Draft' || order.status === 'Confirmed') && (
                          <button
                            type="button"
                            disabled={actionMutation.isPending}
                            onClick={() => actionMutation.mutate({ id: order.id, action: 'cancel' })}
                            className="inline-flex items-center gap-1 rounded border border-red-200 px-2 py-1 text-xs font-medium text-red-700 hover:bg-red-50"
                          >
                            <XCircle className="h-3.5 w-3.5" />
                            Hủy
                          </button>
                        )}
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
          <div className="w-full max-w-md rounded-2xl bg-white p-6 shadow-xl">
            <div className="mb-4 flex items-center justify-between">
              <h2 className="text-lg font-bold text-slate-900">Tạo đơn hàng nháp</h2>
              <button type="button" onClick={() => setShowCreate(false)} className="text-slate-400">
                <X className="h-5 w-5" />
              </button>
            </div>
            <form onSubmit={handleCreateSubmit} className="space-y-4">
              <div>
                <label className="mb-1 block text-xs font-medium text-slate-700">Khách hàng *</label>
                <select
                  required
                  value={customerId}
                  onChange={(e) => setCustomerId(e.target.value)}
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                >
                  <option value="">-- Chọn khách hàng --</option>
                  {customersQuery.data?.map((c) => (
                    <option key={c.id} value={c.id}>
                      {c.code} — {c.name}
                    </option>
                  ))}
                </select>
              </div>
              <div>
                <label className="mb-1 block text-xs font-medium text-slate-700">Sản phẩm *</label>
                <select
                  required
                  value={productId}
                  onChange={(e) => setProductId(e.target.value)}
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                >
                  <option value="">-- Chọn sản phẩm --</option>
                  {productsQuery.data?.map((p) => (
                    <option key={p.id} value={p.id}>
                      {p.sku} — {p.name} ({formatVnd(p.salePrice)})
                    </option>
                  ))}
                </select>
              </div>
              <div>
                <label className="mb-1 block text-xs font-medium text-slate-700">Số lượng *</label>
                <input
                  type="number"
                  min={1}
                  required
                  value={qty}
                  onChange={(e) => setQty(Number(e.target.value))}
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                />
              </div>
              <div className="flex justify-end gap-2">
                <button
                  type="button"
                  onClick={() => setShowCreate(false)}
                  className="rounded-lg border border-slate-300 px-4 py-2 text-sm font-medium text-slate-700"
                >
                  Hủy
                </button>
                <button
                  type="submit"
                  disabled={createMutation.isPending}
                  className="rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700"
                >
                  {createMutation.isPending ? 'Đang tạo...' : 'Tạo đơn nháp'}
                </button>
              </div>
            </form>
          </div>
        </div>
      )}

      <ImportWizardModal
        isOpen={showImport}
        onClose={() => setShowImport(false)}
        allowedEntityTypes={allowedImportEntityTypes()}
        defaultEntityType="Orders"
        onCompleted={() => {
          queryClient.invalidateQueries({ queryKey: ['erp', 'orders'] });
        }}
      />
    </div>
  );
}
