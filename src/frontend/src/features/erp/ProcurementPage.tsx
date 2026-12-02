import React, { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Check, PackageCheck, Plus, Send, X, XCircle } from 'lucide-react';
import { useAuth } from '../../app/AuthContext';
import { apiClient, ApiError } from '../../shared/api/apiClient';
import type {
  CreateGoodsReceiptRequest,
  CreatePurchaseRequestCommand,
  GoodsReceiptDto,
  ProductDto,
  PurchaseRequestDto,
  SupplierDto,
} from '../../shared/api/types';
import { formatDateTime, formatNumber, formatVnd, getPrStatusLabel } from '../../shared/utils/format';

export function ProcurementPage() {
  const { role, hasRole } = useAuth();
  const queryClient = useQueryClient();

  const canSeeFinancials = role === 'Owner' || role === 'Accountant';
  const canMutate = hasRole('Owner', 'WarehouseManager');

  const [tab, setTab] = useState<'pr' | 'gr'>('pr');
  const [showCreatePr, setShowCreatePr] = useState(false);
  const [receivingPr, setReceivingPr] = useState<PurchaseRequestDto | null>(null);
  const [error, setError] = useState<string | null>(null);

  const [prProductId, setPrProductId] = useState('');
  const [prSupplierId, setPrSupplierId] = useState('');
  const [prQty, setPrQty] = useState(10);
  const [prReason, setPrReason] = useState('');

  const [grProductId, setGrProductId] = useState('');
  const [grQty, setGrQty] = useState(1);
  const [grNotes, setGrNotes] = useState('');

  const prQuery = useQuery({
    queryKey: ['erp', 'purchase-requests'],
    queryFn: () => apiClient.get<PurchaseRequestDto[]>('/api/v1/erp/purchase-requests'),
  });

  const grQuery = useQuery({
    queryKey: ['erp', 'goods-receipts'],
    queryFn: () => apiClient.get<GoodsReceiptDto[]>('/api/v1/erp/goods-receipts'),
  });

  const productsQuery = useQuery({
    queryKey: ['erp', 'products'],
    queryFn: () => apiClient.get<ProductDto[]>('/api/v1/erp/products'),
    enabled: showCreatePr,
  });

  const suppliersQuery = useQuery({
    queryKey: ['erp', 'suppliers'],
    queryFn: () => apiClient.get<SupplierDto[]>('/api/v1/erp/suppliers'),
    enabled: showCreatePr,
  });

  const createPrMutation = useMutation({
    mutationFn: (payload: CreatePurchaseRequestCommand) =>
      apiClient.post<PurchaseRequestDto>('/api/v1/erp/purchase-requests', payload),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['erp', 'purchase-requests'] });
      setShowCreatePr(false);
      setPrReason('');
      setError(null);
    },
    onError: (err) => {
      setError(err instanceof ApiError ? err.message : 'Không thể tạo phiếu đề xuất mua hàng.');
    },
  });

  const prActionMutation = useMutation({
    mutationFn: ({ id, action }: { id: string; action: 'approve' | 'mark-ordered' | 'cancel' }) =>
      apiClient.post<PurchaseRequestDto>(`/api/v1/erp/purchase-requests/${id}/${action}`),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['erp', 'purchase-requests'] });
      setError(null);
    },
    onError: (err) => {
      setError(err instanceof ApiError ? err.message : 'Không thể cập nhật phiếu mua hàng.');
    },
  });

  const createGrMutation = useMutation({
    mutationFn: (payload: CreateGoodsReceiptRequest) =>
      apiClient.post<GoodsReceiptDto>('/api/v1/erp/goods-receipts', payload),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['erp', 'goods-receipts'] });
      queryClient.invalidateQueries({ queryKey: ['erp', 'purchase-requests'] });
      queryClient.invalidateQueries({ queryKey: ['erp', 'inventory'] });
      setReceivingPr(null);
      setGrNotes('');
      setError(null);
    },
    onError: (err) => {
      setError(err instanceof ApiError ? err.message : 'Không thể tạo phiếu nhập kho.');
    },
  });

  const handleCreatePr = (e: React.FormEvent) => {
    e.preventDefault();
    if (!prProductId) return;
    setError(null);
    createPrMutation.mutate({
      supplierId: prSupplierId || null,
      items: [{ productId: prProductId, qtyRequested: prQty }],
      reason: prReason.trim() || null,
    });
  };

  const openReceiveModal = (pr: PurchaseRequestDto) => {
    setReceivingPr(pr);
    const firstPending = pr.items.find((i) => i.qtyReceived < i.qtyRequested) ?? pr.items[0];
    if (firstPending) {
      setGrProductId(firstPending.productId);
      setGrQty(Math.max(1, firstPending.qtyRequested - firstPending.qtyReceived));
    }
  };

  const handleCreateGr = (e: React.FormEvent) => {
    e.preventDefault();
    if (!receivingPr || !grProductId) return;
    setError(null);
    createGrMutation.mutate({
      purchaseRequestId: receivingPr.id,
      items: [{ productId: grProductId, qtyReceived: grQty }],
      notes: grNotes.trim() || null,
    });
  };

  return (
    <div className="space-y-5">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-xl font-bold text-slate-900">Mua hàng &amp; Nhập kho</h1>
          <p className="text-sm text-slate-500">
            Quản lý Đề xuất mua hàng (Purchase Requests) và Phiếu nhập kho (Goods Receipts).
          </p>
        </div>
        {canMutate && (
          <button
            type="button"
            onClick={() => {
              setError(null);
              setShowCreatePr(true);
            }}
            className="inline-flex items-center gap-2 rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700"
          >
            <Plus className="h-4 w-4" />
            Tạo đề xuất mua hàng (PR)
          </button>
        )}
      </div>

      {error && (
        <div className="rounded-lg border border-red-200 bg-red-50 px-4 py-3 text-sm text-red-700">
          {error}
        </div>
      )}

      <div className="flex gap-2 border-b border-slate-200">
        <button
          type="button"
          onClick={() => setTab('pr')}
          className={`border-b-2 px-4 py-2 text-sm font-semibold transition ${
            tab === 'pr'
              ? 'border-brand-600 text-brand-700'
              : 'border-transparent text-slate-500 hover:text-slate-800'
          }`}
        >
          Đề xuất mua hàng ({prQuery.data?.length ?? 0})
        </button>
        <button
          type="button"
          onClick={() => setTab('gr')}
          className={`border-b-2 px-4 py-2 text-sm font-semibold transition ${
            tab === 'gr'
              ? 'border-brand-600 text-brand-700'
              : 'border-transparent text-slate-500 hover:text-slate-800'
          }`}
        >
          Phiếu nhập kho ({grQuery.data?.length ?? 0})
        </button>
      </div>

      {tab === 'pr' ? (
        <div className="overflow-hidden rounded-xl border border-slate-200 bg-white">
          <div className="overflow-x-auto">
            <table className="min-w-full divide-y divide-slate-200 text-sm">
              <thead className="bg-slate-50 text-left text-xs font-semibold uppercase tracking-wider text-slate-500">
                <tr>
                  <th className="px-4 py-3">Số PR</th>
                  <th className="px-4 py-3">Nhà cung cấp / Kho</th>
                  <th className="px-4 py-3">Chi tiết hàng</th>
                  <th className="px-4 py-3 text-right">Tổng SL</th>
                  {canSeeFinancials && <th className="px-4 py-3 text-right">Giá trị dự kiến</th>}
                  <th className="px-4 py-3">Trạng thái</th>
                  <th className="px-4 py-3 text-right">Thao tác</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-slate-200">
                {prQuery.isLoading ? (
                  <tr>
                    <td colSpan={7} className="px-4 py-8 text-center text-slate-500">
                      Đang tải danh sách PR...
                    </td>
                  </tr>
                ) : (prQuery.data?.length ?? 0) === 0 ? (
                  <tr>
                    <td colSpan={7} className="px-4 py-8 text-center text-slate-500">
                      Chưa có đề xuất mua hàng nào.
                    </td>
                  </tr>
                ) : (
                  prQuery.data?.map((pr) => (
                    <tr key={pr.id} className="hover:bg-slate-50">
                      <td className="px-4 py-3 font-mono text-xs font-semibold text-slate-900">
                        {pr.requestNo}
                      </td>
                      <td className="px-4 py-3">
                        <div className="font-medium text-slate-900">{pr.supplierName ?? 'Chưa chọn NCC'}</div>
                        <div className="text-xs text-slate-500">Kho: {pr.warehouseName}</div>
                      </td>
                      <td className="px-4 py-3 text-xs text-slate-600">
                        {pr.items.map((item) => (
                          <div key={item.id}>
                            {item.sku}: {formatNumber(item.qtyReceived)}/{formatNumber(item.qtyRequested)}
                          </div>
                        ))}
                      </td>
                      <td className="px-4 py-3 text-right font-medium">{formatNumber(pr.totalQty)}</td>
                      {canSeeFinancials && (
                        <td className="px-4 py-3 text-right font-semibold text-slate-900">
                          {formatVnd(pr.estimatedAmount)}
                        </td>
                      )}
                      <td className="px-4 py-3">
                        <span className="inline-flex rounded-full bg-slate-100 px-2.5 py-0.5 text-xs font-medium text-slate-700">
                          {getPrStatusLabel(pr.status)}
                        </span>
                      </td>
                      <td className="px-4 py-3 text-right">
                        {canMutate && (
                          <div className="inline-flex flex-wrap justify-end gap-1.5">
                            {(pr.status === 'Draft' || pr.status === 'PendingApproval') && (
                              <button
                                type="button"
                                onClick={() => prActionMutation.mutate({ id: pr.id, action: 'approve' })}
                                className="inline-flex items-center gap-1 rounded border border-blue-200 px-2 py-1 text-xs font-medium text-blue-700 hover:bg-blue-50"
                              >
                                <Check className="h-3.5 w-3.5" />
                                Duyệt
                              </button>
                            )}
                            {pr.status === 'Approved' && (
                              <button
                                type="button"
                                onClick={() => prActionMutation.mutate({ id: pr.id, action: 'mark-ordered' })}
                                className="inline-flex items-center gap-1 rounded border border-indigo-200 px-2 py-1 text-xs font-medium text-indigo-700 hover:bg-indigo-50"
                              >
                                <Send className="h-3.5 w-3.5" />
                                Đã đặt hàng
                              </button>
                            )}
                            {(pr.status === 'Approved' || pr.status === 'Ordered' || pr.status === 'PartiallyReceived') && (
                              <button
                                type="button"
                                onClick={() => openReceiveModal(pr)}
                                className="inline-flex items-center gap-1 rounded border border-emerald-200 px-2 py-1 text-xs font-medium text-emerald-700 hover:bg-emerald-50"
                              >
                                <PackageCheck className="h-3.5 w-3.5" />
                                Nhập kho
                              </button>
                            )}
                            {(pr.status === 'Draft' || pr.status === 'PendingApproval' || pr.status === 'Approved') && (
                              <button
                                type="button"
                                onClick={() => prActionMutation.mutate({ id: pr.id, action: 'cancel' })}
                                className="inline-flex items-center gap-1 rounded border border-red-200 px-2 py-1 text-xs font-medium text-red-700 hover:bg-red-50"
                              >
                                <XCircle className="h-3.5 w-3.5" />
                                Hủy
                              </button>
                            )}
                          </div>
                        )}
                      </td>
                    </tr>
                  ))
                )}
              </tbody>
            </table>
          </div>
        </div>
      ) : (
        <div className="overflow-hidden rounded-xl border border-slate-200 bg-white">
          <div className="overflow-x-auto">
            <table className="min-w-full divide-y divide-slate-200 text-sm">
              <thead className="bg-slate-50 text-left text-xs font-semibold uppercase tracking-wider text-slate-500">
                <tr>
                  <th className="px-4 py-3">Số phiếu nhập</th>
                  <th className="px-4 py-3">Thuộc PR</th>
                  <th className="px-4 py-3">Kho nhận</th>
                  <th className="px-4 py-3">Hàng đã nhận</th>
                  <th className="px-4 py-3">Thời gian nhận</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-slate-200">
                {grQuery.isLoading ? (
                  <tr>
                    <td colSpan={5} className="px-4 py-8 text-center text-slate-500">
                      Đang tải phiếu nhập kho...
                    </td>
                  </tr>
                ) : (grQuery.data?.length ?? 0) === 0 ? (
                  <tr>
                    <td colSpan={5} className="px-4 py-8 text-center text-slate-500">
                      Chưa có phiếu nhập kho nào.
                    </td>
                  </tr>
                ) : (
                  grQuery.data?.map((gr) => (
                    <tr key={gr.id} className="hover:bg-slate-50">
                      <td className="px-4 py-3 font-mono text-xs font-semibold text-slate-900">{gr.receiptNo}</td>
                      <td className="px-4 py-3 font-mono text-xs text-slate-700">{gr.purchaseRequestNo}</td>
                      <td className="px-4 py-3 text-slate-700">{gr.warehouseName}</td>
                      <td className="px-4 py-3 text-xs text-slate-600">
                        {gr.items.map((item) => (
                          <div key={item.id}>
                            {item.sku} × {formatNumber(item.qtyReceived)}
                            {canSeeFinancials && item.unitCost !== undefined
                              ? ` (${formatVnd(item.unitCost)})`
                              : ''}
                          </div>
                        ))}
                      </td>
                      <td className="px-4 py-3 text-slate-500">{formatDateTime(gr.receivedAt)}</td>
                    </tr>
                  ))
                )}
              </tbody>
            </table>
          </div>
        </div>
      )}

      {showCreatePr && (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-slate-900/50 p-4">
          <div className="w-full max-w-md rounded-2xl bg-white p-6 shadow-xl">
            <div className="mb-4 flex items-center justify-between">
              <h2 className="text-lg font-bold text-slate-900">Tạo Đề xuất mua hàng (PR)</h2>
              <button type="button" onClick={() => setShowCreatePr(false)} className="text-slate-400">
                <X className="h-5 w-5" />
              </button>
            </div>
            <form onSubmit={handleCreatePr} className="space-y-4">
              <div>
                <label className="mb-1 block text-xs font-medium text-slate-700">Sản phẩm *</label>
                <select
                  required
                  value={prProductId}
                  onChange={(e) => setPrProductId(e.target.value)}
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                >
                  <option value="">-- Chọn sản phẩm --</option>
                  {productsQuery.data?.map((p) => (
                    <option key={p.id} value={p.id}>
                      {p.sku} — {p.name}
                    </option>
                  ))}
                </select>
              </div>
              <div>
                <label className="mb-1 block text-xs font-medium text-slate-700">Nhà cung cấp (tùy chọn)</label>
                <select
                  value={prSupplierId}
                  onChange={(e) => setPrSupplierId(e.target.value)}
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                >
                  <option value="">-- Chưa chỉ định --</option>
                  {suppliersQuery.data?.map((s) => (
                    <option key={s.id} value={s.id}>
                      {s.code} — {s.name}
                    </option>
                  ))}
                </select>
              </div>
              <div>
                <label className="mb-1 block text-xs font-medium text-slate-700">Số lượng yêu cầu *</label>
                <input
                  type="number"
                  min={1}
                  required
                  value={prQty}
                  onChange={(e) => setPrQty(Number(e.target.value))}
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                />
              </div>
              <div>
                <label className="mb-1 block text-xs font-medium text-slate-700">Lý do đề xuất</label>
                <input
                  value={prReason}
                  onChange={(e) => setPrReason(e.target.value)}
                  placeholder="Bổ sung tồn kho dưới định mức"
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                />
              </div>
              <div className="flex justify-end gap-2">
                <button
                  type="button"
                  onClick={() => setShowCreatePr(false)}
                  className="rounded-lg border border-slate-300 px-4 py-2 text-sm font-medium text-slate-700"
                >
                  Hủy
                </button>
                <button
                  type="submit"
                  disabled={createPrMutation.isPending}
                  className="rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700"
                >
                  {createPrMutation.isPending ? 'Đang tạo...' : 'Tạo PR'}
                </button>
              </div>
            </form>
          </div>
        </div>
      )}

      {receivingPr && (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-slate-900/50 p-4">
          <div className="w-full max-w-md rounded-2xl bg-white p-6 shadow-xl">
            <div className="mb-4 flex items-center justify-between">
              <h2 className="text-lg font-bold text-slate-900">
                Nhập kho theo {receivingPr.requestNo}
              </h2>
              <button type="button" onClick={() => setReceivingPr(null)} className="text-slate-400">
                <X className="h-5 w-5" />
              </button>
            </div>
            <form onSubmit={handleCreateGr} className="space-y-4">
              <div>
                <label className="mb-1 block text-xs font-medium text-slate-700">Sản phẩm nhận *</label>
                <select
                  required
                  value={grProductId}
                  onChange={(e) => setGrProductId(e.target.value)}
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                >
                  {receivingPr.items.map((item) => (
                    <option key={item.id} value={item.productId}>
                      {item.sku} — {item.productName} (Còn chờ:{' '}
                      {Math.max(0, item.qtyRequested - item.qtyReceived)})
                    </option>
                  ))}
                </select>
              </div>
              <div>
                <label className="mb-1 block text-xs font-medium text-slate-700">Số lượng thực nhận *</label>
                <input
                  type="number"
                  min={1}
                  required
                  value={grQty}
                  onChange={(e) => setGrQty(Number(e.target.value))}
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                />
              </div>
              <div>
                <label className="mb-1 block text-xs font-medium text-slate-700">Ghi chú</label>
                <input
                  value={grNotes}
                  onChange={(e) => setGrNotes(e.target.value)}
                  placeholder="Đã kiểm đủ số lượng"
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                />
              </div>
              <div className="flex justify-end gap-2">
                <button
                  type="button"
                  onClick={() => setReceivingPr(null)}
                  className="rounded-lg border border-slate-300 px-4 py-2 text-sm font-medium text-slate-700"
                >
                  Hủy
                </button>
                <button
                  type="submit"
                  disabled={createGrMutation.isPending}
                  className="rounded-lg bg-emerald-600 px-4 py-2 text-sm font-semibold text-white hover:bg-emerald-700"
                >
                  {createGrMutation.isPending ? 'Đang nhập kho...' : 'Xác nhận nhập kho'}
                </button>
              </div>
            </form>
          </div>
        </div>
      )}
    </div>
  );
}
