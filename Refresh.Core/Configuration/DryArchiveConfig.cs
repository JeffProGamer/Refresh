using Bunkum.Core.Configuration;

namespace Refresh.Core.Configuration;

public class DryArchiveConfig : Config
{
    public override int CurrentConfigVersion => 1;
    public override int Version { get; set; }
    
    protected override void Migrate(int oldVer, dynamic oldConfig)
    {
        
    }
    
    public bool Enabled { get; set; }
    public string Location { get; set; } = "/var/dry/";
    public bool UseFolderNames { get; set; } = true;
    /// <summary>
    /// LBPPC: where to fetch files missing from Location, tried in order; {hash}, {h0} (its first character),
    /// {h01} and {h23} (its first and second pair) are filled in. Fetched files are kept in Location.
    /// </summary>
    public List<string> RemoteUrls { get; set; } = [];
    
#if DEBUG
    // ReSharper disable once InconsistentNaming
    public bool TemporaryWillBeRemoved_UseProductionRefreshData { get; set; } = false;
#endif
}