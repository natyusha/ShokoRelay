using Newtonsoft.Json;
using Shoko.QueueProcessor.Acquisition.Attributes;
using Shoko.QueueProcessor.Builder;
using Shoko.QueueProcessor.Concurrency;
using Shoko.QueueProcessor.Workers;
using ShokoRelay.Controllers;
using ShokoRelay.Sync;

namespace ShokoRelay.Jobs;

#region Discovery

/// <summary>Queue job refreshing discovered Plex servers and Shoko Relay libraries.</summary>
[NetworkRequired]
[LimitConcurrency(1)]
[DisallowConcurrencyGroup("ShokoRelay_Plex")]
[JobKeyGroup("ShokoRelay")]
public sealed class PlexDiscoveryJob(PlexAuth plexAuth, ConfigProvider configProvider, IJobCancellationAccessor cancellation, IJobProgressAccessor progress, ILogger<PlexDiscoveryJob> logger)
    : RelayJobBase(cancellation, progress, logger)
{
    /// <inheritdoc/>
    [JsonIgnore]
    public override string TypeName => $"{ShokoRelayConstants.Name}: Plex Discovery";

    /// <inheritdoc/>
    [JsonIgnore]
    public override string Title => $"{ShokoRelayConstants.Name}: Refresh Plex Libraries";

    /// <inheritdoc/>
    public override Task Process() =>
        ExecuteWithTaskTrackingAsync(
            ShokoRelayConstants.TaskPlexAuthRefresh,
            $"{ShokoRelayConstants.TaskPlexAuthRefresh}.report",
            Report.BuildDiscoveryReport,
            async () =>
            {
                var accounts = configProvider.GetAllPlexAccounts();
                var allLibraries = new List<PlexAvailableLibrary>();
                var allServers = new List<PlexServerInfo>();
                var accountServers = new List<PlexDiscoveryAccountServer>();
                var unreachableServers = new List<PlexDiscoveryAccountServer>();
                string clientIdentifier = configProvider.GetPlexClientIdentifier();

                for (int accountIndex = 0; accountIndex < accounts.Count; accountIndex++)
                {
                    var account = accounts[accountIndex];
                    var accountInfo = await plexAuth.GetAccountInfoAsync(account.Token, CancellationToken).ConfigureAwait(false);
                    string? adminName = accountInfo?.Title ?? accountInfo?.Username;
                    string accountLabel = !string.IsNullOrWhiteSpace(adminName) ? adminName : (!string.IsNullOrWhiteSpace(account.AdminUsername) ? account.AdminUsername : account.Id);
                    var failedForAccount = new List<PlexServerInfo>();
                    var discovery = await plexAuth.DiscoverShokoLibrariesAsync(account.Token, clientIdentifier, CancellationToken, failedForAccount).ConfigureAwait(false);
                    PlexAuth.PersistDiscoveryResults(configProvider, discovery, account.Id, adminName);

                    if (discovery.Servers != null)
                    {
                        allServers.AddRange(discovery.Servers);
                        var failedIds = failedForAccount.Select(server => server.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        foreach (var server in discovery.Servers)
                            if (failedIds.Contains(server.Id))
                                unreachableServers.Add(new PlexDiscoveryAccountServer(server.Id, server.Name, server.PreferredUri, accountLabel, account.IsPrimary));
                            else
                                accountServers.Add(new PlexDiscoveryAccountServer(server.Id, server.Name, server.PreferredUri, accountLabel, account.IsPrimary));
                    }

                    allLibraries.AddRange(PlexAuth.CollectDiscoveredLibraries(discovery.ShokoLibraries, account.Id, accountLabel));
                    Progress.Report(100m * (accountIndex + 1) / Math.Max(1, accounts.Count));
                }

                return new PlexDiscoveryResult(allLibraries, configProvider.GetSettings().Advanced.PlexServerUrl, allServers, configProvider.GetAgentOverrides(), accountServers, unreachableServers);
            },
            semaphore: SyncHelper.SyncLock,
            summarize: static result => BuildSummary(result.UnreachableServers?.Count ?? 0, $"servers: {result.Servers?.Count ?? 0}, libraries: {result.Libraries.Count}")
        );
}

#endregion

#region Plex Automations

/// <summary>Queue job creating and updating Plex collections and collection artwork.</summary>
[DatabaseRequired]
[LimitConcurrency(1)]
[DisallowConcurrencyGroup("ShokoRelay_Plex")]
[JobKeyGroup("ShokoRelay")]
public sealed class PlexCollectionsJob(
    CollectionService collectionService,
    IMetadataService metadataService,
    IJobCancellationAccessor cancellation,
    IJobProgressAccessor progress,
    ILogger<PlexCollectionsJob> logger
) : RelayJobBase(cancellation, progress, logger)
{
    /// <summary>Comma-separated primary Shoko series IDs, or empty for all series.</summary>
    [JobKeyIgnore]
    public string Filter { get; set; } = string.Empty;

    /// <summary>Compact dedup key segment representing <see cref="Filter"/>.</summary>
    [JobKeyMember("filter", 0)]
    public string FilterKey { get; set; } = "all";

    /// <summary>Whether to update collection item assignments.</summary>
    [JobKeyMember("assign", 1)]
    public bool Assignment { get; set; } = true;

    /// <summary>Whether to prune stale cached Plex collection artwork.</summary>
    [JobKeyMember("clean", 2)]
    public bool Clean { get; set; } = true;

    /// <summary>Whether to preview changes without modifying Plex.</summary>
    [JobKeyMember("dryRun", 3)]
    public bool DryRun { get; set; }

    /// <inheritdoc/>
    [JsonIgnore]
    public override string TypeName => $"{ShokoRelayConstants.Name}: Build Plex Collections";

    /// <inheritdoc/>
    [JsonIgnore]
    public override string Title =>
        (string.IsNullOrWhiteSpace(Filter) ? $"{ShokoRelayConstants.Name}: Build Plex Collections" : $"{ShokoRelayConstants.Name}: Build Plex Collections ({FilterKey})") + (DryRun ? " [Dry Run]" : "");

    /// <inheritdoc/>
    public override Task Process()
    {
        var filterIds = ParsePrimaryFilterIds(Filter);
        var seriesList = filterIds.Count > 0 ? filterIds.Select(metadataService.GetShokoSeriesByID).ToList() : null;
        return ExecuteWithTaskTrackingAsync(
            ShokoRelayConstants.TaskPlexCollectionsBuild,
            $"{ShokoRelayConstants.TaskPlexCollectionsBuild}.report",
            Report.BuildCollectionsReport,
            () => collectionService.BuildCollectionsAsync(seriesList, Assignment, Clean, CancellationToken, Progress, DryRun),
            semaphore: SyncHelper.SyncLock,
            summarize: static result =>
                BuildSummary(
                    result.Errors,
                    $"processed: {result.Processed}, created: {result.Created}, uploaded: {result.Uploaded}"
                        + (result.ThemesUploaded > 0 ? $", themes: {result.ThemesUploaded}" : "")
                        + (result.DeletedEmptyCollections > 0 ? $", deleted: {result.DeletedEmptyCollections}" : "")
                )
        );
    }
}

/// <summary>Queue job applying configured AniDB or TMDB critic ratings to Plex libraries.</summary>
[DatabaseRequired]
[LimitConcurrency(1)]
[DisallowConcurrencyGroup("ShokoRelay_Plex")]
[JobKeyGroup("ShokoRelay")]
public sealed class PlexRatingsJob(CriticRatingService criticRatingService, IJobCancellationAccessor cancellation, IJobProgressAccessor progress, ILogger<PlexRatingsJob> logger)
    : RelayJobBase(cancellation, progress, logger)
{
    /// <summary>Comma-separated primary Shoko series IDs, or empty for all series.</summary>
    [JobKeyIgnore]
    public string Filter { get; set; } = string.Empty;

    /// <summary>Compact dedup key segment representing <see cref="Filter"/>.</summary>
    [JobKeyMember("filter", 0)]
    public string FilterKey { get; set; } = "all";

    /// <summary>Whether to preview changes without modifying Plex.</summary>
    [JobKeyMember("dryRun", 1)]
    public bool DryRun { get; set; }

    /// <inheritdoc/>
    [JsonIgnore]
    public override string TypeName => $"{ShokoRelayConstants.Name}: Apply Critic Ratings";

    /// <inheritdoc/>
    [JsonIgnore]
    public override string Title =>
        (string.IsNullOrWhiteSpace(Filter) ? $"{ShokoRelayConstants.Name}: Apply Plex Critic Ratings" : $"{ShokoRelayConstants.Name}: Apply Plex Critic Ratings ({FilterKey})") + (DryRun ? " [Dry Run]" : "");

    /// <inheritdoc/>
    public override Task Process()
    {
        var filterIds = ParsePrimaryFilterIds(Filter);
        return ExecuteWithTaskTrackingAsync(
            ShokoRelayConstants.TaskPlexRatingsApply,
            $"{ShokoRelayConstants.TaskPlexRatingsApply}.report",
            Report.BuildRatingsReport,
            () => criticRatingService.ApplyRatingsAsync(filterIds.Count > 0 ? filterIds : null, CancellationToken, Progress, DryRun),
            semaphore: SyncHelper.SyncLock,
            summarize: static result =>
                BuildSummary(
                    result.Errors,
                    $"processed: {result.ProcessedShows + result.ProcessedMovies}, updated: {result.UpdatedShows + result.UpdatedMovies}, skipped: {result.SkippedUnchanged + result.SkippedNoSourceRating}"
                )
        );
    }
}

/// <summary>Queue job synchronizing unique local artwork and Plex thumbnails back to Shoko.</summary>
[DatabaseRequired]
[LimitConcurrency(1)]
[DisallowConcurrencyGroup("ShokoRelay_Plex")]
[JobKeyGroup("ShokoRelay")]
public sealed class PlexImagesSyncJob(ImageSyncService imageSyncService, IJobCancellationAccessor cancellation, IJobProgressAccessor progress, ILogger<PlexImagesSyncJob> logger)
    : RelayJobBase(cancellation, progress, logger)
{
    /// <summary>Comma-separated primary Shoko series IDs, or empty for all series.</summary>
    [JobKeyIgnore]
    public string Filter { get; set; } = string.Empty;

    /// <summary>Compact dedup key segment representing <see cref="Filter"/>.</summary>
    [JobKeyMember("filter", 0)]
    public string FilterKey { get; set; } = "all";

    /// <inheritdoc/>
    [JsonIgnore]
    public override string TypeName => $"{ShokoRelayConstants.Name}: Sync Plex Images";

    /// <inheritdoc/>
    [JsonIgnore]
    public override string Title => string.IsNullOrWhiteSpace(Filter) ? $"{ShokoRelayConstants.Name}: Sync Plex Images" : $"{ShokoRelayConstants.Name}: Sync Plex Images ({FilterKey})";

    /// <inheritdoc/>
    public override Task Process()
    {
        var filterIds = ParsePrimaryFilterIds(Filter);
        return ExecuteWithTaskTrackingAsync(
            ShokoRelayConstants.TaskPlexImagesSync,
            $"{ShokoRelayConstants.TaskPlexImagesSync}.report",
            Report.BuildImageSyncReport,
            () => imageSyncService.SyncImagesAsync(filterIds.Count > 0 ? filterIds : null, CancellationToken, Progress),
            semaphore: SyncHelper.SyncLock,
            summarize: static result => BuildSummary(result.Errors, $"processed: {result.Processed}, uploaded: {result.Uploaded}, skipped: {result.Skipped}, purged: {result.Purged}")
        );
    }
}

/// <summary>Queue job running Collections, Critic Ratings, Image Sync, and safe Trash emptying sequentially.</summary>
[DatabaseRequired]
[LimitConcurrency(1)]
[DisallowConcurrencyGroup("ShokoRelay_Plex")]
[JobKeyGroup("ShokoRelay")]
public sealed class PlexAutomationJob(
    PlexAutomationService plexAutomationService,
    ConfigProvider configProvider,
    IJobCancellationAccessor cancellation,
    IJobProgressAccessor progress,
    ILogger<PlexAutomationJob> logger
) : RelayJobBase(cancellation, progress, logger)
{
    /// <inheritdoc/>
    [JsonIgnore]
    public override string TypeName => $"{ShokoRelayConstants.Name}: Plex Automation";

    /// <inheritdoc/>
    [JsonIgnore]
    public override string Title => $"{ShokoRelayConstants.Name}: Run Plex Automation";

    /// <inheritdoc/>
    public override Task Process()
    {
        string resolvedApiBase = string.IsNullOrWhiteSpace(ApiBase) ? $"{configProvider.ServerBaseUrl}{ShokoRelayConstants.BasePath}" : ApiBase;
        return ExecuteWithTaskTrackingAsync(
            ShokoRelayConstants.TaskPlexAutomationRun,
            $"{ShokoRelayConstants.TaskPlexAutomationRun}.report",
            (builder, report) => Report.BuildPlexAutomationReport(builder, report, resolvedApiBase),
            () => plexAutomationService.RunAutomationAsync(Progress, CancellationToken),
            semaphore: SyncHelper.SyncLock,
            summarize: static result =>
                BuildSummary(
                    result.CollectionsResult.Errors + result.RatingsResult.Errors + (result.ImageSyncResult?.Errors ?? 0),
                    $"collections: {result.CollectionsResult.Created}, ratings: {result.RatingsResult.UpdatedShows + result.RatingsResult.UpdatedMovies}"
                        + (result.ImageSyncResult is { } imageSync ? $", images: {imageSync.Uploaded}" : "")
                )
        );
    }
}

#endregion

#region Watch Sync

/// <summary>Queue job synchronizing watched states, progress, and ratings between Plex and Shoko.</summary>
[DatabaseRequired]
[LimitConcurrency(1)]
[DisallowConcurrencyGroup("ShokoRelay_Plex")]
[JobKeyGroup("ShokoRelay")]
public sealed class WatchSyncJob(SyncToShoko syncToShoko, SyncToPlex syncToPlex, IJobCancellationAccessor cancellation, IJobProgressAccessor progress, ILogger<WatchSyncJob> logger)
    : RelayJobBase(cancellation, progress, logger)
{
    /// <summary>Whether to preview changes without modifying Shoko or Plex.</summary>
    [JobKeyMember("dryRun", 0)]
    public bool DryRun { get; set; } = true;

    /// <summary>Optional lookback window in hours.</summary>
    [JobKeyMember("since", 1)]
    public int? SinceHours { get; set; }

    /// <summary>Optional override for rating synchronization.</summary>
    [JobKeyMember("ratings", 2)]
    public bool? Ratings { get; set; }

    /// <summary>Optional override for playback progress synchronization.</summary>
    [JobKeyMember("progress", 3)]
    public bool? SyncProgress { get; set; }

    /// <summary>Direction: <c>true</c> for Shoko to Plex; <c>false</c> for Plex to Shoko.</summary>
    [JobKeyMember("import", 4)]
    public bool Import { get; set; }

    /// <summary>Optional override for the target user group.</summary>
    [JobKeyMember("users", 5)]
    public SyncUserType? Users { get; set; }

    /// <summary>Optional Plex library title filter.</summary>
    [JobKeyMember("library", 6)]
    public string? LibraryName { get; set; }

    /// <summary>Optional override for ignoring rewatches and resolving the earliest Plex watch date.</summary>
    [JobKeyMember("ignoreRewatches", 7)]
    public bool? IgnoreRewatches { get; set; }

    /// <summary>When <c>true</c>, synchronizes watched states in both directions (<c>Plex 🡺 Shoko</c> followed by <c>Plex 🡸 Shoko</c>).</summary>
    [JobKeyMember("bidirectional", 8)]
    public bool Bidirectional { get; set; }

    /// <inheritdoc/>
    [JsonIgnore]
    public override string TypeName => $"{ShokoRelayConstants.Name}: Watch Sync";

    /// <inheritdoc/>
    [JsonIgnore]
    public override string Title =>
        $"{ShokoRelayConstants.Name}: {(Bidirectional ? "Watch Sync (Plex ⇄ Shoko)" : Import ? "Watch Sync (Plex 🡸 Shoko)" : "Watch Sync (Plex 🡺 Shoko)")}{(DryRun ? " [Dry Run]" : "")}";

    /// <inheritdoc/>
    public override Task Process() =>
        ExecuteWithTaskTrackingAsync(
            ShokoRelayConstants.TaskShokoSyncWatched,
            $"{ShokoRelayConstants.TaskShokoSyncWatched}.report",
            (builder, report) => Report.BuildSyncWatchedReport(builder, report, Ratings, IgnoreRewatches, SyncProgress),
            () =>
                SyncHelper.ExecuteWatchedSyncAsync(
                    syncToShoko,
                    syncToPlex,
                    DryRun,
                    SinceHours,
                    Ratings,
                    SyncProgress,
                    IgnoreRewatches,
                    Import,
                    Bidirectional,
                    Users,
                    LibraryName,
                    CancellationToken,
                    Progress,
                    Logger
                ),
            semaphore: SyncHelper.SyncLock,
            summarize: static result =>
                BuildSummary(
                    result.Errors,
                    $"processed: {result.Processed}, marked: {result.MarkedWatched}, progress: {result.ProgressUpdated}, skipped: {result.Skipped}"
                        + (result.VotesFound > 0 ? $", votes: {result.VotesUpdated}/{result.VotesFound}" : "")
                )
        );
}

#endregion
