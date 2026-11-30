using System.Net;
using Jellyfin.Plugin.YouTube.Diagnostics;

namespace Jellyfin.Plugin.YouTube.Network;

public interface IProxyCheck
{
    /// <summary>Null when YouTube answers through the proxy, else what went wrong, in words to show.</summary>
    Task<string?> ProblemAsync(ProxyEntry proxy, CancellationToken cancellationToken);
}

/// <summary>
/// Asks YouTube's own "are you there" address through a proxy. <c>YTPLUGIN_PROXY_CHECK_URL</c> names another address
/// for tests.
/// </summary>
public sealed class ProxyCheck : IProxyCheck
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(12);

    public static HttpMessageHandler Handler(ProxyEntry proxy) => new SocketsHttpHandler
    {
        Proxy = proxy.ToWebProxy(), UseProxy = true, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5), ConnectTimeout = Patience,
    };

    public async Task<string?> ProblemAsync(ProxyEntry proxy, CancellationToken cancellationToken)
    {
        var address = Environment.GetEnvironmentVariable("YTPLUGIN_PROXY_CHECK_URL") is { Length: > 0 } other ? other : "https://www.youtube.com/generate_204";
        using var handler = Handler(proxy);
        using var http = new HttpClient(handler, disposeHandler: false) { Timeout = Patience };
        string? problem;
        try
        {
            using var response = await http.GetAsync(new Uri(address), HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            problem = response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired ? "the proxy refused the user name or password"
                : (int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.Forbidden ? $"YouTube could not be reached through it (HTTP {(int)response.StatusCode})"
                : null;
        }
        catch (HttpRequestException exception)
        {
            problem = Describe(exception);
        }
        catch (NotSupportedException exception)
        {
            problem = "this server cannot use that kind of proxy: " + exception.Message;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            problem = "the proxy did not answer in time";
        }

        DebugLog.Write("network", $"checked proxy '{proxy.Name}' ({proxy.Address}): {problem ?? "it works"}");
        return problem;
    }

    /// <summary>What a failed request through a proxy means.</summary>
    public static string Describe(HttpRequestException exception)
    {
        if (exception.Message.Contains("'407'", StringComparison.Ordinal)) return "the proxy refused the user name or password";
        for (Exception? inner = exception; inner is not null; inner = inner.InnerException)
        {
            if (inner is System.Net.Sockets.SocketException socket) return "the proxy could not be reached: " + socket.Message;
        }

        var cause = exception.InnerException?.Message ?? exception.Message;
        return "the proxy could not be used: " + cause.TrimEnd('"', ' ');
    }
}
