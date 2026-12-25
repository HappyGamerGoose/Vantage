// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/ShellPanels.cs
//
// Windows' own panels, such as Start and Search. While one is open, Windows lets no
// other program bring a window to the front. A run typed an address with only the
// taskbar in front, which opened Search, and then could not get Chrome past it for
// 26 steps.

using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal static class ShellPanels
{
    // The first press only empties a search box that has text in it.
    internal const int MaxPresses = 3;
    private const int Looks = 10;
    private const int LookGapMs = 30;

    private static readonly HashSet<string> Processes = new(StringComparer.OrdinalIgnoreCase)
    {
        "SearchHost", "SearchApp", "SearchUI", "StartMenuExperienceHost", "ShellExperienceHost",
    };

    private static readonly HashSet<string> Taskbars = new(StringComparer.Ordinal) { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };
    private static readonly HashSet<string> Desktops = new(StringComparer.Ordinal) { "Progman", "WorkerW" };
    private static readonly Regex WebAddress = new(@"^\s*(?:https?://|www\.)\S+\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool IsPanel(string? process) => process is not null && Processes.Contains(process);

    /// <summary>
    /// Presses Escape while one of these panels is in front, and looks before each press, so
    /// that no other window gets the key. Gives the number of presses.
    /// </summary>
    public static int Close(Func<string?> processInFront, Action pressEscape, Action<int> wait)
    {
        var presses = 0;
        while (presses < MaxPresses && IsPanel(processInFront()))
        {
            pressEscape();
            presses++;
            for (var look = 0; look < Looks && IsPanel(processInFront()); look++) wait(LookGapMs);
        }
        return presses;
    }

    /// <summary>
    /// Why typing this now would reach no document or box, or null when it may. On the
    /// taskbar it opens Search. On the desktop it can be the new name of a file, but an
    /// address never is.
    /// </summary>
    /// <param name="windowClass">The class of the window in front, or empty when there is none.</param>
    public static string? NothingToTypeInto(string text, string windowClass)
    {
        var isAddress = WebAddress.IsMatch(text);
        if (windowClass.Length > 0 && !Taskbars.Contains(windowClass) && !(isAddress && Desktops.Contains(windowClass))) return null;
        return "nothing was typed: no window is in front, only the desktop and the taskbar, and typing there opens Windows Search. " +
               (isAddress
                   ? $"Open the page in one step: {{\"action\":\"launch_app\",\"executable\":\"{text.Trim()}\"}}"
                   : "Open the app or file with launch_app, or bring its window forward, and then type");
    }
}
