using System.Text.Json;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Network;
using Jellyfin.Plugin.YouTube.Youtube;
using Xunit;

namespace Jellyfin.Plugin.YouTube.Tests;

/// <summary>A backup of one server taken into another: what travels, who it belongs to there, and what is already there.</summary>
public sealed class BackupTests : IDisposable
{
    private const string Channel = ServiceTests.Channel, OtherChannel = "UC-9-kyTW8ZkZNDHQJ6FgpwQ";
    private readonly List<string> _folders = [];

    public void Dispose()
    {
        foreach (var folder in _folders.Where(Directory.Exists)) Directory.Delete(folder, recursive: true);
    }

    /// <summary>A server: its folder, stores, users and settings.</summary>
    private sealed class Server : IPluginSettings
    {
        public readonly PluginFolder Folder;
        public readonly UserStore Users;
        public readonly SearchStore Searches;
        public readonly ProxyStore Proxies;
        public readonly CookieStore Cookies;
        public readonly List<ServerUser> Accounts = [];
        public readonly Backup Backup;
        public int Changes, Saves;

        public Server(string root)
        {
            Folder = new PluginFolder(root);
            Files = new SettingsFiles(Folder);
            Current = Files.Load(Path.Combine(root, "none.xml"), _ => null);
            Users = new UserStore(Folder);
            Searches = new SearchStore(Folder);
            Proxies = new ProxyStore(Folder);
            Cookies = new CookieStore(Folder);
            Backup = new Backup(Folder, Users, Searches, Proxies, Cookies, () => this, () => Accounts, () => Changes++);
        }

        public SettingsFiles Files { get; }

        public PluginConfiguration Current { get; private set; }

        public bool IsDamaged(string group) => Files.IsDamaged(group);

        public void Apply(PluginConfiguration settings)
        {
            Current = settings;
            Files.Save(settings);
            Saves++;
        }

        public Guid Add(string name)
        {
            var id = Guid.NewGuid();
            Accounts.Add(new ServerUser(id, name));
            return id;
        }

        public Task Follow(Guid user, params string[] channels) => Users.UpdateAsync(user,
            d => d with { Creators = [.. channels.Select(c => new Creator(c, "Creator " + c[^2..], null))] }, default);
    }

    private Server New()
    {
        var root = Path.Combine(Path.GetTempPath(), "ytplugin-backup-" + Guid.NewGuid().ToString("N"));
        _folders.Add(root);
        return new Server(root);
    }

    private static string Cookie(string value) => $".youtube.com\tTRUE\t/\tTRUE\t4102444800\tLOGIN_INFO\t{value}\n.youtube.com\tTRUE\t/\tTRUE\t4102444800\t__Secure-3PAPISID\t{value}\n";

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static PartOutcome Part(BackupOutcome outcome, string id) => outcome.Parts.Single(p => p.Id == id);

    private static (int Added, int Updated, int Unchanged, int Skipped) Counts(BackupOutcome outcome, string id)
    {
        var p = Part(outcome, id);
        return (p.Added, p.Updated, p.Unchanged, p.Skipped);
    }

    private async Task<(Server From, Guid Alice)> Filled()
    {
        var from = New();
        var alice = from.Add("alice");
        var settings = from.Current;
        settings.MaxHeight = 720;
        from.Apply(settings);
        await from.Follow(alice, Channel);
        await from.Users.UpdateAsync(alice, d => d with { Preferences = new UserPreferences(SearchBlocked: true, MinQuality: 480) }, default);
        await from.Searches.UpdateAsync(alice, _ => new SearchData("cats", [new Library.Search(
            "cats", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, [new Video("dQw4w9WgXcQ", "Cats", 10, null, null, "https://i.ytimg.com/x.jpg")])]), default);
        from.Proxies.Add(new ProxyForm("one", "socks5", "proxy.example", 1080, "u", "p", true));
        from.Cookies.Add("account", Cookie("a"));
        Assert.NotNull(from.Folder.Secret());
        return (from, alice);
    }

    [Fact]
    public async Task Channels_for_everyone_travel_with_the_server_settings_and_those_only_here_stay()
    {
        var from = New();
        from.Users.Global.Update(_ => [new GlobalCreator(Channel, "Shared", null, Disabled: true)]);
        var file = Json(from.Backup.Export(["settings"], DateTimeOffset.UtcNow));

        var to = New();
        to.Users.Global.Update(_ => [new GlobalCreator(Channel, "Shared", null), new GlobalCreator(OtherChannel, "Here", null)]);
        var review = await to.Backup.ImportAsync(file, null, replace: false, dryRun: true, default);
        Assert.Equal(1, Part(review, "settings").Updated);
        Assert.False(to.Users.Global.All()[0].Disabled);

        await to.Backup.ImportAsync(file, null, replace: false, dryRun: false, default);
        Assert.Equal([(Channel, true), (OtherChannel, false)], to.Users.Global.All().Select(c => (c.ChannelId, c.Disabled)));

        var empty = New();
        var added = await empty.Backup.ImportAsync(file, null, replace: false, dryRun: false, default);
        Assert.Equal(1, Part(added, "settings").Added);
        Assert.True(empty.Users.Global.All().Single().Disabled);
    }

    [Fact]
    public async Task Everything_arrives_on_another_server_for_the_user_of_the_same_name()
    {
        var (from, _) = await Filled();
        var file = Json(from.Backup.Export(null, DateTimeOffset.UtcNow));
        Assert.Equal([1, 1, 1, 1, 1], from.Backup.Summary().Select(p => p.Count));

        var to = New();
        var alice = to.Add("Alice");   // another id
        var review = await to.Backup.ImportAsync(file, null, replace: false, dryRun: true, default);
        Assert.Equal((1, 0, 0, 0), Counts(review, "users"));
        Assert.Empty(to.Users.All());
        Assert.Empty(to.Proxies.All());
        Assert.Equal((0, 0), (to.Saves, to.Changes));   // a review changes nothing
        Assert.NotEqual(from.Folder.Secret(), to.Folder.Secret());

        var done = await to.Backup.ImportAsync(file, null, replace: false, dryRun: false, default);
        Assert.Equal((1, 0, 0, 0), Counts(done, "users"));
        Assert.Equal((1, 0, 0, 0), Counts(done, "proxies"));
        Assert.Equal((1, 0, 0, 0), Counts(done, "cookies"));
        Assert.Equal((0, 1, 0, 0), Counts(done, "secret"));
        Assert.Contains(done.Warnings, w => w.Contains("new id"));
        Assert.Equal(720, to.Current.MaxHeight);
        var data = to.Users.Get(alice);
        Assert.Equal((Channel, 480), (data.Creators.Single().ChannelId, data.Preferences!.MinQuality!.Value));
        Assert.Equal("cats", to.Searches.Get(alice).Query);
        Assert.Equal("socks5://u:p@proxy.example:1080", to.Proxies.All().Single().Url);
        Assert.Equal(from.Cookies.All().Single().Text, to.Cookies.All().Single().Text);
        Assert.Equal(from.Folder.Secret(), to.Folder.Secret());
        Assert.Equal(1, to.Changes);
        Assert.Equal(from.Folder.Secret(), new PluginFolder(to.Folder.Root).Secret());   // saved, not only remembered

        // again: it is all here
        var again = await to.Backup.ImportAsync(file, null, replace: true, dryRun: false, default);
        Assert.All(again.Parts, p => Assert.Equal((0, 0, 0), (p.Added, p.Updated, p.Skipped)));
    }

    [Fact]
    public async Task What_is_here_is_added_to_or_replaced_as_chosen()
    {
        var (from, _) = await Filled();
        var file = Json(from.Backup.Export(null, DateTimeOffset.UtcNow));
        var to = New();
        var alice = to.Add("alice");
        await to.Follow(alice, OtherChannel);
        await to.Users.UpdateAsync(alice, d => d with { Preferences = new UserPreferences(MinQuality: 1080) }, default);

        var kept = await to.Backup.ImportAsync(file, Backup.Chosen("users"), replace: false, dryRun: false, default);
        Assert.Equal(["users"], kept.Parts.Select(p => p.Id));
        Assert.Equal((0, 1, 0, 0), Counts(kept, "users"));
        Assert.Equal([OtherChannel, Channel], to.Users.Get(alice).Creators.Select(c => c.ChannelId));
        Assert.Equal(1080, to.Users.Get(alice).Preferences!.MinQuality);

        await to.Backup.ImportAsync(file, Backup.Chosen("users"), replace: true, dryRun: false, default);
        Assert.Equal([Channel], to.Users.Get(alice).Creators.Select(c => c.ChannelId));
        Assert.Equal(480, to.Users.Get(alice).Preferences!.MinQuality);

        // a proxy changed here keeps its change, unless replaced
        await to.Backup.ImportAsync(file, Backup.Chosen("proxies"), replace: false, dryRun: false, default);
        var proxy = to.Proxies.All().Single();
        to.Proxies.Change(proxy.Id, new ProxyForm("renamed", null, null, null, null, null, false));
        Assert.Equal((0, 0, 1, 0), Counts(await to.Backup.ImportAsync(file, Backup.Chosen("proxies"), false, false, default), "proxies"));
        Assert.Equal("renamed", to.Proxies.All().Single().Name);
        Assert.Equal((0, 1, 0, 0), Counts(await to.Backup.ImportAsync(file, Backup.Chosen("proxies"), true, false, default), "proxies"));
        Assert.Equal(("one", true), (to.Proxies.All().Single().Name, to.Proxies.All().Single().Enabled));
    }

    [Fact]
    public async Task Unknown_users_and_damaged_files_are_left_out_with_the_reason()
    {
        var (from, _) = await Filled();
        var file = Json(from.Backup.Export(null, DateTimeOffset.UtcNow));
        var to = New();
        to.Add("bob");
        var alone = await to.Backup.ImportAsync(file, Backup.Chosen("users"), false, false, default);
        Assert.Equal((0, 0, 0, 1), Counts(alone, "users"));
        Assert.Contains("no user of that name", Part(alone, "users").Messages.Single());

        var alice = to.Add("alice");
        var creators = Path.Combine(to.Folder.UserFolder(alice), "creators.json");
        Directory.CreateDirectory(Path.GetDirectoryName(creators)!);
        File.WriteAllText(creators, "{ broken");
        var downloads = Path.Combine(to.Folder.Settings, "downloads.json");
        File.WriteAllText(downloads, "{ broken");
        var damaged = new Server(to.Folder.Root);
        damaged.Accounts.AddRange(to.Accounts);
        var done = await damaged.Backup.ImportAsync(file, Backup.Chosen("settings,users"), true, false, default);
        Assert.Equal((0, 0, 0, 1), Counts(done, "users"));
        Assert.Equal(1, Part(done, "settings").Skipped);
        Assert.Equal("{ broken", File.ReadAllText(creators));
        Assert.Equal("{ broken", File.ReadAllText(downloads));
        Assert.Equal(720, damaged.Current.MaxHeight);
    }

    [Fact]
    public async Task A_backup_of_before_Google_sign_in_was_taken_out_still_imports_without_it()
    {
        var (from, _) = await Filled();
        var text = from.Backup.Export(null, DateTimeOffset.UtcNow);
        var old = System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject();
        old["Parts"]!.AsArray().Add("signins");
        old["Settings"]!["google"] = System.Text.Json.Nodes.JsonNode.Parse("""{"GoogleClientId":"client","GoogleClientSecret":"hush"}""");
        old["SignIns"] = System.Text.Json.Nodes.JsonNode.Parse("""[{"Name":"alice","Google":{"RefreshToken":"refresh","Subscriptions":[]}}]""");

        var to = New();
        to.Add("alice");
        var done = await to.Backup.ImportAsync(Json(old.ToJsonString()), null, replace: false, dryRun: false, default);
        Assert.DoesNotContain(done.Parts, p => p.Id == "signins");
        Assert.Equal(1, Part(done, "settings").Skipped);   // the client's settings, which this version has no use for
        Assert.Equal(720, to.Current.MaxHeight);
        Assert.DoesNotContain("refresh", string.Concat(Directory.EnumerateFiles(to.Folder.Root, "*", SearchOption.AllDirectories).Select(File.ReadAllText)));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"Format\":\"web-restream/backup\",\"Version\":1,\"Parts\":[]}")]
    [InlineData("{\"Format\":\"jellyfin-youtube/backup\",\"Version\":99,\"Parts\":[]}")]
    public async Task Other_files_are_refused(string content)
        => Assert.Equal(422, (await Assert.ThrowsAsync<Refusal>(() => New().Backup.ImportAsync(Json(content), null, false, false, default))).Status);

    [Fact]
    public async Task A_file_without_a_chosen_part_is_refused_and_a_bad_entry_costs_itself()
    {
        var to = New();
        to.Add("alice");
        var file = Json("""
            {"Format":"jellyfin-youtube/backup","Version":1,"Parts":["proxies","cookies","users","secret"],
             "Proxies":[{"Name":"bad","Scheme":"ftp","Host":"x","Port":1},5],
             "Cookies":[{"Name":"empty","Text":"nothing"}],
             "Users":[{"Name":"alice","Creators":[{"ChannelId":"not one","Title":"x"}]}],
             "Secret":"c2hvcnQ="}
            """);
        var done = await to.Backup.ImportAsync(file, null, false, false, default);
        Assert.All(done.Parts, p => Assert.True(p.Skipped > 0 && p.Added + p.Updated == 0, p.Id));
        Assert.Equal(422, (await Assert.ThrowsAsync<Refusal>(() => to.Backup.ImportAsync(file, Backup.Chosen("settings"), false, false, default))).Status);
        Assert.Throws<Refusal>(() => Backup.Chosen("downloads"));
    }
}
