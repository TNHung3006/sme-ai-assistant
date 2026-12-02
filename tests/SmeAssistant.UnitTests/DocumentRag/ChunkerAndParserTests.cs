using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Extensions.Configuration;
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

    [Fact]
    public async Task VisionModelPageExtractor_AttachesBase64PdfPayloadInMultimodalRequest()
    {
        var pdfBytes = Encoding.UTF8.GetBytes("%PDF-1.4\nFAKE_SCAN_BYTES_12345");
        var expectedBase64 = Convert.ToBase64String(pdfBytes);

        var handler = new StubVisionHttpMessageHandler("""
            {
              "choices": [
                {
                  "message": {
                    "content": "Noi dung OCR trich xuat tu multimodal API."
                  }
                }
              ]
            }
            """);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ai:VisionEndpoint"] = "https://vision.example.local/v1/chat/completions",
                ["Ai:VisionApiKey"] = "test-vision-key",
                ["Ai:VisionModel"] = "gpt-4o-mini"
            })
            .Build();

        var extractor = new VisionModelPageExtractor(new StubHttpClientFactory(handler), config);
        var text = await extractor.ExtractPageTextAsync(pdfBytes, pageNumber: 2, Guid.NewGuid(), CancellationToken.None);

        Assert.Equal("Noi dung OCR trich xuat tu multimodal API.", text);
        Assert.NotNull(handler.CapturedBody);
        Assert.Contains(expectedBase64, handler.CapturedBody, StringComparison.Ordinal);
        Assert.Contains("data:application/pdf;base64,", handler.CapturedBody, StringComparison.Ordinal);

        using var reqJson = JsonDocument.Parse(handler.CapturedBody!);
        var contentParts = reqJson.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, contentParts.ValueKind);
        Assert.True(contentParts.GetArrayLength() >= 2);
    }

    [Fact]
    public void Chunker_SmallSectionFollowedByMultiChunkSection_Preserves100TokenOverlap()
    {
        var smallIntro = string.Join(" ", Enumerable.Range(1, 100).Select(i => $"gioithieu{i}"));

        // Multi-paragraph section (~1950 tokens across 7 paragraphs of ~280 tokens each)
        // Forces 3+ flushes inside Section 2 via normal block accumulation (not oversized single block)
        var paragraphs = Enumerable.Range(0, 7)
            .Select(p => string.Join(" ", Enumerable.Range(1, 280).Select(i => $"sec2p{p}t{i}")))
            .ToList();
        var section2Content = "# 2. Quy dinh chi tiet\n\n" + string.Join("\n\n", paragraphs);

        var parsed = new ParsedDocument(
            PageCount: 2,
            Sections:
            [
                new ParsedSection(1, "1. Gioi thieu", $"# 1. Gioi thieu\n\n{smallIntro}"),
                new ParsedSection(2, "2. Quy dinh chi tiet", section2Content)
            ]);

        IStructureAwareChunker chunker = new StructureAwareChunker();
        var chunks = chunker.Chunk(parsed, minTokens: 500, maxTokens: 800, overlapTokens: 100);

        var section2Chunks = chunks.Where(c => c.SectionTitle == "2. Quy dinh chi tiet").ToList();
        Assert.True(section2Chunks.Count >= 3, $"Expected at least 3 chunks in section 2, got {section2Chunks.Count}");

        // Verify 100-token overlap between chunk 2 and chunk 3 of section 2 (indices 1 and 2)
        var secondTokens = section2Chunks[1].Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var thirdTokens = section2Chunks[2].Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var tail = secondTokens.TakeLast(100).ToHashSet(StringComparer.Ordinal);
        var overlapCount = thirdTokens.Take(110).Count(t => tail.Contains(t));
        Assert.Equal(100, overlapCount);
    }

    [Fact]
    public async Task CompositeParser_LowTextDensityPdfPage_RecordsVisionQuotaUsage()
    {
        using var pdfStream = BuildTwoPagePdfStream(
            page1Text: "Day la trang hop dong co du noi dung van ban tren bon muoi ky tu khong tinh khoang trang.",
            page2Text: "Scan");

        var quotaSpy = new AlwaysAllowedQuotaService();
        var spyVision = new SpyVisionPageExtractor("Noi dung OCR tu hinh anh trang 2 voi muoi token du lieu.");
        var parser = CreateParser(spyVision, quotaSpy);

        await parser.ParseAsync(pdfStream, DocumentUploadLimits.PdfMimeType, forceVisionOcr: false, CancellationToken.None);

        var usage = Assert.Single(quotaSpy.RecordedUsages);
        Assert.Equal("DocumentVisionOcr", usage.OperationType);
        Assert.True(usage.PromptTokens > 0);
        Assert.True(usage.CompletionTokens > 0);
    }

    [Fact]
    public async Task VisionModelPageExtractor_WhenUnconfigured_ReportsNotConfiguredAndReturnsEmpty()
    {
        var handler = new StubVisionHttpMessageHandler("{}");
        var emptyConfig = new ConfigurationBuilder().Build();
        var extractor = new VisionModelPageExtractor(new StubHttpClientFactory(handler), emptyConfig);

        Assert.False(extractor.IsConfigured);
        var text = await extractor.ExtractPageTextAsync("%PDF-1.4\nSCAN"u8.ToArray(), 1, Guid.NewGuid(), CancellationToken.None);
        Assert.Equal(string.Empty, text);
        Assert.Null(handler.CapturedBody);
    }

    [Fact]
    public async Task CompositeParser_WhenVisionUnconfigured_DoesNotRecordQuotaOrIndexPlaceholderText()
    {
        using var pdfStream = BuildTwoPagePdfStream(
            page1Text: "Day la trang hop dong co du noi dung van ban tren bon muoi ky tu khong tinh khoang trang.",
            page2Text: "Scan");

        var quotaSpy = new AlwaysAllowedQuotaService();
        var unconfiguredExtractor = new VisionModelPageExtractor(
            new StubHttpClientFactory(new StubVisionHttpMessageHandler("{}")),
            new ConfigurationBuilder().Build());
        var parser = CreateParser(unconfiguredExtractor, quotaSpy);

        var parsed = await parser.ParseAsync(pdfStream, DocumentUploadLimits.PdfMimeType, forceVisionOcr: true, CancellationToken.None);

        Assert.Empty(quotaSpy.RecordedUsages);
        Assert.DoesNotContain(parsed.Sections, s => s.Content.Contains("Vision LLM endpoint not configured", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(parsed.Sections, s => s.UsedVisionOcr);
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
        public List<AiUsageRecord> RecordedUsages { get; } = [];

        public Task<QuotaCheckResult> CheckAvailableAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new QuotaCheckResult(true, 1_000_000, 0, 0.0));

        public Task RecordUsageAsync(AiUsageRecord record, CancellationToken ct = default)
        {
            RecordedUsages.Add(record);
            return Task.CompletedTask;
        }

        public Task ResumePausedDocumentsAsync(Guid tenantId, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public StubHttpClientFactory(HttpMessageHandler handler)
        {
            _handler = handler;
        }

        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private sealed class StubVisionHttpMessageHandler : HttpMessageHandler
    {
        private readonly string _responseJson;
        public string? CapturedBody { get; private set; }

        public StubVisionHttpMessageHandler(string responseJson)
        {
            _responseJson = responseJson;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CapturedBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responseJson, Encoding.UTF8, "application/json")
            };
        }
    }
}
