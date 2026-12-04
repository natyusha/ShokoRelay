using System.Collections.Frozen;
using Shoko.Abstractions.Metadata.Containers;

namespace ShokoRelay.Helpers;

/// <summary>Utility functions for deriving content rating and adult flag from series metadata.</summary>
public static class ContentRatingHelper
{
    #region Constants

    // csharpier-ignore
    /// <summary>Tags used to determine Assumed Content Ratings.</summary>
    private static readonly FrozenSet<string> s_ratingTags = new[] {
        "kodomo", "mina", "shoujo", "shounen", "josei", "seinen", "borderline porn", "18 restricted", "nudity", "sex", "violence", "sexual humour"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Static weight thresholds for content rating checks.</summary>
    private static readonly (string Key, int Tv14, int TvMa)[] s_weightedRatingChecks = [("nudity", 400, 500), ("violence", 400, 500), ("sex", 300, 400)];

    #endregion

    #region Thread-Local State

    /// <summary>Thread-local reusable state to prevent allocating new HashSets and Dictionaries for every series during a full library scan.</summary>
    private sealed class RatingState
    {
        /// <summary>Set of matching rating indicator tag names for the current series.</summary>
        public readonly HashSet<string> TagSet = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Lookup of AniDB tag weights keyed by lowercased tag name.</summary>
        public readonly Dictionary<string, int> AniDbWeights = new(StringComparer.OrdinalIgnoreCase);
    }

    [ThreadStatic]
    private static RatingState? s_ratingState;

    #endregion

    #region Content Rating Logic

    /// <summary>Determine a combined rating string and an adult flag for a series or movie based on metadata, tags, and TMDB fallback.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="fallbackRatings">Optional entity containing TMDB content ratings (e.g. TMDB series, movie, or season).</param>
    /// <returns>A tuple of (Rating, IsAdult).</returns>
    public static (string? Rating, bool IsAdult) GetContentRatingAndAdult(ISeries? series, IWithContentRatings? fallbackRatings = null)
    {
        s_ratingState ??= new RatingState();
        var tagSet = s_ratingState.TagSet;
        var anidbWeights = s_ratingState.AniDbWeights;

        tagSet.Clear();
        anidbWeights.Clear();

        // Build AniDB weight dictionary and populate tagSet for precision-based decisions (defaults to 0 when not present).
        var anidbTags = (series as IShokoSeries)?.AnidbAnime?.Tags;
        if (anidbTags != null)
            foreach (var animeTag in anidbTags)
            {
                var name = animeTag?.Name?.Trim();
                if (string.IsNullOrWhiteSpace(name) || !s_ratingTags.Contains(name))
                    continue;
                var lower = name.ToLowerInvariant();
                tagSet.Add(lower);
                anidbWeights[lower] = animeTag!.Weight;
            }

        // 18 restricted -> X (adult) immediately
        if (tagSet.Contains("18 restricted"))
            return ("X", true);

        if (Settings.AssumedContentRatings)
        {
            // A rough approximation of: https://www.tvguidelines.org/resources/TheRatings.pdf
            // Uses the content indicators described here: https://wiki.anidb.net/Categories:Content_Indicators
            // Descriptor tags (Suggestive Dialogue, Sexual Situations, Violence)
            var descriptorD = tagSet.Contains("sexual humour") ? "D" : string.Empty;
            var descriptorS = (tagSet.Contains("nudity") || tagSet.Contains("sex")) ? "S" : string.Empty;
            var descriptorV = tagSet.Contains("violence") ? "V" : string.Empty;
            var descriptor = (!string.IsNullOrEmpty(descriptorD) || !string.IsNullOrEmpty(descriptorS) || !string.IsNullOrEmpty(descriptorV)) ? "-" + descriptorD + descriptorS + descriptorV : string.Empty;

            string? contentRating = null;

            // Iterate tags in order, check AniDB weight thresholds
            (string Rating, bool IsAdult)? ApplyWeightedChecks((string Key, int Tv14, int TvMa)[] checks)
            {
                foreach (var (key, tv14, tvMa) in checks)
                {
                    if (!tagSet.Contains(key))
                        continue;
                    int weight = anidbWeights.TryGetValue(key, out int tagWeight) ? tagWeight : 0;
                    if (weight >= tvMa)
                        return ("TV-MA" + descriptor, false);
                    if (weight >= tv14 && contentRating != "TV-MA")
                        contentRating = "TV-14";
                }
                return null;
            }

            // Borderline porn forces TV-MA
            if (tagSet.Contains("borderline porn"))
                return ("TV-MA" + descriptor, false);

            // Run weighted checks in priority order (nudity, violence, sex). Returns immediately on TV-MA.
            if (ApplyWeightedChecks(s_weightedRatingChecks) is (var finalRating, var finalAdult))
                return (finalRating, finalAdult);

            // Uses the AniDB "target audience" tags to select a baseline rating when no weighted content indicators apply: https://anidb.net/tag/2606/animetb
            // Check higher (more restrictive) ratings first and return immediately when matched.
            contentRating = string.IsNullOrEmpty(contentRating)
                ? tagSet switch
                {
                    _ when tagSet.Contains("josei") || tagSet.Contains("seinen") => "TV-14" + descriptor,
                    _ when tagSet.Contains("shoujo") || tagSet.Contains("shounen") => "TV-PG" + descriptor,
                    _ when tagSet.Contains("mina") => "TV-G" + descriptor,
                    _ when tagSet.Contains("kodomo") => "TV-Y" + descriptor,
                    _ => null,
                }
                : (contentRating != "X" ? contentRating + descriptor : contentRating);

            if (!string.IsNullOrEmpty(contentRating))
                return (contentRating, false);
        }

        // Fallback to TMDB (then AniList) content ratings when assumed ratings are disabled or undetermined
        var (providerRating, isProviderAdult) = GetProviderContentRating(series, fallbackRatings);
        return !string.IsNullOrWhiteSpace(providerRating) ? (providerRating, isProviderAdult) : (null, false);
    }

    /// <summary>Resolves the best available provider content rating (TMDB first, then AniList), prioritizing US ratings before falling back to the first available entry with a country prefix.</summary>
    /// <param name="series">The primary series entity.</param>
    /// <param name="fallback">The optional fallback content rating container.</param>
    /// <returns>A tuple containing the formatted rating string (or <c>null</c>) and whether it represents adult content.</returns>
    private static (string? Rating, bool IsAdult) GetProviderContentRating(ISeries? series, IWithContentRatings? fallback)
    {
        var shokoSeries = series as IShokoSeries;

        IReadOnlyList<IContentRating>? GetAniListRatings() =>
            MetadataSource.TryGet("anilist", out var anilistSource)
                ? (
                    shokoSeries?.GetLinkedSeries(anilistSource).FirstOrDefault() is { ContentRatings.Count: > 0 } anilistSeries ? anilistSeries.ContentRatings
                    : shokoSeries?.GetLinkedMovies(anilistSource).FirstOrDefault() is { ContentRatings.Count: > 0 } anilistMovie ? anilistMovie.ContentRatings
                    : null
                )
                : null;

        IReadOnlyList<IContentRating>? ratings =
            fallback?.ContentRatings is { Count: > 0 } ? fallback.ContentRatings
            : shokoSeries?.GetLinkedSeries(MetadataSource.TMDB)?.FirstOrDefault() is { ContentRatings.Count: > 0 } tmdbSeries ? tmdbSeries.ContentRatings
            : GetAniListRatings() is { Count: > 0 } anilistRatings ? anilistRatings
            : series?.ContentRatings is { Count: > 0 } ? series.ContentRatings
            : null;

        if (ratings is not { Count: > 0 })
            return (null, false);

        var selected = ratings.FirstOrDefault(rating => string.Equals(rating.CountryCode, "US", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(rating.Value))
            ?? ratings.FirstOrDefault(rating => !string.IsNullOrWhiteSpace(rating.Value));
        if (selected == null)
            return (null, false);

        string rawValue = selected.Value.Trim();
        string formatted =
            !string.IsNullOrWhiteSpace(selected.CountryCode) && !string.Equals(selected.CountryCode, "US", StringComparison.OrdinalIgnoreCase) && !rawValue.Contains('/')
                ? $"{selected.CountryCode.Trim().ToLowerInvariant()}/{rawValue}"
                : rawValue;

        return (formatted, rawValue is "X" or "18+" or "R18+");
    }

    #endregion
}
