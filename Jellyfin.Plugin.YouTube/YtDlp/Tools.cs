using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Jellyfin.Plugin.YouTube.Diagnostics;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.YouTube.YtDlp;

public sealed record ToolState(string? Path, string? Version, bool Installed);

public sealed class ToolError(string message) : Exception(message);

/// <summary>
/// Where yt-dlp and Deno are, and downloading them from their GitHub releases, checked against the published SHA-256.
/// Looked for in this order: the <c>YTPLUGIN_YTDLP</c> environment variable, the copy installed here, the system's
/// PATH. There is deliberately no setting for the path: whoever could change settings could run any program.
/// </summary>
public sealed class Tools(IApplicationPaths paths, IHttpClientFactory http, ILogger<Tools> logger) : IDisposable
{
    private const string YtDlpReleases = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    private const string DenoReleases = "https://github.com/denoland/deno/releases/latest/download/";
    private const long MaxDownload = 300_000_000;
    private readonly SemaphoreSlim _installing = new(1, 1);

    private string Folder => Path.Combine(paths.DataPath, "youtube-plugin", "bin");

    private static string Executable(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    private string Managed(string name) => Path.Combine(Folder, Executable(name));

    private static string? OnPath(string name) => (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(folder => Path.Combine(folder, Executable(name))).FirstOrDefault(File.Exists);

    public string? YtDlpPath => Environment.GetEnvironmentVariable("YTPLUGIN_YTDLP") is { Length: > 0 } set ? set
        : File.Exists(Managed("yt-dlp")) ? Managed("yt-dlp") : OnPath("yt-dlp");

    public string? DenoPath => File.Exists(Managed("deno")) ? Managed("deno") : OnPath("deno");

    public bool Installing => _installing.CurrentCount == 0;

    public async Task<ToolState> StateAsync(string? path, CancellationToken cancellationToken)
    {
        if (path is null) return new ToolState(null, null, false);
        string? version = null;
        try
        {
            var result = await Processes.RunAsync(path, ["--version"], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            if (result.ExitCode == 0) version = result.Output.Split('\n')[0].Trim();
        }
        catch (Exception exception) when (exception is ToolError or System.ComponentModel.Win32Exception)
        {
            logger.LogWarning("{Path} could not be run: {Reason}", path, exception.Message);
        }

        return new ToolState(path, version, path.StartsWith(Folder, StringComparison.Ordinal));
    }

    /// <summary>Downloads yt-dlp and Deno, or newer versions of them. Files already current are not fetched again.</summary>
    public async Task InstallAsync(CancellationToken cancellationToken)
    {
        await _installing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var os = OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux;
            var arch = RuntimeInformation.OSArchitecture;
            var musl = RuntimeInformation.RuntimeIdentifier.Contains("musl", StringComparison.Ordinal);
            Directory.CreateDirectory(Folder);

            var asset = ToolAssets.YtDlp(os, arch, musl) ?? throw new ToolError("yt-dlp publishes no build for this system: install it yourself");
            var sums = await TextAsync(YtDlpReleases + "SHA2-256SUMS", cancellationToken).ConfigureAwait(false);
            var expected = ToolAssets.Checksum(sums, asset) ?? throw new ToolError("yt-dlp's release lists no checksum for " + asset);
            var target = Managed("yt-dlp");
            if (!File.Exists(target) || await HashAsync(target, cancellationToken).ConfigureAwait(false) != expected)
            {
                var downloaded = await DownloadAsync(YtDlpReleases + asset, expected, cancellationToken).ConfigureAwait(false);
                Place(downloaded, target);
                logger.LogInformation("installed yt-dlp");
                DebugLog.Write("tools", "installed yt-dlp");
            }

            if (ToolAssets.Deno(os, arch, musl) is not { } zip) return;
            expected = ToolAssets.Checksum(await TextAsync(DenoReleases + zip + ".sha256sum", cancellationToken).ConfigureAwait(false), zip)
                ?? throw new ToolError("Deno's release lists no checksum for " + zip);
            var marker = Path.Combine(Folder, "deno.sha256");   // of the archive the installed copy came from
            if (File.Exists(Managed("deno")) && File.Exists(marker) && await File.ReadAllTextAsync(marker, cancellationToken).ConfigureAwait(false) == expected) return;
            var archive = await DownloadAsync(DenoReleases + zip, expected, cancellationToken).ConfigureAwait(false);
            var unpacked = Path.Combine(Folder, ".deno.new");
            try
            {
                using (var opened = ZipFile.OpenRead(archive))
                {
                    var entry = opened.GetEntry(Executable("deno")) ?? throw new ToolError("Deno's archive holds no program");
                    entry.ExtractToFile(unpacked, overwrite: true);
                }

                Place(unpacked, Managed("deno"));
                await File.WriteAllTextAsync(marker, expected, cancellationToken).ConfigureAwait(false);
                logger.LogInformation("installed Deno");
                DebugLog.Write("tools", "installed Deno");
            }
            finally
            {
                File.Delete(archive);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new ToolError("the download failed: " + exception.Message);
        }
        finally
        {
            _installing.Release();
        }
    }

    private static void Place(string file, string target)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        File.Move(file, target, overwrite: true);
    }

    private HttpClient Client()
    {
        var client = http.CreateClient(NamedClient.Default);
        client.Timeout = TimeSpan.FromMinutes(10);
        return client;
    }

    private async Task<string> TextAsync(string url, CancellationToken cancellationToken)
    {
        using var client = Client();
        client.MaxResponseContentBufferSize = 1_000_000;
        return await client.GetStringAsync(new Uri(url), cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> DownloadAsync(string url, string sha256, CancellationToken cancellationToken)
    {
        var file = Path.Combine(Folder, ".download-" + Guid.NewGuid().ToString("N"));
        var keep = false;
        try
        {
            using var client = Client();
            using var response = await client.GetAsync(new Uri(url), HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxDownload) throw new ToolError("the download is unexpectedly large");
            using (var to = File.Create(file))
            {
                await response.Content.CopyToAsync(to, cancellationToken).ConfigureAwait(false);
            }

            if (await HashAsync(file, cancellationToken).ConfigureAwait(false) != sha256)
                throw new ToolError("the download does not match its published checksum (a release may be in progress: try again)");
            keep = true;
            return file;
        }
        finally
        {
            if (!keep) File.Delete(file);
        }
    }

    private static async Task<string> HashAsync(string file, CancellationToken cancellationToken)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    public void Dispose() => _installing.Dispose();
}
