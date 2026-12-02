import React, { useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  AlertTriangle,
  Eye,
  FileText,
  GitBranch,
  Plus,
  Search,
  Trash2,
  X,
} from 'lucide-react';
import { useAuth } from '../../app/AuthContext';
import { apiClient, ApiError } from '../../shared/api/apiClient';
import {
  PdfCitationDrawer,
  type PdfCitationDrawerProps,
} from '../../shared/components/PdfCitationDrawer';
import type {
  DocumentAccessLevel,
  DocumentDto,
  RagChunkHit,
} from '../../shared/api/types';
import { formatDateTime } from '../../shared/utils/format';
import { ContractSuggestionBanner } from './ContractSuggestionBanner';
import { UploadDocumentModal } from './UploadDocumentModal';
import {
  ACCESS_LEVEL_OPTIONS,
  DOCUMENT_STATUS_META,
  DOCUMENT_TYPE_OPTIONS,
  formatFileSize,
  getAccessLevelLabel,
  getDocumentStatusMeta,
  getDocumentTypeLabel,
} from './documentMeta';

type DrawerCitation = Omit<PdfCitationDrawerProps, 'onClose'>;

const INITIAL_DRAWER: DrawerCitation = {
  open: false,
  documentId: null,
  fileName: '',
  pageNumber: 1,
  sectionTitle: null,
  excerpt: '',
  downloadUrl: null,
  isRedacted: false,
};

function buildDocumentsUrl(docType: string, status: string, includeAllVersions: boolean): string {
  const params = new URLSearchParams();
  if (docType) params.set('docType', docType);
  if (status) params.set('status', status);
  if (includeAllVersions) params.set('includeAllVersions', 'true');
  const qs = params.toString();
  return qs ? `/api/v1/documents?${qs}` : '/api/v1/documents';
}

export function DocumentVaultPage() {
  const { role } = useAuth();
  const queryClient = useQueryClient();
  const isOwner = role === 'Owner';

  const [docTypeFilter, setDocTypeFilter] = useState('');
  const [statusFilter, setStatusFilter] = useState('');
  const [includeAllVersions, setIncludeAllVersions] = useState(false);

  const [searchQuery, setSearchQuery] = useState('');
  const [searchHits, setSearchHits] = useState<RagChunkHit[] | null>(null);
  const [searchError, setSearchError] = useState<string | null>(null);

  const [actionError, setActionError] = useState<string | null>(null);
  const [uploadModalOpen, setUploadModalOpen] = useState(false);
  const [versionTargetDoc, setVersionTargetDoc] = useState<DocumentDto | null>(null);
  const [drawerState, setDrawerState] = useState<DrawerCitation>(INITIAL_DRAWER);

  const listUrl = useMemo(
    () => buildDocumentsUrl(docTypeFilter, statusFilter, includeAllVersions),
    [docTypeFilter, statusFilter, includeAllVersions],
  );

  const documentsQuery = useQuery({
    queryKey: ['documents', docTypeFilter, statusFilter, includeAllVersions],
    queryFn: () => apiClient.get<DocumentDto[]>(listUrl),
  });

  const searchMutation = useMutation({
    mutationFn: (query: string) =>
      apiClient.post<RagChunkHit[]>('/api/v1/documents/search', {
        query,
        topK: 6,
        minScore: 0.01,
      }),
    onSuccess: (hits) => {
      setSearchHits(hits);
      setSearchError(null);
    },
    onError: (err) => {
      setSearchError(err instanceof ApiError ? err.message : 'Không thể tìm kiếm tài liệu.');
    },
  });

  const updateAclMutation = useMutation({
    mutationFn: ({ id, accessLevel }: { id: string; accessLevel: DocumentAccessLevel }) =>
      apiClient.patch<DocumentDto>(`/api/v1/documents/${id}/access-level`, { accessLevel }),
    onSuccess: () => {
      setActionError(null);
      queryClient.invalidateQueries({ queryKey: ['documents'] });
    },
    onError: (err) => {
      setActionError(err instanceof ApiError ? err.message : 'Không thể cập nhật phân quyền.');
    },
  });

  const deleteMutation = useMutation({
    mutationFn: (id: string) => apiClient.delete(`/api/v1/documents/${id}`),
    onSuccess: () => {
      setActionError(null);
      queryClient.invalidateQueries({ queryKey: ['documents'] });
    },
    onError: (err) => {
      setActionError(err instanceof ApiError ? err.message : 'Không thể xóa tài liệu.');
    },
  });

  const handleSearchSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    const trimmed = searchQuery.trim();
    if (!trimmed) {
      setSearchError('Vui lòng nhập nội dung cần tìm kiếm.');
      return;
    }
    searchMutation.mutate(trimmed);
  };

  const openDocumentPreview = (doc: DocumentDto) => {
    setDrawerState({
      open: true,
      documentId: doc.id,
      fileName: doc.fileName,
      pageNumber: 1,
      sectionTitle: getDocumentTypeLabel(doc.docType),
      excerpt: `${doc.title} — ${doc.fileName} (Phiên bản v${doc.versionNumber})`,
      downloadUrl: `/api/v1/documents/${doc.id}/download`,
      isRedacted: false,
    });
  };

  const openHitPreview = (hit: RagChunkHit) => {
    setDrawerState({
      open: true,
      documentId: hit.documentId,
      fileName: hit.fileName,
      pageNumber: hit.pageNumber,
      sectionTitle: hit.sectionTitle,
      excerpt: hit.excerpt,
      downloadUrl: `/api/v1/documents/${hit.documentId}/download`,
      isRedacted: false,
    });
  };

  const documents = documentsQuery.data ?? [];

  return (
    <div className="space-y-5">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-xl font-bold text-slate-900">Kho tài liệu &amp; Vector RAG</h1>
          <p className="text-sm text-slate-500">
            Quản lý hợp đồng, quy trình nội bộ (PDF/DOCX), phân quyền truy cập và tìm kiếm ngữ nghĩa Hybrid RAG.
          </p>
        </div>
        <button
          type="button"
          onClick={() => {
            setVersionTargetDoc(null);
            setUploadModalOpen(true);
          }}
          className="inline-flex items-center gap-2 rounded-lg bg-brand-600 px-4 py-2 text-sm font-semibold text-white hover:bg-brand-700"
        >
          <Plus className="h-4 w-4" />
          Tải tài liệu lên
        </button>
      </div>

      {/* Hybrid RAG Search Bar */}
      <section className="rounded-xl border border-slate-200 bg-white p-4">
        <form onSubmit={handleSearchSubmit} className="flex flex-wrap items-center gap-2.5">
          <div className="relative min-w-[240px] flex-1">
            <Search className="pointer-events-none absolute left-3 top-2.5 h-4 w-4 text-slate-400" />
            <input
              type="search"
              value={searchQuery}
              onChange={(e) => setSearchQuery(e.target.value)}
              placeholder="Tìm kiếm ngữ nghĩa trong tài liệu (Hybrid RAG)..."
              className="w-full rounded-lg border border-slate-300 py-2 pl-9 pr-3 text-sm focus:border-brand-500 focus:outline-none"
            />
          </div>
          <button
            type="submit"
            disabled={searchMutation.isPending}
            className="inline-flex items-center gap-2 rounded-lg bg-slate-900 px-4 py-2 text-sm font-semibold text-white hover:bg-slate-800 disabled:opacity-50"
          >
            <Search className="h-4 w-4" />
            {searchMutation.isPending ? 'Đang tìm...' : 'Tìm kiếm'}
          </button>
          {searchHits !== null && (
            <button
              type="button"
              onClick={() => {
                setSearchHits(null);
                setSearchError(null);
                setSearchQuery('');
              }}
              className="inline-flex items-center gap-1 rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50"
            >
              <X className="h-4 w-4" />
              Xóa kết quả
            </button>
          )}
        </form>

        {searchError && (
          <div className="mt-3 rounded-lg border border-red-200 bg-red-50 px-3.5 py-2 text-sm text-red-700">
            {searchError}
          </div>
        )}

        {searchHits !== null && (
          <div className="mt-4 space-y-2.5 border-t border-slate-100 pt-3">
            <div className="text-xs font-semibold uppercase tracking-wide text-slate-500">
              Kết quả tìm kiếm ngữ nghĩa ({searchHits.length})
            </div>
            {searchHits.length === 0 ? (
              <p className="text-sm text-slate-500">
                Không tìm thấy đoạn tài liệu phù hợp với truy vấn của bạn.
              </p>
            ) : (
              <div className="grid grid-cols-1 gap-3 md:grid-cols-2">
                {searchHits.map((hit, idx) => (
                  <div
                    key={`${hit.documentId}-${hit.pageNumber}-${idx}`}
                    className="flex flex-col justify-between rounded-xl border border-slate-200 bg-slate-50/70 p-3.5"
                  >
                    <div>
                      <div className="flex items-start justify-between gap-2">
                        <div className="min-w-0">
                          <div className="truncate text-sm font-semibold text-slate-900">
                            {hit.title}
                          </div>
                          <div className="truncate text-xs text-slate-500">
                            {hit.fileName} • Trang {hit.pageNumber}
                            {hit.sectionTitle ? ` • ${hit.sectionTitle}` : ''}
                          </div>
                        </div>
                        <span className="shrink-0 rounded-full bg-brand-50 px-2 py-0.5 text-[11px] font-semibold text-brand-700">
                          RRF {hit.rrfScore.toFixed(3)}
                        </span>
                      </div>
                      <p className="mt-2 line-clamp-3 text-xs leading-relaxed text-slate-700">
                        {hit.excerpt}
                      </p>
                    </div>
                    <div className="mt-3 flex justify-end">
                      <button
                        type="button"
                        onClick={() => openHitPreview(hit)}
                        className="inline-flex items-center gap-1.5 rounded-lg border border-brand-200 bg-white px-3 py-1.5 text-xs font-semibold text-brand-700 hover:bg-brand-50"
                      >
                        <Eye className="h-3.5 w-3.5" />
                        Xem trích dẫn
                      </button>
                    </div>
                  </div>
                ))}
              </div>
            )}
          </div>
        )}
      </section>

      {/* Filters */}
      <section className="flex flex-wrap items-center gap-3 rounded-xl border border-slate-200 bg-white px-4 py-3">
        <div className="flex items-center gap-2">
          <label htmlFor="filter-doctype" className="text-xs font-semibold text-slate-600">
            Loại tài liệu:
          </label>
          <select
            id="filter-doctype"
            value={docTypeFilter}
            onChange={(e) => setDocTypeFilter(e.target.value)}
            className="rounded-lg border border-slate-300 bg-white px-2.5 py-1.5 text-sm focus:border-brand-500 focus:outline-none"
          >
            <option value="">Tất cả loại</option>
            {DOCUMENT_TYPE_OPTIONS.map((opt) => (
              <option key={opt.value} value={opt.value}>
                {opt.label}
              </option>
            ))}
          </select>
        </div>

        <div className="flex items-center gap-2">
          <label htmlFor="filter-status" className="text-xs font-semibold text-slate-600">
            Trạng thái:
          </label>
          <select
            id="filter-status"
            value={statusFilter}
            onChange={(e) => setStatusFilter(e.target.value)}
            className="rounded-lg border border-slate-300 bg-white px-2.5 py-1.5 text-sm focus:border-brand-500 focus:outline-none"
          >
            <option value="">Tất cả trạng thái</option>
            {Object.entries(DOCUMENT_STATUS_META).map(([key, meta]) => (
              <option key={key} value={key}>
                {meta.label}
              </option>
            ))}
          </select>
        </div>

        <label className="ml-auto flex items-center gap-2 text-sm text-slate-700">
          <input
            type="checkbox"
            checked={includeAllVersions}
            onChange={(e) => setIncludeAllVersions(e.target.checked)}
            className="h-4 w-4 rounded border-slate-300 text-brand-600 focus:ring-brand-500"
          />
          <span>Hiện tất cả phiên bản</span>
        </label>
      </section>

      {actionError && (
        <div className="rounded-lg border border-red-200 bg-red-50 px-4 py-3 text-sm text-red-700">
          {actionError}
        </div>
      )}

      {/* Documents List */}
      <section className="space-y-3">
        {documentsQuery.isLoading ? (
          <div className="rounded-xl border border-slate-200 bg-white px-4 py-10 text-center text-sm text-slate-500">
            Đang tải danh sách tài liệu...
          </div>
        ) : documentsQuery.isError ? (
          <div className="rounded-xl border border-red-200 bg-red-50 px-4 py-6 text-center text-sm text-red-700">
            Không thể tải danh sách tài liệu. Vui lòng thử lại sau.
          </div>
        ) : documents.length === 0 ? (
          <div className="rounded-xl border border-slate-200 bg-white px-4 py-10 text-center text-sm text-slate-500">
            Chưa có tài liệu nào trong kho. Nhấn &ldquo;Tải tài liệu lên&rdquo; để bắt đầu.
          </div>
        ) : (
          documents.map((doc) => {
            const statusMeta = getDocumentStatusMeta(doc.status);
            return (
              <article
                key={doc.id}
                className="rounded-xl border border-slate-200 bg-white p-4 shadow-sm"
              >
                <div className="flex flex-wrap items-start justify-between gap-4">
                  <div className="min-w-0 flex-1 space-y-1">
                    <div className="flex flex-wrap items-center gap-2">
                      <FileText className="h-4 w-4 shrink-0 text-brand-600" />
                      <h2 className="truncate text-base font-semibold text-slate-900">
                        {doc.title}
                      </h2>
                      <span className="rounded-full bg-slate-100 px-2 py-0.5 text-xs font-semibold text-slate-700">
                        v{doc.versionNumber}
                      </span>
                      {doc.isLatest && (
                        <span className="rounded-full bg-brand-50 px-2 py-0.5 text-[11px] font-medium text-brand-700">
                          Bản mới nhất
                        </span>
                      )}
                      <span className="rounded-full bg-slate-100 px-2.5 py-0.5 text-xs font-medium text-slate-700">
                        {getDocumentTypeLabel(doc.docType)}
                      </span>
                      <span
                        className={`rounded-full px-2.5 py-0.5 text-xs font-semibold ${statusMeta.badgeClass}`}
                      >
                        {statusMeta.label}
                      </span>
                    </div>

                    <div className="flex flex-wrap items-center gap-x-4 gap-y-1 text-xs text-slate-500">
                      <span>Tệp: {doc.fileName}</span>
                      <span>Dung lượng: {formatFileSize(doc.fileSizeBytes)}</span>
                      <span>
                        {doc.pageCount} trang • {doc.chunkCount} đoạn chỉ mục
                      </span>
                      <span>Cập nhật: {formatDateTime(doc.updatedAt)}</span>
                    </div>

                    {doc.errorMessage && (
                      <div className="mt-2 inline-flex items-start gap-1.5 rounded-lg border border-red-200 bg-red-50 px-3 py-1.5 text-xs text-red-700">
                        <AlertTriangle className="mt-0.5 h-3.5 w-3.5 shrink-0" />
                        <span>{doc.errorMessage}</span>
                      </div>
                    )}
                  </div>

                  <div className="flex flex-wrap items-center gap-2">
                    {isOwner ? (
                      <select
                        aria-label={`Phân quyền cho ${doc.title}`}
                        value={doc.accessLevel}
                        disabled={updateAclMutation.isPending}
                        onChange={(e) =>
                          updateAclMutation.mutate({
                            id: doc.id,
                            accessLevel: e.target.value as DocumentAccessLevel,
                          })
                        }
                        className="rounded-lg border border-slate-300 bg-white px-2.5 py-1.5 text-xs font-medium text-slate-700 focus:border-brand-500 focus:outline-none"
                      >
                        {ACCESS_LEVEL_OPTIONS.map((opt) => (
                          <option key={opt.value} value={opt.value}>
                            {opt.label}
                          </option>
                        ))}
                      </select>
                    ) : (
                      <span className="rounded-lg border border-slate-200 bg-slate-50 px-2.5 py-1.5 text-xs font-medium text-slate-600">
                        {getAccessLevelLabel(doc.accessLevel)}
                      </span>
                    )}

                    <button
                      type="button"
                      onClick={() => openDocumentPreview(doc)}
                      className="inline-flex items-center gap-1.5 rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-xs font-semibold text-slate-700 hover:bg-slate-50"
                    >
                      <Eye className="h-3.5 w-3.5" />
                      Xem trước
                    </button>

                    <button
                      type="button"
                      onClick={() => {
                        setVersionTargetDoc(doc);
                        setUploadModalOpen(true);
                      }}
                      className="inline-flex items-center gap-1.5 rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-xs font-semibold text-slate-700 hover:bg-slate-50"
                    >
                      <GitBranch className="h-3.5 w-3.5" />
                      Phiên bản mới
                    </button>

                    <button
                      type="button"
                      disabled={deleteMutation.isPending}
                      onClick={() => deleteMutation.mutate(doc.id)}
                      className="inline-flex items-center gap-1.5 rounded-lg border border-red-200 bg-white px-3 py-1.5 text-xs font-semibold text-red-600 hover:bg-red-50 disabled:opacity-50"
                    >
                      <Trash2 className="h-3.5 w-3.5" />
                      Xóa
                    </button>
                  </div>
                </div>

                <ContractSuggestionBanner document={doc} />
              </article>
            );
          })
        )}
      </section>

      <UploadDocumentModal
        isOpen={uploadModalOpen}
        onClose={() => {
          setUploadModalOpen(false);
          setVersionTargetDoc(null);
        }}
        targetDocument={versionTargetDoc}
        onUploaded={() => {
          queryClient.invalidateQueries({ queryKey: ['documents'] });
        }}
      />

      <PdfCitationDrawer
        open={drawerState.open}
        documentId={drawerState.documentId}
        fileName={drawerState.fileName}
        pageNumber={drawerState.pageNumber}
        sectionTitle={drawerState.sectionTitle}
        excerpt={drawerState.excerpt}
        downloadUrl={drawerState.downloadUrl}
        isRedacted={drawerState.isRedacted}
        onClose={() => setDrawerState(INITIAL_DRAWER)}
      />
    </div>
  );
}
