using System.Buffers;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Enums;
using Shoko.Abstractions.Video.Services;

namespace ShokoRelay.Vfs;

internal static partial class VfsShared
{
    #region Setup & Cache

    /// <summary>SIMD-accelerated search values for locating directory path separators rapidly.</summary>
    private static readonly SearchValues<char> s_pathSeparators = SearchValues.Create(['/', '\\']);

    /// <summary>Cached ignored folder names, managed folder exclusions, and multi-segment path exclusions for a specific configuration instance.</summary>
    /// <param name="Settings">The configuration instance this cache entry was built from.</param>
    /// <param name="Names">Single-segment folder names to ignore including Plex local extra folders.</param>
    /// <param name="BaseNames">Single-segment folder names to ignore excluding auto-added Plex local extra folders.</param>
    /// <param name="MultiSegments">Multi-segment relative path exclusions normalized with platform separators.</param>
    /// <param name="ManagedExclusions">Managed folder names or IDs excluded from VFS generation.</param>
    /// <param name="AbsoluteThemePath">Cached absolute AnimeThemes directory path when active, or <c>null</c>.</param>
    /// <param name="AbsoluteCollectionPath">Cached absolute Collection Metadata directory path when active, or <c>null</c>.</param>
    private sealed record IgnoreCacheEntry(
        RelayConfig Settings,
        HashSet<string> Names,
        HashSet<string> BaseNames,
        string[] MultiSegments,
        HashSet<string> ManagedExclusions,
        string? AbsoluteThemePath,
        string? AbsoluteCollectionPath
    );

    /// <summary>The cached ignored folder names and multi-segment path exclusions resolved during the last lookup.</summary>
    private static volatile IgnoreCacheEntry? s_ignoreCache;

    /// <summary>Exclusive lock used to ensure thread-safe ignored folder cache compilation.</summary>
    private static readonly Lock s_ignoreLock = new();

    #endregion

    #region Path Resolution

    /// <summary>Determines if a managed folder is eligible for VFS generation (i.e., not strictly a source folder and not excluded in settings).</summary>
    /// <param name="folder">The managed folder to evaluate.</param>
    /// <returns>True if the folder should have a VFS generated inside it; otherwise, false.</returns>
    public static bool IsVfsEnabledFolder(IManagedFolder? folder) => IsVfsEnabledFolder(folder, null);

    /// <summary>Checks whether a Shoko managed folder mount is currently online, accessible, and non-empty.</summary>
    /// <param name="folder">The managed folder to inspect.</param>
    /// <param name="fileSystem">Shoko file system service.</param>
    /// <param name="folderOnlineCache">Optional per-run cache memoizing checks by managed folder ID.</param>
    /// <returns><c>true</c> if the managed folder is online and non-empty; otherwise, <c>false</c>.</returns>
    public static bool IsManagedFolderOnline(IManagedFolder? folder, IFileSystem fileSystem, ConcurrentDictionary<int, Lazy<bool>>? folderOnlineCache = null)
    {
        if (folder == null || string.IsNullOrWhiteSpace(folder.Path))
            return false;

        bool CheckUncached()
        {
            try
            {
                return folder.AvailableFreeSpace != -1 && fileSystem.DirectoryExists(folder.Path) && !fileSystem.IsDirectoryEmpty(folder.Path);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
            {
                return false;
            }
        }

        return folderOnlineCache != null ? folderOnlineCache.GetOrAdd(folder.ID, _ => new Lazy<bool>(CheckUncached)).Value : CheckUncached();
    }

    /// <summary>Determines whether any active VFS-enabled managed folder backing <paramref name="series"/> is currently offline or inaccessible.</summary>
    /// <param name="series">The Shoko series to inspect.</param>
    /// <param name="metadataService">Metadata service used to resolve consolidated active videos.</param>
    /// <param name="fileSystem">Shoko file system service.</param>
    /// <param name="folderOnlineCache">Optional per-run cache memoizing checks by managed folder ID.</param>
    /// <returns><c>true</c> if at least one VFS-enabled managed folder for the series is offline; otherwise, <c>false</c>.</returns>
    public static bool HasOfflineManagedFolder(IShokoSeries series, IMetadataService metadataService, IFileSystem fileSystem, ConcurrentDictionary<int, Lazy<bool>>? folderOnlineCache = null) =>
        MapHelper
            .GetActiveVideos(series, metadataService)
            .SelectMany(static video => video.Files ?? [])
            .Any(file => IsVfsEnabledFolder(file.ManagedFolder) && !IsManagedFolderOnline(file.ManagedFolder, fileSystem, folderOnlineCache));

    /// <summary>Determines if a managed folder is eligible for VFS generation (i.e., not strictly a source folder and not excluded in settings).</summary>
    /// <param name="folder">The managed folder to evaluate.</param>
    /// <param name="settings">Optional configuration settings override.</param>
    /// <returns>True if the folder should have a VFS generated inside it; otherwise, false.</returns>
    public static bool IsVfsEnabledFolder(IManagedFolder? folder, RelayConfig? settings)
    {
        if (folder == null || (folder.DropFolderType.HasFlag(DropFolderType.Source) && !folder.DropFolderType.HasFlag(DropFolderType.Destination)))
            return false;

        var exclusions = GetIgnoredCache(settings ?? Settings).ManagedExclusions;
        return exclusions.Count == 0 || (!exclusions.Contains(folder.Name ?? string.Empty) && !exclusions.Contains(folder.ID.ToString()));
    }

    /// <summary>Normalizes a directory path and trims a trailing separator unless the path is a filesystem or drive root.</summary>
    /// <param name="path">The directory path to normalize.</param>
    /// <param name="fullPath">When <c>true</c>, resolves the path via <see cref="Path.GetFullPath(string)"/> before trimming.</param>
    /// <returns>The normalized directory path, or <c>null</c> if the input is null or whitespace.</returns>
    public static string? TrimRoot(string? path, bool fullPath = false) =>
        string.IsNullOrWhiteSpace(path) ? null : Path.TrimEndingDirectorySeparator(NormalizeSeparators(fullPath ? Path.GetFullPath(path) : path));

    /// <summary>Resolves the base directory where VFS roots should be saved for a managed folder, applying <see cref="AdvancedConfig.HardlinkedVfsPath"/> when hard links are active.</summary>
    /// <param name="folder">The Shoko managed folder.</param>
    /// <param name="importRootFallback">Fallback import root path when <paramref name="folder"/> has no path.</param>
    /// <param name="settings">Optional configuration settings override.</param>
    /// <returns>The resolved VFS base directory path, or <c>null</c> if unavailable.</returns>
    public static string? ResolveVfsBasePath(IManagedFolder? folder, string? importRootFallback = null, RelayConfig? settings = null)
    {
        var effectiveSettings = settings ?? Settings;
        return ShouldUseHardLinks(effectiveSettings)
            && !string.IsNullOrWhiteSpace(folder?.Name)
            && effectiveSettings.Advanced.HardlinkedVfsPath.TryGetValue(folder.Name, out var customPath)
            && !string.IsNullOrWhiteSpace(customPath)
            && Path.IsPathRooted(customPath)
                ? TrimRoot(customPath, fullPath: true)
            : !string.IsNullOrWhiteSpace(folder?.Path) ? TrimRoot(folder.Path)
            : importRootFallback;
    }

    /// <summary>Returns distinct, non-empty VFS base directory paths across configured managed folders, honouring <see cref="AdvancedConfig.HardlinkedVfsPath"/> when active.</summary>
    /// <param name="videoService">Shoko video service.</param>
    /// <param name="onlyVfsEnabled">When <c>true</c>, restricts results to folders eligible for VFS generation.</param>
    /// <param name="requireExists">When <c>true</c>, filters out base paths that do not currently exist on disk.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe directory checks.</param>
    /// <param name="settings">Optional configuration settings override.</param>
    /// <returns>A list of distinct VFS base directory paths.</returns>
    public static List<string> GetVfsBasePaths(IVideoService videoService, bool onlyVfsEnabled = false, bool requireExists = false, IFileSystem? fileSystem = null, RelayConfig? settings = null) =>
        SelectManagedFolderPaths(videoService, folder => ResolveVfsBasePath(folder, settings: settings), onlyVfsEnabled, requireExists, fileSystem);

    /// <summary>Maps each active VFS base path to the distinct physical managed folder root(s) that correspond to it.</summary>
    /// <param name="videoService">Shoko video service.</param>
    /// <param name="settings">Optional configuration settings override.</param>
    /// <returns>A dictionary mapping VFS base paths to their physical managed folder roots.</returns>
    public static Dictionary<string, List<string>> GetManagedRootsByVfsBase(IVideoService videoService, RelayConfig? settings = null) =>
        (videoService.GetAllManagedFolders() ?? [])
            .Where(IsVfsEnabledFolder)
            .Select(folder => (ManagedRoot: TrimRoot(folder.Path), VfsBase: ResolveVfsBasePath(folder, settings: settings)))
            .Where(item => !string.IsNullOrEmpty(item.ManagedRoot) && !string.IsNullOrEmpty(item.VfsBase))
            .GroupBy(item => item.VfsBase!, PathComparer)
            .ToDictionary(group => group.Key, group => group.Select(item => item.ManagedRoot!).Distinct(PathComparer).ToList(), PathComparer);

    /// <summary>Collects the distinct physical managed folder import roots containing VFS-enabled files for a series.</summary>
    /// <param name="fileData">Consolidated file mappings for the series.</param>
    /// <returns>A set of distinct physical managed folder root paths.</returns>
    public static HashSet<string> GetSeriesManagedRoots(MapHelper.SeriesFileData fileData) =>
        [
            .. fileData
                .Mappings.SelectMany(static mapping => mapping.Video.Files)
                .Where(static file => IsVfsEnabledFolder(file.ManagedFolder) && !string.IsNullOrWhiteSpace(file.Path))
                .Select(ResolveImportRootPath)
                .OfType<string>(),
        ];

    /// <summary>Determines the root import path for a video file.</summary>
    /// <param name="location">The video file location.</param>
    /// <returns>The resolved import root path, or <c>null</c> if unavailable.</returns>
    public static string? ResolveImportRootPath(IVideoFile location)
    {
        if (!string.IsNullOrWhiteSpace(location.ManagedFolder?.Path))
            return TrimRoot(location.ManagedFolder.Path);

        string path = location.Path;
        if (string.IsNullOrWhiteSpace(path))
            return null;
        string normalizedPath = NormalizeSeparators(path);
        string relative = location.RelativePath.TrimLeadingSlashes().Trim();
        if (!string.IsNullOrWhiteSpace(relative))
        {
            string normalizedRelativePath = NormalizeSeparators(relative);
            if (normalizedPath.EndsWith(normalizedRelativePath, PathComparison))
                return TrimRoot(normalizedPath[..^normalizedRelativePath.Length]);
        }
        return TrimRoot(Path.GetDirectoryName(normalizedPath));
    }

    /// <summary>Finds the longest configured Shoko managed folder root matching or containing <paramref name="path"/>.</summary>
    /// <param name="path">The absolute directory or file path to evaluate.</param>
    /// <param name="videoService">Shoko video service.</param>
    /// <param name="fullPath">When <c>true</c>, resolves each path via <see cref="Path.GetFullPath(string)"/> before matching.</param>
    /// <returns>The trimmed matching managed folder root path, or <c>null</c> if none match.</returns>
    public static string? FindContainingManagedRoot(string path, IVideoService videoService, bool fullPath = false)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        string normalizedPath = TrimRoot(path, fullPath) ?? string.Empty;
        return (videoService.GetAllManagedFolders() ?? [])
            .Select(static folder => folder.Path)
            .Where(static folderPath => !string.IsNullOrWhiteSpace(folderPath))
            .Select(folderPath => TrimRoot(folderPath, fullPath)!)
            .OrderByDescending(static folderPath => folderPath.Length)
            .FirstOrDefault(folderPath => string.Equals(normalizedPath, folderPath, PathComparison) || normalizedPath.StartsWith(EnsureTrailingSeparator(folderPath), PathComparison));
    }

    /// <summary>Resolves the list of physical VFS series directories associated with a series across all import roots. Respects Primary ID overrides and movie structures.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="metadataService">Metadata service used for override resolution.</param>
    /// <returns>An enumerable of absolute directory paths.</returns>
    public static IEnumerable<string> ResolveSeriesVfsPaths(IShokoSeries series, IMetadataService metadataService)
    {
        var roots = new HashSet<string>(PathComparer);
        string rootName = ResolveRootFolderName();
        string movieRootName = ResolveMovieRootFolderName();
        int folderId = series.GetPrimaryId(metadataService);

        var (doStandard, doMovie) = MapHelper.GetGenerationModes(MapHelper.IsMovie(series), Settings.Advanced.MovieGenerationMode);
        var fileData = MapHelper.GetConsolidatedSeriesFileData(series, metadataService);

        foreach (var mapping in fileData.Mappings)
        {
            var location = mapping.Video.Files.FirstOrDefault(static file => IsVfsEnabledFolder(file.ManagedFolder) && !string.IsNullOrWhiteSpace(file.Path));
            if (location == null)
                continue;

            string? importRoot = ResolveImportRootPath(location);
            string? vfsBase = ResolveVfsBasePath(location.ManagedFolder, importRoot);
            if (string.IsNullOrWhiteSpace(vfsBase))
                continue;

            if (doStandard)
                roots.Add(Path.Combine(vfsBase, rootName, folderId.ToString()));

            if (doMovie && mapping.PrimaryEpisode.Type == EpisodeType.Episode)
                roots.Add(Path.Combine(vfsBase, movieRootName, mapping.PrimaryEpisode.ID.ID));
        }

        return roots;
    }

    /// <summary>Returns distinct, non-empty managed folder paths configured in Shoko.</summary>
    /// <param name="videoService">Shoko video service.</param>
    /// <param name="onlyVfsEnabled">When <c>true</c>, restricts results to folders eligible for VFS generation.</param>
    /// <param name="requireExists">When <c>true</c>, filters out folders that do not currently exist on disk.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe directory checks.</param>
    /// <returns>A list of managed folder paths.</returns>
    public static List<string> GetManagedFolderPaths(IVideoService videoService, bool onlyVfsEnabled = false, bool requireExists = false, IFileSystem? fileSystem = null) =>
        SelectManagedFolderPaths(videoService, static folder => folder.Path, onlyVfsEnabled, requireExists, fileSystem);

    /// <summary>Projects distinct, non-empty paths across configured managed folders using the supplied selector.</summary>
    /// <param name="videoService">Shoko video service.</param>
    /// <param name="selector">Projection returning a path for each managed folder.</param>
    /// <param name="onlyVfsEnabled">When <c>true</c>, restricts results to folders eligible for VFS generation.</param>
    /// <param name="requireExists">When <c>true</c>, filters out directories that do not currently exist on disk.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe directory checks.</param>
    /// <returns>A list of distinct non-empty directory paths.</returns>
    private static List<string> SelectManagedFolderPaths(IVideoService videoService, Func<IManagedFolder, string?> selector, bool onlyVfsEnabled, bool requireExists, IFileSystem? fileSystem) =>
        [
            .. (videoService.GetAllManagedFolders() ?? [])
                .Where(folder => !onlyVfsEnabled || IsVfsEnabledFolder(folder))
                .Select(selector)
                .Where(path => !string.IsNullOrWhiteSpace(path) && (!requireExists || (fileSystem?.DirectoryExists(path) ?? Directory.Exists(path))))
                .OfType<string>()
                .Distinct(PathComparer),
        ];

    /// <summary>Ensures the given directory path ends with the platform directory separator.</summary>
    /// <param name="path">The directory path to normalize.</param>
    /// <returns>The path guaranteed to end with a directory separator.</returns>
    private static string EnsureTrailingSeparator(string path) => Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;

    /// <summary>Checks whether a candidate path resolves inside a base directory without escaping it via traversal.</summary>
    /// <param name="candidatePath">The path to check.</param>
    /// <param name="baseDirectory">The allowed root directory.</param>
    /// <param name="allowEqual">When <c>true</c>, also permits the candidate path to match <paramref name="baseDirectory"/> itself.</param>
    /// <returns><c>true</c> if the candidate path resides inside the base directory; otherwise, <c>false</c>.</returns>
    public static bool IsPathUnderDirectory(string candidatePath, string baseDirectory, bool allowEqual = false)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(baseDirectory))
            return false;

        string fullBase = Path.GetFullPath(baseDirectory);
        string fullCandidate = Path.GetFullPath(candidatePath);
        string baseWithSeparator = EnsureTrailingSeparator(fullBase);
        return allowEqual
            ? string.Equals(fullCandidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), fullBase.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), PathComparison)
                || fullCandidate.StartsWith(baseWithSeparator, PathComparison)
            : fullCandidate.StartsWith(baseWithSeparator, PathComparison);
    }

    #endregion

    #region Folder & Ignore Res.

    /// <summary>Resolves a finalized folder name by sanitizing user input and falling back to a default value if necessary.</summary>
    /// <param name="configured">The raw folder name string obtained from the configuration settings.</param>
    /// <param name="defaultName">The hardcoded default name to use as a fallback if the configured value is invalid.</param>
    /// <returns>A sanitized folder name string safe for use in filesystem paths.</returns>
    private static string ResolveFolderName(string configured, string defaultName)
    {
        var name = string.IsNullOrWhiteSpace(configured) ? defaultName : configured.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.IsPathRooted(name))
            name = Path.GetFileName(name);
        var sanitized = VfsHelper.SanitizeName(name);
        return (string.IsNullOrWhiteSpace(sanitized) || sanitized == "Unknown") ? defaultName : sanitized;
    }

    /// <summary>Resolves the VFS root folder name.</summary>
    /// <param name="settings">Optional configuration settings override.</param>
    /// <returns>The sanitized VFS root folder name.</returns>
    public static string ResolveRootFolderName(RelayConfig? settings = null) => ResolveFolderName((settings ?? Settings).Advanced.VfsRootPath, ShokoRelayConstants.FolderVfsDefault);

    /// <summary>Resolves the standalone Movies VFS root folder name.</summary>
    /// <param name="settings">Optional configuration settings override.</param>
    /// <returns>The sanitized standalone movies VFS root folder name.</returns>
    public static string ResolveMovieRootFolderName(RelayConfig? settings = null) => ResolveFolderName((settings ?? Settings).Advanced.MovieVfsRootPath, ShokoRelayConstants.FolderMoviesDefault);

    /// <summary>Resolves the anime themes folder name.</summary>
    /// <param name="settings">Optional configuration settings override.</param>
    /// <returns>The sanitized AnimeThemes folder name.</returns>
    public static string ResolveAnimeThemesFolderName(RelayConfig? settings = null) => ResolveFolderName((settings ?? Settings).Advanced.AnimeThemesRootPath, ShokoRelayConstants.FolderAnimeThemesDefault);

    /// <summary>Resolves the collection metadata folder name.</summary>
    /// <param name="settings">Optional configuration settings override.</param>
    /// <returns>The sanitized collection metadata folder name.</returns>
    public static string ResolveCollectionMetadataFolderName(RelayConfig? settings = null) =>
        ResolveFolderName((settings ?? Settings).Advanced.CollectionMetadataRootPath, ShokoRelayConstants.FolderCollectionMetadataDefault);

    /// <summary>Resolves the absolute AnimeThemes root directory when <see cref="AdvancedConfig.AnimeThemesRootPath"/> is rooted and hard links are active; otherwise <c>null</c>.</summary>
    /// <param name="settings">Optional configuration settings override.</param>
    /// <returns>The normalized absolute AnimeThemes path, or <c>null</c> when per-root folder mode applies.</returns>
    public static string? ResolveAnimeThemesAbsolutePath(RelayConfig? settings = null)
    {
        var effectiveSettings = settings ?? Settings;
        string configured = effectiveSettings.Advanced.AnimeThemesRootPath;
        return ShouldUseHardLinks(effectiveSettings) && !string.IsNullOrWhiteSpace(configured) && Path.IsPathRooted(configured) ? TrimRoot(configured, fullPath: true) : null;
    }

    /// <summary>Returns all active AnimeThemes root directories across managed folders, or the single configured absolute directory when active.</summary>
    /// <param name="videoService">Shoko video service.</param>
    /// <param name="onlyVfsEnabled">When <c>true</c>, restricts per-root lookup to folders eligible for VFS generation.</param>
    /// <param name="requireExists">When <c>true</c>, filters out directories that do not currently exist on disk.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe directory checks.</param>
    /// <param name="settings">Optional configuration settings override.</param>
    /// <returns>A list of distinct AnimeThemes directory paths.</returns>
    public static List<string> GetAnimeThemesDirectories(IVideoService videoService, bool onlyVfsEnabled = false, bool requireExists = false, IFileSystem? fileSystem = null, RelayConfig? settings = null) =>
        GetRootedOrPerRootDirectories(ResolveAnimeThemesAbsolutePath(settings), ResolveAnimeThemesFolderName(settings), videoService, onlyVfsEnabled, requireExists, fileSystem);

    /// <summary>Returns active AnimeThemes root directories normalized as full paths with a trailing directory separator for prefix matching.</summary>
    /// <param name="videoService">Shoko video service.</param>
    /// <returns>A list of normalized AnimeThemes directory prefixes.</returns>
    public static List<string> GetNormalizedAnimeThemesDirectories(IVideoService videoService) =>
        [.. GetAnimeThemesDirectories(videoService, onlyVfsEnabled: true).Select(static directory => EnsureTrailingSeparator(Path.GetFullPath(directory)))];

    /// <summary>Determines whether a rooted file source path originates under any normalized AnimeThemes directory.</summary>
    /// <param name="source">The source path to inspect.</param>
    /// <param name="normalizedThemeDirs">Normalized directory prefixes from <see cref="GetNormalizedAnimeThemesDirectories"/>.</param>
    /// <returns><c>true</c> if <paramref name="source"/> is rooted inside an AnimeThemes directory; otherwise, <c>false</c>.</returns>
    public static bool IsAnimeThemesSourcePath(string? source, IReadOnlyList<string> normalizedThemeDirs) => TryGetAnimeThemesRelativePath(source, normalizedThemeDirs, out _);

    /// <summary>Attempts to strip a matching normalized AnimeThemes directory prefix from a rooted file source path.</summary>
    /// <param name="source">The source path to inspect.</param>
    /// <param name="normalizedThemeDirs">Normalized directory prefixes from <see cref="GetNormalizedAnimeThemesDirectories"/>.</param>
    /// <param name="relativePath">Outputs the normalized forward-slash relative path without leading slashes when matched.</param>
    /// <returns><c>true</c> if <paramref name="source"/> resides under one of <paramref name="normalizedThemeDirs"/>; otherwise, <c>false</c>.</returns>
    public static bool TryGetAnimeThemesRelativePath(string? source, IReadOnlyList<string> normalizedThemeDirs, out string relativePath)
    {
        relativePath = string.Empty;
        if (string.IsNullOrEmpty(source) || !Path.IsPathRooted(source))
            return false;

        string fullSource = Path.GetFullPath(source);
        foreach (string themeDir in normalizedThemeDirs)
            if (fullSource.StartsWith(themeDir, PathComparison))
            {
                relativePath = fullSource[themeDir.Length..].ToForwardSlashes().TrimLeadingSlashes();
                return relativePath.Length > 0;
            }

        return false;
    }

    /// <summary>Determines whether a symbolic link target belongs to the configured AnimeThemes repository.</summary>
    /// <param name="filePath">The symbolic link path on disk.</param>
    /// <param name="linkTarget">The raw symbolic link target string, or <c>null</c> if not a symbolic link.</param>
    /// <param name="fileSystem">Shoko file system service used to resolve targets against an absolute AnimeThemes root.</param>
    /// <param name="themeRootName">The configured AnimeThemes folder name.</param>
    /// <param name="absoluteThemeRoot">The configured absolute AnimeThemes directory path, or <c>null</c>.</param>
    /// <returns><c>true</c> if the symlink points into the AnimeThemes repository; otherwise, <c>false</c>.</returns>
    public static bool IsAnimeThemesSymlinkTarget(string filePath, string? linkTarget, IFileSystem fileSystem, string themeRootName, string? absoluteThemeRoot) =>
        linkTarget != null
        && (
            linkTarget.Contains(themeRootName, StringComparison.OrdinalIgnoreCase)
            || (absoluteThemeRoot != null && fileSystem.ResolveSymbolicLink(filePath) is { } resolvedTarget && IsPathUnderDirectory(resolvedTarget, absoluteThemeRoot))
        );

    /// <summary>Returns all active collection metadata directories across managed folders, or the single configured absolute directory when active.</summary>
    /// <param name="videoService">Shoko video service.</param>
    /// <param name="onlyVfsEnabled">When <c>true</c>, restricts per-root lookup to folders eligible for VFS generation.</param>
    /// <param name="requireExists">When <c>true</c>, filters out directories that do not currently exist on disk.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe directory checks.</param>
    /// <param name="settings">Optional configuration settings override.</param>
    /// <returns>A list of distinct collection metadata directory paths.</returns>
    public static List<string> GetCollectionMetadataDirectories(
        IVideoService videoService,
        bool onlyVfsEnabled = false,
        bool requireExists = false,
        IFileSystem? fileSystem = null,
        RelayConfig? settings = null
    ) => GetRootedOrPerRootDirectories(ResolveCollectionMetadataAbsolutePath(settings), ResolveCollectionMetadataFolderName(settings), videoService, onlyVfsEnabled, requireExists, fileSystem);

    /// <summary>Returns either a configured absolute directory or the matching subfolder inside each managed folder.</summary>
    /// <param name="absolutePath">Resolved absolute directory path, or <c>null</c> to use per-root subfolders.</param>
    /// <param name="folderName">Per-root subfolder name.</param>
    /// <param name="videoService">Shoko video service.</param>
    /// <param name="onlyVfsEnabled">When <c>true</c>, restricts per-root lookup to folders eligible for VFS generation.</param>
    /// <param name="requireExists">When <c>true</c>, filters out directories that do not currently exist on disk.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe directory checks.</param>
    /// <returns>A list of distinct directory paths.</returns>
    private static List<string> GetRootedOrPerRootDirectories(string? absolutePath, string folderName, IVideoService videoService, bool onlyVfsEnabled, bool requireExists, IFileSystem? fileSystem)
    {
        bool DirectoryExists(string path) => fileSystem?.DirectoryExists(path) ?? Directory.Exists(path);
        return absolutePath != null
            ? !requireExists || DirectoryExists(absolutePath)
                ? [absolutePath]
                : []
            : [.. GetManagedFolderPaths(videoService, onlyVfsEnabled).Select(root => Path.Combine(root, folderName)).Where(path => !requireExists || DirectoryExists(path)).Distinct(PathComparer)];
    }

    /// <summary>Resolves the absolute Collection Metadata directory when <see cref="AdvancedConfig.CollectionMetadataRootPath"/> is rooted; otherwise <c>null</c>.</summary>
    /// <param name="settings">Optional configuration settings override.</param>
    /// <returns>The normalized absolute Collection Metadata path, or <c>null</c> when per-root folder mode applies.</returns>
    public static string? ResolveCollectionMetadataAbsolutePath(RelayConfig? settings = null)
    {
        string configured = (settings ?? Settings).Advanced.CollectionMetadataRootPath;
        return !string.IsNullOrWhiteSpace(configured) && Path.IsPathRooted(configured) ? TrimRoot(configured, fullPath: true) : null;
    }

    /// <summary>Assembles a unique set of folder names that should be ignored by VFS and Link operations based on current settings.</summary>
    /// <param name="settings">The current relay configuration.</param>
    /// <returns>A HashSet of folder names.</returns>
    public static HashSet<string> GetIgnoredFolderNames(RelayConfig settings) => GetIgnoredCache(settings).Names;

    /// <summary>Builds and caches single-segment folder names and multi-segment relative exclusion paths for the specified settings instance.</summary>
    /// <param name="settings">The current relay configuration.</param>
    /// <returns>The cached <see cref="IgnoreCacheEntry"/>.</returns>
    private static IgnoreCacheEntry GetIgnoredCache(RelayConfig settings)
    {
        if (s_ignoreCache is { } cached && ReferenceEquals(cached.Settings, settings))
            return cached;

        lock (s_ignoreLock)
        {
            if (s_ignoreCache is { } rechecked && ReferenceEquals(rechecked.Settings, settings))
                return rechecked;

            string? absoluteThemePath = ResolveAnimeThemesAbsolutePath(settings);
            string? absoluteCollectionPath = ResolveCollectionMetadataAbsolutePath(settings);
            var baseIgnored = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ResolveRootFolderName(settings), ResolveMovieRootFolderName(settings) };
            if (absoluteThemePath is null)
                baseIgnored.Add(ResolveAnimeThemesFolderName(settings));
            if (absoluteCollectionPath is null)
                baseIgnored.Add(ResolveCollectionMetadataFolderName(settings));
            var multi = new List<string>();
            foreach (var folder in (settings.Advanced.FolderExclusions ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string trimmed = NormalizeSeparators(folder).TrimSlashes();
                if (trimmed.Contains(Path.DirectorySeparatorChar))
                    multi.Add(trimmed);
                else if (trimmed.Length > 0)
                    baseIgnored.Add(trimmed);
            }

            var ignored = new HashSet<string>(baseIgnored, StringComparer.OrdinalIgnoreCase);

            // If Plex Local Extras are enabled, automatically include the standard Plex extra subdirectories in the ignore list.
            // This prevents Shoko from attempting to index these files, removing the need for manual user intervention for show and season-level extras.
            if (settings.Advanced.PlexLocalExtras)
                foreach (var extraDir in PlexConstants.LocalExtraDirs)
                    ignored.Add(extraDir);

            var managedExclusions = (settings.Advanced.ManagedFolderExclusions ?? "")
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return s_ignoreCache = new IgnoreCacheEntry(settings, ignored, baseIgnored, [.. multi], managedExclusions, absoluteThemePath, absoluteCollectionPath);
        }
    }

    /// <summary>Normalizes directory separators to the current platform's standard.</summary>
    /// <param name="path">The filesystem path to normalize.</param>
    /// <returns>A path string utilizing platform-specific directory separators.</returns>
    public static string NormalizeSeparators(string path) => path.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);

    /// <summary>Normalizes directory separators in a path string to forward slashes (<c>'/'</c>).</summary>
    /// <param name="path">The path string to normalize.</param>
    /// <returns>A path string using forward slashes, or an empty string if null.</returns>
    public static string ToForwardSlashes(this string? path) => path?.Replace('\\', '/') ?? string.Empty;

    /// <summary>Trims leading directory separators (both '/' and '\\') from a path string in a null-safe manner.</summary>
    /// <param name="path">The path string to trim.</param>
    /// <returns>A string without leading directory separators, or an empty string if null.</returns>
    public static string TrimLeadingSlashes(this string? path) => path?.TrimStart('/', '\\') ?? string.Empty;

    /// <summary>Trims leading and trailing directory separators (both '/' and '\\') from a path string in a null-safe manner.</summary>
    /// <param name="path">The path string to trim.</param>
    /// <returns>A string without leading or trailing directory separators, or an empty string if null.</returns>
    public static string TrimSlashes(this string? path) => path?.Trim('/', '\\') ?? string.Empty;

    /// <summary>Determines if any segment of a path or the file itself should be ignored based on current settings.</summary>
    /// <param name="path">The absolute or relative path to evaluate.</param>
    /// <param name="videoService">Shoko video service to check for valid extensions when validating inline extras.</param>
    /// <param name="settings">The current relay configuration.</param>
    /// <param name="ignoredNames">Optional pre-computed set of ignored folder names for performance.</param>
    /// <param name="relativeTo">Optional managed folder root used to isolate relative path segments.</param>
    /// <param name="isDirectory">Whether the path represents a directory rather than a file.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe sibling checks.</param>
    /// <param name="isDirectoryResolver">Optional lazy resolver evaluated only when inline extra matching needs to distinguish files from directories.</param>
    /// <param name="ignorePlexLocalExtras">Whether Plex local extra folders and inline extra files should be treated as ignored.</param>
    /// <returns>True if any segment of the path or the filename matches an ignore rule.</returns>
    public static bool IsPathIgnored(
        string path,
        IVideoService videoService,
        RelayConfig settings,
        HashSet<string>? ignoredNames = null,
        string? relativeTo = null,
        bool isDirectory = false,
        IFileSystem? fileSystem = null,
        Func<bool>? isDirectoryResolver = null,
        bool ignorePlexLocalExtras = true
    )
    {
        if (string.IsNullOrEmpty(path))
            return false;

        static bool TryMakeRelative(string rootPath, string fullPath, out string relative)
        {
            relative = string.Empty;
            try
            {
                string relativePath = Path.GetRelativePath(rootPath, fullPath);
                if (
                    relativePath != ".."
                    && !relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    && !relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal)
                    && !Path.IsPathRooted(relativePath)
                )
                {
                    relative = relativePath;
                    return true;
                }
            }
            catch { }
            return false;
        }

        string originalPath = path;
        if (!string.IsNullOrEmpty(relativeTo))
        {
            if (TryMakeRelative(relativeTo, path, out var relativePath))
                path = relativePath;
        }
        else if (Path.IsPathRooted(path))
        {
            var matchedRoot = FindContainingManagedRoot(path, videoService);
            if (matchedRoot != null && TryMakeRelative(matchedRoot, path, out var relativePath))
                path = relativePath;
        }

        var ignoreCache = GetIgnoredCache(settings);
        var plexLocalExtras = settings.Advanced.PlexLocalExtras && ignorePlexLocalExtras;
        if (Path.IsPathRooted(originalPath) && (ignoreCache.AbsoluteThemePath != null || ignoreCache.AbsoluteCollectionPath != null))
        {
            bool matchesAbsTheme = ignoreCache.AbsoluteThemePath != null && IsPathUnderDirectory(originalPath, ignoreCache.AbsoluteThemePath, allowEqual: true);
            bool matchesAbsCollection = ignoreCache.AbsoluteCollectionPath != null && IsPathUnderDirectory(originalPath, ignoreCache.AbsoluteCollectionPath, allowEqual: true);
            if (matchesAbsTheme || matchesAbsCollection)
            {
                var managedRoots = (videoService.GetAllManagedFolders() ?? []).Select(static folder => TrimRoot(folder.Path)).OfType<string>().ToHashSet(PathComparer);
                if ((matchesAbsTheme && !managedRoots.Contains(ignoreCache.AbsoluteThemePath!)) || (matchesAbsCollection && !managedRoots.Contains(ignoreCache.AbsoluteCollectionPath!)))
                    return true;
            }
        }
        var names = ignoredNames ?? (ignorePlexLocalExtras ? ignoreCache.Names : ignoreCache.BaseNames);
        var alternateLookup = names.GetAlternateLookup<ReadOnlySpan<char>>();
        int lastSeparatorIndex = -1;

        int end;
        for (int start = 0; start < path.Length; start = end + 1)
        {
            int relativeEnd = path.AsSpan(start).IndexOfAny(s_pathSeparators);
            end = relativeEnd < 0 ? path.Length : start + relativeEnd;

            if (end > start)
            {
                var segment = path.AsSpan(start, end - start);
                if (alternateLookup.Contains(segment) || (plexLocalExtras && VfsHelper.LocalExtraDirRegex().IsMatch(segment)))
                    return true;
            }

            if (relativeEnd >= 0)
                lastSeparatorIndex = end;
        }

        var multiSegments = ignoreCache.MultiSegments;
        if (multiSegments.Length > 0)
        {
            string normalizedRelativePath = NormalizeSeparators(path).Trim(Path.DirectorySeparatorChar);
            foreach (var multi in multiSegments)
                if (
                    normalizedRelativePath.Equals(multi, StringComparison.OrdinalIgnoreCase)
                    || normalizedRelativePath.StartsWith(multi + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || normalizedRelativePath.EndsWith(Path.DirectorySeparatorChar + multi, StringComparison.OrdinalIgnoreCase)
                    || normalizedRelativePath.Contains(Path.DirectorySeparatorChar + multi + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                )
                    return true;
        }

        if (plexLocalExtras)
        {
            var fileSpan = path.AsSpan(lastSeparatorIndex >= 0 ? lastSeparatorIndex + 1 : 0);
            int lastDot = fileSpan.LastIndexOf('.');
            var nameWithoutExt = lastDot >= 0 ? fileSpan[..lastDot] : fileSpan;

            if (nameWithoutExt.Length > 0 && VfsHelper.IsLocalExtraFile(nameWithoutExt, out int suffixIndex) && !(isDirectoryResolver?.Invoke() ?? isDirectory))
            {
                string? dir = Path.GetDirectoryName(originalPath);
                if (string.IsNullOrEmpty(dir))
                    dir = ".";

                try
                {
                    var expectedBase = nameWithoutExt[..suffixIndex];
                    IEnumerable<string> siblingFiles = fileSystem != null ? fileSystem.GetFilePaths(dir) : Directory.EnumerateFiles(dir, "*");
                    foreach (var file in siblingFiles)
                        if (Path.GetFileNameWithoutExtension(file.AsSpan()).Equals(expectedBase, PathComparison) && videoService.IsAllowedVideoExtension(file))
                            return true;
                }
                catch { }
            }
        }

        return false;
    }

    #endregion
}
