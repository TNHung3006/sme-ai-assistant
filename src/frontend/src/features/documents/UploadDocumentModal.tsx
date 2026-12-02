import React, { useEffect, useMemo, useState } from 'react';
import { FileUp, Upload, X } from 'lucide-react';
import { useAuth } from '../../app/AuthContext';
import { apiClient, ApiError } from '../../shared/api/apiClient';
import type {
  DocumentAccessLevel,
  DocumentDto,
  DocumentType,
} from '../../shared/api/types';
import {
  ACCESS_LEVEL_OPTIONS,
  DOCUMENT_TYPE_OPTIONS,
  formatFileSize,
  getAllowedAccessLevelsForRole,
} from './documentMeta';

const MAX_FILE_SIZE_BYTES = 25 * 1024 * 1024;
const ALLOWED_EXTENSIONS = ['.pdf', '.docx'];

export interface UploadDocumentModalProps {
  isOpen: boolean;
  onClose: () => void;
  onUploaded: (doc: DocumentDto) => void;
  /** When set, uploads a new version into this versionGroupId */
  targetDocument?: DocumentDto | null;
}

function hasAllowedExtension(fileName: string): boolean {
  const lower = fileName.trim().toLowerCase();
  return ALLOWED_EXTENSIONS.some((ext) => lower.endsWith(ext));
}

function stripExtension(fileName: string): string {
  return fileName.replace(/\.(pdf|docx)$/i, '');
}

/**
 * Modal for uploading new PDF/DOCX documents or uploading a new version of an existing document.
 */
export function UploadDocumentModal({
  isOpen,
  onClose,
  onUploaded,
  targetDocument = null,
}: UploadDocumentModalProps) {
  const { role } = useAuth();
  const allowedLevels = useMemo(() => getAllowedAccessLevelsForRole(role), [role]);
  const allowedAccessOptions = useMemo(
    () => ACCESS_LEVEL_OPTIONS.filter((opt) => allowedLevels.includes(opt.value)),
    [allowedLevels],
  );

  const [file, setFile] = useState<File | null>(null);
  const [title, setTitle] = useState('');
  const [docType, setDocType] = useState<DocumentType>('Contract');
  const [accessLevel, setAccessLevel] = useState<DocumentAccessLevel>('PublicInternal');
  const [forceVisionOcr, setForceVisionOcr] = useState(false);
  const [isDragging, setIsDragging] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (!isOpen) return;
    setFile(null);
    setError(null);
    setSubmitting(false);
    setIsDragging(false);

    if (targetDocument) {
      setTitle(targetDocument.title);
      setDocType((targetDocument.docType as DocumentType) || 'Other');
      const targetLevel = targetDocument.accessLevel as DocumentAccessLevel;
      setAccessLevel(
        allowedLevels.includes(targetLevel) ? targetLevel : (allowedLevels[0] ?? 'PublicInternal'),
      );
      setForceVisionOcr(targetDocument.forceVisionOcr);
    } else {
      setTitle('');
      setDocType('Contract');
      setAccessLevel(allowedLevels[0] ?? 'PublicInternal');
      setForceVisionOcr(false);
    }
  }, [isOpen, targetDocument, allowedLevels]);

  if (!isOpen) {
    return null;
  }

  const validateAndSelectFile = (candidate: File | null) => {
    if (!candidate) return;
    if (!hasAllowedExtension(candidate.name)) {
      setFile(null);
      setError('Chỉ hỗ trợ tệp định dạng .pdf hoặc .docx.');
      return;
    }
    if (candidate.size > MAX_FILE_SIZE_BYTES) {
      setFile(null);
      setError('Kích thước tệp vượt quá giới hạn tối đa 25 MB.');
      return;
    }

    setError(null);
    setFile(candidate);
    if (!title.trim()) {
      setTitle(stripExtension(candidate.name));
    }
  };

  const handleFileInputChange = (e: React.ChangeEvent<HTMLInputElement>) => {
    const selected = e.target.files?.[0] ?? null;
    validateAndSelectFile(selected);
  };

  const handleDrop = (e: React.DragEvent<HTMLDivElement>) => {
    e.preventDefault();
    setIsDragging(false);
    const dropped = e.dataTransfer.files?.[0] ?? null;
    validateAndSelectFile(dropped);
  };

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!file) {
      setError('Vui lòng chọn tệp PDF hoặc DOCX để tải lên.');
      return;
    }

    setSubmitting(true);
    setError(null);
    try {
      const formData = new FormData();
      formData.append('file', file);
      if (title.trim()) {
        formData.append('title', title.trim());
      }
      formData.append('docType', docType);
      formData.append('accessLevel', accessLevel);
      formData.append('forceVisionOcr', String(forceVisionOcr));

      const endpoint = targetDocument
        ? `/api/v1/documents/${targetDocument.versionGroupId}/versions`
        : '/api/v1/documents';

      const created = await apiClient.post<DocumentDto>(endpoint, formData);
      onUploaded(created);
      onClose();
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'Không thể tải tài liệu lên.');
    } finally {
      setSubmitting(false);
    }
  };

  const isNewVersion = Boolean(targetDocument);

  return (
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-slate-900/40 p-4"
      role="dialog"
      aria-modal="true"
      aria-label={isNewVersion ? 'Tải lên phiên bản mới' : 'Tải tài liệu lên'}
    >
      <div className="w-full max-w-lg rounded-2xl bg-white shadow-xl">
        <header className="flex items-center justify-between border-b border-slate-200 px-6 py-4">
          <div>
            <h2 className="text-lg font-bold text-slate-900">
              {isNewVersion ? 'Tải lên phiên bản mới' : 'Tải tài liệu lên Kho RAG'}
            </h2>
            {isNewVersion && targetDocument && (
              <p className="text-xs text-slate-500">
                Nhóm tài liệu: {targetDocument.title} (Hiện tại v{targetDocument.versionNumber})
              </p>
            )}
          </div>
          <button
            type="button"
            aria-label="Đóng"
            onClick={onClose}
            className="rounded-lg p-1.5 text-slate-500 hover:bg-slate-100"
          >
            <X className="h-5 w-5" />
          </button>
        </header>

        <form onSubmit={handleSubmit} className="space-y-4 p-6">
          <div
            onDragOver={(e) => {
              e.preventDefault();
              setIsDragging(true);
            }}
            onDragLeave={() => setIsDragging(false)}
            onDrop={handleDrop}
            className={`rounded-xl border-2 border-dashed p-5 text-center transition-colors ${
              isDragging
                ? 'border-brand-500 bg-brand-50'
                : 'border-slate-300 bg-slate-50 hover:border-slate-400'
            }`}
          >
            <FileUp className="mx-auto h-8 w-8 text-brand-600" />
            <p className="mt-2 text-sm font-medium text-slate-700">
              Kéo thả tệp vào đây hoặc chọn từ máy tính
            </p>
            <p className="mt-0.5 text-xs text-slate-500">
              Hỗ trợ định dạng .pdf, .docx — Tối đa 25 MB
            </p>
            <label
              htmlFor="document-file-input"
              className="mt-3 inline-flex cursor-pointer items-center gap-1.5 rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-xs font-semibold text-slate-700 hover:bg-slate-100"
            >
              <Upload className="h-3.5 w-3.5" />
              Chọn tệp tài liệu
            </label>
            <input
              id="document-file-input"
              aria-label="Chọn tệp tài liệu"
              type="file"
              accept=".pdf,.docx"
              onChange={handleFileInputChange}
              className="sr-only"
            />
            {file && (
              <div className="mt-3 rounded-lg bg-white px-3 py-2 text-xs font-medium text-slate-700 shadow-sm">
                Đã chọn: <span className="font-semibold text-slate-900">{file.name}</span> (
                {formatFileSize(file.size)})
              </div>
            )}
          </div>

          {error && (
            <div className="rounded-lg border border-red-200 bg-red-50 px-3.5 py-2.5 text-sm text-red-700">
              {error}
            </div>
          )}

          <div>
            <label htmlFor="doc-title-input" className="block text-sm font-medium text-slate-700">
              Tiêu đề tài liệu
            </label>
            <input
              id="doc-title-input"
              type="text"
              value={title}
              onChange={(e) => setTitle(e.target.value)}
              placeholder="Ví dụ: Hợp đồng cung cấp dịch vụ 2026"
              maxLength={255}
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm focus:border-brand-500 focus:outline-none"
            />
          </div>

          <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
            <div>
              <label htmlFor="doc-type-select" className="block text-sm font-medium text-slate-700">
                Loại tài liệu
              </label>
              <select
                id="doc-type-select"
                value={docType}
                onChange={(e) => setDocType(e.target.value as DocumentType)}
                className="mt-1 w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm focus:border-brand-500 focus:outline-none"
              >
                {DOCUMENT_TYPE_OPTIONS.map((opt) => (
                  <option key={opt.value} value={opt.value}>
                    {opt.label}
                  </option>
                ))}
              </select>
            </div>

            <div>
              <label
                htmlFor="doc-access-level-select"
                className="block text-sm font-medium text-slate-700"
              >
                Phân quyền truy cập
              </label>
              <select
                id="doc-access-level-select"
                value={accessLevel}
                onChange={(e) => setAccessLevel(e.target.value as DocumentAccessLevel)}
                className="mt-1 w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm focus:border-brand-500 focus:outline-none"
              >
                {allowedAccessOptions.map((opt) => (
                  <option key={opt.value} value={opt.value}>
                    {opt.label}
                  </option>
                ))}
              </select>
            </div>
          </div>

          <label className="flex items-start gap-2.5 rounded-lg border border-slate-200 bg-slate-50 p-3 text-sm text-slate-700">
            <input
              type="checkbox"
              checked={forceVisionOcr}
              onChange={(e) => setForceVisionOcr(e.target.checked)}
              className="mt-0.5 h-4 w-4 rounded border-slate-300 text-brand-600 focus:ring-brand-500"
            />
            <span>
              <span className="font-medium text-slate-900">Bắt buộc nhận dạng ảnh OCR (Vision OCR)</span>
              <span className="block text-xs text-slate-500">
                Bật tùy chọn này nếu PDF là bản scan/ảnh chụp để trích xuất văn bản chính xác hơn.
              </span>
            </span>
          </label>

          <div className="flex items-center justify-end gap-2 border-t border-slate-200 pt-4">
            <button
              type="button"
              onClick={onClose}
              className="rounded-lg border border-slate-300 bg-white px-4 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50"
            >
              Hủy
            </button>
            <button
              type="submit"
              disabled={submitting || !file || allowedAccessOptions.length === 0}
              className="inline-flex items-center gap-2 rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700 disabled:cursor-not-allowed disabled:opacity-50"
            >
              {submitting
                ? 'Đang tải lên...'
                : isNewVersion
                  ? 'Tải phiên bản mới'
                  : 'Tải tài liệu lên'}
            </button>
          </div>
        </form>
      </div>
    </div>
  );
}
