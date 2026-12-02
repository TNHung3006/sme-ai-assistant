using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SmeAssistant.Modules.DocumentRag.Contracts;
using SmeAssistant.Modules.DocumentRag.Domain;
using SmeAssistant.Modules.DocumentRag.Persistence;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.Modules.DocumentRag.Services;

public interface IContractMetadataExtractor
{
    Task<Result<ContractMetadataSuggestion>> ExtractSuggestionAsync(
        Guid documentId,
        CancellationToken ct = default);
}

public sealed partial class ContractMetadataExtractor : IContractMetadataExtractor
{
    private readonly DocumentRagDbContext _db;
    private readonly ITenantContext _tenantContext;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;

    public ContractMetadataExtractor(
        DocumentRagDbContext db,
        ITenantContext tenantContext,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration)
    {
        _db = db;
        _tenantContext = tenantContext;
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
    }

    public async Task<Result<ContractMetadataSuggestion>> ExtractSuggestionAsync(
        Guid documentId,
        CancellationToken ct = default)
    {
        if (!_tenantContext.TenantId.HasValue || string.IsNullOrWhiteSpace(_tenantContext.WorkspaceRole))
        {
            return Result<ContractMetadataSuggestion>.Failure(
                "TENANT_CONTEXT_MISSING",
                "Workspace tenant context is required.");
        }

        var tenantId = _tenantContext.TenantId.Value;
        var role = _tenantContext.WorkspaceRole;

        var docSnapshot = await _db.ExecuteInTenantTransactionAsync(tenantId, async token =>
        {
            var doc = await _db.Documents
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == documentId && d.TenantId == tenantId && d.DeletedAt == null, token)
                .ConfigureAwait(false);

            if (doc is null)
            {
                return null;
            }

            var chunks = await _db.DocumentChunks
                .AsNoTracking()
                .Where(c => c.TenantId == tenantId && c.DocumentId == documentId)
                .OrderBy(c => c.ChunkIndex)
                .Select(c => new { c.SectionTitle, c.Content })
                .ToListAsync(token)
                .ConfigureAwait(false);

            return new
            {
                doc.Id,
                doc.Title,
                doc.AccessLevel,
                Chunks = chunks
            };
        }, ct).ConfigureAwait(false);

        if (docSnapshot is null)
        {
            return Result<ContractMetadataSuggestion>.Failure("DOCUMENT_NOT_FOUND", "Document was not found.");
        }

        if (!DocumentAccessLevels.CanRoleAccess(role, docSnapshot.AccessLevel))
        {
            return Result<ContractMetadataSuggestion>.Failure(
                "DOCUMENT_ACCESS_DENIED",
                "You do not have access to this document.");
        }

        var fullText = string.Join(
            "\n\n",
            docSnapshot.Chunks.Select(c =>
                string.IsNullOrWhiteSpace(c.SectionTitle)
                    ? c.Content
                    : $"{c.SectionTitle}\n{c.Content}"));

        var suggestion = ExtractDeterministic(docSnapshot.Id, docSnapshot.Title, fullText);
        suggestion = await TryRefineWithLlmIfConfiguredAsync(suggestion, fullText, ct).ConfigureAwait(false);

        return Result<ContractMetadataSuggestion>.Success(suggestion);
    }

    internal static ContractMetadataSuggestion ExtractDeterministic(
        Guid documentId,
        string fallbackTitle,
        string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new ContractMetadataSuggestion(documentId, null, fallbackTitle, null, null, null, null, null);
        }

        var lines = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var contractNo = ExtractContractNo(lines, text);
        var title = ExtractTitle(lines, fallbackTitle);
        var counterpartyName = ExtractCounterpartyName(lines);
        var counterpartyEmail = ExtractCounterpartyEmail(lines, text);
        var (startDate, endDate) = ExtractDates(lines, text);
        var contractValue = ExtractContractValue(lines, text);

        return new ContractMetadataSuggestion(
            documentId,
            contractNo,
            title,
            counterpartyName,
            counterpartyEmail,
            startDate,
            endDate,
            contractValue);
    }

    private static string? ExtractContractNo(string[] lines, string fullText)
    {
        foreach (var line in lines)
        {
            var normalized = VietnameseTextNormalizer.RemoveVietnameseDiacritics(line);
            var match = NormalizedContractNoLabelRegex().Match(normalized);
            if (match.Success)
            {
                return match.Groups[1].Value.Trim().TrimEnd('.', ',', ';');
            }
        }

        var fallback = StandaloneContractCodeRegex().Match(VietnameseTextNormalizer.RemoveVietnameseDiacritics(fullText));
        return fallback.Success ? fallback.Groups[1].Value.Trim() : null;
    }

    private static string? ExtractTitle(string[] lines, string fallbackTitle)
    {
        foreach (var line in lines)
        {
            var normalized = VietnameseTextNormalizer.RemoveVietnameseDiacritics(line);
            var labelMatch = NormalizedTitleLabelRegex().Match(normalized);
            if (labelMatch.Success)
            {
                var colonIdx = line.IndexOf(':');
                var extracted = colonIdx >= 0 ? line[(colonIdx + 1)..].Trim() : labelMatch.Groups[1].Value.Trim();
                if (!string.IsNullOrWhiteSpace(extracted))
                {
                    return CleanHeadingMarkdown(extracted);
                }
            }
        }

        foreach (var line in lines)
        {
            var cleaned = CleanHeadingMarkdown(line);
            var normalized = VietnameseTextNormalizer.RemoveVietnameseDiacritics(cleaned);
            if ((normalized.StartsWith("HOP DONG", StringComparison.OrdinalIgnoreCase) ||
                 normalized.StartsWith("CONTRACT", StringComparison.OrdinalIgnoreCase)) &&
                !normalized.Contains(':', StringComparison.Ordinal))
            {
                return cleaned;
            }
        }

        return string.IsNullOrWhiteSpace(fallbackTitle) ? null : fallbackTitle;
    }

    private static string? ExtractCounterpartyName(string[] lines)
    {
        string? best = null;
        var bestPriority = int.MaxValue;

        foreach (var line in lines)
        {
            var cleaned = CleanHeadingMarkdown(line);
            var normalized = VietnameseTextNormalizer.RemoveVietnameseDiacritics(cleaned);

            var priority = int.MaxValue;
            if (NormalizedCounterpartyExplicitRegex().IsMatch(normalized))
            {
                priority = 1;
            }
            else if (NormalizedPartyBRegex().IsMatch(normalized))
            {
                priority = 2;
            }
            else if (NormalizedSupplierOrCustomerPartyRegex().IsMatch(normalized))
            {
                priority = 3;
            }

            if (priority >= bestPriority)
            {
                continue;
            }

            var value = ExtractValueAfterSeparator(cleaned);
            if (!string.IsNullOrWhiteSpace(value))
            {
                best = CleanCounterpartyTrailingMetadata(value);
                bestPriority = priority;
            }
        }

        return string.IsNullOrWhiteSpace(best) ? null : best;
    }

    private static string? ExtractCounterpartyEmail(string[] lines, string fullText)
    {
        string? firstEmail = null;
        string? partyBEmail = null;
        var inPartyBSection = false;

        foreach (var line in lines)
        {
            var normalized = VietnameseTextNormalizer.RemoveVietnameseDiacritics(line);
            if (NormalizedPartyARegex().IsMatch(normalized))
            {
                inPartyBSection = false;
            }
            else if (NormalizedPartyBRegex().IsMatch(normalized) ||
                     NormalizedCounterpartyExplicitRegex().IsMatch(normalized))
            {
                inPartyBSection = true;
            }

            foreach (Match emailMatch in EmailRegex().Matches(line))
            {
                var email = emailMatch.Value.Trim();
                firstEmail ??= email;
                if (inPartyBSection)
                {
                    partyBEmail ??= email;
                }
            }
        }

        if (partyBEmail is not null)
        {
            return partyBEmail;
        }

        var allEmails = EmailRegex().Matches(fullText);
        if (allEmails.Count >= 2)
        {
            return allEmails[1].Value.Trim();
        }

        return firstEmail;
    }

    private static (DateOnly? StartDate, DateOnly? EndDate) ExtractDates(string[] lines, string fullText)
    {
        DateOnly? startDate = null;
        DateOnly? endDate = null;

        var normalizedFull = VietnameseTextNormalizer.RemoveVietnameseDiacritics(fullText);
        var rangeMatch = NormalizedDateRangeRegex().Match(normalizedFull);
        if (rangeMatch.Success)
        {
            startDate = TryParseFlexibleDate(rangeMatch.Groups[1].Value);
            endDate = TryParseFlexibleDate(rangeMatch.Groups[2].Value);
        }

        foreach (var line in lines)
        {
            var normalized = VietnameseTextNormalizer.RemoveVietnameseDiacritics(line);

            if (!startDate.HasValue && NormalizedStartDateLabelRegex().IsMatch(normalized))
            {
                startDate = ExtractFirstDateInText(normalized);
            }

            if (!endDate.HasValue && NormalizedEndDateLabelRegex().IsMatch(normalized))
            {
                endDate = ExtractFirstDateInText(normalized);
            }
        }

        return (startDate, endDate);
    }

    private static decimal? ExtractContractValue(string[] lines, string fullText)
    {
        foreach (var line in lines)
        {
            var normalized = VietnameseTextNormalizer.RemoveVietnameseDiacritics(line);
            var match = NormalizedValueLabelRegex().Match(normalized);
            if (match.Success)
            {
                var parsed = ParseVietnameseDecimal(match.Groups[1].Value, match.Groups[2].Value);
                if (parsed.HasValue)
                {
                    return parsed.Value;
                }
            }
        }

        var fullMatch = NormalizedValueLabelRegex().Match(VietnameseTextNormalizer.RemoveVietnameseDiacritics(fullText));
        if (fullMatch.Success)
        {
            return ParseVietnameseDecimal(fullMatch.Groups[1].Value, fullMatch.Groups[2].Value);
        }

        return null;
    }

    private static DateOnly? ExtractFirstDateInText(string normalizedText)
    {
        var numericMatch = NumericDateRegex().Match(normalizedText);
        if (numericMatch.Success)
        {
            return TryParseFlexibleDate(numericMatch.Value);
        }

        var vnTextDate = VietnameseWordsDateRegex().Match(normalizedText);
        if (vnTextDate.Success &&
            int.TryParse(vnTextDate.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var day) &&
            int.TryParse(vnTextDate.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var month) &&
            int.TryParse(vnTextDate.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year))
        {
            return TryCreateDate(year, month, day);
        }

        return null;
    }

    private static DateOnly? TryParseFlexibleDate(string raw)
    {
        var trimmed = raw.Trim();
        var vnWords = VietnameseWordsDateRegex().Match(trimmed);
        if (vnWords.Success &&
            int.TryParse(vnWords.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) &&
            int.TryParse(vnWords.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) &&
            int.TryParse(vnWords.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y))
        {
            return TryCreateDate(y, m, d);
        }

        var formats = new[] { "dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy", "yyyy-MM-dd" };
        return DateOnly.TryParseExact(trimmed, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;
    }

    private static DateOnly? TryCreateDate(int year, int month, int day)
    {
        try
        {
            return new DateOnly(year, month, day);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static decimal? ParseVietnameseDecimal(string rawNumber, string? unit)
    {
        var cleaned = rawNumber.Trim().Replace(" ", string.Empty, StringComparison.Ordinal);
        if (string.IsNullOrEmpty(cleaned))
        {
            return null;
        }

        decimal value;
        // Handle Vietnamese thousands separators like 450.000.000 or 1.500.000.000
        if (VietnameseDotThousandsRegex().IsMatch(cleaned))
        {
            var digits = cleaned.Replace(".", string.Empty, StringComparison.Ordinal);
            if (!decimal.TryParse(digits, NumberStyles.Number, CultureInfo.InvariantCulture, out value))
            {
                return null;
            }
        }
        else if (CommaThousandsRegex().IsMatch(cleaned))
        {
            var digits = cleaned.Replace(",", string.Empty, StringComparison.Ordinal);
            if (!decimal.TryParse(digits, NumberStyles.Number, CultureInfo.InvariantCulture, out value))
            {
                return null;
            }
        }
        else if (cleaned.Contains('.', StringComparison.Ordinal) && cleaned.Contains(',', StringComparison.Ordinal))
        {
            var lastDot = cleaned.LastIndexOf('.');
            var lastComma = cleaned.LastIndexOf(',');
            var normalized = lastComma > lastDot
                ? cleaned.Replace(".", string.Empty, StringComparison.Ordinal).Replace(',', '.')
                : cleaned.Replace(",", string.Empty, StringComparison.Ordinal);
            if (!decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out value))
            {
                return null;
            }
        }
        else if (!decimal.TryParse(cleaned.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out value))
        {
            return null;
        }

        var normalizedUnit = (unit ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizedUnit.StartsWith("trieu", StringComparison.Ordinal))
        {
            value *= 1_000_000m;
        }
        else if (normalizedUnit == "ty")
        {
            value *= 1_000_000_000m;
        }

        return value;
    }

    private async Task<ContractMetadataSuggestion> TryRefineWithLlmIfConfiguredAsync(
        ContractMetadataSuggestion baseline,
        string fullText,
        CancellationToken ct)
    {
        var endpoint = _configuration["Ai:ChatEndpoint"] ?? _configuration["Ai:LlmEndpoint"];
        var apiKey = _configuration["Ai:ChatApiKey"] ?? _configuration["Ai:LlmApiKey"];
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(fullText))
        {
            return baseline;
        }

        var needsRefinement = baseline.ContractNo is null ||
                              baseline.CounterpartyName is null ||
                              baseline.StartDate is null ||
                              baseline.EndDate is null ||
                              baseline.ContractValue is null;
        if (!needsRefinement)
        {
            return baseline;
        }

        try
        {
            var model = _configuration["Ai:ChatModel"] ?? _configuration["Ai:LlmModel"] ?? "gpt-4o-mini";
            var client = _httpClientFactory.CreateClient("DocumentRagAi");
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            var excerpt = fullText.Length > 6000 ? fullText[..6000] : fullText;
            var payload = new
            {
                model,
                temperature = 0,
                response_format = new { type = "json_object" },
                messages = new object[]
                {
                    new
                    {
                        role = "system",
                        content = "Extract contract metadata as JSON with keys: contractNo, title, counterpartyName, counterpartyEmail, startDate (YYYY-MM-DD), endDate (YYYY-MM-DD), contractValue (number)."
                    },
                    new { role = "user", content = excerpt }
                }
            };

            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return baseline;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            {
                return baseline;
            }

            var contentJson = choices[0].GetProperty("message").GetProperty("content").GetString();
            if (string.IsNullOrWhiteSpace(contentJson))
            {
                return baseline;
            }

            using var extractedDoc = JsonDocument.Parse(contentJson);
            var root = extractedDoc.RootElement;

            return baseline with
            {
                ContractNo = baseline.ContractNo ?? TryGetNonEmptyString(root, "contractNo"),
                Title = baseline.Title ?? TryGetNonEmptyString(root, "title"),
                CounterpartyName = baseline.CounterpartyName ?? TryGetNonEmptyString(root, "counterpartyName"),
                CounterpartyEmail = baseline.CounterpartyEmail ?? TryGetNonEmptyString(root, "counterpartyEmail"),
                StartDate = baseline.StartDate ?? TryGetDateOnly(root, "startDate"),
                EndDate = baseline.EndDate ?? TryGetDateOnly(root, "endDate"),
                ContractValue = baseline.ContractValue ?? TryGetDecimal(root, "contractValue")
            };
        }
        catch
        {
            return baseline;
        }
    }

    private static string? TryGetNonEmptyString(JsonElement root, string name)
        => root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? (string.IsNullOrWhiteSpace(prop.GetString()) ? null : prop.GetString()!.Trim())
            : null;

    private static DateOnly? TryGetDateOnly(JsonElement root, string name)
    {
        var raw = TryGetNonEmptyString(root, name);
        return raw is not null && DateOnly.TryParse(raw, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static decimal? TryGetDecimal(JsonElement root, string name)
        => root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var val)
            ? val
            : null;

    private static string CleanHeadingMarkdown(string text)
        => text.Trim().TrimStart('#').Trim();

    private static string? ExtractValueAfterSeparator(string line)
    {
        var colonIndex = line.IndexOf(':');
        if (colonIndex >= 0 && colonIndex < line.Length - 1)
        {
            return line[(colonIndex + 1)..].Trim();
        }

        var dashIndex = line.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIndex >= 0 && dashIndex < line.Length - 3)
        {
            return line[(dashIndex + 3)..].Trim();
        }

        return null;
    }

    private static string CleanCounterpartyTrailingMetadata(string value)
    {
        var trimmed = value.Trim();
        var stopIdx = CounterpartyTrailingStopRegex().Match(VietnameseTextNormalizer.RemoveVietnameseDiacritics(trimmed));
        if (stopIdx.Success && stopIdx.Index > 0)
        {
            trimmed = trimmed[..stopIdx.Index];
        }

        return trimmed.Trim().TrimEnd(',', ';', '-', '.');
    }

    [GeneratedRegex(@"(?:So\s*(?:hop\s*dong|HD)|Ma\s*(?:hop\s*dong|HD)|Contract\s*No\.?)\s*[:#\-]?\s*([A-Za-z0-9][A-Za-z0-9\-/_.]{2,49})", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex NormalizedContractNoLabelRegex();

    [GeneratedRegex(@"\b(HD-\d{4}-[A-Za-z0-9\-]+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex StandaloneContractCodeRegex();

    [GeneratedRegex(@"^(?:Ten\s*hop\s*dong|Tieu\s*de|Contract\s*Title|Title)\s*[:\-]\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex NormalizedTitleLabelRegex();

    [GeneratedRegex(@"^(?:Doi\s*tac|Counterparty(?:\s*Name)?|Nha\s*cung\s*cap|Khach\s*hang)\s*[:\-]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex NormalizedCounterpartyExplicitRegex();

    [GeneratedRegex(@"^Ben\s*B(?:\s*\([^)]*\))?\s*[:\-]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex NormalizedPartyBRegex();

    [GeneratedRegex(@"^Ben\s*A(?:\s*\([^)]*\))?\s*[:\-]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex NormalizedPartyARegex();

    [GeneratedRegex(@"^Ben\s*(?:cung\s*cap|ban|mua|thue|cho\s*thue)\s*[:\-]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex NormalizedSupplierOrCustomerPartyRegex();

    [GeneratedRegex(@"(?:\s*[-,;]\s*)?(?:Ma\s*so\s*thue|MST|Dia\s*chi|Email|Dai\s*dien)\s*[:\-]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex CounterpartyTrailingStopRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.Compiled)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?:tu\s*ngay|hieu\s*luc\s*tu|from)\s*[:\-]?\s*((?:\d{1,2}[/-]\d{1,2}[/-]\d{4})|(?:\d{4}-\d{2}-\d{2})|(?:ngay\s*\d{1,2}\s*thang\s*\d{1,2}\s*nam\s*\d{4}))\s*(?:den(?:\s*ngay)?|to|-)\s*((?:\d{1,2}[/-]\d{1,2}[/-]\d{4})|(?:\d{4}-\d{2}-\d{2})|(?:ngay\s*\d{1,2}\s*thang\s*\d{1,2}\s*nam\s*\d{4}))", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex NormalizedDateRangeRegex();

    [GeneratedRegex(@"(?:Ngay\s*bat\s*dau|Ngay\s*hieu\s*luc|Ngay\s*ky|Start\s*Date)\s*[:\-]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex NormalizedStartDateLabelRegex();

    [GeneratedRegex(@"(?:Ngay\s*ket\s*thuc|Ngay\s*het\s*han|Het\s*han|End\s*Date|Expiry\s*Date)\s*[:\-]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex NormalizedEndDateLabelRegex();

    [GeneratedRegex(@"(?:\d{1,2}[/-]\d{1,2}[/-]\d{4}|\d{4}-\d{2}-\d{2})", RegexOptions.Compiled)]
    private static partial Regex NumericDateRegex();

    [GeneratedRegex(@"ngay\s*(\d{1,2})\s*thang\s*(\d{1,2})\s*nam\s*(\d{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex VietnameseWordsDateRegex();

    [GeneratedRegex(@"(?:Gia\s*tri\s*(?:hop\s*dong|HD)|Tong\s*gia\s*tri|Contract\s*Value|Total\s*Value)\s*[:\-]?\s*([0-9][0-9.,\s]*)(?:\s*(trieu|ty|VND|dong|USD))?", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex NormalizedValueLabelRegex();

    [GeneratedRegex(@"^\d{1,3}(?:\.\d{3})+$", RegexOptions.Compiled)]
    private static partial Regex VietnameseDotThousandsRegex();

    [GeneratedRegex(@"^\d{1,3}(?:,\d{3})+$", RegexOptions.Compiled)]
    private static partial Regex CommaThousandsRegex();
}
