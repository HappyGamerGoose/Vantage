// SPDX-License-Identifier: MIT
// Vantage — probe-worldstate/FakeNotepad.cs
//
// A document that takes in typed characters as slowly as Notepad did in a logged run,
// where 877 of 3,996 had arrived after 15 seconds. Time is counted, not waited for.

using Vantage.Services.Agent;

internal sealed class FakeNotepad : IDocumentDesk
{
    public int CharactersPerSecond = 100;
    public bool TakesWholeText;
    public bool Readable = true;
    /// <summary>How many typed characters go nowhere, from the 300th on.</summary>
    public int LosesKeys;
    public (string From, string To)? Corrects;
    public long LeavesFrontAt = long.MaxValue;

    public string Holds = "";
    public int TypedAway;
    public int Clears;

    private readonly Queue<char?> _keys = new();
    private int _arrived;
    private double _due;

    public long ElapsedMs { get; private set; }
    public bool InFront => ElapsedMs < LeavesFrontAt;

    public Task<string?> ReadAsync(int maxLength) =>
        Task.FromResult(Readable ? Holds.Length <= maxLength ? Holds : Holds[..maxLength] : null);

    public bool Replace(string text, bool holdsText)
    {
        if (!TakesWholeText || !holdsText && Holds.Length > 0) return false;
        Holds = Corrected(text);
        return true;
    }

    public Task TypeAsync(string text, CancellationToken ct)
    {
        foreach (var character in text)
        {
            if (InFront) _keys.Enqueue(character);
            else TypedAway++;
        }
        return Task.CompletedTask;
    }

    public Task ClearAsync()
    {
        Clears++;
        _keys.Enqueue(null);
        return Task.CompletedTask;
    }

    public Task WaitAsync(int ms, CancellationToken ct)
    {
        ElapsedMs += ms;
        for (_due += CharactersPerSecond * ms / 1000.0; _due >= 1; _due--)
        {
            if (!_keys.TryDequeue(out var key)) { _due = 0; break; }
            if (key is not { } character) { Holds = ""; continue; }
            if (++_arrived > 300 && LosesKeys > 0) { LosesKeys--; continue; }
            Holds = Corrected(Holds + character);
        }
        return Task.CompletedTask;
    }

    private string Corrected(string text) => Corrects is { } word ? text.Replace(word.From, word.To) : text;
}
