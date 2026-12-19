using System.Globalization;
using System.Runtime.CompilerServices;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Video.Services;
using static ShokoRelay.Plex.PlexMapping;

namespace ShokoRelay.Plex;

/// <summary>Converts Shoko series/episode/season/movie metadata into Plex-compatible property dictionaries.</summary>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="videoService">Shoko video service.</param>
/// <param name="fileSystem">Shoko file system service.</param>
public partial class PlexMetadata(IMetadataService metadataService, ConfigProvider configProvider, IVideoService videoService, IFileSystem fileSystem)
{
    #region Series Context

    /// <summary>Cache container storing a lazily-evaluated context alongside its post-build expiration timestamp.</summary>
    /// <param name="factory">The factory delegate used to generate the series context.</param>
    private sealed class ContextCacheEntry(Func<SeriesContext> factory)
    {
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

    /// <summary>Monotonic UTC tick timestamp of the last stale context cache prune sweep.</summary>
    private long _lastCachePruneTicks;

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

    /// <summary>Cached season-level metadata and artwork resolved once per season number for a <see cref="SeriesContext"/>.</summary>
    /// <param name="ActiveSeason">The active Shoko ordering or TMDB season entry.</param>
    /// <param name="TmdbSeason">The linked TMDB season entry, if applicable.</param>
    /// <param name="UseSeasonArt">Whether season-specific artwork should be applied.</param>
    /// <param name="SeasonTitle">The resolved season display title.</param>
    /// <param name="SeasonSummary">The sanitized season overview string.</param>
    /// <param name="ThumbUrl">The resolved preferred season poster URL.</param>
    /// <param name="Posters">The resolved season poster URLs for image arrays.</param>
    public sealed record SeasonMetadataCache(ISeason? ActiveSeason, ISeason? TmdbSeason, bool UseSeasonArt, string SeasonTitle, string SeasonSummary, string? ThumbUrl, List<string>? Posters);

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
    /// <param name="PrimaryThumbUrl">Pre-resolved primary series poster URL.</param>
    /// <param name="PrimaryArtUrl">Pre-resolved primary series backdrop URL.</param>
    /// <param name="Studios">Pre-resolved studio tag array.</param>
    /// <param name="TvdbThemeUrl">Pre-resolved Plex TVDB theme music URL.</param>
    /// <param name="AniListRating">Pre-resolved AniList series rating.</param>
    /// <param name="GroupCollectionName">Pre-resolved group collection name.</param>
    public record SeriesContext(
        IShokoSeries Series,
        ISeries? TmdbSeries,
        IMovie? TmdbMovie,
        (string DisplayTitle, string SortTitle, string? OriginalTitle) Titles,
        string ContentRating,
        bool IsAdult,
        MapHelper.SeriesFileData FileData,
        string? PreferredOrderingId,
        IOrdering? ShokoOrdering = null,
        string? PrimaryThumbUrl = null,
        string? PrimaryArtUrl = null,
        TagItem[]? Studios = null,
        string? TvdbThemeUrl = null,
        double? AniListRating = null,
        string? GroupCollectionName = null
    )
    {
        /// <summary>Caches season metadata and artwork per season number within this context.</summary>
        public ConcurrentDictionary<int, SeasonMetadataCache> SeasonCache { get; } = new();

        /// <summary>Caches resolved display titles for secondary override series within this context.</summary>
        public ConcurrentDictionary<int, string> SecondarySeriesTitles { get; } = new();

        /// <summary>Caches sorted episode descriptor lists per season number for O(pageSize) pagination.</summary>
        public ConcurrentDictionary<int, List<EpisodeDescriptor>> EpisodeDescriptorCache { get; } = new();
    }

    /// <summary>Resolves a Plex-style ratingKey into a <see cref="SeriesContext"/>.</summary>
    /// <param name="ratingKey">Plex rating key representing a show, season or episode.</param>
    /// <returns>A SeriesContext containing resolved series data and mappings, or null if not found.</returns>
    public SeriesContext? GetSeriesContext(string ratingKey)
    {
        int seriesId = ExtractShokoSeriesIdFromRatingKey(ratingKey, metadataService);
        if (metadataService.GetShokoSeriesByID(seriesId) is not { } series)
            return null;

        int primaryId = OverrideHelper.GetPrimary(series.LocalID, metadataService);
        var currentSettings = Settings;

        SeriesContext CreateSeriesContext()
        {
            var primarySeries = metadataService.GetShokoSeriesByID(primaryId) ?? series;
            var tmdbSeries = primarySeries.GetLinkedSeries(MetadataSource.TMDB)?.FirstOrDefault() ?? AsTmdb(primarySeries);
            var tmdbMovie = primarySeries.GetLinkedMovies(MetadataSource.TMDB)?.FirstOrDefault() ?? primarySeries.Episodes.FirstOrDefault()?.GetLinkedMovies(MetadataSource.TMDB)?.FirstOrDefault();
            var fileData = MapHelper.GetConsolidatedSeriesFileData(primarySeries, metadataService);
            var shokoOrdering = MapHelper.GetPreferredShokoOrdering(primarySeries);
            var preferredOrderingId = shokoOrdering == null ? MapHelper.GetPreferredTmdbOrderingId(primarySeries) : null;
            var (rating, isAdult) = ContentRatingHelper.GetContentRatingAndAdult(primarySeries, tmdbMovie ?? (tmdbSeries as IWithContentRatings));
            string? primaryThumb = primarySeries.GetPreferredImageUrl(ImageEntityType.Primary, currentSettings.TmdbImageLanguage)
                ?? tmdbMovie?.GetPreferredImageUrl(ImageEntityType.Primary, currentSettings.TmdbImageLanguage);
            string? primaryArt = primarySeries.GetPreferredImageUrl(ImageEntityType.Backdrop, currentSettings.TmdbImageLanguage)
                ?? tmdbMovie?.GetPreferredImageUrl(ImageEntityType.Backdrop, currentSettings.TmdbImageLanguage);
            var studios = CastHelper.GetStudioTags(primarySeries, metadataService);
            string? tvdbThemeUrl = currentSettings.PlexThemeMusic ? PlexHelper.GetTvdbThemeUrl(tmdbSeries) : null;
            double? anilistRating = ResolveAniListRating(primarySeries);
            string? groupCollectionName = primarySeries.TopLevelGroupID > 0 ? GetGroupCollectionName(primarySeries.TopLevelGroupID) : null;
            return new SeriesContext(
                primarySeries,
                tmdbSeries,
                tmdbMovie,
                TextHelper.ResolveFullSeriesTitles(primarySeries, tmdbMovie),
                rating ?? "",
                isAdult,
                fileData,
                preferredOrderingId,
                shokoOrdering,
                primaryThumb,
                primaryArt,
                studios,
                tvdbThemeUrl,
                anilistRating,
                groupCollectionName
            );
        }

        var cache = _contextCaches.GetOrCreateValue(currentSettings);
        long now = DateTime.UtcNow.Ticks;

        // Purge stale cache entries at most once every 15 seconds to avoid full dictionary scans on every request
        if (cache.Count > 50 && now - Volatile.Read(ref _lastCachePruneTicks) > TimeSpan.FromSeconds(15).Ticks)
        {
            Volatile.Write(ref _lastCachePruneTicks, now);
            foreach (var entry in cache)
                if (entry.Value.ExpirationTicks < now)
                    cache.TryRemove(entry.Key, out _);
        }

        var cached = cache.GetOrAdd(primaryId, _ => new ContextCacheEntry(CreateSeriesContext));

        if (cached.ExpirationTicks < now)
            lock (_cacheLock)
                if (cache.TryGetValue(primaryId, out var fresh) && fresh.ExpirationTicks >= now)
                    cached = fresh;
                else
                    cache[primaryId] = cached = new ContextCacheEntry(CreateSeriesContext);

        var context = cached.LazyContext.Value;
        cached.ExpirationTicks = DateTime.UtcNow.Ticks + TimeSpan.FromMinutes(1).Ticks;
        return context;
    }

    #endregion

    #region Collections

    /// <summary>Builds a Plex-compatible metadata dictionary for a Shoko group collection.</summary>
    /// <param name="group">The Shoko group.</param>
    /// <param name="primarySeries">The series providing the artwork.</param>
    /// <param name="nfoData">Optional parsed <c>.nfo</c> metadata overrides for the collection.</param>
    /// <returns>A dictionary of Plex metadata properties.</returns>
    public Dictionary<string, object?> MapCollection(IShokoGroup group, ISeries primarySeries, PlexHelper.CollectionNfoData? nfoData = null)
    {
        string title = nfoData?.Title ?? TextHelper.ResolveCollectionTitle(group, primarySeries) ?? $"Group {group.LocalID}";
        string titleSort = TextHelper.FormatNfoSortTitle(nfoData?.Title) ?? TextHelper.ResolveCollectionSortTitle(group, primarySeries, title);
        string agentScheme = configProvider.GetEffectiveAgentScheme();
        // csharpier-ignore
        return new()
        {
            ["ratingKey"]             = GetCollectionPlexRatingKey(group),
            ["guid"]                  = GetCollectionPlexGuid(group, agentScheme),
            ["key"]                   = $"/collections/{group.LocalID}",
            ["type"]                  = "collection",
            ["subtype"]               = "show",
            ["title"]                 = title,
            ["thumb"]                 = GetCollectionImageUrl(group, primarySeries, ImageEntityType.Primary, Settings.TmdbImageLanguage),
            ["art"]                   = GetCollectionImageUrl(group, primarySeries, ImageEntityType.Backdrop, Settings.TmdbImageLanguage),
            ["contentRating"]         = nfoData?.ContentRating ?? ContentRatingHelper.GetCollectionContentRating(group),
            ["titleSort"]             = titleSort,
            ["summary"]               = nfoData?.Summary ?? TextHelper.ResolveCollectionDescription(group, primarySeries),
            ["Image"]                 = GenerateCollectionImageArray(group, primarySeries, title, Settings.AddEveryImage, Settings.TmdbImageLanguage), // This is not part of Plex's OpenAPI spec and is a placeholder
        };
    }

    /// <summary>Returns the collection name for a series based on its top-level Shoko group.</summary>
    /// <remarks>Counts distinct primary series with active videos so VFS Overrides and solo groups never emit single-item collections while preserving cross-library collections.</remarks>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="context">Optional pre-resolved series context to reuse cached file mappings and titles.</param>
    /// <param name="isMovie">Whether the target library is a standalone movie library.</param>
    /// <returns>The group's resolved title, or null if no collection applies.</returns>
    public string? GetCollectionName(ISeries series, SeriesContext? context = null, bool isMovie = false) =>
        series is IShokoSeries { TopLevelGroupID: > 0 } shokoSeries && (context != null ? context.GroupCollectionName : GetGroupCollectionName(shokoSeries.TopLevelGroupID)) is { } groupTitle ? groupTitle
        // Standalone Multi-Part Movie fallback: In standalone Movie libraries, group multi-part movie entries into a collection named after the series display title
        : isMovie && series is IShokoSeries movieSeries ? GetStandaloneMovieCollectionName(movieSeries, context)
        : null;

    /// <summary>Resolves the collection name for a Shoko top-level group when more than one primary series with active videos is present.</summary>
    /// <param name="topLevelGroupId">The Shoko top-level group ID.</param>
    /// <param name="applyNfoOverride">When <c>true</c>, replaces the Shoko group title with any matching collection <c>.nfo</c> <c>&lt;title&gt;</c> override.</param>
    /// <returns>The resolved group collection title, or <c>null</c> when the group has at most one active primary series.</returns>
    public string? GetGroupCollectionName(int topLevelGroupId, bool applyNfoOverride = true)
    {
        if (topLevelGroupId <= 0 || metadataService.GetShokoGroupByID(topLevelGroupId) is not { } group)
            return null;

        var groupSeries = group.AllSeries;
        if (groupSeries.Count <= 1)
            return null;

        var primaryIds = new HashSet<int>();
        foreach (var member in groupSeries)
            if (member.Videos.Any(video => !video.IsIgnored) && primaryIds.Add(OverrideHelper.GetPrimary(member.LocalID, metadataService)) && primaryIds.Count > 1)
            {
                return TextHelper.ResolveCollectionTitle(group) is not { Length: > 0 } title ? null
                    : applyNfoOverride
                    && TextHelper.ResolvePrimarySeries(group) is { } primarySeries
                    && PlexHelper.LoadCollectionNfo(primarySeries, title, topLevelGroupId, metadataService, VfsShared.GetManagedFolderPaths(videoService), fileSystem).Data?.Title is { Length: > 0 } nfoTitle
                        ? nfoTitle
                    : title;
            }

        return null;
    }

    /// <summary>Resolves the fallback collection name for a standalone multi-part movie series in a Movie library.</summary>
    /// <param name="movieSeries">The movie series metadata.</param>
    /// <param name="context">Optional pre-resolved series context.</param>
    /// <param name="applyNfoOverride">When <c>true</c>, replaces the series display title with any matching collection <c>.nfo</c> <c>&lt;title&gt;</c> override.</param>
    /// <returns>The display title if the movie has multiple main episodes; otherwise, <c>null</c>.</returns>
    public string? GetStandaloneMovieCollectionName(IShokoSeries movieSeries, SeriesContext? context = null, bool applyNfoOverride = true)
    {
        if (
            !MapHelper.IsMovie(movieSeries)
            || !(context?.FileData ?? MapHelper.GetSeriesFileData(movieSeries, metadataService))
                .Mappings.Where(static mapping => mapping.PrimaryEpisode.Type == EpisodeType.Episode)
                .Select(static mapping => mapping.PrimaryEpisode.ID)
                .Distinct()
                .Skip(1)
                .Any()
        )
            return null;

        string? title = context?.Titles.DisplayTitle ?? movieSeries.GetDisplayTitle();
        return
            applyNfoOverride
            && !string.IsNullOrWhiteSpace(title)
            && PlexHelper.LoadCollectionNfo(movieSeries, title, 0, metadataService, VfsShared.GetManagedFolderPaths(videoService), fileSystem).Data?.Title is { Length: > 0 } nfoTitle
            ? nfoTitle
            : title;
    }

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
        var settings = Settings;
        string agentScheme = configProvider.GetEffectiveAgentScheme();

        static int? AverageEpisodeRuntimeMs(IEnumerable<IEpisode> source)
        {
            var runtimes = source.Where(episode => episode.Runtime > TimeSpan.Zero).Select(episode => episode.Runtime.TotalMilliseconds).ToList();
            return runtimes.Count > 0 ? (int)Math.Min(int.MaxValue, Math.Round(runtimes.Average())) : null;
        }

        int? duration = (series.Episodes is { Count: > 0 } episodes ? AverageEpisodeRuntimeMs(episodes.Where(episode => episode.Type == EpisodeType.Episode)) ?? AverageEpisodeRuntimeMs(episodes) : null)
            ?? (tmdbMovie?.Runtime.HasValue == true ? (int?)Math.Min(int.MaxValue, tmdbMovie.Runtime.Value.TotalMilliseconds) : null);
        var studios = context.Studios ?? CastHelper.GetStudioTags(series, metadataService);
        var (directors, producers, writers) = CastHelper.GetCrewByRole(series, metadataService);
        double? tmdbRating =
            tmdbSeries?.Rating > 0 ? tmdbSeries.Rating
            : tmdbMovie?.Rating > 0 ? tmdbMovie.Rating
            : null;
        double? anidbRating = series.Rating > 0 ? series.Rating : (series.Episodes.FirstOrDefault() is { Rating: > 0 } episode ? episode.Rating : null);
        // csharpier-ignore
        return new()
        {
            ["ratingKey"]             = series.ID.ID,
            ["key"]                   = $"/metadata/{series.ID.ID}/children",
            ["guid"]                  = series.GetPlexGuid(agentScheme),
            ["type"]                  = "show",
            ["title"]                 = context.Titles.DisplayTitle,
            ["originallyAvailableAt"] = series.AirDate?.ToDateOnly().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? tmdbMovie?.ReleaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["thumb"]                 = context.PrimaryThumbUrl,
            ["art"]                   = context.PrimaryArtUrl,
            ["contentRating"]         = context.ContentRating,
            ["originalTitle"]         = context.Titles.OriginalTitle,
            ["titleSort"]             = context.Titles.SortTitle,
            ["year"]                  = series.AirDate?.Year ?? tmdbMovie?.ReleaseDate?.Year,
            ["summary"]               = TextHelper.GetSanitizedDescription(series, tmdbMovie, tmdbSeries),
            ["isAdult"]               = context.IsAdult,
            ["duration"]              = duration,
            //["tagline"]             = TMDB has this but it is not exposed
            ["studio"]                = studios.FirstOrDefault()?.Tag,
            ["theme"]                 = context.TvdbThemeUrl,

            ["Image"]                 = ImageHelper.GenerateImageArray(series, context.Titles.DisplayTitle, settings.AddEveryImage, settings.TmdbImageLanguage),
            //["OriginalImage"]       = Should be able to implement this but might make more sense to leave it to Shoko
            ["Genre"]                 = TagHelper.GetFilteredTags(series, tmdbSeries ?? (IWithTags?)tmdbMovie, metadataService),
            ["Guid"]                  = BuildXrefGuidArray(series, tmdbSeries, tmdbMovie),
            ["Country"]               = BuildCountryArray(series, tmdbSeries, tmdbMovie),
            ["Role"]                  = CastHelper.GetCastAndCrew(series, metadataService, tmdbSeries),
            ["Director"]              = directors,
            ["Producer"]              = producers,
            ["Writer"]                = writers,
            ["Similar"]               = BuildSimilarArray(series, agentScheme),
            ["Studio"]                = studios,
            ["Collection"]            = GetCollectionName(series, context) is string collectionName ? new[] { new { tag = collectionName } } : null,
            ["Network"]               = BuildNetworkArray(tmdbSeries),
            ["Rating"]                = BuildRatingArray(tmdbRating, anidbRating, context.AniListRating),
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
        var settings = Settings;
        string movieScheme = configProvider.GetEffectiveAgentScheme(isMovie: true);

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
        string title = ResolveMovieTitle(episode, series, tmdbMovie, isStandaloneMovie: true, seriesTitle: movieDisplayTitle, isMultiEpisodeFile: isMultiEpisodeMovie);
        string baseMovieSort = (!isMultiEpisodeMovie ? TextHelper.GetManualSortTitle(episode) : null)
            ?? TextHelper.GetManualSortTitle(series)
            ?? (settings.UseShokoSortTitles ? TextHelper.FormatShokoSortTitle(title) : title);
        string movieTitleSort = TextHelper.AppendAltSortTitle(baseMovieSort, title, movieOriginalTitle);
        string? originallyAvailableAt = episode.AirDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            ?? tmdbMovie?.ReleaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            ?? series.AirDate?.ToDateOnly().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var (rating, isAdult) =
            episodeTmdbMovie != null && episodeTmdbMovie.ID != context.TmdbMovie?.ID ? ContentRatingHelper.GetContentRatingAndAdult(series, episodeTmdbMovie) : (context.ContentRating, context.IsAdult);
        var studios = context.Studios ?? CastHelper.GetStudioTags(series, metadataService);
        var (directors, producers, writers) = CastHelper.GetCrewByRole(series, metadataService);

        var imagesArray = GenerateMovieImageArray(series, tmdbMovie, episode.EpisodeNumber, title, settings.AddEveryImage, settings.TmdbImageLanguage, out string? thumbUrl);
        string? artUrl =
            tmdbMovie == null || tmdbMovie.ID == context.TmdbMovie?.ID
                ? context.PrimaryArtUrl
                : (series.GetPreferredImageUrl(ImageEntityType.Backdrop, settings.TmdbImageLanguage) ?? tmdbMovie.GetPreferredImageUrl(ImageEntityType.Backdrop, settings.TmdbImageLanguage));
        double? movieTmdbRating =
            tmdbMovie?.Rating > 0 ? tmdbMovie.Rating
            : (episode as IShokoEpisode)?.GetLinkedEpisodes(MetadataSource.TMDB)?.FirstOrDefault() is { Rating: > 0 } linkedTmdbEpisode ? linkedTmdbEpisode.Rating
            : tmdbSeries?.Rating > 0 ? tmdbSeries.Rating
            : null;
        double? movieAnidbRating = episode.Rating > 0 ? episode.Rating : series.Rating;
        string movieRatingKey = GetMoviePlexRatingKey(episode);
        // csharpier-ignore
        return new()
        {
            ["ratingKey"]             = movieRatingKey,
            ["key"]                   = $"/metadata/{movieRatingKey}",
            ["guid"]                  = episode.GetPlexMovieGuid(movieScheme),
            ["type"]                  = "movie",
            ["title"]                 = title,
            ["originallyAvailableAt"] = originallyAvailableAt,
            ["thumb"]                 = thumbUrl,
            ["art"]                   = artUrl,
            ["contentRating"]         = rating,
            ["originalTitle"]         = movieOriginalTitle,
            ["titleSort"]             = movieTitleSort,
            ["year"]                  = episode.AirDate?.Year ?? tmdbMovie?.ReleaseDate?.Year ?? series.AirDate?.Year,
            ["summary"]               = isMultiEpisodeMovie ? TextHelper.GetSanitizedDescription(series, tmdbMovie, tmdbSeries) : TextHelper.GetSanitizedDescription(episode, series, tmdbMovie, tmdbSeries),
            ["isAdult"]               = isAdult,
            ["duration"]              = isMultiEpisodeMovie ? (int)Math.Min(int.MaxValue, fileMainEpisodes.Sum(mainEpisode => mainEpisode.Runtime.TotalMilliseconds)) : (int)Math.Min(int.MaxValue, episode.Runtime.TotalMilliseconds),
            //["tagline"]             = TMDB has this but it is not exposed
            ["studio"]                = studios.FirstOrDefault()?.Tag,
            ["theme"]                 = context.TvdbThemeUrl,

            ["Image"]                 = imagesArray,
            //["OriginalImage"]       = Should be able to implement this but might make more sense to leave it to Shoko
            ["Genre"]                 = TagHelper.GetFilteredTags(series, tmdbMovie ?? (IWithTags?)tmdbSeries, metadataService),
            ["Guid"]                  = BuildXrefGuidArray(series, tmdbSeries, tmdbMovie, episode),
            ["Country"]               = BuildCountryArray(series, tmdbSeries, tmdbMovie),
            ["Role"]                  = CastHelper.GetCastAndCrew(series, metadataService, tmdbSeries),
            ["Director"]              = directors,
            ["Producer"]              = producers,
            ["Writer"]                = writers,
            ["Similar"]               = BuildSimilarArray(series, isMovie: true, movieScheme: movieScheme),
            ["Studio"]                = studios,
            ["Collection"]            = GetCollectionName(series, context, isMovie: true) is string collectionName ? new[] { new { tag = collectionName } } : null,
            ["Rating"]                = BuildRatingArray(movieTmdbRating, movieAnidbRating, context.AniListRating)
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
        var settings = Settings;
        string agentScheme = configProvider.GetEffectiveAgentScheme();
        var seasonCache = GetOrResolveSeasonCache(context, seasonNumber);
        var seasonDate = context.FileData.GetForSeason(seasonNumber).SelectMany(mapping => mapping.Episodes).Where(episode => episode.AirDate.HasValue).Min(episode => episode.AirDate);
        string seasonRatingKey = GetSeasonPlexRatingKey(series, seasonNumber);
        // csharpier-ignore
        return new()
        {
            ["ratingKey"]             = seasonRatingKey,
            ["key"]                   = $"/metadata/{seasonRatingKey}/children",
            ["guid"]                  = GetSeasonPlexGuid(series, seasonNumber, agentScheme),
            ["type"]                  = "season",
            ["title"]                 = seasonCache.SeasonTitle,
            ["originallyAvailableAt"] = seasonDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["thumb"]                 = seasonCache.ThumbUrl ?? context.PrimaryThumbUrl,
            ["contentRating"]         = context.ContentRating,
            //['originalTitle']       = No source for original season titles
            ["titleSort"]             = seasonCache.SeasonTitle,
            ["year"]                  = seasonDate?.Year,
            ["summary"]               = seasonCache.SeasonSummary,
            ["isAdult"]               = context.IsAdult,

            ["parentRatingKey"]       = series.ID.ID,
            ["parentKey"]             = $"/metadata/{series.ID.ID}",
            ["parentGuid"]            = series.GetPlexGuid(agentScheme),
            ["parentType"]            = "show",
            ["parentTitle"]           = context.Titles.DisplayTitle,
            ["parentThumb"]           = context.PrimaryThumbUrl,
            ["parentArt"]             = context.PrimaryArtUrl,
            ["index"]                 = seasonNumber,

            // Force addEveryImage to true if TMDB season posters are present, otherwise fallback to the configuration. (Remove this once Shoko's WebUI supports selecting the preferred poster)
            ["Image"]                 = BuildCoverPosterArray(series, seasonCache.SeasonTitle, seasonCache.Posters is { Count: > 0 } || settings.AddEveryImage, settings.TmdbImageLanguage, seasonCache.Posters),
            ["Guid"]                  = BuildSeasonXrefGuidArray(seasonCache.TmdbSeason),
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
        var settings = Settings;
        string agentScheme = configProvider.GetEffectiveAgentScheme();
        var actualSeries = (episode as IShokoEpisode)?.Series ?? series;

        var tmdbEpisodes = (episode as IShokoEpisode)?.GetLinkedEpisodes(MetadataSource.TMDB);
        var resolvedTmdbEpisode = tmdbEpisode ?? tmdbEpisodes?.FirstOrDefault() ?? AsTmdb(episode);
        var tmdbMovie = (episode as IShokoEpisode)?.GetLinkedMovies(MetadataSource.TMDB)?.FirstOrDefault() ?? actualSeries.GetLinkedMovies(MetadataSource.TMDB)?.FirstOrDefault();

        bool isMovieOverride = episode.Type == EpisodeType.Episode && (tmdbMovie != null || actualSeries.Type == AnimeType.Movie);

        string? inheritedTitle = actualSeries.LocalID == series.LocalID && (tmdbMovie == null || tmdbMovie.ID == context.TmdbMovie?.ID) ? context.Titles.DisplayTitle : null;
        string resolvedActualTitle = inheritedTitle ?? context.SecondarySeriesTitles.GetOrAdd(actualSeries.LocalID, _ => actualSeries.GetDisplayTitle() ?? context.Titles.DisplayTitle);
        string episodeTitle = isMovieOverride
            ? ResolveMovieTitle(episode, actualSeries, tmdbMovie, seriesTitle: inheritedTitle)
            : TextHelper.ResolveEpisodeTitle(episode, resolvedActualTitle, resolvedTmdbEpisode, metadataService);

        string episodeSummary =
            settings.TmdbEpGroupNames && tmdbEpisode != null
                ? (
                    isMovieOverride
                        ? TextHelper.GetSanitizedDescription(tmdbEpisode, episode, tmdbMovie, actualSeries, resolvedTmdbEpisode)
                        : TextHelper.GetSanitizedDescription(tmdbEpisode, episode, resolvedTmdbEpisode)
                )
                : (isMovieOverride ? TextHelper.GetSanitizedDescription(episode, tmdbMovie, actualSeries, resolvedTmdbEpisode) : TextHelper.GetSanitizedDescription(episode, resolvedTmdbEpisode));

        var seasonCache = GetOrResolveSeasonCache(context, mapped.Season);

        string? thumb = settings.TmdbThumbnails
            ? (episode.GetPreferredImageUrl(ImageEntityType.Backdrop, settings.TmdbImageLanguage) ?? tmdbMovie?.GetPreferredImageUrl(ImageEntityType.Backdrop, settings.TmdbImageLanguage))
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
        double? episodeAnilistRating = isMovieOverride ? (actualSeries.LocalID == series.LocalID ? context.AniListRating : ResolveAniListRating(actualSeries)) : null;
        var (directors, producers, writers) = CastHelper.GetCrewByRole(episode, metadataService);
        string episodeRatingKey = GetEpisodePlexRatingKey(episode, partIndex);
        string seasonRatingKey = GetSeasonPlexRatingKey(series, mapped.Season);
        // csharpier-ignore
        return new()
        {
            ["ratingKey"]             = episodeRatingKey,
            ["key"]                   = $"/metadata/{episodeRatingKey}",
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

            ["parentRatingKey"]       = seasonRatingKey,
            ["parentKey"]             = $"/metadata/{seasonRatingKey}",
            ["parentGuid"]            = GetSeasonPlexGuid(series, mapped.Season, agentScheme),
            ["parentType"]            = "season",
            ["parentTitle"]           = seasonCache.SeasonTitle,
            ["parentThumb"]           = seasonCache.ThumbUrl ?? context.PrimaryThumbUrl,
            ["parentArt"]             = context.PrimaryArtUrl,
            ["index"]                 = mapped.Episode,

            ["grandparentRatingKey"]  = series.ID.ID,
            ["grandparentKey"]        = $"/metadata/{series.ID.ID}",
            ["grandparentGuid"]       = series.GetPlexGuid(agentScheme),
            ["grandparentType"]       = "show",
            ["grandparentTitle"]      = context.Titles.DisplayTitle,
            ["grandparentThumb"]      = context.PrimaryThumbUrl,
            ["grandparentArt"]        = context.PrimaryArtUrl,
            ["parentIndex"]           = mapped.Season,

            ["Image"]                 = settings.TmdbThumbnails ? BuildSnapshotArray(episode, episodeTitle, settings.AddEveryImage, settings.TmdbImageLanguage) : [],
            ["Guid"]                  = BuildEpisodeXrefGuidArray(episode, resolvedTmdbEpisode, tmdbMovie, tmdbEpisodes),
            //["OriginalImage"]       = Should be able to implement this but might make more sense to leave it to Shoko
            //["Role"]                = CastHelper.GetCastAndCrew(episode, metadataService), // Large array not used by Plex clients and present in grandparent
            ["Director"]              = directors,
            ["Producer"]              = producers,
            ["Writer"]                = writers,
            ["Rating"]                = BuildRatingArray(episodeTmdbRating, episodeAnidbRating, episodeAnilistRating)
        };
    }

    #endregion

    #region Episodes List

    /// <summary>Lightweight pre-slice descriptor for a mapped episode prior to constructing its full metadata dictionary.</summary>
    /// <param name="Coords">The resolved Plex season and episode coordinates.</param>
    /// <param name="Part">Optional multi-part file index.</param>
    /// <param name="RatingKey">The Plex rating key used for deduplication.</param>
    /// <param name="Episode">The Shoko episode metadata.</param>
    /// <param name="TmdbEpisode">Optional TMDB episode metadata override.</param>
    public sealed record EpisodeDescriptor(PlexCoords Coords, int? Part, string RatingKey, IEpisode Episode, IEpisode? TmdbEpisode);

    /// <summary>Builds only the Plex image array for a series without evaluating cast, crew, tags, ratings, or summaries.</summary>
    /// <param name="context">The resolved series context.</param>
    /// <returns>An array of series image metadata objects.</returns>
    public object[] MapSeriesImages(SeriesContext context) => ImageHelper.GenerateImageArray(context.Series, context.Titles.DisplayTitle, Settings.AddEveryImage, Settings.TmdbImageLanguage);

    /// <summary>Builds only the Plex image array for a standalone movie without evaluating cast, crew, tags, ratings, or summaries.</summary>
    /// <param name="episode">The movie episode metadata.</param>
    /// <param name="context">The resolved series context.</param>
    /// <param name="episodeTmdbMovie">Optional episode-specific TMDB movie metadata override.</param>
    /// <returns>An array of movie image metadata objects.</returns>
    public object[] MapMovieImages(IEpisode episode, SeriesContext context, IMovie? episodeTmdbMovie = null)
    {
        var tmdbMovie = episodeTmdbMovie ?? context.TmdbMovie;
        var (movieDisplayTitle, _, _) = tmdbMovie != null && tmdbMovie.ID != context.TmdbMovie?.ID ? TextHelper.ResolveFullSeriesTitles(context.Series, tmdbMovie) : context.Titles;
        string title = ResolveMovieTitle(episode, context.Series, tmdbMovie, isStandaloneMovie: true, seriesTitle: movieDisplayTitle);
        return GenerateMovieImageArray(context.Series, tmdbMovie, episode.EpisodeNumber, title, Settings.AddEveryImage, Settings.TmdbImageLanguage, out _);
    }

    /// <summary>Builds only the Plex image array for a season without resolving air dates or full season dictionaries.</summary>
    /// <param name="context">The resolved series context.</param>
    /// <param name="seasonNumber">The season index.</param>
    /// <returns>An array of season poster metadata objects.</returns>
    public object[] MapSeasonImages(SeriesContext context, int seasonNumber)
    {
        var seasonCache = GetOrResolveSeasonCache(context, seasonNumber);
        return BuildCoverPosterArray(context.Series, seasonCache.SeasonTitle, seasonCache.Posters is { Count: > 0 } || Settings.AddEveryImage, Settings.TmdbImageLanguage, seasonCache.Posters);
    }

    /// <summary>Builds only the Plex snapshot array for an episode, returning empty immediately when <see cref="RelayConfig.TmdbThumbnails"/> is disabled.</summary>
    /// <param name="episode">The episode metadata.</param>
    /// <param name="context">The resolved series context.</param>
    /// <param name="tmdbEpisode">Optional TMDB episode metadata override.</param>
    /// <returns>An array of episode snapshot image objects.</returns>
    public object[] MapEpisodeImages(IEpisode episode, SeriesContext context, IEpisode? tmdbEpisode = null)
    {
        if (!Settings.TmdbThumbnails)
            return [];

        var actualSeries = (episode as IShokoEpisode)?.Series ?? context.Series;
        var resolvedTmdbEpisode = tmdbEpisode ?? (episode as IShokoEpisode)?.GetLinkedEpisodes(MetadataSource.TMDB)?.FirstOrDefault() ?? AsTmdb(episode);
        var tmdbMovie = (episode as IShokoEpisode)?.GetLinkedMovies(MetadataSource.TMDB)?.FirstOrDefault() ?? actualSeries.GetLinkedMovies(MetadataSource.TMDB)?.FirstOrDefault();
        bool isMovieOverride = episode.Type == EpisodeType.Episode && (tmdbMovie != null || actualSeries.Type == AnimeType.Movie);
        string? inheritedTitle = actualSeries.LocalID == context.Series.LocalID && (tmdbMovie == null || tmdbMovie.ID == context.TmdbMovie?.ID) ? context.Titles.DisplayTitle : null;
        string resolvedActualTitle = inheritedTitle ?? context.SecondarySeriesTitles.GetOrAdd(actualSeries.LocalID, _ => actualSeries.GetDisplayTitle() ?? context.Titles.DisplayTitle);
        string episodeTitle = isMovieOverride
            ? ResolveMovieTitle(episode, actualSeries, tmdbMovie, seriesTitle: inheritedTitle)
            : TextHelper.ResolveEpisodeTitle(episode, resolvedActualTitle, resolvedTmdbEpisode, metadataService);
        return BuildSnapshotArray(episode, episodeTitle, Settings.AddEveryImage, Settings.TmdbImageLanguage);
    }

    /// <summary>Builds a sorted list of mapped episode metadata objects for a given season.</summary>
    /// <param name="context">Series context containing file data and title information.</param>
    /// <param name="seasonNumber">Season number whose episodes should be returned.</param>
    /// <returns>An ordered list of episode metadata objects for the season.</returns>
    public List<object> BuildEpisodeList(SeriesContext context, int seasonNumber) =>
        [.. GetOrBuildEpisodeDescriptors(context, seasonNumber).Select(descriptor => (object)MapEpisode(descriptor.Episode, descriptor.Coords, context, descriptor.Part, descriptor.TmdbEpisode))];

    /// <summary>Slices sorted episode descriptors across one or more seasons before mapping full episode metadata dictionaries.</summary>
    /// <param name="context">Series context containing file data and title information.</param>
    /// <param name="seasonNumbers">Ordered season numbers to enumerate.</param>
    /// <param name="start">Zero-based start offset for paging.</param>
    /// <param name="size">Maximum number of items to map for the page.</param>
    /// <param name="totalCount">Outputs the total unpaged episode count across all supplied seasons.</param>
    /// <returns>The mapped episode metadata objects for the requested page slice.</returns>
    public List<object> GetPagedEpisodeList(SeriesContext context, IEnumerable<int> seasonNumbers, int start, int size, out int totalCount)
    {
        var descriptors = seasonNumbers.SelectMany(season => GetOrBuildEpisodeDescriptors(context, season)).ToList();
        totalCount = descriptors.Count;
        return [.. descriptors.Skip(start).Take(size).Select(descriptor => (object)MapEpisode(descriptor.Episode, descriptor.Coords, context, descriptor.Part, descriptor.TmdbEpisode))];
    }

    /// <summary>Returns cached sorted episode descriptors for a season, building them once per <see cref="SeriesContext"/> lifetime.</summary>
    /// <param name="context">Series context containing file data and descriptor cache.</param>
    /// <param name="seasonNumber">Target season number.</param>
    /// <returns>The cached sorted list of <see cref="EpisodeDescriptor"/> records.</returns>
    private List<EpisodeDescriptor> GetOrBuildEpisodeDescriptors(SeriesContext context, int seasonNumber) =>
        context.EpisodeDescriptorCache.GetOrAdd(seasonNumber, season => GetEpisodeDescriptors(context, season));

    /// <summary>Resolves and caches season metadata, titles, summaries, and poster URLs on <paramref name="context"/>.</summary>
    /// <param name="context">The active series context.</param>
    /// <param name="seasonNumber">The target season index.</param>
    /// <returns>The cached <see cref="SeasonMetadataCache"/>.</returns>
    private SeasonMetadataCache GetOrResolveSeasonCache(SeriesContext context, int seasonNumber) => context.SeasonCache.GetOrAdd(seasonNumber, number =>
        {
            var settings = Settings;
            var (activeSeason, tmdbSeason, useSeasonArt) = ResolveActiveSeason(context, number);
            string seasonTitle = activeSeason != null && TextHelper.GetTitleByLanguage(activeSeason, settings.TmdbSeasonTitleLanguage) is { Length: > 0 } resolvedTitle ? resolvedTitle : GetSeasonFolder(number);
            string seasonSummary = activeSeason != null ? TextHelper.GetSanitizedDescription(activeSeason) : string.Empty;
            List<string>? posters =
                activeSeason != null && useSeasonArt
                    ?
                    [
                        .. ImageHelper
                            .FilterImagesByLanguage(activeSeason.GetAvailableImages(ImageEntityType.Primary), settings.TmdbImageLanguage, true)
                            .Select(static image => ImageHelper.GetImageUrl(image, forceRemote: true)),
                    ]
                    : null;
            string? thumb = activeSeason != null && useSeasonArt ? activeSeason.GetPreferredImageUrl(ImageEntityType.Primary, settings.TmdbImageLanguage) : null;
            return new SeasonMetadataCache(activeSeason, tmdbSeason, useSeasonArt, seasonTitle, seasonSummary, thumb, posters);
        });

    /// <summary>Collects, deduplicates, and sorts lightweight episode descriptors for a single season without constructing metadata dictionaries.</summary>
    /// <param name="context">Series context containing file data and ordering metadata.</param>
    /// <param name="seasonNumber">Season number whose episodes should be enumerated.</param>
    /// <returns>An ordered list of <see cref="EpisodeDescriptor"/> records.</returns>
    private List<EpisodeDescriptor> GetEpisodeDescriptors(SeriesContext context, int seasonNumber)
    {
        var items = new List<EpisodeDescriptor>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? preferredOrderingId = context.PreferredOrderingId;
        bool enforceTmdb = EnforceTmdbNumbering;

        void AddIfUnique(PlexCoords coords, int? part, IEpisode episode, IEpisode? tmdbEpisode = null)
        {
            string ratingKey = GetEpisodePlexRatingKey(episode, part);
            if (seenKeys.Add(ratingKey))
                items.Add(new EpisodeDescriptor(coords, part, ratingKey, episode, tmdbEpisode));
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
                    AddIfUnique(tmdbCoords, effectivePart, shokoEpisode, tmdbEpisode);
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
                    AddIfUnique(episodeCoords, mapping.PartIndex, episode);
                }
                continue;
            }

            // Standard or Relation-linked files: Use the PrimaryEpisode resolved by MapHelper, which filters out unwanted relations.
            AddIfUnique(mapping.Coords, mapping.PartIndex, mapping.PrimaryEpisode, mapping.TmdbEpisode);
        }

        return [.. items.OrderBy(item => item.Coords.Episode).ThenBy(item => item.Part ?? 0)];
    }

    #endregion
}
