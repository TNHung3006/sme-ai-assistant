using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Services;

public interface IContractService
{
    Task<Result<IReadOnlyList<ContractDto>>> ListContractsAsync(CancellationToken ct = default);
    Task<Result<ContractDto>> GetContractByIdAsync(Guid id, CancellationToken ct = default);
    Task<Result<ContractDto>> CreateContractAsync(CreateContractRequest request, CancellationToken ct = default);
    Task<Result<ContractDto>> UpdateContractAsync(Guid id, UpdateContractRequest request, CancellationToken ct = default);
    Task<Result> DeleteContractAsync(Guid id, CancellationToken ct = default);
}

public sealed class ContractService : IContractService
{
    private readonly ErpDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter _auditWriter;

    public ContractService(
        ErpDbContext db,
        ITenantContext tenantContext,
        TimeProvider timeProvider,
        IAuditWriter auditWriter)
    {
        _db = db;
        _tenantContext = tenantContext;
        _timeProvider = timeProvider;
        _auditWriter = auditWriter;
    }

    public async Task<Result<IReadOnlyList<ContractDto>>> ListContractsAsync(CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IReadOnlyList<ContractDto>>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanAccessContracts(role))
        {
            return Result<IReadOnlyList<ContractDto>>.Failure("FORBIDDEN_ROLE", "Only Owner or Accountant can access contracts.");
        }

        var contracts = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Contracts
                .AsNoTracking()
                .Where(c => c.TenantId == tenantId)
                .OrderBy(c => c.EndDate)
                .ThenBy(c => c.ContractNo)
                .ToListAsync(token), ct).ConfigureAwait(false);

        IReadOnlyList<ContractDto> dtos = contracts.Select(MapContract).ToList();
        return Result<IReadOnlyList<ContractDto>>.Success(dtos);
    }

    public async Task<Result<ContractDto>> GetContractByIdAsync(Guid id, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<ContractDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanAccessContracts(role))
        {
            return Result<ContractDto>.Failure("FORBIDDEN_ROLE", "Only Owner or Accountant can access contracts.");
        }

        var contract = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.Contracts
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == id && c.TenantId == tenantId, token), ct).ConfigureAwait(false);

        return contract is null
            ? Result<ContractDto>.Failure("CONTRACT_NOT_FOUND", "Contract was not found.")
            : Result<ContractDto>.Success(MapContract(contract));
    }

    public async Task<Result<ContractDto>> CreateContractAsync(CreateContractRequest request, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<ContractDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanAccessContracts(role))
        {
            return Result<ContractDto>.Failure("FORBIDDEN_ROLE", "Only Owner or Accountant can create contracts.");
        }

        var status = string.IsNullOrWhiteSpace(request.Status) ? ContractStatuses.Active : request.Status.Trim();
        var validationError = ValidateContractFields(
            request.ContractNo,
            request.Title,
            request.CounterpartyType,
            request.CounterpartyName,
            request.StartDate,
            request.EndDate,
            request.ContractValue,
            status);
        if (validationError is not null)
        {
            return Result<ContractDto>.Failure(validationError.Value.Code, validationError.Value.Message);
        }

        var contractNo = request.ContractNo.Trim();
        var contractNoLower = contractNo.ToLowerInvariant();
        var now = _timeProvider.GetUtcNow();

        var created = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var exists = await _db.Contracts
                .AnyAsync(c => c.TenantId == tenantId && c.ContractNo.ToLower() == contractNoLower, token)
                .ConfigureAwait(false);
            if (exists)
            {
                return Result<Contract>.Failure("CONTRACT_NO_EXISTS", $"Contract number '{contractNo}' already exists.");
            }

            var contract = new Contract
            {
                TenantId = tenantId,
                ContractNo = contractNo,
                Title = request.Title.Trim(),
                CounterpartyType = request.CounterpartyType.Trim(),
                CounterpartyName = request.CounterpartyName.Trim(),
                CounterpartyEmail = ErpServiceHelpers.NormalizeOptional(request.CounterpartyEmail),
                StartDate = request.StartDate,
                EndDate = request.EndDate,
                ContractValue = request.ContractValue,
                Status = status,
                DocumentId = request.DocumentId,
                CreatedAt = now,
                UpdatedAt = now
            };

            _db.Contracts.Add(contract);
            return await ErpServiceHelpers.SaveUniqueAsync(
                _db,
                contract,
                "CONTRACT_NO_EXISTS",
                $"Contract number '{contractNo}' already exists.",
                token).ConfigureAwait(false);
        }, maxAttempts: 5, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (created.IsFailure || created.Value is null)
        {
            return Result<ContractDto>.Failure(created.ErrorCode!, created.ErrorMessage!);
        }

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "Contract.Created",
            "Contract",
            created.Value.Id,
            new { created.Value.Id, created.Value.ContractNo, created.Value.Status, created.Value.DocumentId },
            now,
            ct).ConfigureAwait(false);

        return Result<ContractDto>.Success(MapContract(created.Value));
    }

    public async Task<Result<ContractDto>> UpdateContractAsync(Guid id, UpdateContractRequest request, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<ContractDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanAccessContracts(role))
        {
            return Result<ContractDto>.Failure("FORBIDDEN_ROLE", "Only Owner or Accountant can update contracts.");
        }

        if (string.IsNullOrWhiteSpace(request.Status))
        {
            return Result<ContractDto>.Failure("INVALID_CONTRACT_STATUS", "Contract status must be Active, ExpiringSoon, Expired, or Terminated.");
        }

        var status = request.Status.Trim();
        var validationError = ValidateContractFields(
            request.ContractNo,
            request.Title,
            request.CounterpartyType,
            request.CounterpartyName,
            request.StartDate,
            request.EndDate,
            request.ContractValue,
            status);
        if (validationError is not null)
        {
            return Result<ContractDto>.Failure(validationError.Value.Code, validationError.Value.Message);
        }

        var contractNo = request.ContractNo.Trim();
        var contractNoLower = contractNo.ToLowerInvariant();
        var now = _timeProvider.GetUtcNow();

        var updated = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var contract = await _db.Contracts
                .FirstOrDefaultAsync(c => c.Id == id && c.TenantId == tenantId, token)
                .ConfigureAwait(false);
            if (contract is null)
            {
                return Result<Contract>.Failure("CONTRACT_NOT_FOUND", "Contract was not found.");
            }

            var numberTaken = await _db.Contracts
                .AnyAsync(c => c.TenantId == tenantId && c.Id != id && c.ContractNo.ToLower() == contractNoLower, token)
                .ConfigureAwait(false);
            if (numberTaken)
            {
                return Result<Contract>.Failure("CONTRACT_NO_EXISTS", $"Contract number '{contractNo}' already exists.");
            }

            contract.ContractNo = contractNo;
            contract.Title = request.Title.Trim();
            contract.CounterpartyType = request.CounterpartyType.Trim();
            contract.CounterpartyName = request.CounterpartyName.Trim();
            contract.CounterpartyEmail = ErpServiceHelpers.NormalizeOptional(request.CounterpartyEmail);
            contract.StartDate = request.StartDate;
            contract.EndDate = request.EndDate;
            contract.ContractValue = request.ContractValue;
            contract.Status = status;
            contract.DocumentId = request.DocumentId;
            contract.UpdatedAt = now;

            return await ErpServiceHelpers.SaveUniqueAsync(
                _db,
                contract,
                "CONTRACT_NO_EXISTS",
                $"Contract number '{contractNo}' already exists.",
                token).ConfigureAwait(false);
        }, maxAttempts: 5, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (updated.IsFailure || updated.Value is null)
        {
            return Result<ContractDto>.Failure(updated.ErrorCode!, updated.ErrorMessage!);
        }

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "Contract.Updated",
            "Contract",
            updated.Value.Id,
            new { updated.Value.Id, updated.Value.ContractNo, updated.Value.Status, updated.Value.DocumentId },
            now,
            ct).ConfigureAwait(false);

        return Result<ContractDto>.Success(MapContract(updated.Value));
    }

    public async Task<Result> DeleteContractAsync(Guid id, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanAccessContracts(role))
        {
            return Result.Failure("FORBIDDEN_ROLE", "Only Owner or Accountant can delete contracts.");
        }

        var now = _timeProvider.GetUtcNow();
        var result = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var contract = await _db.Contracts
                .FirstOrDefaultAsync(c => c.Id == id && c.TenantId == tenantId, token)
                .ConfigureAwait(false);
            if (contract is null)
            {
                return Result.Failure("CONTRACT_NOT_FOUND", "Contract was not found.");
            }

            _db.Contracts.Remove(contract);
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result.Success();
        }, ct).ConfigureAwait(false);

        if (result.IsSuccess)
        {
            await ErpServiceHelpers.WriteAuditAsync(
                _auditWriter,
                tenantId,
                _tenantContext.UserId,
                "Contract.Deleted",
                "Contract",
                id,
                null,
                now,
                ct).ConfigureAwait(false);
        }

        return result;
    }

    private static bool CanAccessContracts(string role)
        => ErpServiceHelpers.IsAnyRole(role, WorkspaceRoles.Owner, WorkspaceRoles.Accountant);

    private static (string Code, string Message)? ValidateContractFields(
        string contractNo,
        string title,
        string counterpartyType,
        string counterpartyName,
        DateOnly startDate,
        DateOnly endDate,
        decimal contractValue,
        string status)
    {
        if (string.IsNullOrWhiteSpace(contractNo))
        {
            return ("INVALID_CONTRACT_NO", "Contract number is required.");
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return ("INVALID_NAME", "Contract title is required.");
        }

        if (string.IsNullOrWhiteSpace(counterpartyType) || !CounterpartyTypes.All.Contains(counterpartyType.Trim()))
        {
            return ("INVALID_COUNTERPARTY_TYPE", "CounterpartyType must be Customer, Supplier, or Partner.");
        }

        if (string.IsNullOrWhiteSpace(counterpartyName))
        {
            return ("INVALID_NAME", "Counterparty name is required.");
        }

        if (endDate < startDate)
        {
            return ("INVALID_DATE_RANGE", "Contract end date must be on or after start date.");
        }

        if (contractValue < 0m)
        {
            return ("INVALID_PRICE", "Contract value cannot be negative.");
        }

        if (string.IsNullOrWhiteSpace(status) || !ContractStatuses.All.Contains(status.Trim()))
        {
            return ("INVALID_CONTRACT_STATUS", "Contract status must be Active, ExpiringSoon, Expired, or Terminated.");
        }

        return null;
    }

    private static ContractDto MapContract(Contract c)
        => new(
            c.Id,
            c.TenantId,
            c.ContractNo,
            c.Title,
            c.CounterpartyType,
            c.CounterpartyName,
            c.CounterpartyEmail,
            c.StartDate,
            c.EndDate,
            c.ContractValue,
            c.Status,
            c.DocumentId,
            c.CreatedAt,
            c.UpdatedAt);
}
