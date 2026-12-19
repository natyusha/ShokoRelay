using System.Diagnostics;

namespace ShokoRelay.Services;

public partial class CollectionService
{
    #region Asset Cleanup

    /// <summary>Resolves all Plex collection titles (group, primary movie, and NFO overrides) matching the supplied Shoko series filter.</summary>
    /// <param name="filterSeries">Shoko series filter entries.</param>
    /// <param name="isMovieTarget">Whether the target library is a standalone movie library.</param>
    /// <returns>A case-insensitive set of matching collection titles.</returns>
    private HashSet<string> ResolveFilteredCollectionTitles(IReadOnlyList<IShokoSeries> filterSeries, bool isMovieTarget)
    {
        var allowedTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var series in filterSeries)
        {
            string? collectionName = plexMetadata.GetCollectionName(series, isMovie: isMovieTarget);
            if (!string.IsNullOrWhiteSpace(collectionName))
                allowedTitles.Add(collectionName);
            if (series.TopLevelGroup is { } group)
            {
                if (TextHelper.ResolveCollectionTitleFallback(group) is { Length: > 0 } resolvedTitle)
                    allowedTitles.Add(resolvedTitle);

                var primarySeries = TextHelper.ResolvePrimarySeries(group) ?? series;
                if (PlexHelper.LoadCollectionNfo(primarySeries, collectionName ?? string.Empty, group.LocalID, metadataService, fileSystem: fileSystem, logger: logger).Data?.Title is { Length: > 0 } nfoTitle)
                    allowedTitles.Add(nfoTitle);
            }
        }
        return allowedTitles;
    }

    /// <summary>Sets or clears Plex lock flags on the selected metadata fields across matching collections.</summary>
    /// <param name="locked"><c>true</c> to lock fields; <c>false</c> to unlock them.</param>
    /// <param name="selectedFields">Normalized collection metadata field names to update.</param>
    /// <param name="targets">Target Plex libraries to inspect.</param>
    /// <param name="filterSeries">Optional Shoko series filter restricting updates to matching collections.</param>
    /// <param name="dryRun">When <c>true</c>, previews lock changes without modifying Plex.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A <see cref="CollectionLocksResult"/> summarizing processed, updated, and skipped collections.</returns>
    public async Task<CollectionLocksResult> SetCollectionLocksAsync(
        bool locked,
        IReadOnlyList<string> selectedFields,
        IReadOnlyList<PlexLibraryTarget> targets,
        IReadOnlyList<IShokoSeries> filterSeries,
        bool dryRun = false,
        CancellationToken cancellationToken = default
    )
    {
        var (processed, updated, skipped, errors) = (0, 0, 0, 0);
        var items = new List<CollectionLockItemDetail>();
        var errorsList = new List<string>();
        string logPrefix = dryRun ? "[DRYRUN] " : string.Empty;
        string actionVerb = locked ? "Locking" : "Unlocking";

        foreach (var target in targets)
        {
            using var overrideScope = configProvider.BeginAgentOverrideScope(target.Agent);
            List<PlexMetadataItem> collections;
            try
            {
                collections = await plexClient.GetSectionCollectionsAsync(target, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
            {
                string errorDetail = PlexClient.FormatNetworkError(exception);
                errors++;
                errorsList.Add($"[{target.Title}] {errorDetail}");
                logger.LogWarning("CollectionService: Failed to query collections in '{Title}' on {ServerName} -> {Error}", target.Title, target.ServerName, errorDetail);
                continue;
            }

            if (filterSeries.Count > 0)
            {
                var allowedTitles = ResolveFilteredCollectionTitles(filterSeries, target.LibraryType == PlexLibraryType.Movie);
                collections = [.. collections.Where(collection => !string.IsNullOrWhiteSpace(collection.Title) && allowedTitles.Contains(collection.Title))];
            }

            var collectionEntries = collections
                .Select(collection => (Parsed: int.TryParse(collection.RatingKey, out int ratingKey), RatingKey: ratingKey, Item: collection))
                .Where(entry => entry.Parsed && entry.RatingKey > 0)
                .ToList();

            if (collectionEntries.Count == 0)
                continue;

            var lockedFieldsByCollection = await plexCollections.GetLockedFieldsMapAsync(collectionEntries.Select(entry => entry.RatingKey), target, cancellationToken).ConfigureAwait(false);

            foreach (var (_, ratingKey, collectionItem) in collectionEntries)
            {
                processed++;
                string collectionTitle = collectionItem.Title ?? "Unknown";

                if (!lockedFieldsByCollection.TryGetValue(ratingKey, out var currentLockedFields))
                {
                    errors++;
                    errorsList.Add($"[{target.Title}] Failed to read lock state for '{collectionTitle}' (RatingKey: {ratingKey})");
                    continue;
                }

                var fieldsToChange = selectedFields.Where(field => locked ? !currentLockedFields.Contains(field) : currentLockedFields.Contains(field)).ToList();
                if (fieldsToChange.Count == 0)
                {
                    skipped++;
                    continue;
                }

                if (dryRun || await plexCollections.SetCollectionFieldLocksAsync(ratingKey, fieldsToChange, locked, target, cancellationToken).ConfigureAwait(false))
                {
                    updated++;
                    items.Add(new CollectionLockItemDetail(target.Title, target.ServerName, collectionTitle, ratingKey, fieldsToChange));
                    logger.LogInformation(
                        "CollectionService: {Prefix}{Action} [{Fields}] on collection '{Title}' (RatingKey: {RatingKey}) in '{Library}'",
                        logPrefix,
                        actionVerb,
                        string.Join(", ", fieldsToChange),
                        collectionTitle,
                        ratingKey,
                        target.Title
                    );
                }
                else
                {
                    errors++;
                    errorsList.Add($"[{target.Title}] Failed to {(locked ? "lock" : "unlock")} fields for '{collectionTitle}' (RatingKey: {ratingKey})");
                }
            }
        }

        return new CollectionLocksResult(locked, dryRun, selectedFields, processed, updated, skipped, errors, items, errorsList);
    }

    /// <summary>Removes all uploaded Plex collection images and themes from disk, clears their Plex metadata elements, and removes matching entries from <c>collections_shokorelay.cache</c>.</summary>
    /// <param name="targets">Target Plex libraries to inspect.</param>
    /// <param name="filterSeries">Optional Shoko series filter restricting removal to matching collections.</param>
    /// <param name="isUnfilteredGlobal">When <c>true</c>, also removes any remaining orphaned keys from <c>collections_shokorelay.cache</c>.</param>
    /// <param name="dryRun">When <c>true</c>, previews deletions without removing files, modifying Plex, or saving the cache.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A <see cref="ClearCollectionAssetsResult"/> summarizing files deleted and cache entries removed.</returns>
    public async Task<ClearCollectionAssetsResult> ClearCollectionAssetsAsync(
        IReadOnlyList<PlexLibraryTarget> targets,
        IReadOnlyList<IShokoSeries> filterSeries,
        bool isUnfilteredGlobal,
        bool dryRun = false,
        CancellationToken cancellationToken = default
    )
    {
        var stopwatch = Stopwatch.StartNew();
        await _buildLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        string logPrefix = dryRun ? "[DRYRUN] " : string.Empty;
        logger.LogInformation("CollectionService: {Prefix}Clearing uploaded Plex collection images and themes...", logPrefix);
        try
        {
            var (processed, imagesDeleted, themesDeleted, cacheEntriesRemoved, errors) = (0, 0, 0, 0, 0);
            var deletedDetails = new List<CollectionAssetDeletionDetail>();
            var errorsList = new List<string>();
            string cachePath = Path.Combine(configProvider.CacheDirectory, ShokoRelayConstants.FilePlexCollectionsCache);
            var cache = LoadUploadCache(cachePath);
            bool cacheModified = false;

            foreach (var target in targets)
            {
                using var overrideScope = configProvider.BeginAgentOverrideScope(target.Agent);
                bool isMovieTarget = target.LibraryType == PlexLibraryType.Movie;
                List<PlexMetadataItem> collections;
                try
                {
                    collections = await plexClient.GetSectionCollectionsAsync(target, cancellationToken).ConfigureAwait(false) ?? [];
                }
                catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
                {
                    string errorDetail = PlexClient.FormatNetworkError(exception);
                    errors++;
                    errorsList.Add($"[{target.Title}] {errorDetail}");
                    logger.LogWarning("CollectionService: Failed to query collections in '{Title}' on {ServerName} -> {Error}", target.Title, target.ServerName, errorDetail);
                    continue;
                }

                if (filterSeries.Count > 0)
                {
                    var allowedTitles = ResolveFilteredCollectionTitles(filterSeries, isMovieTarget);
                    collections = [.. collections.Where(collection => !string.IsNullOrWhiteSpace(collection.Title) && allowedTitles.Contains(collection.Title))];
                }

                foreach (var collection in collections)
                {
                    if (!int.TryParse(collection.RatingKey, out int collectionId) || collectionId <= 0)
                        continue;

                    processed++;
                    string collectionTitle = collection.Title ?? "Unknown";
                    bool isSmart = PlexHelper.IsPlexTrue(collection.Smart);
                    string keyId = isSmart ? $"{PlexConstants.SmartCollectionPrefix}{collectionId}" : collectionId.ToString();
                    string? metaDir = collection.GetMetadataDirectory();

                    foreach (var assetConfig in PlexConstants.CollectionMetadataConfigs)
                    {
                        int filesRemovedForType = 0;
                        if (!string.IsNullOrEmpty(metaDir))
                        {
                            string uploadsPath = Path.Combine(Settings.Advanced.PlexMetadataPath, metaDir, "Uploads", assetConfig.UploadFolder);
                            if (fileSystem.DirectoryExists(uploadsPath))
                                try
                                {
                                    foreach (var filePath in fileSystem.GetFilePaths(uploadsPath, cancellationToken: cancellationToken))
                                    {
                                        if (!dryRun)
                                            fileSystem.DeleteFile(filePath);
                                        filesRemovedForType++;
                                    }
                                }
                                catch (Exception exception) when (exception is not OperationCanceledException)
                                {
                                    errors++;
                                    errorsList.Add($"[{target.Title}] Failed to delete {assetConfig.UploadFolder} for '{collectionTitle}': {exception.Message}");
                                    logger.LogWarning(exception, "CollectionService: Failed to delete {Folder} for collection '{Title}'", assetConfig.UploadFolder, collectionTitle);
                                }
                        }

                        string cacheKey = $"{target.SectionId}|{keyId}|{assetConfig.Prefix}";
                        bool hasCacheEntry = cache.ContainsKey(cacheKey);
                        if (hasCacheEntry)
                        {
                            cacheEntriesRemoved++;
                            if (!dryRun)
                            {
                                cache.Remove(cacheKey);
                                cacheModified = true;
                            }
                        }

                        if (filesRemovedForType == 0 && !hasCacheEntry)
                            continue;

                        bool isTheme = assetConfig.Prefix == "themes";
                        if (isTheme)
                            themesDeleted += filesRemovedForType;
                        else
                            imagesDeleted += filesRemovedForType;

                        if (!dryRun)
                            if (isTheme)
                                await plexCollections.DeleteCollectionThemeAsync(collectionId, target, cancellationToken).ConfigureAwait(false);
                            else
                                await plexCollections.DeleteCollectionArtworkAsync(collectionId, assetConfig.PlexElement, target, cancellationToken).ConfigureAwait(false);

                        deletedDetails.Add(new CollectionAssetDeletionDetail(target.Title, isMovieTarget, assetConfig.Label, collectionTitle, collectionId, filesRemovedForType));
                        logger.LogInformation("CollectionService: {Prefix}Removed {Label} ({Count} file(s)) for collection -> {Collection}", logPrefix, assetConfig.Label, filesRemovedForType, collectionTitle);
                    }
                }
            }

            if (isUnfilteredGlobal && errors == 0 && cache.Count > 0)
            {
                cacheEntriesRemoved += cache.Count;
                if (!dryRun)
                {
                    cache.Clear();
                    cacheModified = true;
                }
            }

            if (!dryRun && cacheModified)
                try
                {
                    VfsShared.WriteLinesAtomic(cachePath, cache.Select(static pair => $"{pair.Key}|{pair.Value}"));
                }
                catch (Exception exception)
                {
                    errors++;
                    errorsList.Add($"Failed to write upload cache: {exception.Message}");
                    logger.LogWarning(exception, "CollectionService: Failed to update {FileName}", ShokoRelayConstants.FilePlexCollectionsCache);
                }

            stopwatch.Stop();
            logger.LogInformation(
                "CollectionService: {Prefix}Cleared collection assets in {Elapsed}ms -> Images={Images}, Themes={Themes}, CacheEntries={Cache}",
                logPrefix,
                stopwatch.ElapsedMilliseconds,
                imagesDeleted,
                themesDeleted,
                cacheEntriesRemoved
            );
            return new ClearCollectionAssetsResult(dryRun, processed, imagesDeleted, themesDeleted, cacheEntriesRemoved, errors, deletedDetails, errorsList, stopwatch.Elapsed);
        }
        finally
        {
            _buildLock.Release();
        }
    }

    #endregion
}
