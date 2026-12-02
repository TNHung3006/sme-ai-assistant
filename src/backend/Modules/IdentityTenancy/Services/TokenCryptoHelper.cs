using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.IdentityTenancy.Services;

internal static class TokenCryptoHelper
{
    private static readonly HashSet<string> ValidWorkspaceRoles = new(StringComparer.Ordinal)
    {
        WorkspaceRoles.Owner,
        WorkspaceRoles.Accountant,
        WorkspaceRoles.WarehouseManager,
        WorkspaceRoles.SalesStaff
    };

    public static bool IsValidWorkspaceRole(string? role)
        => !string.IsNullOrWhiteSpace(role) && ValidWorkspaceRoles.Contains(role);

    public static string NormalizeEmail(string email)
        => email.Trim().ToLowerInvariant();

    public static string GenerateOpaqueToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    public static string Sha256Hex(string rawToken)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static SymmetricSecurityKey BuildSigningKey(string signingKey)
    {
        if (string.IsNullOrWhiteSpace(signingKey) || Encoding.UTF8.GetByteCount(signingKey) < 32)
        {
            throw new InvalidOperationException("Jwt:SigningKey must be configured and at least 32 bytes.");
        }

        return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey));
    }

    public static (string Token, DateTimeOffset ExpiresAt) CreateAccessToken(
        JwtOptions options,
        Guid userId,
        string systemRole,
        Guid? tenantId,
        string? workspaceRole,
        DateTimeOffset now)
    {
        var expiresAt = now.AddMinutes(options.AccessTokenMinutes);
        var claims = new List<Claim>
        {
            new("sub", userId.ToString("D")),
            new("sys_role", systemRole),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("D"))
        };

        if (tenantId.HasValue)
        {
            claims.Add(new Claim("tid", tenantId.Value.ToString("D")));
        }

        if (!string.IsNullOrWhiteSpace(workspaceRole))
        {
            claims.Add(new Claim("role", workspaceRole));
        }

        var credentials = new SigningCredentials(BuildSigningKey(options.SigningKey), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: options.Issuer,
            audience: options.Audience,
            claims: claims,
            notBefore: now.UtcDateTime,
            expires: expiresAt.UtcDateTime,
            signingCredentials: credentials);

        var serialized = new JwtSecurityTokenHandler().WriteToken(token);
        return (serialized, expiresAt);
    }
}
