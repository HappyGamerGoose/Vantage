// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/ActionSummary.cs
//
// A few words on what a step is about to do, for the bar Vantage shows on
// screen during a run, and which steps send input to the desktop. Typed text
// is never shown: it can hold things the user would not want on screen.

namespace Vantage.Services.Agent;

internal static class ActionSummary
{
    public static string For(AgentAction action, IReadOnlyList<UiControl> controls)
    {
        var name = action.Action.Trim().ToLowerInvariant();
        return name switch
        {
            "click" or "click_xy" or "click_element" or "click_window_xy" => Join("Clicking", Target(action, controls)),
            "double_click" => Join("Double-clicking", Target(action, controls)),
            "right_click" => Join("Right-clicking", Target(action, controls)),
            "type" or "type_text" or "type_window_text" or "set_value" =>
                Target(action, controls) is { Length: > 0 } into ? $"Typing into {into}" : "Typing",
            "key" or "press_key" or "hotkey" or "press_window_key" => Join("Pressing", Keys(action)),
            "scroll" or "scroll_xy" or "scroll_window" => "Scrolling",
            "drag" or "drag_xy" or "drag_window" => "Dragging",
            "move_mouse" => "Moving the pointer",
            "highlight_text_span" => "Selecting text",
            "launch_app" => Join("Opening", Short(Path.GetFileNameWithoutExtension(action.GetString("executable") ?? string.Empty), 40)),
            "focus_app" or "activate_window" => "Switching windows",
            "close_app" => "Closing a window",
            "kill_process" => "Ending a program",
            ShellDialect.Action => $"Running a {ShellDialect.Name} command",
            "read_text" => "Reading the window",
            ActionRecipes.DaysBetween => "Counting days in Calculator",
            FileCopies.Action => "Copying files",
            "list_windows" or "get_window_state" or "list_apps" or "list_processes" or "frontmost_app" or "displays" or "cursor_position" => "Checking what is open",
            "wait" or "wait_for_app" => "Waiting",
            "screenshot" => "Looking at the screen",
            "vantage_set_clipboard" or "vantage_get_clipboard" => "Using the clipboard",
            "batch" => Batch(action, controls),
            "done" => "Finishing",
            "fail" => "Stopping",
            _ => name.Length == 0 ? "Working" : char.ToUpperInvariant(name[0]) + name[1..].Replace('_', ' '),
        };
    }

    /// <summary>True when the action sends keys, clicks or pointer moves, not only reads.</summary>
    public static bool SendsInput(AgentAction action) => action.Action.Trim().ToLowerInvariant() switch
    {
        "batch" => action.GetActionList("steps").Any(SendsInput),
        "click" or "double_click" or "right_click" or "click_xy" or "type" or "type_text" or "key" or "press_key" or "hotkey"
            or "scroll" or "scroll_xy" or "drag" or "drag_xy" or "move_mouse" or "highlight_text_span"
            or "click_element" or "click_window_xy" or "scroll_window" or "drag_window" or "set_value"
            or "type_window_text" or "press_window_key" or ActionRecipes.DaysBetween => true,
        _ => false,
    };

    private static string Batch(AgentAction action, IReadOnlyList<UiControl> controls)
    {
        var steps = action.GetActionList("steps");
        if (steps.Count == 0) return "Doing several steps";
        if (steps.Any(step => step.Action.Trim().Equals(ActionRecipes.DaysBetween, StringComparison.OrdinalIgnoreCase))) return "Counting days in Calculator";
        if (steps.Any(step => step.GetBool("read_answer", false))) return "Working out sums in Calculator";
        if (steps.Any(step => step.GetBool("save_as", false))) return "Writing a file in Notepad";
        if (steps.Count(step => step.Action.Trim().Equals("read_text", StringComparison.OrdinalIgnoreCase)) is > 0 and var pages)
            return pages == 1 ? "Opening and reading a page" : $"Opening and reading {pages} pages";
        var first = For(steps[0], controls);
        return steps.Count == 1 ? first : $"{steps.Count} steps, starting with {char.ToLowerInvariant(first[0])}{first[1..]}";
    }

    private static string Target(AgentAction action, IReadOnlyList<UiControl> controls)
    {
        if (action.GetInt("control") is { } number && number >= 0 && number < controls.Count && controls[number].Name.Trim().Length > 0)
            return $"\"{Short(controls[number].Name.Trim(), 40)}\"";
        if (action.GetString("description") is { } description && description.Trim().Length > 0)
            return Short(description.Trim(), 50);
        return string.Empty;
    }

    private static string Keys(AgentAction action)
    {
        var keys = action.GetStringList("keys");
        var combo = keys.Count > 0 ? string.Join("+", keys) : action.GetString("combo") ?? action.GetString("key") ?? string.Empty;
        return string.Join("+", combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(key => key.Length <= 1 ? key.ToUpperInvariant() : char.ToUpperInvariant(key[0]) + key[1..]));
    }

    private static string Join(string verb, string target) => target.Length == 0 ? verb : $"{verb} {target}";

    private static string Short(string text, int max) => text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";
}
