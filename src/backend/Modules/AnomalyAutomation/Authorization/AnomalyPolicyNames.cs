using Microsoft.Extensions.DependencyInjection;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.AnomalyAutomation.Authorization;

public static class AnomalyPolicyNames
{
    public const string AuditLogRead = "AuditLogRead";

    public static IServiceCollection AddAnomalyAutomationPolicies(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAuthorizationBuilder()
            .AddPolicy(AuditLogRead, policy =>
                policy.RequireAuthenticatedUser()
                    .RequireAssertion(context =>
                    {
                        var isPlatformAdmin = context.User.HasClaim("sys_role", SystemRoles.PlatformAdmin);
                        if (isPlatformAdmin)
                        {
                            return true;
                        }

                        var hasTid = context.User.HasClaim(c => c.Type == "tid" && !string.IsNullOrWhiteSpace(c.Value));
                        var isOwner = context.User.HasClaim("role", WorkspaceRoles.Owner);
                        return hasTid && isOwner;
                    }));

        return services;
    }
}
