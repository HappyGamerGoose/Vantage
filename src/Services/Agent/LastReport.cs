// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/LastReport.cs
//
// The one reply a run that is stuck still gets before it is ended. A run had read
// ten figures, worked out six sums and saved two files when it got stuck on the
// last part, and all the user was told is that ten steps did nothing.

namespace Vantage.Services.Agent;

internal static class LastReport
{
    /// <summary>Asks for the report. Nothing but `done` or `fail` is carried out after it.</summary>
    public static string Ask(string reason, IReadOnlyCollection<string> finishedWork) =>
        $"LAST_REPLY: this run is ending now, {reason}. No more steps are carried out. Reply with `done` and nothing else: " +
        "in `answer` give the user every result you have, with its numbers, and the files you saved; " +
        "in `not_done` list every part of the task that is missing, incomplete or was not checked, each with why. " +
        "Take the values only from TEXT_READ, SEEN_ON_PAGES and your notes. Never say a part was done when it was not." +
        (finishedWork.Count == 0 ? "" : $" Finished so far: {string.Join("; ", finishedWork)}.");

    /// <summary>What was left undone, when the report itself names nothing: a run that got stuck is never simply done.</summary>
    public static List<string> NotDone(IReadOnlyList<string> named, string reason) =>
        named.Count > 0 ? named.ToList() : new List<string> { $"whatever was left when the run got stuck ({reason})" };

    /// <summary>Why the run ended, and what it had finished and found by then, when no report came.</summary>
    public static string Ending(string reason, IReadOnlyCollection<string> finishedWork, IReadOnlyCollection<string>? found = null) =>
        (finishedWork.Count == 0 ? reason : $"{reason}. Finished before that: {string.Join("; ", finishedWork)}")
        + (found is { Count: > 0 } ? "\n\nWhat it had read by then, as the windows showed it:\n" + string.Join("\n", found.Select(line => "- " + line)) : string.Empty);

    private const int MaxPages = 15;
    private const int MaxPerPage = 3;
    private const int MaxValueLength = 80;

    /// <summary>
    /// The figures the run looked for and read, one line for each page. A run had all
    /// five heights and floor areas when it got stuck, and the user saw none of them.
    /// </summary>
    public static List<string> Found(IEnumerable<(string Source, string Text)> read, IReadOnlyCollection<string> searches)
    {
        var lines = new List<string>();
        foreach (var page in read.GroupBy(entry => entry.Source, StringComparer.OrdinalIgnoreCase))
        {
            var isCalculator = RequiredToolUse.IsCalculatorWindow(page.Key);
            var values = page.SelectMany(entry => isCalculator ? new[] { entry.Text.Trim() } : searches.Select(search => After(entry.Text, search)))
                .Where(value => value is not null && value.Any(char.IsAsciiDigit)).Select(value => value!)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(isCalculator ? 15 : MaxPerPage).ToList();
            if (values.Count > 0) lines.Add($"{page.Key}: {string.Join("; ", values)}");
            if (lines.Count == MaxPages) break;
        }
        return lines;
    }

    // The words that were looked for and what stands right after them.
    private static string? After(string text, string search)
    {
        var words = search.Trim();
        if (words.Length < 3) return null;
        var plain = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        for (var at = plain.IndexOf(words, StringComparison.OrdinalIgnoreCase); at >= 0; at = plain.IndexOf(words, at + words.Length, StringComparison.OrdinalIgnoreCase))
        {
            var end = Math.Min(plain.Length, at + words.Length + MaxValueLength);
            if (end < plain.Length && plain.LastIndexOf(' ', end - 1, end - at - words.Length) is > 0 and var space) end = space;
            var value = plain[at..end].Trim();
            // A figure far behind the words belongs to something else.
            if (value.Skip(words.Length).Take(40).Any(char.IsAsciiDigit)) return value;
        }
        return null;
    }
}
