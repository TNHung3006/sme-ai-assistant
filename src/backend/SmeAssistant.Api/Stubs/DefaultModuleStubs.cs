using Microsoft.Extensions.DependencyInjection.Extensions;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Persistence;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Api.Stubs;

public static class DefaultModuleStubs
{
    public static IServiceCollection AddDefaultModuleStubs(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<MutableTenantContext>();
        services.TryAddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.TryAddScoped<TenantSessionInterceptor>();

        services.TryAddScoped<IAuditWriter, NoOpAuditWriter>();
        services.TryAddScoped<IQuotaService, UnlimitedQuotaStubService>();
        services.TryAddScoped<INotificationDispatcher, NoOpNotificationDispatcher>();
        services.TryAddScoped<IApprovalQueueService, InMemoryApprovalQueueStub>();
        services.TryAddScoped<IAnomalyQueryService, EmptyAnomalyQueryStubService>();

        return services;
    }

    private sealed class NoOpAuditWriter : IAuditWriter
    {
        public Task WriteAsync(AuditEntry entry, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class UnlimitedQuotaStubService : IQuotaService
    {
        public Task<QuotaCheckResult> CheckAvailableAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new QuotaCheckResult(true, long.MaxValue, 0, 0.0));

        public Task RecordUsageAsync(AiUsageRecord record, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task ResumePausedDocumentsAsync(Guid tenantId, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class NoOpNotificationDispatcher : INotificationDispatcher
    {
        public Task DispatchAsync(NotificationMessage message, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class InMemoryApprovalQueueStub : IApprovalQueueService
    {
        public Task<Result<Guid>> CreateProposalAsync(CreateProposalRequest request, CancellationToken ct = default)
            => Task.FromResult(Result<Guid>.Success(Guid.NewGuid()));
    }

    private sealed class EmptyAnomalyQueryStubService : IAnomalyQueryService
    {
        public Task<IReadOnlyList<ActiveAnomalySummary>> GetActiveAnomaliesAsync(
            Guid tenantId,
            string role,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ActiveAnomalySummary>>(Array.Empty<ActiveAnomalySummary>());
    }
}
