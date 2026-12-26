// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/PageTimes.cs
//
// Lengths of time on a page, and what is left of one without the part the task
// leaves out. A page gave 19 hours, 7 minutes, 53 seconds and under it the four
// parts that add up to it. The task wanted it without one of them. The model noted
// the whole as "excluding" that part, and every check after that found its own
// numbers in good order. Adding up the parts needs no judgement, so it is done here.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal sealed class PageTimes
{
    /// <param name="Name">The page's name without the site, such as "Apollo 15".</param>
    /// <param name="Seconds">What is left of the total without the part.</param>
    internal sealed record LeftOut(string Page, string Name, string Total, int TotalSeconds, string Label, string Part, int PartSeconds)
    {
        public int Seconds => TotalSeconds - PartSeconds;
    }

    private const int MaxParts = 8;
    private const int MaxFound = 12;
    private const int MaxTimes = 400;
    private const int MaxPages = 40;

    private static readonly Regex Time = new(
        @"(?<![\w.:,/])(?<!\bdays?[,\s]{1,3}(?:and\s)?)(?:(?<h>\d{1,4})\s?(?:hours?|hrs?|h)\b(?:[,\s]\s?(?:and\s)?(?<m>\d{1,2})\s?(?:minutes?|mins?|m)\b)?|(?<m>\d{1,3})\s?(?:minutes?|mins?)\b)(?:[,\s]\s?(?:and\s)?(?<s>\d{1,2})\s?(?:seconds?|secs?|s)\b)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // "8 days, 21 hours, 17 minutes, 39 seconds". A part that is nought is often left out.
    private static readonly Regex WithDays = new(
        @"(?<![\w.:,/])(?<d>\d{1,4})\s?(?:days?|d)\b(?:[,\s]{1,2}(?:and\s)?(?<h>\d{1,2})\s?(?:hours?|hrs?|h)\b)?(?:[,\s]{1,2}(?:and\s)?(?<m>\d{1,2})\s?(?:minutes?|mins?|m)\b)?(?:[,\s]{1,2}(?:and\s)?(?<s>\d{1,2})\s?(?:seconds?|secs?|s)\b)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Clock = new(@"^(?<h>\d{1,4}):(?<m>[0-5]\d):(?<s>[0-5]\d)$", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"[\s\uFFFC]+", RegexOptions.Compiled);
    private static readonly Regex Reference = new(@"\[[^\]\s]{1,8}\]", RegexOptions.Compiled);
    // What stands between two parts is the name of the second.
    private static readonly Regex PartName = new(@"^[\p{L}\d][\p{L}\d .\-–'’()/]{0,38}?\s?[:–-]?$", RegexOptions.Compiled);
    private static readonly Regex LeavingOut = new(
        @"\b(?:leav(?:e|es|ing)\s+out|exclud(?:e|es|ing)|without|except(?:\s+for)?|omit(?:s|ting)?|ignor(?:e|es|ing)|skip(?:s|ping)?|not\s+(?:count(?:ing)?|includ(?:e|ing)))\b(?<what>[^.!?\r\n]*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PieceEnd = new(@"[,;:]|\band\b|\bor\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // "Spacewalks that were not on the surface" leaves out everything but the surface.
    private static readonly Regex TurnsRound = new(@"\b(?:not|never|only|other\s+than)\b|n['’]t\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Hyphen = new(@"(?<=\p{L})[-‐‑–](?=\p{L})", RegexOptions.Compiled);
    private static readonly Regex Word = new(@"\p{L}+", RegexOptions.Compiled);
    private static readonly Regex Digits = new(@"\d+", RegexOptions.Compiled);
    private static readonly Regex WantsSeconds = new(@"\bseconds?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // They say where a part stands, not what it is.
    private static readonly HashSet<string> Places = new(StringComparer.OrdinalIgnoreCase)
    {
        "first", "second", "third", "fourth", "fifth", "sixth", "seventh", "last", "total", "other", "others", "time", "duration", "part", "with", "from", "this", "that",
    };

    private readonly List<LeftOut> _found = new();
    private readonly Dictionary<string, Dictionary<int, string>> _times = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<int, string>> _withDays = new(StringComparer.Ordinal);
    private string _goal = string.Empty;

    /// <summary>Totals read in this run that still hold what the task leaves out.</summary>
    public IReadOnlyList<LeftOut> Found => _found;

    /// <summary>Takes in the whole text of a page.</summary>
    public void Note(string page, string text, string goal)
    {
        _goal = goal;
        foreach (var found in Find(page, text, goal))
        {
            _found.RemoveAll(held => held.Page == found.Page && held.TotalSeconds == found.TotalSeconds);
            _found.Add(found);
            if (_found.Count > MaxFound) _found.RemoveAt(0);
        }
        if (_withDays.ContainsKey(page) || _withDays.Count < MaxPages)
        {
            if (!_withDays.TryGetValue(page, out var withDays)) _withDays[page] = withDays = new Dictionary<int, string>();
            foreach (Match match in WithDays.Matches(Spaces.Replace(text, " ")))
                if ((match.Groups["h"].Success || match.Groups["m"].Success || match.Groups["s"].Success) && withDays.Count < MaxTimes) withDays.TryAdd(Seconds(match), match.Value);
        }
        if (!_times.TryGetValue(page, out var times))
        {
            if (_times.Count == MaxPages) return;
            _times[page] = times = new Dictionary<int, string>();
        }
        foreach (Match match in Time.Matches(Spaces.Replace(text, " ")))
            if (match.Groups["h"].Success && match.Groups["s"].Success && times.Count < MaxTimes) times.TryAdd(Seconds(match), match.Value);
    }

    /// <summary>
    /// Whether a length of time was read in this run, however the page writes it. Days had been
    /// turned into hours as the task wanted, and 213:17:39 was refused three times because no
    /// page says 213.
    /// </summary>
    /// <param name="exact">False when the seconds were left out.</param>
    public bool WasRead(int seconds, bool exact) =>
        _times.Values.Concat(_withDays.Values).Any(page => exact ? page.ContainsKey(seconds) : page.Keys.Any(read => read / 60 == seconds / 60 || (read + 30) / 60 == seconds / 60));

    /// <summary>The time with days that was meant by a number of hours no page gives, as the task wants it written, or null.</summary>
    /// <param name="line">The line it was typed in, which may name the page.</param>
    public string? InHours(int hours, string line)
    {
        var all = _withDays.SelectMany(page => page.Value.Select(time => (Page: page.Key, Time: time))).ToList();
        var meant = all.Where(entry => entry.Time.Key / 3600 == hours).ToList();
        if (meant.Count == 0) meant = all.Where(entry => HasName(line, ShortName(entry.Page))).ToList();
        return meant.Select(entry => entry.Time.Key).Distinct().Count() == 1
            ? $"\"{meant[0].Time.Value}\" on \"{meant[0].Page}\" is {AsClock(meant[0].Time.Key)} in hours. " : null;
    }

    /// <summary>Every total on the page whose parts stand under it and add up to it to the second, when one of them is left out of the task.</summary>
    internal static List<LeftOut> Find(string page, string text, string? goal)
    {
        var found = new List<LeftOut>();
        var unwanted = Unwanted(goal, page);
        if (unwanted.Count == 0) return found;
        var clean = Reference.Replace(Spaces.Replace(text, " "), " ");
        var times = Time.Matches(clean).Take(MaxTimes).ToList();
        for (var total = 0; total + 2 < times.Count; total++)
        {
            var wanted = Seconds(times[total]);
            var sum = 0;
            for (var part = total + 1; part < times.Count && part <= total + MaxParts; part++)
            {
                if (!PartName.IsMatch(Name(clean, times, part))) break;
                sum += Seconds(times[part]);
                if (sum > wanted) break;
                if (sum < wanted || part == total + 1) continue;
                var left = Enumerable.Range(total + 1, part - total).Where(at => IsNamed(Name(clean, times, at), unwanted)).ToList();
                if (left.Count == 1)
                    found.Add(new LeftOut(page, ShortName(page), times[total].Value, wanted, Name(clean, times, left[0]).TrimEnd(':', '-', '–', ' '), times[left[0]].Value, Seconds(times[left[0]])));
                break;
            }
        }
        return found;
    }

    /// <summary>What to tell the model, which gets it with the text it has read.</summary>
    public string PromptBlock()
    {
        if (_found.Count == 0) return string.Empty;
        var block = new StringBuilder("WITHOUT_WHAT_THE_TASK_LEAVES_OUT (worked out by the computer from the times on the page, so take these):");
        foreach (var found in _found)
            block.Append($"\n  - {found.Name}: {Written(found.Seconds)}, which is {InSum(found.Seconds)} hours. The page's {found.Total} still includes {found.Label}, {found.Part}.");
        return block.ToString();
    }

    /// <summary>The same for the checker, on the page it is about.</summary>
    public string? OnPage(string page)
    {
        var lines = _found.Where(found => found.Page == page)
            .Select(found => $"(Counted by the computer: {found.Total} still includes {found.Label}, {found.Part}. Without it: {Written(found.Seconds)}.)").ToList();
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>A sum that works with a total the task wants without one of its parts, or null.</summary>
    public string? WrongSum(IEnumerable<string> sums)
    {
        foreach (var sum in sums)
        {
            var plain = Spaces.Replace(sum, string.Empty);
            foreach (var found in _found)
            {
                // Taking the part away in the same sum is right too.
                if (!Holds(plain, found.TotalSeconds) || Holds(plain[(plain.IndexOf('-') + 1)..], found.PartSeconds) && plain.Contains('-')) continue;
                return $"STILL INCLUDED: {sum} works with {found.Total}, which still includes {found.Label}, {found.Part}, on \"{found.Page}\". The task leaves that out. " +
                       $"Without it the time is {Written(found.Seconds)}, so put {InSum(found.Seconds)} in that sum.";
            }
        }
        return null;
    }

    /// <summary>The rows of a table with a total that still holds what is left out, or with less of a time than its page gives. Null when there are none.</summary>
    public string? WrongTime(string? text)
    {
        // All at once: each time a file is held back costs a whole reply.
        var wrong = new List<string>();
        foreach (var (name, cell, seconds) in TimesIn(text))
        {
            if (_found.FirstOrDefault(found => found.TotalSeconds == seconds && (SameName(found.Name, name) || seconds % 60 != 0)) is { } still)
            {
                wrong.Insert(0, $"STILL INCLUDED: {name} has {cell}, which still includes {still.Label}, {still.Part}. The task leaves that out, so the time is {Written(still.Seconds)}. " +
                       $"Work out what depends on it in that row with {InSum(still.Seconds)}, and then everything that was worked out with that, such as an average.");
                continue;
            }
            if (seconds % 60 != 0 || seconds < 3600 || Time.Match(cell).Groups["s"].Success || cell.Contains(':') || !WantsSeconds.IsMatch(_goal)) continue;
            var exact = _times.Where(page => SameName(ShortName(page.Key), name)).SelectMany(page => page.Value.Where(time => time.Key > seconds && time.Key < seconds + 60).Select(time => (Page: page.Key, Time: time))).ToList();
            if (exact.Select(entry => entry.Time.Key).Distinct().Count() == 1)
                wrong.Add($"LESS EXACT: {name} has {cell}, but \"{exact[0].Page}\" gives {exact[0].Time.Value}. Write the whole time, and work out what depends on it in that row with {InSum(exact[0].Time.Key)}.");
        }
        return wrong.Count == 0 ? null : string.Join(" ", wrong);
    }

    /// <summary>What a table has right about this, for the checker, or null.</summary>
    public string? RightTime(string? text)
    {
        var right = TimesIn(text).SelectMany(row => _found.Where(found => found.Seconds == row.Seconds && SameName(found.Name, row.Name)).Select(found => $"the time of {row.Name} leaves out {found.Label}, as the task wants")).Distinct().ToList();
        return right.Count == 0 ? null : string.Join(", and ", right);
    }

    internal static string Written(int seconds)
    {
        var parts = new[] { (seconds / 3600, "hour"), (seconds / 60 % 60, "minute"), (seconds % 60, "second") }.Where((part, at) => part.Item1 > 0 || at == 1 && seconds >= 3600 && seconds % 60 > 0)
            .Select(part => $"{part.Item1} {part.Item2}{(part.Item1 == 1 ? "" : "s")}").ToList();
        return parts.Count == 0 ? "0 seconds" : string.Join(", ", parts);
    }

    /// <summary>Hours, minutes and seconds with colons, and as many hours as there are.</summary>
    internal static string AsClock(int seconds) => $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}";

    /// <summary>The seconds in a cell such as 54:20:53, or null when it is none.</summary>
    internal static int? ClockSeconds(string cell) => Clock.Match(cell.Trim()) is { Success: true } clock ? Seconds(clock) : null;

    internal static string InSum(int seconds) =>
        (seconds % 3600) switch
        {
            0 => $"{seconds / 3600}",
            _ when seconds % 60 == 0 => $"({seconds / 3600}+{seconds / 60 % 60}/60)",
            _ => $"({seconds / 3600}+{seconds / 60 % 60}/60+{seconds % 60}/3600)",
        };

    /// <summary>The page's name without the site: "Apollo 15" for "Apollo 15 - Wikipedia".</summary>
    internal static string ShortName(string page)
    {
        var end = page.IndexOf(" - ", StringComparison.Ordinal);
        return (end > 0 ? page[..end] : page).Trim();
    }

    /// <summary>Whether a text has this name in it as whole words: "Apollo 1" is not in "Apollo 15".</summary>
    internal static bool HasName(string text, string name) =>
        name.Length > 0 && Regex.IsMatch(text, $@"(?<!\w){Regex.Escape(name)}(?!\w)", RegexOptions.IgnoreCase);

    private static bool SameName(string page, string row) => row.Any(char.IsLetter) && (HasName(page, row) || HasName(row, page));

    private static IEnumerable<(string Name, string Cell, int Seconds)> TimesIn(string? text)
    {
        if (SavedFileCheck.NamedTable(text) is not { } table) yield break;
        foreach (var row in table.Data)
        foreach (var cell in row.Skip(1).Select(cell => cell.Trim()))
        {
            var match = Clock.Match(cell) is { Success: true } clock ? clock : Time.Match(cell);
            if (match.Success && match.Length == cell.Length) yield return (row[0].Trim(), cell, Seconds(match));
        }
    }

    // The three ways to put a length of time into a sum.
    private static bool Holds(string sum, int seconds)
    {
        var (h, m, s) = (seconds / 3600, seconds / 60 % 60, seconds % 60);
        var hours = h == 0 ? "" : $@"{h}\+";
        var ways = new[]
        {
            hours + $"{m}/60" + (s == 0 ? "" : $@"[+-]{s}/3600"),
            (h == 0 ? "" : $@"{h}\*60\+") + $"{m}" + (s == 0 ? "" : $@"[+-]{s}/60"),
            (h == 0 ? "" : $@"{h}\*3600\+") + $@"{m}\*60" + (s == 0 ? "" : $@"[+-]{s}"),
        };
        return ways.Any(way => Regex.IsMatch(sum, $@"(?<![\d.]){way}(?![\d.])"));
    }

    // From the end of the time before it to this one.
    private static string Name(string text, List<Match> times, int at)
    {
        var from = times[at - 1].Index + times[at - 1].Length;
        return text[from..times[at].Index].Trim(' ', ',', ';', '•', '·', '|');
    }

    /// <summary>The words for what the task leaves out, with "stand-up" and "stand up" as one word too.</summary>
    private static HashSet<string> Unwanted(string? goal, string page)
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var number = Digits.Match(ShortName(page)).Value;
        foreach (Match clause in LeavingOut.Matches(goal ?? string.Empty))
        foreach (var piece in PieceEnd.Split(clause.Groups["what"].Value))
        {
            if (TurnsRound.IsMatch(piece)) continue;
            // "For Apollo 15 also the stand-up" says nothing about Apollo 14.
            var numbers = Digits.Matches(piece).Select(match => match.Value).ToList();
            if (number.Length > 0 && numbers.Count > 0 && !numbers.Contains(number)) continue;
            var said = Word.Matches(Hyphen.Replace(piece, string.Empty)).Select(match => match.Value).ToList();
            words.UnionWith(said);
            words.UnionWith(said.Zip(said.Skip(1), (one, next) => one + next));
        }
        return words;
    }

    private static bool IsNamed(string name, HashSet<string> unwanted)
    {
        var telling = Word.Matches(Hyphen.Replace(name, string.Empty)).Select(match => match.Value).Where(word => word.Length >= 4 && !Places.Contains(word)).ToList();
        return telling.Count > 0 && telling.All(unwanted.Contains);
    }

    private static int Seconds(Match time)
    {
        int Part(string name) => time.Groups[name].Success ? int.Parse(time.Groups[name].Value, CultureInfo.InvariantCulture) : 0;
        return Part("d") * 86400 + Part("h") * 3600 + Part("m") * 60 + Part("s");
    }
}
