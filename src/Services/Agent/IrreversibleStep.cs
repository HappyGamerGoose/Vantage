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
    private static readonly Regex SendsMail = R(@"(?<![\w-])(?:Send-MailMessage|Send-MgUserMail(?:Message)?)(?![\w-])");
    private static readonly Regex MailTitle = R(@"\b(?:gmail|outlook|yahoo mail|proton ?mail|zoho mail|icloud mail|inbox|compose|new message)\b");
    private static readonly Regex ChatTitle = R(@"\b(?:whatsapp|messenger|slack|discord|teams|telegram|signal|google chat|chat|messages)\b");

    private static readonly HashSet<string> MailApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "outlook", "olk", "thunderbird", "hxoutlook", "mailspring", "mailbird",
    };

    private static readonly HashSet<string> ChatApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "teams", "ms-teams", "slack", "discord", "whatsapp", "whatsapp.root", "telegram", "signal",
        "messenger", "skype", "element", "zoom", "wechat", "line", "viber",
    };

    /// <summary>
    /// What the action would do that cannot be undone, worded to follow "About
    /// to", or null. <paramref name="elementName"/> names an element from the
    /// last window observation; <paramref name="typedBefore"/> says whether the
    /// last action left text typed, so an Enter in a chat app would send it.
    /// </summary>
    public static string? Find(
        AgentAction action,
        IReadOnlyList<UiControl> controls,
        Func<string?, string?, int?, string?>? elementName,
        string? foregroundProcess,
        string? foregroundTitle,
        bool typedBefore)
    {
        var process = Path.GetFileNameWithoutExtension(foregroundProcess ?? string.Empty);
        var browser = BrowserPolicy.IsBrowserProcess(process);
        var title = foregroundTitle ?? string.Empty;
        var mail = MailApps.Contains(process) || (browser && MailTitle.IsMatch(title));
        var chat = ChatApps.Contains(process) || (browser && ChatTitle.IsMatch(title));
        var files = process.Equals("explorer", StringComparison.OrdinalIgnoreCase);

        var typed = typedBefore;
        foreach (var step in Steps(action))
        {
            var name = step.Action.Trim().ToLowerInvariant();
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
                    if (step.GetBool("enter", false) && chat && text.Length > 0)
                        return "send the message";
                    typed = text.Length > 0 && !step.GetBool("enter", false);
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
                    if (combo == "shift+delete" && (files || mail)) return "delete for good (Shift+Delete)";
                    if (mail && combo is "ctrl+enter" or "alt+s") return $"send the message ({Pretty(combo)})";
                    if (chat && typed && combo is "enter" or "ctrl+enter") return $"send the message ({Pretty(combo)})";
                    // Shift+Enter starts a new line in a chat box; the text is still there.
                    if (combo != "shift+enter") typed = false;
                    break;
                }
                case "run_powershell":
                    if (SendsMail.IsMatch(step.GetString("command") ?? string.Empty)) return "send an email";
                    break;
            }
        }
        return null;
    }

    /// <summary>True when the action ends with text typed but not entered, as a chat message waits for Enter.</summary>
    public static bool LeavesTyped(AgentAction action)
    {
        var typed = false;
        foreach (var step in Steps(action))
        {
            switch (step.Action.Trim().ToLowerInvariant())
            {
                case "type" or "type_text" or "type_window_text" or "set_value":
                    typed = (step.GetString("text") ?? step.GetString("value") ?? string.Empty).Length > 0 && !step.GetBool("enter", false);
                    break;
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

    private static IEnumerable<AgentAction> Steps(AgentAction action) =>
        action.Action.Trim().Equals("batch", StringComparison.OrdinalIgnoreCase)
            ? action.GetActionList("steps")
            : new[] { action };

    private static IEnumerable<string> Labels(AgentAction step, string name, IReadOnlyList<UiControl> controls, Func<string?, string?, int?, string?>? elementName)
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
            .Select(key => key.ToLowerInvariant() switch
            {
                "control" => "ctrl",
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

    private static string Pretty(string combo) =>
        string.Join("+", combo.Split('+').Select(key => key.Length == 1 ? key.ToUpperInvariant() : char.ToUpperInvariant(key[0]) + key[1..]));
}
