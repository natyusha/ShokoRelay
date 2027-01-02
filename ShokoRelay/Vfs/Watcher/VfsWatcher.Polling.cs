using Shoko.Abstractions.FileSystem;
using ShokoRelay.Sync;

namespace ShokoRelay.Vfs;

public partial class VfsWatcher
{
    #region Polling Setup

    /// <summary>Debounced delay before running Plex/Shoko updates after local collection image changes.</summary>
    private static readonly TimeSpan s_collectionDebounce = TimeSpan.FromSeconds(5);

    /// <summary>Polling interval used in <see cref="SidecarWatchMode.Polling"/> mode or when filesystem watchers fail.</summary>
    private static readonly TimeSpan s_fastPollingInterval = TimeSpan.FromMinutes(5);

    /// <summary>Conservative reconciliation interval used in <see cref="SidecarWatchMode.Automatic"/> mode to catch remote NAS/SMB/NFS updates.</summary>
    private static readonly TimeSpan s_automaticReconcileInterval = TimeSpan.FromMinutes(30);

    /// <summary>Non-recursive directory listing options reused across sidecar scans.</summary>
    private static readonly FileSystemListingOptions s_flatListingOptions = new();

    /// <summary>Recursive directory listing options reused across attachment and local extra subfolder scans.</summary>
    private static readonly FileSystemListingOptions s_recursiveListingOptions = new() { Recursive = true };

    /// <summary>Directory listing options restricting <c>!CollectionMetadata</c> enumeration to supported artwork, MP3, and NFO extensions.</summary>
    private static readonly FileSystemListingOptions s_collectionMetadataListingOptions = new() { Extensions = [.. PlexConstants.LocalMediaAssets.Artwork.Keys, ".mp3", ".nfo"] };

    /// <summary>Serializes reads and updates to the polling baseline snapshots across polling and VFS rebuild tasks.</summary>
    private readonly SemaphoreSlim _pollSnapshotLock = new(1, 1);

    /// <summary>Active cancellation source controlling the debounced <c>!CollectionMetadata</c> sync task.</summary>
    private CancellationTokenSource? _collectionSyncCts;

    /// <summary>Collection metadata file paths queued during the active debounce window.</summary>
    private readonly ConcurrentDictionary<string, byte> _pendingCollectionMetadata = new(VfsShared.PathComparer);

    /// <summary>Cached sidecar file timestamps keyed by indexed directory then file path for differential polling.</summary>
    private Dictionary<string, Dictionary<string, long>> _sidecarPollSnapshot = new(VfsShared.PathComparer);

    /// <summary>Cached <c>!CollectionMetadata</c> file timestamps keyed by path for differential polling.</summary>
    private Dictionary<string, long> _collectionPollSnapshot = new(VfsShared.PathComparer);

    #endregion

    #region Polling & Snapshots

    /// <summary>Periodically scans tracked series directories and <c>!CollectionMetadata</c> for changes missed by filesystem watchers (such as SMB/NFS mounts).</summary>
    /// <param name="pollCts">Cancellation token source owning this polling loop.</param>
    /// <param name="pollToken">Cancellation token signaled when sidecar watching stops.</param>
    private async Task RunSidecarPollingLoopAsync(CancellationTokenSource pollCts, CancellationToken pollToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), pollToken).ConfigureAwait(false);
            try
            {
                await RefreshPolledSnapshotsAsync(seriesIds: null, refreshCollections: true, pollToken, fullRebuild: true).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "VFS: Initial sidecar poll baseline skipped due to transient I/O error -> will retry next cycle");
            }

            while (!pollToken.IsCancellationRequested)
            {
                var interval = Settings.Advanced.SidecarWatchMode == SidecarWatchMode.Polling || _watcherDegraded ? s_fastPollingInterval : s_automaticReconcileInterval;
                await Task.Delay(interval, pollToken).ConfigureAwait(false);

                try
                {
                    var affectedSeriesIds = new HashSet<int>();
                    bool collectionChanged = false;

                    await _pollSnapshotLock.WaitAsync(pollToken).ConfigureAwait(false);
                    try
                    {
                        EnsureSidecarDirectoryIndex();
                        var currentSidecarsByDir = CaptureDirectoriesSidecars(_dirToSeriesIds.Keys, Settings, pollToken);
                        var currentCollectionImages = CaptureCollectionSnapshots(pollToken);

                        // Reports added, modified (timestamp changed), and deleted paths between two snapshots
                        static void CollectSnapshotDiffs(Dictionary<string, long> previous, Dictionary<string, long> current, Action<string> onChanged)
                        {
                            foreach (var (filePath, ticks) in current)
                                if (!previous.TryGetValue(filePath, out long oldTicks) || oldTicks != ticks)
                                    onChanged(filePath);

                            foreach (var filePath in previous.Keys)
                                if (!current.ContainsKey(filePath))
                                    onChanged(filePath);
                        }

                        foreach (var (directory, currentFiles) in currentSidecarsByDir)
                        {
                            // Newly indexed directories already had their pre-existing sidecars linked during initial VFS creation; seed as baseline without re-queuing
                            if (!_sidecarPollSnapshot.TryGetValue(directory, out var previousFiles))
                                continue;

                            if (!_dirToSeriesIds.TryGetValue(directory, out var candidateIds) || candidateIds.Count == 0)
                                continue;

                            CollectSnapshotDiffs(previousFiles, currentFiles, filePath =>
                            {
                                IEnumerable<int> targetIds = candidateIds.Count > 10 ? FilterMixedDirectorySeriesIds(filePath, candidateIds) : candidateIds;
                                foreach (int seriesId in targetIds)
                                    affectedSeriesIds.Add(seriesId);
                            });
                        }

                        CollectSnapshotDiffs(_collectionPollSnapshot, currentCollectionImages, filePath =>
                        {
                            _pendingCollectionMetadata[filePath] = 0;
                            collectionChanged = true;
                        });

                        _sidecarPollSnapshot = currentSidecarsByDir;
                        _collectionPollSnapshot = currentCollectionImages;
                    }
                    finally
                    {
                        _pollSnapshotLock.Release();
                    }

                    if (affectedSeriesIds.Count > 0)
                    {
                        logger.LogInformation("VFS: Sidecar poll detected updates for {Count} series -> queuing VFS refresh", affectedSeriesIds.Count);
                        EnqueueSeries(affectedSeriesIds, invalidateMetadata: true, fromSidecar: true);
                    }

                    if (collectionChanged)
                        ScheduleDebouncedCollectionSync();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(exception, "VFS: Sidecar poll pass skipped due to transient I/O error -> will retry next cycle");
                }
            }
        }
        catch (OperationCanceledException) when (pollToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "VFS: Sidecar polling loop terminated unexpectedly");
        }
        finally
        {
            lock (_sidecarGate)
                if (ReferenceEquals(_sidecarPollCts, pollCts))
                    _sidecarPollCts = null;
            try
            {
                pollCts.Dispose();
            }
            catch { }
        }
    }

    /// <summary>Updates polling baseline snapshots after VFS or collection updates so already-processed changes are not re-queued on the next poll.</summary>
    /// <param name="seriesIds">Optional primary Shoko series IDs whose directories should be refreshed.</param>
    /// <param name="refreshCollections">Whether to refresh the <c>!CollectionMetadata</c> snapshot.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="fullRebuild">When <c>true</c>, replaces the full baseline snapshot across all indexed directories.</param>
    /// <returns>A task representing the snapshot refresh operation.</returns>
    private async Task RefreshPolledSnapshotsAsync(IReadOnlyCollection<int>? seriesIds, bool refreshCollections, CancellationToken cancellationToken, bool fullRebuild = false)
    {
        if (_sidecarPollCts == null || (!fullRebuild && !refreshCollections && seriesIds is not { Count: > 0 }))
            return;

        await _pollSnapshotLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (fullRebuild)
            {
                EnsureSidecarDirectoryIndex();
                _sidecarPollSnapshot = CaptureDirectoriesSidecars(_dirToSeriesIds.Keys, Settings, cancellationToken);
                _collectionPollSnapshot = CaptureCollectionSnapshots(cancellationToken);
                return;
            }

            if (seriesIds is { Count: > 0 })
            {
                EnsureSidecarDirectoryIndex();
                var idSet = seriesIds as HashSet<int> ?? [.. seriesIds];
                var targetDirs = _dirToSeriesIds.Where(pair => pair.Value.Any(idSet.Contains)).Select(static pair => pair.Key).ToList();
                var captured = CaptureDirectoriesSidecars(targetDirs, Settings, cancellationToken);
                foreach (var directory in targetDirs)
                    if (captured.TryGetValue(directory, out var dirFiles))
                        _sidecarPollSnapshot[directory] = dirFiles;
                    else
                        _sidecarPollSnapshot.Remove(directory);
            }

            if (refreshCollections)
                _collectionPollSnapshot = CaptureCollectionSnapshots(cancellationToken);
        }
        finally
        {
            _pollSnapshotLock.Release();
        }
    }

    /// <summary>Scans the supplied indexed series directories in parallel for recognized sidecar files and attachment/extra subfolders.</summary>
    /// <param name="directories">The physical directories to scan.</param>
    /// <param name="settings">Active relay configuration.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A dictionary mapping existing directories to their tracked sidecar timestamps.</returns>
    private Dictionary<string, Dictionary<string, long>> CaptureDirectoriesSidecars(IEnumerable<string> directories, RelayConfig settings, CancellationToken cancellationToken)
    {
        var dirList = directories as IReadOnlyList<string> ?? [.. directories];
        var sidecarsByDir = new Dictionary<string, Dictionary<string, long>>(VfsShared.PathComparer);
        if (dirList.Count == 0)
            return sidecarsByDir;

        foreach (var (directory, dirEntries) in fileSystem.GetFileSystemEntriesByDirectory(dirList, s_flatListingOptions, cancellationToken))
        {
            if (dirEntries.Count == 0 && !fileSystem.DirectoryExists(directory))
                continue;

            var dirFiles = new Dictionary<string, long>(VfsShared.PathComparer);
            var extraSubDirs = new List<(string Path, bool IsAttach)>();

            foreach (var entry in dirEntries)
                if (entry.IsDirectory)
                {
                    bool isAttach = VfsHelper.IsAttachmentFolder(entry.Name);
                    bool isLocalExtra = settings.Advanced.PlexLocalExtras && VfsHelper.LocalExtraDirRegex().IsMatch(entry.Name);
                    if ((isAttach || isLocalExtra) && !VfsShared.IsPathIgnored(entry.Path, videoService, settings, isDirectory: true, fileSystem: fileSystem, ignorePlexLocalExtras: false))
                        extraSubDirs.Add((entry.Path, isAttach));
                }
                else if (
                    !IsSuppressedOrTempPath(entry.Path)
                    && !VfsShared.IsPathIgnored(entry.Path, videoService, settings, isDirectory: false, fileSystem: fileSystem, ignorePlexLocalExtras: false)
                    && IsRelevantSidecarPath(entry.Path, isDirectory: false, canBeDirectory: false, settings)
                )
                    dirFiles[entry.Path] = entry.FileStat?.LastWriteTime.Ticks ?? 0;

            if (extraSubDirs.Count > 0)
            {
                var isAttachByDir = extraSubDirs.ToDictionary(static item => item.Path, static item => item.IsAttach, VfsShared.PathComparer);
                foreach (var (subDir, subEntries) in fileSystem.GetFileEntriesByDirectory(extraSubDirs.Select(static item => item.Path), s_recursiveListingOptions, cancellationToken))
                {
                    bool isAttach = isAttachByDir.GetValueOrDefault(subDir);
                    foreach (var subEntry in subEntries)
                        if (!IsSuppressedOrTempPath(subEntry.Path) && (isAttach || videoService.IsAllowedVideoExtension(subEntry.Path)))
                            dirFiles[subEntry.Path] = subEntry.FileStat?.LastWriteTime.Ticks ?? 0;
                }
            }

            sidecarsByDir[directory] = dirFiles;
        }

        return sidecarsByDir;
    }

    /// <summary>Scans all active <c>!CollectionMetadata</c> directories in parallel for recognized artwork, theme, and NFO files.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A dictionary mapping collection metadata file paths to their last write timestamp ticks.</returns>
    private Dictionary<string, long> CaptureCollectionSnapshots(CancellationToken cancellationToken)
    {
        var collectionFiles = new Dictionary<string, long>(VfsShared.PathComparer);
        foreach (
            var (_, entries) in fileSystem.GetFileEntriesByDirectory(
                VfsShared.GetCollectionMetadataDirectories(videoService, onlyVfsEnabled: true, requireExists: true, fileSystem: fileSystem),
                s_collectionMetadataListingOptions,
                cancellationToken
            )
        )
        foreach (var entry in entries)
            if (!IsSuppressedOrTempPath(entry.Path))
                collectionFiles[entry.Path] = entry.FileStat?.LastWriteTime.Ticks ?? 0;

        return collectionFiles;
    }

    #endregion

    #region Collection Metadata Sync

    /// <summary>Schedules a debounced collection metadata and artwork update in response to <c>!CollectionMetadata</c> filesystem changes.</summary>
    private void ScheduleDebouncedCollectionSync()
    {
        CancellationTokenSource cts;
        CancellationToken token;
        lock (_sidecarGate)
        {
            if (Volatile.Read(ref _isRunning) == 0 || _stopCts is not { IsCancellationRequested: false } stopCts)
                return;

            cts = CancellationTokenSource.CreateLinkedTokenSource(stopCts.Token);
            token = cts.Token;
            CancelWithoutDispose(ref _collectionSyncCts);
            _collectionSyncCts = cts;
        }

        VfsShared.RunDetached(async () =>
        {
            try
            {
                await Task.Delay(s_collectionDebounce, token).ConfigureAwait(false);
                var changedFiles = new List<string>();
                foreach (var key in _pendingCollectionMetadata.Keys)
                    if (_pendingCollectionMetadata.TryRemove(key, out _))
                        changedFiles.Add(key);
                if (changedFiles.Count == 0)
                    return;

                bool hasNfoChange = changedFiles.Any(static path => Path.GetExtension(path).Equals(".nfo", StringComparison.OrdinalIgnoreCase));
                bool hasArtworkChange = changedFiles.Any(static path => PlexConstants.LocalMediaAssets.Artwork.ContainsKey(Path.GetExtension(path)));
                var matchedSeries = ResolveSeriesForCollectionMetadata(changedFiles, out bool requiresFullScan);
                var collectionTargetSeries = requiresFullScan ? null : matchedSeries;
                if (!requiresFullScan && matchedSeries.Count == 0)
                    return;

                if (hasNfoChange)
                {
                    if (requiresFullScan)
                        plexMetadata.ClearCache();
                    else
                        foreach (var series in matchedSeries)
                            plexMetadata.InvalidateCache(series.LocalID);
                }

                await SyncHelper.SyncLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (plexClient.IsEnabled)
                    {
                        logger.LogInformation("VFS: Collection metadata change detected -> refreshing Plex collection metadata...");
                        await collectionService.BuildCollectionsAsync(collectionTargetSeries, applyAssignment: hasNfoChange, clean: false, cancellationToken: token).ConfigureAwait(false);
                    }

                    if (hasArtworkChange && Settings.Advanced.EnableImageSync && matchedSeries.Count > 0)
                        await imageSyncService.SyncImagesAsync([.. matchedSeries.Select(static series => series.LocalID)], token).ConfigureAwait(false);
                }
                finally
                {
                    SyncHelper.SyncLock.Release();
                }

                await RefreshPolledSnapshotsAsync(seriesIds: null, refreshCollections: true, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "VFS: Failed to synchronize updated !CollectionMetadata files");
            }
            finally
            {
                lock (_sidecarGate)
                    if (ReferenceEquals(_collectionSyncCts, cts))
                        _collectionSyncCts = null;
                try
                {
                    cts.Dispose();
                }
                catch { }
            }
        });
    }

    /// <summary>Attempts to map changed <c>!CollectionMetadata</c> filenames back to their owning Shoko groups' primary series.</summary>
    /// <param name="metadataPaths">Changed metadata file paths.</param>
    /// <param name="requiresFullScan">Outputs <c>true</c> if any file could represent a smart collection or unmatched collection name.</param>
    /// <returns>Distinct primary series belonging to matched Shoko groups.</returns>
    private List<IShokoSeries> ResolveSeriesForCollectionMetadata(IEnumerable<string> metadataPaths, out bool requiresFullScan)
    {
        requiresFullScan = false;
        var matchedSeries = new Dictionary<int, IShokoSeries>();
        var groups = metadataService.GetAllShokoGroups()?.ToList() ?? [];
        Dictionary<string, IShokoGroup>? nfoTitleGroups = null;

        // Matches a collection metadata base name against explicit c{id}, group title, or unambiguous bare ID
        IShokoGroup? ResolveGroupByBaseName(string baseName)
        {
            string? normalizedKey = PlexHelper.NormalizeCollectionKey(baseName);
            bool isExplicitPrefixedId = baseName.StartsWith(PlexConstants.CollectionPrefix, StringComparison.OrdinalIgnoreCase);
            IShokoGroup? matchedGroup = null;
            if (isExplicitPrefixedId && int.TryParse(baseName[PlexConstants.CollectionPrefix.Length..], out int prefixedGroupId) && prefixedGroupId > 0)
                matchedGroup = metadataService.GetShokoGroupByID(prefixedGroupId);

            matchedGroup ??= normalizedKey != null ? groups.FirstOrDefault(group => PlexHelper.NormalizeCollectionKey(TextHelper.ResolveCollectionTitleFallback(group)) == normalizedKey) : null;

            if (matchedGroup == null && !isExplicitPrefixedId && int.TryParse(baseName, out int bareGroupId) && bareGroupId > 0)
                matchedGroup = metadataService.GetShokoGroupByID(bareGroupId);

            return matchedGroup;
        }

        // Lazily indexes parsed NFO <title> overrides back to their owning Shoko groups
        Dictionary<string, IShokoGroup> GetNfoTitleGroupMap()
        {
            if (nfoTitleGroups != null)
                return nfoTitleGroups;

            nfoTitleGroups = new Dictionary<string, IShokoGroup>(StringComparer.Ordinal);
            var nfoOptions = new FileSystemListingOptions { Extensions = [".nfo"] };
            foreach (
                var (_, entries) in fileSystem.GetFileEntriesByDirectory(VfsShared.GetCollectionMetadataDirectories(videoService, onlyVfsEnabled: true, requireExists: true, fileSystem: fileSystem), nfoOptions)
            )
            foreach (var entry in entries)
                if (
                    PlexHelper.ParseCollectionNfo(entry.Path, fileSystem)?.Title is { Length: > 0 } nfoTitle
                    && PlexHelper.NormalizeCollectionKey(nfoTitle) is { } titleKey
                    && ResolveGroupByBaseName(Path.GetFileNameWithoutExtension(entry.Name)) is { } nfoGroup
                )
                    nfoTitleGroups.TryAdd(titleKey, nfoGroup);

            return nfoTitleGroups;
        }

        foreach (var path in metadataPaths)
        {
            string baseName = PlexHelper.StripCollectionMetadataSuffix(Path.GetFileNameWithoutExtension(path), Path.GetExtension(path));
            IShokoGroup? matchedGroup = ResolveGroupByBaseName(baseName);
            if (matchedGroup == null && PlexHelper.NormalizeCollectionKey(baseName) is { } normalizedKey)
                GetNfoTitleGroupMap().TryGetValue(normalizedKey, out matchedGroup);

            if (matchedGroup == null)
            {
                requiresFullScan = true;
                continue;
            }

            foreach (var series in matchedGroup.AllSeries)
            {
                int primaryId = OverrideHelper.GetPrimary(series.LocalID, metadataService);
                if (metadataService.GetShokoSeriesByID(primaryId) is { } primarySeries)
                    matchedSeries.TryAdd(primaryId, primarySeries);
            }
        }

        return [.. matchedSeries.Values];
    }

    #endregion
}
