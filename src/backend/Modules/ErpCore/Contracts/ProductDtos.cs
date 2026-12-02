namespace SmeAssistant.Modules.ErpCore.Contracts;

public interface IProductDto
{
    Guid Id { get; }
}

/// <summary>
/// Full product DTO including cost_price for Owner and Accountant roles.
/// </summary>
public sealed record ProductFinancialDto(
    Guid Id,
    Guid TenantId,
    string Sku,
    string Name,
    string? Category,
    string Unit,
    decimal CostPrice,
    decimal SalePrice,
    decimal ReorderPoint,
    int LeadTimeDays,
    bool IsActive,
    string? ExternalRefId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt) : IProductDto;

/// <summary>
/// Role-redacted product DTO omitting cost_price for WarehouseManager and SalesStaff roles.
/// </summary>
public sealed record ProductOperationalDto(
    Guid Id,
    Guid TenantId,
    string Sku,
    string Name,
    string? Category,
    string Unit,
    decimal SalePrice,
    decimal ReorderPoint,
    int LeadTimeDays,
    bool IsActive,
    string? ExternalRefId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt) : IProductDto;

public sealed record CreateProductRequest(
    string Sku,
    string Name,
    string? Category,
    string Unit,
    decimal? CostPrice,
    decimal SalePrice,
    decimal ReorderPoint = 0m,
    int LeadTimeDays = 0,
    bool IsActive = true,
    string? ExternalRefId = null);

public sealed record UpdateProductRequest(
    string Sku,
    string Name,
    string? Category,
    string Unit,
    decimal? CostPrice,
    decimal SalePrice,
    decimal ReorderPoint = 0m,
    int LeadTimeDays = 0,
    bool IsActive = true,
    string? ExternalRefId = null);
