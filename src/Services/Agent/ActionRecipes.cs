// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/ActionRecipes.cs
//
// Whole parts of a task in one step. A logged run of 93 steps never combined two
// actions: writing a file in Notepad took it 7 to 28 replies, five sums 12 and
// five web pages 25, at more than 5 seconds each. Each recipe is turned into a
// batch of the ordinary launch, type and read steps, so every check on what is
// opened, typed and sent sees exactly what it would see without the recipe.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal static class ActionRecipes
{
    public const string ReadPages = "read_pages";
    public const string Calculate = "calculate";
    public const string NotepadFile = "notepad_file";
    public const string DaysBetween = "days_between";

    // Each page is a launch and a read, and a batch holds 16 steps.
    public const int MaxPages = 8;
    public const int MaxSums = 15;

    private static readonly Regex Grouping = new(@"(?<=\d),(?=\d{3}(?:\D|$))", RegexOptions.Compiled);
    private static readonly Regex SumOnly = new(@"^[\d.+\-*/^() ]*\d[\d.+\-*/^() ]*$", RegexOptions.Compiled);
    private static readonly Regex HasOperator = new(@"\d[)\s]*[+\-*/^]", RegexOptions.Compiled);

    // Kinds of file that hold text and that Windows does not run when they are opened.
    private static readonly HashSet<string> TextKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".csv", ".tsv", ".md", ".log", ".json", ".xml", ".yaml", ".yml", ".ini", ".html", ".css", ".tex", ".srt",
    };

    public static bool IsRecipe(string? name) => name?.Trim().ToLowerInvariant() is ReadPages or Calculate or NotepadFile or DaysBetween;

    /// <summary>The recipe as the steps it stands for. Any other action, or a recipe that cannot be used, comes back as it is.</summary>
    public static AgentAction Expand(AgentAction action)
    {
        var steps = action.Action.Trim().ToLowerInvariant() switch
        {
            ReadPages => PageSteps(action),
            Calculate => SumSteps(action),
            NotepadFile => FileSteps(action),
            DaysBetween => DateSteps(action),
            _ => null,
        };
        if (steps is null) return action;

        var fields = new Dictionary<string, object?> { ["action"] = "batch", ["steps"] = steps };
        // What the model says about its action still belongs to it.
        foreach (var name in new[] { "note", "expected_state", "confidence", "task_update", "unconfirmed" })
            if (action.Raw.TryGetProperty(name, out var value)) fields[name] = value;
        return new AgentAction { Action = "batch", Raw = JsonSerializer.SerializeToElement(fields) };
    }

    /// <summary>What was wrong with a recipe that could not be used.</summary>
    public static string Usage(string name) => name.Trim().ToLowerInvariant() switch
    {
        ReadPages => $"nothing was opened: read_pages needs `urls`, 1 to {MaxPages} whole addresses that start with https://, and `find`, the words to look for: " +
                     "{\"action\":\"read_pages\",\"urls\":[\"https://en.wikipedia.org/wiki/Mali\"],\"find\":[\"Population\"]}",
        Calculate => $"nothing was typed: calculate needs `sums`, 1 to {MaxSums} sums of plain numbers with + - * / and brackets, without units or words: " +
                     "{\"action\":\"calculate\",\"sums\":[\"8848.86-8611\",\"41798407/9984670\"]}",
        DaysBetween => "no date was set: days_between needs `from` and `to`, each a whole date as year-month-day or with the month's name: " +
                       "{\"action\":\"days_between\",\"from\":\"1953-05-29\",\"to\":\"1978-05-08\"}",
        _ => $"nothing was written: notepad_file needs `path`, the file's whole path ending in a text type such as .txt, .csv or .md, and `text`, everything it should hold: " +
             $"{{\"action\":\"notepad_file\",\"path\":\"{ShellDialect.ExamplePath.Replace("\\", "\\\\")}\",\"text\":\"line one\\nline two\"}}",
    };

    public const int MaxFailures = 2;

    /// <summary>
    /// The ordinary steps to use once a recipe has failed too often in a run, or null
    /// before that. A page that cannot be read says nothing about the next page.
    /// </summary>
    public static string? ByHand(string name, int failures) => failures < MaxFailures ? null : name.Trim().ToLowerInvariant() switch
    {
        Calculate => $"calculate failed {MaxFailures} times, so it is not used any more in this run. Type the sums yourself, one per step, into the Calculator window that is open: " +
                     "{\"action\":\"type_text\",\"text\":\"8848.86-8611=\",\"target_title\":\"Calculator\"}. The answer is in WINDOW_TEXT of the next turn. Its mode is fine for a single + - * or /",
        NotepadFile => $"notepad_file failed {MaxFailures} times, so it is not used any more in this run. Write the file yourself, one step at a time: launch_app notepad, type_text the whole text, " +
                       "press_key ctrl+s, then type_text the whole path into the Save dialog, which saves it",
        DaysBetween => $"days_between failed {MaxFailures} times, so it is not used any more in this run. Set the dates yourself in Calculator's Date calculation mode, one click per step: click \"From\" or \"To\", " +
                       "click the heading with the month and year, then the heading with the year, page with \"Previous\" or \"Next\" until the year is listed, and click the year, the month and the day. " +
                       "A heading only goes back up: when it names the right month already, click the day",
        _ => null,
    };

    public static bool IsCalculatorApp(string executable) => executable.Trim().ToLowerInvariant() is "calc" or "calc.exe" or "calculator" or "calculator.exe" or "calculator:";

    /// <summary>
    /// A whole file being typed into an empty Notepad. By hand a file takes four or five
    /// steps, and a run that had been told about notepad_file twice still did it so.
    /// </summary>
    public static bool TypesFileByHand(AgentAction action, string? title, string? goal)
    {
        if (title is null || !title.EndsWith("Notepad", StringComparison.OrdinalIgnoreCase) || goal is null || !FileInTask.IsMatch(goal)) return false;
        var steps = action.Action.Trim().Equals("batch", StringComparison.OrdinalIgnoreCase) ? action.GetActionList("steps") : new List<AgentAction> { action };
        // In a file with a name, this is an addition or a correction.
        if (!title.StartsWith("Untitled", StringComparison.OrdinalIgnoreCase) && !title.Equals("Notepad", StringComparison.OrdinalIgnoreCase)
            && !steps.Any(step => (step.GetString("combo") ?? string.Empty).Trim().Equals("ctrl+n", StringComparison.OrdinalIgnoreCase))) return false;
        return steps.Any(step => step.Action.Trim().ToLowerInvariant() is "type" or "type_text" && !step.GetBool("new_document", false) && !step.GetBool("overwrite", false)
            && (step.GetString("text") ?? string.Empty).Trim().Count(sign => sign == '\n') >= 2);
    }

    private static readonly Regex FileInTask = new(@"(?<![\w/\\.])[\w\-]+\.(?:txt|csv|tsv|md)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static List<string> Strings(AgentAction action, string list, string single)
    {
        var values = action.GetStringList(list);
        // One model sent the whole list as a text: "[\"https://…\", \"https://…\"]".
        if (values.Count == 0 && action.GetString(list)?.Trim() is { } written && written.StartsWith('[') && written.EndsWith(']'))
        {
            try { values = JsonSerializer.Deserialize<List<string>>(written)?.Where(value => !string.IsNullOrWhiteSpace(value)).ToList() ?? values; }
            catch (JsonException) { /* it is taken as one entry */ }
        }
        if (values.Count == 0 && (action.GetString(list) ?? action.GetString(single)) is { Length: > 0 } one) values = new List<string> { one };
        return values.Select(value => value.Trim()).Where(value => value.Length > 0).ToList();
    }

    private static List<Dictionary<string, object?>>? PageSteps(AgentAction action)
    {
        var urls = Strings(action, "urls", "url").Distinct(StringComparer.Ordinal).ToList();
        if (urls.Count is 0 or > MaxPages) return null;
        if (urls.Any(url => !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || url.Any(char.IsWhiteSpace))) return null;
        var find = Strings(action, "find", "find");
        if (find.Count == 0) return null;
        return urls.SelectMany(url => new[]
        {
            new Dictionary<string, object?> { ["action"] = "launch_app", ["executable"] = url },
            new Dictionary<string, object?> { ["action"] = "read_text", ["find"] = find, ["just_opened"] = true, ["page_url"] = url },
        }).ToList();
    }

    /// <summary>The sum as Calculator is given it, or null when it is not one.</summary>
    internal static string? PlainSum(string written)
    {
        var sum = written.Trim().TrimEnd('=').Replace('×', '*').Replace('÷', '/').Replace('−', '-').Replace('–', '-');
        sum = Grouping.Replace(sum, string.Empty).Replace(" ", string.Empty);
        return SumOnly.IsMatch(sum) && HasOperator.IsMatch(sum) && Arithmetic.Evaluate(sum) is not null ? sum + "=" : null;
    }

    private static List<Dictionary<string, object?>>? SumSteps(AgentAction action)
    {
        var sums = Strings(action, "sums", "sum").Select(PlainSum).ToList();
        if (sums.Count is 0 or > MaxSums || sums.Any(sum => sum is null)) return null;
        var steps = new List<Dictionary<string, object?>> { new() { ["action"] = "launch_app", ["executable"] = "calc" } };
        steps.AddRange(sums.Select(sum => new Dictionary<string, object?>
        {
            ["action"] = "type_text", ["text"] = sum, ["target_title"] = "Calculator", ["read_answer"] = true,
        }));
        return steps;
    }

    private static List<Dictionary<string, object?>>? DateSteps(AgentAction action)
    {
        var (from, to) = (action.GetString("from"), action.GetString("to"));
        if (DaySpan.Date(from) is null || DaySpan.Date(to) is null) return null;
        return new List<Dictionary<string, object?>>
        {
            new() { ["action"] = "launch_app", ["executable"] = "calc" },
            new() { ["action"] = DaysBetween, ["from"] = from, ["to"] = to, ["read_answer"] = true },
        };
    }

    private static List<Dictionary<string, object?>>? FileSteps(AgentAction action)
    {
        var path = action.GetString("path")?.Trim().Trim('"') ?? string.Empty;
        if (action.GetString("text") is not { } text || text.Trim().Length == 0 || !CanWrite(path)) return null;
        return new List<Dictionary<string, object?>>
        {
            new() { ["action"] = "launch_app", ["executable"] = "notepad", ["blank_will_do"] = true },
            new() { ["action"] = "type_text", ["text"] = text.TrimEnd('\r', '\n'), ["new_document"] = true, ["save_path"] = path },
            new() { ["action"] = "type_text", ["text"] = path, ["save_as"] = true },
        };
    }

    /// <summary>
    /// A whole path to a kind of file that only holds text. A script, or anything in
    /// a folder Windows runs at sign-in, is left to the steps that ask the user.
    /// </summary>
    internal static bool CanWrite(string path) =>
        SavedFileTitle.IsFullPath(path) && TextKinds.Contains(Path.GetExtension(path))
        && !path.Contains("..", StringComparison.Ordinal) && !path.Contains(@"\Startup\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What each sum in the action comes to, worked out here. A later sum may use an
    /// earlier answer before anything has read it, as an average does; Calculator's
    /// own answer is held against the same figure before the next sum is typed.
    /// </summary>
    public static IEnumerable<string> ExpectedAnswers(AgentAction action)
    {
        if (!action.Action.Trim().Equals("batch", StringComparison.OrdinalIgnoreCase)) yield break;
        foreach (var step in action.GetActionList("steps").Where(step => step.GetBool("read_answer", false)))
            if (Arithmetic.Evaluate(step.GetString("text") ?? string.Empty) is { } answer)
                yield return answer.ToString("0.##########", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// What to say after a launch that a recipe would have taken further. Small
    /// models go by the last result more than by the instructions.
    /// </summary>
    public static (string Recipe, string Text)? Hint(string executable, bool isPage) =>
        isPage
            ? (ReadPages, " For more pages whose addresses you know, open and read them all in one step: {\"action\":\"read_pages\",\"urls\":[\"https://…\",\"https://…\"],\"find\":[\"…\"]}.")
            : executable.Trim().ToLowerInvariant() switch
            {
                "calc" or "calc.exe" or "calculator" =>
                    (Calculate, " Send all your sums in one step, and Vantage types each one and reads its answer: {\"action\":\"calculate\",\"sums\":[\"8848.86-8611\",\"41798407/9984670\"]}. " +
                    "For the days between two dates: {\"action\":\"days_between\",\"from\":\"1953-05-29\",\"to\":\"1978-05-08\"}."),
                "notepad" or "notepad.exe" =>
                    (NotepadFile, " Write and save a whole file in one step: {\"action\":\"notepad_file\",\"path\":\"C:\\\\…\\\\name.txt\",\"text\":\"…\"}."),
                _ => null,
            };
}

/// <summary>
/// Works out a sum in the usual order of operations. Calculator's Standard mode
/// goes from left to right, so 2+3*4 comes to 20 there, and nothing noticed.
/// </summary>
internal static class Arithmetic
{
    public static double? Evaluate(string sum)
    {
        var text = sum.Trim().TrimEnd('=').Replace(" ", string.Empty);
        if (text.Length is 0 or > 400) return null;
        var at = 0;
        var value = Add(text, ref at);
        return at == text.Length && value is { } result && double.IsFinite(result) ? result : null;
    }

    /// <summary>True when a shown answer is this one, given how many digits a calculator keeps.</summary>
    public static bool Same(double shown, double expected) =>
        Math.Abs(shown - expected) <= Math.Max(Math.Abs(expected) * 1e-9, 1e-12);

    private static double? Add(string text, ref int at)
    {
        var left = Multiply(text, ref at);
        while (left is not null && at < text.Length && text[at] is '+' or '-')
        {
            var plus = text[at++] == '+';
            var right = Multiply(text, ref at);
            left = plus ? left + right : left - right;
        }
        return left;
    }

    private static double? Multiply(string text, ref int at)
    {
        var left = Power(text, ref at);
        while (left is not null && at < text.Length && text[at] is '*' or '/')
        {
            var times = text[at++] == '*';
            var right = Power(text, ref at);
            left = times ? left * right : right == 0 ? null : left / right;
        }
        return left;
    }

    private static double? Power(string text, ref int at)
    {
        var left = Value(text, ref at);
        if (left is null || at >= text.Length || text[at] != '^') return left;
        at++;
        return Power(text, ref at) is { } right ? Math.Pow(left.Value, right) : null;
    }

    private static double? Value(string text, ref int at)
    {
        if (at >= text.Length) return null;
        if (text[at] == '-')
        {
            at++;
            return -Value(text, ref at);
        }
        if (text[at] == '(')
        {
            at++;
            var inside = Add(text, ref at);
            if (at >= text.Length || text[at] != ')') return null;
            at++;
            return inside;
        }
        var start = at;
        while (at < text.Length && (char.IsAsciiDigit(text[at]) || text[at] == '.')) at++;
        return double.TryParse(text.AsSpan(start, at - start), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ? number : null;
    }
}
