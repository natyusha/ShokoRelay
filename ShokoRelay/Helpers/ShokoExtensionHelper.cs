using Shoko.Abstractions.Metadata.Containers;

namespace ShokoRelay.Helpers;

/// <summary>Extension methods for Shoko metadata abstractions to provide Plex-compatible identifiers.</summary>
public static class ShokoExtensionHelper
{
    #region Series (Shows)

    /// <summary>Gets the Plex metadata GUID for a series.</summary>
    /// <param name="series">The series metadata.</param>
    /// <param name="agentScheme">Optional custom agent scheme override.</param>
    /// <returns>A Plex-compatible GUID string.</returns>
    public static string GetPlexGuid(this ISeries series, string? agentScheme = null) => $"{agentScheme ?? ShokoRelayConstants.AgentScheme}://show/{series.ID.ID}";

    /// <summary>Gets the primary Shoko series ID according to VFS override groups and TMDB configuration.</summary>
    /// <param name="series">The series metadata.</param>
    /// <param name="metadataService">The metadata service used for override resolution.</param>
    /// <returns>The resolved primary Shoko series ID.</returns>
    public static int GetPrimaryId(this ISeries series, IMetadataService metadataService) => OverrideHelper.GetPrimary(series.ID.GetNumericID<int>(), metadataService, (series as IShokoSeries)?.AnidbAnimeID);

    /// <summary>Resolves the configured display title for a series respecting plugin language preferences.</summary>
    /// <param name="series">The series metadata.</param>
    /// <returns>The resolved display title string, or null if series is null.</returns>
    public static string? GetDisplayTitle(this ISeries? series) => series != null ? TextHelper.ResolveFullSeriesTitles(series).DisplayTitle : null;

    #endregion

    #region Episodes & Movies

    /// <summary>Gets the Plex metadata GUID for an episode, with optional part indexing.</summary>
    /// <param name="episode">The episode metadata.</param>
    /// <param name="partIndex">Optional index for multi-part files.</param>
    /// <param name="agentScheme">Optional custom agent scheme override.</param>
    /// <returns>A Plex-compatible episode GUID string.</returns>
    public static string GetPlexGuid(this IEpisode episode, int? partIndex = null, string? agentScheme = null) =>
        $"{agentScheme ?? ShokoRelayConstants.AgentScheme}://episode/{PlexConstants.EpisodePrefix}{episode.ID.ID}{(partIndex.HasValue ? $"{PlexConstants.PartPrefix}{partIndex}" : "")}";

    /// <summary>Gets the Plex metadata GUID for a movie-type episode.</summary>
    /// <param name="episode">The episode metadata.</param>
    /// <param name="agentScheme">Optional custom movie agent scheme override.</param>
    /// <returns>A Plex-compatible movie GUID string.</returns>
    public static string GetPlexMovieGuid(this IEpisode episode, string? agentScheme = null) => $"{agentScheme ?? ShokoRelayConstants.MovieAgentScheme}://movie/{PlexConstants.MoviePrefix}{episode.ID.ID}";

    #endregion

    #region Cross-Source IDs

    /// <summary>Gets the first ID another source gave the entry, such as the TVDB ID of a TMDB show.</summary>
    /// <param name="entry">The series, movie or episode metadata.</param>
    /// <param name="source">The other source's name (e.g. "tvdb" or "imdb").</param>
    /// <param name="entityType">The kind of entry the ID names in that source.</param>
    /// <returns>The ID, or null if the entry carries none.</returns>
    public static string? GetCrossSourceID(this IWithCrossSources? entry, string source, MetadataEntityType entityType) =>
        entry != null && MetadataSource.TryParse(source, out var metadataSource) ? entry.GetCrossSourceIDs(metadataSource).FirstOrDefault(id => id.EntityType == entityType)?.ID : null;

    #endregion
}
