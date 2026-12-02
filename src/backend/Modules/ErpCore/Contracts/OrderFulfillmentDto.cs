namespace SmeAssistant.Modules.ErpCore.Contracts;

public interface ISalesOrderDto
{
    Guid Id { get; }
}

public sealed record OrderFulfillmentItemDto(
    Guid ProductId,
    string Sku,
    string ProductName,
    decimal Qty);

/// <summary>
/// Role-redacted sales order DTO for WarehouseManager omitting all monetary fields.
/// </summary>
public sealed record OrderFulfillmentDto(
    Guid Id,
    string OrderNo,
    Guid CustomerId,
    string CustomerName,
    string? ShippingAddress,
    Guid WarehouseId,
    DateOnly OrderDate,
    string Status,
    IReadOnlyList<OrderFulfillmentItemDto> Items) : ISalesOrderDto;
