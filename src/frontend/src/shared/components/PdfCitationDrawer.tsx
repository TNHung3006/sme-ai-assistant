import { useEffect, useState } from 'react';
import { AlertCircle, Download, FileText, Lock, X } from 'lucide-react';
import { apiClient, ApiError } from '../api/apiClient';

export interface PdfCitationDrawerProps {
  open: boolean;
  documentId: string | null;
  fileName: string;
  pageNumber: number;
  sectionTitle?: string | null;
  excerpt: string;
  downloadUrl?: string | null;
  isRedacted?: boolean;
  onClose: () => void;
}

const REDACTED_COPY = '[Tài liệu đã bị xóa hoặc bạn không còn quyền truy cập]';

/**
 * Reusable side drawer for inspecting PDF/DOCX citations with live ACL redaction support.
 */
export function PdfCitationDrawer({
  open,
  documentId,
  fileName,
  pageNumber,
  sectionTitle,
  excerpt,
  downloadUrl,
  isRedacted = false,
  onClose,
}: PdfCitationDrawerProps) {
  const [blobUrl, setBlobUrl] = useState<string | null>(null);
  const [blobMimeType, setBlobMimeType] = useState<string>('');
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (!open || isRedacted || !documentId) {
      setBlobUrl(null);
      setBlobMimeType('');
      setLoading(false);
      setError(null);
      return;
    }

    let cancelled = false;
    let createdObjectUrl: string | null = null;
    const targetUrl = downloadUrl || `/api/v1/documents/${documentId}/download`;

    setLoading(true);
    setError(null);
    setBlobUrl(null);

    apiClient
      .getBlob(targetUrl)
      .then((blob) => {
        if (cancelled) return;
        setBlobMimeType(blob.type || '');
        if (typeof URL.createObjectURL === 'function') {
          createdObjectUrl = URL.createObjectURL(blob);
          setBlobUrl(createdObjectUrl);
        }
      })
      .catch((err) => {
        if (cancelled) return;
        setError(err instanceof ApiError ? err.message : 'Không thể tải tệp tài liệu để xem trước.');
      })
      .finally(() => {
        if (!cancelled) {
          setLoading(false);
        }
      });

    return () => {
      cancelled = true;
      if (createdObjectUrl && typeof URL.revokeObjectURL === 'function') {
        URL.revokeObjectURL(createdObjectUrl);
      }
    };
  }, [open, isRedacted, documentId, downloadUrl]);

  if (!open) {
    return null;
  }

  const isPdf =
    fileName.toLowerCase().endsWith('.pdf') || blobMimeType.toLowerCase().includes('pdf');
  const safePage = pageNumber > 0 ? pageNumber : 1;

  return (
    <div
      className="fixed inset-0 z-50 flex justify-end bg-slate-900/40"
      role="dialog"
      aria-modal="true"
      aria-label="Trích dẫn tài liệu"
    >
      <div className="fixed inset-0" onClick={onClose} aria-hidden="true" />
      <aside className="relative z-10 flex h-full w-full max-w-2xl flex-col bg-white shadow-2xl">
        <header className="flex items-start justify-between gap-3 border-b border-slate-200 px-5 py-4">
          <div className="min-w-0">
            <div className="flex items-center gap-2 text-xs font-semibold uppercase tracking-wide text-brand-700">
              <FileText className="h-4 w-4 shrink-0" />
              <span>Trích dẫn tài liệu</span>
              <span className="rounded-full bg-brand-50 px-2 py-0.5 text-[11px] font-semibold text-brand-700">
                Trang {safePage}
              </span>
            </div>
            <h2 className="mt-1 truncate text-base font-bold text-slate-900">{fileName}</h2>
            {sectionTitle && (
              <p className="mt-0.5 truncate text-xs text-slate-500">{sectionTitle}</p>
            )}
          </div>
          <button
            type="button"
            aria-label="Đóng khung xem trích dẫn"
            onClick={onClose}
            className="rounded-lg p-1.5 text-slate-500 hover:bg-slate-100 hover:text-slate-700"
          >
            <X className="h-5 w-5" />
          </button>
        </header>

        <div className="flex-1 space-y-4 overflow-y-auto p-5">
          {isRedacted ? (
            <div className="rounded-xl border border-amber-200 bg-amber-50 p-5 text-amber-900">
              <div className="flex items-start gap-3">
                <Lock className="mt-0.5 h-5 w-5 shrink-0 text-amber-600" />
                <div className="space-y-1">
                  <p className="text-sm font-semibold">Không thể hiển thị tài liệu</p>
                  <p className="text-sm">{REDACTED_COPY}</p>
                </div>
              </div>
            </div>
          ) : (
            <>
              <section className="rounded-xl border border-brand-100 bg-brand-50/60 p-4">
                <div className="mb-1.5 text-xs font-semibold uppercase tracking-wide text-brand-700">
                  Đoạn trích dẫn liên quan
                </div>
                <blockquote className="whitespace-pre-wrap text-sm leading-relaxed text-slate-800">
                  {excerpt}
                </blockquote>
              </section>

              <div className="flex flex-wrap items-center justify-between gap-2">
                <span className="text-xs font-medium text-slate-500">
                  Xem trước tài liệu tại trang {safePage}
                </span>
                {blobUrl && (
                  <a
                    href={blobUrl}
                    download={fileName}
                    className="inline-flex items-center gap-1.5 rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-xs font-semibold text-slate-700 hover:bg-slate-50"
                  >
                    <Download className="h-3.5 w-3.5" />
                    Tải xuống
                  </a>
                )}
              </div>

              {loading && (
                <div className="flex h-64 items-center justify-center rounded-xl border border-dashed border-slate-200 bg-slate-50 text-sm text-slate-500">
                  Đang tải xem trước tài liệu...
                </div>
              )}

              {error && !loading && (
                <div className="flex items-start gap-2 rounded-xl border border-red-200 bg-red-50 p-4 text-sm text-red-700">
                  <AlertCircle className="mt-0.5 h-4 w-4 shrink-0" />
                  <span>{error}</span>
                </div>
              )}

              {!loading && !error && blobUrl && isPdf && (
                <iframe
                  title={`Xem trước ${fileName}`}
                  src={`${blobUrl}#page=${safePage}`}
                  className="h-[480px] w-full rounded-xl border border-slate-200 bg-slate-100"
                />
              )}

              {!loading && !error && blobUrl && !isPdf && (
                <div className="rounded-xl border border-slate-200 bg-slate-50 p-6 text-center">
                  <FileText className="mx-auto h-10 w-10 text-slate-400" />
                  <p className="mt-2 text-sm font-semibold text-slate-800">
                    Trình duyệt không hỗ trợ xem trực tiếp tệp DOCX
                  </p>
                  <p className="mt-1 text-xs text-slate-500">
                    Vui lòng xem đoạn trích dẫn phía trên hoặc tải tệp về máy để mở bằng Microsoft Word.
                  </p>
                  <a
                    href={blobUrl}
                    download={fileName}
                    className="mt-4 inline-flex items-center gap-2 rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700"
                  >
                    <Download className="h-4 w-4" />
                    Tải xuống tệp DOCX
                  </a>
                </div>
              )}
            </>
          )}
        </div>
      </aside>
    </div>
  );
}
