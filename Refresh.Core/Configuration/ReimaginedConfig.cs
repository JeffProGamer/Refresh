using Bunkum.Core.Configuration;

namespace Refresh.Core.Configuration;

/// <summary>
/// LBP3 Reimagined: serving the resources listed in the project's "FOR PS4/manifest.json" (read-only) through
/// the existing resource route. Loaded from reimagined.json.
/// </summary>
public class ReimaginedConfig : Config
{
    public override int CurrentConfigVersion => 1;
    public override int Version { get; set; }

    protected override void Migrate(int oldVer, dynamic oldConfig)
    {
    }

    /// <summary>
    /// Whether manifest-listed resources are served.
    /// </summary>
    public bool ManifestEnabled { get; set; } = true;

    /// <summary>
    /// The manifest. Resources are looked for, by their SHA1 as file name (with or without an extension), in the
    /// folder that holds it and that folder's subfolders. Nothing is ever written there.
    /// </summary>
    public string ManifestPath { get; set; } = @"E:\LBP3 REIMAGINED\FOR PS4\manifest.json";

    /// <summary>
    /// How long to wait after the last change to the manifest before reloading it.
    /// </summary>
    public int ManifestReloadDebounceMilliseconds { get; set; } = 750;

    /// <summary>
    /// Whether the dry archive may fetch missing files from <see cref="DryArchiveConfig.RemoteUrls"/>. Off by
    /// default: archived levels come from the local archive only, and a mirror is used only once someone has
    /// chosen it and turned this on.
    /// </summary>
    public bool AllowDryArchiveMirrors { get; set; } = false;
}
