// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/RowOrder.cs
//
// Which order a task asks for the rows of a table in. "From the highest X to the
// lowest" was understood, and "with the highest first" was not, so a ranking whose
// first row had the lowest value of all went by without a word.

using System.Globalization;
using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal static class RowOrder
{
    private const string Down = @"most\s+recent|highest|largest|biggest|greatest|longest|tallest|heaviest|fastest|latest|newest|most";
    private const string Up = @"lowest|smallest|fewest|shortest|lightest|slowest|earliest|least";
    private const string Name = @"[\p{L}\d][\p{L}\d /%-]{0,40}?";

    private static readonly Regex FromTo = new($@"\bfrom\s+(?:the\s+)?(?:(?<down>{Down})|{Up})\s+(?:(?<what>{Name})\s+)?to\s+(?:the\s+)?(?:{Down}|{Up})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex First = new($@"\b(?:the\s+)?(?:(?<down>{Down})|{Up})\s+(?:(?<what>{Name})\s+)?(?:first|on\s+top|at\s+the\s+top)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Way = new(@"\b(?:in\s+)?(?:(?<down>descending|decreasing|falling)|ascending|increasing|rising)(?:\s+order)?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex By = new($@"\b(?:sort(?:ed)?|order(?:ed)?|arranged?|ranked?)\b[^.;:]{{0,40}}?\bby\s+(?:the\s+|its\s+|their\s+)?(?<what>{Name})(?=\s*(?:[,;.(]|$)|\s+(?:with|in|from|and|so|descending|ascending)\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Dates = new(@"\b(?:earliest|latest|newest|most\s+recent)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    /// <summary>What numbers the rows of a table, and is no value of theirs.</summary>
    internal static readonly Regex Counter = new(@"^(?:rank(?:ing)?|place|position|#|no\.?|nr\.?)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly string[] DateForms = { "yyyy-M-d", "MMMM d, yyyy", "MMM d, yyyy", "d MMMM yyyy", "d MMM yyyy", "MMMM d yyyy", "yyyy/M/d" };

    /// <summary>Whether a part of a task asks for an order of rows.</summary>
    public static bool IsAsked(string part) => FromTo.IsMatch(part) || First.IsMatch(part) || (By.IsMatch(part) && Way.IsMatch(part));

    /// <summary>
    /// The column the rows are to be sorted by, which way, and how to say it, or null when
    /// the sentence does not say or names no column of this table.
    /// </summary>
    public static (int Column, bool Down, string Words)? Asked(string sentence, string[] columns, List<string[]> data)
    {
        var (way, word) = (FromTo.Match(sentence), string.Empty);
        if (!way.Success) way = First.Match(sentence);
        if (way.Success) word = way.Value.Trim();
        else if ((way = Way.Match(sentence)).Success) word = way.Value.Trim();
        else return null;

        int Named(string name) => Array.FindIndex(columns, column => column.Length > 0 && column.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
        var column = Named(way.Groups["what"].Value);
        var by = By.Matches(sentence).FirstOrDefault(match => match.Index < way.Index);
        if (column < 0 && by is not null) column = Named(by.Groups["what"].Value);
        // "Km per orbit, rounded to a whole number, with the highest first": the one named last before it.
        if (column < 0 && by is null && way.Groups["what"].Value.Length == 0)
            column = Enumerable.Range(0, columns.Length).Where(at => columns[at].Length > 0 && !Counter.IsMatch(columns[at]) && Values(data, at) is not null)
                .Select(at => (At: at, Where: LastNamed(sentence[..way.Index], columns[at]))).Where(entry => entry.Where >= 0)
                .OrderByDescending(entry => entry.Where).ThenByDescending(entry => columns[entry.At].Length).Select(entry => entry.At).FirstOrDefault(-1);
        // "From the earliest landing to the latest" is about the only column of dates.
        if (column < 0 && Dates.IsMatch(way.Value) && Enumerable.Range(0, columns.Length).Where(at => data.All(row => Date(row[at]) is not null)).ToList() is { Count: 1 } dates) column = dates[0];
        if (column < 0 || Values(data, column) is null) return null;
        return (column, way.Groups["down"].Success, FromTo.IsMatch(word) ? word : $"sorted by {columns[column]}, {word}");
    }

    /// <summary>The cells of a column as numbers that can be compared, or null when they are not all numbers, all times or all dates.</summary>
    public static List<double>? Values(List<string[]> data, int column)
    {
        foreach (var read in new Func<string, double?>[] { Number, cell => PageTimes.ClockSeconds(cell), Date })
        {
            var values = data.Select(row => read(row[column])).ToList();
            if (values.All(value => value is not null)) return values.Select(value => value!.Value).ToList();
        }
        return null;
    }

    /// <summary>What a row is about: its first cell that is no number.</summary>
    public static string Label(string[] row) => row.FirstOrDefault(cell => cell.Length > 0 && Number(cell) is null) ?? row[0];

    private const int MaxNamed = 5;

    /// <summary>
    /// Where a table gives another place to a row than the run's own ranking does, or null.
    /// The places were to be taken from the ranking just written, and three of five were not.
    /// </summary>
    public static string? WrongPlace(string? text, string fileName, IReadOnlyList<OutputFile> files)
    {
        if (SavedFileCheck.NamedTable(text) is not { } table) return null;
        var place = Array.FindIndex(table.Columns, Counter.IsMatch);
        // First in its row it numbers this table's own rows.
        if (place <= 0) return null;
        foreach (var file in files.Where(file => !Path.GetFileName(file.Path).Equals(fileName, StringComparison.OrdinalIgnoreCase)))
        {
            if (SavedFileCheck.NamedTable(file.Text) is not { } ranking || Array.FindIndex(ranking.Columns, column => column.Equals(table.Columns[place], StringComparison.OrdinalIgnoreCase)) is not 0) continue;
            var places = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in ranking.Data) places.TryAdd(Label(row), row[0]);
            var known = table.Data.Where(row => places.ContainsKey(Label(row))).ToList();
            if (known.Count < 2) continue;
            var wrong = known.Where(row => !row[place].Equals(places[Label(row)], StringComparison.OrdinalIgnoreCase)).ToList();
            if (wrong.Count == 0) return null;
            return $"WRONG PLACE: {Path.GetFileName(file.Path)} has {string.Join(", ", known.Take(MaxNamed * 2).Select(row => $"{Label(row)} {places[Label(row)]}"))}, " +
                   $"but {table.Columns[place]} here is {string.Join(", ", wrong.Take(MaxNamed).Select(row => $"{row[place]} for {Label(row)}"))}.";
        }
        return null;
    }

    private static int LastNamed(string text, string column) =>
        Regex.Matches(text, $@"(?<!\w){Regex.Escape(column)}(?!\w)", RegexOptions.IgnoreCase).Select(match => match.Index).DefaultIfEmpty(-1).Max();

    private static double? Number(string cell) =>
        double.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : null;

    private static double? Date(string cell) =>
        DateTime.TryParseExact(cell.Trim(), DateForms, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date.ToOADate() : null;
}
