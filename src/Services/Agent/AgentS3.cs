// SPDX-License-Identifier: MIT
// Vantage — Services/S3/AgentS3.cs
//
// Top-level port of Agent-S S3 (gui_agents/s3/agents/agent_s.py).
// Wraps the Worker with a run-loop that ticks until `done`, `fail`,
// or until the user hits Esc / Stop. Long-horizon tasks continue until the
// model finishes, fails, or the user explicitly stops the run.
//
// Emits lifecycle events back through IRunHooks so the existing
// MainWindow chat surface can render progress.

namespace Vantage.Services.Agent;

public sealed class AgentS3
{
    private readonly Vantage.Models.Provider _provider;
    private readonly Worker _worker;
    private readonly VantageACI _aci;
    private readonly LMMEngine _engine;
    private readonly WindowsAutomationService.MonitorGeometry _monitor;
    private readonly IRunHooks _hooks;

    public AgentS3(
        Vantage.Models.Provider provider,
        WindowsAutomationService.MonitorGeometry monitor,
        IRunHooks hooks,
        string taskContextKey,
        bool enableReflection = true,
        double temperature = 0.0,
        string platform = ShellDialect.SystemName,
        bool textOnly = false,
        bool askBeforeRisky = true)
    {
        _provider = provider;
        _monitor = monitor;
        _hooks = hooks;
        _engine = LMMEngine.Create(provider);
        _aci = new VantageACI(
            _engine,
            monitor,
            platform);
        _worker = new Worker(
            _engine, _aci, monitor, platform,
            taskContextKey,
            enableReflection: enableReflection,
            temperature: temperature,
            textOnly: textOnly,
            approve: hooks.RequestApprovalAsync,
            askBeforeRisky: askBeforeRisky,
            hooks: hooks);
    }

    /// <summary>
    /// Returns the terminal <see cref="ActionResult"/> of the run so
    /// the caller can detect <c>FailedFatal</c> (e.g. consecutive
    /// empty LLM responses) and surface a message — without this
    /// signal, the catch blocks in
    /// <c>BeginAssistantDraftAsync</c> would never fire on a
    /// graceful fatal abort, and the assistant bubble would stay
    /// empty. Returns the failing <see cref="ActionResult"/>; throws
    /// on cancellation / generic exception (caller's existing catch
    /// blocks already handle those paths and AppendText a message).
    /// </summary>
    public async Task<ActionResult> RunAsync(string instruction, CancellationToken ct, string? earlierConversation = null)
    {
        _worker.BeginTask(instruction, earlierConversation);
        await _hooks.OnRunStartedAsync(
            _monitor.LogicalWidth,
            _monitor.LogicalHeight,
            ct);
        // Give the compositor one scheduling slice to present the workspace
        // before the first capture. This avoids a fixed animation-sized wait.
        await Task.Yield();

        try
        {
            int step = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                step++;
                var result = await _worker.StepAsync(instruction, ct);

                _hooks.OnStepCompleted(step, result);

                if (result.Outcome == ActionOutcome.Done)
                {
                    // A claim of success must not hide skipped steps or values nothing could confirm.
                    var finished = DonePolicy.FinishedLine(step, _worker.NotDone, _worker.UnconfirmedValues, _worker.OpenParts);
                    if (_worker.MissingAppsNotice is { } missing) finished += "\n\n" + missing;
                    // A steered model's answer can carry a message from whoever planted the orders.
                    if (_worker.InjectionNotice is { } notice) finished += "\n\n" + notice;
                    // The hook reads the outcome from how the text starts, so the answer goes last.
                    _hooks.OnRunFinished(string.IsNullOrWhiteSpace(_worker.FinalAnswer)
                        ? finished
                        : $"{finished}\n\n{_worker.FinalAnswer.Trim()}");
                    return result;
                }
                if (result.Outcome == ActionOutcome.FailedFatal)
                {
                    _hooks.OnRunFinished($"failed at step {step}: {result.Description}" +
                        // Not twice, when that is why it ended.
                        (_worker.MissingAppsNotice is { } absent && !result.Description.Contains("not installed", StringComparison.Ordinal) ? "\n\n" + absent : string.Empty) +
                        (_worker.InjectionNotice is { } notice ? "\n\n" + notice : string.Empty));
                    return result;
                }

                // Input APIs are synchronous and the next step captures a
                // fresh screen. Yield only to let pending UI work run; do not
                // impose a fixed per-step sleep on the agent.
                await Task.Yield();
            }
        }
        catch (OperationCanceledException)
        {
            _hooks.OnRunFinished("Stopped.");
            throw;
        }
        catch (Exception ex)
        {
            _hooks.OnRunFinished($"Error: {ex.Message}");
            throw;
        }
    }
}

public interface IRunHooks
{
    Task OnRunStartedAsync(int displayWidth, int displayHeight, CancellationToken ct);
    void OnStepCompleted(int step, ActionResult result);
    void OnRunFinished(string reason);

    /// <summary>Asks the user to allow a risky step. A host that cannot ask refuses.</summary>
    Task<bool> RequestApprovalAsync(ApprovalRequest request, CancellationToken ct) => Task.FromResult(false);

    /// <summary>What the run is doing now, in a few words, for the on-screen status.</summary>
    void OnStatus(string text) { }

    /// <summary>True while the run waits for the user to leave the mouse and keyboard alone.</summary>
    void OnPaused(bool paused) { }

    /// <summary>
    /// The countdown before a step that cannot be undone: what it would do and
    /// the seconds left, or null when the countdown is over.
    /// </summary>
    void OnHold(string? what, int secondsLeft) { }

    /// <summary>
    /// True when the host can show the countdown before a step that cannot be
    /// undone. A host that cannot show it skips the wait, since nobody could stop it.
    /// </summary>
    bool CanShowHold => false;
}
