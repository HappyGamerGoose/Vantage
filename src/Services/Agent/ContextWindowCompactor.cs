// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/ContextWindowCompactor.cs
//
// High-fidelity context window compaction system. When an agent run approaches
// context limits or encounters provider token boundaries, this system performs
// a structured, practically-lossless distillation: preserving original user directives,
// extracted entities/facts, completed milestones, negative constraints, and the
// current execution state, while pruning visual payloads and redundant turns.

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

public static class ContextWindowCompactor
{
    private static readonly Regex EndsInExtension = new(@"\.[a-zA-Z0-9]{1,8}$", RegexOptions.Compiled);

    private static readonly Regex UrlRegex = new(
        @"https?://[A-Za-z0-9_\-\.~:/?#\[\]@!$&'()*+,;%=]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ErrorCodeRegex = new(
        @"\b(?:0x[0-9a-fA-F]{4,10}|HRESULT\s*[:=]?\s*[0-9a-fA-F]+)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ProcessAppRegex = new(
        @"\b(?:[a-zA-Z0-9_\-\.]+\.exe|PID[:\s]+(\d+))\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] ConstraintKeywords =
    {
        "do not", "don't", "avoid", "never", "only", "must", "ensure",
        "save to", "format", "keep", "columns", "file", "path", "url", "directory",
        "exclude", "password", "credential", "overwrite"
    };

    public sealed record Result(
        int RemovedMessages,
        int RemovedImages,
        string Summary = "",
        int TokensBefore = 0,
        int TokensAfter = 0);

    /// <summary>The start of an earlier observation once its screen details are dropped.</summary>
    public const string FoldedObservationMarker = "[Earlier turn: its screen details are out of date and were dropped.]";

    // Lines of an observation that say what happened, rather than what the screen showed.
    private static readonly string[] OutcomeLinePrefixes =
    {
        "The initial screen is provided", "Last action:", "REFLECTION:", "REPEATED_ACTION:", "STUCK_RECOVERY:",
        "EMPTY_RESPONSE_RECOVERY:", "FORMAT_FEEDBACK:", "GROUNDING_FAILED_RECOVERY:", "VERIFICATION_FEEDBACK",
    };

    private const string ControlsHeader = "FOREGROUND_CONTROLS (window \"";

    /// <summary>
    /// Shrinks every observation but the newest to the window it showed and what
    /// happened. Each one repeats the whole screen (control list, task state and
    /// every passage read), about 8k tokens that the next turn sends again fresh.
    /// Kept whole, two of them filled a 32k window, so every turn compaction
    /// removed the model's previous step and it never saw that it had clicked
    /// Save and OK 30 times; on a large window they made each request several
    /// times larger instead. Returns how many observations were folded.
    /// </summary>
    public static int FoldEarlierObservations(List<JsonObject> messages, PersistentTaskContext? taskContext = null)
    {
        var newest = messages.FindLastIndex(message => IsUser(message));
        var folded = 0;
        var entities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < newest; index++)
        {
            if (!IsUser(messages[index]) || messages[index]["content"] is not JsonArray content) continue;
            foreach (var block in content.OfType<JsonObject>())
            {
                if (block["type"]?.GetValue<string>() != "text") continue;
                var text = block["text"]?.GetValue<string>() ?? string.Empty;
                if (!text.Contains("WORLD_STATE =", StringComparison.Ordinal)
                    && !text.Contains("# PERSISTENT TASK STATE", StringComparison.Ordinal))
                    continue;

                // Compaction would have collected these when it removed the turn.
                ExtractEntities(WithoutPerTurnState(text), entities);
                block["text"] = FoldObservation(text);
                folded++;
            }
        }
        if (taskContext != null && entities.Count > 0) taskContext.RecordDiscoveredEntities(entities);
        return folded;
    }

    /// <summary>
    /// Takes out the turns whose reply is word for word the newest one, and the
    /// newest too unless <paramref name="keepNewest"/>. A model that sees itself
    /// say the same thing five times says it a sixth: one listed the five
    /// buildings it was looking for and still wrote "I need to scroll down more".
    /// </summary>
    public static int DropRepeatedReplies(List<JsonObject> messages, bool keepNewest)
    {
        static string Said(JsonObject message) =>
            string.Join(' ', ExtractText(message).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var newest = messages.FindLastIndex(IsAssistant);
        if (newest < 0) return 0;
        var reply = Said(messages[newest]);
        if (reply.Length == 0) return 0;
        var dropped = 0;
        for (var index = newest; index >= 0; index--)
        {
            if ((index == newest && keepNewest) || !IsAssistant(messages[index]) || Said(messages[index]) != reply) continue;
            messages.RemoveAt(index);
            // The observation it answered goes too, so user and assistant still alternate.
            if (index > 0 && IsUser(messages[index - 1])) messages.RemoveAt(--index);
            dropped++;
        }
        return dropped;
    }

    private static string FoldObservation(string text)
    {
        var folded = new StringBuilder(FoldedObservationMarker);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith(ControlsHeader, StringComparison.Ordinal))
            {
                var title = line[ControlsHeader.Length..];
                var end = title.IndexOf('"');
                if (end > 0) folded.Append("\nWindow: ").Append(title[..end]);
            }
            else if (OutcomeLinePrefixes.Any(prefix => line.StartsWith(prefix, StringComparison.Ordinal)))
            {
                folded.Append('\n').Append(line);
            }
        }
        return folded.ToString();
    }

    /// <summary>
    /// Compacts the message history to fit within context window bounds without losing
    /// vital task intelligence: extracts entities, milestones, pitfalls, and constraints.
    /// </summary>
    public static Result Compact(
        List<JsonObject> messages,
        int keepRecentNonSystemMessages = 2,
        int keepRecentImages = 1,
        string? existingSummary = null,
        PersistentTaskContext? taskContext = null,
        string? activeGoal = null,
        bool isEmergency = false)
    {
        if (messages.Count == 0) return new Result(0, 0, existingSummary ?? string.Empty);

        var tokensBefore = ContextWindowLimits.EstimateTokens(messages, 0).TotalTokens;

        keepRecentNonSystemMessages = Math.Max(1, keepRecentNonSystemMessages);
        keepRecentImages = Math.Max(1, keepRecentImages);

        // Find the oldest message in the active window, anchored on a user observation.
        var firstRetainedIndex = messages.Count;
        var remainingMessages = keepRecentNonSystemMessages;
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            var message = messages[index];
            if (IsSystem(message)) continue;
            if (remainingMessages-- > 0) firstRetainedIndex = index;
            else break;
        }

        if (firstRetainedIndex >= messages.Count)
        {
            return CompactImages(messages, 0, keepRecentImages, existingSummary ?? string.Empty, tokensBefore);
        }

        // Avoid leaving an orphaned assistant plan at the head of the retained window
        while (firstRetainedIndex < messages.Count && IsAssistant(messages[firstRetainedIndex]))
        {
            firstRetainedIndex++;
        }

        // Collect and distill the information from the turns being pruned
        var discoveredEntities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var milestones = new List<string>();
        var pitfalls = new List<string>();
        var userDirectives = new List<string>();
        var actionHistory = new List<string>();

        // Incorporate existing knowledge from persistent task context if available
        if (taskContext != null)
        {
            foreach (var entity in taskContext.DiscoveredEntities) discoveredEntities.Add(entity);
            foreach (var finished in taskContext.FinishedWork) milestones.Add(finished);
            foreach (var milestone in taskContext.Milestones) milestones.Add(milestone);
            foreach (var pitfall in taskContext.FailedAttempts) pitfalls.Add(pitfall);
        }

        var removedMessages = 0;
        var removedImages = 0;

        for (var index = 0; index < firstRetainedIndex; index++)
        {
            var msg = messages[index];
            if (IsSystem(msg)) continue;

            var role = msg["role"]?.GetValue<string>() ?? "user";
            var text = ExtractText(msg);

            // 1. Extract entities & facts (paths, URLs, error codes, processes).
            ExtractEntities(WithoutPerTurnState(text), discoveredEntities);

            if (role.Equals("user", StringComparison.OrdinalIgnoreCase))
            {
                // Capture user constraints, directives, and goals
                ExtractUserDirectives(text, userDirectives);
            }
            else if (role.Equals("assistant", StringComparison.OrdinalIgnoreCase))
            {
                // What the model planned, which is not the same as what happened:
                // the reply may have been unusable, or the action may have failed.
                // Only the worker knows that, and it records real milestones and
                // failures in the task context. Guessing from the next message
                // here marked actions that never ran as accomplished.
                var (_, planDescription) = ExtractActionSummary(text);
                if (!string.IsNullOrWhiteSpace(planDescription))
                {
                    actionHistory.Add(planDescription);
                }
            }
        }
        // Remove the pruned messages from messages list
        for (var index = firstRetainedIndex - 1; index >= 0; index--)
        {
            if (IsSystem(messages[index])) continue;
            removedImages += CountImages(messages[index]);
            messages.RemoveAt(index);
            removedMessages++;
        }

        // Persist newly discovered knowledge into the persistent task context
        if (taskContext != null)
        {
            taskContext.RecordDiscoveredEntities(discoveredEntities);
        }

        // Build the rich, high-fidelity compacted task memory summary
        var effectiveGoal = activeGoal ?? taskContext?.Goal ?? "Complete the requested task.";
        var summary = SynthesizeCompactedTaskMemory(
            effectiveGoal,
            userDirectives,
            discoveredEntities,
            milestones,
            pitfalls,
            actionHistory,
            taskContext);

        if (taskContext != null)
        {
            taskContext.SetCompactedMemorySummary(summary);
        }

        // Compact images in retained turns
        var imageResult = CompactImages(messages, removedMessages, keepRecentImages, summary, tokensBefore);

        var tokensAfter = ContextWindowLimits.EstimateTokens(messages, 0).TotalTokens;

        return new Result(
            imageResult.RemovedMessages,
            removedImages + imageResult.RemovedImages,
            summary,
            TokensBefore: tokensBefore,
            TokensAfter: tokensAfter);
    }

    private static Result CompactImages(
        List<JsonObject> messages,
        int removedMessages,
        int keepRecentImages,
        string summary,
        int tokensBefore)
    {
        var removedImages = 0;
        var imagesKept = 0;
        for (var messageIndex = messages.Count - 1; messageIndex >= 0; messageIndex--)
        {
            if (messages[messageIndex]["content"] is not JsonArray content) continue;
            var removedFromMessage = 0;

            for (var blockIndex = content.Count - 1; blockIndex >= 0; blockIndex--)
            {
                if (!IsImage(content[blockIndex])) continue;
                imagesKept++;
                if (imagesKept <= keepRecentImages) continue;

                content.RemoveAt(blockIndex);
                removedImages++;
                removedFromMessage++;
            }

            if (removedFromMessage > 0)
            {
                var placeholder = new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = "[Earlier desktop screenshot compacted for context window budget; latest screen and persistent state are preserved.]"
                };
                content.Add(placeholder);
            }
        }

        var tokensAfter = ContextWindowLimits.EstimateTokens(messages, 0).TotalTokens;
        return new Result(removedMessages, removedImages, summary, tokensBefore, tokensAfter);
    }

    internal static void ExtractEntities(string text, HashSet<string> entities)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        foreach (Match match in ShellDialect.DirectoryLine.Matches(text))
        {
            var folder = match.Groups[1].Value.TrimEnd('\\', '/', ' ');
            if (folder.Length > 3) entities.Add(folder);
        }

        // File paths
        foreach (Match match in ShellDialect.FilePath.Matches(text))
        {
            var path = match.Value.Trim(' ', ',', ';', '"', '\'').TrimEnd('.');
            // A folder whose name goes on past a space cannot be told from the
            // words after it. Cut at the space, "Vantage Final Test" became a
            // C:\Users\...\Desktop\Vantage that does not exist, and the model was
            // shown it as a discovered fact on every turn.
            var end = match.Index + match.Length;
            if (!EndsInExtension.IsMatch(path) && end + 1 < text.Length && text[end] == ' ' && char.IsLetterOrDigit(text[end + 1]))
                continue;
            if (path.Length > 3 && !path.Contains(".git", StringComparison.OrdinalIgnoreCase))
            {
                entities.Add(path);
            }
        }

        // URLs
        foreach (Match match in UrlRegex.Matches(text))
        {
            var url = match.Value.Trim(' ', ',', ';', '"', '\'', '>');
            if (url.Length > 8)
            {
                entities.Add(url);
            }
        }

        // Error codes
        foreach (Match match in ErrorCodeRegex.Matches(text))
        {
            var code = match.Value.Trim();
            if (code.Length > 2)
            {
                entities.Add(code);
            }
        }

        // Key processes
        foreach (Match match in ProcessAppRegex.Matches(text))
        {
            var proc = match.Value.Trim();
            if (proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                !proc.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase) &&
                !proc.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase))
            {
                entities.Add(proc);
            }
        }
    }

    /// <summary>
    /// Removes the state blocks repeated on every turn. They list every running
    /// app, window handle and recent file, which are not facts about this task,
    /// while command output and feedback in the same message are.
    /// </summary>
    private static string WithoutPerTurnState(string text)
    {
        var kept = new StringBuilder(text.Length);
        var inTaskBlock = false;
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith("# PERSISTENT TASK STATE", StringComparison.Ordinal))
            {
                inTaskBlock = true;
                continue;
            }
            if (inTaskBlock)
            {
                if (line.StartsWith("For a task with several steps", StringComparison.Ordinal)) inTaskBlock = false;
                continue;
            }
            if (line.StartsWith("WORLD_STATE =", StringComparison.Ordinal)
                || line.StartsWith("FOREGROUND_CONTROLS", StringComparison.Ordinal)
                || line.StartsWith("  [", StringComparison.Ordinal))
                continue;
            kept.Append(line).Append('\n');
        }
        return kept.ToString();
    }

    private static void ExtractUserDirectives(string text, List<string> directives)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        // Skip standard system-injected blocks
        if (text.StartsWith("# OS CONTEXT", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("# PERSISTENT TASK STATE", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("The initial screen is provided", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith(FoldedObservationMarker, StringComparison.Ordinal))
        {
            return;
        }

        var sentences = text.Split(new[] { '\n', '.', ';' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var sentence in sentences)
        {
            var trimmed = sentence.Trim();
            if (trimmed.Length < 10) continue;

            foreach (var keyword in ConstraintKeywords)
            {
                if (trimmed.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    var normalized = NormalizeSentence(trimmed);
                    if (!directives.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                    {
                        directives.Add(normalized);
                        if (directives.Count >= 8) return;
                    }
                    break;
                }
            }
        }
    }

    private static (string ActionSummary, string PlanDescription) ExtractActionSummary(string text)
    {
        if (TryReadAction(text, out var actionName, out var description))
        {
            var desc = !string.IsNullOrWhiteSpace(description)
                ? NormalizeSentence(description)
                : $"Executed {actionName}";
            return ($"Action '{actionName}'", desc);
        }

        var clean = RemoveThoughts(text);
        if (!string.IsNullOrWhiteSpace(clean))
        {
            return ("Plan", NormalizeSentence(clean));
        }

        return ("Action", "Issued desktop interaction");
    }

    private static string SynthesizeCompactedTaskMemory(
        string goal,
        List<string> userDirectives,
        HashSet<string> entities,
        List<string> milestones,
        List<string> pitfalls,
        List<string> actionHistory,
        PersistentTaskContext? taskContext)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# ==============================================================================");
        sb.AppendLine("# TASK CONTINUITY & COMPACTED MEMORY (Practically Lossless Knowledge Distillation)");
        sb.AppendLine("# Earlier turns were compacted to preserve context budget without losing vital state.");
        sb.AppendLine("# ==============================================================================");
        sb.AppendLine();

        // 1. Primary Goal & Constraints
        sb.AppendLine("## 1. PRIMARY OBJECTIVE & USER CONSTRAINTS");
        sb.AppendLine($"- Goal: {goal}");
        if (userDirectives.Count > 0)
        {
            sb.AppendLine("- User Directives & Constraints:");
            foreach (var directive in userDirectives.Take(6))
            {
                sb.Append("  * ").AppendLine(directive);
            }
        }
        sb.AppendLine();

        // 2. Discovered Entities & Facts
        if (entities.Count > 0)
        {
            sb.AppendLine("## 2. DISCOVERED ENTITIES & ACCUMULATED KNOWLEDGE BASE");
            foreach (var entity in entities.Take(16))
            {
                sb.Append("- ").AppendLine(entity);
            }
            sb.AppendLine();
        }

        // 3. Accomplished Milestones
        if (milestones.Count > 0)
        {
            sb.AppendLine("## 3. ACCOMPLISHED MILESTONES (DO NOT REDO)");
            foreach (var milestone in milestones.Distinct(StringComparer.OrdinalIgnoreCase).TakeLast(8))
            {
                sb.Append("- [✓] ").AppendLine(milestone);
            }
            sb.AppendLine();
        }

        if (actionHistory.Count > 0)
        {
            sb.AppendLine("## EARLIER PLANS (not proof they ran or worked; check the screen)");
            foreach (var plan in actionHistory.Distinct(StringComparer.OrdinalIgnoreCase).TakeLast(6))
            {
                sb.Append("- ").AppendLine(plan);
            }
            sb.AppendLine();
        }

        // 4. Failed Attempts & Pitfalls to Avoid
        if (pitfalls.Count > 0)
        {
            sb.AppendLine("## 4. PITFALLS TO AVOID (PREVIOUS FAILED ACTIONS - DO NOT REPEAT)");
            foreach (var pitfall in pitfalls.Distinct(StringComparer.OrdinalIgnoreCase).TakeLast(6))
            {
                sb.Append("- [!] ").AppendLine(pitfall);
            }
            sb.AppendLine();
        }

        // 5. Active Task State
        if (taskContext != null && taskContext.Todos.Count > 0)
        {
            sb.AppendLine("## 5. ACTIVE TO-DO STATUS");
            foreach (var todo in taskContext.Todos.Take(8))
            {
                sb.Append("- [").Append(todo.IsCompleted ? "x" : " ").Append("] ")
                    .Append("(").Append(todo.Id).Append(") ").AppendLine(todo.Text);
            }
            sb.AppendLine();
        }

        sb.AppendLine("# ==============================================================================");
        return sb.ToString().TrimEnd();
    }

    private static bool IsImage(JsonNode? block) =>
        block is JsonObject obj && obj["type"]?.GetValue<string>() is "image" or "image_url";

    private static bool IsSystem(JsonObject message) =>
        string.Equals(message["role"]?.GetValue<string>(), "system", StringComparison.OrdinalIgnoreCase);

    private static bool IsUser(JsonObject message) =>
        string.Equals(message["role"]?.GetValue<string>(), "user", StringComparison.OrdinalIgnoreCase);

    private static bool IsAssistant(JsonObject message) =>
        string.Equals(message["role"]?.GetValue<string>(), "assistant", StringComparison.OrdinalIgnoreCase);

    private static int CountImages(JsonObject message)
    {
        if (message["content"] is not JsonArray content) return 0;
        return content.Count(IsImage);
    }

    private static bool TryReadAction(string text, out string actionName, out string description)
    {
        actionName = string.Empty;
        description = string.Empty;
        for (var start = text.Length - 1; start >= 0; start--)
        {
            if (text[start] != '{' || !TryReadBalancedObject(text, start, out var json)) continue;
            try
            {
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                if (!root.TryGetProperty("action", out var action)
                    || action.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(action.GetString()))
                    continue;
                actionName = action.GetString()!;
                if (root.TryGetProperty("description", out var desc)
                    && desc.ValueKind == JsonValueKind.String)
                    description = desc.GetString() ?? string.Empty;
                return true;
            }
            catch (JsonException)
            {
                // Try next balanced object
            }
        }
        return false;
    }

    private static bool TryReadBalancedObject(string text, int start, out string json)
    {
        json = string.Empty;
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var index = start; index < text.Length; index++)
        {
            var character = text[index];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (character == '\\') escaped = true;
                else if (character == '"') inString = false;
                continue;
            }

            if (character == '"') inString = true;
            else if (character == '{') depth++;
            else if (character == '}' && --depth == 0)
            {
                json = text[start..(index + 1)];
                return true;
            }
        }
        return false;
    }

    private static string ExtractText(JsonObject message)
    {
        if (message["content"] is not JsonArray content) return string.Empty;
        var sb = new StringBuilder();
        foreach (var block in content)
        {
            if (block is not JsonObject obj
                || !string.Equals(obj["type"]?.GetValue<string>(), "text", StringComparison.OrdinalIgnoreCase))
                continue;
            var text = obj["text"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(text)) sb.AppendLine(text);
        }
        return sb.ToString().Trim();
    }

    private static string RemoveThoughts(string text)
    {
        var start = text.IndexOf("<thoughts>", StringComparison.OrdinalIgnoreCase);
        var end = text.IndexOf("</thoughts>", StringComparison.OrdinalIgnoreCase);
        if (start >= 0 && end > start)
            text = text.Remove(start, end + "</thoughts>".Length - start);
        text = text.Replace("```json", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("```", string.Empty, StringComparison.OrdinalIgnoreCase);
        return text.Trim();
    }

    private static string NormalizeSentence(string? text, int maxLength = 260)
    {
        var normalized = string.Join(' ', (text ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length > maxLength)
            normalized = normalized[..maxLength] + "...";
        if (normalized.Length > 0 && normalized[^1] is not ('.' or '!' or '?' or ':'))
            normalized += ".";
        return normalized;
    }
}
