// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/SavedFileCheck.cs
//
// Holds a file that was just saved against what the task said about it. A run
// saved a table with every number right, but without its column names and in the
// opposite order, and one sentence where the task asked for three. The window
// title confirmed that both files were saved, so nothing looked at them again.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal static class SavedFileCheck
{
    private const int MaxStepLength = 420;
    private const int MaxShownLength = 1_200;
    private const int MaxFileBytes = 64 * 1024;
    private static readonly TimeSpan JustSaved = TimeSpan.FromMinutes(2);
    private static readonly HashSet<string> TextFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".csv", ".tsv", ".md", ".json", ".xml", ".html", ".htm", ".log", ".ini", ".yaml", ".yml", ".css", ".js", ".py", ".sql",
    };
    private static readonly char[] Separators = { ',', '\t', ';', '|' };
    private static readonly Regex LineBreaks = new(@"[\r\n\v\u2028]+", RegexOptions.Compiled);
    private static readonly Regex Sentence = new(@"\p{L} .*[.!?][""'”’)]*$", RegexOptions.Compiled);
    private static readonly Regex WordOrNumber = new(@"\d+(?:\.\d+)?|\p{L}+", RegexOptions.Compiled);
    private static readonly Regex SentenceEnd = new(@"(?<=[.!?])\s+(?=\p{Lu}|\d+[.)]\s)", RegexOptions.Compiled);

    /// <summary>
    /// What to tell the model about a file it just saved, or null when the task
    /// says nothing about that file.
    /// </summary>
    /// <param name="text">The file's text as the window gives it, or null when it is not known.</param>
    /// <param name="files">The run's files, whose tables a file about them is held against.</param>
    /// <param name="times">The lengths of time the run has read, which the file's are held against.</param>
    public static string? Ask(string fileName, string? path, string? goal, string? text, IReadOnlyList<OutputFile>? files = null, PageTimes? times = null)
    {
        var wanted = TaskWords(goal, fileName);
        if (wanted.Count == 0) return null;
        var facts = TableFacts(text, fileName);
        return $"SAVED_FILE_CHECK: {path ?? fileName} is saved. The task says about it: {string.Join(" ", wanted.Select(step => $"\"{step}\""))}. " +
               (string.IsNullOrWhiteSpace(text) ? "" : $"It now holds:\n{(text.Length <= MaxShownLength ? text.Trim() : text[..MaxShownLength].Trim() + "…")}\n") +
               string.Concat(WrongResults(text, fileName, goal, files ?? Array.Empty<OutputFile>(), times).Select(wrong => $"{wrong} Correct that now. ")) +
               (WrongResults(text, fileName, goal, files ?? Array.Empty<OutputFile>(), times).Count == 1 && Ready(InOrder(text, fileName, goal)) is { Length: > 0 } ready ? ready.TrimStart() + " " : "") +
               (facts is not null ? $"In this table {facts} " : string.IsNullOrWhiteSpace(text) ? "" : $"That is {Lines(text)}. ") +
               "Before the next part, compare the file with those words: every line and column it must have, their names, their order and each value. " +
               "If anything differs, correct it now in this window with {\"action\":\"type_text\",\"text\":\"<the whole corrected text>\",\"overwrite\":true}. " +
               $"Vantage saves it right after that; if the title still begins with *, press {Chord.Pretty("ctrl+s")}. What the task adds to it later goes in then: open it again with launch_app and its full path. If it matches, go on.";
    }

    // Three sentences on one line and a "fourth line" under them make two lines, not four.
    internal static string Lines(string text)
    {
        var lines = LineBreaks.Split(text).Count(line => line.Trim().Length > 0);
        return lines == 1 ? "1 line" : $"{lines} lines";
    }

    /// <summary>
    /// The text of a file saved a moment ago, or null when it is not a short text
    /// file. Read from pixels, a table of five lines had lost three of them.
    /// </summary>
    /// <param name="within">How long ago it may have been saved; a moment, unless given.</param>
    public static string? ReadBack(string? path, DateTime utcNow, TimeSpan? within = null)
    {
        try
        {
            if (path is null || !TextFiles.Contains(Path.GetExtension(path))) return null;
            var file = new FileInfo(path);
            if (!file.Exists || file.Length is 0 or > MaxFileBytes || utcNow - file.LastWriteTimeUtc > (within ?? JustSaved)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd();
            return text.Contains('\0') ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// The task's steps that are about this file: those that name it, and the one
    /// before when the step only says to save what that one made.
    /// </summary>
    internal static List<string> TaskWords(string? goal, string fileName)
    {
        var steps = LineBreaks.Split(goal ?? string.Empty).Select(step => step.Trim()).Where(step => step.Length > 0).ToList();
        var bySentence = steps.Count(step => step.Contains(fileName, StringComparison.OrdinalIgnoreCase)) > 0 && steps.Count <= 2;
        if (bySentence) steps = steps.SelectMany(step => SentenceEnd.Split(step)).Select(step => step.Trim()).Where(step => step.Length > 0).ToList();

        var about = new SortedSet<int>();
        for (var i = 0; i < steps.Count; i++)
        {
            if (!steps[i].Contains(fileName, StringComparison.OrdinalIgnoreCase)) continue;
            about.Add(i);
            var before = steps[i][..steps[i].IndexOf(fileName, StringComparison.OrdinalIgnoreCase)];
            if (i > 0 && before.Length < 40) about.Add(i - 1);
        }
        return about.Select(i => Shorten(steps[i], fileName)).ToList();
    }

    // What a long step asks of the file stands around the file's name.
    private static string Shorten(string step, string fileName)
    {
        if (step.Length <= MaxStepLength) return step;
        var named = Math.Max(0, step.IndexOf(fileName, StringComparison.OrdinalIgnoreCase));
        var start = Math.Clamp(named - (MaxStepLength * 2 / 3), 0, step.Length - MaxStepLength);
        if (start > 0 && step.IndexOf(' ', start, MaxStepLength / 4) is var space and > 0) start = space + 1;
        var end = Math.Min(step.Length, start + MaxStepLength);
        return (start > 0 ? "…" : "") + step[start..end].Trim() + (end < step.Length ? "…" : "");
    }

    /// <summary>
    /// True when new text for a saved file is that file corrected, not the next
    /// file's text: it still has at least half of the words that were saved.
    /// </summary>
    public static bool IsCorrection(string? saved, string? typed)
    {
        var had = WordOrNumber.Matches(saved ?? string.Empty).Select(word => word.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (had.Count == 0) return false;
        var has = WordOrNumber.Matches(typed ?? string.Empty).Select(word => word.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return had.Count(has.Contains) * 2 >= had.Count;
    }

    /// <summary>
    /// What can be said for certain about a table in the text: whether its first line
    /// names the columns, and which way each column of numbers runs. Null for no table.
    /// </summary>
    internal static string? TableFacts(string? text, string? fileName = null)
    {
        if (MisfitRows(text, fileName) is { } misfit) return misfit;
        var lines = LineBreaks.Split(text ?? string.Empty).Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        // Three sentences with a comma in each are no table. Left empty, they end one.
        if (Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant() is not (".csv" or ".tsv"))
            lines = lines.Select(line => Sentence.IsMatch(line) ? string.Empty : line).ToList();
        foreach (var separator in Separators)
        {
            var rows = LongestTable(lines, separator);
            if (rows.Count < 3) continue;
            var named = !rows[0].Any(cell => Number(cell) is not null);
            var data = named ? rows.Skip(1).ToList() : rows;
            var facts = new List<string>
            {
                named
                    ? $"the columns are named {string.Join(", ", rows[0])}."
                    : $"it has no line with column names, the first line is \"{string.Join(separator, rows[0])}\".",
            };
            for (var column = 0; column < rows[0].Length; column++)
            {
                var numbers = data.Select(row => Number(row[column])).ToList();
                if (numbers.Count < 3 || numbers.Any(number => number is null)) continue;
                var steps = numbers.Zip(numbers.Skip(1), (earlier, later) => Math.Sign(later!.Value - earlier!.Value)).Where(step => step != 0).Distinct().ToList();
                if (steps.Count != 1)
                {
                    if (steps.Count > 1 && named) facts.Add($"{rows[0][column]} is in no order: {Ends(data, column, numbers)}.");
                    continue;
                }
                facts.Add($"{(named ? rows[0][column] : $"Column {column + 1}")} runs from {(steps[0] > 0 ? "lowest to highest" : "highest to lowest")} " +
                          $"({data[0][column]} first, {data[^1][column]} last)" +
                          (named && column > 0 && Number(data[0][0]) is null && data[0][0].Length > 0
                              ? $", so the highest is {data[steps[0] > 0 ? ^1 : 0][0]} and the lowest {data[steps[0] > 0 ? 0 : ^1][0]}." : "."));
            }
            return string.Join(" ", facts);
        }
        return null;
    }

    // Which rows hold the highest and the lowest value. A report named the mission with
    // 5.21 as the highest although the table beside it had one with 8.53.
    private static string Ends(List<string[]> data, int column, List<double?> numbers)
    {
        string Row(double? value)
        {
            var at = numbers.IndexOf(value);
            return data[at][column] + (column > 0 && Number(data[at][0]) is null && data[at][0].Length > 0 ? $" ({data[at][0]})" : "");
        }
        return $"highest {Row(numbers.Max())}, lowest {Row(numbers.Min())}";
    }

    private const string Most = "highest|largest|biggest|greatest|most";
    private const string Least = "lowest|smallest|least|fewest";
    private static readonly Regex AnyFile = new(@"(?<![\w/\\.])[\w\-]+\.(?:csv|tsv|txt|md)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Where the rows leave the order the task asks for in the sentence about this file, or
    /// null. A table that should run from the highest to the lowest had 8.53 in its fourth
    /// row, and the model called it sorted.
    /// </summary>
    internal static string? WrongOrder(string? text, string fileName, string? goal) => Misordered(text, fileName, goal)?.Wrong;

    /// <summary>The text with the rows of its table in the order the task asks for, when they are not.</summary>
    internal static string? InOrder(string? text, string fileName, string? goal) => Misordered(text, fileName, goal)?.Sorted;

    private static (string Wrong, string Sorted)? Misordered(string? text, string fileName, string? goal)
    {
        if (StepAbout(goal, fileName, RowOrder.IsAsked) is not { } step) return null;
        var lines = LineBreaks.Split(text ?? string.Empty).Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        foreach (var separator in Separators)
        {
            var rows = LongestTable(lines, separator);
            if (rows.Count < 3) continue;
            var data = rows.Skip(1).ToList();
            if (RowOrder.Asked(step, rows[0], data) is not var (column, down, words)) return null;
            var numbers = RowOrder.Values(data, column)!;
            var at = Enumerable.Range(1, data.Count - 1).FirstOrDefault(row => down ? numbers[row] > numbers[row - 1] : numbers[row] < numbers[row - 1]);
            if (at == 0) return null;
            var first = lines.FindIndex(line => Cells(line, separator).SequenceEqual(rows[0])) + 1;
            var numbered = RowOrder.Counter.IsMatch(rows[0][0]) && data.Select(row => row[0]).SequenceEqual(Enumerable.Range(1, data.Count).Select(place => $"{place}"));
            var sorted = Enumerable.Range(0, data.Count).OrderBy(row => down ? -numbers[row] : numbers[row])
                // The first cell says the place, which goes with the row's new place and not with the row.
                .Select((row, place) => numbered ? $"{place + 1}{lines[first + row][lines[first + row].IndexOf(separator)..]}" : lines[first + row]);
            var ends = data.All(row => Number(row[column]) is not null) ? $"; {Ends(data, column, numbers.Select(number => (double?)number).ToList())}" : "";
            return ($"WRONG ORDER: the task wants the rows {words}, but {data[at][column]} ({RowOrder.Label(data[at])}) stands below {data[at - 1][column]} ({RowOrder.Label(data[at - 1])}){ends}.",
                string.Join("\n", lines.Take(first).Concat(sorted).Concat(lines.Skip(first + data.Count))));
        }
        return null;
    }

    private const int MaxReadyLength = 1_600;

    /// <summary>
    /// What is wrong with a text that is about to be written to a file, with the corrected text
    /// when quotes or the order of its rows are all it needs, or null. A run needed four tries for
    /// a table of six rows: the first had dates without quotes, and the next two, word for word
    /// the same, the wrong order.
    /// </summary>
    /// <param name="offer">False when the text holds a value nothing confirms, so that it is not handed over as right.</param>
    public static string? BeforeWriting(string? text, string fileName, string? goal, IReadOnlyList<OutputFile> files, PageTimes? times = null, bool offer = true)
    {
        var misfit = MisfitRows(text, fileName);
        var quoted = misfit is null ? null : WithQuotes(text!);
        // Rows that cannot be mended here are refused where the text is typed.
        if (misfit is not null && quoted is null) return null;
        var wrong = WrongResults(quoted ?? text, fileName, goal, files, times);
        if (misfit is null && wrong.Count == 0) return null;
        var sorted = InOrder(quoted ?? text, fileName, goal);
        // With another mistake left in it, the text must not look finished.
        var ready = offer && wrong.Count == (sorted is null ? 0 : 1) ? sorted ?? quoted : null;
        return string.Join(" ", (misfit is null ? Array.Empty<string>() : new[] { $"WRONG CELLS: {misfit}" }).Concat(wrong)) + Ready(ready);
    }

    private static string Ready(string? text) =>
        text is null || text.Length > MaxReadyLength ? string.Empty : $" This is your text with that corrected, so send exactly this as `text`: {JsonSerializer.Serialize(text, AsWritten)}";

    private static readonly JsonSerializerOptions AsWritten = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // The table with quotes around the cells that need them, or null when that does not make every row fit.
    private static string? WithQuotes(string text)
    {
        var lines = LineBreaks.Split(text).Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        foreach (var separator in Separators)
        {
            var columns = Cells(lines[0], separator).Length;
            if (columns < 2) continue;
            var mended = lines.Select(line => Cells(line, separator).Length == columns ? line : Quoted(line, separator, columns)).ToList();
            return mended.Any(line => line is null) ? null : string.Join("\n", mended);
        }
        return null;
    }

    /// <summary>
    /// The first sentence of the task about this file that asks for something, or null. A
    /// sentence about two files does not say which one it means.
    /// </summary>
    internal static string? StepAbout(string? goal, string fileName, Regex asks) => StepAbout(goal, fileName, asks.IsMatch);

    private static string? StepAbout(string? goal, string fileName, Func<string, bool> asks) =>
        LineBreaks.Split(goal ?? string.Empty).SelectMany(line => SentenceEnd.Split(line))
            .Where(step => FilesNamed(step) is { Count: 1 } files && files[0].Equals(fileName, StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault(asks);

    internal static List<string> FilesNamed(string? goal) =>
        AnyFile.Matches(goal ?? string.Empty).Select(file => file.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The longest table in the text whose first row names its columns, or null.</summary>
    internal static (string[] Columns, List<string[]> Data)? NamedTable(string? text)
    {
        var lines = LineBreaks.Split(text ?? string.Empty).Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        foreach (var separator in Separators)
        {
            var rows = LongestTable(lines, separator);
            if (rows.Count < 3 || rows[0].Any(cell => Number(cell) is not null)) continue;
            return (rows[0], rows.Skip(1).ToList());
        }
        return null;
    }

    /// <summary>Everything the computer can tell is wrong with a file's text by itself. Each begins with what it is, in capitals.</summary>
    internal static List<string> WrongResults(string? text, string fileName, string? goal, IReadOnlyList<OutputFile> files, PageTimes? times = null) =>
        new[] { times?.WrongTime(text), RowCheck.OddRow(text), WrongOrder(text, fileName, goal), RowOrder.WrongPlace(text, fileName, files), WrongExtreme(text, fileName, goal, files), RowCheck.WrongAverage(text, fileName, goal, files) }
            .Where(wrong => wrong is not null).Select(wrong => wrong!).ToList();

    private static readonly Regex AskedExtreme = new(
        $@"\b(?:with|having|has|had|have)\s+the\s+(?:(?<most>{Most})|(?:{Least}))\b(?<what>[^,;.:\r\n]{{0,60}})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SaysMost = new($@"\b(?:{Most})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SaysLeast = new($@"\b(?:{Least})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Whether a part of the task asks for an order or for the highest or lowest one.</summary>
    internal static bool AsksForOrder(string part) => AskedExtreme.IsMatch(part) || RowOrder.IsAsked(part);

    private sealed record Extreme(string Asked, bool Most, List<string> Rows, string Value);

    /// <summary>
    /// Where a file names another row than the one with the highest or lowest value, or
    /// null. Two runs wrote Apollo 17 as the mission with the highest kg per hour beside a
    /// table that begins with 8.53 for Apollo 11. The model had been told, and so had the
    /// check of the finished work, which passed it. So the computer compares it itself.
    /// </summary>
    internal static string? WrongExtreme(string? text, string fileName, string? goal, IReadOnlyList<OutputFile> files)
    {
        if (string.IsNullOrWhiteSpace(text) || AskedOf(fileName, goal, files) is not { } asked) return null;
        if (Misnamed(text, asked.Wanted, asked.Data) is not { } named) return null;
        var (extreme, says) = named;
        return $"WRONG: the task wants the one {extreme.Asked}. In {asked.Table} that is {string.Join(" or ", extreme.Rows)} ({extreme.Value}), but {fileName} {says}.";
    }

    /// <summary>The rows with the highest and lowest value that the task wants named in this file, from the first of the run's tables that has the column.</summary>
    private static (List<Extreme> Wanted, string[] Columns, List<string[]> Data, string Table)? AskedOf(string fileName, string? goal, IReadOnlyList<OutputFile> files)
    {
        if (StepAbout(goal, fileName, AskedExtreme) is not { } step) return null;
        foreach (var file in files.Where(file => !Path.GetFileName(file.Path).Equals(fileName, StringComparison.OrdinalIgnoreCase)))
        {
            if (NamedTable(file.Text) is not { } table || table.Data.Any(row => row[0].Length == 0 || Number(row[0]) is not null)) continue;
            if (Extremes(step, table.Columns, table.Data) is { Count: > 0 } wanted) return (wanted, table.Columns, table.Data, Path.GetFileName(file.Path));
        }
        return null;
    }

    /// <summary>What a file about the highest and lowest names rightly, for whoever checks it, or null.</summary>
    internal static string? RightNames(string? text, string fileName, string? goal, IReadOnlyList<OutputFile> files)
    {
        if (string.IsNullOrWhiteSpace(text) || AskedOf(fileName, goal, files) is not { } asked || Misnamed(text, asked.Wanted, asked.Data) is not null) return null;
        if (!asked.Wanted.All(extreme => extreme.Rows.Any(row => Names(text, row)))) return null;
        return "it names the right ones, " + string.Join(" and ", asked.Wanted.Select(extreme => $"{string.Join(" or ", extreme.Rows)} {extreme.Asked} ({extreme.Value})"));
    }

    private static readonly Regex Clause = new(@"(?<=[.;!?])\s+", RegexOptions.Compiled);
    private static readonly Regex NotFirst = new(@"\b(?:second|third|fourth|fifth|next|\d+(?:st|nd|rd|th))\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Where the closing message names another row as the highest or lowest than the run's
    /// table has, or null. A run whose report.txt was right told the user that Apollo 17 was
    /// the highest and that report.txt said so.
    /// </summary>
    internal static string? WrongReport(string? report, string? goal, IReadOnlyList<OutputFile> files)
    {
        if (string.IsNullOrWhiteSpace(report)) return null;
        foreach (var fileName in FilesNamed(goal))
        {
            if (AskedOf(fileName, goal, files) is not { } asked) continue;
            var labels = asked.Data.Select(row => row[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var others = asked.Columns.Skip(1).Where(column => column.Length > 0 && !asked.Wanted.Any(extreme => extreme.Asked.EndsWith(" " + column, StringComparison.OrdinalIgnoreCase))).ToList();
            foreach (var line in LineBreaks.Split(report))
            foreach (var clause in Clause.Split(line))
            foreach (var piece in labels.Count(label => Names(clause, label)) > 1 ? clause.Split(',') : new[] { clause })
            {
                var named = labels.Where(label => Names(piece, label)).ToList();
                if (named.Count != 1 || SaysMost.IsMatch(piece) == SaysLeast.IsMatch(piece) || NotFirst.IsMatch(piece)) continue;
                var meant = asked.Wanted.Where(extreme => extreme.Most == SaysMost.IsMatch(piece)).ToList();
                if (meant.Count != 1 || meant[0].Rows.Contains(named[0], StringComparer.OrdinalIgnoreCase)) continue;
                // The heaviest is not the fastest: it has to be about that column, or about that file.
                var column = meant[0].Asked[(meant[0].Asked.IndexOf("est ", StringComparison.Ordinal) + 4)..];
                var hasColumn = piece.Contains(column, StringComparison.OrdinalIgnoreCase);
                if (!hasColumn && (!line.Contains(fileName, StringComparison.OrdinalIgnoreCase) || others.Any(other => piece.Contains(other, StringComparison.OrdinalIgnoreCase)))) continue;
                return $"it says {named[0]} for the one {meant[0].Asked}, but in {asked.Table} that is {string.Join(" or ", meant[0].Rows)} ({meant[0].Value})";
            }
        }
        return null;
    }

    /// <summary>The column that words such as "average" are about: the one named after them, or the one the sentence asks the highest of.</summary>
    internal static int? ColumnMeant(string step, string what, string[] columns, List<string[]> data)
    {
        var named = Enumerable.Range(1, columns.Length - 1).Where(index => columns[index].Length > 0 && what.Contains(columns[index], StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(index => columns[index].Length).FirstOrDefault(-1);
        if (named >= 0) return named;
        // "The average age" is about something the table may not have.
        if (what.Length > 0 && !what.StartsWith("and ", StringComparison.OrdinalIgnoreCase)) return null;
        if (Extremes(step, columns, data) is not { Count: > 0 } wanted) return null;
        return Enumerable.Range(1, columns.Length - 1).Where(index => columns[index].Length > 0 && wanted[^1].Asked.EndsWith(" " + columns[index], StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(index => columns[index].Length).Select(index => (int?)index).FirstOrDefault();
    }

    private static bool Names(string line, string row) => Regex.IsMatch(line, $@"(?<!\w){Regex.Escape(row)}(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The rows a step asks for by "with the highest …", as far as the table has that column.</summary>
    private static List<Extreme> Extremes(string step, string[] columns, List<string[]> data)
    {
        var wanted = new List<Extreme>();
        var column = -1;
        foreach (Match asked in AskedExtreme.Matches(step))
        {
            // "The one with the lowest" is about the column named before it.
            var what = asked.Groups["what"].Value.Trim();
            var own = Enumerable.Range(1, columns.Length - 1).Where(index => columns[index].Length > 0 && (what + " ").StartsWith(columns[index] + " ", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(index => columns[index].Length).FirstOrDefault(-1);
            if (own < 0 && what.Length > 0 && !what.StartsWith("and ", StringComparison.OrdinalIgnoreCase)) return new List<Extreme>();
            if (own >= 0) column = own;
            if (column < 0) return new List<Extreme>();
            var numbers = data.Select(row => Number(row[column])).ToList();
            if (numbers.Any(number => number is null)) return new List<Extreme>();
            var most = asked.Groups["most"].Success;
            var value = most ? numbers.Max() : numbers.Min();
            var named = data.Where((_, index) => numbers[index] == value).ToList();
            wanted.Add(new Extreme($"with the {(most ? "highest" : "lowest")} {columns[column]}", most, named.Select(row => row[0]).ToList(), named[0][column]));
        }
        return wanted;
    }

    private static (Extreme Wanted, string Says)? Misnamed(string text, List<Extreme> wanted, List<string[]> data)
    {
        var labels = data.Select(row => row[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var lines = LineBreaks.Split(text).Select(line => (Line: line, Rows: labels.Where(label => Names(line, label)).ToList())).Where(line => line.Rows.Count > 0).ToList();
        bool Is(Extreme extreme, string row) => extreme.Rows.Contains(row, StringComparer.OrdinalIgnoreCase);

        // A line that says itself which one it names.
        foreach (var (line, rows) in lines.Where(line => line.Rows.Count == 1 && SaysMost.IsMatch(line.Line) != SaysLeast.IsMatch(line.Line)))
        {
            var meant = wanted.Where(extreme => extreme.Most == SaysMost.IsMatch(line)).ToList();
            if (meant.Count == 1 && !Is(meant[0], rows[0])) return (meant[0], $"says {rows[0]}");
        }
        var missing = wanted.FirstOrDefault(extreme => !lines.Any(line => line.Rows.Any(row => Is(extreme, row))));
        if (missing is not null)
        {
            // Without a name of that table in its place, it may only be written another way.
            var others = lines.SelectMany(line => line.Rows).Where(row => !wanted.Any(extreme => Is(extreme, row))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (others.Count > 0) return (missing, $"says {string.Join(", ", others)} and never names {missing.Rows[0]}");
            return lines.Count >= wanted.Count && lines.Count > 0 ? (missing, $"never names {missing.Rows[0]}") : null;
        }
        // One name to a line, in the order they were asked for.
        if (wanted.Count > 1 && lines.Count == wanted.Count && lines.All(line => line.Rows.Count == 1 && !SaysMost.IsMatch(line.Line) && !SaysLeast.IsMatch(line.Line)))
        {
            var at = Enumerable.Range(0, wanted.Count).FirstOrDefault(index => !Is(wanted[index], lines[index].Rows[0]), -1);
            if (at >= 0) return (wanted[at], $"has {lines[at].Rows[0]} in its place");
        }
        return null;
    }

    /// <summary>
    /// What is wrong with a table whose rows have more cells than it has column names, or
    /// null. "July 20, 1969" went into a CSV without quotes: every number was right, and a
    /// spreadsheet showed the sample mass under EVA time.
    /// </summary>
    internal static string? MisfitRows(string? text, string? fileName)
    {
        if (Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant() is not (".csv" or ".tsv") || string.IsNullOrWhiteSpace(text)) return null;
        var lines = LineBreaks.Split(text).Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        if (lines.Count < 2) return null;
        foreach (var separator in Separators)
        {
            var names = Cells(lines[0], separator);
            if (names.Length < 2) continue;
            if (names.Any(name => Number(name) is not null)) return null;
            var wrong = lines.Skip(1).Where(line => Cells(line, separator).Length > names.Length).ToList();
            if (wrong.Count == 0) return null;
            var cells = Cells(wrong[0], separator).Length;
            var quoted = Quoted(wrong[0], separator, names.Length);
            return $"{(wrong.Count == 1 ? "one row has" : $"{wrong.Count} rows have")} more cells than there are column names. The first line names {names.Length} columns, but \"{wrong[0]}\" has {cells} cells, " +
                   "so its values end up under the wrong names. Put double quotes around a cell that has the separator in it" +
                   (quoted is null ? "." : $", as in {quoted}.");
        }
        return null;
    }

    // The row with quotes where the separator is followed by a space, as in a date or a name, when that makes it fit.
    private static string? Quoted(string line, char separator, int columns)
    {
        if (line.Contains('"')) return null;
        var cells = new List<string>();
        foreach (var piece in line.Split(separator))
        {
            if (cells.Count > 0 && piece.StartsWith(' ')) cells[^1] += separator + piece;
            else cells.Add(piece);
        }
        return cells.Count == columns ? string.Join(separator, cells.Select(cell => cell.Contains(separator) ? $"\"{cell}\"" : cell)) : null;
    }

    /// <summary>The cells of a row. A separator between double quotes belongs to the cell.</summary>
    internal static string[] Cells(string line, char separator)
    {
        var cells = new List<string>();
        var cell = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var letter in line)
        {
            if (letter == '"' && (quoted || cell.ToString().Trim().Length == 0)) quoted = !quoted;
            else if (letter == separator && !quoted)
            {
                cells.Add(cell.ToString().Trim());
                cell.Clear();
            }
            else cell.Append(letter);
        }
        cells.Add(cell.ToString().Trim());
        // A quote that never closes is a character like any other.
        return quoted ? line.Split(separator).Select(part => part.Trim().Trim('"')).ToArray() : cells.ToArray();
    }

    private static List<string[]> LongestTable(List<string> lines, char separator)
    {
        var longest = new List<string[]>();
        var current = new List<string[]>();
        foreach (var line in lines)
        {
            var cells = Cells(line, separator);
            if (cells.Length < 2)
            {
                current = new List<string[]>();
                continue;
            }
            if (current.Count > 0 && current[0].Length != cells.Length) current = new List<string[]>();
            current.Add(cells);
            if (current.Count > longest.Count) longest = current.ToList();
        }
        return longest;
    }

    private static double? Number(string cell) =>
        double.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : null;
}
