using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Bunkum.Core.Storage;
using JetBrains.Annotations;
using Refresh.Common.Verification;
using Refresh.Core.Configuration;
using Refresh.Core.Metrics;
using Refresh.Database.Models.Assets;

namespace Refresh.Core.Storage;

public class DryDataStore : IDataStore
{
    private readonly DryArchiveConfig _config;

    private const string WriteError = $"{nameof(DryDataStore)} is an archive, and cannot be written to.";

    // LBPPC: files missing from Location are fetched from RemoteUrls (mirrors of the archive) and kept in
    // Location, so the archive doesn't have to be stored whole. A hash no mirror has is not asked for again
    // for a while: new uploads are checked against this store too.
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly TimeSpan MissFor = TimeSpan.FromMinutes(30);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _misses = new();
    private readonly ConcurrentDictionary<string, Lazy<bool>> _fetching = new();

    public DryDataStore(DryArchiveConfig config)
    {
        this._config = config;
    }

    private readonly ThreadLocal<Stopwatch> _sw = new(() => new Stopwatch());

    [Pure]
    private string? GetPath(ReadOnlySpan<char> hash)
    {
        if (!CommonPatterns.Sha1Regex().IsMatch(hash))
            return null;

        StringBuilder builder = new();

        // /var/dry
        builder.Append(this._config.Location);

        // /var/dry/
        if (!this._config.Location.EndsWith('/'))
            builder.Append('/');

        // /var/dry/dry23r0/
        if (this._config.UseFolderNames)
        {
            builder.Append("dry23r");
            builder.Append(hash[0]);
            builder.Append('/');
        }

        // /var/dry/dry23r0/01/
        builder.Append(hash.Slice(0, 2));
        builder.Append('/');

        // /var/dry/dry23r0/01/02/
        builder.Append(hash.Slice(2, 2));
        builder.Append('/');

        // /var/dry/dry2er0/01/02/010220123644c8e53d4054bf0d30d0e2bd0786ff8
        builder.Append(hash);

        return builder.ToString();
    }

    /// <summary>
    /// Fetches a file from the first mirror that has it, checks it is the file the hash names, and keeps it
    /// at its path. One fetch per hash at a time; false if no mirror has it.
    /// </summary>
    private bool Fetch(string key, string path)
    {
        if (this._config.RemoteUrls.Count == 0)
            return false;
        if (this._misses.TryGetValue(key, out DateTimeOffset missed) && DateTimeOffset.UtcNow - missed < MissFor)
            return false;

        Lazy<bool> fetch = this._fetching.GetOrAdd(key, _ => new Lazy<bool>(() => this.FetchNow(key, path)));
        try
        {
            return fetch.Value;
        }
        finally
        {
            this._fetching.TryRemove(key, out _);
        }
    }

    private bool FetchNow(string key, string path)
    {
        string hash = key.ToLowerInvariant();
        foreach (string template in this._config.RemoteUrls)
        {
            string url = template
                .Replace("{hash}", hash)
                .Replace("{h0}", hash[..1])
                .Replace("{h01}", hash[..2])
                .Replace("{h23}", hash.Substring(2, 2));
            try
            {
                using HttpResponseMessage response = Http.GetAsync(url).GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                    continue;
                byte[] data = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                if (!Convert.ToHexString(SHA1.HashData(data)).Equals(hash, StringComparison.OrdinalIgnoreCase))
                    continue;
                // LBPPC: the archive is checked as uploads are (BlockedAssetFlags): a script or another type only
                // mods make is not served, whichever mirror has it. Its hash is remembered as missing.
                if (!IsServable(data))
                    break;

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temporary = path + ".part";
                File.WriteAllBytes(temporary, data);
                File.Move(temporary, path, true);
                return true;
            }
            catch (Exception)
            {
                // The next mirror.
            }
        }

        this._misses[key] = DateTimeOffset.UtcNow;
        return false;
    }

    /// <summary>
    /// Whether an archived file is a type the game itself makes and shares: not Dangerous or Modded in
    /// <see cref="AssetSafetyLevelExtensions.FromAssetType"/>. Photos, grief reports and ghosts have no LBP magic.
    /// </summary>
    private static bool IsServable(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ||
            data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ||
            data.StartsWith("MATT"u8) || data.StartsWith("<ghost>"u8))
            return true;
        if (data.Length < 4)
            return false;
        GameAssetType? type = GameAssetTypeExtensions.LbpMagicToGameAssetType(data[..3]);
        if (type == null || !Enum.IsDefined(typeof(GameAssetFormat), data[3]))
            return false;
        AssetFlags flags = AssetSafetyLevelExtensions.FromAssetType(type.Value, (GameAssetFormat)data[3]);
        return (flags & (AssetFlags.Dangerous | AssetFlags.Modded)) == 0;
    }

    public bool ExistsInStore(string key)
    {
        string? path = this.GetPath(key);
        if (path == null)
            return false;
        return File.Exists(path) || this.Fetch(key, path);
    }

    public bool WriteToStore(string key, byte[] data)
    {
        throw new InvalidOperationException(WriteError);
    }

    public byte[] GetDataFromStore(string key)
    {
        string? path = this.GetPath(key);

        if (path == null)
            throw new FormatException("The key was invalid.");

        this._sw.Value!.Restart();
        if (!File.Exists(path))
            this.Fetch(key, path);
        byte[] data = File.ReadAllBytes(path);
        this._sw.Value!.Stop();
        DataStoreMetrics.RecordDry(this._sw.Value);

        return data;
    }

    public bool RemoveFromStore(string key)
    {
        throw new InvalidOperationException(WriteError);
    }

    public string[] GetKeysFromStore() => []; // TODO: Implement when we want to store these as GameAssets

    public bool WriteToStoreFromStream(string key, Stream data)
    {
        throw new InvalidOperationException(WriteError);
    }

    public Stream GetStreamFromStore(string key)
    {
        string? path = this.GetPath(key);

        if (path == null)
            throw new FormatException("The key was invalid.");

        this._sw.Value!.Restart();
        if (!File.Exists(path))
            this.Fetch(key, path);
        Stream data = File.OpenRead(path);
        this._sw.Value!.Stop();
        DataStoreMetrics.RecordDry(this._sw.Value);

        return data;
    }

    public Stream OpenWriteStream(string key)
    {
        throw new InvalidOperationException(WriteError);
    }
}
