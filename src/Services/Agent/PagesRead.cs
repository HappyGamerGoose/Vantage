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
    private readonly Dictionary<string, (string Label, HashSet<string> Words, HashSet<string> Found)> _pages = new(StringComparer.Ordinal);
    private readonly HashSet<string> _told = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _timesTold = new(StringComparer.Ordinal);
    // A model that goes on asking for a page, each time with other words, gets it.
    private const int MaxTimesTold = 3;

    /// <summary>Takes in one page. A page on which nothing was found may be opened again: it may not have loaded.</summary>
    /// <param name="stands">Which of the words stand on it. All of them, when that is not known.</param>
    public void Note(string? url, string label, IEnumerable<string> words, bool found, Func<string, bool>? stands = null)
    {
        if (string.IsNullOrWhiteSpace(url) || !found) return;
        if (!_pages.TryGetValue(Key(url), out var page) || page.Label != label) page = (label, new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var looked = words.Select(word => word.Trim()).ToList();
        page.Words.UnionWith(looked);
        page.Found.UnionWith(looked.Where(word => stands?.Invoke(word) != false));
        _pages[Key(url)] = page;
    }

    /// <summary>
    /// The action without the pages whose text the model still has, or null when that
    /// leaves none, and what to say about them, or null when all are to be opened. Said
    /// once for each page and its words: asked again, it is opened, since a page can change.
    /// A run asked for "Mass number [" on a page it had read for "Mass number", so what
    /// counts is whether the words stand in the passages that it has, and it is told where.
    /// </summary>
    /// <param name="held">The passages from the page with this name that the prompt still holds.</param>
    public (AgentAction? Action, string? Note) Without(AgentAction action, Func<string, IReadOnlyList<string>> held)
    {
        var (urls, words) = (ActionRecipes.Strings(action, "urls", "url"), ActionRecipes.Strings(action, "find", "find"));
        string Asked(string url) => Key(url) + "\n" + string.Join("\n", words.Select(Bare).Order(StringComparer.OrdinalIgnoreCase)).ToLowerInvariant();
        var known = urls.Where(url => _pages.TryGetValue(Key(url), out var page) && !_told.Contains(Asked(url)) && _timesTold.GetValueOrDefault(Key(url)) < MaxTimesTold && held(page.Label) is { Count: > 0 } passages
            && words.Count > 0 && words.All(word => Place(word, passages) is not null
                // It was looked for there and does not stand there.
                || (page.Words.Any(earlier => earlier.Contains(word, StringComparison.OrdinalIgnoreCase)) && !page.Found.Any(earlier => earlier.Contains(word, StringComparison.OrdinalIgnoreCase))))).ToList();
        if (known.Count == 0) return (action, null);
        foreach (var url in known)
        {
            _told.Add(Asked(url));
            _timesTold[Key(url)] = _timesTold.GetValueOrDefault(Key(url)) + 1;
        }

        var left = urls.Except(known, StringComparer.Ordinal).ToList();
        var note = $"{(left.Count == 0 ? "NOT DONE: no page was opened" : "Not opened again")}: you have read {string.Join(", ", known.Select(url => $"\"{_pages[Key(url)].Label}\""))} already with these words. " +
                   "What was found there is in TEXT_READ, by page, so take the values from it and go on with the next part. " +
                   string.Concat(known.Take(MaxPagesQuoted).Select(url => _pages[Key(url)].Label).Select(label => $"\nFrom \"{label}\": " +
                       string.Join(" | ", words.Take(MaxWordsQuoted).Select(word => Place(word, held(label)) is { } there ? $"\"{there}\"" : $"\"{word}\" is not on it")))) + "\n" +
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

    private const int MaxPagesQuoted = 8;
    private const int MaxWordsQuoted = 4;

    // "Mass number [" was written so that it finds the one with the value.
    private static string Bare(string word) => word.Trim().Trim('[', ']', '(', ')', ':', '=', ',', '.', '"').Trim();

    // Where the word stands with a value behind it, or at all, with what follows it.
    private static string? Place(string word, IReadOnlyList<string> passages)
    {
        var name = Bare(word);
        if (name.Length == 0) return null;
        // "kilogram" also stands in "kilograms", as it does for the search on the page.
        var end = name.Length >= 4 ? "" : @"(?!\w)";
        var places = passages.SelectMany(passage => Regex.Matches(passage, $@"(?<!\w){Regex.Escape(name)}{end}", RegexOptions.IgnoreCase).Select(match => (Text: passage[match.Index..Math.Min(passage.Length, match.Index + name.Length + AfterWord)], Same: match.Value == name))).ToList();
        if (places.Count == 0) return null;
        // The line with the value: "Discovery Joint Institute (1999)", not "Discovery of the elements in the late 1940s".
        int Worth((string Text, bool Same) place) => (place.Text[name.Length..].Any(char.IsAsciiDigit) ? 2 : 0) + (ValueInBrackets.IsMatch(place.Text[name.Length..]) ? 2 : 0) + (place.Same ? 1 : 0);
        var (text, _) = places.MaxBy(Worth);
        return text.Length < name.Length + AfterWord ? text : text[..(text.LastIndexOf(' ') is var space && space > name.Length ? space : text.Length)] + "…";
    }

    private static readonly Regex ValueInBrackets = new(@"[(\[]\d{3,}[)\]]", RegexOptions.Compiled);
    private const int AfterWord = 120;

    private static string Around(string text, string words)
    {
        var at = text.IndexOf(words, StringComparison.OrdinalIgnoreCase);
        var start = Math.Max(0, at - 60);
        return (start > 0 ? "…" : "") + RunRecord.Cut(text[start..], 260);
    }

    private static string Key(string url) => url.Trim().TrimEnd('/');
}
