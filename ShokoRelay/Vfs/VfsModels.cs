using System.Text.Json.Serialization;
using Shoko.Abstractions.Video.Services;
using ShokoRelay.AnimeThemes;

namespace ShokoRelay.Vfs;

#region Data Models

/// <summary>Information about a specific series processed during a VFS build.</summary>
/// <param name="Name">The display name of the series.</param>
/// <param name="ElapsedMs">Time taken to process in milliseconds.</param>
/// <param name="CreatedLinks">Number of links created for this series.</param>
/// <param name="IsMovie">Whether this item was generated as a standalone movie.</param>
public record SeriesProcessDetails(string Name, long ElapsedMs, int CreatedLinks, bool IsMovie = false);

/// <summary>Information about a root cleanup operation.</summary>
/// <param name="Path">The filesystem path that was cleaned.</param>
/// <param name="ElapsedMs">Time taken in milliseconds.</param>
public record RootCleanupDetails(string Path, long ElapsedMs);

/// <summary>Result returned by <see cref="VfsBuilder"/> after a build or clean operation.</summary>
/// <param name="RootPath">VFS root folder name.</param>
/// <param name="SeriesProcessed">Processed series count.</param>
/// <param name="ConsolidatedSeries">Count of secondary series merged into primary series via overrides.</param>
/// <param name="CreatedLinks">Successful links created.</param>
/// <param name="Skipped">Skipped items count.</param>
/// <param name="SkippedDetails">List of specific skipped link descriptions.</param>
/// <param name="Errors">Encountered errors.</param>
/// <param name="PlannedLinks">Target link count.</param>
/// <param name="SeriesDetails">List of detailed processing stats for each series.</param>
/// <param name="CleanupDetails">Details regarding root folder deletions.</param>
/// <param name="TotalElapsed">Total time taken for the entire operation.</param>
/// <param name="SkippedFolders">Optional list of managed folders skipped because they are source-only or excluded.</param>
/// <param name="VideoLinks">Count of video links created.</param>
/// <param name="SidecarLinks">Count of sidecar, subtitle, attachment, and series metadata links created.</param>
/// <param name="ExtraLinks">Count of Plex local extra links created.</param>
/// <param name="Hardlinks">Count of hard links created or matched.</param>
/// <param name="Symlinks">Count of symbolic links created or matched.</param>
/// <param name="PerRootLinks">Link counts keyed by VFS root path.</param>
/// <param name="AnimeThemesLinks">Count of AnimeThemes VFS links restored after building.</param>
public record VfsBuildResult(
    string RootPath,
    int SeriesProcessed,
    int ConsolidatedSeries,
    int CreatedLinks,
    int Skipped,
    List<string> SkippedDetails,
    List<string> Errors,
    int PlannedLinks,
    List<SeriesProcessDetails> SeriesDetails,
    List<RootCleanupDetails> CleanupDetails,
    TimeSpan TotalElapsed,
    List<string>? SkippedFolders = null,
    int VideoLinks = 0,
    int SidecarLinks = 0,
    int ExtraLinks = 0,
    int Hardlinks = 0,
    int Symlinks = 0,
    Dictionary<string, int>? PerRootLinks = null,
    int AnimeThemesLinks = 0
)
{
    /// <summary>Link counts keyed by VFS root path.</summary>
    public Dictionary<string, int> PerRootLinks { get; init; } = PerRootLinks ?? new(VfsShared.PathComparer);
}

/// <summary>Result returned by <see cref="VfsBuilder.Audit"/>.</summary>
/// <param name="SeriesChecked">Number of valid series folders checked.</param>
/// <param name="BrokenLinksRemoved">Number of broken symlinks deleted.</param>
/// <param name="OrphanedFoldersRemoved">Number of orphaned series or empty subfolders deleted.</param>
/// <param name="RemovedItems">List of deleted paths.</param>
/// <param name="Errors">Encountered errors.</param>
/// <param name="TotalElapsed">Total time taken for the audit operation.</param>
/// <param name="TvSeriesChecked">Number of TV VFS series folders checked.</param>
/// <param name="MovieSeriesChecked">Number of Movie VFS folders checked.</param>
/// <param name="TvBrokenLinksRemoved">Number of broken symlinks removed from TV VFS folders.</param>
/// <param name="MovieBrokenLinksRemoved">Number of broken symlinks removed from Movie VFS folders.</param>
/// <param name="OrphanedSeriesFoldersRemoved">Number of orphaned top-level series/movie folders deleted.</param>
/// <param name="EmptySubfoldersRemoved">Number of empty season/extra subfolders deleted.</param>
public record VfsAuditResult(
    int SeriesChecked,
    int BrokenLinksRemoved,
    int OrphanedFoldersRemoved,
    List<string> RemovedItems,
    List<string> Errors,
    TimeSpan TotalElapsed = default,
    int TvSeriesChecked = 0,
    int MovieSeriesChecked = 0,
    int TvBrokenLinksRemoved = 0,
    int MovieBrokenLinksRemoved = 0,
    int OrphanedSeriesFoldersRemoved = 0,
    int EmptySubfoldersRemoved = 0
);

/// <summary>Represents a file entity inside the VFS Blueprint.</summary>
/// <param name="Name">The formatted filename.</param>
/// <param name="Source">The absolute path to the source file.</param>
public record VfsBlueprintFile([property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("source")] string Source);

/// <summary>Represents a season folder entity inside the VFS Blueprint.</summary>
/// <param name="Name">The formatted folder name.</param>
/// <param name="SeasonId">The numeric season ID identifier.</param>
/// <param name="Files">The collection of files within the season.</param>
public record VfsBlueprintSeason(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("seasonId")] int? SeasonId,
    [property: JsonPropertyName("files")] IEnumerable<VfsBlueprintFile> Files
);

/// <summary>Represents a full series entity inside the VFS Blueprint.</summary>
/// <param name="SeriesId">The Shoko Series ID.</param>
/// <param name="AnidbId">The AniDB Series ID.</param>
/// <param name="Title">The formatted display title of the series.</param>
/// <param name="RootFiles">Files located in the root of the series folder.</param>
/// <param name="Seasons">The collection of season folders.</param>
public record VfsBlueprintSeries(
    [property: JsonPropertyName("id")] int SeriesId,
    [property: JsonPropertyName("anidbId")] int AnidbId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("rootFiles")] IEnumerable<VfsBlueprintFile> RootFiles,
    [property: JsonPropertyName("seasons")] IEnumerable<VfsBlueprintSeason> Seasons
);

#endregion

#region Build Session

/// <summary>Holds caching dictionaries for a single VFS build session to minimize disk and database I/O.</summary>
/// <param name="videoService">Optional Shoko video service for lazy recognized-path lookups.</param>
public sealed class VfsBuildSession(IVideoService? videoService = null)
{
    private readonly Lazy<HashSet<string>> _knownRecognizedVideoPaths = new(() =>
    {
        var recognized = new HashSet<string>(VfsShared.PathComparer);
        foreach (var videoFile in videoService?.GetAllVideoFiles() ?? [])
            try
            {
                if (!string.IsNullOrWhiteSpace(videoFile.Path) && videoFile.Video?.CrossReferences?.Any(static xref => xref.ShokoEpisode != null) == true)
                    recognized.Add(videoFile.Path);
            }
            catch { }
        return recognized;
    });

    /// <summary>Snapshot of the active <see cref="RelayConfig"/> captured once at the start of the build session.</summary>
    public RelayConfig SettingsSnapshot { get; } = Settings;

    /// <summary>Pre-resolved TMDB episode numbering enforcement flag for this build session.</summary>
    public bool EnforceTmdb { get; } = EnforceTmdbNumbering;

    /// <summary>Pre-resolved standard VFS root folder name.</summary>
    public string RootFolderName { get; } = VfsShared.ResolveRootFolderName();

    /// <summary>Pre-resolved standalone Movie VFS root folder name.</summary>
    public string MovieRootFolderName { get; } = VfsShared.ResolveMovieRootFolderName();

    /// <summary>Pre-resolved absolute AnimeThemes root path when hard links are active, or <c>null</c>.</summary>
    public string? AbsoluteThemeRoot { get; } = VfsShared.ResolveAnimeThemesAbsolutePath();

    /// <summary>Pre-resolved AnimeThemes folder name.</summary>
    public string ThemeRootName { get; } = VfsShared.ResolveAnimeThemesFolderName();

    /// <summary>Pre-computed mapping of active VFS base paths to their managed folder roots.</summary>
    public Dictionary<string, List<string>> ManagedRootsByVfsBase { get; } = videoService != null ? VfsShared.GetManagedRootsByVfsBase(videoService) : [];

    /// <summary>Gets the lazily-materialized set of physical file paths recognized by Shoko with episode links.</summary>
    public HashSet<string> KnownRecognizedVideoPaths => _knownRecognizedVideoPaths.Value;

    /// <summary>Caches resolved override group series lists by primary Shoko series ID.</summary>
    public ConcurrentDictionary<int, IReadOnlyList<IShokoSeries>> OverrideSeriesCache { get; } = new();

    /// <summary>Caches the resolved file data and Plex mappings for series to prevent redundant processing.</summary>
    public ConcurrentDictionary<int, MapHelper.SeriesFileData> SeriesFileDataCache { get; } = new();

    /// <summary>Caches directory enumeration results for episode-level subtitle and metadata sidecar files.</summary>
    public ConcurrentDictionary<string, Lazy<string[]>> SubtitleFileCache { get; } = new(VfsShared.PathComparer);

    /// <summary>Caches directory enumeration results for attachment folders to minimize disk I/O.</summary>
    public ConcurrentDictionary<string, Lazy<string[]>> AttachmentDirCache { get; } = new(VfsShared.PathComparer);

    /// <summary>Caches allowed video file listings per physical directory for local extras scanning on flat folders.</summary>
    public ConcurrentDictionary<string, Lazy<string[]>> SourceVideoFileCache { get; } = new(VfsShared.PathComparer);

    /// <summary>Caches directory enumeration results for series-level metadata files like posters and backdrops.</summary>
    public ConcurrentDictionary<string, Lazy<string[]>> MetadataFileCache { get; } = new(VfsShared.PathComparer);

    /// <summary>Tracks directories created during this session using lazy publication so concurrent workers wait for creation to complete.</summary>
    public ConcurrentDictionary<string, Lazy<bool>> CreatedDirs { get; } = new(VfsShared.PathComparer);

    /// <summary>Tracks VFS root directories that failed creation or became unreachable during the build, mapped to the failure reason.</summary>
    public ConcurrentDictionary<string, string> UnavailableRoots { get; } = new(VfsShared.PathComparer);

    /// <summary>Holds the loaded AnimeThemes mapping entries parsed from the local CSV configuration.</summary>
    public ILookup<int, AnimeThemesMappingEntry> ThemeMappings { get; } = AnimeThemesMapping.LoadMappingLookup(ConfigDirectory);

    /// <summary>Caches the enumeration of physically present WebM files in the AnimeThemes directory to speed up path resolution.</summary>
    public ConcurrentDictionary<string, Lazy<Dictionary<string, string>>> PhysicalThemeCaches { get; } = new(VfsShared.PathComparer);
}

/// <summary>Holds per-series build state shared across TV and Movie VFS generation helpers.</summary>
/// <param name="series">Primary Shoko series metadata.</param>
/// <param name="rootFolderName">Standard VFS root folder name.</param>
/// <param name="movieRootName">Standalone Movie VFS root folder name.</param>
/// <param name="displayTitle">Resolved display title for the series.</param>
/// <param name="folderId">Resolved primary series folder ID.</param>
/// <param name="skipCheck">Whether to bypass symlink existence checks.</param>
/// <param name="ignoredFolders">Ignored folder names.</param>
/// <param name="session">Active build session context.</param>
/// <param name="fileData">Consolidated file mappings for the series.</param>
/// <param name="videoBaseNames">Base filenames of all indexed video files.</param>
/// <param name="coordCounts">Counts per coordinate/variation bucket.</param>
/// <param name="episodePad">Episode padding digit count.</param>
/// <param name="extraPad">Extra padding digit counts per season.</param>
/// <param name="onLink">Optional callback for recording blueprint entries.</param>
internal sealed class SeriesBuildState(
    IShokoSeries series,
    string rootFolderName,
    string movieRootName,
    string displayTitle,
    int folderId,
    bool skipCheck,
    HashSet<string> ignoredFolders,
    VfsBuildSession session,
    MapHelper.SeriesFileData fileData,
    HashSet<string> videoBaseNames,
    Dictionary<(int Season, int Episode, bool IsVariation), int> coordCounts,
    int episodePad,
    Dictionary<int, int> extraPad,
    Action<string, string, string, string?>? onLink
)
{
    /// <summary>Primary Shoko series metadata.</summary>
    public IShokoSeries Series { get; } = series;

    /// <summary>Standard VFS root folder name.</summary>
    public string RootFolderName { get; } = rootFolderName;

    /// <summary>Standalone Movie VFS root folder name.</summary>
    public string MovieRootName { get; } = movieRootName;

    /// <summary>Resolved display title for the series.</summary>
    public string DisplayTitle { get; } = displayTitle;

    /// <summary>Resolved primary series folder ID.</summary>
    public int FolderId { get; } = folderId;

    /// <summary>Whether to bypass symlink existence checks.</summary>
    public bool SkipCheck { get; } = skipCheck;

    /// <summary>Ignored folder names.</summary>
    public HashSet<string> IgnoredFolders { get; } = ignoredFolders;

    /// <summary>Active build session context.</summary>
    public VfsBuildSession Session { get; } = session;

    /// <summary>Consolidated file mappings for the series.</summary>
    public MapHelper.SeriesFileData FileData { get; } = fileData;

    /// <summary>Base filenames of all indexed video files.</summary>
    public HashSet<string> VideoBaseNames { get; } = videoBaseNames;

    /// <summary>Counts per coordinate/variation bucket.</summary>
    public Dictionary<(int Season, int Episode, bool IsVariation), int> CoordCounts { get; } = coordCounts;

    /// <summary>Episode padding digit count.</summary>
    public int EpisodePad { get; } = episodePad;

    /// <summary>Extra padding digit counts per season.</summary>
    public Dictionary<int, int> ExtraPad { get; } = extraPad;

    /// <summary>Optional callback for recording blueprint entries.</summary>
    public Action<string, string, string, string?>? OnLink { get; } = onLink;

    /// <summary>Successful links created count.</summary>
    public int Created;

    /// <summary>Video links created count.</summary>
    public int VideoLinks;

    /// <summary>Sidecar and series metadata links created count.</summary>
    public int SidecarLinks;

    /// <summary>Local extra links created count.</summary>
    public int ExtraLinks;

    /// <summary>Hard links created or verified count.</summary>
    public int Hardlinks;

    /// <summary>Symbolic links created or verified count.</summary>
    public int Symlinks;

    /// <summary>Skipped links count.</summary>
    public int Skipped;

    /// <summary>Planned links count.</summary>
    public int Planned;

    /// <summary>Link counts keyed by VFS root path for this series.</summary>
    public Dictionary<string, int> PerRootLinks { get; } = new(VfsShared.PathComparer);

    /// <summary>Encountered error messages.</summary>
    public List<string> Errors { get; } = [];

    /// <summary>Detailed skipped item messages.</summary>
    public List<string> SkippedDetails { get; } = [];

    /// <summary>Unique VFS series or movie root paths touched during this build.</summary>
    public HashSet<string> ResolvedVfsSeriesPaths { get; } = new(VfsShared.PathComparer);

    /// <summary>Tracked set of VFS destination file paths expected after the build.</summary>
    public HashSet<string> ExpectedFiles { get; } = new(VfsShared.PathComparer);

    /// <summary>Tracks already-linked source and destination directory pairs.</summary>
    public HashSet<string> LinkedSeriesMetaDirs { get; } = new(VfsShared.PathComparer);

    /// <summary>Deferred series-level metadata linking entries ordered with primary series directories first.</summary>
    public List<(string SourceDir, string DestinationSeriesDir, string ImportRoot, string SeriesSeasonLabel, bool IsPrimary)> PendingSeriesMetaDirs { get; } = [];
}

#endregion
