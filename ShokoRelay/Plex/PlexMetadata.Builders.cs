using System.Globalization;
using Shoko.Abstractions.Metadata.Containers;

namespace ShokoRelay.Plex;

public partial class PlexMetadata
{
    #region Key & Array Builders

    /// <summary>Builds an array of external cross-reference GUIDs across all sources available in Shoko for a series or movie.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="tmdbSeries">The TMDB series metadata object.</param>
    /// <param name="tmdbMovie">The optional TMDB movie metadata override.</param>
    /// <param name="movieEpisode">Optional movie episode used to emit an AniDB episode GUID instead of the series GUID.</param>
    /// <returns>An array of objects containing external IDs.</returns>
    private object[] BuildXrefGuidArray(IShokoSeries series, ISeries? tmdbSeries = null, IMovie? tmdbMovie = null, IEpisode? movieEpisode = null)
    {
        var guids = new List<string?>();

        void AddSeriesAndMalGuids()
        {
            foreach (var linkedSeries in series.LinkedSeries)
                AddLinkedEntityGuids(guids, linkedSeries);
            foreach (int malId in series.AnidbAnime?.MalIDs ?? [])
                if (malId > 0)
                    guids.Add($"mal://{malId}");
            AddCrossSourceGuids(guids, series);
        }

        if (movieEpisode is IShokoEpisode shokoMovieEpisode)
        {
            var resolvedMovie = tmdbMovie ?? shokoMovieEpisode.GetLinkedMovies(MetadataSource.TMDB).FirstOrDefault() ?? series.GetLinkedMovies(MetadataSource.TMDB).FirstOrDefault();
            if (resolvedMovie != null)
            {
                guids.Add($"tmdb://{resolvedMovie.ID.ID}");
                guids.Add(resolvedMovie.GetCrossSourceID("imdb", MetadataEntityType.Movie) is { } imdbId ? $"imdb://{imdbId}" : null);
                guids.Add(resolvedMovie.GetCrossSourceID("tvdb", MetadataEntityType.Movie) is { } movieTvdbId ? $"tvdb://{movieTvdbId}" : null);
                AddCrossSourceGuids(guids, resolvedMovie);
            }

            foreach (var linkedMovie in shokoMovieEpisode.LinkedMovies)
                AddLinkedEntityGuids(guids, linkedMovie);

            if (shokoMovieEpisode.AnidbEpisodeID > 0)
                guids.Add($"anidb://{shokoMovieEpisode.AnidbEpisodeID}");

            AddCrossSourceGuids(guids, shokoMovieEpisode);

            // Include series-level linked IDs (e.g. AniList/MAL) when the series represents a single standalone movie
            if (!series.Episodes.Where(episode => episode.Type == EpisodeType.Episode).Skip(1).Any())
                AddSeriesAndMalGuids();
        }
        else
        {
            var resolvedMovie = tmdbMovie ?? series.GetLinkedMovies(MetadataSource.TMDB)?.FirstOrDefault();
            if (resolvedMovie != null)
            {
                guids.Add($"tmdb://{resolvedMovie.ID.ID}");
                guids.Add(resolvedMovie.GetCrossSourceID("imdb", MetadataEntityType.Movie) is { } imdbId ? $"imdb://{imdbId}" : null);
                AddCrossSourceGuids(guids, resolvedMovie);
            }
            if (tmdbSeries != null)
            {
                guids.Add($"tmdb://{tmdbSeries.ID.ID}");
                guids.Add(tmdbSeries.GetCrossSourceID("tvdb", MetadataEntityType.Series) is { } seriesTvdbId ? $"tvdb://{seriesTvdbId}" : null);
                AddCrossSourceGuids(guids, tmdbSeries);
            }

            if (series.AnidbAnimeID > 0)
                guids.Add($"anidb://{series.AnidbAnimeID}");

            AddSeriesAndMalGuids();
            foreach (var linkedMovie in series.LinkedMovies)
                AddLinkedEntityGuids(guids, linkedMovie);
        }

        return CreateXrefGuids([.. guids]);
    }

    /// <summary>Resolves production country codes to English names for a series or movie.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="tmdbSeries">The TMDB series metadata object.</param>
    /// <param name="tmdbMovie">The optional TMDB movie metadata object.</param>
    /// <returns>An array of objects containing country tags, or null if none found.</returns>
    private object[]? BuildCountryArray(ISeries series, ISeries? tmdbSeries = null, IMovie? tmdbMovie = null) =>
        (tmdbSeries?.ProductionCountries ?? tmdbMovie?.ProductionCountries ?? (series as IShokoSeries)?.GetLinkedMovies(MetadataSource.TMDB)?.FirstOrDefault()?.ProductionCountries) is { } codes
            ? CreateTagArray(
                codes
                    .Where(static code => !string.IsNullOrWhiteSpace(code))
                    .Select(static code =>
                    {
                        try
                        {
                            return new RegionInfo(code.Trim().ToUpperInvariant()).EnglishName;
                        }
                        catch
                        {
                            return code.Trim();
                        }
                    })
            )
            : null;

    /// <summary>Builds an array of similar anime titles and GUIDs across all linked metadata sources for items that exist in the user's local Shoko collection.</summary>
    /// <remarks>Only include similar anime if they actually exist in the local Shoko collection. This ensures Plex can successfully retrieve metadata and artwork for the linked items.</remarks>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="agentScheme">Optional custom TV agent scheme override.</param>
    /// <param name="isMovie">When <c>true</c>, emits movie GUIDs targeting the standalone movie library scheme.</param>
    /// <param name="movieScheme">Optional custom movie agent scheme override.</param>
    /// <returns>An array of objects containing guid and tag (title), or null if no local matches found.</returns>
    private object[]? BuildSimilarArray(ISeries series, string? agentScheme = null, bool isMovie = false, string? movieScheme = null)
    {
        if (series is not IShokoSeries { Suggestions: { Count: > 0 } list } shokoSeries)
            return null;

        int selfPrimaryId = OverrideHelper.GetPrimary(shokoSeries.LocalID, metadataService);
        var resolved = list.Select(suggestion =>
                suggestion.SuggestedID.Source == MetadataSource.AniDB
                    ? (suggestion.SuggestedID.TryGetNumericID(out int anidbId) ? metadataService.GetShokoSeriesByAnidbID(anidbId) : null)
                    : (
                        suggestion.Suggested is ISeries suggestedSeries ? suggestedSeries.ShokoSeries.FirstOrDefault()
                        : suggestion.Suggested is IMovie suggestedMovie ? suggestedMovie.ShokoSeries.FirstOrDefault()
                        : null
                    )
            )
            .OfType<IShokoSeries>()
            .Select(linkedSeries => metadataService.GetShokoSeriesByID(OverrideHelper.GetPrimary(linkedSeries.LocalID, metadataService)) ?? linkedSeries)
            .Where(primarySeries => primarySeries.LocalID != selfPrimaryId)
            .DistinctBy(primarySeries => primarySeries.LocalID)
            .Select(primarySeries =>
            {
                string? guid = isMovie
                    ? (
                        primarySeries.Episodes.FirstOrDefault(episode => episode.Type == EpisodeType.Episode && !MapHelper.IsHidden(episode))
                        ?? primarySeries.Episodes.FirstOrDefault(episode => episode.Type == EpisodeType.Episode)
                    )?.GetPlexMovieGuid(movieScheme)
                    : primarySeries.GetPlexGuid(agentScheme);

                return guid != null ? (object)new { guid, tag = primarySeries.GetDisplayTitle() ?? primarySeries.PreferredTitle?.Value ?? primarySeries.DefaultTitle?.Value } : null;
            })
            .Where(entry => entry != null)
            .Cast<object>()
            .ToArray();

        return resolved.Length > 0 ? resolved : null;
    }

    /// <summary>Extracts the broadcasting network information for a series.</summary>
    /// <param name="tmdbSeries">The TMDB series metadata object.</param>
    /// <returns>An array of objects containing network tags, or null if none found.</returns>
    private object[]? BuildNetworkArray(ISeries? tmdbSeries) => tmdbSeries is { } sourceSeries ? CreateTagArray(sourceSeries.Networks.Select(static network => network.Name)) : null;

    /// <summary>Resolves a positive AniList series rating linked to the specified Shoko series.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <returns>The positive AniList rating value, or <c>null</c> if unavailable.</returns>
    private static double? ResolveAniListRating(IShokoSeries series) =>
        MetadataSource.TryGet("anilist", out var anilistSource) && series.GetLinkedSeries(anilistSource).FirstOrDefault() is { Rating: > 0 } anilistSeries ? anilistSeries.Rating : null;

    /// <summary>Formats numeric ratings into a Plex-compatible rating array.</summary>
    /// <param name="tmdbRating">The TMDB rating value (0-10).</param>
    /// <param name="anidbRating">The AniDB rating value (0-10).</param>
    /// <param name="anilistRating">The optional AniList rating value (0-10).</param>
    /// <returns>An array containing Plex rating objects, or null if none are valid.</returns>
    private static object[]? BuildRatingArray(double? tmdbRating, double? anidbRating, double? anilistRating = null)
    {
        var ratings = new List<object>();
        static object CreateRating(string image, string type, double value) =>
            new
            {
                image,
                type,
                value = (float)value,
            };

        if (Settings.AnidbAsRottenTomatoes && anidbRating > 0)
            ratings.Add(CreateRating("rottentomatoes://image.rating.upright", "audience", anidbRating.Value));

        if (Settings.AniListAsRottenTomatoes && anilistRating > 0)
            ratings.Add(CreateRating("rottentomatoes://image.rating.ripe", "critic", anilistRating.Value));

        double? tmdbValue = tmdbRating > 0 ? tmdbRating : (!Settings.AnidbAsRottenTomatoes ? anidbRating : null);
        if (tmdbValue > 0)
            ratings.Add(CreateRating("themoviedb://image.rating", "audience", tmdbValue.Value));

        return ratings.Count > 0 ? [.. ratings] : null;
    }

    /// <summary>Resolves the active season metadata (preferring custom Shoko orderings over TMDB seasons) and whether season artwork should be used.</summary>
    /// <param name="context">The resolved series context.</param>
    /// <param name="seasonNumber">The target season number.</param>
    /// <returns>The active season, optional TMDB season, and whether season posters/thumbs apply.</returns>
    private (ISeason? ActiveSeason, ISeason? TmdbSeason, bool UseSeasonArt) ResolveActiveSeason(SeriesContext context, int seasonNumber)
    {
        ISeason? shokoSeason = seasonNumber >= 0 ? context.ShokoOrdering?.Seasons.FirstOrDefault(season => season.SeasonNumber == seasonNumber) : null;
        ISeason? tmdbSeason = seasonNumber >= 0 && shokoSeason == null && string.IsNullOrEmpty(context.PreferredOrderingId) ? FindTmdbSeason(context.Series, seasonNumber) : null;
        return (shokoSeason ?? tmdbSeason, tmdbSeason, shokoSeason != null || Settings.TmdbSeasonPosters);
    }

    /// <summary>Finds the first linked TMDB season matching the specified season number across the series' override group.</summary>
    /// <param name="series">The primary Shoko series.</param>
    /// <param name="seasonNumber">The target season number.</param>
    /// <returns>The matching TMDB <see cref="ISeason"/>, or <c>null</c> if none exists.</returns>
    private ISeason? FindTmdbSeason(IShokoSeries series, int seasonNumber) =>
        OverrideHelper
            .GetGroup(series.LocalID, metadataService)
            .Select(metadataService.GetShokoSeriesByID)
            .OfType<IShokoSeries>()
            .SelectMany(groupSeries => groupSeries.GetLinkedSeasons(MetadataSource.TMDB) ?? [])
            .FirstOrDefault(tmdbSeason => tmdbSeason.SeasonNumber == seasonNumber);

    /// <summary>Builds an array of external cross-reference GUIDs for a season.</summary>
    /// <param name="season">The season metadata object.</param>
    /// <returns>An array of objects containing external IDs.</returns>
    private object[] BuildSeasonXrefGuidArray(ISeason? season) => CreateXrefGuids(season?.ID.ID is { Length: > 0 } id && season.Source != MetadataSource.Shoko ? $"{season.Source.Value}://{id}" : null);

    /// <summary>Builds an array of external cross-reference GUIDs across all sources available in Shoko for an episode.</summary>
    /// <param name="episode">The Shoko episode metadata.</param>
    /// <param name="tmdbEpisode">The pre-resolved TMDB episode metadata object.</param>
    /// <param name="tmdbMovie">The optional TMDB movie metadata override.</param>
    /// <param name="tmdbEpisodes">The pre-resolved collection of TMDB episodes mapped to the Shoko episode.</param>
    /// <returns>An array of objects containing external IDs.</returns>
    private object[] BuildEpisodeXrefGuidArray(IEpisode episode, IEpisode? tmdbEpisode, IMovie? tmdbMovie, IReadOnlyList<IEpisode>? tmdbEpisodes)
    {
        var guids = new List<string?>
        {
            tmdbEpisode != null ? $"tmdb://{tmdbEpisode.ID.ID}" : (tmdbMovie != null ? $"tmdb://{tmdbMovie.ID.ID}" : null),
            tmdbEpisode?.GetCrossSourceID("tvdb", MetadataEntityType.Episode) is { } episodeTvdbId
                ? $"tvdb://{episodeTvdbId}"
                : (tmdbMovie?.GetCrossSourceID("tvdb", MetadataEntityType.Movie) is { } movieTvdbId ? $"tvdb://{movieTvdbId}" : null),
        };

        if (tmdbEpisodes is { Count: > 0 } list)
            foreach (var linkedEpisode in list)
            {
                guids.Add($"tmdb://{linkedEpisode.ID.ID}");
                if (linkedEpisode.GetCrossSourceID("tvdb", MetadataEntityType.Episode) is { } tvdbId)
                    guids.Add($"tvdb://{tvdbId}");
                AddCrossSourceGuids(guids, linkedEpisode);
            }

        if (episode is IShokoEpisode shokoEpisode)
        {
            if (shokoEpisode.AnidbEpisodeID > 0)
                guids.Add($"anidb://{shokoEpisode.AnidbEpisodeID}");

            foreach (var linkedEpisode in shokoEpisode.LinkedEpisodes)
                AddLinkedEntityGuids(guids, linkedEpisode);

            foreach (var linkedMovie in shokoEpisode.LinkedMovies)
                AddLinkedEntityGuids(guids, linkedMovie);
        }

        AddCrossSourceGuids(guids, episode);

        return CreateXrefGuids([.. guids]);
    }

    /// <summary>Appends a non-AniDB linked entity's own GUID and any cross-source GUIDs it carries.</summary>
    /// <param name="guids">Target GUID list.</param>
    /// <param name="entry">The linked metadata entry.</param>
    private static void AddLinkedEntityGuids(List<string?> guids, IMetadata? entry)
    {
        if (entry == null || entry.Source == MetadataSource.AniDB)
            return;

        guids.Add($"{entry.Source.Value}://{entry.ID.ID}");
        AddCrossSourceGuids(guids, entry as IWithCrossSources);
    }

    /// <summary>Appends non-AniDB cross-source GUIDs from an entry implementing <see cref="IWithCrossSources"/>.</summary>
    /// <param name="guids">Target GUID list.</param>
    /// <param name="entry">The metadata entry to inspect.</param>
    private static void AddCrossSourceGuids(List<string?> guids, IWithCrossSources? entry)
    {
        if (entry == null)
            return;

        foreach (var crossId in entry.CrossSourceIDs)
            if (crossId.Source != MetadataSource.AniDB)
                guids.Add($"{crossId.Source.Value}://{crossId.ID}");
    }

    /// <summary>Generates a deduplicated, non-null array of Plex-compatible external cross-reference object GUIDs.</summary>
    /// <param name="rawIds">A collection of potential raw external resource paths.</param>
    /// <returns>An array of cross-reference objects containing valid GUIDs.</returns>
    private static object[] CreateXrefGuids(params string?[] rawIds) =>
        [.. rawIds.Where(static id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).Select(static id => (object)new { id })];

    /// <summary>Deduplicates and formats a collection of strings into an array of anonymous tags for Plex.</summary>
    /// <param name="tags">The source tag names to process.</param>
    /// <returns>An array of anonymous tag objects, or null if empty.</returns>
    private static object[]? CreateTagArray(IEnumerable<string>? tags) =>
        tags?.Where(static tag => !string.IsNullOrWhiteSpace(tag)).Distinct(StringComparer.OrdinalIgnoreCase).Select(static tag => (object)new { tag }).ToArray() is { Length: > 0 } arrayValue
            ? arrayValue
            : null;

    #endregion

    #region Internal Helpers

    /// <summary>Extracts the corresponding Shoko Series ID from any valid Plex Rating Key.</summary>
    /// <param name="ratingKey">Plex rating key representing a show, season, episode, or movie.</param>
    /// <param name="metadataService">The metadata service used to look up episodes/series.</param>
    /// <returns>The resolved Shoko Series ID, or 0 if not found.</returns>
    private static int ExtractShokoSeriesIdFromRatingKey(string ratingKey, IMetadataService metadataService)
    {
        if (string.IsNullOrWhiteSpace(ratingKey))
            return 0;

        bool isMovie = PlexHelper.IsMovieKey(ratingKey);
        if (isMovie || PlexHelper.IsEpisodeKey(ratingKey))
        {
            bool isAniDb = !isMovie && ratingKey.StartsWith(PlexConstants.AniDbPrefix, StringComparison.OrdinalIgnoreCase);
            int prefixLength = isMovie ? PlexConstants.MoviePrefix.Length : (isAniDb ? PlexConstants.AniDbPrefix.Length + PlexConstants.EpisodePrefix.Length : PlexConstants.EpisodePrefix.Length);
            var episodeIdPart = ratingKey[prefixLength..];
            int partIndex = episodeIdPart.IndexOf(PlexConstants.PartPrefix, StringComparison.OrdinalIgnoreCase);
            if (partIndex >= 0)
                episodeIdPart = episodeIdPart[..partIndex];
            return int.TryParse(episodeIdPart, out var id) ? (isAniDb ? metadataService.GetShokoEpisodeByAnidbID(id) : metadataService.GetShokoEpisodeByID(id))?.Series?.LocalID ?? 0 : 0;
        }

        // Isolate the show component (supports {ID}, a{AniDB}, {ID}s{Season}, or a{AniDB}s{Season})
        int seasonIndex = ratingKey.IndexOf(PlexConstants.SeasonPrefix, StringComparison.OrdinalIgnoreCase);
        var seriesPart = seasonIndex >= 0 ? ratingKey[..seasonIndex] : ratingKey;
        return seriesPart.StartsWith(PlexConstants.AniDbPrefix, StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(seriesPart[PlexConstants.AniDbPrefix.Length..], out var anidb)
                ? metadataService.GetShokoSeriesByAnidbID(anidb)?.LocalID ?? 0
                : 0
            : int.TryParse(seriesPart, out var seriesId)
                ? seriesId
                : 0;
    }

    /// <summary>Returns the entry if it comes from TMDB, otherwise null.</summary>
    /// <typeparam name="T">The kind of metadata entry.</typeparam>
    /// <param name="entry">The series, season, episode or movie metadata.</param>
    /// <returns>The entry when its source is TMDB, or null.</returns>
    private static T? AsTmdb<T>(T? entry)
        where T : class, IMetadata => entry?.ID.Source == MetadataSource.TMDB ? entry : null;

    /// <summary>Gets the Plex rating key for a Shoko group.</summary>
    /// <param name="group">The Shoko group metadata.</param>
    /// <returns>A Plex-compatible collection rating key string.</returns>
    private static string GetCollectionPlexRatingKey(IShokoGroup group) => $"{PlexConstants.CollectionPrefix}{group.LocalID}";

    /// <summary>Gets the Plex metadata GUID for a Shoko group.</summary>
    /// <param name="group">The Shoko group metadata.</param>
    /// <param name="agentScheme">Optional custom agent scheme override.</param>
    /// <returns>A Plex-compatible collection GUID string.</returns>
    private static string GetCollectionPlexGuid(IShokoGroup group, string? agentScheme = null) => $"{agentScheme ?? ShokoRelayConstants.AgentScheme}://collections/{group.LocalID}";

    /// <summary>Resolves the preferred image URL for a collection, checking the Shoko group's own preferred image before falling back to its primary series.</summary>
    /// <param name="group">The Shoko group metadata.</param>
    /// <param name="primarySeries">The fallback primary series metadata.</param>
    /// <param name="type">The image type to retrieve.</param>
    /// <param name="languageSetting">The prioritized language setting string for series fallback.</param>
    /// <returns>The resolved image URL, or <c>null</c> if none exists.</returns>
    private static string? GetCollectionImageUrl(IShokoGroup? group, ISeries primarySeries, ImageEntityType type, string languageSetting) =>
        group.GetPreferredOwnImage(type) is { } groupImage ? ImageHelper.GetImageUrl(groupImage) : primarySeries.GetPreferredImageUrl(type, languageSetting);

    /// <summary>Build an array of ImageInfo records for a collection, prioritizing any preferred image set on the Shoko group before falling back to its primary series.</summary>
    /// <param name="group">The Shoko group metadata.</param>
    /// <param name="primarySeries">The fallback primary series metadata.</param>
    /// <param name="title">Alt text for entries.</param>
    /// <param name="addEveryImage">Whether to include all images or only preferred ones.</param>
    /// <param name="imageLanguage">The prioritized language setting string.</param>
    /// <returns>An array of ImageInfo objects.</returns>
    private static ImageInfo[] GenerateCollectionImageArray(IShokoGroup? group, ISeries primarySeries, string title, bool addEveryImage, string imageLanguage)
    {
        IEnumerable<ImageInfo> Project(ImageEntityType type, string kind)
        {
            var groupImage = group.GetPreferredOwnImage(type);
            if (groupImage != null && !addEveryImage)
                return [ImageHelper.CreateImageInfo(groupImage, title, kind, forceRemote: false)];

            var seriesImages = ImageHelper
                .FilterImagesByLanguage(primarySeries.GetAvailableImages(type), imageLanguage, addEveryImage)
                .Where(image => groupImage == null || image.ID != groupImage.ID)
                .Select(image => ImageHelper.CreateImageInfo(image, title, kind, forceRemote: addEveryImage));

            return groupImage != null ? seriesImages.Prepend(ImageHelper.CreateImageInfo(groupImage, title, kind, forceRemote: addEveryImage)) : seriesImages;
        }

        return [.. Project(ImageEntityType.Backdrop, "background"), .. Project(ImageEntityType.Logo, "clearLogo"), .. Project(ImageEntityType.Primary, "coverPoster")];
    }

    /// <summary>Compute the best title to display for a standalone movie, omitting the episode title if the series only contains one main episode, the file spans multiple episodes, or the episode title is ambiguous.</summary>
    /// <param name="episode">The movie episode metadata.</param>
    /// <param name="series">The parent series metadata.</param>
    /// <param name="tmdbMovie">The optional TMDB movie metadata.</param>
    /// <param name="isStandaloneMovie">True when resolving for a standalone Movie library entry where multi-episode files collapse into one item.</param>
    /// <param name="seriesTitle">Optional pre-resolved series display title to avoid redundant lookups.</param>
    /// <param name="isMultiEpisodeFile">Optional pre-computed flag indicating whether the file spans multiple main episodes.</param>
    /// <returns>The resolved movie title string.</returns>
    private static string ResolveMovieTitle(IEpisode episode, ISeries series, IMovie? tmdbMovie, bool isStandaloneMovie = false, string? seriesTitle = null, bool? isMultiEpisodeFile = null)
    {
        string resolvedSeriesTitle = !string.IsNullOrWhiteSpace(seriesTitle) ? seriesTitle : TextHelper.ResolveFullSeriesTitles(series, tmdbMovie).DisplayTitle;
        if (string.IsNullOrWhiteSpace(resolvedSeriesTitle))
            resolvedSeriesTitle = "Unknown";

        // Fast-path: Check if there is more than 1 main episode by skipping the first match. This avoids iterating over the entire episode list.
        bool hasMultipleMainEpisodes = series.Episodes.Where(static seriesEpisode => seriesEpisode.Type == EpisodeType.Episode).Skip(1).Any();
        if (!hasMultipleMainEpisodes)
            return resolvedSeriesTitle;

        // In standalone movie libraries, omit the episode subtitle when a single video file spans multiple main episodes
        if (isStandaloneMovie && (isMultiEpisodeFile ?? IsMultiEpisodeMovieFile(episode)))
            return resolvedSeriesTitle;

        string raw = TextHelper.GetTitleByLanguage(episode, Settings.EpisodeTitleLanguage);
        if (
            tmdbMovie != null
            && (string.IsNullOrWhiteSpace(raw) || TextHelper.IsAmbiguousTitle(raw) || TextHelper.DefaultTitleRegex().IsMatch(raw))
            && TextHelper.GetTitleByLanguage(tmdbMovie, Settings.SeriesTitleLanguage) is { Length: > 0 } tmdbMovieTitle
        )
            return tmdbMovieTitle;

        // Append non-ambiguous episode title to series/movie title if not already present
        return !string.IsNullOrWhiteSpace(raw) && !TextHelper.IsAmbiguousTitle(raw) && resolvedSeriesTitle != raw && !resolvedSeriesTitle.Contains(raw) ? $"{resolvedSeriesTitle} — {raw}" : resolvedSeriesTitle;
    }

    /// <summary>Determines if a movie episode shares its physical video file with multiple non-hidden main episodes of the same series.</summary>
    /// <param name="episode">The movie episode to inspect.</param>
    /// <returns>True if at least one video file linked to this episode also contains other main episodes from the same series.</returns>
    private static bool IsMultiEpisodeMovieFile(IEpisode episode) =>
        episode is IShokoEpisode { Videos: { Count: > 0 } videos } shokoEpisode
        && videos.Any(video =>
            video
                .Episodes.Where(linkedEpisode => linkedEpisode.Type == EpisodeType.Episode && linkedEpisode.ShokoSeriesID == shokoEpisode.ShokoSeriesID && !MapHelper.IsHidden(linkedEpisode))
                .Select(linkedEpisode => linkedEpisode.LocalID)
                .Distinct()
                .Skip(1)
                .Any()
        );

    /// <summary>Build an array of ImageInfo records for a standalone movie, utilizing unique TMDB posters for multi-part movies.</summary>
    /// <param name="seriesImages">The series providing fallback images.</param>
    /// <param name="movieImages">The specific movie providing images.</param>
    /// <param name="episodeNumber">The episode number to determine if unique posters are needed.</param>
    /// <param name="title">Alt text for entries.</param>
    /// <param name="addEveryImage">Whether to include all images or only preferred ones.</param>
    /// <param name="imageLanguage">The prioritized language setting string.</param>
    /// <param name="thumbUrl">Outputs the resolved primary thumbnail URL.</param>
    /// <returns>An array of ImageInfo objects.</returns>
    private static ImageInfo[] GenerateMovieImageArray(IWithImages seriesImages, IWithImages? movieImages, int episodeNumber, string title, bool addEveryImage, string imageLanguage, out string? thumbUrl)
    {
        string? defaultThumb = seriesImages.GetPreferredImageUrl(ImageEntityType.Primary, imageLanguage) ?? movieImages?.GetPreferredImageUrl(ImageEntityType.Primary, imageLanguage);
        thumbUrl = defaultThumb;

        var imagesArray = ImageHelper.GenerateImageArray(seriesImages, title, addEveryImage, imageLanguage).ToList();

        // For multi-part movies, attempt to fetch a unique TMDB poster matching the language setting instead of repeating the default series poster
        if (episodeNumber > 1 && movieImages != null)
        {
            var tmdbImages = ImageHelper.FilterImagesByLanguage(movieImages.GetAvailableImages(ImageEntityType.Primary), imageLanguage, true).ToList();
            var uniqueImage = tmdbImages.FirstOrDefault(image => ImageHelper.GetImageUrl(image) != defaultThumb);

            if (uniqueImage != null)
            {
                thumbUrl = ImageHelper.GetImageUrl(uniqueImage);
                imagesArray.RemoveAll(image => image.Type == "coverPoster");

                var uniqueImages = tmdbImages.Where(image => ImageHelper.GetImageUrl(image) != defaultThumb).ToList();
                var selectedImages = addEveryImage ? uniqueImages : uniqueImages.Take(1);

                imagesArray.AddRange(selectedImages.Select(image => ImageHelper.CreateImageInfo(image, title, "coverPoster", forceRemote: addEveryImage)));
            }
        }

        return [.. imagesArray];
    }

    /// <summary>Gets the Plex rating key for a movie-type episode.</summary>
    /// <param name="episode">The episode metadata.</param>
    /// <returns>A Plex-compatible movie rating key string.</returns>
    private static string GetMoviePlexRatingKey(IEpisode episode) => $"{PlexConstants.MoviePrefix}{episode.ID.ID}";

    /// <summary>Gets the Plex rating key for a specific season of a series.</summary>
    /// <param name="series">The series metadata.</param>
    /// <param name="seasonNumber">The Plex season index.</param>
    /// <returns>A Plex-compatible season rating key string.</returns>
    private static string GetSeasonPlexRatingKey(ISeries series, int seasonNumber) => $"{series.ID.ID}{PlexConstants.SeasonPrefix}{seasonNumber}";

    /// <summary>Gets the Plex metadata GUID for a specific season of a series.</summary>
    /// <param name="series">The series metadata.</param>
    /// <param name="seasonNumber">The Plex season index.</param>
    /// <param name="agentScheme">Optional custom agent scheme override.</param>
    /// <returns>A Plex-compatible season GUID string.</returns>
    private static string GetSeasonPlexGuid(ISeries series, int seasonNumber, string? agentScheme = null) =>
        $"{agentScheme ?? ShokoRelayConstants.AgentScheme}://season/{series.ID.ID}{PlexConstants.SeasonPrefix}{seasonNumber}";

    /// <summary>Create a set of cover poster images specifically for a season entry.</summary>
    /// <param name="seriesImages">Fallback series images.</param>
    /// <param name="alt">Alt text for entries.</param>
    /// <param name="addEveryImage">Whether to include all images.</param>
    /// <param name="imageLanguage">The prioritized language setting string.</param>
    /// <param name="seasonPosters">Optional pre-resolved URLs.</param>
    /// <returns>An array of ImageInfo objects.</returns>
    private static ImageInfo[] BuildCoverPosterArray(IWithImages seriesImages, string alt, bool addEveryImage, string imageLanguage, IEnumerable<string>? seasonPosters = null) =>
        seasonPosters != null && seasonPosters.Any()
            ? (
                addEveryImage
                    ?
                    [
                        .. seasonPosters.Select(url => new ImageInfo
                        {
                            Alt = alt,
                            Type = "coverPoster",
                            Url = url,
                        }),
                    ]
                    :
                    [
                        new ImageInfo
                        {
                            Alt = alt,
                            Type = "coverPoster",
                            Url = seasonPosters.First(),
                        },
                    ]
            )
            :
            [
                .. ImageHelper
                    .FilterImagesByLanguage(seriesImages.GetAvailableImages(ImageEntityType.Primary), imageLanguage, addEveryImage)
                    .Select(image => ImageHelper.CreateImageInfo(image, alt, "coverPoster", forceRemote: addEveryImage)),
            ];

    /// <summary>Gets the Plex rating key for an episode, with optional part indexing.</summary>
    /// <param name="episode">The episode metadata.</param>
    /// <param name="partIndex">Optional index for multi-part files.</param>
    /// <returns>A Plex-compatible episode rating key string.</returns>
    private static string GetEpisodePlexRatingKey(IEpisode episode, int? partIndex = null) =>
        $"{PlexConstants.EpisodePrefix}{episode.ID.ID}{(partIndex.HasValue ? $"{PlexConstants.PartPrefix}{partIndex}" : "")}";

    /// <summary>Create a set of snapshot images specifically for an episode entry.</summary>
    /// <param name="images">The object providing images.</param>
    /// <param name="alt">Alt text for entries.</param>
    /// <param name="addEveryImage">Whether to include all images.</param>
    /// <param name="imageLanguage">The prioritized language setting string.</param>
    /// <returns>An array of ImageInfo objects.</returns>
    private static ImageInfo[] BuildSnapshotArray(IWithImages images, string alt, bool addEveryImage, string imageLanguage) =>
        [
            .. ImageHelper
                .FilterImagesByLanguage(images.GetAvailableImages(ImageEntityType.Backdrop), imageLanguage, addEveryImage)
                .Select(image => ImageHelper.CreateImageInfo(image, alt, "snapshot", forceRemote: addEveryImage)),
        ];

    #endregion
}
