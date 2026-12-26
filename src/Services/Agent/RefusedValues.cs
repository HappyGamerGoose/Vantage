// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/RefusedValues.cs
//
// Lets a value nothing confirms into a file once it has been refused often enough,
// marked for the user. A table with every number right was refused three times for
// one of them, the run ended, and the user got an empty folder. A file with one
// value to look at again is worth more than none. Sums and web forms stay closed:
// what Calculator makes of a made-up number looks like a result.

using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal sealed class RefusedValues
{
    /// <summary>A value refused this often has had its chance to be read or worked out.</summary>
    public const int EnoughForValue = 2;

    /// <summary>One file held back this often is written, whatever the values were.</summary>
    public const int EnoughForFile = 3;

    /// <summary>What <see cref="Into"/> gives for the closing message.</summary>
    public const string Answer = "your answer";

    private static readonly Regex Editor = new(@"(?:^|[\\/""])(?:notepad)(?:\.exe)?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly Dictionary<string, int> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What the action writes: a file's name, or the closing message. Null when it types
    /// into anything else, where a value without a source is never let through.
    /// </summary>
    /// <param name="written">The file notepad_file was asked for, when the action comes from one.</param>
    public static string? Into(AgentAction action, string? written, string? foregroundTitle, string? foregroundProcess)
    {
        if (!string.IsNullOrWhiteSpace(written)) return written;
        var name = action.Action.Trim().ToLowerInvariant();
        if (name == "done") return Answer;
        if (RequiredToolUse.CalculatorSumsTyped(action, foregroundTitle).Count > 0) return null;
        if (name == ShellDialect.Action) return RequiredToolUse.PowerShellWritesFile(action.GetString("command")) ? "the file" : null;
        var steps = name == "batch" ? action.GetActionList("steps") : new List<AgentAction> { action };
        // Only an editor, and nothing else opened on the way.
        var launched = steps.Where(step => step.Action.Trim().Equals("launch_app", StringComparison.OrdinalIgnoreCase)).Select(step => step.GetString("executable") ?? string.Empty).ToList();
        var inEditor = launched.Count > 0 ? launched.All(Editor.IsMatch) : (foregroundProcess ?? string.Empty).Equals("notepad", StringComparison.OrdinalIgnoreCase);
        return inEditor && !steps.Any(step => step.Action.Trim().Equals(ShellDialect.Action, StringComparison.OrdinalIgnoreCase)) ? "the file" : null;
    }

    /// <summary>Whether these may now go into it. Otherwise this counts as one more refusal.</summary>
    public bool MayPass(string? into, IReadOnlyList<string> values)
    {
        var keys = values.Select(Key).ToList();
        if (into is not null && (keys.All(key => _values.GetValueOrDefault(key) >= EnoughForValue) || _files.GetValueOrDefault(into) >= EnoughForFile)) return true;
        foreach (var key in keys) _values[key] = _values.GetValueOrDefault(key) + 1;
        if (into is not null) _files[into] = _files.GetValueOrDefault(into) + 1;
        return false;
    }

    /// <summary>Whether one of these was sent again although it had been refused.</summary>
    public bool WasSentAgain(IReadOnlyList<string> values) => values.Any(value => _values.GetValueOrDefault(Key(value)) >= 2);

    /// <summary>What the model is told about values that went through.</summary>
    public static string Passed(string into, IReadOnlyList<string> values) =>
        $"NOT_CONFIRMED: {string.Join(", ", values)} went into {into} although nothing you read or worked out shows {(values.Count == 1 ? "it" : "them")}. The user will be told so. " +
        "Go on with the rest of the task. If you find the right value later, correct it.";

    /// <summary>The same for a file that is held back for something else already, so that one refusal says it all.</summary>
    public static string Besides(IReadOnlyList<string> values, string hints, string? near, string howToWorkOut) =>
        values.Count == 0 ? string.Empty
            : $" Besides, {string.Join(", ", values)} {(values.Count == 1 ? "is" : "are")} not in TEXT_READ, command output or the task, so {(values.Count == 1 ? "it" : "they")} would be refused next. {hints}{near}{howToWorkOut}".TrimEnd();

    /// <summary>What to say about a refused action.</summary>
    /// <param name="hints">What the computer knows about these values, or empty.</param>
    /// <param name="near">A value that was read and is one digit off, or null.</param>
    public static string Refusal(IReadOnlyList<string> values, string hints, string? near, string howToWorkOut)
    {
        var window = "that shows it, opening it first if it is not open, and send {\"action\":\"read_text\",\"find\":\"<word next to the value>\"}, then copy the value from TEXT_READ. ";
        return $"NOT DONE: BLOCKED_VALUE: nothing was typed, set or copied. {string.Join(", ", values)} {(values.Count == 1 ? "is" : "are")} not in TEXT_READ, command output or the task" +
            // A value of one's own stands in no window, and looking for one cost a run its files.
            (hints.Length > 0 ? ". " + hints + near : ", and a value read from a screenshot is not reliable. " + (near is null ? "Go to the window " : near + "Otherwise go to the window ") + window) +
            howToWorkOut + "Do not send the same value again as it is.";
    }

    /// <summary>
    /// Whether a window shows a file this run wrote. A value it holds is no source for itself,
    /// so one that went in unconfirmed stays marked after the file is opened again.
    /// </summary>
    public static bool IsOwnFile(string? title, IReadOnlyList<OutputFile> files)
    {
        var shown = FactLedger.PageLabel(title);
        return files.Any(file => shown.Contains(Path.GetFileName(file.Path), StringComparison.OrdinalIgnoreCase)
            || PageTitle.Match(file.Text ?? string.Empty) is { Success: true } page && page.Groups["title"].Value.Trim() is { Length: > 0 } name && shown.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly Regex PageTitle = new(@"<title>(?<title>[^<]{1,200})</title>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string Key(string value) => value.Replace(",", string.Empty).Trim();
}
