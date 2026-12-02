using System.Net.Mail;
using System.Text.Json;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.AnomalyAutomation.Abstractions;
using SmeAssistant.Modules.AnomalyAutomation.Contracts;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Jobs;
using SmeAssistant.Modules.AnomalyAutomation.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.AnomalyAutomation.Services;

public interface IApprovalWorkflowService : IApprovalQueueService
{
    Task<Result<IReadOnlyList<ApprovalProposalDto>>> ListProposalsAsync(ApprovalListFilter? filter = null, CancellationToken ct = default);
    Task<Result<ApprovalProposalDto>> GetProposalAsync(Guid proposalId, CancellationToken ct = default);
    Task<Result<ApprovalProposalDto>> ApproveAsync(Guid proposalId, JsonDocument? editedPayload = null, CancellationToken ct = default);
    Task<Result<ApprovalProposalDto>> RejectAsync(Guid proposalId, string reason, CancellationToken ct = default);
    Task<Result<ApprovalProposalDto>> RetryAsync(Guid proposalId, JsonDocument? editedPayload = null, CancellationToken ct = default);
    Task<int> ExpireStaleProposalsAsync(CancellationToken ct = default);
    Task<Result<ApprovalProposalDto>> ExecuteApprovedProposalAsync(Guid tenantId, Guid proposalId, CancellationToken ct = default);
}

public sealed class ApprovalQueueService : IApprovalWorkflowService
{
    private readonly AnomalyAutomationDbContext _db;
    private readonly IdentityDbContext _identityDb;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditWriter _auditWriter;
    private readonly IBackgroundJobClient _backgroundJobClient;
    private readonly IReadOnlyDictionary<string, IActionHandler> _handlers;

    public ApprovalQueueService(
        AnomalyAutomationDbContext db,
        IdentityDbContext identityDb,
        ITenantContext tenantContext,
        TimeProvider timeProvider,
        IAuditWriter auditWriter,
        IBackgroundJobClient backgroundJobClient,
        IEnumerable<IActionHandler> handlers)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(identityDb);
        ArgumentNullException.ThrowIfNull(tenantContext);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(auditWriter);
        ArgumentNullException.ThrowIfNull(backgroundJobClient);
        ArgumentNullException.ThrowIfNull(handlers);

        _db = db;
        _identityDb = identityDb;
        _tenantContext = tenantContext;
        _timeProvider = timeProvider;
        _auditWriter = auditWriter;
        _backgroundJobClient = backgroundJobClient;
        _handlers = handlers.ToDictionary(h => h.ActionType, StringComparer.Ordinal);
    }

    public async Task<Result<Guid>> CreateProposalAsync(CreateProposalRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.TenantId == Guid.Empty)
        {
            return Result<Guid>.Failure("TENANT_CONTEXT_MISSING", "TenantId is required to create an action proposal.");
        }

        if (string.IsNullOrWhiteSpace(request.ActionType) ||
            !ActionTypes.CanonicalByLower.TryGetValue(request.ActionType.Trim(), out var canonicalActionType))
        {
            return Result<Guid>.Failure("INVALID_ACTION_TYPE", $"Unsupported actionType '{request.ActionType}'.");
        }

        if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Summary))
        {
            return Result<Guid>.Failure("INVALID_PROPOSAL_FIELDS", "Title and summary are required.");
        }

        if (!ProposalPayloadHelper.TryNormalizeJsonObject(request.PayloadJson, out var normalizedPayloadJson))
        {
            return Result<Guid>.Failure("INVALID_PAYLOAD_JSON", "PayloadJson must be a valid JSON object.");
        }

        var now = _timeProvider.GetUtcNow();
        var id = Guid.NewGuid();
        var source = string.IsNullOrWhiteSpace(request.Source) ? "Manual" : request.Source.Trim();

        var proposal = new ActionProposal
        {
            Id = id,
            TenantId = request.TenantId,
            ActionType = canonicalActionType,
            Title = request.Title.Trim(),
            Summary = request.Summary.Trim(),
            PayloadJson = normalizedPayloadJson,
            Source = source.Length > 50 ? source[..50] : source,
            SourceReferenceId = request.SourceReferenceId,
            Status = ActionProposalStatuses.PendingApproval,
            ExpiresAt = now.AddDays(7),
            RequestedByUserId = request.RequestedByUserId,
            ExecutionIdempotencyKey = $"proposal:{id:N}",
            Version = 1L,
            CreatedAt = now,
            UpdatedAt = now
        };

        await SqliteRetryHelper.ExecuteAsync(async token =>
        {
            await _db.ExecuteInTenantTransactionAsync(request.TenantId, async txToken =>
            {
                _db.ActionProposals.Add(proposal);
                await _db.SaveChangesAsync(txToken).ConfigureAwait(false);
                _db.Entry(proposal).State = EntityState.Detached;
                return true;
            }, token).ConfigureAwait(false);
            return true;
        }, () => _db.ChangeTracker.Clear(), ct).ConfigureAwait(false);

        var actorType = string.Equals(proposal.Source, "AiAgent", StringComparison.OrdinalIgnoreCase)
            ? AuditActorTypes.AiSystem
            : (request.RequestedByUserId.HasValue ? AuditActorTypes.Human : AuditActorTypes.System);

        await _auditWriter.WriteAsync(new AuditEntry(
            request.TenantId,
            request.RequestedByUserId,
            actorType,
            "Proposal.Created",
            "ActionProposal",
            proposal.Id.ToString("D"),
            PayloadAfterJson: JsonSerializer.Serialize(new
            {
                proposal.Id,
                proposal.ActionType,
                proposal.Title,
                proposal.Status,
                proposal.Source,
                proposal.ExpiresAt
            }),
            OccurredAt: now), ct).ConfigureAwait(false);

        return Result<Guid>.Success(proposal.Id);
    }

    public async Task<Result<IReadOnlyList<ApprovalProposalDto>>> ListProposalsAsync(
        ApprovalListFilter? filter = null,
        CancellationToken ct = default)
    {
        if (!TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<IReadOnlyList<ApprovalProposalDto>>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var qtyLimit = await LoadWarehouseQtyLimitAsync(tenantId, ct).ConfigureAwait(false);
        var effectiveFilter = filter ?? new ApprovalListFilter();

        var rows = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var query = _db.ActionProposals
                .AsNoTracking()
                .Where(p => p.TenantId == tenantId);

            if (!string.IsNullOrWhiteSpace(effectiveFilter.Status))
            {
                var status = effectiveFilter.Status.Trim();
                query = query.Where(p => p.Status == status);
            }

            if (!string.IsNullOrWhiteSpace(effectiveFilter.ActionType))
            {
                var actionType = effectiveFilter.ActionType.Trim();
                query = query.Where(p => p.ActionType == actionType);
            }

            return await query
                .OrderByDescending(p => p.CreatedAt)
                .ToListAsync(token)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        var visible = new List<ApprovalProposalDto>();
        foreach (var row in rows)
        {
            var access = ProposalPayloadHelper.EvaluateAccess(role, row.ActionType, row.PayloadJson, qtyLimit);
            if (!access.CanView)
            {
                continue;
            }

            visible.Add(MapForRole(row, role, access));
        }

        return Result<IReadOnlyList<ApprovalProposalDto>>.Success(visible);
    }

    public async Task<Result<ApprovalProposalDto>> GetProposalAsync(Guid proposalId, CancellationToken ct = default)
    {
        if (!TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<ApprovalProposalDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        var proposal = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.ActionProposals
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == proposalId && p.TenantId == tenantId, token), ct)
            .ConfigureAwait(false);

        if (proposal is null)
        {
            return Result<ApprovalProposalDto>.Failure("PROPOSAL_NOT_FOUND", "Action proposal was not found.");
        }

        var qtyLimit = await LoadWarehouseQtyLimitAsync(tenantId, ct).ConfigureAwait(false);
        var access = ProposalPayloadHelper.EvaluateAccess(role, proposal.ActionType, proposal.PayloadJson, qtyLimit);
        if (!access.CanView)
        {
            return Result<ApprovalProposalDto>.Failure(
                access.ErrorCode ?? "FORBIDDEN_ROLE",
                access.ErrorMessage ?? "You do not have permission to view this proposal.");
        }

        return Result<ApprovalProposalDto>.Success(MapForRole(proposal, role, access));
    }

    public Task<Result<ApprovalProposalDto>> ApproveAsync(
        Guid proposalId,
        JsonDocument? editedPayload = null,
        CancellationToken ct = default)
        => TransitionForApprovalAsync(proposalId, editedPayload, isRetry: false, ct);

    public Task<Result<ApprovalProposalDto>> RetryAsync(
        Guid proposalId,
        JsonDocument? editedPayload = null,
        CancellationToken ct = default)
        => TransitionForApprovalAsync(proposalId, editedPayload, isRetry: true, ct);

    public async Task<Result<ApprovalProposalDto>> RejectAsync(Guid proposalId, string reason, CancellationToken ct = default)
    {
        if (!TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<ApprovalProposalDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return Result<ApprovalProposalDto>.Failure("INVALID_REJECTION_REASON", "Rejection reason is required.");
        }

        var trimmedReason = reason.Trim();
        if (trimmedReason.Length > 1000)
        {
            trimmedReason = trimmedReason[..1000];
        }

        var existing = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.ActionProposals
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == proposalId && p.TenantId == tenantId, token), ct)
            .ConfigureAwait(false);

        if (existing is null)
        {
            return Result<ApprovalProposalDto>.Failure("PROPOSAL_NOT_FOUND", "Action proposal was not found.");
        }

        var qtyLimit = await LoadWarehouseQtyLimitAsync(tenantId, ct).ConfigureAwait(false);
        var access = ProposalPayloadHelper.EvaluateAccess(role, existing.ActionType, existing.PayloadJson, qtyLimit);
        if (!access.CanApprove)
        {
            return Result<ApprovalProposalDto>.Failure(
                access.ErrorCode ?? "FORBIDDEN_ROLE",
                access.ErrorMessage ?? "You do not have permission to reject this proposal.");
        }

        var now = _timeProvider.GetUtcNow();
        var userId = _tenantContext.UserId;

        var affected = await SqliteRetryHelper.ExecuteAsync(async token =>
            await _db.ExecuteInTenantTransactionAsync(tenantId, async txToken =>
            {
                if (_db.Database.IsRelational())
                {
                    return await _db.ActionProposals
                        .Where(p => p.Id == proposalId
                            && p.TenantId == tenantId
                            && p.Status == ActionProposalStatuses.PendingApproval
                            && p.ExpiresAt > now)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(p => p.Status, ActionProposalStatuses.Rejected)
                            .SetProperty(p => p.RejectedByUserId, userId)
                            .SetProperty(p => p.RejectedAt, now)
                            .SetProperty(p => p.RejectionReason, trimmedReason)
                            .SetProperty(p => p.UpdatedAt, now)
                            .SetProperty(p => p.Version, p => p.Version + 1),
                            txToken)
                        .ConfigureAwait(false);
                }

                var tracked = await _db.ActionProposals
                    .FirstOrDefaultAsync(p => p.Id == proposalId
                        && p.TenantId == tenantId
                        && p.Status == ActionProposalStatuses.PendingApproval
                        && p.ExpiresAt > now, txToken)
                    .ConfigureAwait(false);
                if (tracked is null)
                {
                    return 0;
                }

                tracked.Status = ActionProposalStatuses.Rejected;
                tracked.RejectedByUserId = userId;
                tracked.RejectedAt = now;
                tracked.RejectionReason = trimmedReason;
                tracked.UpdatedAt = now;
                tracked.Version += 1L;
                await _db.SaveChangesAsync(txToken).ConfigureAwait(false);
                _db.Entry(tracked).State = EntityState.Detached;
                return 1;
            }, token).ConfigureAwait(false),
            () => _db.ChangeTracker.Clear(),
            ct).ConfigureAwait(false);

        if (affected != 1)
        {
            return await BuildConcurrencyFailureAsync(tenantId, proposalId, now, isRetry: false, ct).ConfigureAwait(false);
        }

        await _auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            userId,
            AuditActorTypes.Human,
            "Proposal.Rejected",
            "ActionProposal",
            proposalId.ToString("D"),
            PayloadAfterJson: JsonSerializer.Serialize(new { proposalId, reason = trimmedReason }),
            OccurredAt: now), ct).ConfigureAwait(false);

        var updated = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.ActionProposals.AsNoTracking().FirstAsync(p => p.Id == proposalId && p.TenantId == tenantId, token), ct)
            .ConfigureAwait(false);

        return Result<ApprovalProposalDto>.Success(MapForRole(updated, role, access));
    }

    public async Task<int> ExpireStaleProposalsAsync(CancellationToken ct = default)
    {
        var now = _timeProvider.GetUtcNow();

        IReadOnlyList<Guid> targetTenants;
        if (_tenantContext.TenantId.HasValue)
        {
            targetTenants = [_tenantContext.TenantId.Value];
        }
        else
        {
            targetTenants = await _identityDb.Tenants
                .AsNoTracking()
                .Select(t => t.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }

        var totalExpired = 0;
        foreach (var tenantId in targetTenants)
        {
            var expiredIds = await SqliteRetryHelper.ExecuteAsync(async token =>
                await _db.ExecuteInTenantTransactionAsync(tenantId, async txToken =>
                {
                    var candidateIds = await _db.ActionProposals
                        .AsNoTracking()
                        .Where(p => p.TenantId == tenantId
                            && p.Status == ActionProposalStatuses.PendingApproval
                            && p.ExpiresAt <= now)
                        .Select(p => p.Id)
                        .ToListAsync(txToken)
                        .ConfigureAwait(false);

                    if (candidateIds.Count == 0)
                    {
                        return new List<Guid>();
                    }

                    if (_db.Database.IsRelational())
                    {
                        await _db.ActionProposals
                            .Where(p => p.TenantId == tenantId
                                && candidateIds.Contains(p.Id)
                                && p.Status == ActionProposalStatuses.PendingApproval
                                && p.ExpiresAt <= now)
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(p => p.Status, ActionProposalStatuses.Expired)
                                .SetProperty(p => p.UpdatedAt, now)
                                .SetProperty(p => p.Version, p => p.Version + 1),
                                txToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        var tracked = await _db.ActionProposals
                            .Where(p => p.TenantId == tenantId
                                && candidateIds.Contains(p.Id)
                                && p.Status == ActionProposalStatuses.PendingApproval
                                && p.ExpiresAt <= now)
                            .ToListAsync(txToken)
                            .ConfigureAwait(false);
                        foreach (var item in tracked)
                        {
                            item.Status = ActionProposalStatuses.Expired;
                            item.UpdatedAt = now;
                            item.Version += 1L;
                        }
                        await _db.SaveChangesAsync(txToken).ConfigureAwait(false);
                        _db.ChangeTracker.Clear();
                    }

                    return candidateIds;
                }, token).ConfigureAwait(false),
                () => _db.ChangeTracker.Clear(),
                ct).ConfigureAwait(false);

            foreach (var expiredId in expiredIds)
            {
                await _auditWriter.WriteAsync(new AuditEntry(
                    tenantId,
                    null,
                    AuditActorTypes.System,
                    "Proposal.Expired",
                    "ActionProposal",
                    expiredId.ToString("D"),
                    PayloadAfterJson: JsonSerializer.Serialize(new { proposalId = expiredId, expiredAt = now }),
                    OccurredAt: now), ct).ConfigureAwait(false);
            }

            totalExpired += expiredIds.Count;
        }

        return totalExpired;
    }

    public async Task<Result<ApprovalProposalDto>> ExecuteApprovedProposalAsync(
        Guid tenantId,
        Guid proposalId,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || proposalId == Guid.Empty)
        {
            return Result<ApprovalProposalDto>.Failure("INVALID_PROPOSAL_ID", "TenantId and ProposalId are required.");
        }

        var now = _timeProvider.GetUtcNow();

        // 1. Atomically claim Approved/Failed proposal -> Executing
        var claimAffected = await SqliteRetryHelper.ExecuteAsync(async token =>
            await _db.ExecuteInTenantTransactionAsync(tenantId, async txToken =>
            {
                if (_db.Database.IsRelational())
                {
                    return await _db.ActionProposals
                        .Where(p => p.Id == proposalId
                            && p.TenantId == tenantId
                            && (p.Status == ActionProposalStatuses.Approved || p.Status == ActionProposalStatuses.Failed)
                            && p.ExecutedAt == null)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(p => p.Status, ActionProposalStatuses.Executing)
                            .SetProperty(p => p.UpdatedAt, now)
                            .SetProperty(p => p.Version, p => p.Version + 1),
                            txToken)
                        .ConfigureAwait(false);
                }

                var tracked = await _db.ActionProposals
                    .FirstOrDefaultAsync(p => p.Id == proposalId
                        && p.TenantId == tenantId
                        && (p.Status == ActionProposalStatuses.Approved || p.Status == ActionProposalStatuses.Failed)
                        && p.ExecutedAt == null, txToken)
                    .ConfigureAwait(false);
                if (tracked is null)
                {
                    return 0;
                }

                tracked.Status = ActionProposalStatuses.Executing;
                tracked.UpdatedAt = now;
                tracked.Version += 1L;
                await _db.SaveChangesAsync(txToken).ConfigureAwait(false);
                _db.Entry(tracked).State = EntityState.Detached;
                return 1;
            }, token).ConfigureAwait(false),
            () => _db.ChangeTracker.Clear(),
            ct).ConfigureAwait(false);

        var proposal = await _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.ActionProposals
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == proposalId && p.TenantId == tenantId, token), ct)
            .ConfigureAwait(false);

        if (proposal is null)
        {
            return Result<ApprovalProposalDto>.Failure("PROPOSAL_NOT_FOUND", "Action proposal was not found.");
        }

        if (claimAffected != 1)
        {
            // Already Executing or Executed -> idempotent no-op.
            if (proposal.Status is ActionProposalStatuses.Executing or ActionProposalStatuses.Executed || proposal.ExecutedAt.HasValue)
            {
                return Result<ApprovalProposalDto>.Success(MapUnredacted(proposal));
            }

            return Result<ApprovalProposalDto>.Failure(
                "PROPOSAL_ALREADY_PROCESSED",
                $"Proposal cannot be executed in status '{proposal.Status}'.");
        }

        // 2. Persist dedicated execution receipt BEFORE side effects under unique (tenant_id, execution_idempotency_key)
        var (receiptClaimed, existingReceipt) = await TryClaimExecutionReceiptAsync(proposal, now, ct).ConfigureAwait(false);
        if (!receiptClaimed)
        {
            var finishNow = _timeProvider.GetUtcNow();
            if (existingReceipt is not null &&
                string.Equals(existingReceipt.Status, ExecutionReceiptStatuses.Succeeded, StringComparison.Ordinal))
            {
                await FinalizeProposalSuccessAsync(
                    tenantId,
                    proposalId,
                    existingReceipt.ResultJson,
                    existingReceipt.UpdatedAt,
                    ct).ConfigureAwait(false);

                var executed = await LoadProposalAsync(tenantId, proposalId, ct).ConfigureAwait(false);
                return Result<ApprovalProposalDto>.Success(MapUnredacted(executed!));
            }

            const string duplicateMessage = "Execution idempotency key was already claimed; manual retry required.";
            await FinalizeProposalFailureAsync(tenantId, proposalId, duplicateMessage, finishNow, ct).ConfigureAwait(false);
            var failed = await LoadProposalAsync(tenantId, proposalId, ct).ConfigureAwait(false);
            return Result<ApprovalProposalDto>.Success(MapUnredacted(failed!));
        }

        // 3. Execute handler outside AnomalyAutomationDbContext write transaction with approved tenant/user/role context
        if (!_handlers.TryGetValue(proposal.ActionType, out var handler))
        {
            var missingMsg = $"No action handler registered for '{proposal.ActionType}'.";
            await UpdateReceiptOutcomeAsync(tenantId, proposal.ExecutionIdempotencyKey, ExecutionReceiptStatuses.Failed, null, null, missingMsg, ct)
                .ConfigureAwait(false);
            await FinalizeProposalFailureAsync(tenantId, proposalId, missingMsg, _timeProvider.GetUtcNow(), ct)
                .ConfigureAwait(false);
            return Result<ApprovalProposalDto>.Failure("HANDLER_NOT_FOUND", missingMsg);
        }

        var handlerContext = new ActionHandlerContext(
            proposal.TenantId,
            proposal.Id,
            proposal.ActionType,
            proposal.Title,
            proposal.Summary,
            proposal.PayloadJson,
            proposal.ExecutionIdempotencyKey,
            proposal.ApprovedByUserId,
            proposal.ApprovedByRole);

        Result<ActionExecutionOutcome> executionResult;
        try
        {
            executionResult = await ExecuteWithScopedContextAsync(
                proposal.TenantId,
                proposal.ApprovedByUserId,
                proposal.ApprovedByRole ?? WorkspaceRoles.Owner,
                () => handler.ExecuteAsync(handlerContext, ct)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            executionResult = Result<ActionExecutionOutcome>.Failure("EXECUTION_EXCEPTION", ex.Message);
        }

        var completedAt = _timeProvider.GetUtcNow();
        if (executionResult.IsSuccess && executionResult.Value is not null)
        {
            await UpdateReceiptOutcomeAsync(
                tenantId,
                proposal.ExecutionIdempotencyKey,
                ExecutionReceiptStatuses.Succeeded,
                executionResult.Value.ExternalReference,
                executionResult.Value.ResultJson,
                null,
                ct).ConfigureAwait(false);

            await FinalizeProposalSuccessAsync(
                tenantId,
                proposalId,
                executionResult.Value.ResultJson,
                completedAt,
                ct).ConfigureAwait(false);

            await _auditWriter.WriteAsync(new AuditEntry(
                tenantId,
                proposal.ApprovedByUserId,
                AuditActorTypes.System,
                "Proposal.Executed",
                "ActionProposal",
                proposalId.ToString("D"),
                PayloadAfterJson: executionResult.Value.ResultJson,
                OccurredAt: completedAt), ct).ConfigureAwait(false);
        }
        else
        {
            var failureMessage = $"{executionResult.ErrorCode}: {executionResult.ErrorMessage}".Trim(' ', ':');
            if (failureMessage.Length > 2000)
            {
                failureMessage = failureMessage[..2000];
            }

            await UpdateReceiptOutcomeAsync(
                tenantId,
                proposal.ExecutionIdempotencyKey,
                ExecutionReceiptStatuses.Failed,
                null,
                null,
                failureMessage,
                ct).ConfigureAwait(false);

            await FinalizeProposalFailureAsync(tenantId, proposalId, failureMessage, completedAt, ct)
                .ConfigureAwait(false);

            await _auditWriter.WriteAsync(new AuditEntry(
                tenantId,
                proposal.ApprovedByUserId,
                AuditActorTypes.System,
                "Proposal.Failed",
                "ActionProposal",
                proposalId.ToString("D"),
                PayloadAfterJson: JsonSerializer.Serialize(new { proposalId, error = failureMessage }),
                OccurredAt: completedAt), ct).ConfigureAwait(false);
        }

        var finalProposal = await LoadProposalAsync(tenantId, proposalId, ct).ConfigureAwait(false);
        return Result<ApprovalProposalDto>.Success(MapUnredacted(finalProposal!));
    }

    private async Task<Result<ApprovalProposalDto>> TransitionForApprovalAsync(
        Guid proposalId,
        JsonDocument? editedPayload,
        bool isRetry,
        CancellationToken ct)
    {
        if (!TryGetTenant(_tenantContext, out var tenantId, out var role))
        {
            return Result<ApprovalProposalDto>.Failure("TENANT_CONTEXT_MISSING", "Workspace tenant context is required.");
        }

        string? editedJson = null;
        if (editedPayload is not null)
        {
            if (editedPayload.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Result<ApprovalProposalDto>.Failure("INVALID_PAYLOAD_JSON", "Edited payload must be a JSON object.");
            }

            editedJson = editedPayload.RootElement.GetRawText();
        }

        var existing = await LoadProposalAsync(tenantId, proposalId, ct).ConfigureAwait(false);
        if (existing is null)
        {
            return Result<ApprovalProposalDto>.Failure("PROPOSAL_NOT_FOUND", "Action proposal was not found.");
        }

        var qtyLimit = await LoadWarehouseQtyLimitAsync(tenantId, ct).ConfigureAwait(false);
        var originalAccess = ProposalPayloadHelper.EvaluateAccess(role, existing.ActionType, existing.PayloadJson, qtyLimit);
        if (!originalAccess.CanApprove)
        {
            return Result<ApprovalProposalDto>.Failure(
                originalAccess.ErrorCode ?? "FORBIDDEN_ROLE",
                originalAccess.ErrorMessage ?? "You do not have permission to approve this proposal.");
        }

        var finalPayloadJson = editedJson ?? existing.PayloadJson;
        if (editedJson is not null)
        {
            if (string.Equals(existing.ActionType, ActionTypes.CreatePurchaseRequest, StringComparison.Ordinal) &&
                string.Equals(role, WorkspaceRoles.WarehouseManager, StringComparison.Ordinal) &&
                ProposalPayloadHelper.ContainsAnyCostField(editedJson))
            {
                return Result<ApprovalProposalDto>.Failure(
                    "UNIT_COST_FORBIDDEN",
                    "WarehouseManager cannot specify cost fields in purchase request payloads.");
            }

            var editedAccess = ProposalPayloadHelper.EvaluateAccess(role, existing.ActionType, finalPayloadJson, qtyLimit);
            if (!editedAccess.CanApprove)
            {
                return Result<ApprovalProposalDto>.Failure(
                    editedAccess.ErrorCode ?? "FORBIDDEN_ROLE",
                    editedAccess.ErrorMessage ?? "Edited payload violates role approval limits.");
            }
        }

        var payloadValidation = ValidatePayloadForApproval(existing.ActionType, finalPayloadJson, existing.Title, existing.Summary);
        if (payloadValidation.IsFailure)
        {
            return Result<ApprovalProposalDto>.Failure(payloadValidation.ErrorCode!, payloadValidation.ErrorMessage!);
        }

        var now = _timeProvider.GetUtcNow();
        var userId = _tenantContext.UserId;
        var nextRetryCount = isRetry ? existing.RetryCount + 1 : existing.RetryCount;
        var nextIdempotencyKey = isRetry
            ? $"proposal:{proposalId:N}:retry:{nextRetryCount}"
            : existing.ExecutionIdempotencyKey;

        var affected = await SqliteRetryHelper.ExecuteAsync(async token =>
            await _db.ExecuteInTenantTransactionAsync(tenantId, async txToken =>
            {
                if (_db.Database.IsRelational())
                {
                    if (isRetry)
                    {
                        return await _db.ActionProposals
                            .Where(p => p.Id == proposalId
                                && p.TenantId == tenantId
                                && p.Status == ActionProposalStatuses.Failed
                                && p.ExecutedAt == null)
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(p => p.Status, ActionProposalStatuses.Approved)
                                .SetProperty(p => p.ApprovedByUserId, userId)
                                .SetProperty(p => p.ApprovedByRole, role)
                                .SetProperty(p => p.ApprovedAt, now)
                                .SetProperty(p => p.PayloadJson, finalPayloadJson)
                                .SetProperty(p => p.FailureReason, (string?)null)
                                .SetProperty(p => p.RetryCount, p => p.RetryCount + 1)
                                .SetProperty(p => p.ExecutionIdempotencyKey, nextIdempotencyKey)
                                .SetProperty(p => p.UpdatedAt, now)
                                .SetProperty(p => p.Version, p => p.Version + 1),
                                txToken)
                            .ConfigureAwait(false);
                    }

                    return await _db.ActionProposals
                        .Where(p => p.Id == proposalId
                            && p.TenantId == tenantId
                            && p.Status == ActionProposalStatuses.PendingApproval
                            && p.ExpiresAt > now)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(p => p.Status, ActionProposalStatuses.Approved)
                            .SetProperty(p => p.ApprovedByUserId, userId)
                            .SetProperty(p => p.ApprovedByRole, role)
                            .SetProperty(p => p.ApprovedAt, now)
                            .SetProperty(p => p.PayloadJson, finalPayloadJson)
                            .SetProperty(p => p.UpdatedAt, now)
                            .SetProperty(p => p.Version, p => p.Version + 1),
                            txToken)
                        .ConfigureAwait(false);
                }

                var tracked = await _db.ActionProposals
                    .FirstOrDefaultAsync(p => p.Id == proposalId
                        && p.TenantId == tenantId
                        && (isRetry
                            ? p.Status == ActionProposalStatuses.Failed && p.ExecutedAt == null
                            : p.Status == ActionProposalStatuses.PendingApproval && p.ExpiresAt > now), txToken)
                    .ConfigureAwait(false);

                if (tracked is null)
                {
                    return 0;
                }

                tracked.Status = ActionProposalStatuses.Approved;
                tracked.ApprovedByUserId = userId;
                tracked.ApprovedByRole = role;
                tracked.ApprovedAt = now;
                tracked.PayloadJson = finalPayloadJson;
                tracked.FailureReason = null;
                if (isRetry)
                {
                    tracked.RetryCount += 1;
                    tracked.ExecutionIdempotencyKey = nextIdempotencyKey;
                }
                tracked.UpdatedAt = now;
                tracked.Version += 1L;
                await _db.SaveChangesAsync(txToken).ConfigureAwait(false);
                _db.Entry(tracked).State = EntityState.Detached;
                return 1;
            }, token).ConfigureAwait(false),
            () => _db.ChangeTracker.Clear(),
            ct).ConfigureAwait(false);

        if (affected != 1)
        {
            return await BuildConcurrencyFailureAsync(tenantId, proposalId, now, isRetry, ct).ConfigureAwait(false);
        }

        var jobId = _backgroundJobClient.Enqueue<ExecuteProposalJob>(
            job => job.ExecuteAsync(tenantId, proposalId, CancellationToken.None));

        if (!string.IsNullOrWhiteSpace(jobId))
        {
            await SqliteRetryHelper.ExecuteAsync(async token =>
                await _db.ExecuteInTenantTransactionAsync(tenantId, async txToken =>
                {
                    if (_db.Database.IsRelational())
                    {
                        await _db.ActionProposals
                            .Where(p => p.Id == proposalId && p.TenantId == tenantId)
                            .ExecuteUpdateAsync(s => s.SetProperty(p => p.HangfireJobId, jobId), txToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        var tracked = await _db.ActionProposals
                            .FirstOrDefaultAsync(p => p.Id == proposalId && p.TenantId == tenantId, txToken)
                            .ConfigureAwait(false);
                        if (tracked is not null)
                        {
                            tracked.HangfireJobId = jobId;
                            await _db.SaveChangesAsync(txToken).ConfigureAwait(false);
                            _db.Entry(tracked).State = EntityState.Detached;
                        }
                    }

                    return true;
                }, token).ConfigureAwait(false),
                () => _db.ChangeTracker.Clear(),
                ct).ConfigureAwait(false);
        }

        await _auditWriter.WriteAsync(new AuditEntry(
            tenantId,
            userId,
            AuditActorTypes.Human,
            isRetry ? "Proposal.Retried" : "Proposal.Approved",
            "ActionProposal",
            proposalId.ToString("D"),
            PayloadBeforeJson: editedJson is not null ? existing.PayloadJson : null,
            PayloadAfterJson: JsonSerializer.Serialize(new
            {
                proposalId,
                role,
                edited = editedJson is not null,
                hangfireJobId = jobId
            }),
            OccurredAt: now), ct).ConfigureAwait(false);

        var updated = await LoadProposalAsync(tenantId, proposalId, ct).ConfigureAwait(false);
        var finalAccess = ProposalPayloadHelper.EvaluateAccess(role, updated!.ActionType, updated.PayloadJson, qtyLimit);
        return Result<ApprovalProposalDto>.Success(MapForRole(updated, role, finalAccess));
    }

    private async Task<(bool Claimed, ActionExecutionReceipt? ExistingReceipt)> TryClaimExecutionReceiptAsync(
        ActionProposal proposal,
        DateTimeOffset now,
        CancellationToken ct)
    {
        try
        {
            return await SqliteRetryHelper.ExecuteAsync(async token =>
                await _db.ExecuteInTenantTransactionAsync(proposal.TenantId, async txToken =>
                {
                    var existing = await _db.ActionExecutionReceipts
                        .AsNoTracking()
                        .FirstOrDefaultAsync(r => r.TenantId == proposal.TenantId
                            && r.ExecutionIdempotencyKey == proposal.ExecutionIdempotencyKey, txToken)
                        .ConfigureAwait(false);

                    if (existing is not null)
                    {
                        return (false, existing);
                    }

                    var receipt = new ActionExecutionReceipt
                    {
                        TenantId = proposal.TenantId,
                        ProposalId = proposal.Id,
                        ExecutionIdempotencyKey = proposal.ExecutionIdempotencyKey,
                        ActionType = proposal.ActionType,
                        Status = ExecutionReceiptStatuses.Claimed,
                        CreatedAt = now,
                        UpdatedAt = now
                    };

                    _db.ActionExecutionReceipts.Add(receipt);
                    await _db.SaveChangesAsync(txToken).ConfigureAwait(false);
                    _db.Entry(receipt).State = EntityState.Detached;
                    return (true, (ActionExecutionReceipt?)null);
                }, token).ConfigureAwait(false),
                () => _db.ChangeTracker.Clear(),
                ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (SqliteRetryHelper.IsUniqueConstraintViolation(ex))
        {
            // Catch outside the failed transaction so PostgreSQL rolls back cleanly
            // instead of throwing 25P02 ("current transaction is aborted") on the fallback query.
            _db.ChangeTracker.Clear();

            var raced = await SqliteRetryHelper.ExecuteAsync(async token =>
                await _db.ExecuteInTenantTransactionAsync(proposal.TenantId, txToken =>
                    _db.ActionExecutionReceipts
                        .AsNoTracking()
                        .FirstOrDefaultAsync(r => r.TenantId == proposal.TenantId
                            && r.ExecutionIdempotencyKey == proposal.ExecutionIdempotencyKey, txToken),
                    token).ConfigureAwait(false),
                () => _db.ChangeTracker.Clear(),
                ct).ConfigureAwait(false);

            return (false, raced);
        }
    }

    private Task UpdateReceiptOutcomeAsync(
        Guid tenantId,
        string idempotencyKey,
        string status,
        string? externalReference,
        string? resultJson,
        string? errorMessage,
        CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();
        return SqliteRetryHelper.ExecuteAsync(async token =>
            await _db.ExecuteInTenantTransactionAsync(tenantId, async txToken =>
            {
                if (_db.Database.IsRelational())
                {
                    await _db.ActionExecutionReceipts
                        .Where(r => r.TenantId == tenantId && r.ExecutionIdempotencyKey == idempotencyKey)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(r => r.Status, status)
                            .SetProperty(r => r.ExternalReference, externalReference)
                            .SetProperty(r => r.ResultJson, resultJson)
                            .SetProperty(r => r.ErrorMessage, errorMessage)
                            .SetProperty(r => r.UpdatedAt, now),
                            txToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    var tracked = await _db.ActionExecutionReceipts
                        .FirstOrDefaultAsync(r => r.TenantId == tenantId && r.ExecutionIdempotencyKey == idempotencyKey, txToken)
                        .ConfigureAwait(false);
                    if (tracked is not null)
                    {
                        tracked.Status = status;
                        tracked.ExternalReference = externalReference;
                        tracked.ResultJson = resultJson;
                        tracked.ErrorMessage = errorMessage;
                        tracked.UpdatedAt = now;
                        await _db.SaveChangesAsync(txToken).ConfigureAwait(false);
                        _db.Entry(tracked).State = EntityState.Detached;
                    }
                }

                return true;
            }, token).ConfigureAwait(false),
            () => _db.ChangeTracker.Clear(),
            ct);
    }

    private Task FinalizeProposalSuccessAsync(
        Guid tenantId,
        Guid proposalId,
        string? resultJson,
        DateTimeOffset completedAt,
        CancellationToken ct)
    {
        return SqliteRetryHelper.ExecuteAsync(async token =>
            await _db.ExecuteInTenantTransactionAsync(tenantId, async txToken =>
            {
                if (_db.Database.IsRelational())
                {
                    await _db.ActionProposals
                        .Where(p => p.Id == proposalId && p.TenantId == tenantId)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(p => p.Status, ActionProposalStatuses.Executed)
                            .SetProperty(p => p.ExecutedAt, completedAt)
                            .SetProperty(p => p.ExecutionResultJson, resultJson)
                            .SetProperty(p => p.FailureReason, (string?)null)
                            .SetProperty(p => p.UpdatedAt, completedAt)
                            .SetProperty(p => p.Version, p => p.Version + 1),
                            txToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    var tracked = await _db.ActionProposals
                        .FirstOrDefaultAsync(p => p.Id == proposalId && p.TenantId == tenantId, txToken)
                        .ConfigureAwait(false);
                    if (tracked is not null)
                    {
                        tracked.Status = ActionProposalStatuses.Executed;
                        tracked.ExecutedAt = completedAt;
                        tracked.ExecutionResultJson = resultJson;
                        tracked.FailureReason = null;
                        tracked.UpdatedAt = completedAt;
                        tracked.Version += 1L;
                        await _db.SaveChangesAsync(txToken).ConfigureAwait(false);
                        _db.Entry(tracked).State = EntityState.Detached;
                    }
                }

                return true;
            }, token).ConfigureAwait(false),
            () => _db.ChangeTracker.Clear(),
            ct);
    }

    private Task FinalizeProposalFailureAsync(
        Guid tenantId,
        Guid proposalId,
        string failureReason,
        DateTimeOffset failedAt,
        CancellationToken ct)
    {
        return SqliteRetryHelper.ExecuteAsync(async token =>
            await _db.ExecuteInTenantTransactionAsync(tenantId, async txToken =>
            {
                if (_db.Database.IsRelational())
                {
                    await _db.ActionProposals
                        .Where(p => p.Id == proposalId && p.TenantId == tenantId)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(p => p.Status, ActionProposalStatuses.Failed)
                            .SetProperty(p => p.FailureReason, failureReason)
                            .SetProperty(p => p.UpdatedAt, failedAt)
                            .SetProperty(p => p.Version, p => p.Version + 1),
                            txToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    var tracked = await _db.ActionProposals
                        .FirstOrDefaultAsync(p => p.Id == proposalId && p.TenantId == tenantId, txToken)
                        .ConfigureAwait(false);
                    if (tracked is not null)
                    {
                        tracked.Status = ActionProposalStatuses.Failed;
                        tracked.FailureReason = failureReason;
                        tracked.UpdatedAt = failedAt;
                        tracked.Version += 1L;
                        await _db.SaveChangesAsync(txToken).ConfigureAwait(false);
                        _db.Entry(tracked).State = EntityState.Detached;
                    }
                }

                return true;
            }, token).ConfigureAwait(false),
            () => _db.ChangeTracker.Clear(),
            ct);
    }

    private async Task<T> ExecuteWithScopedContextAsync<T>(
        Guid tenantId,
        Guid? userId,
        string role,
        Func<Task<T>> action)
    {
        if (_tenantContext is not MutableTenantContext mutable)
        {
            return await action().ConfigureAwait(false);
        }

        var prevTenantId = mutable.TenantId;
        var prevUserId = mutable.UserId;
        var prevRole = mutable.WorkspaceRole;
        var prevAdmin = mutable.IsPlatformAdmin;

        mutable.SetContext(tenantId, userId, role, isPlatformAdmin: false);
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            mutable.SetContext(prevTenantId, prevUserId, prevRole, prevAdmin);
        }
    }

    private async Task<Result<ApprovalProposalDto>> BuildConcurrencyFailureAsync(
        Guid tenantId,
        Guid proposalId,
        DateTimeOffset now,
        bool isRetry,
        CancellationToken ct)
    {
        var current = await LoadProposalAsync(tenantId, proposalId, ct).ConfigureAwait(false);
        if (current is null)
        {
            return Result<ApprovalProposalDto>.Failure("PROPOSAL_NOT_FOUND", "Action proposal was not found.");
        }

        if (isRetry)
        {
            return Result<ApprovalProposalDto>.Failure(
                "PROPOSAL_NOT_RETRYABLE",
                $"Proposal in status '{current.Status}' cannot be retried.");
        }

        if (string.Equals(current.Status, ActionProposalStatuses.Expired, StringComparison.Ordinal) ||
            (string.Equals(current.Status, ActionProposalStatuses.PendingApproval, StringComparison.Ordinal) && current.ExpiresAt <= now))
        {
            return Result<ApprovalProposalDto>.Failure("PROPOSAL_EXPIRED", "Action proposal has expired.");
        }

        return Result<ApprovalProposalDto>.Failure(
            "PROPOSAL_ALREADY_PROCESSED",
            $"Action proposal was already processed (current status: '{current.Status}').");
    }

    private Task<ActionProposal?> LoadProposalAsync(Guid tenantId, Guid proposalId, CancellationToken ct)
        => _db.ExecuteInTenantTransactionAsync(tenantId, token =>
            _db.ActionProposals
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == proposalId && p.TenantId == tenantId, token), ct);

    private async Task<decimal> LoadWarehouseQtyLimitAsync(Guid tenantId, CancellationToken ct)
    {
        var settingsJson = await _identityDb.Tenants
            .AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => t.SettingsJson)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return ProposalPayloadHelper.GetWarehousePrMaxQtyLimit(settingsJson);
    }

    private static Result ValidatePayloadForApproval(string actionType, string payloadJson, string title, string summary)
    {
        if (string.Equals(actionType, ActionTypes.CreatePurchaseRequest, StringComparison.Ordinal))
        {
            return ProposalPayloadHelper.TryParsePurchasePayload(payloadJson, summary, out _, out var code, out var msg)
                ? Result.Success()
                : Result.Failure(code, msg);
        }

        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Result.Failure("INVALID_PAYLOAD_JSON", "Proposal payload must be a JSON object.");
            }

            var root = doc.RootElement;
            if (actionType is ActionTypes.SendDebtReminderEmail or ActionTypes.SendContractRenewalEmail)
            {
                var toEmail = ProposalPayloadHelper.TryGetStringProperty(
                    root,
                    "toEmail", "to_email", "recipientEmail", "recipient_email", "customerEmail", "counterpartyEmail");
                var hasRefId = ProposalPayloadHelper.TryGetGuidProperty(root, "customerId", "customer_id", "invoiceId", "invoice_id", "contractId", "contract_id").HasValue;
                if (!string.IsNullOrWhiteSpace(toEmail) && !MailAddress.TryCreate(toEmail, out _))
                {
                    return Result.Failure("INVALID_EMAIL_PAYLOAD", "Recipient email address is invalid.");
                }

                if (string.IsNullOrWhiteSpace(toEmail) && !hasRefId)
                {
                    return Result.Failure("INVALID_EMAIL_PAYLOAD", "Recipient email (toEmail) or reference entity ID is required.");
                }

                var subject = ProposalPayloadHelper.TryGetStringProperty(root, "subject") ?? title;
                var body = ProposalPayloadHelper.TryGetStringProperty(root, "body", "htmlBody", "textBody") ?? summary;
                if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(body))
                {
                    return Result.Failure("INVALID_EMAIL_PAYLOAD", "Email subject and body cannot be empty.");
                }
            }
            else if (string.Equals(actionType, ActionTypes.GenerateAndSendReport, StringComparison.Ordinal))
            {
                var format = (ProposalPayloadHelper.TryGetStringProperty(root, "format") ?? "xlsx").ToLowerInvariant();
                if (format is not ("xlsx" or "pdf"))
                {
                    return Result.Failure("INVALID_REPORT_FORMAT", "Report format must be 'xlsx' or 'pdf'.");
                }

                var toEmail = ProposalPayloadHelper.TryGetStringProperty(root, "toEmail", "to_email", "recipientEmail", "recipient_email");
                if (!string.IsNullOrWhiteSpace(toEmail) && !MailAddress.TryCreate(toEmail, out _))
                {
                    return Result.Failure("INVALID_EMAIL_PAYLOAD", "Recipient email address is invalid.");
                }
            }

            return Result.Success();
        }
        catch (JsonException)
        {
            return Result.Failure("INVALID_PAYLOAD_JSON", "Proposal payload must be valid JSON.");
        }
    }

    private static bool TryGetTenant(ITenantContext context, out Guid tenantId, out string role)
    {
        if (context.TenantId.HasValue && !string.IsNullOrWhiteSpace(context.WorkspaceRole))
        {
            tenantId = context.TenantId.Value;
            role = context.WorkspaceRole;
            return true;
        }

        tenantId = Guid.Empty;
        role = string.Empty;
        return false;
    }

    private static ApprovalProposalDto MapForRole(ActionProposal p, string role, ApprovalAccessDecision access)
    {
        var hideCost = string.Equals(role, WorkspaceRoles.WarehouseManager, StringComparison.Ordinal) &&
                       string.Equals(p.ActionType, ActionTypes.CreatePurchaseRequest, StringComparison.Ordinal);

        var payloadJson = hideCost ? ProposalPayloadHelper.RedactCostFieldsFromJson(p.PayloadJson) : p.PayloadJson;
        var resultJson = hideCost && !string.IsNullOrWhiteSpace(p.ExecutionResultJson)
            ? ProposalPayloadHelper.RedactCostFieldsFromJson(p.ExecutionResultJson)
            : p.ExecutionResultJson;

        return new ApprovalProposalDto(
            p.Id,
            p.TenantId,
            p.ActionType,
            p.Title,
            p.Summary,
            payloadJson,
            p.Source,
            p.SourceReferenceId,
            p.Status,
            access.RequiredApproverRole,
            access.IsEscalated,
            p.ExpiresAt,
            p.RequestedByUserId,
            p.ApprovedByUserId,
            p.ApprovedAt,
            p.RejectedByUserId,
            p.RejectedAt,
            p.RejectionReason,
            p.ExecutedAt,
            resultJson,
            p.FailureReason,
            p.RetryCount,
            p.CreatedAt,
            p.UpdatedAt);
    }

    private static ApprovalProposalDto MapUnredacted(ActionProposal p)
        => MapForRole(p, WorkspaceRoles.Owner, new ApprovalAccessDecision(true, true, WorkspaceRoles.Owner, false, null, null));
}
