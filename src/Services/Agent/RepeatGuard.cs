// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/RepeatGuard.cs
//
// Stops a model that keeps sending the same action. Checking the screen cannot
// catch this: a click that opens and closes a dropdown changes the screen every
// time, so 146 identical clicks all counted as progress, and a warning in the
// prompt was ignored as well. This counts the actions themselves.

using System.Text;
using System.Text.Json;

namespace Vantage.Services.Agent;

internal sealed class RepeatGuard
{
    public const int RefuseAt = 5;
    public const int StopAt = 10;

    // A loop can alternate, so a repeating run of up to this many actions counts too.
    private const int LongestCycle = 3;
    private const int KeptActions = LongestCycle * (StopAt + 1);

    // Fields that describe the model's expectations or reasons rather than the
    // action. The model rewords them freely, so they would hide a real repeat.
    private static readonly HashSet<string> IgnoredFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "expected_state", "confidence", "task_update", "notes", "thought", "thoughts",
        "intent", "reason", "why", "purpose", "rationale",
    };

    private readonly List<string> _recent = new();
    private bool _lastRegistered;

    /// <summary>
    /// Records the action and returns how many times in a row it has now come up.
    /// <paramref name="controls"/> is the list its control numbers refer to.
    /// Without screenshots, <paramref name="countScrolls"/> counts scrolling too:
    /// the text of the whole page is there without it. <paramref name="text"/> is what the
    /// window says, null when the model sees a picture of it instead.
    /// </summary>
    public int Register(AgentAction action, IReadOnlyList<UiControl>? controls = null, bool countScrolls = false, string? text = null)
    {
        // Waiting and scrolling have no target to get wrong and repeat honestly,
        // and the check for no visible progress already covers a dead scroll.
        _lastRegistered = false;
        // The advice belongs to the click it was about, not to whatever comes next.
        _paging = null;
        Rounds = 0;
        var name = action.Action.Trim().ToLowerInvariant();
        if (name is "done" or "fail" or "wait" || (!countScrolls && name is "scroll" or "scroll_xy")) return 0;

        var key = KeyFor(action, controls ?? Array.Empty<UiControl>());
        if (key != _streakKey)
        {
            _streakKey = key;
            _streakSeen.Clear();
            _streakStart = new List<string>();
            _streakNew = 0;
        }
        if (name == "click" && controls is { Count: > 0 } && ShowsSomethingNew(key, action, controls)) _recent.Clear();
        _recent.Add(key);
        _lastRegistered = true;
        if (_recent.Count > KeptActions) _recent.RemoveAt(0);
        CountRounds(key, action, controls ?? Array.Empty<UiControl>(), text);

        var repeats = 1;
        for (var cycle = 1; cycle <= LongestCycle; cycle++) repeats = Math.Max(repeats, CyclesAtEnd(cycle));
        return repeats;
    }

    // A run went back and forth between two pages for 150 steps. It was held at every fifth
    // round, and one different click after that started the count again. So the same step
    // from the same screen is counted over a longer stretch, detours and all.
    private const int RoundMemory = 60;
    public const int LeaveLoopAt = 8;
    public const int StopLoopAt = 14;
    private const int MaxUntried = 24;
    private readonly List<(string Key, string Screen)> _rounds = new();
    private readonly Dictionary<string, HashSet<string>> _clickedOn = new(StringComparer.Ordinal);

    /// <summary>How often the last action was sent from a screen that looked exactly like this, or 0 when that is not known.</summary>
    public int Rounds { get; private set; }

    private void CountRounds(string key, AgentAction action, IReadOnlyList<UiControl> controls, string? text)
    {
        // Without its text, a canvas that changes with every click looks the same each time.
        if (text is null || (text.Trim().Length == 0 && controls.Count == 0)) return;
        var screen = string.Join('\n', controls.Select(control => $"{control.Name}/{control.Role}")) + "\n\n" + text;
        _rounds.Add((key, screen));
        if (_rounds.Count > RoundMemory) _rounds.RemoveAt(0);
        Rounds = _rounds.Count(round => round.Key == key && round.Screen == screen);
        if (action.GetInt("control") is not { } number || number < 0 || number >= controls.Count) return;
        if (!_clickedOn.TryGetValue(screen, out var clicked))
        {
            if (_clickedOn.Count > RoundMemory) _clickedOn.Clear();
            _clickedOn[screen] = clicked = new HashSet<string>(StringComparer.Ordinal);
        }
        clicked.Add(controls[number].Name);
    }

    /// <summary>
    /// What to tell a model that goes in circles. Being told to do something different was
    /// not enough: it needs to hear what it has not tried where it stands.
    /// </summary>
    public string LoopAdvice(AgentAction action, IReadOnlyList<UiControl> controls)
    {
        var clicked = action.GetInt("control") is { } number && number >= 0 && number < controls.Count ? controls[number].Name.Trim() : null;
        var tried = _rounds.Count > 0 && _clickedOn.TryGetValue(_rounds[^1].Screen, out var names) ? names : new HashSet<string>();
        var untried = controls.Select((control, index) => (Control: control, Index: index))
            .Where(entry => entry.Control.Enabled && !entry.Control.Offscreen && !tried.Contains(entry.Control.Name) && !UiControlGrounding.IsWindowChrome(entry.Control))
            .DistinctBy(entry => entry.Control.Name).Take(MaxUntried).Select(entry => $"[{entry.Index}] \"{entry.Control.Name.Trim()}\"").ToList();
        return $"NOT DONE: LOOP: nothing was done. This is the {Rounds}th time that you send this from exactly this screen, and each time it led back here. " +
            (clicked is null ? "" : $"If \"{clicked}\" stands above the others, it is the heading of this list: it is chosen already, and clicking it only goes back. ") +
            (clicked is null || untried.Count == 0 ? "Take another way to what you need. " : $"Not tried on this screen yet: {string.Join(", ", untried)}. If one of them is the next part of what you need, click that. ") +
            (Rounds >= LeaveLoopAt ? "If this part cannot be done, leave it: go on with the next part of the task, and list this one in not_done at the end. " : "") +
            (controls.Count > 0 && action.GetInt("control") is { } tab && tab >= 0 && tab < controls.Count && controls[tab].Role == "tab-item"
                ? $"What your files hold is in {FilesWritten.Header}, all of them at once, so there is no need to go from tab to tab. " : "") +
            "The run stops if this goes on.";
    }

    // Clicking through pages: enough for a long way, and an end for one that never stops.
    public const int MaxNewScreens = 30;
    private const int AdviseAt = 4;
    private const int AdviseEvery = 8;
    private const int NewNames = 3;

    private static readonly HashSet<string> PagingWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "previous", "next", "earlier", "later", "older", "newer", "more", "forward", "backward", "up", "down", "increase", "decrease",
    };

    // The clicks in a row on one control: what they have shown, and what stood there first.
    // A second calendar shows the years of the first one again, and is another way to go.
    private string? _streakKey;
    private readonly HashSet<string> _streakSeen = new(StringComparer.Ordinal);
    private List<string> _streakStart = new();
    private int _streakNew;
    private string? _paging;
    private string _pagingWay = string.Empty;

    /// <summary>
    /// Whether the last time this was clicked brought up controls that no click on it had
    /// shown before. "Previous" in Calculator's year picker went from 2026 to 1977, eight
    /// to twelve years at a time, and was refused as a repeat one click before 1969. A
    /// dropdown that opens and closes shows the same names again, so it still counts.
    /// </summary>
    private bool ShowsSomethingNew(string key, AgentAction action, IReadOnlyList<UiControl> controls)
    {
        if (action.GetInt("control") is not { } number || number < 0 || number >= controls.Count) return false;
        var names = controls.Select(control => control.Name).ToList();
        var added = names.Count(_streakSeen.Add);
        if (_streakStart.Count == 0)
        {
            _streakStart = names;
            return false;
        }
        var pages = PagingWords.Overlaps(UiControlGrounding.Normalize(controls[number].Name).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (added < (pages ? 1 : NewNames) || _streakNew >= MaxNewScreens) return false;
        _streakNew++;
        if (_streakNew >= AdviseAt && (_streakNew - AdviseAt) % AdviseEvery == 0)
        {
            _paging = controls[number].Name;
            // What changed first in the list is its heading or its first entry.
            var (was, now) = (_streakStart.FirstOrDefault(name => name.Any(char.IsAsciiDigit) && !names.Contains(name)), names.FirstOrDefault(name => name.Any(char.IsAsciiDigit) && !_streakStart.Contains(name)));
            _pagingWay = was is null || now is null ? "" : $"So far it went from \"{was.Trim()}\" to \"{now.Trim()}\": make sure that this is the direction you need. ";
        }
        return true;
    }

    /// <summary>
    /// Said now and then to a model that clicks its way through pages, or null. From December
    /// 2026 to July 1969 is 689 clicks by month and 15 by way of the years, and one run went
    /// back from December 1969 for 24 months to reach December 1972.
    /// </summary>
    public string? PagingAdvice() => _paging is null ? null :
        $"NOT DONE: nothing was clicked this time. Each \"{_paging}\" did show something new, so this works, but one page at a time can be slow. {_pagingWay}" +
        "If what you need is still far away, look for a quicker way first: click the heading above the pages, such as the month and year, to move in bigger steps, or type the value if there is a field for it. " +
        "If this is the quickest way, send the same click again.";

    /// <summary>True when the action starts an app whose window is the one in front. A web page can need opening again.</summary>
    internal static bool LaunchesWhatIsInFront(AgentAction action, string? title, string? process) =>
        action.Action.Trim().Equals("launch_app", StringComparison.OrdinalIgnoreCase)
        && action.GetString("executable") is { } app && !string.IsNullOrWhiteSpace(app) && !string.IsNullOrWhiteSpace(title)
        && WindowsAppManager.WebAddress(app) is null
        && WindowsAppManager.MatchesLaunchTarget(title, () => process ?? string.Empty, app);

    private static readonly HashSet<string> PageKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagedown", "pageup", "pgdn", "pgdown", "pgup", "page_down", "page_up", "page down", "page up", "next", "prior",
    };

    /// <summary>True when the action only moves a page up or down.</summary>
    public static bool IsScroll(AgentAction action) => action.Action.Trim().ToLowerInvariant() switch
    {
        "scroll" or "scroll_xy" => true,
        "press_key" => PageKeys.Contains(action.GetString("combo")?.Trim() ?? ""),
        "key" or "hotkey" => action.GetStringList("keys") is { Count: 1 } keys && PageKeys.Contains(keys[0].Trim()),
        _ => false,
    };

    /// <summary>
    /// True when scrolling brought up text the window did not have before, as in a
    /// feed that loads more, a list that only holds the rows on screen, or a window
    /// read by OCR. A web page has all of its text from the start.
    /// </summary>
    public static bool BroughtNewText(string before, string now)
    {
        static IEnumerable<string> Lines(string text) =>
            text.Split('\n', '\r').Select(line => line.Trim()).Where(line => line.Length > 0);
        // Text that could not be read a moment ago is not text that scrolling brought.
        if (string.IsNullOrWhiteSpace(before)) return false;
        var had = Lines(before).ToHashSet(StringComparer.Ordinal);
        return Lines(now).Where(line => !had.Contains(line)).Sum(line => line.Length) >= Math.Max(40, now.Length * 3 / 100);
    }

    /// <summary>What to do instead of scrolling on, for a model that gets no screenshot.</summary>
    public static string ScrollAdvice(int repeats) =>
        $"NOT DONE: REPEATED_ACTION: the page was not scrolled. You have sent this {repeats} times, and you never need to scroll to read: " +
        "read_text searches the whole page, on screen or not. First look at WINDOW_TEXT, TEXT_READ and FOREGROUND_CONTROLS: if they already show what you were scrolling for, " +
        "use it and go on with the next part of the task. Otherwise send {\"action\":\"read_text\",\"find\":\"<a name or heading that stands next to it>\"}; " +
        "for a table, search its heading and the first rows come back with it. " +
        "To reach a button or link further along, scroll further at once, with \"clicks\" of 20 or -20, or press end or home. " +
        $"The run stops at {StopAt}.";

    /// <summary>
    /// The last action moved the task on, so it starts a new count. A read_text
    /// that keeps finding new passages looks like a repeat but is doing what the
    /// app told it to do.
    /// </summary>
    public void Clear()
    {
        _recent.Clear();
        _rounds.Clear();
        _lastRegistered = false;
    }

    /// <summary>
    /// Takes back the action just registered. One held for the user's input, or
    /// stopped partway because they took the mouse, never really ran, so sending
    /// it again is no repeat.
    /// </summary>
    public void ForgetLast()
    {
        if (_lastRegistered && _recent.Count > 0) _recent.RemoveAt(_recent.Count - 1);
        if (_lastRegistered && Rounds > 0) _rounds.RemoveAt(_rounds.Count - 1);
        _lastRegistered = false;
    }

    private int CyclesAtEnd(int length)
    {
        var cycles = 1;
        while (_recent.Count >= length * (cycles + 1))
        {
            for (var i = 1; i <= length; i++)
            {
                if (_recent[^i] != _recent[^(i + (length * cycles))]) return cycles;
            }
            cycles++;
        }
        return cycles;
    }

    private static string KeyFor(AgentAction action, IReadOnlyList<UiControl> controls)
    {
        var key = new StringBuilder(action.Action.Trim().ToLowerInvariant());
        if (action.Raw.ValueKind == JsonValueKind.Object) AppendFields(key, action.Raw, controls, topLevel: true);
        return key.ToString();
    }

    // A numbered control counts as the control it is, not as the model described
    // it: in a Save As loop the same OK button was described three ways, so no
    // two rounds of Save and OK matched and 30 of them ran.
    private static void AppendFields(StringBuilder key, JsonElement element, IReadOnlyList<UiControl> controls, bool topLevel)
    {
        var control = element.TryGetProperty("control", out var number)
            && AgentAction.WholeNumber(number) is { } index
            && index >= 0 && index < controls.Count
                ? controls[index]
                : null;
        if (control is not null)
        {
            key.Append("|control=").Append(control.Name).Append('/').Append(control.Role);
            // Which one, where several share a name: the right "Open" in a Save dialog was
            // refused as a repeat because three other buttons had been clicked under that name.
            var alike = controls.Where(other => other.Name == control.Name && other.Role == control.Role).ToList();
            if (alike.Count > 1) key.Append('#').Append(alike.FindIndex(other => ReferenceEquals(other, control)));
        }

        foreach (var field in element.EnumerateObject().OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            if (IgnoredFields.Contains(field.Name) || (topLevel && field.NameEquals("action"))) continue;
            if (control is not null && (field.NameEquals("control") || field.NameEquals("description"))) continue;
            key.Append('|').Append(field.Name).Append('=');
            AppendValue(key, field.Value, controls);
        }
    }

    // Steps inside a batch are compared the same way as a single action.
    private static void AppendValue(StringBuilder key, JsonElement value, IReadOnlyList<UiControl> controls)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                key.Append('{');
                AppendFields(key, value, controls, topLevel: false);
                key.Append('}');
                break;
            case JsonValueKind.Array:
                key.Append('[');
                foreach (var item in value.EnumerateArray())
                {
                    AppendValue(key, item, controls);
                    key.Append(',');
                }
                key.Append(']');
                break;
            default:
                key.Append(value.GetRawText());
                break;
        }
    }
}

/// <summary>
/// Tells scrolling towards a control from scrolling in circles, for a model that
/// gets no screenshot. Only controls on screen are listed, so a button far down a
/// page is reached by scrolling, while the page's text stays the same throughout.
/// </summary>
internal sealed class ScrollReach
{
    // Enough for a long page, and an end for one that never stops loading more.
    public const int MaxPerPage = 20;

    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private string? _page;
    private int _used;

    /// <summary>True when the last scroll brought a control into the list that this page had not shown before.</summary>
    public bool BroughtNewControls(string page, IEnumerable<UiControl> controls, bool justScrolled)
    {
        var samePage = page == _page;
        if (!samePage)
        {
            _page = page;
            _seen.Clear();
            _used = 0;
        }
        var added = 0;
        foreach (var control in controls)
        {
            if (_seen.Add($"{control.Name}/{control.Role}")) added++;
        }
        return samePage && justScrolled && added > 0 && _used++ < MaxPerPage;
    }
}
