using System.Diagnostics;

namespace ShokoRelay.Services;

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

    #region Meta & Cache Helpers

    /// <summary>Formats an NFO collection title override as a Plex sort title using the configured sort-title setting.</summary>
    /// <param name="nfoTitle">The NFO title override, or <c>null</c>.</param>
    /// <returns>The formatted sort title, or <c>null</c> when no override title is set.</returns>
    private static string? FormatNfoSortTitle(string? nfoTitle) => !string.IsNullOrWhiteSpace(nfoTitle) ? (Settings.UseShokoSortTitles ? TextHelper.FormatShokoSortTitle(nfoTitle) : nfoTitle) : null;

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
        CancellationToken cancellationToken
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
                .UpdateCollectionMetadataAsync(collectionId, updateTitle, updateSortTitle, updateSummary, target, cancellationToken, lockedFields, updateContentRating)
                .ConfigureAwait(false);
            metadataUpdated = metadataOutcome.Updated;
            if (metadataOutcome.LockedFieldsSkipped > 0)
            {
                lockedFieldsSkipped += metadataOutcome.LockedFieldsSkipped;
                hadLockedField = true;
            }
        }

        bool IsThemeLocked()
        {
            if (lockedFields?.Contains("theme") != true)
                return false;

            lockedFieldsSkipped++;
            hadLockedField = true;
            logger.LogDebug("CollectionService: Skipping locked theme field for {Kind}'{Collection}' (RatingKey: {RatingKey})", isSmart ? "smart collection " : "collection ", displayTitle, collectionId);
            return true;
        }

        async Task HandleMissingOrClearedThemeAsync()
        {
            if (collectionId <= 0 || !cache.ContainsKey(themeCacheKey))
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

    #endregion

    #region Asset Cleanup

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
                    var allowedTitles = plexCollections.ResolveFilteredCollectionTitles(filterSeries, isMovieTarget, plexMetadata, metadataService);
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
