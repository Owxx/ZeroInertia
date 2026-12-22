using System.Globalization;
using System.Text;

namespace SystemOptimizer.Components;

/// <summary>
/// Search matching that gives the same result under every Windows language. Turkish casing maps I to a dotless
/// letter and i to a dotted one, so plain lower-casing would hide matches there.
/// </summary>
internal static class SearchText
{
    public static string Fold(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var folded = new StringBuilder(text.Length);
        foreach (char c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            folded.Append(c == '\u0131' ? 'i' : char.ToLowerInvariant(c));
        }
        return folded.ToString();
    }

    /// <summary>True when the text contains the query. An empty query matches everything.</summary>
    public static bool Matches(string? text, string? query)
        => Fold(text).Contains(Fold(query?.Trim()), StringComparison.Ordinal);
}