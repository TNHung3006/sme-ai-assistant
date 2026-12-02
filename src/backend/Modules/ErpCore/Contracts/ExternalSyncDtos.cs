namespace SmeAssistant.Modules.ErpCore.Contracts;

public sealed record SyncProductPayload(
    string? ExternalRefId,
    string Sku,
    string Name,
    string? Category = null,
    string? Unit = null,
    decimal? CostPrice = null,
    decimal SalePrice = 0m,
    decimal? ReorderPoint = null,
    int? LeadTimeDays = null,
    bool? IsActive = null);

public sealed record SyncProductsRequest(IReadOnlyList<SyncProductPayload> Items);

public sealed record SyncInventoryPayload(
    string? WarehouseCode,
    string Sku,
    decimal QtyOnHand,
    decimal? UnitCost = null);

public sealed record SyncInventoryRequest(IReadOnlyList<SyncInventoryPayload> Items);

public sealed record SyncOrderLinePayload(
    string Sku,
    decimal Qty,
    decimal UnitPrice,
    decimal? UnitCost = null,
    string? ExternalRefId = null);

public sealed record SyncOrderPayload(
    string? ExternalRefId,
    string OrderNo,
    string CustomerCode,
    string? CustomerName = null,
    string? WarehouseCode = null,
    DateOnly? OrderDate = null,
    string? Status = null,
    decimal DiscountAmount = 0m,
    decimal TaxAmount = 0m,
    IReadOnlyList<SyncOrderLinePayload>? Items = null);

public sealed record SyncOrdersRequest(IReadOnlyList<SyncOrderPayload> Items);

public sealed record SyncInvoicePayload(
    string? ExternalRefId,
    string InvoiceNo,
    string CustomerCode,
    string? CustomerName = null,
    string? OrderNo = null,
    string? OrderExternalRefId = null,
    DateOnly? IssueDate = null,
    DateOnly? DueDate = null,
    decimal TotalAmount = 0m,
    decimal? PaidAmount = null,
    string? Status = null);

public sealed record SyncInvoicesRequest(IReadOnlyList<SyncInvoicePayload> Items);

public sealed record SyncedRecordSummary(
    Guid Id,
    string Key,
    string? ExternalRefId,
    string Action);

public sealed record ExternalSyncBatchResult(
    string EntityType,
    int TotalReceived,
    int Inserted,
    int Updated,
    int Unchanged,
    IReadOnlyList<SyncedRecordSummary> Records);
