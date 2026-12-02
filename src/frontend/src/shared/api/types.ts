export type SystemRole = 'PlatformAdmin' | 'User';
export type WorkspaceRole = 'Owner' | 'Accountant' | 'WarehouseManager' | 'SalesStaff';

export interface UserProfileDto {
  id: string;
  email: string;
  fullName: string;
  systemRole: SystemRole | string;
}

export interface WorkspaceSummaryDto {
  tenantId: string;
  tenantName: string;
  tenantSlug: string;
  role: WorkspaceRole | string;
}

export interface AuthResponse {
  accessToken: string;
  expiresAt: string;
  user: UserProfileDto;
  tenantId: string | null;
  role: WorkspaceRole | string | null;
  workspaces: WorkspaceSummaryDto[];
}

export interface CurrentUserResponse {
  userId: string;
  email: string;
  fullName: string;
  systemRole: SystemRole | string;
  tenantId: string | null;
  role: WorkspaceRole | string | null;
  workspaces: WorkspaceSummaryDto[];
}

export interface LoginRequest {
  email: string;
  password: string;
  tenantId?: string | null;
}

export interface AcceptInvitationRequest {
  token: string;
  password: string;
  fullName: string;
}

export interface TenantDto {
  id: string;
  name: string;
  slug: string;
  plan: string;
  timezone: string;
  currencyCode: string;
  replyToEmail: string;
  monthlyTokenQuota: number;
  settingsJson: string;
  isActive: boolean;
  createdAt: string;
  updatedAt: string;
}

export interface OwnerInvitationDto {
  id: string;
  email: string;
  role: string;
  expiresAt: string;
  inviteToken: string;
}

export interface ProvisionTenantRequest {
  name: string;
  slug: string;
  plan?: string;
  timezone?: string;
  currencyCode?: string;
  replyToEmail?: string;
  monthlyTokenQuota?: number;
  ownerEmail: string;
  warehousePrMaxQtyLimit?: number | null;
}

export interface ProvisionTenantResponse {
  tenant: TenantDto;
  ownerInvitation: OwnerInvitationDto;
}

export interface WorkspaceMemberDto {
  membershipId: string;
  tenantId: string;
  userId: string;
  email: string;
  fullName: string;
  role: WorkspaceRole | string;
  status: string;
  createdAt: string;
}

export interface InviteMemberResponse {
  id: string;
  tenantId: string;
  email: string;
  role: WorkspaceRole | string;
  expiresAt: string;
  inviteToken: string;
}

export interface ProductDto {
  id: string;
  tenantId: string;
  sku: string;
  name: string;
  category: string | null;
  unit: string;
  costPrice?: number;
  salePrice: number;
  reorderPoint: number;
  leadTimeDays: number;
  isActive: boolean;
  externalRefId: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface CreateProductRequest {
  sku: string;
  name: string;
  category?: string | null;
  unit: string;
  costPrice?: number | null;
  salePrice: number;
  reorderPoint?: number;
  leadTimeDays?: number;
  isActive?: boolean;
  externalRefId?: string | null;
}

export interface WarehouseDto {
  id: string;
  tenantId: string;
  code: string;
  name: string;
  address: string | null;
  isDefault: boolean;
  createdAt: string;
  updatedAt: string;
}

export interface InventoryItemDto {
  id?: string;
  warehouseId: string;
  warehouseCode: string;
  warehouseName: string;
  productId: string;
  productSku: string;
  productName: string;
  qtyOnHand?: number;
  qtyReserved?: number;
  qtyAvailable: number;
  updatedAt: string;
}

export interface CustomerDto {
  id: string;
  code: string;
  name: string;
  email?: string | null;
  phone?: string | null;
  shippingAddress?: string | null;
  segment?: string | null;
}

export interface SupplierDto {
  id: string;
  tenantId: string;
  code: string;
  name: string;
  email: string | null;
  phone: string | null;
  paymentTermsDays: number;
}

export interface SalesOrderItemDto {
  id?: string;
  productId: string;
  sku: string;
  productName: string;
  qty: number;
  unitPrice?: number;
  unitCost?: number;
  lineTotal?: number;
}

export interface SalesOrderDto {
  id: string;
  tenantId?: string;
  orderNo: string;
  customerId: string;
  customerCode?: string;
  customerName: string;
  shippingAddress?: string | null;
  warehouseId: string;
  warehouseCode?: string;
  warehouseName?: string;
  orderDate: string;
  origin?: string;
  status: string;
  subtotal?: number;
  discountAmount?: number;
  taxAmount?: number;
  totalAmount?: number;
  totalCost?: number;
  externalRefId?: string | null;
  invoiceId?: string | null;
  createdAt?: string;
  updatedAt?: string;
  items: SalesOrderItemDto[];
}

export interface CreateSalesOrderRequest {
  customerId: string;
  items: { productId: string; qty: number; unitPrice?: number | null }[];
  orderNo?: string | null;
  warehouseId?: string | null;
  orderDate?: string | null;
  discountAmount?: number;
  taxAmount?: number;
}

export interface PurchaseRequestItemDto {
  id: string;
  productId: string;
  sku: string;
  productName: string;
  qtyRequested: number;
  qtyReceived: number;
  unitCost?: number;
  lineTotal?: number;
}

export interface PurchaseRequestDto {
  id: string;
  tenantId: string;
  requestNo: string;
  supplierId: string | null;
  supplierName: string | null;
  warehouseId: string;
  warehouseCode: string;
  warehouseName: string;
  status: string;
  source: string;
  totalQty: number;
  estimatedAmount?: number;
  reason: string | null;
  createdAt: string;
  updatedAt: string;
  items: PurchaseRequestItemDto[];
}

export interface CreatePurchaseRequestCommand {
  warehouseId?: string | null;
  supplierId?: string | null;
  items: { productId: string; qtyRequested: number; unitCost?: number | null }[];
  reason?: string | null;
  autoApprove?: boolean;
}

export interface GoodsReceiptItemDto {
  id: string;
  productId: string;
  sku: string;
  productName: string;
  qtyReceived: number;
  unitCost?: number;
}

export interface GoodsReceiptDto {
  id: string;
  tenantId: string;
  receiptNo: string;
  purchaseRequestId: string;
  purchaseRequestNo: string;
  warehouseId: string;
  warehouseCode: string;
  warehouseName: string;
  supplierId: string | null;
  supplierName: string | null;
  receivedAt: string;
  notes: string | null;
  items: GoodsReceiptItemDto[];
}

export interface CreateGoodsReceiptRequest {
  purchaseRequestId: string;
  items: { productId: string; qtyReceived: number; unitCost?: number | null }[];
  supplierId?: string | null;
  notes?: string | null;
}

export type ImportEntityType = 'Products' | 'Inventory' | 'Orders' | 'Invoices';
export type ImportJobStatus = 'Previewed' | 'Processing' | 'Completed' | 'Failed';

export interface ImportTargetFieldDto {
  key: string;
  label: string;
  required: boolean;
}

export interface ImportRowErrorDto {
  rowNumber: number;
  field: string | null;
  code: string;
  message: string;
}

export interface ImportPreviewDto {
  jobId: string;
  entityType: ImportEntityType;
  fileName: string;
  status: ImportJobStatus;
  detectedHeaders: string[];
  availableTargetFields: ImportTargetFieldDto[];
  suggestedMapping: Record<string, string>;
  totalRows: number;
  validRows: number;
  invalidRows: number;
  sampleRows: Record<string, string>[];
  errors: ImportRowErrorDto[];
  createdAt: string;
}

export interface ImportJobDto {
  id: string;
  tenantId: string;
  entityType: ImportEntityType;
  fileName: string;
  status: ImportJobStatus;
  columnMapping: Record<string, string>;
  totalRows: number;
  insertedRows: number;
  updatedRows: number;
  failedRows: number;
  errors: ImportRowErrorDto[];
  createdBy: string | null;
  createdAt: string;
  updatedAt: string;
}

export type DocumentType = 'Contract' | 'Invoice' | 'Sop' | 'Policy' | 'Other';

export type DocumentAccessLevel =
  | 'PublicInternal'
  | 'Sales'
  | 'Warehouse'
  | 'Finance'
  | 'ExecutiveConfidential';

export type DocumentStatus = 'Pending' | 'Indexing' | 'Ready' | 'PausedQuota' | 'Failed';

export interface DocumentDto {
  id: string;
  versionGroupId: string;
  versionNumber: number;
  isLatest: boolean;
  title: string;
  fileName: string;
  mimeType: string;
  fileSizeBytes: number;
  sha256Hash: string;
  docType: DocumentType | string;
  accessLevel: DocumentAccessLevel | string;
  status: DocumentStatus | string;
  forceVisionOcr: boolean;
  errorMessage: string | null;
  pageCount: number;
  chunkCount: number;
  uploadedBy: string | null;
  createdAt: string;
  updatedAt: string;
  indexedAt: string | null;
}

export interface RagSearchRequest {
  query: string;
  topK?: number;
  minScore?: number;
}

export interface RagChunkHit {
  documentId: string;
  fileName: string;
  title: string;
  pageNumber: number;
  sectionTitle: string | null;
  excerpt: string;
  rrfScore: number;
  vectorScore: number;
  keywordScore: number;
}

export interface ContractMetadataSuggestion {
  documentId: string;
  contractNo: string | null;
  title: string | null;
  counterpartyName: string | null;
  counterpartyEmail: string | null;
  startDate: string | null;
  endDate: string | null;
  contractValue: number | null;
}

export type CounterpartyType = 'Customer' | 'Supplier' | 'Partner';
export type ContractStatus = 'Active' | 'ExpiringSoon' | 'Expired' | 'Terminated';

export interface ContractDto {
  id: string;
  tenantId: string;
  contractNo: string;
  title: string;
  counterpartyType: CounterpartyType | string;
  counterpartyName: string;
  counterpartyEmail: string | null;
  startDate: string;
  endDate: string;
  contractValue: number;
  status: ContractStatus | string;
  documentId: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface CreateContractRequest {
  contractNo: string;
  title: string;
  counterpartyType: CounterpartyType | string;
  counterpartyName: string;
  counterpartyEmail?: string | null;
  startDate: string;
  endDate: string;
  contractValue: number;
  status?: ContractStatus | string | null;
  documentId?: string | null;
}

export interface CitationDto {
  documentId: string;
  fileName: string;
  pageNumber: number;
  sectionTitle: string | null;
  excerpt: string;
  downloadUrl: string | null;
  isRedacted: boolean;
}

export interface TableAndSqlPayload {
  sql: string;
  columns: string[];
  rows: Record<string, unknown>[];
  rowCount: number;
  wasTruncated: boolean;
  latencyMs: number;
}

export interface ChartSeriesItem {
  name: string;
  data: number[];
}

export type ChartType = 'line' | 'bar' | 'stacked_bar' | 'pie' | 'area' | 'kpi';

export interface ChartSpecPayload {
  chartType: ChartType | string;
  title: string;
  xAxis: string[];
  series: ChartSeriesItem[];
  unitFormat?: string | null;
}

export interface ProposalPayload {
  proposalId: string;
  actionType: string;
  title: string;
  summary: string;
  status: string;
}

export interface ChatSessionDto {
  id: string;
  title: string;
  lastMessageAt: string;
  createdAt: string;
}

export interface ChatMessageDto {
  id: string;
  sessionId: string;
  role: 'user' | 'assistant' | string;
  content: string;
  citations: CitationDto[];
  tableAndSql: TableAndSqlPayload | null;
  chartSpec: ChartSpecPayload | null;
  proposal: ProposalPayload | null;
  toolCallsCount: number;
  createdAt: string;
}

export interface AgentStatusPayload {
  message: string;
}

export interface AgentTokenPayload {
  text: string;
}

export interface AgentCitationsPayload {
  citations: CitationDto[];
}

export interface AgentDonePayload {
  sessionId: string;
  messageId: string;
}

export interface AgentErrorPayload {
  code: string;
  message: string;
}

export type AnomalySeverity = 'Info' | 'Warning' | 'Critical';
export type AnomalyStatus = 'Open' | 'Acknowledged' | 'Snoozed' | 'Resolved';

export interface ActiveAnomalySummaryDto {
  id: string;
  ruleCode: string;
  severity: AnomalySeverity | string;
  title: string;
  description: string;
  status: AnomalyStatus | string;
  detectedAt: string;
  suggestedActionType: string | null;
}

export interface AnomalyDto {
  id: string;
  tenantId: string;
  ruleCode: string;
  dedupKey: string;
  severity: AnomalySeverity | string;
  title: string;
  description: string;
  status: AnomalyStatus | string;
  snoozedUntil: string | null;
  detectedAt: string;
  acknowledgedAt: string | null;
  acknowledgedByUserId: string | null;
  resolvedAt: string | null;
  resolvedByUserId: string | null;
  visibleRoles: string[];
  suggestedActionType: string | null;
  suggestedProposalId: string | null;
  entityType: string | null;
  entityId: string | null;
  metadataJson: string;
  createdAt: string;
  updatedAt: string;
}

export interface TenantAlertRuleDto {
  id: string;
  tenantId: string;
  ruleType: string;
  displayName: string;
  description: string;
  isEnabled: boolean;
  thresholdValue: number;
  thresholdUnit: string;
  configJson: string;
  visibleRoles: string[];
  updatedAt: string;
}

export interface UpdateAlertRuleRequest {
  isEnabled: boolean;
  thresholdValue: number;
  configJson?: string | null;
}

export interface AnomalyScanRunResult {
  tenantId: string;
  scannersExecuted: number;
  anomaliesCreated: number;
  proposalsDrafted: number;
  skippedDuplicates: number;
}

export interface DashboardSummaryDto {
  tenantId: string;
  role: string;
  currencyCode: string;
  revenue30d: number | null;
  ordersCount30d: number | null;
  lowStockCount: number | null;
  deadStockCount: number | null;
  overdueInvoicesCount: number | null;
  overdueAmount: number | null;
  expiringContractsCount: number | null;
  openAnomaliesCount: number;
  pendingApprovalsCount: number;
  topAnomalies: ActiveAnomalySummaryDto[];
}

export type ApprovalProposalStatus =
  | 'PendingApproval'
  | 'Approved'
  | 'Executing'
  | 'Executed'
  | 'Failed'
  | 'Rejected'
  | 'Expired';

export interface ApprovalProposalDto {
  id: string;
  tenantId: string;
  actionType: string;
  title: string;
  summary: string;
  payloadJson: string;
  source: string;
  sourceReferenceId: string | null;
  status: ApprovalProposalStatus | string;
  requiredApproverRole: string;
  isEscalated: boolean;
  expiresAt: string;
  requestedByUserId: string | null;
  approvedByUserId: string | null;
  approvedAt: string | null;
  rejectedByUserId: string | null;
  rejectedAt: string | null;
  rejectionReason: string | null;
  executedAt: string | null;
  executionResultJson: string | null;
  failureReason: string | null;
  retryCount: number;
  createdAt: string;
  updatedAt: string;
}

export interface PolishDraftRequest {
  subject?: string;
  body?: string;
  tone?: string;
}

export interface PolishDraftResponse {
  proposalId: string;
  subject: string;
  body: string;
  modelName: string;
  usedFallback: boolean;
}

export type ApiSyncScope = 'sync:products' | 'sync:inventory' | 'sync:orders' | 'sync:invoices';

export interface ApiSyncKeyDto {
  id: string;
  tenantId: string;
  name: string;
  keyPrefix: string;
  scopes: (ApiSyncScope | string)[];
  expiresAt: string | null;
  revokedAt: string | null;
  lastUsedAt: string | null;
  createdBy: string | null;
  createdAt: string;
  isActive: boolean;
}

export interface CreateApiSyncKeyRequest {
  name: string;
  scopes: ApiSyncScope[];
  expiresAt?: string | null;
}

export interface CreateApiSyncKeyResponse {
  id: string;
  tenantId: string;
  name: string;
  keyPrefix: string;
  scopes: (ApiSyncScope | string)[];
  expiresAt: string | null;
  createdAt: string;
  plaintextKey: string;
}

export interface AuditLogDto {
  id: string;
  tenantId: string;
  actorUserId: string | null;
  actorType: string;
  action: string;
  entityType: string;
  entityId: string | null;
  payloadBeforeJson: string | null;
  payloadAfterJson: string | null;
  ipAddress: string | null;
  occurredAt: string;
  createdAt: string;
}
