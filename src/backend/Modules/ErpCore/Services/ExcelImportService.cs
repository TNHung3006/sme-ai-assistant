using System.Text.Json;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Domain;
using SmeAssistant.Modules.ErpCore.Jobs;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.ErpCore.Services;

public interface IExcelImportService
{
    Task<Result<ImportPreviewDto>> PreviewAsync(
        string entityType,
        string fileName,
        Stream fileStream,
        CancellationToken ct = default);

    Task<Result<ImportJobDto>> ConfirmAsync(
        Guid importJobId,
        Dictionary<string, string>? columnMappingOverride,
        CancellationToken ct = default);

    Task<Result<ImportJobDto>> GetJobAsync(Guid importJobId, CancellationToken ct = default);

    Task<Result<IReadOnlyList<ImportJobDto>>> ListJobsAsync(CancellationToken ct = default);

    Task<Result<ImportJobDto>> ExecuteBatchAsync(Guid tenantId, Guid importJobId, CancellationToken ct = default);
}

public sealed class ExcelImportService : IExcelImportService
{
    private const int MaxImportFileBytes = 10 * 1024 * 1024;
    private const int MaxSampleRows = 5;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ErpDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly IImportFileStore _fileStore;
    private readonly IBackgroundJobClient _backgroundJobs;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter _auditWriter;

    public ExcelImportService(
        ErpDbContext db,
        ITenantContext tenantContext,
        IImportFileStore fileStore,
        IBackgroundJobClient backgroundJobs,
        TimeProvider timeProvider,
        IAuditWriter auditWriter)
    {
        _db = db;
        _tenantContext = tenantContext;
        _fileStore = fileStore;
        _backgroundJobs = backgroundJobs;
        _timeProvider = timeProvider;
        _auditWriter = auditWriter;
    }

    public async Task<Result<ImportPreviewDto>> PreviewAsync(
        string entityType,
        string fileName,
        Stream fileStream,
        CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<ImportPreviewDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!ImportEntityTypes.TryNormalize(entityType, out var normalizedEntityType))
        {
            return Result<ImportPreviewDto>.Failure(
                "INVALID_ENTITY_TYPE",
                "Entity type must be Products, Inventory, Orders, or Invoices.");
        }

        if (!CanAccessEntityType(role, normalizedEntityType))
        {
            return Result<ImportPreviewDto>.Failure(
                "FORBIDDEN_ROLE",
                $"Role '{role}' is not allowed to import '{normalizedEntityType}'.");
        }

        if (string.IsNullOrWhiteSpace(fileName) || fileStream is null)
        {
            return Result<ImportPreviewDto>.Failure("EMPTY_IMPORT_FILE", "Import file is required.");
        }

        var (fileBytes, readError) = await ReadFileBytesAsync(fileStream, ct).ConfigureAwait(false);
        if (readError is not null || fileBytes is null)
        {
            return Result<ImportPreviewDto>.Failure(readError!.Value.Code, readError.Value.Message);
        }

        var parsedResult = SpreadsheetParser.Parse(fileName, fileBytes);
        if (parsedResult.IsFailure || parsedResult.Value is null)
        {
            return Result<ImportPreviewDto>.Failure(parsedResult.ErrorCode!, parsedResult.ErrorMessage!);
        }

        var parsed = parsedResult.Value;
        var restrictedError = CheckRestrictedCostColumns(normalizedEntityType, role, parsed.Headers, mapping: null);
        if (restrictedError is not null)
        {
            return Result<ImportPreviewDto>.Failure(restrictedError.Value.Code, restrictedError.Value.Message);
        }

        var suggestedMapping = SpreadsheetParser.SuggestMapping(normalizedEntityType, parsed.Headers, role);
        var now = _timeProvider.GetUtcNow();

        var plan = await _db.ExecuteInTenantTransactionAsync(
            tenantId,
            token => ValidateSpreadsheetAsync(tenantId, normalizedEntityType, role, parsed, suggestedMapping, now, token),
            ct).ConfigureAwait(false);

        var jobId = Guid.NewGuid();
        var safeFileName = Path.GetFileName(fileName.Trim());
        var storageKey = await _fileStore.SaveAsync(tenantId, jobId, safeFileName, fileBytes, ct).ConfigureAwait(false);

        var job = new ImportJob
        {
            Id = jobId,
            TenantId = tenantId,
            EntityType = normalizedEntityType,
            FileName = safeFileName,
            FileStorageKey = storageKey,
            Status = ImportJobStatuses.Previewed,
            ColumnMappingJson = JsonSerializer.Serialize(suggestedMapping, JsonOptions),
            TotalRows = parsed.Rows.Count,
            InsertedRows = 0,
            UpdatedRows = 0,
            FailedRows = plan.InvalidRowCount,
            ErrorReportJson = plan.Errors.Count > 0 ? JsonSerializer.Serialize(plan.Errors, JsonOptions) : null,
            CreatedBy = _tenantContext.UserId,
            CreatedByRole = role,
            Version = 1L,
            CreatedAt = now,
            UpdatedAt = now
        };

        await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            _db.ImportJobs.Add(job);
            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "ImportJob.Previewed",
            "ImportJob",
            job.Id,
            new { job.Id, job.EntityType, job.FileName, job.TotalRows, job.FailedRows },
            now,
            ct).ConfigureAwait(false);

        var sampleRows = parsed.Rows
            .Take(MaxSampleRows)
            .Select(r => new Dictionary<string, string>(r.Cells, StringComparer.Ordinal))
            .ToList();

        return Result<ImportPreviewDto>.Success(new ImportPreviewDto(
            job.Id,
            job.EntityType,
            job.FileName,
            job.Status,
            parsed.Headers,
            SpreadsheetParser.GetAvailableTargetFields(normalizedEntityType, role),
            suggestedMapping,
            parsed.Rows.Count,
            Math.Max(0, parsed.Rows.Count - plan.InvalidRowCount),
            plan.InvalidRowCount,
            sampleRows,
            plan.Errors,
            job.CreatedAt));
    }

    public async Task<Result<ImportJobDto>> ConfirmAsync(
        Guid importJobId,
        Dictionary<string, string>? columnMappingOverride,
        CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<ImportJobDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanUseImportFeature(role))
        {
            return Result<ImportJobDto>.Failure("FORBIDDEN_ROLE", "SalesStaff is not permitted to run imports.");
        }

        var jobLookup = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.ImportJobs
                .AsNoTracking()
                .FirstOrDefaultAsync(j => j.Id == importJobId && j.TenantId == tenantId, token), ct).ConfigureAwait(false);

        if (jobLookup is null)
        {
            return Result<ImportJobDto>.Failure("IMPORT_JOB_NOT_FOUND", "Import job was not found.");
        }

        if (!CanAccessEntityType(role, jobLookup.EntityType))
        {
            return Result<ImportJobDto>.Failure(
                "FORBIDDEN_ROLE",
                $"Role '{role}' is not allowed to confirm '{jobLookup.EntityType}' imports.");
        }

        if (!string.Equals(jobLookup.Status, ImportJobStatuses.Previewed, StringComparison.Ordinal))
        {
            return Result<ImportJobDto>.Failure(
                "INVALID_IMPORT_STATUS",
                $"Import job is in '{jobLookup.Status}' state and cannot be confirmed.");
        }

        var effectiveMapping = DeserializeMapping(jobLookup.ColumnMappingJson);
        if (columnMappingOverride is not null && columnMappingOverride.Count > 0)
        {
            var fileBytes = await _fileStore.ReadAsync(jobLookup.FileStorageKey, ct).ConfigureAwait(false);
            var parsedResult = SpreadsheetParser.Parse(jobLookup.FileName, fileBytes);
            if (parsedResult.IsFailure || parsedResult.Value is null)
            {
                return Result<ImportJobDto>.Failure(parsedResult.ErrorCode!, parsedResult.ErrorMessage!);
            }

            var headerSet = new HashSet<string>(parsedResult.Value.Headers, StringComparer.Ordinal);
            foreach (var (fieldKey, sourceHeader) in columnMappingOverride)
            {
                if (string.IsNullOrWhiteSpace(fieldKey))
                {
                    continue;
                }

                var trimmedKey = fieldKey.Trim();
                if (string.IsNullOrWhiteSpace(sourceHeader))
                {
                    effectiveMapping.Remove(trimmedKey);
                    continue;
                }

                var trimmedHeader = sourceHeader.Trim();
                if (!headerSet.Contains(trimmedHeader))
                {
                    return Result<ImportJobDto>.Failure(
                        "INVALID_COLUMN_MAPPING",
                        $"Column '{trimmedHeader}' does not exist in uploaded file.");
                }

                effectiveMapping[trimmedKey] = trimmedHeader;
            }
        }

        var restrictedError = CheckRestrictedCostColumns(jobLookup.EntityType, role, headers: null, mapping: effectiveMapping);
        if (restrictedError is not null)
        {
            return Result<ImportJobDto>.Failure(restrictedError.Value.Code, restrictedError.Value.Message);
        }

        var now = _timeProvider.GetUtcNow();
        var updated = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
        {
            var job = await _db.ImportJobs
                .FirstOrDefaultAsync(j => j.Id == importJobId && j.TenantId == tenantId, token)
                .ConfigureAwait(false);

            if (job is null)
            {
                return Result<ImportJob>.Failure("IMPORT_JOB_NOT_FOUND", "Import job was not found.");
            }

            if (!string.Equals(job.Status, ImportJobStatuses.Previewed, StringComparison.Ordinal))
            {
                return Result<ImportJob>.Failure(
                    "INVALID_IMPORT_STATUS",
                    $"Import job is in '{job.Status}' state and cannot be confirmed.");
            }

            job.ColumnMappingJson = JsonSerializer.Serialize(effectiveMapping, JsonOptions);
            job.Status = ImportJobStatuses.Processing;
            job.InsertedRows = 0;
            job.UpdatedRows = 0;
            job.FailedRows = 0;
            job.ErrorReportJson = null;
            job.Version += 1L;
            job.UpdatedAt = now;

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return Result<ImportJob>.Success(job);
        }, maxAttempts: 5, retryOnUniqueViolation: false, ct).ConfigureAwait(false);

        if (updated.IsFailure || updated.Value is null)
        {
            return Result<ImportJobDto>.Failure(updated.ErrorCode!, updated.ErrorMessage!);
        }

        _backgroundJobs.Enqueue<ExecuteImportJob>(runner =>
            runner.ExecuteBatchAsync(tenantId, updated.Value.Id, CancellationToken.None));

        await ErpServiceHelpers.WriteAuditAsync(
            _auditWriter,
            tenantId,
            _tenantContext.UserId,
            "ImportJob.Confirmed",
            "ImportJob",
            updated.Value.Id,
            new { updated.Value.Id, updated.Value.EntityType, updated.Value.Status },
            now,
            ct).ConfigureAwait(false);

        return Result<ImportJobDto>.Success(MapJob(updated.Value));
    }

    public async Task<Result<ImportJobDto>> GetJobAsync(Guid importJobId, CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<ImportJobDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanUseImportFeature(role))
        {
            return Result<ImportJobDto>.Failure("FORBIDDEN_ROLE", "SalesStaff cannot access import jobs.");
        }

        var job = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.ImportJobs
                .AsNoTracking()
                .FirstOrDefaultAsync(j => j.Id == importJobId && j.TenantId == tenantId, token), ct).ConfigureAwait(false);

        if (job is null)
        {
            return Result<ImportJobDto>.Failure("IMPORT_JOB_NOT_FOUND", "Import job was not found.");
        }

        if (!CanAccessEntityType(role, job.EntityType))
        {
            return Result<ImportJobDto>.Failure(
                "FORBIDDEN_ROLE",
                $"Role '{role}' cannot access '{job.EntityType}' import jobs.");
        }

        return Result<ImportJobDto>.Success(MapJob(job));
    }

    public async Task<Result<IReadOnlyList<ImportJobDto>>> ListJobsAsync(CancellationToken ct = default)
    {
        if (!ErpServiceHelpers.TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IReadOnlyList<ImportJobDto>>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (!CanUseImportFeature(role))
        {
            return Result<IReadOnlyList<ImportJobDto>>.Failure("FORBIDDEN_ROLE", "SalesStaff cannot access import jobs.");
        }

        var jobs = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.ImportJobs
                .AsNoTracking()
                .Where(j => j.TenantId == tenantId)
                .OrderByDescending(j => j.CreatedAt)
                .ToListAsync(token), ct).ConfigureAwait(false);

        IReadOnlyList<ImportJobDto> filtered = jobs
            .Where(j => CanAccessEntityType(role, j.EntityType))
            .Select(MapJob)
            .ToList();

        return Result<IReadOnlyList<ImportJobDto>>.Success(filtered);
    }

    public async Task<Result<ImportJobDto>> ExecuteBatchAsync(
        Guid tenantId,
        Guid importJobId,
        CancellationToken ct = default)
    {
        var mutable = _tenantContext as MutableTenantContext;
        var prevTenantId = _tenantContext.TenantId;
        var prevUserId = _tenantContext.UserId;
        var prevRole = _tenantContext.WorkspaceRole;
        var prevAdmin = _tenantContext.IsPlatformAdmin;

        mutable?.SetContext(tenantId, prevUserId, prevRole, prevAdmin);
        try
        {
            var snapshot = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
                _db.ImportJobs
                    .AsNoTracking()
                    .FirstOrDefaultAsync(j => j.Id == importJobId && j.TenantId == tenantId, token), ct).ConfigureAwait(false);

            if (snapshot is null)
            {
                return Result<ImportJobDto>.Failure("IMPORT_JOB_NOT_FOUND", "Import job was not found.");
            }

            if (string.Equals(snapshot.Status, ImportJobStatuses.Completed, StringComparison.Ordinal)
                || string.Equals(snapshot.Status, ImportJobStatuses.Failed, StringComparison.Ordinal))
            {
                return Result<ImportJobDto>.Success(MapJob(snapshot));
            }

            if (!string.Equals(snapshot.Status, ImportJobStatuses.Processing, StringComparison.Ordinal))
            {
                return Result<ImportJobDto>.Failure(
                    "INVALID_IMPORT_STATUS",
                    $"Import job must be confirmed before execution (current status: '{snapshot.Status}').");
            }

            var jobRole = string.IsNullOrWhiteSpace(snapshot.CreatedByRole)
                ? WorkspaceRoles.WarehouseManager
                : snapshot.CreatedByRole;
            mutable?.SetContext(tenantId, snapshot.CreatedBy, jobRole, isPlatformAdmin: false);

            var now = _timeProvider.GetUtcNow();

            try
            {
                var fileBytes = await _fileStore.ReadAsync(snapshot.FileStorageKey, ct).ConfigureAwait(false);
                var parsedResult = SpreadsheetParser.Parse(snapshot.FileName, fileBytes);
                if (parsedResult.IsFailure || parsedResult.Value is null)
                {
                    return await MarkJobFailedAsync(
                        tenantId,
                        importJobId,
                        snapshot.TotalRows,
                        [new ImportRowErrorDto(0, null, parsedResult.ErrorCode!, parsedResult.ErrorMessage!)],
                        now,
                        ct).ConfigureAwait(false);
                }

                var parsed = parsedResult.Value;
                var mapping = DeserializeMapping(snapshot.ColumnMappingJson);

                var restrictedError = CheckRestrictedCostColumns(snapshot.EntityType, jobRole, parsed.Headers, mapping);
                if (restrictedError is not null)
                {
                    return await MarkJobFailedAsync(
                        tenantId,
                        importJobId,
                        parsed.Rows.Count,
                        [new ImportRowErrorDto(0, null, restrictedError.Value.Code, restrictedError.Value.Message)],
                        now,
                        ct).ConfigureAwait(false);
                }

                var outcome = await ErpServiceHelpers.ExecuteWithConcurrencyRetryAsync(_db, tenantId, async token =>
                {
                    var job = await _db.ImportJobs
                        .FirstOrDefaultAsync(j => j.Id == importJobId && j.TenantId == tenantId, token)
                        .ConfigureAwait(false);
                    if (job is null)
                    {
                        return Result<ImportJob>.Failure("IMPORT_JOB_NOT_FOUND", "Import job was not found.");
                    }

                    if (!string.Equals(job.Status, ImportJobStatuses.Processing, StringComparison.Ordinal))
                    {
                        return Result<ImportJob>.Success(job);
                    }

                    var plan = await ValidateSpreadsheetAsync(
                        tenantId,
                        job.EntityType,
                        jobRole,
                        parsed,
                        mapping,
                        now,
                        token).ConfigureAwait(false);

                    var (inserted, updated, runtimeErrors, runtimeFailedRows) = job.EntityType switch
                    {
                        ImportEntityTypes.Products => await ApplyProductsAsync(tenantId, jobRole, plan.Products, now, token).ConfigureAwait(false),
                        ImportEntityTypes.Inventory => await ApplyInventoryAsync(tenantId, job.Id, job.CreatedBy, plan.Inventory, now, token).ConfigureAwait(false),
                        ImportEntityTypes.Orders => await ApplyOrdersAsync(tenantId, plan.Orders, now, token).ConfigureAwait(false),
                        ImportEntityTypes.Invoices => await ApplyInvoicesAsync(tenantId, plan.Invoices, now, token).ConfigureAwait(false),
                        _ => (0, 0, new List<ImportRowErrorDto>(), 0)
                    };

                    var allErrors = plan.Errors.Concat(runtimeErrors).ToList();
                    var totalFailed = plan.InvalidRowCount + runtimeFailedRows;

                    job.TotalRows = parsed.Rows.Count;
                    job.InsertedRows = inserted;
                    job.UpdatedRows = updated;
                    job.FailedRows = totalFailed;
                    job.ErrorReportJson = allErrors.Count > 0 ? JsonSerializer.Serialize(allErrors, JsonOptions) : null;
                    job.Status = ImportJobStatuses.Completed;
                    job.Version += 1L;
                    job.UpdatedAt = now;

                    await _db.SaveChangesAsync(token).ConfigureAwait(false);
                    return Result<ImportJob>.Success(job);
                }, maxAttempts: 8, retryOnUniqueViolation: true, ct).ConfigureAwait(false);

                if (outcome.IsFailure || outcome.Value is null)
                {
                    return Result<ImportJobDto>.Failure(outcome.ErrorCode!, outcome.ErrorMessage!);
                }

                await ErpServiceHelpers.WriteAuditAsync(
                    _auditWriter,
                    tenantId,
                    snapshot.CreatedBy,
                    "ImportJob.Completed",
                    "ImportJob",
                    outcome.Value.Id,
                    new
                    {
                        outcome.Value.Id,
                        outcome.Value.EntityType,
                        outcome.Value.InsertedRows,
                        outcome.Value.UpdatedRows,
                        outcome.Value.FailedRows
                    },
                    now,
                    ct).ConfigureAwait(false);

                return Result<ImportJobDto>.Success(MapJob(outcome.Value));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return await MarkJobFailedAsync(
                    tenantId,
                    importJobId,
                    snapshot.TotalRows,
                    [new ImportRowErrorDto(0, null, "IMPORT_EXECUTION_FAILED", ex.Message)],
                    now,
                    ct).ConfigureAwait(false);
            }
        }
        finally
        {
            mutable?.SetContext(prevTenantId, prevUserId, prevRole, prevAdmin);
        }
    }

    private async Task<Result<ImportJobDto>> MarkJobFailedAsync(
        Guid tenantId,
        Guid importJobId,
        int totalRows,
        IReadOnlyList<ImportRowErrorDto> errors,
        DateTimeOffset now,
        CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var updated = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var job = await _db.ImportJobs
                .FirstOrDefaultAsync(j => j.Id == importJobId && j.TenantId == tenantId, token)
                .ConfigureAwait(false);
            if (job is null)
            {
                return null;
            }

            job.Status = ImportJobStatuses.Failed;
            job.FailedRows = totalRows;
            job.ErrorReportJson = JsonSerializer.Serialize(errors, JsonOptions);
            job.Version += 1L;
            job.UpdatedAt = now;

            await _db.SaveChangesAsync(token).ConfigureAwait(false);
            return job;
        }, ct).ConfigureAwait(false);

        return updated is null
            ? Result<ImportJobDto>.Failure("IMPORT_JOB_NOT_FOUND", "Import job was not found.")
            : Result<ImportJobDto>.Success(MapJob(updated));
    }

    private async Task<ImportPlan> ValidateSpreadsheetAsync(
        Guid tenantId,
        string entityType,
        string role,
        ParsedSpreadsheet parsed,
        IReadOnlyDictionary<string, string> mapping,
        DateTimeOffset now,
        CancellationToken ct)
    {
        return entityType switch
        {
            ImportEntityTypes.Products => await ValidateProductsAsync(tenantId, role, parsed, mapping, ct).ConfigureAwait(false),
            ImportEntityTypes.Inventory => await ValidateInventoryAsync(tenantId, role, parsed, mapping, ct).ConfigureAwait(false),
            ImportEntityTypes.Orders => await ValidateOrdersAsync(tenantId, parsed, mapping, now, ct).ConfigureAwait(false),
            ImportEntityTypes.Invoices => await ValidateInvoicesAsync(tenantId, parsed, mapping, now, ct).ConfigureAwait(false),
            _ => new ImportPlan()
        };
    }

    private async Task<ImportPlan> ValidateProductsAsync(
        Guid tenantId,
        string role,
        ParsedSpreadsheet parsed,
        IReadOnlyDictionary<string, string> mapping,
        CancellationToken ct)
    {
        var plan = new ImportPlan();
        var isOwner = string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal);

        var existingProducts = await _db.Products
            .AsNoTracking()
            .Where(p => p.TenantId == tenantId)
            .Select(p => new { p.Sku, p.ExternalRefId })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        _ = existingProducts;

        foreach (var row in parsed.Rows)
        {
            var rowErrors = new List<ImportRowErrorDto>();

            var sku = SpreadsheetParser.GetCell(row, mapping, "sku");
            var name = SpreadsheetParser.GetCell(row, mapping, "name");
            var unit = SpreadsheetParser.GetCell(row, mapping, "unit");
            var category = ErpServiceHelpers.NormalizeOptional(SpreadsheetParser.GetCell(row, mapping, "category"));
            var externalRef = ErpServiceHelpers.NormalizeOptional(SpreadsheetParser.GetCell(row, mapping, "external_ref_id"));

            if (string.IsNullOrWhiteSpace(sku))
            {
                rowErrors.Add(new(row.RowNumber, "sku", "INVALID_SKU", "Product SKU is required."));
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                rowErrors.Add(new(row.RowNumber, "name", "INVALID_NAME", "Product name is required."));
            }

            if (string.IsNullOrWhiteSpace(unit))
            {
                rowErrors.Add(new(row.RowNumber, "unit", "INVALID_UNIT", "Product unit is required."));
            }

            decimal? costPrice = null;
            if (isOwner)
            {
                var rawCost = SpreadsheetParser.GetCell(row, mapping, "cost_price");
                if (rawCost is not null)
                {
                    if (!SpreadsheetParser.TryParseDecimal(rawCost, out var parsedCost) || parsedCost < 0m)
                    {
                        rowErrors.Add(new(row.RowNumber, "cost_price", "INVALID_PRICE", "Cost price must be a non-negative number."));
                    }
                    else
                    {
                        costPrice = ErpServiceHelpers.RoundMoney(parsedCost);
                    }
                }
            }

            var rawSalePrice = SpreadsheetParser.GetCell(row, mapping, "sale_price");
            decimal salePrice = 0m;
            if (!SpreadsheetParser.TryParseDecimal(rawSalePrice, out salePrice) || salePrice < 0m)
            {
                rowErrors.Add(new(row.RowNumber, "sale_price", "INVALID_PRICE", "Sale price must be a non-negative number."));
            }
            else
            {
                salePrice = ErpServiceHelpers.RoundMoney(salePrice);
            }

            decimal reorderPoint = 0m;
            var rawReorder = SpreadsheetParser.GetCell(row, mapping, "reorder_point");
            if (rawReorder is not null && (!SpreadsheetParser.TryParseDecimal(rawReorder, out reorderPoint) || reorderPoint < 0m))
            {
                rowErrors.Add(new(row.RowNumber, "reorder_point", "INVALID_QUANTITY", "Reorder point must be non-negative."));
            }

            int leadTimeDays = 0;
            var rawLead = SpreadsheetParser.GetCell(row, mapping, "lead_time_days");
            if (rawLead is not null && (!SpreadsheetParser.TryParseInt(rawLead, out leadTimeDays) || leadTimeDays < 0))
            {
                rowErrors.Add(new(row.RowNumber, "lead_time_days", "INVALID_QUANTITY", "Lead time days must be a non-negative integer."));
            }

            bool isActive = true;
            var rawActive = SpreadsheetParser.GetCell(row, mapping, "is_active");
            if (rawActive is not null && !SpreadsheetParser.TryParseBool(rawActive, out isActive))
            {
                rowErrors.Add(new(row.RowNumber, "is_active", "INVALID_BOOLEAN", "IsActive value is invalid."));
            }

            if (rowErrors.Count > 0)
            {
                plan.Errors.AddRange(rowErrors);
                plan.InvalidRowCount++;
                continue;
            }

            plan.Products.Add(new ValidatedProductRow(
                row.RowNumber,
                sku!,
                name!,
                category,
                unit!,
                costPrice,
                salePrice,
                reorderPoint,
                leadTimeDays,
                isActive,
                externalRef));
        }

        return plan;
    }

    private async Task<ImportPlan> ValidateInventoryAsync(
        Guid tenantId,
        string role,
        ParsedSpreadsheet parsed,
        IReadOnlyDictionary<string, string> mapping,
        CancellationToken ct)
    {
        var plan = new ImportPlan();
        var isOwner = string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal);

        var warehouses = await _db.Warehouses
            .AsNoTracking()
            .Where(w => w.TenantId == tenantId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var defaultWarehouse = warehouses.FirstOrDefault(w => w.IsDefault);
        var warehousesByCode = warehouses.ToDictionary(w => w.Code.ToLowerInvariant(), w => w);

        var products = await _db.Products
            .AsNoTracking()
            .Where(p => p.TenantId == tenantId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var productsBySku = products.ToDictionary(p => p.Sku.ToLowerInvariant(), p => p);
        var seenKeys = new HashSet<(Guid WarehouseId, Guid ProductId)>();

        foreach (var row in parsed.Rows)
        {
            var rowErrors = new List<ImportRowErrorDto>();

            var whCode = SpreadsheetParser.GetCell(row, mapping, "warehouse_code");
            Warehouse? warehouse = null;
            if (string.IsNullOrWhiteSpace(whCode))
            {
                warehouse = defaultWarehouse;
                if (warehouse is null)
                {
                    rowErrors.Add(new(row.RowNumber, "warehouse_code", "WAREHOUSE_NOT_FOUND", "No default warehouse exists."));
                }
            }
            else if (!warehousesByCode.TryGetValue(whCode.ToLowerInvariant(), out warehouse))
            {
                rowErrors.Add(new(row.RowNumber, "warehouse_code", "WAREHOUSE_NOT_FOUND", $"Warehouse '{whCode}' was not found."));
            }

            var sku = SpreadsheetParser.GetCell(row, mapping, "sku");
            Product? product = null;
            if (string.IsNullOrWhiteSpace(sku))
            {
                rowErrors.Add(new(row.RowNumber, "sku", "INVALID_SKU", "Product SKU is required."));
            }
            else if (!productsBySku.TryGetValue(sku.ToLowerInvariant(), out product))
            {
                rowErrors.Add(new(row.RowNumber, "sku", "PRODUCT_NOT_FOUND", $"Product SKU '{sku}' was not found."));
            }

            var rawQty = SpreadsheetParser.GetCell(row, mapping, "qty_on_hand");
            if (!SpreadsheetParser.TryParseDecimal(rawQty, out var qtyOnHand) || qtyOnHand < 0m)
            {
                rowErrors.Add(new(row.RowNumber, "qty_on_hand", "INVALID_QUANTITY", "Quantity on hand must be a non-negative number."));
            }

            decimal? unitCost = null;
            if (isOwner)
            {
                var rawCost = SpreadsheetParser.GetCell(row, mapping, "unit_cost");
                if (rawCost is not null)
                {
                    if (!SpreadsheetParser.TryParseDecimal(rawCost, out var parsedCost) || parsedCost < 0m)
                    {
                        rowErrors.Add(new(row.RowNumber, "unit_cost", "INVALID_PRICE", "Unit cost must be non-negative."));
                    }
                    else
                    {
                        unitCost = ErpServiceHelpers.RoundMoney(parsedCost);
                    }
                }
            }

            if (rowErrors.Count == 0 && !seenKeys.Add((warehouse!.Id, product!.Id)))
            {
                rowErrors.Add(new(
                    row.RowNumber,
                    "sku",
                    "DUPLICATE_INVENTORY_KEY",
                    $"Duplicate inventory row for warehouse '{warehouse.Code}' and SKU '{product.Sku}'."));
            }

            if (rowErrors.Count > 0)
            {
                plan.Errors.AddRange(rowErrors);
                plan.InvalidRowCount++;
                continue;
            }

            plan.Inventory.Add(new ValidatedInventoryRow(
                row.RowNumber,
                warehouse!.Id,
                product!.Id,
                product.CostPrice,
                qtyOnHand,
                unitCost));
        }

        return plan;
    }

    private async Task<ImportPlan> ValidateOrdersAsync(
        Guid tenantId,
        ParsedSpreadsheet parsed,
        IReadOnlyDictionary<string, string> mapping,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var plan = new ImportPlan();
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        var warehouses = await _db.Warehouses
            .AsNoTracking()
            .Where(w => w.TenantId == tenantId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var defaultWarehouse = warehouses.FirstOrDefault(w => w.IsDefault);
        var warehousesByCode = warehouses.ToDictionary(w => w.Code.ToLowerInvariant(), w => w);

        var customers = await _db.Customers
            .AsNoTracking()
            .Where(c => c.TenantId == tenantId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var customersByCode = customers.ToDictionary(c => c.Code.ToLowerInvariant(), c => c);

        var products = await _db.Products
            .AsNoTracking()
            .Where(p => p.TenantId == tenantId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var productsBySku = products.ToDictionary(p => p.Sku.ToLowerInvariant(), p => p);

        var existingOrderOrigins = await _db.SalesOrders
            .AsNoTracking()
            .Where(o => o.TenantId == tenantId)
            .Select(o => new { o.OrderNo, o.ExternalRefId, o.Origin })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var groupBuckets = new Dictionary<string, List<OrderRowCandidate>>(StringComparer.Ordinal);
        var groupOrder = new List<string>();

        foreach (var row in parsed.Rows)
        {
            var rowErrors = new List<ImportRowErrorDto>();

            var orderNo = SpreadsheetParser.GetCell(row, mapping, "order_no");
            var externalRef = ErpServiceHelpers.NormalizeOptional(SpreadsheetParser.GetCell(row, mapping, "external_ref_id"));
            var customerCode = SpreadsheetParser.GetCell(row, mapping, "customer_code");
            var sku = SpreadsheetParser.GetCell(row, mapping, "sku");
            var rawQty = SpreadsheetParser.GetCell(row, mapping, "qty");
            var rawUnitPrice = SpreadsheetParser.GetCell(row, mapping, "unit_price");
            var rawOrderDate = SpreadsheetParser.GetCell(row, mapping, "order_date");
            var whCode = SpreadsheetParser.GetCell(row, mapping, "warehouse_code");
            var rawDiscount = SpreadsheetParser.GetCell(row, mapping, "discount_amount");
            var rawTax = SpreadsheetParser.GetCell(row, mapping, "tax_amount");
            var rawStatus = SpreadsheetParser.GetCell(row, mapping, "status");

            if (string.IsNullOrWhiteSpace(orderNo))
            {
                rowErrors.Add(new(row.RowNumber, "order_no", "INVALID_ORDER_NO", "Order number is required."));
            }
            else if (orderNo.Length > 100)
            {
                rowErrors.Add(new(row.RowNumber, "order_no", "INVALID_ORDER_NO", "Order number cannot exceed 100 characters."));
            }

            Customer? customer = null;
            if (string.IsNullOrWhiteSpace(customerCode))
            {
                rowErrors.Add(new(row.RowNumber, "customer_code", "CUSTOMER_NOT_FOUND", "Customer code is required."));
            }
            else if (!customersByCode.TryGetValue(customerCode.ToLowerInvariant(), out customer))
            {
                rowErrors.Add(new(row.RowNumber, "customer_code", "CUSTOMER_NOT_FOUND", $"Customer '{customerCode}' was not found."));
            }

            Product? product = null;
            if (string.IsNullOrWhiteSpace(sku))
            {
                rowErrors.Add(new(row.RowNumber, "sku", "PRODUCT_NOT_FOUND", "Product SKU is required."));
            }
            else if (!productsBySku.TryGetValue(sku.ToLowerInvariant(), out product))
            {
                rowErrors.Add(new(row.RowNumber, "sku", "PRODUCT_NOT_FOUND", $"Product SKU '{sku}' was not found."));
            }
            else if (!product.IsActive)
            {
                rowErrors.Add(new(row.RowNumber, "sku", "PRODUCT_INACTIVE", $"Product '{sku}' is inactive."));
            }

            if (!SpreadsheetParser.TryParseDecimal(rawQty, out var qty) || qty <= 0m)
            {
                rowErrors.Add(new(row.RowNumber, "qty", "INVALID_QUANTITY", "Quantity must be greater than zero."));
            }

            decimal? unitPrice = null;
            if (rawUnitPrice is not null)
            {
                if (!SpreadsheetParser.TryParseDecimal(rawUnitPrice, out var parsedPrice) || parsedPrice < 0m)
                {
                    rowErrors.Add(new(row.RowNumber, "unit_price", "INVALID_PRICE", "Unit price must be non-negative."));
                }
                else
                {
                    unitPrice = ErpServiceHelpers.RoundMoney(parsedPrice);
                }
            }

            var orderDate = today;
            if (rawOrderDate is not null && !SpreadsheetParser.TryParseDate(rawOrderDate, out orderDate))
            {
                rowErrors.Add(new(row.RowNumber, "order_date", "INVALID_DATE", $"Order date '{rawOrderDate}' is invalid."));
            }

            Warehouse? warehouse = null;
            if (string.IsNullOrWhiteSpace(whCode))
            {
                warehouse = defaultWarehouse;
                if (warehouse is null)
                {
                    rowErrors.Add(new(row.RowNumber, "warehouse_code", "WAREHOUSE_NOT_FOUND", "No default warehouse exists."));
                }
            }
            else if (!warehousesByCode.TryGetValue(whCode.ToLowerInvariant(), out warehouse))
            {
                rowErrors.Add(new(row.RowNumber, "warehouse_code", "WAREHOUSE_NOT_FOUND", $"Warehouse '{whCode}' was not found."));
            }

            var discountAmount = 0m;
            if (rawDiscount is not null)
            {
                if (!SpreadsheetParser.TryParseDecimal(rawDiscount, out discountAmount) || discountAmount < 0m)
                {
                    rowErrors.Add(new(row.RowNumber, "discount_amount", "INVALID_DISCOUNT", "Discount amount cannot be negative."));
                }
                else
                {
                    discountAmount = ErpServiceHelpers.RoundMoney(discountAmount);
                }
            }

            var taxAmount = 0m;
            if (rawTax is not null)
            {
                if (!SpreadsheetParser.TryParseDecimal(rawTax, out taxAmount) || taxAmount < 0m)
                {
                    rowErrors.Add(new(row.RowNumber, "tax_amount", "INVALID_TAX", "Tax amount cannot be negative."));
                }
                else
                {
                    taxAmount = ErpServiceHelpers.RoundMoney(taxAmount);
                }
            }

            var status = SalesOrderStatuses.Confirmed;
            if (rawStatus is not null)
            {
                var matchedStatus = SalesOrderStatuses.All.FirstOrDefault(s =>
                    string.Equals(s, rawStatus, StringComparison.OrdinalIgnoreCase));
                if (matchedStatus is null)
                {
                    rowErrors.Add(new(row.RowNumber, "status", "INVALID_ORDER_STATUS", $"Order status '{rawStatus}' is invalid."));
                }
                else
                {
                    status = matchedStatus;
                }
            }

            if (rowErrors.Count == 0)
            {
                var conflict = existingOrderOrigins.FirstOrDefault(o =>
                    (externalRef is not null && string.Equals(o.ExternalRefId, externalRef, StringComparison.Ordinal))
                    || string.Equals(o.OrderNo, orderNo, StringComparison.OrdinalIgnoreCase));
                if (conflict is not null && string.Equals(conflict.Origin, OrderOrigins.BuiltInErp, StringComparison.Ordinal))
                {
                    rowErrors.Add(new(
                        row.RowNumber,
                        "order_no",
                        "ORDER_ORIGIN_CONFLICT",
                        $"Order '{conflict.OrderNo}' belongs to BuiltInErp and cannot be overwritten by ExternalSync import."));
                }
            }

            var groupKey = !string.IsNullOrWhiteSpace(externalRef)
                ? $"ext:{externalRef.ToLowerInvariant()}"
                : !string.IsNullOrWhiteSpace(orderNo)
                    ? $"ord:{orderNo.ToLowerInvariant()}"
                    : $"row:{row.RowNumber}";

            if (!groupBuckets.TryGetValue(groupKey, out var bucket))
            {
                bucket = [];
                groupBuckets[groupKey] = bucket;
                groupOrder.Add(groupKey);
            }

            bucket.Add(new OrderRowCandidate(
                row.RowNumber,
                orderNo ?? string.Empty,
                externalRef,
                customer?.Id ?? Guid.Empty,
                warehouse?.Id ?? Guid.Empty,
                orderDate,
                status,
                discountAmount,
                taxAmount,
                product,
                qty,
                unitPrice ?? product?.SalePrice ?? 0m,
                rowErrors));
        }

        foreach (var groupKey in groupOrder)
        {
            var bucket = groupBuckets[groupKey];
            var allRowErrors = bucket.SelectMany(c => c.Errors).ToList();

            if (allRowErrors.Count == 0 && bucket.Count > 1)
            {
                var first = bucket[0];
                foreach (var item in bucket.Skip(1))
                {
                    if (!string.Equals(item.OrderNo, first.OrderNo, StringComparison.OrdinalIgnoreCase)
                        || item.CustomerId != first.CustomerId
                        || item.WarehouseId != first.WarehouseId
                        || item.OrderDate != first.OrderDate
                        || !string.Equals(item.Status, first.Status, StringComparison.Ordinal))
                    {
                        allRowErrors.Add(new(
                            item.RowNumber,
                            null,
                            "CONFLICTING_ORDER_HEADER",
                            "Rows belonging to the same order must share consistent order_no, customer, warehouse, date, and status."));
                    }
                }
            }

            if (allRowErrors.Count > 0)
            {
                plan.Errors.AddRange(allRowErrors);
                plan.InvalidRowCount += bucket.Count;
                continue;
            }

            var header = bucket[0];
            var subtotal = bucket.Sum(c => ErpServiceHelpers.RoundMoney(c.Qty * c.UnitPrice));
            var totalAmount = subtotal - header.DiscountAmount + header.TaxAmount;
            if (totalAmount < 0m)
            {
                plan.Errors.Add(new(
                    header.RowNumber,
                    "discount_amount",
                    "INVALID_DISCOUNT",
                    "Discount cannot exceed order subtotal plus tax."));
                plan.InvalidRowCount += bucket.Count;
                continue;
            }

            plan.Orders.Add(new ValidatedOrderGroup(
                bucket.Select(b => b.RowNumber).ToList(),
                header.OrderNo,
                header.ExternalRefId,
                header.CustomerId,
                header.WarehouseId,
                header.OrderDate,
                header.Status,
                header.DiscountAmount,
                header.TaxAmount,
                bucket.Select(b => new ValidatedOrderLine(
                    b.Product!.Id,
                    b.Qty,
                    b.UnitPrice,
                    b.Product.CostPrice)).ToList()));
        }

        return plan;
    }

    private async Task<ImportPlan> ValidateInvoicesAsync(
        Guid tenantId,
        ParsedSpreadsheet parsed,
        IReadOnlyDictionary<string, string> mapping,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var plan = new ImportPlan();
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        var customers = await _db.Customers
            .AsNoTracking()
            .Where(c => c.TenantId == tenantId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var customersByCode = customers.ToDictionary(c => c.Code.ToLowerInvariant(), c => c);

        var ordersByNo = await _db.SalesOrders
            .AsNoTracking()
            .Where(o => o.TenantId == tenantId)
            .ToDictionaryAsync(o => o.OrderNo.ToLowerInvariant(), o => o.Id, ct)
            .ConfigureAwait(false);

        var existingInvoices = await _db.Invoices
            .AsNoTracking()
            .Where(i => i.TenantId == tenantId)
            .Select(i => new { i.InvoiceNo, i.ExternalRefId, i.Origin })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var row in parsed.Rows)
        {
            var rowErrors = new List<ImportRowErrorDto>();

            var invoiceNo = SpreadsheetParser.GetCell(row, mapping, "invoice_no");
            var externalRef = ErpServiceHelpers.NormalizeOptional(SpreadsheetParser.GetCell(row, mapping, "external_ref_id"));
            var customerCode = SpreadsheetParser.GetCell(row, mapping, "customer_code");
            var orderNo = SpreadsheetParser.GetCell(row, mapping, "order_no");
            var rawIssueDate = SpreadsheetParser.GetCell(row, mapping, "issue_date");
            var rawDueDate = SpreadsheetParser.GetCell(row, mapping, "due_date");
            var rawTotal = SpreadsheetParser.GetCell(row, mapping, "total_amount");
            var rawPaid = SpreadsheetParser.GetCell(row, mapping, "paid_amount");
            var rawStatus = SpreadsheetParser.GetCell(row, mapping, "status");

            if (string.IsNullOrWhiteSpace(invoiceNo))
            {
                rowErrors.Add(new(row.RowNumber, "invoice_no", "INVALID_INVOICE_NO", "Invoice number is required."));
            }
            else if (invoiceNo.Length > 100)
            {
                rowErrors.Add(new(row.RowNumber, "invoice_no", "INVALID_INVOICE_NO", "Invoice number cannot exceed 100 characters."));
            }

            Customer? customer = null;
            if (string.IsNullOrWhiteSpace(customerCode))
            {
                rowErrors.Add(new(row.RowNumber, "customer_code", "CUSTOMER_NOT_FOUND", "Customer code is required."));
            }
            else if (!customersByCode.TryGetValue(customerCode.ToLowerInvariant(), out customer))
            {
                rowErrors.Add(new(row.RowNumber, "customer_code", "CUSTOMER_NOT_FOUND", $"Customer '{customerCode}' was not found."));
            }

            Guid? salesOrderId = null;
            if (!string.IsNullOrWhiteSpace(orderNo))
            {
                if (!ordersByNo.TryGetValue(orderNo.ToLowerInvariant(), out var foundOrderId))
                {
                    rowErrors.Add(new(row.RowNumber, "order_no", "ORDER_NOT_FOUND", $"Sales order '{orderNo}' was not found."));
                }
                else
                {
                    salesOrderId = foundOrderId;
                }
            }

            var issueDate = today;
            if (rawIssueDate is not null && !SpreadsheetParser.TryParseDate(rawIssueDate, out issueDate))
            {
                rowErrors.Add(new(row.RowNumber, "issue_date", "INVALID_DATE", $"Issue date '{rawIssueDate}' is invalid."));
            }

            var dueDate = issueDate.AddDays(15);
            if (rawDueDate is not null && !SpreadsheetParser.TryParseDate(rawDueDate, out dueDate))
            {
                rowErrors.Add(new(row.RowNumber, "due_date", "INVALID_DATE", $"Due date '{rawDueDate}' is invalid."));
            }
            else if (dueDate < issueDate)
            {
                rowErrors.Add(new(row.RowNumber, "due_date", "INVALID_DATE", "Due date cannot precede issue date."));
            }

            if (!SpreadsheetParser.TryParseDecimal(rawTotal, out var totalAmount) || totalAmount < 0m)
            {
                rowErrors.Add(new(row.RowNumber, "total_amount", "INVALID_PRICE", "Total amount must be non-negative."));
            }
            else
            {
                totalAmount = ErpServiceHelpers.RoundMoney(totalAmount);
            }

            var paidAmount = 0m;
            if (rawPaid is not null)
            {
                if (!SpreadsheetParser.TryParseDecimal(rawPaid, out paidAmount) || paidAmount < 0m)
                {
                    rowErrors.Add(new(row.RowNumber, "paid_amount", "INVALID_PRICE", "Paid amount must be non-negative."));
                }
                else
                {
                    paidAmount = ErpServiceHelpers.RoundMoney(paidAmount);
                }
            }

            if (paidAmount > totalAmount)
            {
                rowErrors.Add(new(row.RowNumber, "paid_amount", "PAYMENT_EXCEEDS_BALANCE", "Paid amount cannot exceed total amount."));
            }

            string status;
            if (rawStatus is not null)
            {
                var matched = InvoiceStatuses.All.FirstOrDefault(s =>
                    string.Equals(s, rawStatus, StringComparison.OrdinalIgnoreCase));
                if (matched is null)
                {
                    rowErrors.Add(new(row.RowNumber, "status", "INVALID_INVOICE_STATUS", $"Invoice status '{rawStatus}' is invalid."));
                    status = InvoiceStatuses.Unpaid;
                }
                else
                {
                    status = matched;
                }
            }
            else
            {
                status = totalAmount > 0m && paidAmount >= totalAmount
                    ? InvoiceStatuses.Paid
                    : paidAmount > 0m
                        ? InvoiceStatuses.PartiallyPaid
                        : InvoiceStatuses.Unpaid;
            }

            if (rowErrors.Count == 0)
            {
                var conflict = existingInvoices.FirstOrDefault(i =>
                    (externalRef is not null && string.Equals(i.ExternalRefId, externalRef, StringComparison.Ordinal))
                    || string.Equals(i.InvoiceNo, invoiceNo, StringComparison.OrdinalIgnoreCase));
                if (conflict is not null && string.Equals(conflict.Origin, OrderOrigins.BuiltInErp, StringComparison.Ordinal))
                {
                    rowErrors.Add(new(
                        row.RowNumber,
                        "invoice_no",
                        "INVOICE_ORIGIN_CONFLICT",
                        $"Invoice '{conflict.InvoiceNo}' belongs to BuiltInErp and cannot be overwritten by ExternalSync import."));
                }
            }

            if (rowErrors.Count > 0)
            {
                plan.Errors.AddRange(rowErrors);
                plan.InvalidRowCount++;
                continue;
            }

            plan.Invoices.Add(new ValidatedInvoiceRow(
                row.RowNumber,
                invoiceNo!,
                externalRef,
                customer!.Id,
                salesOrderId,
                issueDate,
                dueDate,
                totalAmount,
                paidAmount,
                status));
        }

        return plan;
    }

    private async Task<(int Inserted, int Updated, List<ImportRowErrorDto> Errors, int FailedRows)> ApplyProductsAsync(
        Guid tenantId,
        string role,
        List<ValidatedProductRow> rows,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var isOwner = string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal);
        var existing = await _db.Products
            .Where(p => p.TenantId == tenantId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var byExtRef = new Dictionary<string, Product>(StringComparer.Ordinal);
        var bySku = new Dictionary<string, Product>(StringComparer.OrdinalIgnoreCase);
        foreach (var prod in existing)
        {
            if (!string.IsNullOrWhiteSpace(prod.ExternalRefId))
            {
                byExtRef.TryAdd(prod.ExternalRefId, prod);
            }

            bySku.TryAdd(prod.Sku, prod);
        }

        var inserted = 0;
        var updated = 0;
        var errors = new List<ImportRowErrorDto>();
        var failedRows = 0;

        foreach (var row in rows)
        {
            Product? target = null;
            if (!string.IsNullOrWhiteSpace(row.ExternalRefId))
            {
                byExtRef.TryGetValue(row.ExternalRefId, out target);
            }

            target ??= bySku.GetValueOrDefault(row.Sku);

            if (target is null)
            {
                var product = new Product
                {
                    TenantId = tenantId,
                    Sku = row.Sku,
                    Name = row.Name,
                    Category = row.Category,
                    Unit = row.Unit,
                    CostPrice = isOwner ? (row.CostPrice ?? 0m) : 0m,
                    SalePrice = row.SalePrice,
                    ReorderPoint = row.ReorderPoint,
                    LeadTimeDays = row.LeadTimeDays,
                    IsActive = row.IsActive,
                    ExternalRefId = row.ExternalRefId,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _db.Products.Add(product);
                bySku[product.Sku] = product;
                if (!string.IsNullOrWhiteSpace(product.ExternalRefId))
                {
                    byExtRef[product.ExternalRefId] = product;
                }

                inserted++;
            }
            else
            {
                if (!string.Equals(target.Sku, row.Sku, StringComparison.OrdinalIgnoreCase) && bySku.ContainsKey(row.Sku))
                {
                    errors.Add(new(row.RowNumber, "sku", "PRODUCT_SKU_EXISTS", $"SKU '{row.Sku}' conflicts with another product."));
                    failedRows++;
                    continue;
                }

                bySku.Remove(target.Sku);
                target.Sku = row.Sku;
                target.Name = row.Name;
                target.Category = row.Category;
                target.Unit = row.Unit;
                if (isOwner && row.CostPrice.HasValue)
                {
                    target.CostPrice = row.CostPrice.Value;
                }

                target.SalePrice = row.SalePrice;
                target.ReorderPoint = row.ReorderPoint;
                target.LeadTimeDays = row.LeadTimeDays;
                target.IsActive = row.IsActive;
                target.ExternalRefId = row.ExternalRefId ?? target.ExternalRefId;
                target.UpdatedAt = now;

                bySku[target.Sku] = target;
                if (!string.IsNullOrWhiteSpace(target.ExternalRefId))
                {
                    byExtRef[target.ExternalRefId] = target;
                }

                updated++;
            }
        }

        return (inserted, updated, errors, failedRows);
    }

    private async Task<(int Inserted, int Updated, List<ImportRowErrorDto> Errors, int FailedRows)> ApplyInventoryAsync(
        Guid tenantId,
        Guid importJobId,
        Guid? createdBy,
        List<ValidatedInventoryRow> rows,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var inserted = 0;
        var updated = 0;
        var errors = new List<ImportRowErrorDto>();
        var failedRows = 0;

        foreach (var row in rows.OrderBy(r => r.WarehouseId).ThenBy(r => r.ProductId))
        {
            var balance = await ErpServiceHelpers.LoadInventoryBalanceForUpdateAsync(
                _db,
                tenantId,
                row.WarehouseId,
                row.ProductId,
                ct).ConfigureAwait(false);

            var currentReserved = balance?.QtyReserved ?? 0m;
            if (row.QtyOnHand < currentReserved)
            {
                errors.Add(new(
                    row.RowNumber,
                    "qty_on_hand",
                    "INSUFFICIENT_STOCK",
                    $"Imported quantity ({row.QtyOnHand}) cannot be below reserved stock ({currentReserved})."));
                failedRows++;
                continue;
            }

            var currentOnHand = balance?.QtyOnHand ?? 0m;
            var delta = row.QtyOnHand - currentOnHand;
            var isNewBalance = balance is null;

            if (balance is null)
            {
                balance = new InventoryBalance
                {
                    TenantId = tenantId,
                    WarehouseId = row.WarehouseId,
                    ProductId = row.ProductId,
                    QtyOnHand = row.QtyOnHand,
                    QtyReserved = 0m,
                    Version = 1L,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _db.InventoryBalances.Add(balance);
                inserted++;
            }
            else
            {
                balance.QtyOnHand = row.QtyOnHand;
                balance.Version += 1L;
                balance.UpdatedAt = now;
                updated++;
            }

            if (delta != 0m || isNewBalance)
            {
                _db.InventoryTransactions.Add(new InventoryTransaction
                {
                    TenantId = tenantId,
                    WarehouseId = row.WarehouseId,
                    ProductId = row.ProductId,
                    TxnType = InventoryTxnTypes.Adjust,
                    QtyDelta = delta,
                    UnitCost = row.UnitCost ?? row.ProductCostPrice,
                    RefType = InventoryRefTypes.ExternalSync,
                    RefId = importJobId,
                    OccurredAt = now,
                    CreatedBy = createdBy,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
        }

        return (inserted, updated, errors, failedRows);
    }

    private async Task<(int Inserted, int Updated, List<ImportRowErrorDto> Errors, int FailedRows)> ApplyOrdersAsync(
        Guid tenantId,
        List<ValidatedOrderGroup> groups,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var existing = await _db.SalesOrders
            .Include(o => o.Items)
            .Where(o => o.TenantId == tenantId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var byExtRef = new Dictionary<string, SalesOrder>(StringComparer.Ordinal);
        var byOrderNo = new Dictionary<string, SalesOrder>(StringComparer.OrdinalIgnoreCase);
        foreach (var ord in existing)
        {
            if (!string.IsNullOrWhiteSpace(ord.ExternalRefId))
            {
                byExtRef.TryAdd(ord.ExternalRefId, ord);
            }

            byOrderNo.TryAdd(ord.OrderNo, ord);
        }

        var inserted = 0;
        var updated = 0;
        var errors = new List<ImportRowErrorDto>();
        var failedRows = 0;

        foreach (var group in groups)
        {
            SalesOrder? target = null;
            if (!string.IsNullOrWhiteSpace(group.ExternalRefId))
            {
                byExtRef.TryGetValue(group.ExternalRefId, out target);
            }

            target ??= byOrderNo.GetValueOrDefault(group.OrderNo);

            if (target is not null && string.Equals(target.Origin, OrderOrigins.BuiltInErp, StringComparison.Ordinal))
            {
                errors.Add(new(
                    group.RowNumbers[0],
                    "order_no",
                    "ORDER_ORIGIN_CONFLICT",
                    $"Order '{target.OrderNo}' belongs to BuiltInErp and cannot be overwritten."));
                failedRows += group.RowNumbers.Count;
                continue;
            }

            if (target is null)
            {
                var order = new SalesOrder
                {
                    TenantId = tenantId,
                    OrderNo = group.OrderNo,
                    CustomerId = group.CustomerId,
                    SalesRepId = null,
                    WarehouseId = group.WarehouseId,
                    OrderDate = group.OrderDate,
                    Origin = OrderOrigins.ExternalSync,
                    Status = group.Status,
                    DiscountAmount = group.DiscountAmount,
                    TaxAmount = group.TaxAmount,
                    ExternalRefId = group.ExternalRefId,
                    Version = 1L,
                    CreatedAt = now,
                    UpdatedAt = now
                };

                PopulateOrderItemsAndTotals(order, group, tenantId, now, trackNewItems: false);
                _db.SalesOrders.Add(order);
                byOrderNo[order.OrderNo] = order;
                if (!string.IsNullOrWhiteSpace(order.ExternalRefId))
                {
                    byExtRef[order.ExternalRefId] = order;
                }

                inserted += group.RowNumbers.Count;
            }
            else
            {
                if (!string.Equals(target.OrderNo, group.OrderNo, StringComparison.OrdinalIgnoreCase)
                    && byOrderNo.ContainsKey(group.OrderNo))
                {
                    errors.Add(new(
                        group.RowNumbers[0],
                        "order_no",
                        "ORDER_NO_EXISTS",
                        $"Order number '{group.OrderNo}' conflicts with another order."));
                    failedRows += group.RowNumbers.Count;
                    continue;
                }

                byOrderNo.Remove(target.OrderNo);
                _db.SalesOrderItems.RemoveRange(target.Items);
                target.Items.Clear();

                target.OrderNo = group.OrderNo;
                target.CustomerId = group.CustomerId;
                target.WarehouseId = group.WarehouseId;
                target.OrderDate = group.OrderDate;
                target.Origin = OrderOrigins.ExternalSync;
                target.Status = group.Status;
                target.DiscountAmount = group.DiscountAmount;
                target.TaxAmount = group.TaxAmount;
                target.ExternalRefId = group.ExternalRefId ?? target.ExternalRefId;
                target.Version += 1L;
                target.UpdatedAt = now;

                PopulateOrderItemsAndTotals(target, group, tenantId, now, trackNewItems: true);
                byOrderNo[target.OrderNo] = target;
                if (!string.IsNullOrWhiteSpace(target.ExternalRefId))
                {
                    byExtRef[target.ExternalRefId] = target;
                }

                updated += group.RowNumbers.Count;
            }
        }

        // CRITICAL HYBRID ORIGIN INVARIANT:
        // ExternalSync order imports MUST NEVER modify inventory_balances, inventory_transactions, or invoices.
        return (inserted, updated, errors, failedRows);
    }

    private void PopulateOrderItemsAndTotals(
        SalesOrder order,
        ValidatedOrderGroup group,
        Guid tenantId,
        DateTimeOffset now,
        bool trackNewItems)
    {
        foreach (var line in group.Lines)
        {
            var lineTotal = ErpServiceHelpers.RoundMoney(line.Qty * line.UnitPrice);
            var item = new SalesOrderItem
            {
                TenantId = tenantId,
                SalesOrderId = order.Id,
                ProductId = line.ProductId,
                Qty = line.Qty,
                UnitPrice = line.UnitPrice,
                UnitCost = line.UnitCost,
                LineTotal = lineTotal,
                CreatedAt = now,
                UpdatedAt = now
            };
            order.Items.Add(item);
            if (trackNewItems)
            {
                _db.SalesOrderItems.Add(item);
            }
        }

        order.Subtotal = order.Items.Sum(i => i.LineTotal);
        order.TotalAmount = order.Subtotal - order.DiscountAmount + order.TaxAmount;
        order.TotalCost = ErpServiceHelpers.RoundMoney(order.Items.Sum(i => i.Qty * i.UnitCost));
    }

    private async Task<(int Inserted, int Updated, List<ImportRowErrorDto> Errors, int FailedRows)> ApplyInvoicesAsync(
        Guid tenantId,
        List<ValidatedInvoiceRow> rows,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var existing = await _db.Invoices
            .Where(i => i.TenantId == tenantId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var byExtRef = new Dictionary<string, Invoice>(StringComparer.Ordinal);
        var byInvoiceNo = new Dictionary<string, Invoice>(StringComparer.OrdinalIgnoreCase);
        foreach (var inv in existing)
        {
            if (!string.IsNullOrWhiteSpace(inv.ExternalRefId))
            {
                byExtRef.TryAdd(inv.ExternalRefId, inv);
            }

            byInvoiceNo.TryAdd(inv.InvoiceNo, inv);
        }

        var inserted = 0;
        var updated = 0;
        var errors = new List<ImportRowErrorDto>();
        var failedRows = 0;

        foreach (var row in rows)
        {
            Invoice? target = null;
            if (!string.IsNullOrWhiteSpace(row.ExternalRefId))
            {
                byExtRef.TryGetValue(row.ExternalRefId, out target);
            }

            target ??= byInvoiceNo.GetValueOrDefault(row.InvoiceNo);

            if (target is not null && string.Equals(target.Origin, OrderOrigins.BuiltInErp, StringComparison.Ordinal))
            {
                errors.Add(new(
                    row.RowNumber,
                    "invoice_no",
                    "INVOICE_ORIGIN_CONFLICT",
                    $"Invoice '{target.InvoiceNo}' belongs to BuiltInErp and cannot be overwritten."));
                failedRows++;
                continue;
            }

            if (target is null)
            {
                var invoice = new Invoice
                {
                    TenantId = tenantId,
                    InvoiceNo = row.InvoiceNo,
                    SalesOrderId = row.SalesOrderId,
                    CustomerId = row.CustomerId,
                    IssueDate = row.IssueDate,
                    DueDate = row.DueDate,
                    TotalAmount = row.TotalAmount,
                    PaidAmount = row.PaidAmount,
                    Status = row.Status,
                    Origin = OrderOrigins.ExternalSync,
                    ExternalRefId = row.ExternalRefId,
                    Version = 1L,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _db.Invoices.Add(invoice);
                byInvoiceNo[invoice.InvoiceNo] = invoice;
                if (!string.IsNullOrWhiteSpace(invoice.ExternalRefId))
                {
                    byExtRef[invoice.ExternalRefId] = invoice;
                }

                inserted++;
            }
            else
            {
                if (!string.Equals(target.InvoiceNo, row.InvoiceNo, StringComparison.OrdinalIgnoreCase)
                    && byInvoiceNo.ContainsKey(row.InvoiceNo))
                {
                    errors.Add(new(
                        row.RowNumber,
                        "invoice_no",
                        "INVOICE_NO_EXISTS",
                        $"Invoice number '{row.InvoiceNo}' conflicts with another invoice."));
                    failedRows++;
                    continue;
                }

                byInvoiceNo.Remove(target.InvoiceNo);
                target.InvoiceNo = row.InvoiceNo;
                target.SalesOrderId = row.SalesOrderId;
                target.CustomerId = row.CustomerId;
                target.IssueDate = row.IssueDate;
                target.DueDate = row.DueDate;
                target.TotalAmount = row.TotalAmount;
                target.PaidAmount = row.PaidAmount;
                target.Status = row.Status;
                target.Origin = OrderOrigins.ExternalSync;
                target.ExternalRefId = row.ExternalRefId ?? target.ExternalRefId;
                target.Version += 1L;
                target.UpdatedAt = now;

                byInvoiceNo[target.InvoiceNo] = target;
                if (!string.IsNullOrWhiteSpace(target.ExternalRefId))
                {
                    byExtRef[target.ExternalRefId] = target;
                }

                updated++;
            }
        }

        return (inserted, updated, errors, failedRows);
    }

    private static async Task<(byte[]? Bytes, (string Code, string Message)? Error)> ReadFileBytesAsync(
        Stream fileStream,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await fileStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > MaxImportFileBytes)
            {
                return (null, ("FILE_TOO_LARGE", "Import file size cannot exceed 10 MB."));
            }

            ms.Write(buffer, 0, read);
        }

        return ms.Length == 0
            ? (null, ("EMPTY_IMPORT_FILE", "The uploaded import file is empty."))
            : (ms.ToArray(), null);
    }

    private static (string Code, string Message)? CheckRestrictedCostColumns(
        string entityType,
        string role,
        IEnumerable<string>? headers,
        IReadOnlyDictionary<string, string>? mapping)
    {
        if (string.Equals(role, WorkspaceRoles.Owner, StringComparison.Ordinal))
        {
            return null;
        }

        if (string.Equals(entityType, ImportEntityTypes.Products, StringComparison.Ordinal))
        {
            if ((headers is not null && SpreadsheetParser.ContainsRestrictedCostColumn(entityType, headers))
                || (mapping is not null && mapping.TryGetValue("cost_price", out var mapped) && !string.IsNullOrWhiteSpace(mapped)))
            {
                return ("COST_PRICE_FORBIDDEN", "Only Owner can import product cost_price.");
            }
        }
        else if (string.Equals(entityType, ImportEntityTypes.Inventory, StringComparison.Ordinal))
        {
            if ((headers is not null && SpreadsheetParser.ContainsRestrictedCostColumn(entityType, headers))
                || (mapping is not null && mapping.TryGetValue("unit_cost", out var mapped) && !string.IsNullOrWhiteSpace(mapped)))
            {
                return ("UNIT_COST_FORBIDDEN", "Only Owner can import inventory unit_cost.");
            }
        }

        return null;
    }

    private static bool CanUseImportFeature(string role)
        => ErpServiceHelpers.IsAnyRole(
            role,
            WorkspaceRoles.Owner,
            WorkspaceRoles.Accountant,
            WorkspaceRoles.WarehouseManager);

    private static bool CanAccessEntityType(string role, string entityType)
        => role switch
        {
            WorkspaceRoles.Owner => ImportEntityTypes.All.Contains(entityType),
            WorkspaceRoles.Accountant => entityType is ImportEntityTypes.Orders or ImportEntityTypes.Invoices,
            WorkspaceRoles.WarehouseManager => entityType is ImportEntityTypes.Products or ImportEntityTypes.Inventory,
            _ => false
        };

    private static Dictionary<string, string> DeserializeMapping(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private static ImportJobDto MapJob(ImportJob job)
    {
        var mapping = DeserializeMapping(job.ColumnMappingJson);
        var errors = string.IsNullOrWhiteSpace(job.ErrorReportJson)
            ? Array.Empty<ImportRowErrorDto>()
            : (IReadOnlyList<ImportRowErrorDto>)(JsonSerializer.Deserialize<List<ImportRowErrorDto>>(job.ErrorReportJson, JsonOptions)
                ?? []);

        return new ImportJobDto(
            job.Id,
            job.TenantId,
            job.EntityType,
            job.FileName,
            job.Status,
            mapping,
            job.TotalRows,
            job.InsertedRows,
            job.UpdatedRows,
            job.FailedRows,
            errors,
            job.CreatedBy,
            job.CreatedAt,
            job.UpdatedAt);
    }

    private sealed class ImportPlan
    {
        public List<ImportRowErrorDto> Errors { get; } = [];
        public int InvalidRowCount { get; set; }
        public List<ValidatedProductRow> Products { get; } = [];
        public List<ValidatedInventoryRow> Inventory { get; } = [];
        public List<ValidatedOrderGroup> Orders { get; } = [];
        public List<ValidatedInvoiceRow> Invoices { get; } = [];
    }

    private sealed record ValidatedProductRow(
        int RowNumber,
        string Sku,
        string Name,
        string? Category,
        string Unit,
        decimal? CostPrice,
        decimal SalePrice,
        decimal ReorderPoint,
        int LeadTimeDays,
        bool IsActive,
        string? ExternalRefId);

    private sealed record ValidatedInventoryRow(
        int RowNumber,
        Guid WarehouseId,
        Guid ProductId,
        decimal ProductCostPrice,
        decimal QtyOnHand,
        decimal? UnitCost);

    private sealed record OrderRowCandidate(
        int RowNumber,
        string OrderNo,
        string? ExternalRefId,
        Guid CustomerId,
        Guid WarehouseId,
        DateOnly OrderDate,
        string Status,
        decimal DiscountAmount,
        decimal TaxAmount,
        Product? Product,
        decimal Qty,
        decimal UnitPrice,
        List<ImportRowErrorDto> Errors);

    private sealed record ValidatedOrderLine(
        Guid ProductId,
        decimal Qty,
        decimal UnitPrice,
        decimal UnitCost);

    private sealed record ValidatedOrderGroup(
        List<int> RowNumbers,
        string OrderNo,
        string? ExternalRefId,
        Guid CustomerId,
        Guid WarehouseId,
        DateOnly OrderDate,
        string Status,
        decimal DiscountAmount,
        decimal TaxAmount,
        List<ValidatedOrderLine> Lines);

    private sealed record ValidatedInvoiceRow(
        int RowNumber,
        string InvoiceNo,
        string? ExternalRefId,
        Guid CustomerId,
        Guid? SalesOrderId,
        DateOnly IssueDate,
        DateOnly DueDate,
        decimal TotalAmount,
        decimal PaidAmount,
        string Status);
}
