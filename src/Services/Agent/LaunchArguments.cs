// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/LaunchArguments.cs
//
// A launch whose arguments stand in a field of their own. launch_app reads one field, so
// {"executable":"chrome","args":["file:///…/report.html"]} opened an empty Chrome without
// a word, and a run took five more steps to get its report on screen. The arguments go
// where the model was asked to put them, before any check, so that each check sees them.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vantage.Services.Agent;

internal static class LaunchArguments
{
    private static readonly string[] Names = { "args", "arguments" };

    /// <summary>The action, or its batch, with every launch in one piece.</summary>
    public static AgentAction InOnePiece(AgentAction action)
    {
        var name = action.Action.Trim().ToLowerInvariant();
        if (name is not ("launch_app" or "batch") || JsonNode.Parse(action.Raw.GetRawText()) is not JsonObject whole) return action;
        var changed = name == "launch_app"
            ? Join(whole)
            : whole["steps"] is JsonArray steps && steps.OfType<JsonObject>()
                .Where(step => Text(step["action"])?.Trim().Equals("launch_app", StringComparison.OrdinalIgnoreCase) == true).ToList().Count(Join) > 0;
        return changed ? new AgentAction { Action = action.Action, Raw = JsonSerializer.SerializeToElement(whole) } : action;
    }

    private static bool Join(JsonObject launch)
    {
        if (Text(launch["executable"])?.Trim() is not { Length: > 0 } program) return false;
        var field = Names.FirstOrDefault(launch.ContainsKey);
        if (field is null) return false;
        var given = launch[field] is JsonArray list ? list.Select(Text).ToList() : new List<string?> { Text(launch[field]) };
        var arguments = given.Where(argument => !string.IsNullOrWhiteSpace(argument)).Select(argument => argument!.Trim()).ToList();
        if (arguments.Count == 0) return false;
        // One string may hold several arguments, already quoted where they need it.
        var written = string.Join(" ", launch[field] is JsonArray ? arguments.Select(Quoted) : arguments);
        var joined = $"{program} {written}";
        // Past its first space, a program's own path would be taken for arguments.
        if (program.Any(char.IsWhiteSpace) && WindowsAppManager.BrowserWithAddress(joined) is null) return false;
        launch["executable"] = joined;
        launch.Remove(field);
        return true;
    }

    private static string Quoted(string argument) =>
        argument.Any(char.IsWhiteSpace) && !argument.Contains('"') ? $"\"{argument}\"" : argument;

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
