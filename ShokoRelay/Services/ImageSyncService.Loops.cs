using Shoko.Abstractions.Metadata.CrossReferences;
using Shoko.Abstractions.Metadata.Image.Options;

namespace ShokoRelay.Services;

public partial class ImageSyncService
{
    #region Modular Sync Loops

    /// <summary>Scans Plex sections to locate, upload, and prefer episode or movie thumbnails.</summary>
    /// <param name="targets">Configured Plex library targets.</param>
    /// <param name="allowedSet">Optional filtered series IDs.</param>
    /// <param name="preferredOrderingIdCache">Cache dictionary for preferred TMDB ordering IDs.</param>
    /// <param name="folderOnlineCache">Shared per-run cache memoizing managed folder online checks.</param>
    /// <param name="errorsBag">Bag to collect error messages and missing thumbnail diagnostics.</param>
    /// <param name="uploadedBag">Bag to collect uploaded item names.</param>
    /// <param name="addStats">Action callback to record execution metrics.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    private async Task SyncEpisodeThumbnailsAsync(
        IReadOnlyList<PlexLibraryTarget> targets,
        HashSet<int>? allowedSet,
        ConcurrentDictionary<int, string?> preferredOrderingIdCache,
        ConcurrentDictionary<int, Lazy<bool>> folderOnlineCache,
        ConcurrentBag<string> errorsBag,
        ConcurrentBag<string> uploadedBag,
        Action<ImageSyncCategory, bool, bool, bool, bool, int> addStats,
        CancellationToken cancellationToken,
        IProgress<decimal>? progress = null
    )
    {
        var processedInRun = new ConcurrentDictionary<int, byte>();
        var fileDataCache = new ConcurrentDictionary<int, MapHelper.SeriesFileData?>();
        var dirArtCache = new ConcurrentDictionary<string, Lazy<string[]>>(VfsShared.PathComparer);
        var orderedTargets = targets.OrderBy(target => target.LibraryType == PlexLibraryType.Movie ? 1 : 0).ToList();
        var targetStages = progress.InStages([.. Enumerable.Repeat(1m, Math.Max(1, orderedTargets.Count))]);
        targetStages.Report(0);
        bool sectionScanFailed = false;

        foreach (var target in orderedTargets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var items =
                    allowedSet != null
                        ? await plexClient.GetSectionItemsForSeriesAsync(target, allowedSet, metadataService, includeLeaves: target.LibraryType != PlexLibraryType.Movie, cancellationToken).ConfigureAwait(false)
                        : (
                            target.LibraryType == PlexLibraryType.Movie
                                ? await plexClient.GetSectionMoviesAsync(target, null, cancellationToken).ConfigureAwait(false) ?? []
                                : await plexClient.GetSectionEpisodesAsync(target, null, cancellationToken).ConfigureAwait(false) ?? []
                        );

                var itemProgress = targetStages.Throttle().ForItems(Math.Max(1, items.Count));
                itemProgress.Report(0);

                async ValueTask ProcessThumbnailItem(PlexMetadataItem item, CancellationToken itemToken)
                {
                    try
                    {
                        itemToken.ThrowIfCancellationRequested();
                        if (string.IsNullOrWhiteSpace(item.Guid))
                            return;

                        var episodeId = PlexHelper.ExtractShokoEpisodeIdFromGuid(item.Guid);

                        // Ensure each Shoko Episode (including specials and movies) is only processed once globally per run
                        // Ordering TV targets first ensures Movie libraries skip episodes/specials already synced from TV libraries
                        if (!episodeId.HasValue || !processedInRun.TryAdd(episodeId.Value, 0))
                            return;

                        var episode = metadataService.GetShokoEpisodeByID(episodeId.Value);
                        if (episode == null)
                            return;

                        int primarySeriesId = OverrideHelper.GetPrimary(episode.ShokoSeriesID, metadataService);
                        if (allowedSet != null && !allowedSet.Contains(primarySeriesId))
                            return;

                        var fileData = fileDataCache.GetOrAdd(primarySeriesId, seriesId =>
                            metadataService.GetShokoSeriesByID(seriesId) is { } primarySeries ? MapHelper.GetConsolidatedSeriesFileData(primarySeries, metadataService) : null
                        );
                        var matchingMappings = fileData?.Mappings.Where(mapping => mapping.Episodes.Any(mappedEpisode => mappedEpisode.ID == episode.ID)).ToList() ?? [];
                        var mappedCoords = matchingMappings.FirstOrDefault()?.Coords;

                        PlexMapping.PlexCoords coords;
                        if (mappedCoords.HasValue)
                            coords = mappedCoords.Value;
                        else
                        {
                            string? preferredOrderingId = episode.Series != null ? MapHelper.GetPreferredTmdbOrderingId(episode.Series, preferredOrderingIdCache) : null;
                            coords = PlexMapping.GetPlexCoordinates(episode, preferredOrderingId, metadataService: metadataService);
                        }

                        bool isMovie = target.LibraryType == PlexLibraryType.Movie;
                        string labelType = isMovie ? "Movie" : "Episode";
                        string coordsText = $"S{coords.Season:D2}E{coords.Episode:D2}";
                        var episodeLogName = $"{episode.Series?.GetDisplayTitle()} [{episode.ShokoSeriesID}] - {(isMovie ? $"Movie [{episode.LocalID}]" : coordsText)}";

                        // File-Anchor Verification: An episode cannot receive a Plex video thumbnail if it possesses no active physical video files
                        var episodeFiles = (episode.Videos ?? []).SelectMany(static video => video.Files ?? []).ToList();
                        var hasPhysicalFiles = episodeFiles.Any(file => !string.IsNullOrWhiteSpace(file.Path) && fileSystem.FileExists(file.Path));
                        if (!hasPhysicalFiles)
                        {
                            // Never purge existing thumbnails when any of the episode's managed folders are offline/unmounted
                            if (episodeFiles.Any(file => !VfsShared.IsManagedFolderOnline(file.ManagedFolder, fileSystem, folderOnlineCache)))
                                return;

                            if (
                                episode
                                    .GetImageCrossReferences(new ImageCrossReferenceFilteringOptions { ImageType = ImageEntityType.Backdrop, LinkedEntityImages = false })
                                    .Any(xref => xref.Source == ServiceRegistration.RelayPlexSource || xref.Source == ServiceRegistration.RelaySource)
                            )
                            {
                                int purgedCount = await PurgeEntityImagesAsync(
                                        episode,
                                        ImageEntityType.Backdrop,
                                        xref => xref.Source == ServiceRegistration.RelayPlexSource || xref.Source == ServiceRegistration.RelaySource,
                                        cancellationToken: itemToken
                                    )
                                    .ConfigureAwait(false);
                                addStats(ImageSyncCategory.PlexThumb, false, false, false, false, purgedCount);
                            }
                            return;
                        }

                        // Coordinate Alignment Guard: Detect when Plex's metadata is in a transient or mismatched state
                        if (!isMovie && item.ParentIndex.HasValue && item.Index.HasValue)
                        {
                            bool MatchesCoords(PlexMapping.PlexCoords candidateCoords) =>
                                item.ParentIndex.Value == candidateCoords.Season
                                && (
                                    item.Index.Value == candidateCoords.Episode
                                    || (candidateCoords.EndEpisode.HasValue && item.Index.Value >= candidateCoords.Episode && item.Index.Value <= candidateCoords.EndEpisode.Value)
                                );

                            bool isMismatch = matchingMappings.Count > 0 ? !matchingMappings.Any(mapping => MatchesCoords(mapping.Coords)) : !MatchesCoords(coords);

                            // Compensate for virtual TMDB episode group splits where individual TMDB episodes sit in different seasons or indices
                            if (
                                isMismatch
                                && EnforceTmdbNumbering
                                && episode.GetLinkedEpisodes(MetadataSource.TMDB) is { Count: > 1 } tmdbEpisodes
                                && episode.Series != null
                                && MapHelper.GetPreferredTmdbOrderingId(episode.Series, preferredOrderingIdCache) is var preferredOrderingId
                                && tmdbEpisodes.Any(tmdbEpisode =>
                                    PlexMapping.GetOrderingCoords(tmdbEpisode, preferredOrderingId) is var (tmdbSeason, tmdbEpisodeNumber)
                                    && tmdbSeason == item.ParentIndex.Value
                                    && tmdbEpisodeNumber == item.Index.Value
                                )
                            )
                                isMismatch = false;

                            if (isMismatch)
                            {
                                addStats(ImageSyncCategory.PlexThumb, true, false, false, true, 0);
                                errorsBag.Add($"[Coordinate Mismatch] {episodeLogName} (Plex: S{item.ParentIndex.Value:D2}E{item.Index.Value:D2}, Shoko: {coordsText})");
                                return;
                            }
                        }

                        // Find a local episode thumbnail alongside the physical video files
                        bool dirLookupFailed = false;
                        var localThumb = (episode.Videos ?? [])
                            .SelectMany(video => video.Files ?? [])
                            .Select(file => file.Path)
                            .Where(path => !string.IsNullOrWhiteSpace(path))
                            .Select(path => (Dir: Path.GetDirectoryName(path), Base: Path.GetFileNameWithoutExtension(path)))
                            .Where(entry => !string.IsNullOrEmpty(entry.Dir))
                            .SelectMany(entry =>
                            {
                                try
                                {
                                    return dirArtCache
                                        .GetOrAdd(entry.Dir!, dir => new Lazy<string[]>(() => fileSystem.GetFilePaths(dir, s_artworkListingOptions, cancellationToken)))
                                        .Value.Where(file => string.Equals(Path.GetFileNameWithoutExtension(file), entry.Base, StringComparison.OrdinalIgnoreCase));
                                }
                                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                                {
                                    dirLookupFailed = true;
                                    return [];
                                }
                            })
                            .FirstOrDefault();

                        if (dirLookupFailed || (localThumb == null && episodeFiles.Any(file => !VfsShared.IsManagedFolderOnline(file.ManagedFolder, fileSystem, folderOnlineCache))))
                            return;

                        var (fileExists, wasUploaded, wasSkipped, hasError, purgedLocal) = await ProcessLocalAssetAsync(
                                localThumb,
                                episode,
                                ImageEntityType.Backdrop,
                                "local thumbnail",
                                episodeLogName,
                                $"[Local {labelType} Thumb] {episodeLogName}",
                                uploadedBag,
                                errorsBag,
                                itemToken
                            )
                            .ConfigureAwait(false);
                        addStats(ImageSyncCategory.LocalThumb, fileExists, wasUploaded, wasSkipped, hasError, purgedLocal);

                        bool purgePlexThumb = fileExists || Settings.TmdbThumbnails;
                        var plexBackdropFilter = new ImageCrossReferenceFilteringOptions
                        {
                            ImageType = ImageEntityType.Backdrop,
                            XrefSource = ServiceRegistration.RelayPlexSource,
                            LinkedEntityImages = false,
                        };
                        if (purgePlexThumb)
                        {
                            if (episode.GetImageCrossReferences(plexBackdropFilter).Count > 0)
                            {
                                logger.LogInformation("ImageSyncService: {Reason} ... Purging Plex thumbnail for -> {LogName}", fileExists ? "Local thumbnail found" : "TMDB Thumbnails enabled", episodeLogName);
                                int purgedPlex = await PurgeEntityImagesAsync(episode, ImageEntityType.Backdrop, ServiceRegistration.RelayPlexSource, itemToken).ConfigureAwait(false);
                                addStats(ImageSyncCategory.PlexThumb, false, false, false, false, purgedPlex);
                            }
                        }
                        else
                        {
                            if (string.IsNullOrWhiteSpace(item.Thumb))
                            {
                                int purgedPlex =
                                    episode.GetImageCrossReferences(plexBackdropFilter).Count > 0
                                        ? await PurgeEntityImagesAsync(episode, ImageEntityType.Backdrop, ServiceRegistration.RelayPlexSource, itemToken).ConfigureAwait(false)
                                        : 0;
                                addStats(ImageSyncCategory.PlexThumb, true, false, false, true, purgedPlex);
                                errorsBag.Add($"[Missing Plex Thumbnail] {episodeLogName} (No thumbnail generated or available in Plex)");
                            }
                            else
                            {
                                var (plexHandled, plexUploaded, plexSkipped, plexError) = await ProcessPlexThumbnailAsync(item.Thumb, episode, episodeLogName, target, errorsBag, uploadedBag, itemToken)
                                    .ConfigureAwait(false);
                                addStats(ImageSyncCategory.PlexThumb, plexHandled, plexUploaded, plexSkipped, plexError, 0);
                            }
                        }
                    }
                    finally
                    {
                        itemProgress.Increment();
                    }
                }

                await Parallel.ForEachAsync(items, DefaultParallelOptions(cancellationToken), ProcessThumbnailItem).ConfigureAwait(false);
            }
            catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
            {
                string errorDetail = PlexClient.FormatNetworkError(exception);
                sectionScanFailed = true;
                addStats(ImageSyncCategory.PlexThumb, true, false, false, true, 0);
                errorsBag.Add($"Failed to scan Plex section {target.SectionId}: {errorDetail}");
                logger.LogWarning("ImageSyncService: Failed to scan library section {SectionId} -> {Error}", target.SectionId, errorDetail);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                sectionScanFailed = true;
                addStats(ImageSyncCategory.PlexThumb, true, false, false, true, 0);
                errorsBag.Add($"Failed to scan Plex section {target.SectionId}: {exception.Message}");
                logger.LogWarning(exception, "ImageSyncService: Failed to scan library section {SectionId}", target.SectionId);
            }
            targetStages.NextStage();
        }
        targetStages.Complete();

        // Safely purge orphaned Plex thumbnails for episodes completely removed from Plex or Shoko
        if (allowedSet == null && !sectionScanFailed)
        {
            var allEpisodeXrefs = imageManager
                .GetAllImageCrossReferences(
                    new ImageCrossReferenceFilteringOptions
                    {
                        ImageType = ImageEntityType.Backdrop,
                        XrefSource = ServiceRegistration.RelayPlexSource,
                        EntityType = MetadataEntityType.Episode,
                    }
                )
                .ToList();

            var orphanedXrefsByEpisode = allEpisodeXrefs
                .Select(static xref => (Xref: xref, EpisodeId: int.TryParse(xref.EntityID.ID, out int id) ? id : 0))
                .Where(item => item.EpisodeId > 0 && !processedInRun.ContainsKey(item.EpisodeId))
                .GroupBy(static item => item.EpisodeId)
                .ToList();

            foreach (var group in orphanedXrefsByEpisode)
            {
                int purgedCount;
                if (metadataService.GetShokoEpisodeByID(group.Key) is { } episode)
                {
                    string? preferredOrderingId = episode.Series != null ? MapHelper.GetPreferredTmdbOrderingId(episode.Series, preferredOrderingIdCache) : null;
                    var coords = PlexMapping.GetPlexCoordinates(episode, preferredOrderingId, metadataService: metadataService);
                    string coordsText = $"S{coords.Season:D2}E{coords.Episode:D2}";
                    var episodeLogName = $"{episode.Series?.GetDisplayTitle()} [{episode.ShokoSeriesID}] - {coordsText}";

                    logger.LogDebug("ImageSyncService: Episode thumbnail for -> {LogName} is no longer present in Plex ... Purging from Shoko", episodeLogName);
                    purgedCount = await PurgeEntityImagesAsync(episode, ImageEntityType.Backdrop, ServiceRegistration.RelayPlexSource, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    logger.LogDebug("ImageSyncService: Episode [{EpisodeId}] no longer exists in Shoko ... Purging orphaned Plex thumbnail", group.Key);
                    purgedCount = await PurgeCrossReferencesAsync(group.Select(static item => item.Xref), cancellationToken).ConfigureAwait(false);
                }

                addStats(ImageSyncCategory.PlexThumb, false, false, false, false, purgedCount);
            }
        }
    }

    /// <summary>Scans local collection posters to upload and mark them as preferred in Shoko.</summary>
    /// <param name="allSeries">List of all Shoko series metadata.</param>
    /// <param name="folderOnlineCache">Shared per-run cache memoizing managed folder online checks.</param>
    /// <param name="errorsBag">Bag to collect error messages.</param>
    /// <param name="uploadedBag">Bag to collect uploaded item names.</param>
    /// <param name="addStats">Action callback to record execution metrics.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    private async Task SyncCollectionPostersAsync(
        List<IShokoSeries> allSeries,
        ConcurrentDictionary<int, Lazy<bool>> folderOnlineCache,
        ConcurrentBag<string> errorsBag,
        ConcurrentBag<string> uploadedBag,
        Action<ImageSyncCategory, bool, bool, bool, bool, int> addStats,
        CancellationToken cancellationToken,
        IProgress<decimal>? progress = null
    )
    {
        var groups = allSeries.Where(series => series.TopLevelGroupID > 0).Select(series => series.TopLevelGroup).OfType<IShokoGroup>().DistinctBy(group => group.LocalID).ToList();
        var seriesRootsCache = new Dictionary<int, IReadOnlyList<string>>();
        var directoryFilesCache = new Dictionary<string, string[]>(VfsShared.PathComparer);
        string? absoluteMetadataPath = VfsShared.ResolveCollectionMetadataAbsolutePath();

        if (absoluteMetadataPath != null && Path.GetDirectoryName(absoluteMetadataPath) is { Length: > 0 } parentDir && !fileSystem.DirectoryExists(parentDir))
        {
            logger.LogWarning("ImageSyncService: Skipping collection poster sync -> Collection Metadata Path parent '{Path}' is offline.", parentDir);
            return;
        }

        var itemProgress = progress.Throttle().ForItems(groups.Count);
        itemProgress.Report(0);

        foreach (var group in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var groupSeries = group.AllSeries?.ToList() is { Count: > 0 } allGroupSeries ? allGroupSeries : [.. allSeries.Where(series => series.TopLevelGroupID == group.LocalID)];
                if (groupSeries.Count == 0)
                    continue;

                if (absoluteMetadataPath == null && groupSeries.Any(series => VfsShared.HasOfflineManagedFolder(series, metadataService, fileSystem, folderOnlineCache)))
                    continue;

                var primarySeries = TextHelper.ResolvePrimarySeries(group) ?? groupSeries[0];
                string baseName = TextHelper.ResolveCollectionTitleFallback(group) ?? string.Empty;
                var (_, nfoData) = PlexHelper.LoadCollectionNfo(
                    primarySeries,
                    baseName,
                    group.LocalID,
                    metadataService,
                    fileSystem: fileSystem,
                    seriesRootsCache: seriesRootsCache,
                    directoryFilesCache: directoryFilesCache
                );
                string? groupPosterFile = groupSeries
                    .Select(series =>
                        PlexHelper.FindCollectionImagePath(
                            series,
                            baseName,
                            group.LocalID,
                            [""],
                            metadataService,
                            fileSystem: fileSystem,
                            seriesRootsCache: seriesRootsCache,
                            directoryFilesCache: directoryFilesCache,
                            alternateName: nfoData?.Title
                        )
                    )
                    .FirstOrDefault(path => !string.IsNullOrEmpty(path));
                var (fileExists, wasUploaded, wasSkipped, hasError, purgedCount) = await ProcessLocalAssetAsync(
                        groupPosterFile,
                        group,
                        ImageEntityType.Primary,
                        "collection poster",
                        $"group {group.PreferredTitle?.Value} [{group.LocalID}]",
                        $"[Collection Poster] {group.PreferredTitle?.Value}",
                        uploadedBag,
                        errorsBag,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                addStats(ImageSyncCategory.CollectionPoster, fileExists, wasUploaded, wasSkipped, hasError, purgedCount);
            }
            finally
            {
                itemProgress.Increment();
            }
        }
    }

    /// <summary>Scans local series artwork (posters, backdrops, logos) and season posters (default TMDB, alternate TMDB, or custom Shoko orderings) to upload and mark them as preferred in Shoko.</summary>
    /// <param name="allSeries">List of all Shoko series metadata.</param>
    /// <param name="folderOnlineCache">Shared per-run cache memoizing managed folder online checks.</param>
    /// <param name="errorsBag">Bag to collect error messages.</param>
    /// <param name="uploadedBag">Bag to collect uploaded item names.</param>
    /// <param name="addStats">Action callback to record execution metrics.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    private async Task SyncLocalSeriesImagesAsync(
        List<IShokoSeries> allSeries,
        ConcurrentDictionary<int, Lazy<bool>> folderOnlineCache,
        ConcurrentBag<string> errorsBag,
        ConcurrentBag<string> uploadedBag,
        Action<ImageSyncCategory, bool, bool, bool, bool, int> addStats,
        CancellationToken cancellationToken,
        IProgress<decimal>? progress = null
    )
    {
        bool syncSeasonPosters = EnforceTmdbNumbering;
        var existingSeasonPosterIds = new HashSet<MetadataGuid>();
        var seriesWithExistingSeasonPosters = new HashSet<int>();
        if (syncSeasonPosters)
        {
            var seasonPosterXrefs = imageManager.GetAllImageCrossReferences(
                new ImageCrossReferenceFilteringOptions
                {
                    ImageType = ImageEntityType.Primary,
                    XrefSource = ServiceRegistration.RelaySource,
                    EntityType = MetadataEntityType.Season,
                }
            );

            foreach (var xref in seasonPosterXrefs)
            {
                existingSeasonPosterIds.Add(xref.EntityID);
                bool matchedSeasonXref = false;
                foreach (var seasonXref in metadataService.GetCrossReferencesForProviderEntry(xref.EntityID).OfType<IMetadataSeasonCrossReference>())
                {
                    matchedSeasonXref = true;
                    if (metadataService.GetShokoSeriesByAnidbID(seasonXref.AnidbAnimeID) is { } linkedSeries)
                        seriesWithExistingSeasonPosters.Add(OverrideHelper.GetPrimary(linkedSeries.LocalID, metadataService));
                }

                // Alternate TMDB and custom Shoko ordering groups do not emit IMetadataSeasonCrossReference rows; resolve owning series via GetSeason
                if (!matchedSeasonXref && metadataService.GetSeason(xref.EntityID) is { } orderingSeason)
                    try
                    {
                        foreach (var linkedShokoSeries in orderingSeason.Series.ShokoSeries)
                            seriesWithExistingSeasonPosters.Add(OverrideHelper.GetPrimary(linkedShokoSeries.LocalID, metadataService));
                    }
                    catch (NullReferenceException) { }
            }
        }

        var itemProgress = progress.Throttle().ForItems(allSeries.Count);
        itemProgress.Report(0);

        await Parallel
            .ForEachAsync(allSeries, DefaultParallelOptions(cancellationToken), async (series, token) =>
            {
                try
                {
                    if (OverrideHelper.GetPrimary(series.LocalID, metadataService) != series.LocalID)
                    {
                        foreach (var config in s_seriesImageConfigs)
                            if (
                                series
                                    .GetImageCrossReferences(
                                        new ImageCrossReferenceFilteringOptions
                                        {
                                            ImageType = config.Type,
                                            XrefSource = ServiceRegistration.RelaySource,
                                            LinkedEntityImages = false,
                                        }
                                    )
                                    .Count > 0
                            )
                            {
                                int purgedCount = await PurgeEntityImagesAsync(series, config.Type, ServiceRegistration.RelaySource, token).ConfigureAwait(false);
                                addStats(ImageSyncCategory.SeriesArt, false, false, false, false, purgedCount);
                            }
                        return;
                    }

                    if (VfsShared.HasOfflineManagedFolder(series, metadataService, fileSystem, folderOnlineCache))
                    {
                        logger.LogDebug("ImageSyncService: Skipping artwork sync for series [{LocalId}] because one or more managed folders are offline.", series.LocalID);
                        return;
                    }

                    var candidateFiles = new List<string>();
                    foreach (var seriesVfsPath in VfsShared.ResolveSeriesVfsPaths(series, metadataService))
                        try
                        {
                            if (fileSystem.DirectoryExists(seriesVfsPath))
                                candidateFiles.AddRange(fileSystem.GetFilePaths(seriesVfsPath, s_artworkListingOptions, token));
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                        {
                            logger.LogWarning(exception, "ImageSyncService: Skipping artwork sync for series [{LocalId}] due to unreachable VFS directory -> {Path}", series.LocalID, seriesVfsPath);
                            return;
                        }

                    foreach (var config in s_seriesImageConfigs)
                    {
                        // Find a local artwork file for a series based on a prioritized list of allowed filenames
                        string? foundFile = candidateFiles
                            .Select(file => new { File = file, Index = Array.FindIndex(config.Names, name => string.Equals(Path.GetFileNameWithoutExtension(file), name, StringComparison.OrdinalIgnoreCase)) })
                            .Where(item => item.Index >= 0)
                            .OrderBy(item => item.Index)
                            .FirstOrDefault()
                            ?.File;

                        var (fileExists, wasUploaded, wasSkipped, hasError, purgedCount) = await ProcessLocalAssetAsync(
                                foundFile,
                                series,
                                config.Type,
                                config.Label,
                                $"series {series.GetDisplayTitle()} [{series.LocalID}]",
                                $"[Local {config.Label}] {series.GetDisplayTitle()}",
                                uploadedBag,
                                errorsBag,
                                token
                            )
                            .ConfigureAwait(false);

                        addStats(ImageSyncCategory.SeriesArt, fileExists, wasUploaded, wasSkipped, hasError, purgedCount);
                    }

                    // Sync local season posters for default TMDB seasons, custom Shoko orderings, and alternate TMDB orderings
                    if (!syncSeasonPosters)
                        return;

                    var localSeasonPosters = new Dictionary<int, string>();
                    foreach (var file in candidateFiles)
                    {
                        if (!VfsHelper.TryParseSeasonPoster(Path.GetFileNameWithoutExtension(file), out int seasonNumber))
                            continue;

                        if (!localSeasonPosters.TryGetValue(seasonNumber, out var currentPath) || string.Compare(file, currentPath, StringComparison.OrdinalIgnoreCase) < 0)
                            localSeasonPosters[seasonNumber] = file;
                    }

                    if (localSeasonPosters.Count == 0 && !seriesWithExistingSeasonPosters.Contains(series.LocalID))
                        return;

                    IOrdering? activeOrdering = MapHelper.GetPreferredShokoOrdering(series)
                        ?? (series.GetLinkedSeries(MetadataSource.TMDB)?.FirstOrDefault()?.PreferredOrdering is { IsDefault: false } tmdbOrdering ? tmdbOrdering : null);

                    IEnumerable<ISeason> candidateSeasons =
                        activeOrdering != null
                            ? activeOrdering.Seasons
                            : OverrideHelper
                                .GetGroup(series.LocalID, metadataService)
                                .Select(metadataService.GetShokoSeriesByID)
                                .OfType<IShokoSeries>()
                                .SelectMany(static groupSeries => groupSeries.GetLinkedSeasons(MetadataSource.TMDB) ?? []);

                    var targetSeasons = candidateSeasons
                        .Where(static season => season.SeasonNumber >= 0)
                        .GroupBy(static season => season.SeasonNumber)
                        .Select(static seasonGroup => (SeasonNumber: seasonGroup.Key, Season: seasonGroup.First()))
                        .OrderBy(static entry => entry.SeasonNumber)
                        .ToList();

                    foreach (var (seasonNumber, targetSeason) in targetSeasons)
                    {
                        string? seasonPosterPath = localSeasonPosters.GetValueOrDefault(seasonNumber);
                        if (seasonPosterPath == null && !existingSeasonPosterIds.Contains(targetSeason.ID))
                            continue;

                        string seasonLabel = PlexMapping.GetSeasonFolder(seasonNumber);
                        string seriesTitle = series.GetDisplayTitle() ?? series.LocalID.ToString();
                        var (fileExists, wasUploaded, wasSkipped, hasError, purgedCount) = await ProcessLocalAssetAsync(
                                seasonPosterPath,
                                targetSeason,
                                ImageEntityType.Primary,
                                "season poster",
                                $"{seriesTitle} [{series.LocalID}] - {seasonLabel}",
                                $"[Local Season Poster] {seriesTitle} - {seasonLabel}",
                                uploadedBag,
                                errorsBag,
                                token
                            )
                            .ConfigureAwait(false);

                        addStats(ImageSyncCategory.SeasonPoster, fileExists, wasUploaded, wasSkipped, hasError, purgedCount);
                    }
                }
                finally
                {
                    itemProgress.Increment();
                }
            })
            .ConfigureAwait(false);
    }

    #endregion
}
