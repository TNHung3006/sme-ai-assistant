import type {
  DocumentAccessLevel,
  DocumentStatus,
  DocumentType,
} from '../../shared/api/types';

export const DOCUMENT_TYPE_OPTIONS: { value: DocumentType; label: string }[] = [
  { value: 'Contract', label: 'Hợp đồng' },
  { value: 'Invoice', label: 'Hóa đơn / Chứng từ' },
  { value: 'Sop', label: 'Quy trình chuẩn (SOP)' },
  { value: 'Policy', label: 'Chính sách nội bộ' },
  { value: 'Other', label: 'Khác' },
];

export const ACCESS_LEVEL_OPTIONS: { value: DocumentAccessLevel; label: string }[] = [
  { value: 'PublicInternal', label: 'Nội bộ chung (PublicInternal)' },
  { value: 'Sales', label: 'Kinh doanh (Sales)' },
  { value: 'Warehouse', label: 'Kho vận (Warehouse)' },
  { value: 'Finance', label: 'Tài chính - Kế toán (Finance)' },
  { value: 'ExecutiveConfidential', label: 'Bảo mật Ban giám đốc (ExecutiveConfidential)' },
];

const ROLE_ALLOWED_ACCESS_LEVELS: Record<string, DocumentAccessLevel[]> = {
  Owner: ['PublicInternal', 'Sales', 'Warehouse', 'Finance', 'ExecutiveConfidential'],
  Accountant: ['PublicInternal', 'Finance'],
  WarehouseManager: ['PublicInternal', 'Warehouse'],
  SalesStaff: ['PublicInternal', 'Sales'],
};

export function getAllowedAccessLevelsForRole(role: string | null | undefined): DocumentAccessLevel[] {
  if (!role) return [];
  return ROLE_ALLOWED_ACCESS_LEVELS[role] ?? [];
}

export const DOCUMENT_STATUS_META: Record<
  DocumentStatus,
  { label: string; badgeClass: string }
> = {
  Pending: {
    label: 'Chờ xử lý',
    badgeClass: 'bg-slate-100 text-slate-700',
  },
  Indexing: {
    label: 'Đang lập chỉ mục',
    badgeClass: 'bg-blue-100 text-blue-700',
  },
  Ready: {
    label: 'Sẵn sàng',
    badgeClass: 'bg-emerald-100 text-emerald-700',
  },
  PausedQuota: {
    label: 'Tạm dừng (Hết hạn mức)',
    badgeClass: 'bg-amber-100 text-amber-800',
  },
  Failed: {
    label: 'Lỗi xử lý',
    badgeClass: 'bg-red-100 text-red-700',
  },
};

export function getDocumentTypeLabel(docType: string): string {
  return DOCUMENT_TYPE_OPTIONS.find((opt) => opt.value === docType)?.label ?? docType;
}

export function getAccessLevelLabel(accessLevel: string): string {
  return ACCESS_LEVEL_OPTIONS.find((opt) => opt.value === accessLevel)?.label ?? accessLevel;
}

export function getDocumentStatusMeta(status: string): { label: string; badgeClass: string } {
  return (
    DOCUMENT_STATUS_META[status as DocumentStatus] ?? {
      label: status,
      badgeClass: 'bg-slate-100 text-slate-700',
    }
  );
}

export function formatFileSize(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes < 0) return '—';
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(2)} MB`;
}
