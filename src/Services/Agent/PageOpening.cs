// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/PageOpening.cs
//
// The sentence that says what a web page is about. A run looked for "Born" on a
// climber's page four times and was told that it is not there, so his date of birth
// went into the table as NOT FOUND. The page has no fact box: it begins "Fritz
// Luchsinger (8 March 1921 – 28 April 1983) was a Swiss mountaineer".

using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal static class PageOpening
{
    private const int BeforeName = 60;
    private const int Length = 340;
    private const int NameToVerb = 320;
    // What TEXT_READ keeps of a passage once newer long ones have come.
    private const int Longest = 420;

    // Any word may follow: "Mount Everest is Earth's highest mountain".
    private static readonly Regex Says = new(@"\b(?:is|was|are|were)\b(?=\s+[\p{L}\p{N}])", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    // "This article is about the mountain" stands above the sentence that is meant.
    private static readonly Regex AboutThePage = new(@"\b(?:articles?|pages?|section|list|this|it|there|that|which|who)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SentenceEnd = new(@"[.!?](?:\[[^\]]{1,8}\])*\s+\p{Lu}\p{Ll}", RegexOptions.Compiled);
    private static readonly Regex InBrackets = new(@"\s*\([^()]*\)", RegexOptions.Compiled);
    private static readonly Regex Word = new(@"[\p{L}\p{N}]+", RegexOptions.Compiled);

    private static readonly Regex AsksForLife = new(
        @"^(?:was\s+)?(?:born|birth|births|birthday|birth\s?date|date of birth|year of birth|died|death|deaths|date of death|year of death)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // Two years: "(2021-01)" on a mountain's page is no life.
    private static readonly Regex Life = new(@"\([^()]*\b\d{4}\b[^()]*[–—-][^()]*\b\d{4}\b[^()]*\)", RegexOptions.Compiled);

    /// <summary>The first sentence that says what the thing the page is named after is, or null when there is none.</summary>
    /// <param name="pageLabel">The window's title without the browser's own words.</param>
    public static string? Of(string text, string pageLabel)
    {
        if (Word.Matches(InBrackets.Replace(PageTimes.ShortName(pageLabel), string.Empty)).LastOrDefault()?.Value is not { Length: >= 2 } name) return null;
        var clean = PageTextReader.Clean(text);
        foreach (Match says in Says.Matches(clean))
        {
            if (AboutThePage.IsMatch(clean[Math.Max(0, says.Index - 20)..says.Index])) continue;
            var at = NameBefore(clean, name, says.Index);
            if (at < 0 || SentenceEnd.IsMatch(clean[at..says.Index])) continue;
            var start = Math.Max(0, at - BeforeName);
            return PageTextReader.Cut(clean, start, Math.Min(start + Math.Max(Length, says.Index + says.Length + 40 - start), start + Longest - 60));
        }
        return null;
    }

    /// <summary>
    /// Whether the opening gives what was looked for without using the word: the dates of
    /// birth and death that stand in brackets after a name.
    /// </summary>
    public static bool Answers(string word, string? opening) =>
        opening is not null && AsksForLife.IsMatch(word.Trim()) && Life.IsMatch(opening);

    private static int NameBefore(string text, string name, int end)
    {
        var from = Math.Max(0, end - NameToVerb);
        for (var at = end; at > from;)
        {
            at = text.LastIndexOf(name, at - 1, at - from, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return -1;
            var after = at + name.Length;
            // "The eight-thousanders are" on the page called "Eight-thousander".
            if (after < text.Length && text[after] == 's') after++;
            if ((at == 0 || !char.IsLetterOrDigit(text[at - 1])) && (after >= text.Length || !char.IsLetterOrDigit(text[after]))) return at;
        }
        return -1;
    }
}
