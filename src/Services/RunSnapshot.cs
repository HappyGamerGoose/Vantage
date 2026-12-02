// SPDX-License-Identifier: MIT
// Vantage — Services/RunSnapshot.cs
//
// When a run ends, Vantage puts its settings and providers back if something
// other than Vantage changed them, since a steered command could switch off
// asking or point Vantage at another provider. A command can also end Vantage
// itself before the run ends, and the changed files would then be read the
// next time Vantage opens. So both files are copied when a run starts, the
// copy follows Vantage's own saves during the run, and if a run never
// finished, the next start puts the files back from it.

using System.Diagnostics;
using System.Text.Json;
using Vantage.Services.Agent;

namespace Vantage.Services;

internal static class RunSnapshot
{
    private static readonly object Gate = new();

    /// <summary>Where Vantage keeps its files; tests point it at a folder of their own.</summary>
    internal static string Folder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Vantage");

    private static string MarkerPath => Path.Combine(Folder, "run-in-progress.json");

    /// <summary>The only files the snapshot covers, and the only ones it ever writes.</summary>
    internal static readonly string[] Covered = { LocalPreferences.FileName, ProviderStore.FileName };

    /// <summary>The copy, whose Vantage made it and which run holds it now.</summary>
    private sealed record Snapshot(int Pid, Dictionary<string, string?> Files, string? RunId = null);

    /// <summary>
    /// Copies the files as a run starts, and returns the run's id for
    /// <see cref="End"/>. A run sent while the last one is still stopping
    /// keeps that run's copy, since the files may not have been put back yet.
    /// </summary>
    public static string Begin()
    {
        var runId = Guid.NewGuid().ToString("N");
        lock (Gate)
        {
            try
            {
                if (Load() is { } current && current.Pid == Environment.ProcessId)
                {
                    Write(current with { RunId = runId });
                    return runId;
                }
                var files = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in Covered) files[name] = Read(name);
                Write(new Snapshot(Environment.ProcessId, files, runId));
            }
            catch (Exception ex)
            {
                CommonUtils.LogDiagnostic("run-snapshot-failed", ex.Message);
            }
        }
        return runId;
    }

    /// <summary>Keeps the copy in step with a file Vantage itself just saved during a run.</summary>
    public static void Saved(string fileName, string content)
    {
        lock (Gate)
        {
            try
            {
                if (Load() is not { } snapshot || snapshot.Pid != Environment.ProcessId) return;
                snapshot.Files[fileName] = content;
                Write(snapshot);
            }
            catch
            {
                // A save must never fail because of the copy.
            }
        }
    }

    /// <summary>
    /// Drops the copy once the run has ended and the files are Vantage's again.
    /// A run stopped by a newer one leaves the copy to that run: dropping it
    /// left the newer run unprotected if Vantage was then ended.
    /// </summary>
    public static void End(string runId)
    {
        lock (Gate)
        {
            try
            {
                if (Load() is { } snapshot
                    && (snapshot.Pid != Environment.ProcessId || (snapshot.RunId is not null && snapshot.RunId != runId))) return;
                File.Delete(MarkerPath);
            }
            catch
            {
                // Nothing to clean up.
            }
        }
    }

    /// <summary>
    /// At start, puts the files back from the copy of a run that never ended,
    /// and says whether anything had changed. A run still going in another
    /// Vantage is left alone.
    /// </summary>
    public static bool RecoverUnfinishedRun()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(MarkerPath)) return false;
                var snapshot = Load();
                if (snapshot is not null && snapshot.Pid != Environment.ProcessId && IsVantage(snapshot.Pid)) return false;
                var restored = new List<string>();
                if (snapshot is not null)
                {
                    foreach (var name in Covered)
                    {
                        if (!snapshot.Files.TryGetValue(name, out var content)) continue;
                        if (Read(name) == content) continue;
                        var path = Path.Combine(Folder, name);
                        if (content is null)
                        {
                            File.Delete(path);
                        }
                        else
                        {
                            var temporary = path + ".restore";
                            File.WriteAllText(temporary, content);
                            File.Move(temporary, path, true);
                        }
                        restored.Add(name);
                    }
                }
                File.Delete(MarkerPath);
                CommonUtils.LogDiagnostic("run-snapshot-recovered", $"restored=\"{string.Join(", ", restored)}\"");
                return restored.Count > 0;
            }
            catch (Exception ex)
            {
                CommonUtils.LogDiagnostic("run-snapshot-recover-failed", ex.Message);
                return false;
            }
        }
    }

    private static string? Read(string name)
    {
        var path = Path.Combine(Folder, name);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    private static Snapshot? Load()
    {
        if (!File.Exists(MarkerPath)) return null;
        try
        {
            var snapshot = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(MarkerPath));
            return snapshot?.Files is null ? null : snapshot with
            {
                Files = new Dictionary<string, string?>(snapshot.Files, StringComparer.OrdinalIgnoreCase),
            };
        }
        catch
        {
            return null;
        }
    }

    private static void Write(Snapshot snapshot)
    {
        Directory.CreateDirectory(Folder);
        var temporary = MarkerPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(snapshot));
        File.Move(temporary, MarkerPath, true);
    }

    private static bool IsVantage(int pid)
    {
        try
        {
            using var other = Process.GetProcessById(pid);
            using var self = Process.GetCurrentProcess();
            return string.Equals(other.ProcessName, self.ProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
