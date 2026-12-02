using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace SmeAssistant.Modules.AnomalyAutomation.Hubs;

/// <summary>
/// Authenticated SignalR hub pushing real-time anomaly alerts strictly to verified
/// tenant + role groups derived from JWT claims.
/// </summary>
[Authorize]
public sealed class AlertsHub : Hub
{
    public static string BuildGroupName(Guid tenantId, string role)
        => $"tenant:{tenantId:D}:role:{role}";

    public override async Task OnConnectedAsync()
    {
        var tidRaw = Context.User?.FindFirst("tid")?.Value;
        var role = Context.User?.FindFirst("role")?.Value;

        if (!Guid.TryParse(tidRaw, out var tenantId) ||
            tenantId == Guid.Empty ||
            string.IsNullOrWhiteSpace(role))
        {
            Context.Abort();
            return;
        }

        await Groups.AddToGroupAsync(
            Context.ConnectionId,
            BuildGroupName(tenantId, role.Trim()),
            Context.ConnectionAborted).ConfigureAwait(false);

        await base.OnConnectedAsync().ConfigureAwait(false);
    }
}
