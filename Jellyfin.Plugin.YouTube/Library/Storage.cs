using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Jellyfin.Plugin.YouTube.Account;
using Jellyfin.Plugin.YouTube.Diagnostics;

namespace Jellyfin.Plugin.YouTube.Library;

/// <summary>A file that does not hold what it should. It is left as it is until an administrator deletes it.</summary>
public sealed record DamagedFile(string Path, string Problem);

/// <summary>
/// Where the plugin keeps what it knows: <c>&lt;Jellyfin data&gt;/youtube-plugin</c>. Each thing has a file of its own
/// (a proxy, a cookie set, a group of settings, each part of a user's data), so that a damaged file costs that thing
/// and nothing else.
/// </summary>
public sealed class PluginFolder(string root, Action<DamagedFile>? damaged = null)
{
    private readonly Lock _making = new();
    private readonly ConcurrentDictionary<string, string> _damaged = new(StringComparer.Ordinal);
    // how to tell whether some content would do for a file, learned when it is read
    private readonly ConcurrentDictionary<string, Func<byte[], bool>> _sound = new(StringComparer.Ordinal);
    private byte[]? _secret;

    public string Root { get; } = root;

    public string Settings => Path.Combine(Root, "settings");

    public string Users => Path.Combine(Root, "users");

    public string UserFolder(Guid user) => Path.Combine(Users, user.ToString("N"));

    public string Feeds => Path.Combine(Root, "feeds");

    public string Downloads => Path.Combine(Root, "downloads");

    public string Checks => Path.Combine(Root, "checks");

    public string Proxies => Path.Combine(Root, "proxies");

    public string Cookies => Path.Combine(Root, "cookies");

    // where things were before each had its own file (see OldLayout)
    public string OldSearches => Path.Combine(Root, "search");

    public string OldProxies => Path.Combine(Root, "proxies.json");

    public string OldCookies => Path.Combine(Root, "cookies.json");

    public string SecretFile => Path.Combine(Root, "secret");

    /// <summary>The secret again, followed by its checksum.</summary>
    public string SecretCopy => Path.Combine(Root, "secret.copy");

    /// <summary>
    /// The server's own secret, made on first use: item ids and stream addresses are signed with it. It is kept twice,
    /// and either file is restored from the other. Null when both are damaged: a new one is not made unasked, as it
    /// would give every item another id.
    /// </summary>
    public byte[]? Secret()
    {
        lock (_making)
        {
            if (_secret is not null) return _secret;
            var main = Bytes(SecretFile) is { Length: 32 } own ? own : null;
            var copy = Bytes(SecretCopy) is { Length: 64 } both && SHA256.HashData(both.AsSpan(0, 32)).AsSpan().SequenceEqual(both.AsSpan(32))
                ? both[..32]
                : null;
            // the copy proves itself, the other cannot: where they differ, the copy is right
            var secret = copy ?? main;
            if (secret is null)
            {
                if (File.Exists(SecretFile) || File.Exists(SecretCopy))
                {
                    MarkDamaged(File.Exists(SecretFile) ? SecretFile : SecretCopy, "neither it nor its copy can be used");
                    return null;
                }

                secret = RandomNumberGenerator.GetBytes(32);
            }

            if (copy is not null && File.Exists(SecretFile) && main?.AsSpan().SequenceEqual(copy) != true)
                DebugLog.Write("files", "the secret was damaged: restored from its copy");
            if (main?.AsSpan().SequenceEqual(secret) != true) TryWrite(SecretFile, secret);
            if (copy is null) TryWrite(SecretCopy, [.. secret, .. SHA256.HashData(secret)]);
            _damaged.TryRemove(SecretFile, out _);
            _damaged.TryRemove(SecretCopy, out _);
            return _secret = secret;
        }
    }

    /// <summary>Takes up a secret from a backup: item ids are then made with it.</summary>
    public void SetSecret(byte[] secret)
    {
        if (secret.Length != 32) throw new ArgumentException("a secret is 32 bytes", nameof(secret));
        lock (_making)
        {
            Write(SecretFile, secret);
            Write(SecretCopy, [.. secret, .. SHA256.HashData(secret)]);
            _damaged.TryRemove(SecretFile, out _);
            _damaged.TryRemove(SecretCopy, out _);
            _secret = [.. secret];
        }
    }

    /// <summary>Gives up both damaged files and makes a new secret.</summary>
    public void NewSecret()
    {
        lock (_making)
        {
            Delete(SecretFile);
            Delete(SecretCopy);
            _secret = null;
        }

        Secret();
    }

    private static byte[]? Bytes(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // a spare that cannot be written must not stop what it is a spare of
    private static void TryWrite(string path, byte[] content)
    {
        try
        {
            Write(path, content);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write("files", $"{path} could not be written: {error.Message}");
        }
    }

    // ── files that cannot be fetched again each have a spare copy, "<file>.copy" ──

    private static string CopyFile(string path) => path + ".copy";

    /// <summary><see cref="Load"/> for a file that is saved with <see cref="Keep"/>: what it holds is also kept in its copy.</summary>
    public T? LoadKept<T>(string path, Func<T, bool>? sound = null)
        where T : class
    {
        _sound[path] = content => Sound(content, sound);
        var value = Load(path, sound);
        // what is there and good is what the copy should hold, however it got there
        if (value is not null && Bytes(path) is { } content && Bytes(CopyFile(path))?.AsSpan().SequenceEqual(content) != true)
            TryWrite(CopyFile(path), content);
        return value;
    }

    private static bool Sound<T>(byte[] content, Func<T, bool>? sound)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(content) is { } value && sound?.Invoke(value) != false;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>When the copy a damaged file can be restored from was saved; null when there is none that would do.</summary>
    public DateTimeOffset? CopyOf(string path)
        => IsDamaged(path) && _sound.TryGetValue(path, out var sound) && Bytes(CopyFile(path)) is { } content && sound(content)
            ? File.GetLastWriteTimeUtc(CopyFile(path))
            : null;

    /// <summary>Puts the copy in a damaged file's place; false when there is no copy that would do.</summary>
    public bool Restore(string path)
    {
        if (CopyOf(path) is null) return false;
        Write(path, File.ReadAllBytes(CopyFile(path)));
        _damaged.TryRemove(path, out _);
        return true;
    }

    /// <summary>
    /// What a file holds. Null when there is none, and when it cannot be read or is not <paramref name="sound"/>: it
    /// is then noted as damaged.
    /// </summary>
    public T? Load<T>(string path, Func<T, bool>? sound = null)
        where T : class
    {
        try
        {
            if (File.Exists(path))
            {
                if (JsonSerializer.Deserialize<T>(File.ReadAllBytes(path)) is { } value && sound?.Invoke(value) != false)
                {
                    _damaged.TryRemove(path, out _);
                    return value;
                }

                MarkDamaged(path, "it does not hold what it should");
                return null;
            }
        }
        catch (JsonException error)
        {
            MarkDamaged(path, error.LineNumber is { } line ? $"it is not valid (line {line + 1})" : "it is not valid");
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            MarkDamaged(path, "it cannot be read: " + error.Message);
            return null;
        }

        _damaged.TryRemove(path, out _);
        return null;
    }

    /// <summary>For what can be fetched again: a damaged file is removed, and so made anew.</summary>
    public T? LoadCache<T>(string path, Func<T, bool>? sound = null)
        where T : class
    {
        var value = Load(path, sound);
        if (value is null && IsDamaged(path)) Delete(path);
        return value;
    }

    public void MarkDamaged(string path, string problem)
    {
        if (!_damaged.TryAdd(path, problem)) return;
        DebugLog.Write("files", $"{path} is damaged: {problem}");
        damaged?.Invoke(new DamagedFile(path, problem));
    }

    public bool IsDamaged(string path) => _damaged.ContainsKey(path) && File.Exists(path);

    /// <summary>The damaged files met so far that are still there.</summary>
    public IReadOnlyList<DamagedFile> Damaged
        => _damaged.Where(d => File.Exists(d.Key)).Select(d => new DamagedFile(d.Key, d.Value)).OrderBy(d => d.Path, StringComparer.Ordinal).ToList();

    /// <summary>
    /// Saves a file and its copy, unless that would overwrite a damaged file, which somebody may still want to look into.
    /// </summary>
    public void Keep<T>(string path, T value)
    {
        if (IsDamaged(path))
            throw new Refusal(409, "that is stored in a damaged file: an administrator has to restore or delete it first, on the plugin's settings page");
        var content = JsonSerializer.SerializeToUtf8Bytes(value);
        if (Bytes(path)?.AsSpan().SequenceEqual(content) != true) Write(path, content);
        if (Bytes(CopyFile(path))?.AsSpan().SequenceEqual(content) != true) TryWrite(CopyFile(path), content);
    }

    /// <summary>Removes a file, and its copy with it: nothing of what it held stays behind.</summary>
    public void Delete(string path)
    {
        if (!Directory.Exists(Path.GetDirectoryName(path))) return;
        File.Delete(path);
        File.Delete(CopyFile(path));
        _damaged.TryRemove(path, out _);
    }

    /// <summary>Removes a folder that has become empty.</summary>
    public static void Tidy(string folder)
    {
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }

    /// <summary>
    /// Written whole or not at all, and readable by the server's account only. The new content is on the disk before it
    /// takes the old one's place, so a power cut leaves one of the two and never an empty file.
    /// </summary>
    public static void Write(string path, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".new";
        File.Delete(temporary);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var file = new FileStream(temporary, options))
        {
            file.Write(content);
            file.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }

    public static void Save<T>(string path, T value) => Write(path, JsonSerializer.SerializeToUtf8Bytes(value));
}
