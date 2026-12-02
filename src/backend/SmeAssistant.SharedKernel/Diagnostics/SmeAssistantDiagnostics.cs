using System.Diagnostics;

namespace SmeAssistant.SharedKernel.Diagnostics;

/// <summary>
/// Shared OpenTelemetry ActivitySource across all SME Assistant modules and Hangfire jobs.
/// </summary>
public static class SmeAssistantDiagnostics
{
    public const string ActivitySourceName = "SmeAssistant";

    public static readonly ActivitySource ActivitySource = new(ActivitySourceName, "1.0.0");
}
