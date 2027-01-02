using System.Diagnostics;
using Shoko.Abstractions.FileSystem;
using Shoko.Abstractions.Video.Enums;
using Shoko.Abstractions.Video.Services;
using ShokoRelay.AnimeThemes;

namespace ShokoRelay.Vfs;

/// <summary>Builds a virtual filesystem tree for Plex mapping metadata to conventions.</summary>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="assetLinker">VFS asset linker.</param>
/// <param name="videoService">Shoko video service.</param>
/// <param name="fileSystem">Shoko file system service.</param>
/// <param name="logger">Logger instance.</param>
public partial class VfsBuilder(IMetadataService metadataService, VfsAssetLinker assetLinker, IVideoService videoService, IFileSystem fileSystem, ILogger<VfsBuilder> logger)
{
    #region Public Interface

    /// <summary>Build or clean VFS for a single series ID.</summary>
    /// <param name="seriesId">Optional single series ID to process.</param>
    /// <param name="cleanRoot">Whether to delete existing VFS folders before building.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    /// <returns>A result object containing statistics and details for the log report.</returns>
    public VfsBuildResult Build(int? seriesId = null, bool cleanRoot = true, CancellationToken cancellationToken = default, IProgress<decimal>? progress = null) =>
        BuildInternal(seriesId.HasValue ? [seriesId.Value] : null, cleanRoot, cancellationToken, progress);

    /// <summary>Build or clean VFS for multiple series IDs.</summary>
    /// <param name="seriesIds">Collection of series IDs to process.</param>
    /// <param name="cleanRoot">Whether to delete existing VFS folders before building.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    /// <returns>A result object containing statistics and details for the log report.</returns>
    public VfsBuildResult Build(IReadOnlyCollection<int> seriesIds, bool cleanRoot = true, CancellationToken cancellationToken = default, IProgress<decimal>? progress = null) =>
        BuildInternal(seriesIds, cleanRoot, cancellationToken, progress);

    #endregion

    #region Core Build Logic

    /// <summary>Internal core logic for orchestrating a VFS build or clean run.</summary>
    /// <param name="seriesIds">Optional collection of series IDs to process.</param>
    /// <param name="cleanRoot">Whether to delete existing VFS folders before building.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    /// <returns>A result object containing statistics and details for the log report.</returns>
    private VfsBuildResult BuildInternal(IReadOnlyCollection<int>? seriesIds, bool cleanRoot, CancellationToken cancellationToken = default, IProgress<decimal>? progress = null)
    {
        var rootName = VfsShared.ResolveRootFolderName();
        var overlapping = videoService.GetAllManagedFolders()?.Select(folder => folder.Path).FirstOrDefault(path => !string.IsNullOrEmpty(path) && VfsHelper.IsInVfsRoot(path, out _));

        if (overlapping != null)
            throw new InvalidOperationException(
                $"VFS generation blocked: Shoko managed folder '{overlapping}' resides inside or matches the VFS directory. Remove this managed folder in Shoko's settings before generating."
            );

        // Refresh the override cache to catch any link changes made in Shoko since the last operation. This includes VFS Overrides and if MergeTmdbSeries is enabled auto merged TMDB series as well.
        OverrideHelper.Reload();

        var (stopwatch, created, skipped, seriesProcessed, planned) = (Stopwatch.StartNew(), 0, 0, 0, 0);
        var (videoLinks, sidecarLinks, extraLinks, hardlinks, symlinks) = (0, 0, 0, 0, 0);
        var perRootLinks = new ConcurrentDictionary<string, int>(VfsShared.PathComparer);
        var seriesDetailsBag = new ConcurrentBag<SeriesProcessDetails>();
        var cleanupDetails = new List<RootCleanupDetails>();
        var skippedDetailsBag = new ConcurrentBag<string>();
        var ignoredFolders = VfsShared.GetIgnoredFolderNames(Settings);
        var errorsBag = new ConcurrentBag<string>();
        var session = new VfsBuildSession(videoService);
        var skippedFolders = new List<string>();
        int enabledFolderCount = 0;
        foreach (var folder in videoService.GetAllManagedFolders() ?? [])
        {
            if (VfsShared.IsVfsEnabledFolder(folder))
            {
                enabledFolderCount++;
                continue;
            }

            string reason =
                folder.DropFolderType.HasFlag(DropFolderType.Source) && !folder.DropFolderType.HasFlag(DropFolderType.Destination)
                    ? $"[Source-Only] '{folder.Name}' (ID: {folder.ID}, Path: {folder.Path}, DropFolderType: {folder.DropFolderType}) -> Change Drop Type to 'None' or 'Destination' in Shoko to generate VFS links"
                    : $"[Excluded] '{folder.Name}' (ID: {folder.ID}, Path: {folder.Path}, DropFolderType: {folder.DropFolderType}) -> Matched 'Managed Folder Exclusions' setting";
            skippedFolders.Add(reason);
        }

        if (enabledFolderCount == 0 && skippedFolders.Count > 0)
            logger.LogWarning("VFS: No VFS-enabled managed folders found ({Count} skipped). Check Shoko DropFolderType ('Source' folders are excluded) and Managed Folder Exclusions.", skippedFolders.Count);
        bool isFiltered = seriesIds?.Count > 0;

        var blueprint = isFiltered ? VfsShared.LoadBlueprint() : new ConcurrentDictionary<string, ConcurrentDictionary<int, VfsBlueprintSeries>>(VfsShared.PathComparer);
        bool isCleanBuild = cleanRoot && !isFiltered;

        // Delete existing VFS roots on clean builds, then pre-create and verify every active root before spawning parallel workers
        bool movieModeEnabled = Settings.Advanced.MovieGenerationMode != MovieGenerationMode.Disabled;
        string movieRootName = VfsShared.ResolveMovieRootFolderName();
        var folders = (videoService.GetAllManagedFolders() ?? []).Where(folder => !string.IsNullOrWhiteSpace(folder.Path)).ToList();

        if (isCleanBuild)
        {
            logger.LogInformation("VFS: Performing global root cleanup...");
            foreach (var baseGroup in folders.GroupBy(folder => VfsShared.ResolveVfsBasePath(folder) ?? VfsShared.TrimRoot(folder.Path)!, VfsShared.PathComparer))
            {
                CleanVfsRoot(Path.Combine(baseGroup.Key, rootName), cleanupDetails, isMovieRoot: false);
                CleanVfsRoot(Path.Combine(baseGroup.Key, movieRootName), cleanupDetails, isMovieRoot: true);
            }

            var activeBases = folders.Select(folder => VfsShared.ResolveVfsBasePath(folder) ?? VfsShared.TrimRoot(folder.Path)!).ToHashSet(VfsShared.PathComparer);
            foreach (var managedRoot in folders.Select(folder => VfsShared.TrimRoot(folder.Path)!).Distinct(VfsShared.PathComparer))
                if (!activeBases.Contains(managedRoot))
                {
                    CleanVfsRoot(Path.Combine(managedRoot, rootName), cleanupDetails, isMovieRoot: false);
                    CleanVfsRoot(Path.Combine(managedRoot, movieRootName), cleanupDetails, isMovieRoot: true);
                }
        }

        var activeVfsRoots = new HashSet<string>(VfsShared.PathComparer);
        if (!Settings.Advanced.DisableVfsGeneration)
            foreach (var baseGroup in folders.GroupBy(folder => VfsShared.ResolveVfsBasePath(folder) ?? VfsShared.TrimRoot(folder.Path)!, VfsShared.PathComparer))
            {
                if (!baseGroup.Any(VfsShared.IsVfsEnabledFolder))
                    continue;

                string standardRoot = Path.Combine(baseGroup.Key, rootName);
                activeVfsRoots.Add(standardRoot);
                EnsureDirectory(standardRoot, session, isRoot: true);

                if (movieModeEnabled)
                {
                    string movieRoot = Path.Combine(baseGroup.Key, movieRootName);
                    activeVfsRoots.Add(movieRoot);
                    EnsureDirectory(movieRoot, session, isRoot: true);
                }
            }

        if (activeVfsRoots.Count > 0 && activeVfsRoots.All(session.UnavailableRoots.ContainsKey))
        {
            stopwatch.Stop();
            var unavailableErrors = session.UnavailableRoots.OrderBy(static pair => pair.Key, VfsShared.PathComparer).Select(static pair => $"VFS root unavailable '{pair.Key}': {pair.Value}").ToList();
            logger.LogError("VFS: Aborting build -> all {Count} active VFS root(s) are unavailable.", unavailableErrors.Count);
            return new VfsBuildResult(rootName, 0, 0, 0, 0, [], unavailableErrors, 0, [], cleanupDetails, stopwatch.Elapsed, skippedFolders);
        }

        // Resolve series list to process
        int consolidatedCount = 0;
        IEnumerable<IShokoSeries> seriesList;
        if (isFiltered)
        {
            var resolved = seriesIds!.Distinct().Select(id => (Id: id, Series: metadataService.GetShokoSeriesByID(id))).ToList();

            // Prune series that were completely deleted from Shoko's database
            foreach (var (id, series) in resolved.Where(item => item.Series == null))
            {
                var blueprintMovieIds = blueprint
                    .Values.SelectMany(rootDict => rootDict.TryGetValue(id, out var entry) ? entry.Seasons : [])
                    .Select(season => season.Name.StartsWith("Movie ❯ ", StringComparison.Ordinal) && int.TryParse(season.Name.AsSpan(8), out int episodeId) ? episodeId : 0)
                    .Where(episodeId => episodeId > 0)
                    .ToHashSet();
                PruneSeries(rootName, id, errorsBag.Add, blueprintMovieIds);
                foreach (var rootDict in blueprint.Values)
                    rootDict.TryRemove(id, out _);
            }

            seriesList = [.. resolved.Where(item => item.Series != null).Select(item => item.Series!)];
        }
        else
            seriesList = metadataService.GetAllShokoSeries() ?? [];

        if (EnforceTmdbNumbering)
        {
            // Group by primary ID and count how many secondary series are being merged
            var grouped = seriesList.GroupBy(series => OverrideHelper.GetPrimary(series.LocalID, metadataService)).ToList();
            seriesList = [.. grouped.Select(group => metadataService.GetShokoSeriesByID(group.Key) ?? group.First())];
            consolidatedCount = seriesList.Sum(series => Math.Max(0, OverrideHelper.GetGroup(series.LocalID, metadataService).Count - 1));

            // Remove stale secondary series entries from the blueprint (and disk on filtered builds) when series are merged via overrides
            foreach (var primarySeries in seriesList)
            {
                int primaryId = primarySeries.LocalID;
                bool doMovie = MapHelper.IsMovie(primarySeries) && Settings.Advanced.MovieGenerationMode != MovieGenerationMode.Disabled;
                foreach (int secondaryId in OverrideHelper.GetGroup(primaryId, metadataService).Where(id => id != primaryId))
                {
                    foreach (var rootDict in blueprint.Values)
                        rootDict.TryRemove(secondaryId, out _);
                    if (isFiltered)
                        PruneSeries(rootName, secondaryId, errorsBag.Add, pruneStandard: true, pruneMovies: !doMovie);
                }
            }
        }

        var seriesItems = seriesList.ToList();
        var itemProgress = progress.Throttle().ForItems(seriesItems.Count);
        itemProgress.Report(0);

        // Process series in parallel
        try
        {
            Parallel.ForEach(seriesItems, DefaultParallelOptions(cancellationToken), series =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var seriesStopwatch = Stopwatch.StartNew();

                    // SeriesNode structure: { id, anidbId, title, seasons: { "Season 1": [ { name, source } ] }, rootFiles: [ { name, source } ] }
                    var seasonsByRoot = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>(VfsShared.PathComparer);
                    var rootFilesByRoot = new Dictionary<string, Dictionary<string, string>>(VfsShared.PathComparer);
                    int folderId = series.GetPrimaryId(metadataService);

                    // Ensure stale entries for this series are removed across all roots before rebuilding its node.
                    foreach (var rootDict in blueprint.Values)
                        rootDict.TryRemove(folderId, out _);

                    var (
                        seriesCreated,
                        seriesSkipped,
                        seriesSkippedList,
                        seriesErrors,
                        seriesPlanned,
                        seriesVideoLinks,
                        seriesSidecarLinks,
                        seriesExtraLinks,
                        seriesHardlinks,
                        seriesSymlinks,
                        seriesPerRootLinks
                    ) = BuildSeries(series, rootName, isCleanBuild, isFiltered, ignoredFolders, session, (vfsRoot, season, fileName, source) =>
                    {
                        if (string.IsNullOrEmpty(season))
                        {
                            if (!rootFilesByRoot.TryGetValue(vfsRoot, out var rootFiles))
                                rootFilesByRoot[vfsRoot] = rootFiles = new(StringComparer.OrdinalIgnoreCase);
                            rootFiles.TryAdd(fileName, source ?? "Local Metadata");
                        }
                        else
                        {
                            if (!seasonsByRoot.TryGetValue(vfsRoot, out var rootSeasons))
                                seasonsByRoot[vfsRoot] = rootSeasons = new(StringComparer.OrdinalIgnoreCase);
                            if (!rootSeasons.TryGetValue(season, out var seasonDict))
                                rootSeasons[season] = seasonDict = new(StringComparer.OrdinalIgnoreCase);
                            seasonDict.TryAdd(fileName, source ?? "Local Metadata");
                        }
                    });

                    var rootsInvolved = rootFilesByRoot.Keys.Concat(seasonsByRoot.Keys).Distinct(VfsShared.PathComparer).ToList();
                    if (seriesCreated > 0 || rootsInvolved.Count > 0)
                        foreach (var root in rootsInvolved)
                        {
                            var rootFiles = rootFilesByRoot.GetValueOrDefault(root) ?? [];
                            var seasonMap = seasonsByRoot.GetValueOrDefault(root) ?? [];
                            blueprint
                                .GetOrAdd(root, _ => new())
                                .TryAdd(
                                    folderId,
                                    new VfsBlueprintSeries(
                                        folderId,
                                        series.AnidbAnimeID,
                                        TextHelper.ResolveFullSeriesTitles(series).DisplayTitle,
                                        rootFiles.OrderBy(file => file.Key).Select(file => new VfsBlueprintFile(file.Key, file.Value)),
                                        seasonMap
                                            .OrderBy(seasonEntry => GetSeasonSortKey(seasonEntry.Key))
                                            .Select(seasonEntry => new VfsBlueprintSeason(
                                                seasonEntry.Key,
                                                GetSeasonId(seasonEntry.Key),
                                                seasonEntry.Value.OrderBy(file => file.Key).Select(file => new VfsBlueprintFile(file.Key, file.Value))
                                            ))
                                    )
                                );
                        }

                    // Capture individual series details for the log report
                    bool isMovie = MapHelper.IsMovie(series);
                    bool doMovie = isMovie && Settings.Advanced.MovieGenerationMode != MovieGenerationMode.Disabled;
                    seriesDetailsBag.Add(new SeriesProcessDetails($"{series.GetDisplayTitle() ?? series.LocalID.ToString()} [{series.LocalID}]", seriesStopwatch.ElapsedMilliseconds, seriesCreated, doMovie));

                    if (seriesCreated > 0 || seriesErrors.Count > 0)
                        logger.LogDebug(
                            "VFS: Processed {Type} -> {DisplayTitle} [{LocalId}] ({CreatedCount} links created) in {ElapsedMs}ms",
                            doMovie ? "movie" : "series",
                            series.GetDisplayTitle(),
                            series.LocalID,
                            seriesCreated,
                            seriesStopwatch.ElapsedMilliseconds
                        );

                    Interlocked.Add(ref created, seriesCreated);
                    Interlocked.Add(ref skipped, seriesSkipped);
                    Interlocked.Add(ref planned, seriesPlanned);
                    Interlocked.Add(ref videoLinks, seriesVideoLinks);
                    Interlocked.Add(ref sidecarLinks, seriesSidecarLinks);
                    Interlocked.Add(ref extraLinks, seriesExtraLinks);
                    Interlocked.Add(ref hardlinks, seriesHardlinks);
                    Interlocked.Add(ref symlinks, seriesSymlinks);
                    foreach (var (rootPath, count) in seriesPerRootLinks)
                        perRootLinks.AddOrUpdate(rootPath, count, (_, existingCount) => existingCount + count);
                    foreach (var skippedItem in seriesSkippedList)
                        skippedDetailsBag.Add(skippedItem);
                    foreach (var error in seriesErrors)
                        errorsBag.Add(error);
                    Interlocked.Increment(ref seriesProcessed);
                    itemProgress.Increment();
                }
                catch (Exception exception)
                {
                    errorsBag.Add($"Failed series {series.GetDisplayTitle()} [{series.LocalID}]: {exception.Message}");
                    logger.LogError(exception, "VFS: Build failed for series -> {DisplayTitle} [{LocalId}]", series.GetDisplayTitle(), series.LocalID);
                    itemProgress.Increment();
                }
            });
        }
        catch (OperationCanceledException)
        {
            if (seriesProcessed > 0)
                VfsShared.SaveBlueprint(blueprint);
            throw;
        }

        foreach (var (failedRoot, reason) in session.UnavailableRoots.OrderBy(static pair => pair.Key, VfsShared.PathComparer))
            errorsBag.Add($"VFS root unavailable '{failedRoot}': {reason}");

        stopwatch.Stop(); // Capture total elapsed time here
        var errors = errorsBag.ToList();

        logger.LogInformation(
            "VFS: Build completed in {Elapsed}ms -> processed={Processed}, consolidated={Consolidated}, created={Created}, skipped={Skipped}, errors={Errors}",
            stopwatch.ElapsedMilliseconds,
            seriesProcessed,
            consolidatedCount,
            created,
            skipped,
            errors.Count
        );

        VfsShared.SaveBlueprint(blueprint);

        return new VfsBuildResult(
            rootName,
            seriesProcessed,
            consolidatedCount,
            created,
            skipped,
            [.. skippedDetailsBag],
            errors,
            planned,
            [.. seriesDetailsBag.OrderBy(item => item.Name)],
            cleanupDetails,
            stopwatch.Elapsed,
            skippedFolders,
            videoLinks,
            sidecarLinks,
            extraLinks,
            hardlinks,
            symlinks,
            new Dictionary<string, int>(perRootLinks, VfsShared.PathComparer)
        );
    }

    /// <summary>Builds the VFS structure for a specific series, synchronizing files with the expected layout.</summary>
    /// <param name="series">Shoko series metadata.</param>
    /// <param name="rootFolderName">Name of the VFS root folder.</param>
    /// <param name="cleanRoot">Whether to skip existence checks because the root was wiped.</param>
    /// <param name="isFiltered">Whether this is a filtered incremental build.</param>
    /// <param name="ignoredFolders">List of folders in Shoko destinations to exclude from processing.</param>
    /// <param name="session">Active build session context containing caches.</param>
    /// <param name="onLink">Callback to invoke when a link is confirmed as expected.</param>
    /// <returns>A tuple of counts and per-root tallies for the series.</returns>
    private (
        int Created,
        int Skipped,
        List<string> SkippedDetails,
        List<string> Errors,
        int Planned,
        int VideoLinks,
        int SidecarLinks,
        int ExtraLinks,
        int Hardlinks,
        int Symlinks,
        Dictionary<string, int> PerRootLinks
    ) BuildSeries(IShokoSeries series, string rootFolderName, bool cleanRoot, bool isFiltered, HashSet<string> ignoredFolders, VfsBuildSession session, Action<string, string, string, string?>? onLink = null)
    {
        var (displayTitle, _, _) = TextHelper.ResolveFullSeriesTitles(series);
        int folderId = series.GetPrimaryId(metadataService);
        var buildSettings = session.SettingsSnapshot;
        string movieRootName = session.MovieRootFolderName;

        var overrideSeries = session.OverrideSeriesCache.GetOrAdd(folderId, id =>
            [.. (session.EnforceTmdb ? OverrideHelper.GetGroup(id, metadataService) : [id]).Select(metadataService.GetShokoSeriesByID).OfType<IShokoSeries>()]
        );

        // Retrieve the files and episode mappings for a series, leveraging the build-session cache
        var fileData = !session.EnforceTmdb
            ? session.SeriesFileDataCache.GetOrAdd(series.LocalID, _ => MapHelper.GetSeriesFileData(series, metadataService))
            : session.SeriesFileDataCache.GetOrAdd(folderId, _ =>
                overrideSeries.Count <= 1
                    ? MapHelper.GetSeriesFileData(overrideSeries.FirstOrDefault() ?? series, metadataService)
                    : MapHelper.GetSeriesFileDataMerged(overrideSeries[0], overrideSeries.Skip(1).Cast<ISeries>(), metadataService)
            );

        if (!fileData.Mappings.Any())
        {
            var emptyErrors = new List<string>();
            PruneSeries(rootFolderName, folderId, emptyErrors.Add);
            return (0, 0, [], emptyErrors, 0, 0, 0, 0, 0, 0, new Dictionary<string, int>(VfsShared.PathComparer));
        }

        // Collect the base names of all source video files (including excluded Credits) to prevent them from being linked as series-level metadata
        var videoBaseNames = fileData.Mappings.Select(mapping => Path.GetFileNameWithoutExtension(mapping.FileName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!buildSettings.Advanced.IncludeStandardCredits)
            foreach (var groupSeries in overrideSeries)
            foreach (var creditEpisode in groupSeries.Episodes.Where(episode => episode.Type == EpisodeType.Credits && !MapHelper.IsHidden(episode)))
            foreach (var creditVideo in creditEpisode.Videos.Where(video => !video.IsIgnored))
                if (creditVideo.Files?.FirstOrDefault()?.Path is { Length: > 0 } creditPath)
                    videoBaseNames.Add(Path.GetFileNameWithoutExtension(creditPath));
        var coordCounts = fileData.Mappings.GroupBy(mapping => (mapping.Coords.Season, mapping.Coords.Episode, mapping.IsVariation)).ToDictionary(group => group.Key, group => group.Count());
        int episodePad = Math.Max(
            2,
            fileData.Mappings.Where(mapping => mapping.Coords.Season >= 0).DefaultIfEmpty().Max(mapping => mapping?.Coords.EndEpisode ?? mapping?.Coords.Episode ?? 1).ToString().Length
        );
        var extraPad = fileData.Mappings.Where(mapping => mapping.Coords.Season < 0).GroupBy(mapping => mapping.Coords.Season).ToDictionary(group => group.Key, group => group.Count() > 9 ? 2 : 1);
        bool skipCheck = cleanRoot && !isFiltered;

        var state = new SeriesBuildState(series, rootFolderName, movieRootName, displayTitle, folderId, skipCheck, ignoredFolders, session, fileData, videoBaseNames, coordCounts, episodePad, extraPad, onLink);

        // Evaluates the categorization logic to determine if the series should be processed as a movie
        var (doStandard, doMovie) = MapHelper.GetGenerationModes(MapHelper.IsMovie(series), buildSettings.Advanced.MovieGenerationMode);

        // Prune stale virtual folders: If movie mode was disabled or a series lost its movie link, clean up leftover movie folders
        // If a series was switched to movie-only mode, clean up its standard TV show folder
        if (!skipCheck && (!doStandard || !doMovie))
        {
            HashSet<int>? staleMovieIds = !doMovie
                ?
                [
                    .. fileData
                        .Mappings.Where(mapping => mapping.PrimaryEpisode.Type == EpisodeType.Episode)
                        .Select(mapping => mapping.PrimaryEpisode.ID.TryGetNumericID(out int episodeId) ? episodeId : 0)
                        .Where(episodeId => episodeId > 0),
                ]
                : null;
            PruneSeries(rootFolderName, folderId, state.Errors.Add, staleMovieIds, pruneStandard: !doStandard, pruneMovies: !doMovie);
        }

        if (doStandard)
            BuildVfs(state);

        if (doMovie)
            BuildMovieVfs(state);

        // Dynamically register physically present AnimeThemes mapping files inside the blueprint Shorts directory to protect them from cleanup
        var managedRootsByVfsBase = session.ManagedRootsByVfsBase;
        var seriesManagedRoots = VfsShared.GetSeriesManagedRoots(fileData);

        string? absoluteThemeRoot = session.AbsoluteThemeRoot;
        string themeRootName = session.ThemeRootName;

        foreach (var seriesPath in state.ResolvedVfsSeriesPaths)
        {
            string vfsRootDir = Path.GetDirectoryName(seriesPath)!;
            if (session.UnavailableRoots.ContainsKey(vfsRootDir))
                continue;
            string vfsBase = Path.GetDirectoryName(vfsRootDir)!;
            bool isMoviePath = string.Equals(Path.GetFileName(vfsRootDir), movieRootName, VfsShared.PathComparison);
            string folderName = Path.GetFileName(seriesPath);
            var candidateManagedRoots = (managedRootsByVfsBase.TryGetValue(vfsBase, out var mappedRoots) && mappedRoots.Count > 0 ? mappedRoots : [vfsBase])
                .OrderByDescending(seriesManagedRoots.Contains)
                .ToList();

            var resolvedThemes = AnimeThemesHelper.ResolveSeriesThemeLinks(overrideSeries, session.ThemeMappings, relativePath =>
            {
                if (absoluteThemeRoot != null)
                    return GetThemeSourcePath(relativePath, absoluteThemeRoot, session) is { } absSourcePath ? (true, absSourcePath, absoluteThemeRoot) : (false, null, null);

                foreach (string candidateRoot in candidateManagedRoots)
                    if (GetThemeSourcePath(relativePath, Path.Combine(candidateRoot, themeRootName), session) is { } sourcePath)
                        return (true, sourcePath, candidateRoot);
                return (false, null, null);
            });

            foreach (var theme in resolvedThemes)
            {
                string destinationFilePath = Path.Combine(seriesPath, "Shorts", theme.FinalName);
                state.ExpectedFiles.Add(destinationFilePath);

                string seasonArg = isMoviePath ? $"Movie ❯ {folderName}" : "Shorts";
                string fileArg = isMoviePath ? $"Shorts/{theme.FinalName}" : theme.FinalName;

                onLink?.Invoke(vfsRootDir, seasonArg, fileArg, theme.SourcePath);
            }
        }

        if (!state.SkipCheck)
            CleanupOrphanedFilesAndFolders(state.ResolvedVfsSeriesPaths, state.ExpectedFiles, session);

        return (state.Created, state.Skipped, state.SkippedDetails, state.Errors, state.Planned, state.VideoLinks, state.SidecarLinks, state.ExtraLinks, state.Hardlinks, state.Symlinks, state.PerRootLinks);
    }

    #endregion

    #region Internal Helpers

    /// <summary>Safely purges the contents and removes a root VFS directory.</summary>
    /// <param name="path">The absolute path of the root directory to clean.</param>
    /// <param name="cleanupDetails">The tracking list for cleanups.</param>
    /// <param name="isMovieRoot">Whether this root is the standalone movies directory.</param>
    private void CleanVfsRoot(string path, List<RootCleanupDetails> cleanupDetails, bool isMovieRoot = false)
    {
        if (Settings.Advanced.DisableVfsGeneration)
            return;

        if (Path.GetDirectoryName(path) is { Length: > 0 } parentDir && !fileSystem.DirectoryExists(parentDir))
        {
            logger.LogWarning("VFS: Skipping cleanup for {Type}root '{Path}' -> parent directory is unavailable.", isMovieRoot ? "movie " : "", path);
            return;
        }

        if (!fileSystem.DirectoryExists(path))
            return;

        if (!IsSafeToDelete(path))
        {
            logger.LogWarning("VFS: Refusing to delete unsafe path -> {Path}", path);
            return;
        }

        // Safety verification: Prevent wiping user media if VfsRootPath was accidentally set to an existing non-VFS media directory
        string marker = Path.Combine(path, ".ignore");
        if (!fileSystem.FileExists(marker) && fileSystem.GetFileSystemEntries(path).Any(entry => !entry.IsSymbolicLink))
        {
            logger.LogError("VFS: Aborting cleanup! Path '{Path}' contains non-symlink data and lacks a .ignore marker. Verify VFS Root Path settings.", path);
            return;
        }

        try
        {
            var cleanStopwatch = Stopwatch.StartNew();
            Parallel.ForEach(fileSystem.GetDirectoryEntries(path), DefaultParallelOptions(), entry =>
            {
                try
                {
                    if (entry.IsSymbolicLink)
                        VfsShared.DeleteSymbolicLink(fileSystem, entry.Path);
                    else
                        fileSystem.DeleteDirectory(entry.Path, true);
                }
                catch { }
            });
            fileSystem.DeleteDirectory(path, true);
            cleanupDetails.Add(new RootCleanupDetails(path, cleanStopwatch.ElapsedMilliseconds));
            logger.LogInformation("VFS: Cleaned {Type}root folder -> '{Path}' in {Elapsed}ms", isMovieRoot ? "movie " : "", path, cleanStopwatch.ElapsedMilliseconds);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "VFS: Failed to clean {Type}root -> {Path}", isMovieRoot ? "movie " : "", path);
        }
    }

    /// <summary>Checks if a path is safe to delete by ensuring it is not a filesystem root.</summary>
    /// <param name="path">The absolute path to evaluate.</param>
    /// <returns><c>true</c> if the path is not a root directory and is safe for recursive deletion.</returns>
    private static bool IsSafeToDelete(string path) =>
        !string.IsNullOrWhiteSpace(path) && Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) is var full && !string.Equals(full, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase);

    /// <summary>Writes an empty <c>.ignore</c> marker inside a VFS root directory.</summary>
    /// <param name="directoryPath">The VFS root directory path.</param>
    private void WriteIgnoreMarker(string directoryPath)
    {
        try
        {
            using var markerStream = fileSystem.OpenFile(Path.Combine(directoryPath, ".ignore"), FileMode.Create, FileAccess.Write, FileShare.None);
        }
        catch { }
    }

    /// <summary>Recursively deletes the virtual directory for a series across all active VFS roots.</summary>
    /// <param name="rootFolderName">The name of the VFS root folder.</param>
    /// <param name="folderId">The folder ID representation of the series to prune.</param>
    /// <param name="onError">Callback to invoke if an exception occurs during pruning.</param>
    /// <param name="extraMovieEpisodeIds">Optional pre-resolved movie episode IDs (e.g. from the blueprint cache when the series is already deleted).</param>
    /// <param name="pruneStandard">Whether to remove the standard TV VFS folder for this series.</param>
    /// <param name="pruneMovies">Whether to remove standalone Movie VFS folders for this series.</param>
    private void PruneSeries(string rootFolderName, int folderId, Action<string> onError, HashSet<int>? extraMovieEpisodeIds = null, bool pruneStandard = true, bool pruneMovies = true)
    {
        if (Settings.Advanced.DisableVfsGeneration)
            return;

        List<string> roots = [.. VfsShared.GetVfsBasePaths(videoService).Concat(VfsShared.GetManagedFolderPaths(videoService).Select(path => VfsShared.TrimRoot(path)!)).Distinct(VfsShared.PathComparer)];
        string movieRoot = VfsShared.ResolveMovieRootFolderName();
        var movieEpisodeIds = new HashSet<int>(extraMovieEpisodeIds ?? []);
        if (pruneMovies)
            foreach (int groupSeriesId in OverrideHelper.GetGroup(folderId, metadataService))
                if (metadataService.GetShokoSeriesByID(groupSeriesId) is { Episodes: { } episodes })
                    foreach (var episode in episodes.Where(episode => episode.Type == EpisodeType.Episode))
                        movieEpisodeIds.Add(episode.LocalID);

        foreach (var root in roots)
        {
            if (pruneStandard)
            {
                string path = Path.Combine(root, rootFolderName, folderId.ToString());
                try
                {
                    if (fileSystem.DirectoryExists(path))
                    {
                        fileSystem.DeleteDirectory(path, true);
                        logger.LogInformation("VFS: Pruned empty/orphaned series folder -> {Path}", path);
                    }
                }
                catch (Exception exception)
                {
                    onError($"Prune failed {path}: {exception.Message}");
                    logger.LogWarning(exception, "VFS: Failed to prune series path -> {Path}", path);
                }
            }

            if (!pruneMovies)
                continue;

            foreach (var episodeId in movieEpisodeIds)
            {
                string moviePath = Path.Combine(root, movieRoot, episodeId.ToString());
                try
                {
                    if (fileSystem.DirectoryExists(moviePath))
                    {
                        fileSystem.DeleteDirectory(moviePath, true);
                        logger.LogInformation("VFS: Pruned empty/orphaned movie folder -> {Path}", moviePath);
                    }
                }
                catch (Exception exception)
                {
                    onError($"Prune failed {moviePath}: {exception.Message}");
                    logger.LogWarning(exception, "VFS: Failed to prune movie path -> {Path}", moviePath);
                }
            }
        }
    }

    /// <summary>Generates an orderable pairwise key where non-seasons are sorted alphabetically and standard seasons numerically.</summary>
    /// <param name="name">The season folder name to parse.</param>
    /// <returns>A tuple sorting standard seasons numerically before named folders.</returns>
    private static (bool IsSeason, int SeasonNumber, string Name) GetSeasonSortKey(string name) =>
        (name.StartsWith("Season ", StringComparison.OrdinalIgnoreCase) && int.TryParse(name[7..], out int numberValue)) ? (true, numberValue, string.Empty) : (false, 0, name);

    /// <summary>Resolves the Plex-compatible season number for any given VFS folder name.</summary>
    /// <param name="name">The season folder name.</param>
    /// <returns>The numeric season ID, or <c>null</c> if unrecognized.</returns>
    private static int? GetSeasonId(string name) =>
        name.StartsWith("Season ", StringComparison.OrdinalIgnoreCase) && int.TryParse(name[7..], out int numberValue) ? numberValue
        : string.Equals(name, "Specials", StringComparison.OrdinalIgnoreCase) ? PlexConstants.SeasonSpecials
        : PlexConstants.ExtraSeasons.FirstOrDefault(entry => string.Equals(entry.Value.Folder, name, StringComparison.OrdinalIgnoreCase)) is var match && match.Value.Folder != null ? match.Key
        : null;

    /// <summary>Checks if a mapped theme file physically exists within an AnimeThemes directory, using an in-memory cache to prevent disk thrashing.</summary>
    /// <param name="relativePath">The relative path of the theme file inside the AnimeThemes directory.</param>
    /// <param name="themeRootPath">The absolute AnimeThemes directory path.</param>
    /// <param name="session">Active build session context containing cached physical theme mappings.</param>
    /// <returns>The absolute path of the theme file if it exists; otherwise, null.</returns>
    private string? GetThemeSourcePath(string relativePath, string themeRootPath, VfsBuildSession session)
    {
        var cache = session
            .PhysicalThemeCaches.GetOrAdd(themeRootPath, root => new Lazy<Dictionary<string, string>>(() =>
            {
                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (fileSystem.DirectoryExists(root))
                    try
                    {
                        var options = new FileSystemListingOptions { Recursive = true, Extensions = [".webm"] };
                        foreach (string file in fileSystem.GetFilePaths(root, options))
                            dict[Path.GetRelativePath(root, file).ToForwardSlashes().TrimLeadingSlashes()] = Path.GetFullPath(file);
                    }
                    catch { }
                return dict;
            }))
            .Value;

        string normalizedRelativePath = relativePath.ToForwardSlashes().TrimLeadingSlashes();
        return cache.TryGetValue(normalizedRelativePath, out string? absPath) ? absPath : null;
    }

    /// <summary>Performs diff-based cleanup of unexpected files and empty directories left behind by renames or moves.</summary>
    /// <param name="resolvedVfsSeriesPaths">The unique set of VFS paths involved in the build.</param>
    /// <param name="expectedFiles">The tracked set of files that should exist.</param>
    /// <param name="session">Active build session context containing pre-resolved configuration values.</param>
    private void CleanupOrphanedFilesAndFolders(HashSet<string> resolvedVfsSeriesPaths, HashSet<string> expectedFiles, VfsBuildSession session)
    {
        if (session.SettingsSnapshot.Advanced.DisableVfsGeneration)
            return;

        var recursiveOptions = new FileSystemListingOptions { Recursive = true };
        string themeRootName = session.ThemeRootName;
        string? absoluteThemeRoot = session.AbsoluteThemeRoot;
        foreach (var seriesPath in resolvedVfsSeriesPaths)
        {
            if (Path.GetDirectoryName(seriesPath) is { Length: > 0 } rootDir && session.UnavailableRoots.ContainsKey(rootDir))
                continue;

            try
            {
                if (!fileSystem.DirectoryExists(seriesPath))
                    continue;

                foreach (var file in fileSystem.GetFilePaths(seriesPath, recursiveOptions))
                    if (!expectedFiles.Contains(file))
                        try
                        {
                            if (fileSystem.GetStat(file, followSymbolicLinks: false) is SymbolicLinkStat symlinkStat)
                            {
                                // Allow AnimeThemesMapping to manage its own files
                                if (
                                    symlinkStat.Target?.Contains(themeRootName, StringComparison.OrdinalIgnoreCase) == true
                                    || (absoluteThemeRoot != null && fileSystem.ResolveSymbolicLink(file) is { } resolvedTarget && VfsShared.IsPathUnderDirectory(resolvedTarget, absoluteThemeRoot))
                                )
                                    continue;

                                if (symlinkStat.IsDirectoryLink == true)
                                    fileSystem.DeleteDirectory(file, recursive: false);
                                else
                                    fileSystem.DeleteFile(file);
                            }
                            else
                                fileSystem.DeleteFile(file);
                        }
                        catch { }

                var directories = fileSystem.GetDirectoryPaths(seriesPath, recursiveOptions).OrderByDescending(dir => dir.Length).ToList();
                foreach (var directory in directories)
                    try
                    {
                        if (fileSystem.IsDirectoryEmpty(directory))
                            fileSystem.DeleteDirectory(directory);
                    }
                    catch { }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "VFS: Skipping cleanup for '{Path}' due to I/O error", seriesPath);
            }
        }
    }

    #endregion
}
