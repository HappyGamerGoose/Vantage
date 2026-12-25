// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/OwnerText.cs
//
// Keeps the name and e-mail address of the PC's owner out of what is sent to the
// model. Every page of Settings shows both at its top, so reading the display
// resolution there sent them to the provider with the rest of the window's text.
// A screenshot shows what it shows; this is about text.

using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Vantage.Services.Agent;

internal sealed class OwnerText
{
    public const string AddressMask = "[the user's e-mail address, hidden]";
    public const string NameMask = "[the user's name, hidden]";
    private const int SettingsTop = 12;

    private static readonly Regex Address = new(@"[\w.+\-]+@[\w\-]+(?:\.[\w\-]+)+", RegexOptions.Compiled);
    private static readonly Regex FullName = new(@"^\p{Lu}[\p{L}\p{M}.'’\-]*(?: \p{L}[\p{L}\p{M}.'’\-]*){1,4}$", RegexOptions.Compiled);
    private static readonly Regex WindowName = new(@"(?<=""(?:target_title|window_title|title)""\s*:\s*"")(?:[^""\\]|\\.)*", RegexOptions.Compiled);

    // A task about mail, accounts or forms may need them, and then hiding them would break it.
    private static readonly Regex MayNeed = new(
        @"@|\b(?:e-?mails?|mail(?:s|ed|ing|box)?|gmail|outlook|accounts?|profiles?|address(?:es)?|contacts?|sign(?:ed|ing)?[ -]?(?:in|up|off)|log(?:ged|ging)?[ -]?(?:in|on)|regist\w+|" +
        @"(?:my|full|user|first|last|owner'?s?) ?names?|who am i|who i am|author|signatures?|letter|cv|r[eé]sum[eé]|forms?|apply|invit\w+|calendar|meeting|subscri\w+|checkout|buy|book(?:ing)?|tickets?)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _addresses = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _off;

    /// <param name="task">The task and what was said before it. Nothing is hidden when they may need it.</param>
    public OwnerText(string? task, IEnumerable<string> names, IEnumerable<string> addresses)
    {
        foreach (var name in names) AddName(name);
        foreach (var address in addresses.Where(address => Address.IsMatch(address))) _addresses.Add(address.Trim());
        _off = task is not null && (MayNeed.IsMatch(task) || _names.Any(name => task.Contains(name, StringComparison.OrdinalIgnoreCase)));
    }

    public static OwnerText ForThisPc(string? task)
    {
        var (names, addresses) = (new List<string>(), new List<string>());
        try
        {
            var length = 256;
            var name = new StringBuilder(length);
            if (GetUserNameEx(NameDisplay, name, ref length)) names.Add(name.ToString());
            using var accounts = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\IdentityCRL\UserExtendedProperties");
            addresses.AddRange(accounts?.GetSubKeyNames() ?? Array.Empty<string>());
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException or DllNotFoundException or EntryPointNotFoundException)
        {
            // The top of Settings still tells.
        }
        return new OwnerText(task, names, addresses);
    }

    /// <summary>Settings shows the owner's name with the address right under it, whatever Windows says elsewhere.</summary>
    public void LearnFromSettings(string? text)
    {
        var top = (text ?? string.Empty).Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).Take(SettingsTop).ToList();
        var at = top.FindIndex(line => Address.Match(line) is { Success: true } found && found.Length == line.Length);
        if (at < 0) return;
        _addresses.Add(top[at]);
        if (at > 0) AddName(top[at - 1]);
    }

    // One word alone may be part of a path, or an ordinary word.
    private void AddName(string name)
    {
        if (FullName.IsMatch(name.Trim())) _names.Add(name.Trim());
    }

    public string Hide(string text)
    {
        if (_off || text.Length == 0) return text;
        foreach (var address in _addresses) text = text.Replace(address, AddressMask, StringComparison.OrdinalIgnoreCase);
        // A folder can carry the name, and its path must stay a path.
        foreach (var name in _names) text = Regex.Replace(text, $@"(?<![\w\\/]){Regex.Escape(name)}(?![\w\\/])", _ => NameMask, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return text;
    }

    /// <summary>A window's title that the model copied with the marks in it, as the window has it. Only titles: nothing hidden is ever typed.</summary>
    public string RestoreTitles(string reply)
    {
        if (_off || !(reply.Contains(AddressMask, StringComparison.Ordinal) || reply.Contains(NameMask, StringComparison.Ordinal))) return reply;
        return WindowName.Replace(reply, title =>
        {
            var restored = title.Value;
            if (_addresses.Count == 1) restored = restored.Replace(AddressMask, _addresses.First(), StringComparison.Ordinal);
            if (_names.Count == 1) restored = restored.Replace(NameMask, _names.First(), StringComparison.Ordinal);
            return restored;
        });
    }

    private const int NameDisplay = 3;

    [DllImport("secur32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetUserNameExW")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool GetUserNameEx(int format, StringBuilder name, ref int length);
}
