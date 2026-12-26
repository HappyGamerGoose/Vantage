// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/SearchesDone.cs
//
// Which words were searched for on which page, and what came back. A run that had
// read all it needed for its first file searched the page in front for the same two
// words twelve times. Every second time the search began again and "found" the same
// passages, so it looked as if there were something to find.

using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal sealed class SearchesDone
{
    private const int MaxNamed = 6;
    private static readonly Regex AFile = new(@"(?<![\w/\\.])[\w\-]+\.(?:csv|tsv|txt|md|html?|json|xml)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Makes = new(@"\b(?:sav(?:e|es|ing)|writ(?:e|es|ing)|creat(?:e|es|ing)|mak(?:e|es|ing)|export(?:s|ing)?)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SentenceEnd = new(@"(?<=[.!?;])\s+|[\r\n]+", RegexOptions.Compiled);

    private readonly Dictionary<string, Dictionary<string, HashSet<string>>> _pages = new(StringComparer.Ordinal);

    /// <summary>Takes in one search and the passages it returned.</summary>
    public void Note(string page, IEnumerable<string> words, IReadOnlyList<string> excerpts)
    {
        if (!_pages.TryGetValue(page, out var searched)) _pages[page] = searched = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var word in words.Select(Key).Where(word => word.Length > 0))
        {
            if (!searched.TryGetValue(word, out var returned)) searched[word] = returned = new HashSet<string>(StringComparer.Ordinal);
            returned.UnionWith(excerpts.Where(excerpt => excerpt.Contains(word, StringComparison.OrdinalIgnoreCase)));
        }
    }

    /// <summary>Whether each of these words was searched for on this page before.</summary>
    public bool WasDone(string page, IReadOnlyList<string> words) =>
        _pages.TryGetValue(page, out var searched) && words.Any(word => word.Trim().Length > 0) && words.Select(Key).Where(word => word.Length > 0).All(searched.ContainsKey);

    /// <summary>
    /// True when each of these words was searched for on this page before and the page has
    /// no passage with one of them that has not been returned already.
    /// </summary>
    /// <param name="text">What the window in front holds now.</param>
    public bool IsOver(string page, IReadOnlyList<string> words, string text)
    {
        var keys = words.Select(Key).Where(word => word.Length > 0).Distinct().ToList();
        if (text.Trim().Length < PageTextReader.MinUsableLength || !WasDone(page, words)) return false;
        var progress = keys.ToDictionary(word => word, word => new HashSet<string>(_pages[page][word], StringComparer.Ordinal));
        return PageTextReader.ExtractExcerpts(text, keys, progress, out _).Count == 0;
    }

    /// <summary>What to tell the model instead of searching again.</summary>
    public string Advice(string page, IReadOnlyList<string> words, string? goal, IEnumerable<string> savedFiles)
    {
        var found = words.Any(word => _pages.TryGetValue(page, out var searched) && searched.TryGetValue(Key(word), out var returned) && returned.Count > 0);
        return $"NOT DONE: SEARCHED_ALREADY: \"{page}\" was searched for {string.Join(", ", words.Select(word => $"\"{word.Trim()}\""))} before, and " +
               (found ? "every match on it is in TEXT_READ" : "it has no match") + ". A search reads only the page in front, not the others you opened. " + NextStep(goal, savedFiles);
    }

    /// <summary>What is left to write, so that a model that looks round in circles has somewhere to go.</summary>
    internal static string NextStep(string? goal, IEnumerable<string> savedFiles)
    {
        var saved = savedFiles.Select(file => Path.GetFileName(file)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var left = ToMake(goal).Where(file => !saved.Contains(file)).ToList();
        if (left.Count == 0) return "Go on with the next part of the task.";
        var named = string.Join(", ", left.Take(MaxNamed)) + (left.Count > MaxNamed ? " and more" : "");
        return $"Not saved yet: {named}. If TEXT_READ has what {left[0]} needs, write it now with notepad_file. If a page is still missing for it, open that one with read_pages.";
    }

    /// <summary>The files the task wants made, in the order it names them.</summary>
    internal static List<string> ToMake(string? goal)
    {
        var made = new List<string>();
        foreach (var sentence in SentenceEnd.Split(goal ?? string.Empty))
        {
            var from = 0;
            foreach (Match file in AFile.Matches(sentence))
            {
                // "Open data.csv and save it as sorted.csv" makes only the second.
                if (Makes.IsMatch(sentence[from..file.Index]) && !made.Contains(file.Value, StringComparer.OrdinalIgnoreCase)) made.Add(file.Value);
                from = file.Index + file.Length;
            }
        }
        return made;
    }

    private static string Key(string word) => word.Trim().ToLowerInvariant();
}
