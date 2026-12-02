using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmeAssistant.Modules.AiAgent.Sql;

namespace SmeAssistant.Modules.AiAgent.Services;

public static class AiAgentServiceCollectionExtensions
{
    public static IServiceCollection AddAiAgentModule(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(TimeProvider.System);
        services.Configure<SafeSqlExecutionOptions>(configuration.GetSection(SafeSqlExecutionOptions.SectionName));
        services.AddSingleton<ISemanticViewRegistry, SemanticViewRegistry>();
        services.AddSingleton<IStaticSqlGuardrail, StaticSqlGuardrail>();
        services.AddScoped<ISafeTextToSqlExecutor, SafeTextToSqlExecutor>();

        return services;
    }
}
