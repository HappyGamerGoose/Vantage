// SPDX-License-Identifier: MIT
// Vantage — Services/WindowsAppManager.cs
//
// Direct ports of the most useful Windows-MCP tools into the Vantage host
// process. The agent communicates with these via the existing VantageACI
// dispatcher (no MCP stdio subprocess, no extra window); each method is a
// thin Win32 / System.Diagnostics wrapper that returns synchronously so the
// agent loop keeps its tight per-step budget.
//
// Tool surface covered (see VantageACI for the action-name mapping):
//   • launch_app / focus_app / resize_app / close_app / wait_for_app
//   • list_processes / kill_process / focus_process
//   • run_powershell
//   • move_mouse (no-click cursor movement)

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Vantage.Common;
using Vantage.Services.Agent;

namespace Vantage.Services;

public static class WindowsAppManager
{
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string lpWindowName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool MoveWindow(IntPtr hWnd, int x, int y, int w, int h, bool repaint);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    private const int SW_RESTORE = 9;
    private const uint WM_CLOSE = 0x0010;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    public sealed record WindowInfo(IntPtr Handle, uint Pid, string Title, string ClassName);

    // ─── Window enumeration ─────────────────────────────────────────────

    /// <summary>
    /// Walks every top-level window owned by a visible process and returns
    /// (handle, pid, title, class) for each. Cheap, ~5 ms on a typical
    /// desktop — well under the agent's per-step budget.
    /// </summary>
    public static List<WindowInfo> ListVisibleWindows()
    {
        var result = new List<WindowInfo>();
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            var len = GetWindowTextLengthW(hWnd);
            if (len == 0) return true;
            var sb = new StringBuilder(len + 1);
            GetWindowTextW(hWnd, sb, sb.Capacity);
            var title = sb.ToString();
            if (string.IsNullOrWhiteSpace(title)) return true;
            var cls = new StringBuilder(256);
            GetClassNameW(hWnd, cls, cls.Capacity);
            GetWindowThreadProcessId(hWnd, out var pid);
            result.Add(new WindowInfo(hWnd, pid, title, cls.ToString()));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    // ─── Single-window lookup ──────────────────────────────────────────

    /// <summary>
    /// Returns the first visible top-level window whose title contains
    /// <paramref name="titleContains"/>. Case-insensitive substring match.
    /// </summary>
    public static WindowInfo? FindWindowByTitle(string titleContains)
    {
        if (string.IsNullOrWhiteSpace(titleContains)) return null;
        var needle = titleContains;
        foreach (var w in ListVisibleWindows())
        {
            if (w.Title.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return w;
        }
        return null;
    }

    // ─── Window actions ───────────────────────────────────────────────

    public static bool FocusWindow(WindowInfo w)
    {
        if (NativeInterop.GetForegroundWindow() != w.Handle && !Agent.ShellPanels.IsPanel(ProcessNameOf(w)))
            Agent.ShellPanels.Close(() => Agent.ForegroundWindowProbe.Read().ProcessName, () => PressKey("escape"), Thread.Sleep);
        ShowWindow(w.Handle,
            NativeInterop.IsIconic(w.Handle) ? SW_RESTORE : NativeInterop.SW_SHOW);
        NativeInterop.BringWindowToTop(w.Handle);
        if (SetForegroundWindow(w.Handle)
            && NativeInterop.GetForegroundWindow() == w.Handle)
        {
            return true;
        }

        // Windows normally blocks background processes from stealing focus.
        // Briefly join the current and foreground input queues, focus the
        // requested window, then detach immediately. This is the same bounded
        // pattern used by mature desktop automation hosts and avoids burning
        // another model turn on a focus action that only half-landed.
        var foreground = NativeInterop.GetForegroundWindow();
        var currentThread = NativeInterop.GetCurrentThreadId();
        var foregroundThread = foreground == IntPtr.Zero
            ? 0
            : NativeInterop.GetWindowThreadProcessId(foreground, out _);
        var attached = foregroundThread != 0
            && foregroundThread != currentThread
            && NativeInterop.AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            NativeInterop.BringWindowToTop(w.Handle);
            SetForegroundWindow(w.Handle);
        }
        finally
        {
            if (attached)
                NativeInterop.AttachThreadInput(currentThread, foregroundThread, false);
        }
        return NativeInterop.GetForegroundWindow() == w.Handle;
    }

    public static bool FocusWindowByTitle(string titleContains) =>
        FindWindowByTitle(titleContains) is { } w && FocusWindow(w);

    public static bool ResizeWindow(WindowInfo w, int x, int y, int width, int height) =>
        MoveWindow(w.Handle, x, y, width, height, true);

    public static bool ResizeWindowByTitle(string titleContains, int x, int y, int width, int height) =>
        FindWindowByTitle(titleContains) is { } w && ResizeWindow(w, x, y, width, height);

    public static bool CloseWindow(WindowInfo w) =>
        PostMessageW(w.Handle, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

    public static bool CloseWindowByTitle(string titleContains) =>
        FindWindowByTitle(titleContains) is { } w && CloseWindow(w);

    // A program keeps the folder it was started in open. Started in Vantage's own,
    // a Notepad left behind by a run kept Vantage from being replaced or updated.
    private static readonly string LaunchFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>
    /// Polls up to <paramref name="timeoutSeconds"/> for a window whose
    /// title contains the given substring. Returns the match or null.
    /// </summary>
    public static WindowInfo? WaitForWindow(string titleContains, bool appear, int timeoutSeconds)
    {
        if (string.IsNullOrWhiteSpace(titleContains)) return null;
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            var existing = FindWindowByTitle(titleContains);
            if (appear && existing is not null) return existing;
            if (!appear && existing is null) return null;
            Thread.Sleep(150);
        }
        return null;
    }

    // ─── Process actions ──────────────────────────────────────────────

    /// <param name="alsoOpen">More addresses for the browser that is named with the first, each in a tab of its own.</param>
    public static bool LaunchApp(string executable, IReadOnlyList<string>? alsoOpen = null)
    {
        if (string.IsNullOrWhiteSpace(executable)) return false;
        try
        {
            var trimmed = executable.Trim();
            if (BrowserWithAddress(trimmed) is { } page)
            {
                StartByName(page.Program, string.Join(" ", new[] { page.Arguments }.Concat(alsoOpen ?? Array.Empty<string>())));
                return true;
            }
            if (WholeAddress.IsMatch(trimmed) || File.Exists(trimmed))
            {
                Process.Start(new ProcessStartInfo { FileName = trimmed, UseShellExecute = true, WorkingDirectory = LaunchFolder });
                return true;
            }

            var spaceIdx = trimmed.IndexOf(' ');
            if (spaceIdx > 0 && !File.Exists(trimmed))
            {
                var file = trimmed.Substring(0, spaceIdx).Trim('"');
                var args = trimmed.Substring(spaceIdx + 1).Trim();
                try
                {
                    StartByName(file, args);
                    return true;
                }
                catch { /* fall back to direct start below */ }
            }

            StartByName(trimmed, string.Empty);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Why an app did not start: nothing on this PC has that name, or it is here
    /// and would not run. Only called after a launch failed, since it goes
    /// through every installed app.
    /// </summary>
    public static LaunchMiss WhyNotStarted(string executable)
    {
        var name = BrowserWithAddress(executable)?.Program ?? executable.Trim().Trim('"');
        if (File.Exists(name) || Directory.Exists(name)) return new LaunchMiss(false, Array.Empty<string>());
        var shortcuts = SystemFacts.InstalledApps().Apps;
        if (SystemFacts.InstalledPath(name, shortcuts) is not null) return new LaunchMiss(false, Array.Empty<string>());
        var store = SystemFacts.StoreApps();
        return store.Any(app => app.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ? new LaunchMiss(false, Array.Empty<string>())
            : new LaunchMiss(true, SystemFacts.SimilarApps(name, shortcuts, store));
    }

    /// <summary>
    /// Starts a program the way the Run box does. Windows finds a plain name
    /// such as chrome through App Paths in the registry, and that entry can be
    /// out of date: after a user folder was renamed it still named the old one,
    /// so every launch of Chrome failed although its shortcut worked. When
    /// Windows does not find the program, its Start menu shortcut is used.
    /// </summary>
    private static void StartByName(string file, string arguments)
    {
        const int FileNotFound = 2, PathNotFound = 3;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = file, Arguments = arguments, UseShellExecute = true, WorkingDirectory = LaunchFolder });
        }
        // Any other error, such as a declined administrator prompt, stands.
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode is FileNotFound or PathNotFound)
        {
            if (SystemFacts.InstalledPath(file, SystemFacts.InstalledApps().Apps) is { } path)
            {
                CommonUtils.LogDiagnostic("launch-from-start-menu", $"name={file} path={path}");
                Process.Start(new ProcessStartInfo { FileName = path, Arguments = arguments, UseShellExecute = true, WorkingDirectory = LaunchFolder });
                return;
            }
            // An app from the Store has no program Windows finds by name. Paint 3D
            // is tried as Paint with an argument first, so only a whole name counts.
            if (arguments.Length > 0 || SystemFacts.StoreApp(file) is not { } id) throw;
            CommonUtils.LogDiagnostic("launch-store-app", $"name={file} id={id}");
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = @"shell:AppsFolder\" + id, UseShellExecute = true });
        }
    }

    public sealed record ProcessInfo(int Pid, string Name, string MainWindowTitle);

    public static List<ProcessInfo> ListProcesses(string? nameFilter = null)
    {
        var list = new List<ProcessInfo>();
        var procs = Process.GetProcesses();
        try
        {
            foreach (var p in procs)
            {
                try
                {
                    if (nameFilter is { Length: > 0 } &&
                        p.ProcessName.Contains(nameFilter, StringComparison.OrdinalIgnoreCase) == false)
                        continue;
                    list.Add(new ProcessInfo(p.Id, p.ProcessName, p.MainWindowTitle));
                }
                catch
                {
                    // skip processes we can't read
                }
            }
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
        return list;
    }

    public static int KillProcess(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return 0;
        var n = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        var procs = Process.GetProcessesByName(n);
        var killed = 0;
        try
        {
            foreach (var p in procs)
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                    killed++;
                }
                catch { /* ignore ones we can't kill */ }
            }
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
        return killed;
    }

    // ─── PowerShell ───────────────────────────────────────────────────

    public sealed record PowerShellResult(int ExitCode, string StdOut, string StdErr);

    private static string CommandWorkFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "Vantage", "work");
        try
        {
            Directory.CreateDirectory(folder);
            return folder;
        }
        catch
        {
            return Path.GetTempPath();
        }
    }

    /// <summary>
    /// Runs a single PowerShell -Command under powershell.exe with
    /// NoProfile + NonInteractive + a hard timeout. Returns stdout/stderr
    /// for the agent to read. Uses powershell.exe (Windows PowerShell 5.x)
    /// because that's guaranteed to be on the path; pwsh is preferred if
    /// installed.
    /// </summary>
    public static async Task<PowerShellResult> RunPowerShellAsync(
        string command,
        int timeoutMs = 30_000,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command))
            return new PowerShellResult(-1, "", "empty command");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                // A relative path reaches only this folder, not Vantage's own
                // files or wherever Vantage happened to be started from.
                WorkingDirectory = CommandWorkFolder(),
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(command);

            using var proc = Process.Start(psi);
            if (proc is null)
                return new PowerShellResult(-1, "", "failed to start powershell.exe");

            // Capture output incrementally so a timeout still returns whatever
            // the command printed before it was killed.
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var stdoutDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stderrDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            proc.OutputDataReceived += (_, e) => { if (e.Data is null) stdoutDone.TrySetResult(); else lock (stdout) stdout.AppendLine(e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data is null) stderrDone.TrySetResult(); else lock (stderr) stderr.AppendLine(e.Data); };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) => exited.TrySetResult();
            if (proc.HasExited) exited.TrySetResult();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var effectiveTimeoutMs = Math.Clamp(timeoutMs, 1_000, 600_000);
            timeoutCts.CancelAfter(effectiveTimeoutMs);
            try
            {
                // PowerShell's own exit ends the wait. Waiting for its output to
                // close as well hung on any program the command started, such as
                // Start-Process -NoNewWindow or a GUI app run directly, which keeps
                // the pipe open: a finished command waited out its whole time limit
                // and was then reported as killed.
                await exited.Task.WaitAsync(timeoutCts.Token);
                // What is still in the pipe is read for a moment longer.
                await Task.WhenAny(Task.WhenAll(stdoutDone.Task, stderrDone.Task), Task.Delay(1_000, ct));
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                if (ct.IsCancellationRequested) throw;
                string partialStdout, partialStderr;
                lock (stdout) partialStdout = stdout.ToString();
                lock (stderr) partialStderr = stderr.ToString();
                return new PowerShellResult(-1, partialStdout,
                    partialStderr + $"[timeout after {effectiveTimeoutMs}ms] command was killed; use a longer timeout_seconds or run it detached");
            }

            string finalStdout, finalStderr;
            lock (stdout) finalStdout = stdout.ToString();
            lock (stderr) finalStderr = stderr.ToString();
            return new PowerShellResult(proc.ExitCode, finalStdout, finalStderr);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PowerShellResult(-1, "", ex.Message);
        }
    }

    // ─── Mouse move (no click) ─────────────────────────────────────────

    public static void MoveMouse(int x, int y)
    {
        // Re-use the existing primitive — uses SetCursorPos via SendInput.
        WindowsAutomationService.MoveMouse(x, y);
    }

    // ════════════════════════════════════════════════════════════════════
    //  Desktop interaction layer — ports of computer-use-mcp input tools
    // ════════════════════════════════════════════════════════════════════
    //
    //  Provides direct SendInput-based mouse + keyboard, clipboard, and
    //  display queries. Implemented in-process (no subprocess) so the
    //  agent's per-step budget stays tight. Coordinates use the Win32
    //  *virtual-screen* pixel space (origin top-left of the primary
    //  monitor, extending to secondary monitors), which is what the agent
    //  sees in its screenshots and what GetCursorPos reports.
    //
    //  Tool surface covered (action names in VantageACI.ExecuteAsync):
    //    • click    — left/right/middle, single/double/triple
    //    • scroll   — mouse-wheel
    //    • drag     — left/right press, move, release
    //    • type_text — Unicode via KEYEVENTF_UNICODE
    //    • press_key — single keystroke or chord (ctrl+s, win+e, return)
    //    • hold_key  — modifier-down without release (for chords)
    //    • read_clipboard / write_clipboard
    //    • frontmost_app — top-level foreground window
    //    • list_apps     — distinct visible processes
    //    • displays      — list monitors with DPI

    public enum ClickButton { Left, Right, Middle }

    public sealed record DisplayInfo(
        int Index,
        string DeviceName,
        int Width,
        int Height,
        int Dpi,
        bool Primary,
        int OriginX,
        int OriginY);

    // ─── SendInput structs and constants ───────────────────────────────

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTDATA
    {
        [FieldOffset(0)] public MOUSEINPUT Mouse;
        [FieldOffset(0)] public KEYBDINPUT Keyboard;
    }

    public sealed record AppLaunchResult(bool Started, bool Focused, WindowInfo? Window);

    /// <summary>
    /// Launch an app, wait for its visible window, and focus that window in
    /// one bounded operation. A launch action should leave the next action
    /// ready to type or click; returning while the shell is still creating
    /// the window forces the model into redundant Run/Search/focus turns.
    /// </summary>
    public static async Task<AppLaunchResult> LaunchAndFocusAppAsync(
        string executable,
        int timeoutMs = 6_000,
        CancellationToken ct = default,
        IReadOnlyList<string>? alsoOpen = null)
    {
        if (string.IsNullOrWhiteSpace(executable))
            return new AppLaunchResult(false, false, null);

        var titlesBefore = new Dictionary<IntPtr, string>();
        foreach (var window in ListVisibleWindows()) titlesBefore[window.Handle] = window.Title;
        if (!LaunchApp(executable, alsoOpen))
            return new AppLaunchResult(false, false, null);
        if (WebAddress(executable) is not null)
            return await FocusWebPageAsync(titlesBefore, NamedBrowser(executable), Math.Clamp(timeoutMs, 500, 15_000), ct);

        var budget = Math.Clamp(timeoutMs, 500, 15_000);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        WindowInfo? lastCandidate = null;
        while (waited.ElapsedMilliseconds < budget)
        {
            ct.ThrowIfCancellationRequested();
            lastCandidate = PickAppWindow(ListVisibleWindows(), titlesBefore, executable,
                window => WindowMatchesLaunchTarget(window, executable), waited.ElapsedMilliseconds);

            if (lastCandidate is not null && FocusWindow(lastCandidate))
                return new AppLaunchResult(true, true, lastCandidate);

            await Task.Delay(25, ct);
        }

        return new AppLaunchResult(true, false, lastCandidate);
    }

    // How long an open window gets to show the new document it was asked for.
    private const int NewDocumentMs = 1_500;

    /// <summary>
    /// The window a launched app is in: a new one, or one that was already open.
    /// An open Notepad puts the new document in a tab of the same window a moment
    /// later. Taken at once, the window still named summary.txt, so a run typed
    /// that file's last line into an untitled document and never saved it.
    /// </summary>
    internal static WindowInfo? PickAppWindow(
        IReadOnlyList<WindowInfo> windows, IReadOnlyDictionary<IntPtr, string> titlesBefore, string executable,
        Func<WindowInfo, bool> matches, long elapsedMs)
    {
        var opened = windows.Where(window => !titlesBefore.ContainsKey(window.Handle)).ToList();
        if (opened.FirstOrDefault(matches) is { } fresh) return fresh;
        var alreadyOpen = windows.Where(window => titlesBefore.ContainsKey(window.Handle) && matches(window)).ToList();
        if (alreadyOpen.FirstOrDefault(window => titlesBefore[window.Handle] != window.Title) is { } changed) return changed;
        if (alreadyOpen.FirstOrDefault() is not { } same) return opened.Count == 1 ? opened[0] : null;
        // Calculator always opens another window, which took the front from the old one
        // a moment after the first sum was typed there.
        var opensAnother = ShellDialect.IsCalculator(same.Title);
        var showsDocument = same.Title.Contains(" - ", StringComparison.Ordinal);
        var askedFor = System.IO.Path.GetFileName(executable.Trim().Trim('"'));
        var showsWhatWasAsked = askedFor.Contains('.') && same.Title.Contains(askedFor, StringComparison.OrdinalIgnoreCase);
        return (showsDocument || opensAnother) && !showsWhatWasAsked && elapsedMs < NewDocumentMs ? null : same;
    }

    private static readonly System.Text.RegularExpressions.Regex WholeAddress = new(
        @"^[a-z][a-z0-9+.-]+:(?://|https?://)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    // A page that is a file: its window goes by the page's title, never by the file's name.
    private static readonly System.Text.RegularExpressions.Regex WebPageFile = new(
        @"^file:///[^\s""]+\.html?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex ProgramThenAddress = new(
        @"^(?:start\s+(?:""""\s+)?)?(?:""(?<program>[^""]+)""|(?<program>[^""]+?))\s+(?<options>(?:--?[^\s""]+\s+)*)""?(?<address>(?:https?://|file:///)[^\s""]+)""?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// A browser named together with the page it should open, or null. The whole of
    /// "msedge https://…" was started as if it were one address, which failed, and
    /// Edge was then listed as an app this computer does not have.
    /// </summary>
    internal static (string Program, string Arguments, string Address)? BrowserWithAddress(string target)
    {
        var match = ProgramThenAddress.Match(target.Trim());
        if (!match.Success) return null;
        var program = match.Groups["program"].Value.Trim();
        program = program.ToLowerInvariant() switch
        {
            "edge" or "microsoft edge" => "msedge",
            "google chrome" => "chrome",
            "mozilla firefox" => "firefox",
            _ => program,
        };
        if (!BrowserPolicy.IsBrowserProcess(System.IO.Path.GetFileNameWithoutExtension(program))) return null;
        var address = match.Groups["address"].Value;
        return (program, match.Groups["options"].Value + address, address);
    }

    /// <summary>
    /// The page a launch opens, or null when it opens an app. "microsoft-edge:" in
    /// front of an address is how Windows itself asks for a page in Edge.
    /// </summary>
    internal static string? WebAddress(string target)
    {
        const string edge = "microsoft-edge:";
        if (BrowserWithAddress(target) is { } page) return page.Address;
        var address = target.Trim();
        if (address.StartsWith(edge, StringComparison.OrdinalIgnoreCase)) address = address[edge.Length..].TrimStart('/');
        return address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || address.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || WebPageFile.IsMatch(address)
            ? address
            : null;
    }

    // A page opens in a tab of a browser that is already running, so there is no
    // new window, and the address is not in the title. Looking for either took the
    // full 8 seconds for every page that was opened.
    private const int SameTitleAfterMs = 1_500;
    private const int TitleSettledMs = 400;
    private const int TitleSettleBudgetMs = 3_000;

    /// <summary>
    /// The browser window that shows a page just opened: a new one, one whose title
    /// changed, or after a while the browser in front, as when the same page was open.
    /// </summary>
    internal static WindowInfo? PickWebWindow(
        IReadOnlyList<WindowInfo> browsers, IReadOnlyDictionary<IntPtr, string> titlesBefore, IntPtr foreground, long elapsedMs) =>
        browsers.FirstOrDefault(window => !titlesBefore.ContainsKey(window.Handle))
        ?? browsers.FirstOrDefault(window => window.Handle == foreground && titlesBefore[window.Handle] != window.Title)
        ?? browsers.FirstOrDefault(window => titlesBefore[window.Handle] != window.Title)
        ?? (elapsedMs >= SameTitleAfterMs ? browsers.FirstOrDefault(window => window.Handle == foreground) : null);

    /// <summary>The browser a launch names, as its process is called, or null when Windows picks one.</summary>
    internal static string? NamedBrowser(string executable) =>
        BrowserWithAddress(executable) is { } page ? System.IO.Path.GetFileNameWithoutExtension(page.Program)
        : executable.Trim().StartsWith("microsoft-edge:", StringComparison.OrdinalIgnoreCase) ? "msedge"
        : null;

    // After this long a named browser has handed the page to another, as Internet Explorer does to Edge.
    private const int OtherBrowserAfterMs = 4_000;

    /// <summary>
    /// The windows the page can be in. A video in Chrome that moved on to its next
    /// title must not be taken for the page Edge was asked to open.
    /// </summary>
    internal static List<WindowInfo> BrowserWindows(IEnumerable<WindowInfo> windows, Func<WindowInfo, string?> processOf, string? named, long elapsedMs) =>
        windows.Where(window => processOf(window) is { } process && BrowserPolicy.IsBrowserProcess(process)
            && (named is null || elapsedMs >= OtherBrowserAfterMs || process.Equals(named, StringComparison.OrdinalIgnoreCase))).ToList();

    internal static async Task<AppLaunchResult> FocusWebPageAsync(IReadOnlyDictionary<IntPtr, string> titlesBefore, string? named, int timeoutMs, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        WindowInfo? candidate = null;
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            var browsers = BrowserWindows(ListVisibleWindows(), ProcessNameOf, named, watch.ElapsedMilliseconds);
            candidate = PickWebWindow(browsers, titlesBefore, NativeInterop.GetForegroundWindow(), watch.ElapsedMilliseconds);
            if (candidate is not null && FocusWindow(candidate))
                return new AppLaunchResult(true, true, await WaitForTitleAsync(candidate, ct));
            await Task.Delay(50, ct);
        }
        return new AppLaunchResult(true, false, candidate);
    }

    // A new tab is first called "Untitled" or by its address. The next step reads
    // the page, so give it a moment to become the one that was asked for.
    private static async Task<WindowInfo> WaitForTitleAsync(WindowInfo window, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var settled = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < TitleSettleBudgetMs)
        {
            await Task.Delay(50, ct);
            var now = ListVisibleWindows().FirstOrDefault(other => other.Handle == window.Handle);
            if (now is null) break;
            if (now.Title != window.Title)
            {
                window = now;
                settled.Restart();
            }
            if (settled.ElapsedMilliseconds >= TitleSettledMs && !IsLoadingTitle(window.Title)) break;
        }
        return window;
    }

    internal static bool IsLoadingTitle(string title) =>
        BrowserPolicy.IsBlankTab(title)
        || title.StartsWith("Untitled", StringComparison.OrdinalIgnoreCase)
        || title.StartsWith("http", StringComparison.OrdinalIgnoreCase)
        || (title.Split(' ')[0] is var first && first.Contains('/') && first.Contains('.'));

    private static string? ProcessNameOf(WindowInfo window)
    {
        try
        {
            using var process = Process.GetProcessById((int)window.Pid);
            return process.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    internal static bool WindowMatchesLaunchTarget(WindowInfo window, string executable) =>
        MatchesLaunchTarget(window.Title, () =>
        {
            try
            {
                using var process = Process.GetProcessById((int)window.Pid);
                return process.ProcessName;
            }
            catch
            {
                return string.Empty;
            }
        }, executable);

    /// <summary>True when the window with this title and process is the one this launch asks for.</summary>
    internal static bool MatchesLaunchTarget(string title, Func<string> processOf, string executable)
    {
        var normalizedTarget = executable.Trim();
        var hint = normalizedTarget.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase)
            ? "settings"
            : Path.GetFileNameWithoutExtension(normalizedTarget);
        if (string.IsNullOrWhiteSpace(hint)) return false;

        var aliases = hint.ToLowerInvariant() switch
        {
            "calc" => new[] { "calc", "calculator", "calculatorapp" },
            "mspaint" => new[] { "mspaint", "paint" },
            "msedge" => new[] { "msedge", "edge" },
            "wt" => new[] { "wt", "windowsterminal", "terminal" },
            "settings" => new[] { "settings", "systemsettings" },
            _ => new[] { hint },
        };

        var processName = processOf();
        return aliases.Any(alias =>
            title.Contains(alias, StringComparison.OrdinalIgnoreCase)
            || processName.Contains(alias, StringComparison.OrdinalIgnoreCase));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTDATA data;
    }

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "SendInput")]
    private static extern uint SendInputRaw(uint nInputs, INPUT[] pInputs, int cbSize);

    // Every synthetic key and click passes here, and none may reach Vantage's
    // own window. Releasing a key or button is always allowed.
    private static uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize)
    {
        const uint PressOrWheel = 0x0002 | 0x0008 | 0x0020 | 0x0800 | 0x1000;
        var keyDown = pInputs.Any(input => input.type == INPUT_KEYBOARD && (input.data.Keyboard.dwFlags & KEYEVENTF_KEYUP) == 0);
        var press = pInputs.Any(input => input.type == INPUT_MOUSE && (input.data.Mouse.dwFlags & PressOrWheel) != 0);
        // Once the user uses the mouse or keyboard, the rest of the action is not sent.
        if (keyDown || press) UserInputWatcher.ThrowIfUserTookOver();
        if (keyDown) SelfInputGuard.CheckKeys();
        if (press)
        {
            // A click that first moves the pointer lands where it moves to.
            var move = pInputs.FirstOrDefault(input => input.type == INPUT_MOUSE && (input.data.Mouse.dwFlags & MOUSEEVENTF_ABSOLUTE) != 0);
            if ((move.data.Mouse.dwFlags & MOUSEEVENTF_ABSOLUTE) != 0)
            {
                var (width, height, originX, originY) = VirtualScreen();
                var x = originX + (int)((long)move.data.Mouse.dx * width / 65535);
                var y = originY + (int)((long)move.data.Mouse.dy * height / 65535);
                AgentOverlay.KeepClearOf(x, y);
                SelfInputGuard.CheckPoint(x, y);
                AgentOverlay.MarkPoint(x, y);
            }
            else SelfInputGuard.CheckCursor();
        }
        return SendInputRaw(nInputs, pInputs, cbSize);
    }

    /// <summary>
    /// Verifies the managed SendInput structs match the Win32 ABI without
    /// injecting any input. Kept public so the headless probe can guard the
    /// explicit union layout in CI and local release checks.
    /// </summary>
    public static bool ValidateNativeInputLayout()
    {
        var expectedInputSize = IntPtr.Size == 8 ? 40 : 28;
        var expectedUnionOffset = IntPtr.Size == 8 ? 8 : 4;
        var expectedKeyboardSize = IntPtr.Size == 8 ? 24 : 16;

        return Marshal.SizeOf<INPUT>() == expectedInputSize
            && Marshal.OffsetOf<INPUT>(nameof(INPUT.data)).ToInt32() == expectedUnionOffset
            && Marshal.SizeOf<INPUTDATA>() == Marshal.SizeOf<MOUSEINPUT>()
            && Marshal.SizeOf<KEYBDINPUT>() == expectedKeyboardSize
            && Marshal.OffsetOf<KEYBDINPUT>(nameof(KEYBDINPUT.wScan)).ToInt32() == 2
            && Marshal.OffsetOf<KEYBDINPUT>(nameof(KEYBDINPUT.dwFlags)).ToInt32() == 4;
    }

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(
        IntPtr hProcess, uint flags, StringBuilder lpExeName, ref uint lpdwSize);

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(
        IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(
        IntPtr hmonitor, uint dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    private const uint MDT_EFFECTIVE_DPI = 0;

    /// <summary>
    /// Reads the on-screen rectangle (in PHYSICAL pixels) of the given
    /// window. Coordinates are screen-space, not client-space, so a
    /// maximized window's RECT covers the entire visible work area
    /// minus the taskbar. False on invalid handles.
    /// </summary>
    public static bool TryGetWindowBounds(IntPtr hwnd, out (int Left, int Top, int Right, int Bottom) bounds)
    {
        bounds = default;
        if (hwnd == IntPtr.Zero) return false;
        if (!GetWindowRect(hwnd, out var r)) return false;
        bounds = (r.Left, r.Top, r.Right, r.Bottom);
        return true;
    }

    /// <summary>Same as <see cref="TryGetWindowBounds"/> but returns a
    /// logical-pixel center coordinate (the agent reasons in logical pixels;
    /// <see cref="WindowsAutomationService.LeftClick(int,int)"/> expects them
    /// too). Pass the result directly to LeftClick / MoveMouse.</summary>
    public static bool TryGetWindowCenterLogical(IntPtr hwnd, out int cx, out int cy)
    {
        cx = cy = 0;
        if (!TryGetWindowBounds(hwnd, out var b)) return false;
        var geo = WindowsAutomationService.GetPrimaryMonitor();
        if (geo.LogicalToPhysicalScale <= 0) return false;
        double physCx = (b.Left + b.Right)  * 0.5;
        double physCy = (b.Top  + b.Bottom) * 0.5;
        if (physCx < 0 || physCy < 0
            || physCx >= geo.PhysicalWidth
            || physCy >= geo.PhysicalHeight)
        {
            return false;
        }
        // Round-to-nearest and clamp to monitor bounds.
        cx = (int)Math.Round(physCx / geo.LogicalToPhysicalScale);
        cy = (int)Math.Round(physCy / geo.LogicalToPhysicalScale);
        cx = Math.Clamp(cx, 0, geo.LogicalWidth  - 1);
        cy = Math.Clamp(cy, 0, geo.LogicalHeight - 1);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalSize(IntPtr hMem);

    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int vKey);

    // ─── Virtual-screen helpers ────────────────────────────────────────

    private static (int Width, int Height, int OriginX, int OriginY) VirtualScreen()
    {
        // Use GetSystemMetrics for SM_CXVIRTUALSCREEN etc.
        // P/Invoke wrapped inline to keep this file self-contained.
        var w = (int)NativeGetSys(SM_CXVIRTUALSCREEN);
        var h = (int)NativeGetSys(SM_CYVIRTUALSCREEN);
        var x = (int)NativeGetSys(SM_XVIRTUALSCREEN);
        var y = (int)NativeGetSys(SM_YVIRTUALSCREEN);
        if (w <= 0 || h <= 0) { w = (int)NativeGetSys(SM_CXSCREEN); h = (int)NativeGetSys(SM_CYSCREEN); x = 0; y = 0; }
        return (w, h, x, y);
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
    private static uint NativeGetSys(int idx) => (uint)GetSystemMetrics(idx);

    private static (int abs, int ord) ToAbsolute(int pixel, int axisSize)
    {
        if (axisSize <= 0) return (0, 0);
        // MOUSEEVENTF_ABSOLUTE maps the virtual screen to [0, 65535]
        var abs = (int)Math.Round(65535.0 * pixel / Math.Max(axisSize - 1, 1));
        if (abs < 0) abs = 0;
        if (abs > 65535) abs = 65535;
        return (abs, pixel);
    }

    // ─── Mouse — clicks / scroll / drag ────────────────────────────────

    /// <summary>
    /// Click at logical (x, y). Supports left / right / middle and
    /// single / double / triple. Coordinates are pixel coordinates in
    /// the virtual-screen space (what the agent sees on a screenshot).
    /// </summary>
    public static bool Click(int x, int y, ClickButton button = ClickButton.Left, int count = 1)
    {
        if (count < 1 || count > 3) count = 1;
        var (vw, vh, ox, oy) = VirtualScreen();
        var (ax, _) = ToAbsolute(x - ox, vw);
        var (ay, _) = ToAbsolute(y - oy, vh);
        uint downFlag, upFlag;
        switch (button)
        {
            case ClickButton.Right: downFlag = MOUSEEVENTF_RIGHTDOWN; upFlag = MOUSEEVENTF_RIGHTUP; break;
            case ClickButton.Middle: downFlag = MOUSEEVENTF_MIDDLEDOWN; upFlag = MOUSEEVENTF_MIDDLEUP; break;
            default: downFlag = MOUSEEVENTF_LEFTDOWN; upFlag = MOUSEEVENTF_LEFTUP; break;
        }
        var ok = true;
        for (int i = 0; i < count; i++)
        {
            // Move + first DOWN
            var inputs = new[]
            {
                MakeMouse(ax, ay, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK),
                MakeMouse(ax, ay, downFlag),
                MakeMouse(ax, ay, upFlag),
            };
            if (i < count - 1)
            {
                // brief pause between click halves
                Thread.Sleep(5);
                inputs = new[]
                {
                    MakeMouse(ax, ay, downFlag),
                    MakeMouse(ax, ay, upFlag),
                };
            }
            uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
            if (sent != inputs.Length) ok = false;
            // Gap between full click repetitions for double/triple
            if (i < count - 1) Thread.Sleep(15);
        }
        return ok;
    }

    private static INPUT MakeMouse(int absX, int absY, uint flags, uint wheel = 0)
    {
        return new INPUT
        {
            type = INPUT_MOUSE,
            data = new INPUTDATA
            {
                Mouse = new MOUSEINPUT
                {
                    dx = absX,
                    dy = absY,
                    mouseData = wheel,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                }
            }
        };
    }

    /// <summary>
    /// Mouse-wheel scroll at (x, y). Positive delta scrolls up, negative
    /// scrolls down. One WHEEL_DELTA (120) = one notch.
    /// </summary>
    public static bool Scroll(int x, int y, int delta)
    {
        var (vw, vh, ox, oy) = VirtualScreen();
        var (ax, _) = ToAbsolute(x - ox, vw);
        var (ay, _) = ToAbsolute(y - oy, vh);
        var inputs = new[]
        {
            MakeMouse(ax, ay, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0u),
            MakeMouse(ax, ay, MOUSEEVENTF_WHEEL, (uint)delta),
        };
        uint sent = SendInput(2, inputs, Marshal.SizeOf<INPUT>());
        return sent == 2;
    }

    /// <summary>Read the current cursor position in virtual-screen pixels.</summary>
    public static (int X, int Y) GetCursorPosition()
    {
        if (GetCursorPos(out var pt)) return (pt.x, pt.y);
        return (0, 0);
    }

    // ─── Keyboard — type / press / hold ───────────────────────────────

    private static readonly Dictionary<string, ushort> VkMap = new(StringComparer.OrdinalIgnoreCase)
    {
        // Modifiers
        ["shift"] = 0x10, ["ctrl"] = 0x11, ["control"] = 0x11, ["alt"] = 0x12,
        ["lwin"] = 0x5B, ["rwin"] = 0x5C, ["win"] = 0x5B, ["meta"] = 0x5B,
        ["caps"] = 0x14, ["capslock"] = 0x14,
        // Whitespace / editing
        ["enter"] = 0x0D, ["return"] = 0x0D, ["esc"] = 0x1B, ["escape"] = 0x1B,
        ["tab"] = 0x09, ["space"] = 0x20, ["spacebar"] = 0x20,
        ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E,
        ["insert"] = 0x2D, ["ins"] = 0x2D, ["home"] = 0x24, ["end"] = 0x23,
        ["pageup"] = 0x21, ["pgup"] = 0x21, ["pagedown"] = 0x22, ["pgdn"] = 0x22,
        // Arrows
        ["left"] = 0x25, ["right"] = 0x27, ["up"] = 0x26, ["down"] = 0x28,
        // Locks + special
        ["numlock"] = 0x90, ["scrolllock"] = 0x91, ["print"] = 0x2A, ["printscreen"] = 0x2C,
        ["pause"] = 0x13, ["break"] = 0x13, ["menu"] = 0x5D, ["apps"] = 0x5D,
        // Function keys
        ["f1"] = 0x70, ["f2"] = 0x71, ["f3"] = 0x72, ["f4"] = 0x73,
        ["f5"] = 0x74, ["f6"] = 0x75, ["f7"] = 0x76, ["f8"] = 0x77,
        ["f9"] = 0x78, ["f10"] = 0x79, ["f11"] = 0x7A, ["f12"] = 0x7B,
        ["f13"] = 0x7C, ["f14"] = 0x7D, ["f15"] = 0x7E, ["f16"] = 0x7F,
        ["f17"] = 0x80, ["f18"] = 0x81, ["f19"] = 0x82, ["f20"] = 0x83,
        ["f21"] = 0x84, ["f22"] = 0x85, ["f23"] = 0x86, ["f24"] = 0x87,
        // OEM / top-row symbols on a US keyboard
        ["minus"] = 0xBD, ["equals"] = 0xBB, ["comma"] = 0xBC, ["period"] = 0xBE,
        ["slash"] = 0xBF, ["backslash"] = 0xDC, ["semicolon"] = 0xBA,
        ["quote"] = 0xDE, ["apostrophe"] = 0xDE,
        ["bracketleft"] = 0xDB, ["bracketright"] = 0xDD,
        ["grave"] = 0xC0, ["tilde"] = 0xC0,
    };

    /// <summary>
    /// Convert a token from the { name | + VK } form into a virtual-key
    /// code. Letters and digits come through unchanged (uppercase).
    /// </summary>
    private static ushort? TokenToVk(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        token = token.Trim();
        if (VkMap.TryGetValue(token, out var vk)) return vk;
        if (token.Length == 1)
        {
            char c = token[0];
            if (char.IsLetterOrDigit(c)) return (ushort)char.ToUpperInvariant(c);
            return null;
        }
        if (token.StartsWith("VK_", StringComparison.OrdinalIgnoreCase) &&
            ushort.TryParse(token.AsSpan(3), System.Globalization.NumberStyles.HexNumber, null, out var vkHex))
            return vkHex;
        return null;
    }

    /// <summary>
    /// Type the given text one character at a time using
    /// KEYEVENTF_UNICODE — handles any Unicode codepoint, not just ASCII.
    /// </summary>
    public static int TypeText(string text, int perCharDelayMs = 0)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var typed = 0;
        Span<char> utf16 = stackalloc char[2];
        foreach (var rune in text.EnumerateRunes())
        {
            if (TrySendLineBreak(rune, out var lineBreakSent))
            {
                if (!lineBreakSent) return typed;
                typed++;
                continue;
            }
            var units = rune.EncodeToUtf16(utf16);
            var inputs = new INPUT[units * 2];
            var n = 0;
            for (var i = 0; i < units; i++)
            {
                WriteKbd(inputs, n++, wVk: 0, wScan: utf16[i], flags: KEYEVENTF_UNICODE);
                WriteKbd(inputs, n++, wVk: 0, wScan: utf16[i], flags: KEYEVENTF_UNICODE | KEYEVENTF_KEYUP);
            }
            var sent = SendInput((uint)n, inputs, Marshal.SizeOf<INPUT>());
            if (sent != (uint)n) return typed;
            typed++;
            if (perCharDelayMs > 0) Thread.Sleep(perCharDelayMs);
        }
        return typed;
    }

    public static async Task<int> TypeTextAsync(
        string text,
        int perCharDelayMs,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var typed = 0;
        var utf16 = new char[2];
        foreach (var rune in text.EnumerateRunes())
        {
            ct.ThrowIfCancellationRequested();
            if (TrySendLineBreak(rune, out var lineBreakSent))
            {
                if (!lineBreakSent) return typed;
                typed++;
                continue;
            }
            var units = rune.EncodeToUtf16(utf16);
            var inputs = new INPUT[units * 2];
            var n = 0;
            for (var i = 0; i < units; i++)
            {
                WriteKbd(inputs, n++, wVk: 0, wScan: utf16[i], flags: KEYEVENTF_UNICODE);
                WriteKbd(inputs, n++, wVk: 0, wScan: utf16[i], flags: KEYEVENTF_UNICODE | KEYEVENTF_KEYUP);
            }
            var sent = SendInput((uint)n, inputs, Marshal.SizeOf<INPUT>());
            if (sent != (uint)n) return typed;
            typed++;
            if (perCharDelayMs > 0) await Task.Delay(perCharDelayMs, ct);
        }
        return typed;
    }

    /// <summary>
    /// A line break sent as a Unicode character is dropped by most apps, so it
    /// has to be the Enter key. The CR of a CRLF pair is skipped, otherwise each
    /// break would press Enter twice.
    /// </summary>
    private static bool TrySendLineBreak(Rune rune, out bool sent)
    {
        sent = true;
        if (rune.Value == '\r') return true;
        if (rune.Value != '\n') return false;
        var inputs = new INPUT[2];
        WriteKbd(inputs, 0, wVk: 0x0D, wScan: 0, flags: 0);
        WriteKbd(inputs, 1, wVk: 0x0D, wScan: 0, flags: KEYEVENTF_KEYUP);
        sent = SendInput(2, inputs, Marshal.SizeOf<INPUT>()) == 2;
        return true;
    }

    private static void WriteKbd(INPUT[] arr, int idx, ushort wVk, ushort wScan, uint flags)
    {
        arr[idx] = new INPUT
        {
            type = INPUT_KEYBOARD,
            data = new INPUTDATA
            {
                Keyboard = new KEYBDINPUT
                {
                    wVk = wVk,
                    wScan = wScan,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                }
            }
        };
    }

    /// <summary>
    /// Press a chord like "ctrl+s" / "ctrl+shift+alt+escape" / "win+e" /
    /// "Return" / "F5". Modifiers go down in order, the main key goes
    /// down then up, then modifiers release in reverse order.
    /// </summary>
    public static bool PressKey(string combo)
    {
        if (string.IsNullOrWhiteSpace(combo)) return false;
        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;
        var vks = new ushort[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            var v = TokenToVk(parts[i]);
            if (v is null) return false;
            vks[i] = v.Value;
        }
        var inputs = new List<INPUT>(vks.Length * 2 + 2);
        for (int i = 0; i < vks.Length - 1; i++)
            inputs.Add(MakeKey(vks[i], false));
        inputs.Add(MakeKey(vks[^1], false));
        inputs.Add(MakeKey(vks[^1], true));
        for (int i = vks.Length - 2; i >= 0; i--)
            inputs.Add(MakeKey(vks[i], true));
        uint sent = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
        return sent == (uint)inputs.Count;
    }

    /// <summary>Hold a virtual key down (for multi-step chord assembly). Call KeyUp to release.</summary>
    public static bool KeyDown(string key) => SendOneKey(key, up: false);

    /// <summary>Release a previously held virtual key.</summary>
    public static bool KeyUp(string key) => SendOneKey(key, up: true);

    private static bool SendOneKey(string key, bool up)
    {
        var v = TokenToVk(key);
        if (v is null) return false;
        var input = MakeKey(v.Value, up);
        uint sent = SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        return sent == 1;
    }

    private static INPUT MakeKey(ushort vk, bool up)
    {
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            data = new INPUTDATA
            {
                Keyboard = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = 0,
                    dwFlags = up ? KEYEVENTF_KEYUP : 0u,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero,
                }
            }
        };
    }

    public static bool IsKeyDown(ushort vk) => (GetKeyState(vk) & 0x8000) != 0;

    // ─── Clipboard ────────────────────────────────────────────────────

    /// <summary>
    /// Read the current clipboard contents as UTF-16 text. Returns null
    /// if the clipboard is empty or holds a non-text format. Owns all
    /// clipboard handles internally so callers don't need to dispose
    /// anything.
    /// </summary>
    public static string? ReadClipboard()
    {
        if (!OpenClipboard(IntPtr.Zero)) return null;
        try
        {
            if (!IsClipboardFormatAvailable(CF_UNICODETEXT)) return null;
            var hData = GetClipboardData(CF_UNICODETEXT);
            if (hData == IntPtr.Zero) return null;
            var ptr = GlobalLock(hData);
            if (ptr == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(ptr); }
            finally { GlobalUnlock(hData); }
        }
        finally { CloseClipboard(); }
    }

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    /// <summary>
    /// Replace the clipboard contents with the given UTF-16 text.
    /// </summary>
    public static bool WriteClipboard(string text)
    {
        if (text is null) return false;
        if (!OpenClipboard(IntPtr.Zero)) return false;
        try
        {
            EmptyClipboard();
            var bytes = (uint)((text.Length + 1) * 2);
            var hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
            if (hGlobal == IntPtr.Zero) return false;
            var dest = GlobalLock(hGlobal);
            if (dest == IntPtr.Zero) { GlobalFree(hGlobal); return false; }
            try { Marshal.Copy(System.Text.Encoding.Unicode.GetBytes(text + '\0'), 0, dest, (int)bytes); }
            finally { GlobalUnlock(hGlobal); }
            var hSet = SetClipboardData(CF_UNICODETEXT, hGlobal);
            // If SetClipboardData succeeded, the system owns the handle.
            if (hSet == IntPtr.Zero) { GlobalFree(hGlobal); return false; }
            return true;
        }
        finally { CloseClipboard(); }
    }

    // ─── Foreground / running apps ─────────────────────────────────────

    /// <summary>
    /// Returns the foreground window plus its owning process name and pid.
    /// Useful as a one-shot "which app am I on now" probe for the agent.
    /// </summary>
    public static (WindowInfo Window, string ProcessName)? GetFrontmostApp()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return null;
        var len = GetWindowTextLengthW(hwnd);
        if (len == 0) return null;
        var title = new StringBuilder(len + 1);
        GetWindowTextW(hwnd, title, title.Capacity);
        var cls = new StringBuilder(256);
        GetClassNameW(hwnd, cls, cls.Capacity);
        GetWindowThreadProcessId(hwnd, out var pid);
        var procName = TryGetProcessName(pid) ?? "unknown";
        return (new WindowInfo(hwnd, pid, title.ToString(), cls.ToString()), procName);
    }

    private static string? TryGetProcessName(uint pid)
    {
        try
        {
            var hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return null;
            try
            {
                var buf = new StringBuilder(1024);
                var size = (uint)buf.Capacity;
                if (QueryFullProcessImageNameW(hProc, 0, buf, ref size))
                {
                    var fullPath = buf.ToString();
                    return System.IO.Path.GetFileNameWithoutExtension(fullPath);
                }
                return null;
            }
            finally { CloseHandle(hProc); }
        }
        catch { return null; }
    }

    private static readonly HashSet<uint> _seenFrontmostPids = new();
    /// <summary>
    /// Returns one entry per process that owns at least one visible
    /// top-level window. Sorted by process name for stable output.
    /// </summary>
    public static List<(int Pid, string Name, string Title, IntPtr Hwnd)> ListRunningApps()
    {
        var map = new Dictionary<int, (string Name, string Title, IntPtr Hwnd)>();
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            GetWindowThreadProcessId(hWnd, out var pid);
            // de-dup to first-seen window per pid
            if (map.ContainsKey((int)pid)) return true;
            var len = GetWindowTextLengthW(hWnd);
            if (len == 0) return true;
            var title = new StringBuilder(len + 1);
            GetWindowTextW(hWnd, title, title.Capacity);
            if (string.IsNullOrWhiteSpace(title.ToString())) return true;
            var name = TryGetProcessName(pid) ?? "<unknown>";
            map[(int)pid] = (name, title.ToString(), hWnd);
            return true;
        }, IntPtr.Zero);
        return map.Select(kv => (kv.Key, kv.Value.Name, kv.Value.Title, kv.Value.Hwnd))
                 .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                 .ToList();
    }

    // ─── Displays ──────────────────────────────────────────────────────

    public static List<DisplayInfo> GetDisplays()
    {
        var list = new List<DisplayInfo>();
        var primaryW = (int)NativeGetSys(SM_CXSCREEN);
        bool Callback(IntPtr hMon, IntPtr hdc, ref RECT rc, IntPtr data)
        {
            var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfoW(hMon, ref mi)) return true;
            GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out var dpi, out _);
            var rect = mi.rcMonitor;
            var isPrimary = mi.dwFlags != 0; // MONITORINFOF_PRIMARY
            list.Add(new DisplayInfo(
                Index: list.Count,
                DeviceName: mi.szDevice,
                Width: rect.Right - rect.Left,
                Height: rect.Bottom - rect.Top,
                Dpi: (int)dpi,
                Primary: isPrimary,
                OriginX: rect.Left,
                OriginY: rect.Top));
            return true;
        }
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Callback, IntPtr.Zero);
        return list;
    }

    // ─── Rich per-app / per-window state for the agent prompt ────────
    //
    // The agent needs to know not just "this process exists" but
    // "this process exists AND has a visible window AND its main
    // window is at (x,y) sized WxH AND here's the exe path so the
    // agent can launch a fresh copy / focus by title / kill it
    // without guessing." These helpers produce that structured view
    // in one Win32 sweep. Cheap (~5-15 ms) so they can run on every
    // agent step.

    public sealed record RunningAppInfo(
        int Pid,
        string ProcessName,
        string? ExecutablePath,
        string MainWindowTitle,
        IntPtr MainWindowHandle,
        DateTime? StartedAt,
        bool HasVisibleWindow,
        bool IsForeground);

    public sealed record WindowStateInfo(
        IntPtr Handle,
        int Pid,
        string ProcessName,
        string Title,
        string ClassName,
        string State,    // "maximized" | "minimized" | "normal" | "fullscreen"
        int X, int Y, int Width, int Height,
        bool IsForeground);

    /// <summary>
    /// Enumerate every running process that owns at least one visible
    /// top-level window. Returns rich metadata (pid, exe path,
    /// started-at, has-window, is-foreground) so the agent can decide
    /// which app to focus / launch / kill without re-querying.
    ///
    /// Excludes background-only processes (no visible window) so the
    /// agent's prompt only sees apps the user can actually interact
    /// with. Capped at 16 entries to keep the per-step prompt small.
    /// </summary>
    public static List<RunningAppInfo> ListRunningAppsRich()
    {
        // Map PID -> (MainWindowHandle, Title). First visible window
        // per process wins; consistent with ListRunningApps.
        var windowByPid = new Dictionary<int, (IntPtr Hwnd, string Title)>();
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            var len = GetWindowTextLengthW(hWnd);
            if (len == 0) return true;
            var sb = new StringBuilder(len + 1);
            GetWindowTextW(hWnd, sb, sb.Capacity);
            var title = sb.ToString();
            if (string.IsNullOrWhiteSpace(title)) return true;
            GetWindowThreadProcessId(hWnd, out var pid);
            if (!windowByPid.ContainsKey((int)pid))
            {
                windowByPid[(int)pid] = (hWnd, title);
            }
            return true;
        }, IntPtr.Zero);

        // Capture the foreground PID once for the IsForeground flag.
        uint fgPid = 0;
        var fgHwnd = GetForegroundWindow();
        if (fgHwnd != IntPtr.Zero)
        {
            GetWindowThreadProcessId(fgHwnd, out fgPid);
        }

        var fg = GetFrontmostApp();
        var fgPid2 = fg is { } fgv ? (uint)fgv.Window.Pid : 0u;

        var list = new List<RunningAppInfo>();
        foreach (var (pid, (hwnd, title)) in windowByPid)
        {
            string? exePath = null;
            string? procName = null;
            DateTime? startedAt = null;
            try
            {
                using var p = Process.GetProcessById(pid);
                procName = SafeProcessName(p);
                startedAt = SafeTryGetStartTime(p);
            }
            catch { /* process may have died between EnumWindows and here */ }
            exePath = TryGetProcessPath((uint)pid);
            procName ??= exePath is { } ep ? System.IO.Path.GetFileNameWithoutExtension(ep) : "<unknown>";

            list.Add(new RunningAppInfo(
                Pid: pid,
                ProcessName: procName,
                ExecutablePath: exePath,
                MainWindowTitle: title,
                MainWindowHandle: hwnd,
                StartedAt: startedAt,
                HasVisibleWindow: true,
                IsForeground: pid == (int)fgPid2));
        }

        return list
            .OrderByDescending(a => a.IsForeground)
            .ThenBy(a => a.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Take(16)
            .ToList();
    }

    /// <summary>
    /// Return the visible top-level windows with state metadata
    /// (maximized / minimized / normal / fullscreen) and screen
    /// position. Capped at 12 entries; the agent's prompt is
    /// small enough that the existing Title-only listing has been
    /// the cheaper choice, but knowing a window is minimized tells
    /// the agent "focus_window, don't click blindly."
    /// </summary>
    public static List<WindowStateInfo> ListWindowsWithState()
    {
        uint fgPid = 0;
        var fgHwnd = GetForegroundWindow();
        if (fgHwnd != IntPtr.Zero)
        {
            GetWindowThreadProcessId(fgHwnd, out fgPid);
        }

        var result = new List<WindowStateInfo>();
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            var len = GetWindowTextLengthW(hWnd);
            if (len == 0) return true;
            var titleSb = new StringBuilder(len + 1);
            GetWindowTextW(hWnd, titleSb, titleSb.Capacity);
            var title = titleSb.ToString();
            if (string.IsNullOrWhiteSpace(title)) return true;
            var clsSb = new StringBuilder(256);
            GetClassNameW(hWnd, clsSb, clsSb.Capacity);
            GetWindowThreadProcessId(hWnd, out var pid);

            // GetWindowPlacement tells us show-state (SW_SHOWMAXIMIZED
            // / SW_SHOWMINIMIZED / SW_SHOWNORMAL). Combined with
            // GetWindowRect for the on-screen bounds, the agent
            // knows whether to focus + restore first or just click.
            var placement = new WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
            bool haveState = GetWindowPlacement(hWnd, ref placement);
            string state = "normal";
            if (haveState)
            {
                state = placement.showCmd switch
                {
                    SW_SHOWMAXIMIZED => "maximized",
                    SW_SHOWMINIMIZED => "minimized",
                    SW_SHOWNORMAL    => "normal",
                    _                => "normal"
                };
            }

            int x = 0, y = 0, w = 0, h = 0;
            if (GetWindowRect(hWnd, out var rc))
            {
                x = rc.Left;
                y = rc.Top;
                w = rc.Right - rc.Left;
                h = rc.Bottom - rc.Top;
            }

            result.Add(new WindowStateInfo(
                Handle: hWnd,
                Pid: (int)pid,
                ProcessName: TryGetProcessName(pid) ?? "<unknown>",
                Title: title,
                ClassName: clsSb.ToString(),
                State: state,
                X: x, Y: y, Width: w, Height: h,
                IsForeground: pid == fgPid));
            return true;
        }, IntPtr.Zero);

        return result
            .OrderByDescending(w => w.IsForeground)
            .ThenBy(w => w.Pid)
            .Take(12)
            .ToList();
    }

    /// <summary>
    /// Return the active keyboard input locale (e.g. "en-US", "ja-JP",
    /// "de-DE") plus Caps/Num/Scroll lock state. Knowing CapsLock is
    /// on prevents the agent from typing "hello" and getting "HELLO"
    /// when the user expected mixed case — a common silent failure
    /// on desktops where someone toggled the key.
    /// </summary>
    public static (string? LayoutId, bool CapsLock, bool NumLock, bool ScrollLock)
        GetKeyboardState()
    {
        string? layoutId = null;
        try
        {
            // GetKeyboardLayoutName returns the input locale name (a
            // BCP-47-ish tag like "00000409"). The full hex is fine
            // for the prompt — the model can pattern-match on the
            // leading hex digits ("409" = en-US, "411" = ja-JP, etc.).
            var name = new StringBuilder(9);
            // GetKeyboardLayoutName returns the number of characters
            // copied (excluding the null terminator), or 0 on failure.
            // On success the buffer contains a hex KLID like
            // "00000409" (en-US), "00000411" (ja-JP), etc.
            if (GetKeyboardLayoutNameW(name, name.Capacity) > 0)
            {
                layoutId = name.ToString();
            }
        }
        catch { }

        bool caps   = (GetKeyState(VK_CAPITAL)  & 0x0001) != 0;
        bool num    = (GetKeyState(VK_NUMLOCK)  & 0x0001) != 0;
        bool scroll = (GetKeyState(VK_SCROLL)  & 0x0001) != 0;
        return (layoutId, caps, num, scroll);
    }

    // ─── Native interop for the new probes ──────────────────────────

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetKeyboardLayoutNameW(StringBuilder pwszKLID, int nBuff);

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public uint length;
        public uint flags;
        public uint showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT  rcNormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    private const int VK_CAPITAL  = 0x14;
    private const int VK_NUMLOCK  = 0x90;
    private const int VK_SCROLL   = 0x91;
    private const uint SW_SHOWNORMAL     = 1;
    private const uint SW_SHOWMINIMIZED  = 2;
    private const uint SW_SHOWMAXIMIZED  = 3;

    private static string? TryGetProcessPath(uint pid)
    {
        try
        {
            var hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return null;
            try
            {
                var buf = new StringBuilder(1024);
                var size = (uint)buf.Capacity;
                if (QueryFullProcessImageNameW(hProc, 0, buf, ref size))
                {
                    return buf.ToString();
                }
                return null;
            }
            finally { CloseHandle(hProc); }
        }
        catch { return null; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hHandle);

    private static string? SafeProcessName(Process p)
    {
        try { return p.ProcessName; }
        catch { return null; }
    }

    private static DateTime? SafeTryGetStartTime(Process p)
    {
        try { return p.StartTime; }
        catch { return null; }
    }
}
