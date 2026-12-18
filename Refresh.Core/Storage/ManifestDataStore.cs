using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json;
using Bunkum.Core.Storage;
using NotEnoughLogs;
using Refresh.Common;
using Refresh.Common.Verification;
using Refresh.Core.Configuration;
using JsonException = System.Text.Json.JsonException;
using JsonProperty = System.Text.Json.JsonProperty;

namespace Refresh.Core.Storage;

/// <summary>
/// LBP3 Reimagined: serves the resources listed in a read-only manifest (the project's "FOR PS4/manifest.json")
/// in front of another data store, so the existing resource route (<c>r/{hash}</c>) returns them.
/// </summary>
/// <remarks>
/// A listed SHA1 is served only when a file named by it (with or without an extension) is found in the
/// manifest's folder or below, and that file's SHA1 is its name; the file is checked again on every read.
/// The manifest is reloaded, debounced, when it changes (its writer replaces it by renaming manifest.json.tmp),
/// and also polled in case a change notification is missed. A missing manifest serves nothing; an empty or
/// unreadable one keeps what was served before. Nothing is ever written to the manifest's folder: writes and
/// everything not listed go to the inner store.
/// </remarks>
public sealed class ManifestDataStore : IDataStore, IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    private readonly IDataStore _inner;
    private readonly Logger? _logger;
    private readonly string _manifestPath;
    private readonly string _root;
    private readonly int _debounceMilliseconds;

    private readonly FileSystemWatcher? _watcher;
    private readonly Timer _debounce;
    private readonly Timer _poll;
    private readonly Lock _reloadLock = new();

    private volatile ManifestSnapshot _snapshot = ManifestSnapshot.Empty;
    private (bool exists, DateTime written, long length) _loadedStamp;
    private bool _disposed;

    public ManifestDataStore(ReimaginedConfig config, IDataStore inner, Logger? logger = null, bool watch = true)
    {
        this._inner = inner;
        this._logger = logger;
        this._manifestPath = Path.GetFullPath(config.ManifestPath);
        this._root = Path.GetDirectoryName(this._manifestPath)!;
        this._debounceMilliseconds = Math.Max(0, config.ManifestReloadDebounceMilliseconds);

        this._debounce = new Timer(_ => this.Reload(), null, Timeout.Infinite, Timeout.Infinite);
        this._poll = new Timer(_ => this.ReloadIfStampChanged(), null, Timeout.Infinite, Timeout.Infinite);

        this.Reload();

        if (!watch)
            return;

        if (Directory.Exists(this._root))
        {
            this._watcher = new FileSystemWatcher(this._root)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            this._watcher.Changed += this.OnFileEvent;
            this._watcher.Created += this.OnFileEvent;
            this._watcher.Deleted += this.OnFileEvent;
            this._watcher.Renamed += this.OnFileEvent;
            this._watcher.Error += (_, _) => this.ScheduleReload();
            this._watcher.EnableRaisingEvents = true;
        }
        else
        {
            this.Log(LogLevel.Warning, "The manifest's folder {0} doesn't exist; it will be polled for.", this._root);
        }

        this._poll.Change(PollInterval, PollInterval);
    }

    /// <summary>What is being served now.</summary>
    public ManifestSnapshot Snapshot => this._snapshot;

    /// <summary>
    /// The manifest's giveaway level (its <c>giveaway_level</c> SHA1), when that file is being served. A hook for
    /// pinning it to the featured list later.
    /// </summary>
    public string? GiveawayLevel => this._snapshot.GiveawayLevel;

    /// <summary>Raised after each reload that changed the snapshot.</summary>
    public event Action<ManifestSnapshot>? Reloaded;

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        if (this.IsManifest(e.FullPath) || (e is RenamedEventArgs r && this.IsManifest(r.OldFullPath)))
            this.ScheduleReload();
    }

    private bool IsManifest(string? path) =>
        path != null && string.Equals(Path.GetFullPath(path), this._manifestPath, StringComparison.OrdinalIgnoreCase);

    private void ScheduleReload()
    {
        if (this._disposed) return;
        try
        {
            this._debounce.Change(this._debounceMilliseconds, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
            // Shutting down.
        }
    }

    private (bool exists, DateTime written, long length) GetStamp()
    {
        FileInfo info = new(this._manifestPath);
        return info.Exists ? (true, info.LastWriteTimeUtc, info.Length) : (false, default, 0);
    }

    private void ReloadIfStampChanged()
    {
        if (this.GetStamp() != this._loadedStamp)
            this.Reload();
    }

    /// <summary>Reads the manifest again now. Called by the watcher; public for tools and tests.</summary>
    public void Reload()
    {
        if (this._disposed) return;

        lock (this._reloadLock)
        {
            try
            {
                this.ReloadLocked();
            }
            catch (Exception ex)
            {
                this.Log(LogLevel.Error, "Reading the manifest failed; still serving the previous one: {0}", ex.Message);
            }
        }
    }

    private void ReloadLocked()
    {
        (bool exists, DateTime written, long length) stamp = this.GetStamp();

        if (!stamp.exists)
        {
            this._loadedStamp = stamp;
            if (this._snapshot.Resources.Count > 0 || this._snapshot.GiveawayLevel != null)
                this.Log(LogLevel.Warning, "{0} is gone; no manifest resources are served.", this._manifestPath);
            this.Publish(ManifestSnapshot.Empty);
            return;
        }

        string? text = ReadShared(this._manifestPath);
        if (string.IsNullOrWhiteSpace(text))
        {
            // Most likely caught mid-write; the rename that finishes it brings another event.
            this.Log(LogLevel.Warning, "{0} is empty; still serving the previous manifest.", this._manifestPath);
            return;
        }

        HashSet<string> listed = new(StringComparer.Ordinal);
        Dictionary<string, string> declaredFiles = new(StringComparer.Ordinal);
        string? giveaway;
        string? generatedAt = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });

            CollectHashes(document.RootElement, listed);
            this.CollectDeclaredFiles(document.RootElement, declaredFiles);
            giveaway = ReadGiveaway(document.RootElement);
            if (giveaway != null)
                listed.Add(giveaway);

            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("generated_at", out JsonElement generated) &&
                generated.ValueKind == JsonValueKind.String)
                generatedAt = generated.GetString();
        }
        catch (JsonException ex)
        {
            this.Log(LogLevel.Warning, "{0} isn't valid JSON ({1}); still serving the previous manifest.", this._manifestPath, ex.Message);
            return;
        }

        Dictionary<string, string> candidates = this.FindCandidateFiles(listed);
        // Items whose file isn't named by its hash (e.g. levels/sticker_giveaway.bin) declare it in "file".
        foreach ((string hash, string path) in declaredFiles)
            candidates.TryAdd(hash, path);
        Dictionary<string, ManifestResource> served = new(StringComparer.Ordinal);
        foreach (string hash in listed)
        {
            if (!candidates.TryGetValue(hash, out string? path))
            {
                this.Log(LogLevel.Warning, "Manifest lists {0}, but no file by that name is in {1}.", hash, this._root);
                continue;
            }

            byte[]? data = TryReadAll(path);
            if (data == null || !HashMatches(data, hash))
            {
                this.Log(LogLevel.Warning, "{0} doesn't hash to its name; not serving it.", path);
                continue;
            }

            served[hash] = new ManifestResource(hash, path, data.LongLength);
        }

        if (giveaway != null && !served.ContainsKey(giveaway))
            giveaway = null;

        this._loadedStamp = stamp;
        this.Publish(new ManifestSnapshot(served.ToFrozenDictionary(StringComparer.Ordinal), giveaway, generatedAt, listed.Count));
        this.Log(LogLevel.Info, "Manifest loaded: serving {0} of {1} listed resources (giveaway level: {2}).",
            served.Count, listed.Count, giveaway ?? "none");
    }

    private void Publish(ManifestSnapshot next)
    {
        ManifestSnapshot previous = this._snapshot;
        this._snapshot = next;
        if (!ReferenceEquals(previous, next))
            this.Reloaded?.Invoke(next);
    }

    /// <summary>Files under the manifest's folder named by one of <paramref name="wanted"/>, with or without an extension.</summary>
    private Dictionary<string, string> FindCandidateFiles(HashSet<string> wanted)
    {
        Dictionary<string, string> found = new(StringComparer.Ordinal);
        if (wanted.Count == 0 || !Directory.Exists(this._root))
            return found;

        EnumerationOptions options = new()
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
        };

        foreach (string path in Directory.EnumerateFiles(this._root, "*", options))
        {
            string name = Path.GetFileName(path);
            if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                continue;

            string stem = name.Length >= 40 ? name[..40].ToLowerInvariant() : string.Empty;
            bool namedByHash = name.Length == 40 || (name.Length > 41 && name[40] == '.');
            if (namedByHash && wanted.Contains(stem))
                found.TryAdd(stem, path);
        }

        return found;
    }

    /// <summary>
    /// For manifest items with a "file" path (relative to the manifest's folder) and exactly one hash,
    /// maps that hash to the file. Paths that leave the manifest's folder are ignored.
    /// </summary>
    private void CollectDeclaredFiles(JsonElement element, Dictionary<string, string> into)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("file", out JsonElement file) && file.ValueKind == JsonValueKind.String)
                {
                    HashSet<string> hashes = new(StringComparer.Ordinal);
                    foreach (JsonProperty property in element.EnumerateObject())
                        if (property.Value.ValueKind == JsonValueKind.String && IsHashProperty(property.Name))
                        {
                            string? value = NormalizeHash(property.Value.GetString());
                            if (value != null)
                                hashes.Add(value);
                        }

                    string? full = this.ResolveUnderRoot(file.GetString());
                    if (hashes.Count == 1 && full != null)
                        into.TryAdd(hashes.First(), full);
                }

                foreach (JsonProperty property in element.EnumerateObject())
                    if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        this.CollectDeclaredFiles(property.Value, into);
                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                    this.CollectDeclaredFiles(item, into);
                break;
        }
    }

    private string? ResolveUnderRoot(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
            return null;

        string root = Path.GetFullPath(this._root);
        string full = Path.GetFullPath(Path.Combine(root, relative));
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && File.Exists(full) ? full : null;
    }

    private static void CollectHashes(JsonElement element, HashSet<string> into)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String && IsHashProperty(property.Name))
                    {
                        string? value = NormalizeHash(property.Value.GetString());
                        if (value != null)
                            into.Add(value);
                    }
                    else
                    {
                        CollectHashes(property.Value, into);
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                    CollectHashes(item, into);
                break;
        }
    }

    private static bool IsHashProperty(string name) =>
        name.Equals("sha1", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("hash", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("_sha1", StringComparison.OrdinalIgnoreCase);

    /// <summary><c>giveaway_level</c> as a SHA1, or an object holding one (<c>bin_sha1</c> first).</summary>
    private static string? ReadGiveaway(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("giveaway_level", out JsonElement giveaway))
            return null;

        if (giveaway.ValueKind == JsonValueKind.String)
            return NormalizeHash(giveaway.GetString());

        if (giveaway.ValueKind != JsonValueKind.Object)
            return null;

        foreach (string name in (string[])["bin_sha1", "sha1", "hash"])
        {
            if (giveaway.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
                return NormalizeHash(value.GetString());
        }

        return null;
    }

    private static string? NormalizeHash(string? value)
    {
        if (value == null) return null;
        value = value.Trim().ToLowerInvariant();
        return value.Length == 40 && CommonPatterns.Sha1Regex().IsMatch(value) ? value : null;
    }

    private static bool HashMatches(ReadOnlySpan<byte> data, string hash) =>
        Convert.ToHexString(SHA1.HashData(data)).Equals(hash, StringComparison.OrdinalIgnoreCase);

    private static string? ReadShared(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using StreamReader reader = new(stream);
                return reader.ReadToEnd();
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static byte[]? TryReadAll(string path)
    {
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] data = new byte[stream.Length];
            stream.ReadExactly(data);
            return data;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Log(LogLevel level, string format, params object[] args)
    {
        if (this._logger == null) return;
        switch (level)
        {
            case LogLevel.Error:
                this._logger.LogError(RefreshContext.ReimaginedManifest, format, args);
                break;
            case LogLevel.Warning:
                this._logger.LogWarning(RefreshContext.ReimaginedManifest, format, args);
                break;
            default:
                this._logger.LogInfo(RefreshContext.ReimaginedManifest, format, args);
                break;
        }
    }

    /// <summary>The listed file's bytes, checked against its hash, or null to fall through to the inner store.</summary>
    private byte[]? TryGetListed(string key)
    {
        if (key.Length != 40) return null;
        string hash = key.ToLowerInvariant();
        if (!this._snapshot.Resources.TryGetValue(hash, out ManifestResource? resource))
            return null;

        byte[]? data = TryReadAll(resource.Path);
        if (data != null && HashMatches(data, hash))
            return data;

        this.Log(LogLevel.Warning, "{0} changed or went away since the manifest was read; not serving it.", resource.Path);
        this.ScheduleReload();
        return null;
    }

    private bool IsListed(string key) =>
        key.Length == 40 && this._snapshot.Resources.ContainsKey(key.ToLowerInvariant());

    public bool ExistsInStore(string key) => this.IsListed(key) || this._inner.ExistsInStore(key);

    public byte[] GetDataFromStore(string key) => this.TryGetListed(key) ?? this._inner.GetDataFromStore(key);

    public Stream GetStreamFromStore(string key)
    {
        byte[]? data = this.TryGetListed(key);
        return data != null ? new MemoryStream(data, false) : this._inner.GetStreamFromStore(key);
    }

    // Manifest resources aren't imported as uploaded assets; only the inner store's keys are listed.
    public string[] GetKeysFromStore() => this._inner.GetKeysFromStore();

    public bool WriteToStore(string key, byte[] data) => this._inner.WriteToStore(key, data);
    public bool RemoveFromStore(string key) => this._inner.RemoveFromStore(key);
    public bool WriteToStoreFromStream(string key, Stream data) => this._inner.WriteToStoreFromStream(key, data);
    public Stream OpenWriteStream(string key) => this._inner.OpenWriteStream(key);

    public void Dispose()
    {
        if (this._disposed) return;
        this._disposed = true;
        this._watcher?.Dispose();
        this._debounce.Dispose();
        this._poll.Dispose();
    }
}

public sealed record ManifestResource(string Sha1, string Path, long Size);

public sealed record ManifestSnapshot(
    FrozenDictionary<string, ManifestResource> Resources,
    string? GiveawayLevel,
    string? GeneratedAt,
    int ListedCount)
{
    public static readonly ManifestSnapshot Empty = new(FrozenDictionary<string, ManifestResource>.Empty, null, null, 0);
}
