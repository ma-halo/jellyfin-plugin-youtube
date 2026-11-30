using System.Runtime.InteropServices;

namespace Jellyfin.Plugin.YouTube.YtDlp;

/// <summary>Which release file fits this server, and what its published checksum is. Pure.</summary>
public static class ToolAssets
{
    /// <summary>yt-dlp's self-contained build, or null when it publishes none for this system.</summary>
    public static string? YtDlp(OSPlatform os, Architecture arch, bool musl)
    {
        if (os == OSPlatform.Linux)
            return arch switch
            {
                Architecture.X64 => musl ? "yt-dlp_musllinux" : "yt-dlp_linux",
                Architecture.Arm64 => musl ? "yt-dlp_musllinux_aarch64" : "yt-dlp_linux_aarch64",
                _ => null,
            };
        if (os == OSPlatform.Windows) return arch switch { Architecture.X64 => "yt-dlp.exe", Architecture.Arm64 => "yt-dlp_arm64.exe", _ => null };
        return os == OSPlatform.OSX ? "yt-dlp_macos" : null;
    }

    /// <summary>Deno, the JavaScript runtime yt-dlp's YouTube support asks for. It publishes no musl build.</summary>
    public static string? Deno(OSPlatform os, Architecture arch, bool musl)
    {
        var cpu = arch switch { Architecture.X64 => "x86_64", Architecture.Arm64 => "aarch64", _ => null };
        if (cpu is null) return null;
        if (os == OSPlatform.Linux) return musl ? null : $"deno-{cpu}-unknown-linux-gnu.zip";
        if (os == OSPlatform.Windows) return $"deno-{cpu}-pc-windows-msvc.zip";
        return os == OSPlatform.OSX ? $"deno-{cpu}-apple-darwin.zip" : null;
    }

    /// <summary>The SHA-256 of <paramref name="file"/> in a <c>sha256sum</c> listing ("hash  name" per line).</summary>
    public static string? Checksum(string listing, string file)
    {
        foreach (var line in listing.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts is [var hash, var name] && name.TrimStart('*') == file && hash.Length == 64 && hash.All(char.IsAsciiHexDigit))
                return hash.ToLowerInvariant();
        }

        return null;
    }
}
