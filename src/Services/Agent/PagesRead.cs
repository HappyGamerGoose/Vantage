// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/PagesRead.cs
//
// Which pages read_pages has read in this run, and for which words. A run read
// eight pages, then opened all eight again with the same words. That took 22
// seconds and found nothing that was not in its prompt already.

using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal sealed class PagesRead
{
    private readonly Dictionary<string, (string Label, HashSet<string> Words)> _pages = new(StringComparer.Ordinal);
    private readonly HashSet<string> _told = new(StringComparer.Ordinal);

    /// <summary>Takes in one page. A page on which nothing was found may be opened again: it may not have loaded.</summary>
    public void Note(string? url, string label, IEnumerable<string> words, bool found)
    {
        if (string.IsNullOrWhiteSpace(url) || !found) return;
        if (!_pages.TryGetValue(Key(url), out var page) || page.Label != label) page = (label, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        page.Words.UnionWith(words.Select(word => word.Trim()));
        _pages[Key(url)] = page;
    }

    /// <summary>
    /// The action without the pages whose text the model still has, or null when that
    /// leaves none, and what to say about them, or null when all are to be opened. Said
    /// once for each page: asked again, it is opened, since a page can change.
    /// </summary>
    /// <param name="isShown">Whether the prompt still holds what was read on the page with this name.</param>
    public (AgentAction? Action, string? Note) Without(AgentAction action, Func<string, bool> isShown)
    {
        var (urls, words) = (ActionRecipes.Strings(action, "urls", "url"), ActionRecipes.Strings(action, "find", "find"));
        var known = urls.Where(url => _pages.TryGetValue(Key(url), out var page) && !_told.Contains(Key(url)) && isShown(page.Label)
            && words.Count > 0 && words.All(word => page.Words.Any(earlier => earlier.Contains(word, StringComparison.OrdinalIgnoreCase)))).ToList();
        if (known.Count == 0) return (action, null);
        foreach (var url in known) _told.Add(Key(url));

        var left = urls.Except(known, StringComparer.Ordinal).ToList();
        var note = $"{(left.Count == 0 ? "NOT DONE: no page was opened" : "Not opened again")}: you have read {string.Join(", ", known.Select(url => $"\"{_pages[Key(url)].Label}\""))} already with these words. " +
                   "What was found there is in TEXT_READ, by page, so take the values from it and go on with the next part. " +
                   "Send read_pages with other words to look for something else on them, or the same once more to open them again as they are.";
        if (left.Count == 0) return (null, note);
        var fields = action.Raw.EnumerateObject().Where(field => field.Name is not ("urls" or "url")).ToDictionary(field => field.Name, field => (object?)field.Value);
        fields["urls"] = left;
        return (new AgentAction { Action = action.Action, Raw = JsonSerializer.SerializeToElement(fields) }, note);
    }

    /// <summary>
    /// What to do instead when a search found nothing because the page is another one, or
    /// because its words do not stand there in a row. Null when neither is so. A run looked
    /// five times for "Apollo 15 surface EVA duration total" with the article on Apollo 11
    /// in front, and only heard that it was not there.
    /// </summary>
    /// <param name="held">The passages the model can still see, with the page each is from.</param>
    public string? AfterMiss(IReadOnlyList<string> searches, string inFront, string textInFront, IEnumerable<(string Source, string Text)> held)
    {
        var passages = held.ToList();
        foreach (var search in searches.Select(search => search.Trim()).Where(search => search.Length > 0))
        {
            var labels = _pages.Values.Select(page => page.Label).Concat(passages.Select(passage => passage.Source)).Distinct(StringComparer.OrdinalIgnoreCase);
            var meant = labels.Where(label => PageTimes.HasName(search, PageTimes.ShortName(label))).MaxBy(label => PageTimes.ShortName(label).Length);
            if (meant is not null && !meant.Equals(inFront, StringComparison.OrdinalIgnoreCase))
            {
                var rest = Regex.Replace(search, Regex.Escape(PageTimes.ShortName(meant)), " ", RegexOptions.IgnoreCase);
                var words = passages.Where(passage => passage.Source.Equals(meant, StringComparison.OrdinalIgnoreCase)).Select(passage => (passage.Text, Run: InARow(rest, passage.Text)))
                    .Where(passage => passage.Run is not null).OrderByDescending(passage => passage.Run!.Length).FirstOrDefault();
                var url = _pages.FirstOrDefault(page => page.Value.Label.Equals(meant, StringComparison.OrdinalIgnoreCase)).Key;
                return $"SEARCHED_ON_ANOTHER_PAGE: \"{search}\" was looked for on \"{inFront}\", the page in front. You have read \"{meant}\" in this run" +
                       (words.Run is null ? ", and what was found there is in TEXT_READ. " : $", and TEXT_READ has this from it: \"{Around(words.Text, words.Run)}\". Take it from there. ") +
                       (url is null ? "For anything else, bring that page forward first. " : $"For anything else on it send {{\"action\":\"read_pages\",\"urls\":[\"{url}\"],\"find\":[\"{words.Run ?? "one or two words"}\"]}}. ") +
                       "A search finds only words that stand on the page exactly so.";
            }
            if (search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length >= 3 && InARow(search, textInFront) is { } there)
                return $"SEARCHED_FOR_TOO_MANY_WORDS: \"{search}\" does not stand on \"{inFront}\" in a row, and a search finds only words that do. \"{there}\" is there, so search for that.";
        }
        return null;
    }

    private const int MaxSearchWords = 12;

    /// <summary>The most words of a search that stand in the text next to each other, or its longest word that is there, or null.</summary>
    internal static string? InARow(string search, string text)
    {
        var words = search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(MaxSearchWords).ToList();
        for (var length = words.Count; length >= 2; length--)
        for (var from = 0; from + length <= words.Count; from++)
        {
            var run = string.Join(' ', words.Skip(from).Take(length));
            if (run.Length >= 5 && PageTimes.HasName(text, run)) return run;
        }
        return words.Where(word => word.Length >= 5 && PageTimes.HasName(text, word)).MaxBy(word => word.Length);
    }

    private static string Around(string text, string words)
    {
        var at = text.IndexOf(words, StringComparison.OrdinalIgnoreCase);
        var start = Math.Max(0, at - 60);
        return (start > 0 ? "…" : "") + RunRecord.Cut(text[start..], 260);
    }

    private static string Key(string url) => url.Trim().TrimEnd('/');
}
