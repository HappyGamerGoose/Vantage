// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/IrreversibleStep.cs
//
// Some steps cannot be taken back: sending a message, posting, submitting a
// form, paying, or deleting something for good. Vantage asks before risky
// steps the task never mentions, but one the task does ask for went straight
// through, so a message with the wrong recipient or half its text was gone
// before the user could see it. Before such a step Vantage now waits a few
// seconds with a countdown on screen, and goes ahead unless the user stops it
// or uses the mouse or keyboard.
//
// This recognises those steps from the name of the button clicked, the keys
// pressed in a mail or chat app, or the command run. A step it misses still
// runs as before; one it flags by mistake only costs the countdown.

using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal static class IrreversibleStep
{
    public const int HoldSeconds = 3;

    private static Regex R(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Whole button names, after Normalize. "Send to", "Sent Items" or "Post
    // office" are not these buttons, so only the whole name counts.
    private static readonly Regex FinalButton = R(
        @"^(?:send(?: (?:now|it|this|message|email|e-mail|mail|reply|invite|invitation|request|money|payment))?" +
        @"|post(?: (?:now|it|reply|comment))?|publish(?: (?:now|post|page|changes))?|tweet|reply all and send" +
        @"|submit(?: (?:now|form|application|order|request|payment|answers|review))?|apply now|send application" +
        @"|place (?:order|your order)|buy(?: now)?|pay(?: now)?|purchase|confirm (?:purchase|order|payment)|complete (?:purchase|order|payment)" +
        @"|delete (?:permanently|forever|for good)|permanently delete|empty (?:the )?(?:recycle bin|bin|trash))$");

    private static readonly Regex Shortcut = R(@"\s*(?:\([^)]*\)|(?:ctrl|alt|shift)\+\S+)\s*$");
    private static readonly Regex Spaces = R(@"\s+");
    private static readonly Regex TrailingButton = R(@"\s+(?:button|icon|link)$");
    private static readonly Regex Quoted = R(@"[""“'‘]([^""”'’]{1,40})[""”'’]");
    private static readonly Regex Leading = R(
        @"^(?:click\s+)?(?:on\s+)?(?:the\s+)?(?:(?:blue|green|red|primary|big|large|main|final|bottom|top)\s+)*" +
        @"(?<label>\w[\w\s-]{0,30}?)\s+(?:button|icon|link|arrow)\b");
    private static readonly Regex Anywhere = R(@"(?<![\w-])(?<label>send|post|publish|submit|tweet)\s+(?:button|icon|arrow)\b");
    private static readonly Regex MailTitle = R(@"\b(?:gmail|outlook|yahoo mail|proton ?mail|zoho mail|icloud mail|inbox|compose|new message)\b");
    private static readonly Regex ChatTitle = R(@"\b(?:whatsapp|messenger|slack|discord|teams|telegram|signal|google chat|chat|messages)\b");

    private static readonly HashSet<string> MailApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "outlook", "olk", "thunderbird", "hxoutlook", "mailspring", "mailbird", "claws-mail", "betterbird",
    };

    private static readonly HashSet<string> ChatApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "teams", "ms-teams", "slack", "discord", "whatsapp", "whatsapp.root", "telegram", "signal",
        "messenger", "skype", "element", "zoom", "wechat", "line", "viber",
        "discordcanary", "vesktop", "pidgin", "hexchat", "gajim",
    };

    /// <summary>
    /// What the action would do that cannot be undone, worded to follow "About
    /// to", or null. <paramref name="elementName"/> names an element from the
    /// last window observation; <paramref name="typedBefore"/> says whether the
    /// last action left text typed, so an Enter in a chat app would send it.
    /// <paramref name="windowOf"/> finds the window a window_id names, since the
    /// window tools can type into a window that is not in front.
    /// </summary>
    public static string? Find(
        AgentAction action,
        IReadOnlyList<UiControl> controls,
        Func<string?, string?, int?, string?>? elementName,
        string? foregroundProcess,
        string? foregroundTitle,
        bool typedBefore,
        Func<string, WindowTarget?>? windowOf = null)
    {
        var inFront = KindOf(foregroundProcess, foregroundTitle);
        var typed = typedBefore;
        foreach (var step in Steps(action))
        {
            var name = step.Action.Trim().ToLowerInvariant();
            WindowTarget? scoped = null;
            if (step.GetString("window_id") is { Length: > 0 } windowId && windowOf is not null)
            {
                try { scoped = windowOf(windowId); }
                catch { scoped = null; }
            }
            var (mail, chat, files) = scoped is null ? inFront : KindOf(scoped.Process, scoped.Title);
            switch (name)
            {
                case "click" or "double_click" or "click_xy" or "click_element" or "click_window_xy":
                {
                    if (!(step.GetString("button") ?? "left").Equals("left", StringComparison.OrdinalIgnoreCase)) break;
                    foreach (var label in Labels(step, name, controls, elementName))
                    {
                        if (FinalButton.IsMatch(label)) return $"click \"{label}\"";
                    }
                    typed = false;
                    break;
                }
                case "type" or "type_text" or "type_window_text" or "set_value":
                {
                    var text = step.GetString("text") ?? step.GetString("value") ?? string.Empty;
                    var enter = step.GetBool("enter", false);
                    // A line break in typed text is pressed as Enter, which sends a chat message.
                    if (chat && name != "set_value" && (enter || HasLineBreak(text)) && (typed || text.Trim().Length > 0))
                        return "send the message";
                    if (text.Length > 0 || enter) typed = LeftTyped(text, enter, name);
                    break;
                }
                case "key" or "press_key" or "hotkey" or "press_window_key":
                {
                    var (modifiers, leaf) = Keys(step);
                    if (IsPaste(modifiers, leaf))
                    {
                        typed = true;
                        break;
                    }
                    var combo = string.Join("+", modifiers.Append(leaf));
                    if ((files || mail) && ShellDialect.DeletesForGood.Contains(combo)) return $"delete for good ({Chord.Pretty(combo)})";
                    if (mail && ShellDialect.SendsMessage.Contains(combo)) return $"send the message ({Chord.Pretty(combo)})";
                    if (chat && typed && combo is "enter" or "ctrl+enter") return $"send the message ({Chord.Pretty(combo)})";
                    // Shift+Enter starts a new line in a chat box; the text is still there.
                    if (combo != "shift+enter") typed = false;
                    break;
                }
                case ShellDialect.Action:
                    if (ShellDialect.SendsMail.IsMatch(step.GetString("command") ?? string.Empty)) return "send an email";
                    break;
            }
        }
        return null;
    }

    /// <summary>
    /// True when text is left typed but not entered after the action, as a chat
    /// message waits for Enter. <paramref name="typedBefore"/> is the state before
    /// it: steps that only look or scroll leave it as it was.
    /// </summary>
    public static bool LeavesTyped(AgentAction action, bool typedBefore = false)
    {
        var typed = typedBefore;
        foreach (var step in Steps(action))
        {
            var name = step.Action.Trim().ToLowerInvariant();
            switch (name)
            {
                case "type" or "type_text" or "type_window_text" or "set_value":
                {
                    var text = step.GetString("text") ?? step.GetString("value") ?? string.Empty;
                    var enter = step.GetBool("enter", false);
                    if (text.Length > 0 || enter) typed = LeftTyped(text, enter, name);
                    break;
                }
                case "key" or "press_key" or "hotkey" or "press_window_key":
                {
                    var (modifiers, leaf) = Keys(step);
                    if (IsPaste(modifiers, leaf)) typed = true;
                    else if (string.Join("+", modifiers.Append(leaf)) != "shift+enter") typed = false;
                    break;
                }
                case "click" or "double_click" or "right_click" or "click_xy" or "click_element" or "click_window_xy":
                    typed = false;
                    break;
            }
        }
        return typed;
    }

    private static (bool Mail, bool Chat, bool Files) KindOf(string? processName, string? windowTitle)
    {
        var process = Path.GetFileName((processName ?? string.Empty).Trim());
        if (process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) process = process[..^4];
        var browser = BrowserPolicy.IsBrowserProcess(process);
        var title = windowTitle ?? string.Empty;
        return (
            MailApps.Contains(process) || (browser && MailTitle.IsMatch(title)),
            ChatApps.Contains(process) || (browser && ChatTitle.IsMatch(title)),
            ShellDialect.FileManagers.Contains(process));
    }

    private static readonly char[] LineBreaks = { '\n', '\r' };

    private static bool HasLineBreak(string text) => text.IndexOfAny(LineBreaks) >= 0;

    // Typed text presses Enter at each line break, so only what follows the last one is left waiting.
    private static bool LeftTyped(string text, bool enter, string name)
    {
        if (enter) return false;
        if (name == "set_value") return text.Length > 0;
        var lastBreak = text.LastIndexOfAny(LineBreaks);
        return text.Length - lastBreak - 1 > 0;
    }

    internal static IEnumerable<AgentAction> Steps(AgentAction action) =>
        action.Action.Trim().Equals("batch", StringComparison.OrdinalIgnoreCase)
            ? action.GetActionList("steps")
            : new[] { action };

    internal static IEnumerable<string> Labels(AgentAction step, string name, IReadOnlyList<UiControl> controls, Func<string?, string?, int?, string?>? elementName)
    {
        if (step.GetInt("control") is { } number && number >= 0 && number < controls.Count
            && controls[number].Role is var role && !role.Equals("edit", StringComparison.OrdinalIgnoreCase) && !role.Equals("text", StringComparison.OrdinalIgnoreCase))
            yield return Normalize(controls[number].Name);
        if (name == "click_element" && elementName?.Invoke(step.GetString("window_id"), step.GetString("observation_id"), step.GetInt("element_index")) is { } element)
            yield return Normalize(element);
        if (step.GetString("description") is { Length: > 0 } description)
        {
            foreach (Match quoted in Quoted.Matches(description)) yield return Normalize(quoted.Groups[1].Value);
            if (Leading.Match(description) is { Success: true } leading) yield return Normalize(leading.Groups["label"].Value);
            if (Anywhere.Match(description) is { Success: true } anywhere) yield return Normalize(anywhere.Groups["label"].Value);
            yield return Normalize(description);
        }
    }

    internal static string Normalize(string label)
    {
        var text = Spaces.Replace(label, " ").Trim();
        text = Shortcut.Replace(text, string.Empty);
        text = text.Trim().TrimEnd('.', '…', '!', ':').Trim().Trim('"', '\'', '“', '”', '‘', '’').Trim();
        return TrailingButton.Replace(text, string.Empty);
    }

    /// <summary>True for Enter pressed on its own.</summary>
    internal static bool IsPlainEnter(AgentAction step) =>
        step.Action.Trim().ToLowerInvariant() is "key" or "press_key" or "hotkey" && Keys(step) is ({ Count: 0 }, "enter" or "return");

    private static (List<string> Modifiers, string Leaf) Keys(AgentAction step)
    {
        var raw = step.GetStringList("keys");
        if (raw.Count == 0)
        {
            var combo = step.GetString("combo") ?? step.GetString("key") ?? string.Empty;
            if (combo.Length > 0) raw = new List<string> { combo };
        }
        var keys = raw
            .SelectMany(part => part == "+" ? new[] { "+" } : part.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(key => ShellDialect.Canonical(key.ToLowerInvariant()) switch
            {
                "return" => "enter",
                "del" => "delete",
                "menu" or "option" => "alt",
                var other => other,
            })
            .ToList();
        if (keys.Count == 0) return (new List<string>(), string.Empty);
        var modifiers = keys.Take(keys.Count - 1).Distinct().OrderBy(Order).ToList();
        return (modifiers, keys[^1]);

        static int Order(string key) => key switch { "ctrl" => 0, "alt" => 1, "shift" => 2, _ => 3 };
    }

    private static bool IsPaste(List<string> modifiers, string leaf) =>
        (leaf == "v" && modifiers.SequenceEqual(new[] { "ctrl" })) || (leaf == "insert" && modifiers.SequenceEqual(new[] { "shift" }));
}
