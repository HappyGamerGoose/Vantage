// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/ShellDialect.cs
//
// What the agent needs to know about this system's shell and desktop.

using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal static class ShellDialect
{
    /// <summary>The action that runs a command.</summary>
    public const string Action = "run_powershell";

    /// <summary>What to call the system.</summary>
    public const string SystemName = "Windows";

    /// <summary>What to call the computer.</summary>
    public const string Computer = "PC";

    /// <summary>Why no desktop task can run in this session, for the user, or null when one can.</summary>
    public static string? DesktopProblem() => null;

    /// <summary>The shortest name a listed control can have.</summary>
    public const int ShortestControlName = 2;

    /// <summary>What to call the shell.</summary>
    public const string Name = "PowerShell";

    /// <summary>A whole path, as an example for the model. Escaped once, as the prompt shows it.</summary>
    public const string ExamplePath = @"C:\Users\Name\Documents\notes.txt";

    /// <summary>Where the logs are, for a message to the user.</summary>
    public const string DiagnosticLog = @"%LOCALAPPDATA%\Vantage\_diag.log";

    public const string TextEditor = "Notepad";
    public const string CalculatorName = "the Windows Calculator";

    /// <summary>A middle click pastes the last selected text on some desktops, not here.</summary>
    public const bool MiddleClickPastes = false;

    public static readonly Regex ClipboardWrite = new(
        @"Set-Clipboard|(?<![\w-])scb(?![\w-])|(?<![\w-])clip(?:\.exe)?(?![\w-])|Clipboard\]::SetText",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly Regex OpensWindow = new(
        @"Start-Process|(?<![\w-])(?:saps|start|ii|Invoke-Item|explorer)(?![\w-])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly string[] BrowserProcesses = { "msedge", "chrome", "firefox", "brave", "opera", "vivaldi" };

    /// <summary>The key that copies, pastes and saves, as a step names it and as the user knows it.</summary>
    public const string MainKey = "ctrl";
    public const string MainKeyName = "Ctrl";

    /// <summary>A key, lowercased, by the name the shared code knows it by.</summary>
    public static string Canonical(string key) => key == "control" ? "ctrl" : key;

    /// <summary>Shortcuts that delete without the Recycle Bin, and that send a message being written.</summary>
    public static readonly HashSet<string> DeletesForGood = new(StringComparer.Ordinal) { "shift+delete" };
    public static readonly HashSet<string> SendsMessage = new(StringComparer.Ordinal) { "ctrl+enter", "alt+s" };

    /// <summary>True for a shortcut that runs the line a shell holds, as Enter does.</summary>
    public static bool PressesEnter(InputTarget target, IReadOnlySet<string> held, string leaf) =>
        target == InputTarget.Shell && held.Count == 1 && held.Contains("ctrl") && leaf is "j" or "m";

    /// <summary>The window a shortcut opens, where it differs from the ones ActionWalk knows.</summary>
    public static InputTarget? WindowFor(IReadOnlySet<string> held, string leaf) => null;

    /// <summary>What starts a command's result line and its output note.</summary>
    public const string ResultPrefix = "pwsh";

    /// <summary>What it means that a command printed nothing, or null when it was not meant to print.</summary>
    public static string? NothingPrinted(string command)
    {
        var plain = QuotedText.Replace(command, "\"\"");
        if (!Lists.IsMatch(plain) || WritesFile.IsMatch(plain) || Silent.IsMatch(plain)) return null;
        return Narrowed.IsMatch(plain) ? "it printed nothing, so nothing there matches" : "it printed nothing, so that folder is empty";
    }

    private static readonly Regex Lists = new(@"(?:^|[\r\n;|{(])\s*(?:Get-ChildItem|gci|dir|ls)(?![\w-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Silent = new(@"\b(?:Out-Null|Remove-Item|Move-Item|Copy-Item|Rename-Item|ForEach-Object|SilentlyContinue)\b|=\s*\(?\s*(?:Get-ChildItem|gci|dir|ls)(?![\w-])|\$null\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Narrowed = new(@"\s-(?:Filter|Include|Exclude|File|Directory)\b|\bWhere(?:-Object)?\b|\|\s*\?|[*?]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>What opens the text editor.</summary>
    public const string TextEditorCommand = "notepad";

    /// <summary>What opens the system settings.</summary>
    public const string SettingsApp = "ms-settings:";

    public static readonly HashSet<string> FileManagers = new(StringComparer.OrdinalIgnoreCase) { "explorer" };

    public static readonly Regex SendsMail = new(
        @"(?<![\w-])(?:Send-MailMessage|Send-MgUserMail(?:Message)?)(?![\w-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>The file a window title names, and whether it has unsaved changes.</summary>
    public static readonly Regex FileTitle = new(@"^(?<unsaved>\*?)(?<name>[^\\/:*?""<>|]+\.\w{1,8})\s+-\s+", RegexOptions.Compiled);

    public static bool SetsClipboard(string command) => command.Contains("Set-Clipboard", StringComparison.OrdinalIgnoreCase);

    /// <summary>The instructions as this system needs them. They are written for Windows.</summary>
    public static string Localize(string instructions) => instructions;

    /// <summary>What reads the calculator's answer.</summary>
    public const string CalculatorRead = "{\"action\":\"read_text\",\"find\":\"Display\"}";

    public static bool IsCalculator(string title) => title.Contains("calculator", StringComparison.OrdinalIgnoreCase);

    /// <summary>The size of a picture that is not a PNG or JPEG, or zeros.</summary>
    public static (int Width, int Height) ImageSize(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            using var image = System.Drawing.Image.FromStream(stream, false, false);
            return (image.Width, image.Height);
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>A command that puts text into a file or the clipboard.</summary>
    public static readonly Regex WritesText = new(
        @"\b(?:Set-Content|Add-Content|Out-File|Set-Clipboard|WriteAllText|WriteAllLines|AppendAllText)\b|New-Item\b.*-Value\b|(?<![\d&])>{1,2}\s*[\w""'$\\.]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // "Use Notepad to save", "in Notepad, type": Notepad is the tool. "Close Notepad" alone is not.
    public static readonly Regex EditorAsTool = new(
        @"\b(?:use|using|with|in|via|through)\s+(?:the\s+)?(?:windows\s+)?notepad\b|\bnotepad\s+to\s+(?:save|write|create|type|make)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Text inside quotes is a value, not a command: "a -> b" redirects nothing.
    public static readonly Regex QuotedText = new(
        @"'(?:[^']|'')*'|""(?:[^""`]|`.)*""",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    public static readonly Regex WritesFile = new(
        @"\b(?:Set-Content|Add-Content|Out-File|Tee-Object)\b" +
        @"|\bNew-Item\b[^;|\r\n]*\s-Value\b" +
        @"|\[(?:System\.)?IO\.File\]::(?:Write|Append)" +
        @"|\bIO\.StreamWriter\b" +
        @"|(?<![-=<>])>{1,2}\s*(?!\$null\b|&|nul\b)(?=[""'$\w.\\/~])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A folder may have spaces in its name when a backslash follows it, as in
    // C:\Users\Name\Desktop\Vantage Final Test\raw\Canada.txt. The last part
    // may not: there, a space could as well start the next words of a sentence.
    public static readonly Regex FilePath = new(
        @"(?:[a-zA-Z]:\\(?:[^\\/:*?""<>|\r\n\t,;]{1,80}\\)*[^\\/:*?""<>|\r\n\t ,;]+\.[a-zA-Z0-9]{1,8})|(?:\b[a-zA-Z]:\\(?:[^\\/:*?""<>|\r\n\t,;]{1,80}\\)*[A-Za-z0-9_\-\.]*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // PowerShell names the folder it lists on a line of its own, spaces and all.
    public static readonly Regex DirectoryLine = new(
        @"^[ \t]*Directory:[ \t]+([a-zA-Z]:\\[^\r\n]*?)[ \t]*\r?$",
        RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>A path from a command with $env:, %VAR% and ~ filled in, or null when it is not absolute.</summary>
    public static string? Expand(string path)
    {
        var expanded = Regex.Replace(path.Trim().Trim('"', '\''), @"\$env:(\w+)",
            match => Environment.GetEnvironmentVariable(match.Groups[1].Value) ?? match.Value, RegexOptions.IgnoreCase);
        expanded = Environment.ExpandEnvironmentVariables(expanded);
        if (expanded.StartsWith("~\\", StringComparison.Ordinal))
            expanded = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), expanded[2..]);
        return Path.IsPathRooted(expanded) ? expanded : null;
    }

    private static readonly HashSet<string> ScriptTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ps1", ".psm1", ".bat", ".cmd", ".vbs", ".js", ".wsf", ".wsh", ".hta", ".reg", ".inf", ".sct", ".appinstaller",
    };

    /// <summary>True for a script whose text can be shown and checked.</summary>
    public static bool IsScriptText(FileInfo file) => ScriptTextExtensions.Contains(file.Extension);
}
