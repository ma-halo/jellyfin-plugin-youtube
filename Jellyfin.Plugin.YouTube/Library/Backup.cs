using System.Text.Json;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Network;
using Jellyfin.Plugin.YouTube.Youtube;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>The server's settings as a backup reads and replaces them.</summary>
public interface IPluginSettings
{
    PluginConfiguration Current { get; }

    /// <summary>Whether a group's file is damaged, and so cannot be written.</summary>
    bool IsDamaged(string group);

    void Apply(PluginConfiguration settings);
}

/// <summary>A user of this Jellyfin server.</summary>
public sealed record ServerUser(Guid Id, string Name);

/// <summary>A part of a backup: what this server holds of it.</summary>
public sealed record BackupPart(string Id, string Label, int Count, string Detail);

/// <summary>What an import did (or, in a review, would do) with one part.</summary>
public sealed class PartOutcome(string id, int count)
{
    public string Id { get; } = id;

    public string Label { get; } = Backup.Label(id);

    public int Count { get; } = count;

    public int Added { get; set; }

    public int Updated { get; set; }

    /// <summary>Here already and left as it is.</summary>
    public int Unchanged { get; set; }

    public int Skipped { get; set; }

    public List<string> Messages { get; } = [];
}

public sealed record BackupOutcome(bool DryRun, IReadOnlyList<PartOutcome> Parts, IReadOnlyList<string> Warnings);

/// <summary>One user's settings, followed creators and search results, in a backup.</summary>
public sealed record BackedUpUser(Guid Id, string Name, UserPreferences? Preferences, IReadOnlyList<Creator>? Creators, SearchData? Search);

public sealed record BackedUpSignIn(Guid Id, string Name, GoogleLink Google);

/// <summary>
/// What an administrator set up and what users chose, as one file, and back. Not in it: downloaded videos, yt-dlp and
/// Deno, and what is fetched again anyway (creators' video lists, checks).
/// <para>
/// An import goes through the stores, so their rules hold: a damaged file is never written over. Each thing is saved on
/// its own; a review decides everything the same way and saves nothing.
/// </para>
/// </summary>
public sealed class Backup(
    PluginFolder folder, UserStore users, SearchStore searches, ProxyStore proxies, CookieStore cookies, Func<IPluginSettings?> settings,
    Func<IReadOnlyList<ServerUser>> accounts, Action changed)
{
    public const string Format = "jellyfin-youtube/backup";
    public const int Version = 1;

    private const string Settings = "settings", Secret = "secret", Users = "users", SignIns = "signins", Proxies = "proxies", Cookies = "cookies";
    private const string DamagedHere = "it is stored in a damaged file here: restore or delete that first";

    /// <summary>The parts, in the order they are listed and imported.</summary>
    public static readonly IReadOnlyList<(string Id, string Label)> Parts =
    [
        (Settings, "Server settings"), (Users, "Users' creators, settings and search results"), (SignIns, "Users' Google sign-ins"),
        (Proxies, "Proxies"), (Cookies, "Cookies"), (Secret, "Item ids (keeps what was watched)"),
    ];

    private static readonly int[] Qualities = [360, 480, 720, 1080, 1440, 2160, 4320];
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly SemaphoreSlim _importing = new(1, 1);

    public static string Label(string part) => Parts.First(p => p.Id == part).Label;

    private IPluginSettings Server => settings() ?? throw new Refusal(503, "the plugin is not ready yet");

    /// <summary>A choice of parts, in their order; null for "all of them".</summary>
    public static IReadOnlyList<string>? Chosen(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var asked = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (asked.Any(a => Parts.All(p => p.Id != a))) throw new Refusal(422, "that is not a part of a backup");
        return Parts.Select(p => p.Id).Where(asked.Contains).ToList();
    }

    // ── what there is ───────────────────────────────────────────────────────

    public IReadOnlyList<BackupPart> Summary()
    {
        var known = accounts();
        var everyone = users.All();
        var owners = everyone.Keys.Union(searches.Owners()).Where(id => known.Any(a => a.Id == id)).ToList();
        var creators = owners.Sum(id => users.Get(id).Creators.Count);
        var signedIn = everyone.Count(u => u.Value.Google is not null && known.Any(a => a.Id == u.Key));
        var secret = folder.Secret() is not null;
        BackupPart Part(string id, int count, string detail) => new(id, Label(id), count, detail);
        return
        [
            Part(Settings, 1, string.IsNullOrEmpty(Server.Current.GoogleClientId) ? "without a Google client" : "with the Google client and its secret"),
            Part(Users, owners.Count, $"{owners.Count} user(s), {creators} followed creator(s)"),
            Part(SignIns, signedIn, $"{signedIn} connected user(s)"),
            Part(Proxies, proxies.All().Count, $"{proxies.All().Count} proxy(ies), passwords included"),
            Part(Cookies, cookies.All().Count, $"{cookies.All().Count} cookie set(s)"),
            Part(Secret, secret ? 1 : 0, secret ? "the key item ids are made with" : "damaged here"),
        ];
    }

    // ── export ──────────────────────────────────────────────────────────────

    /// <summary>The chosen parts as the file. What is damaged here is left out, and the file's <c>Notes</c> say so.</summary>
    public string Export(IReadOnlyList<string>? chosen, DateTimeOffset now)
    {
        var wanted = chosen ?? Parts.Select(p => p.Id).ToList();
        var notes = new List<string>();
        var file = new Dictionary<string, object?> { ["Format"] = Format, ["Version"] = Version, ["CreatedAt"] = now, ["Parts"] = wanted };
        var known = accounts();
        if (wanted.Contains(Settings))
        {
            var groups = new Dictionary<string, object>();
            foreach (var group in SettingsFiles.Groups.Keys)
            {
                if (Server.IsDamaged(group)) notes.Add($"The {group} settings are damaged and not in the file.");
                else groups[group] = SettingsFiles.Values(Server.Current, group);
            }

            file["Settings"] = groups;
        }

        if (wanted.Contains(Users) || wanted.Contains(SignIns))
        {
            var mine = new List<BackedUpUser>();
            var signIns = new List<BackedUpSignIn>();
            foreach (var id in users.All().Keys.Union(searches.Owners()).Order())
            {
                if (known.FirstOrDefault(a => a.Id == id) is not { } account) continue;   // removed from the server
                var data = users.Get(id);
                var damaged = users.Damaged(id);
                var searchDamaged = searches.Damaged(id);
                if (damaged != UserParts.None || searchDamaged) notes.Add($"Some of {account.Name}'s files are damaged: what they hold is not in the file.");
                var search = searches.Get(id);
                mine.Add(new BackedUpUser(id, account.Name,
                    damaged.HasFlag(UserParts.Preferences) ? null : data.Preferences,   // not the cautious stand-in
                    damaged.HasFlag(UserParts.Creators) ? null : data.Creators,
                    searchDamaged || search.IsEmpty ? null : search));
                if (data.Google is not null) signIns.Add(new BackedUpSignIn(id, account.Name, data.Google));
            }

            if (wanted.Contains(Users)) file["Users"] = mine;
            if (wanted.Contains(SignIns))
            {
                file["SignIns"] = signIns;
                file["SignInClient"] = Server.Current.GoogleClientId;   // a sign-in works with the client it was made with
            }
        }

        if (wanted.Contains(Proxies))
        {
            file["Proxies"] = proxies.All();
            if (proxies.Broken.Count > 0) notes.Add("Damaged proxy files are not in the file.");
        }

        if (wanted.Contains(Cookies))
        {
            file["Cookies"] = cookies.All();
            if (cookies.Broken.Count > 0) notes.Add("Damaged cookie files are not in the file.");
        }

        if (wanted.Contains(Secret))
        {
            if (folder.Secret() is { } secret) file["Secret"] = secret;
            else notes.Add("The plugin's secret is damaged and not in the file.");
        }

        file["Notes"] = notes;
        DebugLog.Write("admin", $"exported a backup of: {string.Join(", ", wanted)}");
        return JsonSerializer.Serialize(file, Indented);
    }

    // ── import ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Brings the chosen parts of a backup in (null: all it has). What exists here is kept and only added to, or with
    /// <paramref name="replace"/> takes the backup's version; the server settings and the secret are replaced when chosen.
    /// Nothing that is only here is removed.
    /// </summary>
    public async Task<BackupOutcome> ImportAsync(
        JsonElement file, IReadOnlyList<string>? chosen, bool replace, bool dryRun, CancellationToken cancellationToken)
    {
        if (file.ValueKind != JsonValueKind.Object || Field(file, "Format") is not { ValueKind: JsonValueKind.String } format || format.GetString() != Format
            || Field(file, "Version") is not { ValueKind: JsonValueKind.Number } version || !version.TryGetInt32(out var v) || v < 1
            || Field(file, "Parts") is not { ValueKind: JsonValueKind.Array } listed)
            throw new Refusal(422, "this is not a backup of the YouTube plugin");
        if (v > Version) throw new Refusal(422, "this backup was made by a newer version of the plugin: update this one first");
        var present = listed.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String).Select(p => p.GetString()!).ToHashSet();
        if (chosen?.FirstOrDefault(c => !present.Contains(c)) is { } missing) throw new Refusal(422, $"this backup has no \"{Label(missing)}\"");
        var take = Parts.Select(p => p.Id).Where(id => present.Contains(id) && (chosen?.Contains(id) ?? true)).ToList();

        await _importing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var run = new Run(file, replace, dryRun);
            foreach (var part in take)
            {
                switch (part)
                {
                    case Settings: ImportSettings(run); break;
                    case Users: await ImportUsersAsync(run, cancellationToken).ConfigureAwait(false); break;
                    case SignIns: await ImportSignInsAsync(run, cancellationToken).ConfigureAwait(false); break;
                    case Proxies: ImportProxies(run); break;
                    case Cookies: ImportCookies(run); break;
                    case Secret: ImportSecret(run); break;
                }
            }

            if (!dryRun)
            {
                DebugLog.Write("admin", $"imported a backup ({(replace ? "replacing" : "keeping")} what exists): {string.Join(", ", take)}");
                users.Reload();
                searches.Touch();
                changed();
            }

            return new BackupOutcome(dryRun, run.Parts, run.Warnings);
        }
        finally
        {
            _importing.Release();
        }
    }

    private sealed class Run(JsonElement file, bool replace, bool dryRun)
    {
        public JsonElement File { get; } = file;

        public bool Replace { get; } = replace;

        public bool DryRun { get; } = dryRun;

        public List<PartOutcome> Parts { get; } = [];

        public List<string> Warnings { get; } = [];

        /// <summary>The Google client this server has once the import is done.</summary>
        public string? Client { get; set; }

        public PartOutcome Part(string id, int count)
        {
            var part = new PartOutcome(id, count);
            Parts.Add(part);
            return part;
        }
    }

    private static JsonElement Field(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    private static List<JsonElement> List(JsonElement e) => e.ValueKind == JsonValueKind.Array ? [.. e.EnumerateArray()] : [];

    // one entry that cannot be read costs that entry only
    private static T? Read<T>(JsonElement entry)
        where T : class
    {
        try
        {
            return entry.ValueKind == JsonValueKind.Object ? entry.Deserialize<T>() : null;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static void Skip(PartOutcome part, string name, string reason)
    {
        part.Skipped++;
        part.Messages.Add(name + ": " + reason);
    }

    private void ImportSettings(Run run)
    {
        var groups = Field(run.File, "Settings") is { ValueKind: JsonValueKind.Object } found ? found.EnumerateObject().ToList() : [];
        var part = run.Part(Settings, groups.Count);
        var before = Server.Current;
        var next = JsonSerializer.Deserialize<PluginConfiguration>(JsonSerializer.Serialize(before))!;
        foreach (var group in groups)
        {
            if (!SettingsFiles.Groups.ContainsKey(group.Name))
            {
                Skip(part, group.Name, "this version of the plugin has no such settings");
                continue;
            }

            if (Server.IsDamaged(group.Name))
            {
                Skip(part, group.Name + " settings", DamagedHere);
                continue;
            }

            Dictionary<string, JsonElement>? values;
            try
            {
                values = group.Value.Deserialize<Dictionary<string, JsonElement>>();
            }
            catch (JsonException)
            {
                values = null;
            }

            if (group.Name == "google" && !string.IsNullOrEmpty(before.GoogleClientId) && values is not null
                && values.GetValueOrDefault(nameof(PluginConfiguration.GoogleClientId)) is { ValueKind: JsonValueKind.String } id && id.GetString()!.Length == 0)
            {
                part.Unchanged++;
                part.Messages.Add("google settings: this server's Google client is kept, as the backup has none");
                continue;
            }

            if (values is null || !SettingsFiles.TryTake(next, group.Name, values))
            {
                Skip(part, group.Name + " settings", "their values cannot be used");
                continue;
            }

            if (JsonSerializer.Serialize(SettingsFiles.Values(before, group.Name)) == JsonSerializer.Serialize(SettingsFiles.Values(next, group.Name))) part.Unchanged++;
            else part.Updated++;
        }

        run.Client = next.GoogleClientId;
        if (!string.IsNullOrEmpty(before.GoogleClientId) && before.GoogleClientId != next.GoogleClientId)
            run.Warnings.Add("The Google client changes: users connected with the present one have to connect again.");
        if (!run.DryRun && part.Updated > 0) Server.Apply(next);
    }

    /// <summary>The user of this server a backed-up one is: the same id, else the same name.</summary>
    private static ServerUser? Match(IReadOnlyList<ServerUser> known, Guid id, string? name)
        => known.FirstOrDefault(a => a.Id == id) ?? known.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));

    private static bool Sound(BackedUpUser user)
        => user.Creators?.All(c => c is { Title: not null } && YoutubeAddress.IsChannelId(c.ChannelId)) != false
           && (user.Search is null || (user.Search.Saved?.All(v => v is { Id: not null, Title: not null }) == true
                                       && user.Search.Found?.All(f => f?.Video is { Id: not null, Title: not null }) == true));

    private async Task ImportUsersAsync(Run run, CancellationToken cancellationToken)
    {
        var list = List(Field(run.File, "Users"));
        var part = run.Part(Users, list.Count);
        var known = accounts();
        var taken = new HashSet<Guid>();
        foreach (var entry in list)
        {
            var user = Read<BackedUpUser>(entry);
            var name = user?.Name ?? "a user";
            if (user is null || !Sound(user))
            {
                Skip(part, name, "what is stored for them cannot be used");
                continue;
            }

            if (Match(known, user.Id, user.Name) is not { } account)
            {
                Skip(part, name, "this server has no user of that name");
                continue;
            }

            if (!taken.Add(account.Id))
            {
                Skip(part, name, "another entry of the file is this user already");
                continue;
            }

            var now = users.Get(account.Id);
            var search = searches.Get(account.Id);
            var theirs = user.Preferences is { MinQuality: { } q } && !Qualities.Contains(q) ? user.Preferences with { MinQuality = null } : user.Preferences;
            var preferences = run.Replace ? theirs : now.Preferences ?? theirs;
            IReadOnlyList<Creator> creators = run.Replace
                ? user.Creators ?? now.Creators
                : [.. now.Creators, .. (user.Creators ?? []).Where(c => !now.Follows(c.ChannelId))];
            creators = creators.DistinctBy(c => c.ChannelId).ToList();
            var results = user.Search is { } s && (run.Replace || search.IsEmpty) ? s : search;

            var writes = UserParts.None;
            if (!Equals(now.Preferences, preferences)) writes |= UserParts.Preferences;
            if (!now.Creators.SequenceEqual(creators)) writes |= UserParts.Creators;
            var searching = JsonSerializer.Serialize(search) != JsonSerializer.Serialize(results);
            // a damaged file reads as empty, so anything the backup holds for it counts as a change to it
            if ((writes & users.Damaged(account.Id)) != 0 || (searching && searches.Damaged(account.Id)))
            {
                Skip(part, account.Name, DamagedHere);
                continue;
            }

            if (writes == UserParts.None && !searching)
            {
                part.Unchanged++;
                continue;
            }

            if (now.Creators.Count == 0 && now.Preferences is null && search.IsEmpty) part.Added++;
            else part.Updated++;
            if (run.DryRun) continue;
            if (writes != UserParts.None)
                await users.UpdateAsync(account.Id, data => data with { Preferences = preferences, Creators = creators }, cancellationToken).ConfigureAwait(false);
            if (searching) await searches.UpdateAsync(account.Id, _ => results, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ImportSignInsAsync(Run run, CancellationToken cancellationToken)
    {
        var list = List(Field(run.File, "SignIns"));
        var part = run.Part(SignIns, list.Count);
        var known = accounts();
        var taken = new HashSet<Guid>();
        foreach (var entry in list)
        {
            var signIn = Read<BackedUpSignIn>(entry);
            var name = signIn?.Name ?? "a user";
            if (signIn?.Google is not { RefreshToken.Length: > 0, Subscriptions: not null } link
                || !link.Subscriptions.All(s => s is { ChannelId: not null, Title: not null }))
            {
                Skip(part, name, "this sign-in cannot be used");
                continue;
            }

            if (Match(known, signIn.Id, signIn.Name) is not { } account || !taken.Add(account.Id))
            {
                Skip(part, name, "this server has no user of that name");
                continue;
            }

            var now = users.Get(account.Id).Google;
            if (users.Damaged(account.Id).HasFlag(UserParts.Google))
            {
                Skip(part, account.Name, DamagedHere);
            }
            else if (now is not null && (!run.Replace || now.RefreshToken == link.RefreshToken))
            {
                part.Unchanged++;
            }
            else
            {
                if (now is null) part.Added++;
                else part.Updated++;
                if (!run.DryRun) await users.UpdateAsync(account.Id, data => data with { Google = link }, cancellationToken).ConfigureAwait(false);
            }
        }

        var madeWith = Field(run.File, "SignInClient") is { ValueKind: JsonValueKind.String } c ? c.GetString() : null;
        if (part.Added + part.Updated > 0 && madeWith is not null && madeWith != (run.Client ?? Server.Current.GoogleClientId))
            run.Warnings.Add("These Google sign-ins were made with another Google client than this server has: they work once that client is set (it comes with the server settings).");
    }

    private void ImportProxies(Run run)
    {
        var list = List(Field(run.File, "Proxies"));
        var part = run.Part(Proxies, list.Count);
        var here = proxies.All().ToList();
        var count = here.Count;
        foreach (var entry in list)
        {
            var given = Read<ProxyEntry>(entry);
            ProxyEntry proxy;
            try
            {
                if (given?.Name is null || given.Scheme is null || given.Host is null) throw new Refusal(422, "it cannot be read");
                proxy = ProxyStore.Checked(given);
            }
            catch (Refusal refusal)
            {
                Skip(part, given?.Name ?? "a proxy", refusal.Message);
                continue;
            }

            var match = here.FirstOrDefault(p => p.Id == proxy.Id) ?? here.FirstOrDefault(p => p.Url == proxy.Url);
            if (match is not null) here.Remove(match);   // one entry of the file for each one here
            if (match is not null && (!run.Replace || (match.Url, match.Name, match.Enabled) == (proxy.Url, proxy.Name, proxy.Enabled)))
            {
                part.Unchanged++;
                continue;
            }

            proxy = proxy with { Id = match?.Id ?? proxy.Id };
            if (folder.IsDamaged(Path.Combine(folder.Proxies, proxy.Id + ".json")))
            {
                Skip(part, proxy.Name, DamagedHere);
                continue;
            }

            if (match is null && count >= ProxyStore.Most)
            {
                Skip(part, proxy.Name, $"there is room for {ProxyStore.Most} proxies");
                continue;
            }

            if (match is null)
            {
                part.Added++;
                count++;
            }
            else
            {
                part.Updated++;
            }

            if (!run.DryRun) proxies.Put(proxy);
        }
    }

    private void ImportCookies(Run run)
    {
        var list = List(Field(run.File, "Cookies"));
        var part = run.Part(Cookies, list.Count);
        var here = cookies.All().ToList();
        var count = here.Count;
        foreach (var entry in list)
        {
            var given = Read<CookieEntry>(entry);
            CookieEntry set;
            try
            {
                if (given?.Name is null) throw new Refusal(422, "it cannot be read");
                set = cookies.Checked(given);
            }
            catch (Refusal refusal)
            {
                Skip(part, given?.Name ?? "a cookie set", refusal.Message);
                continue;
            }

            var match = here.FirstOrDefault(c => c.Id == set.Id) ?? here.FirstOrDefault(c => c.Text == set.Text);
            if (match is not null) here.Remove(match);
            if (match is not null && (!run.Replace || (match.Text, match.Name, match.Enabled) == (set.Text, set.Name, set.Enabled)))
            {
                part.Unchanged++;
                continue;
            }

            set = set with { Id = match?.Id ?? set.Id };
            if (folder.IsDamaged(Path.Combine(folder.Cookies, set.Id + ".json")))
            {
                Skip(part, set.Name, DamagedHere);
                continue;
            }

            if (match is null && count >= CookieStore.Most)
            {
                Skip(part, set.Name, $"there is room for {CookieStore.Most} cookie sets");
                continue;
            }

            if (match is null)
            {
                part.Added++;
                count++;
            }
            else
            {
                part.Updated++;
            }

            if (!run.DryRun) cookies.Put(set);
        }
    }

    private void ImportSecret(Run run)
    {
        var field = Field(run.File, "Secret");
        var part = run.Part(Secret, field.ValueKind == JsonValueKind.String ? 1 : 0);
        if (part.Count == 0) return;
        if (!field.TryGetBytesFromBase64(out var secret) || secret.Length != 32)
        {
            Skip(part, Label(Secret), "it cannot be used");
            return;
        }

        var now = folder.Secret();
        if (now?.AsSpan().SequenceEqual(secret) == true)
        {
            part.Unchanged++;
            return;
        }

        part.Updated++;
        run.Warnings.Add("The key item ids are made with changes: every video listed now gets a new id, and Jellyfin forgets what was watched of it. Leave \"Item ids\" unticked to avoid that.");
        if (!run.DryRun) folder.SetSecret(secret);
    }
}
