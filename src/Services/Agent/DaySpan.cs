// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/DaySpan.cs
//
// Sets both dates in Calculator's Date calculation mode and reads the days between
// them. A run that did it by hand needed 13 steps for the first date and 217 steps,
// 22 minutes, for the second: it kept clicking the calendar's heading, which goes
// back, for a choice. Each page of the calendar says which click comes next, so no
// model is needed for it.

using System.Globalization;
using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

/// <summary>What setting a date needs of the desktop, on top of what a sum does.</summary>
internal interface ICalendarDesk : ICalculatorDesk
{
    Task<IReadOnlyList<UiControl>> ControlsAsync(IntPtr window);
    void Click(UiControl control);
}

/// <summary>The days Calculator shows and the text it shows them in, or why there are none.</summary>
internal sealed record SpanResult(int? Days, string Shown, string Title, string Text, string Problem, int Clicks);

internal static class DaySpan
{
    private const int LookMs = 60;
    private const int ReadyMs = 5_000;
    private const int ChangeMs = 1_500;
    // From this year to 1926, the first one it has, is 11 pages.
    private const int MaxClicks = 45;
    private const int MaxTries = 2;
    private const int MaxMisses = 3;

    private static readonly string[] Formats =
    {
        "yyyy-M-d", "yyyy/M/d", "MMMM d, yyyy", "MMMM d yyyy", "MMM d, yyyy", "MMM d yyyy", "d MMMM yyyy", "d MMMM, yyyy", "d MMM yyyy",
    };

    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex Ordinal = new(@"(?<=\d)(?:st|nd|rd|th)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // Calculator puts marks for the direction of writing around every part of a date.
    private static readonly Regex Marks = new("[\u200E\u200F\u202A-\u202E\u2066-\u2069]", RegexOptions.Compiled);
    private static readonly Regex YearName = new(@"^\d{4}$", RegexOptions.Compiled);
    private static readonly Regex MonthAndYear = new(@"^(?<month>\p{L}+)\.?,?\s+(?<year>\d{4})$", RegexOptions.Compiled);
    private static readonly Regex Word = new(@"\p{L}+|\d+", RegexOptions.Compiled);
    private static readonly Regex Page = new(
        @"\bFrom\s+(?<from>.{6,60}?)\s+To\s+(?<to>.{6,60}?)\s+Difference\b(?<difference>.*?)(?:Date calculation mode|$)", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex DayCount = new(@"(?<days>\d[\d.,\u00A0\u202F]*)\s+days?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DateMode = new(@"\bDate calculation (?:Calculator )?mode\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>A whole date that can only be read one way. 11/12/1972 is November to some and December to others.</summary>
    public static DateOnly? Date(string? written) =>
        DateOnly.TryParseExact(Ordinal.Replace(Spaces.Replace(written?.Trim() ?? string.Empty, " "), string.Empty), Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;

    /// <summary>Whether this is the text of Calculator's date page, which has no display for sums.</summary>
    internal static bool IsDatePage(string text) => DateMode.IsMatch(text);

    public static string Written(DateOnly date) => date.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);

    public static async Task<SpanResult> CountAsync(ICalendarDesk desk, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var (window, title, text) = await ReadyAsync(desk, ct);
        var hand = new Hand(desk, window, ct);
        SpanResult Failed(string problem) => new(null, string.Empty, title, text, problem, hand.Clicks);
        if (window == IntPtr.Zero)
            return Failed(RequiredToolUse.IsCalculatorWindow(title) ? "no date was set: Calculator is in front, but it cannot be read" : $"no date was set: \"{title}\" is in front, not Calculator");

        if (!IsDatePage(text) && await OpenDatePageAsync(hand) is { } closed) return Failed(closed);
        foreach (var (field, date) in new[] { ("From", from), ("To", to) })
        {
            string? problem = null;
            for (var tries = 1; tries <= MaxTries; tries++)
            {
                problem = await SetAsync(hand, field, date);
                if (problem is null || hand.Covered) break;
                // A calendar left open would cover the button for the next try.
                desk.Press("esc");
                await desk.WaitAsync(LookMs * 4, ct);
            }
            if (problem is not null) return Failed(problem);
        }

        var expected = Math.Abs(to.DayNumber - from.DayNumber);
        for (var started = desk.ElapsedMs; ;)
        {
            text = await hand.TextAsync();
            var days = Days(text);
            if (days == expected && Shows(text, "From", from) && Shows(text, "To", to))
                return new SpanResult(days, Difference(text), title, text, string.Empty, hand.Clicks);
            if (desk.ElapsedMs - started >= ChangeMs)
                return Failed(days is null
                    ? "Calculator shows no number of days for these dates"
                    : $"Calculator shows {days} days, which is not what lies between {Written(from)} and {Written(to)}");
            await desk.WaitAsync(LookMs, ct);
        }
    }

    /// <summary>The number of days in the text of the date page. "5 months, 5 days 20977 days" has the total last.</summary>
    internal static int? Days(string text)
    {
        var difference = Difference(text);
        if (DayCount.Matches(difference).LastOrDefault() is { } last)
            return int.TryParse(string.Concat(last.Groups["days"].Value.Where(char.IsAsciiDigit)), NumberStyles.None, CultureInfo.InvariantCulture, out var days) ? days : null;
        return difference.Contains("Same dates", StringComparison.OrdinalIgnoreCase) ? 0 : null;
    }

    private static string Difference(string text) =>
        Spaces.Replace(Page.Match(text).Groups["difference"].Value.Replace("Difference", " ", StringComparison.Ordinal), " ").Trim();

    /// <summary>Whether the page has this date in the field, in whichever order this PC writes one.</summary>
    internal static bool Shows(string text, string field, DateOnly date)
    {
        var page = Page.Match(text);
        if (!page.Success) return false;
        var words = Word.Matches(page.Groups[field.ToLowerInvariant()].Value).Select(word => word.Value).ToList();
        var numbers = words.Select(word => int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0).Where(number => number > 0).ToList();
        if (!numbers.Remove(date.Year)) return false;
        var month = words.Select(MonthOf).FirstOrDefault(number => number > 0);
        return month > 0 ? month == date.Month && numbers.Contains(date.Day) : numbers.Remove(date.Month) && numbers.Contains(date.Day);
    }

    private static int MonthOf(string name)
    {
        foreach (var culture in new[] { CultureInfo.InvariantCulture, CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture })
        {
            var formats = culture.DateTimeFormat;
            foreach (var names in new[] { formats.MonthNames, formats.MonthGenitiveNames, formats.AbbreviatedMonthNames })
            {
                var at = Array.FindIndex(names, month => month.Length > 0 && month.TrimEnd('.').Equals(name, StringComparison.OrdinalIgnoreCase));
                if (at >= 0) return at + 1;
            }
        }
        return 0;
    }

    /// <summary>Waits until the same Calculator has been in front, with text, at two looks in a row.</summary>
    private static async Task<(IntPtr Window, string Title, string Text)> ReadyAsync(ICalendarDesk desk, CancellationToken ct)
    {
        var seen = IntPtr.Zero;
        for (var started = desk.ElapsedMs; ;)
        {
            var (window, title) = desk.Front;
            var text = RequiredToolUse.IsCalculatorWindow(title) ? Clean(await desk.ReadAsync(window)) : string.Empty;
            if (!IsDatePage(text) && RequiredToolUse.CalculatorDisplay(text) is null) window = IntPtr.Zero;
            else if (window == seen && desk.Front.Window == window) return (window, title, text);
            seen = window;
            if (desk.ElapsedMs - started >= ReadyMs) return (IntPtr.Zero, title, text);
            await desk.WaitAsync(LookMs, ct);
        }
    }

    private static async Task<string?> OpenDatePageAsync(Hand hand)
    {
        const string problem = "no date was set: Calculator did not open its Date calculation page";
        var menu = await hand.FindAsync(control => control.Name.Equals("Open Navigation", StringComparison.OrdinalIgnoreCase));
        if (menu is null || !hand.Click(menu)) return hand.Problem ?? problem;
        var entry = await hand.FindAsync(control => control.Role == "list-item" && control.Name.StartsWith("Date calculation", StringComparison.OrdinalIgnoreCase));
        if (entry is null || !hand.Click(entry)) return hand.Problem ?? problem;
        return await hand.UntilAsync(async () => IsDatePage(await hand.TextAsync()) && See(await hand.ControlsAsync()).Field("To") is not null) ? null : problem;
    }

    /// <summary>Sets one field. Null when the field shows the date, or what went wrong.</summary>
    private static async Task<string?> SetAsync(Hand hand, string field, DateOnly date)
    {
        if (Shows(await hand.TextAsync(), field, date)) return null;
        var opened = false;
        var turning = false;
        for (var misses = 0; hand.Used(field) < MaxClicks;)
        {
            // "Previous" and "Next" stay where they are while the years slide past, so on a
            // long way to a year they are clicked on without waiting for the page to rest.
            var page = turning ? See(await hand.ControlsAsync()) : await hand.SettledAsync();
            if (turning && (page.Kind != Kind.Years || page.YearButton(date.Year) is not null)) page = await hand.SettledAsync();
            turning = false;
            if (page.Kind == Kind.Closed && opened && await hand.UntilAsync(async () => Shows(await hand.TextAsync(), field, date))) return null;
            var next = page.Kind switch
            {
                Kind.Closed => page.Field(field),
                Kind.Days => page.Year == date.Year && page.Month == date.Month ? page.Day(date.Day) : Nearer(page, ((date.Year - page.Year) * 12) + date.Month - page.Month),
                Kind.Months => page.Year == date.Year ? page.MonthButton(date.Month) : Nearer(page, date.Year - page.Year),
                _ => page.YearButton(date.Year) ?? page.Turn(date.Year > page.Year),
            };
            if (next is null) return $"no date was set: Calculator's calendar has nothing to click for {Written(date)}";
            if (!hand.Click(next, field)) return hand.Problem;
            opened |= page.Kind == Kind.Closed;
            if (await hand.UntilAsync(async () => See(await hand.ControlsAsync()).Names != page.Names))
            {
                misses = 0;
                turning = page.Kind == Kind.Years && next.Name is "Previous" or "Next";
                continue;
            }
            if (++misses < MaxMisses) continue;
            return page.Kind == Kind.Years && next.Name is "Previous" or "Next"
                ? $"no date was set: Calculator's calendar does not go as far as {date.Year}"
                : $"no date was set: Calculator did not react to clicks on \"{next.Name}\"";
        }
        return $"no date was set: {Written(date)} was not reached in {MaxClicks} clicks";
    }

    // One or two pages away it is quicker to turn them than to go up and down again.
    private static UiControl? Nearer(CalendarPage page, int away) => Math.Abs(away) <= 2 ? page.Turn(away > 0) : page.Heading;

    internal enum Kind { Closed, Days, Months, Years }

    internal sealed record CalendarPage(Kind Kind, int Year, int Month, UiControl? Heading, IReadOnlyList<UiControl> Controls, string Key)
    {
        // A page that slides back to where it was has not changed, so this leaves the places out.
        public string Names => string.Join('|', Controls.Select(control => control.Name));
        public UiControl? Turn(bool forward) => Controls.FirstOrDefault(control => control.Role == "button" && control.Name == (forward ? "Next" : "Previous"));
        public UiControl? Field(string name) => Controls.FirstOrDefault(control => control.Role == "button" && control.Name == name);
        public UiControl? YearButton(int year) => Controls.FirstOrDefault(control => control.Role == "button" && control.Name == year.ToString(CultureInfo.InvariantCulture));

        // After the twelve months come the first ones of the next year.
        public UiControl? MonthButton(int month) => Controls.FirstOrDefault(control => control.Role == "button" && !ReferenceEquals(control, Heading) && MonthOf(control.Name) == month);

        /// <summary>The month's own day. Before its 1 stand the last days of the month before, after its last one the next month's.</summary>
        public UiControl? Day(int day)
        {
            var days = Controls.Where(control => control.Role == "data-item" && control.Name.Length <= 2 && control.Name.All(char.IsAsciiDigit)).ToList();
            var first = days.FindIndex(control => control.Name == "1");
            var at = first + day - 1;
            return first >= 0 && at < days.Count && days[at].Name == day.ToString(CultureInfo.InvariantCulture) ? days[at] : null;
        }
    }

    /// <summary>Which page of the calendar these controls are: days of a month, months of a year, years, or none.</summary>
    internal static CalendarPage See(IReadOnlyList<UiControl> controls)
    {
        var clean = controls.Where(control => control.Enabled && !control.Offscreen).Select(control => control with { Name = Clean(control.Name).Trim() }).ToList();
        var key = string.Join('|', clean.Select(control => $"{control.Name}@{control.Left},{control.Top}"));
        var buttons = clean.Where(control => control.Role == "button").ToList();
        var years = buttons.Where(control => YearName.IsMatch(control.Name)).ToList();
        if (years.Count >= 4) return new CalendarPage(Kind.Years, int.Parse(years[years.Count / 2].Name, CultureInfo.InvariantCulture), 0, null, clean, key);
        foreach (var button in buttons)
        {
            if (MonthAndYear.Match(button.Name) is { Success: true } heading && MonthOf(heading.Groups["month"].Value) is > 0 and var month)
                return new CalendarPage(Kind.Days, int.Parse(heading.Groups["year"].Value, CultureInfo.InvariantCulture), month, button, clean, key);
        }
        return years.Count == 1 && buttons.Count(button => MonthOf(button.Name) > 0) >= 12
            ? new CalendarPage(Kind.Months, int.Parse(years[0].Name, CultureInfo.InvariantCulture), 0, years[0], clean, key)
            : new CalendarPage(Kind.Closed, 0, 0, null, clean, key);
    }

    private static string Clean(string text) => Marks.Replace(text, string.Empty);

    /// <summary>Clicks and looks in one Calculator window, and stops when another one comes in front of it.</summary>
    private sealed class Hand(ICalendarDesk desk, IntPtr window, CancellationToken ct)
    {
        private readonly Dictionary<string, int> _used = new(StringComparer.Ordinal);
        public int Clicks { get; private set; }
        public bool Covered { get; private set; }
        public string? Problem { get; private set; }

        public int Used(string field) => _used.GetValueOrDefault(field);
        public async Task<string> TextAsync() => Clean(await desk.ReadAsync(window));
        public Task<IReadOnlyList<UiControl>> ControlsAsync() => desk.ControlsAsync(window);

        public bool Click(UiControl control, string field = "")
        {
            ct.ThrowIfCancellationRequested();
            if (desk.Front.Window != window)
            {
                Covered = true;
                Problem = $"no date was set: \"{desk.Front.Title}\" came in front of Calculator";
                return false;
            }
            desk.Click(control);
            Clicks++;
            _used[field] = Used(field) + 1;
            return true;
        }

        public async Task<bool> UntilAsync(Func<Task<bool>> holds)
        {
            for (var started = desk.ElapsedMs; ;)
            {
                if (await holds()) return true;
                if (desk.ElapsedMs - started >= ChangeMs) return false;
                await desk.WaitAsync(LookMs, ct);
            }
        }

        public async Task<UiControl?> FindAsync(Func<UiControl, bool> wanted)
        {
            UiControl? found = null;
            await UntilAsync(async () => (found = See(await ControlsAsync()).Controls.FirstOrDefault(wanted)) is not null);
            // A menu slides in, so it is clicked where it has come to rest.
            if (found is not null) found = (await SettledAsync()).Controls.FirstOrDefault(wanted) ?? found;
            return found;
        }

        /// <summary>The page once it stands still. Its pages zoom into each other, and a click on one that moves lands beside it.</summary>
        public async Task<CalendarPage> SettledAsync()
        {
            var page = See(await ControlsAsync());
            await UntilAsync(async () =>
            {
                await desk.WaitAsync(LookMs, ct);
                var before = page.Key;
                page = See(await ControlsAsync());
                return page.Key == before;
            });
            return page;
        }
    }
}
