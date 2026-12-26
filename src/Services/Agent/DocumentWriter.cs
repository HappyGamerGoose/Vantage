// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/DocumentWriter.cs
//
// Puts a whole text into an open document and makes sure that it arrived. Notepad takes
// in about a hundred typed characters a second. A report of 4,000 was given 15 seconds,
// then wiped and typed again behind keys that were still waiting, twice, and in the end
// written another way. So the text is handed over in one go, and where a document does
// not take that, it is typed in pieces that wait for the document to catch up.

namespace Vantage.Services.Agent;

/// <summary>What writing a document needs of the desktop.</summary>
internal interface IDocumentDesk
{
    long ElapsedMs { get; }

    /// <summary>Whether the document's window is still the one in front, so that keys go to it.</summary>
    bool InFront { get; }

    /// <summary>What the document holds, up to this many characters, or null when that cannot be read.</summary>
    Task<string?> ReadAsync(int maxLength);

    /// <summary>Replaces all the document holds with this in one go. False when it takes text only from the keyboard.</summary>
    /// <param name="holdsText">False when the document should be blank. One that is not is left as it is.</param>
    bool Replace(string text, bool holdsText);

    Task TypeAsync(string text, CancellationToken ct);
    Task ClearAsync();
    Task WaitAsync(int ms, CancellationToken ct);
}

/// <param name="Holds">What the document holds in the end, or null when it could not be read.</param>
internal sealed record WrittenDocument(bool Complete, string? Holds, bool AtOnce, int TimesTyped);

internal static class DocumentWriter
{
    public const int PieceLength = 250;

    /// <summary>A document that has not changed for this long has taken in all it will.</summary>
    public const int StillMs = 3_000;

    private const int LookMs = 100;
    private const int BlankMs = 1_500;
    private const int MaxTries = 2;

    /// <param name="holdsText">The document has text in it now, which this one replaces.</param>
    public static async Task<WrittenDocument> WriteAsync(IDocumentDesk desk, string text, bool holdsText, CancellationToken ct)
    {
        var wanted = PlainLines(text);
        string? holds = null;
        if (desk.Replace(text, holdsText))
        {
            holds = await CatchUpAsync(desk, wanted, wholeText: true, ct);
            if (IsSame(holds, wanted)) return new WrittenDocument(true, holds, true, 0);
            holdsText = holds is null ? holdsText : PlainLines(holds).Length > 0;
        }

        for (var tries = 1; ; tries++)
        {
            if (!desk.InFront) return new WrittenDocument(false, holds, false, tries - 1);
            if (holdsText)
            {
                await desk.ClearAsync();
                await BlankAsync(desk, ct);
            }
            foreach (var (start, end) in Pieces(text))
            {
                // Another window came in front: the rest would be typed into that one.
                if (!desk.InFront) return new WrittenDocument(false, holds, false, tries);
                await desk.TypeAsync(text[start..end], ct);
                // What cannot be read cannot be waited for, but at the end it gets one more look.
                if (holds is not null || start == 0 || end == text.Length) holds = await CatchUpAsync(desk, PlainLines(text[..end]), end == text.Length, ct);
            }
            if (IsSame(holds, wanted)) return new WrittenDocument(true, holds, false, tries);
            // Only keys that got lost are worth typing again. A word that was corrected would be corrected again.
            if (tries == MaxTries || holds is null || PlainLines(holds).Length >= wanted.Length) return new WrittenDocument(false, holds, false, tries);
            holdsText = true;
        }
    }

    /// <summary>What to say about a document that does not hold what it should.</summary>
    public static string Problem(WrittenDocument written, string text)
    {
        if (written.Holds is not { } holds) return "the text was put into a new Notepad document, but it could not be read back, so it is not saved. Check it, then save it with ctrl+s";
        var (has, wanted) = (PlainLines(holds), PlainLines(text));
        return has.Length < wanted.Length && wanted.StartsWith(has, StringComparison.Ordinal)
            ? $"Notepad holds only the first {has.Length} of {wanted.Length} characters, so nothing is saved. Send the same step again"
            : "the Notepad document does not hold exactly what was typed, so it is not saved. Notepad may have corrected a word. Compare WINDOW_TEXT with your text, correct it, then save it with ctrl+s";
    }

    public static string PlainLines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n');

    private static bool IsSame(string? holds, string wanted) => holds is not null && PlainLines(holds) == wanted;

    // No piece ends inside a character of two halves or a line break of two.
    internal static IEnumerable<(int Start, int End)> Pieces(string text)
    {
        for (var start = 0; start < text.Length;)
        {
            var end = Math.Min(start + PieceLength, text.Length);
            if (end < text.Length && (char.IsLowSurrogate(text[end]) || text[end - 1] == '\r' && text[end] == '\n')) end++;
            yield return (start, end);
            start = end;
        }
    }

    /// <summary>Waits until the document holds this or no more comes, and gives what it holds.</summary>
    /// <param name="wholeText">False while more is to be typed: then as many characters as there should be are enough.</param>
    private static async Task<string?> CatchUpAsync(IDocumentDesk desk, string wanted, bool wholeText, CancellationToken ct)
    {
        string? holds = null;
        var changedAt = desk.ElapsedMs;
        while (desk.ElapsedMs - changedAt < StillMs)
        {
            await desk.WaitAsync(LookMs, ct);
            var now = await desk.ReadAsync(wanted.Length * 2 + 200);
            if (now is null) continue;
            if (IsSame(now, wanted) || !wholeText && PlainLines(now).Length >= wanted.Length) return now;
            if (now != holds) changedAt = desk.ElapsedMs;
            holds = now;
        }
        return holds;
    }

    private static async Task BlankAsync(IDocumentDesk desk, CancellationToken ct)
    {
        for (var started = desk.ElapsedMs; desk.ElapsedMs - started < BlankMs;)
        {
            await desk.WaitAsync(LookMs, ct);
            if (await desk.ReadAsync(16) is { } now && PlainLines(now).Length == 0) return;
        }
    }
}
