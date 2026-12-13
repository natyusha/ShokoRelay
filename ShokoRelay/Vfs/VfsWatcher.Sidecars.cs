using Shoko.Abstractions.FileSystem;
using ShokoRelay.Sync;

namespace ShokoRelay.Vfs;

public partial class VfsWatcher
{
    #region Watcher Setup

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

    /// <summary>Debounce window (ms) suppressing duplicate file-system watcher burst events on the same path.</summary>
    private const long SidecarPathDebounceMs = 1500;

    /// <summary>Paths temporarily suppressed from sidecar events (e.g. plugin-generated <c>Theme.mp3</c> writes).</summary>
    private static readonly ConcurrentDictionary<string, long> s_suppressedSidecarPaths = new(VfsShared.PathComparer);

    /// <summary>Monotonic expiration timestamps for recently observed sidecar paths to deduplicate rapid OS event bursts.</summary>
    private static readonly ConcurrentDictionary<string, long> s_recentSidecarEvents = new(VfsShared.PathComparer);

    /// <summary>Synchronizes starting, stopping, and reconfiguring sidecar watchers and polling loops.</summary>
    private readonly Lock _sidecarGate = new();

    /// <summary>Serializes reads and updates to the polling baseline snapshots across polling and VFS rebuild tasks.</summary>
    private readonly SemaphoreSlim _pollSnapshotLock = new(1, 1);

    /// <summary>Active OS filesystem watchers keyed by root directory path.</summary>
    private readonly List<FileSystemWatcher> _sidecarWatchers = [];

    /// <summary>Active cancellation source controlling the background sidecar polling loop.</summary>
    private CancellationTokenSource? _sidecarPollCts;

    /// <summary>Active cancellation source controlling the debounced <c>!CollectionImages</c> sync task.</summary>
    private CancellationTokenSource? _collectionSyncCts;

    /// <summary>Collection image file paths queued during the active debounce window.</summary>
    private readonly ConcurrentDictionary<string, byte> _pendingCollectionImages = new(VfsShared.PathComparer);

    /// <summary>Reverse directory index mapping physical video directories (and season-subfolder parents) to primary Shoko series IDs.</summary>
    private volatile Dictionary<string, HashSet<int>> _dirToSeriesIds = new(VfsShared.PathComparer);

    /// <summary>Normalized physical managed folder roots excluded from sidecar-to-series fanout.</summary>
    private volatile HashSet<string> _managedRootSet = new(VfsShared.PathComparer);

    /// <summary>Cached sidecar file timestamps keyed by indexed directory then file path for differential polling.</summary>
    private Dictionary<string, Dictionary<string, long>> _sidecarPollSnapshot = new(VfsShared.PathComparer);

    /// <summary>Cached <c>!CollectionImages</c> artwork timestamps keyed by path for differential polling.</summary>
    private Dictionary<string, long> _collectionPollSnapshot = new(VfsShared.PathComparer);

    /// <summary>Indicates whether the reverse directory index needs to be rebuilt on the next sidecar lookup.</summary>
    private volatile bool _dirIndexDirty = true;

    /// <summary>Indicates whether one or more OS filesystem watchers encountered an initialization or buffer error.</summary>
    private volatile bool _watcherDegraded;

    /// <summary>Temporarily suppresses sidecar watcher reactions for a plugin-written file path (such as <c>Theme.mp3</c>).</summary>
    /// <param name="path">The absolute file path being written by the plugin.</param>
    /// <param name="duration">Optional suppression duration (defaults to 15 seconds).</param>
    public static void SuppressSidecarPath(string path, TimeSpan? duration = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        long now = Environment.TickCount64;
        PruneExpiredTimestamps(s_suppressedSidecarPaths, 64, now);
        s_suppressedSidecarPaths[NormalizeSidecarKey(path)] = now + (long)(duration ?? TimeSpan.FromSeconds(15)).TotalMilliseconds;
    }

    /// <summary>Marks the cached directory-to-series index as stale so the next sidecar check refreshes it.</summary>
    private void MarkSidecarIndexDirty() => _dirIndexDirty = true;

    /// <summary>Pre-builds the sidecar reverse directory index when local sidecar watching is enabled.</summary>
    internal void WarmSidecarIndex()
    {
        if (Settings.Advanced.SidecarWatchMode != SidecarWatchMode.Disabled)
            EnsureSidecarDirectoryIndex();
    }

    /// <summary>Reloads sidecar watchers and polling according to the active <see cref="AdvancedConfig.SidecarWatchMode"/> and exclusions.</summary>
    public void ReconfigureSidecars()
    {
        if (Volatile.Read(ref _isRunning) == 0)
            return;

        StopSidecarWatcher();
        StartSidecarWatcher();
    }

    #endregion

    #region Sidecar Lifecycle

    /// <summary>Starts filesystem watchers and/or polling tasks for local sidecar and <c>!CollectionImages</c> files.</summary>
    private void StartSidecarWatcher()
    {
        var mode = Settings.Advanced.SidecarWatchMode;
        if (mode == SidecarWatchMode.Disabled)
            return;

        bool shouldStartPolling;
        lock (_sidecarGate)
        {
            if (Volatile.Read(ref _isRunning) == 0 || _stopCts is not { IsCancellationRequested: false })
                return;

            _watcherDegraded = false;
            _dirIndexDirty = true;

            if (mode is SidecarWatchMode.Automatic or SidecarWatchMode.Watcher)
            {
                var managedRoots = VfsShared.GetManagedFolderPaths(videoService, onlyVfsEnabled: true, requireExists: true, fileSystem: fileSystem);
                var nonNestedRoots = managedRoots
                    .Where(candidate => !managedRoots.Any(other => !string.Equals(candidate, other, VfsShared.PathComparison) && VfsShared.IsPathUnderDirectory(candidate, other)))
                    .ToList();

                foreach (var root in nonNestedRoots)
                    TryAttachWatcher(root, includeSubdirectories: true, isCollectionDir: false);

                if (
                    VfsShared.ResolveCollectionImagesAbsolutePath() is { } absoluteCollectionDir
                    && fileSystem.DirectoryExists(absoluteCollectionDir)
                    && !nonNestedRoots.Any(root => VfsShared.IsPathUnderDirectory(absoluteCollectionDir, root))
                )
                    TryAttachWatcher(absoluteCollectionDir, includeSubdirectories: false, isCollectionDir: true);

                if (_sidecarWatchers.Count > 0)
                    logger.LogInformation("VFS: SidecarWatcher -> Watching {Count} directory root(s) (Mode: {Mode})", _sidecarWatchers.Count, mode);
            }

            shouldStartPolling = mode is SidecarWatchMode.Automatic or SidecarWatchMode.Polling || (mode == SidecarWatchMode.Watcher && _watcherDegraded);
        }

        if (shouldStartPolling)
            EnsurePollingLoopStarted();
    }

    /// <summary>Stops and disposes all active sidecar filesystem watchers, and signals polling and collection debouncers to stop.</summary>
    private void StopSidecarWatcher()
    {
        lock (_sidecarGate)
        {
            foreach (var watcher in _sidecarWatchers)
                try
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                }
                catch { }
            _sidecarWatchers.Clear();

            CancelWithoutDispose(ref _sidecarPollCts);
            CancelWithoutDispose(ref _collectionSyncCts);
        }
    }

    /// <summary>Starts the background sidecar polling loop if it is not already running.</summary>
    private void EnsurePollingLoopStarted()
    {
        CancellationTokenSource pollCts;
        CancellationToken pollToken;
        lock (_sidecarGate)
        {
            if (_sidecarPollCts != null || Volatile.Read(ref _isRunning) == 0 || _stopCts is not { IsCancellationRequested: false } stopCts || Settings.Advanced.SidecarWatchMode == SidecarWatchMode.Disabled)
                return;

            pollCts = CancellationTokenSource.CreateLinkedTokenSource(stopCts.Token);
            _sidecarPollCts = pollCts;
            pollToken = pollCts.Token;
        }

        VfsShared.RunDetached(() => RunSidecarPollingLoopAsync(pollCts, pollToken));
    }

    /// <summary>Cancels and clears a <see cref="CancellationTokenSource"/> reference without disposing it prematurely so active tasks dispose their own token source safely.</summary>
    /// <param name="cts">The reference to cancel and clear.</param>
    private static void CancelWithoutDispose(ref CancellationTokenSource? cts)
    {
        if (cts == null)
            return;

        try
        {
            cts.Cancel();
        }
        catch { }
        cts = null;
    }

    /// <summary>Attempts to attach a <see cref="FileSystemWatcher"/> to <paramref name="rootPath"/> while handling OS watch limits gracefully.</summary>
    /// <param name="rootPath">The physical root directory to watch.</param>
    /// <param name="includeSubdirectories">Whether to monitor nested subdirectories recursively.</param>
    /// <param name="isCollectionDir">Whether the watched root is an external absolute <c>!CollectionImages</c> directory.</param>
    private void TryAttachWatcher(string rootPath, bool includeSubdirectories, bool isCollectionDir)
    {
        if (VfsShared.TrimRoot(rootPath) is not { Length: > 0 } trimmedRoot)
            return;

        try
        {
            var watcher = new FileSystemWatcher(trimmedRoot)
            {
                IncludeSubdirectories = includeSubdirectories,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                InternalBufferSize = 65536,
            };

            void HandlePathEvent(string fullPath, bool canBeDirectory)
            {
                if (isCollectionDir)
                    OnCollectionWatcherEvent(fullPath);
                else
                    OnManagedWatcherEvent(fullPath, canBeDirectory);
            }

            watcher.Created += (_, eventArgs) => HandlePathEvent(eventArgs.FullPath, true);
            watcher.Deleted += (_, eventArgs) => HandlePathEvent(eventArgs.FullPath, true);
            watcher.Changed += (_, eventArgs) => HandlePathEvent(eventArgs.FullPath, false);
            watcher.Renamed += (_, eventArgs) =>
            {
                HandlePathEvent(eventArgs.OldFullPath, true);
                HandlePathEvent(eventArgs.FullPath, true);
            };
            watcher.Error += (_, eventArgs) =>
            {
                _watcherDegraded = true;
                logger.LogWarning(eventArgs.GetException(), "VFS: SidecarWatcher error on '{Root}' -> falling back to periodic sidecar checks", trimmedRoot);
                EnsurePollingLoopStarted();
            };

            watcher.EnableRaisingEvents = true;
            _sidecarWatchers.Add(watcher);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _watcherDegraded = true;
            logger.LogWarning(exception, "VFS: Failed to start FileSystemWatcher for '{Root}' (e.g. inotify limit or offline mount) -> using polling fallback", trimmedRoot);
        }
    }

    #endregion

    #region Event Routing

    /// <summary>Evaluates a filesystem event inside a managed folder and queues affected series or collection updates.</summary>
    /// <param name="fullPath">The changed file or directory path.</param>
    /// <param name="canBeDirectory">Whether the event may represent a directory creation, rename, or deletion.</param>
    private void OnManagedWatcherEvent(string fullPath, bool canBeDirectory)
    {
        if (Volatile.Read(ref _isRunning) == 0 || string.IsNullOrWhiteSpace(fullPath) || IsSuppressedOrTempPath(fullPath))
            return;

        if (VfsShared.GetCollectionImageDirectories(videoService, onlyVfsEnabled: true).Any(directory => VfsShared.IsPathUnderDirectory(fullPath, directory)))
        {
            OnCollectionWatcherEvent(fullPath);
            return;
        }

        var settings = Settings;
        if (settings.Advanced.SidecarWatchMode == SidecarWatchMode.Disabled)
            return;

        bool isDirectory = canBeDirectory && fileSystem.DirectoryExists(fullPath);
        if (
            VfsShared.IsPathIgnored(fullPath, videoService, settings, isDirectory: isDirectory, fileSystem: fileSystem, ignorePlexLocalExtras: false)
            || !IsRelevantSidecarPath(fullPath, isDirectory, canBeDirectory, settings)
            || IsTimestampActive(s_recentSidecarEvents, NormalizeSidecarKey(fullPath), Environment.TickCount64, SidecarPathDebounceMs, 128)
        )
            return;

        var seriesIds = ResolveSeriesIdsForSidecar(fullPath);
        if (seriesIds.Count == 0)
            return;

        logger.LogDebug("VFS: Sidecar change detected -> '{Path}' (Series: {SeriesIds})", fullPath, string.Join(", ", seriesIds));
        EnqueueSeries(seriesIds, invalidateMetadata: true, fromSidecar: true);
    }

    /// <summary>Evaluates an artwork change inside a <c>!CollectionImages</c> directory and triggers a debounced collection refresh.</summary>
    /// <param name="fullPath">The changed file path inside a <c>!CollectionImages</c> folder.</param>
    private void OnCollectionWatcherEvent(string fullPath)
    {
        if (Volatile.Read(ref _isRunning) == 0 || string.IsNullOrWhiteSpace(fullPath) || IsSuppressedOrTempPath(fullPath))
            return;

        string extension = Path.GetExtension(fullPath);
        if (
            string.IsNullOrEmpty(extension)
            || !PlexConstants.LocalMediaAssets.Artwork.ContainsKey(extension)
            || IsTimestampActive(s_recentSidecarEvents, NormalizeSidecarKey(fullPath), Environment.TickCount64, SidecarPathDebounceMs, 128)
        )
            return;

        _pendingCollectionImages[fullPath] = 0;
        ScheduleDebouncedCollectionSync();
    }

    /// <summary>Determines whether a changed path represents a plugin-suppressed write, temporary file, or hidden dot-file.</summary>
    /// <param name="fullPath">The path to check.</param>
    /// <returns><c>true</c> if the path should be ignored.</returns>
    private static bool IsSuppressedOrTempPath(string fullPath)
    {
        string fileName = Path.GetFileName(fullPath);
        return string.IsNullOrWhiteSpace(fileName)
            || fileName.StartsWith('.')
            || fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
            || IsTimestampActive(s_suppressedSidecarPaths, NormalizeSidecarKey(fullPath), Environment.TickCount64);
    }

    /// <summary>Determines whether a changed path matches supported <see cref="PlexConstants.LocalMediaAssets"/> sidecar types, attachment folders, or Plex local extras.</summary>
    /// <param name="fullPath">The changed filesystem path.</param>
    /// <param name="isDirectory">Whether the path currently exists on disk as a directory.</param>
    /// <param name="canBeDirectory">Whether the event source permits directory renames/deletions.</param>
    /// <param name="settings">Active relay configuration.</param>
    /// <returns><c>true</c> if the path can affect VFS sidecar links.</returns>
    private bool IsRelevantSidecarPath(string fullPath, bool isDirectory, bool canBeDirectory, RelayConfig settings)
    {
        if (isDirectory)
            return true;

        string fileName = Path.GetFileName(fullPath);
        string extension = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(extension))
            return canBeDirectory;

        if (canBeDirectory && VfsHelper.IsAttachmentFolder(fileName))
            return true;

        bool isVideo = videoService.IsAllowedVideoExtension(fullPath);
        if (isVideo && settings.Advanced.PlexLocalExtras && VfsHelper.IsLocalExtraFile(Path.GetFileNameWithoutExtension(fileName), out _))
            return true;

        if (!isVideo && PlexConstants.LocalMediaAssets.AllSidecarExtensions.Contains(extension))
            return true;

        if (isVideo && !settings.Advanced.PlexLocalExtras)
            return false;

        EnsureSidecarDirectoryIndex();

        for (
            string? directory = VfsShared.TrimRoot(Path.GetDirectoryName(fullPath));
            !string.IsNullOrEmpty(directory) && !_managedRootSet.Contains(directory);
            directory = VfsShared.TrimRoot(Path.GetDirectoryName(directory))
        )
        {
            string name = Path.GetFileName(directory);
            if (string.IsNullOrEmpty(name))
                break;
            if (isVideo ? VfsHelper.LocalExtraDirRegex().IsMatch(name) : VfsHelper.IsAttachmentFolder(name))
                return true;
        }
        return false;
    }

    /// <summary>Checks whether <paramref name="normalizedKey"/> has an active unexpired timestamp, optionally extending or refreshing a debounce entry.</summary>
    /// <param name="cache">The timestamp cache keyed by normalized path.</param>
    /// <param name="normalizedKey">The normalized path key.</param>
    /// <param name="now">Current monotonic tick timestamp.</param>
    /// <param name="extendMs">Optional debounce duration in milliseconds to record when not active.</param>
    /// <param name="pruneThreshold">Minimum entry count before scanning for expired entries.</param>
    /// <returns><c>true</c> if the key is currently active; otherwise, <c>false</c>.</returns>
    private static bool IsTimestampActive(ConcurrentDictionary<string, long> cache, string normalizedKey, long now, long? extendMs = null, int pruneThreshold = 128)
    {
        if (cache.TryGetValue(normalizedKey, out long expiresAt))
        {
            if (extendMs.HasValue ? now < expiresAt : now <= expiresAt)
                return true;

            if (!extendMs.HasValue)
            {
                cache.TryRemove(new KeyValuePair<string, long>(normalizedKey, expiresAt));
                return false;
            }
        }

        if (!extendMs.HasValue)
            return false;

        PruneExpiredTimestamps(cache, pruneThreshold, now);
        cache[normalizedKey] = now + extendMs.Value;
        return false;
    }

    /// <summary>Normalizes a physical file path into a trimmed cache key for suppression and debounce lookups.</summary>
    /// <param name="path">The filesystem path to normalize.</param>
    /// <returns>The trimmed path key.</returns>
    private static string NormalizeSidecarKey(string path) => VfsShared.TrimRoot(path, fullPath: true) ?? path;

    /// <summary>Prunes expired monotonic timestamp entries from <paramref name="cache"/> when its entry count exceeds <paramref name="threshold"/>.</summary>
    /// <param name="cache">The cache dictionary keyed by normalized path.</param>
    /// <param name="threshold">Minimum entry count before scanning for expired entries.</param>
    /// <param name="now">Current monotonic tick timestamp.</param>
    private static void PruneExpiredTimestamps(ConcurrentDictionary<string, long> cache, int threshold, long now)
    {
        if (cache.Count <= threshold)
            return;

        foreach (var (cachedPath, cachedExpiresAt) in cache)
            if (now >= cachedExpiresAt)
                cache.TryRemove(new KeyValuePair<string, long>(cachedPath, cachedExpiresAt));
    }

    #endregion

    #region Dir. Index & Polling

    /// <summary>Resolves primary Shoko series IDs associated with the directory containing <paramref name="fullPath"/>.</summary>
    /// <param name="fullPath">The changed file or directory path.</param>
    /// <returns>The resolved primary Shoko series IDs.</returns>
    private List<int> ResolveSeriesIdsForSidecar(string fullPath)
    {
        EnsureSidecarDirectoryIndex();

        for (string? current = VfsShared.TrimRoot(Path.GetDirectoryName(fullPath)); !string.IsNullOrEmpty(current); current = VfsShared.TrimRoot(Path.GetDirectoryName(current)))
        {
            if (_managedRootSet.Contains(current))
                break;

            if (_dirToSeriesIds.TryGetValue(current, out var ids))
                return ids.Count > 10 ? FilterMixedDirectorySeriesIds(fullPath, ids) : [.. ids];
        }

        return [];
    }

    /// <summary>Filters a large multi-series directory down to series whose video files share the sidecar's base filename.</summary>
    /// <param name="sidecarPath">The changed sidecar file path.</param>
    /// <param name="candidateIds">Candidate series IDs residing in the shared directory.</param>
    /// <returns>Matching primary series IDs, or empty if no specific video matched.</returns>
    private List<int> FilterMixedDirectorySeriesIds(string sidecarPath, HashSet<int> candidateIds)
    {
        string sidecarName = Path.GetFileNameWithoutExtension(sidecarPath);
        if (string.IsNullOrEmpty(sidecarName))
            return [];

        var matched = new HashSet<int>();
        foreach (var videoFile in videoService.GetAllVideoFiles() ?? [])
        {
            if (string.IsNullOrWhiteSpace(videoFile.Path) || !sidecarName.StartsWith(Path.GetFileNameWithoutExtension(videoFile.Path), VfsShared.PathComparison))
                continue;

            foreach (var series in videoFile.Video?.Series ?? [])
                if (series.GetPrimaryId(metadataService) is int primaryId && candidateIds.Contains(primaryId))
                    matched.Add(primaryId);
        }
        return [.. matched];
    }

    /// <summary>Rebuilds the reverse directory-to-series lookup cache from active Shoko video files when dirty.</summary>
    private void EnsureSidecarDirectoryIndex()
    {
        if (!_dirIndexDirty)
            return;

        lock (_sidecarGate)
        {
            if (!_dirIndexDirty)
                return;

            var dirMap = new Dictionary<string, HashSet<int>>(VfsShared.PathComparer);
            var rootSet = new HashSet<string>(VfsShared.PathComparer);

            foreach (var folder in videoService.GetAllManagedFolders() ?? [])
                if (VfsShared.IsVfsEnabledFolder(folder) && VfsShared.TrimRoot(folder.Path) is { Length: > 0 } managedRoot)
                    rootSet.Add(managedRoot);

            void AddDirectorySeries(string targetDir, List<int> primaryIds)
            {
                if (!dirMap.TryGetValue(targetDir, out var dirSet))
                    dirMap[targetDir] = dirSet = [];
                foreach (int id in primaryIds)
                    dirSet.Add(id);
            }

            foreach (var videoFile in videoService.GetAllVideoFiles() ?? [])
            {
                if (string.IsNullOrWhiteSpace(videoFile.Path) || !VfsShared.IsVfsEnabledFolder(videoFile.ManagedFolder))
                    continue;

                var primaryIds = videoFile.Video?.Series?.Select(series => series.GetPrimaryId(metadataService)).Distinct().ToList();
                if (primaryIds is not { Count: > 0 })
                    continue;

                string? managedRoot = VfsShared.TrimRoot(videoFile.ManagedFolder.Path);
                string? directory = VfsShared.TrimRoot(Path.GetDirectoryName(videoFile.Path));
                if (string.IsNullOrEmpty(directory) || (!string.IsNullOrEmpty(managedRoot) && string.Equals(directory, managedRoot, VfsShared.PathComparison)))
                    continue;

                AddDirectorySeries(directory, primaryIds);

                if (
                    VfsHelper.IsSeasonSubfolder(Path.GetFileName(directory))
                    && VfsShared.TrimRoot(Path.GetDirectoryName(directory)) is { Length: > 0 } parentDir
                    && (string.IsNullOrEmpty(managedRoot) || !string.Equals(parentDir, managedRoot, VfsShared.PathComparison))
                )
                    AddDirectorySeries(parentDir, primaryIds);
            }

            _managedRootSet = rootSet;
            _dirToSeriesIds = dirMap;
            _dirIndexDirty = false;
        }
    }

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
                            foreach (int id in targetIds)
                                affectedSeriesIds.Add(id);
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

            matchedGroup ??=
                normalizedKey != null
                    ? groups.FirstOrDefault(group => PlexHelper.NormalizeCollectionKey(TextHelper.ResolveCollectionTitle(group) ?? group.PreferredTitle?.Value ?? group.DefaultTitle?.Value) == normalizedKey)
                    : null;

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
