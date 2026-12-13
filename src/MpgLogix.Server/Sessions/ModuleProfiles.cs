using MpgLogix.Core;
using MpgLogix.Core.Modules;

namespace MpgLogix.Server.Sessions;

/// <summary>
/// The installed module profile catalog, read once and kept for the life of the server. The scan is cached in
/// %LOCALAPPDATA%\mpg-logix-mcp\profile-cache.json, so only the first start after a profile install pays for it.
/// </summary>
public sealed class ModuleProfiles
{
    private static readonly string CacheFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "mpg-logix-mcp", "profile-cache.json");

    private Lazy<Task<ProfileCatalog>> _catalog = NewLoad(rescan: false);

    private static Lazy<Task<ProfileCatalog>> NewLoad(bool rescan) => new(() => Task.Run(() =>
    {
        if (rescan) try { File.Delete(CacheFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return ProfileCatalog.LoadCached(LogixInstall.ModuleProfilesDirectory, CacheFile);
    }));

    /// <summary>Starts reading in the background so the first module tool call does not wait.</summary>
    public void Warm() => _ = _catalog.Value;

    public Task<ProfileCatalog> GetAsync() => _catalog.Value;

    /// <summary>Reads the profile folder again, ignoring the cache.</summary>
    public Task<ProfileCatalog> RescanAsync()
    {
        _catalog = NewLoad(rescan: true);
        return _catalog.Value;
    }
}
