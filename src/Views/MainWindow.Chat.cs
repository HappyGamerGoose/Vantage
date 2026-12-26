// SPDX-License-Identifier: MIT
// Vantage — MainWindow.Chat.cs
//
// Chat send/stream logic: key-down handling on the input box, message
// persistence, agent dispatching through AgentS3, plain fallback reply
// when no provider is configured, and the Stop/responding UI state.

using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Vantage.Models;
using Vantage.Services;
using Vantage.Services.Agent;
using Windows.System;
using Windows.UI.Core;

namespace Vantage;

public sealed partial class MainWindow
{
    private void SuggestionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string suggestion }) return;

        const string actPrefix = "[act]";
        InputBox.Text = suggestion.StartsWith(actPrefix, StringComparison.OrdinalIgnoreCase)
            ? suggestion[actPrefix.Length..]
            : suggestion;
        InputBox.SelectionStart = InputBox.Text.Length;
        InputBox.Focus(FocusState.Keyboard);
    }

    private async void SendButton_Click(object sender, RoutedEventArgs e)
    {
        await SendCurrentMessageAsync();
    }

    private async void InputBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;

        var ctrlState  = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        var ctrlDown   = (ctrlState  & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
        var shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        var shiftDown  = (shiftState & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;

        // Modifier matrix:
        //   Enter                → send (the common case)
        //   Ctrl + Enter         → send (covers IME / a11y that ate plain Enter)
        //   Shift + Enter        → insert a newline (multiline)
        //   Alt + Enter (alone)  → insert a newline (matches Discord / Slack)
        // We always mark e.Handled so the TextBox's own newline insertion
        // can't double up.
        if (shiftDown || (!ctrlDown && (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down))
        {
            // Insert a newline at the caret.
            if (sender is TextBox tb)
            {
                var caret = tb.SelectionStart;
                var text = tb.Text ?? "";
                tb.Text = text.Substring(0, caret) + "\n" + text.Substring(tb.SelectionLength > 0 ? caret + tb.SelectionLength : caret);
                tb.SelectionStart = caret + 1;
            }
            e.Handled = true;
            return;
        }

        e.Handled = true;
        await SendCurrentMessageAsync();
    }

    private async Task SendCurrentMessageAsync()
    {
        var text = InputBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(text))
        {
            InputBox.Focus(FocusState.Programmatic);
            return;
        }

        if (_activeConversation is null) await CreateConversationAsync();
        var conversation = _activeConversation;
        if (conversation is null) return;

        // Vantage is computer-use-first: every submitted task enters the
        // unrestricted desktop-aware agent path.
        const bool allowDesktopControl = true;

        StopResponse();
        var requestVersion = _responseRequestVersion;

        var userMessage = new ChatMessage
        {
            Role = "user",
            Text = text,
            ImagePath = null,
            CreatedAt = DateTimeOffset.Now
        };

        conversation.Messages.Add(userMessage);
        ApplyTitleFromMessage(conversation, userMessage);
        conversation.Touch();
        MoveConversationToTop(conversation);
        RefreshSearchAndConversations();
        ActivateConversation(conversation);

        InputBox.Text = string.Empty;
        MessagesList.ScrollIntoView(userMessage);
        _responseConversation = conversation;
        await PersistAsync();

        if (requestVersion != _responseRequestVersion)
        {
            if (ReferenceEquals(_responseConversation, conversation))
            {
                _responseConversation = null;
            }
            return;
        }

        _ = BeginAssistantDraftAsync(
            conversation,
            userMessage,
            requestVersion,
            allowDesktopControl);
    }

    // What a turn said. A run keeps its outcome and answer on the run itself, and
    // leaving those out meant a follow-up question knew nothing of what it found.
    private static string? TextOfTurn(ChatMessage message) =>
        message.IsAgentRun && !string.IsNullOrWhiteSpace(message.AgentRun?.TerminationLabel)
            ? message.AgentRun!.TerminationLabel
            : message.Text;

    private async Task BeginAssistantDraftAsync(
        Conversation conversation,
        ChatMessage userMessage,
        long requestVersion,
        bool allowDesktopControl)
    {
        // Some desktops do not let a program see or control other windows. There
        // the message is answered as chat, and the model says why it cannot act.
        var desktopProblem = ShellDialect.DesktopProblem();
        if (desktopProblem is not null) allowDesktopControl = false;

        var (activeProvider, blockedReason, textOnly) = await PickActiveProviderAsync(
            requiresVision: allowDesktopControl);
        if (requestVersion != _responseRequestVersion) return;

        if (activeProvider is null)
        {
            await EmitPlainReplyAsync(
                conversation,
                blockedReason ?? "no provider selected",
                requestVersion);
            return;
        }

        _ = NameChatAsync(conversation, activeProvider);

        if (!allowDesktopControl)
        {
            await BeginChatReplyAsync(conversation, activeProvider, requestVersion, desktopProblem);
            return;
        }

        var responseCts = new CancellationTokenSource();
        _responseCts = responseCts;
        var token = responseCts.Token;
        SetResponding(true);

        var assistantMessage = new ChatMessage { Role = "assistant", CreatedAt = DateTimeOffset.Now };
        conversation.Messages.Add(assistantMessage);
        conversation.Touch();
        ActivateConversation(conversation);

        var agentRunCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        _agentRunCts = agentRunCts;
        var panicTask = RunPanicMonitorAsync(agentRunCts.Token);
        // The user's mouse and keyboard pause the run, and a bar on screen shows
        // each step with a Stop button, since Vantage's own window is hidden.
        var inputWatch = UserInputWatcher.Start();
        var overlay = AgentOverlay.Begin(() => DispatcherQueue.TryEnqueue(StopResponse));
        // If a command ends Vantage before the run does, the next start puts
        // the settings and providers back from this copy.
        var snapshotRun = RunSnapshot.Begin();

        try
        {
            var monitor = WindowsAutomationService.GetPrimaryMonitor();
            var agentS3 = new AgentS3(
                activeProvider,
                monitor,
                new MainWindowAgentHooks(this, conversation, assistantMessage, snapshotRun),
                taskContextKey: conversation.Id,
                enableReflection: true,
                temperature: 0.0,
                textOnly: textOnly,
                askBeforeRisky: LocalPreferences.GetBool(AskBeforeRiskyKey, true));

            var request = conversation.Messages.LastOrDefault(m => m.Role.Equals("user", StringComparison.OrdinalIgnoreCase));
            var result = await agentS3.RunAsync(
                request?.Text ?? "",
                agentRunCts.Token,
                EarlierConversation.Build(conversation.Messages
                    .Where(m => !ReferenceEquals(m, request) && !ReferenceEquals(m, assistantMessage))
                    .Select(m => (m.Role, TextOfTurn(m)))));

            // RunAsync returns normally for a graceful fatal abort
            // (e.g. consecutive empty LLM responses). The catch
            // blocks below only fire on actual exceptions, so a
            // silent FailedFatal would leave the assistant bubble
            // empty. Surface the failure here so the user always
            // sees WHY the agent stopped.
            if (result.Outcome == ActionOutcome.FailedFatal
                && string.IsNullOrWhiteSpace(assistantMessage.Text))
            {
                var why = result.Description;
                assistantMessage.AppendText($"\n\n[Agent aborted] {(why.Length > 0 ? char.ToUpperInvariant(why[0]) + why[1..] : why)}");
            }
        }
        catch (OperationCanceledException)
        {
            assistantMessage.AppendText("\n\nStopped.");
        }
        catch (Exception ex)
        {
            assistantMessage.AppendText($"\n\n[Agent error] {ex.Message}");
        }
        finally
        {
            overlay.Dispose();
            inputWatch.Dispose();
            agentRunCts.Cancel();
            try { await panicTask; } catch { /* expected on abort */ }
            agentRunCts.Dispose();
            if (ReferenceEquals(_agentRunCts, agentRunCts))
            {
                _agentRunCts = null;
            }

            conversation.Touch();
            if (ReferenceEquals(_responseCts, responseCts))
            {
                SetResponding(false);
                _responseCts = null;
                _responseConversation = null;
            }
            responseCts.Dispose();
            RefreshSearchAndConversations();
            await PersistAsync();
            // The run's end puts the files back and drops the copy; this covers
            // a run that failed before it could report its end.
            RunSnapshot.End(snapshotRun);
            RestoreComposerFocus();
            _ = NameChatAsync(conversation, activeProvider);
        }
    }

    private async Task BeginChatReplyAsync(
        Conversation conversation,
        Provider activeProvider,
        long requestVersion,
        string? desktopProblem)
    {
        var responseCts = new CancellationTokenSource();
        _responseCts = responseCts;
        var token = responseCts.Token;
        SetResponding(true);
        RunStatusText.Text = "Thinking";

        var assistantMessage = new ChatMessage
        {
            Role = "assistant",
            CreatedAt = DateTimeOffset.Now,
        };
        conversation.Messages.Add(assistantMessage);
        conversation.Touch();
        ActivateConversation(conversation);

        try
        {
            var engine = LMMEngine.Create(activeProvider);
            var agent = new LmmAgent(engine,
                $"You are Vantage, a calm, concise {ShellDialect.SystemName} assistant. " +
                "You are in Chat mode: you cannot see the user's screen and must not operate the " + ShellDialect.Computer + ". " +
                "Answer questions and help plan normally. " +
                (desktopProblem is null
                    ? $"If the user asks you to perform an action on the {ShellDialect.Computer}, briefly ask them to enable Act for that instruction. "
                    : $"If the user asks you to perform an action on the {ShellDialect.Computer}, do not attempt it: tell them this, word for word, and then offer how to do it by hand. \"{desktopProblem}\" Write plain text, not Markdown. ") +
                "Never claim an action was performed in Chat mode.");

            var history = conversation.Messages
                .Where(m => !ReferenceEquals(m, assistantMessage)
                    && !string.IsNullOrWhiteSpace(TextOfTurn(m)))
                .ToList();
            // Not the chat's name: two words are no goal to go by.
            agent.ActiveTaskGoal = history.LastOrDefault(m => m.Role.Equals("user", StringComparison.OrdinalIgnoreCase))?.Text ?? conversation.Title;
            foreach (var message in history)
            {
                token.ThrowIfCancellationRequested();
                var role = message.Role.Equals("user", StringComparison.OrdinalIgnoreCase)
                    ? "user"
                    : "assistant";
                agent.AddTextMessage(TextOfTurn(message)!, role);
            }

            var reply = await CommonUtils.CallLlmSafeAsync(
                agent,
                temperature: 0.2,
                maxNewTokens: 4096,
                ct: token);
            token.ThrowIfCancellationRequested();
            assistantMessage.Text = string.IsNullOrWhiteSpace(reply)
                ? "The provider returned an empty response."
                : reply.Trim();
        }
        catch (OperationCanceledException)
        {
            if (string.IsNullOrWhiteSpace(assistantMessage.Text))
                assistantMessage.Text = "Stopped.";
        }
        catch (Exception ex)
        {
            assistantMessage.IsError = true;
            assistantMessage.Text = $"[Provider error] {ex.Message}";
        }
        finally
        {
            conversation.Touch();
            if (ReferenceEquals(_responseCts, responseCts))
            {
                SetResponding(false);
                _responseCts = null;
                _responseConversation = null;
            }
            responseCts.Dispose();
            RefreshSearchAndConversations();
            await PersistAsync();
            RestoreComposerFocus();
            _ = NameChatAsync(conversation, activeProvider);
        }
    }

    /// <summary>
    /// Stub reply used when no Anthropic-compatible provider has an API key.
    /// Keeps the original "saved locally" tone so the chat surface still
    /// produces a useful response when the agent loop can't be entered.
    /// </summary>
    private async Task EmitPlainReplyAsync(
        Conversation conversation,
        string text,
        long requestVersion)
    {
        if (requestVersion != _responseRequestVersion) return;

        var responseCts = new CancellationTokenSource();
        _responseCts = responseCts;
        var token = responseCts.Token;
        SetResponding(true);

        var assistantMessage = new ChatMessage { Role = "assistant", CreatedAt = DateTimeOffset.Now };
        conversation.Messages.Add(assistantMessage);
        conversation.Touch();
        ActivateConversation(conversation);

        try
        {
            foreach (var chunk in ChunkMessage(text))
            {
                token.ThrowIfCancellationRequested();
                await Task.Delay(20, token);
                assistantMessage.AppendText(chunk);
                if (_activeConversation == conversation)
                    MessagesList.ScrollIntoView(assistantMessage);
            }
        }
        catch (OperationCanceledException)
        {
            // user hit Stop — leave the partial message as-is
        }
        finally
        {
            conversation.Touch();
            if (ReferenceEquals(_responseCts, responseCts))
            {
                SetResponding(false);
                _responseCts = null;
                _responseConversation = null;
            }
            responseCts.Dispose();
            RefreshSearchAndConversations();
            await PersistAsync();
            RestoreComposerFocus();
        }
    }

    private void RestoreComposerFocus()
    {
        // Collection refreshes can hand focus to the sidebar search box.
        // Queue this behind the current layout pass so Enter-to-send remains
        // a continuous keyboard workflow after Chat, Act, Stop, or failure.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (InputBox.IsEnabled && InputBox.Visibility == Visibility.Visible)
                InputBox.Focus(FocusState.Keyboard);
        });
    }

    private static IEnumerable<string> ChunkMessage(string text)
    {
        for (var i = 0; i < text.Length; i += 8)
            yield return text.Substring(i, Math.Min(8, text.Length - i));
    }

    private void StopButton_Click(object sender, RoutedEventArgs e) => StopResponse();

    private void StopResponse()
    {
        _responseRequestVersion++;
        _responseConversation = null;

        // Echo into the model-agnostic bring-to-front path too, so the
        // window snaps back the instant the user mashes Stop / Esc —
        // we don't have to wait for the cancellation to fully unwind
        // through AgentS3 → OnRunFinished. The OnRunFinished hook will
        // ALSO bring forward (idempotent), so this is just an early
        // signal.
        bool canceling = false;
        if (_responseCts is { IsCancellationRequested: false })
        {
            _responseCts.Cancel();
            canceling = true;
        }
        if (_agentRunCts is { IsCancellationRequested: false })
        {
            _agentRunCts.Cancel();
            canceling = true;
        }
        if (canceling) BringVantageToFront(this);
    }

    private void SetResponding(bool isResponding)
    {
        if (isResponding)
        {
            SendButton.Visibility = Visibility.Collapsed;
            StopButton.Visibility = Visibility.Visible;
            StopButton.IsEnabled = true;
            RunStatusPill.Visibility = Visibility.Visible;
            RunStatusText.Text = "Running";
            if (RootGrid.Resources["FocusEdgeBrush"] is Brush accent)
                ComposerCard.BorderBrush = accent;
            StartRunStatusPulse();
        }
        else
        {
            SendButton.Visibility = Visibility.Visible;
            StopButton.Visibility = Visibility.Collapsed;
            StopButton.IsEnabled = false;
            RunStatusPill.Visibility = Visibility.Collapsed;
            var edge = InputBox.FocusState == FocusState.Unfocused ? "ComposerBorderBrush" : "FocusEdgeBrush";
            if (RootGrid.Resources[edge] is Brush baseBorder)
                ComposerCard.BorderBrush = baseBorder;
            StopRunStatusPulse();
        }
    }

    /// <summary>
    /// Pick which Provider drives the agent for this turn. Honours the
    /// user's composer selection first; falls back to the first candidate
    /// whose vision classifier isn't a definitive `No`; finally falls
    /// back to candidates[0]. Returns (null, blockedReason) when no
    /// provider is suitable (no active+keyed providers, or the active
    /// choice has a hard vision-cap rejection).
    /// </summary>
    private async Task<(Provider? Provider, string? BlockedReason, bool TextOnly)> PickActiveProviderAsync(bool requiresVision)
    {
        // One candidate per (provider, model): the engines and the vision
        // classifier read DefaultModel, so each candidate is a copy of its
        // provider pinned to that model.
        var candidates = _providers
            .Where(p => p.IsEnabled && !string.IsNullOrWhiteSpace(p.ApiKey))
            .SelectMany(p => p.Models.Where(m => !string.IsNullOrWhiteSpace(m.Id)).Select(p.ForModel))
            .ToList();
        if (candidates.Count == 0)
        {
            return (null, "No active AI provider with an API key and a model configured yet; please enable " +
                         "and configure a provider in the AI Providers screen.", false);
        }

        // Honour the user's explicit composer selection when it's still enabled.
        Provider? activeProvider = null;
        if (ModelSelector?.SelectedItem is ModelChoice selectedChoice
            && candidates.Any(p => p.Id == selectedChoice.Provider.Id && p.DefaultModel == selectedChoice.ModelId))
        {
            activeProvider = selectedChoice.Provider.ForModel(selectedChoice.Model);
        }
        else if (!requiresVision)
        {
            activeProvider = candidates[0];
        }
        else
        {
            // First provider whose vision verdict isn't `No` — Unknown is
            // allowed (we'll detect rejection at runtime). Cheap heuristic
            // first, live probe only as fallback.
            foreach (var p in candidates)
            {
                var verdict = await _visionCapability.SupportsAsync(p);
                if (verdict != VisionVerdict.No)
                {
                    activeProvider = p;
                    break;
                }
            }
            activeProvider ??= candidates[0];
        }

        if (!requiresVision) return (activeProvider, null, false);

        // A model known to take no images works from the text UI Automation
        // reads instead of screenshots. It used to be refused outright, with
        // advice to turn off an Act switch the app does not have.
        var verdict0 = await _visionCapability.SupportsAsync(activeProvider);
        return (activeProvider, null, verdict0 == VisionVerdict.No);
    }
}
