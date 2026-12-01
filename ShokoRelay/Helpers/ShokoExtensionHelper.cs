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

    /// <summary>Gets the Plex rating key for a series.</summary>
    /// <param name="series">The series metadata.</param>
    /// <returns>A Plex-compatible rating key string.</returns>
    public static string GetPlexRatingKey(this ISeries series) => series.ID.ID;

    /// <summary>Gets the primary Shoko series ID according to VFS override groups and TMDB configuration.</summary>
    /// <param name="series">The series metadata.</param>
    /// <param name="metadataService">The metadata service used for override resolution.</param>
    /// <returns>The resolved primary Shoko series ID.</returns>
    public static int GetPrimaryId(this ISeries series, IMetadataService metadataService) => OverrideHelper.GetPrimary(series.ID.GetNumericID<int>(), metadataService, (series as IShokoSeries)?.AnidbAnimeID);

    /// <summary>Gets the collection of series IDs associated with this series in an override group.</summary>
    /// <param name="series">The series metadata.</param>
    /// <param name="metadataService">The metadata service used for override resolution.</param>
    /// <returns>A list of Shoko series IDs with the primary series first.</returns>
    public static IReadOnlyList<int> GetOverrideGroup(this ISeries series, IMetadataService metadataService) => OverrideHelper.GetGroup(series.ID.GetNumericID<int>(), metadataService);

    /// <summary>Resolves the configured display title for a series respecting plugin language preferences.</summary>
    /// <param name="series">The series metadata.</param>
    /// <returns>The resolved display title string, or null if series is null.</returns>
    public static string? GetDisplayTitle(this ISeries? series) => series != null ? TextHelper.ResolveFullSeriesTitles(series).DisplayTitle : null;

    #endregion

    #region Seasons

    /// <summary>Gets the Plex metadata GUID for a specific season of a series.</summary>
    /// <param name="series">The series metadata.</param>
    /// <param name="seasonNumber">The Plex season index.</param>
    /// <param name="agentScheme">Optional custom agent scheme override.</param>
    /// <returns>A Plex-compatible season GUID string.</returns>
    public static string GetPlexGuid(this ISeries series, int seasonNumber, string? agentScheme = null) =>
        $"{agentScheme ?? ShokoRelayConstants.AgentScheme}://season/{series.ID.ID}{PlexConstants.SeasonPrefix}{seasonNumber}";

    /// <summary>Gets the Plex rating key for a specific season of a series.</summary>
    /// <param name="series">The series metadata.</param>
    /// <param name="seasonNumber">The Plex season index.</param>
    /// <returns>A Plex-compatible season rating key string.</returns>
    public static string GetPlexRatingKey(this ISeries series, int seasonNumber) => $"{series.ID.ID}{PlexConstants.SeasonPrefix}{seasonNumber}";

    #endregion

    #region Episodes

    /// <summary>Gets the Plex metadata GUID for an episode, with optional part indexing.</summary>
    /// <param name="episode">The episode metadata.</param>
    /// <param name="partIndex">Optional index for multi-part files.</param>
    /// <param name="agentScheme">Optional custom agent scheme override.</param>
    /// <returns>A Plex-compatible episode GUID string.</returns>
    public static string GetPlexGuid(this IEpisode episode, int? partIndex = null, string? agentScheme = null) =>
        $"{agentScheme ?? ShokoRelayConstants.AgentScheme}://episode/{PlexConstants.EpisodePrefix}{episode.ID.ID}{(partIndex.HasValue ? $"{PlexConstants.PartPrefix}{partIndex}" : "")}";

    /// <summary>Gets the Plex rating key for an episode, with optional part indexing.</summary>
    /// <param name="episode">The episode metadata.</param>
    /// <param name="partIndex">Optional index for multi-part files.</param>
    /// <returns>A Plex-compatible episode rating key string.</returns>
    public static string GetPlexRatingKey(this IEpisode episode, int? partIndex = null) => $"{PlexConstants.EpisodePrefix}{episode.ID.ID}{(partIndex.HasValue ? $"{PlexConstants.PartPrefix}{partIndex}" : "")}";

    #endregion

    #region Movies

    /// <summary>Gets the Plex metadata GUID for a movie-type episode.</summary>
    /// <param name="episode">The episode metadata.</param>
    /// <param name="agentScheme">Optional custom movie agent scheme override.</param>
    /// <returns>A Plex-compatible movie GUID string.</returns>
    public static string GetPlexMovieGuid(this IEpisode episode, string? agentScheme = null) => $"{agentScheme ?? ShokoRelayConstants.MovieAgentScheme}://movie/{PlexConstants.MoviePrefix}{episode.ID.ID}";

    /// <summary>Gets the Plex rating key for a movie-type episode.</summary>
    /// <param name="episode">The episode metadata.</param>
    /// <returns>A Plex-compatible movie rating key string.</returns>
    public static string GetPlexMovieRatingKey(this IEpisode episode) => $"{PlexConstants.MoviePrefix}{episode.ID.ID}";

    #endregion

    #region Groups (Collections)

    /// <summary>Gets the Plex metadata GUID for a Shoko group.</summary>
    /// <param name="group">The Shoko group metadata.</param>
    /// <param name="agentScheme">Optional custom agent scheme override.</param>
    /// <returns>A Plex-compatible collection GUID string.</returns>
    public static string GetPlexGuid(this IShokoGroup group, string? agentScheme = null) => $"{agentScheme ?? ShokoRelayConstants.AgentScheme}://collections/{group.LocalID}";

    /// <summary>Gets the Plex rating key for a Shoko group.</summary>
    /// <param name="group">The Shoko group metadata.</param>
    /// <returns>A Plex-compatible collection rating key string.</returns>
    public static string GetPlexRatingKey(this IShokoGroup group) => $"{PlexConstants.CollectionPrefix}{group.LocalID}";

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

    #region TMDB

    /// <summary>Returns the entry if it comes from TMDB, otherwise null.</summary>
    /// <typeparam name="T">The kind of metadata entry.</typeparam>
    /// <param name="entry">The series, season, episode or movie metadata.</param>
    /// <returns>The entry when its source is TMDB, or null.</returns>
    public static T? AsTmdb<T>(this T? entry)
        where T : class, IMetadata => entry?.ID.Source == MetadataSource.TMDB ? entry : null;

    #endregion
}
