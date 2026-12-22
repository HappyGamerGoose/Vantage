// SPDX-License-Identifier: MIT
// Vantage — MainWindow.AgentHooks.cs
//
// IRunHooks implementation that drives the structured AgentRunViewModel
// out of an AgentStep execution. Owns the lifecycle of the visualization:
// starts a fresh run, ingests step results, finishes the run. All dispatch
// happens on the UI thread via DispatcherQueue.TryEnqueue.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Vantage.Common;
using Vantage.Models;
using Vantage.Services;
using Vantage.Services.Agent;
using Windows.System;

namespace Vantage;

public sealed partial class MainWindow
{
    private sealed class MainWindowAgentHooks : IRunHooks
    {
        private readonly MainWindow _self;
        private readonly Conversation _conversation;
        private readonly ChatMessage _assistantMessage;
        private readonly AgentRunViewModel _run;
        private static readonly TimeSpan RunSaveInterval = TimeSpan.FromSeconds(15);
        private DateTimeOffset _lastSave = DateTimeOffset.UtcNow;
        private DateTimeOffset _stepStartedAt = DateTimeOffset.UtcNow;
        private readonly string _snapshotRun;
        // What the on-screen bar said last, to show again after a pause or countdown.
        private string _status = "Starting";

        public MainWindowAgentHooks(
            MainWindow self,
            Conversation conversation,
            ChatMessage assistant,
            string snapshotRun)
        {
            _self = self;
            _snapshotRun = snapshotRun;
            _conversation = conversation;
            _assistantMessage = assistant;
            // Already on the UI thread, change the run now. Queueing it behind the
            // caller left the save that follows with the run still open, and a
            // finished run reached the disk as unfinished.
            _run = new AgentRunViewModel(a =>
            {
                if (self.DispatcherQueue.HasThreadAccess) a();
                else self.DispatcherQueue.TryEnqueue(() => a());
            });
            // Tag the host message so the DataTemplate switches to the
            // structured view automatically.
            assistant.IsAgentRun = true;
            assistant.AgentRun = _run;
        }

        public Task OnRunStartedAsync(
            int displayWidth,
            int displayHeight,
            CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromCanceled(ct);

            void Prepare()
            {
                _self.PrepareAgentWorkspace();
                _run.HeaderTitle = "Working on your desktop";
                _run.StatusText  = "Initializing…";
                ScrollIntoViewIfVisible();
            }

            if (_self.DispatcherQueue.HasThreadAccess)
            {
                Prepare();
                return Task.CompletedTask;
            }

            var completion = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_self.DispatcherQueue.TryEnqueue(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    completion.TrySetCanceled(ct);
                    return;
                }
                try
                {
                    Prepare();
                    completion.TrySetResult();
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            }))
            {
                completion.TrySetException(
                    new InvalidOperationException("UI dispatcher unavailable before screen capture."));
            }
            return completion.Task;
        }

        public void OnStepCompleted(int step, ActionResult result)
        {
            _self.DispatcherQueue.TryEnqueue(() =>
            {
                // This step has finished, so it carries its own outcome and time.
                // Closing the previous step with this result instead put every
                // failure and duration one step too early.
                var finishedAt = DateTimeOffset.UtcNow;
                var phase = PhaseParser.Parse(step, result);
                phase.StartedAt = _stepStartedAt;
                phase.FinishedAt = finishedAt;
                phase.Status = result.Description?.StartsWith("NOT DONE", StringComparison.Ordinal) == true
                    ? PhaseStatus.Failed
                    : MapToPhaseStatus(result.Outcome);
                _stepStartedAt = finishedAt;
                _run.AddPhase(phase);
                ScrollIntoViewIfVisible();

                // A run can last many minutes, and its record used to reach the
                // disk only when it ended, so a crash lost all of it.
                if (DateTimeOffset.UtcNow - _lastSave >= RunSaveInterval)
                {
                    _lastSave = DateTimeOffset.UtcNow;
                    _ = _self.PersistCoreAsync();
                }
            });
        }

        public void OnRunFinished(string reason)
        {
            // Make every completed run immediately diagnosable. The writers
            // are reopened lazily on the next run, so this keeps the normal
            // batched-write performance without hiding the final entries.
            CommonUtils.FlushLogs();
            _self.DispatcherQueue.TryEnqueue(() =>
            {
                // A steered command could have switched off asking, or added a
                // provider, in the files Vantage keeps. What Vantage holds wins.
                if (LocalPreferences.RestoreIfChanged())
                {
                    CommonUtils.LogDiagnostic("settings-restored-after-run", string.Empty);
                    reason += "\n\nSomething other than you changed Vantage's settings file during this run, so it was put back.";
                }
                try { _self._providerStore.Save(_self._providers); }
                catch (Exception ex) { CommonUtils.LogDiagnostic("providers-restore-failed", ex.Message); }
                RunSnapshot.End(_snapshotRun);

                // Final terminator — close out any in-flight phase then
                // mark the run as done. Detect success/fail from the
                // reason text since AgentS3 prefixes with "done" / "failed".
                var kind = PhaseStatus.Done;
                var kindLabel = "done";
                if (reason.StartsWith("fail", StringComparison.OrdinalIgnoreCase)
                    || reason.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                    || reason.StartsWith("halted", StringComparison.OrdinalIgnoreCase)
                    || reason.StartsWith("stopped", StringComparison.OrdinalIgnoreCase)
                    || reason.StartsWith("cancelled", StringComparison.OrdinalIgnoreCase))
                {
                    kind = PhaseStatus.Failed;
                    kindLabel = "fail";
                }
                else if (reason.StartsWith("needs review", StringComparison.OrdinalIgnoreCase))
                {
                    kindLabel = "review";
                }
                _run.FinishLastRunning(kind);
                _run.Mutate(vm =>
                {
                    vm.IsFinished = true;
                    vm.TerminationLabel = reason;
                    vm.TerminationKind  = kindLabel;
                    // The last step's name and "Working on…" are wrong once it is over.
                    vm.HeaderTitle = kindLabel switch
                    {
                        "fail" when reason.StartsWith("Stopped.", StringComparison.Ordinal) => "Stopped",
                        "fail"   => "Did not finish",
                        "review" => "Finished, needs review",
                        _        => "Finished on your desktop",
                    };
                    vm.StatusText = kindLabel == "fail" ? "Failed" : "Done";
                });
                ScrollIntoViewIfVisible();

                // The chat's own save can run before this, and would leave the
                // run on disk looking unfinished.
                _lastSave = DateTimeOffset.UtcNow;
                _ = _self.PersistCoreAsync();

                // Bring Vantage back to front so the user always knows
                // where the run ended. Without this the user has to alt-tab
                // back manually after every long-horizon task — and during
                // a run failure mid-task it's not obvious whether the
                // agent is still grinding or already gave up.
                //
                // Works for ALL terminal paths: Done / FailedFatal /
                // OperationCanceledException (Esc / Stop button) / generic
                // Exception — AgentS3.RunAsync funnels every exit through
                // OnRunFinished. Model-agnostic: doesn't matter which LLM
                // did the work, only that the run loop terminated.
                BringVantageToFront(_self);
            });
        }

        public void OnStatus(string text)
        {
            _status = text;
            AgentOverlay.SetStatus(text);
        }

        public void OnPaused(bool paused)
        {
            if (paused) AgentOverlay.SetStatus("Paused while you use the mouse or keyboard", AgentOverlay.Tone.Paused);
            else AgentOverlay.SetStatus(_status);
        }

        public void OnHold(string? what, int secondsLeft)
        {
            if (what is null) AgentOverlay.SetStatus(_status);
            else AgentOverlay.SetStatus($"About to {what} in {secondsLeft} · move the mouse to hold", AgentOverlay.Tone.Hold);
        }

        // Nobody could stop a countdown they cannot see.
        public bool CanShowHold => AgentOverlay.Shown;

        private static readonly TimeSpan ApprovalTimeout = TimeSpan.FromMinutes(2);
        // Long enough that a key already on its way, or one sent the moment the
        // dialog appears, cannot allow the step.
        private static readonly TimeSpan ApprovalArmDelay = TimeSpan.FromSeconds(1.5);

        /// <summary>
        /// Shows the risky step and waits for the user. The run is paused while
        /// the dialog is open, so the model cannot answer it, and a click or key
        /// that a program sends, rather than the user's own mouse or keyboard,
        /// cannot allow it. No answer, a closed dialog or any failure counts as no.
        /// </summary>
        public Task<bool> RequestApprovalAsync(ApprovalRequest request, CancellationToken ct)
        {
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            AgentOverlay.SetStatus("Waiting for you to allow a step in Vantage", AgentOverlay.Tone.Paused);
            _ = answer.Task.ContinueWith(_ => AgentOverlay.SetStatus(_status), TaskScheduler.Default);
            if (!_self.DispatcherQueue.TryEnqueue(async () =>
            {
                var previous = NativeInterop.GetForegroundWindow();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(ApprovalTimeout);
                // Only one dialog can be open at a time. With one of the user's
                // open, such as Rename chat, showing this one threw, and the step
                // was refused unseen and counted toward the declines that stop the
                // run. It waits for that dialog to close, within the time limit,
                // before input is watched, so what is typed there never counts.
                try
                {
                    BringVantageToFront(_self);
                    while (_self.RootGrid.XamlRoot is { } root
                        && Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.Child is ContentDialog))
                        await Task.Delay(250, timeout.Token);
                }
                catch (Exception ex)
                {
                    CommonUtils.LogDiagnostic("approval-dialog-failed", ex.Message);
                    answer.TrySetResult(false);
                    _self.MinimizeForAgentCapture();
                    if (previous != IntPtr.Zero) NativeInterop.SetForegroundWindow(previous);
                    return;
                }
                ContentDialog? dialog = null;
                using var origin = new InputOriginGuard();
                if (!origin.Watching) CommonUtils.LogDiagnostic("approval-input-watch-unavailable", string.Empty);
                var allowed = false;
                try
                {
                    dialog = BuildApprovalDialog(request, origin);
                    using var hide = timeout.Token.Register(() => _self.DispatcherQueue.TryEnqueue(() => dialog.Hide()));
                    var result = await dialog.ShowAsync();
                    allowed = result == ContentDialogResult.Primary && !timeout.IsCancellationRequested;
                }
                catch (Exception ex)
                {
                    CommonUtils.LogDiagnostic("approval-dialog-failed", ex.Message);
                }
                finally
                {
                    // Back out of the way, with the window the run was using in front again.
                    _self.MinimizeForAgentCapture();
                    if (previous != IntPtr.Zero) NativeInterop.SetForegroundWindow(previous);
                    // Only then does the run go on: answered first, the step could
                    // start while Vantage was still in front, and its keys were refused.
                    answer.TrySetResult(allowed);
                }
            }))
            {
                answer.TrySetResult(false);
            }
            return answer.Task;
        }

        private ContentDialog BuildApprovalDialog(ApprovalRequest request, InputOriginGuard origin)
        {
            var body = new StackPanel { Spacing = 12, MaxWidth = 560 };
            body.Children.Add(new TextBlock
            {
                Text = "Vantage paused before a step that " + string.Join(", ", request.Reasons) + ".",
                TextWrapping = TextWrapping.Wrap,
            });
            body.Children.Add(new TextBox
            {
                Text = request.Command.Length <= 4000 ? request.Command : request.Command[..4000] + "…",
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true,
                MaxHeight = 180,
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"),
            });
            foreach (var warning in request.Warnings)
            {
                body.Children.Add(Notice(warning, RunBrush.Warning, RunBrush.WarningSoft, out _));
            }
            body.Children.Add(new TextBlock
            {
                Text = "Vantage's reason: " + request.ModelReason,
                TextWrapping = TextWrapping.Wrap,
            });
            body.Children.Add(new TextBlock
            {
                Text = "Only allow it if it is part of what you asked for. Text on a web page, in a file or in a message can try to make Vantage run commands. Esc stops the run.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Foreground = RunBrush.Secondary,
            });
            var programNote = Notice(string.Empty, RunBrush.Danger, RunBrush.DangerSoft, out var programNoteText);
            programNote.Visibility = Visibility.Collapsed;
            body.Children.Add(programNote);

            var dialog = new ContentDialog
            {
                Title = request.What + "?",
                Content = new ScrollViewer { Content = body, MaxHeight = 520 },
                PrimaryButtonText = "Allow once",
                CloseButtonText = "Don't allow",
                // A stray Enter must not allow it.
                DefaultButton = ContentDialogButton.Close,
                IsPrimaryButtonEnabled = false,
                XamlRoot = _self.RootGrid.XamlRoot,
            };
            var arm = _self.DispatcherQueue.CreateTimer();
            arm.Interval = ApprovalArmDelay;
            arm.IsRepeating = false;
            arm.Tick += (_, _) => dialog.IsPrimaryButtonEnabled = origin.ProgramPresses == 0;
            dialog.Opened += (_, _) => arm.Start();
            dialog.Closed += (_, _) => arm.Stop();
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (origin.WhyNotTheUser() is not { } why) return;
                args.Cancel = true;
                programNoteText.Text = why;
                programNote.Visibility = Visibility.Visible;
                // Once a program has sent input here, nothing it does can be trusted for this step.
                if (origin.ProgramPresses > 0) dialog.IsPrimaryButtonEnabled = false;
                CommonUtils.LogDiagnostic("approval-not-from-user", $"programInputs={origin.ProgramPresses} why=\"{why}\"");
            };
            DialogStyle.Apply(dialog, _self.RootGrid);
            return dialog;
        }

        /// <summary>A tinted block with a warning sign, for what the user must not miss.</summary>
        private static Border Notice(string text, Microsoft.UI.Xaml.Media.Brush ink, Microsoft.UI.Xaml.Media.Brush fill, out TextBlock label)
        {
            label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            Grid.SetColumn(label, 1);
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new FontIcon { FontSize = 16, Glyph = "\uE7BA", Foreground = ink, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) });
            row.Children.Add(label);
            return new Border { Background = fill, CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 12, 10), Child = row };
        }

        private static PhaseStatus MapToPhaseStatus(ActionOutcome o) => o switch
        {
            ActionOutcome.Done        => PhaseStatus.Done,
            ActionOutcome.FailedFatal => PhaseStatus.Failed,
            ActionOutcome.Failed      => PhaseStatus.Failed,
            _                         => PhaseStatus.Done,
        };

        private void ScrollIntoViewIfVisible()
        {
            if (ReferenceEquals(_self._activeConversation, _conversation))
            {
                _self.MessagesList.ScrollIntoView(_assistantMessage);
            }
        }
    }

    // ════════════════════════════════════════════════════════════════════
    //  Bring-Vantage-to-front helpers (model-agnostic)
    // ════════════════════════════════════════════════════════════════════
    //
    // The agent runs LLM-driven sends against the user's desktop. While
    // it's running, the user might switch to another app to do something
    // else. When the run ends (success / failure / cancellation /
    // exception), Vantage must reliably come back to the foreground so
    // the user knows the work is done. Without this, the agent can sit
    // "running" behind a browser window with no visible progress and no
    // audible signal.
    //
    // Single Activate() is unreliable on Windows because:
    //   1. The foreground-attraction timer on user32 blocks the request
    //      if our process wasn't recently in the foreground. For
    //      long-running tasks (10+ minutes) this almost certainly failed.
    //   2. Minimize → un-minimize chain doesn't always restore focus.
    //   3. The dispatcher queue might run on a thread that isn't allowed
    //      to call SetForegroundWindow.
    //
    // We layer 4 strategies and retry the whole sequence a few times
    // with small sleeps between, so any single failure doesn't suppress
    // the rest from succeeding.

    // All Win32 P/Invoke declarations are now in Common/NativeInterop.
    // Locally we just use them through that single source of truth.

    /// <summary>
    /// Pull Vantage back to the foreground using a layered, retrying
    /// strategy. Model-agnostic — works whether the run terminated from
    /// a successful JSON action, a fatal failure, an Esc cancellation,
    /// or an unhandled exception. Safe to call from the UI thread or the
    /// dispatcher queue.
    ///
    /// Window state policy: when a task finishes, the window is
    /// <b>maximized</b>, not "Maximize then Restore". The previous
    /// `Maximize(); Restore();` pattern was a polite "show me briefly"
    /// gesture that — because `Restore()` reverts the maximized state
    /// to whatever was there before — left the user staring at a
    /// 1180x760 window every time the agent finished a step. The user
    /// explicitly asked for fully-maximized on completion, so we now
    /// end in <c>OverlappedPresenterState.Maximized</c> no matter what
    /// the pre-task state was. If the user snapped the window to a
    /// side before the task, the completion will pull it back to full
    /// screen — that's the explicit ask.
    /// </summary>
    public static void BringVantageToFront(MainWindow self, int maxAttempts = 4)
    {
        if (self is null) return;
        try
        {
            // Run on UI thread synchronously — SetForegroundWindow must
            // be called by the foreground thread, which is the user's
            // desktop session by definition; we ARE on the dispatcher
            // queue thread, but the framework cross-marshals.
            if (self.DispatcherQueue is { } dq
                && !dq.HasThreadAccess)
            {
                dq.TryEnqueue(() => BringVantageToFront(self, maxAttempts));
                return;
            }

            IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(self);
            CommonUtils.LogDiagnostic("worker-bring-to-front-start",
                $"hwnd=0x{(hwnd == IntPtr.Zero ? "0" : hwnd.ToString("X"))} attempts={maxAttempts}");

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    // 1) WinUI Activate — pulls XamlRoot + window back to
                    //    top of Z-order. Doesn't always restore focus
                    //    from a minimized state, but it's cheap.
                    self.Activate();

                    // 2) AppWindow MoveInZOrderAtTop + Show + Restore.
                    //    Designed to overcome the foreground-attraction
                    //    timer because AppWindow is part of the same
                    //    process and gets the more permissive path.
                    if (self.AppWindow is { } aw)
                    {
                        aw.MoveInZOrderAtTop();
                        aw.Show();
                        if (aw.Presenter is Microsoft.UI.Windowing.OverlappedPresenter overlapped)
                        {
                            // Bring back to full screen on task end
                            // regardless of the pre-task window state.
                            // The previous Maximize+Restore pair ended
                            // in Restored (normal) state and was
                            // shrinking the window out from under the
                            // user. Maximize is idempotent: if we're
                            // already there, this is a no-op.
                            try { overlapped.Maximize(); } catch { }
                        }
                    }

                    // 3) Win32 belt-and-suspenders on top of the
                    //    AppWindow APIs. Each call is cheap and one of
                    //    them usually succeeds. We deliberately do NOT
                    //    pass SW_RESTORE here — the previous version
                    //    did, and SW_RESTORE on a maximized window
                    //    actively reverts to normal / Restored state,
                    //    shrinking Vantage out from under the user the
                    //    moment a task ended. SW_SHOW is the right
                    //    primitive for "make sure the window is
                    //    visible": it's a no-op for a normal or
                    //    maximized window, and for a minimized one it
                    //    brings it back in its previous size (which
                    //    Windows tracks for us).
                    if (hwnd != IntPtr.Zero)
                    {
                        NativeInterop.ShowWindow(hwnd, NativeInterop.SW_SHOW);
                        NativeInterop.BringWindowToTop(hwnd);
                        NativeInterop.SetForegroundWindow(hwnd);
                    }

                    // 4) Drop focus into the composer so the user can
                    //    immediately type the next prompt.
                    try { self.InputBox.Focus(FocusState.Keyboard); } catch { }
                }
                catch (Exception attemptEx)
                {
                    CommonUtils.LogDiagnostic("worker-bring-to-front-attempt-failed",
                        $"attempt={attempt} error={attemptEx.Message}");
                }

                // Verify we won the foreground race. If we did, skip the
                // remaining attempts (and their delays).
                if (hwnd != IntPtr.Zero && NativeInterop.GetForegroundWindow() == hwnd)
                {
                    CommonUtils.LogDiagnostic("worker-bring-to-front-success",
                        $"attempt={attempt}");
                    QueueDelayedComposerFocus(self);
                    return;
                }

                // Tiny delay between attempts — gives Win32's focus
                // arbitration a moment to settle before the next try.
                System.Threading.Thread.Sleep(80);
            }

            CommonUtils.LogDiagnostic("worker-bring-to-front-final",
                $"did-not-win-foreground after {maxAttempts} attempts; hwnd=0x" +
                (hwnd == IntPtr.Zero ? "0" : hwnd.ToString("X")));
            QueueDelayedComposerFocus(self);
        }
        catch (Exception ex)
        {
            CommonUtils.LogDiagnostic("worker-bring-to-front-failed",
                ex.Message);
        }
    }

    private static void QueueDelayedComposerFocus(MainWindow self)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(180);
            self.DispatcherQueue.TryEnqueue(() =>
            {
                try { self.InputBox.Focus(FocusState.Keyboard); } catch { }
            });
        });
    }
}
