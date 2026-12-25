// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/RowCheck.cs
//
// Works a table through again. A run divided 77 kg by 19 h 7 min 53 s, wrote the
// right 18 h 34 min 46 s beside the result, and carried the wrong 4.02 on into an
// average. The five other rows showed how the column comes about, so the sixth
// could have been seen to be off without knowing anything about the task.

using System.Globalization;
using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal static class RowCheck
{
    private const int MinRows = 4;
    private const int MaxColumns = 8;

    /// <param name="Value">The number, or a length of time in hours.</param>
    /// <param name="Unit">What one step in its last written place is worth.</param>
    /// <param name="Time">Hours, minutes and seconds as written, for a length of time.</param>
    private sealed record Quantity(double Value, double Unit, string Written, string[]? Time);

    private sealed record Relation(string Words, Func<double, double, double> Work, Func<string, string, string> Sum, bool EitherWay);

    private static readonly Relation[] Relations =
    {
        new("{0} / {1}", (a, b) => a / b, (a, b) => $"{a}/{b}", false),
        new("{0} * {1}", (a, b) => a * b, (a, b) => $"{a}*{b}", true),
        new("{0} + {1}", (a, b) => a + b, (a, b) => $"{a}+{b}", true),
        new("{0} - {1}", (a, b) => a - b, (a, b) => $"{a}-{b}", false),
        new("{0} / {1} in percent", (a, b) => a / b * 100, (a, b) => $"{a}/{b}*100", false),
    };

    // A rate can be by the hour, the minute or the second.
    private static readonly (double Factor, Func<string[], string> Sum)[] TimeScales =
    {
        (1, time => $"({time[0]}+{time[1]}/60+{time[2]}/3600)"),
        (60, time => $"({time[0]}*60+{time[1]}+{time[2]}/60)"),
        (3600, time => $"({time[0]}*3600+{time[1]}*60+{time[2]})"),
    };

    private static readonly Regex Plain = new(@"^[^\d\s\-+]{0,3}\s*(?<number>[-+]?(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d+)?)\s*(?:%|[\p{L}°][\p{L}\d²³°/ .]{0,24})?$", RegexOptions.Compiled);
    private static readonly Regex Words = new(
        @"^(?:(?<h>\d+)\s*(?:hours?|hrs?|h)\b[,\s]*(?:and\s+)?)?(?:(?<m>\d+)\s*(?:minutes?|mins?|m)\b[,\s]*(?:and\s+)?)?(?:(?<s>\d+(?:\.\d+)?)\s*(?:seconds?|secs?|s)\b)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Clock = new(@"^(?<h>\d{1,4}):(?<m>[0-5]\d):(?<s>[0-5]\d)$", RegexOptions.Compiled);

    /// <summary>
    /// The row whose result does not follow from its own numbers as the results of the other
    /// rows do, or null. Only said when at least three rows show how the column comes about
    /// and no more than one in four does not.
    /// </summary>
    internal static string? OddRow(string? text)
    {
        if (SavedFileCheck.NamedTable(text) is not { } table) return null;
        var (columns, data) = table;
        if (data.Count < MinRows) return null;
        var numbers = Enumerable.Range(0, Math.Min(columns.Length, MaxColumns))
            .Select(column => (Column: column, Cells: data.Select(row => Read(row[column])).ToList()))
            .Where(entry => entry.Cells.All(cell => cell is not null)).ToList();
        // The result is mostly the last column.
        foreach (var result in numbers.Where(entry => entry.Cells.All(cell => cell!.Time is null)).Reverse())
        {
            // Of numbers such as 3 or 5, something fits by accident.
            if (result.Cells.Any(cell => cell!.Unit > Math.Abs(cell.Value) * 0.04) || result.Cells.Select(cell => cell!.Value).Distinct().Count() < 3) continue;
            foreach (var first in numbers.Where(entry => entry.Column != result.Column))
            foreach (var second in numbers.Where(entry => entry.Column != result.Column && entry.Column != first.Column))
            foreach (var relation in Relations.Where(relation => !relation.EitherWay || first.Column < second.Column))
            foreach (var (factor, timeSum) in first.Cells[0]!.Time is null && second.Cells[0]!.Time is null ? TimeScales.Take(1) : TimeScales)
            {
                double Scaled(Quantity cell) => cell.Time is null ? cell.Value : cell.Value * factor;
                string InSum(Quantity cell) => cell.Time is null ? cell.Value.ToString("0.############", CultureInfo.InvariantCulture) : timeSum(cell.Time);
                var worked = data.Select((_, row) => relation.Work(Scaled(first.Cells[row]!), Scaled(second.Cells[row]!))).ToList();
                var odd = Enumerable.Range(0, data.Count).Where(row => !Fits(result.Cells[row]!, worked[row])).ToList();
                if (odd.Count == 0) return null;
                if (odd.Count * 4 > data.Count || data.Count - odd.Count < 3 || odd.Any(row => !double.IsFinite(worked[row]))) continue;
                var at = odd[0];
                var (a, b, has) = (first.Cells[at]!, second.Cells[at]!, result.Cells[at]!);
                var sum = relation.Sum(InSum(a), InSum(b));
                return $"ODD ROW: in {(odd.Count == 1 ? "every other row" : "most rows")} {columns[result.Column]} is {string.Format(CultureInfo.InvariantCulture, relation.Words, columns[first.Column], columns[second.Column])}, " +
                       $"but {data[at][0]} has {has.Written}, and {sum} comes to {worked[at].ToString("F" + Places(has.Unit), CultureInfo.InvariantCulture)}. " +
                       $"One of the values in that row is wrong. Work out {sum} once more, and then everything that was worked out with {has.Written}, such as an average.";
            }
        }
        return null;
    }

    private static readonly Regex AsksAverage = new(@"\b(?:average|mean)\b(?<what>[^,;.:\r\n]{0,60})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Figure = new(@"(?<![\w.,])[-+]?\d+(?:\.\d+)?(?![\w]|[.,]\d)", RegexOptions.Compiled);
    private static readonly Regex FigureAlone = new(@"^\W*[-+]?\d+(?:\.\d+)?\s*(?:[\p{L}%°][\p{L}\d²³°/ .]{0,24})?$", RegexOptions.Compiled);

    /// <summary>
    /// Where a file gives another average than the column of the run's table has, or null.
    /// Once a wrong row is corrected, the average that was worked out with it is still there.
    /// </summary>
    internal static string? WrongAverage(string? text, string fileName, string? goal, IReadOnlyList<OutputFile> files)
    {
        if (string.IsNullOrWhiteSpace(text) || SavedFileCheck.StepAbout(goal, fileName, AsksAverage) is not { } step) return null;
        var what = AsksAverage.Match(step).Groups["what"].Value.Trim();
        foreach (var file in files.Where(file => !Path.GetFileName(file.Path).Equals(fileName, StringComparison.OrdinalIgnoreCase)))
        {
            if (SavedFileCheck.NamedTable(file.Text) is not { } table || table.Data.Count < 3) continue;
            if (SavedFileCheck.ColumnMeant(step, what, table.Columns, table.Data) is not { } column) continue;
            var cells = table.Data.Select(row => Read(row[column])).ToList();
            if (cells.Any(cell => cell is null || cell.Time is not null)) continue;
            var mean = cells.Average(cell => cell!.Value);

            var lines = text.Split('\n').Select(line => line.Trim()).ToList();
            var said = lines.Where(line => AsksAverage.IsMatch(line)).DefaultIfEmpty(null).Any(line => line is not null)
                ? lines.Where(line => AsksAverage.IsMatch(line)).ToList()
                : lines.Where(line => FigureAlone.IsMatch(line)).ToList();
            var figures = said.SelectMany(line => Figure.Matches(line)).Select(match => Read(match.Value)).Where(figure => figure is not null).Select(figure => figure!).ToList();
            // An average of values that were not rounded can differ in its last place.
            if (figures.Any(figure => Math.Abs(figure.Value - mean) <= figure.Unit * 1.0001)) return null;
            var near = figures.Where(figure => figure.Unit < 1 && Math.Abs(figure.Value - mean) <= Math.Abs(mean) * 0.1).OrderBy(figure => Math.Abs(figure.Value - mean)).FirstOrDefault();
            if (near is null) return null;
            return $"WRONG AVERAGE: the {table.Data.Count} values of {table.Columns[column]} in {Path.GetFileName(file.Path)} have an average of {mean.ToString("F" + Places(near.Unit), CultureInfo.InvariantCulture)}, but {fileName} says {near.Written}. " +
                   "Work the average out again from the values in that file.";
        }
        return null;
    }

    // Rounded, or cut off after its last place.
    private static bool Fits(Quantity result, double worked) =>
        double.IsFinite(worked) && (Math.Abs(result.Value - worked) <= result.Unit * 0.5001
            || (Math.Abs(worked) >= Math.Abs(result.Value) && Math.Abs(worked) - Math.Abs(result.Value) < result.Unit && Math.Sign(worked) == Math.Sign(result.Value)));

    private static int Places(double unit) => unit >= 1 ? 0 : (int)Math.Round(-Math.Log10(unit));

    private static Quantity? Read(string cell)
    {
        cell = cell.Trim();
        var time = Clock.Match(cell) is { Success: true } clock ? clock : cell.Any(char.IsAsciiDigit) ? Words.Match(cell) : Match.Empty;
        // "5 m" may be metres, so a length of time needs two of its parts or one spelled out.
        if (time.Success && (new[] { "h", "m", "s" }.Count(part => time.Groups[part].Success) >= 2 || Regex.IsMatch(cell, "hour|minute|second|min|sec|hr", RegexOptions.IgnoreCase)))
        {
            string Part(string name) => time.Groups[name].Success ? time.Groups[name].Value.TrimStart('0') is { Length: > 0 } digits && !digits.StartsWith('.') ? digits : "0" : "0";
            var parts = new[] { Part("h"), Part("m"), Part("s") };
            var values = parts.Select(part => double.Parse(part, CultureInfo.InvariantCulture)).ToArray();
            return new Quantity(values[0] + (values[1] / 60) + (values[2] / 3600), 0, cell, parts);
        }
        if (Plain.Match(cell) is not { Success: true } plain) return null;
        var written = plain.Groups["number"].Value.Replace(",", string.Empty);
        if (!double.TryParse(written, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number)) return null;
        var point = written.IndexOf('.');
        return new Quantity(number, point < 0 ? 1 : Math.Pow(10, point + 1 - written.Length), cell, null);
    }
}
