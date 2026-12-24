// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/SystemFacts.cs
//
// What Windows says about itself: its version, the installed apps and the
// battery.

using Vantage.Common;
using Vantage.Services;

namespace Vantage.Services.Agent;

internal static class SystemFacts
{
    public const string UnknownOs = "Windows (unknown version)";

    /// <summary>
    /// Windows 11 still calls itself Windows 10 in the registry's ProductName, and
    /// only the build number tells them apart.
    /// </summary>
    internal static string OsName(string productName, string? build) =>
        int.TryParse(build, out var number) && number >= 22000
            ? productName.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase)
            : productName;

    public static string OsVersion()
    {
        // Read ProductName + DisplayVersion via registry (cheap, 1 ms).
        using var name = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        var pn   = OsName(name?.GetValue("ProductName") as string ?? "Windows", name?.GetValue("CurrentBuild") as string);
        var ver  = name?.GetValue("DisplayVersion") as string ?? name?.GetValue("ReleaseId") as string ?? "?";
        var ed   = name?.GetValue("EditionID") as string;
        return string.IsNullOrEmpty(ed) ? $"{pn} {ver}" : $"{pn} {ver} {ed}";
    }

    /// <summary>
    /// Enumerate Start Menu shortcuts AND resolve each .lnk's target
    /// path so the agent gets a name → exe-path map. Without the
    /// target, the agent would have to guess at `launch_app`
    /// arguments; with the path, it can issue a precise call.
    /// </summary>
    public static (int Count, List<InstalledAppInfo> Apps) InstalledApps()
    {
        var apps = new Dictionary<string, InstalledAppInfo>(StringComparer.OrdinalIgnoreCase);
        string[] startMenuRoots =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
        };
        foreach (var root in startMenuRoots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    var n = Path.GetFileNameWithoutExtension(lnk);
                    if (string.IsNullOrWhiteSpace(n)) continue;
                    if (apps.ContainsKey(n)) continue;
                    // Resolve the .lnk target. Failures are non-fatal —
                    // we just store the name with a null exe path.
                    var target = SafeResolveShortcut(lnk);
                    apps[n] = new InstalledAppInfo(n, target);
                }
            }
            catch { /* individual subfolder access failures are fine */ }
        }
        // Stable order: alphabetical by name.
        var list = apps.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return (list.Count, list);
    }

    /// <summary>
    /// Where the program with this plain name is, by its Start menu shortcut.
    /// Only the program's own file name counts, not the shortcut's title, so
    /// what starts is what the safety checks judged. Null when nothing matches,
    /// or when two programs share the name, as every Update.exe does.
    /// </summary>
    internal static string? InstalledPath(string name, IEnumerable<InstalledAppInfo> apps)
    {
        var file = name.Trim().Trim('"');
        if (file.Length == 0 || file.IndexOfAny(['\\', '/', ':']) >= 0) return null;
        if (!file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) file += ".exe";
        var paths = apps.Select(app => app.ExecutablePath)
            .Where(path => path is not null && Path.GetFileName(path).Equals(file, StringComparison.OrdinalIgnoreCase) && File.Exists(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2).ToList();
        return paths.Count == 1 ? paths[0] : null;
    }

    private static readonly object StoreGate = new();
    private static List<InstalledAppInfo> _storeApps = new();
    private static long _storeReadAt = long.MinValue / 2;

    /// <summary>
    /// Apps from the Microsoft Store and others packaged like them, with the id
    /// that starts each. They are in the Start menu but have no shortcut file.
    /// </summary>
    internal static List<InstalledAppInfo> StoreApps()
    {
        lock (StoreGate)
        {
            if (Environment.TickCount64 - _storeReadAt < 60_000) return _storeApps;
            var apps = new List<InstalledAppInfo>();
            // The shell's objects belong to one thread, and are slow from any other.
            var reader = new Thread(() =>
            {
                try
                {
                    if (Type.GetTypeFromProgID("Shell.Application") is not { } type || Activator.CreateInstance(type) is not { } created) return;
                    dynamic shell = created;
                    dynamic items = shell.NameSpace("shell:AppsFolder").Items();
                    for (var i = 0; i < (int)items.Count; i++)
                    {
                        dynamic item = items.Item(i);
                        // Package!App. The others are ordinary programs, which have shortcuts.
                        if (item.Path is string id && id.Contains('!') && !id.Contains('\\') && item.Name is string name) apps.Add(new InstalledAppInfo(name, id));
                    }
                }
                catch (Exception ex)
                {
                    CommonUtils.LogDiagnostic("store-apps-failed", ex.Message);
                }
            }) { IsBackground = true };
            reader.SetApartmentState(ApartmentState.STA);
            reader.Start();
            if (!reader.Join(5_000)) return _storeApps;
            _storeApps = apps;
            _storeReadAt = Environment.TickCount64;
            return _storeApps;
        }
    }

    /// <summary>
    /// The id of the one Store app with exactly this name. A command window and
    /// Windows Security are not started this way: the safety checks know them by
    /// their programs' own names.
    /// </summary>
    internal static string? StoreApp(string name)
    {
        var wanted = name.Trim().Trim('"');
        if (wanted.Length == 0 || wanted.IndexOfAny(['\\', '/', ':']) >= 0) return null;
        if (wanted.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) wanted = wanted[..^4];
        var ids = StoreApps().Where(app => app.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)).Select(app => app.ExecutablePath!).Distinct().Take(2).ToList();
        return ids.Count == 1 && !LeftToItsProgram(ids[0]) ? ids[0] : null;
    }

    private static bool LeftToItsProgram(string id) =>
        id.Contains("SecHealth", StringComparison.OrdinalIgnoreCase) ||
        id.Contains("Terminal", StringComparison.OrdinalIgnoreCase) || id.Contains("PowerShell", StringComparison.OrdinalIgnoreCase)
        || id.Contains("Ubuntu", StringComparison.OrdinalIgnoreCase) || id.Contains("Linux", StringComparison.OrdinalIgnoreCase);

    /// <summary>Installed apps whose name is like the one asked for: "word" for a shortcut called Word, "notepadplusplus" for Notepad++.</summary>
    internal static IReadOnlyList<string> SimilarApps(string name, IEnumerable<InstalledAppInfo> shortcuts, IEnumerable<InstalledAppInfo> storeApps)
    {
        static string Letters(string text) => new(text.Replace("+", "plus", StringComparison.Ordinal).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var file = name.Trim().Trim('"');
        file = Letters(Path.GetFileNameWithoutExtension(file[(file.LastIndexOfAny(['\\', '/']) + 1)..]));
        if (file.Length < 3) return Array.Empty<string>();
        bool Alike(string other) => Letters(other) is { Length: >= 3 } letters && (letters.Contains(file, StringComparison.Ordinal) || file.Contains(letters, StringComparison.Ordinal));
        return shortcuts.Where(app => Alike(app.Name) || (app.ExecutablePath is { } path && Alike(Path.GetFileNameWithoutExtension(path))))
            .Select(app => app.ExecutablePath is { } path ? $"{app.Name} ({path})" : app.Name)
            .Concat(storeApps.Where(app => Alike(app.Name)).Select(app => app.Name))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToList();
    }

    private static string? SafeResolveShortcut(string lnkPath)
    {
        try
        {
            // WScript.Shell COM is the standard shortcut resolver. We
            // avoid taking a hard reference so the probe never throws
            // if WSH is unavailable on locked-down systems. ProgID lookup
            // is wrapped because Type.GetTypeFromProgID returns null on
            // systems where WSH has been disabled by policy; the null
            // check makes that a "no target" rather than an NRE.
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return null;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null) return null;
            try
            {
                dynamic? shortcut = shell.CreateShortcut(lnkPath);
                if (shortcut is null) return null;
                try
                {
                    var target = shortcut.TargetPath as string;
                    return string.IsNullOrWhiteSpace(target) ? null : target;
                }
                finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut); }
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        }
        catch
        {
            return null;
        }
    }

    public static string? Battery()
    {
        try
        {
            if (NativeInterop.GetSystemPowerStatus(out var status))
            {
                // BatteryFlag 128 means no system battery installed (e.g. desktop PC)
                if ((status.BatteryFlag & 128) != 0) return null;
                var pct = status.BatteryLifePercent != 255 ? status.BatteryLifePercent.ToString() : "?";
                var ac = status.ACLineStatus switch
                {
                    0 => "Offline",
                    1 => "Online",
                    _ => "?"
                };
                return $"AC={ac} pct={pct}";
            }
        }
        catch { }
        return null;
    }
}
