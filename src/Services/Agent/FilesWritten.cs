// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/FilesWritten.cs
//
// What the files of a run hold, in every prompt. A run that needed two of its files for a
// third saw only the one in front, and clicked from one Notepad tab to the other for 30
// steps, each time saying that it would now read the exact text.

using System.Text;

namespace Vantage.Services.Agent;

internal static class FilesWritten
{
    public const string Header = "YOUR_FILES";
    private const int MaxEach = 2_000;
    private const int MaxAll = 6_000;

    /// <summary>The files this run wrote with what they hold on disk now, or nothing when there are none.</summary>
    public static string Block(IReadOnlyList<OutputFile> files)
    {
        var there = files.Where(file => file.Bytes is not null && !string.IsNullOrWhiteSpace(file.Text)).ToList();
        if (there.Count == 0) return string.Empty;
        var block = new StringBuilder(Header)
            .Append(" (what the files you wrote hold on disk now. This is their exact text, so do not open a file only to see what is in it. ")
            .Append("If the task asks you to open or check a file, still do that once.):");
        var shown = new Dictionary<string, string>(StringComparer.Ordinal);
        var room = MaxAll;
        foreach (var file in there)
        {
            var text = file.Text!.ReplaceLineEndings("\n").TrimEnd();
            block.Append($"\n[{file.Path}, {file.Bytes} bytes]");
            if (shown.TryGetValue(text, out var same))
            {
                block.Append($" the same as {same}");
                continue;
            }
            shown[text] = file.Path;
            var length = Math.Min(text.Length, Math.Min(MaxEach, room));
            if (length < text.Length) block.Append($" the first {length} of {text.Length} characters; the file itself is whole:");
            if (length == 0) continue;
            block.Append('\n').Append(text, 0, length);
            room -= length;
        }
        return block.ToString();
    }

    /// <summary>
    /// What the loop guard compares a step in Notepad by, or null for any other step. In a
    /// picture, two screens with the same tabs can differ, but not in Notepad while no file does.
    /// </summary>
    public static string? SwitchesDocument(AgentAction action, IReadOnlyList<UiControl> controls, string? title, string files)
    {
        if (files.Length == 0 || title?.EndsWith("- Notepad", StringComparison.OrdinalIgnoreCase) != true || title.StartsWith('*')) return null;
        return action.Action.Trim().Equals("click", StringComparison.OrdinalIgnoreCase)
            && action.GetInt("control") is { } number && number >= 0 && number < controls.Count && controls[number].Role == "tab-item"
            ? $"{title}\n{files}" : null;
    }
}
