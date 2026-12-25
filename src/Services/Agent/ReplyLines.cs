// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/ReplyLines.cs
//
// Keeps the lists a model puts into its thoughts, so that it need not write them
// again. One wrote its whole table of six missions into each of its last twenty
// replies: 1,500 tokens and 18 seconds every time, because its own earlier replies
// showed it nothing else. The lists now stand once in the prompt, and the replies
// it sees of itself are as short as the ones it is asked for.

using System.Text;
using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

internal sealed class ReplyLines
{
    private const string Open = "<thoughts>";
    private const string Close = "</thoughts>";
    private const int ShortEnough = 400;
    private const int MaxSaid = 300;
    private const int MaxKept = 1_600;
    private const int MaxLine = 220;

    private static readonly Regex Listed = new(@"^(?:[-*•|]|\d{1,2}[.)]\s|\*\*)", RegexOptions.Compiled);
    private static readonly Regex Heading = new(@"^(?:\*\*[^*]{1,80}\*\*:?|#{1,4}\s.{1,80}|[^.!?]{1,80}:)$", RegexOptions.Compiled);

    // By heading, the newest last.
    private readonly List<(string Heading, List<string> Lines)> _kept = new();

    /// <summary>The reply as it stays in the conversation: with its action, and with thoughts of ordinary length.</summary>
    public string Shorten(string reply)
    {
        var start = reply.IndexOf(Open, StringComparison.OrdinalIgnoreCase);
        var end = reply.LastIndexOf(Close, StringComparison.OrdinalIgnoreCase);
        if (start < 0 || end < start + Open.Length || end - start <= ShortEnough) return reply;

        var lines = reply[(start + Open.Length)..end].Replace(Open, "\n").Replace(Close, "\n").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        var said = new List<string>();
        var blocks = new List<(string Heading, List<string> Lines)>();
        foreach (var line in lines)
        {
            if (Heading.IsMatch(line)) blocks.Add((line, new List<string>()));
            else if (Listed.IsMatch(line) || (line.Any(char.IsAsciiDigit) && line[^1] is not ('.' or '!' or '?')))
            {
                if (blocks.Count == 0) blocks.Add((string.Empty, new List<string>()));
                blocks[^1].Lines.Add(RunRecord.Cut(line, MaxLine));
            }
            else said.Add(line);
        }
        foreach (var block in blocks.Where(block => block.Lines.Count > 0))
        {
            _kept.RemoveAll(held => held.Heading == block.Heading);
            _kept.Add(block);
        }
        while (_kept.Count > 1 && _kept.Sum(Length) > MaxKept) _kept.RemoveAt(0);
        return reply[..start] + Open + "\n" + Ending(string.Join(" ", said)) + "\n" + reply[end..];
    }

    public string PromptBlock()
    {
        if (_kept.Count == 0) return string.Empty;
        var block = new StringBuilder("YOUR_LINES (you wrote these in earlier replies. They stay here, so do not write them again. Where TEXT_READ or Calculator says something else, that counts):");
        var room = MaxKept;
        foreach (var (heading, lines) in _kept)
        foreach (var line in lines.Prepend(heading).Where(line => line.Length > 0))
        {
            if ((room -= line.Length) < 0) return block.ToString();
            block.Append("\n  ").Append(line);
        }
        return block.ToString();
    }

    private static int Length((string Heading, List<string> Lines) block) => block.Heading.Length + block.Lines.Sum(line => line.Length);

    // The reason for the next step stands at the end.
    private static string Ending(string said)
    {
        if (said.Length <= MaxSaid) return said;
        var cut = said[^MaxSaid..];
        var sentence = cut.IndexOf(". ", StringComparison.Ordinal);
        return sentence is >= 0 and < MaxSaid - 40 ? cut[(sentence + 2)..] : "…" + cut;
    }
}
