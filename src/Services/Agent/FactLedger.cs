// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/FactLedger.cs
//
// Keeps what has really been read, and refuses numbers that have no source.
// Real runs read figures correctly and lost them, or misread them from a shrunken
// screenshot, and then typed the wrong number and reported success. A model's own
// word proves nothing, so only text Vantage itself read counts as a source: the
// read_text action, command output, the current control names and the task.

using System.Text;
using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal sealed class FactLedger
{
    private const int MaxNotes = 40;
    private const int MaxNoteLength = 240;
    private const int MaxExcerptsPerPage = 12;
    // Of a page read before, this many passages stay when it is read again.
    private const int MaxEarlierExcerpts = 4;
    // A word that was looked for counts as much as this many figures.
    private const int WordWeight = 10;
    private const int MaxExcerptLength = 420;
    // A heading with its table is one long passage. The few with the most figures stay whole.
    private const int MaxLongExcerpts = 5;
    private const int MinValueDigits = 3;
    private const int MinNoisyDecimals = 9;
    private const decimal NoiseTolerance = 0.000000001m;

    private static readonly Regex UrlOrPath = new(@"\S*(?:://|[\\/])\S*", RegexOptions.Compiled);
    // "599.1m" is 599.1 with its unit. It was read as 599, which no page had shown, so
    // a correct report was refused four times and called doubtful.
    private const string Unit =
        @"(?:(?:km|cm|mm|nm|m|mi|ft|in|yd)[23]?|sqm|sqft|ha|kg|mg|g|lbs?|oz|ml|l|[KMGTP]i?B|[KMG]?Hz|[KMG]?Wh?|px|pt|ms)";
    private static readonly Regex Number = new(@"(?<![\w.])\d[\d,]*(?:\.\d+)?(?!\.?\d)(?=" + Unit + @"?(?!\w))", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // Memory, storage and clock speeds are short numbers that are easy to make up: a
    // run wrote "16 GB RAM" for a PC with 24 and never opened Settings.
    private static readonly Regex Measure = new(
        @"(?<![\w.,])(?<number>\d[\d,]*(?:\.\d+)?)[ \u00A0\u202F]?(?<unit>[KMGTP]i?B|[KMG]?Hz)(?!\w)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // A sum such as 1500000/601= is no path. Taken for one, its numbers were never
    // checked: a floor area no page had shown went into Calculator, and Calculator
    // showing it back then made it count as read.
    private static readonly Regex Sum = new(
        @"^[(+\-]*\d[\d,]*(?:\.\d+)?[)%]*(?:[+\-*/×÷^][(+\-]*\d[\d,]*(?:\.\d+)?[)%]*)+=?$", RegexOptions.Compiled);
    // 1,234,567 and, as in India, 12,34,567.
    private static readonly Regex Grouped = new(@"^(?:\d{1,3}(?:,\d{3})+|\d{1,2}(?:,\d{2})+,\d{3})(?:\.\d+)?$", RegexOptions.Compiled);
    private static readonly Regex Year = new(@"^(19|20)\d\d$", RegexOptions.Compiled);
    // What Calculator says a sum comes to, in its display and in its history.
    private static readonly Regex Answer = new(@"(?:=|\bDisplay is)\s*(?<number>\d[\d,]*(?:\.\d+)?)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WantsWhole = new(
        @"\bwhole\s+(?:numbers?|met(?:re|er)s?|feet|kilomet(?:re|er)s?|km|percent|kilograms?|kg)\b|\bnearest\s+(?:whole|integer|met(?:re|er)|foot|kilomet(?:re|er)|km|percent|kilogram|kg)\b|\b(?:no|without|zero|0)\s+decimals?\b|\bintegers?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // Hours past 99, as they come from days: 213:17:39, or 213 hours, 17 minutes, 39 seconds.
    private static readonly Regex ManyHours = new(
        @"(?<![\d:.])(?<h>\d{3,5})(?::(?<m>[0-5]\d)(?::(?<s>[0-5]\d))?(?![\d:])|\s?(?:hours?|hrs?|h)\b[,\s]{1,2}(?:and\s)?(?<m>\d{1,2})\s?(?:minutes?|mins?|m)\b(?:[,\s]{1,2}(?:and\s)?(?<s>\d{1,2})\s?(?:seconds?|secs?|s)\b)?)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex BrowserSuffix = new(
        @"(?:\s+and \d+ more pages?)?(?:\s+-\s+(?:Personal|Work|Profile \d+))?\s+[-–—]\s+(?:Microsoft Edge|Google Chrome|Mozilla Firefox(?: Private Browsing)?|Chromium|Brave|Vivaldi|Opera|LibreWolf)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <param name="Weight">How much would be lost with it: the words that were looked for and the figures that no weightier passage of the same reading has.</param>
    private sealed record ReadExcerpt(string Page, string Text, int Weight, int Reading);

    private readonly List<string> _notes = new();
    private readonly List<ReadExcerpt> _read = new();
    private int _reading;

    /// <summary>The user's task, which can ask for whole numbers or for totals.</summary>
    public string Goal { get; set; } = string.Empty;

    /// <summary>The lengths of time on the pages, and what is left of them without what the task leaves out.</summary>
    public PageTimes Times { get; } = new();

    // A long task reads more than the prompt can show. Five articles once pushed
    // out the first one's figures before they were typed, so correct values were
    // refused and read again until the run gave up. What was read stays a source.
    private readonly HashSet<string> _readValues = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _typedUnconfirmed = new(StringComparer.Ordinal);
    private readonly List<(string Page, List<string> Passages)> _pages = new();
    private const int MaxPages = 12;
    private bool _readingUnavailable;

    public IReadOnlyList<string> Notes => _notes;

    /// <summary>
    /// Numbers of three or more digits as written, keyed by their digits alone.
    /// A plain year is left out: it is usually context rather than data, and
    /// demanding a source for it would stop ordinary tasks.
    /// </summary>
    internal static Dictionary<string, string> ExtractValues(string? text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text)) return values;
        foreach (Match match in Number.Matches(WithoutPaths(text)))
        foreach (var written in SplitColumns(match.Value.TrimEnd(',')))
        {
            var key = written.Replace(",", string.Empty);
            if (IsChecked(key)) values[Canonical(key)] = written;
        }
        foreach (Match match in Measure.Matches(text))
        {
            // A longer number is in the list already, whatever its unit.
            if (!IsChecked(match.Groups["number"].Value.Replace(",", string.Empty))) values[MeasureKey(match)] = match.Value;
        }
        return values;
    }

    /// <summary>The values in text that was read. "24.0 GB" there also stands for a typed 24 GB.</summary>
    private static IEnumerable<string> ReadValues(string? text) =>
        string.IsNullOrEmpty(text) ? Array.Empty<string>() : ExtractValues(text).Keys.Concat(Measure.Matches(text).Select(MeasureKey))
            .Concat(PerNumber.Matches(text).Select(match => Canonical(match.Groups["number"].Value.Replace(",", string.Empty))));

    // "seconds/3600" in a task looks like a path, so the 3600 the user had written was
    // refused as made up, and six sums meant for Calculator went to PowerShell.
    private static readonly Regex PerNumber = new(@"(?<!\S)\(*\p{L}+/(?<number>\d[\d,]*(?:\.\d+)?)(?=[)\].,;:]*(?:\s|$))", RegexOptions.Compiled);

    // What units are made of is no finding: seconds in an hour, minutes and seconds in a day, percent and thousands.
    private static readonly HashSet<string> UnitFactors = new(StringComparer.Ordinal) { "3600", "1440", "86400", "100", "1000", "10000", "100000", "1000000" };

    // "16 GB", "16.0GB" and "16 GiB" are one value.
    private static string MeasureKey(Match match) =>
        Canonical(match.Groups["number"].Value.Replace(",", string.Empty)) + " " + match.Groups["unit"].Value.ToUpperInvariant().Replace("IB", "B");

    /// <summary>
    /// True when a size was read in this unit or worked out by a command, whole or
    /// rounded: 23.6 GB usable is a PC with 24 GB.
    /// </summary>
    private bool IsKnownMeasure(string key, IEnumerable<string> sources)
    {
        if (key.IndexOf(' ') is not (> 0 and var space)) return false;
        var unit = key[space..];
        return sources.Where(source => source.EndsWith(unit, StringComparison.Ordinal)).Select(source => source[..^unit.Length])
            .Concat(_outputNumbers).Any(source => RoundsTo(source, key[..space]));
    }

    private static bool RoundsTo(string source, string typed)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        if (!decimal.TryParse(source, System.Globalization.NumberStyles.Float, culture, out var exact)
            || !decimal.TryParse(typed, System.Globalization.NumberStyles.Float, culture, out var shown)) return false;
        var decimals = typed.IndexOf('.') is >= 0 and var point ? typed.Length - point - 1 : 0;
        return decimals <= 10 && Math.Round(exact, decimals, MidpointRounding.AwayFromZero) == shown;
    }

    // Every number commands worked out, however short.
    private readonly HashSet<string> _outputNumbers = new(StringComparer.Ordinal);
    // Every answer Calculator gave.
    private readonly HashSet<string> _answers = new(StringComparer.Ordinal);

    private void NoteAnswers(string text, string? windowTitle)
    {
        if (!RequiredToolUse.IsCalculatorWindow(windowTitle)) return;
        _answers.UnionWith(Answer.Matches(text).Select(match => Canonical(match.Groups["number"].Value.Replace(",", string.Empty))));
    }

    /// <summary>
    /// The whole number a worked-out value rounds to. Calculator showed 42,338.0993 and the
    /// task wanted it rounded to a whole number, and 42338 was refused as made up.
    /// </summary>
    private static bool IsWholeOf(string typed, string source) =>
        !typed.Contains('.') && !typed.Contains(' ') && source.Contains('.')
        && decimal.TryParse(source, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var exact)
        && decimal.TryParse(typed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var shown)
        && (Math.Round(exact, 0, MidpointRounding.AwayFromZero) == shown || Math.Round(exact, 0, MidpointRounding.ToEven) == shown);

    // Without the times of a hundred hours and more that are known: the hours in them are on no page.
    private string WithoutKnownTimes(string text, IReadOnlyList<TableTotals.Total> totals) =>
        ManyHours.Replace(text, match => IsKnownTime(match, totals) ? "#" : match.Value);

    private bool IsKnownTime(Match time, IReadOnlyList<TableTotals.Total> totals)
    {
        var (seconds, exact) = (Seconds(time), time.Groups["s"].Success);
        if (Times.WasRead(seconds, exact) || totals.Any(total => total.Seconds is { } sum && (exact ? sum == seconds : sum / 60 == seconds / 60))) return true;
        // Worked out in hours, minutes or seconds.
        return exact && _answers.Concat(_outputNumbers).Any(source => decimal.TryParse(source, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
            && value < 100_000_000m && (value == seconds || Decimals(source) >= 2 && Math.Abs(value * 60 - seconds) < 1 || Decimals(source) >= 4 && Math.Abs(value * 3600 - seconds) < 1));
    }

    private static int Decimals(string number) => number.IndexOf('.') is >= 0 and var point ? number.Length - point - 1 : 0;

    private static int Seconds(Match time)
    {
        int Part(string name) => time.Groups[name].Success ? int.Parse(time.Groups[name].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
        return Part("h") * 3600 + Part("m") * 60 + Part("s");
    }

    /// <summary>What the computer knows about values it has just refused, for the refusal to say, or an empty text.</summary>
    /// <param name="totals">What the columns of the run's own tables add up to.</param>
    public string Hints(IReadOnlyList<string> blocked, AgentAction action, IReadOnlyList<TableTotals.Total> totals)
    {
        var typed = TypedText(action).ToList();
        var hints = new List<string>();
        foreach (var line in typed.SelectMany(text => text.Split('\n')))
        foreach (Match time in ManyHours.Matches(line))
            if (!IsKnownTime(time, totals) && Times.InHours(Seconds(time) / 3600, line) is { } inHours) hints.Add(inHours);
        foreach (var value in blocked.Select(value => value.Replace(",", string.Empty)))
        {
            if (!decimal.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var shown) || shown == 0) continue;
            var near = _answers.Concat(_outputNumbers).Where(source => source.Contains('.'))
                .Select(source => (Source: source, Known: decimal.TryParse(source, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var exact), Exact: exact))
                .Where(entry => entry.Known && Math.Abs(entry.Exact - shown) < shown / 1000).DistinctBy(entry => entry.Exact).ToList();
            if (near.Count == 1 && Decimals(value) <= 10)
                hints.Add($"{near[0].Source} was worked out, which is {Math.Round(near[0].Exact, Decimals(value), MidpointRounding.AwayFromZero).ToString($"F{Decimals(value)}", System.Globalization.CultureInfo.InvariantCulture)} when it is rounded, not {value}. ");
        }
        if (TableTotals.AreAsked(Goal) && !typed.Any(IsTable) && TableTotals.Told(totals) is { } told) hints.Add(told);
        return string.Concat(hints.Distinct());
    }

    // How a page looks is no finding. A report with every number right was refused twice for
    // the grey of its table lines, #999, and a chart is all sizes and positions.
    private static readonly Regex StyleSheet = new(@"<style\b[^>]*>.*?(?:</style\s*>|\z)", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex LayoutAttribute = new(
        @"(?<=<[A-Za-z][^<>]*\s)(?:style|width|height|x|y|x1|x2|y1|y2|cx|cy|r|rx|ry|dx|dy|viewBox|points|d|transform|fill|stroke|stop-color|stroke-width|stroke-dasharray|font-size|color|bgcolor|cellpadding|cellspacing)\s*=\s*(?:""[^""<>]*""|'[^'<>]*')",
        RegexOptions.Compiled);
    private static readonly Regex Colour = new(
        @"(?<=(?:color|background|border|outline|fill|stroke|shadow|gradient|--)[\w-]*\s*[:(][^;{}<>\r\n]{0,80})#(?:[0-9a-fA-F]{8}|[0-9a-fA-F]{6}|[0-9a-fA-F]{3,4})(?!\w)",
        RegexOptions.Compiled);

    /// <summary>A text without what only says how a web page looks: its colours, sizes and positions.</summary>
    internal static string WithoutLooks(string text) =>
        text.Contains('#') || text.Contains('<')
            ? Colour.Replace(LayoutAttribute.Replace(StyleSheet.Replace(text, string.Empty), string.Empty), string.Empty)
            : text;

    // Blanked rather than taken out, so that positions stay true.
    private static string WithoutPaths(string text) =>
        UrlOrPath.Replace(text, match => Sum.IsMatch(match.Value) ? match.Value : new string(' ', match.Length));

    private static bool IsChecked(string key) => key.Count(char.IsDigit) >= MinValueDigits && !Year.IsMatch(key);

    /// <summary>
    /// The numbers in digits joined by commas. In a table saved as text the commas
    /// stand between columns: 601,310638,516.9 was taken for one number nobody had
    /// read, so a correct table was refused four times and the run was stopped.
    /// </summary>
    private static string[] SplitColumns(string written) =>
        !written.Contains(',') || Grouped.IsMatch(written) ? new[] { written } : written.Split(',', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// True when digits joined by commas are columns that are all known. "Merdeka
    /// 118,678.9" looks like the number 118,678.9 and is a name and a height.
    /// </summary>
    private static bool AreKnownColumns(string written, bool inTable, Func<string, bool> known)
    {
        var parts = written.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;
        // fits[i]: the first i parts can be read as numbers that are all known.
        var fits = new bool[parts.Length + 1];
        fits[0] = true;
        for (var end = 1; end <= parts.Length; end++)
        {
            for (var start = 0; start < end && !fits[end]; start++)
            {
                if (!fits[start] || (start == 0 && end == parts.Length)) continue;
                var number = string.Join(',', parts[start..end]);
                if (end - start > 1 && !Grouped.IsMatch(number)) continue;
                var key = number.Replace(",", string.Empty);
                // 12,500 is not 12 and a 500 seen somewhere, unless it stands in a table.
                fits[end] = IsChecked(key) ? known(Canonical(key)) : inTable;
            }
        }
        return fits[parts.Length];
    }

    /// <summary>Two lines or more with the same number of commas, at least two in each.</summary>
    private static bool IsTable(string text) => text.Split('\n')
        .Select(line => line.Count(letter => letter == ','))
        .Where(commas => commas >= 2)
        .GroupBy(commas => commas)
        .Any(lines => lines.Count() >= 2);

    /// <summary>
    /// Command output without the numbers the command spelled out itself.
    /// Write-Output '1920 x 1200' proves nothing about the display, yet its
    /// output counted as a source, and a value nothing had read was typed. A
    /// number the command worked out, such as a rounded density, still counts.
    /// </summary>
    internal static string WithoutEchoedValues(string output, string? command)
    {
        var spelled = ExtractValues(command).Keys.Concat(NumbersIn(command)).ToHashSet(StringComparer.Ordinal);
        if (spelled.Count == 0) return output;
        output = Measure.Replace(output, match => spelled.Contains(MeasureKey(match)) ? "#" : match.Value);
        // Each number by itself: beside a computed one, a number the command
        // spelled out would otherwise pass as read.
        return Number.Replace(output, match =>
        {
            var written = match.Value.TrimEnd(',');
            var parts = SplitColumns(written).Select(part =>
                spelled.Contains(Canonical(part.Replace(",", string.Empty))) ? "#" : part);
            return string.Join(",", parts) + match.Value[written.Length..];
        });
    }

    private static IEnumerable<string> NumbersIn(string? text) =>
        Number.Matches(WithoutPaths(text ?? string.Empty)).SelectMany(match => SplitColumns(match.Value.TrimEnd(',')))
            .Select(written => Canonical(written.Replace(",", string.Empty)));

    /// <summary>Where each of those numbers stands in the text.</summary>
    internal static List<(int At, int Length)> ValuePositions(string text)
    {
        return Number.Matches(WithoutPaths(text))
            .Where(match => ExtractValues(match.Value).Count > 0)
            .Select(match => (match.Index, match.Value.TrimEnd(',').Length))
            .ToList();
    }

    // 237.860 and 237.86 are the same number.
    private static string Canonical(string digits) =>
        digits.Contains('.') ? digits.TrimEnd('0').TrimEnd('.') : digits;

    /// <summary>
    /// Floating-point output such as 237.860000000001 means 237.86, and refusing
    /// that once blocked a correct answer. Only true noise qualifies: the value
    /// must sit within a billionth of a shorter number, so 237.87 still fails.
    /// </summary>
    internal static string? WithoutFloatingPointNoise(string key)
    {
        var point = key.IndexOf('.');
        if (point < 0 || key.Length - point - 1 < MinNoisyDecimals) return null;
        if (!decimal.TryParse(key, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)) return null;
        for (var decimals = 0; decimals < MinNoisyDecimals; decimals++)
        {
            var rounded = Math.Round(value, decimals);
            if (Math.Abs(value - rounded) < NoiseTolerance)
                return Canonical(rounded.ToString($"F{decimals}", System.Globalization.CultureInfo.InvariantCulture));
        }
        return null;
    }

    /// <summary>
    /// True when <paramref name="typed"/> is <paramref name="source"/> rounded to
    /// fewer decimal places, either way a halfway value can go: PowerShell's
    /// [math]::Round rounds 12.25 to 12.2, most people to 12.3. A whole number
    /// does not count here, so 238 is still refused where a page says 237.86:
    /// only what was worked out, or a task that wants whole numbers, allows it.
    /// </summary>
    internal static bool IsRoundingOf(string typed, string source)
    {
        var point = typed.IndexOf('.');
        if (point < 0) return false;
        var decimals = typed.Length - point - 1;
        var sourcePoint = source.IndexOf('.');
        if (sourcePoint < 0 || source.Length - sourcePoint - 1 <= decimals) return false;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        if (!decimal.TryParse(typed, System.Globalization.NumberStyles.Float, culture, out var shown)
            || !decimal.TryParse(source, System.Globalization.NumberStyles.Float, culture, out var exact))
            return false;
        return Math.Round(exact, decimals, MidpointRounding.AwayFromZero) == shown
            || Math.Round(exact, decimals, MidpointRounding.ToEven) == shown;
    }

    /// <summary>Everything an action would type, including inside a batch.</summary>
    internal static IEnumerable<string> TypedText(AgentAction action)
    {
        switch (action.Action.Trim().ToLowerInvariant())
        {
            case "batch":
                foreach (var step in action.GetActionList("steps"))
                foreach (var text in TypedText(step))
                    yield return text;
                break;
            case "type" or "type_text" or "type_window_text" or "vantage_set_clipboard":
                if (action.GetString("text") is { Length: > 0 } typed) yield return typed;
                break;
            case "set_value":
                if (action.GetString("value") is { Length: > 0 } value) yield return value;
                break;
            case "done":
                // Telling the user a number is no safer than typing it.
                if (action.GetString("answer") is { Length: > 0 } answer) yield return answer;
                break;
            case ShellDialect.Action:
                // Writing a file from the shell is typing by another route.
                if (action.GetString("command") is { Length: > 0 } command && ShellDialect.WritesText.IsMatch(command)) yield return command;
                break;
        }
    }

    /// <summary>The page a window title names, without the browser's own words.</summary>
    internal static string PageLabel(string? windowTitle)
    {
        var title = (windowTitle ?? string.Empty).Replace("​", string.Empty).Trim();
        title = BrowserSuffix.Replace(title, string.Empty);
        return title.Length == 0 ? "this window" : title;
    }

    /// <summary>
    /// Text read from the window this turn: shown to the model, and a source.
    /// Returns how many passages have not been read before in this run.
    /// </summary>
    /// <param name="searches">The words that were looked for, so that the first place of each stays.</param>
    /// <param name="ownText">The window shows a file of this run, so a value that went into it without a source does not confirm itself.</param>
    public int RecordRead(IEnumerable<string> excerpts, string? windowTitle = null, IReadOnlyList<string>? searches = null, bool ownText = false)
    {
        var page = PageLabel(windowTitle);
        var added = 0;
        var passages = new List<string>();
        foreach (var excerpt in excerpts)
        {
            _readValues.UnionWith(ReadValues(excerpt).Where(key => !ownText || !_typedUnconfirmed.ContainsKey(key)));
            NoteAnswers(excerpt, windowTitle);
            if (_seen.Add($"{page}\n{excerpt}")) added++;
            passages.Add(excerpt.Length <= PageTextReader.LongestPassage ? excerpt : excerpt[..PageTextReader.LongestPassage]);
        }
        _reading++;
        if (!_searched.TryGetValue(page, out var words)) _searched[page] = words = new List<string>();
        words.AddRange((searches ?? Array.Empty<string>()).Select(search => search.Trim()).Where(search => search.Length > 0 && !words.Contains(search, StringComparer.OrdinalIgnoreCase)));
        foreach (var passage in passages)
        {
            // Reading a passage again makes it the newest, so it is the last to go.
            _read.RemoveAll(held => held.Page == page && (held.Text == passage || held.Reading != _reading && passage.StartsWith(held.Text, StringComparison.Ordinal)));
            _read.Add(new ReadExcerpt(page, passage, 0, _reading));
        }
        Join(page);
        Weigh(page, words);
        while (_read.Count(entry => entry.Text.Length > MaxExcerptLength) > MaxLongExcerpts) ShortenOne();

        // One long page must not push the other pages out of view. Six words on one page
        // gave 21 passages, and the first of them went: the only one with the figures.
        while (_read.Count(entry => entry.Page == page) > MaxExcerptsPerPage)
        {
            var (earlier, latest) = (_read.Count(entry => entry.Page == page && entry.Reading != _reading), _read.Count(entry => entry.Page == page && entry.Reading == _reading));
            var fromEarlier = earlier > 0 && (earlier > MaxEarlierExcerpts || latest <= MaxExcerptsPerPage - MaxEarlierExcerpts);
            DropLightest(entry => entry.Page == page && entry.Reading != _reading == fromEarlier);
        }
        while (_read.Count > 1 && _read.Sum(entry => entry.Text.Length) > Room)
        {
            // Not what was read just now: the model has not seen that yet.
            var earlier = _read.Where(entry => entry.Reading != _reading).ToList();
            if (earlier.Count == 0) break;
            // What says nothing that a weightier passage of its page does not say goes first,
            // and the best one of a page goes last.
            var best = earlier.GroupBy(entry => entry.Page).Select(entries => entries.MaxBy(entry => entry.Weight)!).ToHashSet(ReferenceEqualityComparer.Instance);
            var spare = earlier.Where(entry => !best.Contains(entry)).ToList();
            _read.Remove(spare.Count > 0 ? spare.MinBy(entry => entry.Weight)! : earlier[0]);
        }
        return added;
    }

    /// <summary>
    /// How many letters of what was read are kept in the prompt. Sixty passages were kept
    /// before, whichever they were: enough for the pages of twenty things, not of thirty.
    /// A run read all it needed in 11 steps and then opened the same pages 137 times more,
    /// each time for the values that had just been pushed out by the last ones.
    /// </summary>
    public int Room { get; set; } = SmallRoom;
    internal const int SmallRoom = 28_000;
    internal const int LargeRoom = 36_000;

    /// <summary>The room that a model with a context window of so many tokens has for it.</summary>
    internal static int RoomFor(int contextWindow) => contextWindow >= 60_000 ? LargeRoom : SmallRoom;

    // The words that were looked for on each page, in any reading of it.
    private readonly Dictionary<string, List<string>> _searched = new(StringComparer.Ordinal);

    private void DropLightest(Func<ReadExcerpt, bool> among) => _read.Remove(_read.Where(among).MinBy(entry => entry.Weight)!);

    // A long passage becomes what stands around the words it was found for. The first letters
    // of a page's text are its menus, and the year of a discovery was cut off behind them.
    // The one that loses the least goes first, so the table with all the rows stays whole for longest.
    private void ShortenOne()
    {
        var (_, at, text) = Enumerable.Range(0, _read.Count).Where(at => _read[at].Text.Length > MaxExcerptLength).Select(at =>
        {
            var words = _searched.GetValueOrDefault(_read[at].Page) ?? new List<string>();
            var shorter = Around(_read[at].Text, words);
            // What another passage of the page still says is not lost.
            var rest = string.Join("\n", _read.Where((entry, other) => other != at && entry.Page == _read[at].Page).Select(entry => entry.Text).Append(shorter));
            var lost = FiguresIn(_read[at].Text).Except(FiguresIn(rest)).Count() + WordWeight * words.Count(word => Has(_read[at].Text, word) && !Has(rest, word));
            return (Lost: (lost, _read[at].Reading), At: at, Text: shorter);
        }).MinBy(entry => entry.Lost);
        var page = _read[at].Page;
        _read[at] = _read[at] with { Text = text };
        // The others of its page may be the only ones now that say something it said.
        Weigh(page, _searched.GetValueOrDefault(page) ?? new List<string>());
    }

    private static bool Has(string text, string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);

    // Two passages of a page of which one ends where the other begins are one. Eleven rows
    // that were looked for by name gave the same table six times, each a row further down,
    // and that took the room of six other pages.
    private void Join(string page)
    {
        for (var again = true; again;)
        {
            again = false;
            var here = _read.Where(entry => entry.Page == page).ToList();
            foreach (var first in here)
            foreach (var second in here)
            {
                if (ReferenceEquals(first, second) || again || Joined(first.Text, second.Text) is not { Length: <= MaxJoinedLength } joined) continue;
                _read.Remove(first);
                _read.Remove(second);
                _read.Add(new ReadExcerpt(page, joined, 0, Math.Max(first.Reading, second.Reading)));
                again = true;
            }
        }
    }

    private const int MaxJoinedLength = 2_600;
    private const int MinOverlap = 60;

    /// <summary>The two as one text when the second begins inside the first and goes on after it, or null.</summary>
    internal static string? Joined(string first, string second)
    {
        if (second.Length < MinOverlap || first.Length < MinOverlap) return null;
        var at = first.IndexOf(second[..MinOverlap], StringComparison.Ordinal);
        return at >= 0 && second.StartsWith(first[at..], StringComparison.Ordinal) ? first[..at] + second : null;
    }

    /// <summary>The parts of a long passage that stand around these words, or its start when none is in it.</summary>
    internal static string Around(string text, IReadOnlyList<string> words)
    {
        if (text.Length <= MaxExcerptLength) return text;
        var places = words.Select(word => (At: BestPlace(text, word), word.Length)).Where(place => place.At >= 0).OrderBy(place => place.At).ToList();
        string Piece(int from, int to)
        {
            // Whole words only.
            if (from > 0 && text.IndexOf(' ', from) is >= 0 and var start && start < to) from = start + 1;
            if (to < text.Length && text.LastIndexOf(' ', to) is var end && end > from) to = end;
            return text[from..to];
        }
        if (places.Count == 0) return Piece(0, MaxExcerptLength);
        var each = Math.Max(MinAroundWord, (MaxExcerptLength - (places.Count - 1) * 3) / places.Count);
        var parts = new List<(int From, int To)>();
        var left = MaxExcerptLength;
        foreach (var place in places)
        {
            // Mostly what follows: a value stands behind its name.
            var (from, to) = (Math.Max(0, place.At - each / 6), Math.Min(text.Length, place.At + Math.Max(place.Length, each - each / 6)));
            if (parts.Count > 0 && from <= parts[^1].To) (from, to) = (parts[^1].To, Math.Max(to, parts[^1].To));
            to = Math.Min(to, from + left);
            if (to - from < 1) continue;
            left -= to - from + 3;
            if (parts.Count > 0 && from == parts[^1].To) parts[^1] = (parts[^1].From, to);
            else parts.Add((from, to));
            if (left < MinAroundWord / 2) break;
        }
        return string.Join(" … ", parts.Select(part => Piece(part.From, part.To)));
    }

    private const int MinAroundWord = 90;

    // The place where the most figures follow the word, or the first. "Discovery" stands in
    // the menu above an article too, and there no year comes after it.
    private static int BestPlace(string text, string word)
    {
        var (best, most) = (-1, -1);
        for (var at = text.IndexOf(word, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(word, at + word.Length, StringComparison.OrdinalIgnoreCase))
        {
            var after = at + word.Length;
            var figures = Math.Min(MaxFiguresAfter, Figures.Matches(text.Substring(after, Math.Min(MinAroundWord, text.Length - after))).Count) + (IsWritten(word, text[at..after]) ? 1 : 0);
            if (figures > most) (best, most) = (at, figures);
        }
        return best;
    }

    // More of them is a table or a list of notes, which says no more about the word.
    private const int MaxFiguresAfter = 2;

    private static bool IsWritten(string word, string text)
    {
        for (var at = text.IndexOf(word, StringComparison.Ordinal); at >= 0; at = text.IndexOf(word, at + 1, StringComparison.Ordinal))
            if (at + word.Length == text.Length || !char.IsLetter(text[at + word.Length])) return true;
        return false;
    }

    private static HashSet<string> FiguresIn(string text) => Figures.Matches(Footnote.Replace(text, " ")).Select(match => match.Value).ToHashSet(StringComparer.Ordinal);

    // Without those that another one holds as well. Thirteen words made nearly every passage the
    // first one for some word, and the one with a mission's mass and times, which has five of the
    // words and all of the figures, was dropped as if it were like the rest. So the passage that
    // adds the most comes first, and the next is judged by what it adds to that, whichever
    // reading of the page it is from.
    private void Weigh(string page, IReadOnlyList<string> words)
    {
        var here = Enumerable.Range(0, _read.Count).Where(at => _read[at].Page == page).ToList();
        var shown = here.ToDictionary(at => at, at => _read[at].Text);
        var kept = here.Where(at => !here.Any(other => other != at && shown[at].Split(" … ").All(part => shown[other].Contains(part, StringComparison.Ordinal)) && (shown[other] != shown[at] || other > at))).ToList();
        var adds = kept.ToDictionary(at => at, at => (
            // Written just so it is the name of a value: "Mass number [252]" went for a passage
            // with "mass numbers 240–257", which has the more figures.
            Words: words.Where(word => shown[at].Contains(word, StringComparison.OrdinalIgnoreCase))
                .Concat(words.Where(word => IsWritten(word, shown[at])).Select(word => "=" + word)).ToHashSet(StringComparer.OrdinalIgnoreCase),
            Figures: FiguresIn(shown[at])));
        var weights = new Dictionary<int, int>();
        while (weights.Count < kept.Count)
        {
            var most = kept.Where(at => !weights.ContainsKey(at)).MaxBy(at => adds[at].Words.Count * WordWeight + adds[at].Figures.Count);
            var (foundWords, foundFigures) = adds[most];
            weights[most] = foundWords.Count * WordWeight + foundFigures.Count;
            foreach (var at in kept.Where(at => !weights.ContainsKey(at)))
            {
                adds[at].Words.ExceptWith(foundWords);
                adds[at].Figures.ExceptWith(foundFigures);
            }
        }
        foreach (var at in kept) _read[at] = _read[at] with { Weight = weights[at] };
        foreach (var at in here.Except(kept).OrderDescending().ToList()) _read.RemoveAt(at);
    }

    private static readonly Regex Figures = new(@"\d+(?:[.,]\d+)*", RegexOptions.Compiled);
    private static readonly Regex Footnote = new(@"\[\w{1,4}\]", RegexOptions.Compiled);

    /// <summary>
    /// The passage with the value that was probably meant by one that is nowhere, or null. A run
    /// typed 34.36 for the 34.35 it had read, was told that it had not read it, and took six steps
    /// to read it again.
    /// </summary>
    public string? NearMiss(IEnumerable<string> blocked)
    {
        foreach (var value in blocked.Select(value => value.Replace(",", string.Empty).Trim()).Where(value => value.Count(char.IsAsciiDigit) >= 3 && value.All(sign => char.IsAsciiDigit(sign) || sign == '.')))
        {
            var near = Evidence().SelectMany(entry => Figures.Matches(entry.Text).Select(match => (entry.Source, entry.Text, match.Index, match.Value, Plain: match.Value.Replace(",", string.Empty))))
                .Where(found => found.Plain.Length == value.Length && Enumerable.Range(0, value.Length).Count(at => found.Plain[at] != value[at]) == 1 && found.Plain.IndexOf('.') == value.IndexOf('.')).ToList();
            // Two of them would be a guess.
            if (near.Select(found => found.Plain).Distinct().Count() != 1) continue;
            var from = Math.Max(0, near[0].Index - 60);
            return $"\"{near[0].Source}\" has {near[0].Value}, not {value}: \"{(from > 0 ? "…" : "")}{RunRecord.Cut(near[0].Text[from..], 120)}\". If that is the value you mean, send the same step with {near[0].Value}. ";
        }
        return null;
    }

    /// <summary>
    /// Exact text of the window in front, given to a model that gets no
    /// screenshot. Its values count as read, and for a web page the figures the
    /// task asks about stay in view after the page is left.
    /// </summary>
    public void RecordWindowText(string text, string? windowTitle, bool isWebPage, string goal)
    {
        // A value typed without a source does not confirm itself by being on screen.
        _readValues.UnionWith(ReadValues(text).Where(key => !_typedUnconfirmed.ContainsKey(key)));
        NoteAnswers(text, windowTitle);
        if (!isWebPage) return;
        Times.Note(PageLabel(windowTitle), text, goal);
        var passages = PageFigures.Find(text, goal);
        if (passages.Count == 0) return;
        var page = PageLabel(windowTitle);
        _pages.RemoveAll(entry => entry.Page == page);
        _pages.Add((page, passages));
        // One that was also read with read_text is in the prompt twice.
        if (_pages.Count > MaxPages) _pages.RemoveAt(Math.Max(0, _pages.FindIndex(entry => entry.Page != page && _read.Any(held => held.Page == entry.Page))));
    }

    /// <summary>
    /// Command output stays a source for the whole run too, however many later
    /// commands push it out of the short list the action layer keeps.
    /// </summary>
    public void RememberOutput(IEnumerable<string> outputs)
    {
        foreach (var output in outputs)
        {
            if (!_seen.Add($"output\n{output}")) continue;
            // It may be the file itself that a command printed.
            _readValues.UnionWith(ReadValues(output).Where(key => !_typedUnconfirmed.ContainsKey(key)));
            _outputNumbers.UnionWith(NumbersIn(output));
        }
    }

    /// <summary>The window has no readable text, so a screenshot is all there is.</summary>
    public void RecordReadingUnavailable() => _readingUnavailable = true;

    public void RecordNotes(AgentAction action)
    {
        foreach (var note in ReadNotes(action)) AddNote(note);
        if (!action.Action.Equals("batch", StringComparison.OrdinalIgnoreCase)) return;
        foreach (var step in action.GetActionList("steps")) RecordNotes(step);
    }

    private static IEnumerable<string> ReadNotes(AgentAction action)
    {
        foreach (var note in action.GetStringList("note")) yield return note;
        if (action.GetString("note") is { Length: > 0 } single) yield return single;
        if (action.Action.Equals("save_to_knowledge", StringComparison.OrdinalIgnoreCase))
            foreach (var fact in action.GetStringList("text")) yield return fact;
    }

    private void AddNote(string note)
    {
        var text = note.Trim();
        if (text.Length == 0 || _notes.Contains(text, StringComparer.Ordinal)) return;
        _notes.Add(text.Length <= MaxNoteLength ? text : text[..MaxNoteLength]);
        while (_notes.Count > MaxNotes) _notes.RemoveAt(0);
    }

    /// <summary>
    /// Numbers this action may not type, because nothing Vantage read contains
    /// them. Trying again changes nothing. The only exception is a window that
    /// has been shown to expose no text, where `unconfirmed: true` lets the value
    /// through and the run is reported as needing review.
    /// </summary>
    /// <param name="checkSizes">
    /// False where short sizes are not checked, as in a browser: "16 GB laptop" typed
    /// there is a search, not something that was read.
    /// </param>
    /// <param name="totals">What the columns of the run's own tables add up to.</param>
    public IReadOnlyList<string> BlockedValues(AgentAction action, IEnumerable<string?> otherSources, bool checkSizes = true, IReadOnlyList<TableTotals.Total>? totals = null)
    {
        totals ??= Array.Empty<TableTotals.Total>();
        var missing = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var text in TypedText(action))
        foreach (var (key, written) in ExtractValues(WithoutKnownTimes(WithoutLooks(text), totals)))
            if (checkSizes || !key.Contains(' ')) missing[key] = written;
        if (missing.Keys.Any(UnitFactors.Contains) && TypedText(action).All(text => Sum.IsMatch(text.Replace(" ", string.Empty))))
            foreach (var factor in UnitFactors) missing.Remove(factor);
        if (missing.Count == 0) return Array.Empty<string>();

        var sources = _readValues.Concat(otherSources.SelectMany(ReadValues)).ToList();
        foreach (var key in sources)
        {
            missing.Remove(key);
            if (WithoutFloatingPointNoise(key) is { } clean) missing.Remove(clean);
        }
        // Calculator showed 325.2860638931146 and the task wanted one decimal place.
        // Refusing 325.3 sent the model to work every density out again in PowerShell.
        var toWhole = WantsWhole.IsMatch(Goal) ? sources : _answers.Concat(_outputNumbers).ToList();
        bool Follows(string key) => sources.Any(source => IsRoundingOf(key, source)) || toWhole.Any(source => IsWholeOf(key, source))
            || totals.Any(total => total.Seconds is null && (Canonical(total.Written) == key || IsRoundingOf(key, total.Written)));
        foreach (var key in missing.Keys.ToList())
        {
            if (IsKnownMeasure(key, sources) || Follows(key)) missing.Remove(key);
        }
        if (missing.Values.Any(written => written.Contains(',')))
        {
            var inTable = TypedText(action).Any(IsTable);
            var known = sources.Concat(sources.Select(WithoutFloatingPointNoise).OfType<string>()).ToHashSet(StringComparer.Ordinal);
            foreach (var (key, written) in missing.ToList())
            {
                if (AreKnownColumns(written, inTable, part => known.Contains(part) || Follows(part))) missing.Remove(key);
            }
        }
        if (missing.Count == 0) return Array.Empty<string>();

        if (_readingUnavailable && action.GetBool("unconfirmed", false))
        {
            foreach (var (key, written) in missing) _typedUnconfirmed[key] = written;
            return Array.Empty<string>();
        }
        return missing.Values.ToList();
    }

    /// <summary>Lets these through as unconfirmed, as in the last report of a run that is ending anyway.</summary>
    public void AcceptUnconfirmed(IEnumerable<string> values)
    {
        foreach (var value in values)
        foreach (var (key, written) in ExtractValues(value))
            _typedUnconfirmed[key] = written;
    }

    /// <summary>Values typed without a source that nothing has confirmed since.</summary>
    public IReadOnlyList<string> Unconfirmed() =>
        _typedUnconfirmed.Where(pair => !_readValues.Contains(pair.Key)).Select(pair => pair.Value).ToList();

    /// <summary>Every passage still held, with the page it is from. The model's own notes are no proof and stay out.</summary>
    public IEnumerable<(string Source, string Text)> Evidence() =>
        _pages.SelectMany(page => page.Passages.Select(passage => (page.Page, passage))).Concat(_read.Select(entry => (entry.Page, entry.Text)));

    /// <summary>
    /// What to say when a page is asked for that is not in front but was read before, or null.
    /// With all files written, a run went through its six pages again, tab by tab.
    /// </summary>
    internal static string? ReadAlready(IEnumerable<string> pagesHeld, string? wanted, string? inFront)
    {
        if (string.IsNullOrWhiteSpace(wanted) || (inFront ?? string.Empty).Contains(wanted.Trim(), StringComparison.OrdinalIgnoreCase)) return null;
        return pagesHeld.FirstOrDefault(page => page.Contains(wanted.Trim(), StringComparison.OrdinalIgnoreCase)) is not { } held ? null
            : $"You have read \"{held}\" already in this run, and what was found there is in TEXT_READ. Take the values from it. Bring that page forward only for something that is not in it.";
    }

    public string BuildPromptBlock()
    {
        if (_read.Count == 0 && _notes.Count == 0 && _pages.Count == 0 && Times.Found.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        if (_pages.Count > 0)
        {
            sb.AppendLine("SEEN_ON_PAGES (exact text around figures on web pages you had open; do not open a page again for a figure that is here):");
            foreach (var (page, passages) in _pages)
            {
                sb.Append("  From \"").Append(page).AppendLine("\":");
                foreach (var passage in passages) sb.Append("    - ").AppendLine(passage);
            }
        }
        if (_read.Count > 0)
        {
            sb.AppendLine("TEXT_READ (exact text from read_text, by page; take values from here, digit for digit, and do not read again what is already here):");
            foreach (var page in _read.GroupBy(entry => entry.Page))
            {
                sb.Append("  From \"").Append(page.Key).AppendLine("\":");
                foreach (var entry in page) sb.Append("    - ").AppendLine(entry.Text);
            }
        }
        if (Times.PromptBlock() is { Length: > 0 } times) sb.AppendLine(times);
        if (_notes.Count > 0)
        {
            sb.AppendLine("NOTES (reminders you wrote yourself; not proof of any value):");
            foreach (var note in _notes) sb.Append("  - ").AppendLine(note);
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// A task can name the app that must do the work. Typing the sums into Calculator
/// and then taking the answers from PowerShell passed every check yet ignored
/// the instruction, so the result has to be read from Calculator itself.
/// </summary>
internal static class RequiredToolUse
{
    public static bool CalculatorRequired(string? goal) =>
        goal is not null && goal.Contains("calculator", StringComparison.OrdinalIgnoreCase);

    // With its capital: "in Settings" names the app, "in settings like these" does not.
    private static readonly Regex UsesSettings = new(
        @"\b(?:[Ii]n|[Oo]pen|[Ff]rom|[Uu]se|[Uu]sing|[Gg]o to|[Ww]ith)\s+(?:the\s+)?(?:Windows\s+)?Settings\b", RegexOptions.Compiled);

    /// <summary>
    /// A task that says to read something in Settings. A run wrote the installed RAM
    /// from nowhere, said that everything was checked and never opened it.
    /// </summary>
    public static bool SettingsRequired(string? goal) => goal is not null && UsesSettings.IsMatch(goal);

    // Many apps have a Settings page of their own, which the window's title does not show.
    private static readonly Regex WindowsSettings = new(
        @"\bWindows Settings\b|\bSettings app\b|\bSettings\b[^.\n]{0,20}\b(?:System|About|Bluetooth|Network|Personali[sz]ation|Apps|Accounts|Time & language|Gaming|Accessibility|Privacy & security|Windows Update)\b",
        RegexOptions.Compiled);

    /// <summary>True when the settings the task names can only be those of Windows, so a run that never opened them left that out.</summary>
    public static bool WindowsSettingsRequired(string? goal) => SettingsRequired(goal) && WindowsSettings.IsMatch(goal!);

    public static bool IsSettingsWindow(string? title) => title is not null && NamesSettings(title);

    public static bool NamesSettings(string text) => text.Contains("Settings", StringComparison.OrdinalIgnoreCase);

    public static bool IsCalculatorWindow(string? title) =>
        title is not null && ShellDialect.IsCalculator(title);

    /// <summary>
    /// The sums the action types into Calculator, in order. Calculator shows only
    /// the latest answer, and Gemini 3.8 Flash typed four sums in a row and read
    /// only the last, so three of five answers were never taken from Calculator.
    /// </summary>
    public static List<string> CalculatorSumsTyped(AgentAction action, string? foregroundTitle)
    {
        var sums = new List<string>();
        var inCalculator = IsCalculatorWindow(foregroundTitle);
        var steps = action.Action.Trim().Equals("batch", StringComparison.OrdinalIgnoreCase)
            ? action.GetActionList("steps") : new List<AgentAction> { action };
        foreach (var step in steps)
        {
            var name = step.Action.Trim().ToLowerInvariant();
            if (name is "focus_app" or "launch_app" or "focus_window" or "activate_window")
            {
                var app = step.GetString("title") ?? step.GetString("executable") ?? step.GetString("app") ?? step.GetString("name") ?? string.Empty;
                inCalculator = app.Contains("calc", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (name is not ("type" or "type_text" or "type_window_text")) continue;
            // Its answer is read before the next one is typed.
            if (step.GetBool("read_answer", false)) continue;
            if (step.GetString("text") is not { } text || !text.Contains('=')) continue;
            var target = step.GetString("target_title") ?? step.GetString("window_title");
            if (target is not null ? IsCalculatorWindow(target) : inCalculator) sums.Add(text.Trim());
        }
        return sums;
    }

    /// <summary>
    /// What the Windows Calculator shows for a sum it has worked out, or null when
    /// the window says anything else. The answer to every sum was in the window's
    /// text the turn after it was typed, yet the next sum was refused until a
    /// read_text had read it again, which held one run up for 24 steps.
    /// </summary>
    public static string? CalculatorAnswer(string windowText, string sum)
    {
        var text = Regex.Replace(windowText, @"\s+", " ");
        var shown = Regex.Match(text, @"Expression is (?<sum>[^=]{1,200}=) Display is (?<answer>[-−]?\d[\d.,\u00A0\u202F]*(?:e[+-]?\d+)?)(?=\s|$)", RegexOptions.IgnoreCase);
        if (!shown.Success) return null;
        // The sum that was typed, not one from before it. A last clear or a Backspace leaves other numbers.
        static List<string> Digits(string part) => Regex.Matches(part, @"\d[\d.,\u00A0\u202F]*").Select(number => Regex.Replace(number.Value, @"[^\d]", string.Empty).TrimStart('0')).ToList();
        var typed = Digits(sum);
        var expression = Digits(shown.Groups["sum"].Value);
        return typed.Count > 0 && typed.All(expression.Contains) ? shown.Value : null;
    }

    /// <summary>The number on the Windows Calculator's display, or null when the window shows none.</summary>
    public static double? CalculatorDisplay(string windowText)
    {
        var shown = Regex.Match(windowText, @"Display is (?<answer>[-−]?\d[\d.,\u00A0\u202F]*(?:e[+-]?\d+)?)(?=\s|$)", RegexOptions.IgnoreCase);
        if (!shown.Success) return null;
        // Grouped the way this PC writes numbers, such as 4,59,187 in India.
        var format = System.Globalization.CultureInfo.CurrentCulture.NumberFormat;
        var digits = shown.Groups["answer"].Value.Replace('−', '-').Replace("\u00A0", string.Empty).Replace("\u202F", string.Empty);
        if (format.NumberGroupSeparator.Trim().Length > 0) digits = digits.Replace(format.NumberGroupSeparator, string.Empty);
        digits = digits.Replace(format.NumberDecimalSeparator, ".");
        return double.TryParse(digits, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// <summary>
    /// What to tell the user when every sum the task wanted in Calculator was worked out by
    /// a command, or null. One run did so and its report did not say it.
    /// </summary>
    public static string? SumsElsewhere(string? goal, bool inCalculator, bool inCommand) =>
        inCommand && !inCalculator && CalculatorRequired(goal)
            ? $"the sums in {ShellDialect.CalculatorName}: they were worked out with {ShellDialect.Action} instead" : null;

    /// <summary>Whether a command works out sums of its own, which rounding what Calculator showed is not.</summary>
    public static bool WorksOutSums(AgentAction action) =>
        (action.Action.Trim().Equals("batch", StringComparison.OrdinalIgnoreCase) ? action.GetActionList("steps") : new List<AgentAction> { action })
            .Any(step => step.Action.Trim().Equals(ShellDialect.Action, StringComparison.OrdinalIgnoreCase) && SumInCommand.IsMatch(DateInCommand.Replace(step.GetString("command") ?? string.Empty, " ")));

    private static readonly Regex DateInCommand = new(@"\b\d{1,4}/\d{1,2}/\d{1,4}\b", RegexOptions.Compiled);
    private static readonly Regex SumInCommand = new(
        @"(?<![\w.\\/:-])\(?\d[\d.]*\s*\)*\s*[*/]\s*\(?\d|\$\w+\s*[*/]\s*\(?[\d$]" +
        // An average: numbers added up, or a list of them that is measured.
        @"|(?<![\w.\\/:-])\d[\d.]*\s*\+\s*\d[\d.]*(?![\w:])|\d\s*,\s*\d[\d.,\s]*\)?\s*\|\s*measure", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Where a value of the model's own is to be worked out. A task wanted its average from
    /// Calculator, and the refusal of a guessed one sent the model to a command.
    /// </summary>
    /// <param name="calculates">Whether the calculate step still works in this run.</param>
    public static string HowToWorkOut(string? goal, bool calculates) =>
        CalculatorRequired(goal) && calculates
            ? $"If you worked it out yourself, send that sum with {{\"action\":\"calculate\",\"sums\":[\"(1.5+2.5)/2\"]}}, since the task wants its sums done in {ShellDialect.CalculatorName}. "
            : $"If you calculated it, do the sum with {ShellDialect.Action}. ";

    /// <summary>
    /// Whether to hold a sum until the last answer is read. Typing the same
    /// sum again is a retry, not a new sum: in Programmer mode 828*3.28084=
    /// gave no answer, and refusing the retry held the run for 15 turns.
    /// </summary>
    public static bool HoldCalculatorSum(IReadOnlyList<string> sums, string? unread) =>
        sums.Count > 1 || (sums.Count == 1 && unread is not null && sums[0] != unread);

    /// <summary>
    /// A task that names Notepad wants the files written there. Gemini 3.8 Flash
    /// planned to write all five country files with Set-Content and to open and
    /// close Notepad only "to satisfy the app requirement".
    /// </summary>
    public static bool NotepadRequired(string? goal) => goal is not null && ShellDialect.EditorAsTool.IsMatch(goal);

    /// <summary>True when the action, or any step of a batch, runs PowerShell that writes a file.</summary>
    public static bool WritesFileWithPowerShell(AgentAction action)
    {
        var name = action.Action.Trim().ToLowerInvariant();
        if (name == "batch") return action.GetActionList("steps").Any(WritesFileWithPowerShell);
        return name == ShellDialect.Action && PowerShellWritesFile(action.GetString("command"));
    }

    /// <summary>Folders, zips, reads and sums pass; Set-Content, Out-File, &gt; and the like do not.</summary>
    public static bool PowerShellWritesFile(string? command) =>
        !string.IsNullOrWhiteSpace(command) && ShellDialect.WritesFile.IsMatch(ShellDialect.QuotedText.Replace(command, "\"\""));
}

/// <summary>
/// The clipboard belongs to the user until this run puts something there. A
/// blocked write once led to Ctrl+V pasting whatever the user had copied, which
/// could as easily have been a password.
/// </summary>
internal static class ClipboardPolicy
{
    private static readonly string[] ClipboardWords = { "clipboard", "paste", "pasting", "copied" };

    public static bool GoalAllowsUserClipboard(string? goal) =>
        goal is not null && ClipboardWords.Any(word => goal.Contains(word, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Follows the action in order. Returns whether it would paste something
    /// this run did not place, and whether the clipboard is the run's own after it.
    /// </summary>
    public static (bool PastesForeignContent, bool OursAfter) Evaluate(AgentAction action, bool oursBefore)
    {
        var name = action.Action.Trim().ToLowerInvariant();
        if (name == "batch")
        {
            var ours = oursBefore;
            foreach (var step in action.GetActionList("steps"))
            {
                var (foreign, after) = Evaluate(step, ours);
                if (foreign) return (true, ours);
                ours = after;
            }
            return (false, ours);
        }

        if (name == "vantage_set_clipboard") return (false, true);
        if (name == ShellDialect.Action
            && ShellDialect.SetsClipboard(action.GetString("command") ?? string.Empty))
            return (false, true);

        var chord = name switch
        {
            "key" => string.Join("+", action.GetStringList("keys")),
            "press_key" or "press_window_key" => action.GetString("combo") ?? string.Empty,
            _ => string.Empty,
        };
        var keys = Chord.Parts(chord);
        if (keys.Count == 2 && keys.Contains("ctrl"))
        {
            if (keys.Contains("c") || keys.Contains("x")) return (false, true);
            if (keys.Contains("v")) return (!oursBefore, oursBefore);
        }
        return (false, oursBefore);
    }
}
