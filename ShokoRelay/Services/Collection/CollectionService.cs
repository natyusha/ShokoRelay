using System.Diagnostics;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Video.Services;

namespace ShokoRelay.Services;

/// <summary>Service responsible for building and managing Plex collections based on Shoko series metadata.</summary>
/// <param name="plexClient">Plex client.</param>
/// <param name="plexCollections">Plex collection service.</param>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="plexMetadata">Plex metadata mapper.</param>
/// <param name="videoService">Shoko video service.</param>
/// <param name="fileSystem">Shoko file system service.</param>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="logger">Logger instance.</param>
public partial class CollectionService(
    PlexClient plexClient,
    PlexCollections plexCollections,
    IMetadataService metadataService,
    PlexMetadata plexMetadata,
    IVideoService videoService,
    IFileSystem fileSystem,
    ConfigProvider configProvider,
    ILogger<CollectionService> logger
)
{
    #region Setup

    /// <summary>Semaphore serializing collection build operations across manual, scheduled, and debounced fixup triggers.</summary>
    private readonly SemaphoreSlim _buildLock = new(1, 1);

    #endregion

    #region Collection Building

    /// <summary>Create or update Plex collections and their images for the supplied series list, or all series when null.</summary>
    /// <param name="seriesList">Optional collection of series to process, or <c>null</c> to process all libraries in bulk.</param>
    /// <param name="applyAssignment">If true, perform metadata assignment; otherwise, only refresh collection image assets.</param>
    /// <param name="clean">If true, prunes old cached custom posters from Plex's local metadata directory.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    /// <param name="dryRun">If true, previews collection assignments, image uploads, and empty-collection deletions without modifying Plex.</param>
    /// <returns>A result object containing statistics on the operation.</returns>
    public async Task<BuildCollectionsResult> BuildCollectionsAsync(
        IEnumerable<IShokoSeries?>? seriesList,
        bool applyAssignment = true,
        bool clean = true,
        CancellationToken cancellationToken = default,
        IProgress<decimal>? progress = null,
        bool dryRun = false
    )
    {
        const string TaskName = ShokoRelayConstants.TaskPlexCollectionsBuild;
        await _buildLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool startedTask = TaskHelper.StartTask(TaskName);
        string logPrefix = dryRun ? "[DRYRUN] " : "";
        logger.LogInformation("CollectionService: {Prefix}Starting task...", logPrefix);
        var stopwatch = Stopwatch.StartNew();
        progress?.Report(0);
        try
        {
            var (
                totalCollections,
                collectionsCreated,
                created,
                metadataUpdated,
                lockedFieldsSkipped,
                collectionsWithLockedFields,
                uploaded,
                alreadyUploaded,
                themesUploaded,
                themesAlreadyUploaded,
                themeUrlsAttempted,
                themeUrlsAlreadyApplied,
                errors,
                uniqueSeries
            ) = (0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, new HashSet<int>());
            var (createdList, uploadedDetails, errorsList, perLibrary) = (new List<CollectionAssignmentDetail>(), new List<CollectionUploadDetail>(), new List<string>(), new List<CollectionLibrarySummary>());
            var uploadedByType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var alreadyUploadedByType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var collectionsByTarget = new Dictionary<(string ServerId, int SectionId), List<PlexMetadataItem>>();
            HashSet<int>? allowedIds = seriesList != null ? [.. seriesList.WhereNotNull().Select(series => OverrideHelper.GetPrimary(series.LocalID, metadataService))] : null;
            var targets = plexClient.GetConfiguredTargets();

            if (targets.Count == 0 || allowedIds is { Count: 0 })
                return new BuildCollectionsResult(0, 0, 0, 0, 0, 0, 0, 0, createdList, uploadedDetails, [], errorsList, stopwatch.Elapsed, dryRun);

            var excludedKeywords = PlexHelper.GetExcludedCollectionKeywords();
            List<string> globalRoots = VfsShared.GetManagedFolderPaths(videoService);
            var seriesRootsCache = new Dictionary<int, IReadOnlyList<string>>();
            var directoryFilesCache = new Dictionary<string, string[]>(VfsShared.PathComparer);
            var groupTitleKeys = (metadataService.GetAllShokoGroups() ?? [])
                .Select(static group => PlexHelper.NormalizeCollectionKey(TextHelper.ResolveCollectionTitleFallback(group)))
                .OfType<string>()
                .Where(static key => key.Length > 0)
                .ToHashSet(StringComparer.Ordinal);

            string cachePath = Path.Combine(configProvider.CacheDirectory, ShokoRelayConstants.FilePlexCollectionsCache);
            var cache = LoadUploadCache(cachePath);
            bool cacheModified = !dryRun && PruneStaleSectionCacheKeys(cache, targets);
            bool canPrunePlexMetadata = !dryRun && clean && !string.IsNullOrWhiteSpace(Settings.Advanced.PlexMetadataPath) && fileSystem.DirectoryExists(Settings.Advanced.PlexMetadataPath);
            int prunedAssetCount = 0;

            if (canPrunePlexMetadata)
            {
                progress?.Report(2);
                logger.LogInformation("CollectionService: Scanning Plex data directory for old collection assets to prune...");
            }

            var seriesThemePathCache = new Dictionary<int, string?>();
            var targetStages = progress?.Slice(5m, 90m).InStages([.. Enumerable.Repeat(1m, Math.Max(1, targets.Count))]);
            targetStages?.Report(0);

            // Locates and parses a collection .nfo using this run's pre-resolved root and directory caches
            PlexHelper.CollectionNfoData? LoadCollectionNfo(IShokoSeries targetSeries, string baseName, int groupId) =>
                PlexHelper.LoadCollectionNfo(targetSeries, baseName, groupId, metadataService, globalRoots, fileSystem, seriesRootsCache, directoryFilesCache, groupTitleKeys, logger: logger).Data;

            foreach (var target in targets)
            {
                using var overrideScope = configProvider.BeginAgentOverrideScope(target.Agent);
                bool isMovieTarget = target.LibraryType == PlexLibraryType.Movie;
                var targetSeriesIds = new HashSet<int>();
                var (
                    targetTotalCollections,
                    targetCreated,
                    targetUploaded,
                    targetAlreadyUploaded,
                    targetThemesUploaded,
                    targetThemesAlreadyUploaded,
                    targetThemeUrlsAttempted,
                    targetThemeUrlsAlreadyApplied,
                    targetErrors
                ) = (0, 0, 0, 0, 0, 0, 0, 0, 0);

                // Updates global and per-target upload/skip counters and marks the cache dirty on live uploads
                void RecordUploadOutcome(AssetUploadOutcome uploadOutcome, string assetLabel)
                {
                    if (uploadOutcome == AssetUploadOutcome.None)
                        return;

                    bool isUploaded = uploadOutcome == AssetUploadOutcome.Uploaded;
                    if (isUploaded && !dryRun)
                        cacheModified = true;

                    switch (assetLabel, isUploaded)
                    {
                        case ("theme", true):
                            (themesUploaded, targetThemesUploaded) = (themesUploaded + 1, targetThemesUploaded + 1);
                            break;
                        case ("theme", false):
                            (themesAlreadyUploaded, targetThemesAlreadyUploaded) = (themesAlreadyUploaded + 1, targetThemesAlreadyUploaded + 1);
                            break;
                        case ("themeUrl", true):
                            (themeUrlsAttempted, targetThemeUrlsAttempted) = (themeUrlsAttempted + 1, targetThemeUrlsAttempted + 1);
                            break;
                        case ("themeUrl", false):
                            (themeUrlsAlreadyApplied, targetThemeUrlsAlreadyApplied) = (themeUrlsAlreadyApplied + 1, targetThemeUrlsAlreadyApplied + 1);
                            break;
                        case (_, true):
                            (uploaded, targetUploaded) = (uploaded + 1, targetUploaded + 1);
                            uploadedByType[assetLabel] = uploadedByType.GetValueOrDefault(assetLabel, 0) + 1;
                            break;
                        default:
                            (alreadyUploaded, targetAlreadyUploaded) = (alreadyUploaded + 1, targetAlreadyUploaded + 1);
                            alreadyUploadedByType[assetLabel] = alreadyUploadedByType.GetValueOrDefault(assetLabel, 0) + 1;
                            break;
                    }
                }

                // Folds metadata update, locked-field skip, and cache-dirty flags from a single collection sync into run totals
                void ApplyMetadataSyncOutcome(MetadataThemeSyncOutcome outcome)
                {
                    if (outcome.MetadataUpdated)
                        metadataUpdated++;
                    if (outcome.LockedFieldsSkipped > 0)
                        lockedFieldsSkipped += outcome.LockedFieldsSkipped;
                    if (outcome.HadLockedField)
                        collectionsWithLockedFields++;
                    if (outcome.CacheModified)
                        cacheModified = true;
                }

                List<PlexMetadataItem> items;
                List<PlexMetadataItem> collections;
                try
                {
                    items =
                        allowedIds != null
                            ? await plexClient.GetSectionItemsForSeriesAsync(target, allowedIds, metadataService, cancellationToken: cancellationToken).ConfigureAwait(false)
                            : (
                                isMovieTarget
                                    ? await plexClient.GetSectionMoviesAsync(target, null, cancellationToken).ConfigureAwait(false) ?? []
                                    : await plexClient.GetSectionShowsAsync(target, cancellationToken).ConfigureAwait(false) ?? []
                            );
                    collections = await plexClient.GetSectionCollectionsAsync(target, cancellationToken).ConfigureAwait(false) ?? [];
                    collectionsByTarget[(target.ServerId, target.SectionId)] = collections;
                }
                catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
                {
                    string errorDetail = PlexClient.FormatNetworkError(exception);
                    errors++;
                    targetErrors++;
                    errorsList.Add($"[{target.Title}] {errorDetail}");
                    logger.LogWarning("CollectionService: Failed to query library '{Title}' on {ServerName} -> {Error}", target.Title, target.ServerName, errorDetail);
                    perLibrary.Add(new CollectionLibrarySummary(target.ServerId, target.ServerName, target.Title, target.SectionId, isMovieTarget, 0, 0, 0, 0, 0, 0, targetErrors));
                    targetStages?.NextStage();
                    continue;
                }

                var itemProgress = targetStages?.Throttle().ForItems(Math.Max(1, items.Count));
                itemProgress?.Report(0);

                var collectionRatingKeyMap = collections.Where(collection => !string.IsNullOrEmpty(collection.RatingKey)).ToDictionary(collection => collection.RatingKey!, StringComparer.OrdinalIgnoreCase);
                var collectionIdMap = collections
                    .Where(collection => !string.IsNullOrEmpty(collection.Title) && int.TryParse(collection.RatingKey, out _))
                    .GroupBy(collection => collection.Title!, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => int.Parse(group.First().RatingKey!), StringComparer.OrdinalIgnoreCase);
                var newlyCreatedCollectionIds = new HashSet<int>();
                var dryRunNewCollectionTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Dictionary<int, PlexMetadataItem>? metadataByCollection =
                    allowedIds == null && collectionIdMap.Count > 0 ? await plexCollections.GetCollectionMetadataMapAsync(collectionIdMap.Values, target, cancellationToken).ConfigureAwait(false) : null;

                if (canPrunePlexMetadata)
                    prunedAssetCount += await PrunePlexCollectionAssetsAsync(target, collections, metadataByCollection, cancellationToken).ConfigureAwait(false);

                if (!dryRun && collections.Count > 0 && PruneStaleCollectionCacheKeys(cache, target.SectionId, collectionRatingKeyMap))
                    cacheModified = true;

                var posted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var groupCollectionInfoCache = new Dictionary<int, (string? BaseName, string? EffectiveName, PlexHelper.CollectionNfoData? Nfo, IShokoGroup? Group, IShokoSeries? PrimarySeries)>();
                var standaloneMovieNameCache = new Dictionary<int, string?>();

                // Resolves base/effective collection titles, NFO overrides, group, and primary series with per-run caching
                (string? BaseName, string? EffectiveName, PlexHelper.CollectionNfoData? Nfo, IShokoGroup? Group, IShokoSeries? PrimarySeries) ResolveSeriesCollectionInfo(IShokoSeries? targetSeries)
                {
                    if (targetSeries == null)
                        return (null, null, null, null, null);

                    if (targetSeries.TopLevelGroupID > 0)
                    {
                        if (!groupCollectionInfoCache.TryGetValue(targetSeries.TopLevelGroupID, out var cachedInfo))
                        {
                            string? baseGroupName = plexMetadata.GetGroupCollectionName(targetSeries.TopLevelGroupID, applyNfoOverride: false);
                            var group = metadataService.GetShokoGroupByID(targetSeries.TopLevelGroupID);
                            var primarySeries = TextHelper.ResolvePrimarySeries(group) ?? targetSeries;
                            PlexHelper.CollectionNfoData? nfo = !string.IsNullOrEmpty(baseGroupName) ? LoadCollectionNfo(primarySeries, baseGroupName, targetSeries.TopLevelGroupID) : null;
                            string? effectiveName = !string.IsNullOrEmpty(baseGroupName) ? (nfo?.Title ?? baseGroupName) : null;
                            groupCollectionInfoCache[targetSeries.TopLevelGroupID] = cachedInfo = (baseGroupName, effectiveName, nfo, group, primarySeries);
                        }
                        if (!string.IsNullOrEmpty(cachedInfo.BaseName))
                            return cachedInfo;
                    }

                    if (isMovieTarget)
                    {
                        if (!standaloneMovieNameCache.TryGetValue(targetSeries.LocalID, out var movieCollectionName))
                            standaloneMovieNameCache[targetSeries.LocalID] = movieCollectionName = plexMetadata.GetStandaloneMovieCollectionName(targetSeries, applyNfoOverride: false);
                        if (!string.IsNullOrEmpty(movieCollectionName))
                        {
                            var nfo = LoadCollectionNfo(targetSeries, movieCollectionName, 0);
                            return (movieCollectionName, nfo?.Title ?? movieCollectionName, nfo, null, targetSeries);
                        }
                    }

                    return (null, null, null, null, targetSeries);
                }

                // Returns the cached Plex collection ID or creates the collection when not running in dry-run mode
                async Task<int> ResolveCollectionIdAsync(string title)
                {
                    if (collectionIdMap.TryGetValue(title, out int existingId))
                        return existingId;
                    if (dryRun)
                    {
                        dryRunNewCollectionTitles.Add(title);
                        return 0;
                    }
                    if (await plexCollections.GetOrCreateCollectionIdAsync(title, target, cancellationToken).ConfigureAwait(false) is { } createdId)
                    {
                        collectionIdMap[title] = createdId;
                        newlyCreatedCollectionIds.Add(createdId);
                        return createdId;
                    }
                    return 0;
                }

                foreach (var item in items)
                {
                    try
                    {
                        if (string.IsNullOrWhiteSpace(item.Guid) || !int.TryParse(item.RatingKey, out int plexKey))
                            continue;

                        int? seriesId = null;
                        if (isMovieTarget)
                        {
                            var episodeId = PlexHelper.ExtractShokoEpisodeIdFromGuid(item.Guid);
                            if (episodeId.HasValue && metadataService.GetShokoEpisodeByID(episodeId.Value) is { } movieEpisode)
                                seriesId = OverrideHelper.GetPrimary(movieEpisode.ShokoSeriesID, metadataService);
                        }
                        else
                            seriesId = PlexHelper.ExtractShokoSeriesIdFromGuid(item.Guid);

                        if (!seriesId.HasValue || (allowedIds != null && !allowedIds.Contains(seriesId.Value)))
                            continue;

                        uniqueSeries.Add(seriesId.Value);
                        targetSeriesIds.Add(seriesId.Value);
                        var series = metadataService.GetShokoSeriesByID(seriesId.Value);
                        var (baseCollectionName, collectionName, nfoData, group, primarySeries) = ResolveSeriesCollectionInfo(series);
                        var effectivePrimarySeries = primarySeries ?? series;
                        int? resolvedCollectionId = null;

                        logger.LogTrace("CollectionService: Processing series -> {Title} [{SeriesId}] (RatingKey: {RatingKey})", series?.GetDisplayTitle() ?? "Unknown", seriesId.Value, item.RatingKey);

                        // Skip standard metadata assignment if only refreshing poster assets
                        if (applyAssignment)
                        {
                            var currentPlexCollections = item.Collection?.Select(collectionTag => collectionTag.Tag).Where(tag => !string.IsNullOrEmpty(tag)).ToList() ?? [];
                            bool alreadyHasCorrect =
                                !string.IsNullOrEmpty(collectionName)
                                && currentPlexCollections.Any(existingCollectionName => string.Equals(existingCollectionName, collectionName, StringComparison.OrdinalIgnoreCase));
                            int removedCount = 0;

                            foreach (var staleName in currentPlexCollections)
                            {
                                if (PlexHelper.IsCollectionExcluded(staleName, excludedKeywords))
                                    continue;

                                // Remove if the series belongs to a different group (rename) or is now a solo group (null)
                                if (
                                    (collectionName == null || !string.Equals(staleName, collectionName, StringComparison.OrdinalIgnoreCase))
                                    && (dryRun || await plexCollections.RemoveCollectionFromItemAsync(plexKey, staleName!, target, cancellationToken).ConfigureAwait(false))
                                )
                                {
                                    removedCount++;
                                    logger.LogInformation(
                                        "CollectionService: {Prefix}Removed incorrect collection '{Collection}' from -> {Title} [{SeriesId}]",
                                        logPrefix,
                                        staleName,
                                        series?.GetDisplayTitle() ?? item.Title,
                                        seriesId.Value
                                    );
                                }
                            }

                            if (!string.IsNullOrEmpty(collectionName) && !alreadyHasCorrect)
                            {
                                // Ensure the collection item exists in Plex before assigning tags so Plex attaches to it rather than racing duplicate creation
                                resolvedCollectionId = await ResolveCollectionIdAsync(collectionName).ConfigureAwait(false);

                                int tagIndex = Math.Max(0, currentPlexCollections.Count - removedCount);
                                bool assignmentOk =
                                    dryRun
                                    || await plexCollections.AssignCollectionToItemByMetadataAsync(plexKey, collectionName, target, cancellationToken, skipCheck: true, tagIndex: tagIndex).ConfigureAwait(false);
                                if (assignmentOk)
                                {
                                    created++;
                                    targetCreated++;
                                    logger.LogInformation(
                                        "CollectionService: {Prefix}Assigned '{Collection}' to -> {Title} [{SeriesId}]",
                                        logPrefix,
                                        collectionName,
                                        series?.GetDisplayTitle() ?? item.Title,
                                        seriesId.Value
                                    );
                                    createdList.Add(new CollectionAssignmentDetail(target.Title, target.SectionId, collectionName, seriesId.Value, plexKey, isMovieTarget));
                                }
                                else
                                {
                                    errors++;
                                    targetErrors++;
                                    errorsList.Add($"Failed assignment: {seriesId.Value}");
                                }
                            }
                        }

                        // Always handle standard poster, NFO, and theme application
                        if (!string.IsNullOrEmpty(collectionName))
                        {
                            int collectionId = resolvedCollectionId ?? await ResolveCollectionIdAsync(collectionName).ConfigureAwait(false);
                            if (collectionId > 0 || dryRun)
                            {
                                string postedKey = collectionId > 0 ? collectionId.ToString() : collectionName;
                                PlexMetadataItem? plexCollection =
                                    collectionId > 0
                                        ? (
                                            metadataByCollection != null && metadataByCollection.TryGetValue(collectionId, out var fullMeta)
                                                ? fullMeta
                                                : collectionRatingKeyMap.GetValueOrDefault(collectionId.ToString())
                                        )
                                        : null;

                                if (posted.Add($"{postedKey}\0metadata"))
                                {
                                    totalCollections++;
                                    targetTotalCollections++;

                                    string? updateTitle = effectivePrimarySeries != null ? collectionName : null;
                                    string? updateSort =
                                        effectivePrimarySeries == null
                                            ? null
                                            : (TextHelper.FormatNfoSortTitle(nfoData?.Title) ?? TextHelper.ResolveCollectionSortTitle(group, effectivePrimarySeries, collectionName));
                                    string? updateSummary = null;
                                    if (effectivePrimarySeries != null)
                                    {
                                        var tmdbSeries = effectivePrimarySeries.GetLinkedSeries(MetadataSource.TMDB).FirstOrDefault();
                                        var tmdbMovie = effectivePrimarySeries.GetLinkedMovies(MetadataSource.TMDB).FirstOrDefault();
                                        updateSummary = nfoData?.Summary
                                            ?? (
                                                group != null
                                                    ? TextHelper.ResolveCollectionDescription(group, effectivePrimarySeries)
                                                    : TextHelper.GetSanitizedDescription(effectivePrimarySeries, tmdbMovie, tmdbSeries)
                                            );
                                    }

                                    string? themePath = PlexHelper.FindCollectionThemePath(
                                        effectivePrimarySeries,
                                        collectionName,
                                        collectionId,
                                        metadataService,
                                        globalRoots,
                                        fileSystem,
                                        seriesRootsCache,
                                        directoryFilesCache,
                                        baseCollectionName,
                                        groupTitleKeys
                                    );
                                    if (string.IsNullOrEmpty(themePath) && Settings.CollectionThemes && effectivePrimarySeries != null)
                                        themePath = seriesThemePathCache.TryGetValue(effectivePrimarySeries.LocalID, out var cachedThemePath)
                                            ? cachedThemePath
                                            : seriesThemePathCache[effectivePrimarySeries.LocalID] = PlexHelper.FindSeriesThemePath(effectivePrimarySeries, metadataService, fileSystem);

                                    string? fallbackThemeUrl =
                                        string.IsNullOrEmpty(themePath) && Settings.CollectionThemes && Settings.PlexThemeMusic
                                            ? PlexHelper.GetTvdbThemeUrl(effectivePrimarySeries?.GetLinkedSeries(MetadataSource.TMDB).FirstOrDefault())
                                            : null;

                                    string? updateContentRating = nfoData?.ContentRating
                                        ?? (group != null ? ContentRatingHelper.GetCollectionContentRating(group) : ContentRatingHelper.GetCollectionContentRating(effectivePrimarySeries));

                                    var syncOutcome = await SyncCollectionMetadataAndThemeAsync(
                                            target,
                                            collectionId,
                                            collectionName,
                                            plexCollection,
                                            isSmart: false,
                                            updateTitle,
                                            updateSort,
                                            updateSummary,
                                            updateContentRating,
                                            themePath,
                                            fallbackThemeUrl,
                                            $"{target.SectionId}|{collectionId}|themes",
                                            metadataByCollection?.GetValueOrDefault(collectionId),
                                            newlyCreatedCollectionIds.Contains(collectionId),
                                            cache,
                                            uploadedDetails,
                                            RecordUploadOutcome,
                                            dryRun,
                                            cancellationToken,
                                            effectivePrimarySeries
                                        )
                                        .ConfigureAwait(false);
                                    ApplyMetadataSyncOutcome(syncOutcome);
                                }

                                await UploadCollectionArtworkSetAsync(
                                        target,
                                        collectionId,
                                        collectionName,
                                        plexCollection,
                                        isSmart: false,
                                        effectivePrimarySeries,
                                        posted,
                                        postedKey,
                                        globalRoots,
                                        seriesRootsCache,
                                        directoryFilesCache,
                                        cache,
                                        uploadedDetails,
                                        RecordUploadOutcome,
                                        dryRun,
                                        cancellationToken,
                                        alternateName: baseCollectionName
                                    )
                                    .ConfigureAwait(false);
                            }
                        }
                    }
                    finally
                    {
                        itemProgress?.Increment();
                    }
                }

                // Apply custom NFO metadata, images, and themes to smart collections on full runs
                if (allowedIds == null)
                    foreach (var collection in collections)
                        if (PlexHelper.IsPlexTrue(collection.Smart) && int.TryParse(collection.RatingKey, out int collectionId) && !string.IsNullOrEmpty(collection.Title))
                        {
                            var (smartNfoPath, smartNfo) = PlexHelper.LoadCollectionNfo(
                                null,
                                collection.Title,
                                collectionId,
                                metadataService,
                                globalRoots,
                                fileSystem,
                                directoryFilesCache: directoryFilesCache,
                                groupTitleKeys: groupTitleKeys,
                                matchParsedTitle: true,
                                logger: logger
                            );
                            string effectiveSmartTitle = smartNfo?.Title ?? collection.Title;
                            string? smartAlternateName =
                                smartNfo?.Title is { Length: > 0 } nfoTitle && !string.Equals(nfoTitle, collection.Title, StringComparison.OrdinalIgnoreCase) ? nfoTitle
                                : smartNfoPath != null ? Path.GetFileNameWithoutExtension(smartNfoPath)
                                : null;

                            string? smartThemePath = PlexHelper.FindCollectionThemePath(
                                null,
                                collection.Title,
                                collectionId,
                                metadataService,
                                globalRoots,
                                fileSystem,
                                directoryFilesCache: directoryFilesCache,
                                alternateName: smartAlternateName,
                                groupTitleKeys: groupTitleKeys
                            );

                            var smartOutcome = await SyncCollectionMetadataAndThemeAsync(
                                    target,
                                    collectionId,
                                    effectiveSmartTitle,
                                    collection,
                                    isSmart: true,
                                    smartNfo?.Title,
                                    TextHelper.FormatNfoSortTitle(smartNfo?.Title),
                                    smartNfo?.Summary,
                                    smartNfo?.ContentRating,
                                    smartThemePath,
                                    fallbackThemeUrl: null,
                                    $"{target.SectionId}|{PlexConstants.SmartCollectionPrefix}{collectionId}|themes",
                                    metadataByCollection?.GetValueOrDefault(collectionId),
                                    isNewCollection: false,
                                    cache,
                                    uploadedDetails,
                                    RecordUploadOutcome,
                                    dryRun,
                                    cancellationToken
                                )
                                .ConfigureAwait(false);
                            ApplyMetadataSyncOutcome(smartOutcome);

                            await UploadCollectionArtworkSetAsync(
                                    target,
                                    collectionId,
                                    collection.Title,
                                    collection,
                                    isSmart: true,
                                    series: null,
                                    posted: null,
                                    postedKey: collectionId.ToString(),
                                    globalRoots,
                                    seriesRootsCache,
                                    directoryFilesCache,
                                    cache,
                                    uploadedDetails,
                                    RecordUploadOutcome,
                                    dryRun,
                                    cancellationToken,
                                    alternateName: smartAlternateName,
                                    groupTitleKeys: groupTitleKeys
                                )
                                .ConfigureAwait(false);
                        }

                collectionsCreated += dryRun ? dryRunNewCollectionTitles.Count : newlyCreatedCollectionIds.Count;

                perLibrary.Add(
                    new CollectionLibrarySummary(
                        target.ServerId,
                        target.ServerName,
                        target.Title,
                        target.SectionId,
                        isMovieTarget,
                        targetSeriesIds.Count,
                        targetTotalCollections,
                        targetCreated,
                        targetUploaded,
                        targetAlreadyUploaded,
                        0,
                        targetErrors,
                        targetThemesUploaded,
                        targetThemesAlreadyUploaded,
                        targetThemeUrlsAttempted,
                        targetThemeUrlsAlreadyApplied
                    )
                );

                targetStages?.NextStage();
            }

            if (canPrunePlexMetadata)
                logger.LogInformation("CollectionService: Finished pruning. Deleted {DeletedCount} stale collection assets.", prunedAssetCount);

            var deletedList = !applyAssignment ? [] : await plexCollections.DeleteEmptyCollectionsForTargetsAsync(targets, dryRun, dryRun ? collectionsByTarget : null, cancellationToken).ConfigureAwait(false);

            if (deletedList.Count > 0)
            {
                for (int libraryIndex = 0; libraryIndex < perLibrary.Count; libraryIndex++)
                {
                    var library = perLibrary[libraryIndex];
                    int libraryDeletedCount = deletedList.Count(deletion =>
                        deletion.SectionId == library.SectionId && (string.IsNullOrEmpty(deletion.ServerId) || string.Equals(deletion.ServerId, library.ServerId, StringComparison.OrdinalIgnoreCase))
                    );
                    if (libraryDeletedCount > 0)
                        perLibrary[libraryIndex] = library with { DeletedEmptyCollections = libraryDeletedCount };
                }

                if (!dryRun)
                {
                    var deletedKeys = deletedList.Select(static deletion => (deletion.SectionId, deletion.RatingKey.ToString())).ToHashSet();
                    if (RemoveCacheKeys(cache, (sectionId, collectionId) => deletedKeys.Contains((sectionId, collectionId))))
                        cacheModified = true;
                }
            }

            if (!dryRun && cacheModified)
                try
                {
                    VfsShared.WriteLinesAtomic(cachePath, cache.Select(pair => $"{pair.Key}|{pair.Value}"));
                }
                catch { }

            stopwatch.Stop();
            progress?.Report(100);
            logger.LogInformation("CollectionService: {Prefix}Task finished -> {Count} collections assigned in {Elapsed}ms", logPrefix, created, stopwatch.ElapsedMilliseconds);
            return new BuildCollectionsResult(
                uniqueSeries.Count,
                totalCollections,
                created,
                uploaded,
                alreadyUploaded,
                uniqueSeries.Count - created,
                errors,
                deletedList.Count,
                createdList,
                uploadedDetails,
                deletedList,
                errorsList,
                stopwatch.Elapsed,
                dryRun,
                perLibrary,
                collectionsCreated,
                metadataUpdated,
                lockedFieldsSkipped,
                uploadedByType,
                alreadyUploadedByType,
                collectionsWithLockedFields,
                themesUploaded,
                themesAlreadyUploaded,
                themeUrlsAttempted,
                themeUrlsAlreadyApplied
            );
        }
        finally
        {
            if (startedTask)
                TaskHelper.FinishTask(TaskName);
            _buildLock.Release();
        }
    }

    #endregion
}
