const ROLE_LABELS: Record<string, string> = {
  Owner: 'Chủ doanh nghiệp',
  Accountant: 'Kế toán',
  WarehouseManager: 'Thủ kho',
  SalesStaff: 'Nhân viên kinh doanh',
  PlatformAdmin: 'Quản trị nền tảng',
};

const ORDER_STATUS_LABELS: Record<string, string> = {
  Draft: 'Nháp',
  Confirmed: 'Đã xác nhận',
  Completed: 'Hoàn tất',
  Cancelled: 'Đã hủy',
};

const PR_STATUS_LABELS: Record<string, string> = {
  Draft: 'Nháp',
  PendingApproval: 'Chờ duyệt',
  Approved: 'Đã duyệt',
  Ordered: 'Đã đặt hàng',
  PartiallyReceived: 'Nhận một phần',
  Received: 'Đã nhận đủ',
  Cancelled: 'Đã hủy',
};

export function formatVnd(amount: number | undefined | null): string {
  if (amount === undefined || amount === null || Number.isNaN(amount)) {
    return '—';
  }
  return new Intl.NumberFormat('vi-VN', {
    style: 'currency',
    currency: 'VND',
    maximumFractionDigits: 0,
  }).format(amount);
}

export function formatNumber(value: number | undefined | null): string {
  if (value === undefined || value === null || Number.isNaN(value)) {
    return '—';
  }
  return new Intl.NumberFormat('vi-VN', { maximumFractionDigits: 2 }).format(value);
}

export function formatDate(value: string | undefined | null): string {
  if (!value) return '—';
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return value;
  return new Intl.DateTimeFormat('vi-VN', {
    day: '2-digit',
    month: '2-digit',
    year: 'numeric',
  }).format(date);
}

export function formatDateTime(value: string | undefined | null): string {
  if (!value) return '—';
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return value;
  return new Intl.DateTimeFormat('vi-VN', {
    day: '2-digit',
    month: '2-digit',
    year: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
  }).format(date);
}

export function getRoleLabel(role: string | null | undefined): string {
  if (!role) return 'Chưa có vai trò';
  return ROLE_LABELS[role] ?? role;
}

export function getOrderStatusLabel(status: string): string {
  return ORDER_STATUS_LABELS[status] ?? status;
}

export function getPrStatusLabel(status: string): string {
  return PR_STATUS_LABELS[status] ?? status;
}
