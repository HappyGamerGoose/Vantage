// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/OpenAgain.cs
//
// Whether the files a task wants opened again at the end were. A run wrote its
// three files and finished; nothing had been opened, nothing in its message said
// so, and the check of the finished work took it for done.

using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal sealed class OpenAgain
{
    private static readonly Regex Wants = new(
        @"\b(?:re-?open|open)\b(?:[^.;!?\r\n]|\.(?=\w)){0,80}?\b(?:again|once\s+more|one\s+more\s+time)\b|\bre-?open\b|\bagain\s+open\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AFile = new(@"\b(?:files?|documents?|tables?|reports?|both|them|\w+\.(?:txt|csv|tsv|md|docx?|xlsx?|pdf))\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly HashSet<string> _opened = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether this part of a task says to open files again.</summary>
    internal static bool IsAsked(string part) => Wants.IsMatch(part) && AFile.IsMatch(part);

    /// <summary>
    /// The run's own files that this action opened. A file counts only once it is saved,
    /// so what opened it to write it does not.
    /// </summary>
    public List<string> Opened(AgentAction action, IReadOnlyCollection<string> saved)
    {
        var steps = action.Action.Trim().Equals("batch", StringComparison.OrdinalIgnoreCase) ? action.GetActionList("steps") : new List<AgentAction> { action };
        var names = steps.Where(step => step.Action.Trim().Equals("launch_app", StringComparison.OrdinalIgnoreCase))
            .Select(step => FileOf(step.GetString("executable"))).Where(name => saved.Contains(name, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _opened.UnionWith(names);
        return names;
    }

    /// <summary>The files the task wants opened again that were not. Empty when it asks for nothing of the kind.</summary>
    public List<OutputFile> Missing(string? goal, IReadOnlyList<OutputFile> files)
    {
        var asked = FinalCheck.Parts(goal).Where(IsAsked).ToList();
        if (asked.Count == 0) return new List<OutputFile>();
        var named = asked.SelectMany(SavedFileCheck.FilesNamed).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return files.Where(file => file.Bytes is not null && FileOf(file.Path) is { Length: > 0 } name && (named.Count == 0 || named.Contains(name)) && !_opened.Contains(name)).ToList();
    }

    private static readonly Regex Spreadsheet = new(@"\b(?:excel|libre\s?office|open\s?office|calc|spreadsheets?|google\s+sheets)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// How to open a table that this run wrote in Notepad, or null for anything else. Windows
    /// gave by-date.csv to LibreOffice, whose import window came up over the finished work.
    /// </summary>
    internal static string? InNotepad(string executable, IReadOnlyCollection<string> savedInNotepad, string? goal)
    {
        var path = executable.Trim().Trim('"');
        return System.IO.Path.GetExtension(path).ToLowerInvariant() is ".csv" or ".tsv" && savedInNotepad.Contains(path, StringComparer.OrdinalIgnoreCase) && !Spreadsheet.IsMatch(goal ?? string.Empty)
            ? $"notepad.exe \"{path}\"" : null;
    }

    /// <summary>One step that opens and reads them all.</summary>
    internal static string Step(IEnumerable<OutputFile> files) => JsonSerializer.Serialize(new
    {
        action = "batch",
        steps = files.SelectMany(file => new object[] { new { action = "launch_app", executable = file.Path }, new { action = "read_text", just_opened = true } }),
    }, Plain);

    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string FileOf(string? path)
    {
        var plain = (path ?? string.Empty).Trim().Trim('"');
        return plain[(plain.LastIndexOfAny(new[] { '\\', '/' }) + 1)..];
    }
}
