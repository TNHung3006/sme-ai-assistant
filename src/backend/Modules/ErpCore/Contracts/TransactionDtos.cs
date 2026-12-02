using SmeAssistant.Modules.ErpCore.Domain;

namespace SmeAssistant.Modules.ErpCore.Contracts;

public sealed record OrderItemFinancialDto(
    Guid Id,
    Guid ProductId,
    string Sku,
    string ProductName,
    decimal Qty,
    decimal UnitPrice,
    decimal UnitCost,
    decimal LineTotal);

/// <summary>
/// Full sales order DTO including cost fields for Owner and Accountant roles.
/// </summary>
public sealed record OrderFinancialDto(
    Guid Id,
    Guid TenantId,
    string OrderNo,
    Guid CustomerId,
    string CustomerCode,
    string CustomerName,
    string? ShippingAddress,
    Guid? SalesRepId,
    Guid WarehouseId,
    string WarehouseCode,
    string WarehouseName,
    DateOnly OrderDate,
    string Origin,
    string Status,
    decimal Subtotal,
    decimal DiscountAmount,
    decimal TaxAmount,
    decimal TotalAmount,
    decimal TotalCost,
    string? ExternalRefId,
    Guid? InvoiceId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<OrderItemFinancialDto> Items) : ISalesOrderDto;

public sealed record OrderItemSalesRepDto(
    Guid Id,
    Guid ProductId,
    string Sku,
    string ProductName,
    decimal Qty,
    decimal UnitPrice,
    decimal LineTotal);

/// <summary>
/// Role-redacted sales order DTO for SalesStaff omitting unit_cost and total_cost.
/// </summary>
public sealed record OrderSalesRepDto(
    Guid Id,
    Guid TenantId,
    string OrderNo,
    Guid CustomerId,
    string CustomerCode,
    string CustomerName,
    string? ShippingAddress,
    Guid? SalesRepId,
    Guid WarehouseId,
    string WarehouseCode,
    string WarehouseName,
    DateOnly OrderDate,
    string Origin,
    string Status,
    decimal Subtotal,
    decimal DiscountAmount,
    decimal TaxAmount,
    decimal TotalAmount,
    string? ExternalRefId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<OrderItemSalesRepDto> Items) : ISalesOrderDto;

public sealed record CreateSalesOrderItemRequest(
    Guid ProductId,
    decimal Qty,
    decimal? UnitPrice = null);

public sealed record CreateSalesOrderRequest(
    Guid CustomerId,
    IReadOnlyList<CreateSalesOrderItemRequest> Items,
    string? OrderNo = null,
    Guid? WarehouseId = null,
    Guid? SalesRepId = null,
    DateOnly? OrderDate = null,
    string? Origin = null,
    decimal DiscountAmount = 0m,
    decimal TaxAmount = 0m,
    string? ExternalRefId = null);

public sealed record InvoiceDto(
    Guid Id,
    Guid TenantId,
    string InvoiceNo,
    Guid? SalesOrderId,
    Guid CustomerId,
    string CustomerCode,
    string CustomerName,
    DateOnly IssueDate,
    DateOnly DueDate,
    decimal TotalAmount,
    decimal PaidAmount,
    decimal RemainingAmount,
    string Status,
    string Origin,
    string? ExternalRefId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record RecordInvoicePaymentRequest(
    decimal Amount,
    string? Notes = null);

public interface IPurchaseRequestDto
{
    Guid Id { get; }
}

public sealed record PurchaseRequestItemFinancialDto(
    Guid Id,
    Guid ProductId,
    string Sku,
    string ProductName,
    decimal QtyRequested,
    decimal QtyReceived,
    decimal UnitCost,
    decimal LineTotal);

/// <summary>
/// Full purchase request DTO including unitCost and estimatedAmount for Owner and Accountant.
/// </summary>
public sealed record PurchaseRequestFinancialDto(
    Guid Id,
    Guid TenantId,
    string RequestNo,
    Guid? SupplierId,
    string? SupplierName,
    Guid WarehouseId,
    string WarehouseCode,
    string WarehouseName,
    string Status,
    string Source,
    decimal TotalQty,
    decimal EstimatedAmount,
    string? Reason,
    Guid? CreatedBy,
    Guid? ApprovedBy,
    DateTimeOffset? ApprovedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<PurchaseRequestItemFinancialDto> Items) : IPurchaseRequestDto;

public sealed record PurchaseRequestItemOperationalDto(
    Guid Id,
    Guid ProductId,
    string Sku,
    string ProductName,
    decimal QtyRequested,
    decimal QtyReceived);

/// <summary>
/// Role-redacted purchase request DTO for WarehouseManager omitting estimatedAmount and unitCost.
/// </summary>
public sealed record PurchaseRequestOperationalDto(
    Guid Id,
    Guid TenantId,
    string RequestNo,
    Guid? SupplierId,
    string? SupplierName,
    Guid WarehouseId,
    string WarehouseCode,
    string WarehouseName,
    string Status,
    string Source,
    decimal TotalQty,
    string? Reason,
    Guid? CreatedBy,
    Guid? ApprovedBy,
    DateTimeOffset? ApprovedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<PurchaseRequestItemOperationalDto> Items) : IPurchaseRequestDto;

public sealed record CreatePurchaseRequestItemCommand(
    Guid ProductId,
    decimal QtyRequested,
    decimal? UnitCost = null);

/// <summary>
/// Public HTTP request DTO for creating a purchase request (always Manual + Draft).
/// </summary>
public sealed record CreatePurchaseRequestHttpRequest(
    Guid? WarehouseId,
    Guid? SupplierId,
    IReadOnlyList<CreatePurchaseRequestItemCommand> Items,
    string? RequestNo = null,
    string? Reason = null);

public sealed record CreatePurchaseRequestCommand(
    Guid? WarehouseId,
    Guid? SupplierId,
    IReadOnlyList<CreatePurchaseRequestItemCommand> Items,
    string? RequestNo = null,
    string Source = PurchaseRequestSources.Manual,
    string? Reason = null,
    bool AutoApprove = false);

public interface IGoodsReceiptDto
{
    Guid Id { get; }
}

public sealed record GoodsReceiptItemDto(
    Guid Id,
    Guid ProductId,
    string Sku,
    string ProductName,
    decimal QtyReceived,
    decimal UnitCost);

/// <summary>
/// Full goods receipt DTO including unitCost for Owner and Accountant.
/// </summary>
public sealed record GoodsReceiptDto(
    Guid Id,
    Guid TenantId,
    string ReceiptNo,
    Guid PurchaseRequestId,
    string PurchaseRequestNo,
    Guid WarehouseId,
    string WarehouseCode,
    string WarehouseName,
    Guid? SupplierId,
    string? SupplierName,
    DateTimeOffset ReceivedAt,
    Guid? ReceivedBy,
    string? Notes,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<GoodsReceiptItemDto> Items) : IGoodsReceiptDto;

public sealed record GoodsReceiptItemOperationalDto(
    Guid Id,
    Guid ProductId,
    string Sku,
    string ProductName,
    decimal QtyReceived);

/// <summary>
/// Role-redacted goods receipt DTO for WarehouseManager omitting unitCost.
/// </summary>
public sealed record GoodsReceiptOperationalDto(
    Guid Id,
    Guid TenantId,
    string ReceiptNo,
    Guid PurchaseRequestId,
    string PurchaseRequestNo,
    Guid WarehouseId,
    string WarehouseCode,
    string WarehouseName,
    Guid? SupplierId,
    string? SupplierName,
    DateTimeOffset ReceivedAt,
    Guid? ReceivedBy,
    string? Notes,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<GoodsReceiptItemOperationalDto> Items) : IGoodsReceiptDto;

public sealed record CreateGoodsReceiptItemRequest(
    Guid ProductId,
    decimal QtyReceived,
    decimal? UnitCost = null);

public sealed record CreateGoodsReceiptRequest(
    Guid PurchaseRequestId,
    IReadOnlyList<CreateGoodsReceiptItemRequest> Items,
    string? ReceiptNo = null,
    Guid? SupplierId = null,
    string? Notes = null);
