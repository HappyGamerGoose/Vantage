// SPDX-License-Identifier: MIT
// Vantage — Models/AgentRunViewModel.cs
//
// Live view-model behind the run card in MainWindow.xaml: a status badge and
// title, one line that sums the run up, what the run found or why it ended,
// and one row per step.
//
// Hooks call Mutate() to push changes through the UI dispatcher so bindings
// update on the UI thread. PhaseRecord raises its own changes, so a step's
// status and time update without rebuilding the list.

using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Vantage.Services;
using Windows.UI;

namespace Vantage.Models;

public sealed class AgentRunViewModel : INotifyPropertyChanged
{
    private readonly Action<Action> _marshal;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _tickTimer;
    private DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private int _stepsCompleted;

    public AgentRunViewModel(Action<Action> marshal)
    {
        _marshal = marshal;
        try
        {
            var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (queue is { } q)
            {
                _tickTimer = q.CreateTimer();
                _tickTimer.Interval = TimeSpan.FromMilliseconds(500);
                _tickTimer.Tick += (s, e) => OnPropertyChanged(nameof(ElapsedLabel));
            }
        }
        catch
        {
            // Best-effort tick — elapsed time is decorative, not load-bearing.
        }
    }

    public ObservableCollection<PhaseRecord> Phases { get; } = new();

    /// <summary>Heading line: e.g. "Vantage is working on your task".</summary>
    private string _headerTitle = "Working on your task";
    public string HeaderTitle { get => _headerTitle; set => Set(ref _headerTitle, value); }

    /// <summary>Subheading: "Started 2 s ago" or current action blurb.</summary>
    private string _statusText = "Initializing…";
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }

    /// <summary>Elapsed time clock — refreshed by the tick timer.</summary>
    public string ElapsedLabel
    {
        get
        {
            // For a finished run restored from a snapshot, the
            // duration is frozen to FinalDurationMs so the displayed
            // time doesn't drift forward on every app launch. For a
            // live run, FinalDurationMs is null and we compute from
            // wall-clock against _startedAt.
            var elapsed = _finalDurationMs.HasValue
                ? TimeSpan.FromMilliseconds(_finalDurationMs.Value)
                : DateTimeOffset.UtcNow - _startedAt;
            return FormatElapsed(elapsed);
        }
    }

    /// <summary>True once the run has ended.</summary>
    private bool _isFinished;
    public bool IsFinished
    {
        get => _isFinished;
        set
        {
            if (Set(ref _isFinished, value))
            {
                if (value)
                {
                    _finalDurationMs ??= Math.Max(
                        0,
                        (long)(DateTimeOffset.UtcNow - _startedAt).TotalMilliseconds);
                    _tickTimer?.Stop();
                    OnPropertyChanged(nameof(ElapsedLabel));
                }
                else _tickTimer?.Start();
                RaiseOutcome();
            }
        }
    }

    /// <summary>"done in 4 steps · 47s" / "failed at step 5 · quota exhausted".</summary>
    private string? _terminationLabel;
    public string? TerminationLabel
    {
        get => _terminationLabel;
        set { if (Set(ref _terminationLabel, value)) RaiseOutcome(); }
    }

    /// <summary>done | review | fail.</summary>
    private string? _terminationKind;
    public string? TerminationKind { get => _terminationKind; set { if (Set(ref _terminationKind, value)) RaiseOutcome(); } }

    /// <summary>Steps completed so far.</summary>
    public int StepsCompleted
    {
        get => _stepsCompleted;
        set { if (Set(ref _stepsCompleted, value)) OnPropertyChanged(nameof(SummaryLine)); }
    }

    /// <summary>
    /// Total run duration in milliseconds, captured when the run
    /// finishes. For a live run this stays null and ElapsedLabel
    /// computes "now - StartedAt" so the clock ticks; for a run
    /// restored from a snapshot, the value is populated and the
    /// ElapsedLabel is frozen to that duration (so the user sees
    /// the same "47s" they saw at the moment the run ended, not a
    /// duration that drifts upward forever on every relaunch).
    /// </summary>
    private long? _finalDurationMs;
    public long? FinalDurationMs
    {
        get => _finalDurationMs;
        set { if (Set(ref _finalDurationMs, value)) OnPropertyChanged(nameof(ElapsedLabel)); }
    }

    /// <summary>How many of each kind of action the run took.</summary>
    public ObservableCollection<CounterRow> Counters { get; } = new();

    // ---- What the run card shows ----

    public bool IsRunning => !IsFinished;

    public Visibility OutcomeVisibility => IsFinished ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The user ended it, which is not a failure to alarm them with.</summary>
    private bool StoppedByUser => _terminationLabel?.StartsWith("Stopped.", StringComparison.Ordinal) == true;

    public string OutcomeGlyph => StoppedByUser ? "\uE71A" : _terminationKind switch
    {
        "fail"   => "\uE711",
        "review" => "\uE7BA",
        _        => "\uE73E",
    };

    public Brush OutcomeBrush => StoppedByUser ? RunBrush.Secondary : _terminationKind switch
    {
        "fail"   => RunBrush.Danger,
        "review" => RunBrush.Warning,
        _        => RunBrush.Success,
    };

    public Brush OutcomeBackground => StoppedByUser ? RunBrush.Subtle : _terminationKind switch
    {
        "fail"   => RunBrush.DangerSoft,
        "review" => RunBrush.WarningSoft,
        _        => RunBrush.SuccessSoft,
    };

    /// <summary>"5 steps · 2 clicks, 1 key press".</summary>
    public string SummaryLine
    {
        get
        {
            if (StepsCompleted == 0) return IsRunning ? "Getting started" : "No steps taken";
            var steps = StepsCompleted == 1 ? "1 step" : $"{StepsCompleted} steps";
            var actions = string.Join(", ", Counters.Where(c => c.Count > 0).Select(c => c.Phrase));
            return actions.Length == 0 ? steps : $"{steps} · {actions}";
        }
    }

    // The badge, the title and the summary line already say these.
    private static readonly Regex AlreadySaid = new(
        @"^(?:(?:done in \d+ steps?|Stopped\.)(?:\s*\n\s*|\s*$)|needs review: )",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>What the run found, or why it ended.</summary>
    public string OutcomeText
    {
        get
        {
            if (!IsFinished || string.IsNullOrWhiteSpace(_terminationLabel)) return string.Empty;
            var text = AlreadySaid.Replace(_terminationLabel.Trim(), string.Empty, 1);
            return text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
        }
    }

    public Visibility OutcomeTextVisibility => OutcomeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StepsVisibility => Phases.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    private void RaiseOutcome()
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(OutcomeVisibility));
        OnPropertyChanged(nameof(OutcomeGlyph));
        OnPropertyChanged(nameof(OutcomeBrush));
        OnPropertyChanged(nameof(OutcomeBackground));
        OnPropertyChanged(nameof(SummaryLine));
        OnPropertyChanged(nameof(OutcomeText));
        OnPropertyChanged(nameof(OutcomeTextVisibility));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>Run a mutation on the UI thread, then refresh dependent props.</summary>
    public void Mutate(Action<AgentRunViewModel> mutate) => _marshal(() => mutate(this));

    public void AddPhase(PhaseRecord phase) => Mutate(vm =>
    {
        if (vm.Phases.LastOrDefault() is { } previous) previous.HasNext = true;
        vm.Phases.Add(phase);
        vm.UpdateCounters();
        vm.StepsCompleted = vm.Phases.Count;
        vm.StatusText = phase.Title;
        OnPropertyChanged(nameof(StepsVisibility));
    });

    /// <summary>Mark the most recent running phase with a final status + duration.</summary>
    public void FinishLastRunning(PhaseStatus status)
    {
        Mutate(vm =>
        {
            if (vm.Phases.Count == 0) return;
            var last = vm.Phases[^1];
            if (last.Status != PhaseStatus.Running) return;
            last.Status = status;
            last.FinishedAt = DateTimeOffset.UtcNow;
            vm.StatusText = status == PhaseStatus.Failed ? "Failed" : "Done";
            vm.UpdateCounters();
        });
    }

    private void UpdateCounters()
    {
        // Group phases by their kind, surface top-N counters; recycles
        // the ObservableCollection so bindings see inserts/clears.
        var grouped = Phases.Where(p => p.Counter != null)
            .GroupBy(p => p.Counter!.Value)
            .Select(g => new CounterRow { Kind = g.Key, Count = g.Count() });
        Counters.Clear();
        foreach (var c in grouped) Counters.Add(c);
        OnPropertyChanged(nameof(SummaryLine));
    }

    private static string FormatElapsed(TimeSpan t)
    {
        if (t.TotalSeconds < 1) return "0s";
        if (t.TotalSeconds < 60) return $"{(int)t.TotalSeconds}s";
        if (t.TotalMinutes < 60) return $"{(int)t.TotalMinutes}m {t.Seconds}s";
        return $"{(int)t.TotalHours}h {t.Minutes}m";
    }

    /// <summary>
    /// Capture the view model's current state as a serializable
    /// snapshot. Called from the chat-history save path so a future
    /// load can rebuild the visualization. The live tick timer is
    /// deliberately not captured — a restored view model gets a
    /// fresh (stopped) tick timer because the run is by definition
    /// over.
    /// </summary>
    public AgentRunSnapshot CreateSnapshot() => new()
    {
        HeaderTitle    = _headerTitle,
        StatusText     = _statusText,
        IsFinished     = _isFinished,
        TerminationLabel = _terminationLabel,
        TerminationKind  = _terminationKind,
        StepsCompleted  = _stepsCompleted,
        StartedAt      = _startedAt,
        FinalDurationMs = _finalDurationMs ?? (long)(DateTimeOffset.UtcNow - _startedAt).TotalMilliseconds,
        Phases = Phases.Select(p => new PhaseSnapshot
        {
            Index      = p.Index,
            Kind       = p.Kind,
            Counter    = p.Counter,
            Status     = p.Status,
            Title      = p.Title,
            Subtitle   = p.Subtitle,
            StartedAt  = p.StartedAt,
            FinishedAt = p.FinishedAt,
        }).ToList(),
        Counters = Counters.Select(c => new CounterSnapshot
        {
            Kind  = c.Kind,
            Count = c.Count,
        }).ToList(),
    };

    /// <summary>
    /// Rebuild a finished-run view model from a persisted snapshot.
    /// The rebuilt VM is "frozen": IsFinished is true, the tick timer
    /// is created but immediately stopped (no clock drift), and
    /// FinalDurationMs is set so the ElapsedLabel renders the
    /// original duration rather than "now - StartedAt". Icons and
    /// wording come from each stored Kind, so a later change to them
    /// also applies to old snapshots.
    /// </summary>
    public static AgentRunViewModel FromSnapshot(AgentRunSnapshot snap, Action<Action> marshal)
    {
        var vm = new AgentRunViewModel(marshal)
        {
            HeaderTitle      = snap.HeaderTitle,
            StatusText       = snap.StatusText,
            IsFinished       = snap.IsFinished,
            TerminationLabel = snap.TerminationLabel,
            TerminationKind  = snap.TerminationKind,
            StepsCompleted   = snap.StepsCompleted,
            FinalDurationMs  = snap.FinalDurationMs,
        };
        // _startedAt is a private field (no public setter — it's
        // captured once per run, never mutated at runtime), so we
        // assign it directly here. The restored view model only
        // uses it for diagnostics / display, since ElapsedLabel is
        // frozen to FinalDurationMs.
        vm._startedAt = snap.StartedAt;
        // A restored run is by definition over — the tick timer
        // created in the constructor starts running, stop it
        // immediately so ElapsedLabel stays frozen.
        vm._tickTimer?.Stop();

        // Runs are saved while they work, so one saved unfinished was cut short
        // and must not reopen looking as if it were still going.
        var interrupted = !snap.IsFinished;
        if (interrupted)
        {
            vm.IsFinished = true;
            vm.TerminationLabel = "Interrupted: Vantage closed before this run finished";
            vm.TerminationKind = "fail";
        }

        foreach (var ps in snap.Phases)
        {
            vm.Phases.Add(new PhaseRecord
            {
                Index     = ps.Index,
                Kind      = ps.Kind,
                Counter   = ps.Counter,
                Status    = interrupted && ps.Status == PhaseStatus.Running ? PhaseStatus.Failed : ps.Status,
                Title     = ps.Title,
                Subtitle  = ps.Subtitle,
                StartedAt = ps.StartedAt,
                FinishedAt = ps.FinishedAt,
                HasNext    = vm.Phases.Count < snap.Phases.Count - 1,
            });
        }
        foreach (var cs in snap.Counters)
        {
            vm.Counters.Add(new CounterRow
            {
                Kind  = cs.Kind,
                Count = cs.Count,
            });
        }
        return vm;
    }
}

public sealed class PhaseRecord : INotifyPropertyChanged
{
    public int Index { get; init; }
    public PhaseKind Kind { get; init; }

    /// <summary>Counter segment — null = don't show in counter strip.</summary>
    public PhaseKind? Counter { get; init; }

    private PhaseStatus _status = PhaseStatus.Running;
    public PhaseStatus Status
    {
        get => _status;
        set { if (Set(ref _status, value)) { OnPropertyChanged(nameof(NodeGlyph)); OnPropertyChanged(nameof(NodeBrush)); OnPropertyChanged(nameof(NodeBackground)); } }
    }

    /// <summary>Short title — "Click · Start button" / "Press · Enter".</summary>
    public string Title { get; init; } = "";

    /// <summary>Subtitle — coordinate / extra detail; can be null.</summary>
    public string? Subtitle { get; init; }

    /// <summary>Live duration — updates while running so the user sees the step working.</summary>
    private DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    public DateTimeOffset StartedAt
    {
        get => _startedAt;
        set { _startedAt = value; OnPropertyChanged(); OnPropertyChanged(nameof(DurationLabel)); }
    }

    private DateTimeOffset? _finishedAt;
    public DateTimeOffset? FinishedAt
    {
        get => _finishedAt;
        set
        {
            if (_finishedAt == value) return;
            _finishedAt = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DurationLabel));
        }
    }

    public string DurationLabel
    {
        get
        {
            var end = FinishedAt ?? DateTimeOffset.UtcNow;
            var t = (long)(end - _startedAt).TotalMilliseconds;
            // A step this quick has no time worth reading.
            if (t < 50) return "";
            return t < 60_000 ? $"{t / 1000.0:F1}s" : $"{t / 60_000}m {t % 60_000 / 1000}s";
        }
    }

    // ---- What the step's row shows ----

    // A target's name says where the click went; its coordinates only repeat it.
    private static readonly Regex NamedTarget = new(@"^""(.+)"" · at \(\d+,\s*\d+\)$", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex Gaps = new(@"\s+", RegexOptions.Compiled);

    public string Detail
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Subtitle)) return string.Empty;
            var detail = Gaps.Replace(NamedTarget.Replace(Subtitle.Trim(), "$1"), " ");
            // "PowerShell" in bold, then "PowerShell: Get-Date", reads as a stutter.
            return Title.Length > 0 && detail.StartsWith(Title + ":", StringComparison.OrdinalIgnoreCase)
                ? detail[(Title.Length + 1)..].TrimStart()
                : detail;
        }
    }

    /// <summary>The whole text, for a row that shows only its first three lines.</summary>
    public string? DetailTip => Detail.Length > 160 ? Subtitle : null;

    public string NodeGlyph => Status == PhaseStatus.Failed ? "\uE711" : Kind switch
    {
        PhaseKind.Click or PhaseKind.RightClick or PhaseKind.DoubleClick or PhaseKind.MoveMouse => "\uE8B0",
        PhaseKind.Type          => "\uE8AC",
        PhaseKind.Key           => "\uE765",
        PhaseKind.Scroll        => "\uE8CB",
        PhaseKind.Wait          => "\uE916",
        PhaseKind.Screenshot    => "\uE7F4",
        PhaseKind.LaunchApp     => "\uE8A7",
        PhaseKind.FocusApp      => "\uE737",
        PhaseKind.CloseApp or PhaseKind.KillProcess => "\uECE4",
        PhaseKind.Fail          => "\uE711",
        PhaseKind.RunPowerShell => "\uE756",
        PhaseKind.ListProcesses => "\uE8FD",
        PhaseKind.Done          => "\uE73E",
        _ => Title == "Read" ? "\uE8A5" : "\uE712",
    };

    public Brush NodeBrush => Status switch
    {
        PhaseStatus.Failed  => RunBrush.Danger,
        PhaseStatus.Running => RunBrush.Accent,
        _                   => RunBrush.Secondary,
    };

    public Brush NodeBackground => Status switch
    {
        PhaseStatus.Failed  => RunBrush.DangerSoft,
        PhaseStatus.Running => RunBrush.AccentSoft,
        _                   => RunBrush.Subtle,
    };

    private bool _hasNext;
    /// <summary>Another step follows, so a line joins this one to it.</summary>
    public bool HasNext
    {
        get => _hasNext;
        set { if (Set(ref _hasNext, value)) OnPropertyChanged(nameof(ConnectorVisibility)); }
    }

    public Visibility ConnectorVisibility => _hasNext ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;
    private bool Set<T>(ref T f, T v, [CallerMemberName] string? n = null) { if (Equals(f, v)) return false; f = v; OnPropertyChanged(n); return true; }
    private void OnPropertyChanged([CallerMemberName] string? n = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

public sealed class CounterRow
{
    /// <summary>The kind this counter aggregates. Needed for snapshot round-trip.</summary>
    public PhaseKind Kind { get; init; }

    public int Count { get; init; }

    /// <summary>"2 clicks" / "1 key press".</summary>
    public string Phrase => Kind switch
    {
        PhaseKind.Click or PhaseKind.RightClick or PhaseKind.DoubleClick => Counted("click"),
        PhaseKind.Type          => Counted("text entry", "text entries"),
        PhaseKind.Key           => Counted("key press", "key presses"),
        PhaseKind.Scroll        => Counted("scroll"),
        PhaseKind.Wait          => Counted("wait"),
        PhaseKind.MoveMouse     => Counted("mouse move"),
        PhaseKind.LaunchApp     => Counted("app opened", "apps opened"),
        PhaseKind.FocusApp      => Counted("window switch", "window switches"),
        PhaseKind.CloseApp      => Counted("window closed", "windows closed"),
        PhaseKind.RunPowerShell => Counted("command"),
        PhaseKind.ListProcesses => Counted("process check"),
        PhaseKind.KillProcess   => Counted("process ended", "processes ended"),
        _                       => Counted("other action"),
    };

    private string Counted(string one, string? many = null) => Count == 1 ? $"1 {one}" : $"{Count} {many ?? one + "s"}";
}

/// <summary>
/// The window's own brushes, by role. The same instances the page uses, so a
/// change of theme or accent reaches rows that are already on screen.
/// </summary>
internal static class RunBrush
{
    public static Brush Accent      => Get("AccentBrush", 0x1B, 0x62, 0xEA);
    public static Brush AccentSoft  => Get("AccentSoftBrush", 0xE9, 0xF1, 0xFF);
    public static Brush Secondary   => Get("SecondaryTextBrush", 0x4F, 0x57, 0x64);
    public static Brush Subtle      => Get("SubtleSurfaceBrush", 0xF2, 0xF4, 0xF8);
    public static Brush Success     => Get("SuccessBrush", 0x1E, 0x8A, 0x4C);
    public static Brush SuccessSoft => Get("SuccessSoftBrush", 0xDD, 0xF4, 0xE6);
    public static Brush Warning     => Get("WarningBrush", 0x8F, 0x56, 0x00);
    public static Brush WarningSoft => Get("WarningSoftBrush", 0xFF, 0xF3, 0xD9);
    public static Brush Danger      => Get("DangerBrush", 0xC6, 0x2F, 0x36);
    public static Brush DangerSoft  => Get("DangerSoftBrush", 0xFD, 0xEB, 0xEC);

    private static Brush Get(string key, byte r, byte g, byte b) =>
        BrushResolver.GetOrDefault(key, Color.FromArgb(0xFF, r, g, b));
}

public enum PhaseKind
{
    Other,
    Click,
    RightClick,
    DoubleClick,
    Type,
    Key,
    Scroll,
    Wait,
    Screenshot,
    MoveMouse,
    LaunchApp,
    FocusApp,
    CloseApp,
    RunPowerShell,
    ListProcesses,
    KillProcess,
    Done,
    Fail,
}

public enum PhaseStatus
{
    Pending,
    Running,
    Done,
    Failed,
}
