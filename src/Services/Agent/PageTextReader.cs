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

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    /// <summary>The window's text, or an empty string if it exposes none in time.</summary>
    public static async Task<string> ReadAsync(IntPtr window, TimeSpan budget)
    {
        if (window == IntPtr.Zero) return string.Empty;
        try
        {
            return await Task.Run(() => Read(window)).WaitAsync(budget);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string Read(IntPtr window)
    {
        IUIAutomation? automation = null;
        IUIAutomationElement? root = null;
        try
        {
            automation = new CUIAutomation();
            root = automation.ElementFromHandle(window);
            var document = ReadDocument(automation, root);
            return document.Length >= MinUsableLength ? document : ReadElementText(automation, root);
        }
        finally
        {
            Release(root);
            Release(automation);
        }
    }

    // Web pages and rich editors expose everything through one text pattern.
    private static string ReadDocument(IUIAutomation automation, IUIAutomationElement root)
    {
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
            return range.GetText(-1) ?? string.Empty;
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
        var clean = Whitespace.Replace(text.Replace('￼', ' '), " ").Trim();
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
