using ShokoRelay.Sync;

namespace ShokoRelay.Vfs;

public partial class VfsWatcher
{
    #region Plex Update Logic

    /// <summary>Orchestrates debounced library scans, metadata refreshes, and collection updates for a recently modified series.</summary>
    /// <param name="seriesId">The Shoko Series ID to update.</param>
    /// <param name="deferScan">Whether to suppress the immediate library scan and only run the deferred fixup.</param>
    public void TriggerPlexUpdates(int seriesId, bool deferScan = false)
    {
        int primaryId = OverrideHelper.GetPrimary(seriesId, metadataService);
        var series = metadataService.GetShokoSeriesByID(primaryId);
        if (series == null)
            return;

        // If the series has no valid VFS paths (e.g., all files reside in excluded folders), bypass Plex updates entirely.
        if (!VfsShared.ResolveSeriesVfsPaths(series, metadataService).Any())
        {
            logger.LogDebug("VFS: Skipping Plex updates for series -> {Title} [{LocalId}] ... No valid VFS paths found (series may be fully excluded or empty)", series.GetDisplayTitle(), series.LocalID);
            return;
        }

        if (!deferScan && plexClient.IsEnabled)
            ScheduleLibraryScan(series);

        // Schedules or resets the timer for deferred VFS creation or Plex metadata fixup
        if (plexClient.IsEnabled || Settings.Advanced.DeferVfsCreationUntilFixup)
        {
            string actionName = Settings.Advanced.DeferVfsCreationUntilFixup ? "deferred VFS creation" : "metadata fixup";
            logger.LogDebug("VFS: Scheduling {Action} for series -> {Title} [{LocalId}] in {Delay} minute(s)", actionName, series.GetDisplayTitle(), series.LocalID, Settings.Advanced.PlexFixupDelay);
            ScheduleDebouncedAction(series.LocalID, Settings.Advanced.PlexFixupDelay * 60, _pendingMetadataFixups, token => RunMetadataFixupAsync(series.LocalID, token));
        }
    }

    /// <summary>Generic debouncer wrapper to handle delaying tasks and managing cancellations efficiently.</summary>
    /// <param name="seriesId">The ID of the series being processed.</param>
    /// <param name="delaySeconds">The delay in seconds before executing the action.</param>
    /// <param name="tracker">The dictionary tracking cancellation tokens for pending actions.</param>
    /// <param name="action">The asynchronous action to execute after the delay.</param>
    private void ScheduleDebouncedAction(int seriesId, int delaySeconds, ConcurrentDictionary<int, CancellationTokenSource> tracker, Func<CancellationToken, Task> action)
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_stopCts is not { IsCancellationRequested: false } stopCts)
                return;
            cts = CancellationTokenSource.CreateLinkedTokenSource(stopCts.Token);
        }

        tracker.AddOrUpdate(seriesId, cts, (_, existing) =>
        {
            try
            {
                existing.Cancel();
            }
            catch { }
            return cts;
        });

        VfsShared.RunDetached(async () =>
        {
            try
            {
                if (delaySeconds > 0)
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cts.Token).ConfigureAwait(false);

                if (_pending.ContainsKey(seriesId))
                    return;

                await action(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception exception)
            {
                var title = metadataService.GetShokoSeriesByID(seriesId)?.GetDisplayTitle() ?? "Series";
                logger.LogError(exception, "VFS: Scheduled action failed for series -> {Title} [{SeriesId}]", title, seriesId);
            }
            finally
            {
                tracker.TryRemove(new KeyValuePair<int, CancellationTokenSource>(seriesId, cts));
                try
                {
                    cts.Dispose();
                }
                catch { }
            }
        });
    }

    /// <summary>Schedules or resets the timer for a partial Plex library scan for the given series.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    private void ScheduleLibraryScan(IShokoSeries series)
    {
        if (!Settings.Automation.ScanOnVfsRefresh)
            return;

        ScheduleDebouncedAction(series.LocalID, Settings.Advanced.PlexScanDelay, _pendingLibraryScans, async token =>
        {
            foreach (var path in VfsShared.ResolveSeriesVfsPaths(series, metadataService))
            {
                if (fileSystem.DirectoryExists(path) && !fileSystem.IsDirectoryEmpty(path))
                    await plexClient.RefreshSectionPathAsync(path, token).ConfigureAwait(false);
                else
                    logger.LogDebug("VFS: Library scan for series -> {Title} [{LocalId}] skipped; path '{Path}' not ready or empty", series.GetDisplayTitle(), series.LocalID, path);
            }
        });
    }

    /// <summary>Worker task that performs the actual metadata fixup logic, critic rating application, and optional image synchronization after the debounce delay has settled.</summary>
    /// <param name="seriesId">The Shoko series ID.</param>
    /// <param name="token">Cancellation token.</param>
    /// <returns>A task representing the fixup operation.</returns>
    private async Task RunMetadataFixupAsync(int seriesId, CancellationToken token)
    {
        try
        {
            bool isDeferred = Settings.Advanced.DeferVfsCreationUntilFixup;

            // Invalidate cached metadata so Plex receives the fresh, updated series context upon refresh
            plexMetadata.InvalidateCache(seriesId);

            await VfsShared.VfsLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                // Regenerate the VFS to account for cases where the episode/season numbering was updated in Shoko after the initial file event was processed
                var vfsResult = builder.Build(seriesId, cleanRoot: false, cancellationToken: token);
                if (vfsResult.CreatedLinks > 0)
                {
                    string title = metadataService.GetShokoSeriesByID(seriesId)?.GetDisplayTitle() ?? seriesId.ToString();
                    logger.LogInformation("VFS: {Action} links -> {Title} [{LocalId}] during fixup phase", isDeferred ? "Created" : "Re-generated", title, seriesId);
                }

                // Restore AnimeThemes links for this specific series if a mapping file exists to prevent the pruned folder from losing them
                await atMapping.ApplyMappingIfExistsAsync([seriesId], token).ConfigureAwait(false);
            }
            finally
            {
                VfsShared.VfsLock.Release();
            }

            if (isDeferred)
                await RefreshPolledSnapshotsAsync([seriesId], refreshCollections: false, token).ConfigureAwait(false);

            // Re-resolve the series fresh after the debounce delay and exit if deleted or Plex is unlinked
            if (!plexClient.IsEnabled || metadataService.GetShokoSeriesByID(seriesId) is not { } series)
                return;

            // Wait to allow the filesystem to settle, or for Plex's native auto-scanner to index the newly generated VFS symlinks
            await Task.Delay(TimeSpan.FromSeconds(Settings.Advanced.PlexScanDelay), token).ConfigureAwait(false);

            // If partial scans are enabled, trigger them now: In deferred mode this serves as the primary scan / In standard mode it acts as a fallback for the initial scan
            var vfsPaths = VfsShared.ResolveSeriesVfsPaths(series, metadataService).ToList();
            if (Settings.Automation.ScanOnVfsRefresh)
                foreach (var path in vfsPaths)
                    await plexClient.RefreshSectionPathAsync(path, token).ConfigureAwait(false);

            var targets = plexClient.GetConfiguredTargets();
            bool foundInAnyTarget = false;

            // Pre-filter targets so we only poll libraries that physically contain the VFS paths for this series, eliminating timeouts on irrelevant libraries
            var matchingTargetIds = vfsPaths.SelectMany(plexClient.GetMatchingTargetsForPath).Select(match => (match.Target.ServerId, match.Target.SectionId)).ToHashSet();

            // Wait for Plex to assign rating keys (primarily for users in deferred mode)
            int retryDelaySeconds = Settings.Advanced.PlexScanDelay;
            int maxRetries = isDeferred ? Math.Max(1, 180 / retryDelaySeconds) : 2; // ~3 minutes for deferred, ~2 ticks for standard

            foreach (var target in targets)
            {
                if (!matchingTargetIds.Contains((target.ServerId, target.SectionId)))
                    continue;

                var ratingKeys = new List<int>();
                for (int retry = 0; retry < maxRetries; retry++)
                {
                    ratingKeys = await plexClient.FindRatingKeysForShokoSeriesInSectionAsync(series.LocalID, target, metadataService, token).ConfigureAwait(false);
                    if (ratingKeys.Count > 0)
                        break;

                    if (retry < maxRetries - 1)
                    {
                        if (retry == 0 && isDeferred)
                            logger.LogDebug(
                                "VFS: Waiting for Plex to index series -> {Title} [{LocalId}] in library '{Library}' on {Server}...",
                                series.GetDisplayTitle(),
                                series.LocalID,
                                target.Title,
                                target.ServerName
                            );
                        await Task.Delay(TimeSpan.FromSeconds(retryDelaySeconds), token).ConfigureAwait(false);
                    }
                }

                foreach (var ratingKey in ratingKeys)
                {
                    foundInAnyTarget = true;
                    if (!isDeferred || Settings.Automation.ScanOnVfsRefresh)
                    {
                        // Shoko may have been missing data (e.g. TMDB IDs) when the VFS was instantly generated necessitating a forced metadata refresh
                        logger.LogInformation(
                            "VFS: Triggering debounced metadata fixup and analysis for series -> {Title} [{LocalId}] (RatingKey: {RatingKey}) in library '{Library}' on {Server}",
                            series.GetDisplayTitle(),
                            series.LocalID,
                            ratingKey,
                            target.Title,
                            target.ServerName
                        );
                        await plexClient.RefreshMetadataAsync(ratingKey, target, token).ConfigureAwait(false);
                        await plexClient.AnalyzeItemAsync(ratingKey, target, token).ConfigureAwait(false);
                    }
                    else
                    {
                        logger.LogInformation(
                            "VFS: Series -> {Title} [{LocalId}] (RatingKey: {RatingKey}) successfully indexed by Plex in library '{Library}' on {Server}",
                            series.GetDisplayTitle(),
                            series.LocalID,
                            ratingKey,
                            target.Title,
                            target.ServerName
                        );
                    }
                }
            }

            if (!foundInAnyTarget)
            {
                if (isDeferred)
                    logger.LogWarning("VFS: Automations for series -> {Title} [{LocalId}] skipped; rating key not found in Plex after timeout", series.GetDisplayTitle(), series.LocalID);
                else
                    logger.LogDebug("VFS: Debounced metadata fixup for series -> {Title} [{LocalId}] skipped; rating key not found in Plex yet", series.GetDisplayTitle(), series.LocalID);
            }
            else
            {
                await SyncHelper.SyncLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    // Execute subsequent API actions sequentially to guarantee metadata framework exists
                    logger.LogInformation("VFS: Triggering debounced collection update for series -> {Title} [{LocalId}]", series.GetDisplayTitle(), series.LocalID);
                    await collectionService.BuildCollectionsAsync([series], clean: false, cancellationToken: token).ConfigureAwait(false);

                    logger.LogInformation("VFS: Triggering debounced critic rating application for series -> {Title} [{LocalId}]", series.GetDisplayTitle(), series.LocalID);
                    await criticRatingService.ApplyRatingsAsync([series.LocalID], token).ConfigureAwait(false);
                }
                finally
                {
                    SyncHelper.SyncLock.Release();
                }

                if (Settings.Advanced.EnableImageSync)
                {
                    // Give Plex's background workers a moment to extract the episode thumbnail before attempting to sync it
                    if (isDeferred && !Settings.TmdbThumbnails)
                    {
                        logger.LogDebug("VFS: Pausing briefly to allow Plex thumbnail extraction for series -> {Title} [{LocalId}]", series.GetDisplayTitle(), series.LocalID);
                        await Task.Delay(TimeSpan.FromSeconds(retryDelaySeconds), token).ConfigureAwait(false);
                    }

                    await SyncHelper.SyncLock.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        logger.LogInformation("VFS: Triggering debounced image sync for series -> {Title} [{LocalId}]", series.GetDisplayTitle(), series.LocalID);
                        await imageSyncService.SyncImagesAsync([series.LocalID], token).ConfigureAwait(false);
                    }
                    finally
                    {
                        SyncHelper.SyncLock.Release();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            var title = metadataService.GetShokoSeriesByID(seriesId)?.GetDisplayTitle() ?? seriesId.ToString();
            logger.LogError(exception, "VFS: Metadata fixup failed for series -> {Title} [{LocalId}]", title, seriesId);
        }
    }

    #endregion
}
