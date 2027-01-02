using System.Diagnostics;
using System.Security.Cryptography;
using Shoko.Abstractions.FileSystem;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.Image.CrossReferences;
using Shoko.Abstractions.Metadata.Image.Options;

namespace ShokoRelay.Services;

#region Data Models

/// <summary>Identifies the source category of a synced image asset.</summary>
internal enum ImageSyncCategory
{
    /// <summary>Local collection poster image.</summary>
    CollectionPoster,

    /// <summary>Local series artwork (poster, backdrop, or logo).</summary>
    SeriesArt,

    /// <summary>Local season poster image for default TMDB, alternate TMDB, or custom Shoko orderings.</summary>
    SeasonPoster,

    /// <summary>Local episode or movie thumbnail image.</summary>
    LocalThumb,

    /// <summary>Plex-generated episode thumbnail image.</summary>
    PlexThumb,
}

/// <summary>Represents the final result of an image synchronization task.</summary>
/// <param name="Processed">Total number of images evaluated.</param>
/// <param name="Uploaded">Total number of images successfully uploaded to Shoko.</param>
/// <param name="Skipped">Total number of images already set and skipped from re-uploading.</param>
/// <param name="Errors">Count of errors encountered during connection, upload, or missing thumbnails.</param>
/// <param name="UploadedDetails">List of specific images that were uploaded.</param>
/// <param name="ErrorsList">List of specific error messages and items failing to provide thumbnails.</param>
/// <param name="TotalElapsed">The total time elapsed during the task.</param>
/// <param name="Purged">Total number of stale or orphaned images purged from Shoko.</param>
/// <param name="CollectionPostersUploaded">Number of collection posters uploaded.</param>
/// <param name="SeriesArtUploaded">Number of local series artwork files uploaded.</param>
/// <param name="LocalThumbsUploaded">Number of local episode or movie thumbnails uploaded.</param>
/// <param name="PlexThumbsUploaded">Number of Plex-generated thumbnails uploaded.</param>
/// <param name="SeasonPostersUploaded">Number of local season posters uploaded to default TMDB, alternate TMDB, or custom Shoko ordering seasons.</param>
public sealed record ImageSyncResult(
    int Processed,
    int Uploaded,
    int Skipped,
    int Errors,
    List<string> UploadedDetails,
    List<string> ErrorsList,
    TimeSpan TotalElapsed,
    int Purged = 0,
    int CollectionPostersUploaded = 0,
    int SeriesArtUploaded = 0,
    int LocalThumbsUploaded = 0,
    int PlexThumbsUploaded = 0,
    int SeasonPostersUploaded = 0
);

#endregion

/// <summary>Service responsible for syncing Plex-generated episode thumbnails and local metadata assets (posters, backdrops, logos) back to Shoko.</summary>
/// <param name="plexClient">Plex client.</param>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="imageManager">Shoko image manager.</param>
/// <param name="fileSystem">Shoko file system service.</param>
/// <param name="logger">Logger instance.</param>
public partial class ImageSyncService(PlexClient plexClient, IMetadataService metadataService, IImageManager imageManager, IFileSystem fileSystem, ILogger<ImageSyncService> logger)
{
    #region Setup

    /// <summary>Static configurations for local series artwork types.</summary>
    private static readonly (string[] Names, ImageEntityType Type, string Label)[] s_seriesImageConfigs =
    [
        (["poster", "folder", "show"], ImageEntityType.Primary, "poster"),
        (["art", "backdrop", "background", "fanart"], ImageEntityType.Backdrop, "backdrop"),
        (["clearlogo", "logo"], ImageEntityType.Logo, "logo"),
    ];

    /// <summary>Listing options restricting directory enumeration to supported artwork file extensions.</summary>
    private static readonly FileSystemListingOptions s_artworkListingOptions = new() { Extensions = PlexConstants.LocalMediaAssets.Artwork.Keys };

    private readonly SemaphoreSlim _syncLock = new(1, 1);

    /// <summary>Serializes Shoko image manager write operations across parallel thumbnail and asset tasks.</summary>
    private readonly SemaphoreSlim _imageWriteLock = new(1, 1);

    /// <summary>Cached MD5 hashes keyed by resolved physical file path with size and last-write ticks.</summary>
    private ConcurrentDictionary<string, (long Size, long LastWriteTimeTicks, string Md5)>? _md5Cache;

    /// <summary>Marks whether <see cref="_md5Cache"/> has unsaved changes.</summary>
    private int _md5CacheDirty;

    /// <summary>Absolute path to the persisted image MD5 stat cache file.</summary>
    private static string ImageMd5CachePath => Path.Combine(CacheDirectory, ShokoRelayConstants.FileImageSyncCache);

    #endregion

    #region Public API

    /// <summary>Scans all configured Plex libraries and local VFS paths to upload missing or updated screenshots, posters, backdrops, and logos back to Shoko.</summary>
    /// <param name="allowedSeriesIds">Optional collection of series IDs to limit processing to.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    /// <returns>A summary result containing statistics on the synchronization run.</returns>
    public async Task<ImageSyncResult> SyncImagesAsync(IEnumerable<int>? allowedSeriesIds = null, CancellationToken cancellationToken = default, IProgress<decimal>? progress = null)
    {
        var stopwatch = Stopwatch.StartNew();
        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var targets = plexClient.GetConfiguredTargets();
            var allowedPrimaryIds = allowedSeriesIds?.Select(id => OverrideHelper.GetPrimary(id, metadataService)).Distinct().ToList();
            var allSeries =
                allowedPrimaryIds != null ? [.. allowedPrimaryIds.Select(metadataService.GetShokoSeriesByID).OfType<IShokoSeries>()] : metadataService.GetAllShokoSeries()?.Cast<IShokoSeries>().ToList() ?? [];
            HashSet<int>? allowedSet = allowedPrimaryIds != null ? [.. allowedPrimaryIds] : null;
            if (allowedSet != null && allSeries.Count == 0)
                return new ImageSyncResult(0, 0, 0, 0, [], [], stopwatch.Elapsed);

            var stages = progress.InStages(7m, 1m, 2m);
            stages.Report(0);

            EnsureMd5CacheLoaded();
            var syncDetails = Settings.TmdbThumbnails ? "" : " + Plex episode thumbnails";
            logger.LogInformation("ImageSyncService: Starting image synchronization (local collection/series artwork{Details})...", syncDetails);

            var preferredOrderingIdCache = new ConcurrentDictionary<int, string?>();
            var folderOnlineCache = new ConcurrentDictionary<int, Lazy<bool>>();
            var errorsBag = new ConcurrentBag<string>();
            var uploadedBag = new ConcurrentBag<string>();
            var (processed, uploaded, skipped, purged, errors) = (0, 0, 0, 0, 0);
            var (collectionPostersUploaded, seriesArtUploaded, seasonPostersUploaded, localThumbsUploaded, plexThumbsUploaded) = (0, 0, 0, 0, 0);

            // Thread-safely updates processed, uploaded, skipped, error, purged, and per-category counters
            void AddStats(ImageSyncCategory category, bool handled, bool wasUploaded, bool wasSkipped, bool hasError, int purgedCount = 0)
            {
                if (purgedCount > 0)
                    Interlocked.Add(ref purged, purgedCount);
                if (handled && (wasUploaded || wasSkipped || hasError))
                    Interlocked.Increment(ref processed);
                if (wasUploaded)
                {
                    Interlocked.Increment(ref uploaded);
                    _ = category switch
                    {
                        ImageSyncCategory.CollectionPoster => Interlocked.Increment(ref collectionPostersUploaded),
                        ImageSyncCategory.SeriesArt => Interlocked.Increment(ref seriesArtUploaded),
                        ImageSyncCategory.SeasonPoster => Interlocked.Increment(ref seasonPostersUploaded),
                        ImageSyncCategory.LocalThumb => Interlocked.Increment(ref localThumbsUploaded),
                        ImageSyncCategory.PlexThumb => Interlocked.Increment(ref plexThumbsUploaded),
                        _ => 0,
                    };
                }
                else if (wasSkipped)
                    Interlocked.Increment(ref skipped);
                else if (hasError)
                    Interlocked.Increment(ref errors);
            }

            // Sync Episode Thumbnails (Local & Plex)
            if (targets.Count > 0)
                await SyncEpisodeThumbnailsAsync(targets, allowedSet, preferredOrderingIdCache, folderOnlineCache, errorsBag, uploadedBag, AddStats, cancellationToken, stages).ConfigureAwait(false);

            stages.NextStage();

            // Sync Collection Posters
            await SyncCollectionPostersAsync(allSeries, folderOnlineCache, errorsBag, uploadedBag, AddStats, cancellationToken, stages).ConfigureAwait(false);

            stages.NextStage();

            // Sync Local Series Images (Posters, Backdrops, Logos)
            await SyncLocalSeriesImagesAsync(allSeries, folderOnlineCache, errorsBag, uploadedBag, AddStats, cancellationToken, stages).ConfigureAwait(false);

            stopwatch.Stop();
            logger.LogInformation("ImageSyncService: Finished synchronization -> uploaded {UploadedCount} new images to Shoko in {Elapsed}ms", uploaded, stopwatch.ElapsedMilliseconds);
            SaveMd5CacheIfDirty();
            stages.Complete();
            return new ImageSyncResult(
                processed,
                uploaded,
                skipped,
                errors,
                [.. uploadedBag.OrderBy(item => item)],
                [.. errorsBag.OrderBy(item => item)],
                stopwatch.Elapsed,
                purged,
                collectionPostersUploaded,
                seriesArtUploaded,
                localThumbsUploaded,
                plexThumbsUploaded,
                seasonPostersUploaded
            );
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Removes and purges all custom images and thumbnails owned by Shoko Relay across both Relay sources.</summary>
    /// <returns>The total number of images purged.</returns>
    public async Task<int> PurgeAllRelayImagesAsync()
    {
        await _syncLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _imageWriteLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var xrefs = imageManager
                    .GetAllImageCrossReferences(new ImageCrossReferenceFilteringOptions { XrefSource = ServiceRegistration.RelaySource })
                    .Concat(imageManager.GetAllImageCrossReferences(new ImageCrossReferenceFilteringOptions { XrefSource = ServiceRegistration.RelayPlexSource }))
                    .ToList();
                int purged = await PurgeCrossReferencesUnlockedAsync(xrefs).ConfigureAwait(false);
                if (_md5Cache != null)
                {
                    _md5Cache.Clear();
                    Interlocked.Exchange(ref _md5CacheDirty, 1);
                    SaveMd5CacheIfDirty();
                }
                else if (File.Exists(ImageMd5CachePath))
                    File.Delete(ImageMd5CachePath);
                return purged;
            }
            finally
            {
                _imageWriteLock.Release();
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    #endregion

    #region Core Processing Logic

    /// <summary>Universal method for caching, purging, and uploading local image assets.</summary>
    /// <param name="foundFile">The candidate local file path, or <c>null</c> if none was found.</param>
    /// <param name="entity">The Shoko metadata entity receiving the image.</param>
    /// <param name="imageType">The target image entity type.</param>
    /// <param name="label">Human-readable asset label for log messages.</param>
    /// <param name="entityName">Human-readable entity label for log messages.</param>
    /// <param name="uploadDetail">Optional detail label recorded on successful upload.</param>
    /// <param name="uploadedBag">Thread-safe collection for recording uploaded asset details.</param>
    /// <param name="errorsBag">Thread-safe collection for recording upload errors.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A tuple indicating whether the file exists, was uploaded, was skipped, or errored.</returns>
    private async Task<(bool FileExists, bool Uploaded, bool Skipped, bool Error, int Purged)> ProcessLocalAssetAsync(
        string? foundFile,
        IWithImages entity,
        ImageEntityType imageType,
        string label,
        string entityName,
        string? uploadDetail,
        ConcurrentBag<string> uploadedBag,
        ConcurrentBag<string> errorsBag,
        CancellationToken cancellationToken = default
    )
    {
        // Resolve a file's physical target (bypassing symlinks) and capture stat metadata for MD5 caching
        bool exists = false;
        long fileSize = 0;
        long fileTicks = 0;
        if (!string.IsNullOrEmpty(foundFile))
            try
            {
                if (fileSystem.GetFileStat(foundFile) is { } initialStat)
                {
                    string resolved = fileSystem.ResolveSymbolicLink(foundFile) ?? foundFile;
                    var effectiveStat = string.Equals(resolved, foundFile, VfsShared.PathComparison) ? initialStat : fileSystem.GetFileStat(resolved);
                    if (effectiveStat != null)
                    {
                        foundFile = resolved;
                        fileSize = effectiveStat.Size;
                        fileTicks = effectiveStat.LastWriteTime.Ticks;
                        exists = true;
                    }
                }
            }
            catch { }

        var existingXrefs = entity
            .GetImageCrossReferences(
                new ImageCrossReferenceFilteringOptions
                {
                    ImageType = imageType,
                    XrefSource = ServiceRegistration.RelaySource,
                    LinkedEntityImages = false,
                }
            )
            .ToList();

        if (!exists)
        {
            int purgedCount = 0;
            if (existingXrefs.Count > 0)
            {
                logger.LogDebug("ImageSyncService: Local {Label} for -> {Entity} no longer present on disk ... Purging from Shoko", label, entityName);
                purgedCount = await PurgeEntityImagesAsync(entity, imageType, ServiceRegistration.RelaySource, cancellationToken).ConfigureAwait(false);
            }
            return (false, false, false, false, purgedCount);
        }

        string md5;
        if (_md5Cache != null && fileTicks > 0 && _md5Cache.TryGetValue(foundFile!, out var cachedMd5) && cachedMd5.Size == fileSize && cachedMd5.LastWriteTimeTicks == fileTicks)
            md5 = cachedMd5.Md5;
        else
        {
            using (var fileStream = VfsShared.OpenReadShared(foundFile!, fileSystem))
                md5 = Convert.ToHexString(MD5.HashData(fileStream));

            if (_md5Cache != null && fileTicks > 0)
            {
                _md5Cache[foundFile!] = (fileSize, fileTicks, md5);
                Interlocked.Exchange(ref _md5CacheDirty, 1);
            }
        }

        var matchingXref = existingXrefs.FirstOrDefault(xref => string.Equals(xref.GetImage()?.ResourceID, md5, StringComparison.OrdinalIgnoreCase));
        if (matchingXref != null)
            return (true, false, true, false, 0); // Skipped: We already own this exact image for this entity. Shoko handles the IsPreferred exclusivity natively.

        logger.LogDebug("ImageSyncService: Local {Label} changed or new for -> {Entity} ... Uploading", label, entityName);

        int replacedPurged = 0;
        try
        {
            await _imageWriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                replacedPurged = await PurgeEntityImagesUnlockedAsync(entity, imageType, xref => xref.Source == ServiceRegistration.RelaySource).ConfigureAwait(false);

                // Upload a local file from disk to Shoko and establish explicit ownership using the RelaySource cross-reference
                using var stream = VfsShared.OpenReadShared(foundFile!, fileSystem);
                UploadAndPreferImage(stream, entity, imageType, ServiceRegistration.RelaySource);
            }
            finally
            {
                _imageWriteLock.Release();
            }

            if (uploadDetail != null)
            {
                uploadedBag.Add(uploadDetail);
                logger.LogDebug("ImageSyncService: Successfully uploaded and preferred {Label} for -> {Entity}", label, entityName);
            }
            return (true, true, false, false, replacedPurged);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            errorsBag.Add($"Failed to process {label} for -> {entityName}: {exception.Message}");
            logger.LogWarning(exception, "ImageSyncService: Failed to upload {Label} for -> {Entity}", label, entityName);
            return (true, false, false, true, replacedPurged);
        }
    }

    /// <summary>Downloads and processes Plex-generated thumbnails.</summary>
    /// <param name="thumbUrl">The Plex-relative thumbnail path to download.</param>
    /// <param name="episode">The Shoko episode receiving the thumbnail.</param>
    /// <param name="episodeLogName">Human-readable episode label for log messages.</param>
    /// <param name="target">The source Plex library target.</param>
    /// <param name="errorsBag">Thread-safe collection for recording download or upload errors.</param>
    /// <param name="uploadedBag">Thread-safe collection for recording uploaded thumbnail details.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A tuple indicating whether the thumbnail was handled, uploaded, skipped, or errored.</returns>
    private async Task<(bool Handled, bool Uploaded, bool Skipped, bool Error)> ProcessPlexThumbnailAsync(
        string thumbUrl,
        IShokoEpisode episode,
        string episodeLogName,
        PlexLibraryTarget target,
        ConcurrentBag<string> errorsBag,
        ConcurrentBag<string> uploadedBag,
        CancellationToken cancellationToken
    )
    {
        var existingXrefs = episode
            .GetImageCrossReferences(
                new ImageCrossReferenceFilteringOptions
                {
                    ImageType = ImageEntityType.Backdrop,
                    XrefSource = ServiceRegistration.RelayPlexSource,
                    LinkedEntityImages = false,
                }
            )
            .ToList();

        if (existingXrefs.Count > 0)
            return (true, false, true, false); // Skipped: We already own a downloaded Plex thumbnail for this episode.

        logger.LogTrace("ImageSyncService: Fetching Plex thumbnail for episode -> {LogName}", episodeLogName);
        try
        {
            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestCts.CancelAfter(TimeSpan.FromSeconds(15));
            using var request = plexClient.CreateRequest(HttpMethod.Get, thumbUrl, target);
            using var response = await plexClient.SendAsync(request, requestCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                errorsBag.Add($"[Failed Plex Download] {episodeLogName} (HTTP {response.StatusCode})");
                return (true, false, false, true);
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(requestCts.Token).ConfigureAwait(false);

            // Stream through imageManager.UploadImage to guarantee cross-reference creation for both new and existing images
            await _imageWriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var stream = new MemoryStream(bytes);
                UploadAndPreferImage(stream, episode, ImageEntityType.Backdrop, ServiceRegistration.RelayPlexSource);
            }
            finally
            {
                _imageWriteLock.Release();
            }

            uploadedBag.Add($"[Plex Thumb] {episodeLogName}");
            logger.LogDebug("ImageSyncService: Successfully uploaded and preferred thumbnail for episode -> {LogName}", episodeLogName);
            return (true, true, false, false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            errorsBag.Add($"[Plex Thumbnail Timeout] {episodeLogName} (Timed out after 15s)");
            logger.LogWarning("ImageSyncService: Timed out fetching Plex thumbnail for {LogName}", episodeLogName);
            return (true, false, false, true);
        }
        catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
        {
            string errorDetail = PlexClient.FormatNetworkError(exception);
            errorsBag.Add($"[Plex Thumbnail Error] {episodeLogName}: {errorDetail}");
            logger.LogWarning("ImageSyncService: Failed to fetch Plex thumbnail for {LogName} -> {Error}", episodeLogName, errorDetail);
            return (true, false, false, true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            errorsBag.Add($"[Plex Thumbnail Exception] {episodeLogName}: {exception.Message}");
            logger.LogWarning(exception, "ImageSyncService: Failed to process Plex thumbnail for {LogName}", episodeLogName);
            return (true, false, false, true);
        }
    }

    #endregion

    #region Internal Helpers

    /// <summary>Purges stale or demoted cross-referenced images for an entity for a specific metadata source.</summary>
    /// <param name="entity">The Shoko metadata entity.</param>
    /// <param name="imageType">The target image entity type.</param>
    /// <param name="xrefSource">The cross-reference metadata source to purge.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of orphaned images purged.</returns>
    private Task<int> PurgeEntityImagesAsync(IWithImages entity, ImageEntityType imageType, MetadataSource xrefSource, CancellationToken cancellationToken = default) =>
        PurgeEntityImagesAsync(entity, imageType, xref => xref.Source == xrefSource, xrefSource, cancellationToken);

    /// <summary>Purges stale or demoted cross-referenced images for an entity based on a matching predicate.</summary>
    /// <param name="entity">The Shoko metadata entity.</param>
    /// <param name="imageType">The target image entity type.</param>
    /// <param name="predicate">Filter predicate to select cross-references for purging.</param>
    /// <param name="xrefSource">Optional cross-reference metadata source to filter on at the database level.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of orphaned images purged.</returns>
    private async Task<int> PurgeEntityImagesAsync(
        IWithImages entity,
        ImageEntityType imageType,
        Func<IImageCrossReference, bool> predicate,
        MetadataSource? xrefSource = null,
        CancellationToken cancellationToken = default
    )
    {
        await _imageWriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await PurgeEntityImagesUnlockedAsync(entity, imageType, predicate, xrefSource).ConfigureAwait(false);
        }
        finally
        {
            _imageWriteLock.Release();
        }
    }

    /// <summary>Purges stale or demoted cross-referenced images for an entity without acquiring <see cref="_imageWriteLock"/>.</summary>
    /// <param name="entity">The Shoko metadata entity.</param>
    /// <param name="imageType">The target image entity type.</param>
    /// <param name="predicate">Filter predicate to select cross-references for purging.</param>
    /// <param name="xrefSource">Optional cross-reference metadata source to filter on at the database level.</param>
    /// <returns>The number of orphaned images purged.</returns>
    private async Task<int> PurgeEntityImagesUnlockedAsync(IWithImages entity, ImageEntityType imageType, Func<IImageCrossReference, bool> predicate, MetadataSource? xrefSource = null)
    {
        try
        {
            var filterOptions = new ImageCrossReferenceFilteringOptions
            {
                ImageType = imageType,
                XrefSource = xrefSource,
                LinkedEntityImages = false,
            };
            return await PurgeCrossReferencesUnlockedAsync(entity.GetImageCrossReferences(filterOptions).Where(predicate)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "ImageSyncService: Failed to purge stale images for entity of type {Type}", entity.GetType().Name);
            return 0;
        }
    }

    /// <summary>Removes the specified cross-references and purges any orphaned underlying images under <see cref="_imageWriteLock"/>.</summary>
    /// <param name="xrefs">The cross-references to remove.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of orphaned images purged.</returns>
    private async Task<int> PurgeCrossReferencesAsync(IEnumerable<IImageCrossReference> xrefs, CancellationToken cancellationToken = default)
    {
        await _imageWriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await PurgeCrossReferencesUnlockedAsync(xrefs).ConfigureAwait(false);
        }
        finally
        {
            _imageWriteLock.Release();
        }
    }

    /// <summary>Removes the specified cross-references and purges any orphaned underlying images without acquiring <see cref="_imageWriteLock"/>.</summary>
    /// <param name="xrefs">The cross-references to remove.</param>
    /// <returns>The number of orphaned images purged.</returns>
    private async Task<int> PurgeCrossReferencesUnlockedAsync(IEnumerable<IImageCrossReference> xrefs)
    {
        int purgedCount = 0;
        foreach (var xref in xrefs)
        {
            imageManager.RemoveImageCrossReference(xref);
            // Only purge the underlying image if no other entities are actively referencing it
            if (imageManager.GetImageByID(xref.ImageID) is { } oldImage && oldImage.GetCrossReferences().Count == 0 && await imageManager.PurgeImage(oldImage).ConfigureAwait(false))
                purgedCount++;
        }
        return purgedCount;
    }

    /// <summary>Uploads an image stream to Shoko under the specified source, links it to the entity, and marks it as preferred.</summary>
    /// <param name="stream">Readable image content stream.</param>
    /// <param name="entity">Target Shoko entity.</param>
    /// <param name="imageType">Target image entity type.</param>
    /// <param name="source">Owning metadata source.</param>
    private void UploadAndPreferImage(Stream stream, IWithImages entity, ImageEntityType imageType, MetadataSource source)
    {
        var uploadedImage = imageManager.UploadImage(stream, null, source);
        var addedXref = imageManager.AddImageCrossReference(
            entity,
            uploadedImage,
            new ImageCrossReferenceData
            {
                ImageType = imageType,
                Source = source,
                IsPreferred = true,
                IsDesired = true,
            }
        );
        imageManager.SetPreferredImageForEntity(addedXref);
    }

    /// <summary>Loads the persisted image MD5 stat cache from disk once per service lifetime.</summary>
    private void EnsureMd5CacheLoaded()
    {
        if (_md5Cache != null)
            return;

        var cache = new ConcurrentDictionary<string, (long Size, long LastWriteTimeTicks, string Md5)>(VfsShared.PathComparer);
        if (File.Exists(ImageMd5CachePath))
            try
            {
                foreach (var line in VfsShared.ReadLinesShared(ImageMd5CachePath))
                {
                    var parts = line.Split('|', 4);
                    if (parts.Length == 4 && long.TryParse(parts[1], out long size) && long.TryParse(parts[2], out long ticks) && parts[3].Length > 0)
                        cache[parts[0]] = (size, ticks, parts[3]);
                }
            }
            catch { }

        _md5Cache = cache;
        Interlocked.Exchange(ref _md5CacheDirty, 0);
    }

    /// <summary>Atomically persists <see cref="_md5Cache"/> when entries were added or cleared during the run.</summary>
    private void SaveMd5CacheIfDirty()
    {
        if (_md5Cache == null || Interlocked.Exchange(ref _md5CacheDirty, 0) == 0)
            return;

        try
        {
            VfsShared.WriteLinesAtomic(ImageMd5CachePath, _md5Cache.Select(static pair => $"{pair.Key}|{pair.Value.Size}|{pair.Value.LastWriteTimeTicks}|{pair.Value.Md5}"));
        }
        catch { }
    }

    #endregion
}
