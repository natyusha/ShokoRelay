using Shoko.Abstractions.Video;
using static ShokoRelay.Plex.PlexMapping;

namespace ShokoRelay.Helpers;

/// <summary>Provides utility methods for mapping Shoko series and video files to Plex-compatible structures.</summary>
public static class MapHelper
{
    #region Data Models

    /// <summary>Represents a mapping between a video file and one or more Shoko episodes.</summary>
    /// <param name="Video">The video object.</param>
    /// <param name="Episodes">All episodes in the file.</param>
    /// <param name="PrimaryEpisode">The episode used for coordinate resolution.</param>
    /// <param name="Coords">Plex coordinates.</param>
    /// <param name="FileName">Original filename.</param>
    /// <param name="PartIndex">Optional index for split files.</param>
    /// <param name="PartCount">Total parts for split files.</param>
    /// <param name="TmdbEpisode">Optional TMDB metadata override.</param>
    /// <param name="IsVariation">Indicates if this file is marked as a variation in Shoko.</param>
    public record FileMapping(
        IVideo Video,
        IReadOnlyList<IEpisode> Episodes,
        IEpisode PrimaryEpisode,
        PlexCoords Coords,
        string FileName,
        int? PartIndex,
        int PartCount,
        IEpisode? TmdbEpisode,
        bool IsVariation
    );

    /// <summary>Aggregates file mapping information and available seasons for a series.</summary>
    /// <param name="Mappings">List of individual file mappings.</param>
    /// <param name="Seasons">List of unique season numbers.</param>
    public record SeriesFileData(List<FileMapping> Mappings, List<int> Seasons)
    {
        /// <summary>Retrieves mappings specific to a given season.</summary>
        /// <param name="season">The season number.</param>
        /// <returns>A filtered list of mappings.</returns>
        public List<FileMapping> GetForSeason(int season) => [.. Mappings.Where(mapping => mapping.Coords.Season == season).OrderBy(mapping => mapping.Coords.Episode)];
    }

    #endregion

    #region Public API

    /// <summary>Determines if standard and/or Movie VFS directories should be generated for a series based on the current configuration.</summary>
    /// <param name="isMovie">Whether the series is categorized as a movie.</param>
    /// <param name="mode">The configured movie generation mode.</param>
    /// <returns>A tuple indicating whether standard and Movie directories should be generated.</returns>
    public static (bool DoStandard, bool DoMovie) GetGenerationModes(bool isMovie, MovieGenerationMode mode) =>
        (mode == MovieGenerationMode.Disabled || !isMovie || mode == MovieGenerationMode.EnabledMaintain, isMovie && mode != MovieGenerationMode.Disabled);

    /// <summary>Generate SeriesFileData for the given series by building file mappings and seasons.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="metadataService">Metadata service used for override resolution.</param>
    /// <returns>A SeriesFileData object.</returns>
    public static SeriesFileData GetSeriesFileData(ISeries series, IMetadataService metadataService)
    {
        var mappings = BuildFileMappings(series, metadataService);
        return new SeriesFileData(mappings, [.. mappings.Select(static mapping => mapping.Coords.Season).Distinct().OrderBy(static season => season)]);
    }

    /// <summary>Generate consolidated SeriesFileData for the given series, automatically handling TMDB enforcement and VFS override groupings.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="metadataService">Metadata service used for override resolution.</param>
    /// <returns>A SeriesFileData object.</returns>
    public static SeriesFileData GetConsolidatedSeriesFileData(ISeries series, IMetadataService metadataService) =>
        OverrideHelper.GetGroup(series.ID.GetNumericID<int>(), metadataService).Select(metadataService.GetShokoSeriesByID).OfType<IShokoSeries>().ToList() is var group && group.Count > 1
            ? GetSeriesFileDataMerged(group[0], group.Skip(1).Cast<ISeries>(), metadataService)
            : GetSeriesFileData(group.FirstOrDefault() ?? series, metadataService);

    /// <summary>Returns a Shoko series' own non-default <see cref="ISeries.PreferredOrdering"/> (such as a User ordering), if configured.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <returns>The active non-default <see cref="IOrdering"/>, or <c>null</c> when using the default ordering.</returns>
    public static IOrdering? GetPreferredShokoOrdering(ISeries series) =>
        (series as IShokoSeries ?? series.Episodes.OfType<IShokoEpisode>().FirstOrDefault()?.Series)?.PreferredOrdering is { IsDefault: false } ordering ? ordering : null;

    /// <summary>Returns the TMDB ordering ID that should be used for episode numbering.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <returns>Ordering ID or null.</returns>
    public static string? GetPreferredTmdbOrderingId(ISeries series) =>
        !EnforceTmdbNumbering || GetPreferredShokoOrdering(series) != null ? null
        : (series as IShokoSeries ?? series.Episodes.OfType<IShokoEpisode>().FirstOrDefault()?.Series)?.GetLinkedSeries(MetadataSource.TMDB)?.FirstOrDefault()
            is { PreferredOrdering: { IsDefault: false } preferred }
        && !string.IsNullOrWhiteSpace(preferred.ID.ID)
            ? preferred.ID.ID
        : null;

    /// <summary>Returns the TMDB ordering ID that should be used for episode numbering, caching lookups per Shoko series ID.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="cache">Dictionary caching resolved ordering IDs by Shoko series ID.</param>
    /// <returns>Ordering ID or null.</returns>
    public static string? GetPreferredTmdbOrderingId(ISeries series, IDictionary<int, string?> cache) =>
        series is IShokoSeries shokoSeries
            ? (cache.TryGetValue(shokoSeries.LocalID, out var cached) ? cached : cache[shokoSeries.LocalID] = GetPreferredTmdbOrderingId(series))
            : GetPreferredTmdbOrderingId(series);

    /// <summary>Return merged file data for a primary series and any additional series in the group.</summary>
    /// <param name="primary">The primary series.</param>
    /// <param name="extras">Secondary series to merge.</param>
    /// <param name="metadataService">Metadata service used for override resolution.</param>
    /// <returns>A combined SeriesFileData object.</returns>
    public static SeriesFileData GetSeriesFileDataMerged(ISeries primary, IEnumerable<ISeries> extras, IMetadataService metadataService)
    {
        var all = BuildFileMappings(primary, metadataService);
        foreach (var extraSeries in extras ?? [])
            if (extraSeries != null)
                all.AddRange(BuildFileMappings(extraSeries, metadataService));

        // A single physical crossover file linked to multiple Shoko series in an override group will produce duplicate mappings. This ensures the VFS only builds the file once.
        var deduped = all.DistinctBy(static mapping => (mapping.Video.LocalID, mapping.Coords, mapping.PartIndex, mapping.IsVariation)).ToList();
        return new SeriesFileData(deduped, [.. deduped.Select(static mapping => mapping.Coords.Season).Distinct().OrderBy(static season => season)]);
    }

    /// <summary>Indicates whether an episode should be treated as hidden.</summary>
    /// <param name="episode">The episode to check.</param>
    /// <returns>True if hidden.</returns>
    public static bool IsHidden(IEpisode episode) => episode.IsHidden;

    /// <summary>Indicates whether a series is considered a movie.</summary>
    /// <param name="series">The Shoko series to check.</param>
    /// <returns>True if the series is categorized as a movie.</returns>
    public static bool IsMovie(IShokoSeries series) => EnforceTmdbNumbering ? series.GetLinkedMovies(MetadataSource.TMDB) is { Count: > 0 } : series.Type == AnimeType.Movie;

    /// <summary>Resolves all unique active physical video files associated with a series, accounting for consolidated override groups and filtering out hidden entries.</summary>
    /// <param name="series">The primary series to resolve videos for.</param>
    /// <param name="metadataService">The metadata service used for override group and primary ID resolution.</param>
    /// <returns>An enumerable collection of active <see cref="IVideo"/> files.</returns>
    public static IEnumerable<IVideo> GetActiveVideos(ISeries series, IMetadataService metadataService)
    {
        var seriesList = OverrideHelper.GetGroup(series.ID.GetNumericID<int>(), metadataService).Select(metadataService.GetShokoSeriesByID).OfType<ISeries>();
        var seenVideoIds = new HashSet<int>();
        foreach (var seriesItem in seriesList)
        foreach (var episode in seriesItem.Episodes)
        {
            if (IsHidden(episode) || episode.Videos == null)
                continue;

            foreach (var video in episode.Videos)
                if (!video.IsIgnored && seenVideoIds.Add(video.LocalID))
                    yield return video;
        }
    }

    #endregion

    #region Internal Helpers

    /// <summary>Builds a comprehensive list of file-to-episode mappings for a series, resolving Plex coordinates and handling file versioning.</summary>
    /// <param name="series">The Shoko series metadata containing episodes and video files.</param>
    /// <param name="metadataService">The metadata service used for override and primary series resolution.</param>
    /// <returns>A list of resolved and mapped <see cref="FileMapping"/> records.</returns>
    private static List<FileMapping> BuildFileMappings(ISeries series, IMetadataService metadataService)
    {
        var result = new List<FileMapping>();
        var seriesEpisodes = series
            .Episodes.Where(episode => episode.Videos.Count > 0 && !IsHidden(episode))
            .Select(episode => (Episode: episode, Videos: episode.Videos.Where(video => !video.IsIgnored).ToList()))
            .Where(tuple => tuple.Videos.Count > 0)
            .ToList();
        if (seriesEpisodes.Count == 0)
            return result;

        IOrdering? shokoOrdering = GetPreferredShokoOrdering(series);
        Dictionary<MetadataGuid, (int Season, int Episode)>? shokoOrderingLookup = null;
        if (shokoOrdering?.Series is { } shokoOrderedView)
            shokoOrderingLookup = shokoOrderedView
                .Episodes.DistinctBy(orderedEpisode => orderedEpisode.ID)
                .ToDictionary(orderedEpisode => orderedEpisode.ID, orderedEpisode => (orderedEpisode.SeasonNumber ?? 1, orderedEpisode.EpisodeNumber));

        string? preferredOrderingId = shokoOrdering == null ? GetPreferredTmdbOrderingId(series) : null;
        Dictionary<MetadataGuid, (int Season, int Episode)>? tmdbOrderingLookup = null;

        // If an alternate TMDB ordering is active, pre-index its placed episodes without touching episode.Orderings
        if (shokoOrdering == null && EnforceTmdbNumbering)
        {
            var tmdbSeries = (series as IShokoSeries)?.GetLinkedSeries(MetadataSource.TMDB)?.FirstOrDefault();
            if (tmdbSeries?.PreferredOrdering is { IsDefault: false } ordering && ordering.Series is { } orderedView)
                tmdbOrderingLookup = orderedView
                    .Episodes.DistinctBy(orderedEpisode => orderedEpisode.ID)
                    .ToDictionary(orderedEpisode => orderedEpisode.ID, orderedEpisode => (orderedEpisode.SeasonNumber ?? 1, orderedEpisode.EpisodeNumber));
        }

        var videoToEpisodes = new Dictionary<int, List<(IEpisode Episode, PlexCoords Coords)>>();
        var seriesToPrimary = new Dictionary<int, int>();

        foreach (var (episode, videos) in seriesEpisodes)
        {
            var coords = GetPlexCoordinates(episode, preferredOrderingId, tmdbOrderingLookup, metadataService, shokoOrderingLookup);
            if (!Settings.Advanced.IncludeStandardCredits && coords.Season == PlexConstants.SeasonCredits)
                continue;
            foreach (var video in videos)
            {
                if (!videoToEpisodes.TryGetValue(video.LocalID, out var list))
                    videoToEpisodes[video.LocalID] = list = [];
                list.Add((episode, coords));
            }
        }

        var distinctVideos = seriesEpisodes.SelectMany(tuple => tuple.Videos).DistinctBy(video => video.LocalID).ToList();
        var videoFileNameCache = distinctVideos.ToDictionary(video => video.LocalID, video => Path.GetFileName(video.Files.FirstOrDefault()?.Path ?? string.Empty));
        var episodeFileLists = seriesEpisodes.ToDictionary(tuple => tuple.Episode.ID, tuple => tuple.Videos.OrderBy(video => videoFileNameCache.GetValueOrDefault(video.LocalID, string.Empty)).ToList());
        var allVideos = distinctVideos.OrderBy(video => videoFileNameCache[video.LocalID]).ToList();

        // Pass 1: Resolve all coordinates and crossover statuses once
        var videoCoords = new Dictionary<int, (PlexCoords Coords, List<(IEpisode Episode, PlexCoords Coords)> Deduped)>();
        var seasonsSet = new HashSet<int>();

        foreach (var video in allVideos)
        {
            if (!videoToEpisodes.TryGetValue(video.LocalID, out var episodeList))
                continue;

            // Fast path: If the video has only 1 episode link, skip all crossover and deduplication checks
            if (episodeList.Count == 1)
            {
                videoCoords[video.LocalID] = (episodeList[0].Coords, episodeList);
                seasonsSet.Add(episodeList[0].Coords.Season);
                continue;
            }

            string fileName = videoFileNameCache.GetValueOrDefault(video.LocalID, string.Empty);
            bool hasSplitTag = HasPlexSplitTag(fileName);

            // Handle multi-type tiebreaks using cross-reference ordering
            var sortedEpisodes = episodeList.OrderBy(item => item.Coords.Season).ThenBy(item => item.Coords.Episode).ToList();

            // When a non-split video links to both dedicated 1-to-1 episodes and multi-file shared episodes (e.g. split Other type episodes with episode relations to a Movie), prefer the dedicated 1-to-1 links
            int GetVariationFileCount(MetadataGuid episodeId) => episodeFileLists.GetValueOrDefault(episodeId)?.Count(episodeVideo => episodeVideo.IsVariation == video.IsVariation) ?? 0;
            if (!hasSplitTag && sortedEpisodes.Any(item => GetVariationFileCount(item.Episode.ID) == 1))
            {
                var dedicatedEpisodes = sortedEpisodes.Where(item => GetVariationFileCount(item.Episode.ID) == 1).ToList();
                if (dedicatedEpisodes.Count > 0 && dedicatedEpisodes.Count < sortedEpisodes.Count)
                    sortedEpisodes = dedicatedEpisodes;
            }

            if (sortedEpisodes.Select(item => item.Episode.Type).Distinct().Count() > 1)
            {
                var distinctPrimarySeriesCount = (video.CrossReferences ?? [])
                    .Where(xref => xref.ShokoEpisode != null)
                    .Select(xref =>
                    {
                        if (!seriesToPrimary.TryGetValue(xref.ShokoEpisode!.ShokoSeriesID, out var primaryId))
                            seriesToPrimary[xref.ShokoEpisode.ShokoSeriesID] = primaryId = OverrideHelper.GetPrimary(xref.ShokoEpisode.ShokoSeriesID, metadataService);
                        return primaryId;
                    })
                    .Distinct()
                    .Count();

                if (distinctPrimarySeriesCount > 1)
                {
                    var firstXrefId = (video.CrossReferences ?? []).FirstOrDefault(xref => xref.ShokoEpisode != null && sortedEpisodes.Any(item => item.Episode.ID == xref.ShokoEpisode.ID))?.ShokoEpisode?.ID;
                    if (firstXrefId is not null)
                    {
                        var primaryType = sortedEpisodes.First(item => item.Episode.ID == firstXrefId).Episode.Type;
                        sortedEpisodes = [.. sortedEpisodes.Where(item => item.Episode.Type == primaryType)];
                    }
                }
            }

            var deduped = DeduplicateByCoords(sortedEpisodes, video);
            if (deduped.Count == 0)
                continue;

            var coords =
                (deduped.Count > 1 && (episodeFileLists.GetValueOrDefault(deduped[0].Episode.ID)?.Count > 1 || deduped.Select(item => item.Episode.Type).Distinct().Count() == 1))
                    ? GetPlexCoordinatesForFile(deduped.Select(item => item.Episode), metadataService: metadataService)
                    : deduped[0].Coords;

            videoCoords[video.LocalID] = (coords, deduped);
            seasonsSet.Add(coords.Season);
        }

        // Apply fallback rules for "Other" (Featurette) season coordinates, remapping them to Standard or Specials folders if those are empty
        var (hasStandardSeason, hasSpecialsSeason) = (seasonsSet.Contains(PlexConstants.SeasonStandard), seasonsSet.Contains(PlexConstants.SeasonSpecials));

        foreach (var key in videoCoords.Keys.ToList())
        {
            var (coords, deduped) = videoCoords[key];
            if (coords.Season == PlexConstants.SeasonOther)
            {
                coords.Season =
                    !hasStandardSeason ? PlexConstants.SeasonStandard
                    : !hasSpecialsSeason ? PlexConstants.SeasonSpecials
                    : coords.Season;
                videoCoords[key] = (coords, deduped);
            }
        }

        // Fallback for extra-only series: if no standard or special season exists, promote Credits, Trailers, or Parodies (in priority order) to Season 1 so Plex can index the series
        if (!videoCoords.Values.Any(vid => vid.Coords.Season >= 0))
        {
            int? promoSeason =
                videoCoords.Values.Any(vid => vid.Coords.Season == PlexConstants.SeasonCredits) ? PlexConstants.SeasonCredits
                : videoCoords.Values.Any(vid => vid.Coords.Season == PlexConstants.SeasonTrailers) ? PlexConstants.SeasonTrailers
                : videoCoords.Values.Any(vid => vid.Coords.Season == PlexConstants.SeasonParody) ? PlexConstants.SeasonParody
                : null;

            if (promoSeason.HasValue)
                foreach (var key in videoCoords.Keys.ToList())
                {
                    var (coords, deduped) = videoCoords[key];
                    if (coords.Season == promoSeason.Value)
                    {
                        coords.Season = PlexConstants.SeasonStandard;
                        videoCoords[key] = (coords, deduped);
                    }
                }
        }

        // Group split-tagged files by resolved Plex coordinate and variation state so relation-linked episodes (e.g. O1/O2 -> S04E01) pair cleanly
        var splitPartGroups = new Dictionary<(int Season, int Episode, bool IsVariation), List<IVideo>>();
        foreach (var video in allVideos)
        {
            if (!videoCoords.TryGetValue(video.LocalID, out var info))
                continue;

            string fileName = videoFileNameCache.GetValueOrDefault(video.LocalID, string.Empty);
            if (!HasPlexSplitTag(fileName))
                continue;

            var key = (info.Coords.Season, info.Coords.Episode, video.IsVariation);
            if (!splitPartGroups.TryGetValue(key, out var list))
                splitPartGroups[key] = list = [];
            list.Add(video);
        }

        // Pass 2: Build final mappings
        var tmdbEpisodesCache = new Dictionary<int, List<IEpisode>>();
        foreach (var video in allVideos)
        {
            if (!videoCoords.TryGetValue(video.LocalID, out var info))
                continue;

            var (coords, deduped) = info;
            var firstEpisode = deduped[0].Episode;
            string fileName = videoFileNameCache.GetValueOrDefault(video.LocalID, string.Empty);
            bool hasSplitTag = HasPlexSplitTag(fileName);
            var splitList = hasSplitTag ? splitPartGroups.GetValueOrDefault((coords.Season, coords.Episode, video.IsVariation)) : null;
            var (fileIndex, fileCount) = hasSplitTag && splitList != null ? (splitList.FindIndex(item => item.LocalID == video.LocalID), splitList.Count) : (0, 1);
            bool allowPart = fileCount > 1 && fileIndex >= 0 && hasSplitTag && deduped.Select(entry => entry.Episode.Type).Distinct().Count() <= 1;

            // TMDB Episode metadata override for multi-part files
            IEpisode? tmdbEpisode = null;
            if (shokoOrdering == null && allowPart && EnforceTmdbNumbering && firstEpisode is IShokoEpisode shokoEpisode && !OverrideHelper.HasCustomCoords(shokoEpisode, metadataService: metadataService))
            {
                if (!tmdbEpisodesCache.TryGetValue(shokoEpisode.LocalID, out var tmdbEpisodes))
                {
                    var rawEpisodes = shokoEpisode.GetLinkedEpisodes(MetadataSource.TMDB);
                    tmdbEpisodesCache[shokoEpisode.LocalID] = tmdbEpisodes = rawEpisodes is { Count: > 0 } ? SelectPreferredTmdbOrdering(rawEpisodes, preferredOrderingId) : [];
                }
                tmdbEpisode = tmdbEpisodes.ElementAtOrDefault(fileIndex);
            }
            result.Add(
                new FileMapping(video, [.. deduped.Select(item => item.Episode)], firstEpisode, coords, fileName, allowPart ? fileIndex + 1 : null, allowPart ? fileCount : 1, tmdbEpisode, video.IsVariation)
            );
        }
        // Deduplicate mappings by Video ID and Coordinates. This prevents duplicate VFS entries (v1/v2) for crossover series that have been consolidated into a single folder via VFS Overrides.
        return [.. result.DistinctBy(mapping => (mapping.Video.LocalID, mapping.Coords, mapping.PartIndex, mapping.IsVariation))];
    }

    /// <summary>Deduplicates a collection of episode-coordinate pairs sharing a single video file, prioritizing regular episodes and primary cross-referenced entries.</summary>
    /// <param name="episodes">The raw list of episode-coordinate pairs associated with the video file.</param>
    /// <param name="video">The video file metadata used to evaluate cross-reference priorities.</param>
    /// <returns>A prioritized list of unique episode-coordinate pairs.</returns>
    private static List<(IEpisode Episode, PlexCoords Coords)> DeduplicateByCoords(List<(IEpisode Episode, PlexCoords Coords)> episodes, IVideo video)
    {
        if (episodes.Count <= 1)
            return episodes;

        static int GetEpisodeTypePriority(EpisodeType type) =>
            type switch
            {
                EpisodeType.Episode => 0,
                EpisodeType.Special => 1,
                _ => 2,
            };

        var deduped = new List<(IEpisode Episode, PlexCoords Coords)>();
        var index = new Dictionary<(int, int), int>();
        var xrefPositions = video
            .CrossReferences?.Where(xref => xref.ShokoEpisode != null)
            .Select((xref, index) => (id: xref.ShokoEpisode!.ID, position: index))
            .ToDictionary(pair => pair.id, pair => pair.position);
        foreach (var entry in episodes)
        {
            var key = (entry.Coords.Season, entry.Coords.Episode);
            if (!index.TryGetValue(key, out var existingIndex))
            {
                index[key] = deduped.Count;
                deduped.Add(entry);
                continue;
            }

            int existingPosition = xrefPositions?.GetValueOrDefault(deduped[existingIndex].Episode.ID, int.MaxValue) ?? int.MaxValue;
            int entryPosition = xrefPositions?.GetValueOrDefault(entry.Episode.ID, int.MaxValue) ?? int.MaxValue;
            bool existingIsRange = deduped[existingIndex].Coords.EndEpisode.HasValue;
            bool entryIsRange = entry.Coords.EndEpisode.HasValue;

            // Keep an earlier cross-referenced single-coordinate episode over a secondary multi-episode range at the same starting coordinate
            if (existingIsRange != entryIsRange && (!entryIsRange ? entryPosition < existingPosition : existingPosition < entryPosition))
            {
                if (!entryIsRange && entryPosition < existingPosition)
                    deduped[existingIndex] = entry;
                continue;
            }

            int existingPriority = GetEpisodeTypePriority(deduped[existingIndex].Episode.Type);
            int entryPriority = GetEpisodeTypePriority(entry.Episode.Type);
            if (entryPriority < existingPriority)
            {
                deduped[existingIndex] = entry;
                continue;
            }
            if (entryPriority > existingPriority || xrefPositions == null)
                continue;

            if (entryPosition < int.MaxValue && (existingPosition == int.MaxValue || entryPosition < existingPosition))
                deduped[existingIndex] = entry;
        }
        // Reorder list so the first cross-referenced episode is the Primary
        if (xrefPositions != null && deduped.Count > 1)
        {
            var best = deduped
                .Select((item, itemIndex) => (item, index: itemIndex, typePriority: GetEpisodeTypePriority(item.Episode.Type), position: xrefPositions.GetValueOrDefault(item.Episode.ID, int.MaxValue)))
                .OrderBy(entry => entry.position)
                .ThenBy(entry => entry.typePriority)
                .First();
            if (best.index > 0)
            {
                deduped.RemoveAt(best.index);
                deduped.Insert(0, best.item);
            }
        }
        return deduped;
    }

    /// <summary>Determine Plex coordinates for episodes sharing a file.</summary>
    /// <param name="episodes">The collection of episodes.</param>
    /// <param name="metadataService">Optional metadata service used to verify manual override primary series presence.</param>
    /// <returns>Resolved coordinates.</returns>
    private static PlexCoords GetPlexCoordinatesForFile(IEnumerable<IEpisode> episodes, IMetadataService? metadataService = null)
    {
        var episodeList = (episodes ?? []).ToList();
        if (episodeList.Count == 0)
            return new PlexCoords
            {
                Season = 1,
                Episode = 1,
                EndEpisode = null,
            };

        bool hasShokoOrdering = episodeList.OfType<IShokoEpisode>().Any(shokoEpisode => shokoEpisode.PreferredOrdering is { IsDefault: false, SeasonNumber: not null });
        string? preferredOrderingId =
            !hasShokoOrdering && episodeList.OfType<IShokoEpisode>().Select(shokoEpisode => shokoEpisode.Series).FirstOrDefault() is { } series ? GetPreferredTmdbOrderingId(series) : null;
        bool hasCustomOverride = episodeList.Any(episode =>
            episode is IShokoEpisode { Series: { AnidbAnimeID: > 0 } shokoSeries } && OverrideHelper.GetCustomCoords(shokoSeries.AnidbAnimeID, episode.Type, episode.EpisodeNumber, metadataService).HasValue
        );

        if (!hasCustomOverride && !hasShokoOrdering && EnforceTmdbNumbering && episodeList.Select(episode => episode.Type).Distinct().Count() == 1)
        {
            var rawTmdbEpisodes = episodeList.OfType<IShokoEpisode>().SelectMany(shokoEpisode => shokoEpisode.GetLinkedEpisodes(MetadataSource.TMDB) ?? []).ToList();
            if (ResolveTmdbCoordinates(rawTmdbEpisodes, preferredOrderingId) is { } resolvedTmdbCoords)
                return resolvedTmdbCoords;
        }
        if (episodeList.Count == 1)
            return GetPlexCoordinates(episodeList[0], preferredOrderingId, metadataService: metadataService);
        var start = GetPlexCoordinates(episodeList[0], preferredOrderingId, metadataService: metadataService);
        var end = GetPlexCoordinates(episodeList[^1], preferredOrderingId, metadataService: metadataService);
        int? endEpisodeFinal = start.Season == end.Season ? end.Episode : null;
        return new PlexCoords
        {
            Season = start.Season,
            Episode = start.Episode,
            EndEpisode = endEpisodeFinal,
        };
    }

    /// <summary>Determines whether a filename contains a Plex-style split tag (e.g. "pt1").</summary>
    /// <param name="fileName">The filename to inspect.</param>
    /// <returns><c>true</c> if a split tag is present; otherwise, <c>false</c>.</returns>
    private static bool HasPlexSplitTag(string fileName) =>
        !string.IsNullOrWhiteSpace(fileName) && VfsHelper.PlexSplitTagRegex().IsMatch(Path.GetFileNameWithoutExtension(fileName).Replace('[', ' ').Replace(']', ' '));

    #endregion
}
