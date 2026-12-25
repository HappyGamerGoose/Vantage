// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/MissingApps.cs
//
// Apps a run found not to be installed, and steps that would install one. A run
// was asked to draw in Paint on a PC without it: it spent 150 steps starting
// mspaint by name, by path, from the Run box, from the Start menu and from
// PowerShell, told only "launch failed" each time, and then installed it from
// the Microsoft Store without a word to the user.

using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

/// <summary>What a look for an app that did not start turned up.</summary>
/// <param name="Missing">Nothing here answers to the name.</param>
/// <param name="Similar">Installed apps with a name like it, with how to start each when that is known.</param>
public sealed record LaunchMiss(bool Missing, IReadOnlyList<string> Similar);

internal sealed class MissingApps
{
    private static Regex R(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex Address = R(@"^[a-z][a-z0-9+.-]+:(?!\\)");
    private static readonly Regex Program = R(@"\.(?:exe|com|app|desktop|appimage)$");
    private static readonly Regex Argument = R(@"^(?:[-/""'~]|[a-z]:[\\/]|\S*[\\/:])");

    // One app under several names.
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mspaint"] = "paint", ["pbrush"] = "paint", ["ms paint"] = "paint", ["microsoft paint"] = "paint",
        ["calc"] = "calculator", ["winword"] = "word", ["microsoft word"] = "word", ["microsoft excel"] = "excel",
        ["powerpnt"] = "powerpoint", ["microsoft powerpoint"] = "powerpoint", ["google chrome"] = "chrome", ["msedge"] = "edge", ["microsoft edge"] = "edge",
    };

    // Ways a command starts a program: named first, or handed to something that starts it.
    private const string ProgramNamed = @"(?:""(?<app>[^""\n]+)""|'(?<app>[^'\n]+)'|(?<app>[^\s""';|&]+))";
    private static readonly Regex[] Starts =
    {
        R(@"(?:^|[;|&\n])\s*(?:&\s*)?" + ProgramNamed),
        R(@"(?<![\w-])(?:Start-Process|saps|start|Invoke-Item|ii|explorer(?:\.exe)?)\s+(?:-FilePath\s+|""""\s+)?" + ProgramNamed),
    };

    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The names as they were asked for, to tell the user at the end.</summary>
    public IReadOnlyCollection<string> Names => _names.Values;

    /// <summary>The app a launch target names, without folder, extension or arguments, or "" for an address or a document.</summary>
    internal static string Key(string target)
    {
        var text = target.Trim();
        if (text.Length == 0 || Address.IsMatch(text)) return string.Empty;
        // "mspaint C:\a.png" names mspaint; "Paint 3D" is one name.
        if (text[0] is '"' or '\'')
        {
            var close = text.IndexOf(text[0], 1);
            text = close > 0 ? text[1..close] : text[1..];
        }
        else if (text.IndexOf(' ') is var space and > 0 && Argument.IsMatch(text[(space + 1)..].TrimStart()) && text[..space].IndexOfAny(['\\', '/']) < 0)
        {
            text = text[..space];
        }
        var isPath = text.IndexOfAny(['\\', '/']) >= 0;
        if (isPath && !Program.IsMatch(text)) return string.Empty;
        var name = text[(text.LastIndexOfAny(['\\', '/']) + 1)..];
        name = Program.Replace(name, string.Empty).Trim();
        return Aliases.GetValueOrDefault(name, name).ToLowerInvariant();
    }

    /// <summary>True when the target is a file, folder or program by its path rather than an app by its name.</summary>
    internal static bool IsPath(string target) => target.IndexOfAny(['\\', '/']) >= 0;

    public void Add(string target)
    {
        // A path that is not there says nothing about the app: it may be somewhere else.
        // One being installed can turn up at any moment, so it is looked for each time.
        if (!_installing && !IsPath(target) && Key(target) is { Length: > 0 } key) _names.TryAdd(key, target.Trim().Trim('"', '\''));
    }

    public bool Knows(string target) => Key(target) is { Length: > 0 } key && _names.ContainsKey(key);

    /// <summary>The missing app one of these steps would start, by any route, or null.</summary>
    public string? StartedBy(IEnumerable<ActionEntry> entries)
    {
        if (_names.Count == 0) return null;
        foreach (var entry in entries)
        {
            var targets = entry switch
            {
                { Kind: EntryKind.Launch } or { Kind: EntryKind.Text, Target: InputTarget.CommandBox } => new[] { entry.Text },
                { Kind: EntryKind.Command } or { Kind: EntryKind.Text, Target: InputTarget.Shell } =>
                    Starts.SelectMany(pattern => pattern.Matches(entry.Text)).Select(match => match.Groups["app"].Value).ToArray(),
                _ => Array.Empty<string>(),
            };
            foreach (var target in targets)
                if (Key(target) is { Length: > 0 } key && _names.TryGetValue(key, out var name)) return name;
        }
        return null;
    }

    /// <summary>The run has started to install something, so an app that was missing may be here now or in a while.</summary>
    public void InstallStarted()
    {
        _installing = true;
        _names.Clear();
    }

    private bool _installing;

    private const string WhatNow =
        "Do not look for it another way, and do not install it or use another app in its place unless the task says so. " +
        "Carry on with the parts of the task that do not need it and list the rest in not_done, or send `fail` if nothing is left.";

    private static readonly Regex TextFile = R(@"^(?:[a-z]:|\\)[\\/][^"":\n]*\.(?:csv|tsv|txt|md|log|json|xml|ini|ya?ml)$");

    /// <summary>
    /// Another way to see a text file whose app does not show it. Opening a table
    /// started LibreOffice in the middle of its own update, and it was launched
    /// twice more to the same end.
    /// </summary>
    internal static string ReadAsText(string target) =>
        TextFile.IsMatch(target.Trim().Trim('"', '\'')) ? $" Do not launch it again. To see what is in it, launch notepad.exe \"{target.Trim().Trim('"', '\'')}\"." : string.Empty;

    /// <summary>What a launch that did not work tells the model.</summary>
    public static string Explain(string target, LaunchMiss miss)
    {
        var name = target.Trim().Trim('"', '\'');
        if (!miss.Missing)
            return $"launch failed for {name}: it is on this {ShellDialect.Computer}, but it did not start." +
                (IsPath(name) && !Program.IsMatch(name) ? " The app that opens such files may be missing, or busy updating itself." : string.Empty) + ReadAsText(name);
        var similar = miss.Similar.Count == 0 ? string.Empty
            : $" Installed apps with a similar name: {string.Join("; ", miss.Similar)}. Start one only if it is the app the task means.";
        if (IsPath(name))
            return $"launch failed: there is no file, folder or app at {name}.{similar}" + (similar.Length == 0 ? " Start an app by its name instead of a path." : string.Empty);
        return $"launch failed: \"{name}\" is not installed on this {ShellDialect.Computer}. Vantage looked through all its apps.{similar} {WhatNow}";
    }

    public static string Refusal(string name) =>
        $"NOT DONE: nothing was started. \"{name}\" is not installed on this {ShellDialect.Computer}, which Vantage has already checked. {WhatNow}";

    /// <summary>What the user is told at the end of the run, or null.</summary>
    public string? Notice() => _names.Count == 0 ? null
        : $"Not installed on this {ShellDialect.Computer}: {string.Join(", ", _names.Values)}.";
}

/// <summary>
/// Steps that install software. The user is asked first, even when they turned
/// the questions about risky commands off, unless the task itself says to
/// install or download something.
/// </summary>
internal static class SoftwareInstall
{
    private static Regex R(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex Store = R(
        @"\b(?:microsoft store|software (?:center|centre|manager))\b");

    // Whole button names. In a store, Get and Free install too.
    private static readonly Regex StoreButton = R(@"^(?:get|install|free|download|re-?download|get in store app|(?:get|install) [^,.]{1,40}|free trial|start trial)$");
    private static readonly Regex AnyButton = R(@"^install(?: (?:now|anyway|app))?$");

    private static readonly Regex Asks = R(@"\b(?:re)?install(?:ing|ed)?\b|\bdownload(?:ing)?\b|\bfrom the (?:microsoft |app )*store\b|\bset ?up\b");
    private static readonly Regex Forbids = R(@"\b(?:do not|don['’]?t|never|without|not)\s+(?:\w+\s+){0,3}(?:install|download)");

    /// <summary>True when the task itself says to install or download something.</summary>
    public static bool AskedFor(string? goal) => goal is not null && Asks.IsMatch(goal) && !Forbids.IsMatch(goal);

    /// <summary>The click that would install something, worded for the question to the user, or null.</summary>
    public static RiskyStepInfo? Click(
        AgentAction action,
        IReadOnlyList<UiControl> controls,
        Func<string?, string?, int?, string?>? elementName,
        string? foregroundTitle,
        Func<string, WindowTarget?>? windowOf = null)
    {
        foreach (var step in IrreversibleStep.Steps(action))
        {
            var name = step.Action.Trim().ToLowerInvariant();
            if (name is not ("click" or "double_click" or "click_xy" or "click_element" or "click_window_xy")) continue;
            var title = foregroundTitle ?? string.Empty;
            if (step.GetString("window_id") is { Length: > 0 } windowId && windowOf is not null)
            {
                try { title = windowOf(windowId)?.Title ?? title; }
                catch { /* the window in front has to do */ }
            }
            var button = Store.IsMatch(FactLedger.PageLabel(title)) ? StoreButton : AnyButton;
            foreach (var label in IrreversibleStep.Labels(step, name, controls, elementName))
                if (button.IsMatch(label))
                    return new RiskyStepInfo("Click this button", $"\"{label}\" in {FactLedger.PageLabel(title)}", new List<string> { CommandRisk.SoftwareReason }, false);
        }
        return null;
    }
}
