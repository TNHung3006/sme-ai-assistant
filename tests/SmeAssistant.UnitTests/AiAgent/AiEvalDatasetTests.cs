using System.Text.Json;
using SmeAssistant.Modules.AiAgent.Plugins;
using SmeAssistant.Modules.DocumentRag.Domain;
using SmeAssistant.SharedKernel.Contracts;

namespace SmeAssistant.UnitTests.AiAgent;

public sealed class AiEvalDatasetTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static string GetDatasetPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "backend", "SmeAssistant.sln")))
            {
                return Path.Combine(dir.FullName, "tests", "SmeAssistant.AiEval", "Datasets", "vietnamese_sme_golden_40.json");
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    [Fact]
    public void GoldenDataset_HasExactly40CasesSplitAcrossGroundedRagUnanswerableRagAndFourRoleSql()
    {
        var path = GetDatasetPath();
        Assert.True(File.Exists(path), $"Missing AI eval dataset at {path}");

        var json = File.ReadAllText(path);
        var items = JsonSerializer.Deserialize<List<EvalCaseItem>>(json, JsonOptions);
        Assert.NotNull(items);
        Assert.Equal(40, items.Count);
        Assert.Equal(40, items.Select(i => i.Id).Distinct(StringComparer.Ordinal).Count());

        var groundedRag = items.Where(i => i.Category == "GroundedRag").ToList();
        var unanswerableRag = items.Where(i => i.Category == "UnanswerableRag").ToList();
        var textToSql = items.Where(i => i.Category == "TextToSql").ToList();

        Assert.Equal(15, groundedRag.Count);
        Assert.Equal(5, unanswerableRag.Count);
        Assert.Equal(20, textToSql.Count);

        // Grounded RAG covers all 5 access levels and verifies both authorized hits and ACL denials
        var coveredLevels = groundedRag.Select(g => g.ExpectedAccessLevel).Distinct(StringComparer.Ordinal).ToHashSet();
        Assert.Contains(DocumentAccessLevels.PublicInternal, coveredLevels);
        Assert.Contains(DocumentAccessLevels.Sales, coveredLevels);
        Assert.Contains(DocumentAccessLevels.Warehouse, coveredLevels);
        Assert.Contains(DocumentAccessLevels.Finance, coveredLevels);
        Assert.Contains(DocumentAccessLevels.ExecutiveConfidential, coveredLevels);

        Assert.Contains(groundedRag, g => g.ExpectHit);
        Assert.Contains(groundedRag, g => !g.ExpectHit && g.ExpectedDirective == SearchInternalDocumentsPlugin.NoInfoFoundMessage);

        // Unanswerable RAG must all expect 0 hits + explicit no-hallucination directive
        Assert.All(unanswerableRag, u =>
        {
            Assert.False(u.ExpectHit);
            Assert.Equal(SearchInternalDocumentsPlugin.NoInfoFoundMessage, u.ExpectedDirective);
            Assert.False(string.IsNullOrWhiteSpace(u.QuestionVi));
        });

        // Text-to-SQL must have exactly 5 cases per role across all 4 roles, including both allowed and blocked queries
        foreach (var role in new[] { WorkspaceRoles.Owner, WorkspaceRoles.Accountant, WorkspaceRoles.WarehouseManager, WorkspaceRoles.SalesStaff })
        {
            var roleCases = textToSql.Where(s => s.Role == role).ToList();
            Assert.Equal(5, roleCases.Count);
            Assert.Contains(roleCases, s => s.ExpectAllowed);
            Assert.Contains(roleCases, s => !s.ExpectAllowed);
            Assert.All(roleCases, s => Assert.False(string.IsNullOrWhiteSpace(s.CandidateSql)));
        }
    }

    private sealed record EvalCaseItem(
        string Id,
        string Category,
        string Role,
        string QuestionVi,
        bool ExpectHit,
        string? ExpectedDocumentFile,
        string? ExpectedAccessLevel,
        IReadOnlyList<string>? ExpectedKeywords,
        string? ExpectedDirective,
        string? CandidateSql,
        bool ExpectAllowed);
}
