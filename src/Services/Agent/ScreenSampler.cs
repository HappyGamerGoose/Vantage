// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/ScreenSampler.cs
//
// Real pixel comparison for "did the action land?" and "has the screen
// finished changing?". Comparing encoded JPEG bytes cannot answer either: any
// small redraw changes the file size, so a hover highlight read as a total
// change, ended the wait early and left the next screenshot mid-transition.
// These frames are small grayscale copies of the screen, cheap enough to poll.

namespace Vantage.Services.Agent;

/// <summary>
/// <paramref name="Covered"/> marks pixels hidden by Vantage's own status bar, on
/// systems that cannot leave it out of a capture; they are never compared.
/// </summary>
internal sealed record ScreenFrame(byte[] Gray, int Width, int Height, int LogicalWidth, int LogicalHeight, int PhysicalWidth = 0, bool[]? Covered = null);

/// <summary>A window's rectangle in physical screen pixels.</summary>
internal readonly record struct ScreenRegion(int Left, int Top, int Right, int Bottom);

/// <summary>Share of pixels that differ across the screen and around a point.</summary>
internal readonly record struct FrameDelta(double Global, double Local)
{
    // A real but distant change, Calculator's small expression line, measured
    // 0.022% of the screen, which is why callers compare inside the front window:
    // across the whole screen, other apps animating reached far more than that.
    // Around the pointer a toggle or a focus ring is enough, however small it is
    // against the whole screen.
    public bool IsChange => Global >= 0.00015 || Local >= 0.015;

    public bool IsMotion => Global >= 0.0004;
}

internal static class ScreenSampler
{
    private const int MaxFrameWidth = 960;
    private const int PixelTolerance = 14;
    private const int LocalRadiusLogical = 70;

    public static ScreenFrame? Capture() => ScreenGrab.Capture(MaxFrameWidth);

    /// <summary>
    /// With a region, only that window counts: anything animating elsewhere on
    /// the screen says nothing about whether this action landed. The global
    /// figure stays a share of the whole screen, so one threshold fits any window.
    /// </summary>
    public static FrameDelta Compare(ScreenFrame before, ScreenFrame after, int? pointerX = null, int? pointerY = null, ScreenRegion? region = null)
    {
        if (before.Width != after.Width || before.Height != after.Height) return new FrameDelta(1, 1);

        var width = before.Width;
        int regionLeft = 0, regionTop = 0, regionRight = width - 1, regionBottom = before.Height - 1;
        if (region is { } window)
        {
            var toFrame = (double)width / (before.PhysicalWidth > 0 ? before.PhysicalWidth : before.LogicalWidth);
            regionLeft = Math.Clamp((int)(window.Left * toFrame), 0, width - 1);
            regionRight = Math.Clamp((int)(window.Right * toFrame), 0, width - 1);
            regionTop = Math.Clamp((int)(window.Top * toFrame), 0, before.Height - 1);
            regionBottom = Math.Clamp((int)(window.Bottom * toFrame), 0, before.Height - 1);
        }
        int left = -1, right = -1, top = -1, bottom = -1;
        if (pointerX is { } px && pointerY is { } py && before.LogicalWidth > 0 && before.LogicalHeight > 0)
        {
            var scale = (double)width / before.LogicalWidth;
            var radius = Math.Max(4, (int)(LocalRadiusLogical * scale));
            var cx = (int)(px * scale);
            var cy = (int)(py * (double)before.Height / before.LogicalHeight);
            left = Math.Max(0, cx - radius);
            right = Math.Min(width - 1, cx + radius);
            top = Math.Max(0, cy - radius);
            bottom = Math.Min(before.Height - 1, cy + radius);
        }

        int changed = 0, localChanged = 0, localTotal = 0;
        var a = before.Gray;
        var b = after.Gray;
        var hiddenBefore = before.Covered;
        var hiddenAfter = after.Covered;
        for (var y = regionTop; y <= regionBottom; y++)
        {
            var row = y * width;
            var inLocalRow = top >= 0 && y >= top && y <= bottom;
            for (var x = regionLeft; x <= regionRight; x++)
            {
                if (hiddenBefore?[row + x] == true || hiddenAfter?[row + x] == true) continue;
                var different = Math.Abs(a[row + x] - b[row + x]) > PixelTolerance;
                if (different) changed++;
                if (inLocalRow && x >= left && x <= right)
                {
                    localTotal++;
                    if (different) localChanged++;
                }
            }
        }

        var total = a.Length;
        return new FrameDelta(
            total > 0 ? (double)changed / total : 0,
            localTotal > 0 ? (double)localChanged / localTotal : 0);
    }

    /// <summary>
    /// Bridges to the verifier, whose thresholds were tuned against the old
    /// all-or-nothing byte comparison: a real change clears every one of them.
    /// </summary>
    public static ScreenshotDiff ToScreenshotDiff(FrameDelta delta)
    {
        var ratio = delta.IsChange ? Math.Max(0.02, delta.Global) : delta.Global;
        return new ScreenshotDiff(
            ratio, 0, 0, ratio,
            $"pixels changed: {delta.Global:P2} of screen, {delta.Local:P1} around the pointer",
            TimeSpan.Zero);
    }

    /// <summary>
    /// Polls until the action's effect has finished drawing, or until it is
    /// clear nothing is going to change. Returns the last frame seen.
    /// </summary>
    public static async Task<ScreenFrame?> SettleAsync(
        ScreenFrame? baseline,
        int noChangeBudgetMs,
        Func<(int X, int Y)?> pointer,
        CancellationToken ct) =>
        await SettleAsync(baseline, new SettlePlan(noChangeBudgetMs), pointer, null, ct);

    public static async Task<ScreenFrame?> SettleAsync(
        ScreenFrame? baseline,
        SettlePlan plan,
        Func<(int X, int Y)?> pointer,
        string? titleBefore,
        CancellationToken ct)
    {
        if (baseline is null) return null;

        var tracker = new SettleTracker(plan);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var previous = baseline;
        var latest = baseline;
        while (true)
        {
            await Task.Delay(SettleTracker.PollIntervalMs, ct);
            var frame = await Task.Run(Capture, ct);
            if (frame is null) return latest;

            var target = pointer();
            var window = ForegroundWindowProbe.ReadRegion();
            var fromBase = Compare(baseline, frame, target?.X, target?.Y, window);
            var fromPrevious = Compare(previous, frame, null, null, window);
            latest = frame;
            previous = frame;
            var titleChanged = plan.AwaitTitleMs > 0 && titleBefore is not null
                && !string.Equals(ForegroundWindowProbe.Read().Title, titleBefore, StringComparison.Ordinal);
            if (tracker.IsDone(fromBase, fromPrevious, watch.ElapsedMilliseconds, titleChanged)) return latest;
        }
    }
}

internal readonly record struct ForegroundWindowInfo(string Title, string ProcessName)
{
    public bool IsBrowser => BrowserPolicy.IsBrowserProcess(ProcessName);
}

internal static class BrowserPolicy
{
    private static readonly string[] CurrentTabPhrases = { "this tab", "current tab", "same tab", "existing tab", "open tab" };

    public static bool IsBrowserProcess(string? process) =>
        process is not null && ShellDialect.BrowserProcesses.Contains(process, StringComparer.OrdinalIgnoreCase);

    /// <summary>The user's open tabs are their work, unless the task is about one of them.</summary>
    public static bool GoalAllowsCurrentTab(string? goal) =>
        goal is not null && CurrentTabPhrases.Any(phrase => goal.Contains(phrase, StringComparison.OrdinalIgnoreCase));

    private static readonly System.Text.RegularExpressions.Regex BrowserInGoal = new(
        @"\b(?:[Ii]n|[Ww]ith|[Uu]se|[Uu]sing|[Oo]pen|[Ll]aunch|[Ss]tart|[Tt]hrough|[Vv]ia)\s+(?:the\s+)?(?:(?:[Gg]oogle|[Mm]icrosoft|[Mm]ozilla)\s+)?" +
        @"(?<name>[Cc]hrome|[Ff]irefox|[Vv]ivaldi|Edge|Brave|Opera)\b", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex Declined = new(
        @"\b(?:not|don'?t|don’t|never|without|avoid|instead of|rather than)\b[^.;,\n]{0,20}$",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// The one browser the task says to use, as its process is called, or null. A bare
    /// address opens in the browser Windows prefers: told to use Chrome, a run read
    /// four of its five articles in Edge.
    /// </summary>
    public static string? BrowserNamedIn(string? goal)
    {
        if (string.IsNullOrEmpty(goal)) return null;
        var named = BrowserInGoal.Matches(goal)
            .Where(match => !Declined.IsMatch(goal[..match.Index]))
            .Select(match => match.Groups["name"].Value.ToLowerInvariant() is var name && name == "edge" ? "msedge" : name)
            .Distinct().ToList();
        return named.Count == 1 ? named[0] : null;
    }

    /// <summary>
    /// A small box of the browser over the page, such as Chrome's site information.
    /// It has a few buttons, no address bar and only the site's name for a title.
    /// </summary>
    public static bool IsBrowserBox(string? process, string? title, IReadOnlyList<UiControl> controls) =>
        IsBrowserProcess(process) && !string.IsNullOrWhiteSpace(title) && !title.Contains(" - ", StringComparison.Ordinal) && !IsBlankTab(title)
        && controls.Count is > 0 and <= 12 && !controls.Any(control => control.Role is "edit" or "tab-item");

    public static bool IsBlankTab(string? windowTitle) =>
        windowTitle is not null
        && (windowTitle.StartsWith("new tab", StringComparison.OrdinalIgnoreCase)
            || windowTitle.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase));

    public static bool IsAddressBar(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        var text = UiControlGrounding.Normalize(target);
        return text.Contains("address and search", StringComparison.Ordinal)
            || text.Contains("address bar", StringComparison.Ordinal)
            || text.Contains("url bar", StringComparison.Ordinal)
            || text.Contains("location bar", StringComparison.Ordinal)
            || text.Contains("omnibox", StringComparison.Ordinal);
    }

    public static bool IsAddressBarShortcut(string? chord)
    {
        var parts = Chord.Parts(chord);
        return parts.Count switch
        {
            1 => parts[0] == "f6",
            2 => (parts.Contains("ctrl") && parts.Contains("l")) || (parts.Contains("alt") && parts.Contains("d")),
            _ => false,
        };
    }

    public static bool IsNewTabShortcut(string? chord)
    {
        var parts = Chord.Parts(chord);
        return parts.Count == 2 && parts.Contains("ctrl") && parts.Contains("t");
    }
}

/// <summary>
/// Whether typing into the address bar would replace a page. Every tab that was
/// not opened for this navigation may be the user's work, and a tab reached by
/// Ctrl+Tab looks no different from one the run opened itself, so each navigation
/// gets its own tab unless the task is about the open one.
/// </summary>
internal sealed class BrowserTabTracker
{
    private bool _freshTab;

    public void OnNewTabOpened() => _freshTab = true;

    public void OnAddressUsed() => _freshTab = false;

    public bool ShouldOpenNewTab(ForegroundWindowInfo foreground, string? goal)
    {
        if (_freshTab || !foreground.IsBrowser) return false;
        return !BrowserPolicy.GoalAllowsCurrentTab(goal) && !BrowserPolicy.IsBlankTab(foreground.Title);
    }
}

internal static class DonePolicy
{
    /// <summary>
    /// The model answers from a screenshot taken before its call, which can be
    /// many seconds old. If the screen has moved on since then, the `done` is
    /// about a screen that no longer exists.
    /// </summary>
    public static bool ScreenMovedSinceLook(FrameDelta sinceScreenshot) => sinceScreenshot.Global >= 0.01;

    /// <summary>The parts of the task a `done` says were not done, given as a list or one string.</summary>
    public static List<string> NotDoneParts(AgentAction done)
    {
        var parts = done.GetStringList("not_done");
        if (parts.Count == 0 && done.GetString("not_done") is { } single && !string.IsNullOrWhiteSpace(single))
            parts.Add(single.Trim());
        return parts;
    }

    /// <summary>
    /// Asked once, before a task with several steps may finish. Gemini 3.8 Flash
    /// found no raw.zip to extract and skipped that step, then wrote "Everything
    /// requested has been completed accurately", and the run was shown as done.
    /// Returns null when fewer than two steps are still open.
    /// </summary>
    public static string? StepCheck(IEnumerable<PersistentTaskContext.TaskTodoItem> todos)
    {
        var open = todos.Where(item => item.Id != "goal" && !item.IsCompleted).Select(item => item.Text).ToList();
        if (open.Count < 2) return null;
        return "NOT DONE: before finishing, check each step of the task against what you actually did:\n  - " +
               string.Join("\n  - ", open) +
               "\nIf every step was done, send `done` again. If a step was skipped or only partly done, send `done` with " +
               "\"not_done\": [\"<step>: <why>\"] for each one, and the user will be told. Never say a step was done when it was not.";
    }

    /// <summary>The run's result line. The hook reads the outcome from how it starts.</summary>
    /// <param name="open">Parts of the task that the check of the finished work could not confirm.</param>
    public static string FinishedLine(int steps, IReadOnlyList<string> notDone, IReadOnlyList<string> unconfirmed, IReadOnlyList<string>? open = null)
    {
        var problems = new List<string>();
        if (notDone.Count > 0) problems.Add($"these parts were not done: {string.Join("; ", notDone)}");
        if (unconfirmed.Count > 0) problems.Add($"these values could not be confirmed and may be wrong: {string.Join(", ", unconfirmed)}");
        if (open is { Count: > 0 }) problems.Add($"a check of the finished work could not confirm these parts: {string.Join("; ", open)}");
        return problems.Count == 0
            ? $"done in {steps} steps"
            : $"needs review: finished in {steps} steps, but {string.Join(", and ", problems)}";
    }
}

/// <summary>
/// Decides when an action's effect has finished. Nothing changed: give the UI
/// a budget to react, which only a true no-op pays in full. Something changed:
/// wait for the screen to go still, so the next screenshot is never taken
/// mid-transition, with a cap for animations that never stop.
/// </summary>
internal sealed class SettleTracker
{
    public const int PollIntervalMs = 40;

    private readonly SettlePlan _plan;
    private long _lastMotionMs;
    private bool _titleChanged;

    public SettleTracker(int noChangeBudgetMs) : this(new SettlePlan(noChangeBudgetMs))
    {
    }

    public SettleTracker(SettlePlan plan) => _plan = plan;

    public bool Changed { get; private set; }

    public bool IsDone(FrameDelta fromBaseline, FrameDelta fromPrevious, long elapsedMs, bool titleChanged = false)
    {
        if (!Changed && fromBaseline.IsChange)
        {
            Changed = true;
            _lastMotionMs = elapsedMs;
        }
        if (titleChanged && !_titleChanged)
        {
            _titleChanged = true;
            Changed = true;
            _lastMotionMs = elapsedMs;
        }
        if (fromPrevious.IsMotion) _lastMotionMs = elapsedMs;

        // A page that is still fetching looks perfectly still: the typed text
        // has been drawn and nothing else moves yet. Until the title changes,
        // stillness proves nothing.
        if (_plan.AwaitTitleMs > 0 && !_titleChanged && elapsedMs < _plan.AwaitTitleMs) return false;

        if (!Changed) return elapsedMs >= _plan.NoChangeBudgetMs;
        return elapsedMs - _lastMotionMs >= _plan.QuietMs || elapsedMs >= _plan.MaxMs;
    }
}

/// <summary>How to decide that an action's effect has finished.</summary>
internal sealed record SettlePlan(int NoChangeBudgetMs, int QuietMs = 220, int MaxMs = 2500, int AwaitTitleMs = 0);

internal static class SettlePolicy
{
    private const int PageQuietMs = 600;
    private const int NavigationMaxMs = 4000;
    private const int AwaitTitleMs = 2500;

    public static SettlePlan Plan(AgentAction action, bool browserInFront)
    {
        var budget = NoChangeBudgetMs(action);
        if (budget == 0) return new SettlePlan(0);
        if (browserInFront && SubmitsSomething(action))
            return new SettlePlan(Math.Max(budget, AwaitTitleMs), PageQuietMs, NavigationMaxMs, AwaitTitleMs);
        if (action.Action.Trim().ToLowerInvariant() == "launch_app" && OpensUrl(action))
            return new SettlePlan(Math.Max(budget, AwaitTitleMs), PageQuietMs, NavigationMaxMs, AwaitTitleMs);
        // A link click draws its hover at once and only then starts loading.
        if (browserInFront && action.Action.Trim().ToLowerInvariant() is "click" or "click_xy" or "click_element")
            return new SettlePlan(budget, PageQuietMs);
        return new SettlePlan(budget);
    }

    /// <summary>
    /// The same plan without a wait that is over already. A launch that brought its
    /// window up, and a step that waited for its own result, have nothing left to
    /// react: Calculator, in front from the start, was watched for 1.5 s five times.
    /// </summary>
    public static SettlePlan AfterResult(AgentAction action, SettlePlan plan, bool launchIsUp)
    {
        if (plan.NoChangeBudgetMs == 0) return plan;
        var last = action.Action.Trim().Equals("batch", StringComparison.OrdinalIgnoreCase)
            ? action.GetActionList("steps").LastOrDefault() ?? action
            : action;
        var name = last.Action.Trim().ToLowerInvariant();
        if (name == "read_text" || last.GetBool("read_answer", false) || last.GetBool("save_as", false)) return new SettlePlan(ReadyMs);
        return name == "launch_app" && launchIsUp ? new SettlePlan(LaunchedMs) : plan;
    }

    /// <summary>
    /// Whether a launch is over. A page can be read as soon as its window is in front,
    /// but under the title it had before, that is still the page opened earlier.
    /// </summary>
    public static bool IsUp(bool isPage, bool readable, string? titleBefore, string titleNow) =>
        readable && (!isPage || titleBefore != titleNow);

    private const int ReadyMs = 80;
    private const int LaunchedMs = 300;

    internal static bool OpensUrl(AgentAction action)
    {
        var target = action.GetString("executable")?.TrimStart() ?? string.Empty;
        return target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the action ends by pressing Enter, which is what starts a page load.</summary>
    internal static bool SubmitsSomething(AgentAction action)
    {
        switch (action.Action.Trim().ToLowerInvariant())
        {
            case "batch":
                return action.GetActionList("steps").Any(SubmitsSomething);
            case "type":
                return action.GetBool("enter", false);
            case "press_key" or "press_window_key":
                return IsEnter(action.GetString("combo"));
            case "key":
                return action.GetStringList("keys") is { Count: 1 } keys && IsEnter(keys[0]);
            default:
                return false;
        }
    }

    private static bool IsEnter(string? key) =>
        key?.Trim().ToLowerInvariant() is "enter" or "return";

    /// <summary>
    /// How long to wait for a first visible reaction, by action. Zero means
    /// the action cannot change the screen, so no frames are taken at all.
    /// </summary>
    public static int NoChangeBudgetMs(AgentAction action) => action.Action.Trim().ToLowerInvariant() switch
    {
        "done" or "fail" or "wait" or "screenshot" or "move_mouse" or "list_windows" or "get_window_state" or "read_text"
            or "list_apps" or "list_processes" or "frontmost_app" or "displays" or "cursor_position"
            or "vantage_get_clipboard" or "vantage_set_clipboard" or "save_to_knowledge" or "wait_for_app" => 0,
        "type" or "type_text" or "type_window_text" or "set_value" => 350,
        ShellDialect.Action => 350,
        "launch_app" or "focus_app" or "activate_window" or "close_app" or "resize_app" or "kill_process" => 1500,
        "key" or "press_key" or "press_window_key" => 1200,
        "batch" => 1200,
        _ => 900,
    };
}
