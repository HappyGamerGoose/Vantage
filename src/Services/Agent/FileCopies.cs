// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/FileCopies.cs
//
// Copies files that the run wrote itself. By hand in File Explorer this took a run 35
// steps: Shift and a click marked one file, a drag marked three, and each paste was
// refused, because copied files are no text that can be checked first. That check stays.
// Here it is known what is copied, so only the run's own text files go, only into the
// user's own folders, and nothing that was there before is replaced.

using System.IO;

namespace Vantage.Services.Agent;

internal sealed class FileCopies
{
    public const string Action = "copy_files";
    public const int MaxFiles = 16;

    private readonly HashSet<string> _made = new(StringComparer.OrdinalIgnoreCase);

    public static string Usage =>
        "nothing was copied: copy_files needs `files`, whole paths of files that you wrote in this run, and `to`, the whole path of a folder: " +
        "{\"action\":\"copy_files\",\"files\":[\"C:\\\\…\\\\Trip\\\\notes.csv\"],\"to\":\"C:\\\\…\\\\Trip\\\\Backup\"}";

    /// <summary>Copies the files, or none of them when one cannot be. The paths of the copies, or what was wrong.</summary>
    /// <param name="written">The files this run wrote.</param>
    /// <param name="roots">The user's own folders. A copy goes into one of them, or beside the file it is made from.</param>
    public (IReadOnlyList<string> Copies, string? Problem) Copy(IReadOnlyList<string> files, string? to, IReadOnlyCollection<string> written, IReadOnlyList<string> roots)
    {
        (IReadOnlyList<string>, string?) No(string problem) => (Array.Empty<string>(), problem);
        var folder = to?.Trim().Trim('"').TrimEnd('\\') ?? string.Empty;
        if (files.Count is 0 or > MaxFiles || !IsLocal(folder)) return No(Usage);
        var pairs = new List<(string From, string To)>();
        foreach (var named in files.Select(file => file.Trim().Trim('"')))
        {
            // A bare name is enough when only one of the files is called that.
            var found = written.Where(path => path.Equals(named, StringComparison.OrdinalIgnoreCase)).ToList();
            if (found.Count == 0 && named == Path.GetFileName(named))
                found = written.Where(path => Path.GetFileName(path).Equals(named, StringComparison.OrdinalIgnoreCase) && !_made.Contains(path)).ToList();
            if (found.Count != 1 || !File.Exists(found[0])) return No($"nothing was copied: {named} is not a file that you wrote in this run. copy_files copies only those; copy any other file in File Explorer or with {ShellDialect.Action}");
            var copy = Path.Combine(folder, Path.GetFileName(found[0]));
            if (!ActionRecipes.CanWrite(copy)) return No($"nothing was copied: {copy} is not a place or a kind of file that copy_files writes");
            if (copy.Equals(found[0], StringComparison.OrdinalIgnoreCase)) return No($"nothing was copied: {found[0]} is in that folder already");
            if (pairs.Any(pair => pair.To.Equals(copy, StringComparison.OrdinalIgnoreCase))) return No($"nothing was copied: two of the files are called {Path.GetFileName(copy)}");
            pairs.Add((found[0], copy));
        }
        if (!roots.Concat(pairs.Select(pair => Path.GetDirectoryName(pair.From)!)).Any(root => IsWithin(folder, root)))
            return No("nothing was copied: copy_files copies only into your own folders, such as Documents, or beside the files");
        foreach (var (from, copy) in pairs)
            if (!_made.Contains(copy) && (File.Exists(copy) || Directory.Exists(copy)) && !Same(from, copy))
                return No($"nothing was copied: {copy} was there before and is not the same. Nothing was replaced");
        Directory.CreateDirectory(folder);
        foreach (var (from, copy) in pairs)
        {
            if (Same(from, copy)) continue;
            File.Copy(from, copy, overwrite: _made.Contains(copy));
            _made.Add(copy);
        }
        return (pairs.Select(pair => pair.To).ToList(), null);
    }

    private static bool IsLocal(string folder) => SavedFileTitle.IsFullPath(folder + @"\a.txt") && folder.Length > 3 && char.IsAsciiLetter(folder[0]) && folder[1] == ':'
        && !folder.Contains("..", StringComparison.Ordinal) && !folder.Contains('/') && folder.IndexOf(':', 2) < 0;

    private static bool IsWithin(string folder, string root) =>
        root.Length > 0 && (folder + @"\").StartsWith(root.TrimEnd('\\') + @"\", StringComparison.OrdinalIgnoreCase);

    private static bool Same(string one, string other) =>
        File.Exists(other) && new FileInfo(one).Length == new FileInfo(other).Length && File.ReadAllBytes(one).AsSpan().SequenceEqual(File.ReadAllBytes(other));
}
