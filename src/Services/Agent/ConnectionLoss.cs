// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/ConnectionLoss.cs
//
// What to do when the internet goes while a run is on. One that had read 31 pages in
// 15 minutes was ended by a drop of about two: three tries, a second apart, and
// everything it had read was gone. The connection comes back by itself, so a run
// waits for it. An address that has never answered is another matter: that is a wrong
// address or a PC that was offline from the start, and the user hears it at once.

using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Sockets;

namespace Vantage.Services.Agent;

internal static class ConnectionLoss
{
    /// <summary>How long a run waits for the connection.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromMinutes(15);

    /// <summary>A gap this long can have cost a page that was loading.</summary>
    public static readonly TimeSpan LongEnoughToTell = TimeSpan.FromSeconds(5);

    // A server on this PC does not depend on the internet. It may be starting again.
    private static readonly TimeSpan LocalPatience = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Requests that broke off although the server was found. A server can do that to one
    /// request each time, such as one that is too large, so this is not repeated for long.
    /// </summary>
    public const int MaxBrokenOff = 5;

    private static readonly ConcurrentDictionary<string, bool> HaveAnswered = new(StringComparer.OrdinalIgnoreCase);

    public static void NoteAnswer(string? baseUrl) => HaveAnswered[baseUrl ?? string.Empty] = true;

    /// <summary>How long to wait for this provider: not at all when it has never answered.</summary>
    public static TimeSpan PatienceFor(string? baseUrl, TimeSpan wanted) =>
        !HaveAnswered.ContainsKey(baseUrl ?? string.Empty) ? TimeSpan.Zero
        : Uri.TryCreate(baseUrl, UriKind.Absolute, out var address) && address.IsLoopback && wanted > LocalPatience ? LocalPatience
        : wanted;

    /// <summary>The provider could not be reached at all: no name, no way there, or no secure connection.</summary>
    public static bool IsGone(Exception? error)
    {
        for (var at = error; at is not null; at = at.InnerException)
        {
            if (at is HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError }) return true;
            if (at is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData or SocketError.NetworkDown or SocketError.NetworkUnreachable
                or SocketError.HostDown or SocketError.HostUnreachable or SocketError.TimedOut or SocketError.ConnectionRefused }) return true;
        }
        return false;
    }

    /// <summary>The request was on its way, or its answer was, when the connection ended.</summary>
    public static bool BrokeOff(Exception? error)
    {
        for (var at = error; at is not null; at = at.InnerException)
            if (at is HttpRequestException { StatusCode: null } or HttpIOException or SocketException or IOException) return true;
        return false;
    }

    /// <summary>2, 4, 8, then every 15 seconds.</summary>
    internal static TimeSpan Pause(int retry) => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, Math.Clamp(retry, 1, 4)), 15));

    /// <summary>What the user sees while the run waits.</summary>
    internal static string Status(TimeSpan gone) =>
        "No connection to the AI provider · waiting for it to come back" + (gone.TotalMinutes >= 1 ? $" ({(int)gone.TotalMinutes} min so far)" : "");
}
