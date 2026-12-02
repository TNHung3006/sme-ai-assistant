using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.AnomalyAutomation.Abstractions;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Services;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Common;

namespace SmeAssistant.Modules.AnomalyAutomation.Handlers;

public sealed class SendContractRenewalEmailHandler : IActionHandler
{
    private readonly IdentityDbContext _identityDb;
    private readonly ErpDbContext _erpDb;
    private readonly IEmailSender _emailSender;

    public SendContractRenewalEmailHandler(
        IdentityDbContext identityDb,
        ErpDbContext erpDb,
        IEmailSender emailSender)
    {
        ArgumentNullException.ThrowIfNull(identityDb);
        ArgumentNullException.ThrowIfNull(erpDb);
        ArgumentNullException.ThrowIfNull(emailSender);
        _identityDb = identityDb;
        _erpDb = erpDb;
        _emailSender = emailSender;
    }

    public string ActionType => ActionTypes.SendContractRenewalEmail;

    public Task<Result<ActionExecutionOutcome>> ExecuteAsync(ActionHandlerContext context, CancellationToken ct = default)
        => EmailActionHandlerHelper.SendProposalEmailAsync(
            context,
            _identityDb,
            _emailSender,
            (root, token) => ResolveContractEmailAsync(context.TenantId, root, token),
            ct);

    private async Task<(string? Email, string? Name)> ResolveContractEmailAsync(
        Guid tenantId,
        JsonElement root,
        CancellationToken ct)
    {
        var contractId = ProposalPayloadHelper.TryGetGuidProperty(root, "contractId", "contract_id");
        if (!contractId.HasValue)
        {
            return (null, null);
        }

        return await _erpDb.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var contract = await _erpDb.Contracts
                .AsNoTracking()
                .Where(c => c.Id == contractId.Value && c.TenantId == tenantId)
                .Select(c => new { c.CounterpartyEmail, c.CounterpartyName })
                .FirstOrDefaultAsync(token)
                .ConfigureAwait(false);

            return contract is null
                ? ((string?)null, (string?)null)
                : (contract.CounterpartyEmail, contract.CounterpartyName);
        }, ct).ConfigureAwait(false);
    }
}
