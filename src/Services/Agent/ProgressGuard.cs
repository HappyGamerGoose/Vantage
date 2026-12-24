// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/ProgressGuard.cs
//
// Ends a run whose steps keep doing nothing. A run of 431 steps had 68 refused
// and 92 failed, 41 of them in a row, and none counted towards a stop: a refused
// step was reported as handled, and a failed one even cleared the count of steps
// that changed nothing. RepeatGuard did not see it either, since the model
// changed a word or a coordinate each time.

using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal sealed class ProgressGuard
{
    // Measured on 40 earlier runs: those that finished had at most 9 such steps
    // in a row and 19 of 30, both in one run held up by a fault since fixed. The
    // rest had at most 4 in a row and 11 of 30.
    public const int StopInARow = 10;
    public const int StopInWindow = 20;
    public const int Window = 30;
    public const int NudgeInARow = 5;
    public const int NudgeInWindow = 12;

    public enum Advice { GoOn, Nudge, Stop }

    // Why each recent step did nothing, or null for one that did something.
    private readonly List<string?> _recent = new();

    /// <summary>Steps that did nothing since the last one that did something.</summary>
    public int InARow { get; private set; }

    /// <summary>Steps that did nothing among the last <see cref="Window"/>.</summary>
    public int InWindow => _recent.Count(reason => reason is not null);

    /// <summary>Records a step. <paramref name="didNothing"/> says why it had no effect, or is null when it had one.</summary>
    public Advice Record(string? didNothing)
    {
        _recent.Add(didNothing is null ? null : Reason(didNothing));
        if (_recent.Count > Window) _recent.RemoveAt(0);
        if (didNothing is null)
        {
            InARow = 0;
            return Advice.GoOn;
        }
        InARow++;
        if (InARow >= StopInARow || InWindow >= StopInWindow) return Advice.Stop;
        return InARow >= NudgeInARow || InWindow >= NudgeInWindow ? Advice.Nudge : Advice.GoOn;
    }

    /// <summary>Part of the task is finished, so what came before it no longer counts.</summary>
    public void Clear()
    {
        _recent.Clear();
        InARow = 0;
    }

    public string NudgeText()
    {
        var left = Math.Min(StopInARow - InARow, StopInWindow - InWindow);
        return $"NO_PROGRESS: {Counted()} did nothing, most often because: {Commonest()}. " +
               $"The run ends after {left} more like that. Do not send another version of the same step. Choose one: " +
               "a really different way to do it; leave this part, carry on with the rest of the task and list it in not_done; or `fail` with the reason.";
    }

    /// <summary>What the user is told when the run is ended.</summary>
    public string StopText() =>
        $"stopped because {Counted()} did nothing: they were refused or failed. Most often: {Commonest()}";

    private string Counted() => InARow >= NudgeInARow ? $"the last {InARow} steps" : $"{InWindow} of the last {_recent.Count} steps";

    private string Commonest() => _recent
        .Where(reason => reason is not null)
        .GroupBy(reason => reason!.Length <= 40 ? reason : reason[..40], StringComparer.OrdinalIgnoreCase)
        .OrderByDescending(group => group.Count())
        .First().Last()!;

    private static readonly Regex Preamble = new(
        @"^(?:NOT DONE:\s*)?(?:[A-Z][A-Z_]{3,}:\s*)*(?:nothing (?:was|were) [^.]{1,60}\.\s+)?", RegexOptions.Compiled);

    /// <summary>The first sentence that says why, without the words meant for the model.</summary>
    internal static string Reason(string text)
    {
        var line = Regex.Replace(text, @"\s+", " ").Trim();
        var rest = Preamble.Replace(line, string.Empty);
        if (rest.Length == 0) rest = line;
        // A full stop inside a number or a file name does not end the sentence.
        var end = Regex.Match(rest, @"[.;](?=\s|$)");
        var sentence = end.Success && end.Index > 0 ? rest[..end.Index] : rest;
        return sentence.Length <= 180 ? sentence : sentence[..180].TrimEnd() + "…";
    }
}
