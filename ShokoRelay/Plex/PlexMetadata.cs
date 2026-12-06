using System.Globalization;
using System.Runtime.CompilerServices;
using Shoko.Abstractions.Metadata.Containers;
using static ShokoRelay.Plex.PlexMapping;

namespace ShokoRelay.Plex;

/// <summary>Converts Shoko series/episode/season/movie metadata into Plex-compatible property dictionaries.</summary>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="configProvider">Configuration provider.</param>
public partial class PlexMetadata(IMetadataService metadataService, ConfigProvider configProvider)
{
    #region Series Context

    /// <summary>Cache container storing a lazily-evaluated context alongside its originating config reference and post-build expiration timestamp.</summary>
    /// <param name="config">The global configuration instance active when this entry was constructed.</param>
    /// <param name="factory">The factory delegate used to generate the series context.</param>
    private sealed class ContextCacheEntry(RelayConfig config, Func<SeriesContext> factory)
    {
        /// <summary>The global configuration instance active when this entry was constructed.</summary>
        public RelayConfig Config { get; } = config;

        /// <summary>Expiration timestamp in UTC ticks after which the cached entry is considered stale.</summary>
        public long ExpirationTicks
        {
            get => Volatile.Read(ref field);
            set => Volatile.Write(ref field, value);
        } = DateTime.UtcNow.Ticks + TimeSpan.FromMinutes(1).Ticks;

        /// <summary>Lazily-evaluated series context instance.</summary>
        public Lazy<SeriesContext> LazyContext { get; } = new(factory, LazyThreadSafetyMode.PublicationOnly);
    }

    /// <summary>Thread-safe cache for parsed series contexts keyed by active configuration instance to prevent thread-pool starvation during heavy concurrent Plex API requests.</summary>
    private readonly ConditionalWeakTable<RelayConfig, ConcurrentDictionary<int, ContextCacheEntry>> _contextCaches = [];

    /// <summary>Lock object used to prevent cache stampedes (thundering herd) when cache entries expire during high-traffic bursts.</summary>
    private readonly Lock _cacheLock = new();

    /// <summary>Invalidates the cached SeriesContext for a specific series or override group.</summary>
    /// <param name="seriesId">The Shoko series ID to invalidate.</param>
    public void InvalidateCache(int seriesId)
    {
        int primaryId = OverrideHelper.GetPrimary(seriesId, metadataService);
        foreach (var (_, cache) in _contextCaches)
            cache.TryRemove(primaryId, out _);
    }

    /// <summary>Clears all cached series contexts across the provider.</summary>
    public void ClearCache() => _contextCaches.Clear();

    /// <summary>Aggregates relevant information about a Shoko series for controller responses.</summary>
    /// <param name="Series">The primary series metadata.</param>
    /// <param name="TmdbSeries">The linked TMDB series metadata, if present.</param>
    /// <param name="TmdbMovie">The linked TMDB movie metadata, if present.</param>
    /// <param name="Titles">A tuple containing Display, Sort, and Original titles.</param>
    /// <param name="ContentRating">The resolved content rating string.</param>
    /// <param name="IsAdult">Whether the series is flagged as adult content.</param>
    /// <param name="FileData">The mapping data for the series' files.</param>
    /// <param name="PreferredOrderingId">The preferred TMDB alternate ordering identifier, if configured.</param>
    /// <param name="ShokoOrdering">The active non-default Shoko ordering on the primary series, if configured.</param>
    public record SeriesContext(
        IShokoSeries Series,
        ISeries? TmdbSeries,
        IMovie? TmdbMovie,
        (string DisplayTitle, string SortTitle, string? OriginalTitle) Titles,
        string ContentRating,
        bool IsAdult,
        MapHelper.SeriesFileData FileData,
        string? PreferredOrderingId,
        IOrdering? ShokoOrdering = null
    );

    /// <summary>Resolves a Plex-style ratingKey into a <see cref="SeriesContext"/>.</summary>
    /// <param name="ratingKey">Plex rating key representing a show, season or episode.</param>
    /// <returns>A SeriesContext containing resolved series data and mappings, or null if not found.</returns>
    public SeriesContext? GetSeriesContext(string ratingKey)
    {
        int seriesId = PlexHelper.ExtractShokoSeriesIdFromRatingKey(ratingKey, metadataService);
        if (metadataService.GetShokoSeriesByID(seriesId) is not { } series)
            return null;

        int primaryId = OverrideHelper.GetPrimary(series.LocalID, metadataService);

        SeriesContext CreateSeriesContext()
        {
            var primarySeries = metadataService.GetShokoSeriesByID(primaryId) ?? series;
            var tmdbSeries = primarySeries.GetLinkedSeries(MetadataSource.TMDB)?.FirstOrDefault() ?? primarySeries.AsTmdb();
            var tmdbMovie = primarySeries.GetLinkedMovies(MetadataSource.TMDB)?.FirstOrDefault() ?? primarySeries.Episodes.FirstOrDefault()?.GetLinkedMovies(MetadataSource.TMDB)?.FirstOrDefault();
            var fileData = MapHelper.GetConsolidatedSeriesFileData(primarySeries, metadataService);
            var shokoOrdering = MapHelper.GetPreferredShokoOrdering(primarySeries);
            var preferredOrderingId = shokoOrdering == null ? MapHelper.GetPreferredTmdbOrderingId(primarySeries) : null;
            var (rating, isAdult) = ContentRatingHelper.GetContentRatingAndAdult(primarySeries, tmdbMovie ?? (tmdbSeries as IWithContentRatings));
            return new SeriesContext(primarySeries, tmdbSeries, tmdbMovie, TextHelper.ResolveFullSeriesTitles(primarySeries, tmdbMovie), rating ?? "", isAdult, fileData, preferredOrderingId, shokoOrdering);
        }

        var currentSettings = Settings;
        var cache = _contextCaches.GetOrCreateValue(currentSettings);
        long now = DateTime.UtcNow.Ticks;

        // Purge stale cache entries to prevent unbounded growth during extended uptime
        if (cache.Count > 50)
            foreach (var entry in cache)
                if (entry.Value.ExpirationTicks < now)
                    cache.TryRemove(entry.Key, out _);

        var cached = cache.GetOrAdd(primaryId, _ => new ContextCacheEntry(currentSettings, CreateSeriesContext));

        if (cached.ExpirationTicks < now)
            lock (_cacheLock)
                if (cache.TryGetValue(primaryId, out var fresh) && fresh.ExpirationTicks >= now)
                    cached = fresh;
                else
                    cache[primaryId] = cached = new ContextCacheEntry(currentSettings, CreateSeriesContext);

        var context = cached.LazyContext.Value;
        cached.ExpirationTicks = DateTime.UtcNow.Ticks + TimeSpan.FromMinutes(1).Ticks;
        return context;
    }

    #endregion

    #region Collections

    /// <summary>Builds a Plex-compatible metadata dictionary for a Shoko group collection.</summary>
    /// <param name="group">The Shoko group.</param>
    /// <param name="primarySeries">The series providing the artwork.</param>
    /// <returns>A dictionary of Plex metadata properties.</returns>
    public Dictionary<string, object?> MapCollection(IShokoGroup group, ISeries primarySeries)
    {
        string title = TextHelper.ResolveCollectionTitle(group, primarySeries) ?? $"Group {group.LocalID}";
        string agentScheme = configProvider.GetEffectiveAgentScheme();
        // csharpier-ignore
        return new()
        {
            ["ratingKey"]             = group.GetPlexRatingKey(),
            ["guid"]                  = group.GetPlexGuid(agentScheme),
            ["key"]                   = $"/collections/{group.LocalID}",
            ["type"]                  = "collection",
            ["subtype"]               = "show",
            ["title"]                 = title,
            ["thumb"]                 = ImageHelper.GetCollectionImageUrl(group, primarySeries, ImageEntityType.Primary, Settings.TmdbImageLanguage),
            ["art"]                   = ImageHelper.GetCollectionImageUrl(group, primarySeries, ImageEntityType.Backdrop, Settings.TmdbImageLanguage),
            ["titleSort"]             = title,
            ["summary"]               = TextHelper.ResolveCollectionDescription(group, primarySeries),
            ["Image"]                 = ImageHelper.GenerateCollectionImageArray(group, primarySeries, title, Settings.AddEveryImage, Settings.TmdbImageLanguage), // This is not part of Plex's OpenAPI spec and is a placeholder
        };
    }

    /// <summary>Returns the collection name for a series based on its top-level Shoko group.</summary>
    /// <remarks>Counts distinct primary series with active videos so VFS Overrides and solo groups never emit single-item collections while preserving cross-library collections.</remarks>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="context">Optional pre-resolved series context to reuse cached file mappings and titles.</param>
    /// <param name="isMovie">Whether the target library is a standalone movie library.</param>
    /// <returns>The group's resolved title, or null if no collection applies.</returns>
    public string? GetCollectionName(ISeries series, SeriesContext? context = null, bool isMovie = false) =>
        series is IShokoSeries { TopLevelGroupID: > 0 } shokoSeries && GetGroupCollectionName(shokoSeries.TopLevelGroupID) is { } groupTitle ? groupTitle
        // Standalone Multi-Part Movie fallback: In standalone Movie libraries, group multi-part movie entries into a collection named after the series display title
        : isMovie && series is IShokoSeries movieSeries ? GetStandaloneMovieCollectionName(movieSeries, context)
        : null;

    /// <summary>Resolves the collection name for a Shoko top-level group when more than one primary series with active videos is present.</summary>
    /// <param name="topLevelGroupId">The Shoko top-level group ID.</param>
    /// <returns>The resolved group collection title, or <c>null</c> when the group has at most one active primary series.</returns>
    public string? GetGroupCollectionName(int topLevelGroupId)
    {
        if (topLevelGroupId <= 0 || metadataService.GetShokoGroupByID(topLevelGroupId) is not { } group)
            return null;

        var groupSeries = group.AllSeries;
        if (groupSeries.Count <= 1)
            return null;

        var primaryIds = new HashSet<int>();
        foreach (var member in groupSeries)
            if (member.Videos.Any(video => !video.IsIgnored) && primaryIds.Add(OverrideHelper.GetPrimary(member.LocalID, metadataService)) && primaryIds.Count > 1)
                return TextHelper.ResolveCollectionTitle(group) is { Length: > 0 } title ? title : null;

        return null;
    }

    /// <summary>Resolves the fallback collection name for a standalone multi-part movie series in a Movie library.</summary>
    /// <param name="movieSeries">The movie series metadata.</param>
    /// <param name="context">Optional pre-resolved series context.</param>
    /// <returns>The display title if the movie has multiple main episodes; otherwise, <c>null</c>.</returns>
    public string? GetStandaloneMovieCollectionName(IShokoSeries movieSeries, SeriesContext? context = null) =>
        MapHelper.IsMovie(movieSeries)
        && ((context ?? GetSeriesContext(movieSeries.ID.ID))?.FileData ?? MapHelper.GetSeriesFileData(movieSeries, metadataService))
            .Mappings.Where(mapping => mapping.PrimaryEpisode.Type == EpisodeType.Episode)
            .Select(mapping => mapping.PrimaryEpisode.ID)
            .Distinct()
            .Skip(1)
            .Any()
            ? (context?.Titles.DisplayTitle ?? movieSeries.GetDisplayTitle())
            : null;

    #endregion

    #region Series

    /// <summary>Builds a Plex-compatible metadata dictionary for a series (show).</summary>
    /// <param name="context">The resolved series context.</param>
    /// <returns>A dictionary of Plex metadata properties.</returns>
    public Dictionary<string, object?> MapSeries(SeriesContext context)
    {
        var series = context.Series;
        var tmdbSeries = context.TmdbSeries;
        var tmdbMovie = context.TmdbMovie;
        string agentScheme = configProvider.GetEffectiveAgentScheme();

        static int? AverageEpisodeRuntimeMs(IEnumerable<IEpisode> source)
        {
            var runtimes = source.Where(episode => episode.Runtime > TimeSpan.Zero).Select(episode => episode.Runtime.TotalMilliseconds).ToList();
            return runtimes.Count > 0 ? (int)Math.Min(int.MaxValue, Math.Round(runtimes.Average())) : null;
        }

        int? duration = (series.Episodes is { Count: > 0 } episodes ? AverageEpisodeRuntimeMs(episodes.Where(episode => episode.Type == EpisodeType.Episode)) ?? AverageEpisodeRuntimeMs(episodes) : null)
            ?? (tmdbMovie?.Runtime.HasValue == true ? (int?)Math.Min(int.MaxValue, tmdbMovie.Runtime.Value.TotalMilliseconds) : null);
        var studios = CastHelper.GetStudioTags(series, metadataService);
        double? tmdbRating =
            tmdbSeries?.Rating > 0 ? tmdbSeries.Rating
            : tmdbMovie?.Rating > 0 ? tmdbMovie.Rating
            : null;
        double? anidbRating = series.Rating > 0 ? series.Rating : (series.Episodes.FirstOrDefault() is { Rating: > 0 } episode ? episode.Rating : null);
        double? anilistRating = ResolveAniListRating(series);
        // csharpier-ignore
        return new()
        {
            ["ratingKey"]             = series.GetPlexRatingKey(),
            ["key"]                   = $"/metadata/{series.GetPlexRatingKey()}/children",
            ["guid"]                  = series.GetPlexGuid(agentScheme),
            ["type"]                  = "show",
            ["title"]                 = context.Titles.DisplayTitle,
            ["originallyAvailableAt"] = series.AirDate?.ToDateOnly().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? tmdbMovie?.ReleaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["thumb"]                 = series.GetPreferredImageUrl(ImageEntityType.Primary, Settings.TmdbImageLanguage) ?? tmdbMovie?.GetPreferredImageUrl(ImageEntityType.Primary, Settings.TmdbImageLanguage),
            ["art"]                   = series.GetPreferredImageUrl(ImageEntityType.Backdrop, Settings.TmdbImageLanguage) ?? tmdbMovie?.GetPreferredImageUrl(ImageEntityType.Backdrop, Settings.TmdbImageLanguage),
            ["contentRating"]         = context.ContentRating,
            ["originalTitle"]         = context.Titles.OriginalTitle,
            ["titleSort"]             = context.Titles.SortTitle,
            ["year"]                  = series.AirDate?.Year ?? tmdbMovie?.ReleaseDate?.Year,
            ["summary"]               = TextHelper.GetSanitizedDescription(series, tmdbMovie, tmdbSeries),
            ["isAdult"]               = context.IsAdult,
            ["duration"]              = duration,
            //["tagline"]             = TMDB has this but it is not exposed
            ["studio"]                = studios.FirstOrDefault()?.Tag,
            ["theme"]                 = Settings.PlexThemeMusic && tmdbSeries?.GetCrossSourceID("tvdb", MetadataEntityType.Series) is { } tvdb ? $"https://tvthemes.plexapp.com/{tvdb}.mp3" : null,

            ["Image"]                 = ImageHelper.GenerateImageArray(series, context.Titles.DisplayTitle, Settings.AddEveryImage, Settings.TmdbImageLanguage),
            //["OriginalImage"]       = Should be able to implement this but might make more sense to leave it to Shoko
            ["Genre"]                 = TagHelper.GetFilteredTags(series, tmdbSeries ?? (IWithTags?)tmdbMovie, metadataService),
            ["Guid"]                  = BuildXrefGuidArray(series, tmdbSeries, tmdbMovie),
            ["Country"]               = BuildCountryArray(series, tmdbSeries, tmdbMovie),
            ["Role"]                  = CastHelper.GetCastAndCrew(series, metadataService, tmdbSeries),
            ["Director"]              = CastHelper.GetDirectors(series, metadataService),
            ["Producer"]              = CastHelper.GetProducers(series, metadataService),
            ["Writer"]                = CastHelper.GetWriters(series, metadataService),
            ["Similar"]               = BuildSimilarArray(series, agentScheme),
            ["Studio"]                = studios,
            ["Collection"]            = GetCollectionName(series, context) is string collectionName ? new[] { new { tag = collectionName } } : null,
            ["Network"]               = BuildNetworkArray(tmdbSeries),
            ["Rating"]                = BuildRatingArray(tmdbRating, anidbRating, anilistRating),
            //[SeasonType]            = Not relevant
        };
    }

    #endregion

    #region Movies

    /// <summary>Builds a Plex-compatible metadata dictionary for a standalone movie mapped from an episode.</summary>
    /// <param name="episode">The episode metadata acting as the movie.</param>
    /// <param name="context">The resolved series context.</param>
    /// <param name="episodeTmdbMovie">The optional episode-specific TMDB movie metadata override.</param>
    /// <returns>A dictionary of Plex metadata properties.</returns>
    public Dictionary<string, object?> MapMovie(IEpisode episode, SeriesContext context, IMovie? episodeTmdbMovie = null)
    {
        var series = context.Series;
        var tmdbMovie = episodeTmdbMovie ?? context.TmdbMovie;
        var tmdbSeries = context.TmdbSeries;
        string movieScheme = configProvider.GetEffectiveAgentScheme(isMovie: true);
        string agentScheme = configProvider.GetEffectiveAgentScheme();

        var mappedFile = context.FileData.Mappings.FirstOrDefault(fileMapping => fileMapping.Episodes.Any(mappedEpisode => mappedEpisode.ID == episode.ID));
        List<IEpisode> fileMainEpisodes =
            mappedFile != null ? [.. mappedFile.Episodes.Where(mappedEpisode => mappedEpisode.Type == EpisodeType.Episode)]
            : episode is IShokoEpisode { Videos: { Count: > 0 } videos } shokoEpisode
                ?
                [
                    .. videos
                        .SelectMany(video => video.Episodes)
                        .Where(linkedEpisode => linkedEpisode.Type == EpisodeType.Episode && linkedEpisode.ShokoSeriesID == shokoEpisode.ShokoSeriesID && !MapHelper.IsHidden(linkedEpisode))
                        .DistinctBy(linkedEpisode => linkedEpisode.LocalID),
                ]
            : [];
        bool isMultiEpisodeMovie = fileMainEpisodes.Count > 1;

        var (movieDisplayTitle, _, movieOriginalTitle) = tmdbMovie != null && tmdbMovie.ID != context.TmdbMovie?.ID ? TextHelper.ResolveFullSeriesTitles(series, tmdbMovie) : context.Titles;
        string title = TextHelper.ResolveMovieTitle(episode, series, tmdbMovie, isStandaloneMovie: true, seriesTitle: movieDisplayTitle, isMultiEpisodeFile: isMultiEpisodeMovie);
        string? originallyAvailableAt = episode.AirDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            ?? tmdbMovie?.ReleaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            ?? series.AirDate?.ToDateOnly().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var (rating, isAdult) =
            episodeTmdbMovie != null && episodeTmdbMovie.ID != context.TmdbMovie?.ID ? ContentRatingHelper.GetContentRatingAndAdult(series, episodeTmdbMovie) : (context.ContentRating, context.IsAdult);
        var studios = CastHelper.GetStudioTags(series, metadataService);

        var imagesArray = ImageHelper.GenerateMovieImageArray(series, tmdbMovie, episode.EpisodeNumber, title, Settings.AddEveryImage, Settings.TmdbImageLanguage, out string? thumbUrl);
        string? artUrl = series.GetPreferredImageUrl(ImageEntityType.Backdrop, Settings.TmdbImageLanguage) ?? tmdbMovie?.GetPreferredImageUrl(ImageEntityType.Backdrop, Settings.TmdbImageLanguage);
        double? movieTmdbRating =
            tmdbMovie?.Rating > 0 ? tmdbMovie.Rating
            : (episode as IShokoEpisode)?.GetLinkedEpisodes(MetadataSource.TMDB)?.FirstOrDefault() is { Rating: > 0 } linkedTmdbEpisode ? linkedTmdbEpisode.Rating
            : tmdbSeries?.Rating > 0 ? tmdbSeries.Rating
            : null;
        double? movieAnidbRating = episode.Rating > 0 ? episode.Rating : series.Rating;
        double? movieAnilistRating = ResolveAniListRating(series);
        // csharpier-ignore
        return new()
        {
            ["ratingKey"]             = episode.GetPlexMovieRatingKey(),
            ["key"]                   = $"/metadata/{episode.GetPlexMovieRatingKey()}",
            ["guid"]                  = episode.GetPlexMovieGuid(movieScheme),
            ["type"]                  = "movie",
            ["title"]                 = title,
            ["originallyAvailableAt"] = originallyAvailableAt,
            ["thumb"]                 = thumbUrl,
            ["art"]                   = artUrl,
            ["contentRating"]         = rating,
            ["originalTitle"]         = movieOriginalTitle,
            ["titleSort"]             = string.IsNullOrWhiteSpace(movieOriginalTitle) ? title : $"{title} – {movieOriginalTitle}",
            ["year"]                  = episode.AirDate?.Year ?? tmdbMovie?.ReleaseDate?.Year ?? series.AirDate?.Year,
            ["summary"]               = isMultiEpisodeMovie ? TextHelper.GetSanitizedDescription(series, tmdbMovie, tmdbSeries) : TextHelper.GetSanitizedDescription(episode, series, tmdbMovie, tmdbSeries),
            ["isAdult"]               = isAdult,
            ["duration"]              = isMultiEpisodeMovie ? (int)Math.Min(int.MaxValue, fileMainEpisodes.Sum(mainEpisode => mainEpisode.Runtime.TotalMilliseconds)) : (int)Math.Min(int.MaxValue, episode.Runtime.TotalMilliseconds),
            //["tagline"]             = TMDB has this but it is not exposed
            ["studio"]                = studios.FirstOrDefault()?.Tag,
            ["theme"]                 = Settings.PlexThemeMusic && tmdbSeries?.GetCrossSourceID("tvdb", MetadataEntityType.Series) is { } tvdb ? $"https://tvthemes.plexapp.com/{tvdb}.mp3" : null,

            ["Image"]                 = imagesArray,
            //["OriginalImage"]       = Should be able to implement this but might make more sense to leave it to Shoko
            ["Genre"]                 = TagHelper.GetFilteredTags(series, tmdbMovie ?? (IWithTags?)tmdbSeries, metadataService),
            ["Guid"]                  = BuildXrefGuidArray(series, tmdbSeries, tmdbMovie, episode),
            ["Country"]               = BuildCountryArray(series, tmdbSeries, tmdbMovie),
            ["Role"]                  = CastHelper.GetCastAndCrew(series, metadataService, tmdbSeries),
            ["Director"]              = CastHelper.GetDirectors(series, metadataService),
            ["Producer"]              = CastHelper.GetProducers(series, metadataService),
            ["Writer"]                = CastHelper.GetWriters(series, metadataService),
            ["Similar"]               = BuildSimilarArray(series, isMovie: true, movieScheme: movieScheme),
            ["Studio"]                = studios,
            ["Collection"]            = GetCollectionName(series, context, isMovie: true) is string collectionName ? new[] { new { tag = collectionName } } : null,
            ["Rating"]                = BuildRatingArray(movieTmdbRating, movieAnidbRating, movieAnilistRating)
        };
    }

    #endregion

    #region Seasons

    /// <summary>Builds a Plex-compatible metadata dictionary for a single season.</summary>
    /// <param name="context">The resolved series context.</param>
    /// <param name="seasonNumber">The season index.</param>
    /// <returns>A dictionary of Plex metadata properties.</returns>
    public Dictionary<string, object?> MapSeason(SeriesContext context, int seasonNumber)
    {
        var series = context.Series;
        string agentScheme = configProvider.GetEffectiveAgentScheme();
        var seasonTitle = GetSeasonFolder(seasonNumber);
        var seasonDate = context.FileData.GetForSeason(seasonNumber).SelectMany(mapping => mapping.Episodes).Where(episode => episode.AirDate.HasValue).Min(episode => episode.AirDate);
        string? seasonSummary = null;

        // Prefer custom Shoko ordering group metadata when active; otherwise look up TMDB season metadata
        var (activeSeason, tmdbSeason, useSeasonArt) = ResolveActiveSeason(context, seasonNumber);

        if (activeSeason != null)
        {
            if (TextHelper.GetTitleByLanguage(activeSeason, Settings.TmdbSeasonTitleLanguage) is { Length: > 0 } resolvedSeasonTitle)
                seasonTitle = resolvedSeasonTitle;
            seasonSummary = TextHelper.GetSanitizedDescription(activeSeason);
        }

        List<string>? posters =
            activeSeason != null && useSeasonArt
                ?
                [
                    .. ImageHelper
                        .FilterImagesByLanguage(activeSeason.GetAvailableImages(ImageEntityType.Primary), Settings.TmdbImageLanguage, true)
                        .Select(image => ImageHelper.GetImageUrl(image, forceRemote: true)),
                ]
                : null;

        string? thumb = activeSeason != null && useSeasonArt ? activeSeason.GetPreferredImageUrl(ImageEntityType.Primary, Settings.TmdbImageLanguage) : null;
        // csharpier-ignore
        return new()
        {
            ["ratingKey"]             = series.GetPlexRatingKey(seasonNumber),
            ["key"]                   = $"/metadata/{series.GetPlexRatingKey(seasonNumber)}/children",
            ["guid"]                  = series.GetPlexGuid(seasonNumber, agentScheme),
            ["type"]                  = "season",
            ["title"]                 = seasonTitle,
            ["originallyAvailableAt"] = seasonDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["thumb"]                 = thumb ?? series.GetPreferredImageUrl(ImageEntityType.Primary, Settings.TmdbImageLanguage),
            ["contentRating"]         = context.ContentRating,
            //['originalTitle']       = No source for original season titles
            ["titleSort"]             = seasonTitle,
            ["year"]                  = seasonDate?.Year,
            ["summary"]               = seasonSummary ?? string.Empty,
            ["isAdult"]               = context.IsAdult,

            ["parentRatingKey"]       = series.GetPlexRatingKey(),
            ["parentKey"]             = $"/metadata/{series.ID.ID}",
            ["parentGuid"]            = series.GetPlexGuid(agentScheme),
            ["parentType"]            = "show",
            ["parentTitle"]           = context.Titles.DisplayTitle,
            ["parentThumb"]           = series.GetPreferredImageUrl(ImageEntityType.Primary, Settings.TmdbImageLanguage),
            ["parentArt"]             = series.GetPreferredImageUrl(ImageEntityType.Backdrop, Settings.TmdbImageLanguage),
            ["index"]                 = seasonNumber,

            // Force addEveryImage to true if TMDB season posters are present, otherwise fallback to the configuration. (Remove this once Shoko's WebUI supports selecting the preferred poster)
            ["Image"]                 = ImageHelper.BuildCoverPosterArray(series, seasonTitle, posters is { Count: > 0 } || Settings.AddEveryImage, Settings.TmdbImageLanguage, posters),
            ["Guid"]                  = BuildSeasonXrefGuidArray(tmdbSeason),
            //["OriginalImage"]       = Should be able to implement this but might make more sense to leave it to Shoko
        };
    }

    #endregion

    #region Episodes

    /// <summary>Builds a Plex-compatible metadata dictionary for a single episode.</summary>
    /// <param name="episode">The episode metadata.</param>
    /// <param name="mapped">The resolved Plex coordinates.</param>
    /// <param name="context">The resolved series context.</param>
    /// <param name="partIndex">Optional index for multi-part files.</param>
    /// <param name="tmdbEpisode">Optional TMDB episode metadata override.</param>
    /// <returns>A dictionary of Plex metadata properties.</returns>
    public Dictionary<string, object?> MapEpisode(IEpisode episode, PlexCoords mapped, SeriesContext context, int? partIndex = null, IEpisode? tmdbEpisode = null)
    {
        var series = context.Series;
        string agentScheme = configProvider.GetEffectiveAgentScheme();
        var actualSeries = (episode as IShokoEpisode)?.Series ?? series;

        var tmdbEpisodes = (episode as IShokoEpisode)?.GetLinkedEpisodes(MetadataSource.TMDB);
        var resolvedTmdbEpisode = tmdbEpisode ?? tmdbEpisodes?.FirstOrDefault() ?? episode.AsTmdb();
        var tmdbMovie = (episode as IShokoEpisode)?.GetLinkedMovies(MetadataSource.TMDB)?.FirstOrDefault() ?? actualSeries.GetLinkedMovies(MetadataSource.TMDB)?.FirstOrDefault();

        bool isMovieOverride = episode.Type == EpisodeType.Episode && (tmdbMovie != null || actualSeries.Type == AnimeType.Movie);

        string? inheritedTitle = actualSeries.LocalID == series.LocalID && (tmdbMovie == null || tmdbMovie.ID == context.TmdbMovie?.ID) ? context.Titles.DisplayTitle : null;
        string episodeTitle = isMovieOverride
            ? TextHelper.ResolveMovieTitle(episode, actualSeries, tmdbMovie, seriesTitle: inheritedTitle)
            : TextHelper.ResolveEpisodeTitle(episode, inheritedTitle ?? actualSeries.GetDisplayTitle() ?? context.Titles.DisplayTitle, resolvedTmdbEpisode, metadataService);

        string episodeSummary =
            Settings.TmdbEpGroupNames && tmdbEpisode != null
                ? (
                    isMovieOverride
                        ? TextHelper.GetSanitizedDescription(tmdbEpisode, episode, tmdbMovie, actualSeries, resolvedTmdbEpisode)
                        : TextHelper.GetSanitizedDescription(tmdbEpisode, episode, resolvedTmdbEpisode)
                )
                : (isMovieOverride ? TextHelper.GetSanitizedDescription(episode, tmdbMovie, actualSeries, resolvedTmdbEpisode) : TextHelper.GetSanitizedDescription(episode, resolvedTmdbEpisode));

        var (activeSeason, _, useSeasonArt) = ResolveActiveSeason(context, mapped.Season);
        string parentTitle =
            activeSeason != null && TextHelper.GetTitleByLanguage(activeSeason, Settings.TmdbSeasonTitleLanguage) is { Length: > 0 } resolvedParentTitle ? resolvedParentTitle : GetSeasonFolder(mapped.Season);
        string? parentThumb = activeSeason != null && useSeasonArt ? activeSeason.GetPreferredImageUrl(ImageEntityType.Primary, Settings.TmdbImageLanguage) : null;

        string? thumb = Settings.TmdbThumbnails
            ? (episode.GetPreferredImageUrl(ImageEntityType.Backdrop, Settings.TmdbImageLanguage) ?? tmdbMovie?.GetPreferredImageUrl(ImageEntityType.Backdrop, Settings.TmdbImageLanguage))
            : null;

        var (rating, isAdult) =
            isMovieOverride && actualSeries.LocalID != series.LocalID
                ? ContentRatingHelper.GetContentRatingAndAdult(actualSeries, resolvedTmdbEpisode as IWithContentRatings ?? tmdbMovie)
                : (context.ContentRating, context.IsAdult);

        double? episodeTmdbRating =
            resolvedTmdbEpisode?.Rating > 0 ? resolvedTmdbEpisode.Rating
            : tmdbMovie?.Rating > 0 ? tmdbMovie.Rating
            : null;
        double? episodeAnidbRating =
            episode.Rating > 0 ? episode.Rating
            : series.Rating > 0 ? series.Rating
            : null;
        double? episodeAnilistRating = isMovieOverride ? ResolveAniListRating(actualSeries) : null;
        // csharpier-ignore
        return new()
        {
            ["ratingKey"]             = episode.GetPlexRatingKey(partIndex),
            ["key"]                   = $"/metadata/{episode.GetPlexRatingKey(partIndex)}",
            ["guid"]                  = episode.GetPlexGuid(partIndex, agentScheme),
            ["type"]                  = "episode",
            ["subtype"]               = (mapped.Season < 0 && TryGetExtraSeason(mapped.Season, out var extraSeason)) ? extraSeason.Subtype : null,
            ["title"]                 = episodeTitle,
            ["originallyAvailableAt"] = episode.AirDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["thumb"]                 = thumb,
            //["art"]                 = No source for episode level background images
            ["contentRating"]         = rating,
            //["originalTitle"]       = No source for original episode titles
            ["titleSort"]             = episodeTitle,
            ["year"]                  = episode.AirDate?.Year,
            ["summary"]               = episodeSummary,
            ["isAdult"]               = isAdult,
            ["duration"]              = (int)Math.Min(int.MaxValue, episode.Runtime.TotalMilliseconds),

            ["parentRatingKey"]       = series.GetPlexRatingKey(mapped.Season),
            ["parentKey"]             = $"/metadata/{series.GetPlexRatingKey(mapped.Season)}",
            ["parentGuid"]            = series.GetPlexGuid(mapped.Season, agentScheme),
            ["parentType"]            = "season",
            ["parentTitle"]           = parentTitle,
            ["parentThumb"]           = parentThumb ?? series.GetPreferredImageUrl(ImageEntityType.Primary, Settings.TmdbImageLanguage),
            ["parentArt"]             = series.GetPreferredImageUrl(ImageEntityType.Backdrop, Settings.TmdbImageLanguage),
            ["index"]                 = mapped.Episode,

            ["grandparentRatingKey"]  = series.GetPlexRatingKey(),
            ["grandparentKey"]        = $"/metadata/{series.ID.ID}",
            ["grandparentGuid"]       = series.GetPlexGuid(agentScheme),
            ["grandparentType"]       = "show",
            ["grandparentTitle"]      = context.Titles.DisplayTitle,
            ["grandparentThumb"]      = series.GetPreferredImageUrl(ImageEntityType.Primary, Settings.TmdbImageLanguage),
            ["grandparentArt"]        = series.GetPreferredImageUrl(ImageEntityType.Backdrop, Settings.TmdbImageLanguage),
            ["parentIndex"]           = mapped.Season,

            ["Image"]                 = Settings.TmdbThumbnails ? ImageHelper.BuildSnapshotArray(episode, episodeTitle, Settings.AddEveryImage, Settings.TmdbImageLanguage) : [],
            ["Guid"]                  = BuildEpisodeXrefGuidArray(episode, resolvedTmdbEpisode, tmdbMovie, tmdbEpisodes),
            //["OriginalImage"]       = Should be able to implement this but might make more sense to leave it to Shoko
            //["Role"]                = CastHelper.GetCastAndCrew(episode, metadataService), // Large array not used by Plex clients and present in grandparent
            ["Director"]              = CastHelper.GetDirectors(episode, metadataService),
            ["Producer"]              = CastHelper.GetProducers(episode, metadataService),
            ["Writer"]                = CastHelper.GetWriters(episode, metadataService),
            ["Rating"]                = BuildRatingArray(episodeTmdbRating, episodeAnidbRating, episodeAnilistRating)
        };
    }

    #endregion

    #region Episodes List

    /// <summary>Builds a sorted list of mapped episode metadata objects for a given season.</summary>
    /// <param name="context">Series context containing file data and title information.</param>
    /// <param name="seasonNumber">Season number whose episodes should be returned.</param>
    /// <returns>An ordered list of episode metadata objects for the season.</returns>
    public List<object> BuildEpisodeList(SeriesContext context, int seasonNumber)
    {
        var items = new List<(PlexCoords Coords, int? Part, object Meta)>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? preferredOrderingId = context.PreferredOrderingId;
        bool enforceTmdb = EnforceTmdbNumbering;

        void AddIfUnique(PlexCoords coords, int? part, Dictionary<string, object?> metadata)
        {
            if (metadata.TryGetValue("ratingKey", out var ratingKeyObj) && ratingKeyObj is string ratingKey && seenKeys.Add(ratingKey))
                items.Add((coords, part, metadata));
        }

        foreach (var mapping in context.FileData.GetForSeason(seasonNumber))
        {
            // TMDB Episode Groups: One Shoko episode maps to multiple TMDB entries (bypassed when custom VFS overrides or Shoko ordering dictate coordinates).
            if (
                enforceTmdb
                && context.ShokoOrdering == null
                && mapping.Episodes.Count == 1
                && mapping.PrimaryEpisode is IShokoEpisode shokoEpisode
                && !OverrideHelper.HasCustomCoords(shokoEpisode, metadataService: metadataService)
                && shokoEpisode.GetLinkedEpisodes(MetadataSource.TMDB) is { Count: > 1 } tmdbEpisodeLinks
            )
            {
                var tmdbEpisodes = SelectPreferredTmdbOrdering(tmdbEpisodeLinks, preferredOrderingId);
                for (int episodeIndex = 0; episodeIndex < tmdbEpisodes.Count; episodeIndex++)
                {
                    var tmdbEpisode = tmdbEpisodes[episodeIndex];
                    var (season, episode) = GetOrderingCoords(tmdbEpisode, preferredOrderingId);
                    if (season != seasonNumber)
                        continue;
                    var tmdbCoords = new PlexCoords { Season = season ?? 0, Episode = episode };
                    int? effectivePart = mapping.PartIndex ?? (episodeIndex + 1); // Assign a virtual part index based on the TMDB segment order to ensure unique ratingKeys (e.g. e123p1, e123p2)
                    AddIfUnique(tmdbCoords, effectivePart, MapEpisode(shokoEpisode, tmdbCoords, context, effectivePart, tmdbEpisode));
                }
                continue;
            }

            // Joined Episodes: Multiple Shoko episodes of the same type sharing a file.
            if (mapping.Episodes.Count > 1 && mapping.Episodes.Select(episode => episode.Type).Distinct().Count() == 1)
            {
                foreach (var episode in mapping.Episodes)
                {
                    var episodeCoords = GetPlexCoordinates(episode, preferredOrderingId, metadataService: metadataService);
                    episodeCoords.Season = mapping.Coords.Season;
                    if (episodeCoords.Season != seasonNumber)
                        continue;
                    AddIfUnique(episodeCoords, mapping.PartIndex, MapEpisode(episode, episodeCoords, context, mapping.PartIndex));
                }
                continue;
            }

            // Standard or Relation-linked files: Use the PrimaryEpisode resolved by MapHelper, which filters out unwanted relations.
            AddIfUnique(mapping.Coords, mapping.PartIndex, MapEpisode(mapping.PrimaryEpisode, mapping.Coords, context, mapping.PartIndex, mapping.TmdbEpisode));
        }
        return [.. items.OrderBy(item => item.Coords.Episode).ThenBy(item => item.Part ?? 0).Select(item => item.Meta)];
    }

    #endregion
}
