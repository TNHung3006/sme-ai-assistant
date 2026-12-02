using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SmeAssistant.Modules.DocumentRag.Services;

/// <summary>
/// Normalizes Vietnamese text by stripping combining diacritics and mapping đ/Đ to d/D
/// so accented and unaccented queries/documents match consistently.
/// </summary>
public static partial class VietnameseTextNormalizer
{
    [GeneratedRegex(@"[\p{L}\p{N}]+(?:[-_][\p{L}\p{N}]+)*", RegexOptions.Compiled)]
    private static partial Regex CompoundTokenRegex();

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.Compiled)]
    private static partial Regex AtomicTokenRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex WhitespaceRegex();

    public static string RemoveVietnameseDiacritics(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var decomposed = input.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);

        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            builder.Append(ch switch
            {
                'đ' => 'd',
                'Đ' => 'D',
                _ => ch
            });
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    public static string NormalizeForSearch(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var stripped = RemoveVietnameseDiacritics(input).ToLowerInvariant().Trim();
        return WhitespaceRegex().Replace(stripped, " ");
    }

    public static IReadOnlyList<string> TokenizeKeywords(string? input)
    {
        var normalized = NormalizeForSearch(input);
        if (string.IsNullOrEmpty(normalized))
        {
            return Array.Empty<string>();
        }

        var tokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (Match compound in CompoundTokenRegex().Matches(normalized))
        {
            if (seen.Add(compound.Value))
            {
                tokens.Add(compound.Value);
            }

            if (compound.Value.Contains('-', StringComparison.Ordinal) ||
                compound.Value.Contains('_', StringComparison.Ordinal))
            {
                foreach (Match part in AtomicTokenRegex().Matches(compound.Value))
                {
                    if (seen.Add(part.Value))
                    {
                        tokens.Add(part.Value);
                    }
                }
            }
        }

        return tokens;
    }

    public static Dictionary<string, int> BuildTermFrequencies(string? input)
    {
        var normalized = NormalizeForSearch(input);
        var frequencies = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(normalized))
        {
            return frequencies;
        }

        foreach (Match compound in CompoundTokenRegex().Matches(normalized))
        {
            frequencies[compound.Value] = frequencies.TryGetValue(compound.Value, out var count)
                ? count + 1
                : 1;

            if (compound.Value.Contains('-', StringComparison.Ordinal) ||
                compound.Value.Contains('_', StringComparison.Ordinal))
            {
                foreach (Match part in AtomicTokenRegex().Matches(compound.Value))
                {
                    frequencies[part.Value] = frequencies.TryGetValue(part.Value, out var partCount)
                        ? partCount + 1
                        : 1;
                }
            }
        }

        return frequencies;
    }
}
