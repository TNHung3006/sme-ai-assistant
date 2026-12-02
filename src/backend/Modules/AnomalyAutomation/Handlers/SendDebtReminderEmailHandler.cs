using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.AnomalyAutomation.Abstractions;
using SmeAssistant.Modules.AnomalyAutomation.Domain;
using SmeAssistant.Modules.AnomalyAutomation.Services;
using SmeAssistant.Modules.ErpCore.Persistence;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Common;

namespace SmeAssistant.Modules.AnomalyAutomation.Handlers;

public sealed class SendDebtReminderEmailHandler : IActionHandler
{
    private readonly IdentityDbContext _identityDb;
    private readonly ErpDbContext _erpDb;
    private readonly IEmailSender _emailSender;

    public SendDebtReminderEmailHandler(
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

    public string ActionType => ActionTypes.SendDebtReminderEmail;

    public Task<Result<ActionExecutionOutcome>> ExecuteAsync(ActionHandlerContext context, CancellationToken ct = default)
        => EmailActionHandlerHelper.SendProposalEmailAsync(
            context,
            _identityDb,
            _emailSender,
            (root, token) => ResolveCustomerEmailAsync(context.TenantId, root, token),
            ct);

    private async Task<(string? Email, string? Name)> ResolveCustomerEmailAsync(
        Guid tenantId,
        JsonElement root,
        CancellationToken ct)
    {
        var customerId = ProposalPayloadHelper.TryGetGuidProperty(root, "customerId", "customer_id");
        var invoiceId = ProposalPayloadHelper.TryGetGuidProperty(root, "invoiceId", "invoice_id");
        if (!customerId.HasValue && !invoiceId.HasValue)
        {
            return (null, null);
        }

        return await _erpDb.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            if (invoiceId.HasValue)
            {
                var invCustomer = await _erpDb.Invoices
                    .AsNoTracking()
                    .Include(i => i.Customer)
                    .Where(i => i.Id == invoiceId.Value && i.TenantId == tenantId)
                    .Select(i => new { i.Customer!.Email, i.Customer.Name })
                    .FirstOrDefaultAsync(token)
                    .ConfigureAwait(false);
                if (invCustomer is not null)
                {
                    return (invCustomer.Email, invCustomer.Name);
                }
            }

            if (customerId.HasValue)
            {
                var customer = await _erpDb.Customers
                    .AsNoTracking()
                    .Where(c => c.Id == customerId.Value && c.TenantId == tenantId)
                    .Select(c => new { c.Email, c.Name })
                    .FirstOrDefaultAsync(token)
                    .ConfigureAwait(false);
                if (customer is not null)
                {
                    return (customer.Email, customer.Name);
                }
            }

            return ((string?)null, (string?)null);
        }, ct).ConfigureAwait(false);
    }
}
