using System.Text.Json;
using Shoko.Abstractions.Video.Services;
using ShokoRelay.AnimeThemes;

namespace ShokoRelay.Vfs;

/// <summary>Maintains thread-safe pre-serialized caches for the full VFS tree, summary browser tree, and per-series detail payloads.</summary>
public static class VfsTreeCache
{
    #region State

    /// <summary>Cached serialized JSON payload of the full VFS tree to bypass redundant disk and LINQ processing.</summary>
    private static string? s_cachedTreeJson;

    /// <summary>Cached serialized lightweight summary JSON payload (without nested files/seasons) for fast VFS Browser initial loads.</summary>
    private static string? s_cachedSummaryJson;

    /// <summary>Pre-serialized per-series detail JSON keyed by <c>(RootName, SeriesId)</c> for instant lazy expansion.</summary>
    private static Dictionary<(string RootName, int SeriesId), string> s_cachedSeriesNodesJson = [];

    /// <summary>Last write timestamp of the blueprint file used to invalidate the cached JSON.</summary>
    private static DateTime s_lastBlueprintWriteUtc = DateTime.MinValue;

    /// <summary>Last blueprint save version used to invalidate the cached JSON.</summary>
    private static long s_lastBlueprintVersion = -1;

    /// <summary>Last Theme.mp3 cache version used to invalidate the cached JSON.</summary>
    private static long s_lastMp3CacheVersion = -1;

    /// <summary>Lock object for synchronizing tree cache updates.</summary>
    private static readonly Lock s_treeCacheLock = new();

    #endregion

    #region Public API

    /// <summary>Pre-warms the cached VFS tree payloads on startup when <c>vfs_blueprint.cache</c> exists.</summary>
    /// <param name="videoService">Shoko video service.</param>
    /// <param name="mp3Generator">AnimeThemes MP3 generator providing cached <c>Theme.mp3</c> slugs.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the cache warm-up operation.</returns>
    public static Task WarmAsync(IVideoService videoService, AnimeThemesMp3Generator mp3Generator, ILogger logger, CancellationToken cancellationToken = default) =>
        File.Exists(VfsShared.BlueprintFilePath) ? EnsureLoadedAsync(videoService, mp3Generator, logger, summaryEtag: true, cancellationToken) : Task.CompletedTask;

    /// <summary>Ensures the full tree, summary tree, and per-series detail JSON caches are current and returns them alongside the active ETag.</summary>
    /// <param name="videoService">Shoko video service.</param>
    /// <param name="mp3Generator">AnimeThemes MP3 generator providing cached <c>Theme.mp3</c> slugs.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="summaryEtag">Whether to generate the ETag for summary mode or full mode.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Cached JSON payloads and the active ETag string.</returns>
    public static async Task<(string? FullJson, string? SummaryJson, Dictionary<(string RootName, int SeriesId), string>? SeriesNodes, string ETag)> EnsureLoadedAsync(
        IVideoService videoService,
        AnimeThemesMp3Generator mp3Generator,
        ILogger logger,
        bool summaryEtag,
        CancellationToken cancellationToken
    )
    {
        var mp3Cache = mp3Generator.GetCachedThemeMp3s();
        var mp3CacheVersion = mp3Generator.CacheVersion;
        var lastWrite = File.GetLastWriteTimeUtc(VfsShared.BlueprintFilePath);
        var version = VfsShared.BlueprintVersion;
        string currentEtag = $"\"vfs-{(summaryEtag ? "s-" : "")}{version}-{mp3CacheVersion}-{lastWrite.Ticks}\"";

        lock (s_treeCacheLock)
            if (s_cachedTreeJson != null && s_cachedSummaryJson != null && s_lastBlueprintWriteUtc == lastWrite && s_lastBlueprintVersion == version && s_lastMp3CacheVersion == mp3CacheVersion)
                return (s_cachedTreeJson, s_cachedSummaryJson, s_cachedSeriesNodesJson, currentEtag);

        try
        {
            var normalizedMp3Cache = new Dictionary<string, (string Slug, string Upgrade)>(StringComparer.OrdinalIgnoreCase);
            foreach (var (folderPath, rawValue) in mp3Cache)
            {
                var parts = (rawValue ?? string.Empty).Split('|', 2);
                normalizedMp3Cache[folderPath.Replace('\\', '/').TrimEnd('/')] = (parts[0], parts.Length > 1 ? parts[1] : string.Empty);
            }

            // Steps out of a Season/Specials subfolder to locate the series' physical directory for Theme.mp3 cache lookups
            static string? ResolveSeriesPhysicalDir(string? sourcePath)
            {
                if (string.IsNullOrWhiteSpace(sourcePath))
                    return null;

                string normalized = sourcePath.Replace('\\', '/');
                int slashIndex = normalized.LastIndexOf('/');
                if (slashIndex <= 0)
                    return null;

                string directDir = normalized[..slashIndex];
                int parentSlashIndex = directDir.LastIndexOf('/');
                string folderName = parentSlashIndex >= 0 ? directDir[(parentSlashIndex + 1)..] : directDir;
                return parentSlashIndex > 0 && VfsHelper.IsSeasonSubfolder(folderName) ? directDir[..parentSlashIndex] : directDir;
            }

            // Resolves Theme.mp3 existence, slug, upgrade status, tooltip text, and physical source directory
            object BuildThemeInfo(List<VfsBlueprintFile> rootFiles, List<VfsBlueprintSeason> seasons)
            {
                bool hasTheme = rootFiles.Any(static file => string.Equals(file.Name, "Theme.mp3", StringComparison.Ordinal));
                var validSeasons = seasons.Where(static season => season.Name.StartsWith("season", StringComparison.OrdinalIgnoreCase) || season.Name.Equals("specials", StringComparison.OrdinalIgnoreCase));
                var movieFiles = seasons.Where(static season => season.Name.StartsWith("Movie ❯ ", StringComparison.Ordinal)).SelectMany(static season => season.Files).ToList();
                var movieFile = movieFiles.FirstOrDefault(static file => !file.Name.Contains('/') && !file.Name.Contains('\\'))
                    ?? movieFiles.FirstOrDefault(static file => !file.Name.Replace('\\', '/').StartsWith("shorts/", StringComparison.OrdinalIgnoreCase));
                var firstFile = rootFiles.FirstOrDefault() ?? validSeasons.SelectMany(static season => season.Files).FirstOrDefault() ?? movieFile;

                string? sourceDir = ResolveSeriesPhysicalDir(firstFile?.Source);
                var (slug, upgrade) = (string.Empty, string.Empty);
                if (hasTheme && !string.IsNullOrWhiteSpace(firstFile?.Source))
                {
                    string normalizedSource = firstFile.Source.Replace('\\', '/');
                    int slashIndex = normalizedSource.LastIndexOf('/');
                    string? directDir = slashIndex > 0 ? normalizedSource[..slashIndex].TrimEnd('/') : null;
                    if ((directDir != null && normalizedMp3Cache.TryGetValue(directDir, out var directEntry)) || (sourceDir != null && normalizedMp3Cache.TryGetValue(sourceDir.TrimEnd('/'), out directEntry)))
                        (slug, upgrade) = directEntry;
                }

                bool isOp = !string.IsNullOrEmpty(slug) && AnimeThemesHelper.OpRegex().IsMatch(slug);
                bool isOp1 = !string.IsNullOrEmpty(slug) && AnimeThemesHelper.Op1Regex().IsMatch(slug);
                bool isOpAvail = hasTheme && !string.IsNullOrEmpty(upgrade);
                bool isOverridden = hasTheme && isOp && !isOp1;
                string state =
                    !hasTheme ? "missing"
                    : isOpAvail ? "op-avail"
                    : isOverridden ? "user-over"
                    : "exists";
                string tooltip = !hasTheme
                    ? "Theme.mp3 Missing (Click to Generate)"
                    : $"Theme.mp3 Exists{(string.IsNullOrEmpty(slug) ? string.Empty : $" ({slug})")}{(isOpAvail ? " (Opening Available)" : string.Empty)}";

                return new
                {
                    hasTheme,
                    slug,
                    upgrade,
                    state,
                    tooltip,
                    sourceDir,
                };
            }

            // Deduplicates root files and season files across multiple blueprint entries for the same series
            static (List<VfsBlueprintFile> RootFiles, List<VfsBlueprintSeason> Seasons) MergeSeriesEntries(IEnumerable<VfsBlueprintSeries> entries)
            {
                var rootFiles = entries.SelectMany(static series => series.RootFiles).DistinctBy(static file => (file.Name, file.Source)).ToList();
                var seasons = entries
                    .SelectMany(static series => series.Seasons)
                    .GroupBy(static season => season.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(static seasonGroup =>
                    {
                        var firstSeason = seasonGroup.First();
                        return firstSeason with { Files = [.. seasonGroup.SelectMany(static season => season.Files).DistinctBy(static file => (file.Name, file.Source))] };
                    })
                    .ToList();
                return (rootFiles, seasons);
            }

            // Separates flat root files from show-level local extra subfolder entries (e.g. "Scenes/extra.mkv")
            static (List<VfsBlueprintFile> DirectFiles, List<(string Folder, List<VfsBlueprintFile> Files)> LocalExtraGroups) PartitionRootFiles(List<VfsBlueprintFile> rawRootFiles)
            {
                var directFiles = new List<VfsBlueprintFile>();
                var extraGroups = new Dictionary<string, List<VfsBlueprintFile>>(StringComparer.OrdinalIgnoreCase);

                foreach (var file in rawRootFiles)
                {
                    string normalizedName = file.Name.Replace('\\', '/').TrimStart('/');
                    int slashIndex = normalizedName.IndexOf('/');
                    if (slashIndex <= 0)
                    {
                        directFiles.Add(file);
                        continue;
                    }

                    string folderName = normalizedName[..slashIndex];
                    string innerName = normalizedName[(slashIndex + 1)..];
                    if (!extraGroups.TryGetValue(folderName, out var list))
                        extraGroups[folderName] = list = [];
                    list.Add(new VfsBlueprintFile(innerName, file.Source));
                }

                return (
                    directFiles,
                    [
                        .. extraGroups
                            .OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                            .Select(static pair => (pair.Key, pair.Value.OrderBy(static file => file.Name, StringComparer.OrdinalIgnoreCase).ToList())),
                    ]
                );
            }

            var animeThemesDirs = VfsShared
                .GetAnimeThemesDirectories(videoService, onlyVfsEnabled: true)
                .Select(static directory => Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar)
                .ToList();

            // Detects movie subfolders containing local extra or attachment files rather than purely Shoko extras or AnimeThemes .webm files
            List<string> ResolveLocalMovieSubfolders(IEnumerable<VfsBlueprintFile> files)
            {
                var localSubfolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in files)
                {
                    string normalizedName = file.Name.Replace('\\', '/');
                    int slashIndex = normalizedName.IndexOf('/');
                    if (slashIndex <= 0)
                        continue;

                    string subFolderName = normalizedName[..slashIndex];
                    string innerName = normalizedName[(slashIndex + 1)..];
                    if (localSubfolders.Contains(subFolderName))
                        continue;

                    bool isAttach = subFolderName.EndsWith("_attach", StringComparison.OrdinalIgnoreCase);
                    bool isShokoExtra = VfsHelper.ShokoExtraFilePrefixRegex().IsMatch(innerName);
                    bool isAnimeTheme =
                        string.Equals(subFolderName, "Shorts", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrEmpty(file.Source)
                        && Path.IsPathRooted(file.Source)
                        && animeThemesDirs.Any(themeDir => Path.GetFullPath(file.Source).StartsWith(themeDir, VfsShared.PathComparison));

                    if (isAttach || (!isShokoExtra && !isAnimeTheme))
                        localSubfolders.Add(subFolderName);
                }
                return [.. localSubfolders];
            }

            // Projects movie, local extra, and standard season branches with display labels and metadata route keys
            List<object> ProjectSeasons(List<VfsBlueprintSeason> seasons, List<(string Folder, List<VfsBlueprintFile> Files)> localExtraGroups, int seriesId)
            {
                var movieSeasons = seasons.Where(static season => season.Name.StartsWith("Movie ❯ ", StringComparison.Ordinal)).ToList();
                var regularSeasons = seasons.Where(static season => !season.Name.StartsWith("Movie ❯ ", StringComparison.Ordinal)).ToList();
                var projected = new List<object>(seasons.Count + localExtraGroups.Count);

                for (int movieIndex = 0; movieIndex < movieSeasons.Count; movieIndex++)
                {
                    var movieSeason = movieSeasons[movieIndex];
                    string movieId = movieSeason.Name.Length > 8 ? movieSeason.Name[8..] : string.Empty;
                    string? metadataKey = !string.IsNullOrEmpty(movieId) ? $"m{movieId}" : null;
                    projected.Add(
                        new
                        {
                            name = movieSeason.Name,
                            displayName = movieSeasons.Count > 1 ? $"Movie {movieIndex + 1}" : "Movie",
                            isMovie = true,
                            isLocal = false,
                            seasonId = movieSeason.SeasonId,
                            metadataKey,
                            metadataLabel = metadataKey,
                            localSubfolders = ResolveLocalMovieSubfolders(movieSeason.Files),
                            files = movieSeason.Files,
                        }
                    );
                }

                foreach (var (folderName, extraFiles) in localExtraGroups)
                    projected.Add(
                        new
                        {
                            name = folderName,
                            displayName = folderName,
                            isMovie = false,
                            isLocal = true,
                            seasonId = (int?)null,
                            metadataKey = (string?)null,
                            metadataLabel = (string?)null,
                            files = extraFiles,
                        }
                    );

                foreach (var regularSeason in regularSeasons)
                    projected.Add(
                        new
                        {
                            name = regularSeason.Name,
                            displayName = regularSeason.Name,
                            isMovie = false,
                            isLocal = false,
                            seasonId = regularSeason.SeasonId,
                            metadataKey = regularSeason.SeasonId.HasValue ? $"{seriesId}s{regularSeason.SeasonId.Value}" : null,
                            metadataLabel = regularSeason.SeasonId.HasValue ? $"m{seriesId}s{regularSeason.SeasonId.Value}" : null,
                            files = regularSeason.Files,
                        }
                    );

                return projected;
            }

            // Normalize Managed Folder paths and effective VFS base paths to match blueprint keys consistently while filtering out VFS-disabled folders.
            var managedFolders = videoService
                .GetAllManagedFolders()
                ?.Where(VfsShared.IsVfsEnabledFolder)
                .Select(folder => new
                {
                    ManagedPath = VfsShared.TrimRoot(folder.Path) ?? string.Empty,
                    VfsBasePath = VfsShared.ResolveVfsBasePath(folder) ?? string.Empty,
                    folder.Name,
                })
                .ToList()
                ?? [];

            using var stream = VfsShared.OpenReadShared(VfsShared.BlueprintFilePath);
            var data = await JsonSerializer.DeserializeAsync<Dictionary<string, Dictionary<int, VfsBlueprintSeries>>>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (data == null)
                return (null, null, null, currentEtag);

            // Map blueprint entries to their friendly Shoko names and group them to prevent redundant tabs for sub-directories.
            var rawRoots = data.Select(root =>
                {
                    var parentDir = VfsShared.TrimRoot(Path.GetDirectoryName(root.Key)) ?? string.Empty;
                    var vfsBaseMatches = managedFolders.Where(folder => string.Equals(parentDir, folder.VfsBasePath, VfsShared.PathComparison)).ToList();
                    var match =
                        vfsBaseMatches.Count == 1
                            ? vfsBaseMatches[0]
                            : (vfsBaseMatches.Count == 0 ? managedFolders.FirstOrDefault(folder => string.Equals(parentDir, folder.ManagedPath, VfsShared.PathComparison)) : null);
                    var fallback = Path.GetFileName(parentDir);
                    string tabName = match?.Name ?? (!string.IsNullOrEmpty(fallback) ? fallback : (!string.IsNullOrEmpty(parentDir) ? parentDir : "Unknown"));

                    return new { Name = tabName, Series = root.Value.Values };
                })
                .GroupBy(rootGroup => rootGroup.Name)
                .Select(group =>
                {
                    // Safely merge TV and Movie blueprint entries sharing the same Shoko Series ID within a unified root tab
                    var mergedSeries = group
                        .SelectMany(static entry => entry.Series)
                        .GroupBy(static series => series.SeriesId)
                        .Select(seriesGroup =>
                        {
                            var first = seriesGroup.First();
                            var (rootFiles, seasons) = MergeSeriesEntries(seriesGroup);
                            return (first, rootFiles, seasons);
                        })
                        .OrderBy(static item => item.first.Title ?? string.Empty)
                        .ToList();

                    return (Name: group.Key, Series: mergedSeries);
                })
                .OrderBy(static root => root.Name)
                .ToList();

            var projectedRoots = new List<object>();
            var summaryRoots = new List<object>();
            var seriesNodes = new Dictionary<(string RootName, int SeriesId), string>();

            if (rawRoots.Count > 1)
            {
                var allFullSeries = new List<object>();
                var allSummarySeries = new List<object>();

                foreach (
                    var seriesGroup in rawRoots
                        .SelectMany(static root => root.Series.Select(static item => item.first with { RootFiles = item.rootFiles, Seasons = item.seasons }))
                        .GroupBy(static series => series.SeriesId)
                        .OrderBy(static seriesGroup => seriesGroup.First().Title ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                )
                {
                    var first = seriesGroup.First();
                    var (rootFiles, seasons) = MergeSeriesEntries(seriesGroup);
                    var (directFiles, localExtras) = PartitionRootFiles(rootFiles);
                    var projectedSeasons = ProjectSeasons(seasons, localExtras, first.SeriesId);
                    var theme = BuildThemeInfo(rootFiles, seasons);

                    allFullSeries.Add(
                        new
                        {
                            id = first.SeriesId,
                            anidbId = first.AnidbId,
                            title = first.Title,
                            rootFiles = directFiles,
                            seasons = projectedSeasons,
                            theme,
                        }
                    );
                    allSummarySeries.Add(
                        new
                        {
                            id = first.SeriesId,
                            anidbId = first.AnidbId,
                            title = first.Title,
                            theme,
                        }
                    );
                    seriesNodes[("All", first.SeriesId)] = JsonSerializer.Serialize(new { rootFiles = directFiles, seasons = projectedSeasons });
                }

                projectedRoots.Add(new { name = "All", series = allFullSeries });
                summaryRoots.Add(new { name = "All", series = allSummarySeries });
            }

            foreach (var (rootName, rootSeries) in rawRoots)
            {
                var rootFullSeries = new List<object>(rootSeries.Count);
                var rootSummarySeries = new List<object>(rootSeries.Count);

                foreach (var (first, rootFiles, seasons) in rootSeries)
                {
                    var (directFiles, localExtras) = PartitionRootFiles(rootFiles);
                    var projectedSeasons = ProjectSeasons(seasons, localExtras, first.SeriesId);
                    var theme = BuildThemeInfo(rootFiles, seasons);

                    rootFullSeries.Add(
                        new
                        {
                            id = first.SeriesId,
                            anidbId = first.AnidbId,
                            title = first.Title,
                            rootFiles = directFiles,
                            seasons = projectedSeasons,
                            theme,
                        }
                    );
                    rootSummarySeries.Add(
                        new
                        {
                            id = first.SeriesId,
                            anidbId = first.AnidbId,
                            title = first.Title,
                            theme,
                        }
                    );
                    seriesNodes[(rootName, first.SeriesId)] = JsonSerializer.Serialize(new { rootFiles = directFiles, seasons = projectedSeasons });
                }

                projectedRoots.Add(new { name = rootName, series = rootFullSeries });
                summaryRoots.Add(new { name = rootName, series = rootSummarySeries });
            }

            var fullJson = JsonSerializer.Serialize(new { roots = projectedRoots });
            var summaryJson = JsonSerializer.Serialize(new { roots = summaryRoots });
            var currentLastWrite = File.GetLastWriteTimeUtc(VfsShared.BlueprintFilePath);
            var currentVersion = VfsShared.BlueprintVersion;
            var currentMp3Version = mp3Generator.CacheVersion;

            lock (s_treeCacheLock)
            {
                if (currentLastWrite == lastWrite && currentVersion == version && currentMp3Version == mp3CacheVersion)
                {
                    s_cachedTreeJson = fullJson;
                    s_cachedSummaryJson = summaryJson;
                    s_cachedSeriesNodesJson = seriesNodes;
                    s_lastBlueprintWriteUtc = lastWrite;
                    s_lastBlueprintVersion = version;
                    s_lastMp3CacheVersion = currentMp3Version;
                }
            }

            return (fullJson, summaryJson, seriesNodes, currentEtag);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Shoko: Failed to parse VFS blueprint cache");
            return (null, null, null, currentEtag);
        }
    }

    #endregion
}
