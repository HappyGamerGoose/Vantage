// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/PlainStep.cs
//
// Which replies need no long thinking. A model that thinks out of sight spent a quarter
// of one run, 180 of 705 seconds, on it in the replies that came after a click, a key or
// a launch that had worked. What it reads, works out and writes down is left to think
// about, and so is anything that went wrong.

namespace Vantage.Services.Agent;

internal static class PlainStep
{
    private static readonly HashSet<string> Plain = new(StringComparer.OrdinalIgnoreCase)
    {
        "click", "double_click", "right_click", "click_xy", "click_element", "click_window_xy",
        "key", "press_key", "press_window_key", "launch_app", "focus_app", "activate_window",
        "close_app", "resize_app", "scroll", "scroll_xy", "scroll_window", "move_mouse", "wait", "wait_for_app",
        "list_windows", "screenshot", "vantage_set_clipboard",
    };

    /// <summary>Whether an action only moves about on the screen, and brings nothing to weigh up.</summary>
    public static bool Is(AgentAction action) =>
        action.Action.Trim().Equals("batch", StringComparison.OrdinalIgnoreCase)
            ? action.GetActionList("steps") is { Count: > 0 } steps && steps.All(step => Plain.Contains(step.Action.Trim()))
            : Plain.Contains(action.Action.Trim());
}
