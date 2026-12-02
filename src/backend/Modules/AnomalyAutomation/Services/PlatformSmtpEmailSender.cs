using System.Net;
using System.Net.Mail;
using System.Text;
using Microsoft.Extensions.Options;
using SmeAssistant.Modules.AnomalyAutomation.Abstractions;

namespace SmeAssistant.Modules.AnomalyAutomation.Services;

/// <summary>
/// Shared platform SMTP email sender compatible with Mailpit in Docker.
/// Sets From display name to <c>"{TenantName} (qua SME Assistant)"</c> and <c>Reply-To</c> to the tenant's reply email.
/// </summary>
public sealed class PlatformSmtpEmailSender : IEmailSender
{
    private readonly EmailOptions _options;
    private readonly TimeProvider _timeProvider;

    public PlatformSmtpEmailSender(IOptions<EmailOptions> options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _options = options.Value;
        _timeProvider = timeProvider;
    }

    public static MailMessage BuildMailMessage(EmailSendRequest request, EmailOptions options)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);

        var fromEmail = string.IsNullOrWhiteSpace(options.FromEmail)
            ? "noreply@sme-assistant.local"
            : options.FromEmail.Trim();

        var displayName = string.IsNullOrWhiteSpace(request.FromDisplayName)
            ? options.FromName
            : request.FromDisplayName.Trim();

        var message = new MailMessage
        {
            From = new MailAddress(fromEmail, displayName, Encoding.UTF8),
            Subject = request.Subject,
            SubjectEncoding = Encoding.UTF8,
            Body = request.Body,
            BodyEncoding = Encoding.UTF8,
            IsBodyHtml = request.IsHtml
        };

        var recipient = string.IsNullOrWhiteSpace(request.ToName)
            ? new MailAddress(request.ToEmail.Trim())
            : new MailAddress(request.ToEmail.Trim(), request.ToName.Trim(), Encoding.UTF8);
        message.To.Add(recipient);

        if (!string.IsNullOrWhiteSpace(request.ReplyToEmail))
        {
            message.ReplyToList.Add(new MailAddress(request.ReplyToEmail.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            message.Headers.Add("X-Idempotency-Key", request.IdempotencyKey);
        }

        if (request.Attachments is not null)
        {
            foreach (var attachment in request.Attachments)
            {
                var stream = new MemoryStream(attachment.Content, writable: false);
                var mailAttachment = new Attachment(stream, attachment.FileName, attachment.ContentType);
                message.Attachments.Add(mailAttachment);
            }
        }

        return message;
    }

    public async Task<EmailSendResult> SendAsync(EmailSendRequest request, CancellationToken ct = default)
    {
        using var message = BuildMailMessage(request, _options);
        var messageId = $"<{Guid.NewGuid():N}@sme-assistant.local>";
        message.Headers.Add("Message-ID", messageId);

        using var client = new SmtpClient(_options.Host, _options.Port)
        {
            DeliveryMethod = SmtpDeliveryMethod.Network,
            EnableSsl = _options.EnableSsl
        };

        if (!string.IsNullOrWhiteSpace(_options.Username))
        {
            client.Credentials = new NetworkCredential(_options.Username, _options.Password ?? string.Empty);
        }

        await client.SendMailAsync(message, ct).ConfigureAwait(false);
        return new EmailSendResult(messageId, _timeProvider.GetUtcNow());
    }
}
