// SPDX-License-Identifier: MIT
// Vantage — MessageTemplateSelector.cs

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Vantage.Models;

namespace Vantage;

/// <summary>What the user wrote and what Vantage did are laid out differently.</summary>
public sealed partial class MessageTemplateSelector : DataTemplateSelector
{
    public DataTemplate? User { get; set; }
    public DataTemplate? Assistant { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) =>
        item is ChatMessage { Role: { } role } && role.Equals("user", StringComparison.OrdinalIgnoreCase) ? User : Assistant;

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}
