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
    public static (string? Rating, bool IsAdult) GetContentRatingAndAdult(ISeries? series, IWithContentRatings? fallbackRatings = null) =>
        TryGetAssumedOrRestrictedRating(series, out var assumedResult)
            ? assumedResult
            : (GetProviderContentRating(series, fallbackRatings) is (var providerRating, var isProviderAdult) && !string.IsNullOrWhiteSpace(providerRating) ? (providerRating, isProviderAdult) : (null, false));

    /// <summary>Resolves the highest (most restrictive) content rating across all active series in a Shoko group.</summary>
    /// <param name="group">The Shoko group to evaluate.</param>
    /// <returns>The highest resolved content rating string, or <c>null</c> if none exists.</returns>
    public static string? GetCollectionContentRating(IShokoGroup? group)
    {
        if (group?.AllSeries is not { Count: > 0 } allSeries)
            return null;

        var primarySeries = TextHelper.ResolvePrimarySeries(group);
        (int Tier, int SubScore) bestRank = (-1, -1);
        string? bestRating = null;

        // Evaluates a single member series using AniDB tags first and querying TMDB/episode fallbacks only when needed
        bool EvaluateMember(IShokoSeries member)
        {
            if (member.Videos?.Any(static video => !video.IsIgnored) != true)
                return false;

            if (TryGetAssumedOrRestrictedRating(member, out var assumedResult))
                return TryPromoteRating(assumedResult.Rating, assumedResult.IsAdult, ref bestRank, ref bestRating);

            IWithContentRatings? movieFallback = member.GetLinkedMovies(MetadataSource.TMDB).FirstOrDefault()
                ?? member.Episodes.FirstOrDefault(static episode => episode.Type == EpisodeType.Episode && !MapHelper.IsHidden(episode))?.GetLinkedMovies(MetadataSource.TMDB).FirstOrDefault();
            var (rating, isAdult) = GetProviderContentRating(member, movieFallback);
            return TryPromoteRating(rating, isAdult, ref bestRank, ref bestRating);
        }

        // Evaluate primary series first without allocating a sorted copy so equal-tier ties preserve the primary series' format
        if (primarySeries != null && EvaluateMember(primarySeries))
            return bestRating;

        foreach (var member in allSeries)
        {
            if (primarySeries != null && member.LocalID == primarySeries.LocalID)
                continue;

            if (EvaluateMember(member))
                return bestRating;
        }

        return bestRating;
    }

    /// <summary>Resolves the highest (most restrictive) content rating for a standalone multi-part movie series.</summary>
    /// <param name="movieSeries">The movie series to evaluate.</param>
    /// <returns>The highest resolved content rating string, or <c>null</c> if none exists.</returns>
    public static string? GetCollectionContentRating(IShokoSeries? movieSeries)
    {
        if (movieSeries == null)
            return null;

        // Short-circuit immediately when 18 restricted or Assumed Content Ratings determines a series-level rating
        if (TryGetAssumedOrRestrictedRating(movieSeries, out var assumedResult))
            return assumedResult.Rating;

        (int Tier, int SubScore) bestRank = (-1, -1);
        string? bestRating = null;
        bool anyMovieHadRatings = false;
        var seenMovieIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Checks a single linked TMDB movie only when it carries its own content ratings
        bool EvaluateMovie(IMovie tmdbMovie)
        {
            if (!seenMovieIds.Add(tmdbMovie.ID.ID) || tmdbMovie.ContentRatings is not { Count: > 0 })
                return false;

            anyMovieHadRatings = true;
            var (rating, isAdult) = GetProviderContentRating(movieSeries, tmdbMovie);
            return TryPromoteRating(rating, isAdult, ref bestRank, ref bestRating);
        }

        foreach (var tmdbMovie in movieSeries.GetLinkedMovies(MetadataSource.TMDB))
            if (EvaluateMovie(tmdbMovie))
                return bestRating;

        foreach (var episode in movieSeries.Episodes)
        {
            if (episode.Type != EpisodeType.Episode || MapHelper.IsHidden(episode))
                continue;

            foreach (var tmdbMovie in episode.GetLinkedMovies(MetadataSource.TMDB))
                if (EvaluateMovie(tmdbMovie))
                    return bestRating;
        }

        if (!anyMovieHadRatings)
        {
            var (rating, isAdult) = GetProviderContentRating(movieSeries, null);
            TryPromoteRating(rating, isAdult, ref bestRank, ref bestRating);
        }

        return bestRating;
    }

    /// <summary>Evaluates AniDB <c>18 restricted</c> and assumed TV Parental Guidelines ratings in memory without touching provider fallback links.</summary>
    /// <param name="series">The series metadata to inspect.</param>
    /// <param name="result">Outputs the resolved rating and adult flag when matched.</param>
    /// <returns><c>true</c> if a rating was resolved from AniDB tags; otherwise, <c>false</c>.</returns>
    private static bool TryGetAssumedOrRestrictedRating(ISeries? series, out (string? Rating, bool IsAdult) result)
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
        {
            result = ("X", true);
            return true;
        }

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

            // Evaluates weighted AniDB content indicators in priority order, returning immediately on TV-MA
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
            {
                result = ("TV-MA" + descriptor, false);
                return true;
            }

            // Run weighted checks in priority order (nudity, violence, sex). Returns immediately on TV-MA.
            if (ApplyWeightedChecks(s_weightedRatingChecks) is (var finalRating, var finalAdult))
            {
                result = (finalRating, finalAdult);
                return true;
            }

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
            {
                result = (contentRating, false);
                return true;
            }
        }

        result = default;
        return false;
    }

    /// <summary>Resolves the best available provider content rating (TMDB first, then AniList), prioritizing US ratings before falling back to the first available entry with a country prefix.</summary>
    /// <param name="series">The primary series entity.</param>
    /// <param name="fallback">The optional fallback content rating container.</param>
    /// <returns>A tuple containing the formatted rating string (or <c>null</c>) and whether it represents adult content.</returns>
    private static (string? Rating, bool IsAdult) GetProviderContentRating(ISeries? series, IWithContentRatings? fallback)
    {
        var shokoSeries = series as IShokoSeries;

        // Fetches AniList content ratings lazily only when TMDB provides none
        IReadOnlyList<IContentRating>? GetAniListRatings() =>
            MetadataSource.TryGet("anilist", out var anilistSource) && shokoSeries?.GetLinkedSeries(anilistSource).FirstOrDefault() is { ContentRatings.Count: > 0 } anilistSeries
                ? anilistSeries.ContentRatings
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

    /// <summary>Replaces <paramref name="bestRating"/> when <paramref name="candidateRating"/> ranks strictly higher in restrictiveness.</summary>
    /// <param name="candidateRating">The candidate content rating string.</param>
    /// <param name="isAdult">Whether the candidate source marked the entry as adult content.</param>
    /// <param name="bestRank">Current winning <c>(Tier, SubScore)</c> rank.</param>
    /// <param name="bestRating">Current winning content rating string.</param>
    /// <returns><c>true</c> if the winning rank reached maximum possible restrictiveness (adult <c>X</c>); otherwise, <c>false</c>.</returns>
    private static bool TryPromoteRating(string? candidateRating, bool isAdult, ref (int Tier, int SubScore) bestRank, ref string? bestRating)
    {
        if (string.IsNullOrWhiteSpace(candidateRating))
            return false;

        var rank = GetContentRatingRank(candidateRating, isAdult);
        if (rank.Tier > bestRank.Tier || (rank.Tier == bestRank.Tier && rank.SubScore > bestRank.SubScore))
        {
            bestRank = rank;
            bestRating = candidateRating;
        }

        return bestRank.Tier >= 7 && bestRank.SubScore >= 10;
    }

    /// <summary>Computes a comparable <c>(Tier, SubScore)</c> severity rank for a content rating string without heap allocations for typical ratings.</summary>
    /// <param name="rating">The formatted content rating string.</param>
    /// <param name="isAdult">Whether the rating source flagged the entry as adult content.</param>
    /// <returns>A tuple where higher values indicate stricter/more mature ratings, or <c>(-1, -1)</c> when empty.</returns>
    private static (int Tier, int SubScore) GetContentRatingRank(string? rating, bool isAdult)
    {
        if (string.IsNullOrWhiteSpace(rating))
            return (-1, -1);

        ReadOnlySpan<char> trimmed = rating.AsSpan().Trim();
        int slashIndex = trimmed.IndexOf('/');
        if (slashIndex >= 0 && slashIndex < trimmed.Length - 1)
            trimmed = trimmed[(slashIndex + 1)..].Trim();

        Span<char> upperBuffer = trimmed.Length <= 32 ? stackalloc char[trimmed.Length] : new char[trimmed.Length];
        int upperLength = trimmed.ToUpperInvariant(upperBuffer);
        ReadOnlySpan<char> normalized = upperBuffer[..upperLength];

        int subScore = isAdult ? 10 : 0;

        // Parse TV Parental Guidelines (with optional -D/-S/-V/-FV descriptors)
        if (normalized.StartsWith("TV-", StringComparison.Ordinal))
        {
            ReadOnlySpan<char> remainder = normalized[3..];
            int dashIndex = remainder.IndexOf('-');
            ReadOnlySpan<char> tierSpan = (dashIndex >= 0 ? remainder[..dashIndex] : remainder).Trim();
            int tvTier = tierSpan switch
            {
                "Y" => 1,
                "G" => 2,
                "Y7" => 3,
                "PG" => 4,
                "14" => 5,
                "MA" => 6,
                _ => 1,
            };

            if (dashIndex >= 0)
            {
                ReadOnlySpan<char> descriptor = remainder[(dashIndex + 1)..];
                if (descriptor.Contains("FV", StringComparison.Ordinal))
                    subScore += 1;
                else
                {
                    if (descriptor.Contains('S'))
                        subScore += 4;
                    if (descriptor.Contains('V'))
                        subScore += 2;
                    if (descriptor.Contains('D'))
                        subScore += 1;
                }
            }

            return (tvTier, subScore);
        }

        // Known US MPAA / adult ratings
        int? exactTier = normalized switch
        {
            "NR" or "NOT RATED" or "UNRATED" or "N/A" => 0,
            "G" or "ALL" or "U" or "E" => 2,
            "PG" or "GP" => 4,
            "PG-13" or "PG13" or "12A" or "14A" => 5,
            "R" or "M" or "MA" or "MA15+" or "R15+" => 6,
            "X" or "NC-17" or "NC17" or "18+" or "R18+" or "XXX" => 7,
            _ => null,
        };
        if (exactTier.HasValue)
            return (exactTier.Value, subScore);

        // Fallback for common international numeric age ratings (e.g. "FSK 16", "16+", "12", "18")
        int firstDigitIndex = -1;
        int digitEndIndex = -1;
        for (int index = 0; index < normalized.Length; index++)
            if (char.IsAsciiDigit(normalized[index]))
            {
                if (firstDigitIndex < 0)
                    firstDigitIndex = index;
                digitEndIndex = index + 1;
            }
            else if (firstDigitIndex >= 0)
                break;

        if (firstDigitIndex >= 0 && int.TryParse(normalized[firstDigitIndex..digitEndIndex], out int ageValue))
        {
            int ageTier =
                ageValue >= 18 ? 7
                : ageValue >= 15 ? 6
                : ageValue >= 12 ? 5
                : ageValue >= 6 ? 3
                : 2;
            return (ageTier, subScore);
        }

        return (isAdult ? 7 : 1, subScore);
    }

    #endregion
}
