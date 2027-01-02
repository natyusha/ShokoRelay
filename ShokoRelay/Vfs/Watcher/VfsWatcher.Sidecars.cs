namespace ShokoRelay.Vfs;

public partial class VfsWatcher
{
    #region Watcher Setup

    /// <summary>Debounce window (ms) suppressing duplicate file-system watcher burst events on the same path.</summary>
    private const long SidecarPathDebounceMs = 1500;

    /// <summary>Paths temporarily suppressed from sidecar events (e.g. plugin-generated <c>Theme.mp3</c> writes).</summary>
    private static readonly ConcurrentDictionary<string, long> s_suppressedSidecarPaths = new(VfsShared.PathComparer);

    /// <summary>Monotonic expiration timestamps for recently observed sidecar paths to deduplicate rapid OS event bursts.</summary>
    private static readonly ConcurrentDictionary<string, long> s_recentSidecarEvents = new(VfsShared.PathComparer);

    /// <summary>Synchronizes starting, stopping, and reconfiguring sidecar watchers and polling loops.</summary>
    private readonly Lock _sidecarGate = new();

    /// <summary>Synchronizes rebuilding the sidecar directory-to-series index without blocking watcher lifecycle changes.</summary>
    private readonly Lock _dirIndexLock = new();

    /// <summary>Active OS filesystem watchers keyed by root directory path.</summary>
    private readonly List<FileSystemWatcher> _sidecarWatchers = [];

    /// <summary>Active cancellation source controlling the background sidecar polling loop.</summary>
    private CancellationTokenSource? _sidecarPollCts;

    /// <summary>Reverse directory index mapping physical video directories (and season-subfolder parents) to primary Shoko series IDs.</summary>
    private volatile Dictionary<string, HashSet<int>> _dirToSeriesIds = new(VfsShared.PathComparer);

    /// <summary>Normalized physical managed folder roots excluded from sidecar-to-series fanout.</summary>
    private volatile HashSet<string> _managedRootSet = new(VfsShared.PathComparer);

    /// <summary>Cached normalized <c>!CollectionMetadata</c> directories for fast event routing.</summary>
    private volatile List<string> _collectionDirs = [];

    /// <summary>Indicates whether the managed-root and collection-directory cache needs to be rebuilt.</summary>
    private volatile bool _rootCacheDirty = true;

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

        bool shouldStartPolling;
        lock (_sidecarGate)
        {
            StopSidecarWatcherLocked();
            shouldStartPolling = StartSidecarWatcherLocked();
        }

        if (shouldStartPolling)
            EnsurePollingLoopStarted();
    }

    #endregion

    #region Sidecar Lifecycle

    /// <summary>Starts filesystem watchers and/or polling tasks for local sidecar and <c>!CollectionMetadata</c> files.</summary>
    private void StartSidecarWatcher()
    {
        if (Settings.Advanced.SidecarWatchMode == SidecarWatchMode.Disabled)
            return;

        bool shouldStartPolling;
        lock (_sidecarGate)
            shouldStartPolling = StartSidecarWatcherLocked();

        if (shouldStartPolling)
            EnsurePollingLoopStarted();
    }

    /// <summary>Attaches sidecar filesystem watchers under <see cref="_sidecarGate"/> and returns whether the polling loop should be started.</summary>
    /// <returns><c>true</c> if sidecar polling should run; otherwise, <c>false</c>.</returns>
    private bool StartSidecarWatcherLocked()
    {
        var mode = Settings.Advanced.SidecarWatchMode;
        if (mode == SidecarWatchMode.Disabled || Volatile.Read(ref _isRunning) == 0 || _stopCts is not { IsCancellationRequested: false })
            return false;

        _watcherDegraded = false;
        _rootCacheDirty = true;
        _dirIndexDirty = true;

        if (mode is SidecarWatchMode.Automatic or SidecarWatchMode.Watcher)
        {
            var managedRoots = VfsShared.GetManagedFolderPaths(videoService, onlyVfsEnabled: true);
            var nonNestedRoots = managedRoots
                .Where(candidate => !managedRoots.Any(other => !string.Equals(candidate, other, VfsShared.PathComparison) && VfsShared.IsPathUnderDirectory(candidate, other)))
                .ToList();

            foreach (var root in nonNestedRoots)
                if (fileSystem.DirectoryExists(root))
                    TryAttachWatcher(root, includeSubdirectories: true, isCollectionDir: false);
                else
                {
                    _watcherDegraded = true;
                    logger.LogWarning("VFS: SidecarWatcher root '{Root}' is currently offline -> using polling fallback", root);
                }

            if (
                VfsShared.ResolveCollectionMetadataAbsolutePath() is { } absoluteCollectionDir
                && fileSystem.DirectoryExists(absoluteCollectionDir)
                && !nonNestedRoots.Any(root => VfsShared.IsPathUnderDirectory(absoluteCollectionDir, root, allowEqual: true))
            )
                TryAttachWatcher(absoluteCollectionDir, includeSubdirectories: false, isCollectionDir: true);

            if (_sidecarWatchers.Count > 0)
                logger.LogInformation("VFS: SidecarWatcher -> Watching {Count} directory root(s) (Mode: {Mode})", _sidecarWatchers.Count, mode);
        }

        return mode is SidecarWatchMode.Automatic or SidecarWatchMode.Polling || (mode == SidecarWatchMode.Watcher && _watcherDegraded);
    }

    /// <summary>Attempts to attach a <see cref="FileSystemWatcher"/> to <paramref name="rootPath"/> while handling OS watch limits gracefully.</summary>
    /// <param name="rootPath">The physical root directory to watch.</param>
    /// <param name="includeSubdirectories">Whether to monitor nested subdirectories recursively.</param>
    /// <param name="isCollectionDir">Whether the watched root is an external absolute <c>!CollectionMetadata</c> directory.</param>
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

            // Routes watcher callbacks to either the collection metadata or managed folder handler without letting thread-pool exceptions terminate the host
            void HandlePathEvent(string fullPath, bool canBeDirectory)
            {
                try
                {
                    if (isCollectionDir)
                        OnCollectionWatcherEvent(fullPath);
                    else
                        OnManagedWatcherEvent(fullPath, canBeDirectory);
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "VFS: Unhandled exception in SidecarWatcher callback for '{Path}'", fullPath);
                }
            }

            watcher.Created += (_, eventArgs) => HandlePathEvent(eventArgs.FullPath, true);
            watcher.Deleted += (_, eventArgs) => HandlePathEvent(eventArgs.FullPath, true);
            watcher.Changed += (_, eventArgs) => HandlePathEvent(eventArgs.FullPath, false);
            watcher.Renamed += (_, eventArgs) =>
            {
                HandlePathEvent(eventArgs.OldFullPath, true);
                HandlePathEvent(eventArgs.FullPath, true);
            };
            bool loggedWatcherError = false;
            watcher.Error += (_, eventArgs) =>
            {
                _watcherDegraded = true;
                if (!loggedWatcherError)
                {
                    loggedWatcherError = true;
                    logger.LogWarning(eventArgs.GetException(), "VFS: SidecarWatcher error on '{Root}' -> falling back to periodic sidecar checks", trimmedRoot);
                }
                else
                    logger.LogDebug(eventArgs.GetException(), "VFS: SidecarWatcher repeated error on '{Root}'", trimmedRoot);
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

    /// <summary>Stops and disposes all active sidecar filesystem watchers, and signals polling and collection debouncers to stop.</summary>
    private void StopSidecarWatcher()
    {
        lock (_sidecarGate)
            StopSidecarWatcherLocked();
    }

    /// <summary>Disposes active sidecar filesystem watchers and cancels polling/collection debouncers while holding <see cref="_sidecarGate"/>.</summary>
    private void StopSidecarWatcherLocked()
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

    #endregion

    #region Event Routing

    /// <summary>Evaluates a filesystem event inside a managed folder and queues affected series or collection updates.</summary>
    /// <param name="fullPath">The changed file or directory path.</param>
    /// <param name="canBeDirectory">Whether the event may represent a directory creation, rename, or deletion.</param>
    private void OnManagedWatcherEvent(string fullPath, bool canBeDirectory)
    {
        if (Volatile.Read(ref _isRunning) == 0 || string.IsNullOrWhiteSpace(fullPath) || IsSuppressedOrTempPath(fullPath))
            return;

        EnsureSidecarRootCache();
        if (_collectionDirs.Any(directoryPrefix => fullPath.StartsWith(directoryPrefix, VfsShared.PathComparison)))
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
            || IsPathRecentlyObserved(fullPath)
        )
            return;

        var seriesIds = ResolveSeriesIdsForSidecar(fullPath);
        if (seriesIds.Count == 0)
            return;

        logger.LogDebug("VFS: Sidecar change detected -> '{Path}' (Series: {SeriesIds})", fullPath, string.Join(", ", seriesIds));
        EnqueueSeries(seriesIds, invalidateMetadata: true, fromSidecar: true);
    }

    /// <summary>Evaluates a metadata change inside a <c>!CollectionMetadata</c> directory and triggers a debounced collection refresh.</summary>
    /// <param name="fullPath">The changed file path inside a <c>!CollectionMetadata</c> folder.</param>
    private void OnCollectionWatcherEvent(string fullPath)
    {
        if (Volatile.Read(ref _isRunning) == 0 || string.IsNullOrWhiteSpace(fullPath) || IsSuppressedOrTempPath(fullPath))
            return;

        if (!PlexHelper.IsCollectionMetadataExtension(Path.GetExtension(fullPath)) || IsPathRecentlyObserved(fullPath))
            return;

        _pendingCollectionMetadata[fullPath] = 0;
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
        string fileName = Path.GetFileName(fullPath);

        // Walks parent directories up to the managed root and returns true when any ancestor satisfies the predicate
        bool HasMatchingAncestor(Func<string, bool> predicate)
        {
            EnsureSidecarRootCache();
            for (
                string? directory = VfsShared.TrimRoot(Path.GetDirectoryName(fullPath));
                !string.IsNullOrEmpty(directory) && !_managedRootSet.Contains(directory);
                directory = VfsShared.TrimRoot(Path.GetDirectoryName(directory))
            )
            {
                string name = Path.GetFileName(directory);
                if (string.IsNullOrEmpty(name))
                    break;
                if (predicate(name))
                    return true;
            }
            return false;
        }

        // Checks whether a directory name (or one of its ancestors) can host sidecars, attachments, or local extras
        bool IsRelevantDirectoryName() =>
            VfsHelper.IsAttachmentFolder(fileName)
            || VfsHelper.IsSeasonSubfolder(fileName)
            || (settings.Advanced.PlexLocalExtras && VfsHelper.LocalExtraDirRegex().IsMatch(fileName))
            || HasMatchingAncestor(VfsHelper.IsAttachmentFolder);

        if (isDirectory)
            return IsRelevantDirectoryName();

        string extension = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(extension))
            return canBeDirectory && IsRelevantDirectoryName();

        if (canBeDirectory && VfsHelper.IsAttachmentFolder(fileName))
            return true;

        bool isVideo = videoService.IsAllowedVideoExtension(fullPath);
        return (isVideo && settings.Advanced.PlexLocalExtras && VfsHelper.IsLocalExtraFile(Path.GetFileNameWithoutExtension(fileName), out _))
            || (!isVideo && PlexConstants.LocalMediaAssets.AllSidecarExtensions.Contains(extension))
            || ((!isVideo || settings.Advanced.PlexLocalExtras) && HasMatchingAncestor(isVideo ? static name => VfsHelper.LocalExtraDirRegex().IsMatch(name) : VfsHelper.IsAttachmentFolder));
    }

    /// <summary>Records <paramref name="fullPath"/> in the sidecar event debounce table and returns <c>true</c> if a duplicate event arrived within <see cref="SidecarPathDebounceMs"/>.</summary>
    /// <param name="fullPath">The changed filesystem path.</param>
    /// <returns><c>true</c> if the path is still inside the debounce window; otherwise, <c>false</c>.</returns>
    private static bool IsPathRecentlyObserved(string fullPath) => IsTimestampActive(s_recentSidecarEvents, NormalizeSidecarKey(fullPath), Environment.TickCount64, SidecarPathDebounceMs, 128);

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

    /// <summary>Normalizes a physical file path into a trimmed cache key for suppression and debounce lookups.</summary>
    /// <param name="path">The filesystem path to normalize.</param>
    /// <returns>The trimmed path key.</returns>
    private static string NormalizeSidecarKey(string path) => VfsShared.TrimRoot(path, fullPath: true) ?? path;

    #endregion

    #region Directory Index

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
            try
            {
                if (string.IsNullOrWhiteSpace(videoFile.Path))
                    continue;

                string videoBase = Path.GetFileNameWithoutExtension(videoFile.Path);
                if (
                    string.IsNullOrEmpty(videoBase)
                    || !sidecarName.StartsWith(videoBase, VfsShared.PathComparison)
                    || (sidecarName.Length > videoBase.Length && char.IsLetterOrDigit(sidecarName[videoBase.Length]))
                )
                    continue;

                foreach (var series in videoFile.Video?.Series ?? [])
                    if (series.GetPrimaryId(metadataService) is int primaryId && candidateIds.Contains(primaryId))
                        matched.Add(primaryId);
            }
            catch (Exception exception)
            {
                logger.LogDebug(exception, "VFS: Skipping transient video record during mixed-directory sidecar match -> {Path}", videoFile.Path);
            }
        return [.. matched];
    }

    /// <summary>Caches managed folder roots and normalized <c>!CollectionMetadata</c> prefixes without scanning video files.</summary>
    private void EnsureSidecarRootCache()
    {
        if (!_rootCacheDirty)
            return;

        lock (_dirIndexLock)
        {
            if (!_rootCacheDirty)
                return;

            var rootSet = new HashSet<string>(VfsShared.PathComparer);
            foreach (var folder in videoService.GetAllManagedFolders() ?? [])
                if (VfsShared.IsVfsEnabledFolder(folder) && VfsShared.TrimRoot(folder.Path) is { Length: > 0 } managedRoot)
                    rootSet.Add(managedRoot);

            _collectionDirs =
            [
                .. VfsShared
                    .GetCollectionMetadataDirectories(videoService, onlyVfsEnabled: true)
                    .Select(static directory => Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar),
            ];
            _managedRootSet = rootSet;
            _rootCacheDirty = false;
        }
    }

    /// <summary>Rebuilds the reverse directory-to-series lookup cache from active Shoko video files when dirty.</summary>
    private void EnsureSidecarDirectoryIndex()
    {
        if (!_dirIndexDirty)
            return;

        EnsureSidecarRootCache();

        lock (_dirIndexLock)
        {
            if (!_dirIndexDirty)
                return;

            var dirMap = new Dictionary<string, HashSet<int>>(VfsShared.PathComparer);
            bool hadTransientError = false;

            // Adds primary series IDs to a physical directory entry in the index
            void AddDirectorySeries(string targetDir, List<int> primaryIds)
            {
                if (!dirMap.TryGetValue(targetDir, out var dirSet))
                    dirMap[targetDir] = dirSet = [];
                foreach (int seriesId in primaryIds)
                    dirSet.Add(seriesId);
            }

            foreach (var videoFile in videoService.GetAllVideoFiles() ?? [])
                try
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

                    if (VfsHelper.TryGetSeasonParentDirectory(directory, managedRoot, out string parentDir))
                        AddDirectorySeries(parentDir, primaryIds);
                }
                catch (Exception exception)
                {
                    hadTransientError = true;
                    logger.LogDebug(exception, "VFS: Skipping transient video record during sidecar index build -> {Path}", videoFile.Path);
                }

            _dirToSeriesIds = dirMap;
            _dirIndexDirty = hadTransientError;
        }
    }

    #endregion
}
