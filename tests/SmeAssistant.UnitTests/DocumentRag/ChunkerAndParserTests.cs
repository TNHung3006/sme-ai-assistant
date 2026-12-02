using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using SmeAssistant.Modules.DocumentRag.Contracts;
using SmeAssistant.Modules.DocumentRag.Domain;
using SmeAssistant.Modules.DocumentRag.Services;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Tenancy;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace SmeAssistant.UnitTests.DocumentRag;

public sealed class ChunkerAndParserTests
{
    [Fact]
    public void Chunker_RespectsHeadingsAndTokenBounds500To800With100Overlap()
    {
        var section1Body = string.Join(" ", Enumerable.Range(1, 1300).Select(i => $"dieukhoan{i}"));
        var section2Table = string.Join("\n",
            "| STT | Hang muc | Don gia |",
            "| --- | --- | --- |",
            "| 1 | Dich vu bao tri | 15000000 |",
            "| 2 | Ho tro ky thuat | 8500000 |");
        var section2Body = section2Table + "\n\n" + string.Join(" ", Enumerable.Range(1, 650).Select(i => $"phuluc{i}"));

        var parsed = new ParsedDocument(
            PageCount: 3,
            Sections:
            [
                new ParsedSection(1, "1. Dieu khoan chung", $"# 1. Dieu khoan chung\n\n{section1Body}"),
                new ParsedSection(2, "2. Bang gia va thanh toan", $"# 2. Bang gia va thanh toan\n\n{section2Body}")
            ]);

        IStructureAwareChunker chunker = new StructureAwareChunker();
        var chunks = chunker.Chunk(parsed, minTokens: 500, maxTokens: 800, overlapTokens: 100);

        Assert.True(chunks.Count >= 3, $"Expected at least 3 chunks, got {chunks.Count}");

        for (var i = 0; i < chunks.Count; i++)
        {
            Assert.Equal(i, chunks[i].ChunkIndex);
            Assert.False(string.IsNullOrWhiteSpace(chunks[i].Content));
            Assert.True(chunks[i].TokenCount <= 800, $"Chunk {i} exceeded 800 tokens: {chunks[i].TokenCount}");
            if (i < chunks.Count - 1)
            {
                Assert.InRange(chunks[i].TokenCount, 500, 800);
            }
        }

        // Verify consecutive chunks within section 1 share ~100-token overlap
        var section1Chunks = chunks.Where(c => c.SectionTitle == "1. Dieu khoan chung").ToList();
        Assert.True(section1Chunks.Count >= 2);
        var firstWords = section1Chunks[0].Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var secondWords = section1Chunks[1].Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var tailTokens = firstWords.TakeLast(80).ToHashSet(StringComparer.Ordinal);
        var overlapMatches = secondWords.Take(130).Count(w => tailTokens.Contains(w));
        Assert.True(overlapMatches >= 50, $"Expected significant overlap between consecutive chunks, found {overlapMatches} shared tokens.");

        // Verify table was not split mid-row
        var tableChunk = Assert.Single(chunks, c => c.Content.Contains("| STT | Hang muc | Don gia |", StringComparison.Ordinal));
        Assert.Contains("| 2 | Ho tro ky thuat | 8500000 |", tableChunk.Content, StringComparison.Ordinal);
        Assert.Equal("2. Bang gia va thanh toan", tableChunk.SectionTitle);
        Assert.Equal(2, tableChunk.PageNumber);
    }

    [Fact]
    public async Task CompositeParser_ExtractsDocxHeadingsAndTablesAsMarkdown()
    {
        using var stream = BuildSampleDocxStream();
        var parser = CreateParser(new NoOpVisionPageExtractor(), new AlwaysAllowedQuotaService());

        var parsed = await parser.ParseAsync(
            stream,
            DocumentUploadLimits.DocxMimeType,
            forceVisionOcr: false,
            CancellationToken.None);

        Assert.True(parsed.Sections.Count >= 2);
        var fullMarkdown = string.Join("\n\n", parsed.Sections.Select(s => s.Content));

        Assert.Contains("# Hop dong cung cap dich vu", fullMarkdown, StringComparison.Ordinal);
        Assert.Contains("## Bang gia chi tiet", fullMarkdown, StringComparison.Ordinal);
        Assert.Contains("| Ma SP | Ten san pham | Don gia |", fullMarkdown, StringComparison.Ordinal);
        Assert.Contains("| --- | --- | --- |", fullMarkdown, StringComparison.Ordinal);
        Assert.Contains("| SP01 | May in nhiet | 2500000 |", fullMarkdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompositeParser_LowTextDensityPdfPage_FallsBackToVisionExtractor()
    {
        using var pdfStream = BuildTwoPagePdfStream(
            page1Text: "Day la trang hop dong co du noi dung van ban tren bon muoi ky tu khong tinh khoang trang.",
            page2Text: "Scan"); // < 40 non-whitespace chars -> triggers Vision fallback

        var spyVision = new SpyVisionPageExtractor("Noi dung OCR tu hinh anh trang 2: Dieu khoan bao mat va thanh toan.");
        var parser = CreateParser(spyVision, new AlwaysAllowedQuotaService());

        var parsed = await parser.ParseAsync(
            pdfStream,
            DocumentUploadLimits.PdfMimeType,
            forceVisionOcr: false,
            CancellationToken.None);

        Assert.Equal(2, parsed.PageCount);
        Assert.Equal(2, parsed.Sections.Count);

        Assert.Equal(1, parsed.Sections[0].PageNumber);
        Assert.False(parsed.Sections[0].UsedVisionOcr);
        Assert.Contains("Day la trang hop dong", parsed.Sections[0].Content, StringComparison.Ordinal);

        Assert.Equal(2, parsed.Sections[1].PageNumber);
        Assert.True(parsed.Sections[1].UsedVisionOcr);
        Assert.Contains("Noi dung OCR tu hinh anh trang 2", parsed.Sections[1].Content, StringComparison.Ordinal);
        Assert.Equal([2], spyVision.CalledPages);
    }

    private static CompositeDocumentParser CreateParser(IVisionPageExtractor visionExtractor, IQuotaService quotaService)
    {
        var tenantContext = new MutableTenantContext();
        tenantContext.SetContext(Guid.NewGuid(), Guid.NewGuid(), WorkspaceRoles.Owner);
        return new CompositeDocumentParser(visionExtractor, quotaService, tenantContext);
    }

    private static MemoryStream BuildSampleDocxStream()
    {
        var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
        {
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(new Body());
            var body = mainPart.Document.Body!;

            body.AppendChild(CreateStyledParagraph("Hop dong cung cap dich vu", "Heading1"));
            body.AppendChild(CreateStyledParagraph("Ben A va Ben B thong nhat cac dieu khoan duoi day.", null));
            body.AppendChild(CreateStyledParagraph("Bang gia chi tiet", "Heading2"));

            var table = new Table(
                CreateTableRow("Ma SP", "Ten san pham", "Don gia"),
                CreateTableRow("SP01", "May in nhiet", "2500000"),
                CreateTableRow("SP02", "Giay in hoa don", "120000"));
            body.AppendChild(table);

            mainPart.Document.Save();
        }

        ms.Position = 0;
        return ms;
    }

    private static Paragraph CreateStyledParagraph(string text, string? styleId)
    {
        var p = new Paragraph();
        if (!string.IsNullOrEmpty(styleId))
        {
            p.ParagraphProperties = new ParagraphProperties(new ParagraphStyleId { Val = styleId });
        }

        p.AppendChild(new Run(new Text(text)));
        return p;
    }

    private static TableRow CreateTableRow(params string[] cells)
    {
        var row = new TableRow();
        foreach (var cellText in cells)
        {
            row.AppendChild(new TableCell(new Paragraph(new Run(new Text(cellText)))));
        }

        return row;
    }

    private static MemoryStream BuildTwoPagePdfStream(string page1Text, string page2Text)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);

        var page1 = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        page1.AddText(page1Text, 12, new UglyToad.PdfPig.Core.PdfPoint(40, 750), font);

        var page2 = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        page2.AddText(page2Text, 12, new UglyToad.PdfPig.Core.PdfPoint(40, 750), font);

        var bytes = builder.Build();
        return new MemoryStream(bytes);
    }

    private sealed class SpyVisionPageExtractor : IVisionPageExtractor
    {
        private readonly string _resultText;
        public List<int> CalledPages { get; } = [];

        public SpyVisionPageExtractor(string resultText)
        {
            _resultText = resultText;
        }

        public Task<string> ExtractPageTextAsync(byte[] pdfBytes, int pageNumber, Guid tenantId, CancellationToken ct = default)
        {
            CalledPages.Add(pageNumber);
            return Task.FromResult(_resultText);
        }
    }

    private sealed class NoOpVisionPageExtractor : IVisionPageExtractor
    {
        public Task<string> ExtractPageTextAsync(byte[] pdfBytes, int pageNumber, Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(string.Empty);
    }

    private sealed class AlwaysAllowedQuotaService : IQuotaService
    {
        public Task<QuotaCheckResult> CheckAvailableAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new QuotaCheckResult(true, 1_000_000, 0, 0.0));

        public Task RecordUsageAsync(AiUsageRecord record, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task ResumePausedDocumentsAsync(Guid tenantId, CancellationToken ct = default)
            => Task.CompletedTask;
    }
}
