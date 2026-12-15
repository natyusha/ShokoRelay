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

    /// <summary>Directory listing options restricting <c>!CollectionImages</c> enumeration to supported artwork extensions.</summary>
    private static readonly FileSystemListingOptions s_collectionArtListingOptions = new() { Extensions = PlexConstants.LocalMediaAssets.Artwork.Keys };

    /// <summary>Serializes reads and updates to the polling baseline snapshots across polling and VFS rebuild tasks.</summary>
    private readonly SemaphoreSlim _pollSnapshotLock = new(1, 1);

    /// <summary>Active cancellation source controlling the debounced <c>!CollectionImages</c> sync task.</summary>
    private CancellationTokenSource? _collectionSyncCts;

    /// <summary>Collection image file paths queued during the active debounce window.</summary>
    private readonly ConcurrentDictionary<string, byte> _pendingCollectionImages = new(VfsShared.PathComparer);

    /// <summary>Cached sidecar file timestamps keyed by indexed directory then file path for differential polling.</summary>
    private Dictionary<string, Dictionary<string, long>> _sidecarPollSnapshot = new(VfsShared.PathComparer);

    /// <summary>Cached <c>!CollectionImages</c> artwork timestamps keyed by path for differential polling.</summary>
    private Dictionary<string, long> _collectionPollSnapshot = new(VfsShared.PathComparer);

    #endregion

    #region Polling & Snapshots

    /// <summary>Periodically scans tracked series directories and <c>!CollectionImages</c> for changes missed by filesystem watchers (such as SMB/NFS mounts).</summary>
    /// <param name="pollCts">Cancellation token source owning this polling loop.</param>
    /// <param name="pollToken">Cancellation token signaled when sidecar watching stops.</param>
    private async Task RunSidecarPollingLoopAsync(CancellationTokenSource pollCts, CancellationToken pollToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), pollToken).ConfigureAwait(false);
            await RefreshPolledSnapshotsAsync(seriesIds: null, refreshCollections: true, pollToken, fullRebuild: true).ConfigureAwait(false);

            while (!pollToken.IsCancellationRequested)
            {
                var interval = Settings.Advanced.SidecarWatchMode == SidecarWatchMode.Polling || _watcherDegraded ? s_fastPollingInterval : s_automaticReconcileInterval;
                await Task.Delay(interval, pollToken).ConfigureAwait(false);

                var affectedSeriesIds = new HashSet<int>();
                bool collectionChanged = false;

                await _pollSnapshotLock.WaitAsync(pollToken).ConfigureAwait(false);
                try
                {
                    EnsureSidecarDirectoryIndex();
                    var currentSidecarsByDir = CaptureDirectoriesSidecars(_dirToSeriesIds.Keys, Settings, pollToken);
                    var currentCollectionImages = CaptureCollectionSnapshots(pollToken);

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
                        _pendingCollectionImages[filePath] = 0;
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
    /// <param name="refreshCollections">Whether to refresh the <c>!CollectionImages</c> snapshot.</param>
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

    /// <summary>Scans all active <c>!CollectionImages</c> directories in parallel for recognized artwork files.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A dictionary mapping artwork file paths to their last write timestamp ticks.</returns>
    private Dictionary<string, long> CaptureCollectionSnapshots(CancellationToken cancellationToken)
    {
        var collectionImages = new Dictionary<string, long>(VfsShared.PathComparer);
        foreach (var (_, entries) in fileSystem.GetFileEntriesByDirectory(VfsShared.GetCollectionImageDirectories(videoService, onlyVfsEnabled: true), s_collectionArtListingOptions, cancellationToken))
        foreach (var entry in entries)
            if (!IsSuppressedOrTempPath(entry.Path))
                collectionImages[entry.Path] = entry.FileStat?.LastWriteTime.Ticks ?? 0;

        return collectionImages;
    }

    #endregion

    #region Collection Image Sync

    /// <summary>Schedules a debounced collection artwork update in response to <c>!CollectionImages</c> filesystem changes.</summary>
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
                foreach (var key in _pendingCollectionImages.Keys)
                    if (_pendingCollectionImages.TryRemove(key, out _))
                        changedFiles.Add(key);
                if (changedFiles.Count == 0)
                    return;

                var matchedSeries = ResolveSeriesForCollectionImages(changedFiles, out bool requiresFullScan);
                var collectionTargetSeries = requiresFullScan ? null : matchedSeries;
                if (!requiresFullScan && matchedSeries.Count == 0)
                    return;

                await SyncHelper.SyncLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (plexClient.IsEnabled)
                    {
                        logger.LogInformation("VFS: Collection image change detected -> refreshing Plex collection artwork...");
                        await collectionService.BuildCollectionsAsync(collectionTargetSeries, applyAssignment: false, clean: false, cancellationToken: token).ConfigureAwait(false);
                    }

                    if (Settings.Advanced.EnableImageSync && matchedSeries.Count > 0)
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
                logger.LogWarning(exception, "VFS: Failed to synchronize updated !CollectionImages artwork");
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

    /// <summary>Attempts to map changed <c>!CollectionImages</c> filenames back to their owning Shoko groups' primary series.</summary>
    /// <param name="imagePaths">Changed artwork file paths.</param>
    /// <param name="requiresFullScan">Outputs <c>true</c> if any file could represent a smart collection or unmatched group name.</param>
    /// <returns>Distinct primary series belonging to matched Shoko groups.</returns>
    private List<IShokoSeries> ResolveSeriesForCollectionImages(IEnumerable<string> imagePaths, out bool requiresFullScan)
    {
        requiresFullScan = false;
        var matchedSeries = new Dictionary<int, IShokoSeries>();
        var groups = metadataService.GetAllShokoGroups()?.ToList() ?? [];

        foreach (var path in imagePaths)
        {
            string baseName = PlexHelper.StripCollectionImageSuffix(Path.GetFileNameWithoutExtension(path));
            string? normalizedKey = PlexHelper.NormalizeCollectionKey(baseName);
            IShokoGroup? matchedGroup = null;
            if (
                int.TryParse(baseName.StartsWith(PlexConstants.CollectionPrefix, StringComparison.OrdinalIgnoreCase) ? baseName[PlexConstants.CollectionPrefix.Length..] : baseName, out int groupId)
                && groupId > 0
            )
                matchedGroup = metadataService.GetShokoGroupByID(groupId);

            matchedGroup ??= normalizedKey != null ? groups.FirstOrDefault(group => PlexHelper.NormalizeCollectionKey(TextHelper.ResolveCollectionTitleFallback(group)) == normalizedKey) : null;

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
