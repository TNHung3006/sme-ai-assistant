using System.Text.Json;
using SmeAssistant.Modules.ErpCore.Authorization;
using SmeAssistant.Modules.ErpCore.Contracts;
using SmeAssistant.Modules.ErpCore.Services;

namespace SmeAssistant.Api.Endpoints;

public static class ImportEndpoints
{
    private static readonly JsonSerializerOptions JsonWebOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapImportEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/erp/imports")
            .RequireAuthorization(ErpPolicyNames.ImportAccess);

        group.MapPost("/preview", async (
            HttpRequest request,
            IExcelImportService importService,
            CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
            {
                return Results.Json(
                    new { code = "INVALID_IMPORT_REQUEST", message = "Multipart form data is required." },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var form = await request.ReadFormAsync(ct).ConfigureAwait(false);
            var entityType = form["entityType"].ToString();
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();

            if (file is null)
            {
                return Results.Json(
                    new { code = "EMPTY_IMPORT_FILE", message = "Import file is required." },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            await using var stream = file.OpenReadStream();
            var result = await importService.PreviewAsync(entityType, file.FileName, stream, ct).ConfigureAwait(false);
            return result.ToOkOrProblem();
        }).DisableAntiforgery();

        group.MapPost("/{jobId:guid}/confirm", async (
            Guid jobId,
            HttpRequest request,
            IExcelImportService importService,
            CancellationToken ct) =>
        {
            ConfirmImportRequest? payload = null;
            if (request.HasJsonContentType() && request.ContentLength is null or > 0)
            {
                try
                {
                    payload = await JsonSerializer.DeserializeAsync<ConfirmImportRequest>(
                        request.Body,
                        JsonWebOptions,
                        ct).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    return Results.Json(
                        new { code = "INVALID_IMPORT_REQUEST", message = "Invalid JSON payload." },
                        statusCode: StatusCodes.Status400BadRequest);
                }
            }

            var result = await importService.ConfirmAsync(jobId, payload?.ColumnMapping, ct).ConfigureAwait(false);
            return result.ToOkOrProblem();
        });

        group.MapGet("/", async (IExcelImportService importService, CancellationToken ct) =>
            (await importService.ListJobsAsync(ct).ConfigureAwait(false)).ToOkOrProblem());

        group.MapGet("/{jobId:guid}", async (Guid jobId, IExcelImportService importService, CancellationToken ct) =>
            (await importService.GetJobAsync(jobId, ct).ConfigureAwait(false)).ToOkOrProblem());

        return app;
    }
}
