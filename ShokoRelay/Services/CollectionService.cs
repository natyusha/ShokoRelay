using System.Diagnostics;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Video.Services;

namespace ShokoRelay.Services;

#region Data Models

/// <summary>Per-library counters captured during a collection build operation.</summary>
/// <param name="ServerId">Parent Plex server identifier.</param>
/// <param name="ServerName">Parent Plex server display name.</param>
/// <param name="TargetTitle">Title of the Plex target section.</param>
/// <param name="SectionId">Plex section ID.</param>
/// <param name="IsMovie">Whether the target library is a movie library.</param>
/// <param name="Processed">Number of distinct series processed in this library.</param>
/// <param name="TotalCollections">Total number of collections evaluated in this library.</param>
/// <param name="Created">Number of collections assigned in this library.</param>
/// <param name="Uploaded">Number of collection images uploaded in this library.</param>
/// <param name="AlreadyUploaded">Number of collection images already cached and skipped in this library.</param>
/// <param name="DeletedEmptyCollections">Number of empty collections deleted in this library.</param>
/// <param name="Errors">Count of errors encountered in this library.</param>
/// <param name="ThemesUploaded">Number of collection themes uploaded in this library.</param>
/// <param name="ThemesAlreadyUploaded">Number of collection themes already cached and skipped in this library.</param>
public sealed record CollectionLibrarySummary(
    string ServerId,
    string ServerName,
    string TargetTitle,
    int SectionId,
    bool IsMovie,
    int Processed,
    int TotalCollections,
    int Created,
    int Uploaded,
    int AlreadyUploaded,
    int DeletedEmptyCollections,
    int Errors,
    int ThemesUploaded = 0,
    int ThemesAlreadyUploaded = 0
);

/// <summary>Result returned by <see cref="CollectionService.BuildCollectionsAsync"/>.</summary>
/// <param name="Processed">Number of series processed.</param>
/// <param name="TotalCollections">Total number of collections evaluated across target libraries.</param>
/// <param name="Created">Number of collections successfully assigned.</param>
/// <param name="Uploaded">Number of posters uploaded.</param>
/// <param name="AlreadyUploaded">Number of collection images already set and skipped from re-uploading.</param>
/// <param name="Skipped">Number of items skipped.</param>
/// <param name="Errors">Count of errors encountered.</param>
/// <param name="DeletedEmptyCollections">Number of empty collections removed.</param>
/// <param name="CreatedCollections">List of metadata objects for created collections.</param>
/// <param name="UploadedDetails">List of specific uploaded asset details.</param>
/// <param name="DeletedCollections">List of deleted empty collection details.</param>
/// <param name="ErrorsList">List of specific error messages.</param>
/// <param name="TotalElapsed">The total time elapsed during the task.</param>
/// <param name="DryRun">Whether the run was executed as a dry run without modifying Plex.</param>
/// <param name="PerLibrary">Per-library execution summaries.</param>
/// <param name="CollectionsCreated">Number of brand-new collections created in Plex during this run.</param>
/// <param name="MetadataUpdated">Number of collections whose unlocked metadata was written to Plex.</param>
/// <param name="LockedFieldsSkipped">Number of locked collection metadata fields skipped to preserve user edits.</param>
/// <param name="UploadedByType">Uploaded artwork counts keyed by artwork type label.</param>
/// <param name="AlreadyUploadedByType">Skipped cached artwork counts keyed by artwork type label.</param>
/// <param name="CollectionsWithLockedFields">Number of collections containing at least one locked metadata field skipped during updates.</param>
/// <param name="ThemesUploaded">Number of collection theme songs uploaded.</param>
/// <param name="ThemesAlreadyUploaded">Number of collection theme songs already cached and skipped from re-uploading.</param>
public sealed record BuildCollectionsResult(
    int Processed,
    int TotalCollections,
    int Created,
    int Uploaded,
    int AlreadyUploaded,
    int Skipped,
    int Errors,
    int DeletedEmptyCollections,
    List<CollectionAssignmentDetail> CreatedCollections,
    List<CollectionUploadDetail> UploadedDetails,
    List<CollectionDeletionDetail> DeletedCollections,
    List<string> ErrorsList,
    TimeSpan TotalElapsed,
    bool DryRun = false,
    List<CollectionLibrarySummary>? PerLibrary = null,
    int CollectionsCreated = 0,
    int MetadataUpdated = 0,
    int LockedFieldsSkipped = 0,
    Dictionary<string, int>? UploadedByType = null,
    Dictionary<string, int>? AlreadyUploadedByType = null,
    int CollectionsWithLockedFields = 0,
    int ThemesUploaded = 0,
    int ThemesAlreadyUploaded = 0
)
{
    /// <summary>Per-library execution summaries.</summary>
    public List<CollectionLibrarySummary> PerLibrary { get; init; } = PerLibrary ?? [];

    /// <summary>Uploaded artwork counts keyed by artwork type label.</summary>
    public Dictionary<string, int> UploadedByType { get; init; } = UploadedByType ?? new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Skipped cached artwork counts keyed by artwork type label.</summary>
    public Dictionary<string, int> AlreadyUploadedByType { get; init; } = AlreadyUploadedByType ?? new(StringComparer.OrdinalIgnoreCase);
}

#endregion

/// <summary>Service responsible for building and managing Plex collections based on Shoko series metadata.</summary>
/// <param name="plexClient">Plex client.</param>
/// <param name="plexCollections">Plex collection service.</param>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="mapper">Plex metadata mapper.</param>
/// <param name="videoService">Shoko video service.</param>
/// <param name="fileSystem">Shoko file system service.</param>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="logger">Logger instance.</param>
public partial class CollectionService(
    PlexClient plexClient,
    PlexCollections plexCollections,
    IMetadataService metadataService,
    PlexMetadata mapper,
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
                errors,
                uniqueSeries
            ) = (0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, new HashSet<int>());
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
            var tvdbThemeAvailabilityCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            string cachePath = Path.Combine(configProvider.CacheDirectory, ShokoRelayConstants.FilePlexCollectionsCache);
            var cache = LoadUploadCache(cachePath);
            bool cacheModified = !dryRun && PruneStaleSectionCacheKeys(cache, targets);

            if (!dryRun && clean && !string.IsNullOrWhiteSpace(Settings.Advanced.PlexMetadataPath) && fileSystem.DirectoryExists(Settings.Advanced.PlexMetadataPath))
            {
                progress?.Report(2);
                await PrunePlexCollectionImagesAsync(targets, cancellationToken).ConfigureAwait(false);
            }

            var targetStages = progress?.Slice(5m, 90m).InStages([.. Enumerable.Repeat(1m, Math.Max(1, targets.Count))]);
            targetStages?.Report(0);

            foreach (var target in targets)
            {
                using var overrideScope = configProvider.BeginAgentOverrideScope(target.Agent);
                bool isMovieTarget = target.LibraryType == PlexLibraryType.Movie;
                var targetSeriesIds = new HashSet<int>();
                var (targetTotalCollections, targetCreated, targetUploaded, targetAlreadyUploaded, targetThemesUploaded, targetThemesAlreadyUploaded, targetErrors) = (0, 0, 0, 0, 0, 0, 0);

                void RecordUploadOutcome(AssetUploadOutcome uploadOutcome, string assetLabel)
                {
                    if (assetLabel == "theme")
                    {
                        if (uploadOutcome == AssetUploadOutcome.Uploaded)
                        {
                            themesUploaded++;
                            targetThemesUploaded++;
                            if (!dryRun)
                                cacheModified = true;
                        }
                        else if (uploadOutcome == AssetUploadOutcome.Skipped)
                        {
                            themesAlreadyUploaded++;
                            targetThemesAlreadyUploaded++;
                        }
                        return;
                    }

                    if (uploadOutcome == AssetUploadOutcome.Uploaded)
                    {
                        uploaded++;
                        targetUploaded++;
                        uploadedByType[assetLabel] = uploadedByType.GetValueOrDefault(assetLabel, 0) + 1;
                        if (!dryRun)
                            cacheModified = true;
                    }
                    else if (uploadOutcome == AssetUploadOutcome.Skipped)
                    {
                        alreadyUploaded++;
                        targetAlreadyUploaded++;
                        alreadyUploadedByType[assetLabel] = alreadyUploadedByType.GetValueOrDefault(assetLabel, 0) + 1;
                    }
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
                Dictionary<int, HashSet<string>>? lockedFieldsByCollection =
                    !dryRun && allowedIds == null && collectionIdMap.Count > 0 ? await plexCollections.GetLockedFieldsMapAsync(collectionIdMap.Values, target, cancellationToken).ConfigureAwait(false) : null;

                if (!dryRun && collections.Count > 0 && PruneStaleCollectionCacheKeys(cache, target.SectionId, collectionRatingKeyMap))
                    cacheModified = true;

                var posted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var groupCollectionInfoCache = new Dictionary<int, (string? BaseName, string? EffectiveName, PlexHelper.CollectionNfoData? Nfo, IShokoGroup? Group, IShokoSeries? PrimarySeries)>();
                var standaloneMovieNameCache = new Dictionary<int, string?>();

                (string? BaseName, string? EffectiveName, PlexHelper.CollectionNfoData? Nfo, IShokoGroup? Group, IShokoSeries? PrimarySeries) ResolveSeriesCollectionInfo(IShokoSeries? targetSeries)
                {
                    if (targetSeries == null)
                        return (null, null, null, null, null);

                    if (targetSeries.TopLevelGroupID > 0)
                    {
                        if (!groupCollectionInfoCache.TryGetValue(targetSeries.TopLevelGroupID, out var cachedInfo))
                        {
                            string? baseGroupName = mapper.GetGroupCollectionName(targetSeries.TopLevelGroupID);
                            var group = metadataService.GetShokoGroupByID(targetSeries.TopLevelGroupID);
                            var primarySeries = TextHelper.ResolvePrimarySeries(group) ?? targetSeries;
                            PlexHelper.CollectionNfoData? nfo = null;
                            if (!string.IsNullOrEmpty(baseGroupName))
                            {
                                string? nfoPath = PlexHelper.FindCollectionNfoPath(
                                    primarySeries,
                                    baseGroupName,
                                    targetSeries.TopLevelGroupID,
                                    metadataService,
                                    globalRoots,
                                    fileSystem,
                                    seriesRootsCache,
                                    directoryFilesCache
                                );
                                nfo = PlexHelper.ParseCollectionNfo(nfoPath, fileSystem, logger);
                            }
                            string? effectiveName = !string.IsNullOrEmpty(baseGroupName) ? (nfo?.Title ?? baseGroupName) : null;
                            groupCollectionInfoCache[targetSeries.TopLevelGroupID] = cachedInfo = (baseGroupName, effectiveName, nfo, group, primarySeries);
                        }
                        return cachedInfo;
                    }

                    if (isMovieTarget)
                    {
                        if (!standaloneMovieNameCache.TryGetValue(targetSeries.LocalID, out var movieCollectionName))
                            standaloneMovieNameCache[targetSeries.LocalID] = movieCollectionName = mapper.GetStandaloneMovieCollectionName(targetSeries);
                        if (!string.IsNullOrEmpty(movieCollectionName))
                        {
                            string? nfoPath = PlexHelper.FindCollectionNfoPath(targetSeries, movieCollectionName, 0, metadataService, globalRoots, fileSystem, seriesRootsCache, directoryFilesCache);
                            var nfo = PlexHelper.ParseCollectionNfo(nfoPath, fileSystem, logger);
                            return (movieCollectionName, nfo?.Title ?? movieCollectionName, nfo, null, targetSeries);
                        }
                    }

                    return (null, null, null, null, targetSeries);
                }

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
                                await ResolveCollectionIdAsync(collectionName).ConfigureAwait(false);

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
                            int collectionId = await ResolveCollectionIdAsync(collectionName).ConfigureAwait(false);
                            if (collectionId > 0 || dryRun)
                            {
                                string postedKey = collectionId > 0 ? collectionId.ToString() : collectionName;
                                PlexMetadataItem? plexCollection = collectionId > 0 ? collectionRatingKeyMap.GetValueOrDefault(collectionId.ToString()) : null;

                                if (posted.Add($"{postedKey}\0metadata"))
                                {
                                    totalCollections++;
                                    targetTotalCollections++;
                                    bool collectionHadLockedField = false;
                                    IReadOnlySet<string>? lockedFields = null;

                                    if (!dryRun && collectionId > 0)
                                    {
                                        lockedFields = newlyCreatedCollectionIds.Contains(collectionId)
                                            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                                            : lockedFieldsByCollection?.GetValueOrDefault(collectionId)
                                                ?? await plexCollections.GetCollectionLockedFieldsAsync(collectionId, target, cancellationToken).ConfigureAwait(false);

                                        if (effectivePrimarySeries is { } metadataSeries)
                                        {
                                            var titleSort =
                                                nfoData?.Title != null
                                                    ? (Settings.UseShokoSortTitles ? TextHelper.FormatShokoSortTitle(collectionName) : collectionName)
                                                    : TextHelper.ResolveCollectionSortTitle(group, metadataSeries, collectionName);
                                            var tmdbSeries = metadataSeries.GetLinkedSeries(MetadataSource.TMDB).FirstOrDefault();
                                            var tmdbMovie = metadataSeries.GetLinkedMovies(MetadataSource.TMDB).FirstOrDefault();
                                            var summary = nfoData?.Summary
                                                ?? (group != null ? TextHelper.ResolveCollectionDescription(group, metadataSeries) : TextHelper.GetSanitizedDescription(metadataSeries, tmdbMovie, tmdbSeries));
                                            string? contentRating = nfoData?.ContentRating ?? (!string.IsNullOrEmpty(plexCollection?.ContentRating) ? string.Empty : null);

                                            var metadataOutcome = await plexCollections
                                                .UpdateCollectionMetadataAsync(collectionId, collectionName, titleSort, summary, target, cancellationToken, lockedFields, contentRating)
                                                .ConfigureAwait(false);
                                            if (metadataOutcome.Updated)
                                                metadataUpdated++;
                                            if (metadataOutcome.LockedFieldsSkipped > 0)
                                            {
                                                lockedFieldsSkipped += metadataOutcome.LockedFieldsSkipped;
                                                collectionHadLockedField = true;
                                            }
                                        }
                                    }

                                    bool plexHasTheme = !string.IsNullOrEmpty(plexCollection?.Theme);
                                    string themeCacheKey = $"{target.SectionId}|{collectionId}|themes";
                                    string? themePath = PlexHelper.FindCollectionThemePath(
                                        effectivePrimarySeries,
                                        collectionName,
                                        collectionId,
                                        metadataService,
                                        globalRoots,
                                        fileSystem,
                                        seriesRootsCache,
                                        directoryFilesCache,
                                        baseCollectionName
                                    );
                                    if (string.IsNullOrEmpty(themePath) && Settings.CollectionThemes && effectivePrimarySeries != null)
                                        themePath = PlexHelper.FindSeriesThemePath(effectivePrimarySeries, metadataService, fileSystem);

                                    if (!string.IsNullOrEmpty(themePath))
                                    {
                                        if (!dryRun && lockedFields?.Contains("theme") == true)
                                        {
                                            lockedFieldsSkipped++;
                                            collectionHadLockedField = true;
                                            logger.LogDebug("CollectionService: Skipping locked theme field for collection '{Collection}' (RatingKey: {RatingKey})", collectionName, collectionId);
                                        }
                                        else
                                        {
                                            var themeOutcome = await TryUploadCollectionAssetAsync(
                                                    target,
                                                    collectionId,
                                                    collectionName,
                                                    themePath,
                                                    "themes",
                                                    "theme",
                                                    themeCacheKey,
                                                    plexHasTheme,
                                                    isMovieTarget,
                                                    "Applied",
                                                    cache,
                                                    uploadedDetails,
                                                    cancellationToken,
                                                    dryRun
                                                )
                                                .ConfigureAwait(false);
                                            RecordUploadOutcome(themeOutcome, "theme");
                                        }
                                    }
                                    else if (
                                        Settings.CollectionThemes
                                        && Settings.PlexThemeMusic
                                        && effectivePrimarySeries?.GetLinkedSeries(MetadataSource.TMDB).FirstOrDefault()?.GetCrossSourceID("tvdb", MetadataEntityType.Series) is { Length: > 0 } tvdbId
                                    )
                                    {
                                        string themeUrl = $"https://tvthemes.plexapp.com/{tvdbId}.mp3";
                                        if (collectionId > 0 && plexHasTheme && cache.TryGetValue(themeCacheKey, out var cachedThemeValue) && string.Equals(cachedThemeValue, themeUrl, StringComparison.Ordinal))
                                            RecordUploadOutcome(AssetUploadOutcome.Skipped, "theme");
                                        else if (!dryRun && lockedFields?.Contains("theme") == true)
                                        {
                                            lockedFieldsSkipped++;
                                            collectionHadLockedField = true;
                                            logger.LogDebug("CollectionService: Skipping locked theme field for collection '{Collection}' (RatingKey: {RatingKey})", collectionName, collectionId);
                                        }
                                        else
                                        {
                                            if (!tvdbThemeAvailabilityCache.TryGetValue(tvdbId, out bool themeUrlAvailable))
                                                tvdbThemeAvailabilityCache[tvdbId] = themeUrlAvailable = await plexCollections.ThemeUrlExistsAsync(themeUrl, cancellationToken).ConfigureAwait(false);

                                            if (themeUrlAvailable)
                                            {
                                                if (dryRun || await plexCollections.SetCollectionThemeUrlAsync(collectionId, themeUrl, target, cancellationToken).ConfigureAwait(false))
                                                {
                                                    if (!dryRun)
                                                        cache[themeCacheKey] = themeUrl;
                                                    uploadedDetails.Add(new CollectionUploadDetail(target.Title, isMovieTarget, "theme", collectionName, collectionId));
                                                    logger.LogInformation("CollectionService: {Prefix}Applied Plex theme URL for collection -> {Collection}", logPrefix, collectionName);
                                                    RecordUploadOutcome(AssetUploadOutcome.Uploaded, "theme");
                                                }
                                            }
                                            else
                                                logger.LogDebug("CollectionService: Plex theme URL unavailable for collection '{Collection}' -> {Url}", collectionName, themeUrl);
                                        }
                                    }

                                    if (collectionHadLockedField)
                                        collectionsWithLockedFields++;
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
                            string? smartNfoPath = PlexHelper.FindCollectionNfoPath(null, collection.Title, collectionId, metadataService, globalRoots, fileSystem, directoryFilesCache: directoryFilesCache);
                            var smartNfo = PlexHelper.ParseCollectionNfo(smartNfoPath, fileSystem, logger);
                            string effectiveSmartTitle = smartNfo?.Title ?? collection.Title;
                            string? smartThemePath = PlexHelper.FindCollectionThemePath(
                                null,
                                collection.Title,
                                collectionId,
                                metadataService,
                                globalRoots,
                                fileSystem,
                                directoryFilesCache: directoryFilesCache,
                                alternateName: smartNfo?.Title
                            );
                            bool smartHadLockedField = false;
                            IReadOnlySet<string>? smartLockedFields = null;

                            if (!dryRun && (smartNfo != null || !string.IsNullOrEmpty(smartThemePath)))
                                smartLockedFields = lockedFieldsByCollection?.GetValueOrDefault(collectionId)
                                    ?? await plexCollections.GetCollectionLockedFieldsAsync(collectionId, target, cancellationToken).ConfigureAwait(false);

                            if (!dryRun && smartNfo != null)
                            {
                                string? smartSort = smartNfo.Title != null ? (Settings.UseShokoSortTitles ? TextHelper.FormatShokoSortTitle(smartNfo.Title) : smartNfo.Title) : null;
                                var smartOutcome = await plexCollections
                                    .UpdateCollectionMetadataAsync(collectionId, smartNfo.Title, smartSort, smartNfo.Summary, target, cancellationToken, smartLockedFields, smartNfo.ContentRating)
                                    .ConfigureAwait(false);
                                if (smartOutcome.Updated)
                                    metadataUpdated++;
                                if (smartOutcome.LockedFieldsSkipped > 0)
                                {
                                    lockedFieldsSkipped += smartOutcome.LockedFieldsSkipped;
                                    smartHadLockedField = true;
                                }
                            }

                            if (!string.IsNullOrEmpty(smartThemePath))
                            {
                                if (!dryRun && smartLockedFields?.Contains("theme") == true)
                                {
                                    lockedFieldsSkipped++;
                                    smartHadLockedField = true;
                                }
                                else
                                {
                                    var smartThemeOutcome = await TryUploadCollectionAssetAsync(
                                            target,
                                            collectionId,
                                            effectiveSmartTitle,
                                            smartThemePath,
                                            "themes",
                                            "custom theme",
                                            $"{target.SectionId}|{PlexConstants.SmartCollectionPrefix}{collectionId}|themes",
                                            !string.IsNullOrEmpty(collection.Theme),
                                            isMovieTarget,
                                            "Applied smart collection",
                                            cache,
                                            uploadedDetails,
                                            cancellationToken,
                                            dryRun
                                        )
                                        .ConfigureAwait(false);
                                    RecordUploadOutcome(smartThemeOutcome, "theme");
                                }
                            }

                            if (smartHadLockedField)
                                collectionsWithLockedFields++;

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
                                    alternateName: smartNfo?.Title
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
                        targetThemesAlreadyUploaded
                    )
                );

                targetStages?.NextStage();
            }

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
                    foreach (var deletion in deletedList)
                    foreach (
                        var cacheKey in cache
                            .Keys.Where(key =>
                                key.StartsWith($"{deletion.SectionId}|{deletion.RatingKey}|", StringComparison.Ordinal)
                                || key.StartsWith($"{deletion.SectionId}|{PlexConstants.SmartCollectionPrefix}{deletion.RatingKey}|", StringComparison.Ordinal)
                            )
                            .ToList()
                    )
                    {
                        cache.Remove(cacheKey);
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
                themesAlreadyUploaded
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
