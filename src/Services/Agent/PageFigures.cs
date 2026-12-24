// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/PageFigures.cs
//
// The figures a page showed that the task asks about. A model without
// screenshots is given the front window's text each turn and loses it with the
// next one, so a run opened the same ten pages again and again, 59 steps in
// all, to see numbers it had already been shown.

using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal static class PageFigures
{
    public const int PerPage = 5;
    private const int Before = 70;
    private const int After = 45;

    private static readonly Regex Word = new(@"\p{L}{4,}", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

    // Words of almost any task, which say nothing about which figure is wanted.
    private static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
    {
        "about", "above", "according", "after", "again", "alone", "also", "another", "anything", "app", "around", "article", "before", "below", "browser",
        "calculator", "called", "change", "check", "chrome", "close", "column", "come", "copy", "create", "current", "data", "desktop", "differ", "document",
        "does", "done", "dont", "down", "draw", "each", "edge", "every", "exactly", "file", "files", "find", "firefox", "five", "folder", "four", "from",
        "give", "have", "highest", "into", "keep", "largest", "latest", "leave", "list", "look", "lowest", "make", "mark", "more", "most", "name", "named",
        "never", "notepad", "number", "numbers", "only", "open", "order", "other", "page", "pages", "place", "powershell", "row", "same", "save", "search",
        "sheet", "should", "show", "sign", "site", "sort", "table", "tabs", "take", "task", "tell", "text", "than", "that", "their", "them", "then", "there",
        "these", "they", "this", "those", "three", "title", "type", "under", "using", "value", "values", "website", "what", "when", "where", "which",
        "wikipedia", "window", "with", "work", "write", "year", "your",
    };

    /// <summary>The words of a task that can name a figure, without a plural s.</summary>
    internal static List<string> Wanted(string goal) => Word.Matches(goal)
        .Select(match => match.Value.ToLowerInvariant())
        .Where(word => !Common.Contains(word))
        .Select(word => word.Length > 4 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal) ? word[..^1] : word)
        .Distinct(StringComparer.Ordinal).Take(24).ToList();

    /// <summary>
    /// For each word the task names, the first figure on the page that follows it,
    /// with the text around it. Figures are numbers of three digits or more.
    /// </summary>
    public static List<string> Find(string pageText, string goal)
    {
        var text = Spaces.Replace(pageText, " ").Trim();
        var found = new List<(int At, int End)>();
        var numbers = FactLedger.ValuePositions(text);
        if (numbers.Count == 0) return new List<string>();
        foreach (var word in Wanted(goal))
        {
            foreach (Match match in Regex.Matches(text, @"\b" + Regex.Escape(word), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                var next = numbers.FirstOrDefault(number => number.At >= match.Index + match.Length && number.At <= match.Index + match.Length + Before);
                if (next == default) continue;
                if (!found.Contains((next.At, next.At + next.Length))) found.Add((next.At, next.At + next.Length));
                break;
            }
            if (found.Count >= PerPage) break;
        }

        var passages = new List<string>();
        var shownTo = -1;
        foreach (var (at, end) in found.OrderBy(figure => figure.At))
        {
            // The one before already shows it.
            if (end <= shownTo) continue;
            var from = Math.Max(0, at - Before);
            while (from > 0 && from < at && text[from - 1] != ' ') from++;
            var to = Math.Min(text.Length, end + After);
            while (to < text.Length && to > end && text[to] != ' ') to--;
            passages.Add(text[from..to].Trim());
            shownTo = to;
        }
        return passages;
    }
}
