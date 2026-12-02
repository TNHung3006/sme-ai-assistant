using SmeAssistant.Api.Extensions;
using SmeAssistant.Modules.DocumentRag.Contracts;
using SmeAssistant.Modules.DocumentRag.Services;
using SmeAssistant.Modules.IdentityTenancy.Authorization;

namespace SmeAssistant.Api.Endpoints;

public static class DocumentEndpoints
{
    public static IEndpointRouteBuilder MapDocumentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/documents")
            .RequireAuthorization(PolicyNames.WorkspaceMember);

        group.MapPost("/", async (
            HttpRequest request,
            IDocumentService documentService,
            CancellationToken ct) =>
        {
            var (upload, errorResult) = await TryReadUploadFormAsync(request, ct).ConfigureAwait(false);
            if (errorResult is not null || upload is null)
            {
                return errorResult!;
            }

            await using var stream = upload.File.OpenReadStream();
            var result = await documentService.UploadAsync(
                stream,
                upload.File.FileName,
                upload.File.ContentType,
                upload.File.Length,
                upload.Title,
                upload.DocType,
                upload.AccessLevel,
                upload.ForceVisionOcr,
                ct).ConfigureAwait(false);

            return result.ToCreatedOrProblem(dto => $"/api/v1/documents/{dto.Id}");
        }).DisableAntiforgery()
          .RequireRateLimiting(RateLimitingPolicies.DocumentUploadLimit);

        group.MapPost("/{versionGroupId:guid}/versions", async (
            Guid versionGroupId,
            HttpRequest request,
            IDocumentService documentService,
            CancellationToken ct) =>
        {
            var (upload, errorResult) = await TryReadUploadFormAsync(request, ct).ConfigureAwait(false);
            if (errorResult is not null || upload is null)
            {
                return errorResult!;
            }

            await using var stream = upload.File.OpenReadStream();
            var result = await documentService.UploadNewVersionAsync(
                versionGroupId,
                stream,
                upload.File.FileName,
                upload.File.ContentType,
                upload.File.Length,
                upload.Title,
                upload.DocType,
                upload.AccessLevel,
                upload.ForceVisionOcr,
                ct).ConfigureAwait(false);

            return result.ToCreatedOrProblem(dto => $"/api/v1/documents/{dto.Id}");
        }).DisableAntiforgery()
          .RequireRateLimiting(RateLimitingPolicies.DocumentUploadLimit);

        group.MapGet("/", async (
            string? docType,
            string? status,
            bool? includeAllVersions,
            IDocumentService documentService,
            CancellationToken ct) =>
            (await documentService.ListDocumentsAsync(
                docType,
                status,
                includeAllVersions ?? false,
                ct).ConfigureAwait(false)).ToOkOrProblem());

        group.MapGet("/{id:guid}", async (Guid id, IDocumentService documentService, CancellationToken ct) =>
            (await documentService.GetDocumentAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem());

        group.MapGet("/{id:guid}/download", async (Guid id, IDocumentService documentService, CancellationToken ct) =>
        {
            var result = await documentService.OpenDownloadStreamAsync(id, ct).ConfigureAwait(false);
            if (result.IsFailure || result.Value is null)
            {
                return result.ToHttpProblem();
            }

            return Results.Stream(
                result.Value.Content,
                contentType: result.Value.MimeType,
                fileDownloadName: result.Value.FileName);
        });

        group.MapPatch("/{id:guid}/access-level", async (
            Guid id,
            UpdateAccessLevelRequest request,
            IDocumentService documentService,
            CancellationToken ct) =>
            (await documentService.UpdateAccessLevelAsync(id, request.AccessLevel, ct).ConfigureAwait(false))
                .ToOkOrProblem())
            .RequireAuthorization(PolicyNames.OwnerOnly);

        group.MapDelete("/{id:guid}", async (Guid id, IDocumentService documentService, CancellationToken ct) =>
            (await documentService.SoftDeleteAsync(id, ct).ConfigureAwait(false)).ToNoContentOrProblem());

        group.MapPost("/search", async (
            RagSearchRequest request,
            IHybridRagSearchService searchService,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Query))
            {
                return Results.Json(
                    new { code = "INVALID_SEARCH_QUERY", message = "Search query is required." },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var hits = await searchService.SearchAsync(
                request.Query,
                request.TopK,
                request.MinScore,
                ct).ConfigureAwait(false);

            return Results.Ok(hits);
        });

        group.MapGet("/{id:guid}/contract-suggestion", async (
            Guid id,
            IContractMetadataExtractor contractExtractor,
            CancellationToken ct) =>
            (await contractExtractor.ExtractSuggestionAsync(id, ct).ConfigureAwait(false)).ToOkOrProblem())
            .RequireAuthorization(PolicyNames.FinanceAccess);

        return app;
    }

    private sealed record MultipartUploadFields(
        IFormFile File,
        string? Title,
        string? DocType,
        string? AccessLevel,
        bool ForceVisionOcr);

    private static async Task<(MultipartUploadFields? Fields, IResult? Error)> TryReadUploadFormAsync(
        HttpRequest request,
        CancellationToken ct)
    {
        if (!request.HasFormContentType)
        {
            return (null, Results.Json(
                new { code = "INVALID_DOCUMENT_REQUEST", message = "Multipart form data is required." },
                statusCode: StatusCodes.Status400BadRequest));
        }

        var form = await request.ReadFormAsync(ct).ConfigureAwait(false);
        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
        if (file is null)
        {
            return (null, Results.Json(
                new { code = "EMPTY_DOCUMENT_FILE", message = "Document file is required." },
                statusCode: StatusCodes.Status400BadRequest));
        }

        var title = form["title"].ToString();
        var docType = form["docType"].ToString();
        var accessLevel = form["accessLevel"].ToString();
        var forceVisionOcr = bool.TryParse(form["forceVisionOcr"].ToString(), out var parsed) && parsed;

        return (new MultipartUploadFields(
            file,
            string.IsNullOrWhiteSpace(title) ? null : title,
            string.IsNullOrWhiteSpace(docType) ? null : docType,
            string.IsNullOrWhiteSpace(accessLevel) ? null : accessLevel,
            forceVisionOcr), null);
    }
}
