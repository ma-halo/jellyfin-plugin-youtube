using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.YouTube;

/// <summary>A plugin as the server knows it: what the check of our requirements looks at.</summary>
public sealed record InstalledPlugin(Guid Id, Version Version, PluginStatus Status);

/// <summary>
/// How one required plugin stands. <c>State</c>: <c>ok</c>, <c>missing</c> (not installed), <c>inactive</c> (installed,
/// but <c>Status</c> says why it does not run) or <c>unregistered</c> (it runs, but did not take our script).
/// </summary>
public sealed record WebRequirement(string Name, string Purpose, string Repository, string State, string? Version, string? Status);

/// <summary>The plugins that put our scripts into Jellyfin Web, and whether each of them took ours when the server started.</summary>
public sealed class WebPlugins
{
    public static readonly Guid FileTransformation = new("5e87cc92-571a-4d8d-8d98-d2d4147f9f90");
    public static readonly Guid JavaScriptInjector = new("f5a34f7b-2e8a-4e6a-a722-3a216a81b374");

    /// <summary>The YouTube entry in a user's settings, and what the web page shows on our videos.</summary>
    public bool AccountRegistered { get; set; }

    /// <summary>The hints for the people let in.</summary>
    public bool HintRegistered { get; set; }

    public static IEnumerable<InstalledPlugin> Installed(IPluginManager plugins)
        => plugins.Plugins.Select(p => new InstalledPlugin(p.Id, p.Version, p.Manifest.Status));

    public IReadOnlyList<WebRequirement> Check(IEnumerable<InstalledPlugin> installed)
    {
        var all = installed.ToList();
        return
        [
            Requirement(all, FileTransformation, AccountRegistered, "File Transformation",
                "Adds the YouTube entry to each user's settings, where creators are followed.",
                "https://www.iamparadox.dev/jellyfin/plugins/manifest.json"),
            Requirement(all, JavaScriptInjector, HintRegistered, "JavaScript Injector",
                "Tells a user who follows nobody where to follow creators.",
                "https://raw.githubusercontent.com/n00bcodr/jellyfin-plugins/main/manifest.json"),
        ];
    }

    private static WebRequirement Requirement(
        List<InstalledPlugin> installed, Guid id, bool registered, string name, string purpose, string repository)
    {
        // after an update the older version stays listed beside the one that runs
        var found = installed.Where(p => p.Id == id)
            .OrderByDescending(p => p.Status == PluginStatus.Active).ThenByDescending(p => p.Version)
            .FirstOrDefault();
        var state = found is null ? "missing" : found.Status != PluginStatus.Active ? "inactive" : registered ? "ok" : "unregistered";
        return new WebRequirement(name, purpose, repository, state, found?.Version.ToString(), found?.Status.ToString());
    }
}
