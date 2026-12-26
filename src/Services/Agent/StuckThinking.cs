// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/StuckThinking.cs
//
// When a stuck run may have the model think before it answers. Thinking helps out of
// a loop, but it was on for every reply while a run got nowhere: eleven replies took
// 17 to 68 seconds each, nine of the run's eleven minutes, and three came back blank
// because the thinking had used up all the room.

namespace Vantage.Services.Agent;

internal sealed class StuckThinking
{
    /// <summary>Replies without thinking after one with it.</summary>
    public const int Rest = 4;

    /// <summary>The same after one that thought until there was no room left for an answer.</summary>
    public const int RestAfterBlank = 12;

    private int _next;

    /// <summary>Whether the reply to this turn may think. Asked once for each reply of a stuck run.</summary>
    /// <param name="lastReport">The run's closing message: it is the last chance to get it right.</param>
    public bool Allows(int turn, bool lastReport)
    {
        if (lastReport) return true;
        if (turn < _next) return false;
        _next = turn + Rest + 1;
        return true;
    }

    /// <summary>The thinking left no room for an answer.</summary>
    public void CameBackBlank(int turn) => _next = turn + RestAfterBlank + 1;
}
