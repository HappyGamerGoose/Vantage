// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/TableTotals.cs
//
// What the columns of the run's own tables add up to. A task wanted the totals of
// a table the run had just written. The model gave 13545 where the rows add up to
// 21152, and the right total of another column was refused like the wrong one,
// since neither stood on any page. Adding up a column needs no judgement.

using System.Globalization;
using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal static class TableTotals
{
    /// <param name="Seconds">The total of a column of times such as 54:20:53; null when it holds numbers.</param>
    internal sealed record Total(string File, string Column, decimal Sum, int? Seconds)
    {
        public string Written => Seconds is { } seconds ? PageTimes.AsClock(seconds) : Sum.ToString("0.############", CultureInfo.InvariantCulture);
    }

    private const int MaxTold = 8;
    private static readonly Regex Asks = new(
        @"\b(?:totals?|sums?|altogether|combined|in\s+all|all\s+together)\b|\badd(?:ed|ing|s)?\b[^.;!?]{0,60}\b(?:up|together)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // What numbers its rows is not to be added up.
    private static readonly Regex Counts = new(@"^(?:#|no\.?|nr\.?|rank(?:ing)?|place|position|year|id)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Whether the task asks for something to be added up.</summary>
    public static bool AreAsked(string? goal) => goal is not null && Asks.IsMatch(goal);

    /// <summary>The total of every column that holds nothing but numbers, or nothing but times.</summary>
    public static List<Total> Of(IReadOnlyList<OutputFile> files)
    {
        var totals = new List<Total>();
        foreach (var file in files)
        {
            if (SavedFileCheck.NamedTable(file.Text) is not { } table) continue;
            for (var column = 0; column < table.Columns.Length; column++)
            {
                if (Counts.IsMatch(table.Columns[column])) continue;
                var cells = table.Data.Select(row => row[column]).ToList();
                var times = cells.Select(PageTimes.ClockSeconds).ToList();
                if (times.All(time => time is not null))
                {
                    totals.Add(new Total(Path.GetFileName(file.Path), table.Columns[column], 0, times.Sum(time => time!.Value)));
                    continue;
                }
                var numbers = cells.Select(cell => decimal.TryParse(cell, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : (decimal?)null).ToList();
                if (numbers.All(number => number is not null)) totals.Add(new Total(Path.GetFileName(file.Path), table.Columns[column], numbers.Sum(number => number!.Value), null));
            }
        }
        return totals;
    }

    /// <summary>The totals, for a model that has just sent another number, or null when there are none.</summary>
    public static string? Told(IReadOnlyList<Total> totals)
    {
        if (totals.Count == 0) return null;
        var files = totals.Take(MaxTold).GroupBy(total => total.File).Select(file => $"{file.Key}: {string.Join(", ", file.Select(total => $"{total.Column} {total.Written}"))}");
        return $"The computer added up the columns of your tables. {string.Join(". ", files)}. If you mean one of these totals, take it from here. ";
    }
}
