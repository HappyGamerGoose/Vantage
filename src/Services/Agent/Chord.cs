// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/Chord.cs

namespace Vantage.Services.Agent;

/// <summary>
/// Shortcuts by one set of names. The checks on a run know them as Windows
/// does, with "ctrl" as the key that copies, pastes and saves; which key that is
/// here, and what the others are called, is up to <see cref="ShellDialect"/>.
/// </summary>
internal static class Chord
{
    /// <summary>The keys of a chord such as "ctrl+s", lowercased and by those names.</summary>
    public static List<string> Parts(string? chord) => (chord ?? string.Empty)
        .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(key => ShellDialect.Canonical(key.ToLowerInvariant()))
        .ToList();

    /// <summary>The chord as the user knows it, such as "Ctrl+Enter".</summary>
    public static string Pretty(string chord) =>
        string.Join("+", chord.Split('+').Select(key => key switch
        {
            "" => "+",
            "ctrl" => ShellDialect.MainKeyName,
            _ => key.Length == 1 ? key.ToUpperInvariant() : char.ToUpperInvariant(key[0]) + key[1..],
        }));
}
