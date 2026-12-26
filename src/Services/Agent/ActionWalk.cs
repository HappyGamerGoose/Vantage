// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/ActionWalk.cs
//
// Works out where each command, program start and piece of text in an action goes.

using System.Text;
using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

/// <summary>
/// Follows an action step by step and records where each command, program
/// start and piece of typed or pasted text goes. Focus can move inside a batch,
/// so text typed after a click, a launch or Win+R is judged by where it may
/// land, not by the window that was in front when the batch began.
/// </summary>
internal static class ActionWalk
{
    public sealed record Result(List<ActionEntry> Entries, bool TouchesSelf, Dictionary<long, string> Leftovers);

    private static readonly Dictionary<string, string> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["space"] = " ", ["spacebar"] = " ", ["minus"] = "-", ["dash"] = "-", ["hyphen"] = "-", ["subtract"] = "-",
        ["period"] = ".", ["dot"] = ".", ["decimal"] = ".", ["comma"] = ",", ["slash"] = "/", ["divide"] = "/",
        ["backslash"] = "\\", ["semicolon"] = ";", ["quote"] = "'", ["apostrophe"] = "'", ["equals"] = "=",
        ["equal"] = "=", ["plus"] = "+", ["add"] = "+", ["colon"] = ":", ["tilde"] = "~", ["asterisk"] = "*",
        ["multiply"] = "*", ["star"] = "*", ["pipe"] = "|", ["ampersand"] = "&", ["dollar"] = "$", ["underscore"] = "_",
    };

    public static Result Walk(AgentAction action, StepContext context)
    {
        var steps = action.Action.Trim().Equals("batch", StringComparison.OrdinalIgnoreCase)
            ? action.GetActionList("steps")
            : new List<AgentAction> { action };

        var initial = CommandRisk.Classify(context.ForegroundProcess, context.ForegroundTitle, context.ForegroundClass, context.ForegroundPid, context);
        var target = initial;
        var commandLine = CommandRisk.KeepsLine(initial);
        var entries = new List<ActionEntry>();
        var leftovers = new Dictionary<long, string>();
        var touchesSelf = false;
        var buffer = new StringBuilder();
        var sinceEnter = new StringBuilder();
        var carried = context.PendingText ?? context.PendingFor?.Invoke(context.ForegroundHwnd);
        if (commandLine && !string.IsNullOrEmpty(carried))
        {
            buffer.Append(carried);
            sinceEnter.Append(carried);
        }
        var bufferPasted = false;
        var bufferUnchecked = false;
        var sameWindow = true;
        string? leftAtLeave = null;
        string? clipboard = null;
        var clipboardKnown = false;
        var clipboardTainted = false;

        void Flush()
        {
            if (buffer.ToString().Trim().Length > 0 || bufferUnchecked)
                entries.Add(new ActionEntry(EntryKind.Text, target, buffer.ToString(), bufferPasted, bufferUnchecked));
            buffer.Clear();
            bufferPasted = false;
            bufferUnchecked = false;
        }

        void MoveTo(InputTarget next)
        {
            Flush();
            if (sameWindow)
            {
                leftAtLeave = sinceEnter.ToString();
                sameWindow = false;
            }
            target = next;
            if (next == InputTarget.Self) touchesSelf = true;
        }

        void Type(string text)
        {
            if (target == InputTarget.Self) touchesSelf = true;
            buffer.Append(text);
            var cut = text.LastIndexOfAny(new[] { '\n', '\r' });
            if (cut >= 0) sinceEnter.Clear().Append(text[(cut + 1)..]);
            else sinceEnter.Append(text);
        }

        void Enter()
        {
            Flush();
            sinceEnter.Clear();
        }

        string? Clipboard()
        {
            if (clipboardKnown) return clipboard;
            if (clipboardTainted) return null;
            try { return context.ReadClipboard?.Invoke(); }
            catch { return null; }
        }

        void PasteHere()
        {
            if (target == InputTarget.Self) touchesSelf = true;
            var text = Clipboard();
            if (text is null && context.ReadClipboard is null && !clipboardTainted) return;
            bufferPasted = true;
            if (text is null) bufferUnchecked = true;
            else Type(text);
        }

        // Where a middle click pastes, it pastes whatever text was last selected
        // anywhere, which is not the clipboard and cannot be known here.
        void PasteSelection()
        {
            if (target == InputTarget.Self) touchesSelf = true;
            if (target is not (InputTarget.Shell or InputTarget.CommandBox or InputTarget.Unknown)) return;
            bufferPasted = true;
            bufferUnchecked = true;
        }

        InputTarget Resolve(string? windowId)
        {
            if (string.IsNullOrWhiteSpace(windowId) || context.ResolveWindow is not { } resolve) return InputTarget.Unknown;
            WindowTarget? window;
            try { window = resolve(windowId); }
            catch { window = null; }
            return window is null
                ? InputTarget.Unknown
                : CommandRisk.Classify(window.Process, window.Title, window.ClassName, window.Pid, context);
        }

        InputTarget? ResolveTitle(string? title)
        {
            if (string.IsNullOrWhiteSpace(title) || context.ResolveTitle is not { } resolve) return null;
            WindowTarget? window;
            try { window = resolve(title); }
            catch { window = null; }
            return window is null ? null : CommandRisk.Classify(window.Process, window.Title, window.ClassName, window.Pid, context);
        }

        foreach (var step in steps)
        {
            var name = step.Action.Trim().ToLowerInvariant();
            switch (name)
            {
                case ShellDialect.Action:
                {
                    var command = step.GetString("command") ?? string.Empty;
                    entries.Add(new ActionEntry(EntryKind.Command, InputTarget.Other, command, false, false));
                    if (ShellDialect.ClipboardWrite.IsMatch(command))
                    {
                        clipboardKnown = false;
                        clipboardTainted = true;
                    }
                    if (ShellDialect.OpensWindow.IsMatch(command)) MoveTo(InputTarget.Unknown);
                    break;
                }
                case "launch_app" or "launch_path":
                {
                    var launch = string.Join(" ", new[]
                        {
                            step.GetString("executable") ?? step.GetString("app") ?? step.GetString("path"),
                            step.GetString("arguments") ?? step.GetString("args"),
                        }
                        .Where(part => !string.IsNullOrWhiteSpace(part)));
                    if (launch.Length == 0) break;
                    entries.Add(new ActionEntry(EntryKind.Launch, InputTarget.Other, launch, false, false));
                    MoveTo(CommandRisk.LaunchTarget(launch, context));
                    break;
                }
                case "focus_app" or "wait_for_app":
                {
                    var title = step.GetString("title") ?? string.Empty;
                    MoveTo(ResolveTitle(title) ?? CommandRisk.TitleTarget(title));
                    break;
                }
                case "close_app" or "resize_app":
                {
                    if (ResolveTitle(step.GetString("title")) == InputTarget.Self) touchesSelf = true;
                    // Closing a window puts another one in front.
                    if (name == "close_app") MoveTo(InputTarget.Unknown);
                    break;
                }
                case "kill_process":
                {
                    var process = CommandRisk.StripExe(step.GetString("name"));
                    if (!string.IsNullOrEmpty(context.SelfProcess) && process.Equals(context.SelfProcess, StringComparison.OrdinalIgnoreCase))
                        touchesSelf = true;
                    break;
                }
                case "activate_window":
                    MoveTo(Resolve(step.GetString("window_id")));
                    break;
                case "click_element" or "click_window_xy" or "drag_window":
                {
                    var into = Resolve(step.GetString("window_id"));
                    MoveTo(into);
                    // A right click in a console pastes the clipboard.
                    var pressed = (step.GetString("button") ?? "left").Trim().ToLowerInvariant();
                    if (pressed == "right" && into is InputTarget.Shell or InputTarget.Unknown) PasteHere();
                    else if (pressed == "middle" && ShellDialect.MiddleClickPastes) PasteSelection();
                    break;
                }
                case "scroll_window" or "get_window_state":
                    if (Resolve(step.GetString("window_id")) == InputTarget.Self && name == "scroll_window") touchesSelf = true;
                    break;
                case "set_value" or "type_window_text":
                {
                    var windowId = step.GetString("window_id");
                    var into = Resolve(windowId);
                    if (into == InputTarget.Self) touchesSelf = true;
                    var text = name == "set_value" ? step.GetString("value") : step.GetString("text");
                    if (string.IsNullOrEmpty(text)) break;
                    var hwnd = CommandRisk.HandleOf(windowId);
                    // Typing adds to what that window's line already holds; setting a value replaces it.
                    var whole = name == "type_window_text" ? LineOf(hwnd) + text : text;
                    entries.Add(new ActionEntry(EntryKind.Text, into, whole, false, false));
                    if (hwnd != 0 && CommandRisk.KeepsLine(into)) leftovers[hwnd] = AfterLastLine(whole);
                    break;
                }
                case "press_window_key":
                {
                    var windowId = step.GetString("window_id");
                    var into = Resolve(windowId);
                    if (into == InputTarget.Self) touchesSelf = true;
                    var hwnd = CommandRisk.HandleOf(windowId);
                    var keys = Keys(step);
                    if (IsPaste(keys))
                    {
                        var text = Clipboard();
                        var whole = LineOf(hwnd) + (text ?? string.Empty);
                        entries.Add(new ActionEntry(EntryKind.Text, into, whole, true, text is null));
                        if (hwnd != 0 && CommandRisk.KeepsLine(into)) leftovers[hwnd] = AfterLastLine(whole);
                    }
                    else if (hwnd != 0 && keys.Count == 1 && keys[0] is "enter" or "return")
                        leftovers[hwnd] = string.Empty;
                    break;
                }
                case "type" or "type_text":
                    Type(step.GetString("text") ?? string.Empty);
                    if (step.GetBool("enter", false)) Enter();
                    break;
                case "key" or "press_key" or "hotkey":
                    if (target == InputTarget.Self) touchesSelf = true;
                    PressKeys(Keys(step));
                    break;
                case "click" or "double_click" or "click_xy" or "drag" or "drag_xy" or "highlight_text_span" or "right_click":
                {
                    if (target == InputTarget.Self) touchesSelf = true;
                    // A numbered control belongs to the window in front; a point is
                    // looked up; a described target could be anywhere on screen.
                    if (step.GetInt("control") is null)
                    {
                        var x = step.GetInt("x") ?? step.GetInt("to_x");
                        var y = step.GetInt("y") ?? step.GetInt("to_y");
                        WindowTarget? atPoint = null;
                        if (x is { } px && y is { } py && context.ResolvePoint is { } resolvePoint)
                        {
                            try { atPoint = resolvePoint(px, py); }
                            catch { atPoint = null; }
                        }
                        var next = atPoint is null
                            ? InputTarget.Unknown
                            : CommandRisk.Classify(atPoint.Process, atPoint.Title, atPoint.ClassName, atPoint.Pid, context);
                        if (next != target || next == InputTarget.Unknown) MoveTo(next);
                        if (next == InputTarget.Self) touchesSelf = true;
                    }
                    // A right click in a console pastes the clipboard.
                    if (name == "right_click" && target is InputTarget.Shell or InputTarget.Unknown) PasteHere();
                    else if (ShellDialect.MiddleClickPastes
                             && (step.GetString("button") ?? "").Trim().Equals("middle", StringComparison.OrdinalIgnoreCase)) PasteSelection();
                    break;
                }
                case "scroll" or "scroll_xy" or "move_mouse":
                    if (target == InputTarget.Self) touchesSelf = true;
                    break;
                case "vantage_set_clipboard":
                    clipboard = step.GetString("text") ?? string.Empty;
                    clipboardKnown = true;
                    clipboardTainted = false;
                    break;
            }
        }
        Flush();

        if (commandLine && context.ForegroundHwnd != 0)
            leftovers[context.ForegroundHwnd] = (sameWindow ? sinceEnter.ToString() : leftAtLeave) ?? string.Empty;
        return new Result(entries, touchesSelf, leftovers);

        // What a window's line holds so far: from earlier in this action, or from an earlier turn.
        string LineOf(long hwnd)
        {
            if (hwnd == 0) return string.Empty;
            if (leftovers.TryGetValue(hwnd, out var now)) return now;
            if (hwnd == context.ForegroundHwnd && commandLine) return string.Empty;
            try { return context.PendingFor?.Invoke(hwnd) ?? string.Empty; }
            catch { return string.Empty; }
        }

        static string AfterLastLine(string text)
        {
            var cut = text.LastIndexOfAny(new[] { '\n', '\r' });
            return cut >= 0 ? text[(cut + 1)..] : text;
        }

        void PressKeys(List<string> keys)
        {
            if (keys.Count == 0) return;
            var leaf = keys[^1];
            var mods = keys.Take(keys.Count - 1).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var ctrl = mods.Contains("ctrl");
            var alt = mods.Contains("alt");
            var win = mods.Contains("win") || mods.Contains("windows") || mods.Contains("meta") || mods.Contains("cmd") || mods.Contains("super") || mods.Contains("lwin");

            if (ShellDialect.PressesEnter(target, mods, leaf))
            {
                Enter();
                return;
            }
            if (ShellDialect.WindowFor(mods, leaf) is { } opened)
            {
                MoveTo(opened);
                return;
            }
            if (keys.Count == 1 && leaf is "win" or "windows" or "lwin" or "rwin" or "meta" or "super")
            {
                MoveTo(InputTarget.CommandBox);
                return;
            }
            if (win)
            {
                MoveTo(leaf switch
                {
                    "r" or "s" or "q" => InputTarget.CommandBox,
                    "e" => InputTarget.Explorer,
                    _ => InputTarget.Unknown,
                });
                return;
            }
            if (ctrl && leaf is "esc" or "escape")
            {
                MoveTo(InputTarget.CommandBox);
                return;
            }
            if (alt && leaf is "tab" or "esc" or "escape" or "f4")
            {
                MoveTo(InputTarget.Unknown);
                return;
            }
            if (IsPaste(keys))
            {
                PasteHere();
                return;
            }
            // Copying puts something on the clipboard that cannot be read until it is there.
            if ((ctrl && leaf is "c" or "x" or "insert") || (mods.Contains("shift") && leaf is "delete" or "del"))
            {
                clipboardKnown = false;
                clipboardTainted = true;
                return;
            }
            // "control" is a key of its own only where another one copies and pastes.
            if (ctrl || alt || mods.Contains("control")) return;
            switch (leaf)
            {
                case "enter" or "return":
                    Enter();
                    return;
                case "backspace" or "back":
                    if (buffer.Length > 0) buffer.Length--;
                    if (sinceEnter.Length > 0) sinceEnter.Length--;
                    return;
                case "esc" or "escape":
                    // Escape clears a console's line and closes the Run box.
                    if (target == InputTarget.CommandBox) MoveTo(InputTarget.Unknown);
                    else if (target == InputTarget.Shell)
                    {
                        buffer.Clear();
                        sinceEnter.Clear();
                    }
                    return;
            }
            if (leaf.Length == 1) Type(leaf);
            else if (NamedKeys.TryGetValue(leaf, out var typed)) Type(typed);
        }
    }

    private static bool IsPaste(List<string> keys)
    {
        if (keys.Count < 2) return false;
        var leaf = keys[^1];
        var mods = keys.Take(keys.Count - 1).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (leaf == "v" && mods.Contains("ctrl"))
               || (leaf is "insert" or "ins" && mods.Contains("shift"));
    }

    // The keys of a key, press_key or press_window_key step, lowercased and by the names Chord explains.
    internal static List<string> Keys(AgentAction step)
    {
        var raw = step.GetStringList("keys");
        if (raw.Count == 0)
        {
            var combo = step.GetString("combo") ?? step.GetString("key") ?? string.Empty;
            if (combo.Length > 0) raw = new List<string> { combo };
        }
        var keys = new List<string>();
        foreach (var part in raw)
        {
            if (part == "+") { keys.Add("+"); continue; }
            keys.AddRange(part.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(key => key.Length == 1 ? key : ShellDialect.Canonical(key.ToLowerInvariant())));
        }
        return keys;
    }
}
