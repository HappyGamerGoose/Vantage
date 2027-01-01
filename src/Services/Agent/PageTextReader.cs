// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/PageTextReader.cs
//
// Reads a window's actual text through the accessibility API. A screenshot is
// shrunk before the model sees it, and small digits read from one have been
// wrong even when the same model got them right a run earlier. The text itself
// has no such problem: a 189,000-character Wikipedia article came back in 0.1 s.

using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UIAutomation;

namespace Vantage.Services.Agent;

/// <summary>
/// Hides text that looks like a credential before it goes to a model. A
/// text-only run sent the start of whatever window was in front, which was a
/// page of the user's API keys, to the provider on every turn.
/// </summary>
internal static class SecretText
{
    public const string Mask = "[hidden key]";

    private static readonly Regex KnownKey = new(
        @"\b(?:sk-(?:ant-|proj-)?[A-Za-z0-9_\-]{16,}|AIza[0-9A-Za-z_\-]{30,}|gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,}" +
        @"|xox[abprs]-[A-Za-z0-9\-]{10,}|AKIA[0-9A-Z]{16}|hf_[A-Za-z0-9]{30,}|glpat-[A-Za-z0-9_\-]{20,}" +
        @"|eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,})",
        RegexOptions.Compiled);

    // Any unbroken run of 32 or more letters, digits, '-' or '_' that mixes
    // letters and digits: keys, tokens and account IDs, rarely ordinary text.
    private static readonly Regex LongToken = new(
        @"(?<![A-Za-z0-9_\-])(?=[A-Za-z0-9_\-]*[0-9])(?=[A-Za-z0-9_\-]*[A-Za-z])[A-Za-z0-9_\-]{32,}(?![A-Za-z0-9_\-])",
        RegexOptions.Compiled);

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        return LongToken.Replace(KnownKey.Replace(text, Mask), Mask);
    }

    /// <summary>Every key, token or account ID in the text.</summary>
    public static IEnumerable<string> Find(string? text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        foreach (Match match in KnownKey.Matches(text)) yield return match.Value;
        foreach (Match match in LongToken.Matches(text)) yield return match.Value;
    }
}

internal static class PageTextReader
{
    public const int MinUsableLength = 20;

    private const int DocumentControlType = 50030;
    private const int TextControlType = 50020;
    private const int EditControlType = 50004;
    private const int ComboBoxControlType = 50003;
    private const int ListItemControlType = 50007;
    private const int DataItemControlType = 50029;
    private const int ControlTypePropertyId = 30003;
    private const int NamePropertyId = 30005;
    private const int ValuePropertyId = 30045;
    private const int TextPatternId = 10014;
    private const int MaxExcerptsPerSearch = 4;
    private const int ExcerptContext = 180;
    private const int MaxWordStretch = 60;
    private const int UnfilteredLength = 1500;
    private const int MaxFallbackLength = 200_000;

    // A heading's table can start a good way down: on Wikipedia's list of tallest
    // buildings the first row comes 1,011 characters after the heading.
    private const int TableSearchLength = 4000;
    private const int TableLength = 1500;
    private const int ShortLine = 48;
    private const int MinTableLines = 8;

    /// <summary>The longest passage ExtractExcerpts returns for a search: a heading with the start of its table.</summary>
    public const int LongestPassage = TableLength + ExcerptContext + MaxWordStretch * 2 + 200;

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    /// <summary>The window's text, or an empty string if it exposes none in time.</summary>
    public static async Task<string> ReadAsync(IntPtr window, TimeSpan budget) =>
        (await ReadAtViewAsync(window, budget, findView: false)).Text;

    /// <summary>
    /// The text of whatever has the caret in this window, or null when that is not
    /// something that holds text, or is in another window.
    /// </summary>
    public static async Task<string?> FocusedTextAsync(IntPtr window, int maxLength, TimeSpan budget)
    {
        try
        {
            return await Task.Run(() =>
            {
                IUIAutomation? automation = null;
                IUIAutomationElement? focused = null;
                object? pattern = null;
                IUIAutomationTextRange? range = null;
                try
                {
                    automation = new CUIAutomation();
                    focused = automation.GetFocusedElement();
                    if (focused is null) return null;
                    Vantage.Common.NativeInterop.GetWindowThreadProcessId(window, out var owner);
                    if (focused.CurrentProcessId != (int)owner) return null;
                    pattern = focused.GetCurrentPattern(TextPatternId);
                    if (pattern is not IUIAutomationTextPattern text) return null;
                    range = text.DocumentRange;
                    return range.GetText(maxLength);
                }
                finally
                {
                    Release(range);
                    Release(pattern);
                    Release(focused);
                    Release(automation);
                }
            }).WaitAsync(budget);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The window's text, and how far into it the part now on screen starts. Asking
    /// for the visible text itself took 5 to 7 seconds on a long page; asking what
    /// lies at one point near the top of the page takes a few milliseconds.
    /// </summary>
    public static async Task<(string Text, int ViewStart)> ReadAtViewAsync(IntPtr window, TimeSpan budget, bool findView = true)
    {
        if (window == IntPtr.Zero) return (string.Empty, 0);
        // Kept as soon as it is there: finding the place can take longer than is left.
        var read = string.Empty;
        try
        {
            return await Task.Run(() =>
            {
                var text = Read(window, findView, all => Volatile.Write(ref read, all), out var viewStart);
                return (text, viewStart);
            }).WaitAsync(budget);
        }
        catch
        {
            return (Volatile.Read(ref read), 0);
        }
    }

    private const int LoadedPageLength = 200;
    private const int PagePollMs = 200;
    private const int LoadedPagePollMs = 100;
    private const int ShortPageSettledMs = 1_000;

    // A long article showed 8,558 of its 43,530 characters for 0.8 s before the rest came.
    private const int YoungPageMs = 3_000;
    private const int YoungPageSettledMs = 800;

    /// <summary>
    /// Whether a page has stopped growing. A short one may be a page that is only
    /// starting to show, so it has to stay the same for a while.
    /// </summary>
    /// <param name="steadyMs">How long it has been about this long.</param>
    /// <param name="ageMs">How long ago the page was opened. One just opened can stand still and then go on.</param>
    internal static bool IsSettled(int length, int last, long unchangedMs, long steadyMs = long.MaxValue, long ageMs = long.MaxValue) =>
        length >= LoadedPageLength
            ? IsSteady(length, last) && (ageMs >= YoungPageMs || steadyMs >= YoungPageSettledMs)
            : length >= MinUsableLength && length == last && unchangedMs >= ShortPageSettledMs;

    private static bool IsSteady(int length, int last) => Math.Abs(length - last) <= length / 50;

    /// <summary>
    /// Whether to read a page that was just opened once more: a word is missing, and
    /// the page has grown since the last reading. A long article fills in for two
    /// seconds, and showed 18,000 of its 120,000 characters at first.
    /// </summary>
    internal static bool ReadAgain(string text, int lengthBefore, IEnumerable<string> searches) =>
        Math.Abs(text.Length - lengthBefore) > lengthBefore / 100
        && searches.Any(word => word.Trim().Length > 0 && !text.Contains(word.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Waits until a page that was just opened can be read and has stopped growing.
    /// A browser that has only just started shows its toolbar and no page text for
    /// the first few seconds. False when the time ran out first.
    /// </summary>
    /// <param name="sinceOpened">Runs since the page was asked for.</param>
    public static async Task<bool> WaitForPageAsync(IntPtr window, TimeSpan budget, CancellationToken ct, System.Diagnostics.Stopwatch? sinceOpened = null)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var unchanged = System.Diagnostics.Stopwatch.StartNew();
        var steady = System.Diagnostics.Stopwatch.StartNew();
        var last = 0;
        while (budget - watch.Elapsed is var left && left > TimeSpan.Zero)
        {
            int length;
            try
            {
                length = await Task.Run(() => ReadPageLength(window), ct).WaitAsync(left, ct);
            }
            catch (TimeoutException)
            {
                return false;
            }
            if (length != last) unchanged.Restart();
            if (!IsSteady(length, last)) steady.Restart();
            if (IsSettled(length, last, unchanged.ElapsedMilliseconds, steady.ElapsedMilliseconds, sinceOpened?.ElapsedMilliseconds ?? long.MaxValue)) return true;
            last = length;
            // One that has had its time to load only needs its text handed over.
            await Task.Delay(sinceOpened?.ElapsedMilliseconds >= YoungPageMs ? LoadedPagePollMs : PagePollMs, ct);
        }
        return false;
    }

    private static int ReadPageLength(IntPtr window)
    {
        IUIAutomation? automation = null;
        IUIAutomationElement? root = null;
        try
        {
            automation = new CUIAutomation();
            root = automation.ElementFromHandle(window);
            return ReadDocument(automation, root, findView: false, null, out _).Length;
        }
        catch
        {
            // The window can close or be replaced while its page loads.
            return 0;
        }
        finally
        {
            Release(root);
            Release(automation);
        }
    }

    private static string Read(IntPtr window, bool findView, Action<string> onText, out int viewStart)
    {
        viewStart = 0;
        IUIAutomation? automation = null;
        IUIAutomationElement? root = null;
        try
        {
            automation = new CUIAutomation();
            root = automation.ElementFromHandle(window);
            var document = ReadDocument(automation, root, findView, onText, out viewStart);
            if (document.Length >= MinUsableLength) return document;
            viewStart = 0;
            return ReadElementText(automation, root);
        }
        finally
        {
            Release(root);
            Release(automation);
        }
    }

    // Web pages and rich editors expose everything through one text pattern.
    private static string ReadDocument(IUIAutomation automation, IUIAutomationElement root, bool findView, Action<string>? onText, out int viewStart)
    {
        viewStart = 0;
        IUIAutomationCondition? condition = null;
        IUIAutomationElement? document = null;
        object? pattern = null;
        IUIAutomationTextRange? range = null;
        try
        {
            condition = automation.CreatePropertyCondition(ControlTypePropertyId, DocumentControlType);
            document = root.FindFirst(TreeScope.TreeScope_Descendants, condition);
            if (document is null) return string.Empty;
            pattern = document.GetCurrentPattern(TextPatternId);
            if (pattern is not IUIAutomationTextPattern text) return string.Empty;
            range = text.DocumentRange;
            var all = range.GetText(-1) ?? string.Empty;
            if (all.Length >= MinUsableLength) onText?.Invoke(all);
            if (findView && all.Length > TextOnlyPolicy.WindowTextChars) viewStart = FindViewStart(text, range, document, root);
            return all;
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            Release(range);
            Release(pattern);
            Release(document);
            Release(condition);
        }
    }

    // From a little below the top of the page, clear of headers that stay in place,
    // and right of the middle, clear of a contents list at the side.
    private static readonly int[] ViewPointsDown = { 12, 25, 40 };
    private const int OneScreen = 1500;

    /// <summary>
    /// The first place that agrees with the next one down. A point on a picture or a
    /// gap answers with some place far off: one such answer jumped back to the top.
    /// </summary>
    internal static int ViewStartFrom(IEnumerable<int> places)
    {
        var sorted = places.OrderBy(place => place).ToArray();
        for (var i = 0; i + 1 < sorted.Length; i++)
        {
            if (sorted[i + 1] - sorted[i] <= OneScreen) return sorted[i];
        }
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }

    private static int FindViewStart(IUIAutomationTextPattern text, IUIAutomationTextRange all, IUIAutomationElement document, IUIAutomationElement root)
    {
        var places = new List<int>();
        try
        {
            var page = document.CurrentBoundingRectangle;
            var frame = root.CurrentBoundingRectangle;
            int left = Math.Max(page.left, frame.left), right = Math.Min(page.right, frame.right);
            int top = Math.Max(page.top, frame.top), bottom = Math.Min(page.bottom, frame.bottom);
            if (right <= left || bottom <= top) return 0;
            foreach (var down in ViewPointsDown)
            {
                IUIAutomationTextRange? point = null;
                IUIAutomationTextRange? before = null;
                try
                {
                    point = text.RangeFromPoint(new tagPOINT { x = left + ((right - left) * 55 / 100), y = top + ((bottom - top) * down / 100) });
                    before = all.Clone();
                    before.MoveEndpointByRange(TextPatternRangeEndpoint.TextPatternRangeEndpoint_End, point, TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start);
                    places.Add(before.GetText(-1)?.Length ?? 0);
                }
                finally
                {
                    Release(before);
                    Release(point);
                }
            }
        }
        catch
        {
            // Not every document can say what is at a point; the start of the text still helps.
        }
        return ViewStartFrom(places);
    }

    // Native windows usually have no document, but their labels and fields do
    // carry the text shown on screen. A setting's current choice is the
    // selected item of a drop-down: Settings shows the display resolution
    // "1920 × 1200 (Recommended)" only that way, so it was never read and the
    // model had to echo it through PowerShell before it could type it.
    private static readonly int[] TextBearingControlTypes =
    {
        TextControlType, EditControlType, ComboBoxControlType, ListItemControlType, DataItemControlType,
    };

    private static string ReadElementText(IUIAutomation automation, IUIAutomationElement root)
    {
        IUIAutomationCacheRequest? cache = null;
        var conditions = new List<IUIAutomationCondition>();
        IUIAutomationCondition? any = null;
        IUIAutomationElementArray? found = null;
        try
        {
            cache = automation.CreateCacheRequest();
            cache.AddProperty(NamePropertyId);
            cache.AddProperty(ValuePropertyId);
            foreach (var type in TextBearingControlTypes)
            {
                var one = automation.CreatePropertyCondition(ControlTypePropertyId, type);
                conditions.Add(one);
                any = any is null ? one : automation.CreateOrCondition(any, one);
                conditions.Add(any);
            }
            found = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, any!, cache);

            var sb = new StringBuilder();
            for (var i = 0; i < found.Length && sb.Length < MaxFallbackLength; i++)
            {
                IUIAutomationElement? element = null;
                try
                {
                    element = found.GetElement(i);
                    if (element.CachedName is { Length: > 0 } name) sb.AppendLine(name);
                    if (element.GetCachedPropertyValue(ValuePropertyId) is string { Length: > 0 } value) sb.AppendLine(value);
                }
                catch
                {
                    // UIA trees are live; an element can vanish mid-enumeration.
                }
                finally
                {
                    Release(element);
                }
            }
            return sb.ToString();
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            Release(found);
            foreach (var condition in conditions.Distinct()) Release(condition);
            Release(cache);
        }
    }

    /// <summary>
    /// The text around each search term, with white space collapsed. With no
    /// search terms, the start of the text.
    /// </summary>
    internal static List<string> ExtractExcerpts(string text, IReadOnlyList<string> searches) =>
        ExtractExcerpts(text, searches, null, out _);

    /// <summary>
    /// With <paramref name="progress"/>, each search skips the passages it already
    /// returned. Asking again used to return the same first matches, and a model
    /// looking for one further down asked 20 times. Progress is kept by text, not
    /// by position: Calculator's display changed between two reads, and a search
    /// resuming past the end of the old text found nothing in the new one.
    /// </summary>
    internal static List<string> ExtractExcerpts(string text, IReadOnlyList<string> searches, IDictionary<string, HashSet<string>>? progress, out bool moreMatches)
    {
        moreMatches = false;
        var (clean, lines) = CleanLines(text);
        var excerpts = new List<string>();
        if (clean.Length == 0) return excerpts;
        if (searches.Count == 0)
        {
            excerpts.Add(clean.Length <= UnfilteredLength ? clean : clean[..UnfilteredLength]);
            return excerpts;
        }

        foreach (var search in searches.Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            var term = search.Trim();
            var key = term.ToLowerInvariant();
            var returned = progress is null ? null
                : progress.TryGetValue(key, out var seen) ? seen : new HashSet<string>(StringComparer.Ordinal);
            var position = 0;
            var found = 0;
            while (true)
            {
                var index = clean.IndexOf(term, position, StringComparison.OrdinalIgnoreCase);
                if (index < 0) break;
                var start = WordStart(clean, Math.Max(0, index - (ExcerptContext / 3)));
                var end = WordEnd(clean, Math.Min(clean.Length, index + term.Length + ExcerptContext));
                position = end;
                var excerpt = clean[start..end];
                if (TableUnder(clean, lines, index, term.Length) is { } table)
                {
                    excerpt = table.Start > end ? $"{excerpt} … {clean[table.Start..table.End]}" : clean[start..Math.Max(end, table.End)];
                    position = Math.Max(end, table.End);
                }
                if (returned?.Contains(excerpt) == true) continue;
                if (found == MaxExcerptsPerSearch)
                {
                    moreMatches = true;
                    break;
                }
                excerpts.Add(excerpt);
                returned?.Add(excerpt);
                found++;
            }
            if (progress is null || returned is null) continue;

            // Once a search runs out it starts over, in case the earliest matches
            // have since dropped out of TEXT_READ.
            if (found == 0) progress.Remove(key);
            else progress[key] = returned;
        }
        return excerpts;
    }

    /// <summary>The text with white space collapsed.</summary>
    internal static string Clean(string text) => CleanLines(text).Clean;

    /// <summary>A piece of collapsed text that begins and ends between words.</summary>
    internal static string Cut(string clean, int start, int end) =>
        clean[WordStart(clean, Math.Max(0, start))..WordEnd(clean, Math.Min(clean.Length, end))];

    /// <summary>The text with white space collapsed, and where each of its lines starts and ends.</summary>
    private static (string Clean, List<(int Start, int End)> Lines) CleanLines(string text)
    {
        var clean = new StringBuilder(text.Length);
        var lines = new List<(int, int)>();
        foreach (var raw in text.Replace('￼', ' ').Split('\n', '\r'))
        {
            var line = Whitespace.Replace(raw, " ").Trim();
            if (line.Length == 0) continue;
            if (clean.Length > 0) clean.Append(' ');
            var start = clean.Length;
            clean.Append(line);
            lines.Add((start, clean.Length));
        }
        return (clean.ToString(), lines);
    }

    /// <summary>
    /// The start of the table under a heading, when the match is a heading with one.
    /// A model that searched for "Tallest buildings in the world" got the heading and
    /// the sentence after it, none of the rows, and scrolled until the run was stopped.
    /// </summary>
    private static (int Start, int End)? TableUnder(string clean, List<(int Start, int End)> lines, int index, int termLength)
    {
        int low = 0, high = lines.Count - 1, heading = -1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (lines[middle].Start <= index) { heading = middle; low = middle + 1; }
            else high = middle - 1;
        }
        // The whole line, give or take an "[edit]" or a colon.
        if (heading < 0 || lines[heading].Start != index || lines[heading].End - index > termLength + 8) return null;

        var run = 0;
        for (var i = heading + 1; i < lines.Count && lines[i].Start - index <= TableSearchLength; i++)
        {
            run = lines[i].End - lines[i].Start <= ShortLine ? run + 1 : 0;
            if (run < MinTableLines) continue;
            var first = i - run + 1;
            // A list of links, such as a table of contents, is short lines too, but has hardly any figures.
            var withFigures = Enumerable.Range(first, Math.Min(MinTableLines * 3, lines.Count - first))
                .Count(line => clean.AsSpan(lines[line].Start, lines[line].End - lines[line].Start).IndexOfAnyInRange('0', '9') >= 0);
            if (withFigures * 3 < Math.Min(MinTableLines * 3, lines.Count - first)) { run--; continue; }
            return (lines[first].Start, WordEnd(clean, Math.Min(clean.Length, lines[first].Start + TableLength)));
        }
        return null;
    }

    // An excerpt must not begin or end inside a word. Cutting through 2,780,085
    // left the model with 80,085, which it rightly distrusted and then replaced
    // with a guess, and the fragment would have counted as a value that was read.
    private static int WordStart(string text, int start)
    {
        for (var i = start; i > 0 && start - i < MaxWordStretch; i--)
        {
            if (text[i - 1] == ' ') return i;
        }
        return start;
    }

    private static int WordEnd(string text, int end)
    {
        for (var i = end; i < text.Length && i - end < MaxWordStretch; i++)
        {
            if (text[i] == ' ') return i;
        }
        return end == text.Length || text.Length - end < MaxWordStretch ? text.Length : end;
    }

    private static void Release(object? value)
    {
        try
        {
            if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }
        catch
        {
        }
    }
}
