using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Bunkum.Core.Storage;
using Refresh.Core.Configuration;
using Refresh.Core.Storage;

namespace RefreshTests.GameServer.Tests.Assets;

public class ManifestDataStoreTests
{
    private string _dir = null!;
    private string ManifestPath => Path.Combine(this._dir, "manifest.json");

    [SetUp]
    public void SetUp()
    {
        this._dir = Path.Combine(Path.GetTempPath(), "refresh-manifest-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(this._dir, "stickers"));
        Directory.CreateDirectory(Path.Combine(this._dir, "levels"));
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(this._dir, true); } catch (IOException) { }
    }

    private static string Sha1(byte[] data) => Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();

    private string AddResource(string folder, string content, string extension = "")
    {
        byte[] data = Encoding.UTF8.GetBytes(content);
        string hash = Sha1(data);
        File.WriteAllBytes(Path.Combine(this._dir, folder, hash + extension), data);
        return hash;
    }

    private void WriteManifest(string json) => File.WriteAllText(this.ManifestPath, json);

    private static string Manifest(string[] stickers, string? giveaway = null) =>
        "{\"schema_version\":1,\"stickers\":[" +
        string.Join(",", stickers.Select(s => $"{{\"name\":\"s\",\"category\":\"badge\",\"plan_sha1\":\"{s}\",\"tex_sha1\":null,\"size\":1}}")) +
        "],\"loading_screens\":[],\"levels\":[]," +
        "\"giveaway_level\":" + (giveaway == null ? "null" : $"\"{giveaway}\"") + "}";

    private ManifestDataStore Create(IDataStore inner, bool watch = false) =>
        new(new ReimaginedConfig { ManifestPath = this.ManifestPath, ManifestReloadDebounceMilliseconds = 50 }, inner, null, watch);

    [Test]
    public void ServesListedResourcesAndFallsThrough()
    {
        string plan = this.AddResource("stickers", "plan-bytes", ".plan");
        string tex = this.AddResource("stickers", "tex-bytes");
        this.WriteManifest(Manifest([plan, tex.ToUpperInvariant()]));

        InMemoryDataStore inner = new();
        inner.WriteToStore("0000000000000000000000000000000000000001", [1, 2, 3]);
        using ManifestDataStore store = Create(inner);

        Assert.Multiple(() =>
        {
            Assert.That(store.ExistsInStore(plan), Is.True);
            Assert.That(store.ExistsInStore(tex), Is.True);
            Assert.That(Encoding.UTF8.GetString(store.GetDataFromStore(plan)), Is.EqualTo("plan-bytes"));
            Assert.That(store.Snapshot.Resources[plan].Size, Is.EqualTo(10));
            Assert.That(store.ExistsInStore("0000000000000000000000000000000000000001"), Is.True);
            Assert.That(store.GetDataFromStore("0000000000000000000000000000000000000001"), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(store.ExistsInStore("0000000000000000000000000000000000000002"), Is.False);
            Assert.That(store.GetKeysFromStore(), Is.EquivalentTo(new[] { "0000000000000000000000000000000000000001" }));
        });
    }

    [Test]
    public void ServesFilesDeclaredByPathEvenIfNotNamedByHash()
    {
        byte[] data = "level-bytes"u8.ToArray();
        string hash = Sha1(data);
        File.WriteAllBytes(Path.Combine(this._dir, "levels", "sticker_giveaway.bin"), data);
        File.WriteAllText(Path.Combine(this._dir, "outside.bin"), "x");
        string outside = Sha1("x"u8.ToArray());
        this.WriteManifest("{\"stickers\":[],\"levels\":[" +
                           $"{{\"file\":\"levels/sticker_giveaway.bin\",\"bin_sha1\":\"{hash}\",\"plan_sha1\":null}}," +
                           $"{{\"file\":\"../{Path.GetFileName(this._dir)}/../outside.bin\",\"bin_sha1\":\"{outside}\"}}" +
                           $"],\"giveaway_level\":\"{hash}\"}}");

        using ManifestDataStore store = Create(new InMemoryDataStore());

        Assert.Multiple(() =>
        {
            Assert.That(store.ExistsInStore(hash), Is.True);
            Assert.That(store.GetDataFromStore(hash), Is.EqualTo(data));
            Assert.That(store.GiveawayLevel, Is.EqualTo(hash));
            Assert.That(store.ExistsInStore(outside), Is.False);
        });
    }

    [Test]
    public void DoesNotServeFilesWhoseHashIsNotTheirName()
    {
        string wrong = Sha1("something else"u8.ToArray());
        File.WriteAllText(Path.Combine(this._dir, "stickers", wrong), "not that");
        this.WriteManifest(Manifest([wrong]));

        using ManifestDataStore store = Create(new InMemoryDataStore());
        Assert.That(store.ExistsInStore(wrong), Is.False);
    }

    [Test]
    public void DoesNotServeUnlistedFiles()
    {
        string listed = this.AddResource("stickers", "a");
        string unlisted = this.AddResource("stickers", "b");
        this.WriteManifest(Manifest([listed]));

        using ManifestDataStore store = Create(new InMemoryDataStore());
        Assert.Multiple(() =>
        {
            Assert.That(store.ExistsInStore(listed), Is.True);
            Assert.That(store.ExistsInStore(unlisted), Is.False);
        });
    }

    [Test]
    public void ToleratesMissingManifestAndFolder()
    {
        using (ManifestDataStore store = Create(new InMemoryDataStore()))
            Assert.That(store.Snapshot.Resources, Is.Empty);

        string gone = Path.Combine(this._dir, "nope", "manifest.json");
        using ManifestDataStore missingFolder = new(new ReimaginedConfig { ManifestPath = gone }, new InMemoryDataStore(), null, watch: true);
        Assert.That(missingFolder.ExistsInStore("0000000000000000000000000000000000000001"), Is.False);
    }

    [Test]
    public void EmptyOrBrokenManifestKeepsPreviousOne()
    {
        string plan = this.AddResource("stickers", "plan");
        this.WriteManifest(Manifest([plan]));
        using ManifestDataStore store = Create(new InMemoryDataStore());
        Assert.That(store.ExistsInStore(plan), Is.True);

        this.WriteManifest("");
        store.Reload();
        Assert.That(store.ExistsInStore(plan), Is.True);

        this.WriteManifest("{ \"stickers\": [");
        store.Reload();
        Assert.That(store.ExistsInStore(plan), Is.True);

        File.Delete(this.ManifestPath);
        store.Reload();
        Assert.That(store.ExistsInStore(plan), Is.False);
    }

    [Test]
    public void ExposesGiveawayLevelOnlyWhenServed()
    {
        string level = this.AddResource("levels", "level-bytes", ".bin");
        this.WriteManifest(Manifest([], level));
        using ManifestDataStore store = Create(new InMemoryDataStore());
        Assert.Multiple(() =>
        {
            Assert.That(store.GiveawayLevel, Is.EqualTo(level));
            Assert.That(store.ExistsInStore(level), Is.True);
        });

        string missing = Sha1("not on disk"u8.ToArray());
        this.WriteManifest(Manifest([], missing));
        store.Reload();
        Assert.That(store.GiveawayLevel, Is.Null);
    }

    [Test]
    public void FileChangedAfterLoadIsNotServed()
    {
        string plan = this.AddResource("stickers", "original");
        this.WriteManifest(Manifest([plan]));
        using ManifestDataStore store = Create(new InMemoryDataStore());
        Assert.That(store.ExistsInStore(plan), Is.True);

        File.WriteAllText(Path.Combine(this._dir, "stickers", plan), "tampered");
        // Falls through to the inner store, which doesn't have it.
        Assert.That(() => store.GetDataFromStore(plan), Throws.Exception);

        // And the reload that the failed check schedules drops it.
        Stopwatch waited = Stopwatch.StartNew();
        while (store.ExistsInStore(plan) && waited.Elapsed < TimeSpan.FromSeconds(10))
            Thread.Sleep(50);
        Assert.That(store.ExistsInStore(plan), Is.False);
    }

    [Test]
    public void WritesGoToInnerStoreOnly()
    {
        this.WriteManifest(Manifest([]));
        InMemoryDataStore inner = new();
        using ManifestDataStore store = Create(inner);

        Assert.That(store.WriteToStore("0000000000000000000000000000000000000003", [9]), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(inner.ExistsInStore("0000000000000000000000000000000000000003"), Is.True);
            Assert.That(Directory.GetFiles(this._dir, "*", SearchOption.AllDirectories), Has.Length.EqualTo(1));
        });
    }

    [Test]
    public void ReloadsAfterAtomicReplace()
    {
        this.WriteManifest(Manifest([]));
        using ManifestDataStore store = Create(new InMemoryDataStore(), watch: true);
        Assert.That(store.Snapshot.Resources, Is.Empty);

        string plan = this.AddResource("stickers", "new sticker", ".plan");
        string temporary = this.ManifestPath + ".tmp";
        File.WriteAllText(temporary, Manifest([plan]));
        File.Move(temporary, this.ManifestPath, true);

        Stopwatch waited = Stopwatch.StartNew();
        while (!store.ExistsInStore(plan) && waited.Elapsed < TimeSpan.FromSeconds(10))
            Thread.Sleep(50);

        Assert.That(store.ExistsInStore(plan), Is.True);
    }
}
