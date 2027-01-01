// SPDX-License-Identifier: MIT
// Vantage — Services/S3/VantageACI.cs
//
// Ported from gui_agents/s3/agents/grounding.py (the OSWorldACI class) and
// s1/aci/WindowsOSACI.py. This is the agent-action interface — every
// method takes a NATURAL-LANGUAGE description (e.g. "the Start button at
// the bottom-left of the taskbar") and resolves it to (x, y) coordinates
// via a grounding LLM call, then dispatches to WindowsAutomationService.
//
// The key win over Vantage's previous orchestrator: the worker LLM never
// has to compute coordinates itself. It just says WHAT to click in plain
// English. The grounding model does the visual search.

using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vantage.Models;

namespace Vantage.Services.Agent;

public sealed class VantageACI
{
    private const int MaxBatchSteps = 16;
    private static readonly HashSet<string> BatchableActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "click", "double_click", "right_click", "click_xy", "type", "type_text", "key", "press_key",
        "scroll", "scroll_xy", "drag", "drag_xy", "move_mouse",
        "highlight_text_span", "activate_window", "click_element",
        "click_window_xy", "scroll_window", "drag_window", "set_value",
        "type_window_text", "press_window_key", "launch_app", "focus_app",
        "resize_app", "close_app", "wait", ShellDialect.Action,
        "vantage_set_clipboard", "done", "read_text", ActionRecipes.DaysBetween, FileCopies.Action
    };
    private readonly LMMEngine _groundingEngine;
    private readonly WindowsAutomationService.MonitorGeometry _monitor;
    private readonly LmmAgent _groundingAgent;
    private readonly ComputerUseSession _computerUse = new();
    private byte[]? _screenshotJpeg;
    private int _screenshotWidth;
    private int _screenshotHeight;

    public string Platform { get; }
    public List<string> Notes { get; } = new();

    // Timing surface — Worker.cs writes "grounding=NNms" into its per-step
    // log so we can see how many milliseconds each grounding LLM call
    // chewed. Reset at the top of ExecuteAsync; accumulated only when
    // GroundAsync is invoked.
    private long _groundingMs;
    public long LastGroundingMs => _groundingMs;

    public VantageACI(
        LMMEngine engine,
        WindowsAutomationService.MonitorGeometry monitor,
        string platform = ShellDialect.SystemName)
    {
        _groundingEngine = engine;
        _monitor = monitor;
        _groundingAgent = new LmmAgent(engine, PROCEDURAL_MEMORY.GROUNDING_SYSTEM_PROMPT);
        Platform = platform;
    }

    // Controls of the foreground window as the model saw them this turn.
    // They describe the screen only until something acts on it, so a batch
    // marks them stale after its first step.
    private IReadOnlyList<UiControl> _controls = Array.Empty<UiControl>();
    private IntPtr _controlsWindow;
    private bool _controlsFresh;
    private int _accessibilityHits;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CoordinateConvention> s_conventions = new();

    public int AccessibilityHits => _accessibilityHits;

    internal void AssignControls(IReadOnlyList<UiControl> controls, IntPtr window)
    {
        _controls = controls;
        _controlsWindow = window;
        _controlsFresh = controls.Count > 0;
    }

    // The list describes one window as the model saw it. If the user or the
    // action moved focus elsewhere, its rectangles belong to something hidden.
    /// <summary>The model takes no images: a description can only be matched to a named control.</summary>
    public bool TextOnly { get; set; }

    private bool ControlsUsable =>
        _controlsFresh && Vantage.Common.NativeInterop.GetForegroundWindow() == _controlsWindow;

    private (int X, int Y) ControlCenterLogical(UiControl control)
    {
        var (clickX, clickY) = control.ClickPoint(_monitor.LogicalToPhysicalScale);
        var (x, y) = ComputerUseSession.PhysicalToLogical(clickX, clickY);
        return (Math.Clamp(x, 0, _monitor.LogicalWidth - 1), Math.Clamp(y, 0, _monitor.LogicalHeight - 1));
    }

    /// <summary>Resolves a `control` number, or explains why it cannot be used.</summary>
    /// <summary>Switching tabs only changes what is in view, so it is not progress.</summary>
    internal bool IsTabControl(int? number) =>
        number is >= 0 && number < _controls.Count
        && _controls[number.Value].Role.Equals("tab-item", StringComparison.OrdinalIgnoreCase);

    private ActionResult? TryResolveControlNumber(AgentAction action, out (int X, int Y) point)
    {
        point = default;
        if (action.GetInt("control") is not { } number) return null;
        if (!ControlsUsable)
        {
            return new ActionResult(ActionOutcome.Failed,
                $"control {number} is out of date: the screen or window changed after that list was made. " +
                "Use a number from the newest FOREGROUND_CONTROLS, once per turn, as the first step of a batch.");
        }
        if (number < 0 || number >= _controls.Count)
            return new ActionResult(ActionOutcome.Failed, $"control {number} is not in the current FOREGROUND_CONTROLS list");

        var control = _controls[number];
        if (!control.Enabled || control.Offscreen)
            return new ActionResult(ActionOutcome.Failed, $"control {number} \"{control.Name}\" is disabled or scrolled out of view");

        var description = action.GetString("description");
        if (UiControlGrounding.DescriptionContradicts(description, control, _controls))
        {
            var fitting = UiControlGrounding.Meant(description!, _controls);
            var instead = fitting is not null
                ? $"\"{fitting.Name}\" is control {IndexOfControl(fitting)}."
                : "Pick the number whose name is what you want, or reach it another way if it is not listed.";
            return new ActionResult(ActionOutcome.Failed,
                $"nothing was clicked: control {number} is \"{control.Name}\" ({control.Role}), which is not \"{description}\". {instead} " +
                $"If you do mean \"{control.Name}\", send it with no description.");
        }

        point = ControlCenterLogical(control);
        _lastGroundDescription = control.Name;
        _accessibilityHits++;
        return new ActionResult(ActionOutcome.Success, control.Name);
    }

    private int IndexOfControl(UiControl control)
    {
        for (var i = 0; i < _controls.Count; i++)
            if (ReferenceEquals(_controls[i], control)) return i;
        return -1;
    }

    public void AssignScreenshot(byte[] jpegBytes)
    {
        _screenshotJpeg = jpegBytes;
        // Read the PNG's IHDR chunk so the grounding layer knows which
        // coord-space the LLM is reasoning in. Without this, the LLM
        // returns coords assuming the image is the screen, but the agent
        // treats them as logical-pixel coords on the actual monitor — a
        // 1.0-1.5× scale mismatch that drags every click off-target.
        var (w, h) = ReadImageDimensions(jpegBytes);
        _screenshotWidth  = w;
        _screenshotHeight = h;
    }

    public async Task<ActionResult> ExecuteAsync(AgentAction action, CancellationToken ct)
    {
        // Reset grounding timing at the start of each step. Worker reads
        // LastGroundingMs after ExecuteAsync returns to feed its verbose log.
        _groundingMs = 0;
        UserTookOver = false;
        _reads.Clear();
        SavedPath = null;
        LaunchIsUp = false;

        try
        {
            return await ExecuteCoreAsync(action, ct);
        }
        catch (UserTookOverException)
        {
            // Not a failure of the action: the user took the mouse or keyboard,
            // and nothing after that was sent. A batch stops at that step too.
            CommonUtils.LogDiagnostic("aci-user-took-over", $"action={action.Action}");
            UserTookOver = true;
            return new ActionResult(ActionOutcome.Success, UserTookOverException.Feedback);
        }
    }

    /// <summary>True when the last action was stopped partway because the user used the mouse or keyboard.</summary>
    internal bool UserTookOver { get; private set; }

    /// <summary>The name of an element in the latest window observation, without using the observation up.</summary>
    internal string? PeekElementName(string? windowId, string? observationId, int? elementIndex) =>
        _computerUse.PeekElementName(windowId, observationId, elementIndex);

    private async Task<ActionResult> ExecuteCoreAsync(AgentAction action, CancellationToken ct)
    {
        var actionName = action.Action?.Trim().ToLowerInvariant() ?? string.Empty;

        // A text-only run has no screenshot by design; grounding then never asks for one.
        if (!TextOnly && (_screenshotJpeg is null || _screenshotJpeg.Length == 0))
            return new ActionResult(ActionOutcome.Failed, "no screenshot assigned; cannot ground description to coordinates");

        // Window observations are point-in-time capabilities. Any legacy
        // desktop-wide action makes the cached tree/coordinates stale.
        if (actionName != "batch" && !ComputerUseSession.IsScopedAction(actionName))
            _computerUse.Invalidate();

        if (actionName != "batch" && _enterPressedFor is { } saved)
        {
            _enterPressedFor = null;
            if (IrreversibleStep.IsPlainEnter(action))
                return new ActionResult(ActionOutcome.Success, $"Enter was not pressed again: it was pressed after the path, and {saved} is saved");
        }

        // Wrap dispatch in a try/catch so a failure deep in the Windows
        // automation stack (SetCursorPos returning FALSE, SendInput
        // blocked by a sandbox, etc.) surfaces as a normal Failed
        // ActionResult instead of escaping the entire run loop. The
        // agent loop has its own stuck-state recovery; we shouldn't
        // tear that down with an unhandled exception. The single flat
        // switch below groups every action into one place — UI-input,
        // app-lifecycle, observation, terminators — so the dispatch
        // path is one jump per call.
        try
        {
            return actionName switch
            {
                "batch"            => await DoBatchAsync(action, ct),
                // ── UI-input actions (sent to the grounding layer or click_xy) ──
                "click"            => await DoClickAsync(action, ct),
                "double_click"     => await DoClickAsync(WithClickOption(action, "num_clicks", 2), ct),
                "right_click"      => await DoClickAsync(WithClickOption(action, "button", "right"), ct),
                "click_xy"         => await DoClickAtAsync(action, ct),
                "type"             => await DoTypeAsync(action, ct),
                "type_text"        => await DoTypeTextAsync(action, ct),
                "key"              => DoKey(action),
                "press_key"        => DoPressKey(action),
                "scroll"           => await DoScrollAsync(action, ct),
                "scroll_xy"        => DoScrollAt(action),
                "drag"             => await DoDragAsync(action, ct),
                "drag_xy"          => await DoDragAtAsync(action, ct),
                "move_mouse"       => DoMoveMouse(action),
                "highlight_text_span" => await DoHighlightSpanAsync(action, ct),

                // Window-bound computer-use actions. IDs and element indexes
                // must come from list_windows/get_window_state and are never
                // reconstructed from titles or guessed coordinates.
                "read_text"         => await DoReadTextAsync(action),
                "list_windows"      => DoListWindows(),
                "get_window_state"  => DoGetWindowState(action),
                "activate_window"   => _computerUse.ActivateWindow(action.GetString("window_id")),
                "click_element"     => await _computerUse.ClickElementAsync(
                    action.GetString("window_id"), action.GetString("observation_id"),
                    action.GetInt("element_index"), action.GetString("button") ?? "left",
                    action.GetInt("click_count") ?? 1, ct),
                "click_window_xy"   => await _computerUse.ClickWindowAsync(
                    action.GetString("window_id"), action.GetString("observation_id"),
                    action.GetInt("x"), action.GetInt("y"),
                    action.GetString("button") ?? "left", action.GetInt("click_count") ?? 1, ct),
                "scroll_window"     => _computerUse.ScrollWindow(
                    action.GetString("window_id"), action.GetString("observation_id"),
                    action.GetInt("x"), action.GetInt("y"), action.GetInt("scroll_y")),
                "drag_window"       => await _computerUse.DragWindowAsync(
                    action.GetString("window_id"), action.GetString("observation_id"),
                    action.GetInt("from_x"), action.GetInt("from_y"),
                    action.GetInt("to_x"), action.GetInt("to_y"), ct),
                "set_value"         => _computerUse.SetValue(
                    action.GetString("window_id"), action.GetString("observation_id"),
                    action.GetInt("element_index"), action.GetString("value") ?? string.Empty),
                "type_window_text"  => await _computerUse.TypeTextAsync(
                    action.GetString("window_id"), action.GetString("observation_id"),
                    action.GetString("text") ?? string.Empty, action.GetInt("delay_ms") ?? 0, ct),
                "press_window_key"  => _computerUse.PressKey(
                    action.GetString("window_id"), action.GetString("observation_id"),
                    action.GetString("combo") ?? string.Empty),

                // ── App lifecycle + shell ──
                "launch_app"       => await DoLaunchAppAsync(action, ct),
                "focus_app"        => await DoFocusAppAsync(action, ct),
                "resize_app"       => DoResizeApp(action),
                "close_app"        => DoCloseApp(action),
                "wait_for_app"     => await DoWaitForAppAsync(action, ct),
                "kill_process"     => DoKillProcess(action),
                ShellDialect.Action  => await DoRunPowerShellAsync(action, ct),

                // ── Observation / data-collection tools ──
                "list_apps"        => DoListApps(),
                "list_processes"   => DoListProcesses(action),
                "frontmost_app"    => DoFrontmostApp(),
                "displays"         => DoDisplays(),
                "cursor_position"  => DoCursorPosition(),
                "vantage_get_clipboard" => HandleGetClipboard(),

                // ── Cheap no-ops / metadata signals ──
                "screenshot"       => new ActionResult(ActionOutcome.Success, "screenshot refresh"),
                "wait"             => await DoWaitAsync(action, ct),
                // Turned into batches before they get here, unless something was missing.
                "read_pages"       => new ActionResult(ActionOutcome.Failed, ActionRecipes.Usage(actionName)),
                "calculate"        => new ActionResult(ActionOutcome.Failed, ActionRecipes.Usage(actionName)),
                "notepad_file"     => new ActionResult(ActionOutcome.Failed, ActionRecipes.Usage(actionName)),
                "days_between"     => await CountDaysAsync(action, ct),
                "copy_files"       => await CopyFilesAsync(action, ct),
                "save_to_knowledge"=> HandleSaveToKnowledge(action),

                // ── Vantage-specific clipboard write is async (uses SetClipboardText
                //     which marshals across processes); other clipboard ops are sync. ──
                "vantage_set_clipboard" => await HandleSetClipboardAsync(action, ct),

                // ── Lifecycle terminators ──
                "done" => new ActionResult(ActionOutcome.Done, "agent signaled done"),
                "fail" => new ActionResult(ActionOutcome.FailedFatal,
                                       action.GetString("reason") ?? "agent signaled fail"),

                _ => new ActionResult(ActionOutcome.Failed, $"unknown action '{action.Action}'"),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (UserTookOverException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The exception came from deep in the input stack (most
            // often SetCursorPos or SendInput). Surface it as a Failed
            // result so the agent can pivot; do NOT crash the run.
            return new ActionResult(ActionOutcome.Failed,
                $"input layer failed during `{actionName}`: {ex.Message}. " +
                "Try a hotkey (Tab/Enter/Escape/Alt+Tab) or take a `screenshot` to re-evaluate the desktop.");
        }
    }

    /// <summary>What the last read_text found, for the worker to keep.</summary>
    internal IReadOnlyList<string> LastReadExcerpts { get; private set; } = Array.Empty<string>();

    /// <summary>True when the window had no readable text at all.</summary>
    internal bool LastReadUnavailable { get; private set; }

    /// <summary>What the last read_text asked for that this page had already given matches for.</summary>
    private HashSet<string> _lastReadResumed = new();

    /// <summary>Whether the last read_text found this word, now or in an earlier read of the same page.</summary>
    internal bool LastReadFound(string word) =>
        _lastReadResumed.Contains(word.Trim().ToLowerInvariant())
        || LastReadExcerpts.Any(excerpt => excerpt.Contains(word.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The title of the window the last read_text read.</summary>
    internal string LastReadTitle { get; private set; } = "";

    /// <summary>One window read during the action, with what the search found there.</summary>
    internal sealed record TextRead(string Title, string Text, bool IsBrowser, IReadOnlyList<string> Excerpts, bool Unavailable, bool Read, bool Loaded, IReadOnlyList<string> Searches, Func<string, bool> Found)
    {
        /// <summary>The address, when read_pages opened the page.</summary>
        public string? Url { get; init; }

        /// <summary>The words that are not on the page, when its opening sentence was given for them.</summary>
        public IReadOnlyList<string> Instead { get; init; } = Array.Empty<string>();
    }

    /// <summary>Everything the last action read, in order. A batch can read several pages.</summary>
    internal IReadOnlyList<TextRead> Reads => _reads;

    private readonly List<TextRead> _reads = new();
    private string _lastReadText = "";

    /// <summary>The file the last action saved and found on disk, or null.</summary>
    internal string? SavedPath { get; private set; }

    /// <summary>True when the last launch brought its window or page up, so there is nothing left to wait for.</summary>
    internal bool LaunchIsUp { get; private set; }

    // Files this run wrote through its own save step: these alone may be written over.
    private readonly HashSet<string> _savedByRun = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _recipeHints = new(StringComparer.Ordinal);
    private const int MaxRecipeHints = 2;

    private readonly Dictionary<string, int> _recipeFailures = new(StringComparer.Ordinal);

    /// <summary>
    /// Counts a recipe that did not work and, when it is one too many, says what to do
    /// instead. A run was offered the same broken recipe ten times, although typing the
    /// sums one by one had worked in every run before it.
    /// </summary>
    private string NoteRecipeFailed(string recipe)
    {
        _recipeFailures[recipe] = _recipeFailures.GetValueOrDefault(recipe) + 1;
        if (RecipeGivenUp(recipe) is not { } instead) return string.Empty;
        _recipeHints[recipe] = MaxRecipeHints;
        CommonUtils.LogDiagnostic("recipe-given-up", $"recipe={recipe} failures={_recipeFailures[recipe]}");
        return ". " + instead;
    }

    /// <summary>What to do in place of a recipe that keeps failing in this run, or null while it may be used.</summary>
    internal string? RecipeGivenUp(string recipe) =>
        ActionRecipes.ByHand(recipe, _recipeFailures.GetValueOrDefault(recipe.Trim().ToLowerInvariant()));

    /// <summary>A recipe the model has used needs no more pointing out.</summary>
    internal void NoteRecipeUsed(string recipe) => _recipeHints[recipe] = MaxRecipeHints;

    private string RecipeHint(string executable, bool isPage)
    {
        if (ActionRecipes.Hint(executable, isPage) is not var (recipe, text)) return string.Empty;
        var given = _recipeHints.GetValueOrDefault(recipe);
        if (given >= MaxRecipeHints) return string.Empty;
        _recipeHints[recipe] = given + 1;
        return text;
    }

    /// <summary>Output Vantage itself produced, as opposed to what the model wrote down.</summary>
    internal IReadOnlyList<string> ToolOutput => _toolOutput;

    private readonly List<string> _toolOutput = new();
    private static readonly TimeSpan ReadTextBudget = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan OcrReadBudget = TimeSpan.FromSeconds(3);

    private async Task<ActionResult> DoReadTextAsync(AgentAction action)
    {
        var searches = action.GetStringList("find");
        if (searches.Count == 0 && action.GetString("find") is { Length: > 0 } single) searches = new List<string> { single };
        _lastReadText = "";
        var result = await ReadFrontWindowAsync(action, searches);
        var (excerpts, resumed) = (LastReadExcerpts, _lastReadResumed);
        bool Has(string word) => resumed.Contains(word.Trim().ToLowerInvariant()) || excerpts.Any(excerpt => excerpt.Contains(word.Trim(), StringComparison.OrdinalIgnoreCase));
        var isBrowser = ForegroundWindowProbe.Read().IsBrowser;
        var loaded = LaunchIsUp || !action.GetBool("just_opened", false);
        // What the page is about, with its dates, mostly stands in its first sentence, in other words.
        var missing = isBrowser && loaded ? searches.Where(word => word.Trim().Length > 0 && !Has(word)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : new List<string>();
        var opening = missing.Count > 0 ? PageOpening.Of(_lastReadText, FactLedger.PageLabel(LastReadTitle)) : null;
        if (opening is not null)
        {
            LastReadExcerpts = excerpts.Contains(opening) ? excerpts : excerpts.Append(opening).ToList();
            result = result with { Description = $"{result.Description} {NotOnIt(missing)}" };
        }
        _reads.Add(new TextRead(LastReadTitle, _lastReadText, isBrowser, LastReadExcerpts, LastReadUnavailable, result.Outcome == ActionOutcome.Success,
            loaded, searches, word => Has(word) || PageOpening.Answers(word, opening))
        {
            Url = action.GetString("page_url"),
            Instead = opening is null ? Array.Empty<string>() : missing,
        });
        return result;
    }

    private static string NotOnIt(IReadOnlyList<string> words) =>
        $"{string.Join(", ", words.Select(word => $"\"{word.Trim()}\""))} {(words.Count == 1 ? "is" : "are")} not on this page, so its opening sentence is in TEXT_READ: it may say the same in other words, such as a birth date in brackets after the name.";

    private async Task<ActionResult> ReadFrontWindowAsync(AgentAction action, List<string> searches)
    {
        var window = Vantage.Common.NativeInterop.GetForegroundWindow();
        LastReadTitle = ForegroundWindowProbe.Read().Title;
        var readName = FactLedger.PageLabel(LastReadTitle);

        // Only the front window can be read. Naming another used to be ignored, so
        // the text came from whatever was in front while the model took it for the
        // window it had named.
        var wanted = action.GetString("window_title") ?? action.GetString("target_title");
        if (!string.IsNullOrWhiteSpace(wanted) && !readName.Contains(wanted.Trim(), StringComparison.OrdinalIgnoreCase)
            && !LastReadTitle.Contains(wanted.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            LastReadExcerpts = Array.Empty<string>();
            LastReadUnavailable = false;
            return new ActionResult(ActionOutcome.Failed,
                $"read_text reads only the window in front, which is \"{readName}\", not \"{wanted}\". Bring that window or tab forward first.");
        }

        var page = $"{window}|{LastReadTitle}";
        if (page != _readProgressPage)
        {
            _readProgressPage = page;
            _readProgress.Clear();
        }
        _lastReadResumed = searches.Select(search => search.Trim().ToLowerInvariant()).Where(_readProgress.ContainsKey).ToHashSet();
        var resumed = _lastReadResumed.Count > 0;

        // Keys and tokens on screen are hidden before the model sees them.
        var text = SecretText.Redact(await PageTextReader.ReadAsync(window, ReadTextBudget));
        if (action.GetBool("just_opened", false))
        {
            var lengthBefore = 0;
            for (var look = 0; look < MaxFreshLooks && PageTextReader.ReadAgain(text, lengthBefore, searches); look++)
            {
                lengthBefore = text.Length;
                await Task.Delay(FreshLookGapMs);
                var later = SecretText.Redact(await PageTextReader.ReadAsync(window, ReadTextBudget));
                if (later.Length > text.Length) text = later;
            }
        }
        _lastReadText = text;
        LastReadUnavailable = text.Trim().Length < PageTextReader.MinUsableLength;
        LastReadExcerpts = PageTextReader.ExtractExcerpts(text, searches, _readProgress, out var moreMatches);

        // A window that exposes no text, or too little to hold the match, may
        // still show it: read its pixels with the OCR built into Windows.
        var byOcr = false;
        if (LastReadExcerpts.Count == 0 && (LastReadUnavailable || TextOnlyPolicy.NeedsOcr(text)))
        {
            var ocrText = SecretText.Redact(await ScreenOcr.ReadWindowAsync(window, OcrReadBudget));
            if (ocrText.Trim().Length >= PageTextReader.MinUsableLength)
            {
                LastReadUnavailable = false;
                LastReadExcerpts = PageTextReader.ExtractExcerpts(ocrText, searches, _readProgress, out moreMatches);
                byOcr = LastReadExcerpts.Count > 0;
            }
        }
        if (LastReadUnavailable && LastReadExcerpts.Count == 0)
        {
            return new ActionResult(ActionOutcome.Success,
                "this window exposes no readable text, and OCR found none in it either. A value here can only come from the screenshot: pass `unconfirmed: true` when typing it, and the run will be reported as needing review.");
        }
        if (LastReadExcerpts.Count > 0)
        {
            return new ActionResult(ActionOutcome.Success,
                $"read_text found {LastReadExcerpts.Count} passage(s) in \"{readName}\"" +
                (byOcr ? " by OCR from the window's pixels, so check that each character makes sense" : "") +
                "; they are in TEXT_READ" +
                (moreMatches ? ". There are more matches: send the same read_text again for the next ones, or search a more specific word." : ". There are no more on it") +
                (LastReadUnavailable ? ". The window exposes nothing else, so any other value can only come from the screenshot: pass `unconfirmed: true` when typing one, and the run will be reported as needing review." : ""));
        }
        return new ActionResult(ActionOutcome.Success, resumed
            ? $"there are no further matches in \"{readName}\": every match has been returned and is in TEXT_READ. Search a different word."
            : $"the text of \"{readName}\" was read but contains no match. If that is the wrong window, bring the right one forward. Otherwise try a shorter or different search word.");
    }

    private const int MaxFreshLooks = 4;
    private const int FreshLookGapMs = 400;
    private string _readProgressPage = "";
    private readonly Dictionary<string, HashSet<string>> _readProgress = new();

    private ActionResult HandleSaveToKnowledge(AgentAction action)
    {
        var facts = action.GetStringList("text");
        // Deliberately not AddNote: this is the model's word, not something read.
        foreach (var fact in facts) Notes.Add(Truncate(fact, 4_000));
        return new ActionResult(ActionOutcome.Success, $"saved {facts.Count} fact(s) to knowledge bank");
    }

    private ActionResult HandleGetClipboard()
    {
        var text = WindowsAutomationService.GetClipboardText() ?? "<empty>";
        AddNote($"clipboard_at_{DateTimeOffset.UtcNow.Ticks}: {text}");
        return new ActionResult(ActionOutcome.Success,
            $"clipboard text ({text.Length} chars)");
    }

    private static async Task<ActionResult> HandleSetClipboardAsync(AgentAction action, CancellationToken ct)
    {
        var text = action.GetString("text") ?? string.Empty;
        var ok = await Task.Run(() => WindowsAutomationService.SetClipboardText(text), ct);
        return new ActionResult(ok ? ActionOutcome.Success : ActionOutcome.Failed,
            ok ? $"clipboard set ({text.Length} chars)" : "clipboard set failed");
    }

    // ─── Action implementations ─────────────────────────────────

    private static AgentAction WithClickOption(AgentAction action, string field, System.Text.Json.Nodes.JsonNode value)
    {
        var fields = System.Text.Json.Nodes.JsonNode.Parse(action.Raw.GetRawText())!.AsObject();
        fields["action"] = "click";
        fields[field] = value;
        return new AgentAction { Action = "click", Raw = JsonSerializer.SerializeToElement(fields) };
    }

    public void SetTaskGoal(string goal) => _taskGoal = goal;

    private string _taskGoal = string.Empty;
    private readonly BrowserTabTracker _tabs = new();
    private bool _addressBarFocused;

    private bool ClaimNewTab()
    {
        if (!_tabs.ShouldOpenNewTab(ForegroundWindowProbe.Read(), _taskGoal)) return false;
        _tabs.OnNewTabOpened();
        CommonUtils.LogDiagnostic("browser-new-tab", "opening a new tab so the open one is not replaced");
        return true;
    }

    private string? ControlNameFor(AgentAction action) =>
        action.GetInt("control") is { } number && number >= 0 && number < _controls.Count
            ? _controls[number].Name
            : null;

    private bool TargetsAddressBar(AgentAction action) =>
        BrowserPolicy.IsAddressBar(action.GetString("description")) || BrowserPolicy.IsAddressBar(ControlNameFor(action));

    private async Task<ActionResult> DoClickAsync(AgentAction action, CancellationToken ct)
    {
        _addressBarFocused = TargetsAddressBar(action);
        if (TryResolveControlNumber(action, out var controlPoint) is { } resolved)
        {
            return resolved.Outcome != ActionOutcome.Success
                ? resolved
                : await DoClickDispatch(action, controlPoint.X, controlPoint.Y, ct, description: $"control \"{resolved.Description}\"");
        }

        var pt = action.GetPoint();
        if (pt is not null)
        {
            if (!IsPointOnCapturedDisplay(pt.Value.X, pt.Value.Y))
                return PointOutsideCapture("click", pt.Value.X, pt.Value.Y);
            var desc = action.GetString("description") ?? $"({pt.Value.X}, {pt.Value.Y})";
            return await DoClickDispatch(action, pt.Value.X, pt.Value.Y, ct, description: desc);
        }

        var description = action.GetString("description");
        if (string.IsNullOrWhiteSpace(description))
            return new ActionResult(ActionOutcome.Failed, "click requires `description` or `x`/`y` coordinates");

        // FAST PATH: if the description is a substring of a currently visible
        // window's title (case-insensitive), click that window's center
        // directly. Skips the grounding LLM entirely — useful because the
        // available model (StepFun / Kimi-K2.6 / etc.) is bad at pixel
        // grounding, while Vantage already knows the actual window rect
        // from EnumWindows + GetWindowRect. Saves ~5-15 s and a halluci-
        // nated coord on every "click on the X window" task.
        // A named control beats the window-title shortcut: "Settings" as a
        // sidebar entry must not turn into a click on the Settings window's middle.
        var namedControl = ControlsUsable && UiControlGrounding.Match(description, _controls) is not null;
        var fast = namedControl ? null : TryClickOnKnownWindow(description);
        if (fast is { } hit)
        {
            return await DoClickDispatch(action, hit.x, hit.y,
                ct,
                description: $"window-center '{hit.title}' matched \"{description}\"");
        }

        // SLOW PATH: grounding LLM maps the description to a screenshot
        // coord. Subject to model mistakes and the (now-fixed) coord-space
        // scale — only used when no visible window title matches.
        var coords = await GroundAsync(description, ct);
        if (coords is null)
            return new ActionResult(ActionOutcome.Failed, TextOnly
                ? $"no control in FOREGROUND_CONTROLS is named like '{description}', and without a screenshot nothing else can be clicked by description. Click a control by its number, or use the keyboard."
                : $"could not locate '{description}' on screen");
        return await DoClickDispatch(action, coords.Value.x, coords.Value.y,
            ct,
            description: $"\"{description}\"");
    }

    /// <summary>
    /// Shared click dispatcher used by BOTH the window-known fast-path
    /// and the slow-path grounding path. `originHint` is the description
    /// shown back to the model in success / failure messages, so the
    /// model can tell which path ran and why.
    /// </summary>
    private static async Task<ActionResult> DoClickDispatch(
        AgentAction action,
        int x,
        int y,
        CancellationToken ct,
        string description)
    {
        var numClicks = Math.Clamp(action.GetInt("num_clicks") ?? 1, 1, 3);
        var button = (action.GetString("button") ?? "left").ToLowerInvariant();
        if (button is not ("left" or "right" or "middle"))
            return new ActionResult(ActionOutcome.Failed, $"unsupported mouse button '{button}'");
        var holdKeys  = action.GetStringList("hold_keys");
        var holdVirtualKeys = holdKeys.Select(MapVirtualKey).ToList();
        var pressedVirtualKeys = new List<Windows.System.VirtualKey>();
        var failures = new List<string>();
        try
        {
            foreach (var key in holdVirtualKeys)
            {
                WindowsAutomationService.KeyDown(key);
                pressedVirtualKeys.Add(key);
            }

            for (var i = 0; i < numClicks; i++)
            {
                try
                {
                    if (button == "right")
                        WindowsAutomationService.RightClick(x, y);
                    else if (button == "middle")
                        WindowsAutomationService.MiddleClick(x, y);
                    else
                        WindowsAutomationService.LeftClick(x, y);
                }
                catch (Exception ex) when (ex is not UserTookOverException)
                {
                    // SetCursorPos / SendInput can fail under MSIX sandbox,
                    // locked RDP cursor, off-screen during multi-monitor
                    // hand-off, etc. Treat as a failed click and let the
                    // agent loop recover — never bubble out.
                    failures.Add($"click #{i + 1}: {ex.Message}");
                }
                if (i < numClicks - 1) await Task.Delay(25, ct);
            }
        }
        finally
        {
            foreach (var key in pressedVirtualKeys.AsEnumerable().Reverse())
                WindowsAutomationService.KeyUp(key);
        }

        if (failures.Count > 0)
        {
            return new ActionResult(ActionOutcome.Failed,
                $"{numClicks - failures.Count}/{numClicks} {button}-clicks landed at ({x}, {y}) via {description}; " +
                string.Join("; ", failures));
        }
        return new ActionResult(ActionOutcome.Success,
            $"{numClicks}x {button}-click at ({x}, {y}) — {description}");
    }

    /// <summary>
    /// Look for a currently-visible window whose title contains
    /// <paramref name="needle"/> (case-insensitive substring). When
    /// found, return its logical-pixel center. Used by DoClickAsync
    /// to skip the grounding LLM for known desktop targets.
    /// </summary>
    private static (int x, int y, string title)? TryClickOnKnownWindow(string needle)
    {
        if (string.IsNullOrWhiteSpace(needle)) return null;
        if (needle.Length < 3) return null; // too short — avoid fake matches on "OK" etc.
        try
        {
            foreach (var w in WindowsAppManager.ListVisibleWindows())
            {
                if (string.IsNullOrEmpty(w.Title)) continue;
                if (!w.Title.Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;
                if (!WindowsAppManager.TryGetWindowCenterLogical(w.Handle, out var cx, out var cy)) continue;
                return (cx, cy, w.Title);
            }
        }
        catch { /* never let enumeration errors break the click path */ }
        return null;
    }

    private async Task<ActionResult> DoTypeAsync(AgentAction action, CancellationToken ct)
    {
        var text = action.GetString("text") ?? "";
        var description = action.GetString("description");
        var overwrite = action.GetBool("overwrite", false);
        var enter = action.GetBool("enter", false);

        // Ctrl+T leaves the cursor in the new tab's address bar, so the target
        // no longer needs finding.
        if (await SaveIfPathInDialogAsync(action, ct) is { } savedInDialog) return savedInDialog;

        var intoAddressBar = text.Length > 0 && (TargetsAddressBar(action)
            || (_addressBarFocused && action.GetInt("control") is null && action.GetPoint() is null && string.IsNullOrWhiteSpace(description)));
        var inOwnTab = intoAddressBar && ClaimNewTab();
        _addressBarFocused = false;
        if (inOwnTab)
        {
            WindowsAppManager.PressKey(ShellDialect.MainKey + "+t");
            await Task.Delay(NewTabFocusDelayMs, ct);
        }
        if (intoAddressBar) _tabs.OnAddressUsed();
        // A control, a point or a description is clicked first, which brings its window forward.
        if (text.Length > 0 && action.GetInt("control") is null && action.GetPoint() is null && string.IsNullOrWhiteSpace(description)
            && string.IsNullOrWhiteSpace(action.GetString("target_title")) && await NothingInFrontAsync(text, ct) is { } nowhere) return nowhere;

        if (!inOwnTab && TryResolveControlNumber(action, out var controlPoint) is { } resolved)
        {
            if (resolved.Outcome != ActionOutcome.Success) return resolved;

            // A listed field is filled through UI Automation, which cannot land
            // in the wrong box. Keystrokes are the fallback for fields that do
            // not take a value that way.
            var field = _controls[action.GetInt("control")!.Value];
            // Replacing is the default: a rename box holding "New folder" became
            // "New folderarchive" when the text was added after it instead.
            if (text.Length > 0
                && UiControlGrounding.SetFieldValue(_controlsWindow, field, text, replace: !action.GetBool("append", false)) is { } nowHolds)
            {
                if (enter)
                {
                    await Task.Delay(FieldEnterDelayMs, ct);
                    WindowsAutomationService.SendKey(Windows.System.VirtualKey.Enter);
                }
                return new ActionResult(ActionOutcome.Success,
                    $"set {field.Role} \"{Truncate(field.Name, 40)}\" so it now holds \"{Truncate(SecretText.Redact(nowHolds), 80)}\"" +
                    (enter ? ", then pressed Enter" : ""));
            }

            if (text.Length > 0 && UiControlGrounding.TypingRefusal(field, action.GetInt("control")!.Value, _controls) is { } refusal)
                return new ActionResult(ActionOutcome.Failed, refusal);
            // Before the click: it once opened a box in a window that the typing was then refused for.
            if (CheckForegroundTarget(action, "type") is { } wrongWindow) return wrongWindow;
            if (!ControlsUsable)
                return new ActionResult(ActionOutcome.Failed, $"nothing was typed: \"{action.GetString("target_title")}\" is in front now, and control {action.GetInt("control")} belongs to the window that was. Use the newest FOREGROUND_CONTROLS.");

            WindowsAutomationService.LeftClick(controlPoint.X, controlPoint.Y);
            await Task.Yield();
        }

        var pt = action.GetPoint();
        if (inOwnTab || action.GetInt("control") is not null)
        {
            // Focus is already in place, from Ctrl+T or the control number above.
        }
        else if (pt is not null)
        {
            if (IsPointOnCapturedDisplay(pt.Value.X, pt.Value.Y))
            {
                WindowsAutomationService.LeftClick(pt.Value.X, pt.Value.Y);
                await Task.Yield();
            }
        }
        else if (!string.IsNullOrWhiteSpace(description))
        {
            var coords = await GroundAsync(description, ct);
            if (coords is null)
                return new ActionResult(ActionOutcome.Failed, $"could not locate input field '{description}'");
            WindowsAutomationService.LeftClick(coords.Value.x, coords.Value.y);
            await Task.Yield();
        }

        if (CheckForegroundTarget(action, "type") is { } targetFailure)
            return targetFailure;

        if (overwrite)
        {
            await ClearFocusedFieldAsync();
        }

        var typed = text.Length > 0
            ? await WindowsAutomationService.TypeAsync(text, ct)
            : 0;

        if (enter) WindowsAutomationService.SendKey(Windows.System.VirtualKey.Enter);
        else if (overwrite && typed > 0 && await SaveCorrectionAsync(typed, ct) is { } corrected) return corrected;

        return new ActionResult(ActionOutcome.Success, $"typed {typed} character(s)");
    }

    private static async Task ClearFocusedFieldAsync()
    {
        var held = MapVirtualKey(ShellDialect.MainKey);
        WindowsAutomationService.KeyDown(held);
        try
        {
            WindowsAutomationService.SendKey(Windows.System.VirtualKey.A);
        }
        finally
        {
            WindowsAutomationService.KeyUp(held);
        }
        WindowsAutomationService.SendKey(Windows.System.VirtualKey.Back);
        await Task.Yield();
    }

    private const int NewTabFocusDelayMs = 200;
    private const int FieldEnterDelayMs = 80;

    /// <summary>
    /// Keeps track of tab use from keyboard shortcuts. Returns true when the
    /// address-bar shortcut should open a new tab instead, which also puts the
    /// cursor in an address bar, just one that replaces nothing.
    /// </summary>
    private bool ShortcutShouldOpenNewTab(string chord)
    {
        if (BrowserPolicy.IsNewTabShortcut(chord))
        {
            _tabs.OnNewTabOpened();
            _addressBarFocused = true;
            return false;
        }
        if (!BrowserPolicy.IsAddressBarShortcut(chord)) return false;
        _addressBarFocused = true;
        return ClaimNewTab();
    }

    private ActionResult DoKey(AgentAction action)
    {
        var keys = action.GetStringList("keys");
        if (keys.Count == 0) return new ActionResult(ActionOutcome.Failed, "key requires non-empty `keys` list");
        if (ShortcutShouldOpenNewTab(string.Join("+", keys))) keys = new List<string> { ShellDialect.MainKey, "t" };

        // Parse: modifiers first, leaf last
        var modifiers = new List<Windows.System.VirtualKey>();
        foreach (var k in keys.Take(keys.Count - 1))
            modifiers.Add(MapVirtualKey(k));

        var leaf = MapVirtualKey(keys[^1]);

        var pressedModifiers = new List<Windows.System.VirtualKey>();
        try
        {
            foreach (var modifier in modifiers)
            {
                WindowsAutomationService.KeyDown(modifier);
                pressedModifiers.Add(modifier);
            }
            WindowsAutomationService.SendKey(leaf);
        }
        finally
        {
            foreach (var modifier in pressedModifiers.AsEnumerable().Reverse())
                WindowsAutomationService.KeyUp(modifier);
        }

        return new ActionResult(ActionOutcome.Success, $"pressed {string.Join("+", keys)}");
    }

    private async Task<ActionResult> DoScrollAsync(AgentAction action, CancellationToken ct)
    {
        var description = action.GetString("description");
        var clicks = action.GetInt("clicks") ?? 0;
        if (clicks == 0) return new ActionResult(ActionOutcome.Failed, "scroll requires non-zero `clicks`");

        (int x, int y)? coords;
        if (TryResolveControlNumber(action, out var controlPoint) is { } resolved)
        {
            if (resolved.Outcome != ActionOutcome.Success) return resolved;
            coords = (controlPoint.X, controlPoint.Y);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(description) && !TextOnly) return new ActionResult(ActionOutcome.Failed, "scroll requires `description` or `control`");
            coords = string.IsNullOrWhiteSpace(description) ? null : await GroundAsync(description, ct);
            // Without a screenshot a place cannot be found from its description, but
            // "the page" is nearly always the window in front, and its middle will do.
            if (coords is null && TextOnly)
            {
                HoldingShift(() => WindowsAutomationService.ScrollFrontWindow(Math.Clamp(clicks, -20, 20) * 120));
                return new ActionResult(ActionOutcome.Success, $"scrolled the window in front by {clicks}. WINDOW_TEXT shows the part now on screen");
            }
        }
        if (coords is null) return new ActionResult(ActionOutcome.Failed, $"could not locate '{description}' for scroll");

        var wheelDelta = Math.Clamp(clicks, -20, 20) * 120;
        HoldingShift(() => WindowsAutomationService.Scroll(wheelDelta, coords.Value.x, coords.Value.y));
        return new ActionResult(ActionOutcome.Success, $"scrolled {clicks} at ({coords.Value.x}, {coords.Value.y})");

        // Shift turns the wheel sideways.
        void HoldingShift(Action scroll)
        {
            var shift = action.GetBool("shift", false);
            if (shift) WindowsAutomationService.KeyDown(Windows.System.VirtualKey.Shift);
            try
            {
                scroll();
            }
            finally
            {
                if (shift) WindowsAutomationService.KeyUp(Windows.System.VirtualKey.Shift);
            }
        }
    }

    private async Task<ActionResult> DoDragAsync(AgentAction action, CancellationToken ct)
    {
        var startDesc = action.GetString("start_description");
        var endDesc   = action.GetString("end_description");
        if (string.IsNullOrWhiteSpace(startDesc) || string.IsNullOrWhiteSpace(endDesc))
            return new ActionResult(ActionOutcome.Failed, "drag requires `start_description` and `end_description`");

        var start = await GroundAsync(startDesc, ct);
        var end   = await GroundAsync(endDesc, ct);
        if (start is null || end is null) return new ActionResult(ActionOutcome.Failed, "drag start or end could not be located");

        var holdKeys = action.GetStringList("hold_keys");
        var holdVirtualKeys = holdKeys.Select(MapVirtualKey).ToList();
        var pressedVirtualKeys = new List<Windows.System.VirtualKey>();
        try
        {
            foreach (var key in holdVirtualKeys)
            {
                WindowsAutomationService.KeyDown(key);
                pressedVirtualKeys.Add(key);
            }
            await WindowsAutomationService.DragAsync(
                start.Value.x,
                start.Value.y,
                end.Value.x,
                end.Value.y,
                WindowsAutomationService.MouseButton.Left,
                ct);
        }
        finally
        {
            foreach (var key in pressedVirtualKeys.AsEnumerable().Reverse())
                WindowsAutomationService.KeyUp(key);
        }
        return new ActionResult(ActionOutcome.Success,
            $"dragged from ({start.Value.x},{start.Value.y}) to ({end.Value.x},{end.Value.y})");
    }

    private static async Task<ActionResult> DoWaitAsync(AgentAction action, CancellationToken ct)
    {
        var seconds = action.GetInt("seconds") ?? 1;
        if (seconds < 0 || seconds > 30) seconds = Math.Clamp(seconds, 0, 30);
        if (action.GetBool("exact", false))
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
            return new ActionResult(ActionOutcome.Success, $"waited {seconds}s");
        }

        // A wait exists to let the screen finish changing, so it ends as soon
        // as the screen has been still for a moment instead of always running
        // the full, usually over-cautious, duration.
        var watch = Stopwatch.StartNew();
        var total = TimeSpan.FromSeconds(seconds);
        var previous = await Task.Run(ScreenSampler.Capture, ct);
        var lastMotion = watch.Elapsed;
        while (watch.Elapsed < total)
        {
            await Task.Delay(100, ct);
            if (previous is null) continue;
            var frame = await Task.Run(ScreenSampler.Capture, ct);
            if (frame is null) continue;
            if (ScreenSampler.Compare(previous, frame, null, null, ForegroundWindowProbe.ReadRegion()).IsMotion) lastMotion = watch.Elapsed;
            previous = frame;
            if (watch.Elapsed - lastMotion >= SmartWaitQuiet)
                return new ActionResult(ActionOutcome.Success, $"screen settled after {watch.Elapsed.TotalSeconds:F1}s of a {seconds}s wait");
        }
        return new ActionResult(ActionOutcome.Success, $"waited {seconds}s");
    }

    private static readonly TimeSpan SmartWaitQuiet = TimeSpan.FromMilliseconds(1000);

    private async Task<ActionResult> DoHighlightSpanAsync(AgentAction action, CancellationToken ct)
    {
        var startPhrase = action.GetString("start_phrase");
        var endPhrase = action.GetString("end_phrase");
        if (string.IsNullOrWhiteSpace(startPhrase) || string.IsNullOrWhiteSpace(endPhrase))
            return new ActionResult(ActionOutcome.Failed, "highlight_text_span requires both phrases");

        var startCoords = await GroundAsync($"the start of the text: {startPhrase}", ct, useControls: false);
        var endCoords = await GroundAsync($"the end of the text: {endPhrase}", ct, useControls: false);
        if (startCoords is null || endCoords is null) return new ActionResult(ActionOutcome.Failed, "phrase endpoints not found");

        var button = (action.GetString("button") ?? "left").ToLowerInvariant();
        if (button is not ("left" or "right" or "middle"))
            return new ActionResult(ActionOutcome.Failed, $"unsupported mouse button '{button}'");
        var mouseButton = button switch
        {
            "right" => WindowsAutomationService.MouseButton.Right,
            "middle" => WindowsAutomationService.MouseButton.Middle,
            _ => WindowsAutomationService.MouseButton.Left,
        };
        await WindowsAutomationService.DragAsync(
            startCoords.Value.x,
            startCoords.Value.y,
            endCoords.Value.x,
            endCoords.Value.y,
            mouseButton,
            ct);
        return new ActionResult(ActionOutcome.Success, $"highlighted span");
    }

    // ─── Grounding ──────────────────────────────────────────────

    // Track the last description we tried to ground. If the next ground
    // call also fails on the same description, the next ActionSanitizer /
    // worker pass should pivot — typically by issuing a forced `screenshot`
    // so the model can re-locate the target instead of burning more
    // grounding LLM calls on a hallucinated target. Reset on success.
    private string _lastGroundDescription = "";
    private int _consecutiveGroundFailures;

    public string LastGroundDescription => _lastGroundDescription;
    public int ConsecutiveGroundFailures => _consecutiveGroundFailures;

    /// <summary>Worker calls this after surfacing a GROUNDING_LOOP nudge to
    /// the model so the next turn doesn't re-trigger on the same history.
    /// Doesn't lose the last description — it stays available for logging.</summary>
    public void ResetGroundFailureTracking() => _consecutiveGroundFailures = 0;

    private async Task<(int x, int y)?> GroundAsync(string description, CancellationToken ct, bool useControls = true)
    {
        var groundSw = Stopwatch.StartNew();
        try
        {
            // A named control in the accessibility tree is exact and free;
            // only fall back to the vision model when no control fits.
            if (useControls && ControlsUsable
                && UiControlGrounding.Match(description, _controls) is { } control)
            {
                var (cx, cy) = ControlCenterLogical(control);
                _accessibilityHits++;
                _lastGroundDescription = description;
                _consecutiveGroundFailures = 0;
                CommonUtils.LogDiagnostic("grounding-accessibility-hit",
                    $"target=\"{description}\" control=\"{control.Name}\" role={control.Role} at=({cx},{cy})");
                return (cx, cy);
            }

            // There is no screenshot to look for it in.
            if (TextOnly)
            {
                BumpGroundFailure(description);
                return null;
            }

            var convention = await GetCoordinateConventionAsync(ct);
            if (await AskVisionAsync(description, ct) is not { } answer)
            {
                BumpGroundFailure(description);
                return null;
            }

            // Map the answer to the image, then scale image coords → monitor-
            // logical coords. If the image was 1152x720 but the logical screen
            // is 1536x960, every coord maps to logical = img * 1.33. We also
            // pull coords that landed outside the image back into monitor
            // bounds; many LLMs return raw numbers without clamping them.
            var (imgX, imgY) = CoordinateCalibration.ToImage(convention, answer.X, answer.Y, _screenshotWidth, _screenshotHeight);
            int x, y;
            if (_screenshotWidth > 0 && _screenshotHeight > 0
                && (_screenshotWidth != _monitor.LogicalWidth
                    || _screenshotHeight != _monitor.LogicalHeight))
            {
                x = (int)Math.Round(imgX * _monitor.LogicalWidth  / _screenshotWidth);
                y = (int)Math.Round(imgY * _monitor.LogicalHeight / _screenshotHeight);
            }
            else
            {
                x = (int)Math.Round(imgX);
                y = (int)Math.Round(imgY);
            }
            // Clamp to monitor bounds — final safety net so a wild LLM
            // response can't move the cursor off-screen.
            x = Math.Clamp(x, 0, _monitor.LogicalWidth  - 1);
            y = Math.Clamp(y, 0, _monitor.LogicalHeight - 1);

            // An estimate that falls on a known control clicks that control's
            // centre, so being a few pixels off near an edge no longer misses.
            if (useControls && ControlsUsable)
            {
                var scale = _monitor.LogicalToPhysicalScale;
                if (UiControlGrounding.ControlAt((int)(x * scale), (int)(y * scale), _controls) is { } under
                    && (long)under.Width * under.Height < (long)_monitor.PhysicalWidth * _monitor.PhysicalHeight / 5)
                {
                    (x, y) = ControlCenterLogical(under);
                }
            }
            CommonUtils.LogDiagnostic("grounding-vision",
                $"target=\"{description}\" answer=({answer.X},{answer.Y}) convention={convention} image={_screenshotWidth}x{_screenshotHeight} at=({x},{y})");

            // Grounding succeeded — reset the failure counter so a later
            // well-formed description still works.
            _lastGroundDescription = description;
            _consecutiveGroundFailures = 0;
            return (x, y);
        }
        catch
        {
            BumpGroundFailure(description);
            return null;
        }
        finally
        {
            groundSw.Stop();
            _groundingMs += groundSw.ElapsedMilliseconds;
        }
    }

    /// <summary>One vision call: returns the raw numbers the model answered with.</summary>
    private async Task<(int X, int Y)?> AskVisionAsync(string description, CancellationToken ct)
    {
        _groundingAgent.Reset();
        // Tell the LLM exactly what space its coords should be in. Without this
        // the LLM picks one (often the image's pixel dimensions, which differ
        // from the monitor's logical-pixel frame at non-100% DPI).
        var prompt =
            $"The image is {_screenshotWidth}x{_screenshotHeight} pixels.\n" +
            $"Query: {description}\n" +
            $"Output only the (x y) coordinate in this { _screenshotWidth}x{_screenshotHeight } pixel space.\n" +
            $"Reply with exactly two positive integers separated by a single space, or the single word NotFound.\n";
        _groundingAgent.AddImageMessage(prompt, new[] { Convert.ToBase64String(_screenshotJpeg!) }, role: "user");
        var resp = await CommonUtils.CallLlmSafeAsync(_groundingAgent, temperature: 0.0, maxNewTokens: 256, ct: ct);
        if (string.IsNullOrEmpty(resp)) return null;

        // Case-insensitive NotFound — sometimes the model emits "not_found",
        // "Not found", "NO LOCATION". Anything in that family is rejected.
        var stripped = resp.Trim();
        if (stripped.Equals("NotFound", StringComparison.OrdinalIgnoreCase)
            || stripped.Contains("not_found", StringComparison.OrdinalIgnoreCase)
            || stripped.Contains("not found",  StringComparison.OrdinalIgnoreCase)
            || stripped.Contains("no location", StringComparison.OrdinalIgnoreCase))
            return null;

        return ParseVisionPoint(resp);
    }

    /// <summary>
    /// The first two numbers in a grounding reply. Read as bare digit runs, an
    /// answer of "512.5 300" was taken as (512, 5), far from the target.
    /// </summary>
    internal static (int X, int Y)? ParseVisionPoint(string reply)
    {
        var nums = Regex.Matches(reply, @"\d+(?:\.\d+)?");
        if (nums.Count < 2) return null;
        static int Whole(string number) =>
            (int)Math.Min(Math.Round(double.Parse(number, System.Globalization.CultureInfo.InvariantCulture), MidpointRounding.AwayFromZero), int.MaxValue);
        return (Whole(nums[0].Value), Whole(nums[1].Value));
    }

    /// <summary>
    /// Learns once per model whether it answers in image pixels or on a 0-1000
    /// grid, by asking for a control whose true position is known. This costs
    /// one extra call, only for a model that actually needs vision grounding.
    /// </summary>
    private async Task<CoordinateConvention> GetCoordinateConventionAsync(CancellationToken ct)
    {
        var key = $"{_groundingEngine.BaseUrl}|{_groundingEngine.Model}";
        if (s_conventions.TryGetValue(key, out var known)) return known;
        if (!ControlsUsable || _screenshotWidth <= 0 || _screenshotHeight <= 0) return CoordinateConvention.ImagePixels;

        // Far from the top-left corner the two readings land furthest apart,
        // and a unique name leaves the model nothing to confuse it with.
        var reference = _controls
            .Where(c => c.Enabled && !c.Offscreen && c.Name.Length is >= 4 and <= 40)
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .Select(group => group.First())
            .OrderByDescending(c => c.CenterX + c.CenterY)
            .FirstOrDefault();
        if (reference is null) return CoordinateConvention.ImagePixels;

        (int X, int Y)? answer;
        try
        {
            answer = await AskVisionAsync($"the \"{reference.Name}\" {reference.Role}", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return CoordinateConvention.ImagePixels;
        }
        if (answer is null) return CoordinateConvention.ImagePixels;

        var (logicalX, logicalY) = ControlCenterLogical(reference);
        var expectedX = logicalX * (double)_screenshotWidth / _monitor.LogicalWidth;
        var expectedY = logicalY * (double)_screenshotHeight / _monitor.LogicalHeight;
        var convention = CoordinateCalibration.Choose(answer.Value.X, answer.Value.Y, expectedX, expectedY, _screenshotWidth, _screenshotHeight);
        s_conventions[key] = convention;
        CommonUtils.LogDiagnostic("grounding-calibrated",
            $"model={_groundingEngine.Model} reference=\"{reference.Name}\" answer=({answer.Value.X},{answer.Value.Y}) expected=({expectedX:F0},{expectedY:F0}) convention={convention}");
        return convention;
    }

    /// <summary>
    /// Reads the IHDR chunk of a PNG byte array to extract width and
    /// height without invoking an image codec. Tiny fixed-cost parse:
    /// PNG signature (8 bytes) + chunk-length (4) + "IHDR" (4) + width
    /// (4 big-endian) + height (4 big-endian). Returns (0, 0) on any
    /// malformed input — callers must treat that as "unknown".
    /// </summary>
    /// <summary>
    /// Reads width and height from PNG or JPEG byte array header without decoding pixel data.
    /// Fast in-memory parse taking less than a microsecond.
    /// </summary>
    internal static (int Width, int Height) ReadImageDimensions(byte[] bytes)
    {
        if (bytes is null || bytes.Length < 24) return (0, 0);

        // PNG: 89 50 4E 47
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return ReadPngDimensions(bytes);

        // JPEG: FF D8
        if (bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            int i = 2;
            while (i < bytes.Length - 8)
            {
                if (bytes[i] != 0xFF) { i++; continue; }
                while (i < bytes.Length && bytes[i] == 0xFF) i++;
                if (i >= bytes.Length) break;
                byte marker = bytes[i++];
                if (marker == 0xD8 || marker == 0xD9 || (marker >= 0xD0 && marker <= 0xD7)) continue;
                if (i + 2 > bytes.Length) break;
                int len = (bytes[i] << 8) | bytes[i + 1];
                if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
                {
                    if (i + 7 <= bytes.Length)
                    {
                        int h = (bytes[i + 3] << 8) | bytes[i + 4];
                        int w = (bytes[i + 5] << 8) | bytes[i + 6];
                        if (w > 0 && h > 0 && w <= 16384 && h <= 16384)
                            return (w, h);
                    }
                    break;
                }
                if (len < 2) break;
                i += len;
            }
        }

        return ShellDialect.ImageSize(bytes);
    }

    internal static (int Width, int Height) ReadPngDimensions(byte[] png)
    {
        if (png is null || png.Length < 24) return (0, 0);
        // PNG signature: 89 50 4E 47 0D 0A 1A 0A
        if (png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47) return (0, 0);
        int w = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        int h = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        if (w <= 0 || h <= 0 || w > 16384 || h > 16384) return (0, 0);  // sanity
        return (w, h);
    }

    private void BumpGroundFailure(string description)
    {
        if (string.Equals(_lastGroundDescription, description, StringComparison.OrdinalIgnoreCase))
        {
            _consecutiveGroundFailures++;
        }
        else
        {
            _lastGroundDescription = description;
            _consecutiveGroundFailures = 1;
        }
    }

    // ─── App / window / process / shell action implementations ──────
    //
    // Dispatched from ExecuteAsync. Each one keeps the agent loop's
    // per-step budget tight — every call is synchronous and bounded by
    // an explicit timeout so a hung action can't stall the loop.

    /// <summary>Apps this run found not to be installed.</summary>
    internal MissingApps Missing { get; } = new();

    private static readonly TimeSpan PageLoadBudget = TimeSpan.FromSeconds(4);

    // The Calculator this run opened. One the user had open keeps their own sum.
    private IntPtr _calculator;

    // The pages of the batch that is running, loaded side by side.
    private PagesAhead? _pagesAhead;

    private async Task<ActionResult> DoLaunchAppAsync(AgentAction action, CancellationToken ct)
    {
        var executable = action.GetString("executable") ?? "";
        if (string.IsNullOrWhiteSpace(executable))
            return new ActionResult(ActionOutcome.Failed, "launch_app requires `executable` (path or file association)");

        LaunchIsUp = false;
        // A bare address goes to the browser the task names, if it names one.
        var asked = executable;
        var browser = WindowsAppManager.WebAddress(asked) is not null && WindowsAppManager.NamedBrowser(asked) is null
            ? BrowserPolicy.BrowserNamedIn(_taskGoal) : null;
        if (browser is not null && WindowsAppManager.BrowserWithAddress($"{browser} {asked.Trim()}") is not null) executable = $"{browser} {asked.Trim()}";
        if (_pagesAhead is { } ahead && ahead.Has(asked) && await ahead.ShowAsync(asked, browser, ct) is { } page)
        {
            LaunchIsUp = page.Readable;
            return new ActionResult(ActionOutcome.Success,
                $"opened {asked} — window \"{page.Window.Title}\"" + (page.Readable ? "." : ". Its text cannot be read yet, so it may still be loading."));
        }
        if (OpenAgain.InNotepad(asked, _savedByRun, _taskGoal) is { } inNotepad) executable = inNotepad;

        // Every launch opens one more Calculator, and the new one covers the one in use.
        var isCalculator = ActionRecipes.IsCalculatorApp(executable);
        if (isCalculator && WindowsAppManager.ListVisibleWindows().FirstOrDefault(open => open.Handle == _calculator && RequiredToolUse.IsCalculatorWindow(open.Title)) is { } inUse
            && WindowsAppManager.FocusWindow(inUse))
        {
            LaunchIsUp = true;
            return new ActionResult(ActionOutcome.Success, $"Calculator was open already, so its window \"{inUse.Title}\" was brought to the front." + RecipeHint(executable, isPage: false));
        }

        // The model often opens Notepad itself before it asks for a file, and that blank window was left behind.
        if (action.GetBool("blank_will_do", false)
            && WindowsAppManager.GetFrontmostApp() is { } ready && ready.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase)
            && await BlankDocumentAsync(BlankInFrontMs, ct) != IntPtr.Zero)
        {
            LaunchIsUp = true;
            return new ActionResult(ActionOutcome.Success, "a blank Notepad document was in front already, so it is used");
        }

        var titlesBefore = WindowsAppManager.ListVisibleWindows().GroupBy(open => open.Handle).ToDictionary(open => open.Key, open => open.First().Title);
        var sinceOpened = System.Diagnostics.Stopwatch.StartNew();
        var launch = await WindowsAppManager.LaunchAndFocusAppAsync(
            executable,
            timeoutMs: 8_000,
            ct: ct);
        if (!launch.Started && executable != asked)
        {
            CommonUtils.LogDiagnostic("launch-named-browser-miss", $"browser={browser}");
            executable = asked;
            launch = await WindowsAppManager.LaunchAndFocusAppAsync(executable, timeoutMs: 8_000, ct: ct);
        }
        if (!launch.Started)
        {
            var miss = await Task.Run(() => WindowsAppManager.WhyNotStarted(executable), ct);
            if (miss.Missing) Missing.Add(executable);
            CommonUtils.LogDiagnostic("launch-miss", $"target={executable} missing={miss.Missing} similar={string.Join("; ", miss.Similar)}");
            return new ActionResult(ActionOutcome.Failed, MissingApps.Explain(executable, miss));
        }
        if (launch.Focused && launch.Window is { } window)
        {
            if (isCalculator) _calculator = window.Handle;
            var isPage = WindowsAppManager.WebAddress(executable) is not null;
            var readable = !isPage || await PageTextReader.WaitForPageAsync(window.Handle, PageLoadBudget, ct, sinceOpened);
            LaunchIsUp = SettlePolicy.IsUp(isPage, readable, titlesBefore.GetValueOrDefault(window.Handle), window.Title);
            return new ActionResult(ActionOutcome.Success,
                $"launched and focused {executable} — window \"{window.Title}\"" + (readable ? "." : ". Its text cannot be read yet, so it may still be loading.") + RecipeHint(executable, isPage));
        }
        return new ActionResult(ActionOutcome.Success,
            $"launched {executable}, but its window did not come up within 8 seconds" +
            (WindowsAppManager.GetFrontmostApp() is { } front && !string.IsNullOrWhiteSpace(front.Window.Title) ? $". In front now: \"{Truncate(front.Window.Title, 60)}\"." : ".") +
            MissingApps.ReadAsText(executable));
    }

    private async Task<ActionResult> DoFocusAppAsync(AgentAction action, CancellationToken ct)
    {
        var title = action.GetString("title");
        if (string.IsNullOrWhiteSpace(title))
            return new ActionResult(ActionOutcome.Failed, "focus_app requires `title`");
        var ok = WindowsAppManager.FocusWindowByTitle(title);
        if (!ok && title.Contains("settings", StringComparison.OrdinalIgnoreCase))
        {
            var launch = await WindowsAppManager.LaunchAndFocusAppAsync(ShellDialect.SettingsApp, 8_000, ct);
            if (launch.Started)
                return new ActionResult(ActionOutcome.Success,
                    launch.Focused ? "opened and focused Settings" : "opened Settings");
        }
        return new ActionResult(ok ? ActionOutcome.Success : ActionOutcome.Failed,
            ok ? $"focused window containing \"{title}\"" : $"no visible window containing \"{title}\"");
    }

    private ActionResult DoResizeApp(AgentAction action)
    {
        var title = action.GetString("title");
        var x = action.GetInt("x") ?? 0;
        var y = action.GetInt("y") ?? 0;
        var w = action.GetInt("width") ?? 800;
        var h = action.GetInt("height") ?? 600;
        if (string.IsNullOrWhiteSpace(title))
            return new ActionResult(ActionOutcome.Failed, "resize_app requires `title`");
        if (w < 100 || h < 100 || w > 12000 || h > 12000)
            return new ActionResult(ActionOutcome.Failed, $"resize_app rejected: {w}x{h} out of bounds");
        var ok = WindowsAppManager.ResizeWindowByTitle(title, x, y, w, h);
        return new ActionResult(ok ? ActionOutcome.Success : ActionOutcome.Failed,
            ok ? $"resized \"{title}\" to {w}x{h} at ({x},{y})" : $"could not size \"{title}\"");
    }

    private ActionResult DoCloseApp(AgentAction action)
    {
        var title = action.GetString("title");
        if (string.IsNullOrWhiteSpace(title))
            return new ActionResult(ActionOutcome.Failed, "close_app requires `title`");
        var ok = WindowsAppManager.CloseWindowByTitle(title);
        return new ActionResult(ok ? ActionOutcome.Success : ActionOutcome.Failed,
            ok ? $"closed window containing \"{title}\"" : $"no window containing \"{title}\"");
    }

    private async Task<ActionResult> DoWaitForAppAsync(AgentAction action, CancellationToken ct)
    {
        var title = action.GetString("title");
        if (string.IsNullOrWhiteSpace(title))
            return new ActionResult(ActionOutcome.Failed, "wait_for_app requires `title`");
        var timeout = action.GetInt("timeout_seconds") ?? 10;
        if (timeout < 1) timeout = 1; if (timeout > 60) timeout = 60;
        WindowsAppManager.WindowInfo? match = null;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            match = WindowsAppManager.FindWindowByTitle(title);
            if (match is not null) break;
            await Task.Delay(25, ct);
        }
        if (match is null)
            return new ActionResult(ActionOutcome.Failed, $"no window matching \"{title}\" appeared within {timeout}s");
        AddNote($"wait_for_app: matched \"{title}\" → \"{match.Title}\" (pid {match.Pid})");
        return new ActionResult(ActionOutcome.Success, $"\"{title}\" appeared after polling");
    }

    private ActionResult DoMoveMouse(AgentAction action)
    {
        var x = action.GetInt("x");
        var y = action.GetInt("y");
        if (x is null || y is null)
            return new ActionResult(ActionOutcome.Failed, "move_mouse requires integer `x` and `y`");
        if (!IsPointOnCapturedDisplay(x.Value, y.Value))
            return PointOutsideCapture("move_mouse", x.Value, y.Value);
        WindowsAppManager.MoveMouse(x.Value, y.Value);
        return new ActionResult(ActionOutcome.Success, $"mouse → ({x.Value}, {y.Value})");
    }

    private ActionResult DoListProcesses(AgentAction action)
    {
        var filter = action.GetString("filter");
        var ps = WindowsAppManager.ListProcesses(filter);
        if (ps.Count == 0)
            return new ActionResult(ActionOutcome.Failed, $"no matching processes for filter \"{filter ?? ""}\"");

        var top = ps
            .OrderByDescending(p => p.MainWindowTitle.Length > 0)
            .ThenBy(p => p.Pid)
            .Take(40);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{ps.Count} matching processes:");
        foreach (var p in top)
            sb.AppendLine($"  pid {p.Pid,6}  {p.Name,-30}  {p.MainWindowTitle}");
        AddNote(sb.ToString());
        return new ActionResult(ActionOutcome.Success,
            $"{ps.Count} processes matched{(filter is { Length: > 0 } ? " (filter: " + filter + ")" : "")}");
    }

    private ActionResult DoKillProcess(AgentAction action)
    {
        var name = action.GetString("name");
        if (string.IsNullOrWhiteSpace(name))
            return new ActionResult(ActionOutcome.Failed, "kill_process requires `name`");
        var killed = WindowsAppManager.KillProcess(name);
        return new ActionResult(killed > 0 ? ActionOutcome.Success : ActionOutcome.Failed,
            killed > 0 ? $"killed {killed} process(es) matching \"{name}\"" : $"no running processes matching \"{name}\"");
    }

    private async Task<ActionResult> DoRunPowerShellAsync(AgentAction action, CancellationToken ct)
    {
        var command = action.GetString("command");
        if (string.IsNullOrWhiteSpace(command))
            return new ActionResult(ActionOutcome.Failed, ShellDialect.Action + " requires `command`");

        var timeout = action.GetInt("timeout_seconds");
        var timeoutSeconds = Math.Clamp(timeout is > 0 ? timeout.Value : 30, 1, 600);
        // Deletions go to the Recycle Bin, so one a steered model makes can be undone.
        var r = await WindowsAppManager.RunPowerShellAsync(
            SafeDeletes.Prelude + "\n" + command,
            timeoutMs: timeoutSeconds * 1000,
            ct);

        // Store compact output for the next step's context; truncate
        // aggressively so a verbose cmdlet doesn't blow the budget.
        // Keep head and tail: the end of the output is where results, errors
        // and timeout markers appear.
        static string HeadTail(string s, int max) =>
            s.Length <= max ? s : s.Substring(0, max / 2) + "\n…[truncated]…\n" + s.Substring(s.Length - max / 2);
        var outTrunc = HeadTail(r.StdOut, 800);
        var errTrunc = HeadTail(r.StdErr, 400);
        // An empty answer looked like none, and the same empty folder was listed four times.
        var nothing = r.ExitCode == 0 && r.StdOut.Trim().Length == 0 && r.StdErr.Trim().Length == 0 ? ShellDialect.NothingPrinted(command) : null;
        var pwshNote = $"{ShellDialect.ResultPrefix}_exit={r.ExitCode}\nout:\n{(nothing is null ? outTrunc : $"({nothing})")}\nerr:\n{errTrunc}".Trim();
        AddNote(pwshNote, FactLedger.WithoutEchoedValues(pwshNote, command));
        var timedOut = r.StdErr.Contains("[timeout after", StringComparison.Ordinal);
        var summary = $"{ShellDialect.ResultPrefix} exit={r.ExitCode} out={outTrunc.Length}ch err={errTrunc.Length}ch";
        if (timedOut) summary += $" (timed out after {timeoutSeconds}s; retry with a larger timeout_seconds)";
        else if (nothing is not null) summary += $": {nothing}";
        else if (r.ExitCode != 0 && errTrunc.Length > 0) summary += $": {errTrunc.Trim().Split('\n')[0].Trim()}";
        return new ActionResult(r.ExitCode == 0 ? ActionOutcome.Success : ActionOutcome.Failed, summary);
    }

    private static Windows.System.VirtualKey MapVirtualKey(string key) => key.ToLowerInvariant() switch
    {
        "ctrl"  or "control" => Windows.System.VirtualKey.Control,
        "shift"              => Windows.System.VirtualKey.Shift,
        "alt"   or "menu"    or "option" => Windows.System.VirtualKey.Menu,
        "win"   or "super"   or "windows" or "meta" or "cmd" or "command" => Windows.System.VirtualKey.LeftWindows,
        "return" or "enter"  => Windows.System.VirtualKey.Enter,
        "tab"                => Windows.System.VirtualKey.Tab,
        "escape" or "esc"    => Windows.System.VirtualKey.Escape,
        "space"              => Windows.System.VirtualKey.Space,
        "backspace"          => Windows.System.VirtualKey.Back,
        "delete" or "del"    => Windows.System.VirtualKey.Delete,
        "home"               => Windows.System.VirtualKey.Home,
        "end"                => Windows.System.VirtualKey.End,
        "pageup"             => Windows.System.VirtualKey.PageUp,
        "pagedown"           => Windows.System.VirtualKey.PageDown,
        "up"                 => Windows.System.VirtualKey.Up,
        "down"               => Windows.System.VirtualKey.Down,
        "left"               => Windows.System.VirtualKey.Left,
        "right"              => Windows.System.VirtualKey.Right,
        "insert" or "ins"    => Windows.System.VirtualKey.Insert,
        // Punctuation keys have their own codes. Cast from the character, "." was
        // Delete and "-" was Insert.
        "-" or "_" or "minus"       => (Windows.System.VirtualKey)189,
        "=" or "+" or "equals" or "plus" => (Windows.System.VirtualKey)187,
        "," or "<" or "comma"       => (Windows.System.VirtualKey)188,
        "." or ">" or "period"      => (Windows.System.VirtualKey)190,
        "/" or "?" or "slash"       => (Windows.System.VirtualKey)191,
        ";" or ":" or "semicolon"   => (Windows.System.VirtualKey)186,
        "`" or "~" or "grave"       => (Windows.System.VirtualKey)192,
        "[" or "{" or "bracketleft" => (Windows.System.VirtualKey)219,
        "\\" or "|" or "backslash"  => (Windows.System.VirtualKey)220,
        "]" or "}" or "bracketright" => (Windows.System.VirtualKey)221,
        "'" or "\"" or "quote"      => (Windows.System.VirtualKey)222,
        [var letter] when char.IsAsciiLetterOrDigit(letter) => (Windows.System.VirtualKey)char.ToUpperInvariant(letter),
        ['f', .. var number] when int.TryParse(number, out var n) && n is >= 1 and <= 24 => (Windows.System.VirtualKey)(0x6F + n),
        _ => throw new NotSupportedException($"Unknown virtual key '{key}'")
    };

    // ════════════════════════════════════════════════════════════════════
    //  Direct-coordinate input helpers (computer-use-mcp parity)
    // ════════════════════════════════════════════════════════════════════

    private static async Task<ActionResult> DoClickAtAsync(AgentAction action, CancellationToken ct)
    {
        var x = action.GetInt("x");
        var y = action.GetInt("y");
        if (x is null || y is null)
            return new ActionResult(ActionOutcome.Failed, "click_xy requires `x` and `y` ints");
        if (!IsPointOnCapturedDisplay(x.Value, y.Value))
            return PointOutsideCapture("click_xy", x.Value, y.Value);
        var count = Math.Clamp(action.GetInt("count") ?? 1, 1, 3);
        var button = (action.GetString("button") ?? "left").ToLowerInvariant();
        if (button is not ("left" or "right" or "middle"))
            return new ActionResult(ActionOutcome.Failed, $"unsupported mouse button '{button}'");
        var btn = button switch
        {
            "right"  => WindowsAppManager.ClickButton.Right,
            "middle" => WindowsAppManager.ClickButton.Middle,
            _        => WindowsAppManager.ClickButton.Left,
        };
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            switch (btn)
            {
                case WindowsAppManager.ClickButton.Right:
                    WindowsAutomationService.RightClick(x.Value, y.Value);
                    break;
                case WindowsAppManager.ClickButton.Middle:
                    WindowsAutomationService.MiddleClick(x.Value, y.Value);
                    break;
                default:
                    WindowsAutomationService.LeftClick(x.Value, y.Value);
                    break;
            }
            if (i < count - 1) await Task.Delay(25, ct);
        }
        var label = count > 1 ? $"{count}-click" : "click";
        return new ActionResult(ActionOutcome.Success, $"{label} {btn} at ({x}, {y}) [ok]");
    }

    private ActionResult DoScrollAt(AgentAction action)
    {
        var x = action.GetInt("x");
        var y = action.GetInt("y");
        var dy = action.GetInt("delta") ?? action.GetInt("amount");
        if (x is null || y is null || dy is null)
            return new ActionResult(ActionOutcome.Failed, "scroll_xy requires `x`, `y`, and `delta` (positive = up, one notch = 120)");
        if (!IsPointOnCapturedDisplay(x.Value, y.Value))
            return PointOutsideCapture("scroll_xy", x.Value, y.Value);
        var delta = Math.Clamp(dy.Value, -2_400, 2_400);
        WindowsAutomationService.Scroll(delta, x.Value, y.Value);
        return new ActionResult(ActionOutcome.Success, $"scrolled {delta} at ({x}, {y})");
    }

    private static async Task<ActionResult> DoDragAtAsync(AgentAction action, CancellationToken ct)
    {
        var fromX = action.GetInt("from_x"); var fromY = action.GetInt("from_y");
        var toX   = action.GetInt("to_x");   var toY   = action.GetInt("to_y");
        if (fromX is null || fromY is null || toX is null || toY is null)
            return new ActionResult(ActionOutcome.Failed, "drag_xy requires `from_x`, `from_y`, `to_x`, `to_y`");
        if (!IsPointOnCapturedDisplay(fromX.Value, fromY.Value)
            || !IsPointOnCapturedDisplay(toX.Value, toY.Value))
        {
            return new ActionResult(ActionOutcome.Failed,
                "drag_xy coordinates are outside the captured primary display; take a fresh screenshot and retry");
        }
        var button = (action.GetString("button") ?? "left").ToLowerInvariant();
        if (button is not ("left" or "right" or "middle"))
            return new ActionResult(ActionOutcome.Failed, $"unsupported mouse button '{button}'");
        var btn = button switch
        {
            "right"  => WindowsAutomationService.MouseButton.Right,
            "middle" => WindowsAutomationService.MouseButton.Middle,
            _        => WindowsAutomationService.MouseButton.Left,
        };
        await WindowsAutomationService.DragAsync(
            fromX.Value,
            fromY.Value,
            toX.Value,
            toY.Value,
            btn,
            ct);
        return new ActionResult(ActionOutcome.Success, $"drag {btn} ({fromX},{fromY}) -> ({toX},{toY})");
    }

    private static readonly TimeSpan FocusReadBudget = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan AnswerReadBudget = TimeSpan.FromMilliseconds(1500);
    private const int BlankDocumentMs = 2500;
    private const int BlankInFrontMs = 400;
    private const int SaveDialogMs = 4000;
    private const int SavedMs = 6000;

    private static string PlainLines(string text) => DocumentWriter.PlainLines(text);

    /// <summary>The Notepad window a document is written in.</summary>
    private sealed class NotepadDesk(IntPtr window) : IDocumentDesk
    {
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        public long ElapsedMs => _watch.ElapsedMilliseconds;
        public bool InFront => Vantage.Common.NativeInterop.GetForegroundWindow() == window;
        public Task<string?> ReadAsync(int maxLength) => PageTextReader.FocusedTextAsync(window, maxLength, FocusReadBudget);
        public bool Replace(string text, bool holdsText) => InFront && EditControl.ReplaceAll(EditControl.In(window), text, holdsText);
        public async Task TypeAsync(string text, CancellationToken ct) => await WindowsAppManager.TypeTextAsync(text, 0, ct);
        public Task ClearAsync() => ClearFocusedFieldAsync();
        public Task WaitAsync(int ms, CancellationToken ct) => Task.Delay(ms, ct);
    }

    private static async Task<WrittenDocument> WriteInNotepadAsync(IntPtr window, string text, bool holdsText, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var written = await DocumentWriter.WriteAsync(new NotepadDesk(window), text, holdsText, ct);
        var noticed = !written.Complete || !written.AtOnce || await ShowsUnsavedAsync(ct);
        if (!noticed && Vantage.Common.NativeInterop.GetForegroundWindow() == window)
        {
            // Notepad saves only what it knows has changed. A digit ends no word, so none is corrected for it.
            await WindowsAppManager.TypeTextAsync("1", 0, ct);
            WindowsAppManager.PressKey("backspace");
            await ShowsUnsavedAsync(ct);
        }
        CommonUtils.LogDiagnostic("notepad-written", $"chars={text.Length} complete={written.Complete} at_once={written.AtOnce} noticed={noticed} typed={written.TimesTyped} holds={written.Holds?.Length ?? -1} elapsed={watch.ElapsedMilliseconds}ms");
        return written;
    }

    /// <summary>Waits for the star in front of the title that marks a document with changes.</summary>
    private static async Task<bool> ShowsUnsavedAsync(CancellationToken ct)
    {
        for (var look = 0; look < 10; look++)
        {
            if (ForegroundWindowProbe.Read().Title.StartsWith('*')) return true;
            await Task.Delay(60, ct);
        }
        return false;
    }

    /// <summary>
    /// Writes a long text that is typed into Notepad the same way, when it is to be all the
    /// document holds. Null when it is not that, so that it is typed where the caret is.
    /// </summary>
    private static async Task<WrittenDocument?> WriteLongTextAsync(string text, bool overwrite, CancellationToken ct)
    {
        if (text.Length <= DocumentWriter.PieceLength) return null;
        if (WindowsAppManager.GetFrontmostApp() is not { } front || !front.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase) || SavedFileTitle.IsSaveDialog(front.Window.Title)) return null;
        if (await PageTextReader.FocusedTextAsync(front.Window.Handle, 16, FocusReadBudget) is not { } held) return null;
        var holdsText = PlainLines(held).Length > 0;
        return overwrite || !holdsText ? await WriteInNotepadAsync(front.Window.Handle, text, holdsText, ct) : null;
    }

    /// <summary>Types a sum into Calculator, waits for its answer and holds that against the sum worked out here.</summary>
    private async Task<ActionResult> TypeSumAsync(string sum, CancellationToken ct)
    {
        var typed = await SumTyper.TypeAsync(new CalculatorDesk(ControlCenterLogical), sum, ct);
        if (typed.Tries != 1) CommonUtils.LogDiagnostic("calculator-sum", $"tries={typed.Tries} answered={typed.Answer is not null} problem={typed.Problem}");
        if (typed.Answer is not { } value) return new ActionResult(ActionOutcome.Failed, typed.Problem + NoteRecipeFailed(ActionRecipes.Calculate));
        var answer = value.ToString("0.################", System.Globalization.CultureInfo.InvariantCulture);
        LastReadTitle = typed.Title;
        LastReadUnavailable = false;
        LastReadExcerpts = new[] { $"{sum} {answer}" };
        _reads.Add(new TextRead(typed.Title, typed.Text, false, LastReadExcerpts, false, true, true, Array.Empty<string>(), _ => true));
        return new ActionResult(ActionOutcome.Success, $"{sum} {answer}");
    }

    /// <summary>Sets both dates on Calculator's date page and reads the days between them, held against the count made here.</summary>
    private async Task<ActionResult> CountDaysAsync(AgentAction action, CancellationToken ct)
    {
        if (DaySpan.Date(action.GetString("from")) is not { } from || DaySpan.Date(action.GetString("to")) is not { } to)
            return new ActionResult(ActionOutcome.Failed, ActionRecipes.Usage(ActionRecipes.DaysBetween));
        var watch = Stopwatch.StartNew();
        var span = await DaySpan.CountAsync(new CalculatorDesk(ControlCenterLogical), from, to, ct);
        CommonUtils.LogDiagnostic("calculator-days", $"clicks={span.Clicks} answered={span.Days is not null} elapsed={watch.ElapsedMilliseconds}ms problem={span.Problem}");
        if (span.Days is not { } days) return new ActionResult(ActionOutcome.Failed, span.Problem + NoteRecipeFailed(ActionRecipes.DaysBetween));
        var answer = $"From {DaySpan.Written(from)} to {DaySpan.Written(to)}: {days} days (Calculator shows: {span.Shown})";
        LastReadTitle = span.Title;
        LastReadUnavailable = false;
        LastReadExcerpts = new[] { answer };
        _reads.Add(new TextRead(span.Title, span.Text, false, LastReadExcerpts, false, true, true, Array.Empty<string>(), _ => true));
        return new ActionResult(ActionOutcome.Success, answer);
    }

    private readonly FileCopies _copies = new();

    /// <summary>The files this run wrote, however it wrote them.</summary>
    internal Func<IReadOnlyCollection<string>>? WrittenFiles { get; set; }

    /// <summary>The copies made since this was last asked for.</summary>
    internal IReadOnlyList<string> TakeCopies()
    {
        var made = _newCopies.ToList();
        _newCopies.Clear();
        return made;
    }

    private readonly List<string> _newCopies = new();

    /// <summary>Copies files of this run into a folder and opens it, so that the copies are seen.</summary>
    private async Task<ActionResult> CopyFilesAsync(AgentAction action, CancellationToken ct)
    {
        var to = action.GetString("to");
        var written = WrittenFiles?.Invoke() ?? Array.Empty<string>();
        var roots = new[] { Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyPictures }.Select(Environment.GetFolderPath).ToList();
        IReadOnlyList<string> copies;
        string? problem;
        try
        {
            (copies, problem) = await Task.Run(() => _copies.Copy(ActionRecipes.Strings(action, "files", "file"), to, written, roots), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            (copies, problem) = (Array.Empty<string>(), $"the files could not all be copied: {ex.Message}");
        }
        CommonUtils.LogDiagnostic("files-copied", $"copies={copies.Count} refused={problem is not null}");
        if (problem is not null) return new ActionResult(ActionOutcome.Failed, problem);
        _newCopies.AddRange(copies);
        var folder = Path.GetDirectoryName(copies[0])!;
        var opened = await DoLaunchAppAsync(new AgentAction
        {
            Action = "launch_app",
            Raw = System.Text.Json.JsonSerializer.SerializeToElement(new { action = "launch_app", executable = folder }),
        }, ct);
        return new ActionResult(ActionOutcome.Success,
            $"Vantage copied {copies.Count} {(copies.Count == 1 ? "file" : "files")} into {folder}, and each is the same as its original: {string.Join(", ", copies.Select(copy => Path.GetFileName(copy)))}." +
            (opened.Outcome == ActionOutcome.Success ? " The folder is open in File Explorer." : ""));
    }

    /// <summary>A file step whose failure counts against notepad_file, unless the path itself was refused.</summary>
    private async Task<ActionResult> CountedAsync(Func<string, Task<ActionResult>> step, string path)
    {
        var allowed = Directory.Exists(Path.GetDirectoryName(path)) && (_savedByRun.Contains(path) || !File.Exists(path));
        var result = await step(path);
        return allowed && result.Outcome == ActionOutcome.Failed
            ? new ActionResult(ActionOutcome.Failed, result.Description + NoteRecipeFailed(ActionRecipes.NotepadFile))
            : result;
    }

    private sealed class CalculatorDesk(Func<UiControl, (int X, int Y)> pointOf) : ICalendarDesk
    {
        public Task<IReadOnlyList<UiControl>> ControlsAsync(IntPtr window) => UiControlGrounding.SnapshotAsync(window, AnswerReadBudget);
        public void Click(UiControl control)
        {
            var (x, y) = pointOf(control);
            WindowsAutomationService.LeftClick(x, y);
        }
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        public (IntPtr Window, string Title) Front => (Vantage.Common.NativeInterop.GetForegroundWindow(), ForegroundWindowProbe.Read().Title);
        public long ElapsedMs => _watch.ElapsedMilliseconds;
        public Task<string> ReadAsync(IntPtr window) => PageTextReader.ReadAsync(window, AnswerReadBudget);
        public async Task TypeAsync(string text, CancellationToken ct) => await WindowsAppManager.TypeTextAsync(text, 0, ct);
        public void Press(string combo) => WindowsAppManager.PressKey(combo);
        public Task WaitAsync(int ms, CancellationToken ct) => Task.Delay(ms, ct);
    }

    /// <summary>
    /// Puts text into a blank Notepad document, or into the file itself when this run
    /// wrote it, and makes sure the document holds exactly that before it is saved.
    /// </summary>
    private async Task<ActionResult> WriteDocumentAsync(string text, string path, CancellationToken ct)
    {
        var again = _savedByRun.Contains(path);
        if (!Directory.Exists(Path.GetDirectoryName(path)))
            return new ActionResult(ActionOutcome.Failed, $"nothing was written: the folder {Path.GetDirectoryName(path)} does not exist. Create it first, with {ShellDialect.Action}, then send this again");
        if (!again && File.Exists(path))
            return new ActionResult(ActionOutcome.Failed, $"nothing was written: {path} exists already and this run did not write it. If the task means it to be replaced, open it with launch_app and change it there. Otherwise list this in not_done");
        if (again) await WindowsAppManager.LaunchAndFocusAppAsync($"notepad.exe \"{path}\"", timeoutMs: 5_000, ct: ct);
        if (WindowsAppManager.GetFrontmostApp() is not { } front || !front.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase))
            return new ActionResult(ActionOutcome.Failed, "nothing was written: Notepad did not come to the front");
        var window = front.Window.Handle;

        if (again)
        {
            if (!ForegroundWindowProbe.Read().Title.TrimStart('*').StartsWith(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase))
                return new ActionResult(ActionOutcome.Failed, $"nothing was written: {path} did not open in Notepad");
        }
        else
        {
            window = await BlankDocumentAsync(1_000, ct);
            if (window == IntPtr.Zero)
            {
                if (WindowsAppManager.GetFrontmostApp() is not { } now || !now.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase))
                    return new ActionResult(ActionOutcome.Failed, "nothing was written: another window came in front of Notepad");
                WindowsAppManager.PressKey("ctrl+n");
                window = await BlankDocumentAsync(BlankDocumentMs, ct);
            }
            if (window == IntPtr.Zero) return new ActionResult(ActionOutcome.Failed, "nothing was written: Notepad did not open a blank document");
        }

        var written = await WriteInNotepadAsync(window, text, holdsText: again, ct);
        return written.Complete
            ? new ActionResult(ActionOutcome.Success, $"typed {text.Length} characters into {(again ? path : "a new Notepad document")}")
            : new ActionResult(ActionOutcome.Failed, DocumentWriter.Problem(written, text));
    }

    /// <summary>Waits for a document with a caret in it, no text and no file behind it.</summary>
    private static async Task<IntPtr> BlankDocumentAsync(int waitMs, CancellationToken ct)
    {
        var seen = IntPtr.Zero;
        var watch = Stopwatch.StartNew();
        do
        {
            // Looked up each time: a new window can cover the one that was in front.
            var window = Vantage.Common.NativeInterop.GetForegroundWindow();
            var title = ForegroundWindowProbe.Read().Title;
            var held = await PageTextReader.FocusedTextAsync(window, 16, FocusReadBudget);
            var written = held is null ? 0 : PlainLines(held).Length;
            // Something is written here already, so waiting longer changes nothing.
            if (written > 0 && watch.ElapsedMilliseconds > 400) return IntPtr.Zero;
            var blank = held is not null && written == 0 && !title.StartsWith('*') && SavedFileTitle.SavedName(title) is null
                && title.Contains("Notepad", StringComparison.OrdinalIgnoreCase);
            if (blank && window == seen) return window;
            seen = blank ? window : IntPtr.Zero;
            await Task.Delay(60, ct);
        }
        while (watch.ElapsedMilliseconds < waitMs);
        return IntPtr.Zero;
    }

    /// <summary>Saves the document in front under this path, through the app's own Save dialog, and checks that it is on disk.</summary>
    private async Task<ActionResult> SaveDocumentAsync(string path, CancellationToken ct)
    {
        var name = Path.GetFileName(path);
        var title = ForegroundWindowProbe.Read().Title;
        var started = DateTime.UtcNow;
        if (_savedByRun.Contains(path) && title.TrimStart('*').StartsWith(name, StringComparison.OrdinalIgnoreCase))
        {
            WindowsAppManager.PressKey("ctrl+s");
            return await OnDiskAsync(path, IntPtr.Zero, started, ct) ?? new ActionResult(ActionOutcome.Failed, $"{path} was changed in Notepad, but it could not be confirmed that it is saved");
        }
        if (File.Exists(path) && !_savedByRun.Contains(path))
            return new ActionResult(ActionOutcome.Failed, $"not saved: {path} exists already and this run did not write it");
        if (!SavedFileTitle.IsSaveDialog(title))
        {
            WindowsAppManager.PressKey(SavedFileTitle.SavedName(title) is null ? "ctrl+s" : "ctrl+shift+s");
            var watch = Stopwatch.StartNew();
            while (!SavedFileTitle.IsSaveDialog(ForegroundWindowProbe.Read().Title))
            {
                if (watch.ElapsedMilliseconds > SaveDialogMs)
                    return new ActionResult(ActionOutcome.Failed, $"not saved: no Save dialog came up. In front now: \"{Truncate(ForegroundWindowProbe.Read().Title, 60)}\"");
                await Task.Delay(50, ct);
            }
        }
        return await SaveInDialogAsync(path, ct)
            ?? new ActionResult(ActionOutcome.Failed, "not saved: the Save dialog is open, but its file name box could not be filled. Type the whole path into it and press Enter");
    }

    /// <summary>
    /// Fills the open Save dialog with a whole path, presses Enter and waits for the
    /// file. Null when the box cannot be filled this way, with nothing pressed.
    /// </summary>
    private async Task<ActionResult?> SaveInDialogAsync(string path, CancellationToken ct)
    {
        var dialog = Vantage.Common.NativeInterop.GetForegroundWindow();
        UiControl? field = null;
        var watch = Stopwatch.StartNew();
        while (field is null && watch.ElapsedMilliseconds < 2_500)
        {
            field = (await UiControlGrounding.SnapshotAsync(dialog, TimeSpan.FromSeconds(2)))
                .FirstOrDefault(control => control is { Role: "edit", Enabled: true } && control.Name.StartsWith("File name", StringComparison.OrdinalIgnoreCase));
            if (field is null) await Task.Delay(100, ct);
        }
        // In quotes the name is taken as it is: a dialog set to *.txt adds .txt to other names.
        var written = Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase) ? path : $"\"{path}\"";
        if (field is null || UiControlGrounding.SetFieldValue(dialog, field, written, replace: true) != written) return null;
        await Task.Delay(FieldEnterDelayMs, ct);
        if (Vantage.Common.NativeInterop.GetForegroundWindow() != dialog) return null;
        var started = DateTime.UtcNow;
        WindowsAutomationService.SendKey(Windows.System.VirtualKey.Enter);
        return await OnDiskAsync(path, dialog, started, ct)
            ?? new ActionResult(ActionOutcome.Failed, $"typed {path} into the file name box and pressed Enter, but the file is not saved yet. In front now: \"{Truncate(ForegroundWindowProbe.Read().Title, 60)}\"" +
                (File.Exists(path) ? ". A file of that name exists already, so Windows may be asking whether to replace it: agree only if the task means that" : ""));
    }

    /// <summary>Waits until the file is there and newer than <paramref name="started"/>, or gives null.</summary>
    private async Task<ActionResult?> OnDiskAsync(string path, IntPtr dialog, DateTime started, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var agreed = false;
        while (watch.ElapsedMilliseconds < SavedMs)
        {
            await Task.Delay(60, ct);
            var front = Vantage.Common.NativeInterop.GetForegroundWindow();
            var file = new FileInfo(path);
            if (file.Exists && file.LastWriteTimeUtc >= started.AddSeconds(-1) && front != dialog)
            {
                SavedPath = path;
                _savedByRun.Add(path);
                return new ActionResult(ActionOutcome.Success, $"saved {path} ({file.Length} bytes on disk)");
            }
            if (dialog == IntPtr.Zero || front == dialog || !ForegroundWindowProbe.Read().Title.StartsWith("Confirm", StringComparison.OrdinalIgnoreCase)) continue;
            // Asking whether to replace a file. That is for the model to decide, except for one this run wrote.
            if (!_savedByRun.Contains(path)) return null;
            if (agreed) continue;
            agreed = true;
            WindowsAppManager.PressKey("alt+y");
        }
        return null;
    }

    /// <summary>
    /// A whole path typed into an open Save dialog is always followed by Save, so both
    /// are done at once. Null when the action is not that, or asks not to press Enter.
    /// </summary>
    private async Task<ActionResult?> SaveIfPathInDialogAsync(AgentAction action, CancellationToken ct)
    {
        if (SavedFileTitle.PathTyped(action) is not { } path || !SavedFileTitle.IsSaveDialog(ForegroundWindowProbe.Read().Title)) return null;
        if (action.Raw.TryGetProperty("enter", out var enter) && enter.ValueKind == JsonValueKind.False) return null;
        if (action.GetInt("control") is { } number && (number < 0 || number >= _controls.Count || !_controls[number].Name.StartsWith("File name", StringComparison.OrdinalIgnoreCase))) return null;
        var result = await SaveInDialogAsync(path, ct);
        if (SavedPath is not null) _enterPressedFor = path;
        return result;
    }

    // Said once for each file: a table may be meant to have rows of its own kind.
    private readonly HashSet<string> _misfitsTold = new(StringComparer.OrdinalIgnoreCase);

    // The file whose save already included Enter. One more would go into the document.
    private string? _enterPressedFor;

    private async Task<ActionResult> DoTypeTextAsync(AgentAction action, CancellationToken ct)
    {
        if (CheckForegroundTarget(action, "type_text") is { } targetFailure)
            return targetFailure;

        var text = action.GetString("text") ?? "";
        if (text.Length == 0)
            return new ActionResult(ActionOutcome.Failed, "type_text requires non-empty `text`");
        if (action.GetBool("read_answer", false)) return await TypeSumAsync(text, ct);
        if (action.GetBool("new_document", false) && action.GetString("save_path") is { } table
            && SavedFileCheck.MisfitRows(text, table) is { } misfit && _misfitsTold.Add(table))
        {
            CommonUtils.LogDiagnostic("table-misfit", $"file={Path.GetExtension(table)} chars={text.Length}");
            return new ActionResult(ActionOutcome.Failed, $"nothing was written: {misfit} Send the step again with the corrected text");
        }
        if (action.GetBool("new_document", false)) return await CountedAsync(path => WriteDocumentAsync(text, path, ct), action.GetString("save_path") ?? "");
        if (action.GetBool("save_as", false)) return await CountedAsync(path => SaveDocumentAsync(path, ct), text);
        if (await SaveIfPathInDialogAsync(action, ct) is { } savedInDialog) return savedInDialog;
        if (string.IsNullOrWhiteSpace(action.GetString("target_title")) && await NothingInFrontAsync(text, ct) is { } nowhere) return nowhere;
        if (_addressBarFocused && ClaimNewTab())
        {
            WindowsAppManager.PressKey(ShellDialect.MainKey + "+t");
            await Task.Delay(NewTabFocusDelayMs, ct);
        }
        if (_addressBarFocused) _tabs.OnAddressUsed();
        _addressBarFocused = false;
        // Typing replaced nothing here, so a file that already held text got the
        // new text after it. The model asked for a replacement and never got one.
        var overwrite = action.GetBool("overwrite", false);
        if (await WriteLongTextAsync(text, overwrite, ct) is { } written)
        {
            var count = text.EnumerateRunes().Count();
            return !written.Complete ? new ActionResult(ActionOutcome.Failed, DocumentWriter.Problem(written, text))
                : overwrite && await SaveCorrectionAsync(count, ct) is { } savedLong ? savedLong
                : new ActionResult(ActionOutcome.Success, $"typed {count} character(s)");
        }
        if (overwrite) await ClearFocusedFieldAsync();
        var delay = action.GetInt("delay_ms") ?? 0;
        var typed = await WindowsAppManager.TypeTextAsync(
            text,
            Math.Clamp(delay, 0, 1000),
            ct);
        var expected = text.EnumerateRunes().Count();
        if (typed == expected && overwrite && await SaveCorrectionAsync(typed, ct) is { } corrected) return corrected;
        return new ActionResult(typed == expected ? ActionOutcome.Success : ActionOutcome.Failed,
            typed == expected
                ? $"typed {typed} character(s)"
                : $"typed only {typed} of {expected} character(s) before SendInput failed");
    }

    /// <summary>
    /// Saves a file of this run whose whole text was just replaced, or gives null when the
    /// window holds none. A table was put in the right order and then left unsaved, so the
    /// wrong one stayed on disk.
    /// </summary>
    private async Task<ActionResult?> SaveCorrectionAsync(int typed, CancellationToken ct)
    {
        if (SavedFileTitle.FileOfRun(ForegroundWindowProbe.Read().Title, _savedByRun) is not { } path) return null;
        var started = DateTime.UtcNow;
        WindowsAppManager.PressKey("ctrl+s");
        var saved = await OnDiskAsync(path, IntPtr.Zero, started, ct);
        CommonUtils.LogDiagnostic("correction-saved", $"file={Path.GetFileName(path)} saved={saved is not null}");
        return saved is null
            ? new ActionResult(ActionOutcome.Success, $"typed {typed} character(s) in place of the whole text, but {Path.GetFileName(path)} is not saved yet: press ctrl+s")
            : new ActionResult(ActionOutcome.Success, $"typed {typed} character(s) in place of the whole text and {saved.Description}");
    }

    /// <summary>Why there is nothing to type into now, or null. Between two windows none is in front for a moment.</summary>
    private static async Task<ActionResult?> NothingInFrontAsync(string text, CancellationToken ct)
    {
        string? why = null;
        for (var look = 0; look < 8; look++)
        {
            why = ShellPanels.NothingToTypeInto(text, WindowLookup.ClassInFront());
            if (why is null) return null;
            await Task.Delay(50, ct);
        }
        CommonUtils.LogDiagnostic("typing-nowhere", $"chars={text.Length}");
        return new ActionResult(ActionOutcome.Failed, why!);
    }

    private ActionResult DoPressKey(AgentAction action)
    {
        if (CheckForegroundTarget(action, "press_key") is { } targetFailure)
            return targetFailure;

        var combo = action.GetString("combo");
        if (string.IsNullOrWhiteSpace(combo))
            return new ActionResult(ActionOutcome.Failed, "press_key requires `combo` like \"" + ShellDialect.MainKey + "+s\" or \"Return\"");
        if (ShortcutShouldOpenNewTab(combo)) combo = ShellDialect.MainKey + "+t";
        var savedBefore = Chord.Parts(combo).SequenceEqual(new[] { "ctrl", "s" })
            ? SavedFileTitle.SavedName(ForegroundWindowProbe.Read().Title)
            : null;
        var ok = WindowsAppManager.PressKey(combo);
        if (ok && savedBefore is not null)
        {
            // Pressing it again looked to the model like a Save As that had not opened yet.
            return new ActionResult(ActionOutcome.Success,
                $"pressed {combo}, but {savedBefore} has no unsaved changes, so nothing happened and no dialog opens. " +
                $"To save under a new name press {ShellDialect.MainKey}+shift+s; for a new document press {ShellDialect.MainKey}+n.");
        }
        return new ActionResult(ok ? ActionOutcome.Success : ActionOutcome.Failed,
            ok ? $"pressed {combo}" : $"press_key failed for '{combo}' (unknown token or SendInput rejected)");
    }

    private static ActionResult? CheckForegroundTarget(AgentAction action, string operation)
    {
        var target = action.GetString("target_title");
        if (string.IsNullOrWhiteSpace(target)) return null;

        var front = WindowsAppManager.GetFrontmostApp();
        if (front is { } current && TargetMatches(target, current.Window.Title, current.ProcessName))
            return null;

        // The intended window may simply not be in front yet (focus stolen by
        // a popup, a launch still settling). Bring it forward and re-check
        // rather than failing the step and costing a whole model round trip.
        var candidate = WindowsAppManager.ListVisibleWindows()
            .FirstOrDefault(w => !string.IsNullOrWhiteSpace(w.Title) && TargetMatches(target, w.Title, ""));
        if (candidate is not null && WindowsAppManager.FocusWindow(candidate))
        {
            for (var poll = 0; poll < 8; poll++)
            {
                Thread.Sleep(40);
                front = WindowsAppManager.GetFrontmostApp();
                if (front is { } now && TargetMatches(target, now.Window.Title, now.ProcessName))
                    return null;
            }
        }

        var actual = front is { } value
            ? $"{value.ProcessName} — {value.Window.Title}"
            : "no foreground window";
        var visible = string.Join("; ", WindowsAppManager.ListVisibleWindows()
            .Where(w => !string.IsNullOrWhiteSpace(w.Title))
            .Take(6)
            .Select(w => $"\"{Truncate(w.Title, 50)}\""));
        return new ActionResult(
            ActionOutcome.Failed,
            $"{operation} blocked because foreground was '{actual}' and no visible window matches '{target}'" +
            (visible.Length > 0 ? $" (visible windows: {visible}); use focus_app or launch_app first" : ""));
    }

    /// <summary>
    /// Tolerant title match. Models paraphrase window titles, so a strict
    /// substring test rejects correct targets. Accepts a case-insensitive
    /// substring, or every significant word of the target appearing in the
    /// title/process text.
    /// </summary>
    internal static bool TargetMatches(string target, string title, string processName)
    {
        if (title.Contains(target, StringComparison.OrdinalIgnoreCase)
            || (processName.Length > 0 && processName.Contains(target, StringComparison.OrdinalIgnoreCase)))
            return true;

        var haystack = $"{title} {processName}";
        var words = Regex.Split(target, @"[^\p{L}\p{N}]+")
            .Where(word => word.Length >= 3)
            .ToList();
        return words.Count > 0
            && words.All(word => haystack.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    private ActionResult DoCursorPosition()
    {
        var (x, y) = WindowsAutomationService.GetCursorPositionLogical();
        return new ActionResult(ActionOutcome.Success, $"cursor at ({x}, {y})");
    }

    private static bool IsPointOnCapturedDisplay(int x, int y)
    {
        var monitor = WindowsAutomationService.GetPrimaryMonitor();
        return x >= 0 && x < monitor.LogicalWidth
            && y >= 0 && y < monitor.LogicalHeight;
    }

    private static ActionResult PointOutsideCapture(string action, int x, int y) =>
        new(ActionOutcome.Failed,
            $"{action} target ({x},{y}) is outside the captured primary display; take a fresh screenshot and retry");

    private ActionResult DoFrontmostApp()
    {
        var front = WindowsAppManager.GetFrontmostApp();
        if (front is null)
            return new ActionResult(ActionOutcome.Failed, "no foreground window");
        var (w, name) = front.Value;
        AddNote($"frontmost_app: {name} (pid={w.Pid}) hwnd=0x{w.Handle:X} \"{w.Title}\"");
        return new ActionResult(ActionOutcome.Success,
            $"{name} (pid={w.Pid}) hwnd=0x{w.Handle:X} \"{Truncate(w.Title, 80)}\"");
    }

    private ActionResult DoListApps()
    {
        var apps = WindowsAppManager.ListRunningApps();
        var compact = apps.Take(40).Select(a => $"{a.Name} pid={a.Pid} \"{Truncate(a.Title, 60)}\"").ToList();
        AddNote($"list_apps ({apps.Count}):\n" + string.Join("\n", compact));
        return new ActionResult(ActionOutcome.Success,
            $"{apps.Count} visible app(s):\n" + string.Join("\n", compact.Take(20)));
    }

    private ActionResult DoDisplays()
    {
        var ds = WindowsAppManager.GetDisplays();
        var compact = ds.Select(d => $"#{d.Index} {d.DeviceName} {d.Width}x{d.Height} @ {d.Dpi}dpi {(d.Primary ? "primary" : "")} origin=({d.OriginX},{d.OriginY})").ToList();
        AddNote($"displays ({ds.Count}):\n" + string.Join("\n", compact));
        return new ActionResult(ActionOutcome.Success,
            $"{ds.Count} display(s):\n" + string.Join("\n", compact));
    }

    private static string Truncate(string s, int n) =>
        s.Length <= n ? s : s.Substring(0, n) + "…";

    // Notes tools added since the worker last checked them for planted orders.
    // Kept apart from Notes, where the model's own saved facts also go, so a
    // fact saved after a tool's note cannot push that note out of the check.
    private readonly List<string> _unscannedNotes = new();

    /// <summary>Every note a tool added since the last call, each returned once.</summary>
    public List<string> TakeUnscannedNotes()
    {
        var notes = _unscannedNotes.ToList();
        _unscannedNotes.Clear();
        return notes;
    }

    /// <param name="asSource">What of the note counts as a source of values, when not all of it does.</param>
    private void AddNote(string note, string? asSource = null)
    {
        if (string.IsNullOrWhiteSpace(note)) return;
        _unscannedNotes.Add(Truncate(note, 4_000));
        if (_unscannedNotes.Count > 64) _unscannedNotes.RemoveRange(0, _unscannedNotes.Count - 64);
        _toolOutput.Add(Truncate(asSource ?? note, 4_000));
        if (_toolOutput.Count > 32) _toolOutput.RemoveAt(0);
        Notes.Add(Truncate(note, 4_000));
        if (Notes.Count > 32)
        {
            Notes.RemoveRange(0, Notes.Count - 32);
        }
    }

    private async Task<ActionResult> DoBatchAsync(AgentAction action, CancellationToken ct)
    {
        if (!action.Raw.TryGetProperty("steps", out var rawSteps)
            || rawSteps.ValueKind != JsonValueKind.Array)
        {
            return new ActionResult(ActionOutcome.Failed, "batch requires a `steps` array");
        }

        var steps = action.GetActionList("steps");
        if (steps.Count != rawSteps.GetArrayLength())
            return new ActionResult(ActionOutcome.Failed, "every batch step must be an object with a non-empty `action`");
        if (steps.Count < 1)
            return new ActionResult(ActionOutcome.Failed, "batch requires a non-empty `steps` array");
        if (steps.Count > MaxBatchSteps)
            return new ActionResult(ActionOutcome.Failed, $"batch is limited to {MaxBatchSteps} steps");

        // `task_update` is bookkeeping that belongs on the batch object, but
        // models sometimes emit it as a step. Ignore it instead of failing.
        steps = steps.Where(s => !string.Equals(s.Action, "task_update", StringComparison.OrdinalIgnoreCase)).ToList();
        if (steps.Count < 1)
            return new ActionResult(ActionOutcome.Failed, "batch requires at least one executable step");

        // Window observations are single-use (see ComputerUseSession), and any
        // desktop-wide step invalidates them. Reject impossible batches up
        // front instead of running half of them and then failing.
        if (ValidateObservationUse(steps) is { } observationError)
            return new ActionResult(ActionOutcome.Failed, observationError);
        if (UnbatchableStep(steps) is { } unbatchable)
            return new ActionResult(ActionOutcome.Failed, unbatchable);

        _pagesAhead = PagesAhead.For(steps);
        var aheadReads = new List<(AgentAction Step, string Url, int Read)>();
        var summaries = new List<string>(steps.Count);
        for (var index = 0; index < steps.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var step = steps[index];
            var (replacement, feedback) = ActionSanitizer.Sanitize(step);
            if (replacement is not null)
            {
                return new ActionResult(
                    ActionOutcome.Failed,
                    $"batch step {index + 1}/{steps.Count} is incomplete: {feedback}");
            }

            var result = await ExecuteCoreAsync(step, ct);
            if (_pagesAhead is { IsOpen: true } && _reads.Count > 0 && step.GetString("page_url") is { } readUrl && _pagesAhead.Has(readUrl) && _reads[^1].Url == readUrl)
                aheadReads.Add((step, readUrl, _reads.Count - 1));
            // The screen the controls were read from may have changed.
            _controlsFresh = false;
            summaries.Add($"{index + 1}:{step.Action}={result.Outcome}");
            if (result.Outcome == ActionOutcome.Done && BatchPolicy.DoneNeedsAFreshLook(steps.Take(index)))
            {
                return new ActionResult(
                    ActionOutcome.Success,
                    $"batch ran {index}/{steps.Count - 1} steps; its `done` was not accepted because nobody has seen the result yet. " +
                    "Check the screenshot, then send `done` on its own if the task is complete: " +
                    string.Join(", ", summaries));
            }
            if (result.Outcome == ActionOutcome.Done)
            {
                return new ActionResult(
                    ActionOutcome.Done,
                    $"batch completed with done at step {index + 1}/{steps.Count}: {string.Join(", ", summaries)}");
            }
            if (result.Outcome != ActionOutcome.Success)
            {
                return new ActionResult(
                    result.Outcome,
                    $"batch stopped at step {index + 1}/{steps.Count} `{step.Action}`: {result.Description}; " +
                    string.Join(", ", summaries) + BatchFindings());
            }

            if (index < steps.Count - 1)
            {
                if (BatchPolicy.PauseBetween(step, steps[index + 1]) is { } pause) await Task.Delay(pause, ct);
                else await Task.Yield();
            }
        }

        if (_pagesAhead is { IsOpen: true } ahead && aheadReads.Count > 0) await ReadGrownPagesAsync(ahead, aheadReads, ct);
        return new ActionResult(
            ActionOutcome.Success,
            $"batch completed {steps.Count}/{steps.Count}: {string.Join(", ", summaries)}" + BatchFindings());
    }

    /// <summary>
    /// Goes back to the pages that were read first and reads those again that have grown
    /// since, then leaves the last page in front, which the next turn looks at.
    /// </summary>
    private async Task ReadGrownPagesAsync(PagesAhead ahead, IReadOnlyList<(AgentAction Step, string Url, int Read)> done, CancellationToken ct)
    {
        var last = (LastReadTitle, LastReadExcerpts, LastReadUnavailable, _lastReadText);
        var (complete, grown, front) = (0, 0, done[^1].Url);
        foreach (var (step, url, at) in done)
        {
            if (complete >= PagesAhead.CompleteInARow) break;
            if (await ahead.ShowAsync(url, null, ct) is not { } page) return;
            front = url;
            var now = SecretText.Redact(await PageTextReader.ReadAsync(page.Window.Handle, ReadTextBudget));
            if (!PagesAhead.HasGrown(_reads[at].Text.Length, now.Length))
            {
                complete++;
                continue;
            }
            complete = 0;
            grown++;
            LaunchIsUp = page.Readable;
            _readProgress.Clear();
            await DoReadTextAsync(step);
            _reads[at] = _reads[^1];
            _reads.RemoveAt(_reads.Count - 1);
            if (at == done[^1].Read) last = (LastReadTitle, LastReadExcerpts, LastReadUnavailable, _lastReadText);
        }
        if (front != done[^1].Url) await ahead.ShowAsync(done[^1].Url, null, ct);
        (LastReadTitle, LastReadExcerpts, LastReadUnavailable, _lastReadText) = last;
        CommonUtils.LogDiagnostic("pages-ahead-checked", $"pages={done.Count} grown={grown}");
    }

    /// <summary>What a batch read and saved, which its list of steps does not say.</summary>
    private string BatchFindings()
    {
        var parts = _reads.Select(read => RequiredToolUse.IsCalculatorWindow(read.Title) && read.Excerpts.Count > 0
            ? read.Excerpts[0]
            : $"\"{Truncate(FactLedger.PageLabel(read.Title), 60)}\": " + (read.Excerpts.Count == 0 ? read.Loaded ? "nothing found" : "it had not finished loading, so read it again with read_text" : $"{read.Excerpts.Count} passage(s), now in TEXT_READ" + (read.Instead.Count > 0 ? $". {NotOnIt(read.Instead)}" : ""))).ToList();
        if (SavedPath is not null) parts.Add($"saved {SavedPath}");
        return parts.Count == 0 ? string.Empty : ". " + string.Join("; ", parts);
    }

    private static readonly HashSet<string> ObservationConsumers = new(StringComparer.OrdinalIgnoreCase)
    {
        "click_element", "click_window_xy", "scroll_window", "drag_window",
        "set_value", "type_window_text", "press_window_key"
    };

    /// <summary>
    /// Checked before any step runs. Found mid-batch, the steps before it had
    /// already run, and "uses non-batchable action `read_text`" left Gemini
    /// unsure whether the sum it had batched with it was typed.
    /// </summary>
    internal static string? UnbatchableStep(IReadOnlyList<AgentAction> steps)
    {
        for (var index = 0; index < steps.Count; index++)
        {
            // Only right after a launch, which waits for the page: after a typed sum or a
            // click, the window would be read before it had changed.
            if (BatchableActions.Contains(steps[index].Action)
                && (!steps[index].Action.Trim().Equals("read_text", StringComparison.OrdinalIgnoreCase)
                    || (index > 0 && steps[index - 1].Action.Trim().Equals("launch_app", StringComparison.OrdinalIgnoreCase)))) continue;
            return $"nothing in the batch ran: step {index + 1}/{steps.Count} is `{steps[index].Action}`, which cannot go in a batch. " +
                   $"Send the steps before it as a batch or one by one, then `{steps[index].Action}` as an action of its own.";
        }
        return null;
    }

    internal static string? ValidateObservationUse(IReadOnlyList<AgentAction> steps)
    {
        var consumed = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            var name = steps[i].Action;
            if (ObservationConsumers.Contains(name))
            {
                if (++consumed > 1)
                    return $"batch step {i + 1}/{steps.Count} `{name}` needs its own get_window_state observation; " +
                           "each observation is single-use, so a batch may contain only one window-scoped action. " +
                           "Use coordinate/keyboard actions for the other steps, or send the next window action in a new turn.";
            }
            else if (consumed == 0 && i + 1 < steps.Count
                     && !ComputerUseSession.IsScopedAction(name)
                     && steps.Skip(i + 1).Any(s => ObservationConsumers.Contains(s.Action)))
            {
                return $"batch step {i + 1}/{steps.Count} `{name}` is a desktop-wide action that invalidates the window observation " +
                       "needed by a later window-scoped step. Put the window-scoped step first or split the batch.";
            }
        }
        return null;
    }

    private ActionResult DoListWindows()
    {
        var result = _computerUse.ListWindows();
        ReplaceNote(WindowListNote, result);
        _promptsSinceList = 0;
        return new ActionResult(ActionOutcome.Success, result);
    }

    private ActionResult DoGetWindowState(AgentAction action)
    {
        var result = _computerUse.ObserveWindow(action.GetString("window_id"));
        if (result.Outcome == ActionOutcome.Success)
        {
            ReplaceNote(WindowStateNote, result.Description);
            _promptsSinceState = 0;
        }
        return result;
    }

    // What windows were open and what one of them held is only true for a while.
    // Kept like any other note, a window's id from half an hour before was sent
    // again and again, though the window had long been closed.
    private const string WindowListNote = "list_windows:\n";
    private const string WindowStateNote = "get_window_state:\n";
    private const int PromptsListIsShown = 5;
    private const int PromptsStateIsShown = 2;
    private int _promptsSinceList;
    private int _promptsSinceState;

    private void ReplaceNote(string kind, string text)
    {
        Notes.RemoveAll(note => note.StartsWith(kind, StringComparison.Ordinal));
        AddNote(kind + text);
    }

    /// <summary>The notes for the next prompt, without window lists and window states that are out of date. Called once a turn.</summary>
    internal List<string> NotesForPrompt(int count)
    {
        if (++_promptsSinceList > PromptsListIsShown) Notes.RemoveAll(note => note.StartsWith(WindowListNote, StringComparison.Ordinal));
        if (++_promptsSinceState > PromptsStateIsShown) Notes.RemoveAll(note => note.StartsWith(WindowStateNote, StringComparison.Ordinal));
        return Notes.TakeLast(count).ToList();
    }
}
