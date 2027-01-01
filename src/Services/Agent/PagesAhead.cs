// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/PagesAhead.cs
//
// The pages of one read_pages step, loaded side by side. Opened one after another, each
// took about 3 seconds, a quarter of a long run, and a long article was often read while
// it was still filling in: 6,301 of 164,407 characters, taken for the whole page. Here
// the browser gets all the addresses at once and loads them together, and each is read
// in its own tab when its turn comes, by then complete. Whatever does not work out this
// way is opened as before.

using System.Diagnostics;
using Microsoft.UIAutomation;
using Microsoft.Win32;
using Vantage.Common;
using static Vantage.Services.WindowsAppManager;

namespace Vantage.Services.Agent;

internal sealed class PagesAhead
{
    private const int TabControlType = 50018;
    private const int TabItemControlType = 50019;
    private const int ControlTypePropertyId = 30003;
    private const int LegacyPatternId = 10018;

    private const int TabsBudgetMs = 2_000;
    private const int NameBudgetMs = 4_000;
    private const int SwitchBudgetMs = 1_200;
    private const int SameNameMs = 300;
    private const int PollMs = 40;

    // Firefox opens several addresses as well, but names its tabs to others in another way.
    private static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase) { "chrome", "msedge", "brave" };

    private readonly IReadOnlyList<string> _urls;
    private readonly Dictionary<string, IUIAutomationElement> _tabs = new(StringComparer.Ordinal);
    private readonly Stopwatch _sinceOpened = new();
    private WindowInfo? _window;
    private bool _tried;

    private PagesAhead(IReadOnlyList<string> urls) => _urls = urls;

    /// <summary>The pages a batch opens only to read them, or null when there are not several.</summary>
    public static PagesAhead? For(IReadOnlyList<AgentAction> steps)
    {
        var urls = new List<string>();
        for (var at = 1; at < steps.Count; at++)
        {
            if (!steps[at - 1].Action.Equals("launch_app", StringComparison.OrdinalIgnoreCase) || !steps[at].GetBool("just_opened", false)) continue;
            if (steps[at].GetString("page_url") is { } url && url == steps[at - 1].GetString("executable")
                && !url.Any(sign => sign == '"' || char.IsWhiteSpace(sign)) && !urls.Contains(url)) urls.Add(url);
        }
        return urls.Count < 2 ? null : new PagesAhead(urls);
    }

    public bool Has(string url) => _urls.Contains(url);

    /// <summary>Whether the pages are open in tabs that can be gone back to.</summary>
    public bool IsOpen => _window is not null;

    /// <summary>
    /// Whether a page has got longer since it was read. The browser builds the text of eight
    /// pages at once, so the first ones read can still be filling in, and nothing says so:
    /// one stood at 7,687 of its 43,011 characters.
    /// </summary>
    internal static bool HasGrown(int lengthRead, int lengthNow) => lengthNow - lengthRead > Math.Max(lengthRead, 1) / 50;

    /// <summary>After this many pages in a row that were complete, so are the ones read after them.</summary>
    internal const int CompleteInARow = 2;

    /// <summary>
    /// The order the browser gets the addresses in. The first one is the tab in front, which
    /// has had the least time when it is read at once, so that is the page read last.
    /// </summary>
    internal static List<string> InTabOrder(IReadOnlyList<string> urls) => urls.TakeLast(1).Concat(urls.SkipLast(1)).ToList();

    /// <summary>
    /// Brings the page to the front, opening all of them the first time. Null when that did
    /// not work, and the page has to be opened by itself.
    /// </summary>
    public async Task<(WindowInfo Window, bool Readable)?> ShowAsync(string url, string? browser, CancellationToken ct)
    {
        if (!_tried)
        {
            _tried = true;
            await OpenAsync(browser ?? DefaultBrowser(), ct);
        }
        if (_window is not { } window || !_tabs.TryGetValue(url, out var tab)) return null;
        if (await SwitchAsync(window, tab, ct) is not { } shown)
        {
            CommonUtils.LogDiagnostic("pages-ahead-miss", $"page={_urls.ToList().IndexOf(url) + 1}/{_urls.Count} elapsed={_sinceOpened.ElapsedMilliseconds}ms");
            // One that is not where it should be says the same about the rest.
            _window = null;
            return null;
        }
        var readable = await PageTextReader.WaitForPageAsync(shown.Handle, TimeSpan.FromSeconds(4), ct, _sinceOpened);
        return (shown, readable);
    }

    private async Task OpenAsync(string? browser, CancellationToken ct)
    {
        if (browser is null || !Browsers.Contains(browser)) return;
        var order = InTabOrder(_urls);
        _sinceOpened.Restart();
        var launch = await LaunchAndFocusAppAsync($"{browser} {order[0]}", 8_000, ct, order.Skip(1).ToList());
        if (!launch.Focused || launch.Window is not { } window) return;
        await AttachAsync(window, order, ct);
    }

    /// <summary>Finds the tabs just opened: the last ones, of which the first is in front.</summary>
    internal async Task AttachAsync(WindowInfo window, IReadOnlyList<string> order, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < TabsBudgetMs)
        {
            var tabs = await InTimeAsync(() => TabsOf(window.Handle), new List<IUIAutomationElement>());
            if (tabs.Count >= order.Count && await InTimeAsync(() => tabs[^order.Count].CurrentName, null) is { } front && IsTabOf(TitleOf(window.Handle), front))
            {
                for (var at = 0; at < order.Count; at++) _tabs[order[at]] = tabs[tabs.Count - order.Count + at];
                _window = window;
                CommonUtils.LogDiagnostic("pages-ahead", $"pages={order.Count} elapsed={_sinceOpened.ElapsedMilliseconds}ms");
                return;
            }
            await Task.Delay(PollMs, ct);
        }
        CommonUtils.LogDiagnostic("pages-ahead-miss", $"pages={order.Count} tabs not found");
    }

    private static async Task<WindowInfo?> SwitchAsync(WindowInfo window, IUIAutomationElement tab, CancellationToken ct)
    {
        // Until it has the page's own name there is nothing to read in it.
        var watch = Stopwatch.StartNew();
        var name = await InTimeAsync(() => tab.CurrentName, null);
        while (name is not null && IsLoadingTitle(name) && watch.ElapsedMilliseconds < NameBudgetMs)
        {
            await Task.Delay(PollMs, ct);
            name = await InTimeAsync(() => tab.CurrentName, null);
        }
        if (string.IsNullOrWhiteSpace(name)) return null;
        // Switching tabs sends no key or click, so nothing else would stop it here.
        UserInputWatcher.ThrowIfUserTookOver();
        if (NativeInterop.GetForegroundWindow() != window.Handle && !FocusWindow(window)) return null;

        var sameName = IsTabOf(TitleOf(window.Handle), name);
        // Selecting a tab the usual way takes the browser 2 seconds to answer, this takes 20 ms.
        var asked = await InTimeAsync(() =>
        {
            if (tab.GetCurrentPattern(LegacyPatternId) is not IUIAutomationLegacyIAccessiblePattern pattern) return false;
            pattern.DoDefaultAction();
            return true;
        }, false);
        if (!asked) return null;
        // Two pages with one name: the title does not say when the other has come up.
        if (sameName) await Task.Delay(SameNameMs, ct);
        watch.Restart();
        while (watch.ElapsedMilliseconds < SwitchBudgetMs)
        {
            name = await InTimeAsync(() => tab.CurrentName, null) ?? name;
            var title = TitleOf(window.Handle);
            if (IsTabOf(title, name)) return window with { Title = title };
            await Task.Delay(PollMs, ct);
        }
        return null;
    }

    /// <summary>
    /// Whether the window shows this tab. The window's title is the page's with the browser's
    /// name after it, and a tab's may go on with how much memory it uses.
    /// </summary>
    internal static bool IsTabOf(string windowTitle, string tabName)
    {
        var page = FactLedger.PageLabel(windowTitle).Trim();
        var tab = tabName.Replace("\u200B", string.Empty).Trim();
        return page.Length > 0 && tab.Length > 0
            && (tab.Equals(page, StringComparison.Ordinal) || tab.StartsWith(page + " - ", StringComparison.Ordinal) || page.StartsWith(tab + " - ", StringComparison.Ordinal));
    }

    private static string TitleOf(IntPtr window) => ListVisibleWindows().FirstOrDefault(open => open.Handle == window)?.Title ?? string.Empty;

    private static List<IUIAutomationElement> TabsOf(IntPtr window)
    {
        var found = new List<IUIAutomationElement>();
        var automation = new CUIAutomation();
        // The browser's own row of tabs comes before anything on the page.
        var row = automation.ElementFromHandle(window)?.FindFirst(TreeScope.TreeScope_Descendants, automation.CreatePropertyCondition(ControlTypePropertyId, TabControlType));
        var tabs = row?.FindAll(TreeScope.TreeScope_Descendants, automation.CreatePropertyCondition(ControlTypePropertyId, TabItemControlType));
        for (var at = 0; at < (tabs?.Length ?? 0); at++) found.Add(tabs!.GetElement(at));
        return found;
    }

    private static async Task<T> InTimeAsync<T>(Func<T> ask, T otherwise)
    {
        try
        {
            return await Task.Run(ask).WaitAsync(TimeSpan.FromMilliseconds(1_000));
        }
        catch
        {
            // The tab or the window can be closed at any moment.
            return otherwise;
        }
    }

    /// <summary>The browser Windows opens an address in, when it is one that can do this.</summary>
    private static string? DefaultBrowser()
    {
        try
        {
            using var choice = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            return BrowserOf(choice?.GetValue("ProgId") as string);
        }
        catch
        {
            return null;
        }
    }

    internal static string? BrowserOf(string? programId) =>
        programId is null ? null
        : programId.StartsWith("ChromeHTML", StringComparison.OrdinalIgnoreCase) ? "chrome"
        : programId.StartsWith("MSEdgeHTM", StringComparison.OrdinalIgnoreCase) ? "msedge"
        : programId.StartsWith("BraveHTML", StringComparison.OrdinalIgnoreCase) ? "brave"
        : null;
}
