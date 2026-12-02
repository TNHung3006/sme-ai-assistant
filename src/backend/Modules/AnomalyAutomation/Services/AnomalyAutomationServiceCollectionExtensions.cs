using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmeAssistant.Modules.AnomalyAutomation.Abstractions;
using SmeAssistant.Modules.AnomalyAutomation.Authorization;
using SmeAssistant.Modules.AnomalyAutomation.Handlers;
using SmeAssistant.Modules.AnomalyAutomation.Jobs;
using SmeAssistant.Modules.AnomalyAutomation.Scanners;
using SmeAssistant.Modules.IdentityTenancy.Services;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.Modules.AnomalyAutomation.Services;

public static class AnomalyAutomationServiceCollectionExtensions
{
    public static IServiceCollection AddAnomalyAutomationModule(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpContextAccessor();
        services.AddAnomalyAutomationPolicies();

        services.AddOptions<EmailOptions>()
            .Configure<IConfiguration>((opts, cfg) =>
            {
                var emailSection = cfg.GetSection(EmailOptions.SectionName);
                var smtpSection = cfg.GetSection("Smtp");

                opts.Host = emailSection["Host"] ?? smtpSection["Host"] ?? "localhost";
                if (int.TryParse(emailSection["Port"] ?? smtpSection["Port"], out var port) && port > 0)
                {
                    opts.Port = port;
                }

                opts.FromEmail = emailSection["FromEmail"] ?? smtpSection["FromEmail"] ?? "noreply@sme-assistant.local";
                opts.FromName = emailSection["FromName"] ?? smtpSection["FromName"] ?? "SME Assistant Platform";
                opts.Username = emailSection["Username"] ?? smtpSection["Username"];
                opts.Password = emailSection["Password"] ?? smtpSection["Password"];
                if (bool.TryParse(emailSection["EnableSsl"] ?? smtpSection["EnableSsl"], out var enableSsl))
                {
                    opts.EnableSsl = enableSsl;
                }
            });

        services.TryAddScoped<IEmailSender, PlatformSmtpEmailSender>();

        services.RemoveAll<IAuditWriter>();
        services.AddScoped<IAuditWriter, AuditLogWriter>();
        services.AddScoped<IAuditQueryService, AuditQueryService>();

        services.AddScoped<IActionHandler, CreatePurchaseRequestHandler>();
        services.AddScoped<IActionHandler, SendDebtReminderEmailHandler>();
        services.AddScoped<IActionHandler, SendContractRenewalEmailHandler>();
        services.AddScoped<IActionHandler, GenerateAndSendReportHandler>();

        services.AddScoped<ApprovalQueueService>();
        services.RemoveAll<IApprovalQueueService>();
        services.AddScoped<IApprovalQueueService>(sp => sp.GetRequiredService<ApprovalQueueService>());
        services.AddScoped<IApprovalWorkflowService>(sp => sp.GetRequiredService<ApprovalQueueService>());

        services.AddScoped<ExecuteProposalJob>();

        services.AddScoped<ITenantProvisioningHook, DefaultAlertRulesProvisioningHook>();
        services.AddScoped<IAnomalyScanner, RevenueDropScanner>();
        services.AddScoped<IAnomalyScanner, LowStockAndBurnRateScanner>();
        services.AddScoped<IAnomalyScanner, DeadStockScanner>();
        services.AddScoped<IAnomalyScanner, ExpiringContractScanner>();
        services.AddScoped<IAnomalyScanner, OverdueInvoiceScanner>();

        services.RemoveAll<IAnomalyQueryService>();
        services.AddScoped<IAnomalyQueryService, AnomalyQueryService>();

        services.RemoveAll<INotificationDispatcher>();
        services.AddScoped<INotificationDispatcher, RealtimeNotificationDispatcher>();

        services.AddScoped<IAnomalyScannerOrchestrator, AnomalyScannerOrchestrator>();
        services.AddScoped<IAnomalyManagementService, AnomalyManagementService>();
        services.AddScoped<IDashboardSummaryService, DashboardSummaryService>();
        services.AddScoped<RunTenantAnomalyScansJob>();

        return services;
    }
}
