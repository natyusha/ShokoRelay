using System.Diagnostics;
using System.Globalization;

namespace ShokoRelay.Services;

#region Data Models

/// <summary>Represents a specific rating update for the report log.</summary>
/// <param name="Title">Display title of the item.</param>
/// <param name="Type">Type of item (Series, Episode, or Movie).</param>
/// <param name="RatingKey">Plex rating key.</param>
/// <param name="OldRating">Previous rating in Plex.</param>
/// <param name="NewRating">New rating applied from Shoko.</param>
public sealed record RatingChange(string Title, string Type, string RatingKey, double? OldRating, double? NewRating);

/// <summary>Per-library counters captured during a critic rating application run.</summary>
/// <param name="ServerId">Parent Plex server identifier.</param>
/// <param name="ServerName">Parent Plex server display name.</param>
/// <param name="TargetTitle">Title of the Plex target section.</param>
/// <param name="SectionId">Plex section ID.</param>
/// <param name="IsMovie">Whether the target library is a movie library.</param>
/// <param name="ProcessedShows">Total shows processed in this library.</param>
/// <param name="UpdatedShows">Count of shows updated in this library.</param>
/// <param name="ProcessedEpisodes">Total episodes processed in this library.</param>
/// <param name="UpdatedEpisodes">Count of episodes updated in this library.</param>
/// <param name="ProcessedMovies">Total movies processed in this library.</param>
/// <param name="UpdatedMovies">Count of movies updated in this library.</param>
/// <param name="SkippedUnchanged">Count of items skipped because their Plex rating already matched.</param>
/// <param name="SkippedNoSourceRating">Count of items skipped because the configured source had no rating.</param>
/// <param name="Errors">Count of errors encountered in this library.</param>
public sealed record RatingLibrarySummary(
    string ServerId,
    string ServerName,
    string TargetTitle,
    int SectionId,
    bool IsMovie,
    int ProcessedShows,
    int UpdatedShows,
    int ProcessedEpisodes,
    int UpdatedEpisodes,
    int ProcessedMovies,
    int UpdatedMovies,
    int SkippedUnchanged,
    int SkippedNoSourceRating,
    int Errors
);

/// <summary>Aggregated status returned by <see cref="CriticRatingService.ApplyRatingsAsync"/>.</summary>
/// <param name="ProcessedShows">Total shows processed.</param>
/// <param name="UpdatedShows">Count of shows where ratings changed.</param>
/// <param name="ProcessedEpisodes">Total episodes processed.</param>
/// <param name="UpdatedEpisodes">Count of episodes where ratings changed.</param>
/// <param name="Errors">Count of encountered errors.</param>
/// <param name="ErrorsList">List of specific error messages.</param>
/// <param name="AppliedChanges">List of detailed rating changes.</param>
/// <param name="TotalElapsed">The total time elapsed during the task.</param>
/// <param name="DryRun">Whether the run was executed as a dry run without modifying Plex.</param>
/// <param name="ProcessedMovies">Total movies processed.</param>
/// <param name="UpdatedMovies">Count of movies where ratings changed.</param>
/// <param name="SkippedUnchanged">Count of items skipped because their Plex rating already matched.</param>
/// <param name="SkippedNoSourceRating">Count of items skipped because the configured source had no rating.</param>
/// <param name="PerLibrary">Per-library execution summaries.</param>
public sealed record ApplyRatingsResult(
    int ProcessedShows,
    int UpdatedShows,
    int ProcessedEpisodes,
    int UpdatedEpisodes,
    int Errors,
    List<string> ErrorsList,
    List<RatingChange> AppliedChanges,
    TimeSpan TotalElapsed,
    bool DryRun = false,
    int ProcessedMovies = 0,
    int UpdatedMovies = 0,
    int SkippedUnchanged = 0,
    int SkippedNoSourceRating = 0,
    List<RatingLibrarySummary>? PerLibrary = null
)
{
    /// <summary>Per-library execution summaries.</summary>
    public List<RatingLibrarySummary> PerLibrary { get; init; } = PerLibrary ?? [];
}

#endregion

/// <summary>Service for applying critic ratings from Shoko metadata to Plex libraries.</summary>
/// <param name="plexClient">Plex client.</param>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="logger">Logger instance.</param>
public class CriticRatingService(PlexClient plexClient, IMetadataService metadataService, ConfigProvider configProvider, ILogger<CriticRatingService> logger)
{
    #region Setup

    /// <summary>Semaphore serializing critic rating application operations across manual, scheduled, and debounced fixup triggers.</summary>
    private readonly SemaphoreSlim _applyLock = new(1, 1);

    #endregion

    #region Public API

    /// <summary>Compute and push ratings for shows and episodes, optionally restricted to a subset of series IDs.</summary>
    /// <param name="allowedSeriesIds">Optional collection of series IDs to limit processing to.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    /// <param name="dryRun">If true, previews rating changes without modifying Plex.</param>
    /// <returns>An <see cref="ApplyRatingsResult"/> with counters and error details.</returns>
    public async Task<ApplyRatingsResult> ApplyRatingsAsync(IEnumerable<int>? allowedSeriesIds = null, CancellationToken cancellationToken = default, IProgress<decimal>? progress = null, bool dryRun = false)
    {
        const string TaskName = ShokoRelayConstants.TaskPlexRatingsApply;
        await _applyLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool startedTask = TaskHelper.StartTask(TaskName);
        string logPrefix = dryRun ? "[DRYRUN] " : "";
        logger.LogInformation("CriticRatingService: {Prefix}Starting task...", logPrefix);
        var stopwatch = Stopwatch.StartNew();
        progress?.Report(0);
        try
        {
            var errorsBag = new ConcurrentBag<string>();
            var appliedChangesBag = new ConcurrentBag<RatingChange>();
            var preferredOrderingIdCache = new ConcurrentDictionary<int, string?>();
            var counters = new RatingCounters();
            var perLibrary = new List<RatingLibrarySummary>();

            if (!plexClient.IsEnabled)
                return new ApplyRatingsResult(0, 0, 0, 0, 0, [], [], stopwatch.Elapsed, dryRun);

            var allowedSet = allowedSeriesIds != null ? new HashSet<int>(allowedSeriesIds.Select(id => OverrideHelper.GetPrimary(id, metadataService))) : null;
            if (allowedSet is { Count: 0 })
                return new ApplyRatingsResult(0, 0, 0, 0, 0, [], [], stopwatch.Elapsed, dryRun);

            var plexParallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Settings.Advanced.Parallelism, 1, 4), CancellationToken = cancellationToken };
            var targets = plexClient.GetConfiguredTargets();
            var targetStages = progress.InStages([.. Enumerable.Repeat(1m, Math.Max(1, targets.Count))]);
            targetStages.Report(0);

            foreach (var target in targets)
            {
                using var overrideScope = configProvider.BeginAgentOverrideScope(target.Agent);
                var targetCounters = new RatingCounters();
                int targetUnreachable = 0;
                try
                {
                    if (allowedSet != null)
                    {
                        // Targeted fast-path: resolve rating keys once per series before fetching show and leaf items
                        var ratingKeys = new List<int>();
                        foreach (int seriesId in allowedSet)
                            ratingKeys.AddRange(await plexClient.FindRatingKeysForShokoSeriesInSectionAsync(seriesId, target, metadataService, cancellationToken).ConfigureAwait(false));

                        var itemProgress = targetStages.Throttle().ForItems(Math.Max(1, ratingKeys.Count));
                        itemProgress.Report(0);

                        if (target.LibraryType == PlexLibraryType.Movie)
                        {
                            foreach (int ratingKey in ratingKeys)
                            {
                                try
                                {
                                    foreach (
                                        var movieItem in await plexClient
                                            .GetMetadataItemsAsync(target, $"/library/metadata/{ratingKey}?X-Plex-Container-Start=0&X-Plex-Container-Size=1", cancellationToken)
                                            .ConfigureAwait(false)
                                    )
                                        await ProcessEpisodeOrMovieRatingAsync(
                                                movieItem,
                                                target,
                                                isMovie: true,
                                                allowedSet,
                                                preferredOrderingIdCache,
                                                targetCounters,
                                                appliedChangesBag,
                                                errorsBag,
                                                dryRun,
                                                cancellationToken
                                            )
                                            .ConfigureAwait(false);
                                }
                                finally
                                {
                                    itemProgress.Increment();
                                }
                            }
                        }
                        else
                        {
                            foreach (int ratingKey in ratingKeys)
                            {
                                try
                                {
                                    foreach (
                                        var showItem in await plexClient
                                            .GetMetadataItemsAsync(target, $"/library/metadata/{ratingKey}?X-Plex-Container-Start=0&X-Plex-Container-Size=1", cancellationToken)
                                            .ConfigureAwait(false)
                                    )
                                        await ProcessShowRatingAsync(showItem, target, allowedSet, targetCounters, appliedChangesBag, errorsBag, dryRun, cancellationToken).ConfigureAwait(false);

                                    foreach (
                                        var episodeItem in await plexClient
                                            .GetMetadataItemsAsync(target, $"/library/metadata/{ratingKey}/allLeaves?X-Plex-Container-Start=0&X-Plex-Container-Size=5000", cancellationToken)
                                            .ConfigureAwait(false)
                                    )
                                        await ProcessEpisodeOrMovieRatingAsync(
                                                episodeItem,
                                                target,
                                                isMovie: false,
                                                allowedSet,
                                                preferredOrderingIdCache,
                                                targetCounters,
                                                appliedChangesBag,
                                                errorsBag,
                                                dryRun,
                                                cancellationToken
                                            )
                                            .ConfigureAwait(false);
                                }
                                finally
                                {
                                    itemProgress.Increment();
                                }
                            }
                        }
                    }
                    else if (target.LibraryType != PlexLibraryType.Movie)
                    {
                        var showItems = await plexClient.GetSectionShowsAsync(target, cancellationToken).ConfigureAwait(false) ?? [];
                        var episodeItems = await plexClient.GetSectionEpisodesAsync(target, null, cancellationToken).ConfigureAwait(false) ?? [];
                        var itemProgress = targetStages.Throttle().ForItems(Math.Max(1, showItems.Count + episodeItems.Count));
                        itemProgress.Report(0);

                        await Parallel
                            .ForEachAsync(showItems, plexParallelOptions, async (showItem, itemToken) =>
                            {
                                try
                                {
                                    if (Volatile.Read(ref targetUnreachable) == 0)
                                        await ProcessShowRatingAsync(showItem, target, allowedSet, targetCounters, appliedChangesBag, errorsBag, dryRun, itemToken).ConfigureAwait(false);
                                }
                                catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, itemToken))
                                {
                                    if (Interlocked.Exchange(ref targetUnreachable, 1) == 0)
                                        throw;
                                }
                                finally
                                {
                                    itemProgress.Increment();
                                }
                            })
                            .ConfigureAwait(false);

                        await Parallel
                            .ForEachAsync(episodeItems, plexParallelOptions, async (episodeItem, itemToken) =>
                            {
                                try
                                {
                                    if (Volatile.Read(ref targetUnreachable) == 0)
                                        await ProcessEpisodeOrMovieRatingAsync(
                                                episodeItem,
                                                target,
                                                isMovie: false,
                                                allowedSet,
                                                preferredOrderingIdCache,
                                                targetCounters,
                                                appliedChangesBag,
                                                errorsBag,
                                                dryRun,
                                                itemToken
                                            )
                                            .ConfigureAwait(false);
                                }
                                catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, itemToken))
                                {
                                    if (Interlocked.Exchange(ref targetUnreachable, 1) == 0)
                                        throw;
                                }
                                finally
                                {
                                    itemProgress.Increment();
                                }
                            })
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        var movieItems = await plexClient.GetSectionMoviesAsync(target, null, cancellationToken).ConfigureAwait(false) ?? [];
                        var itemProgress = targetStages.Throttle().ForItems(Math.Max(1, movieItems.Count));
                        itemProgress.Report(0);

                        await Parallel
                            .ForEachAsync(movieItems, plexParallelOptions, async (movieItem, itemToken) =>
                            {
                                try
                                {
                                    if (Volatile.Read(ref targetUnreachable) == 0)
                                        await ProcessEpisodeOrMovieRatingAsync(
                                                movieItem,
                                                target,
                                                isMovie: true,
                                                allowedSet,
                                                preferredOrderingIdCache,
                                                targetCounters,
                                                appliedChangesBag,
                                                errorsBag,
                                                dryRun,
                                                itemToken
                                            )
                                            .ConfigureAwait(false);
                                }
                                catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, itemToken))
                                {
                                    if (Interlocked.Exchange(ref targetUnreachable, 1) == 0)
                                        throw;
                                }
                                finally
                                {
                                    itemProgress.Increment();
                                }
                            })
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
                {
                    string errorDetail = PlexClient.FormatNetworkError(exception);
                    Interlocked.Increment(ref targetCounters.Errors);
                    errorsBag.Add($"[{target.Title}] {errorDetail}");
                    logger.LogWarning("CriticRatingService: Failed to scan library '{Title}' on {ServerName} -> {Error}", target.Title, target.ServerName, errorDetail);
                }

                counters.Merge(targetCounters);
                perLibrary.Add(
                    new RatingLibrarySummary(
                        target.ServerId,
                        target.ServerName,
                        target.Title,
                        target.SectionId,
                        target.LibraryType == PlexLibraryType.Movie,
                        targetCounters.ProcessedShows,
                        targetCounters.UpdatedShows,
                        targetCounters.ProcessedEpisodes,
                        targetCounters.UpdatedEpisodes,
                        targetCounters.ProcessedMovies,
                        targetCounters.UpdatedMovies,
                        targetCounters.SkippedUnchanged,
                        targetCounters.SkippedNoSourceRating,
                        targetCounters.Errors
                    )
                );

                targetStages.NextStage();
            }

            stopwatch.Stop();
            targetStages.Complete();
            logger.LogInformation(
                "CriticRatingService: {Prefix}Task finished -> Updated {SeriesCount} series, {EpisodeCount} episodes, and {MovieCount} movies in {Elapsed}ms",
                logPrefix,
                counters.UpdatedShows,
                counters.UpdatedEpisodes,
                counters.UpdatedMovies,
                stopwatch.ElapsedMilliseconds
            );
            return new ApplyRatingsResult(
                counters.ProcessedShows,
                counters.UpdatedShows,
                counters.ProcessedEpisodes,
                counters.UpdatedEpisodes,
                counters.Errors,
                [.. errorsBag],
                [.. appliedChangesBag],
                stopwatch.Elapsed,
                dryRun,
                counters.ProcessedMovies,
                counters.UpdatedMovies,
                counters.SkippedUnchanged,
                counters.SkippedNoSourceRating,
                perLibrary
            );
        }
        finally
        {
            if (startedTask)
                TaskHelper.FinishTask(TaskName);
            _applyLock.Release();
        }
    }

    #endregion

    #region Internal Helpers

    /// <summary>Mutable counters aggregated during a single <see cref="ApplyRatingsAsync"/> execution.</summary>
    private sealed class RatingCounters
    {
        /// <summary>Total shows evaluated.</summary>
        public int ProcessedShows;

        /// <summary>Total shows whose rating was updated in Plex.</summary>
        public int UpdatedShows;

        /// <summary>Total episodes evaluated.</summary>
        public int ProcessedEpisodes;

        /// <summary>Total episodes whose rating was updated in Plex.</summary>
        public int UpdatedEpisodes;

        /// <summary>Total movies evaluated.</summary>
        public int ProcessedMovies;

        /// <summary>Total movies whose rating was updated in Plex.</summary>
        public int UpdatedMovies;

        /// <summary>Total items skipped because their Plex rating already matched.</summary>
        public int SkippedUnchanged;

        /// <summary>Total items skipped because no source rating was available.</summary>
        public int SkippedNoSourceRating;

        /// <summary>Total rating lookup or push errors encountered.</summary>
        public int Errors;

        /// <summary>Accumulates counters from a single target library into the global totals.</summary>
        /// <param name="other">Per-target counters to merge.</param>
        public void Merge(RatingCounters other)
        {
            ProcessedShows += other.ProcessedShows;
            UpdatedShows += other.UpdatedShows;
            ProcessedEpisodes += other.ProcessedEpisodes;
            UpdatedEpisodes += other.UpdatedEpisodes;
            ProcessedMovies += other.ProcessedMovies;
            UpdatedMovies += other.UpdatedMovies;
            SkippedUnchanged += other.SkippedUnchanged;
            SkippedNoSourceRating += other.SkippedNoSourceRating;
            Errors += other.Errors;
        }
    }

    /// <summary>Evaluates and pushes a critic rating update for a single Plex show item.</summary>
    /// <param name="item">The Plex show metadata item.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="allowedSet">Optional set of allowed primary Shoko series IDs.</param>
    /// <param name="counters">Shared execution counters.</param>
    /// <param name="appliedChanges">Collection recording applied rating changes.</param>
    /// <param name="errorsList">Collection recording error messages.</param>
    /// <param name="dryRun">If true, previews rating changes without modifying Plex.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async Task ProcessShowRatingAsync(
        PlexMetadataItem item,
        PlexLibraryTarget target,
        HashSet<int>? allowedSet,
        RatingCounters counters,
        ConcurrentBag<RatingChange> appliedChanges,
        ConcurrentBag<string> errorsList,
        bool dryRun,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(item.Guid))
            return;

        var shokoId = PlexHelper.ExtractShokoSeriesIdFromGuid(item.Guid);
        if (!shokoId.HasValue || (allowedSet != null && !allowedSet.Contains(shokoId.Value)))
            return;

        Interlocked.Increment(ref counters.ProcessedShows);
        var series = metadataService.GetShokoSeriesByID(shokoId.Value);
        if (series == null)
        {
            Interlocked.Increment(ref counters.Errors);
            errorsList.Add($"Series {shokoId.Value} not found for RatingKey {item.RatingKey}");
            return;
        }

        // Resolve the critic rating for a series based on user configuration
        double? rating = Settings.CriticRatingMode switch
        {
            CriticRatingMode.TMDB => series.GetLinkedSeries(MetadataSource.TMDB).FirstOrDefault() is { Rating: > 0 } tmdbSeries ? tmdbSeries.Rating
            : series.GetLinkedMovies(MetadataSource.TMDB).FirstOrDefault() is { Rating: > 0 } tmdbMovie ? tmdbMovie.Rating
            : null,
            CriticRatingMode.AniList => MetadataSource.TryGet("anilist", out var anilistSource) && series.GetLinkedSeries(anilistSource).FirstOrDefault() is { Rating: > 0 } anilistSeries
                ? anilistSeries.Rating
                : null,
            CriticRatingMode.AniDB => series.Rating > 0 ? series.Rating : null,
            _ => null,
        };

        if (!NeedsRatingUpdate(item.Rating, rating))
        {
            if (rating == null || Settings.CriticRatingMode == CriticRatingMode.None)
                Interlocked.Increment(ref counters.SkippedNoSourceRating);
            else
                Interlocked.Increment(ref counters.SkippedUnchanged);

            if (logger.IsEnabled(LogLevel.Trace))
                logger.LogTrace(
                    "CriticRatingService: Skipped series -> {Title} [{LocalId}] (RatingKey: {RatingKey}) because rating {Rating} matches Plex",
                    series.GetDisplayTitle(),
                    series.LocalID,
                    item.RatingKey,
                    item.Rating?.ToString("F2") ?? "n/a"
                );
            return;
        }

        if (dryRun || await ApplyRatingAsync(item.RatingKey!, rating, target, cancellationToken).ConfigureAwait(false))
        {
            Interlocked.Increment(ref counters.UpdatedShows);
            appliedChanges.Add(new RatingChange($"{series.GetDisplayTitle() ?? "Unknown"} [{series.LocalID}]", "Series", item.RatingKey!, item.Rating, rating));
            logger.LogInformation(
                "CriticRatingService: {Prefix}Updated series -> {Title} [{LocalId}] to {Rating}",
                dryRun ? "[DRYRUN] " : "",
                series.GetDisplayTitle(),
                series.LocalID,
                rating?.ToString("F2") ?? "n/a"
            );
        }
        else
        {
            Interlocked.Increment(ref counters.Errors);
            errorsList.Add($"CriticRatingService: Failed update for series -> {series.GetDisplayTitle()} [{shokoId.Value}]");
        }
    }

    /// <summary>Evaluates and pushes a critic rating update for a single Plex episode or standalone movie item.</summary>
    /// <param name="item">The Plex episode or movie metadata item.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="isMovie">Whether the target library is a standalone movie library.</param>
    /// <param name="allowedSet">Optional set of allowed primary Shoko series IDs.</param>
    /// <param name="preferredOrderingIdCache">Cache mapping Shoko series IDs to their preferred TMDB ordering IDs.</param>
    /// <param name="counters">Shared execution counters.</param>
    /// <param name="appliedChanges">Collection recording applied rating changes.</param>
    /// <param name="errorsList">Collection recording error messages.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="dryRun">If true, previews rating changes without modifying Plex.</param>
    private async Task ProcessEpisodeOrMovieRatingAsync(
        PlexMetadataItem item,
        PlexLibraryTarget target,
        bool isMovie,
        HashSet<int>? allowedSet,
        ConcurrentDictionary<int, string?> preferredOrderingIdCache,
        RatingCounters counters,
        ConcurrentBag<RatingChange> appliedChanges,
        ConcurrentBag<string> errorsList,
        bool dryRun,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(item.Guid))
            return;

        var episodeId = PlexHelper.ExtractShokoEpisodeIdFromGuid(item.Guid);
        if (!episodeId.HasValue)
            return;

        var episode = metadataService.GetShokoEpisodeByID(episodeId.Value);
        if (episode == null || (allowedSet != null && !allowedSet.Contains(OverrideHelper.GetPrimary(episode.ShokoSeriesID, metadataService))))
            return;

        double? ResolveTmdbMovieOrSeriesRating() =>
            (episode.GetLinkedMovies(MetadataSource.TMDB).FirstOrDefault() ?? episode.Series?.GetLinkedMovies(MetadataSource.TMDB).FirstOrDefault()) is { Rating: > 0 } linkedMovie ? linkedMovie.Rating
            : episode.GetLinkedEpisodes(MetadataSource.TMDB).FirstOrDefault() is { Rating: > 0 } linkedEpisode ? linkedEpisode.Rating
            : episode.Series?.GetLinkedSeries(MetadataSource.TMDB).FirstOrDefault() is { Rating: > 0 } linkedSeries ? linkedSeries.Rating
            : null;

        double? ResolveAniListSeriesRating() =>
            MetadataSource.TryGet("anilist", out var anilistSource) && episode.Series?.GetLinkedSeries(anilistSource).FirstOrDefault() is { Rating: > 0 } anilistSeries ? anilistSeries.Rating : null;

        if (isMovie)
            Interlocked.Increment(ref counters.ProcessedMovies);
        else
            Interlocked.Increment(ref counters.ProcessedEpisodes);

        bool isMovieOverride =
            !isMovie
            && episode.Type == EpisodeType.Episode
            && (episode.GetLinkedMovies(MetadataSource.TMDB).Count > 0 || episode.Series?.GetLinkedMovies(MetadataSource.TMDB).Count > 0 || episode.Series?.Type == AnimeType.Movie);
        double? rating = isMovie
            ? Settings.CriticRatingMode switch
            {
                CriticRatingMode.TMDB => ResolveTmdbMovieOrSeriesRating(),
                CriticRatingMode.AniList => ResolveAniListSeriesRating(),
                CriticRatingMode.AniDB => episode.Rating > 0 ? episode.Rating : (episode.Series?.Rating > 0 ? episode.Series.Rating : null),
                _ => null,
            }
            : Settings.CriticRatingMode switch
            {
                CriticRatingMode.TMDB => episode.GetLinkedEpisodes(MetadataSource.TMDB)?.FirstOrDefault() is { Rating: > 0 } tmdbEpisode ? tmdbEpisode.Rating
                : isMovieOverride ? ResolveTmdbMovieOrSeriesRating()
                : null,
                CriticRatingMode.AniList => isMovieOverride ? ResolveAniListSeriesRating() : null,
                CriticRatingMode.AniDB => episode.Rating > 0 ? episode.Rating : null,
                _ => null,
            };

        string kindLabel = isMovie ? "movie" : "episode";
        if (!NeedsRatingUpdate(item.Rating, rating))
        {
            if (rating == null || Settings.CriticRatingMode == CriticRatingMode.None)
                Interlocked.Increment(ref counters.SkippedNoSourceRating);
            else
                Interlocked.Increment(ref counters.SkippedUnchanged);

            if (logger.IsEnabled(LogLevel.Trace))
            {
                string? skippedOrderingId = episode.Series != null ? MapHelper.GetPreferredTmdbOrderingId(episode.Series, preferredOrderingIdCache) : null;
                var skippedCoords = PlexMapping.GetPlexCoordinates(episode, skippedOrderingId, metadataService: metadataService);
                logger.LogTrace(
                    "CriticRatingService: Skipped {Kind} -> {Title} [{SeriesId}] - S{Season:D2}E{Episode:D2} (RatingKey: {RatingKey}) because rating {Rating} matches Plex",
                    kindLabel,
                    episode.Series?.GetDisplayTitle(),
                    episode.ShokoSeriesID,
                    skippedCoords.Season,
                    skippedCoords.Episode,
                    item.RatingKey,
                    item.Rating?.ToString("F2") ?? "n/a"
                );
            }
            return;
        }

        string? preferredOrderingId = episode.Series != null ? MapHelper.GetPreferredTmdbOrderingId(episode.Series, preferredOrderingIdCache) : null;
        var coords = PlexMapping.GetPlexCoordinates(episode, preferredOrderingId, metadataService: metadataService);
        var episodeLogName = $"{episode.Series?.GetDisplayTitle()} [{episode.ShokoSeriesID}] - S{coords.Season:D2}E{coords.Episode:D2} (RatingKey: {item.RatingKey})";

        if (dryRun || await ApplyRatingAsync(item.RatingKey!, rating, target, cancellationToken).ConfigureAwait(false))
        {
            if (isMovie)
                Interlocked.Increment(ref counters.UpdatedMovies);
            else
                Interlocked.Increment(ref counters.UpdatedEpisodes);
            appliedChanges.Add(
                new RatingChange($"{episode.Series?.GetDisplayTitle()} [{episode.ShokoSeriesID}] - S{coords.Season:D2}E{coords.Episode:D2}", isMovie ? "Movie" : "Episode", item.RatingKey!, item.Rating, rating)
            );
            logger.LogTrace("CriticRatingService: {Prefix}Updated {Kind} -> {LogName} to {Rating}", dryRun ? "[DRYRUN] " : "", kindLabel, episodeLogName, rating?.ToString("F2") ?? "n/a");
        }
        else
        {
            Interlocked.Increment(ref counters.Errors);
            errorsList.Add($"CriticRatingService: Failed update for {kindLabel} -> {episodeLogName}");
        }
    }

    /// <summary>Determines if a rating update is needed by comparing the current Plex value to the target Shoko value.</summary>
    /// <param name="plex">The current Plex rating.</param>
    /// <param name="shoko">The target Shoko rating.</param>
    /// <returns>True if the rating differs significantly.</returns>
    private static bool NeedsRatingUpdate(double? plex, double? shoko) => shoko.HasValue ? (!plex.HasValue || Math.Abs(plex.Value - shoko.Value) > 0.05) : (plex.HasValue && plex.Value > 0.05);

    /// <summary>Pushes a rating value to a specific Plex metadata item.</summary>
    /// <param name="key">The Plex rating key.</param>
    /// <param name="value">The rating value to apply.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the rating was successfully applied.</returns>
    private async Task<bool> ApplyRatingAsync(string key, double? value, PlexLibraryTarget target, CancellationToken cancellationToken)
    {
        string path =
            (value == null || Settings.CriticRatingMode == CriticRatingMode.None)
                ? $"/library/metadata/{key}?rating=0&rating.locked=0"
                : $"/library/metadata/{key}?rating={value.Value.ToString(CultureInfo.InvariantCulture)}&rating.locked=1";

        try
        {
            using var request = plexClient.CreateRequest(HttpMethod.Put, path, target);
            using var response = await plexClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    #endregion
}
