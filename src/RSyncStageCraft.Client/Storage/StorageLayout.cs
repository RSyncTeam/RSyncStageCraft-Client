using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Core.Storage;

/// <summary>
/// S1: where the appearance data lives. The default is the plugin's settings
/// folder, as before S1: <c>hv5-catalogue</c> (saved looks) and
/// <c>appearance-cache</c> (download cache). A chosen root holds
/// <c>saved-looks</c> and <c>download-cache</c>. The settings, the access
/// key, the storage records and the shared humans' journal
/// (<c>hv6-shared</c>) always stay in the settings folder.
/// </summary>
public sealed class StorageLayout
{
    public const string DefaultCatalogueFolder = "hv5-catalogue";
    public const string DefaultCacheFolder = "appearance-cache";
    public const string CatalogueFolder = "saved-looks";
    public const string CacheFolder = "download-cache";
    public const string CommitFile = "storage-location.json";
    public const string JournalFile = "storage-move.json";
    public const string PendingFile = "storage-pending.json";
    public const string HistoryFile = "storage-history.json";
    public const string CatalogueIdFile = "catalogue-id";
    public const string TombstoneFile = "moved-away.json";
    public const string MoveMarkerPrefix = "rsc-move-";
    public const string ParkMarkerPrefix = "rsc-park-";

    /// <summary>S2: the pass record (one file; a pass ends by a terminal state, never by a deletion).</summary>
    public const string CompressionFile = "storage-compression.json";

    /// <summary>S2: the folders whose compression attribute RSC set, bound to the active layout.</summary>
    public const string CompressionFoldersFile = "storage-compression-folders.json";

    /// <summary>r6 (design section 4.7): one folder-ownership entry per location, keyed by catalogue id and root.</summary>
    public const string CompressionLocationsFile = "storage-compression-locations.json";

    /// <summary>r6 (design section 4.7): the wanted state, results, file entries and STOP marker per location.</summary>
    public const string CompressionStateFile = "storage-compression-state.json";

    /// <summary>r6 (design section 4.6): the per-load slots and the maintenance byte.</summary>
    public const string SlotsFile = "storage-use-slots.lock";

    /// <summary>r6 (design section 5.1): a "Clear old downloads" request, carried out at the next load under the exclusive in-use lock.</summary>
    public const string ClearDownloadsFile = "storage-clear-old-downloads.json";

    /// <summary>r6 (design section 2.1): this installation's id and the settings folder it was issued for. Create-only.</summary>
    public const string InstallIdFile = "install-id";

    /// <summary>r6: the prefix of an <c>install-id</c> set aside when the settings folder was found copied or moved.</summary>
    public const string InstallIdPreviousPrefix = "install-id.previous-";

    /// <summary>r6: the data roots a copied or moved settings folder inherited; none is known to the fresh id until taken over.</summary>
    public const string InheritedRootsFile = "storage-inherited-roots.json";

    /// <summary>r6 (design section 5.1): every location used, by catalogue id and root.</summary>
    public const string LocationsFile = "storage-locations.json";

    /// <summary>r6 (design section 2.2): a new installation's first-load attempts at its default data root.</summary>
    public const string FirstLoadFile = "storage-first-load-attempts.json";

    /// <summary>r6 (design section 5.1): a pending redirect ("Use this data root"). Older builds do not read it.</summary>
    public const string RedirectFile = "storage-redirect.json";

    /// <summary>r6 (design section 5.3): the storage history per catalogue id.</summary>
    public const string HistoryCataloguesFile = "storage-history-catalogues.json";

    /// <summary>r6: in each data root, the one installation allowed to use it, by install id.</summary>
    /// <summary>Live data root (design r6, section 7): each chosen root's mode (managed or hands-off), in the settings folder.</summary>
    public const string RootModesFile = "storage-root-modes.json";

    public const string RootOwnerFile = "rsc-owner";

    /// <summary>r6: in each data root, the log of claims and hand-overs (display only).</summary>
    public const string RootClaimsFile = "rsc-root-claims.json";

    /// <summary>r6 (design section 2): a new installation's default data root.</summary>
    public const string NewInstallationRoot = @"C:\RSyncStageCraft";

    public StorageLayout(string configDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        ConfigDirectory = Path.GetFullPath(configDirectory);
    }

    public string ConfigDirectory { get; }

    public string DefaultCatalogue => Path.Combine(ConfigDirectory, DefaultCatalogueFolder);

    public string DefaultCache => Path.Combine(ConfigDirectory, DefaultCacheFolder);

    public string CommitPath => Path.Combine(ConfigDirectory, CommitFile);

    public string JournalPath => Path.Combine(ConfigDirectory, JournalFile);

    public string PendingPath => Path.Combine(ConfigDirectory, PendingFile);

    /// <summary>r2: the durable evidence that a move has committed (see <see cref="StorageHistory"/>).</summary>
    public string HistoryPath => Path.Combine(ConfigDirectory, HistoryFile);

    /// <summary>S2: the compression pass record.</summary>
    public string CompressionPath => Path.Combine(ConfigDirectory, CompressionFile);

    /// <summary>S2: the folder-ownership record.</summary>
    public string CompressionFoldersPath => Path.Combine(ConfigDirectory, CompressionFoldersFile);

    /// <summary>r6: the per-location folder-ownership record.</summary>
    public string CompressionLocationsPath => Path.Combine(ConfigDirectory, CompressionLocationsFile);

    /// <summary>r6: the per-location compression state record.</summary>
    public string CompressionStatePath => Path.Combine(ConfigDirectory, CompressionStateFile);

    /// <summary>r6: the per-load slot lock file.</summary>
    public string SlotsPath => Path.Combine(ConfigDirectory, SlotsFile);

    /// <summary>r6: a pending "Clear old downloads" request.</summary>
    public string ClearDownloadsPath => Path.Combine(ConfigDirectory, ClearDownloadsFile);

    /// <summary>r6: this installation's id file.</summary>
    public string InstallIdPath => Path.Combine(ConfigDirectory, InstallIdFile);

    /// <summary>r6: the roots a copied or moved settings folder inherited.</summary>
    public string InheritedRootsPath => Path.Combine(ConfigDirectory, InheritedRootsFile);

    /// <summary>r6: the location list.</summary>
    public string LocationsPath => Path.Combine(ConfigDirectory, LocationsFile);

    /// <summary>r6: the first-load attempts.</summary>
    public string FirstLoadPath => Path.Combine(ConfigDirectory, FirstLoadFile);

    /// <summary>r6: the pending redirect.</summary>
    public string RedirectPath => Path.Combine(ConfigDirectory, RedirectFile);

    /// <summary>r6: the storage history per catalogue.</summary>
    public string HistoryCataloguesPath => Path.Combine(ConfigDirectory, HistoryCataloguesFile);

    /// <summary>Live data root: <see cref="RootModesFile"/>.</summary>
    public string RootModesPath => Path.Combine(ConfigDirectory, RootModesFile);

    /// <summary>The saved looks' folder for a root (null: the default).</summary>
    public string Catalogue(string? root) => root is null ? DefaultCatalogue : Path.Combine(root, CatalogueFolder);

    /// <summary>The download cache's folder for a root (null: the default).</summary>
    public string Cache(string? root) => root is null ? DefaultCache : Path.Combine(root, CacheFolder);

    /// <summary>The copy being built: <c>&lt;parent of destination&gt;/.rsc-move-&lt;id&gt;/&lt;destination name&gt;</c>.</summary>
    public static string Staging(string destination, string moveId) =>
        Path.Combine(StagingParent(destination, moveId), Path.GetFileName(destination));

    public static string StagingParent(string destination, string moveId) =>
        Path.Combine(Parent(destination), ".rsc-move-" + moveId);

    /// <summary>Where an uncommitted copy found at the destination is set aside.</summary>
    public static string Abandoned(string destination, string moveId) =>
        Path.Combine(Parent(destination), ".rsc-abandoned-" + moveId);

    /// <summary>Where an old, tombstoned default copy is parked when returning to the default.</summary>
    public string Parked(string moveId) => Path.Combine(ConfigDirectory, DefaultCatalogueFolder + ".previous-" + moveId);

    public static string MoveMarker(string catalogue, string moveId) => Path.Combine(catalogue, MoveMarkerPrefix + moveId);

    public static string ParkMarker(string catalogue, string moveId) => Path.Combine(catalogue, ParkMarkerPrefix + moveId);

    /// <summary>The shared humans' retention journal folder (never moved).</summary>
    public string SharedRoot(string holdFolder) => Path.Combine(ConfigDirectory, holdFolder);

    /// <summary>
    /// r1: a link (or a file) anywhere along <paramref name="path"/>. Inside
    /// the plugin's settings folder the walk stops at that folder (checked
    /// itself): its ancestors are Dalamud's and the system's, as before S1.
    /// Anywhere else, every ancestor up to the drive is checked.
    /// </summary>
    public bool LinkInPath(string path) =>
        StorageFiles.LinkInPath(path, StorageDestination.Overlaps(Normalize(path), ConfigDirectory) &&
            Normalize(path).Length >= ConfigDirectory.Length ? ConfigDirectory : null);

    /// <summary>Two roots are the same location (null is the default). Windows paths: case is ignored.</summary>
    public static bool SameRoot(string? left, string? right) =>
        left is null || right is null
            ? left is null && right is null
            : string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);

    internal static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string Parent(string folder) =>
        Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder)) ?? throw new IOException("A storage folder has no parent.");
}

/// <summary>
/// S1: the copy worker's lease, held from before any parking or copying until
/// the whole worker has exited, so a reload in the same game process never
/// overlaps it. The value is <c>rsc-move-1 &lt;move id&gt; &lt;process id&gt; &lt;start&gt; running</c>.
/// </summary>
public interface IStorageMoveLease
{
    string? Read();

    void Write(string? value);
}

/// <summary>
/// S1: the lease as an environment variable of the game process only (like
/// <c>RSC_HV5_RETAINED</c>); it is never written to the user or system
/// environment, outlives a plugin unload and reload in that process, and ends with it.
/// </summary>
public sealed class ProcessStorageMoveLease : IStorageMoveLease
{
    public const string Variable = "RSC_STORAGE_MOVE";

    public string? Read() => Environment.GetEnvironmentVariable(Variable, EnvironmentVariableTarget.Process);

    public void Write(string? value) => Environment.SetEnvironmentVariable(Variable, value, EnvironmentVariableTarget.Process);
}

/// <summary>S2: which worker a lease of this game process names.</summary>
public enum StorageLeaseKind
{
    /// <summary>No lease, or another process's lease (it does not block).</summary>
    None,

    /// <summary>An S1 move (<c>rsc-move-1</c>).</summary>
    Move,

    /// <summary>An S2 compression pass (<c>rsc-compress-1</c>).</summary>
    Compression,

    /// <summary>A value that cannot be read: held (fail closed).</summary>
    Unknown,
}

/// <summary>S1: reading and holding the lease. S2: the same lease, with a second format for a compression pass.</summary>
public static class StorageMoveLease
{
    private const string Format = "rsc-move-1";
    private const string CompressFormat = "rsc-compress-1";

    public static string Value(string moveId, HumanCatalogueProcess process) =>
        $"{Format} {moveId} {process.Id} {process.StartTicksUtc} running";

    /// <summary>S2: the lease of a compression pass.</summary>
    public static string CompressionValue(string passId, HumanCatalogueProcess process) =>
        $"{CompressFormat} {passId} {process.Id} {process.StartTicksUtc} running";

    /// <summary>
    /// True when a worker of this game process may still be running: the
    /// lease names this process, or it cannot be read (fail closed).
    /// <paramref name="moveId"/> is the move it names, when it can be read.
    /// </summary>
    public static bool HeldByThisProcess(IStorageMoveLease lease, HumanCatalogueProcess process, out string? moveId) =>
        HeldByThisProcess(lease, process, out moveId, out _);

    /// <summary>
    /// S2: as above, and which kind of worker holds it. Both formats are
    /// parsed with the same process id and start check; any other value is
    /// held (<see cref="StorageLeaseKind.Unknown"/>).
    /// </summary>
    public static bool HeldByThisProcess(IStorageMoveLease lease, HumanCatalogueProcess process, out string? workId, out StorageLeaseKind kind)
    {
        ArgumentNullException.ThrowIfNull(lease);
        workId = null;
        kind = StorageLeaseKind.None;
        string? value;
        try
        {
            value = lease.Read();
        }
        catch (Exception exception) when (exception is ArgumentException or System.Security.SecurityException)
        {
            kind = StorageLeaseKind.Unknown;
            return true;
        }
        if (value is null)
            return false;
        var parts = value.Split(' ');
        if (parts.Length != 5 || parts[0] is not (Format or CompressFormat) || !StorageFiles.IsId(parts[1]) || !int.TryParse(parts[2], out var id) ||
            !long.TryParse(parts[3], out var start) || parts[4] != "running")
        {
            kind = StorageLeaseKind.Unknown;
            return true;
        }
        workId = parts[1];
        if (id != process.Id || start != process.StartTicksUtc)
            return false;
        kind = parts[0] == Format ? StorageLeaseKind.Move : StorageLeaseKind.Compression;
        return true;
    }

    /// <summary>Sets the lease; true only when it now reads back as set.</summary>
    internal static bool TryTake(IStorageMoveLease lease, string value)
    {
        try
        {
            lease.Write(value);
            return lease.Read() == value;
        }
        catch (Exception exception) when (exception is ArgumentException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>Clears the lease only if it is still this worker's.</summary>
    internal static void Release(IStorageMoveLease lease, string value)
    {
        try
        {
            if (lease.Read() == value)
                lease.Write(null);
        }
        catch (Exception exception) when (exception is ArgumentException or System.Security.SecurityException)
        {
        }
    }
}
