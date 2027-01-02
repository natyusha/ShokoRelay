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
/// <param name="ThemesUploaded">Number of local collection themes uploaded in this library.</param>
/// <param name="ThemesAlreadyUploaded">Number of local collection themes already cached and skipped in this library.</param>
/// <param name="ThemeUrlsAttempted">Number of external Plex theme URLs attempted in this library.</param>
/// <param name="ThemeUrlsAlreadyApplied">Number of external Plex theme URLs already cached and skipped in this library.</param>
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
    int ThemesAlreadyUploaded = 0,
    int ThemeUrlsAttempted = 0,
    int ThemeUrlsAlreadyApplied = 0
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
/// <param name="ThemesUploaded">Number of local collection theme songs uploaded.</param>
/// <param name="ThemesAlreadyUploaded">Number of local collection theme songs already cached and skipped from re-uploading.</param>
/// <param name="ThemeUrlsAttempted">Number of external Plex theme URLs attempted.</param>
/// <param name="ThemeUrlsAlreadyApplied">Number of external Plex theme URLs already cached and skipped from re-applying.</param>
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
    int ThemesAlreadyUploaded = 0,
    int ThemeUrlsAttempted = 0,
    int ThemeUrlsAlreadyApplied = 0
)
{
    /// <summary>Per-library execution summaries.</summary>
    public List<CollectionLibrarySummary> PerLibrary { get; init; } = PerLibrary ?? [];

    /// <summary>Uploaded artwork counts keyed by artwork type label.</summary>
    public Dictionary<string, int> UploadedByType { get; init; } = UploadedByType ?? new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Skipped cached artwork counts keyed by artwork type label.</summary>
    public Dictionary<string, int> AlreadyUploadedByType { get; init; } = AlreadyUploadedByType ?? new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Details of an uploaded collection asset removal operation.</summary>
/// <param name="TargetTitle">Title of the Plex target section.</param>
/// <param name="IsMovie">Whether the target library is a movie library.</param>
/// <param name="Label">Asset label (poster, backdrop, logo, square art, theme).</param>
/// <param name="CollectionName">Name of the collection.</param>
/// <param name="RatingKey">Plex collection rating key.</param>
/// <param name="FilesDeleted">Number of uploaded files removed from disk for this asset type.</param>
public sealed record CollectionAssetDeletionDetail(string TargetTitle, bool IsMovie, string Label, string CollectionName, int RatingKey, int FilesDeleted);

/// <summary>Result returned by <see cref="CollectionService.ClearCollectionAssetsAsync"/>.</summary>
/// <param name="DryRun">Whether the run was executed as a dry run without deleting files or modifying Plex.</param>
/// <param name="Processed">Number of collections inspected.</param>
/// <param name="ImagesDeleted">Number of uploaded collection image files removed from disk.</param>
/// <param name="ThemesDeleted">Number of uploaded collection theme audio files removed from disk.</param>
/// <param name="CacheEntriesRemoved">Number of entries removed from <c>collections_shokorelay.cache</c>.</param>
/// <param name="Errors">Count of errors encountered.</param>
/// <param name="DeletedDetails">Detailed list of cleared asset operations.</param>
/// <param name="ErrorsList">List of error messages encountered.</param>
/// <param name="TotalElapsed">Total elapsed time for the operation.</param>
public sealed record ClearCollectionAssetsResult(
    bool DryRun,
    int Processed,
    int ImagesDeleted,
    int ThemesDeleted,
    int CacheEntriesRemoved,
    int Errors,
    List<CollectionAssetDeletionDetail> DeletedDetails,
    List<string> ErrorsList,
    TimeSpan TotalElapsed
);

#endregion

public partial class CollectionService
{
    #region Setup

    /// <summary>Result state of a single collection asset upload evaluation.</summary>
    private enum AssetUploadOutcome
    {
        /// <summary>No local asset was available or the upload failed.</summary>
        None,

        /// <summary>An identical cached asset was already present on the collection.</summary>
        Skipped,

        /// <summary>The asset was uploaded to Plex.</summary>
        Uploaded,
    }

    #endregion

    #region Cache Helpers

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
        var validSectionIds = targets.Select(static target => target.SectionId).ToHashSet();
        return RemoveCacheKeys(cache, (sectionId, _) => !validSectionIds.Contains(sectionId));
    }

    /// <summary>Prunes stale collection artwork and theme files inside Plex's local metadata directory for a single target library, keeping only the newest upload per type.</summary>
    /// <param name="target">Target Plex library.</param>
    /// <param name="collections">Pre-fetched collection items for the target library.</param>
    /// <param name="preloadedMetadata">Optional pre-fetched full collection metadata keyed by rating key.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The count of stale asset files deleted.</returns>
    private async Task<int> PrunePlexCollectionAssetsAsync(
        PlexLibraryTarget target,
        IReadOnlyList<PlexMetadataItem> collections,
        Dictionary<int, PlexMetadataItem>? preloadedMetadata,
        CancellationToken cancellationToken
    )
    {
        if (collections.Count == 0)
            return 0;

        int deletedCount = 0;
        Dictionary<int, PlexMetadataItem>? fullCollections = preloadedMetadata;
        if (fullCollections == null)
        {
            List<int> themeLookupIds = [];
            foreach (var collection in collections)
                if (int.TryParse(collection.RatingKey, out int collectionId) && string.IsNullOrEmpty(collection.Theme))
                    themeLookupIds.Add(collectionId);
            if (themeLookupIds.Count > 0)
                fullCollections = await plexCollections.GetCollectionMetadataMapAsync(themeLookupIds, target, cancellationToken).ConfigureAwait(false);
        }

        foreach (var collection in collections)
        {
            var metaDir = collection.GetMetadataDirectory();
            if (string.IsNullOrEmpty(metaDir))
                continue;

            string? resolvedTheme =
                !string.IsNullOrEmpty(collection.Theme) ? collection.Theme
                : int.TryParse(collection.RatingKey, out int collectionId) && fullCollections != null && fullCollections.TryGetValue(collectionId, out var fullItem) ? fullItem.Theme
                : null;

            foreach (var assetConfig in PlexConstants.CollectionMetadataConfigs)
            {
                string uploadsPath = Path.Combine(Settings.Advanced.PlexMetadataPath, metaDir, "Uploads", assetConfig.UploadFolder);
                if (!fileSystem.DirectoryExists(uploadsPath))
                    continue;

                try
                {
                    var files = fileSystem.GetFileEntries(uploadsPath, cancellationToken: cancellationToken).OrderBy(entry => entry.FileStat?.LastWriteTime ?? DateTime.MinValue).ToList();
                    var filesToDelete = assetConfig.Prefix == "themes" && string.IsNullOrEmpty(resolvedTheme) ? files : (files.Count > 1 ? files.SkipLast(1) : []);
                    foreach (var file in filesToDelete)
                        try
                        {
                            fileSystem.DeleteFile(file.Path);
                            deletedCount++;
                        }
                        catch { }
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "CollectionService: Failed to prune {Folder} for collection '{Title}'", assetConfig.UploadFolder, collection.Title);
                }
            }
        }

        return deletedCount;
    }

    /// <summary>Removes cache entries for collections that no longer exist in the target Plex section.</summary>
    /// <param name="cache">The upload cache dictionary.</param>
    /// <param name="sectionId">The Plex section identifier.</param>
    /// <param name="collectionRatingKeyMap">Active collections in the section keyed by rating key.</param>
    /// <returns><c>true</c> if any entries were removed; otherwise, <c>false</c>.</returns>
    private static bool PruneStaleCollectionCacheKeys(Dictionary<string, string> cache, int sectionId, Dictionary<string, PlexMetadataItem> collectionRatingKeyMap) =>
        RemoveCacheKeys(cache, (keySectionId, collectionId) => keySectionId == sectionId && !collectionRatingKeyMap.ContainsKey(collectionId));

    /// <summary>Removes cache entries matching the supplied filter predicate.</summary>
    /// <param name="cache">The upload cache dictionary.</param>
    /// <param name="shouldRemove">Predicate receiving parsed <c>(sectionId, collectionId)</c> pairs and returning <c>true</c> to remove the entry.</param>
    /// <returns><c>true</c> if any entries were removed; otherwise, <c>false</c>.</returns>
    private static bool RemoveCacheKeys(Dictionary<string, string> cache, Func<int, string, bool> shouldRemove)
    {
        var staleKeys = cache.Keys.Where(cacheKey => TryParseCacheKey(cacheKey, out int sectionId, out string collectionId) && shouldRemove(sectionId, collectionId)).ToList();
        foreach (var key in staleKeys)
            cache.Remove(key);
        return staleKeys.Count > 0;
    }

    /// <summary>Parses a cache key formatted as <c>{sectionId}|{collectionId or sc+collectionId}|{prefix}</c>.</summary>
    /// <param name="cacheKey">The raw cache key string.</param>
    /// <param name="sectionId">Outputs the parsed Plex section identifier.</param>
    /// <param name="collectionId">Outputs the parsed collection rating key stripped of any smart collection prefix.</param>
    /// <returns><c>true</c> if the key matched the expected format; otherwise, <c>false</c>.</returns>
    private static bool TryParseCacheKey(string cacheKey, out int sectionId, out string collectionId)
    {
        sectionId = 0;
        collectionId = string.Empty;
        var parts = cacheKey.Split('|');
        if (parts.Length != 3 || !int.TryParse(parts[0], out sectionId))
            return false;

        collectionId = parts[1].StartsWith(PlexConstants.SmartCollectionPrefix, StringComparison.OrdinalIgnoreCase) ? parts[1][PlexConstants.SmartCollectionPrefix.Length..] : parts[1];
        return true;
    }

    #endregion

    #region Metadata & Artwork

    /// <summary>Summary returned by <see cref="SyncCollectionMetadataAndThemeAsync"/> for updating collection run counters.</summary>
    /// <param name="MetadataUpdated">Whether collection metadata was updated in Plex.</param>
    /// <param name="LockedFieldsSkipped">Number of locked fields skipped on this collection.</param>
    /// <param name="HadLockedField">Whether at least one managed field was locked.</param>
    /// <param name="CacheModified">Whether the upload cache was modified.</param>
    private readonly record struct MetadataThemeSyncOutcome(bool MetadataUpdated, int LockedFieldsSkipped, bool HadLockedField, bool CacheModified);

    /// <summary>Synchronizes unlocked metadata fields and collection theme audio for either a standard or smart Plex collection.</summary>
    /// <param name="target">Target Plex library.</param>
    /// <param name="collectionId">Plex collection rating key.</param>
    /// <param name="displayTitle">Display title used for logging and theme cache naming.</param>
    /// <param name="plexCollection">Existing Plex collection metadata item, if available.</param>
    /// <param name="isSmart">Whether the target collection is a Plex smart collection.</param>
    /// <param name="updateTitle">New collection title to push, or <c>null</c> to leave unchanged.</param>
    /// <param name="updateSortTitle">New collection sort title to push, or <c>null</c> to leave unchanged.</param>
    /// <param name="updateSummary">New collection summary to push, or <c>null</c> to leave unchanged.</param>
    /// <param name="updateContentRating">New content rating (empty string clears), or <c>null</c> to leave unchanged.</param>
    /// <param name="themePath">Resolved local theme MP3 path, or <c>null</c> if none exists.</param>
    /// <param name="fallbackThemeUrl">Optional Plex theme music URL fallback when <paramref name="themePath"/> is absent.</param>
    /// <param name="themeCacheKey">Cache key storing the last uploaded theme path or URL.</param>
    /// <param name="preloadedFullMetadata">Optional pre-fetched full metadata item for this collection.</param>
    /// <param name="isNewCollection">Whether the collection was just created during this run.</param>
    /// <param name="cache">Mutable upload cache dictionary.</param>
    /// <param name="uploadedDetails">Target list for recording uploaded theme details.</param>
    /// <param name="recordOutcome">Callback recording upload/skip counters by asset type.</param>
    /// <param name="dryRun">Indicates whether to perform a dry run and skip writes.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="series">Optional primary Shoko series used to guard theme clearing when a managed folder is offline.</param>
    /// <returns>A <see cref="MetadataThemeSyncOutcome"/> summarizing metadata writes, skipped locks, and cache updates.</returns>
    private async Task<MetadataThemeSyncOutcome> SyncCollectionMetadataAndThemeAsync(
        PlexLibraryTarget target,
        int collectionId,
        string displayTitle,
        PlexMetadataItem? plexCollection,
        bool isSmart,
        string? updateTitle,
        string? updateSortTitle,
        string? updateSummary,
        string? updateContentRating,
        string? themePath,
        string? fallbackThemeUrl,
        string themeCacheKey,
        PlexMetadataItem? preloadedFullMetadata,
        bool isNewCollection,
        Dictionary<string, string> cache,
        List<CollectionUploadDetail> uploadedDetails,
        Action<AssetUploadOutcome, string> recordOutcome,
        bool dryRun,
        CancellationToken cancellationToken,
        IShokoSeries? series = null
    )
    {
        bool metadataUpdated = false;
        int lockedFieldsSkipped = 0;
        bool hadLockedField = false;
        bool cacheModified = false;
        bool hasStaleContentRating = updateContentRating == null && (!string.IsNullOrEmpty(preloadedFullMetadata?.ContentRating) || !string.IsNullOrEmpty(plexCollection?.ContentRating));
        bool hasMetadataUpdate = updateTitle != null || updateSortTitle != null || updateSummary != null || updateContentRating != null || hasStaleContentRating;
        bool needsThemeCheck = !string.IsNullOrEmpty(themePath) || !string.IsNullOrEmpty(fallbackThemeUrl) || cache.ContainsKey(themeCacheKey);

        PlexMetadataItem? fullMetadata = preloadedFullMetadata;
        if (!isNewCollection && fullMetadata == null && collectionId > 0 && (hasMetadataUpdate || needsThemeCheck))
            fullMetadata = await plexCollections.GetCollectionMetadataAsync(collectionId, target, cancellationToken).ConfigureAwait(false);

        PlexMetadataItem? effectiveCollection = fullMetadata ?? plexCollection;
        bool plexHasTheme = !string.IsNullOrEmpty(effectiveCollection?.Theme);
        if (updateContentRating == null && !string.IsNullOrEmpty(effectiveCollection?.ContentRating))
            updateContentRating = string.Empty;

        IReadOnlySet<string>? lockedFields =
            collectionId > 0 && (hasMetadataUpdate || needsThemeCheck) ? (isNewCollection ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : fullMetadata?.GetLockedFieldNames()) : null;

        if (!dryRun && collectionId > 0 && hasMetadataUpdate)
        {
            var metadataOutcome = await plexCollections
                .UpdateCollectionMetadataAsync(collectionId, updateTitle, updateSortTitle, updateSummary, target, cancellationToken, lockedFields, updateContentRating, fullMetadata)
                .ConfigureAwait(false);
            metadataUpdated = metadataOutcome.Updated;
            if (metadataOutcome.LockedFieldsSkipped > 0)
            {
                lockedFieldsSkipped += metadataOutcome.LockedFieldsSkipped;
                hadLockedField = true;
            }
        }

        // Checks whether Plex locked the collection's theme field and records the skip counters when so
        bool IsThemeLocked()
        {
            if (lockedFields?.Contains("theme") != true)
                return false;

            lockedFieldsSkipped++;
            hadLockedField = true;
            logger.LogDebug("CollectionService: Skipping locked theme field for {Kind}'{Collection}' (RatingKey: {RatingKey})", isSmart ? "smart collection " : "collection ", displayTitle, collectionId);
            return true;
        }

        // Clears a previously applied Plex theme and drops its cache entry when the source theme file or fallback URL is gone
        async Task HandleMissingOrClearedThemeAsync()
        {
            if (collectionId <= 0 || !cache.ContainsKey(themeCacheKey))
                return;

            if (VfsShared.ResolveCollectionMetadataAbsolutePath() is { } absMetadataPath && Path.GetDirectoryName(absMetadataPath) is { Length: > 0 } parentDir && !fileSystem.DirectoryExists(parentDir))
                return;

            if (series != null && VfsShared.HasOfflineManagedFolder(series, metadataService, fileSystem))
                return;

            if (!plexHasTheme)
            {
                if (!dryRun)
                {
                    cache.Remove(themeCacheKey);
                    cacheModified = true;
                }
                return;
            }

            if (IsThemeLocked())
                return;

            if (dryRun || await plexCollections.DeleteCollectionThemeAsync(collectionId, target, cancellationToken).ConfigureAwait(false))
            {
                if (!dryRun)
                {
                    cache.Remove(themeCacheKey);
                    cacheModified = true;
                }
                logger.LogInformation("CollectionService: {Prefix}Cleared removed theme for {Kind}-> {Collection}", dryRun ? "[DRYRUN] " : "", isSmart ? "smart collection " : "collection ", displayTitle);
            }
        }

        bool isMovieTarget = target.LibraryType == PlexLibraryType.Movie;
        if (!string.IsNullOrEmpty(themePath))
        {
            if (!IsThemeLocked())
            {
                var themeOutcome = await TryUploadCollectionAssetAsync(
                        target,
                        collectionId,
                        displayTitle,
                        themePath,
                        "themes",
                        isSmart ? "custom theme" : "theme",
                        themeCacheKey,
                        plexHasTheme,
                        isMovieTarget,
                        isSmart ? "Applied smart collection" : "Applied",
                        cache,
                        uploadedDetails,
                        cancellationToken,
                        dryRun
                    )
                    .ConfigureAwait(false);
                recordOutcome(themeOutcome, "theme");
            }
        }
        else if (!string.IsNullOrEmpty(fallbackThemeUrl))
        {
            if (collectionId > 0 && plexHasTheme && cache.TryGetValue(themeCacheKey, out var cachedThemeValue) && string.Equals(cachedThemeValue, fallbackThemeUrl, StringComparison.Ordinal))
                recordOutcome(AssetUploadOutcome.Skipped, "themeUrl");
            else if (!IsThemeLocked())
            {
                if (dryRun || await plexCollections.SetCollectionThemeUrlAsync(collectionId, fallbackThemeUrl, target, cancellationToken).ConfigureAwait(false))
                {
                    if (!dryRun)
                        cache[themeCacheKey] = fallbackThemeUrl;
                    uploadedDetails.Add(new CollectionUploadDetail(target.Title, isMovieTarget, "theme", displayTitle, collectionId, IsThemeUrl: true));
                    logger.LogInformation("CollectionService: {Prefix}Attempted theme from tvthemes.plexapp.com for collection -> {Collection}", dryRun ? "[DRYRUN] " : "", displayTitle);
                    recordOutcome(AssetUploadOutcome.Uploaded, "themeUrl");
                }
                else
                    await HandleMissingOrClearedThemeAsync().ConfigureAwait(false);
            }
        }
        else
            await HandleMissingOrClearedThemeAsync().ConfigureAwait(false);

        return new MetadataThemeSyncOutcome(metadataUpdated, lockedFieldsSkipped, hadLockedField, cacheModified);
    }

    /// <summary>Resolves and uploads all configured artwork types for a standard or smart Plex collection.</summary>
    /// <param name="target">Target Plex library.</param>
    /// <param name="collectionId">Plex collection rating key.</param>
    /// <param name="collectionName">Collection display title.</param>
    /// <param name="plexCollection">Existing Plex collection metadata item, if available.</param>
    /// <param name="isSmart">Whether the collection is a Plex smart collection.</param>
    /// <param name="series">Primary Shoko series for standard collections, or <c>null</c> for smart collections.</param>
    /// <param name="posted">Optional deduplication set tracking <c>{postedKey}\0{prefix}</c> keys for standard collections.</param>
    /// <param name="postedKey">Deduplication key prefix for this collection.</param>
    /// <param name="globalRoots">Active managed folder root paths for smart collection lookups.</param>
    /// <param name="seriesRootsCache">Per-run cache mapping series IDs to resolved import roots.</param>
    /// <param name="directoryFilesCache">Per-run cache mapping collection metadata directories to file lists.</param>
    /// <param name="cache">Mutable upload timestamp cache dictionary.</param>
    /// <param name="uploadedDetails">Target list for recording uploaded artwork details.</param>
    /// <param name="recordOutcome">Callback recording upload/skip counters by asset type.</param>
    /// <param name="dryRun">Indicates whether to perform a dry run and skip uploads.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="alternateName">Optional alternate collection title (e.g. original Shoko group title or NFO title).</param>
    /// <param name="groupTitleKeys">Optional pre-computed set of normalized Shoko group titles.</param>
    /// <returns>A task representing the asynchronous artwork upload pass.</returns>
    private async Task UploadCollectionArtworkSetAsync(
        PlexLibraryTarget target,
        int collectionId,
        string collectionName,
        PlexMetadataItem? plexCollection,
        bool isSmart,
        IShokoSeries? series,
        HashSet<string>? posted,
        string postedKey,
        IReadOnlyList<string> globalRoots,
        Dictionary<int, IReadOnlyList<string>> seriesRootsCache,
        Dictionary<string, string[]> directoryFilesCache,
        Dictionary<string, string> cache,
        List<CollectionUploadDetail> uploadedDetails,
        Action<AssetUploadOutcome, string> recordOutcome,
        bool dryRun,
        CancellationToken cancellationToken,
        string? alternateName = null,
        IReadOnlySet<string>? groupTitleKeys = null
    )
    {
        bool isMovieTarget = target.LibraryType == PlexLibraryType.Movie;
        foreach (var assetConfig in PlexConstants.CollectionImageConfigs)
        {
            if (posted != null && !posted.Add($"{postedKey}\0{assetConfig.Prefix}"))
                continue;

            string? imagePath = GetCollectionImage(
                isSmart ? null : series,
                collectionName,
                collectionId,
                assetConfig.Suffixes,
                assetConfig.ImageType,
                allowPrimarySeriesFallback: !isSmart && assetConfig.DefaultFallback && Settings.CollectionImages,
                allowGroupPreferred: !isSmart && assetConfig.DefaultFallback,
                globalRoots: globalRoots,
                seriesRootsCache: seriesRootsCache,
                directoryFilesCache: directoryFilesCache,
                alternateName: alternateName,
                groupTitleKeys: groupTitleKeys
            );

            bool plexHasPoster = assetConfig.Prefix != "posters" || (plexCollection?.Thumb != null && !plexCollection.Thumb.Contains("/composite/", StringComparison.OrdinalIgnoreCase));
            string cacheKey = isSmart ? $"{target.SectionId}|{PlexConstants.SmartCollectionPrefix}{collectionId}|{assetConfig.Prefix}" : $"{target.SectionId}|{collectionId}|{assetConfig.Prefix}";
            var outcome = await TryUploadCollectionAssetAsync(
                    target,
                    collectionId,
                    isSmart && !string.IsNullOrEmpty(alternateName) ? alternateName : collectionName,
                    imagePath,
                    assetConfig.Prefix,
                    isSmart ? $"custom {assetConfig.Label}" : assetConfig.Label,
                    cacheKey,
                    plexHasPoster,
                    isMovieTarget,
                    isSmart ? "Applied smart collection" : "Applied",
                    cache,
                    uploadedDetails,
                    cancellationToken,
                    dryRun
                )
                .ConfigureAwait(false);
            recordOutcome(outcome, assetConfig.Label);
        }
    }

    /// <summary>Build a filesystem path for a collection image (poster, logo, backdrop, or square art).</summary>
    /// <param name="series">Optional Shoko series metadata for fallback lookup, or <c>null</c> for smart collections.</param>
    /// <param name="collectionName">Collection name.</param>
    /// <param name="collectionId">Collection ID.</param>
    /// <param name="suffixes">The prioritized array of all allowed local filename suffixes.</param>
    /// <param name="imageType">The matching Shoko <see cref="ImageEntityType"/> for fallback lookups, or <c>null</c>.</param>
    /// <param name="allowPrimarySeriesFallback">Whether to use primary series poster as fallback.</param>
    /// <param name="allowGroupPreferred">Whether to use a preferred image explicitly configured on the Shoko group before falling back to the primary series.</param>
    /// <param name="globalRoots">Optional pre-resolved list of active VFS root directories.</param>
    /// <param name="seriesRootsCache">Optional per-run cache mapping series IDs to their resolved import roots.</param>
    /// <param name="directoryFilesCache">Optional per-run cache mapping collection metadata directories to their file paths.</param>
    /// <param name="alternateName">Optional alternate collection title.</param>
    /// <param name="groupTitleKeys">Optional pre-computed set of normalized Shoko group titles.</param>
    /// <returns>Local filesystem path string or null.</returns>
    private string? GetCollectionImage(
        IShokoSeries? series,
        string collectionName,
        int collectionId,
        string[] suffixes,
        ImageEntityType? imageType,
        bool allowPrimarySeriesFallback = true,
        bool allowGroupPreferred = true,
        IReadOnlyList<string>? globalRoots = null,
        IDictionary<int, IReadOnlyList<string>>? seriesRootsCache = null,
        IDictionary<string, string[]>? directoryFilesCache = null,
        string? alternateName = null,
        IReadOnlySet<string>? groupTitleKeys = null
    )
    {
        var posterPath = PlexHelper.FindCollectionImagePath(
            series,
            collectionName,
            collectionId,
            suffixes,
            metadataService,
            globalRoots,
            fileSystem,
            seriesRootsCache,
            directoryFilesCache,
            alternateName,
            groupTitleKeys
        );
        if (!string.IsNullOrWhiteSpace(posterPath))
            return posterPath;

        if (series == null || !imageType.HasValue || (!allowGroupPreferred && !allowPrimarySeriesFallback))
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

    /// <summary>Uploads a local collection artwork or theme audio file to Plex unless an identical cached upload already exists on the collection.</summary>
    /// <param name="target">Target Plex library.</param>
    /// <param name="collectionId">Plex collection rating key.</param>
    /// <param name="collectionName">Collection display title.</param>
    /// <param name="assetPath">Local asset file path.</param>
    /// <param name="prefix">Plex upload endpoint prefix.</param>
    /// <param name="label">Human-readable asset label.</param>
    /// <param name="cacheKey">Cache lookup key.</param>
    /// <param name="plexHasAsset">Whether Plex currently reports a matching asset on the collection.</param>
    /// <param name="isMovieTarget">Whether the target library is a movie library.</param>
    /// <param name="logContext">Log prefix for uploaded details.</param>
    /// <param name="cache">Mutable upload cache dictionary.</param>
    /// <param name="uploadedDetails">Target list for recording uploaded asset details.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="dryRun">Indicates whether to perform a dry run and skip uploads.</param>
    /// <returns>The <see cref="AssetUploadOutcome"/> indicating whether the asset was uploaded, skipped, or absent.</returns>
    private async Task<AssetUploadOutcome> TryUploadCollectionAssetAsync(
        PlexLibraryTarget target,
        int collectionId,
        string collectionName,
        string? assetPath,
        string prefix,
        string label,
        string cacheKey,
        bool plexHasAsset,
        bool isMovieTarget,
        string logContext,
        Dictionary<string, string> cache,
        List<CollectionUploadDetail> uploadedDetails,
        CancellationToken cancellationToken,
        bool dryRun = false
    )
    {
        if (string.IsNullOrEmpty(assetPath) || !fileSystem.FileExists(assetPath))
            return AssetUploadOutcome.None;

        string resolvedPath = fileSystem.ResolveSymbolicLink(assetPath) ?? assetPath;
        long ticks = 0;
        try
        {
            ticks = fileSystem.GetFileStat(resolvedPath)?.LastWriteTime.Ticks ?? 0;
        }
        catch { }

        string cacheValue = $"{resolvedPath}?t={ticks}";
        if (collectionId > 0 && plexHasAsset && cache.TryGetValue(cacheKey, out var lastValue) && string.Equals(lastValue, cacheValue, StringComparison.Ordinal))
            return AssetUploadOutcome.Skipped;

        if (!dryRun)
        {
            bool uploaded =
                prefix == "themes"
                    ? await plexCollections.UploadCollectionThemeAsync(collectionId, resolvedPath, target, cancellationToken).ConfigureAwait(false)
                    : await plexCollections.UploadCollectionImageAsync(collectionId, resolvedPath, prefix, target, cancellationToken).ConfigureAwait(false);
            if (!uploaded)
                return AssetUploadOutcome.None;

            cache[cacheKey] = cacheValue;
        }

        uploadedDetails.Add(new CollectionUploadDetail(target.Title, isMovieTarget, label, collectionName, collectionId));
        logger.LogInformation("CollectionService: {Prefix}{LogContext} {Label} for collection -> {Collection}", dryRun ? "[DRYRUN] " : "", logContext, label, collectionName);
        return AssetUploadOutcome.Uploaded;
    }

    #endregion
}
