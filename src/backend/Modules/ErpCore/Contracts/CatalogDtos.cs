namespace SmeAssistant.Modules.ErpCore.Contracts;

public sealed record WarehouseDto(
    Guid Id,
    Guid TenantId,
    string Code,
    string Name,
    string? Address,
    bool IsDefault,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CreateWarehouseRequest(
    string Code,
    string Name,
    string? Address = null,
    bool IsDefault = false);

public sealed record UpdateWarehouseRequest(
    string Code,
    string Name,
    string? Address = null,
    bool IsDefault = false);

public interface IInventoryDto
{
    Guid WarehouseId { get; }
    Guid ProductId { get; }
}

public sealed record InventoryBalanceDto(
    Guid Id,
    Guid TenantId,
    Guid WarehouseId,
    string WarehouseCode,
    string WarehouseName,
    Guid ProductId,
    string ProductSku,
    string ProductName,
    decimal QtyOnHand,
    decimal QtyReserved,
    decimal QtyAvailable,
    DateTimeOffset UpdatedAt) : IInventoryDto;

/// <summary>
/// Role-redacted inventory DTO exposing only available stock to SalesStaff.
/// </summary>
public sealed record InventoryAvailabilityDto(
    Guid WarehouseId,
    string WarehouseCode,
    string WarehouseName,
    Guid ProductId,
    string ProductSku,
    string ProductName,
    decimal QtyAvailable,
    DateTimeOffset UpdatedAt) : IInventoryDto;

public interface IInventoryTransactionDto
{
    Guid Id { get; }
}

public sealed record InventoryTransactionFinancialDto(
    Guid Id,
    Guid TenantId,
    Guid WarehouseId,
    string WarehouseCode,
    Guid ProductId,
    string ProductSku,
    string TxnType,
    decimal QtyDelta,
    decimal? UnitCost,
    string RefType,
    Guid? RefId,
    DateTimeOffset OccurredAt,
    Guid? CreatedBy) : IInventoryTransactionDto;

public sealed record InventoryTransactionOperationalDto(
    Guid Id,
    Guid TenantId,
    Guid WarehouseId,
    string WarehouseCode,
    Guid ProductId,
    string ProductSku,
    string TxnType,
    decimal QtyDelta,
    string RefType,
    Guid? RefId,
    DateTimeOffset OccurredAt,
    Guid? CreatedBy) : IInventoryTransactionDto;

public sealed record AdjustInventoryRequest(
    Guid WarehouseId,
    Guid ProductId,
    decimal QtyDelta,
    decimal? UnitCost = null,
    Guid? RefId = null);

public interface ICustomerDto
{
    Guid Id { get; }
}

public sealed record CustomerDto(
    Guid Id,
    Guid TenantId,
    string Code,
    string Name,
    string? Email,
    string? Phone,
    string? ShippingAddress,
    string? Segment,
    string? ExternalRefId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt) : ICustomerDto;

/// <summary>
/// Role-redacted customer DTO exposing only shipping fields to WarehouseManager.
/// </summary>
public sealed record CustomerShippingDto(
    Guid Id,
    string Code,
    string Name,
    string? Phone,
    string? ShippingAddress) : ICustomerDto;

public sealed record CreateCustomerRequest(
    string Code,
    string Name,
    string? Email = null,
    string? Phone = null,
    string? ShippingAddress = null,
    string? Segment = null,
    string? ExternalRefId = null);

public sealed record UpdateCustomerRequest(
    string Code,
    string Name,
    string? Email = null,
    string? Phone = null,
    string? ShippingAddress = null,
    string? Segment = null,
    string? ExternalRefId = null);

public sealed record SupplierDto(
    Guid Id,
    Guid TenantId,
    string Code,
    string Name,
    string? Email,
    string? Phone,
    int PaymentTermsDays,
    string? ExternalRefId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CreateSupplierRequest(
    string Code,
    string Name,
    string? Email = null,
    string? Phone = null,
    int PaymentTermsDays = 30,
    string? ExternalRefId = null);

public sealed record UpdateSupplierRequest(
    string Code,
    string Name,
    string? Email = null,
    string? Phone = null,
    int PaymentTermsDays = 30,
    string? ExternalRefId = null);

public sealed record ContractDto(
    Guid Id,
    Guid TenantId,
    string ContractNo,
    string Title,
    string CounterpartyType,
    string CounterpartyName,
    string? CounterpartyEmail,
    DateOnly StartDate,
    DateOnly EndDate,
    decimal ContractValue,
    string Status,
    Guid? DocumentId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CreateContractRequest(
    string ContractNo,
    string Title,
    string CounterpartyType,
    string CounterpartyName,
    string? CounterpartyEmail,
    DateOnly StartDate,
    DateOnly EndDate,
    decimal ContractValue,
    string? Status = null,
    Guid? DocumentId = null);

public sealed record UpdateContractRequest(
    string ContractNo,
    string Title,
    string CounterpartyType,
    string CounterpartyName,
    string? CounterpartyEmail,
    DateOnly StartDate,
    DateOnly EndDate,
    decimal ContractValue,
    string Status,
    Guid? DocumentId = null);
