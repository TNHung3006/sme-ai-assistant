using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.IdentityTenancy.Domain;

/// <summary>
/// Represents an authenticated platform or workspace user account.
/// </summary>
public sealed class User
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string SystemRole { get; set; } = SystemRoles.User;
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
