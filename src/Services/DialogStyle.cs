// SPDX-License-Identifier: MIT
// Vantage — Services/DialogStyle.cs
//
// ContentDialogs live in the window's popup layer, outside RootGrid, so they
// miss both the requested theme and the palette brushes ThemeManager keeps in
// RootGrid.Resources. This makes a dialog look like the rest of the app:
// same light/dark theme, same surface colour, and the very same brush
// instances for text boxes / combo boxes (so a focused field doesn't turn
// system-grey and a palette change still reaches an open dialog).

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Vantage.Services;

public static class DialogStyle
{
    private static readonly string[] SharedPrefixes = { "TextControl", "ComboBox", "ToggleSwitch", "Button", "AccentButton", "CheckBox", "ContentDialog" };

    /// <param name="destructive">The primary button deletes something, so it reads as a warning.</param>
    public static void Apply(ContentDialog dialog, FrameworkElement appRoot, bool destructive = false)
    {
        dialog.RequestedTheme = appRoot.ActualTheme;
        if (appRoot.Resources.TryGetValue("SurfaceElevatedBrush", out var surface) && surface is Brush brush)
        {
            dialog.Background = brush;
        }
        if (destructive && appRoot.Resources.TryGetValue("DangerButtonStyle", out var danger) && danger is Style style)
        {
            dialog.PrimaryButtonStyle = style;
        }
        ShareBrushes(dialog, appRoot);
    }

    /// <summary>Gives something outside the page, such as a flyout, the page's own control colours.</summary>
    public static void ShareBrushes(FrameworkElement target, FrameworkElement appRoot)
    {
        // Cosmetic only: a failure here must never stop the dialog from opening.
        try
        {
            foreach (var entry in appRoot.Resources)
            {
                if (entry.Key is string key
                    && entry.Value is Brush
                    && SharedPrefixes.Any(p => key.StartsWith(p, StringComparison.Ordinal)))
                {
                    target.Resources[key] = entry.Value;
                }
            }
        }
        catch
        {
        }
    }
}
