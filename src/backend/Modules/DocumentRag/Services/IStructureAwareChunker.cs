using System.Text;
using System.Text.RegularExpressions;
using SmeAssistant.Modules.DocumentRag.Contracts;

namespace SmeAssistant.Modules.DocumentRag.Services;

public interface IStructureAwareChunker
{
    IReadOnlyList<TextChunk> Chunk(
        ParsedDocument doc,
        int minTokens = 500,
        int maxTokens = 800,
        int overlapTokens = 100);
}

public sealed partial class StructureAwareChunker : IStructureAwareChunker
{
    [GeneratedRegex(@"\S+", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();

    public IReadOnlyList<TextChunk> Chunk(
        ParsedDocument doc,
        int minTokens = 500,
        int maxTokens = 800,
        int overlapTokens = 100)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (minTokens <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minTokens));
        }

        if (maxTokens < minTokens)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTokens));
        }

        if (overlapTokens < 0 || overlapTokens >= minTokens)
        {
            throw new ArgumentOutOfRangeException(nameof(overlapTokens));
        }

        var chunks = new List<TextChunk>();
        var currentBlocks = new List<string>();
        var currentTokens = 0;
        int? currentPage = null;
        string? currentSectionTitle = null;

        void FlushCurrent(bool clearAfter = true)
        {
            if (currentBlocks.Count == 0)
            {
                return;
            }

            var content = string.Join("\n\n", currentBlocks).Trim();
            if (!string.IsNullOrEmpty(content))
            {
                var tokenCount = CountTokens(content);
                chunks.Add(new TextChunk(chunks.Count, currentPage, currentSectionTitle, content, tokenCount));
            }

            if (clearAfter)
            {
                currentBlocks.Clear();
                currentTokens = 0;
            }
        }

        foreach (var section in doc.Sections)
        {
            if (string.IsNullOrWhiteSpace(section.Content))
            {
                continue;
            }

            // If heading/section changes and current buffer is already >= minTokens, emit chunk cleanly at section boundary.
            var sectionChanged = !string.Equals(currentSectionTitle, section.SectionTitle, StringComparison.Ordinal);
            if (sectionChanged && currentTokens >= minTokens)
            {
                FlushCurrent();
                currentPage = section.PageNumber;
                currentSectionTitle = section.SectionTitle;
            }
            else if (currentBlocks.Count == 0)
            {
                currentPage = section.PageNumber;
                currentSectionTitle = section.SectionTitle;
            }

            var blocks = SplitIntoStructuralBlocks(section.Content);
            foreach (var block in blocks)
            {
                var blockTokens = CountTokens(block);
                if (blockTokens == 0)
                {
                    continue;
                }

                // Oversized single block (e.g. long narrative paragraph): split with balanced chunks & overlap
                if (blockTokens > maxTokens)
                {
                    if (currentBlocks.Count > 0)
                    {
                        var prefix = string.Join("\n\n", currentBlocks);
                        currentBlocks.Clear();
                        currentTokens = 0;
                        EmitSplitBlock($"{prefix}\n\n{block}", section.PageNumber ?? currentPage, section.SectionTitle ?? currentSectionTitle, minTokens, maxTokens, overlapTokens, chunks);
                    }
                    else
                    {
                        EmitSplitBlock(block, section.PageNumber ?? currentPage, section.SectionTitle ?? currentSectionTitle, minTokens, maxTokens, overlapTokens, chunks);
                    }

                    currentPage = section.PageNumber;
                    currentSectionTitle = section.SectionTitle;
                    continue;
                }

                if (currentTokens > 0 && currentTokens + blockTokens > maxTokens)
                {
                    var previousTailOverlap = sectionChanged
                        ? string.Empty
                        : ExtractTailTokens(string.Join("\n\n", currentBlocks), overlapTokens);

                    FlushCurrent();
                    sectionChanged = false;
                    currentPage = section.PageNumber;
                    currentSectionTitle = section.SectionTitle;

                    if (!string.IsNullOrWhiteSpace(previousTailOverlap) &&
                        CountTokens(previousTailOverlap) + blockTokens <= maxTokens)
                    {
                        currentBlocks.Add(previousTailOverlap);
                        currentTokens += CountTokens(previousTailOverlap);
                    }
                }

                currentPage ??= section.PageNumber;
                currentSectionTitle ??= section.SectionTitle;
                currentBlocks.Add(block);
                currentTokens += blockTokens;
            }

            // After finishing a section whose combined content exceeded maxTokens or is >= minTokens and next section differs:
            // let the next section check `sectionChanged && currentTokens >= minTokens`.
        }

        FlushCurrent();
        return chunks;
    }

    private static void EmitSplitBlock(
        string text,
        int? pageNumber,
        string? sectionTitle,
        int minTokens,
        int maxTokens,
        int overlapTokens,
        List<TextChunk> chunks)
    {
        var tokens = Tokenize(text);
        if (tokens.Count == 0)
        {
            return;
        }

        if (tokens.Count <= maxTokens)
        {
            chunks.Add(new TextChunk(chunks.Count, pageNumber, sectionTitle, string.Join(" ", tokens), tokens.Count));
            return;
        }

        // Compute balanced chunk size in [minTokens, maxTokens] so non-final and final chunks fit cleanly.
        var stepMax = Math.Max(1, maxTokens - overlapTokens);
        var estimatedCount = Math.Max(2, (int)Math.Ceiling((tokens.Count - overlapTokens) / (double)stepMax));
        var targetSize = Math.Clamp(
            (int)Math.Ceiling((tokens.Count + (estimatedCount - 1) * overlapTokens) / (double)estimatedCount),
            minTokens,
            maxTokens);

        var start = 0;
        while (start < tokens.Count)
        {
            var remaining = tokens.Count - start;
            var take = Math.Min(targetSize, remaining);
            if (remaining - take > 0 && remaining - take < minTokens - overlapTokens && take < maxTokens)
            {
                // Avoid leaving a tiny sliver if pulling slightly up to maxTokens absorbs it cleanly
                if (remaining <= maxTokens)
                {
                    take = remaining;
                }
            }

            var slice = tokens.Skip(start).Take(take).ToList();
            chunks.Add(new TextChunk(chunks.Count, pageNumber, sectionTitle, string.Join(" ", slice), slice.Count));

            if (start + take >= tokens.Count)
            {
                break;
            }

            start += Math.Max(1, take - overlapTokens);
        }
    }

    private static List<string> SplitIntoStructuralBlocks(string content)
    {
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var blocks = new List<string>();
        var paragraphBuffer = new List<string>();
        var tableBuffer = new List<string>();

        void FlushParagraph()
        {
            if (paragraphBuffer.Count > 0)
            {
                blocks.Add(string.Join("\n", paragraphBuffer).Trim());
                paragraphBuffer.Clear();
            }
        }

        void FlushTable()
        {
            if (tableBuffer.Count > 0)
            {
                blocks.Add(string.Join("\n", tableBuffer).Trim());
                tableBuffer.Clear();
            }
        }

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();
            var trimmed = line.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                FlushParagraph();
                FlushTable();
                continue;
            }

            if (trimmed.StartsWith('|'))
            {
                FlushParagraph();
                tableBuffer.Add(trimmed);
                continue;
            }

            FlushTable();

            if (trimmed.StartsWith('#'))
            {
                FlushParagraph();
                blocks.Add(trimmed);
                continue;
            }

            paragraphBuffer.Add(trimmed);
        }

        FlushParagraph();
        FlushTable();

        return blocks;
    }

    private static int CountTokens(string text)
        => TokenRegex().Count(text);

    private static List<string> Tokenize(string text)
    {
        var matches = TokenRegex().Matches(text);
        var list = new List<string>(matches.Count);
        foreach (Match match in matches)
        {
            list.Add(match.Value);
        }

        return list;
    }

    private static string ExtractTailTokens(string text, int overlapTokens)
    {
        if (overlapTokens <= 0 || string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var tokens = Tokenize(text);
        if (tokens.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(" ", tokens.TakeLast(Math.Min(overlapTokens, tokens.Count)));
    }
}
