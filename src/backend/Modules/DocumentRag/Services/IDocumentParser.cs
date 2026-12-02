using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using SmeAssistant.Modules.DocumentRag.Contracts;
using SmeAssistant.Modules.DocumentRag.Domain;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace SmeAssistant.Modules.DocumentRag.Services;

public interface IDocumentParser
{
    Task<ParsedDocument> ParseAsync(Stream content, string mimeType, bool forceVisionOcr, CancellationToken ct = default);
}

public sealed class CompositeDocumentParser : IDocumentParser
{
    private const int LowTextDensityThreshold = 40;
    private const string CorruptOrEncryptedMessage = "Tài liệu bị mã hóa/đặt mật khẩu hoặc bị hỏng định dạng, không thể đọc nội dung.";

    private readonly IVisionPageExtractor _visionExtractor;
    private readonly IQuotaService _quotaService;
    private readonly ITenantContext _tenantContext;

    public CompositeDocumentParser(
        IVisionPageExtractor visionExtractor,
        IQuotaService quotaService,
        ITenantContext tenantContext)
    {
        _visionExtractor = visionExtractor;
        _quotaService = quotaService;
        _tenantContext = tenantContext;
    }

    public async Task<ParsedDocument> ParseAsync(
        Stream content,
        string mimeType,
        bool forceVisionOcr,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        if (string.Equals(mimeType, DocumentUploadLimits.DocxMimeType, StringComparison.OrdinalIgnoreCase))
        {
            return await ParseDocxAsync(content, ct).ConfigureAwait(false);
        }

        if (string.Equals(mimeType, DocumentUploadLimits.PdfMimeType, StringComparison.OrdinalIgnoreCase))
        {
            return await ParsePdfAsync(content, forceVisionOcr, ct).ConfigureAwait(false);
        }

        throw new NotSupportedException($"Unsupported document MIME type '{mimeType}'.");
    }

    private static async Task<ParsedDocument> ParseDocxAsync(Stream content, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        if (content.CanSeek)
        {
            content.Position = 0;
        }

        await content.CopyToAsync(buffer, ct).ConfigureAwait(false);
        buffer.Position = 0;

        try
        {
            using var doc = WordprocessingDocument.Open(buffer, false);
            var body = doc.MainDocumentPart?.Document?.Body
                ?? throw new DocumentCorruptedOrEncryptedException(CorruptOrEncryptedMessage);

            var sections = new List<ParsedSection>();
            var currentLines = new List<string>();
            string? currentHeading = null;

            foreach (var element in body.ChildElements)
            {
                ct.ThrowIfCancellationRequested();

                if (element is Paragraph paragraph)
                {
                    var text = ExtractParagraphText(paragraph);
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        continue;
                    }

                    var headingLevel = GetHeadingLevel(paragraph);
                    if (headingLevel > 0)
                    {
                        if (currentLines.Count > 0)
                        {
                            sections.Add(new ParsedSection(null, currentHeading, string.Join("\n\n", currentLines)));
                            currentLines.Clear();
                        }

                        currentHeading = text;
                        currentLines.Add($"{new string('#', Math.Min(headingLevel, 6))} {text}");
                    }
                    else
                    {
                        currentLines.Add(text);
                    }
                }
                else if (element is Table table)
                {
                    var markdownTable = ConvertTableToMarkdown(table);
                    if (!string.IsNullOrWhiteSpace(markdownTable))
                    {
                        currentLines.Add(markdownTable);
                    }
                }
            }

            if (currentLines.Count > 0)
            {
                sections.Add(new ParsedSection(null, currentHeading, string.Join("\n\n", currentLines)));
            }

            return new ParsedDocument(PageCount: 1, Sections: sections);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new DocumentCorruptedOrEncryptedException(CorruptOrEncryptedMessage, ex);
        }
    }

    private async Task<ParsedDocument> ParsePdfAsync(Stream content, bool forceVisionOcr, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        if (content.CanSeek)
        {
            content.Position = 0;
        }

        await content.CopyToAsync(buffer, ct).ConfigureAwait(false);
        var pdfBytes = buffer.ToArray();

        if (pdfBytes.Length == 0)
        {
            throw new DocumentCorruptedOrEncryptedException(CorruptOrEncryptedMessage);
        }

        try
        {
            using var pdf = PdfDocument.Open(pdfBytes);
            var sections = new List<ParsedSection>();
            string? lastHeading = null;

            foreach (var page in pdf.GetPages())
            {
                ct.ThrowIfCancellationRequested();

                var extracted = ContentOrderTextExtractor.GetText(page) ?? page.Text ?? string.Empty;
                var nonWhitespaceCount = extracted.Count(c => !char.IsWhiteSpace(c));
                var usedVision = false;

                if (forceVisionOcr || nonWhitespaceCount < LowTextDensityThreshold)
                {
                    var tenantId = _tenantContext.TenantId;
                    if (tenantId.HasValue)
                    {
                        var quota = await _quotaService.CheckAvailableAsync(tenantId.Value, ct).ConfigureAwait(false);
                        if (!quota.IsAllowed)
                        {
                            throw new QuotaExceededException(quota.BlockReason ?? "Hạn mức AI token hàng tháng đã hết.");
                        }
                    }

                    var visionText = await _visionExtractor
                        .ExtractPageTextAsync(pdfBytes, page.Number, tenantId ?? Guid.Empty, ct)
                        .ConfigureAwait(false);

                    if (tenantId.HasValue)
                    {
                        var promptTokens = Math.Max(256, pdfBytes.Length / 1024);
                        var completionTokens = string.IsNullOrWhiteSpace(visionText)
                            ? 0
                            : Math.Max(1, visionText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);
                        await _quotaService.RecordUsageAsync(new AiUsageRecord(
                            tenantId.Value,
                            _tenantContext.UserId,
                            OperationType: "DocumentVisionOcr",
                            ModelName: "vision-ocr",
                            PromptTokens: promptTokens,
                            CompletionTokens: completionTokens,
                            EmbeddingTokens: 0,
                            EstimatedCostUsd: 0m), ct).ConfigureAwait(false);
                    }

                    if (!string.IsNullOrWhiteSpace(visionText))
                    {
                        extracted = visionText.Trim();
                        usedVision = true;
                    }
                    else if (forceVisionOcr)
                    {
                        usedVision = true;
                    }
                }

                var cleaned = NormalizeWhitespace(extracted);
                if (string.IsNullOrWhiteSpace(cleaned))
                {
                    continue;
                }

                var inferredHeading = InferHeadingFromPage(cleaned) ?? lastHeading;
                lastHeading = inferredHeading;
                sections.Add(new ParsedSection(page.Number, inferredHeading, cleaned, usedVision));
            }

            return new ParsedDocument(pdf.NumberOfPages, sections);
        }
        catch (QuotaExceededException)
        {
            throw;
        }
        catch (DocumentCorruptedOrEncryptedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new DocumentCorruptedOrEncryptedException(CorruptOrEncryptedMessage, ex);
        }
    }

    private static string ExtractParagraphText(OpenXmlElement container)
    {
        var sb = new StringBuilder();
        foreach (var child in container.Descendants())
        {
            switch (child)
            {
                case Text t:
                    sb.Append(t.Text);
                    break;
                case Break:
                    sb.Append('\n');
                    break;
                case TabChar:
                    sb.Append(' ');
                    break;
            }
        }

        return sb.ToString().Trim();
    }

    private static int GetHeadingLevel(Paragraph paragraph)
    {
        var styleId = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        if (!string.IsNullOrWhiteSpace(styleId))
        {
            var normalized = styleId.Replace(" ", string.Empty, StringComparison.Ordinal).Trim();
            if (string.Equals(normalized, "Title", StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }

            if (normalized.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(normalized["Heading".Length..], out var level) &&
                level is >= 1 and <= 6)
            {
                return level;
            }
        }

        var outlineVal = paragraph.ParagraphProperties?.OutlineLevel?.Val?.Value;
        if (outlineVal is >= 0 and <= 5)
        {
            return outlineVal.Value + 1;
        }

        return 0;
    }

    private static string ConvertTableToMarkdown(Table table)
    {
        var rows = table.Elements<TableRow>()
            .Select(r => r.Elements<TableCell>()
                .Select(c => EscapeMarkdownCell(string.Join(" ", c.Elements<Paragraph>().Select(ExtractParagraphText))))
                .ToList())
            .Where(r => r.Count > 0)
            .ToList();

        if (rows.Count == 0)
        {
            return string.Empty;
        }

        var columnCount = rows.Max(r => r.Count);
        if (columnCount == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        AppendMarkdownRow(sb, rows[0], columnCount);
        sb.Append('|');
        for (var i = 0; i < columnCount; i++)
        {
            sb.Append(" --- |");
        }
        sb.AppendLine();

        for (var r = 1; r < rows.Count; r++)
        {
            AppendMarkdownRow(sb, rows[r], columnCount);
        }

        return sb.ToString().TrimEnd();
    }

    private static void AppendMarkdownRow(StringBuilder sb, IReadOnlyList<string> row, int columnCount)
    {
        sb.Append('|');
        for (var c = 0; c < columnCount; c++)
        {
            var cell = c < row.Count ? row[c] : string.Empty;
            sb.Append(' ').Append(cell).Append(" |");
        }
        sb.AppendLine();
    }

    private static string EscapeMarkdownCell(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        return raw.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Trim();
    }

    private static string NormalizeWhitespace(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .Select(l => l.TrimEnd());
        return string.Join("\n", lines).Trim();
    }

    private static string? InferHeadingFromPage(string pageText)
    {
        var firstLine = pageText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(firstLine))
        {
            return null;
        }

        if (firstLine.StartsWith('#'))
        {
            return firstLine.TrimStart('#', ' ');
        }

        return null;
    }
}
