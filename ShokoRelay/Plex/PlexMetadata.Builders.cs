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
                    .Where(code => !string.IsNullOrWhiteSpace(code))
                    .Select(code =>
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
    private object[]? BuildNetworkArray(ISeries? tmdbSeries) => tmdbSeries is { } sourceSeries ? CreateTagArray(sourceSeries.Networks.Select(network => network.Name)) : null;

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
    private static object[] CreateXrefGuids(params string?[] rawIds) => [.. rawIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).Select(id => (object)new { id })];

    /// <summary>Deduplicates and formats a collection of strings into an array of anonymous tags for Plex.</summary>
    /// <param name="tags">The source tag names to process.</param>
    /// <returns>An array of anonymous tag objects, or null if empty.</returns>
    private static object[]? CreateTagArray(IEnumerable<string>? tags) =>
        tags?.Where(tag => !string.IsNullOrWhiteSpace(tag)).Distinct(StringComparer.OrdinalIgnoreCase).Select(tag => (object)new { tag }).ToArray() is { Length: > 0 } arrayValue ? arrayValue : null;

    #endregion
}
