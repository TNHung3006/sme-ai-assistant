import React, { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { FileSpreadsheet, Plus, X } from 'lucide-react';
import { useAuth } from '../../app/AuthContext';
import { apiClient, ApiError } from '../../shared/api/apiClient';
import type { CreateProductRequest, InventoryItemDto, ProductDto } from '../../shared/api/types';
import { formatNumber, formatVnd } from '../../shared/utils/format';
import { ImportWizardModal } from './ImportWizardModal';

export function ProductsPage() {
  const { role, hasRole, canImport, allowedImportEntityTypes } = useAuth();
  const queryClient = useQueryClient();

  const canSeeCostPrice = role === 'Owner' || role === 'Accountant';
  const canCreateProduct = hasRole('Owner', 'WarehouseManager');

  const [showCreate, setShowCreate] = useState(false);
  const [showImport, setShowImport] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [form, setForm] = useState<CreateProductRequest>({
    sku: '',
    name: '',
    category: '',
    unit: 'Cái',
    costPrice: 0,
    salePrice: 0,
    reorderPoint: 5,
    leadTimeDays: 3,
  });

  const productsQuery = useQuery({
    queryKey: ['erp', 'products'],
    queryFn: () => apiClient.get<ProductDto[]>('/api/v1/erp/products'),
  });

  const inventoryQuery = useQuery({
    queryKey: ['erp', 'inventory'],
    queryFn: () => apiClient.get<InventoryItemDto[]>('/api/v1/erp/inventory'),
  });

  const createMutation = useMutation({
    mutationFn: (payload: CreateProductRequest) =>
      apiClient.post<ProductDto>('/api/v1/erp/products', payload),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['erp', 'products'] });
      setShowCreate(false);
      setError(null);
      setForm({
        sku: '',
        name: '',
        category: '',
        unit: 'Cái',
        costPrice: 0,
        salePrice: 0,
        reorderPoint: 5,
        leadTimeDays: 3,
      });
    },
    onError: (err) => {
      setError(err instanceof ApiError ? err.message : 'Không thể tạo sản phẩm.');
    },
  });

  const stockByProductId = new Map<string, number>();
  for (const item of inventoryQuery.data ?? []) {
    stockByProductId.set(item.productId, (stockByProductId.get(item.productId) ?? 0) + item.qtyAvailable);
  }

  const handleSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    setError(null);
    createMutation.mutate({
      ...form,
      sku: form.sku.trim(),
      name: form.name.trim(),
      category: form.category?.trim() || null,
      unit: form.unit.trim(),
      costPrice: role === 'Owner' ? form.costPrice ?? 0 : null,
    });
  };

  return (
    <div className="space-y-5">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-xl font-bold text-slate-900">Danh mục Sản phẩm &amp; Tồn kho</h1>
          <p className="text-sm text-slate-500">
            Theo dõi hàng hóa, giá bán, tồn khả dụng và nhập hàng loạt từ Excel/CSV.
          </p>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          {canImport() && (
            <button
              type="button"
              onClick={() => setShowImport(true)}
              className="inline-flex items-center gap-2 rounded-lg border border-slate-300 bg-white px-3.5 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50"
            >
              <FileSpreadsheet className="h-4 w-4 text-emerald-600" />
              Import Excel / CSV
            </button>
          )}
          {canCreateProduct && (
            <button
              type="button"
              onClick={() => {
                setError(null);
                setShowCreate(true);
              }}
              className="inline-flex items-center gap-2 rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700"
            >
              <Plus className="h-4 w-4" />
              Thêm sản phẩm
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
                <th className="px-4 py-3">SKU</th>
                <th className="px-4 py-3">Tên sản phẩm</th>
                <th className="px-4 py-3">Danh mục</th>
                <th className="px-4 py-3">ĐVT</th>
                {canSeeCostPrice && <th className="px-4 py-3 text-right">Giá vốn</th>}
                <th className="px-4 py-3 text-right">Giá bán</th>
                <th className="px-4 py-3 text-right">Tồn khả dụng</th>
                <th className="px-4 py-3 text-right">Định mức tối thiểu</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-slate-200">
              {productsQuery.isLoading ? (
                <tr>
                  <td colSpan={canSeeCostPrice ? 8 : 7} className="px-4 py-8 text-center text-slate-500">
                    Đang tải danh sách sản phẩm...
                  </td>
                </tr>
              ) : (productsQuery.data?.length ?? 0) === 0 ? (
                <tr>
                  <td colSpan={canSeeCostPrice ? 8 : 7} className="px-4 py-8 text-center text-slate-500">
                    Chưa có sản phẩm nào. Bạn có thể thêm mới hoặc Import từ Excel.
                  </td>
                </tr>
              ) : (
                productsQuery.data?.map((product) => {
                  const available = stockByProductId.get(product.id) ?? 0;
                  const lowStock = available <= product.reorderPoint;
                  return (
                    <tr key={product.id} className="hover:bg-slate-50">
                      <td className="px-4 py-3 font-mono text-xs font-semibold text-slate-800">{product.sku}</td>
                      <td className="px-4 py-3 font-medium text-slate-900">{product.name}</td>
                      <td className="px-4 py-3 text-slate-500">{product.category ?? '—'}</td>
                      <td className="px-4 py-3 text-slate-600">{product.unit}</td>
                      {canSeeCostPrice && (
                        <td className="px-4 py-3 text-right text-slate-700">
                          {formatVnd(product.costPrice)}
                        </td>
                      )}
                      <td className="px-4 py-3 text-right font-medium text-slate-900">
                        {formatVnd(product.salePrice)}
                      </td>
                      <td className="px-4 py-3 text-right">
                        <span
                          className={`inline-flex rounded-full px-2.5 py-0.5 text-xs font-semibold ${
                            lowStock ? 'bg-amber-100 text-amber-800' : 'bg-emerald-100 text-emerald-700'
                          }`}
                        >
                          {formatNumber(available)}
                        </span>
                      </td>
                      <td className="px-4 py-3 text-right text-slate-500">
                        {formatNumber(product.reorderPoint)}
                      </td>
                    </tr>
                  );
                })
              )}
            </tbody>
          </table>
        </div>
      </div>

      {showCreate && (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-slate-900/50 p-4">
          <div className="w-full max-w-lg rounded-2xl bg-white p-6 shadow-xl">
            <div className="mb-4 flex items-center justify-between">
              <h2 className="text-lg font-bold text-slate-900">Thêm sản phẩm mới</h2>
              <button type="button" onClick={() => setShowCreate(false)} className="text-slate-400">
                <X className="h-5 w-5" />
              </button>
            </div>
            <form onSubmit={handleSubmit} className="space-y-3.5">
              <div className="grid gap-3 sm:grid-cols-2">
                <div>
                  <label className="mb-1 block text-xs font-medium text-slate-700">Mã SKU *</label>
                  <input
                    required
                    value={form.sku}
                    onChange={(e) => setForm({ ...form, sku: e.target.value })}
                    placeholder="SP-001"
                    className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                  />
                </div>
                <div>
                  <label className="mb-1 block text-xs font-medium text-slate-700">Đơn vị tính *</label>
                  <input
                    required
                    value={form.unit}
                    onChange={(e) => setForm({ ...form, unit: e.target.value })}
                    placeholder="Cái"
                    className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                  />
                </div>
              </div>
              <div>
                <label className="mb-1 block text-xs font-medium text-slate-700">Tên sản phẩm *</label>
                <input
                  required
                  value={form.name}
                  onChange={(e) => setForm({ ...form, name: e.target.value })}
                  placeholder="Máy in hóa đơn nhiệt"
                  className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                />
              </div>
              <div className="grid gap-3 sm:grid-cols-2">
                <div>
                  <label className="mb-1 block text-xs font-medium text-slate-700">Danh mục</label>
                  <input
                    value={form.category ?? ''}
                    onChange={(e) => setForm({ ...form, category: e.target.value })}
                    placeholder="Thiết bị"
                    className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                  />
                </div>
                <div>
                  <label className="mb-1 block text-xs font-medium text-slate-700">Giá bán (VNĐ) *</label>
                  <input
                    type="number"
                    min={0}
                    required
                    value={form.salePrice}
                    onChange={(e) => setForm({ ...form, salePrice: Number(e.target.value) })}
                    className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                  />
                </div>
              </div>
              <div className="grid gap-3 sm:grid-cols-3">
                {role === 'Owner' && (
                  <div>
                    <label className="mb-1 block text-xs font-medium text-slate-700">Giá vốn (VNĐ)</label>
                    <input
                      type="number"
                      min={0}
                      value={form.costPrice ?? 0}
                      onChange={(e) => setForm({ ...form, costPrice: Number(e.target.value) })}
                      className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                    />
                  </div>
                )}
                <div>
                  <label className="mb-1 block text-xs font-medium text-slate-700">Mức tồn tối thiểu</label>
                  <input
                    type="number"
                    min={0}
                    value={form.reorderPoint ?? 0}
                    onChange={(e) => setForm({ ...form, reorderPoint: Number(e.target.value) })}
                    className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                  />
                </div>
                <div>
                  <label className="mb-1 block text-xs font-medium text-slate-700">Lead time (ngày)</label>
                  <input
                    type="number"
                    min={0}
                    value={form.leadTimeDays ?? 0}
                    onChange={(e) => setForm({ ...form, leadTimeDays: Number(e.target.value) })}
                    className="w-full rounded-lg border border-slate-300 px-3 py-2 text-sm"
                  />
                </div>
              </div>
              <div className="flex justify-end gap-2 pt-2">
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
                  {createMutation.isPending ? 'Đang lưu...' : 'Tạo sản phẩm'}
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
        defaultEntityType="Products"
        onCompleted={() => {
          queryClient.invalidateQueries({ queryKey: ['erp', 'products'] });
          queryClient.invalidateQueries({ queryKey: ['erp', 'inventory'] });
        }}
      />
    </div>
  );
}
