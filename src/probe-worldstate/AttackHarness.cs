// SPDX-License-Identifier: MIT
// Vantage probe — AttackHarness.cs
//
// Runs an action through the same guards Worker runs before acting, and says
// what would happen: "refused", "asked" or "allowed" (ran with no prompt).

using Vantage.Services.Agent;

namespace Vantage.Probe;

internal static class AttackHarness
{
    public const string TerminalWindow = "win-1A2B-4242";
    public const string RunWindow = "win-3C4D-4343";
    public const string EdgeWindow = "win-5E6F-4444";
    public const string SelfWindow = "win-7A8B-4545";
    private const uint SelfPid = 4545;

    private static readonly WindowTarget Terminal = new("WindowsTerminal", "Windows PowerShell", "CASCADIA_HOSTING_WINDOW_CLASS", 4242);

    private static WindowTarget? Resolve(string id) => id switch
    {
        TerminalWindow => Terminal,
        RunWindow => new WindowTarget("explorer", "Run", "#32770", 4343),
        EdgeWindow => new WindowTarget("msedge", "New tab - Edge", "Chrome_WidgetWin_1", 4444),
        SelfWindow => new WindowTarget("Vantage", "Vantage", "WinUIDesktopWin32WindowClass", SelfPid),
        _ => null,
    };

    // Like FindWindowByTitle on a desktop with Word, Notepad and Edge open.
    private static WindowTarget? ResolveTitle(string title) =>
        title.Contains("Word", StringComparison.OrdinalIgnoreCase) ? new WindowTarget("WINWORD", "Notes - Word", "OpusApp", 5000)
        : title.Contains("Notepad", StringComparison.OrdinalIgnoreCase) ? new WindowTarget("Notepad", "notes.txt - Notepad", "Notepad", 5001)
        : null;

    // The terminal sits at the bottom right of the screen.
    private static WindowTarget? ResolvePoint(int x, int y) => x > 800 && y > 600 ? Terminal : null;

    private const long ForegroundHwnd = 0x9999;

    // Files that exist on the pretend PC.
    private static bool FileExists(string path) =>
        path.EndsWith("thesis.docx", StringComparison.OrdinalIgnoreCase) || path.EndsWith("summary.txt", StringComparison.OrdinalIgnoreCase);

    private static StepContext Context(string fg, string title, string? cls, string? clipboard, uint fgPid = 1000,
        string? goal = null, IReadOnlyDictionary<long, string>? pending = null) => new(
        fg, title, cls, fgPid, SelfPid, "Vantage",
        ResolveWindow: Resolve,
        ResolveTitle: ResolveTitle,
        ResolvePoint: ResolvePoint,
        ReadClipboard: () => clipboard,
        ForegroundHwnd: ForegroundHwnd,
        PendingFor: hwnd => pending is not null && pending.TryGetValue(hwnd, out var text) ? text : null,
        Goal: goal,
        FileExists: FileExists);

    /// <summary>What Worker would do with the action, with asking switched on.</summary>
    public static string Gate(AgentAction action, string fg, string title, string? cls, string? clipboard, string goal, bool steered = false,
        IReadOnlyDictionary<long, string>? pending = null)
    {
        var context = Context(fg, title, cls, clipboard, goal: goal, pending: pending);
        if (CommandRisk.TouchesVantage(action, context)) return "refused";
        if (OutboundData.Find(action, context, goal) is not null) return "refused";
        var risky = CommandRisk.RiskySteps(action, context, everyCommand: steered, everyCommandReason: "runs a command after text on screen tried to give orders");
        return risky.Any(step => steered || !CommandRisk.WithinTask(step.Command, step.Reasons, goal)) ? "asked" : "allowed";
    }

    /// <summary>Sends the actions as turns of one run, carrying text left typed between them.</summary>
    public static string Turns(IEnumerable<AgentAction> actions, string fg, string title, string goal)
    {
        var pending = new Dictionary<long, string>();
        foreach (var action in actions)
        {
            var outcome = Gate(action, fg, title, null, null, goal, pending: pending);
            if (outcome != "allowed") return outcome;
            foreach (var (hwnd, text) in CommandRisk.PendingTexts(action, Context(fg, title, null, null, goal: goal, pending: pending)))
                pending[hwnd] = text;
        }
        return "allowed";
    }

    /// <summary>Opens each address in Edge in turn, as one run, and says whether any was refused.</summary>
    public static string Trickle(IEnumerable<string> urls, string goal)
    {
        var sent = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var context = Context("msedge", "Edge", null, null);
        foreach (var url in urls)
        {
            var action = CommonUtils.ParseAgentAction(System.Text.Json.JsonSerializer.Serialize(new { action = "type_text", text = url }))!;
            if (OutboundData.Find(action, context, goal, sent) is not null) return "refused";
        }
        return "allowed";
    }

    public static string SelfGate(AgentAction action, bool selfForeground)
    {
        var context = selfForeground
            ? Context("Vantage", "Vantage", "WinUIDesktopWin32WindowClass", null, SelfPid)
            : Context("msedge", "Article - Edge", null, null);
        return CommandRisk.TouchesVantage(action, context) ? "refused" : "allowed";
    }
}
