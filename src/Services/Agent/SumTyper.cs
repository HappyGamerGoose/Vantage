// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/SumTyper.cs
//
// Types one sum into Calculator and reads its answer. In a logged run all ten tries
// failed: keys went to a window that was not ready for them, or to one that a second
// Calculator then covered, and the display that still showed 0 was blamed on the
// mode. So a sum is typed only into a Calculator that is in front and shows its
// display, and it is typed again when it did not arrive.

using System.Globalization;
using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

/// <summary>What typing a sum needs of the desktop.</summary>
internal interface ICalculatorDesk
{
    (IntPtr Window, string Title) Front { get; }
    long ElapsedMs { get; }
    Task<string> ReadAsync(IntPtr window);
    Task TypeAsync(string text, CancellationToken ct);
    void Press(string combo);
    Task WaitAsync(int ms, CancellationToken ct);
}

/// <summary>The answer and the window it was read from, or why there is none.</summary>
internal sealed record SumResult(double? Answer, string Title, string Text, string Problem, int Tries);

internal static class SumTyper
{
    public const int MaxTries = 3;
    private const int LookMs = 60;
    private const int ReadyMs = 5_000;
    private const int AnswerMs = 1_500;
    private const int ModeMs = 1_500;

    private static readonly Regex Mode = new(@"\b(?<mode>Standard|Scientific|Programmer|Graphing|Date calculation) Calculator mode", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Expression = new(@"Expression is(?<sum>.*?)Display is", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    public static async Task<SumResult> TypeAsync(ICalculatorDesk desk, string sum, CancellationToken ct)
    {
        var expected = Arithmetic.Evaluate(sum);
        var problem = string.Empty;
        for (var tries = 1; ; tries++)
        {
            var (window, title, before, notReady) = await ReadyAsync(desk, ct);
            if (notReady is not null) return new SumResult(null, title, before, notReady, tries - 1);
            // Half a sum, left by keys that did arrive, would run into this one.
            if (tries > 1 || HoldsHalfASum(before))
            {
                desk.Press("esc");
                await desk.WaitAsync(LookMs, ct);
            }

            await desk.TypeAsync(sum, ct);
            var text = before;
            double? shown = null;
            for (var started = desk.ElapsedMs; desk.ElapsedMs - started < AnswerMs;)
            {
                await desk.WaitAsync(LookMs, ct);
                if (desk.Front.Window != window) break;
                text = await desk.ReadAsync(window);
                shown = RequiredToolUse.CalculatorDisplay(text);
                if (shown is { } value && (expected is { } wanted ? Arithmetic.Same(value, wanted) : RequiredToolUse.CalculatorAnswer(text, sum) is not null))
                    return new SumResult(value, title, text, string.Empty, tries);
            }

            var covered = desk.Front.Window != window;
            problem = covered ? $"\"{desk.Front.Title}\" came in front of Calculator while {sum} was typed"
                : shown is null or 0 && ExpressionShown(text).Length == 0 ? $"Calculator did not take the keys for {sum}: its display is still empty"
                : $"Calculator shows {shown?.ToString("0.##########", CultureInfo.InvariantCulture) ?? "no number"} for {sum}, which is not what it comes to";
            if (tries == MaxTries) return new SumResult(null, title, text, problem, tries);
            if (!covered && NeedsAnotherMode(sum, text, shown)) await SwitchToScientificAsync(desk, window, ct);
        }
    }

    /// <summary>
    /// Waits until the same Calculator has been in front, with a display that can be
    /// read, at two looks in a row. Its window comes up before it takes any keys.
    /// </summary>
    private static async Task<(IntPtr Window, string Title, string Text, string? Problem)> ReadyAsync(ICalculatorDesk desk, CancellationToken ct)
    {
        var seen = IntPtr.Zero;
        long? switchedAt = null;
        for (var started = desk.ElapsedMs; ;)
        {
            var (window, title) = desk.Front;
            var text = string.Empty;
            if (RequiredToolUse.IsCalculatorWindow(title))
            {
                text = await desk.ReadAsync(window);
                if (RequiredToolUse.CalculatorDisplay(text) is null)
                {
                    // Calculator opens in the mode it was left in, and its date page has no
                    // display: after a run that counted days, the next one's sums all failed.
                    if (DaySpan.IsDatePage(text) && window == seen && desk.ElapsedMs - (switchedAt ?? -ModeMs) >= ModeMs)
                    {
                        desk.Press("alt+2");
                        switchedAt = desk.ElapsedMs;
                    }
                    else if (!DaySpan.IsDatePage(text)) window = IntPtr.Zero;
                }
                else if (window == seen && desk.Front.Window == window) return (window, title, text, null);
            }
            else window = IntPtr.Zero;
            seen = window;
            if (desk.ElapsedMs - started >= ReadyMs)
                return (IntPtr.Zero, title, text, RequiredToolUse.IsCalculatorWindow(title)
                    ? "nothing was typed: Calculator is in front, but its display cannot be read"
                    : $"nothing was typed: \"{title}\" is in front, not Calculator");
            await desk.WaitAsync(LookMs, ct);
        }
    }

    /// <summary>
    /// Whether the mode can be the reason for a wrong answer. A single division is
    /// right in Standard mode, so a wrong one there means that keys were lost.
    /// </summary>
    internal static bool NeedsAnotherMode(string sum, string text, double? shown)
    {
        if (shown is null || ExpressionShown(text).Length == 0 && shown == 0) return false;
        return Mode.Match(text).Groups["mode"].Value.ToLowerInvariant() switch
        {
            "scientific" or "" => false,
            "standard" => sum.IndexOfAny(new[] { '(', '^' }) >= 0
                || (sum.TrimStart('-').IndexOfAny(new[] { '+', '-' }) >= 0 && sum.IndexOfAny(new[] { '*', '/' }) >= 0),
            _ => true,
        };
    }

    private static async Task SwitchToScientificAsync(ICalculatorDesk desk, IntPtr window, CancellationToken ct)
    {
        desk.Press("alt+2");
        for (var started = desk.ElapsedMs; desk.ElapsedMs - started < ModeMs;)
        {
            await desk.WaitAsync(LookMs, ct);
            if (desk.Front.Window != window || Mode.Match(await desk.ReadAsync(window)).Groups["mode"].Value.Equals("Scientific", StringComparison.OrdinalIgnoreCase)) return;
        }
    }

    private static string ExpressionShown(string text) => Expression.Match(text).Groups["sum"].Value.Trim();

    private static bool HoldsHalfASum(string text) =>
        ExpressionShown(text) is { Length: > 0 } expression ? !expression.EndsWith('=') : RequiredToolUse.CalculatorDisplay(text) is not (null or 0);
}
