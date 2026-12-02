using Hangfire;
using SmeAssistant.Modules.ErpCore.Services;

namespace SmeAssistant.Modules.ErpCore.Jobs;

public sealed class ExecuteImportJob
{
    private readonly IExcelImportService _importService;

    public ExecuteImportJob(IExcelImportService importService)
    {
        _importService = importService;
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteBatchAsync(Guid tenantId, Guid importJobId, CancellationToken ct = default)
    {
        var result = await _importService.ExecuteBatchAsync(tenantId, importJobId, ct).ConfigureAwait(false);
        if (result.IsFailure)
        {
            throw new InvalidOperationException($"Import batch '{importJobId}' failed: {result.ErrorCode} - {result.ErrorMessage}");
        }
    }
}
