// SPDX-License-Identifier: MIT
// Vantage — MainWindow.Sidebar.cs
//
// Sidebar (pane) state, expand/collapse, page routing, Escape handler,
// composer-focus styling, and the clear-history dialog. Smooth animations
// for page transitions and sidebar collapse/expand.

using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Vantage.Services;
using Vantage.Services.Agent;

namespace Vantage;

public sealed partial class MainWindow
{
    private const double SidebarExpandedWidth = 264.0;
    private const double SidebarCollapsedWidth = 64.0;
    private const double PaneToggleExpandedMargin = SidebarExpandedWidth - 44.0;
    private const double PaneToggleCollapsedMargin = 16.0;

    private bool _sidebarExpanded = true;
    private readonly System.Diagnostics.Stopwatch _sidebarAnimStopwatch = new();
    private double _currentWidth = SidebarExpandedWidth;
    private double _startWidth = SidebarExpandedWidth;
    private double _targetWidth = SidebarExpandedWidth;
    private bool _sidebarRenderingActive;
    private const double SidebarDurationMs = 260.0;
    private double _animDurationMs = SidebarDurationMs;

    private string _currentPage = "chat";
    private readonly System.Diagnostics.Stopwatch _pageAnimStopwatch = new();
    private FrameworkElement? _incomingPage;
    private FrameworkElement? _outgoingPage;
    private bool _pageRenderingActive;
    private const double PageDurationMs = 200.0;

    private void PaneToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _sidebarExpanded = !_sidebarExpanded;
        UpdateSidebarVisibility();
        SaveSidebarPreference();
    }

    private void SidebarToggleAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _sidebarExpanded = !_sidebarExpanded;
        UpdateSidebarVisibility();
        SaveSidebarPreference();
    }

    private void EscapeAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;

        if (_responseCts is { IsCancellationRequested: false })
        {
            StopResponse();
            return;
        }

        if (SearchPanel.Visibility == Visibility.Visible)
        {
            CloseConversationSearch();
            InputBox.Focus(FocusState.Programmatic);
            return;
        }

        if (Workspace.Visibility != Visibility.Visible)
        {
            ShowPage("chat");
            InputBox.Focus(FocusState.Programmatic);
        }
    }

    private FrameworkElement GetPageElement(string pageName) => pageName switch
    {
        "settings"  => SettingsGrid,
        "providers" => ProvidersGrid,
        _           => Workspace
    };

    private void ShowPage(string pageName, bool animate = true)
    {
        ConversationList.SelectedItem = pageName == "chat" ? _activeConversation : null;

        if (RootGrid.Resources["SelectedBrush"] is Brush selected)
        {
            var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            SettingsButton.Background = pageName == "settings" ? selected : clear;
            SettingsButtonCollapsed.Background = pageName == "settings" ? selected : clear;
            ProvidersButton.Background = pageName == "providers" ? selected : clear;
            ProvidersButtonCollapsed.Background = pageName == "providers" ? selected : clear;
        }

        if (pageName == "settings") BuildPalettePicker();
        ChatHeader.Visibility = pageName == "chat" ? Visibility.Visible : Visibility.Collapsed;

        var targetElement = GetPageElement(pageName);
        var currentElement = GetPageElement(_currentPage);

        if (pageName == _currentPage && targetElement.Visibility == Visibility.Visible && _incomingPage is null)
        {
            return;
        }

        if (!animate || !AreSystemAnimationsEnabled() || targetElement == currentElement)
        {
            StopPageAnimation();
            Workspace.Visibility = pageName == "chat" ? Visibility.Visible : Visibility.Collapsed;
            SettingsGrid.Visibility = pageName == "settings" ? Visibility.Visible : Visibility.Collapsed;
            ProvidersGrid.Visibility = pageName == "providers" ? Visibility.Visible : Visibility.Collapsed;
            Workspace.Opacity = 1.0;
            SettingsGrid.Opacity = 1.0;
            ProvidersGrid.Opacity = 1.0;
            Workspace.Translation = System.Numerics.Vector3.Zero;
            SettingsGrid.Translation = System.Numerics.Vector3.Zero;
            ProvidersGrid.Translation = System.Numerics.Vector3.Zero;
            _currentPage = pageName;
            return;
        }

        StartPageTransition(targetElement, currentElement, pageName);
    }

    private void StartPageTransition(FrameworkElement incoming, FrameworkElement outgoing, string newPageName)
    {
        StopPageAnimation();

        _incomingPage = incoming;
        _outgoingPage = outgoing;
        _currentPage = newPageName;

        incoming.Visibility = Visibility.Visible;
        incoming.Opacity = 0.0;
        incoming.Translation = new System.Numerics.Vector3(0, 16f, 0);

        outgoing.Visibility = Visibility.Visible;
        outgoing.Opacity = 1.0;

        _pageAnimStopwatch.Restart();

        if (!_pageRenderingActive)
        {
            CompositionTarget.Rendering += OnPageRendering;
            _pageRenderingActive = true;
        }
    }

    private void OnPageRendering(object? sender, object e)
    {
        double elapsed = _pageAnimStopwatch.Elapsed.TotalMilliseconds;
        double progress = Math.Clamp(elapsed / PageDurationMs, 0.0, 1.0);
        double ease = 1.0 - Math.Pow(1.0 - progress, 3.0);

        if (_incomingPage is not null)
        {
            _incomingPage.Opacity = ease;
            float offsetY = (float)(16.0 * (1.0 - ease));
            _incomingPage.Translation = new System.Numerics.Vector3(0, offsetY, 0);
        }

        if (_outgoingPage is not null)
        {
            _outgoingPage.Opacity = Math.Clamp(1.0 - (progress * 1.5), 0.0, 1.0);
        }

        if (progress >= 1.0)
        {
            StopPageAnimation();
            if (_outgoingPage is not null)
            {
                _outgoingPage.Visibility = Visibility.Collapsed;
                _outgoingPage.Opacity = 1.0;
                _outgoingPage.Translation = System.Numerics.Vector3.Zero;
                _outgoingPage = null;
            }
            if (_incomingPage is not null)
            {
                _incomingPage.Opacity = 1.0;
                _incomingPage.Translation = System.Numerics.Vector3.Zero;
                _incomingPage = null;
            }
        }
    }

    internal void StopPageAnimation()
    {
        if (_pageRenderingActive)
        {
            CompositionTarget.Rendering -= OnPageRendering;
            _pageRenderingActive = false;
        }
        _pageAnimStopwatch.Stop();
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => ShowPage("settings");

    private void ProvidersButton_Click(object sender, RoutedEventArgs e) => ShowPage("providers");

    private void UpdateSidebarVisibility(bool animate = true)
    {
        if (SidebarColumn is null) return;

        if (!animate || !AreSystemAnimationsEnabled())
        {
            ApplySidebarImmediate(_sidebarExpanded);
            return;
        }

        StartSidebarAnimation(_sidebarExpanded);
    }

    private void StartSidebarAnimation(bool expanding)
    {
        _targetWidth = expanding ? SidebarExpandedWidth : SidebarCollapsedWidth;
        _startWidth = _currentWidth;

        double distance = Math.Abs(_startWidth - _targetWidth);
        // If already at target width, snap directly to avoid redundant work
        if (distance < 0.5)
        {
            ApplySidebarImmediate(expanding);
            return;
        }

        // Dynamically scale duration if reversing mid-animation so speed remains natural
        _animDurationMs = Math.Clamp(SidebarDurationMs * (distance / (SidebarExpandedWidth - SidebarCollapsedWidth)), 120.0, SidebarDurationMs);

        ToolTipService.SetToolTip(PaneToggleButton, expanding ? "Collapse sidebar" : "Expand sidebar");

        ConversationPane.IsHitTestVisible = expanding;
        CollapsedSidebarCommands.IsHitTestVisible = !expanding;

        _sidebarAnimStopwatch.Restart();

        if (!_sidebarRenderingActive)
        {
            CompositionTarget.Rendering += OnSidebarRendering;
            _sidebarRenderingActive = true;
        }
    }

    private void OnSidebarRendering(object? sender, object e)
    {
        double elapsed = _sidebarAnimStopwatch.Elapsed.TotalMilliseconds;
        double progress = Math.Clamp(elapsed / _animDurationMs, 0.0, 1.0);
        double ease = EaseInOutSine(progress);

        double width = _startWidth + (_targetWidth - _startWidth) * ease;
        ApplySidebarFrame(width);

        if (progress >= 1.0)
        {
            StopSidebarAnimation();
            ApplySidebarImmediate(_sidebarExpanded);
        }
    }

    private void ApplySidebarFrame(double width)
    {
        if (SidebarColumn is null) return;

        width = Math.Clamp(width, SidebarCollapsedWidth, SidebarExpandedWidth);
        _currentWidth = width;

        SidebarColumn.Width = new GridLength(width);
        TitlebarNavBackdrop.Width = width;

        double margin = Math.Clamp(width - 44.0, PaneToggleCollapsedMargin, PaneToggleExpandedMargin);
        PaneToggleButton.Margin = new Thickness(margin, 0, 0, 0);
        UpdateTitleBarRegions();

        double u = Math.Clamp((width - SidebarCollapsedWidth) / (SidebarExpandedWidth - SidebarCollapsedWidth), 0.0, 1.0);

        // Clip the sidebar content cleanly so ConversationPane never bleeds into the workspace
        if (SidebarHost is not null)
        {
            double hostHeight = SidebarHost.ActualHeight > 0 ? SidebarHost.ActualHeight : 4000.0;
            SidebarHost.Clip = new RectangleGeometry
            {
                Rect = new Windows.Foundation.Rect(0, 0, width, hostHeight)
            };
        }

        // BrandText: fades in as the button glides across to the right
        if (u <= 0.20)
        {
            BrandText.Opacity = 0.0;
            BrandText.Visibility = Visibility.Collapsed;
        }
        else
        {
            BrandText.Visibility = Visibility.Visible;
            BrandText.Opacity = Math.Clamp((u - 0.20) / 0.60, 0.0, 1.0);
        }

        // ConversationPane: fades in smoothly as the panel widens
        if (u <= 0.05)
        {
            ConversationPane.Opacity = 0.0;
            ConversationPane.Visibility = Visibility.Collapsed;
        }
        else
        {
            ConversationPane.Visibility = Visibility.Visible;
            ConversationPane.Opacity = Math.Clamp((u - 0.05) / 0.75, 0.0, 1.0);
        }

        // CollapsedSidebarCommands: fades out as the panel widens
        if (u >= 0.50)
        {
            CollapsedSidebarCommands.Opacity = 0.0;
            CollapsedSidebarCommands.Visibility = Visibility.Collapsed;
        }
        else
        {
            CollapsedSidebarCommands.Visibility = Visibility.Visible;
            CollapsedSidebarCommands.Opacity = Math.Clamp((0.50 - u) / 0.45, 0.0, 1.0);
        }
    }

    private void ApplySidebarImmediate(bool expanded)
    {
        StopSidebarAnimation();

        _sidebarExpanded = expanded;
        double targetWidth = expanded ? SidebarExpandedWidth : SidebarCollapsedWidth;
        _currentWidth = targetWidth;

        if (SidebarColumn is null) return;

        SidebarColumn.Width = new GridLength(targetWidth);
        TitlebarNavBackdrop.Width = targetWidth;
        PaneToggleButton.Margin = new Thickness(expanded ? PaneToggleExpandedMargin : PaneToggleCollapsedMargin, 0, 0, 0);

        ToolTipService.SetToolTip(PaneToggleButton, expanded ? "Collapse sidebar" : "Expand sidebar");

        BrandText.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        BrandText.Opacity = expanded ? 1.0 : 0.0;

        ConversationPane.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ConversationPane.Opacity = expanded ? 1.0 : 0.0;
        ConversationPane.IsHitTestVisible = expanded;

        CollapsedSidebarCommands.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        CollapsedSidebarCommands.Opacity = expanded ? 0.0 : 1.0;
        CollapsedSidebarCommands.IsHitTestVisible = !expanded;

        if (SidebarHost is not null)
        {
            SidebarHost.Clip = null;
        }
        UpdateTitleBarRegions();
    }

    /// <summary>
    /// The extended title bar swallows pointer input for window dragging, so
    /// the sidebar toggle has to be declared as a click-through region.
    /// </summary>
    private void UpdateTitleBarRegions()
    {
        try
        {
            if (PaneToggleButton.XamlRoot is not { } root || PaneToggleButton.ActualWidth <= 0) return;
            var scale = root.RasterizationScale;
            var origin = PaneToggleButton.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
            var rect = new Windows.Graphics.RectInt32
            {
                X = (int)Math.Round(origin.X * scale),
                Y = (int)Math.Round(origin.Y * scale),
                Width = (int)Math.Round(PaneToggleButton.ActualWidth * scale),
                Height = (int)Math.Round(PaneToggleButton.ActualHeight * scale),
            };
            Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
                .SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough, new[] { rect });
        }
        catch
        {
            // Older runtimes keep the default title-bar behaviour.
        }
    }

    private void PaneToggleButton_LayoutChanged(object sender, object e) => UpdateTitleBarRegions();

    internal void StopSidebarAnimation()
    {
        if (_sidebarRenderingActive)
        {
            CompositionTarget.Rendering -= OnSidebarRendering;
            _sidebarRenderingActive = false;
        }
        _sidebarAnimStopwatch.Stop();
    }

    private static double EaseInOutSine(double t)
    {
        return -(Math.Cos(Math.PI * t) - 1.0) / 2.0;
    }

    private static bool AreSystemAnimationsEnabled()
    {
        try
        {
            return new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        }
        catch
        {
            return true;
        }
    }

    private void SaveSidebarPreference()
    {
        LocalPreferences.SetBool("SidebarExpanded", _sidebarExpanded);
    }

    private void UpdateComposerFocus()
    {
        var focusedBorder = (Brush)RootGrid.Resources["FocusEdgeBrush"];
        var composerBorder = (Brush)RootGrid.Resources["ComposerBorderBrush"];
        InputBox.GotFocus  += (_, _) => ComposerCard.BorderBrush = focusedBorder;
        InputBox.LostFocus += (_, _) => ComposerCard.BorderBrush = composerBorder;
        UpdateSendLook();
    }

    /// <summary>Send stands out only once there is something to send.</summary>
    private void InputBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateSendLook();

    private void UpdateSendLook() => SendButton.Opacity = string.IsNullOrWhiteSpace(InputBox.Text) ? 0.4 : 1.0;

    private bool? _workspaceEmpty;
    // A little more room below than above, so the group looks centred.
    private const double StarterShare = 1.2;

    /// <summary>
    /// With no messages the composer sits in the middle, under the greeting.
    /// Once a chat is open it moves to the bottom and the messages take the room.
    /// </summary>
    private void SetEmptyWorkspace(bool empty)
    {
        if (_workspaceEmpty == empty) return;
        // Glide only for this change: left on, the transition would also run
        // for every line the user types.
        var glide = _workspaceEmpty is not null && Workspace.Visibility == Visibility.Visible;
        _workspaceEmpty = empty;

        if (glide)
        {
            ComposerHost.Transitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection
            {
                new Microsoft.UI.Xaml.Media.Animation.RepositionThemeTransition(),
            };
            var settled = DispatcherQueue.CreateTimer();
            settled.Interval = TimeSpan.FromMilliseconds(600);
            settled.IsRepeating = false;
            settled.Tick += (_, _) => ComposerHost.Transitions = null;
            settled.Start();
        }

        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        StarterPanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        MessagesList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        StarterRow.Height = empty ? new GridLength(StarterShare, GridUnitType.Star) : new GridLength(0);
    }

    private void Workspace_SizeChanged(object sender, SizeChangedEventArgs e) => FitStarters();

    /// <summary>Two columns of starters, or one when narrow, and only as many as fit.</summary>
    private void FitStarters()
    {
        const double rowHeight = 74;
        var columns = Workspace.ActualWidth >= 560 ? 2 : 1;
        var room = (Workspace.ActualHeight - ComposerHost.ActualHeight) * StarterShare / (1 + StarterShare);
        var rows = Math.Max(0, (int)(room / rowHeight));

        StarterPanel.ColumnDefinitions[1].Width = columns == 2 ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        StarterPanel.ColumnSpacing = columns == 2 ? 10 : 0;
        for (var i = 0; i < StarterPanel.Children.Count; i++)
        {
            var starter = (FrameworkElement)StarterPanel.Children[i];
            Grid.SetRow(starter, i / columns);
            Grid.SetColumn(starter, i % columns);
            starter.Visibility = i / columns < rows ? Visibility.Visible : Visibility.Collapsed;
        }
        Greeting.FontSize = columns == 2 ? 36 : 28;
        // In the smallest windows the heading alone has to do.
        GreetingDetail.Visibility = room / StarterShare >= 145 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The theme choices drop below their label when both no longer fit on one line.</summary>
    private void ThemeRow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 480;
        Grid.SetRow(ThemeChoices, narrow ? 1 : 0);
        Grid.SetColumn(ThemeChoices, narrow ? 1 : 2);
        Grid.SetColumnSpan(ThemeChoices, narrow ? 2 : 1);
        ThemeChoices.Margin = new Thickness(0, narrow ? 12 : 0, 0, 0);
    }

    private async void ClearHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "Clear all chat history?",
            Content = "Every conversation will be deleted. This can't be undone.",
            PrimaryButtonText = "Delete all",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot,
        };

        DialogStyle.Apply(dialog, RootGrid, destructive: true);
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            StopResponse();
            PersistentTaskContext.DeleteAll();
            Conversations.Clear();
            FilteredConversations.Clear();
            _activeConversation = null;
            MessagesList.ItemsSource = null;
            SetEmptyWorkspace(true);
            ConversationTitleBlock.Text = string.Empty;

            await PersistAsync();
            ShowPage("chat");
            InputBox.Focus(FocusState.Programmatic);
        }
    }
}
