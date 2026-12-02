using System.Net;
using System.Security.Cryptography;
using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.YouTube.Access;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Channels;
using Jellyfin.Plugin.YouTube.Diagnostics;
using Jellyfin.Plugin.YouTube.Downloads;
using Jellyfin.Plugin.YouTube.Google;
using Jellyfin.Plugin.YouTube.Library;
using Jellyfin.Plugin.YouTube.Network;
using Jellyfin.Plugin.YouTube.Search;
using Jellyfin.Plugin.YouTube.Streaming;
using Jellyfin.Plugin.YouTube.Youtube;
using Jellyfin.Plugin.YouTube.YtDlp;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube;

public sealed class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>The largest picture asked for (its shorter side). Above 1080 YouTube offers no H.264.</summary>
    public int MaxHeight { get; set; } = 1080;

    /// <summary>A recording that cannot be streamed at least this good (when YouTube has it so) is downloaded.</summary>
    public int PreferredMinHeight { get; set; } = 720;

    // the picture formats the players here can show without transcoding
    public bool CodecH264 { get; set; } = true;

    public bool CodecVp9 { get; set; }

    public bool CodecAv1 { get; set; }

    public bool AllowDownloads { get; set; } = true;

    /// <summary>Finds out in advance whether each followed creator's recordings can be streamed.</summary>
    public bool CheckVideos { get; set; } = true;

    /// <summary>The pause between two such checks: too many requests make YouTube refuse this server.</summary>
    public int CheckIntervalSeconds { get; set; } = 30;

    public bool PreferDownload { get; set; }

    /// <summary>Downloads nobody has watched for this many days are removed; 0 keeps them.</summary>
    public int DownloadKeepDays { get; set; } = 7;

    /// <summary>Offer recordings as one MP4 file that players take as it is. Off: HLS, which Jellyfin repackages.</summary>
    public bool DirectPlay { get; set; } = true;

    /// <summary>Languages to offer subtitles in (automatic or translated), besides the ones a video has: "en, de".</summary>
    public string SubtitleLanguages { get; set; } = "en";

    public int VideosPerCreator { get; set; } = 30;

    public int MaxCreatorsPerUser { get; set; } = 50;

    public int LiveCheckMinutes { get; set; } = 10;

    public int VideoCheckMinutes { get; set; } = 60;

    /// <summary>Video fetched at once after a start or a jump.</summary>
    public int ReadAheadSeconds { get; set; } = 60;

    /// <summary>Seconds of video fetched per second after that.</summary>
    public double ReadAheadSpeed { get; set; } = 1.5;

    /// <summary>Lets users search all of YouTube: "yt …" in Jellyfin's search box, and on their YouTube page.</summary>
    public bool EnableSearch { get; set; } = true;

    public int SearchResults { get; set; } = 20;

    /// <summary>Writes every query and decision to YouTube_&lt;date&gt;.log in Jellyfin's log folder.</summary>
    public bool DebugLogging { get; set; }

    /// <summary>An OAuth client of the type "TVs and Limited Input devices"; empty = no Google sign-in.</summary>
    public string GoogleClientId { get; set; } = string.Empty;

    public string GoogleClientSecret { get; set; } = string.Empty;
}

public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages, IDamagedSettings, IPluginSettings
{
    private readonly IXmlSerializer _xml;

    public Plugin(IApplicationPaths paths, IXmlSerializer serializer)
        : base(paths, serializer)
    {
        _xml = serializer;
        SettingsFiles = new SettingsFiles(new PluginFolder(Path.Combine(paths.DataPath, "youtube-plugin")));
        // set here, so that Jellyfin never reads (or, failing to, overwrites) a file of its own
        Configuration = SettingsFiles.Load(ConfigurationFilePath, ReadBefore);
        Instance = this;
    }

    /// <summary>Where the settings are kept: a file for each group.</summary>
    public SettingsFiles SettingsFiles { get; }

    public override void SaveConfiguration(PluginConfiguration config) => SettingsFiles.Save(config);

    public IReadOnlyList<DamagedFile> Damaged => SettingsFiles.Damaged;

    public PluginConfiguration Current => Configuration;

    public bool IsDamaged(string group) => SettingsFiles.IsDamaged(group);

    public void Apply(PluginConfiguration settings) => UpdateConfiguration(settings);

    public DateTimeOffset? CopyOf(string path) => SettingsFiles.CopyOf(path);

    public bool Restore(string path)
    {
        if (!SettingsFiles.Restore(path, Configuration)) return false;
        ConfigurationChanged?.Invoke(this, Configuration);
        return true;
    }

    public void Reset(string path)
    {
        SettingsFiles.Reset(path, Configuration);
        ConfigurationChanged?.Invoke(this, Configuration);
    }

    private PluginConfiguration? ReadBefore(string path)
    {
        try
        {
            return _xml.DeserializeFromFile(typeof(PluginConfiguration), path) as PluginConfiguration;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or System.Xml.XmlException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "YouTube";

    public override string Description => "Follow YouTube creators as per-user channels and search YouTube, played with yt-dlp on this server.";

    public override Guid Id => new("fc085f5e-2939-46ac-9323-a90c81d7d5bf");

    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new PluginPageInfo { Name = Name, EmbeddedResourcePath = "YouTube.config.html" },
        new PluginPageInfo { Name = "youtubeconfig.js", EmbeddedResourcePath = "YouTube.config.js" },
    ];
}

public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    private static PluginConfiguration Settings => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHostedService<DebugLogStartup>();   // first, so that the others' starts are logged
        serviceCollection.AddSingleton(s =>
        {
            var log = s.GetRequiredService<ILogger<PluginFolder>>();
            var folder = new PluginFolder(Path.Combine(s.GetRequiredService<IApplicationPaths>().DataPath, "youtube-plugin"),
                file => log.LogWarning("the file {File} is damaged ({Problem}): it is listed on the plugin's settings page", file.Path, file.Problem));
            OldLayout.Move(folder);   // before anything reads it
            return folder;
        });
        serviceCollection.AddSingleton<IKeptItems, LibraryKeptItems>();
        serviceCollection.AddSingleton(s =>
        {
            var sync = s.GetRequiredService<SyncService>();
            return new DamagedFiles(
                s.GetRequiredService<PluginFolder>(), s.GetRequiredService<UserStore>(), s.GetRequiredService<SearchStore>(),
                s.GetRequiredService<ProxyStore>(), s.GetRequiredService<CookieStore>(), s.GetRequiredService<DownloadStore>(),
                () => Plugin.Instance, sync.Wake, s.GetRequiredService<HistoryStore>());
        });
        serviceCollection.AddSingleton(s =>
        {
            var sync = s.GetRequiredService<SyncService>();
            var accounts = s.GetRequiredService<IUserManager>();
            return new Backup(
                s.GetRequiredService<PluginFolder>(), s.GetRequiredService<UserStore>(), s.GetRequiredService<SearchStore>(),
                s.GetRequiredService<ProxyStore>(), s.GetRequiredService<CookieStore>(), () => Plugin.Instance,
                () => accounts.GetUsers().Select(u => new ServerUser(u.Id, u.Username)).ToList(), sync.Wake);
        });
        // stream addresses may be signed with any key: only item ids have to stay as they were
        serviceCollection.AddSingleton(s => new Tickets(s.GetRequiredService<PluginFolder>().Secret() ?? RandomNumberGenerator.GetBytes(32)));
        serviceCollection.AddSingleton(s => new ItemSalt(s.GetRequiredService<PluginFolder>().Secret));

        serviceCollection.AddSingleton<Tools>();
        serviceCollection.AddSingleton(s => new ProxyStore(s.GetRequiredService<PluginFolder>()));
        serviceCollection.AddSingleton(s => new CookieStore(s.GetRequiredService<PluginFolder>()));
        serviceCollection.AddSingleton<IProxyCheck, ProxyCheck>();
        serviceCollection.AddSingleton<Failover>();
        serviceCollection.AddSingleton<IYtDlp, YtDlpClient>();
        serviceCollection.AddSingleton<UserStore>();
        serviceCollection.AddSingleton<CreatorFeeds>();
        serviceCollection.AddSingleton<SearchStore>();
        serviceCollection.AddSingleton<JellyfinSearchShelf>();
        serviceCollection.AddSingleton<ISearchShelf>(s => s.GetRequiredService<JellyfinSearchShelf>());
        serviceCollection.AddSingleton<IFolderShelf>(s => s.GetRequiredService<JellyfinSearchShelf>());
        serviceCollection.AddSingleton<HistoryStore>();
        serviceCollection.AddSingleton(s => new History(
            s.GetRequiredService<HistoryStore>(), s.GetRequiredService<VideoCatalog>(), s.GetRequiredService<UserStore>(),
            s.GetRequiredService<CreatorFeeds>(), s.GetRequiredService<SearchStore>(), s.GetRequiredService<DownloadStore>(),
            () => Math.Clamp(Settings.VideosPerCreator, 1, 200)));
        serviceCollection.AddSingleton<IPlayLog>(s => s.GetRequiredService<History>());
        serviceCollection.AddSingleton<FolderViews>();
        serviceCollection.AddSingleton<SortDefaults>();
        // YouTubeSearchProvider is not registered here: Jellyfin finds search providers by itself
        serviceCollection.AddSingleton(s => new SearchService(
            s.GetRequiredService<SearchStore>(), s.GetRequiredService<UserStore>(), s.GetRequiredService<CreatorFeeds>(),
            s.GetRequiredService<IYtDlp>(), s.GetRequiredService<ISearchShelf>(),
            // without the secret no item can be made, so there is nothing a search could show
            () => new SearchSettings(Settings.EnableSearch && s.GetRequiredService<ItemSalt>().Known,
                Math.Clamp(Settings.SearchResults, 1, 50), Math.Clamp(Settings.VideosPerCreator, 1, 200)),
            s.GetRequiredService<ILogger<SearchService>>()));

        serviceCollection.AddSingleton<DownloadStore>();
        serviceCollection.AddSingleton(s => new Downloader(
            s.GetRequiredService<IYtDlp>(), s.GetRequiredService<DownloadStore>(), s.GetRequiredService<ILogger<Downloader>>()));
        serviceCollection.AddSingleton<VideoCatalog>();

        serviceCollection.AddSingleton<PlaybackWatcher>();
        serviceCollection.AddHostedService(s => s.GetRequiredService<PlaybackWatcher>());
        serviceCollection.AddSingleton(s => new StreamService(
            s.GetRequiredService<IYtDlp>(),
            s.GetRequiredService<PlaybackWatcher>(),
            () => new StreamSettings(
                Math.Clamp(Settings.MaxHeight, 144, 4320), Math.Clamp(Settings.ReadAheadSeconds, 20, 600), Math.Clamp(Settings.ReadAheadSpeed, 1.0, 20.0),
                Settings.DirectPlay, Settings.SubtitleLanguages, Codecs.Chosen(Settings.CodecH264, Settings.CodecVp9, Settings.CodecAv1)),
            // redirects are followed by hand, so that only YouTube is ever fetched
            new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5) },
            s.GetRequiredService<ILogger<StreamService>>(),
            new Routing(s.GetRequiredService<ProxyStore>(), s.GetRequiredService<IProxyCheck>(), ProxyCheck.Handler)));

        serviceCollection.AddSingleton<IStreams>(s => s.GetRequiredService<StreamService>());
        serviceCollection.AddSingleton<IStreamInspector>(s => s.GetRequiredService<StreamService>());
        serviceCollection.AddSingleton<CheckStore>();
        serviceCollection.AddSingleton<Func<Guid, PlayPreferences>>(s =>
        {
            var users = s.GetRequiredService<UserStore>();
            return user =>
            {
                var own = users.Get(user).Preferences;
                var server = Settings;
                return new PlayPreferences(
                    Math.Clamp(own?.MinQuality ?? server.PreferredMinHeight, 144, 4320), own?.PreferDownload ?? server.PreferDownload,
                    server.AllowDownloads, Math.Clamp(server.MaxHeight, 144, 4320), server.DirectPlay,
                    Codecs.Chosen(server.CodecH264, server.CodecVp9, server.CodecAv1));
            };
        });
        serviceCollection.AddSingleton(s =>
        {
            var checks = s.GetRequiredService<CheckStore>();
            return new PlayPreparer(
                s.GetRequiredService<IStreams>(), s.GetRequiredService<Downloader>(), s.GetRequiredService<DownloadStore>(),
                s.GetRequiredService<Func<Guid, PlayPreferences>>(), s.GetRequiredService<ILogger<PlayPreparer>>(),
                (video, resolved, streamed) => checks.Learn(video, resolved,
                    streamed ? new FileTest(Codecs.Family(resolved.Video.Codec) ?? string.Empty, resolved.Quality ?? 0, true, null) : null,
                    DateTimeOffset.UtcNow),
                s.GetRequiredService<History>().Downloaded);
        });
        serviceCollection.AddSingleton<Func<CheckSettings>>(() => new CheckSettings(
            Settings.CheckVideos, TimeSpan.FromSeconds(Math.Clamp(Settings.CheckIntervalSeconds, 5, 3600)), Math.Clamp(Settings.VideosPerCreator, 1, 200)));
        serviceCollection.AddSingleton(s =>
        {
            var preferences = s.GetRequiredService<Func<Guid, PlayPreferences>>();
            return new VideoIndex(
                s.GetRequiredService<UserStore>(), s.GetRequiredService<CreatorFeeds>(), s.GetRequiredService<SearchStore>(), s.GetRequiredService<CheckStore>(),
                s.GetRequiredService<DownloadStore>(), s.GetRequiredService<Downloader>(),
                () => preferences(Guid.Empty),   // nobody's own settings: the server's
                s.GetRequiredService<Func<CheckSettings>>(), s.GetRequiredService<HistoryStore>());
        });
        serviceCollection.AddSingleton(s =>
        {
            var tools = s.GetRequiredService<Tools>();
            return new VideoChecker(
                s.GetRequiredService<CheckStore>(), s.GetRequiredService<IStreamInspector>(), s.GetRequiredService<UserStore>(), s.GetRequiredService<CreatorFeeds>(),
                s.GetRequiredService<Func<CheckSettings>>(),
                () => tools.YtDlpPath is not null, s.GetRequiredService<ILogger<VideoChecker>>());
        });
        serviceCollection.AddHostedService(s => s.GetRequiredService<VideoChecker>());

        serviceCollection.AddSingleton(s =>
        {
            var sync = s.GetRequiredService<SyncService>();
            return new MyLibrary(
                s.GetRequiredService<UserStore>(), s.GetRequiredService<CreatorFeeds>(), s.GetRequiredService<IYtDlp>(),
                new GoogleClient(new HttpClient { Timeout = TimeSpan.FromSeconds(20) }, GoogleAddresses.FromEnvironment()),
                () => Settings is { GoogleClientId.Length: > 0, GoogleClientSecret.Length: > 0 } c ? new GoogleApp(c.GoogleClientId.Trim(), c.GoogleClientSecret.Trim()) : null,
                () => Math.Clamp(Settings.MaxCreatorsPerUser, 1, 500),
                sync.Wake);
        });

        serviceCollection.AddSingleton<UserScoping>();
        serviceCollection.Configure<MvcOptions>(options =>
        {
            options.Filters.Add<ItemAccessFilter>();
            options.Filters.Add<PlaybackFilter>();
            options.Filters.Add<MediaInfoFilter>();
            options.Filters.Add<FolderFilter>();
            options.Filters.Add<FolderTypeFilter>();
        });
        serviceCollection.AddSingleton<IChannel, YouTubeChannel>();
        serviceCollection.AddSingleton<SyncService>();
        serviceCollection.AddHostedService(s => s.GetRequiredService<SyncService>());
        serviceCollection.AddScoped<IEventConsumer<UserCreatedEventArgs>, UserCreatedSync>();
        serviceCollection.AddHostedService<WebInjection>();
    }
}
