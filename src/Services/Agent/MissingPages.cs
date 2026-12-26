// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/MissingPages.cs
//
// What a run looked for and did not find. A task can name something that does not
// exist. Told so by Wikipedia on the first page, a run still searched for the same
// made-up tower nine more times. The next one was told as well, but only while
// that page was in front: with both files saved it went back to look for the tower
// and searched the same list for it until the run was ended.

using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal sealed class MissingPages
{
    // Searches for one word that found nothing anywhere before it counts as settled.
    private const int SearchesUntilSettled = 4;

    private static readonly Regex SaysNothing = new(
        @"does not have an article with this exact name|the page ""[^""\n]{1,120}"" does not exist|there were no results matching the query" +
        @"|did not match any documents|no results (?:were )?found for|we couldn['’]t find any results",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SiteName = new(@"(?: - Search results)?(?: [-–—|] [^-–—|]+)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Word = new(@"[\p{L}\p{N}]{4,}", RegexOptions.Compiled);

    private readonly List<string> _titles = new();
    private readonly Dictionary<string, List<string>> _inVain = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _found = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _titles.Count;

    /// <summary>
    /// What to tell the model while a page that found nothing is in front, or null.
    /// A page about something the task never mentions, such as a tab that was open
    /// before, says nothing about the task.
    /// </summary>
    public string? Advice(string pageText, string? windowTitle, string? goal = null)
    {
        var title = FactLedger.PageLabel(windowTitle);
        if (!SaysNothing.IsMatch(pageText))
        {
            // It is there after all, under this name: nothing to report as missing.
            if (pageText.Length >= RealPageLength && !title.Contains("search", StringComparison.OrdinalIgnoreCase))
                _titles.RemoveAll(missed => Overlap(missed, title) is var (shared, of, _) && shared * 2 > of);
            return null;
        }
        if (goal is not null && !Word.Matches(Name(title)).Any(word => goal.Contains(word.Value, StringComparison.OrdinalIgnoreCase))) return null;
        if (!_titles.Contains(title, StringComparer.OrdinalIgnoreCase)) _titles.Add(title);
        var tried = Tried(title, goal);
        return tried == 1
            ? "NOTHING_FOUND: this page says there is nothing by that exact name. Try at most one other spelling. A task can name something that does not exist."
            : $"NOTHING_FOUND: {tried} pages have said there is nothing by that name. Do not search for it again, under any spelling: " +
              "it most likely does not exist, and never make up a value for it. Remember it for not_done and go on with the next part of the task now.";
    }

    /// <summary>
    /// Records a search of the page in front, and says what to do once looking
    /// again is pointless. Null while the search is still worth something.
    /// </summary>
    public string? AfterSearch(IReadOnlyList<string> words, string? windowTitle, bool found, string? goal) =>
        AfterSearch(words, windowTitle, _ => found, goal);

    /// <param name="found">Whether this one word was found: a match for another says nothing about it.</param>
    public string? AfterSearch(IReadOnlyList<string> words, string? windowTitle, Func<string, bool> found, string? goal)
    {
        var page = FactLedger.PageLabel(windowTitle);
        string? advice = null;
        foreach (var word in words.Select(word => word.Trim()).Where(word => word.Length > 0))
        {
            if (found(word))
            {
                _inVain.Remove(word);
                _found.Add(word);
                continue;
            }
            if (!_inVain.TryGetValue(word, out var pages)) _inVain[word] = pages = new List<string>();
            pages.Add(page);
            if (IsNameIn(goal, word)) _names.Add(word);
            if (IsSettled(word))
                advice = $"SEARCHED_IN_VAIN: \"{word}\" was searched for {pages.Count} times and is on none of the pages. Take it as not there and do not look for it again. " + WhatNow;
            else if (pages.Count(searched => searched.Equals(page, StringComparison.OrdinalIgnoreCase)) >= 2)
                advice ??= $"SEARCHED_IN_VAIN: the whole of \"{page}\" was searched for \"{word}\" twice, and it is not there. Searching this page again gives the same answer. " +
                           "Use a word this page does contain, open the page that should have it, or go on with the next part of the task.";
        }
        return advice;
    }

    /// <summary>
    /// What was looked for and is not there, for the turns after the page that said
    /// so. Null when there is nothing of the kind.
    /// </summary>
    public string? Standing(string? goal = null)
    {
        var settled = _titles.Where(title => Tried(title, goal) >= 2).Select(Name).Concat(_inVain.Keys.Where(IsSettled))
            .Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var open = _titles.Where(title => Tried(title, goal) < 2).Select(Name)
            .Where(name => name.Length > 0).Except(settled, StringComparer.OrdinalIgnoreCase).ToList();
        if (settled.Count + open.Count == 0) return null;
        return "LOOKED_FOR_AND_NOT_FOUND: " +
               (settled.Count == 0 ? "" : $"{Quoted(settled)}. This is settled, so do not look again. ") +
               (open.Count == 0 ? "" : $"{Quoted(open)}. At most one other spelling is worth a try. ") +
               "Unless you have found it since under another name: " + WhatNow;
    }

    private static string Quoted(IEnumerable<string> names) => string.Join(", ", names.Select(name => $"\"{name}\""));

    private const int RealPageLength = 200;

    /// <summary>How many of the pages that found nothing were about the same thing as this one, itself included.</summary>
    private int Tried(string title, string? goal) => _titles.Count(other =>
        other.Equals(title, StringComparison.OrdinalIgnoreCase)
        || Overlap(other, title) is var (shared, first, second) && shared * 2 > Math.Min(first, second)
        || Words(other).Intersect(Words(title), StringComparer.OrdinalIgnoreCase).Any(word => IsNameOfOneThing(goal, word)));

    private static (int Shared, int First, int Second) Overlap(string first, string second)
    {
        var one = Words(first);
        var other = Words(second);
        return (one.Count(word => other.Contains(word, StringComparer.OrdinalIgnoreCase)), one.Count, other.Count);
    }

    private static List<string> Words(string title) =>
        Word.Matches(Name(title)).Select(word => word.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // "Tower" can be part of several names in a task, "Norvik" only of one.
    private static bool IsNameOfOneThing(string? goal, string word) =>
        IsNameIn(goal, word) && Regex.Matches(goal!, $@"\b{Regex.Escape(word)}\b", RegexOptions.IgnoreCase).Count == 1;

    private const string WhatNow =
        "Never make up a value for it. Go on with the rest of the task, list it in not_done when you send `done`, and say in `answer` that it was not found.";

    // Only a name the task gives can turn out not to exist. "Floor area" is missing
    // from one article and there in the next.
    // What stands on one page is no thing that does not exist. "Born", a column of the task's
    // table, was on seven climbers' pages and then called settled for the four without it.
    private bool IsSettled(string word) =>
        _names.Contains(word) && !_found.Contains(word) && _inVain.TryGetValue(word, out var pages) && pages.Count >= SearchesUntilSettled;

    /// <summary>Whether the task writes every word of this with a capital, as in "the Norvik Spire".</summary>
    private static bool IsNameIn(string? goal, string text)
    {
        var words = Word.Matches(text);
        return goal is not null && words.Count > 0 && words.All(word =>
        {
            var inGoal = Regex.Matches(goal, $@"\b{Regex.Escape(word.Value)}\b", RegexOptions.IgnoreCase);
            return inGoal.Count > 0 && inGoal.All(match => char.IsUpper(match.Value[0]));
        });
    }

    private static string Name(string title) => SiteName.Replace(title, string.Empty).Trim();
}
