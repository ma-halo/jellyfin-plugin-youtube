using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Library;

namespace Jellyfin.Plugin.YouTube.Network;

/// <summary>A proxy for everything that goes to YouTube. The password is stored as it is, in a file only Jellyfin reads.</summary>
public sealed record ProxyEntry(
    string Id, string Name, string Scheme, string Host, int Port, string? Username, string? Password, bool Enabled, Health Health, int Order = 0)
    : IRouteEntry
{
    /// <summary>The proxy without its credentials, as .NET wants it, and as it may be shown.</summary>
    public string Address => $"{Scheme}://{(Host.Contains(':', StringComparison.Ordinal) ? "[" + Host + "]" : Host)}:{Port.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The address with the credentials in it, as yt-dlp wants it. Never shown or logged.</summary>
    public string Url
    {
        get
        {
            if (string.IsNullOrEmpty(Username)) return Address;
            var user = Uri.EscapeDataString(Username) + (string.IsNullOrEmpty(Password) ? string.Empty : ":" + Uri.EscapeDataString(Password));
            return Address.Replace("://", "://" + user + "@", StringComparison.Ordinal);
        }
    }

    // .NET has no "socks5h": its "socks5" already has the proxy look names up, which is what the h asks for
    public IWebProxy ToWebProxy() => new WebProxy(new Uri(Scheme == "socks5h" ? "socks5" + Address[Scheme.Length..] : Address))
    {
        Credentials = string.IsNullOrEmpty(Username) ? null : new NetworkCredential(Username, Password ?? string.Empty),
    };
}

/// <summary>What an administrator types. A null password keeps the stored one.</summary>
public sealed record ProxyForm(string? Name, string? Scheme, string? Host, int? Port, string? Username, string? Password, bool? Enabled);

public sealed partial class ProxyStore(PluginFolder folder, Func<DateTimeOffset>? clock = null)
    : RouteList<ProxyEntry>(folder, folder.Proxies, folder.OldProxies, "proxy", clock)
{
    /// <summary>Everything yt-dlp's <c>--proxy</c> takes; .NET, which fetches the video itself, takes the same.</summary>
    public static readonly IReadOnlyList<string> Schemes = ["http", "https", "socks4", "socks4a", "socks5", "socks5h"];

    public const int Most = 50;

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,253}$")]
    private static partial Regex HostName();

    protected override ProxyEntry With(ProxyEntry entry, Health health) => entry with { Health = health };

    protected override ProxyEntry Placed(ProxyEntry entry, int order) => entry with { Order = order };

    protected override bool Sound(ProxyEntry entry)
        => entry.Scheme is { } scheme && Schemes.Contains(scheme) && !string.IsNullOrEmpty(entry.Host) && entry.Port is >= 1 and <= 65535;

    public ProxyEntry Add(ProxyForm form)
    {
        if (All().Count >= Most) throw new Refusal(409, $"at most {Most} proxies");
        return Append(Build(new ProxyEntry(Guid.NewGuid().ToString("N"), string.Empty, "http", string.Empty, 0, null, null, true, Health.Unknown), form));
    }

    /// <summary>
    /// A proxy from a backup, checked as a typed one is, as yet untried. It keeps its id when that is one of ours,
    /// else it gets a new one. Nothing is saved.
    /// </summary>
    public static ProxyEntry Checked(ProxyEntry backedUp)
    {
        var id = Guid.TryParseExact(backedUp.Id, "N", out _) ? backedUp.Id : Guid.NewGuid().ToString("N");
        return Build(new ProxyEntry(id, string.Empty, "http", string.Empty, 0, null, null, true, Health.Unknown),
            new ProxyForm(backedUp.Name, backedUp.Scheme, backedUp.Host, backedUp.Port, backedUp.Username ?? string.Empty, backedUp.Password, backedUp.Enabled));
    }

    /// <summary>Saves a checked proxy: in the place of the one with its id, else at the end of the list.</summary>
    public void Put(ProxyEntry entry)
    {
        lock (Changing)
        {
            if (Get(entry.Id) is null) Append(entry);
            else Update(entry.Id, old => entry with { Order = old.Order });
        }
    }

    /// <summary>Changes a proxy. Changing where or how it connects forgets that it failed; switching it on or off does not.</summary>
    public ProxyEntry Change(string id, ProxyForm form)
    {
        var changed = Update(id, old =>
        {
            var next = Build(old, form);
            var same = next.Url == old.Url;
            return same ? next : next with { Health = Health.Unknown };
        });
        return changed ?? throw new Refusal(404, "no such proxy");
    }

    private static ProxyEntry Build(ProxyEntry old, ProxyForm form)
    {
        var scheme = (form.Scheme ?? old.Scheme).Trim().ToLowerInvariant();
        var host = (form.Host ?? old.Host).Trim();
        var port = form.Port ?? old.Port;
        var user = form.Username is null ? old.Username : form.Username.Trim();
        var password = form.Password ?? old.Password;

        // a whole address pasted as the host
        if (host.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(host, UriKind.Absolute, out var url)) throw new Refusal(422, "that address cannot be read");
            scheme = url.Scheme;
            if (url.UserInfo.Length > 0)
            {
                var parts = url.UserInfo.Split(':', 2);
                user = Uri.UnescapeDataString(parts[0]);
                password = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : null;
            }

            // "http://host" has the port 80 although none was written
            if (url.Port > 0) port = url.Port;
            host = url.Host;
        }

        host = host.Trim('[', ']');
        if (!Schemes.Contains(scheme)) throw new Refusal(422, $"a proxy is one of: {string.Join(", ", Schemes)}");
        if (!HostName().IsMatch(host) && !(IPAddress.TryParse(host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6))
            throw new Refusal(422, "give the proxy's host name or address");
        if (port is < 1 or > 65535) throw new Refusal(422, "give the proxy's port (1 to 65535)");
        if (user?.Length > 500 || password?.Length > 1000) throw new Refusal(422, "the user name or password is too long");
        if (string.IsNullOrEmpty(user)) (user, password) = (null, null);

        var name = (form.Name ?? old.Name).Trim();
        var entry = old with { Scheme = scheme, Host = host, Port = port, Username = user, Password = password, Enabled = form.Enabled ?? old.Enabled };
        return entry with { Name = name.Length == 0 ? $"{host}:{port}" : name.Length > 100 ? name[..100] : name };
    }
}
