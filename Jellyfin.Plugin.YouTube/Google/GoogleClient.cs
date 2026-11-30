using System.Net.Http.Headers;
using System.Text.Json;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Google;

/// <summary><c>SignInAgain</c>: Google no longer accepts the stored sign-in.</summary>
public sealed class GoogleError(string message, bool signInAgain = false) : Exception(message)
{
    public bool SignInAgain { get; } = signInAgain;
}

public sealed record GoogleApp(string ClientId, string ClientSecret);

/// <summary>Google's addresses; the environment can point them at a pretend Google for testing.</summary>
public sealed record GoogleAddresses(string OAuth, string Api)
{
    public static GoogleAddresses FromEnvironment() => new(
        Environment.GetEnvironmentVariable("YTPLUGIN_GOOGLE_OAUTH_URL") is { Length: > 0 } o ? o.TrimEnd('/') : "https://oauth2.googleapis.com",
        Environment.GetEnvironmentVariable("YTPLUGIN_YOUTUBE_API_URL") is { Length: > 0 } a ? a.TrimEnd('/') : "https://www.googleapis.com/youtube/v3");
}

/// <summary>The code a person types at Google, and the secret half this server polls with.</summary>
public sealed record DeviceCode(string Secret, string UserCode, string VerificationUrl, TimeSpan Lifetime, TimeSpan Interval);

public enum PollState
{
    Pending,
    SlowDown,
    Denied,
    Expired,
    Connected,
}

public sealed record Poll(PollState State, string? AccessToken = null, string? RefreshToken = null);

/// <summary>
/// The little of Google we use: its sign-in for devices without a keyboard (the person types a code at google.com/device,
/// so Jellyfin needs no public or HTTPS address), then the list of their subscriptions with the read-only scope. yt-dlp
/// never sees this sign-in. Errors never carry tokens or codes.
/// </summary>
public sealed class GoogleClient(HttpClient http, GoogleAddresses addresses)
{
    public const string Scope = "https://www.googleapis.com/auth/youtube.readonly";
    public const int MaxSubscriptions = 1000;

    public async Task<DeviceCode> StartAsync(GoogleApp app, CancellationToken cancellationToken)
    {
        var (status, body) = await PostAsync(addresses.OAuth + "/device/code",
            new() { ["client_id"] = app.ClientId, ["scope"] = Scope }, cancellationToken).ConfigureAwait(false);
        var url = Text(body, "verification_url") ?? Text(body, "verification_uri");
        if (status is < 200 or >= 300 || Text(body, "device_code") is not { } secret || Text(body, "user_code") is not { } code || url is null)
            throw new GoogleError("Google refused to start a sign-in: " + (Reason(body) ?? $"HTTP {status}")
                + ". The client must be of the type \"TVs and Limited Input devices\".");
        return new DeviceCode(secret, code, url,
            TimeSpan.FromSeconds(Number(body, "expires_in") ?? 1800), TimeSpan.FromSeconds(Math.Max(1, Number(body, "interval") ?? 5)));
    }

    public async Task<Poll> PollAsync(GoogleApp app, string deviceSecret, CancellationToken cancellationToken)
    {
        var (status, body) = await PostAsync(addresses.OAuth + "/token", new()
        {
            ["client_id"] = app.ClientId, ["client_secret"] = app.ClientSecret, ["device_code"] = deviceSecret,
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
        }, cancellationToken).ConfigureAwait(false);
        if (status is >= 200 and < 300)
            return new Poll(PollState.Connected,
                Text(body, "access_token") ?? throw new GoogleError("Google sent no access token"),
                Text(body, "refresh_token") ?? throw new GoogleError("Google sent no refresh token"));
        return Reason(body) switch
        {
            "authorization_pending" => new Poll(PollState.Pending),
            "slow_down" => new Poll(PollState.SlowDown),
            "access_denied" => new Poll(PollState.Denied),
            "expired_token" or "invalid_grant" => new Poll(PollState.Expired),
            var reason => throw new GoogleError("Google refused the sign-in: " + (reason ?? $"HTTP {status}")),
        };
    }

    public async Task<string> AccessTokenAsync(GoogleApp app, string refreshToken, CancellationToken cancellationToken)
    {
        var (status, body) = await PostAsync(addresses.OAuth + "/token", new()
        {
            ["client_id"] = app.ClientId, ["client_secret"] = app.ClientSecret, ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken,
        }, cancellationToken).ConfigureAwait(false);
        if (status is >= 200 and < 300 && Text(body, "access_token") is { } token) return token;
        var reason = Reason(body);
        throw new GoogleError(reason == "invalid_grant" ? "Google no longer accepts this sign-in: sign in again" : "Google refused to sign in: " + (reason ?? $"HTTP {status}"),
            reason == "invalid_grant");
    }

    /// <summary>The name of the account's own channel, or null (an account need not have one). Only a label.</summary>
    public async Task<string?> OwnChannelAsync(string accessToken, CancellationToken cancellationToken)
    {
        try
        {
            var answer = await GetAsync($"{addresses.Api}/channels?part=snippet&mine=true", accessToken, "read the account", cancellationToken).ConfigureAwait(false);
            return answer.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array && items.GetArrayLength() > 0
                && items[0].TryGetProperty("snippet", out var snippet) ? Text(snippet, "title") : null;
        }
        catch (GoogleError)
        {
            return null;
        }
    }

    /// <summary>The channels the account subscribes to, by name.</summary>
    public async Task<List<Subscription>> SubscriptionsAsync(string accessToken, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, Subscription>();
        var page = string.Empty;
        var pages = 0;
        do
        {
            var url = $"{addresses.Api}/subscriptions?part=snippet&mine=true&maxResults=50&order=alphabetical"
                + (page.Length > 0 ? "&pageToken=" + Uri.EscapeDataString(page) : string.Empty);
            var answer = await GetAsync(url, accessToken, "list the subscriptions", cancellationToken).ConfigureAwait(false);
            if (answer.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (!item.TryGetProperty("snippet", out var snippet) || !snippet.TryGetProperty("resourceId", out var resource)
                        || Text(resource, "channelId") is not { } id || !YoutubeAddress.IsChannelId(id)) continue;
                    var thumbnail = snippet.TryGetProperty("thumbnails", out var t) && t.TryGetProperty("default", out var d) ? Text(d, "url") : null;
                    found[id] = new Subscription(id, Text(snippet, "title") ?? id, thumbnail);
                }
            }

            page = Text(answer, "nextPageToken") ?? string.Empty;
        }
        while (page.Length > 0 && found.Count < MaxSubscriptions && ++pages < 40);
        return found.Values.OrderBy(s => s.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Best effort: the stored sign-in is deleted whatever Google answers.</summary>
    public async Task RevokeAsync(string refreshToken, CancellationToken cancellationToken)
    {
        try
        {
            await PostAsync(addresses.OAuth + "/revoke", new() { ["token"] = refreshToken }, cancellationToken).ConfigureAwait(false);
        }
        catch (GoogleError)
        {
            // nothing to do
        }
    }

    private async Task<(int Status, JsonElement Body)> PostAsync(string url, Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonElement> GetAsync(string url, string accessToken, string doing, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var (status, body) = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return status is >= 200 and < 300 && body.ValueKind == JsonValueKind.Object
            ? body
            : throw new GoogleError($"Google refused to {doing}: {Reason(body) ?? $"HTTP {status}"}");
    }

    private async Task<(int Status, JsonElement Body)> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            JsonElement body = default;
            try
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                body = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                // judged by the status
            }

            // the address without its query, and only Google's own word for a refusal: never a code or a token
            DebugLog.Write("google", $"{request.Method} {request.RequestUri?.GetLeftPart(UriPartial.Path)} → {(int)response.StatusCode}{(response.IsSuccessStatusCode ? string.Empty : " " + Reason(body))}");
            return ((int)response.StatusCode, body);
        }
        catch (Exception exception) when (exception is HttpRequestException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new GoogleError("Google could not be reached");
        }
    }

    // "error" is a short code from the sign-in addresses, or an object with a message from the data API; a quota
    // refusal of the device sign-in uses "error_code"
    private static string? Reason(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return null;
        if (body.TryGetProperty("error", out var error))
            return error.ValueKind == JsonValueKind.String ? error.GetString() : Text(error, "message");
        return Text(body, "error_code");
    }

    private static string? Text(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static int? Number(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
}
