using System.Net.Mail;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmeAssistant.Modules.AnomalyAutomation.Abstractions;
using SmeAssistant.Modules.AnomalyAutomation.Services;
using SmeAssistant.Modules.IdentityTenancy.Persistence;
using SmeAssistant.SharedKernel.Common;

namespace SmeAssistant.Modules.AnomalyAutomation.Handlers;

internal static class EmailActionHandlerHelper
{
    public static async Task<Result<ActionExecutionOutcome>> SendProposalEmailAsync(
        ActionHandlerContext context,
        IdentityDbContext identityDb,
        IEmailSender emailSender,
        Func<JsonElement, CancellationToken, Task<(string? Email, string? Name)>> fallbackRecipientResolver,
        CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.PayloadJson) ? "{}" : context.PayloadJson);
        }
        catch (JsonException)
        {
            return Result<ActionExecutionOutcome>.Failure("INVALID_PAYLOAD_JSON", "Proposal payload must be valid JSON.");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Result<ActionExecutionOutcome>.Failure("INVALID_PAYLOAD_JSON", "Proposal payload must be a JSON object.");
            }

            var root = doc.RootElement;
            var toEmail = ProposalPayloadHelper.TryGetStringProperty(
                root,
                "toEmail", "to_email", "recipientEmail", "recipient_email", "customerEmail", "counterpartyEmail");
            var toName = ProposalPayloadHelper.TryGetStringProperty(
                root,
                "toName", "to_name", "recipientName", "customerName", "counterpartyName");

            if (string.IsNullOrWhiteSpace(toEmail))
            {
                var (resolvedEmail, resolvedName) = await fallbackRecipientResolver(root, ct).ConfigureAwait(false);
                toEmail = resolvedEmail;
                toName ??= resolvedName;
            }

            if (string.IsNullOrWhiteSpace(toEmail) || !MailAddress.TryCreate(toEmail, out _))
            {
                return Result<ActionExecutionOutcome>.Failure("INVALID_EMAIL_PAYLOAD", "A valid recipient email address (toEmail) is required.");
            }

            var subject = ProposalPayloadHelper.TryGetStringProperty(root, "subject") ?? context.Title;
            var body = ProposalPayloadHelper.TryGetStringProperty(root, "body", "htmlBody", "textBody") ?? context.Summary;
            if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(body))
            {
                return Result<ActionExecutionOutcome>.Failure("INVALID_EMAIL_PAYLOAD", "Email subject and body are required.");
            }

            ProposalPayloadHelper.TryGetBoolProperty(root, out var isHtml, "isHtml", "is_html");

            var tenant = await identityDb.Tenants
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == context.TenantId, ct)
                .ConfigureAwait(false);

            if (tenant is null)
            {
                return Result<ActionExecutionOutcome>.Failure("TENANT_NOT_FOUND", "Tenant was not found.");
            }

            var fromDisplayName = $"{tenant.Name} (qua SME Assistant)";
            var sendResult = await emailSender.SendAsync(new EmailSendRequest(
                toEmail.Trim(),
                toName,
                subject.Trim(),
                body,
                fromDisplayName,
                tenant.ReplyToEmail,
                IsHtml: isHtml,
                IdempotencyKey: context.ExecutionIdempotencyKey), ct).ConfigureAwait(false);

            var resultJson = JsonSerializer.Serialize(new
            {
                messageId = sendResult.MessageId,
                toEmail = toEmail.Trim(),
                fromDisplayName,
                replyTo = tenant.ReplyToEmail,
                sentAt = sendResult.SentAt,
                idempotencyKey = context.ExecutionIdempotencyKey
            });

            return Result<ActionExecutionOutcome>.Success(new ActionExecutionOutcome(
                sendResult.MessageId,
                resultJson));
        }
    }
}
