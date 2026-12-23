using System.Diagnostics;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata.Events;
using Shoko.Abstractions.Video.Events;
using Shoko.Abstractions.Video.Services;
using ShokoRelay.AnimeThemes;

namespace ShokoRelay.Vfs;

/// <summary>Watches for Shoko video-file events and local sidecar changes, triggering incremental VFS rebuilds plus debounced Plex refreshes.</summary>
/// <param name="videoService">Shoko video service.</param>
/// <param name="releaseService">Shoko video release service.</param>
/// <param name="builder">VFS builder.</param>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="linkingService">Shoko linking service.</param>
/// <param name="orderingService">Shoko metadata ordering service.</param>
/// <param name="plexClient">Plex client.</param>
/// <param name="collectionService">Plex collection service.</param>
/// <param name="atMapping">AnimeThemes mapping service.</param>
/// <param name="criticRatingService">Plex critic rating service.</param>
/// <param name="imageSyncService">Shoko image sync service.</param>
/// <param name="plexMetadata">Plex metadata mapper.</param>
/// <param name="fileSystem">Shoko file system service.</param>
/// <param name="logger">Logger instance.</param>
public partial class VfsWatcher(
    IVideoService videoService,
    IVideoReleaseService releaseService,
    VfsBuilder builder,
    IMetadataService metadataService,
    IMetadataLinkingService linkingService,
    IMetadataOrderingService orderingService,
    PlexClient plexClient,
    CollectionService collectionService,
    AnimeThemesMapping atMapping,
    CriticRatingService criticRatingService,
    ImageSyncService imageSyncService,
    PlexMetadata plexMetadata,
    IFileSystem fileSystem,
    ILogger<VfsWatcher> logger
)
{
    #region Setup

    /// <summary>Per-series quiet window (ms) waiting for additional episode events before rebuilding the VFS.</summary>
    private const long SeriesDebounceMs = 5000;

    /// <summary>Maximum time (ms) a continuously active series burst is deferred before building accumulated files.</summary>
    private const long MaxSeriesCoalesceMs = 60000;

    /// <summary>Tracks series IDs pending VFS rebuild alongside their first-queued and next-ready monotonic timestamps.</summary>
    private readonly ConcurrentDictionary<int, (long FirstQueuedMs, long ReadyAtMs)> _pending = new();

    /// <summary>Tracks queued series IDs and whether every event in the current debounce batch originated from a local sidecar change.</summary>
    private readonly ConcurrentDictionary<int, bool> _pendingSidecarOnly = new();

    /// <summary>Tracks cancellation tokens for pending debounced metadata fixups.</summary>
    private readonly ConcurrentDictionary<int, CancellationTokenSource> _pendingMetadataFixups = new();

    /// <summary>Tracks cancellation tokens for pending debounced library scans.</summary>
    private readonly ConcurrentDictionary<int, CancellationTokenSource> _pendingLibraryScans = new();

    /// <summary>Indicates if the watcher is currently subscribed and running (1 = active, 0 = stopped).</summary>
    private int _isRunning;

    /// <summary>Indicates if the background processing loop is currently active.</summary>
    private bool _processing;

    /// <summary>Lock object for synchronizing the processing loop state.</summary>
    private readonly Lock _gate = new();

    /// <summary>Cancellation source signaled when the watcher stops.</summary>
    private CancellationTokenSource? _stopCts;

    #endregion

    #region Lifecycle Management

    /// <summary>Subscribe to Shoko video-file events and begin watching for changes.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _isRunning, 1) != 0)
            return;

        lock (_gate)
        {
            _stopCts?.Dispose();
            _stopCts = new CancellationTokenSource();
        }

        videoService.VideoFileRelocated += OnVideoFileRelocated;
        videoService.VideoFileDeleted += OnVideoFileDeleted;
        videoService.VideoUpdated += OnVideoUpdated;
        releaseService.ReleaseSaved += OnVideoReleaseSaved;
        releaseService.ReleaseDeleted += OnVideoReleaseDeleted;
        metadataService.SeriesRemoved += OnSeriesRemoved;
        linkingService.LinksChanged += OnLinksChanged;
        orderingService.EpisodeHiddenChanged += OnEpisodeHiddenChanged;
        orderingService.PreferredOrderingChanged += OnPreferredOrderingChanged;

        VfsShared.RunDetached(() =>
        {
            StartSidecarWatcher();
            return Task.CompletedTask;
        });

        logger.LogInformation("VFS: VfsWatcher -> Started (listening for relocation, matching, hidden, sidecar, and deletion events)");
    }

    /// <summary>Unsubscribe from Shoko video-file events and stop watching.</summary>
    public void Stop()
    {
        if (Interlocked.Exchange(ref _isRunning, 0) == 0)
            return;

        try
        {
            videoService.VideoFileRelocated -= OnVideoFileRelocated;
            videoService.VideoFileDeleted -= OnVideoFileDeleted;
            videoService.VideoUpdated -= OnVideoUpdated;
            releaseService.ReleaseSaved -= OnVideoReleaseSaved;
            releaseService.ReleaseDeleted -= OnVideoReleaseDeleted;
            metadataService.SeriesRemoved -= OnSeriesRemoved;
            linkingService.LinksChanged -= OnLinksChanged;
            orderingService.EpisodeHiddenChanged -= OnEpisodeHiddenChanged;
            orderingService.PreferredOrderingChanged -= OnPreferredOrderingChanged;

            StopSidecarWatcher();

            lock (_gate)
            {
                _stopCts?.Cancel();
                _stopCts?.Dispose();
                _stopCts = null;
            }

            foreach (var cts in _pendingMetadataFixups.Values)
                try
                {
                    cts.Cancel();
                }
                catch { }
            foreach (var cts in _pendingLibraryScans.Values)
                try
                {
                    cts.Cancel();
                }
                catch { }

            _pendingMetadataFixups.Clear();
            _pendingLibraryScans.Clear();
        }
        catch { }

        logger.LogInformation("VFS: VfsWatcher -> Stopped");
    }

    #endregion

    #region Event Handlers

    /// <summary>Executes a Shoko event callback safely so transient race exceptions never escape to the host dispatcher.</summary>
    /// <param name="eventName">Event name for diagnostic logging.</param>
    /// <param name="action">Callback body to execute.</param>
    private void RunEventHandler(string eventName, Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "VFS: Unhandled exception in {EventName} handler", eventName);
        }
    }

    /// <summary>Handles Shoko video file relocation and rename events, queueing affected series for VFS updates.</summary>
    /// <param name="sender">Event sender.</param>
    /// <param name="event">Event parameters containing file information.</param>
    private void OnVideoFileRelocated(object? sender, VideoFileRelocatedEventArgs @event) => RunEventHandler(nameof(OnVideoFileRelocated), () =>
        {
            MarkSidecarIndexDirty();
            logger.LogDebug("VFS: File relocated/renamed -> {FileName}", Path.GetFileName(@event.RelativePath));
            HandleFileEvent(@event);
        });

    /// <summary>Handles Shoko video file deletion events, queueing affected series for VFS updates.</summary>
    /// <param name="sender">Event sender.</param>
    /// <param name="event">Event parameters containing file information.</param>
    private void OnVideoFileDeleted(object? sender, VideoFileEventArgs @event) => RunEventHandler(nameof(OnVideoFileDeleted), () =>
        {
            MarkSidecarIndexDirty();
            logger.LogDebug("VFS: File deleted -> {FileName}", Path.GetFileName(@event.RelativePath));
            HandleFileEvent(@event);
        });

    /// <summary>Handles Shoko video variation or ignored status updates, queueing affected series for VFS updates.</summary>
    /// <param name="sender">Event sender.</param>
    /// <param name="event">Event parameters containing video information.</param>
    private void OnVideoUpdated(object? sender, VideoUpdatedEventArgs @event) => RunEventHandler(nameof(OnVideoUpdated), () =>
        {
            if (@event.Video?.Series == null || @event.Video.Series.Count == 0)
                return;
            logger.LogDebug("VFS: Video updated for '{FileName}'", Path.GetFileName(@event.Video.EarliestKnownName ?? "Unknown File"));
            EnqueueSeries(@event.Video.Series.Select(series => series.GetPrimaryId(metadataService)));
        });

    /// <summary>Handles Shoko release matching events, queueing affected series for VFS updates when a video is assigned.</summary>
    /// <param name="sender">Event sender.</param>
    /// <param name="event">Event parameters containing release associations.</param>
    private void OnVideoReleaseSaved(object? sender, VideoReleaseSavedEventArgs @event) => RunEventHandler(nameof(OnVideoReleaseSaved), () =>
        {
            MarkSidecarIndexDirty();
            if (@event.Video?.Series == null || @event.Video.Series.Count == 0)
                return;
            logger.LogDebug("VFS: Release saved for video '{FileName}'", Path.GetFileName(@event.Video.EarliestKnownName ?? "Unknown File"));

            foreach (var series in @event.Video.Series)
            {
                int primaryId = series.GetPrimaryId(metadataService);
                logger.LogDebug("VFS: Adding series -> {Title} [{LocalId}] (Primary: {PrimaryId}) to pending queue due to release save", series.GetDisplayTitle(), series.LocalID, primaryId);
            }

            EnqueueSeries(@event.Video.Series.Select(series => series.GetPrimaryId(metadataService)));
        });

    /// <summary>Handles Shoko release unlinking events, queueing affected series for VFS updates when a release is removed.</summary>
    /// <param name="sender">Event sender.</param>
    /// <param name="event">Event parameters containing release associations.</param>
    private void OnVideoReleaseDeleted(object? sender, VideoReleaseDeletedEventArgs @event) => RunEventHandler(nameof(OnVideoReleaseDeleted), () =>
        {
            MarkSidecarIndexDirty();
            var seriesIds = new HashSet<int>();
            if (@event.Video?.Series is { Count: > 0 } videoSeries)
                foreach (var series in videoSeries)
                    seriesIds.Add(series.GetPrimaryId(metadataService));

            if (seriesIds.Count == 0 && @event.ReleaseInfo?.CrossReferences is { Count: > 0 } xrefs)
                foreach (var xref in xrefs)
                {
                    if (xref.AnidbAnimeID is { } animeId && animeId > 0 && metadataService.GetShokoSeriesByAnidbID(animeId) is { } series)
                        seriesIds.Add(series.GetPrimaryId(metadataService));
                    else if (xref.AnidbEpisodeID > 0 && metadataService.GetShokoEpisodeByAnidbID(xref.AnidbEpisodeID) is { } episode)
                        seriesIds.Add(OverrideHelper.GetPrimary(episode.ShokoSeriesID, metadataService));
                }

            if (seriesIds.Count == 0)
                return;

            logger.LogDebug("VFS: Release deleted for video '{FileName}'", Path.GetFileName(@event.Video?.EarliestKnownName ?? "Unknown File"));
            EnqueueSeries(seriesIds);
        });

    /// <summary>Handles Shoko series deletion events, queueing the series and any cached override peers for locked VFS pruning and cache invalidation.</summary>
    /// <param name="sender">Event sender.</param>
    /// <param name="event">Event parameters containing removed series information.</param>
    private void OnSeriesRemoved(object? sender, SeriesInfoUpdatedEventArgs @event) => RunEventHandler(nameof(OnSeriesRemoved), () =>
        {
            MarkSidecarIndexDirty();
            if (@event.SeriesInfo is not IShokoSeries series)
                return;

            int primaryId = series.GetPrimaryId(metadataService);
            var affectedIds = new HashSet<int>(OverrideHelper.GetCachedGroupIds(series.AnidbAnimeID, metadataService)) { primaryId, series.LocalID };
            logger.LogInformation("VFS: Series removed -> {Title} [{LocalId}] ... Queueing VFS prune", series.GetDisplayTitle(), series.LocalID);
            EnqueueSeries(affectedIds, invalidateMetadata: true, immediate: true);
        });

    /// <summary>Handles Shoko metadata link changes, queueing affected series for VFS updates and cache invalidation when TMDB links change.</summary>
    /// <param name="sender">Event sender.</param>
    /// <param name="event">Event parameters containing changed metadata links.</param>
    private void OnLinksChanged(object? sender, MetadataLinksChangedEventArgs @event) => RunEventHandler(nameof(OnLinksChanged), () =>
        {
            MarkSidecarIndexDirty();
            var affectedIds = new HashSet<int>();
            var affectedSeries = new List<IShokoSeries>();

            // Queues both the primary series ID and every member of its current override group
            void AddSeriesAndGroup(IShokoSeries series)
            {
                affectedIds.Add(series.GetPrimaryId(metadataService));
                foreach (int memberId in OverrideHelper.GetGroup(series.LocalID, metadataService))
                    affectedIds.Add(memberId);
            }

            foreach (var change in @event.Changes)
            {
                if (change.Source != MetadataSource.TMDB)
                    continue;

                foreach (int cachedId in OverrideHelper.GetCachedGroupIds(change.AnidbAnimeID, metadataService))
                    affectedIds.Add(cachedId);

                if (metadataService.GetShokoSeriesByAnidbID(change.AnidbAnimeID) is not { } series)
                    continue;

                AddSeriesAndGroup(series);
                affectedSeries.Add(series);
            }

            if (affectedSeries.Count == 0 && affectedIds.Count == 0)
                return;

            OverrideHelper.Reload();
            foreach (var series in affectedSeries)
                AddSeriesAndGroup(series);

            EnqueueSeries(affectedIds, invalidateMetadata: true);
        });

    /// <summary>Handles Shoko episode hidden state changes, queueing affected series for VFS updates and cache invalidation.</summary>
    /// <param name="sender">Event sender.</param>
    /// <param name="event">Event parameters containing the episode identifier and new hidden state.</param>
    private void OnEpisodeHiddenChanged(object? sender, EpisodeHiddenChangedEventArgs @event) => RunEventHandler(nameof(OnEpisodeHiddenChanged), () =>
        {
            if (metadataService.GetEpisode(@event.EpisodeID) is not { } episode)
                return;

            IReadOnlyList<int> primaryIds = episode is IShokoEpisode shokoEpisode
                ? [OverrideHelper.GetPrimary(shokoEpisode.ShokoSeriesID, metadataService)]
                : [.. episode.ShokoEpisodes.Select(linkedEpisode => OverrideHelper.GetPrimary(linkedEpisode.ShokoSeriesID, metadataService)).Distinct()];

            if (primaryIds.Count == 0)
                return;

            logger.LogDebug("VFS: Episode hidden state changed ({EpisodeId}, IsHidden={IsHidden}) -> Queueing VFS update", @event.EpisodeID, @event.IsHidden);
            EnqueueSeries(primaryIds, invalidateMetadata: true);
        });

    /// <summary>Handles Shoko preferred ordering changes, clearing cached series metadata contexts and queueing affected series for VFS updates.</summary>
    /// <param name="sender">Event sender.</param>
    /// <param name="event">Event parameters containing the series and ordering identifiers.</param>
    private void OnPreferredOrderingChanged(object? sender, PreferredOrderingChangedEventArgs @event) => RunEventHandler(nameof(OnPreferredOrderingChanged), () =>
        {
            if (@event.SeriesID.Source == MetadataSource.Shoko && metadataService.GetEntry<IShokoSeries>(@event.SeriesID) is { } directShokoSeries)
            {
                int primaryId = directShokoSeries.GetPrimaryId(metadataService);
                logger.LogDebug("VFS: Shoko preferred ordering changed ({SeriesId} -> {OrderingId}) -> Queueing VFS update", @event.SeriesID, @event.OrderingID?.ID ?? "default");
                EnqueueSeries([primaryId], invalidateMetadata: true);
                return;
            }

            if (!EnforceTmdbNumbering || @event.SeriesID.Source != MetadataSource.TMDB || metadataService.GetSeries(@event.SeriesID) is not { } tmdbSeries)
                return;

            var affectedIds = tmdbSeries
                .ShokoSeries.Concat(tmdbSeries.MetadataEpisodeCrossReferences.Select(xref => xref.ShokoSeries).OfType<IShokoSeries>())
                .Select(series => series.GetPrimaryId(metadataService))
                .Distinct()
                .ToList();

            if (affectedIds.Count == 0)
                return;

            logger.LogDebug("VFS: TMDB preferred ordering changed ({SeriesId} -> {OrderingId}) -> Queueing VFS update", @event.SeriesID, @event.OrderingID?.ID ?? "default");
            EnqueueSeries(affectedIds, invalidateMetadata: true);
        });

    /// <summary>Aggregates multiple video file events into the pending processing queue.</summary>
    /// <param name="args">The video file event arguments.</param>
    private void HandleFileEvent(VideoFileEventArgs? args)
    {
        var seriesList = args?.Series is { Count: > 0 } ? args.Series : args?.Video?.Series;
        if (seriesList == null || !seriesList.Any())
            return;

        EnqueueSeries(seriesList.Select(series => series.GetPrimaryId(metadataService)));
    }

    #endregion

    #region Processing Logic

    /// <summary>Locks and starts the background task loop to process pending series queue updates.</summary>
    private void KickProcessLoop()
    {
        lock (_gate)
        {
            if (_processing || _stopCts is not { IsCancellationRequested: false } stopCts)
                return;
            _processing = true;
            var stopToken = stopCts.Token;
            VfsShared.RunDetached(() => ProcessQueueAsync(stopToken));
        }
    }

    /// <summary>Asynchronously processes queued series, re-generating VFS structures and scheduling Plex notifications.</summary>
    /// <param name="stopToken">Cancellation token signaled when the watcher stops.</param>
    /// <returns>A task representing the queue processing operation.</returns>
    private async Task ProcessQueueAsync(CancellationToken stopToken)
    {
        while (!stopToken.IsCancellationRequested)
        {
            var seriesIds = new List<int>();
            var sidecarOnlyIds = new HashSet<int>();
            long now = Environment.TickCount64;
            long earliestReadyAt = long.MaxValue;

            // Drain only series whose per-series debounce window (or max coalesce ceiling) has elapsed, leaving other actively importing series to settle independently
            foreach (var (seriesId, entry) in _pending)
            {
                if (now >= entry.ReadyAtMs)
                {
                    if (_pending.TryRemove(new KeyValuePair<int, (long FirstQueuedMs, long ReadyAtMs)>(seriesId, entry)))
                    {
                        seriesIds.Add(seriesId);
                        if (_pendingSidecarOnly.TryRemove(seriesId, out bool isSidecarOnly) && isSidecarOnly)
                            sidecarOnlyIds.Add(seriesId);
                    }
                }
                else if (entry.ReadyAtMs < earliestReadyAt)
                    earliestReadyAt = entry.ReadyAtMs;
            }

            if (seriesIds.Count == 0)
            {
                if (_pending.IsEmpty)
                {
                    lock (_gate)
                        if (_pending.IsEmpty || stopToken.IsCancellationRequested)
                        {
                            _processing = false;
                            return;
                        }
                    continue;
                }

                int delayMs = (int)Math.Clamp(earliestReadyAt - now, 100, 1000);
                try
                {
                    await Task.Delay(delayMs, stopToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
                {
                    break;
                }
                continue;
            }

            // Rebuilds VFS and AnimeThemes links under VfsLock, refreshes poll baselines, and triggers Plex updates
            async Task RebuildAndNotifyAsync(List<int> targetIds, bool logSummary)
            {
                await VfsShared.VfsLock.WaitAsync(stopToken).ConfigureAwait(false);
                try
                {
                    var stopwatch = logSummary ? Stopwatch.StartNew() : null;
                    var result = builder.Build(targetIds, cleanRoot: false, cancellationToken: stopToken);

                    // Restore AnimeThemes links for the affected series if a mapping file exists
                    await atMapping.ApplyMappingIfExistsAsync(targetIds, stopToken).ConfigureAwait(false);

                    if (stopwatch != null)
                    {
                        stopwatch.Stop();
                        logger.LogInformation(
                            "VFS: Batch refreshed for {Count} series in {Elapsed}ms -> created={Created} planned={Planned} skipped={Skipped} seriesProcessed={Processed} errors={Errors}",
                            targetIds.Count,
                            stopwatch.ElapsedMilliseconds,
                            result.CreatedLinks,
                            result.PlannedLinks,
                            result.Skipped,
                            result.SeriesProcessed,
                            result.Errors?.Count ?? 0
                        );
                    }
                }
                finally
                {
                    VfsShared.VfsLock.Release();
                }

                await RefreshPolledSnapshotsAsync(targetIds, refreshCollections: false, stopToken).ConfigureAwait(false);

                foreach (int seriesId in targetIds)
                {
                    plexMetadata.InvalidateCache(seriesId);
                    TriggerPlexUpdates(seriesId);
                }
            }

            try
            {
                if (Settings.Advanced.DeferVfsCreationUntilFixup)
                {
                    var immediateIds = new List<int>();
                    var deferredIds = new List<int>();

                    foreach (int id in seriesIds)
                    {
                        var series = metadataService.GetShokoSeriesByID(id);
                        var vfsPaths = series != null ? VfsShared.ResolveSeriesVfsPaths(series, metadataService).ToList() : [];
                        bool hasExistingVfs = vfsPaths.Any(fileSystem.DirectoryExists);

                        // Pruned series and sidecar updates on already-built VFS folders execute immediately; brand-new imports stay deferred
                        if (vfsPaths.Count == 0 || (sidecarOnlyIds.Contains(id) && hasExistingVfs))
                            immediateIds.Add(id);
                        else
                            deferredIds.Add(id);
                    }

                    if (immediateIds.Count > 0)
                        await RebuildAndNotifyAsync(immediateIds, logSummary: false).ConfigureAwait(false);

                    if (deferredIds.Count > 0)
                    {
                        logger.LogInformation("VFS: Deferring VFS creation for {Count} series until fixup ({Delay}m delay)", deferredIds.Count, Settings.Advanced.PlexFixupDelay);
                        foreach (var seriesId in deferredIds)
                        {
                            plexMetadata.InvalidateCache(seriesId);
                            TriggerPlexUpdates(seriesId, deferScan: true);
                        }
                    }
                }
                else
                    await RebuildAndNotifyAsync(seriesIds, logSummary: true).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "VFS: Batch refresh failed");
            }

            try
            {
                await Task.Delay(400, stopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                break;
            }
        }

        lock (_gate)
            _processing = false;
    }

    #endregion

    #region Internal Helpers

    /// <summary>Queues primary series IDs for incremental VFS processing, optionally invalidating cached Plex metadata contexts.</summary>
    /// <param name="primaryIds">The primary Shoko series IDs to enqueue.</param>
    /// <param name="invalidateMetadata">When <c>true</c>, clears cached <see cref="PlexMetadata"/> contexts for each queued series.</param>
    /// <param name="immediate">When <c>true</c>, bypasses the per-series debounce window so the update runs on the next pass.</param>
    /// <param name="fromSidecar">When <c>true</c>, indicates the trigger originated from a local sidecar change.</param>
    private void EnqueueSeries(IEnumerable<int> primaryIds, bool invalidateMetadata = false, bool immediate = false, bool fromSidecar = false)
    {
        bool anyQueued = false;
        long now = Environment.TickCount64;
        long readyAt = immediate ? now : now + SeriesDebounceMs;

        foreach (int primaryId in primaryIds)
        {
            if (invalidateMetadata)
                plexMetadata.InvalidateCache(primaryId);

            if (fromSidecar)
                _pendingSidecarOnly.TryAdd(primaryId, true);
            else
                _pendingSidecarOnly[primaryId] = false;

            _pending.AddOrUpdate(primaryId, _ => (now, readyAt), (_, existing) => (existing.FirstQueuedMs, immediate ? now : Math.Min(readyAt, existing.FirstQueuedMs + MaxSeriesCoalesceMs)));
            anyQueued = true;
        }
        if (anyQueued)
            KickProcessLoop();
    }

    #endregion
}
