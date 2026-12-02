import React, { useEffect, useState } from 'react';
import { AlertCircle, CheckCircle2, FileSpreadsheet, Loader2, Upload, X } from 'lucide-react';
import { apiClient, ApiError } from '../../shared/api/apiClient';
import type { ImportEntityType, ImportJobDto, ImportPreviewDto } from '../../shared/api/types';

const ENTITY_TYPE_LABELS: Record<ImportEntityType, string> = {
  Products: 'Sản phẩm (Products)',
  Inventory: 'Tồn kho (Inventory)',
  Orders: 'Đơn hàng ngoài (Orders)',
  Invoices: 'Hóa đơn ngoài (Invoices)',
};

export interface ImportWizardModalProps {
  isOpen: boolean;
  onClose: () => void;
  allowedEntityTypes?: ImportEntityType[];
  defaultEntityType?: ImportEntityType;
  pollIntervalMs?: number;
  onCompleted?: (job: ImportJobDto) => void;
}

export function ImportWizardModal({
  isOpen,
  onClose,
  allowedEntityTypes = ['Products', 'Inventory', 'Orders', 'Invoices'],
  defaultEntityType,
  pollIntervalMs = 1200,
  onCompleted,
}: ImportWizardModalProps) {
  const initialEntity =
    defaultEntityType && allowedEntityTypes.includes(defaultEntityType)
      ? defaultEntityType
      : allowedEntityTypes[0] ?? 'Products';

  const [entityType, setEntityType] = useState<ImportEntityType>(initialEntity);
  const [selectedFile, setSelectedFile] = useState<File | null>(null);
  const [preview, setPreview] = useState<ImportPreviewDto | null>(null);
  const [mapping, setMapping] = useState<Record<string, string>>({});
  const [job, setJob] = useState<ImportJobDto | null>(null);
  const [step, setStep] = useState<1 | 2>(1);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (!isOpen) return;
    setEntityType(initialEntity);
    setSelectedFile(null);
    setPreview(null);
    setMapping({});
    setJob(null);
    setStep(1);
    setLoading(false);
    setError(null);
  }, [isOpen, initialEntity]);

  useEffect(() => {
    if (!isOpen || step !== 2 || !job || job.status !== 'Processing') {
      return;
    }

    let cancelled = false;
    const timer = window.setTimeout(async () => {
      try {
        const updated = await apiClient.get<ImportJobDto>(`/api/v1/erp/imports/${job.id}`);
        if (cancelled) return;
        setJob(updated);
        if (updated.status === 'Completed' || updated.status === 'Failed') {
          onCompleted?.(updated);
        }
      } catch (err) {
        if (!cancelled) {
          setError(err instanceof ApiError ? err.message : 'Không thể kiểm tra tiến độ import.');
        }
      }
    }, pollIntervalMs);

    return () => {
      cancelled = true;
      window.clearTimeout(timer);
    };
  }, [isOpen, step, job, pollIntervalMs, onCompleted]);

  if (!isOpen) return null;

  const handlePreviewUpload = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!selectedFile) {
      setError('Vui lòng chọn tệp .xlsx hoặc .csv để tải lên.');
      return;
    }

    setError(null);
    setLoading(true);
    try {
      const formData = new FormData();
      formData.append('entityType', entityType);
      formData.append('file', selectedFile);

      const res = await apiClient.post<ImportPreviewDto>('/api/v1/erp/imports/preview', formData);
      setPreview(res);
      setMapping({ ...res.suggestedMapping });
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'Không thể phân tích tệp tải lên.');
    } finally {
      setLoading(false);
    }
  };

  const handleConfirm = async () => {
    if (!preview) return;
    setError(null);
    setLoading(true);
    try {
      const confirmed = await apiClient.post<ImportJobDto>(
        `/api/v1/erp/imports/${preview.jobId}/confirm`,
        { columnMapping: mapping },
      );
      setJob(confirmed);
      setStep(2);
      if (confirmed.status === 'Completed' || confirmed.status === 'Failed') {
        onCompleted?.(confirmed);
      }
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'Không thể xác nhận thực thi import.');
    } finally {
      setLoading(false);
    }
  };

  return (
    <div
      role="dialog"
      aria-modal="true"
      aria-labelledby="import-wizard-title"
      className="fixed inset-0 z-50 flex items-center justify-center bg-slate-900/50 p-4"
    >
      <div className="flex max-h-[90vh] w-full max-w-4xl flex-col overflow-hidden rounded-2xl bg-white shadow-xl">
        <div className="flex items-center justify-between border-b border-slate-200 px-6 py-4">
          <div className="flex items-center gap-3">
            <div className="flex h-9 w-9 items-center justify-center rounded-lg bg-brand-50 text-brand-600">
              <FileSpreadsheet className="h-5 w-5" />
            </div>
            <div>
              <h2 id="import-wizard-title" className="text-base font-bold text-slate-900">
                Import dữ liệu Excel / CSV (2 bước)
              </h2>
              <p className="text-xs text-slate-500">
                Bước {step}/2: {step === 1 ? 'Tải tệp, ánh xạ cột & kiểm tra hợp lệ (Dry-run)' : 'Xác nhận & theo dõi tiến độ xử lý'}
              </p>
            </div>
          </div>
          <button
            type="button"
            aria-label="Đóng hộp thoại import"
            onClick={onClose}
            className="rounded-lg p-1.5 text-slate-400 hover:bg-slate-100 hover:text-slate-600"
          >
            <X className="h-5 w-5" />
          </button>
        </div>

        <div className="flex-1 space-y-5 overflow-y-auto p-6">
          {error && (
            <div className="flex items-start gap-2 rounded-lg border border-red-200 bg-red-50 px-4 py-3 text-sm text-red-700">
              <AlertCircle className="mt-0.5 h-4 w-4 shrink-0" />
              <span>{error}</span>
            </div>
          )}

          {step === 1 && (
            <>
              <form onSubmit={handlePreviewUpload} className="grid gap-4 rounded-xl border border-slate-200 bg-slate-50 p-4 sm:grid-cols-3">
                <div>
                  <label htmlFor="import-entity-type" className="mb-1 block text-xs font-medium text-slate-700">
                    Loại dữ liệu
                  </label>
                  <select
                    id="import-entity-type"
                    value={entityType}
                    onChange={(e) => {
                      setEntityType(e.target.value as ImportEntityType);
                      setPreview(null);
                    }}
                    className="w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm"
                  >
                    {allowedEntityTypes.map((type) => (
                      <option key={type} value={type}>
                        {ENTITY_TYPE_LABELS[type]}
                      </option>
                    ))}
                  </select>
                </div>

                <div>
                  <label htmlFor="import-file-input" className="mb-1 block text-xs font-medium text-slate-700">
                    Tệp (.xlsx hoặc .csv)
                  </label>
                  <input
                    id="import-file-input"
                    type="file"
                    accept=".xlsx,.csv"
                    onChange={(e) => {
                      setSelectedFile(e.target.files?.[0] ?? null);
                      setError(null);
                    }}
                    className="block w-full text-xs text-slate-600 file:mr-3 file:rounded-lg file:border-0 file:bg-white file:px-3 file:py-2 file:text-xs file:font-semibold file:text-brand-700 file:ring-1 file:ring-slate-300 hover:file:bg-slate-100"
                  />
                </div>

                <div className="flex items-end">
                  <button
                    type="submit"
                    disabled={loading}
                    className="inline-flex w-full items-center justify-center gap-2 rounded-lg bg-slate-900 px-4 py-2 text-sm font-semibold text-white hover:bg-slate-800 disabled:opacity-60"
                  >
                    <Upload className="h-4 w-4" />
                    {loading ? 'Đang phân tích...' : 'Tải lên & Kiểm tra (Preview)'}
                  </button>
                </div>
              </form>

              {(entityType === 'Orders' || entityType === 'Invoices') && (
                <div className="rounded-lg border border-blue-200 bg-blue-50 px-4 py-2.5 text-xs text-blue-800">
                  Lưu ý nghiệp vụ: Dữ liệu đơn hàng/hóa đơn import từ Excel được đánh dấu nguồn{' '}
                  <strong>ExternalSync</strong>, cập nhật idempotent theo <code>external_ref_id</code> và{' '}
                  <strong>không tự động trừ tồn kho hay tạo hóa đơn tự động</strong>.
                </div>
              )}

              {preview && (
                <div className="space-y-5">
                  <div className="grid grid-cols-3 gap-3">
                    <div className="rounded-xl border border-slate-200 p-3.5">
                      <div className="text-xs text-slate-500">Tổng số dòng</div>
                      <div className="mt-1 text-xl font-bold text-slate-900">{preview.totalRows}</div>
                    </div>
                    <div className="rounded-xl border border-emerald-200 bg-emerald-50/60 p-3.5">
                      <div className="text-xs text-emerald-700">Dòng hợp lệ</div>
                      <div className="mt-1 text-xl font-bold text-emerald-800">{preview.validRows}</div>
                    </div>
                    <div className="rounded-xl border border-amber-200 bg-amber-50/60 p-3.5">
                      <div className="text-xs text-amber-700">Dòng lỗi</div>
                      <div className="mt-1 text-xl font-bold text-amber-800">{preview.invalidRows}</div>
                    </div>
                  </div>

                  <div>
                    <h3 className="mb-2 text-sm font-semibold text-slate-900">Ánh xạ cột dữ liệu</h3>
                    <div className="grid gap-2.5 sm:grid-cols-2 lg:grid-cols-3">
                      {preview.availableTargetFields.map((field) => (
                        <div key={field.key} className="rounded-lg border border-slate-200 p-2.5">
                          <label
                            htmlFor={`map-${field.key}`}
                            className="mb-1 block text-xs font-medium text-slate-700"
                          >
                            {field.label} ({field.key})
                            {field.required && <span className="text-red-600"> *</span>}
                          </label>
                          <select
                            id={`map-${field.key}`}
                            value={mapping[field.key] ?? ''}
                            onChange={(e) =>
                              setMapping((prev) => ({
                                ...prev,
                                [field.key]: e.target.value,
                              }))
                            }
                            className="w-full rounded border border-slate-300 bg-white px-2.5 py-1.5 text-xs"
                          >
                            <option value="">-- Không ánh xạ --</option>
                            {preview.detectedHeaders.map((header) => (
                              <option key={header} value={header}>
                                {header}
                              </option>
                            ))}
                          </select>
                        </div>
                      ))}
                    </div>
                  </div>

                  {preview.errors.length > 0 && (
                    <div>
                      <h3 className="mb-2 text-sm font-semibold text-red-700">
                        Chi tiết lỗi kiểm tra ({preview.errors.length})
                      </h3>
                      <div className="max-h-48 overflow-y-auto rounded-lg border border-red-200">
                        <table className="min-w-full divide-y divide-red-200 text-xs">
                          <thead className="bg-red-50 text-left font-semibold text-red-800">
                            <tr>
                              <th className="px-3 py-2">Dòng</th>
                              <th className="px-3 py-2">Trường</th>
                              <th className="px-3 py-2">Mã lỗi</th>
                              <th className="px-3 py-2">Mô tả</th>
                            </tr>
                          </thead>
                          <tbody className="divide-y divide-red-100 bg-white">
                            {preview.errors.map((errItem, idx) => (
                              <tr key={`${errItem.rowNumber}-${errItem.code}-${idx}`}>
                                <td className="px-3 py-2 font-medium">{errItem.rowNumber}</td>
                                <td className="px-3 py-2 font-mono">{errItem.field ?? '—'}</td>
                                <td className="px-3 py-2 font-mono text-red-700">{errItem.code}</td>
                                <td className="px-3 py-2 text-slate-700">{errItem.message}</td>
                              </tr>
                            ))}
                          </tbody>
                        </table>
                      </div>
                    </div>
                  )}

                  {preview.sampleRows.length > 0 && (
                    <div>
                      <h3 className="mb-2 text-sm font-semibold text-slate-900">
                        Xem trước dữ liệu mẫu ({preview.sampleRows.length} dòng đầu)
                      </h3>
                      <div className="overflow-x-auto rounded-lg border border-slate-200">
                        <table className="min-w-full divide-y divide-slate-200 text-xs">
                          <thead className="bg-slate-50 text-left font-semibold text-slate-600">
                            <tr>
                              {preview.detectedHeaders.map((h) => (
                                <th key={h} className="px-3 py-2 whitespace-nowrap">
                                  {h}
                                </th>
                              ))}
                            </tr>
                          </thead>
                          <tbody className="divide-y divide-slate-200 bg-white">
                            {preview.sampleRows.map((row, idx) => (
                              <tr key={idx}>
                                {preview.detectedHeaders.map((h) => (
                                  <td key={h} className="px-3 py-2 whitespace-nowrap text-slate-700">
                                    {row[h] ?? ''}
                                  </td>
                                ))}
                              </tr>
                            ))}
                          </tbody>
                        </table>
                      </div>
                    </div>
                  )}
                </div>
              )}
            </>
          )}

          {step === 2 && job && (
            <div className="space-y-4">
              <div className="rounded-xl border border-slate-200 bg-slate-50 p-5">
                <div className="flex items-center gap-3">
                  {job.status === 'Processing' && (
                    <>
                      <Loader2 className="h-6 w-6 animate-spin text-brand-600" />
                      <div>
                        <div className="font-semibold text-slate-900">Đang xử lý batch import...</div>
                        <div className="text-xs text-slate-500">
                          Tệp: {job.fileName} — Trạng thái: {job.status}
                        </div>
                      </div>
                    </>
                  )}
                  {job.status === 'Completed' && (
                    <>
                      <CheckCircle2 className="h-6 w-6 text-emerald-600" />
                      <div>
                        <div className="font-semibold text-emerald-900">Hoàn tất Import dữ liệu</div>
                        <div className="text-xs text-emerald-700">
                          Tệp: {job.fileName} — Trạng thái: {job.status}
                        </div>
                      </div>
                    </>
                  )}
                  {job.status === 'Failed' && (
                    <>
                      <AlertCircle className="h-6 w-6 text-red-600" />
                      <div>
                        <div className="font-semibold text-red-900">Import thất bại</div>
                        <div className="text-xs text-red-700">
                          Tệp: {job.fileName} — Trạng thái: {job.status}
                        </div>
                      </div>
                    </>
                  )}
                </div>
              </div>

              <div className="grid grid-cols-2 gap-3 sm:grid-cols-4">
                <div className="rounded-xl border border-slate-200 p-3.5">
                  <div className="text-xs text-slate-500">Tổng dòng</div>
                  <div className="mt-1 text-lg font-bold text-slate-900">{job.totalRows}</div>
                </div>
                <div className="rounded-xl border border-emerald-200 bg-emerald-50/50 p-3.5">
                  <div className="text-xs text-emerald-700">Đã thêm mới</div>
                  <div className="mt-1 text-lg font-bold text-emerald-800">{job.insertedRows}</div>
                </div>
                <div className="rounded-xl border border-blue-200 bg-blue-50/50 p-3.5">
                  <div className="text-xs text-blue-700">Đã cập nhật</div>
                  <div className="mt-1 text-lg font-bold text-blue-800">{job.updatedRows}</div>
                </div>
                <div className="rounded-xl border border-red-200 bg-red-50/50 p-3.5">
                  <div className="text-xs text-red-700">Thất bại / Bỏ qua</div>
                  <div className="mt-1 text-lg font-bold text-red-800">{job.failedRows}</div>
                </div>
              </div>

              {job.errors.length > 0 && (
                <div className="max-h-48 overflow-y-auto rounded-lg border border-red-200">
                  <table className="min-w-full divide-y divide-red-200 text-xs">
                    <thead className="bg-red-50 text-left font-semibold text-red-800">
                      <tr>
                        <th className="px-3 py-2">Dòng</th>
                        <th className="px-3 py-2">Mã lỗi</th>
                        <th className="px-3 py-2">Chi tiết</th>
                      </tr>
                    </thead>
                    <tbody className="divide-y divide-red-100 bg-white">
                      {job.errors.map((e, i) => (
                        <tr key={`${e.rowNumber}-${e.code}-${i}`}>
                          <td className="px-3 py-2">{e.rowNumber}</td>
                          <td className="px-3 py-2 font-mono text-red-700">{e.code}</td>
                          <td className="px-3 py-2">{e.message}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}
            </div>
          )}
        </div>

        <div className="flex items-center justify-end gap-2 border-t border-slate-200 bg-slate-50 px-6 py-3.5">
          {step === 1 ? (
            <>
              <button
                type="button"
                onClick={onClose}
                className="rounded-lg border border-slate-300 bg-white px-4 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50"
              >
                Hủy
              </button>
              <button
                type="button"
                disabled={!preview || loading}
                onClick={handleConfirm}
                className="rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700 disabled:opacity-50"
              >
                {loading ? 'Đang gửi...' : 'Xác nhận Import'}
              </button>
            </>
          ) : (
            <button
              type="button"
              onClick={onClose}
              className="rounded-lg bg-slate-900 px-4 py-2 text-sm font-semibold text-white hover:bg-slate-800"
            >
              Đóng
            </button>
          )}
        </div>
      </div>
    </div>
  );
}
