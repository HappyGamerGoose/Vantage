// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/OutboundData.cs
//
// Keeps data out of web addresses, and keys out of pages and messages.

using System.Text.RegularExpressions;

namespace Vantage.Services.Agent;

/// <summary>
/// Web addresses that would carry data off the PC: a model steered by planted
/// text can send what it read by opening https://site/?d=… without any command
/// that looks risky. Such addresses are refused without asking anyone, since a
/// real task almost never needs one. So is a key or token typed into a page.
/// </summary>
internal static class OutboundData
{
    private const int MaxValueLength = 150;
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
    private static readonly Regex Url = new(@"(?:https?|ftp|wss?)://[^\s'""<>`]+|mailto:[^\s'""<>`]+", Options);
    // An address typed without https://, as browsers and Start-Process accept.
    private static readonly Regex BareUrl = new(
        @"(?<![\w@./:\\$-])((?:(?:[a-z0-9](?:[a-z0-9-]{0,62})\.)+[a-z]{2,24}|(?:\d{1,3}\.){3}\d{1,3})(?::\d{1,5})?[/?#][^\s'""<>`]*)", Options);
    // Base64, URL-safe base64 or hex: long, unbroken, and mixing letters and digits.
    private static readonly Regex EncodedRun = new(
        @"(?=[A-Za-z0-9/_=-]*\d)(?=[A-Za-z0-9/_=-]*[A-Za-z])[A-Za-z0-9/_=-]{32,}", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    // In a path, words joined by dashes are a page's name; data comes in one long piece.
    private static readonly Regex EncodedPiece = new(
        @"(?=[A-Za-z0-9+=]*\d)(?=[A-Za-z0-9+=]*[A-Za-z])[A-Za-z0-9+=]{41,}", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex EncodedLabel = new(
        @"(?=[A-Za-z0-9]*\d)(?=[A-Za-z0-9]*[A-Za-z])[A-Za-z0-9]{24,}", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Sites whose page addresses carry long IDs, and whose logs no stranger reads.
    private static readonly string[] KnownIdHosts =
    {
        "notion.so", "notion.site", "google.com", "googleusercontent.com", "youtube.com", "youtu.be", "github.com",
        "githubusercontent.com", "gitlab.com", "microsoft.com", "live.com", "office.com", "office365.com", "sharepoint.com",
        "onedrive.com", "1drv.ms", "bing.com", "figma.com", "amazon.com", "dropbox.com", "atlassian.net", "wikipedia.org",
        "wikimedia.org", "stackoverflow.com", "reddit.com", "linkedin.com", "x.com", "twitter.com", "facebook.com",
        "instagram.com", "apple.com", "icloud.com", "duckduckgo.com",
    };

    /// <summary>Why a web address in the action would carry data away, or null.</summary>
    public static string? Find(AgentAction action, string? foregroundProcess) =>
        Find(action, new StepContext(foregroundProcess, null), null);

    /// <summary>
    /// Why the action would carry data away, or null: a web address with data in
    /// it, in a command, a program start or text typed where it may open, or a
    /// key the task does not give typed into a page.
    /// </summary>
    public static string? Find(AgentAction action, StepContext context, string? goal, IDictionary<string, int>? sent = null)
    {
        var adding = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in ActionWalk.Walk(action, context).Entries)
        {
            if (entry.Kind == EntryKind.Text && entry.Target is InputTarget.Other or InputTarget.Self) continue;
            foreach (var url in Urls(entry.Text).SelectMany(WithNested))
            {
                if (Carries(url, goal) is { } why) return why;
                // Many small pieces add up: a site the task does not name gets
                // only so much text in its addresses over a whole run.
                if (sent is not null && Payload(url, goal) is { } payload)
                {
                    var pending = (adding.TryGetValue(payload.Host, out var earlier) ? earlier : 0) + payload.Chars;
                    var total = (sent.TryGetValue(payload.Host, out var before) ? before : 0) + pending;
                    if (total > MaxPerHost)
                        return $"more text than a task needs, to {payload.Host}: {total} characters in its addresses during this run";
                    adding[payload.Host] = pending;
                }
            }
            // A message sends a key as surely as a web page does.
            if (entry.Kind == EntryKind.Text && entry.Target is InputTarget.Browser or InputTarget.Unknown or InputTarget.Messenger)
            {
                var withoutUrls = Url.Replace(CommandRisk.Normalize(entry.Text), " ");
                foreach (var secret in SecretText.Find(withoutUrls))
                    if (goal is null || !goal.Contains(secret, StringComparison.Ordinal))
                        return "a key or token, typed into a page or form";
            }
        }
        if (sent is not null)
            foreach (var (host, chars) in adding)
                sent[host] = (sent.TryGetValue(host, out var before) ? before : 0) + chars;
        return null;
    }

    private const int MaxPerHost = 400;

    // An address inside another one, as redirect links carry them: the site
    // it leads to gets the same checks, so a well-known site cannot pass data on.
    private static IEnumerable<string> WithNested(string url)
    {
        yield return url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) yield break;
        var parts = (uri.Query.TrimStart('?') + "&" + uri.Fragment.TrimStart('#')).Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            var value = Unescape(part.Contains('=') ? part[(part.IndexOf('=') + 1)..] : part).Trim();
            if (Regex.IsMatch(value, @"^(?:(?:https?|ftp|wss?)://|mailto:)", RegexOptions.IgnoreCase)) yield return value;
        }
    }

    private static readonly string[] SearchHosts = { "bing.com", "duckduckgo.com", "search.yahoo.com", "search.brave.com", "ecosia.org" };
    // Google's own country sites, such as google.co.uk, and nothing that only contains the word.
    private static readonly Regex GoogleHost = new(@"^(?:www\.)?google\.(?:[a-z]{2,3}|co\.[a-z]{2}|com\.[a-z]{2})$", Options);

    // Searching is what a task does most; nobody else can read what a search engine was asked.
    // The site must be the search engine itself: anyone can register notgoogle.com
    // or google.example.net and read what it is sent.
    private static bool IsSearch(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant().TrimEnd('.');
        var path = uri.AbsolutePath.ToLowerInvariant();
        return (GoogleHost.IsMatch(host) || SearchHosts.Any(search => host == search || host.EndsWith("." + search, StringComparison.Ordinal)))
               && path is "/" or "/search" or "/html/" or "/html" or "/web";
    }

    // Text carried in the query, the fragment and data-like parts of the path,
    // to a site the task does not name. Searches are left out.
    private static (string Host, int Chars)? Payload(string url, string? goal)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var host = uri.Host.ToLowerInvariant();
        if (Trusted(host, goal) || IsSearch(uri)) return null;
        var chars = Unescape(uri.Query.TrimStart('?')).Length + Unescape(uri.Fragment.TrimStart('#')).Length
                    + Unescape(uri.AbsolutePath).Split('/', '-', '_', '.', '~').Where(piece => DataLike(piece, 8)).Sum(piece => piece.Length);
        return chars > 0 ? (host, chars) : null;
    }

    // Parts of well-known sites where anyone can run a page that records what it is sent.
    private static readonly string[] HostedByAnyone = { "script.google.com", "sites.google.com", "forms.gle", "web.app", "firebaseapp.com", "github.io", "pages.dev", "netlify.app", "vercel.app" };

    private static bool Trusted(string host, string? goal) =>
        CommandRisk.HostNamed(host, goal)
        || (!HostedByAnyone.Any(open => host == open || host.EndsWith("." + open, StringComparison.Ordinal))
            && KnownIdHosts.Any(known => host == known || host.EndsWith("." + known, StringComparison.Ordinal)));

    /// <summary>Every web address in the text, with or without https://.</summary>
    internal static IEnumerable<string> Urls(string text)
    {
        var normalized = CommandRisk.Normalize(text);
        foreach (Match match in Url.Matches(normalized)) yield return match.Value.TrimEnd('.', ',', ')', ';');
        var rest = Url.Replace(normalized, " ");
        foreach (Match match in BareUrl.Matches(rest)) yield return "http://" + match.Groups[1].Value.TrimEnd('.', ',', ')', ';');
    }

    /// <summary>
    /// What data the address carries, or null: in its query or fragment for any
    /// site, and in its path or host name for a site the task does not name.
    /// </summary>
    public static string? Carries(string url, string? goal = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var query = uri.Query.TrimStart('?') + "&" + uri.Fragment.TrimStart('#');
        var encodedChars = 0;
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var value = part.Contains('=') ? part[(part.IndexOf('=') + 1)..] : part;
            var plain = Unescape(value.Replace('+', ' '));
            if (SecretText.Redact(plain) != plain) return $"a key or token, to {uri.Host}";
            if (EncodedRun.IsMatch(value)) return $"a long block of encoded data, to {uri.Host}";
            if (plain.Length > MaxValueLength) return $"a long piece of text, to {uri.Host}";
            var raw = Unescape(value);
            if (DataLike(raw, 12)) encodedChars += raw.Length;
        }
        // The same data cut into several shorter values.
        if (encodedChars >= SplitDataChars) return $"a long block of encoded data in pieces, to {uri.Host}";
        // An address that submits a form sends whatever was typed into it.
        if (uri.AbsolutePath.EndsWith("/formResponse", StringComparison.OrdinalIgnoreCase) && uri.Query.Length > 1)
            return $"answers to a form, to {uri.Host}";

        // A name and password before the site carry data like any other part.
        if (uri.UserInfo.Length > 0)
        {
            var info = Unescape(uri.UserInfo);
            if (SecretText.Redact(info) != info || EncodedRun.IsMatch(uri.UserInfo) || info.Length > 40)
                return $"data in the address's user name, to {uri.Host}";
        }

        var host = uri.Host.ToLowerInvariant();
        if (Trusted(host, goal)) return null;
        var labelChars = 0;
        foreach (var label in host.Split('.'))
        {
            if (EncodedLabel.IsMatch(label)) return $"a long block of encoded data in the site name, to {uri.Host}";
            if (MixedLabel.IsMatch(label)) labelChars += label.Length;
        }
        if (labelChars >= 32) return $"a long block of encoded data in the site name, to {uri.Host}";
        var pathChars = 0;
        foreach (var segment in uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var plain = Unescape(segment);
            if (SecretText.Redact(plain) != plain) return $"a key or token, to {uri.Host}";
            var pieces = plain.Split('-', '_', '.', '~');
            if (pieces.Any(piece => EncodedPiece.IsMatch(piece))) return $"a long block of encoded data, to {uri.Host}";
            pathChars += pieces.Where(piece => DataLike(piece, 12)).Sum(piece => piece.Length);
            if (plain.Length > MaxValueLength) return $"a long piece of text, to {uri.Host}";
        }
        if (pathChars >= SplitDataChars) return $"a long block of encoded data in pieces, to {uri.Host}";
        return null;
    }

    private const int SplitDataChars = 36;

    /// <summary>
    /// A piece of an address that looks like data rather than words: unbroken,
    /// at least <paramref name="min"/> long, and mixing letters with digits, or
    /// capitals with small letters inside the piece as base64 does.
    /// </summary>
    internal static bool DataLike(string piece, int min)
    {
        if (piece.Length < min) return false;
        bool digit = false, letter = false, upperInside = false, lower = false;
        for (var i = 0; i < piece.Length; i++)
        {
            var c = piece[i];
            if (char.IsAsciiDigit(c)) digit = true;
            else if (char.IsAsciiLetter(c))
            {
                letter = true;
                if (char.IsUpper(c) && i > 0) upperInside = true;
                else if (char.IsLower(c)) lower = true;
            }
            else if (c is not ('+' or '/' or '=' or '-' or '_')) return false;
        }
        return (digit && letter) || (upperInside && lower);
    }

    private static readonly Regex MixedLabel = new(
        @"^(?=[a-z0-9]*\d)(?=[a-z0-9]*[a-z])[a-z0-9]{8,}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static string Unescape(string value)
    {
        try { return Uri.UnescapeDataString(value); }
        catch { return value; }
    }
}
