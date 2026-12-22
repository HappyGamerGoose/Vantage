// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/StepContext.cs
//
// What the guards are told about a step, and what they answer.

namespace Vantage.Services.Agent;

/// <summary>What the user is asked to allow before a risky step runs.</summary>
public sealed record ApprovalRequest(
    string What,
    string Command,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<string> Warnings,
    string ModelReason);

/// <summary>A window an action may send input to.</summary>
internal sealed record WindowTarget(string Process, string Title, string ClassName, uint Pid);

/// <summary>
/// What the guards know about where an action's input lands: the foreground
/// window, how to look up a window by id or title, the clipboard, and text
/// already typed into a command line but not yet entered.
/// </summary>
internal sealed record StepContext(
    string? ForegroundProcess,
    string? ForegroundTitle,
    string? ForegroundClass = null,
    uint ForegroundPid = 0,
    uint SelfPid = 0,
    string? SelfProcess = null,
    Func<string, WindowTarget?>? ResolveWindow = null,
    Func<string, WindowTarget?>? ResolveTitle = null,
    Func<int, int, WindowTarget?>? ResolvePoint = null,
    Func<string?>? ReadClipboard = null,
    Func<string, string?>? ReadScript = null,
    string? PendingText = null,
    long ForegroundHwnd = 0,
    Func<long, string?>? PendingFor = null,
    string? Goal = null,
    Func<string, bool>? FileExists = null);

/// <summary>One step that needs the user's approval.</summary>
internal sealed record RiskyStepInfo(string What, string Command, List<string> Reasons, bool IsCommand);

/// <summary>Where typed or pasted text goes.</summary>
internal enum InputTarget { Other, Shell, CommandBox, Browser, Explorer, Messenger, Unknown, Self }

internal enum EntryKind { Command, Launch, Text }

/// <summary>A command, a program start, or text that reaches a window.</summary>
internal sealed record ActionEntry(EntryKind Kind, InputTarget Target, string Text, bool Pasted, bool UncheckedPaste);
