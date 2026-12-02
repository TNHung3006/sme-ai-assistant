using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SmeAssistant.Modules.AnomalyAutomation.Abstractions;
using SmeAssistant.Modules.AnomalyAutomation.Hubs;
using SmeAssistant.Modules.IdentityTenancy.Domain;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.AnomalyAutomation.Services;

/// <summary>
/// Dispatches real-time SignalR notifications to tenant/role groups and optionally sends
/// email alerts for Critical notifications.
/// </summary>
public sealed class RealtimeNotificationDispatcher : INotificationDispatcher
{
    private readonly IHubContext<AlertsHub> _hubContext;
    private readonly IdentityDbContext _identityDb;
    private readonly IEmailSender _emailSender;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RealtimeNotificationDispatcher> _logger;

    public RealtimeNotificationDispatcher(
        IHubContext<AlertsHub> hubContext,
        IdentityDbContext identityDb,
        IEmailSender emailSender,
        TimeProvider timeProvider,
        ILogger<RealtimeNotificationDispatcher> logger)
    {
        ArgumentNullException.ThrowIfNull(hubContext);
        ArgumentNullException.ThrowIfNull(identityDb);
        ArgumentNullException.ThrowIfNull(emailSender);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _hubContext = hubContext;
        _identityDb = identityDb;
        _emailSender = emailSender;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task DispatchAsync(NotificationMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.TenantId == Guid.Empty)
        {
            return;
        }

        var distinctRoles = (message.TargetRoles ?? [])
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (distinctRoles.Count == 0)
        {
            distinctRoles.Add(WorkspaceRoles.Owner);
        }

        var payload = new
        {
            tenantId = message.TenantId,
            title = message.Title,
            body = message.Body,
            category = message.Category,
            severity = message.Severity,
            referenceType = message.ReferenceType,
            referenceId = message.ReferenceId,
            occurredAt = _timeProvider.GetUtcNow()
        };

        foreach (var role in distinctRoles)
        {
            var groupName = AlertsHub.BuildGroupName(message.TenantId, role);
            await _hubContext.Clients
                .Group(groupName)
                .SendAsync("AlertNotification", payload, ct)
                .ConfigureAwait(false);
        }

        if (message.SendEmail || string.Equals(message.Severity, "Critical", StringComparison.OrdinalIgnoreCase))
        {
            await TrySendCriticalEmailsAsync(message, distinctRoles, ct).ConfigureAwait(false);
        }
    }

    private async Task TrySendCriticalEmailsAsync(
        NotificationMessage message,
        IReadOnlyList<string> targetRoles,
        CancellationToken ct)
    {
        try
        {
            var (tenant, recipients) = await _identityDb.ExecuteInTenantTransactionAsync(message.TenantId, async token =>
            {
                var loadedTenant = await _identityDb.Tenants
                    .AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == message.TenantId, token)
                    .ConfigureAwait(false);

                var emails = await _identityDb.TenantMemberships
                    .AsNoTracking()
                    .Where(m => m.TenantId == message.TenantId
                        && m.Status == MembershipStatus.Active
                        && targetRoles.Contains(m.Role)
                        && m.User != null
                        && m.User.IsActive)
                    .Select(m => new { m.User!.Email, m.User.FullName })
                    .ToListAsync(token)
                    .ConfigureAwait(false);

                return (loadedTenant, emails);
            }, ct).ConfigureAwait(false);

            if (tenant is null || recipients.Count == 0)
            {
                return;
            }

            var fromName = $"{tenant.Name} (Cảnh báo tự động)";
            foreach (var recipient in recipients.DistinctBy(r => r.Email, StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(recipient.Email))
                {
                    continue;
                }

                await _emailSender.SendAsync(new EmailSendRequest(
                    recipient.Email,
                    recipient.FullName,
                    $"[{tenant.Name}] [{message.Severity}] {message.Title}",
                    message.Body,
                    fromName,
                    tenant.ReplyToEmail,
                    IsHtml: false,
                    IdempotencyKey: message.ReferenceId.HasValue
                        ? $"alert:{message.ReferenceId.Value:N}:{recipient.Email.ToLowerInvariant()}"
                        : null), ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to send critical alert notification email for tenant {TenantId}.", message.TenantId);
        }
    }
}
