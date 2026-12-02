namespace SmeAssistant.Modules.AnomalyAutomation.Abstractions;

public sealed record EmailAttachment(
    string FileName,
    string ContentType,
    byte[] Content);

public sealed record EmailSendRequest(
    string ToEmail,
    string? ToName,
    string Subject,
    string Body,
    string FromDisplayName,
    string ReplyToEmail,
    bool IsHtml = false,
    IReadOnlyList<EmailAttachment>? Attachments = null,
    string? IdempotencyKey = null);

public sealed record EmailSendResult(
    string MessageId,
    DateTimeOffset SentAt);

public sealed class EmailOptions
{
    public const string SectionName = "Email";

    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 1025;
    public string FromEmail { get; set; } = "noreply@sme-assistant.local";
    public string FromName { get; set; } = "SME Assistant Platform";
    public string? Username { get; set; }
    public string? Password { get; set; }
    public bool EnableSsl { get; set; }
}

/// <summary>
/// Shared platform email sender setting tenant display name and Reply-To header.
/// </summary>
public interface IEmailSender
{
    Task<EmailSendResult> SendAsync(EmailSendRequest request, CancellationToken ct = default);
}
