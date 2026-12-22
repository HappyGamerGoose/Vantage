using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace Vantage.Models;

public sealed class ChatMessage : INotifyPropertyChanged
{
    private string _text = string.Empty;
    private string? _imagePath;
    private bool _isError;
    private Brush? _overrideBubbleBrush;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Role { get; set; } = "assistant";

    public string Text
    {
        get => _text;
        set
        {
            if (SetField(ref _text, value))
            {
                OnPropertyChanged(nameof(TextVisibility));
                OnPropertyChanged(nameof(ContentVisibility));
                OnPropertyChanged(nameof(PreviewText));
                OnPropertyChanged(nameof(IsError));
                OnPropertyChanged(nameof(BubbleBrush));
                OnPropertyChanged(nameof(BubbleBorderBrush));
                OnPropertyChanged(nameof(BubblePadding));
                OnPropertyChanged(nameof(BubbleBorderThickness));
                OnPropertyChanged(nameof(AuthorBrush));
                OnPropertyChanged(nameof(AuthorDisplay));
                OnPropertyChanged(nameof(CleanText));
                OnPropertyChanged(nameof(SearchableText));
                OnPropertyChanged(nameof(CopyableText));
                OnPropertyChanged(nameof(CopyButtonVisibility));
            }
        }
    }

    public string? ImagePath
    {
        get => _imagePath;
        set
        {
            if (SetField(ref _imagePath, value))
            {
                OnPropertyChanged(nameof(ImageSource));
                OnPropertyChanged(nameof(ImageVisibility));
                OnPropertyChanged(nameof(ContentVisibility));
            }
        }
    }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>
    /// True when the message holds an error notice (e.g. "[Agent error] …").
    /// The chat template picks a danger-tinted bubble so the user spots
    /// the failure without parsing text.
    /// </summary>
    [JsonIgnore]
    public bool IsError
    {
        get
        {
            if (_isError) return true;
            // An error added after a run starts with the blank line that parts it from the run.
            var text = _text.AsSpan().TrimStart();
            return text.StartsWith("[Agent error", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("[Agent aborted", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("[Provider error", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("[Configuration", StringComparison.OrdinalIgnoreCase);
        }
        set => SetField(ref _isError, value);
    }

    /// <summary>Override the auto-detected bubble background (used by error styling).</summary>
    public Brush? OverrideBubbleBrush
    {
        get => _overrideBubbleBrush;
        set { if (SetField(ref _overrideBubbleBrush, value)) OnPropertyChanged(nameof(BubbleBrush)); }
    }

    [JsonIgnore]
    public string AuthorDisplay => IsError ? "Vantage" :
        (Role.Equals("user", StringComparison.OrdinalIgnoreCase) ? "You" : "Vantage");

    [JsonIgnore]
    public string Author => AuthorDisplay;

    [JsonIgnore]
    public string TimeLabel => CreatedAt.ToLocalTime().ToString("h:mm tt");

    private bool IsUser => Role.Equals("user", StringComparison.OrdinalIgnoreCase);

    // User bubbles keep a tail-side corner; the assistant writes directly on
    // the page with no bubble, except for errors.
    [JsonIgnore]
    public CornerRadius BubbleCornerRadius => IsUser ? new CornerRadius(16, 16, 4, 16) : new CornerRadius(12);

    [JsonIgnore]
    public Thickness BubblePadding => IsUser || IsError ? new Thickness(15, 10, 15, 11) : new Thickness(0);

    [JsonIgnore]
    public Thickness BubbleBorderThickness => new(IsUser || IsError ? 1 : 0);

    [JsonIgnore]
    public double BubbleMaxWidth => IsUser ? 560 : double.PositiveInfinity;

    [JsonIgnore]
    public Visibility ImageVisibility => string.IsNullOrWhiteSpace(ImagePath) ? Visibility.Collapsed : Visibility.Visible;

    [JsonIgnore]
    public Visibility TextVisibility => string.IsNullOrWhiteSpace(Text) ? Visibility.Collapsed : Visibility.Visible;

    [JsonIgnore]
    public Visibility ContentVisibility =>
        (string.IsNullOrWhiteSpace(Text) || RunSaysIt) && string.IsNullOrWhiteSpace(ImagePath)
            ? Visibility.Collapsed
            : Visibility.Visible;

    /// <summary>The run card below already gives this text as the reason it ended.</summary>
    private bool RunSaysIt =>
        _agentRun is { IsFinished: true, TerminationLabel: { } reason }
        && reason.Contains(CleanText.Trim(), StringComparison.Ordinal);

    [JsonIgnore]
    public ImageSource? ImageSource
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ImagePath))
            {
                return null;
            }

            try
            {
                var uri = Uri.TryCreate(ImagePath, UriKind.Absolute, out var parsed)
                    ? parsed
                    : new Uri(Path.GetFullPath(ImagePath));

                return new BitmapImage(uri);
            }
            catch
            {
                return null;
            }
        }
    }

    [JsonIgnore]
    public string PreviewText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Text))
            {
                var t = Text;
                if (t.StartsWith("[Agent error", StringComparison.OrdinalIgnoreCase))
                    return "⚠ " + (t.Length <= 92 ? t : t.Substring(0, 89) + "...");
                return t.Length <= 92 ? t : $"{t[..89]}...";
            }

            var agentSummary = BuildAgentRunText();
            if (!string.IsNullOrWhiteSpace(agentSummary))
            {
                return agentSummary.Length <= 92 ? agentSummary : $"{agentSummary[..89]}...";
            }

            return string.IsNullOrWhiteSpace(ImagePath) ? "Empty message" : "Image";
        }
    }

    [JsonIgnore]
    public string SearchableText => !string.IsNullOrWhiteSpace(Text) ? Text : BuildAgentRunText();

    [JsonIgnore]
    public string CopyableText => !string.IsNullOrWhiteSpace(CleanText) ? CleanText : BuildAgentRunText();

    /// <summary>Strip leading error markers for a cleaner rendered body.</summary>
    [JsonIgnore]
    public string CleanText
    {
        get
        {
            if (string.IsNullOrEmpty(_text)) return string.Empty;
            var t = _text.TrimStart();
            // "[Agent error] some message" → "some message"
            var bracket = t.IndexOf("] ", StringComparison.Ordinal);
            if (t.StartsWith("[", StringComparison.Ordinal) && bracket > 0 && bracket < 24)
                t = t.Substring(bracket + 2);
            return t;
        }
    }

    /// <summary>User → neutral surface, assistant → light accent, error → soft danger.
    /// All brushes are theme-aware: lookups go through BrushResolver which reads
    /// from RootGrid.Resources; ThemeManager.Apply mutates the underlying
    /// SolidColorBrush.Color in place when the user switches palette / mode.</summary>
    [JsonIgnore]
    public Brush BubbleBrush
    {
        get
        {
            if (_overrideBubbleBrush is { } b) return b;
            var key = IsError ? "BubbleErrorBrush"
                    : IsUser
                        ? "BubbleUserBrush"
                        : "BubbleAssistantBrush";
            return Vantage.Services.BrushResolver.GetOrDefault(key,
                IsError ? Color.FromArgb(0xFF, 0xFB, 0xEE, 0xE8)
                : IsUser
                    ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(0xFF, 0xEC, 0xF3, 0xFB));
        }
    }

    [JsonIgnore]
    public Brush BubbleBorderBrush
    {
        get
        {
            var key = IsError ? "BubbleBorderErrorBrush"
                    : IsUser
                        ? "BubbleBorderUserBrush"
                        : "BubbleBorderAssistantBrush";
            return Vantage.Services.BrushResolver.GetOrDefault(key,
                IsError ? Color.FromArgb(0xFF, 0xE9, 0xB9, 0xA7)
                : IsUser
                    ? Color.FromArgb(0x14, 0x07, 0x14, 0x1A)
                    : Color.FromArgb(0x26, 0x00, 0x78, 0xD4));
        }
    }

    [JsonIgnore]
    public Brush AuthorBrush
    {
        get
        {
            var key = IsError ? "AuthorErrorBrush" : "AuthorTextBrush";
            return Vantage.Services.BrushResolver.GetOrDefault(key,
                IsError ? Color.FromArgb(0xFF, 0xA8, 0x32, 0x32)
                : Color.FromArgb(0xFF, 0x00, 0x78, 0xD4));
        }
    }

    public void AppendText(string text)
    {
        Text += text;
    }

    /// <summary>
    /// Set when this assistant message hosts the live agent-run
    /// visualization. AssistantMessageTemplate shows the run card when it is.
    /// </summary>
    [JsonIgnore]
    public bool IsAgentRun
    {
        get => _isAgentRun;
        set
        {
            if (!SetField(ref _isAgentRun, value)) return;
            OnPropertyChanged(nameof(AgentRunVisibility));
            OnPropertyChanged(nameof(SearchableText));
            OnPropertyChanged(nameof(CopyableText));
            OnPropertyChanged(nameof(PreviewText));
            OnPropertyChanged(nameof(CopyButtonVisibility));
        }
    }
    private bool _isAgentRun;

    /// <summary>The live AgentRun state, if this message is an agent run.</summary>
    [JsonIgnore]
    public AgentRunViewModel? AgentRun
    {
        get => _agentRun;
        set
        {
            if (!SetField(ref _agentRun, value)) return;
            OnPropertyChanged(nameof(ContentVisibility));
            OnPropertyChanged(nameof(AgentRunVisibility));
            OnPropertyChanged(nameof(SearchableText));
            OnPropertyChanged(nameof(CopyableText));
            OnPropertyChanged(nameof(PreviewText));
            OnPropertyChanged(nameof(CopyButtonVisibility));
        }
    }
    private AgentRunViewModel? _agentRun;

    /// <summary>
    /// Serializable snapshot of the agent-run state. On save, the
    /// history writer reads this and includes it in the JSON; on
    /// load, the loader calls <see cref="ReconstructAgentRun"/> to
    /// turn it back into a live <see cref="AgentRunViewModel"/>.
    /// The field is a computed property on the way OUT (the view
    /// model is the source of truth at runtime) and a plain
    /// serialized field on the way IN (the deserializer populates
    /// the backing field directly).
    /// </summary>
    public AgentRunSnapshot? AgentRunSnapshot
    {
        get
        {
            // The live VM is the source of truth — derive the
            // snapshot on demand so any pending UI-thread mutations
            // are picked up at save time.
            if (_agentRun is null) return _agentRunSnapshot;
            _agentRunSnapshot = _agentRun.CreateSnapshot();
            return _agentRunSnapshot;
        }
        set
        {
            if (SetField(ref _agentRunSnapshot, value))
            {
                // A loaded snapshot is a strong "this is an agent
                // run" signal — drive IsAgentRun so the DataTemplate
                // switches to the visualization branch.
                IsAgentRun = value is not null;
                OnPropertyChanged(nameof(AgentRunVisibility));
                OnPropertyChanged(nameof(SearchableText));
                OnPropertyChanged(nameof(CopyableText));
                OnPropertyChanged(nameof(PreviewText));
                OnPropertyChanged(nameof(CopyButtonVisibility));
            }
        }
    }
    private AgentRunSnapshot? _agentRunSnapshot;

    /// <summary>
    /// Called by the history loader right after deserialization.
    /// Rebuilds the live <see cref="AgentRunViewModel"/> from the
    /// snapshot so the chat surface can show the run card again.
    /// No-op if the snapshot is null (e.g. a regular text-only
    /// assistant message, or a pre-v1.5.51 history file that
    /// predates this feature).
    /// </summary>
    public void ReconstructAgentRun(Action<Action> marshal)
    {
        if (_agentRunSnapshot is null) return;
        if (_agentRun is not null) return; // already live
        AgentRun = AgentRunViewModel.FromSnapshot(_agentRunSnapshot, marshal);
    }

    [JsonIgnore]
    public Microsoft.UI.Xaml.Visibility AgentRunVisibility =>
        IsAgentRun && _agentRun != null ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    /// <summary>
    /// Drives the per-message copy button visibility. The button shows
    /// when the message has any visible content — either accumulated
    /// text (a finished reply, or a streaming agent response with at
    /// least one token), or an active agent-run visualization (the
    /// run card, where the model is still mid-run).
    /// Hidden only for the truly empty case (e.g. an assistant message
    /// that hasn't received any tokens yet, where the agent-run UI
    /// also isn't up).
    /// </summary>
    [JsonIgnore]
    public Microsoft.UI.Xaml.Visibility CopyButtonVisibility =>
        !string.IsNullOrWhiteSpace(CopyableText)
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

    private string BuildAgentRunText()
    {
        var snapshot = _agentRun?.CreateSnapshot() ?? _agentRunSnapshot;
        if (snapshot is null) return string.Empty;

        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(snapshot.HeaderTitle)) lines.Add(snapshot.HeaderTitle);
        if (!string.IsNullOrWhiteSpace(snapshot.StatusText)) lines.Add(snapshot.StatusText);
        foreach (var phase in snapshot.Phases)
        {
            if (!string.IsNullOrWhiteSpace(phase.Title)) lines.Add(phase.Title);
            if (!string.IsNullOrWhiteSpace(phase.Subtitle)) lines.Add(phase.Subtitle);
        }
        if (!string.IsNullOrWhiteSpace(snapshot.TerminationLabel)) lines.Add(snapshot.TerminationLabel);
        return string.Join(Environment.NewLine, lines.Distinct(StringComparer.CurrentCultureIgnoreCase));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
