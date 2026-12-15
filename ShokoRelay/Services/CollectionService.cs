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
    int Errors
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
/// <param name="UploadedDetails">List of specific uploaded poster details.</param>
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
    Dictionary<string, int>? AlreadyUploadedByType = null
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
public class CollectionService(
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
            var (totalCollections, collectionsCreated, created, metadataUpdated, lockedFieldsSkipped, uploaded, alreadyUploaded, errors, uniqueSeries) = (0, 0, 0, 0, 0, 0, 0, 0, new HashSet<int>());
            var (createdList, uploadedDetails, errorsList, dryRunDeletedList, perLibrary) = (
                new List<CollectionAssignmentDetail>(),
                new List<CollectionUploadDetail>(),
                new List<string>(),
                new List<CollectionDeletionDetail>(),
                new List<CollectionLibrarySummary>()
            );
            var uploadedByType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var alreadyUploadedByType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            HashSet<int>? allowedIds = seriesList != null ? [.. seriesList.WhereNotNull().Select(series => OverrideHelper.GetPrimary(series.LocalID, metadataService))] : null;
            var targets = plexClient.GetConfiguredTargets();

            if (targets.Count == 0 || allowedIds is { Count: 0 })
                return new BuildCollectionsResult(0, 0, 0, 0, 0, 0, 0, 0, createdList, uploadedDetails, [], errorsList, stopwatch.Elapsed, dryRun);

            var excludedKeywords = PlexHelper.GetExcludedCollectionKeywords();
            List<string> globalRoots = VfsShared.GetManagedFolderPaths(videoService);
            var seriesRootsCache = new Dictionary<int, IReadOnlyList<string>>();
            var directoryFilesCache = new Dictionary<string, string[]>(VfsShared.PathComparer);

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
                var (targetTotalCollections, targetCreated, targetUploaded, targetAlreadyUploaded, targetDryRunDeleted, targetErrors) = (0, 0, 0, 0, 0, 0);

                void RecordUploadOutcome(ImageUploadOutcome uploadOutcome, string artworkLabel)
                {
                    if (uploadOutcome == ImageUploadOutcome.Uploaded)
                    {
                        uploaded++;
                        targetUploaded++;
                        uploadedByType[artworkLabel] = uploadedByType.GetValueOrDefault(artworkLabel, 0) + 1;
                        if (!dryRun)
                            cacheModified = true;
                    }
                    else if (uploadOutcome == ImageUploadOutcome.Skipped)
                    {
                        alreadyUploaded++;
                        targetAlreadyUploaded++;
                        alreadyUploadedByType[artworkLabel] = alreadyUploadedByType.GetValueOrDefault(artworkLabel, 0) + 1;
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
                Dictionary<int, HashSet<string>>? lockedFieldsByCollection =
                    !dryRun && allowedIds == null && collectionIdMap.Count > 0 ? await plexCollections.GetLockedFieldsMapAsync(collectionIdMap.Values, target, cancellationToken).ConfigureAwait(false) : null;

                if (!dryRun && collections.Count > 0 && PruneStaleCollectionCacheKeys(cache, target.SectionId, collectionRatingKeyMap))
                    cacheModified = true;

                var posted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var groupCollectionNameCache = new Dictionary<int, string?>();
                var standaloneMovieNameCache = new Dictionary<int, string?>();

                async Task<int> ResolveCollectionIdAsync(string title)
                {
                    if (collectionIdMap.TryGetValue(title, out int existingId))
                        return existingId;
                    if (!dryRun && await plexCollections.GetOrCreateCollectionIdAsync(title, target, cancellationToken).ConfigureAwait(false) is { } createdId)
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
                        string? collectionName = null;
                        if (series != null)
                        {
                            if (series.TopLevelGroupID > 0)
                                if (!groupCollectionNameCache.TryGetValue(series.TopLevelGroupID, out collectionName))
                                    groupCollectionNameCache[series.TopLevelGroupID] = collectionName = mapper.GetGroupCollectionName(series.TopLevelGroupID);

                            if (collectionName == null && isMovieTarget)
                                if (!standaloneMovieNameCache.TryGetValue(series.LocalID, out collectionName))
                                    standaloneMovieNameCache[series.LocalID] = collectionName = mapper.GetStandaloneMovieCollectionName(series);
                        }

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

                        // Always handle standard poster and image application
                        if (!string.IsNullOrEmpty(collectionName))
                        {
                            int collectionId = await ResolveCollectionIdAsync(collectionName).ConfigureAwait(false);
                            if (collectionId > 0 || dryRun)
                            {
                                string postedKey = collectionId > 0 ? collectionId.ToString() : collectionName;
                                if (posted.Add($"{postedKey}\0metadata"))
                                {
                                    totalCollections++;
                                    targetTotalCollections++;
                                    if (!dryRun && collectionId > 0)
                                    {
                                        var group = metadataService.GetShokoGroupByID(series!.TopLevelGroupID);
                                        var primarySeries = TextHelper.ResolvePrimarySeries(group) ?? series!;
                                        var titleSort = TextHelper.ResolveCollectionSortTitle(group, primarySeries, collectionName);
                                        var tmdbSeries = primarySeries.GetLinkedSeries(MetadataSource.TMDB).FirstOrDefault();
                                        var tmdbMovie = primarySeries.GetLinkedMovies(MetadataSource.TMDB).FirstOrDefault();
                                        var summary = group != null ? TextHelper.ResolveCollectionDescription(group, primarySeries) : TextHelper.GetSanitizedDescription(primarySeries, tmdbMovie, tmdbSeries);
                                        IReadOnlySet<string>? lockedFields = newlyCreatedCollectionIds.Contains(collectionId)
                                            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                                            : lockedFieldsByCollection?.GetValueOrDefault(collectionId);
                                        var metadataOutcome = await plexCollections
                                            .UpdateCollectionMetadataAsync(collectionId, collectionName, titleSort, summary, target, cancellationToken, lockedFields)
                                            .ConfigureAwait(false);
                                        if (metadataOutcome.Updated)
                                            metadataUpdated++;
                                        lockedFieldsSkipped += metadataOutcome.LockedFieldsSkipped;
                                    }
                                }

                                foreach (var (prefix, suffix, suffixes, label, defaultFallback) in PlexConstants.CollectionImageConfigs)
                                {
                                    if (!posted.Add($"{postedKey}\0{prefix}"))
                                        continue;

                                    var fallback = defaultFallback && Settings.CollectionImages;
                                    var imagePath = GetCollectionImage(
                                        series!,
                                        collectionName,
                                        collectionId,
                                        suffix,
                                        suffixes,
                                        fallback,
                                        allowGroupPreferred: defaultFallback,
                                        seriesRootsCache: seriesRootsCache,
                                        directoryFilesCache: directoryFilesCache
                                    );
                                    bool plexHasPoster =
                                        prefix != "posters"
                                        || (
                                            collectionId > 0
                                            && collectionRatingKeyMap.TryGetValue(collectionId.ToString(), out var plexCollection)
                                            && plexCollection.Thumb != null
                                            && !plexCollection.Thumb.Contains("/composite/", StringComparison.OrdinalIgnoreCase)
                                        );
                                    RecordUploadOutcome(
                                        await TryUploadCollectionImageAsync(
                                                target,
                                                collectionId,
                                                collectionName,
                                                imagePath,
                                                prefix,
                                                label,
                                                $"{target.SectionId}|{collectionId}|{prefix}",
                                                plexHasPoster,
                                                isMovieTarget,
                                                "Applied",
                                                cache,
                                                uploadedDetails,
                                                cancellationToken,
                                                dryRun
                                            )
                                            .ConfigureAwait(false),
                                        label
                                    );
                                }
                            }
                        }
                    }
                    finally
                    {
                        itemProgress?.Increment();
                    }
                }

                // Apply custom images to smart collections on full runs
                if (allowedIds == null)
                    foreach (var collection in collections)
                        if (PlexHelper.IsPlexTrue(collection.Smart) && int.TryParse(collection.RatingKey, out int collectionId) && !string.IsNullOrEmpty(collection.Title))
                            foreach (var (prefix, suffix, suffixes, label, _) in PlexConstants.CollectionImageConfigs)
                            {
                                var posterPath = PlexHelper.FindCollectionImagePath(
                                    null,
                                    collection.Title,
                                    collectionId,
                                    suffixes,
                                    metadataService,
                                    globalRoots,
                                    fileSystem,
                                    directoryFilesCache: directoryFilesCache
                                );
                                bool plexHasPoster = prefix != "posters" || (collection.Thumb != null && !collection.Thumb.Contains("/composite/", StringComparison.OrdinalIgnoreCase));
                                RecordUploadOutcome(
                                    await TryUploadCollectionImageAsync(
                                            target,
                                            collectionId,
                                            collection.Title,
                                            posterPath,
                                            prefix,
                                            $"custom {label}",
                                            $"{target.SectionId}|{PlexConstants.SmartCollectionPrefix}{collectionId}|{prefix}",
                                            plexHasPoster,
                                            isMovieTarget,
                                            "Applied smart collection",
                                            cache,
                                            uploadedDetails,
                                            cancellationToken,
                                            dryRun
                                        )
                                        .ConfigureAwait(false),
                                    label
                                );
                            }

                if (dryRun && applyAssignment)
                {
                    var nonEmptyTitles = collections
                        .Where(collection => collection.ChildCount > 0 && !string.IsNullOrEmpty(collection.Title))
                        .Select(collection => collection.Title!)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    foreach (var collection in collections)
                        if (
                            !PlexHelper.IsPlexTrue(collection.Smart)
                            && !PlexHelper.IsCollectionExcluded(collection.Title, excludedKeywords)
                            && collection.ChildCount == 0
                            && (string.IsNullOrEmpty(collection.Title) || !nonEmptyTitles.Contains(collection.Title))
                            && int.TryParse(collection.RatingKey, out int emptyId)
                        )
                        {
                            targetDryRunDeleted++;
                            logger.LogInformation(
                                "CollectionService: {Prefix}Would delete empty collection '{Title}' (RatingKey: {RatingKey}) in section {SectionId}",
                                logPrefix,
                                collection.Title ?? "Unknown",
                                emptyId,
                                target.SectionId
                            );
                            dryRunDeletedList.Add(new CollectionDeletionDetail(target.Title, isMovieTarget, collection.Title ?? "Unknown", emptyId, target.SectionId, target.ServerId));
                        }
                }

                collectionsCreated += newlyCreatedCollectionIds.Count;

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
                        targetDryRunDeleted,
                        targetErrors
                    )
                );

                targetStages?.NextStage();
            }

            var deletedList =
                !applyAssignment ? []
                : dryRun ? dryRunDeletedList
                : await plexCollections.DeleteEmptyCollectionsAsync(cancellationToken).ConfigureAwait(false);
            if (!dryRun && deletedList.Count > 0)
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
                alreadyUploadedByType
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

    #region Internal Helpers

    /// <summary>Result state of a single collection image upload evaluation.</summary>
    private enum ImageUploadOutcome
    {
        /// <summary>No local image was available or the upload failed.</summary>
        None,

        /// <summary>An identical cached image was already present on the collection.</summary>
        Skipped,

        /// <summary>The image was uploaded to Plex.</summary>
        Uploaded,
    }

    /// <summary>Loads previously uploaded collection artwork timestamps from the cache file.</summary>
    /// <param name="cachePath">Path to the cache file.</param>
    /// <returns>A dictionary keyed by <c>{sectionId}|{collectionId}|{prefix}</c>.</returns>
    private static Dictionary<string, string> LoadUploadCache(string cachePath)
    {
        var cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(cachePath))
            return cache;

        try
        {
            foreach (var line in VfsShared.ReadLinesShared(cachePath))
            {
                var parts = line.Split('|', 4);
                if (parts.Length == 4)
                    cache[$"{parts[0]}|{parts[1]}|{parts[2]}"] = parts[3];
            }
        }
        catch { }

        return cache;
    }

    /// <summary>Removes cache entries belonging to Plex library sections no longer configured.</summary>
    /// <param name="cache">The upload cache dictionary.</param>
    /// <param name="targets">Active Plex library targets.</param>
    /// <returns><c>true</c> if any entries were removed; otherwise, <c>false</c>.</returns>
    private static bool PruneStaleSectionCacheKeys(Dictionary<string, string> cache, IReadOnlyList<PlexLibraryTarget> targets)
    {
        var validSectionIds = new HashSet<string>(targets.Select(target => target.SectionId.ToString()));
        var staleKeys = cache.Keys.Where(cacheKey => cacheKey.IndexOf('|') is int index && index > 0 && !validSectionIds.Contains(cacheKey[..index])).ToList();
        foreach (var key in staleKeys)
            cache.Remove(key);
        return staleKeys.Count > 0;
    }

    /// <summary>Prunes stale collection artwork files inside Plex's local metadata directory, keeping only the newest upload per type.</summary>
    /// <param name="targets">Configured Plex library targets.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the pruning operation.</returns>
    private async Task PrunePlexCollectionImagesAsync(IReadOnlyList<PlexLibraryTarget> targets, CancellationToken cancellationToken)
    {
        logger.LogInformation("CollectionService: Scanning Plex data directory for old collection images to prune...");
        int deletedCount = 0;
        var subFolders = new[] { "posters", "art", "clearLogos", "squareArt" }; // 'Art' / 'squareArt' are NOT plural like the upload endpoints

        foreach (var target in targets)
        {
            List<PlexMetadataItem> collections;
            try
            {
                collections = await plexClient.GetSectionCollectionsAsync(target, cancellationToken).ConfigureAwait(false) ?? [];
            }
            catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
            {
                logger.LogWarning("CollectionService: Skipping image prune for library '{Title}' on {ServerName} -> {Error}", target.Title, target.ServerName, PlexClient.FormatNetworkError(exception));
                continue;
            }

            foreach (var collection in collections)
            {
                var metaDir = collection.GetMetadataDirectory();
                if (string.IsNullOrEmpty(metaDir))
                    continue;

                foreach (var folder in subFolders)
                {
                    string imagesPath = Path.Combine(Settings.Advanced.PlexMetadataPath, metaDir, "Uploads", folder);
                    if (!fileSystem.DirectoryExists(imagesPath))
                        continue;

                    try
                    {
                        var files = fileSystem.GetFileEntries(imagesPath, cancellationToken: cancellationToken).OrderBy(entry => entry.FileStat?.LastWriteTime ?? DateTime.MinValue).ToList();
                        if (files.Count > 1)
                            foreach (var file in files.SkipLast(1))
                                try
                                {
                                    fileSystem.DeleteFile(file.Path);
                                    deletedCount++;
                                }
                                catch { }
                    }
                    catch (Exception exception)
                    {
                        logger.LogWarning(exception, "CollectionService: Failed to prune {Folder} for collection '{Title}'", folder, collection.Title);
                    }
                }
            }
        }
        logger.LogInformation("CollectionService: Finished pruning. Deleted {DeletedCount} stale collection images.", deletedCount);
    }

    /// <summary>Removes cache entries for collections that no longer exist in the target Plex section.</summary>
    /// <param name="cache">The upload cache dictionary.</param>
    /// <param name="sectionId">The Plex section identifier.</param>
    /// <param name="collectionRatingKeyMap">Active collections in the section keyed by rating key.</param>
    /// <returns><c>true</c> if any entries were removed; otherwise, <c>false</c>.</returns>
    private static bool PruneStaleCollectionCacheKeys(Dictionary<string, string> cache, int sectionId, Dictionary<string, PlexMetadataItem> collectionRatingKeyMap)
    {
        string targetPrefix = $"{sectionId}|";
        var staleKeys = cache
            .Keys.Where(cacheKey =>
                cacheKey.StartsWith(targetPrefix, StringComparison.Ordinal)
                && cacheKey.Split('|') is { Length: 3 } parts
                && !collectionRatingKeyMap.ContainsKey(
                    parts[1].StartsWith(PlexConstants.SmartCollectionPrefix, StringComparison.OrdinalIgnoreCase) ? parts[1][PlexConstants.SmartCollectionPrefix.Length..] : parts[1]
                )
            )
            .ToList();

        foreach (var key in staleKeys)
            cache.Remove(key);
        return staleKeys.Count > 0;
    }

    /// <summary>Build a filesystem path for a collection image (poster, logo, or backdrop).</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="collectionName">Collection name.</param>
    /// <param name="collectionId">Collection ID.</param>
    /// <param name="suffix">Optional image type suffix (e.g. -logo, -backdrop, -square).</param>
    /// <param name="suffixes">The prioritized array of all allowed local filename suffixes.</param>
    /// <param name="allowPrimarySeriesFallback">Whether to use primary series poster as fallback.</param>
    /// <param name="allowGroupPreferred">Whether to use a preferred image explicitly configured on the Shoko group before falling back to the primary series.</param>
    /// <param name="seriesRootsCache">Optional per-run cache mapping series IDs to their resolved import roots.</param>
    /// <param name="directoryFilesCache">Optional per-run cache mapping collection image directories to their file paths.</param>
    /// <returns>Local filesystem path string or null.</returns>
    private string? GetCollectionImage(
        IShokoSeries series,
        string collectionName,
        int collectionId,
        string suffix,
        string[] suffixes,
        bool allowPrimarySeriesFallback = true,
        bool allowGroupPreferred = true,
        IDictionary<int, IReadOnlyList<string>>? seriesRootsCache = null,
        IDictionary<string, string[]>? directoryFilesCache = null
    )
    {
        if (series == null)
            return null;
        var posterPath = PlexHelper.FindCollectionImagePath(
            series,
            collectionName,
            collectionId,
            suffixes,
            metadataService,
            fileSystem: fileSystem,
            seriesRootsCache: seriesRootsCache,
            directoryFilesCache: directoryFilesCache
        );
        if (!string.IsNullOrWhiteSpace(posterPath))
            return posterPath;

        ImageEntityType? imageType =
            suffix is "-logo" or "-clearlogo" ? ImageEntityType.Logo
            : suffix is "-art" or "-backdrop" or "-background" or "-fanart" ? ImageEntityType.Backdrop
            : suffix is "" or "-folder" or "-poster" or "-show" ? ImageEntityType.Primary
            : null;

        if (!imageType.HasValue || (!allowGroupPreferred && !allowPrimarySeriesFallback))
            return null;

        var group = metadataService.GetShokoGroupByID(series.TopLevelGroupID);
        if (allowGroupPreferred && group.GetPreferredOwnImage(imageType.Value) is { LocalPath: { Length: > 0 } groupImagePath })
            return groupImagePath;

        if (allowPrimarySeriesFallback)
        {
            var primarySeries = TextHelper.ResolvePrimarySeries(group) ?? series;

            var image = ImageHelper.FilterImagesByLanguage(primarySeries.GetAvailableImages(imageType.Value), Settings.TmdbImageLanguage, false).FirstOrDefault()
                ?? ImageHelper
                    .FilterImagesByLanguage(primarySeries.GetLinkedMovies(MetadataSource.TMDB).FirstOrDefault()?.GetAvailableImages(imageType.Value) ?? [], Settings.TmdbImageLanguage, false)
                    .FirstOrDefault();

            if (image != null && !string.IsNullOrWhiteSpace(image.LocalPath))
                return image.LocalPath;
        }
        return null;
    }

    /// <summary>Uploads a local collection artwork file to Plex unless an identical cached upload already exists on the collection.</summary>
    /// <param name="target">Target Plex library.</param>
    /// <param name="collectionId">Plex collection rating key.</param>
    /// <param name="collectionName">Collection display title.</param>
    /// <param name="imagePath">Local image path.</param>
    /// <param name="prefix">Plex upload endpoint prefix.</param>
    /// <param name="label">Human-readable artwork label.</param>
    /// <param name="cacheKey">Cache lookup key.</param>
    /// <param name="plexHasPoster">Whether Plex currently reports a non-composite poster.</param>
    /// <param name="isMovieTarget">Whether the target library is a movie library.</param>
    /// <param name="logContext">Log prefix for uploaded details.</param>
    /// <param name="cache">Mutable upload cache dictionary.</param>
    /// <param name="uploadedDetails">Target list for recording uploaded artwork details.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="dryRun">Indicates whether to perform a dry run and skip image uploads.</param>
    /// <returns>The <see cref="ImageUploadOutcome"/> indicating whether the image was uploaded, skipped, or absent.</returns>
    private async Task<ImageUploadOutcome> TryUploadCollectionImageAsync(
        PlexLibraryTarget target,
        int collectionId,
        string collectionName,
        string? imagePath,
        string prefix,
        string label,
        string cacheKey,
        bool plexHasPoster,
        bool isMovieTarget,
        string logContext,
        Dictionary<string, string> cache,
        List<CollectionUploadDetail> uploadedDetails,
        CancellationToken cancellationToken,
        bool dryRun = false
    )
    {
        if (string.IsNullOrEmpty(imagePath) || !fileSystem.FileExists(imagePath))
            return ImageUploadOutcome.None;

        long ticks = 0;
        try
        {
            ticks = fileSystem.GetFileStat(imagePath)?.LastWriteTime.Ticks ?? 0;
        }
        catch { }

        string cacheValue = $"{imagePath}?t={ticks}";
        if (collectionId > 0 && plexHasPoster && cache.TryGetValue(cacheKey, out var lastValue) && string.Equals(lastValue, cacheValue, StringComparison.Ordinal))
            return ImageUploadOutcome.Skipped;

        if (!dryRun && !await plexCollections.UploadCollectionImageAsync(collectionId, imagePath, prefix, target, cancellationToken).ConfigureAwait(false))
            return ImageUploadOutcome.None;

        if (!dryRun)
            cache[cacheKey] = cacheValue;
        uploadedDetails.Add(new CollectionUploadDetail(target.Title, isMovieTarget, label, collectionName, collectionId));
        logger.LogInformation("CollectionService: {Prefix}{LogContext} {Label} for collection -> {Collection}", dryRun ? "[DRYRUN] " : "", logContext, label, collectionName);
        return ImageUploadOutcome.Uploaded;
    }

    #endregion
}
