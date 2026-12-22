using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.User.Update;
using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;

namespace ShokoRelay.Sync;

/// <summary>Synchronizes watched-state from Plex into Shoko.</summary>
/// <param name="plexClient">Plex client.</param>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="videoService">Shoko video service.</param>
/// <param name="userDataService">Shoko user data service.</param>
/// <param name="userService">Shoko user service.</param>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="plexAuth">Plex authentication service.</param>
/// <param name="logger">Logger instance.</param>
public class SyncToShoko(
    PlexClient plexClient,
    IMetadataService metadataService,
    IVideoService videoService,
    IUserDataService userDataService,
    IUserService userService,
    ConfigProvider configProvider,
    PlexAuth plexAuth,
    ILogger<SyncToShoko> logger
)
{
    #region Synchronization Logic

    /// <summary>Sync watched-state from Plex into Shoko database.</summary>
    /// <param name="dryRun">If true, skip database writes.</param>
    /// <param name="sinceHours">Optional window to limit processed items.</param>
    /// <param name="includeVotes">Include user ratings.</param>
    /// <param name="includeProgress">Include playback progress.</param>
    /// <param name="userTypeOverride">Optional override for the sync users configuration.</param>
    /// <param name="libraryName">Optional filter to restrict sync to a specific Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    /// <param name="ignoreRewatches">Optional override to resolve the earliest Plex watch date from session history for unwatched episodes.</param>
    /// <returns>Execution result.</returns>
    public async Task<PlexWatchedSyncResult> SyncWatchedAsync(
        bool dryRun,
        int? sinceHours,
        bool? includeVotes = null,
        bool? includeProgress = null,
        SyncUserType? userTypeOverride = null,
        string? libraryName = null,
        CancellationToken cancellationToken = default,
        IProgress<decimal>? progress = null,
        bool? ignoreRewatches = null
    )
    {
        progress?.Report(0);
        var auto = Settings.Automation;
        var userType = userTypeOverride ?? auto.ShokoSyncWatchedUserType;
        var (syncContext, earlyResult) = await SyncHelper.InitializeSyncRunAsync("Plex 🡺 Shoko", dryRun, userType, plexClient, userService, configProvider, plexAuth, cancellationToken).ConfigureAwait(false);
        if (syncContext == null)
            return earlyResult;

        var (result, defaultUser, hasMultipleAccounts, logPrefix) = syncContext;
        bool actualVotes = includeVotes ?? auto.ShokoSyncWatchedIncludeRatings;
        bool actualProgress = includeProgress ?? auto.ShokoSyncWatchedIncludeProgress;
        bool actualIgnoreRewatches = ignoreRewatches ?? auto.ShokoSyncWatchedIgnoreRewatches;

        var appliedWatchedIds = new HashSet<(int ShokoUserId, int EpisodeId)>();
        var appliedProgressIds = new HashSet<(int ShokoUserId, int EpisodeId)>();
        var appliedRatedIds = new HashSet<(int ShokoUserId, int EpisodeId)>();
        var tokenCache = new SyncUserHelper.PlexUserTokenCache();
        var shokoUserLookup = new Dictionary<string, IUser?>(StringComparer.OrdinalIgnoreCase);
        var resolvedUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unresolvedUsers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var targets = plexClient.GetConfiguredTargets().ToList();
        bool isLegacyFallback = false;

        // Apply Library Name Filter
        if (!string.IsNullOrWhiteSpace(libraryName))
        {
            var matchedTarget = targets.FirstOrDefault(target => string.Equals(target.Title, libraryName, StringComparison.OrdinalIgnoreCase));
            if (matchedTarget != null)
                targets = [matchedTarget];
            else
            {
                var fallbackTarget = await plexClient.GetFallbackLibraryTargetAsync(libraryName, cancellationToken).ConfigureAwait(false);
                if (fallbackTarget != null)
                {
                    targets = [fallbackTarget];
                    isLegacyFallback = true;
                    logger.LogInformation("WatchedSyncService: Target library '{LibraryName}' not found in Shoko Relay targets. Initiating legacy filename matching fallback.", libraryName);
                }
                else
                {
                    logger.LogWarning("WatchedSyncService: Target library '{LibraryName}' could not be found on the Plex server.", libraryName);
                    return result;
                }
            }
        }

        // Session-level cache to prevent redundant database lookups and GUID parsing when the same episode exists in multiple libraries or is watched by multiple users.
        var episodeCache = new Dictionary<string, IShokoEpisode?>(StringComparer.OrdinalIgnoreCase);
        var userDataCache = new Dictionary<(int ShokoUserId, int EpisodeId), IEpisodeUserData?>();
        var preferredOrderingIdCache = new Dictionary<int, string?>();
        var legacyVideoBySuffix = new Lazy<Dictionary<string, IVideoFile>>(() =>
        {
            var map = new Dictionary<string, IVideoFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in videoService.GetAllVideoFiles() ?? [])
            {
                if (string.IsNullOrWhiteSpace(file.Path))
                    continue;

                string normalized = VfsShared.NormalizeSeparators(file.Path);
                string fileName = Path.GetFileName(normalized);
                string? parent = Path.GetFileName(Path.GetDirectoryName(normalized));
                string key = !string.IsNullOrEmpty(parent) ? $"{parent}{Path.DirectorySeparatorChar}{fileName}" : fileName;
                map.TryAdd(key, file);
            }
            return map;
        });

        IShokoEpisode? GetCachedEpisode(PlexMetadataItem item)
        {
            string cacheKey = isLegacyFallback ? (item.Media?.FirstOrDefault()?.Part?.FirstOrDefault()?.File ?? item.RatingKey!) : (item.Guid ?? item.RatingKey!);
            if (string.IsNullOrWhiteSpace(cacheKey))
                return null;

            if (!episodeCache.TryGetValue(cacheKey, out var episode))
            {
                if (isLegacyFallback)
                {
                    string? filePath = item.Media?.FirstOrDefault()?.Part?.FirstOrDefault()?.File;
                    if (!string.IsNullOrWhiteSpace(filePath))
                    {
                        string mapped = plexClient.MapPlexPathToShokoPath(filePath);
                        var videoFile = videoService.GetVideoFileByAbsolutePath(mapped);
                        if (videoFile == null)
                        {
                            string normalizedPath = VfsShared.NormalizeSeparators(filePath);
                            string fileName = Path.GetFileName(normalizedPath);
                            string? parent = Path.GetFileName(Path.GetDirectoryName(normalizedPath));
                            string suffixKey = !string.IsNullOrEmpty(parent) ? $"{parent}{Path.DirectorySeparatorChar}{fileName}" : fileName;
                            legacyVideoBySuffix.Value.TryGetValue(suffixKey, out videoFile);
                        }
                        try
                        {
                            episode = videoFile?.Video?.Episodes?.FirstOrDefault();
                        }
                        catch (Exception exception)
                        {
                            logger.LogDebug(exception, "WatchedSyncService: Skipping transient video record during legacy lookup -> {Path}", filePath);
                        }

                        if (episode == null)
                            logger.LogDebug("WatchedSyncService: Legacy fallback failed to resolve Shoko episode for file '{FilePath}'", filePath);
                    }
                    else
                        logger.LogDebug("WatchedSyncService: Legacy fallback failed because Plex returned no file path for RatingKey {RatingKey}", item.RatingKey);
                }
                else
                    episode = PlexHelper.ExtractShokoEpisodeIdFromGuid(item.Guid) is { } episodeId ? metadataService.GetShokoEpisodeByID(episodeId) : null;

                episodeCache[cacheKey] = episode;
            }
            return episode;
        }

        IEpisodeUserData? GetCachedUserData(IShokoEpisode episode, IUser targetShokoUser)
        {
            var key = (targetShokoUser.LocalID, episode.LocalID);
            if (!userDataCache.TryGetValue(key, out var episodeUserData))
                userDataCache[key] = episodeUserData = userDataService.GetEpisodeUserData(episode, targetShokoUser);
            return episodeUserData;
        }

        var targetStages = progress.InStages([.. Enumerable.Repeat(1m, Math.Max(1, targets.Count))]);
        targetStages.Report(0);

        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (targetIncludeAdmin, adminBucketName, targetAdminShokoUser, targetExtraUsers) = SyncUserHelper.ResolveTargetUsers(configProvider, userType, target, hasMultipleAccounts);
            if (!targetIncludeAdmin && targetExtraUsers.Count == 0)
            {
                targetStages.NextStage();
                continue;
            }

            var (userBuckets, newResult) = await SyncUserHelper
                .FetchUserBucketsAsync(
                    plexAuth,
                    plexClient,
                    configProvider,
                    target,
                    targetIncludeAdmin,
                    adminBucketName,
                    targetAdminShokoUser,
                    targetExtraUsers,
                    tokenCache,
                    false,
                    null,
                    sinceHours,
                    result,
                    logger,
                    cancellationToken,
                    suppressMissingTokenError: hasMultipleAccounts,
                    resolvedUsers: resolvedUsers,
                    unresolvedUsers: unresolvedUsers
                )
                .ConfigureAwait(false);
            result = newResult;

            if (actualProgress && userBuckets.Count > 0)
            {
                bool progressIncludeAdmin = targetIncludeAdmin && userBuckets.Any(bucket => string.Equals(bucket.Name, adminBucketName, StringComparison.OrdinalIgnoreCase));
                var progressExtraUsers = targetExtraUsers.Where(extraUser => userBuckets.Any(bucket => string.Equals(bucket.Name, extraUser.Name, StringComparison.OrdinalIgnoreCase))).ToList();

                if (progressIncludeAdmin || progressExtraUsers.Count > 0)
                {
                    var (progressBuckets, progressResult) = await SyncUserHelper
                        .FetchUserBucketsAsync(
                            plexAuth,
                            plexClient,
                            configProvider,
                            target,
                            progressIncludeAdmin,
                            adminBucketName,
                            targetAdminShokoUser,
                            progressExtraUsers,
                            tokenCache,
                            true,
                            true,
                            sinceHours,
                            result,
                            logger,
                            cancellationToken,
                            suppressMissingTokenError: hasMultipleAccounts
                        )
                        .ConfigureAwait(false);
                    result = progressResult;

                    foreach (var progressBucket in progressBuckets)
                    {
                        var existingIndex = userBuckets.FindIndex(bucket => string.Equals(bucket.Name, progressBucket.Name, StringComparison.OrdinalIgnoreCase));
                        if (existingIndex >= 0)
                            userBuckets[existingIndex].Items.AddRange(progressBucket.Items);
                        else
                            userBuckets.Add(progressBucket);
                    }
                }
            }

            var bucketStages = targetStages.InStages([.. Enumerable.Repeat(1m, Math.Max(1, userBuckets.Count))]);
            bucketStages.Report(0);

            foreach (var bucket in userBuckets)
            {
                string userName = bucket.Name;
                var items = bucket.Items;
                if (SyncUserHelper.ResolveTargetShokoUser(userService, defaultUser, bucket.ShokoUsername, userName, shokoUserLookup, ref result, logger) is not { } targetShokoUser)
                {
                    bucketStages.NextStage();
                    continue;
                }

                string? mappedLabel = string.IsNullOrWhiteSpace(bucket.ShokoUsername) ? null : targetShokoUser.Username;
                var seriesToUpdateStats = new Dictionary<int, IShokoSeries>();
                Dictionary<string, DateTime>? sectionHistoryMap = null;
                int historyLookups = 0;
                int? resolvedAccountId = null;
                bool accountIdResolved = false;
                var itemProgress = bucketStages.Throttle().ForItems(Math.Max(1, items.Count));
                itemProgress.Report(0);

                try
                {
                    foreach (var item in items)
                    {
                        try
                        {
                            if (item.LibrarySectionId.HasValue && item.LibrarySectionId != target.SectionId)
                            {
                                result = SyncHelper.IncSkipped(result, result.PerUser, userName, "Wrong Library Section");
                                continue;
                            }

                            if (!isLegacyFallback && string.IsNullOrWhiteSpace(item.Guid))
                                continue;

                            result = result with { Processed = result.Processed + 1 };
                            if (result.PerUser.TryGetValue(userName, out var processedStats))
                                result.PerUser[userName] = processedStats with { Processed = processedStats.Processed + 1 };

                            if (GetCachedEpisode(item) is not { } episode)
                            {
                                result = SyncHelper.IncSkipped(result, result.PerUser, userName, "Unmatched in Shoko");
                                continue;
                            }

                            var episodeUserData = GetCachedUserData(episode, targetShokoUser);
                            bool alreadyWatched = SyncHelper.IsWatched(episodeUserData);
                            bool alreadyProcessedWatch = appliedWatchedIds.Contains((targetShokoUser.LocalID, episode.LocalID));

                            bool isWatchedInPlex = item.ViewCount > 0;
                            bool hasProgressInPlex = item.ViewOffset > 0;

                            bool wouldMark = !alreadyProcessedWatch && isWatchedInPlex && !alreadyWatched && (episode.Videos?.Count > 0);
                            bool wouldUpdateProgress = false;

                            if (
                                !alreadyProcessedWatch
                                && !isWatchedInPlex
                                && hasProgressInPlex
                                && !alreadyWatched
                                && !appliedProgressIds.Contains((targetShokoUser.LocalID, episode.LocalID))
                                && episode.Videos?.Count > 0
                            )
                                wouldUpdateProgress = episode.Videos.Any(video =>
                                    userDataService.GetVideoUserData(video, targetShokoUser) is not { } existingData || Math.Abs(existingData.ProgressPosition.TotalMilliseconds - item.ViewOffset!.Value) >= 5000
                                );

                            DateTime? watchedAt = SyncHelper.UnixSecondsToDateTime(item.LastViewedAt);
                            bool usedEarlierWatchDate = false;
                            if (wouldMark && actualIgnoreRewatches && !string.IsNullOrWhiteSpace(item.RatingKey))
                            {
                                if (!accountIdResolved)
                                {
                                    resolvedAccountId = await ResolvePlexAccountIdAsync(plexClient, target, userName, tokenCache, cancellationToken).ConfigureAwait(false);
                                    accountIdResolved = true;
                                }

                                if (resolvedAccountId is > 0 || !string.IsNullOrWhiteSpace(bucket.Token))
                                {
                                    DateTime? earliestDate = null;
                                    if (sectionHistoryMap != null)
                                    {
                                        if (sectionHistoryMap.TryGetValue(item.RatingKey, out var cachedDate))
                                            earliestDate = cachedDate;
                                    }
                                    else if (historyLookups >= 5)
                                    {
                                        sectionHistoryMap = await plexClient.GetEarliestWatchedMapForSectionAsync(target, resolvedAccountId, bucket.Token, cancellationToken).ConfigureAwait(false);
                                        if (sectionHistoryMap.TryGetValue(item.RatingKey, out var cachedDate))
                                            earliestDate = cachedDate;
                                    }
                                    else
                                    {
                                        historyLookups++;
                                        earliestDate = await plexClient.GetEarliestWatchedAtAsync(target, item.RatingKey, resolvedAccountId, bucket.Token, cancellationToken).ConfigureAwait(false);
                                    }

                                    if (earliestDate.HasValue && (!watchedAt.HasValue || earliestDate.Value < watchedAt.Value))
                                    {
                                        watchedAt = earliestDate;
                                        usedEarlierWatchDate = true;
                                    }
                                }
                            }

                            string typeLabel = target.LibraryType == PlexLibraryType.Movie ? "movie" : "episode";
                            bool rated = false;
                            double? appliedRating = null;
                            PlexMapping.PlexCoords? resolvedCoords = null;
                            if (wouldMark || wouldUpdateProgress)
                            {
                                string? preferredOrderingId = episode.Series != null ? MapHelper.GetPreferredTmdbOrderingId(episode.Series, preferredOrderingIdCache) : null;
                                var coords = PlexMapping.GetPlexCoordinates(episode, preferredOrderingId, metadataService: metadataService);
                                resolvedCoords = coords;

                                if (wouldMark)
                                {
                                    if (!dryRun)
                                    {
                                        await userDataService
                                            .SetEpisodeWatchedStatus(
                                                episode,
                                                targetShokoUser,
                                                true,
                                                watchedAt,
                                                videoReason: VideoUserDataSaveReason.UserInteraction,
                                                noVideoPropagation: false,
                                                updateStatsNow: false
                                            )
                                            .ConfigureAwait(false);

                                        if (episode.Series is { } parentSeries)
                                            seriesToUpdateStats.TryAdd(parentSeries.LocalID, parentSeries);
                                    }
                                    appliedWatchedIds.Add((targetShokoUser.LocalID, episode.LocalID));
                                    result = SyncHelper.IncMarkedWatched(result, result.PerUser, userName);
                                    logger.LogInformation(
                                        "WatchedSyncService: {Prefix}Plex 🡺 Shoko: {User} marked {Type} -> {Title} [{SeriesId}] - S{Season:D2}E{Episode:D2}{FirstPlay} (RatingKey: {RatingKey})",
                                        logPrefix,
                                        userName,
                                        typeLabel,
                                        episode.Series?.GetDisplayTitle(),
                                        episode.ShokoSeriesID,
                                        coords.Season,
                                        coords.Episode,
                                        usedEarlierWatchDate && watchedAt.HasValue ? $" (First Play: {watchedAt.Value.ToLocalTime():yyyy-MM-dd})" : "",
                                        item.RatingKey
                                    );
                                }
                                else
                                {
                                    if (!dryRun)
                                    {
                                        var update = new VideoUserDataUpdate { ProgressPosition = TimeSpan.FromMilliseconds(item.ViewOffset!.Value), LastUpdatedAt = DateTime.UtcNow };
                                        foreach (var video in episode.Videos!)
                                            await userDataService.SaveVideoUserData(video, targetShokoUser, update, VideoUserDataSaveReason.PlaybackProgress).ConfigureAwait(false);
                                    }
                                    appliedProgressIds.Add((targetShokoUser.LocalID, episode.LocalID));
                                    result = SyncHelper.IncProgressUpdated(result, result.PerUser, userName);
                                    logger.LogInformation(
                                        "WatchedSyncService: {Prefix}Plex 🡺 Shoko: {User} updated progress for {Type} -> {Title} [{SeriesId}] - S{Season:D2}E{Episode:D2} (RatingKey: {RatingKey}) to {Offset}",
                                        logPrefix,
                                        userName,
                                        typeLabel,
                                        episode.Series?.GetDisplayTitle(),
                                        episode.ShokoSeriesID,
                                        coords.Season,
                                        coords.Episode,
                                        item.RatingKey,
                                        TimeSpan.FromMilliseconds(item.ViewOffset!.Value)
                                    );
                                }
                            }

                            if (actualVotes && item.UserRating is > 0 && appliedRatedIds.Add((targetShokoUser.LocalID, episode.LocalID)))
                            {
                                result = SyncHelper.IncVotesFound(result);
                                double clampedRating = Math.Clamp(item.UserRating.Value, 1.0, 10.0);
                                if (episodeUserData?.UserRating == null || Math.Abs(episodeUserData.UserRating.Value - clampedRating) > 0.05)
                                {
                                    if (!dryRun)
                                        await userDataService.RateEpisode(episode, targetShokoUser, clampedRating).ConfigureAwait(false);
                                    rated = true;
                                    appliedRating = clampedRating;
                                    result = SyncHelper.IncVotesUpdated(result);
                                }
                                else
                                    result = SyncHelper.IncVotesSkipped(result);
                            }

                            if (!wouldMark && !wouldUpdateProgress && !rated)
                            {
                                string skipReason =
                                    alreadyWatched ? "Already Watched"
                                    : episode.Videos?.Count is not > 0 ? "No Files in Shoko"
                                    : !isWatchedInPlex && hasProgressInPlex ? "Progress Unchanged"
                                    : "Already Processed";
                                result = SyncHelper.IncSkipped(result, result.PerUser, userName, skipReason);
                                continue;
                            }

                            var changeCoords = resolvedCoords
                                ?? PlexMapping.GetPlexCoordinates(
                                    episode,
                                    episode.Series != null ? MapHelper.GetPreferredTmdbOrderingId(episode.Series, preferredOrderingIdCache) : null,
                                    metadataService: metadataService
                                );
                            SyncHelper.AddPerUserChange(
                                result.PerUserChanges,
                                userName,
                                SyncHelper.MakeChange(
                                    userName,
                                    shokoUser: mappedLabel,
                                    libraryName: target.Title,
                                    episode.LocalID,
                                    $"{episode.Series?.GetDisplayTitle()} [{episode.ShokoSeriesID}]",
                                    item.ParentIndex ?? changeCoords.Season,
                                    item.Index ?? changeCoords.Episode,
                                    item.RatingKey,
                                    item.Guid ?? (target.LibraryType == PlexLibraryType.Movie ? episode.GetPlexMovieGuid() : episode.GetPlexGuid()),
                                    null,
                                    watchedAt,
                                    true,
                                    alreadyWatched,
                                    wouldUpdateProgress ? "progress_updated"
                                        : wouldMark && rated ? "marked_and_rated"
                                        : wouldMark ? null
                                        : "rating_updated",
                                    plexUserRating: appliedRating,
                                    shokoUserRating: episodeUserData?.UserRating,
                                    usedEarlierWatchDate: wouldMark && usedEarlierWatchDate
                                )
                            );
                        }
                        finally
                        {
                            itemProgress.Increment();
                        }
                    }
                }
                finally
                {
                    if (!dryRun)
                        foreach (var touchedSeries in seriesToUpdateStats.Values)
                            userDataService.UpdateWatchedStats(touchedSeries, targetShokoUser);
                }
                bucketStages.NextStage();
            }
            bucketStages.Complete();
            targetStages.NextStage();
        }
        targetStages.Complete();
        return SyncUserHelper.RecordUnresolvedUserErrors(result, unresolvedUsers, resolvedUsers, logger);
    }

    #endregion

    #region Internal Helpers

    /// <summary>Resolves the Plex Media Server numeric <c>accountID</c> for a configured Plex user to scope session history queries.</summary>
    /// <param name="plexClient">Plex Client service.</param>
    /// <param name="target">Target Plex library.</param>
    /// <param name="userName">Plex username, title, email, or ID.</param>
    /// <param name="tokenCache">Per-sync-run token and account cache.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The resolved PMS account ID, or <c>null</c> if unavailable.</returns>
    private static async Task<int?> ResolvePlexAccountIdAsync(
        PlexClient plexClient,
        PlexLibraryTarget target,
        string userName,
        SyncUserHelper.PlexUserTokenCache tokenCache,
        CancellationToken cancellationToken = default
    )
    {
        if (
            string.Equals(userName, "admin", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(target.AccountName) && string.Equals(userName, target.AccountName, StringComparison.OrdinalIgnoreCase))
        )
            return 1;

        var cacheKey = (target.ServerId, userName);
        if (tokenCache.ResolvedAccountIds.TryGetValue(cacheKey, out var cachedId))
            return cachedId;

        string accountKey = string.IsNullOrWhiteSpace(target.AccountId) ? "primary" : target.AccountId;
        var homeUser = SyncUserHelper.FindHomeUser(tokenCache.HomeUsersByAccount.GetValueOrDefault(accountKey), userName);
        var matchedFriend = SyncUserHelper.FindFriendUser(tokenCache.FriendsByAccount.GetValueOrDefault(accountKey), userName);

        int? resolvedId = null;
        if (!string.IsNullOrWhiteSpace(target.ServerUrl))
        {
            if (!tokenCache.SystemAccountsByServer.TryGetValue(target.ServerUrl, out var systemAccounts))
                tokenCache.SystemAccountsByServer[target.ServerUrl] = systemAccounts = await plexClient.GetSystemAccountsAsync(target, cancellationToken).ConfigureAwait(false);

            var candidateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { userName };
            if (!string.IsNullOrWhiteSpace(homeUser?.Title))
                candidateNames.Add(homeUser.Title.Trim());
            if (!string.IsNullOrWhiteSpace(homeUser?.Username))
                candidateNames.Add(homeUser.Username.Trim());
            if (!string.IsNullOrWhiteSpace(matchedFriend?.Username))
                candidateNames.Add(matchedFriend.Username.Trim());
            if (!string.IsNullOrWhiteSpace(matchedFriend?.Title))
                candidateNames.Add(matchedFriend.Title.Trim());

            if (systemAccounts.FirstOrDefault(account => !string.IsNullOrWhiteSpace(account.Name) && candidateNames.Contains(account.Name.Trim())) is { Id: > 0 } matchedAccount)
                resolvedId = matchedAccount.Id;
        }

        if (!resolvedId.HasValue && homeUser is { Id: > 0 })
            resolvedId = homeUser.Id;

        if (
            !resolvedId.HasValue
            && !string.IsNullOrWhiteSpace(target.ServerId)
            && tokenCache.SharedServersByServer.TryGetValue(target.ServerId, out var sharedUsers)
            && SyncUserHelper.FindSharedServerUser(sharedUsers, userName, matchedFriend) is { } sharedMatch
            && int.TryParse(sharedMatch.UserId, out int sharedUserId)
            && sharedUserId > 0
        )
            resolvedId = sharedUserId;

        return tokenCache.ResolvedAccountIds[cacheKey] = resolvedId;
    }

    #endregion
}
