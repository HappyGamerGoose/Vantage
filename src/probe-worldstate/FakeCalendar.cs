// SPDX-License-Identifier: MIT
// Vantage — probe-worldstate/FakeCalendar.cs
//
// Calculator's date page as a logged run saw it: the same names, roles and order on
// each page of its calendar, pages that move for a moment after a click, and clicks
// that land on whatever stands at that place by then. Time is counted, not waited for.

using System.Globalization;
using Vantage.Services.Agent;

internal sealed class FakeCalendar : ICalendarDesk
{
    private const string Mark = "\u200E";

    public DateOnly From = new(2026, 12, 25);
    public DateOnly To = new(2026, 12, 25);
    public bool DatePage = true;
    public bool MenuOpen;
    public int LosesClicks;
    public int MovesForMs = 180;
    public int FirstYear = 1926;
    public bool DayFirst = true;
    public long CoveredAt = long.MaxValue;
    public readonly List<string> Clicked = new();
    public long ElapsedMs { get; private set; }

    private string _field = "";
    private string _page = "closed";
    private int _year;
    private int _month;
    private long _still;

    public (IntPtr Window, string Title) Front => ElapsedMs >= CoveredAt ? (2, "Mail") : (1, "Calculator");
    public Task WaitAsync(int ms, CancellationToken ct) { ElapsedMs += ms; return Task.CompletedTask; }
    public Task TypeAsync(string text, CancellationToken ct) => throw new InvalidOperationException("nothing is typed for a date");
    public void Press(string combo) { if (combo == "esc") { _page = "closed"; MenuOpen = false; } }

    public Task<string> ReadAsync(IntPtr window)
    {
        ElapsedMs += 15;
        if (!DatePage) return Task.FromResult("Calculator Expression is  Display is 0 There’s no history yet. Standard Calculator mode");
        var heading = _page switch { "days" => $"{Month(_month)}, {Mark}{_year} Sunday Monday 1 2 3 ", "months" => $"{Mark}{_year} ", "years" => $"{_year / 10 * 10} - {(_year / 10 * 10) + 9} ", _ => "" };
        var days = Math.Abs(To.DayNumber - From.DayNumber);
        var difference = days == 0 ? "Same dates" : days < 7 ? $"{days} days" : $"{days / 7} weeks, {days % 7} days {days} days";
        return Task.FromResult($"{heading}Calculator Calculation mode Difference between dates Difference between dates From {Shown(From)} To {Shown(To)} Difference Difference {difference} Date calculation mode");
    }

    private string Shown(DateOnly date) => DayFirst
        ? $"{Mark}{date.Day:00}{Mark} {Mark}{Month(date.Month)}{Mark} {Mark}{date.Year}"
        : $"{Mark}{Month(date.Month)}{Mark} {Mark}{date.Day}{Mark}, {Mark}{date.Year}";
    private static string Month(int month) => CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(month);

    public Task<IReadOnlyList<UiControl>> ControlsAsync(IntPtr window)
    {
        ElapsedMs += 45;
        return Task.FromResult<IReadOnlyList<UiControl>>(Now());
    }

    private List<UiControl> Now()
    {
        var controls = new List<UiControl>();
        var moved = (int)Math.Max(0, _still - ElapsedMs);
        void Add(string name, string role, int column, int row, bool moves = false) =>
            controls.Add(new UiControl(name, role, true, false, (column * 50) + (moves ? moved : 0), (row * 40) + (moves ? moved : 0), 48, 38));
        void Grid(IEnumerable<string> names, string role, int columns)
        {
            var at = 0;
            foreach (var name in names) { Add(name, role, at % columns, 3 + (at / columns), moves: true); at++; }
        }
        Add("Minimize Calculator", "button", 20, 0);
        if (_page != "closed")
        {
            if (_page == "days") Add($"{Month(_month)}, {Mark}{_year}", "button", 0, 2);
            if (_page == "months") Add($"{Mark}{_year}", "button", 0, 2);
            Add("Previous", "button", 5, 2);
            Add("Next", "button", 6, 2);
            if (_page == "days")
            {
                var first = new DateOnly(_year, _month, 1);
                var start = first.AddDays(-(int)first.DayOfWeek);
                Grid(Enumerable.Range(0, 42).Select(day => $"{start.AddDays(day).Day}"), "data-item", 7);
            }
            if (_page == "months") Grid(Enumerable.Range(0, 16).Select(month => Month((month % 12) + 1)), "button", 4);
            if (_page == "years") Grid(Enumerable.Range((((_year / 10 * 10) - 1) / 4 * 4) + 1, 16).Select(year => $"{year}"), "button", 4);
        }
        if (MenuOpen)
        {
            Add("Close Navigation", "button", 0, 1);
            foreach (var (name, row) in new[] { ("Standard Calculator", 2), ("Scientific Calculator", 3), ("Date calculation Calculator", 4) }) Add(name, "list-item", 0, row, moves: true);
            return controls;
        }
        Add("Open Navigation", "button", 0, 1);
        if (!DatePage) return controls;
        Add("Calculation mode", "combobox", 10, 2);
        Add("Difference between dates", "list-item", 10, 3);
        Add("From", "button", 10, 4);
        Add("To", "button", 10, 5);
        return controls;
    }

    public void Click(UiControl control)
    {
        // Whatever stands there now takes the click, not what was seen there.
        var hit = Now().FirstOrDefault(now => now.Left <= control.CenterX && control.CenterX < now.Left + now.Width && now.Top <= control.CenterY && control.CenterY < now.Top + now.Height);
        var name = hit?.Name.Replace(Mark, "") ?? "nothing";
        Clicked.Add(name);
        if (LosesClicks > 0) { LosesClicks--; return; }
        if (hit is null) return;
        _still = ElapsedMs + MovesForMs;
        if (name == "Open Navigation") MenuOpen = true;
        else if (name == "Date calculation Calculator") { MenuOpen = false; DatePage = true; }
        else if (name is "From" or "To")
        {
            _field = name;
            var shown = name == "From" ? From : To;
            (_page, _year, _month) = ("days", shown.Year, shown.Month);
        }
        else if (name is "Previous" or "Next") Turn(name == "Next" ? 1 : -1);
        else if (_page == "days" && hit.Role == "data-item") Pick(control, int.Parse(name));
        else if (_page == "days") _page = "months";
        else if (_page == "months" && hit.Top == 80) _page = "years";
        else if (_page == "months") (_page, _month, _year) = ("days", Array.IndexOf(CultureInfo.InvariantCulture.DateTimeFormat.MonthNames, name) + 1, _year + (hit.Top >= 240 ? 1 : 0));
        else if (_page == "years") (_page, _year) = ("months", int.Parse(name));
    }

    private void Turn(int by)
    {
        if (_page == "days") { var month = new DateOnly(_year, _month, 1).AddMonths(by); (_year, _month) = (month.Year, month.Month); }
        else if (_page == "months") _year += by;
        else if ((_year / 10 * 10) + (by * 10) + 9 >= FirstYear) _year += by * 10;
    }

    private void Pick(UiControl control, int day)
    {
        var first = new DateOnly(_year, _month, 1);
        var cell = (((control.Top / 40) - 3) * 7) + (control.Left / 50);
        var picked = first.AddDays(cell - (int)first.DayOfWeek);
        if (picked.Day != day) throw new InvalidOperationException($"{day} is not {picked}");
        if (_field == "From") From = picked; else To = picked;
        _page = "closed";
    }
}
