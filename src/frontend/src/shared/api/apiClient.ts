import type { AuthResponse } from './types';

const VIETNAMESE_ERROR_MESSAGES: Record<string, string> = {
  INVALID_CREDENTIALS: 'Email hoặc mật khẩu không đúng.',
  INVALID_REFRESH_TOKEN: 'Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.',
  REFRESH_TOKEN_REUSED: 'Phiên đăng nhập không hợp lệ. Vui lòng đăng nhập lại.',
  REFRESH_TOKEN_EXPIRED: 'Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.',
  TENANT_ACCESS_DENIED: 'Bạn không có quyền truy cập workspace này.',
  TENANT_INACTIVE: 'Workspace này đã bị tạm ngưng.',
  USER_INACTIVE: 'Tài khoản của bạn đã bị vô hiệu hóa.',
  NO_ACTIVE_WORKSPACE: 'Tài khoản chưa thuộc workspace hoạt động nào.',
  MEMBERSHIP_REVOKED: 'Quyền truy cập workspace của bạn đã bị thu hồi.',
  FORBIDDEN_ROLE: 'Vai trò hiện tại không có quyền thực hiện thao tác này.',
  COST_PRICE_FORBIDDEN: 'Chỉ Chủ doanh nghiệp (Owner) mới được phép nhập cột Giá vốn (cost_price).',
  UNIT_COST_FORBIDDEN: 'Chỉ Chủ doanh nghiệp (Owner) mới được phép nhập cột Đơn giá vốn (unit_cost).',
  TENANT_SLUG_EXISTS: 'Mã slug workspace đã tồn tại.',
  PRODUCT_SKU_EXISTS: 'Mã SKU sản phẩm đã tồn tại.',
  INSUFFICIENT_STOCK: 'Tồn kho khả dụng không đủ.',
  LAST_OWNER_PROTECTED: 'Không thể hạ quyền hoặc thu hồi Chủ doanh nghiệp cuối cùng.',
  INVITATION_NOT_FOUND: 'Lời mời không tồn tại hoặc đã hết hạn.',
  INVITATION_ALREADY_ACCEPTED: 'Lời mời này đã được chấp nhận trước đó.',
  UNSUPPORTED_FILE_FORMAT: 'Chỉ hỗ trợ tệp định dạng .xlsx hoặc .csv.',
  EMPTY_IMPORT_FILE: 'Tệp tải lên rỗng hoặc không có dữ liệu.',
  FILE_TOO_LARGE: 'Kích thước tệp vượt quá giới hạn cho phép.',
  INVALID_IMPORT_STATUS: 'Trạng thái công việc import không hợp lệ.',
  INVALID_COLUMN_MAPPING: 'Ánh xạ cột không hợp lệ với tiêu đề tệp.',
  INVALID_DOC_TYPE: 'Loại tài liệu không hợp lệ.',
  INVALID_ACCESS_LEVEL: 'Mức phân quyền tài liệu không hợp lệ.',
  ACCESS_LEVEL_FORBIDDEN: 'Vai trò hiện tại không được phép gán mức phân quyền này.',
  EMPTY_DOCUMENT_FILE: 'Vui lòng chọn tệp tài liệu để tải lên.',
  INVALID_DOCUMENT_FORMAT: 'Chỉ hỗ trợ tệp định dạng .pdf hoặc .docx.',
  DOCUMENT_NOT_FOUND: 'Không tìm thấy tài liệu hoặc tài liệu đã bị xóa.',
  DOCUMENT_ACCESS_DENIED: 'Bạn không có quyền truy cập tài liệu này.',
  INVALID_SEARCH_QUERY: 'Vui lòng nhập từ khóa tìm kiếm.',
  CONTRACT_NO_EXISTS: 'Số hợp đồng đã tồn tại trong hệ thống.',
  INVALID_CONTRACT_NO: 'Số hợp đồng không hợp lệ.',
  INVALID_COUNTERPARTY_TYPE: 'Loại đối tác phải là Khách hàng, Nhà cung cấp hoặc Đối tác.',
  INVALID_DATE_RANGE: 'Ngày kết thúc hợp đồng phải lớn hơn hoặc bằng ngày bắt đầu.',
  INVALID_CONTRACT_STATUS: 'Trạng thái hợp đồng không hợp lệ.',
  QUOTA_EXHAUSTED: 'Hạn mức token AI tháng này đã hết. Bạn vẫn có thể chỉnh sửa thủ công và phê duyệt bình thường.',
  APPROVAL_ESCALATED_TO_OWNER: 'Đề xuất vượt hạn mức quản lý kho và đã được chuyển lên Chủ doanh nghiệp phê duyệt.',
  PROPOSAL_ALREADY_PROCESSED: 'Đề xuất này đã được xử lý trước đó.',
  PROPOSAL_EXPIRED: 'Đề xuất đã quá hạn phê duyệt.',
  PROPOSAL_NOT_FOUND: 'Không tìm thấy đề xuất phê duyệt.',
  ANOMALY_NOT_FOUND: 'Không tìm thấy cảnh báo.',
  INVALID_REJECTION_REASON: 'Vui lòng nhập lý do từ chối.',
  INVALID_EMAIL_PAYLOAD: 'Thông tin email người nhận, tiêu đề hoặc nội dung không hợp lệ.',
  ORDER_ORIGIN_CONFLICT: 'Không thể ghi đè đơn hàng được tạo từ ERP nội bộ.',
  INVOICE_ORIGIN_CONFLICT: 'Không thể ghi đè hóa đơn được tạo từ ERP nội bộ.',
  API_KEY_NOT_FOUND: 'Không tìm thấy API Sync Key.',
  INVALID_API_KEY_NAME: 'Vui lòng nhập tên API Key hợp lệ.',
  INVALID_API_KEY_SCOPES: 'Vui lòng chọn ít nhất một phạm vi đồng bộ (scope) hợp lệ.',
  INVALID_API_KEY_EXPIRY: 'Thời điểm hết hạn phải lớn hơn thời điểm hiện tại.',
};

export class ApiError extends Error {
  readonly status: number;
  readonly code: string;

  constructor(status: number, code: string, message: string) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
    this.code = code;
  }
}

let accessToken: string | null = null;
let refreshPromise: Promise<AuthResponse | null> | null = null;
let onSessionRefreshed: ((auth: AuthResponse) => void) | null = null;
let onSessionExpired: (() => void) | null = null;

export function setAccessToken(token: string | null): void {
  accessToken = token;
}

export function getAccessToken(): string | null {
  return accessToken;
}

export function registerAuthCallbacks(callbacks: {
  onRefreshed: (auth: AuthResponse) => void;
  onExpired: () => void;
}): void {
  onSessionRefreshed = callbacks.onRefreshed;
  onSessionExpired = callbacks.onExpired;
}

export function translateApiError(code: string | undefined, fallbackMessage?: string): string {
  if (code && VIETNAMESE_ERROR_MESSAGES[code]) {
    return VIETNAMESE_ERROR_MESSAGES[code];
  }
  return fallbackMessage || 'Đã xảy ra lỗi không xác định. Vui lòng thử lại.';
}

async function parseErrorResponse(response: Response): Promise<ApiError> {
  let code = `HTTP_${response.status}`;
  let serverMessage = response.statusText || 'Lỗi kết nối máy chủ.';

  try {
    const text = await response.text();
    if (text) {
      const parsed = JSON.parse(text) as { code?: string; message?: string; title?: string };
      if (parsed.code) code = parsed.code;
      if (parsed.message) serverMessage = parsed.message;
      else if (parsed.title) serverMessage = parsed.title;
    }
  } catch {
    // Keep default status error when body is not JSON
  }

  return new ApiError(response.status, code, translateApiError(code, serverMessage));
}

export async function refreshAccessToken(): Promise<AuthResponse | null> {
  if (refreshPromise) {
    return refreshPromise;
  }

  refreshPromise = (async () => {
    try {
      const response = await fetch('/api/v1/auth/refresh', {
        method: 'POST',
        credentials: 'include',
      });

      if (!response.ok) {
        setAccessToken(null);
        onSessionExpired?.();
        return null;
      }

      const auth = (await response.json()) as AuthResponse;
      setAccessToken(auth.accessToken);
      onSessionRefreshed?.(auth);
      return auth;
    } catch {
      return null;
    } finally {
      refreshPromise = null;
    }
  })();

  return refreshPromise;
}

export interface RequestOptions extends Omit<RequestInit, 'body'> {
  body?: unknown;
  skipAuthRefresh?: boolean;
}

async function executeFetch(path: string, options: RequestOptions): Promise<Response> {
  const headers = new Headers(options.headers);
  const isFormData = typeof FormData !== 'undefined' && options.body instanceof FormData;

  if (!isFormData && options.body !== undefined && !headers.has('Content-Type')) {
    headers.set('Content-Type', 'application/json');
  }

  if (accessToken && !headers.has('Authorization')) {
    headers.set('Authorization', `Bearer ${accessToken}`);
  }

  const body: BodyInit | undefined =
    options.body === undefined
      ? undefined
      : isFormData
        ? (options.body as FormData)
        : JSON.stringify(options.body);

  return fetch(path, {
    ...options,
    headers,
    body,
    credentials: 'include',
  });
}

async function executeFetchWithRefresh(path: string, options: RequestOptions = {}): Promise<Response> {
  let response = await executeFetch(path, options);

  if (
    response.status === 401 &&
    !options.skipAuthRefresh &&
    !path.startsWith('/api/v1/auth/login') &&
    !path.startsWith('/api/v1/auth/refresh')
  ) {
    const refreshed = await refreshAccessToken();
    if (refreshed?.accessToken) {
      response = await executeFetch(path, options);
    }
  }

  if (!response.ok) {
    throw await parseErrorResponse(response);
  }

  return response;
}

export async function apiRequest<T>(path: string, options: RequestOptions = {}): Promise<T> {
  const response = await executeFetchWithRefresh(path, options);

  if (response.status === 204) {
    return undefined as T;
  }

  const text = await response.text();
  if (!text) {
    return undefined as T;
  }

  return JSON.parse(text) as T;
}

export async function apiRequestBlob(path: string, options: RequestOptions = {}): Promise<Blob> {
  const response = await executeFetchWithRefresh(path, { ...options, method: 'GET' });
  return response.blob();
}

export const apiClient = {
  get: <T>(path: string, options?: RequestOptions) =>
    apiRequest<T>(path, { ...options, method: 'GET' }),
  getBlob: (path: string, options?: RequestOptions) =>
    apiRequestBlob(path, options),
  post: <T>(path: string, body?: unknown, options?: RequestOptions) =>
    apiRequest<T>(path, { ...options, method: 'POST', body }),
  put: <T>(path: string, body?: unknown, options?: RequestOptions) =>
    apiRequest<T>(path, { ...options, method: 'PUT', body }),
  patch: <T>(path: string, body?: unknown, options?: RequestOptions) =>
    apiRequest<T>(path, { ...options, method: 'PATCH', body }),
  delete: <T = void>(path: string, options?: RequestOptions) =>
    apiRequest<T>(path, { ...options, method: 'DELETE' }),
};
