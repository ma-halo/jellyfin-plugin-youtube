using System.Text.RegularExpressions;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.YtDlp;

namespace Jellyfin.Plugin.YouTube.Network;

/// <summary>Which proxy and which cookies one request goes with; null: none.</summary>
public sealed record Route(ProxyEntry? Proxy, CookieEntry? Cookie)
{
    public override string ToString()
        => $"{(Proxy is null ? "no proxy" : $"proxy '{Proxy.Name}'")}, {(Cookie is null ? "no cookies" : $"cookies '{Cookie.Name}'")}";
}

/// <summary>Whose fault a failed run was.</summary>
public enum Fault
{
    /// <summary>The video's, or something no other route changes.</summary>
    Other,

    /// <summary>The proxy cannot be used.</summary>
    Proxy,

    /// <summary>The cookies are no good.</summary>
    Cookie,

    /// <summary>YouTube asked to prove it is not a bot: the proxy's address, the account, or neither.</summary>
    BotCheck,

    /// <summary>This account may not see the video (its age is not confirmed).</summary>
    Age,

    /// <summary>The connection broke somewhere: the proxy is checked.</summary>
    Network,
}

/// <summary>
/// Runs a request to YouTube with the first usable proxy and cookies, and with the next ones when those fail. A proxy or
/// cookie set that proves unusable is marked failed. With proxies set up, nothing is ever requested without one.
/// </summary>
public sealed partial class Failover(ProxyStore proxies, CookieStore cookies, IProxyCheck check)
{
    private const int MostAttempts = 8;
    private const string BotCheck = "YouTube asked to confirm it is not a bot";

    public const string NoProxy = "none of the proxies can be used (failed, switched off or damaged): fix one on the plugin's Connection settings, "
        + "or remove them all to connect directly";

    [GeneratedRegex(@"confirm you.{0,3}re not a bot|HTTP Error 429|Too Many Requests", RegexOptions.IgnoreCase)]
    private static partial Regex Bot();

    [GeneratedRegex(@"Unable to connect to proxy|ProxyError|Socks[45]Error|SocksHTTPS?Connection|Tunnel connection failed|Proxy Authentication Required|Unsupported proxy type", RegexOptions.IgnoreCase)]
    private static partial Regex ProxyTrouble();

    [GeneratedRegex(@"cookies are no longer valid|does not look like a Netscape format cookies file|failed to load cookies", RegexOptions.IgnoreCase)]
    private static partial Regex CookieTrouble();

    [GeneratedRegex(@"TransportError|timed out|Connection reset|Connection refused|Connection aborted|Network is unreachable|name resolution|IncompleteRead|took too long", RegexOptions.IgnoreCase)]
    private static partial Regex NetworkTrouble();

    /// <summary>Whether a failure is not about the video asked for, so that further requests would fail the same way.</summary>
    public static bool Stops(string message)
        => Bot().IsMatch(message) || message.Contains(NoProxy, StringComparison.Ordinal);

    /// <summary>yt-dlp warns and goes on without signing in: the run succeeds, the cookies are still dead.</summary>
    public static bool CookiesRefused(string errors) => CookieTrouble().IsMatch(errors);

    /// <summary>Why a run failed, judged from what yt-dlp said.</summary>
    public static Fault Judge(string errors, Route route)
    {
        // only the error decides: warnings along the way are retries that may have nothing to do with it
        var error = string.Join('\n', errors.Split('\n').Where(l => l.TrimStart().StartsWith("ERROR", StringComparison.Ordinal)));
        if (error.Length == 0) error = errors;
        if (route.Proxy is not null && ProxyTrouble().IsMatch(error)) return Fault.Proxy;
        if (route.Cookie is not null && CookieTrouble().IsMatch(errors)) return Fault.Cookie;
        if (Bot().IsMatch(error)) return Fault.BotCheck;
        if (error.Contains("confirm your age", StringComparison.OrdinalIgnoreCase)) return Fault.Age;
        return NetworkTrouble().IsMatch(error) ? Fault.Network : Fault.Other;
    }

    /// <summary>The route to try next; throws when proxies are set up and none can be used.</summary>
    public Route Pick(IReadOnlySet<string>? excludedProxies = null, IReadOnlySet<string>? excludedCookies = null)
    {
        var proxy = proxies.Pick(excludedProxies);
        if (proxy is null && proxies.Configured) throw new ToolError(NoProxy);
        return new Route(proxy, cookies.Pick(excludedCookies));
    }

    /// <summary>
    /// Makes attempts until one succeeds (returning its result and route) or no other route is left to try; then throws
    /// <see cref="ToolError"/> with the last reason. <paramref name="attempt"/> runs yt-dlp once, and may throw
    /// <see cref="ToolError"/> itself when that takes too long.
    /// </summary>
    public async Task<(ProcessResult Result, Route Route)> RunAsync(Func<Route, Task<ProcessResult>> attempt, CancellationToken cancellationToken)
    {
        var tried = new HashSet<(string?, string?)>();
        var tooYoung = new HashSet<string>();
        ToolError? last = null;
        for (var number = 1; number <= MostAttempts; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Route route;
            try
            {
                route = Pick(excludedCookies: tooYoung);
            }
            catch (ToolError none) when (last is not null)
            {
                throw new ToolError($"{none.Message} (last: {last.Message})");
            }

            if (!tried.Add((route.Proxy?.Id, route.Cookie?.Id))) break;   // nothing new to try
            DebugLog.Write("network", $"attempt {number}: {route}");

            ProcessResult result;
            try
            {
                result = await attempt(route).ConfigureAwait(false);
            }
            catch (ToolError slow) when (route.Proxy is not null)
            {
                result = new ProcessResult(-1, string.Empty, "ERROR: " + slow.Message);
            }

            var refused = route.Cookie is not null && CookiesRefused(result.Errors);
            if (refused) cookies.Fail(route.Cookie!.Id, "YouTube no longer accepts these cookies: export them again");
            if (result.ExitCode == 0)
            {
                if (route.Proxy is not null) proxies.Worked(route.Proxy.Id);
                if (route.Cookie is not null && !refused) cookies.Worked(route.Cookie.Id);
                return (result, route);
            }

            var message = YtDlpClient.ErrorLine(result.Errors);
            last = new ToolError(message);
            var fault = Judge(result.Errors, route);
            if (fault == Fault.Network && route.Proxy is not null && await check.ProblemAsync(route.Proxy, cancellationToken).ConfigureAwait(false) is { } broken)
            {
                proxies.Fail(route.Proxy.Id, broken);
                continue;
            }

            DebugLog.Write("network", $"attempt {number} failed, judged: {fault}");
            switch (fault)
            {
                case Fault.Proxy:
                    // the check says it in better words, when it fails too
                    proxies.Fail(route.Proxy!.Id, await check.ProblemAsync(route.Proxy, cancellationToken).ConfigureAwait(false) ?? message);
                    break;
                case Fault.Cookie:
                    if (!refused) cookies.Fail(route.Cookie!.Id, message);
                    break;
                case Fault.BotCheck:
                    // nothing is marked failed: whatever was used rests, so that others go first
                    if (route.Proxy is not null) proxies.Refused(route.Proxy.Id, BotCheck);
                    if (route.Cookie is not null) cookies.Refused(route.Cookie.Id, BotCheck);
                    break;
                case Fault.Age when route.Cookie is not null:
                    tooYoung.Add(route.Cookie.Id);
                    break;
                default:
                    throw last;
            }
        }

        throw last ?? new ToolError("yt-dlp failed");
    }
}
