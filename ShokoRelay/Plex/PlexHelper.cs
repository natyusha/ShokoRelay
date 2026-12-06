namespace ShokoRelay.Plex;

/// <summary>Miscellaneous utility routines used by Plex-facing code.</summary>
public static partial class PlexHelper
{
    #region ID Parsing/Extraction

    /// <summary>Parse a Plex GUID string and return the embedded Shoko series ID using zero-allocation span parsing.</summary>
    /// <param name="guid">Plex GUID.</param>
    /// <returns>Extracted ID or null.</returns>
    public static int? ExtractShokoSeriesIdFromGuid(string? guid)
    {
        if (string.IsNullOrWhiteSpace(guid))
            return null;

        var span = guid.AsSpan();
        int index = span.IndexOf("/show/");
        if (index < 0)
            return null;

        var idSpan = span[(index + 6)..];
        int end = 0;
        while (end < idSpan.Length && char.IsAsciiDigit(idSpan[end]))
            end++;

        return end > 0 && int.TryParse(idSpan[..end], out int id) ? id : null;
    }

    /// <summary>Parse Shoko episode ID from a Plex episode or movie GUID using zero-allocation span parsing.</summary>
    /// <param name="guid">Plex GUID.</param>
    /// <returns>Extracted ID or null.</returns>
    public static int? ExtractShokoEpisodeIdFromGuid(string? guid)
    {
        if (string.IsNullOrWhiteSpace(guid))
            return null;

        var span = guid.AsSpan();
        int slashIndex = span.LastIndexOf('/');
        if (slashIndex < 0 || slashIndex >= span.Length - 2)
            return null;

        var idPart = span[(slashIndex + 1)..];
        if (idPart[0] is not ('e' or 'm'))
            return null;

        var numSpan = idPart[1..];
        int partIndex = numSpan.IndexOf('p');
        if (partIndex >= 0)
            numSpan = numSpan[..partIndex];

        return int.TryParse(numSpan, out int id) ? id : null;
    }

    /// <summary>Determines if a rating key represents an episode.</summary>
    /// <param name="ratingKey">The rating key to check.</param>
    /// <returns>True if the key represents an episode.</returns>
    public static bool IsEpisodeKey(string ratingKey) =>
        ratingKey.StartsWith(PlexConstants.EpisodePrefix, StringComparison.OrdinalIgnoreCase)
        || ratingKey.StartsWith(PlexConstants.AniDbPrefix + PlexConstants.EpisodePrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Determines if a rating key represents a standalone movie mapped from an episode.</summary>
    /// <param name="ratingKey">The rating key to check.</param>
    /// <returns>True if the key represents a movie.</returns>
    public static bool IsMovieKey(string ratingKey) => ratingKey.StartsWith(PlexConstants.MoviePrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Determines whether the specified Plex library agent identifier belongs to Shoko Relay (base or custom-named options provider).</summary>
    /// <param name="agent">The Plex library agent identifier string.</param>
    /// <returns><c>true</c> if the agent belongs to Shoko Relay; otherwise, <c>false</c>.</returns>
    public static bool IsShokoAgent(string? agent) =>
        !string.IsNullOrWhiteSpace(agent)
        && (agent.Equals(ShokoRelayConstants.AgentScheme, StringComparison.OrdinalIgnoreCase) || agent.StartsWith(ShokoRelayConstants.AgentScheme + ".", StringComparison.OrdinalIgnoreCase));

    /// <summary>Extracts the corresponding Shoko Series ID from any valid Plex Rating Key.</summary>
    /// <remarks>
    ///   <b>Supported RatingKey Formats:</b>
    ///   - <c>123</c>    (Shoko Series ID)       / <c>a123</c>    (AniDB Series ID)
    ///   - <c>123s4</c>  (Shoko Series Season 4) / <c>a123s4</c>  (AniDB Series Season 4)
    ///   - <c>e567</c>   (Shoko Episode ID)      / <c>ae567</c>   (AniDB Episode ID)
    ///   - <c>e567p2</c> (Shoko Episode Part 2)  / <c>ae567p2</c> (AniDB Episode Part 2)
    ///   - <c>m890</c>   (Shoko Episode ID mapped as a Movie)
    ///   - <i>AniDB IDs resolve to Shoko IDs and must be known to Shoko</i>
    /// </remarks>
    /// <param name="ratingKey">Plex rating key representing a show, season, episode, or movie.</param>
    /// <param name="metadataService">The metadata service used to look up episodes/series.</param>
    /// <returns>The resolved Shoko Series ID, or 0 if not found.</returns>
    public static int ExtractShokoSeriesIdFromRatingKey(string ratingKey, IMetadataService metadataService)
    {
        if (string.IsNullOrWhiteSpace(ratingKey))
            return 0;

        bool isMovie = IsMovieKey(ratingKey);
        if (isMovie || IsEpisodeKey(ratingKey))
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

    #endregion

    #region Path & String Utils

    /// <summary>Normalizes directory separators to forward slashes and trims trailing slashes for Plex-compatible path comparison.</summary>
    /// <param name="path">The filesystem path to normalize.</param>
    /// <returns>A normalized path string.</returns>
    public static string NormalizePathForPlex(string? path) => string.IsNullOrWhiteSpace(path) ? string.Empty : path.Replace('\\', '/').TrimEnd('/');

    /// <summary>Checks if a Plex string value (which mimics a boolean, e.g. "1") represents true.</summary>
    /// <param name="value">The Plex string value to check.</param>
    /// <returns>True if the string equals "1"; otherwise, false.</returns>
    public static bool IsPlexTrue(string? value) => string.Equals(value, "1", StringComparison.Ordinal);

    /// <summary>Determines if a collection title matches any user-configured exclusion keywords.</summary>
    /// <param name="collectionTitle">The collection title to evaluate.</param>
    /// <param name="excludedKeywords">Optional pre-split array of exclusion keywords.</param>
    /// <returns>True if the collection matches an exclusion keyword and should be protected.</returns>
    public static bool IsCollectionExcluded(string? collectionTitle, string[]? excludedKeywords = null)
    {
        if (string.IsNullOrWhiteSpace(collectionTitle))
            return false;

        var keywords = excludedKeywords ?? (Settings.Advanced.CollectionExclusions ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (keywords.Length == 0)
            return false;

        for (int keywordIndex = 0; keywordIndex < keywords.Length; keywordIndex++)
            if (collectionTitle.Contains(keywords[keywordIndex], StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    #endregion

    #region Poster Discovery

    /// <summary>Locate a local custom image for a collection by matching against its name or ID across active roots, considering optional suffixes.</summary>
    /// <param name="series">Optional Shoko series to restrict the root path search to.</param>
    /// <param name="collectionName">The collection name.</param>
    /// <param name="collectionId">The collection ID.</param>
    /// <param name="suffixes">The allowed filename suffixes for this image type.</param>
    /// <param name="metadataService">Metadata service used to resolve roots.</param>
    /// <param name="globalRoots">Optional pre-resolved list of active VFS root directories.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe directory lookups.</param>
    /// <param name="seriesRootsCache">Optional per-run cache mapping series IDs to their resolved import roots.</param>
    /// <param name="directoryFilesCache">Optional per-run cache mapping collection image directories to their file paths.</param>
    /// <returns>Path to poster file or null.</returns>
    public static string? FindCollectionImagePath(
        IShokoSeries? series,
        string collectionName,
        int collectionId,
        string[] suffixes,
        IMetadataService metadataService,
        IReadOnlyList<string>? globalRoots = null,
        IFileSystem? fileSystem = null,
        IDictionary<int, IReadOnlyList<string>>? seriesRootsCache = null,
        IDictionary<string, string[]>? directoryFilesCache = null
    )
    {
        string? normalizedTitle = NormalizeCollectionKey(collectionName);
        int groupId = series?.TopLevelGroupID ?? 0;
        if (string.IsNullOrWhiteSpace(normalizedTitle) && collectionId <= 0 && groupId <= 0)
            return null;

        string? absolutePostersPath = VfsShared.ResolveCollectionImagesAbsolutePath();
        List<string> posterDirs;
        if (absolutePostersPath != null)
            posterDirs = [absolutePostersPath];
        else
        {
            IReadOnlyList<string> roots =
                series != null
                    ? (
                        seriesRootsCache != null
                            ? (seriesRootsCache.TryGetValue(series.LocalID, out var cachedRoots) ? cachedRoots : seriesRootsCache[series.LocalID] = [.. ResolveImportRoots(series, metadataService)])
                            : [.. ResolveImportRoots(series, metadataService)]
                    )
                    : globalRoots ?? [.. (metadataService.GetAllShokoSeries() ?? []).SelectMany(shokoSeries => ResolveImportRoots(shokoSeries, metadataService)).Distinct(VfsShared.PathComparer)];

            if (roots.Count == 0)
                return null;

            string postersFolderName = VfsShared.ResolveCollectionImagesFolderName();
            posterDirs = [.. roots.Select(root => Path.Combine(root, postersFolderName))];
        }

        foreach (var postersPath in posterDirs)
        {
            string[] files;
            if (directoryFilesCache != null && directoryFilesCache.TryGetValue(postersPath, out var cachedFiles))
                files = cachedFiles;
            else
            {
                if (fileSystem != null ? !fileSystem.DirectoryExists(postersPath) : !Directory.Exists(postersPath))
                {
                    directoryFilesCache?[postersPath] = [];
                    continue;
                }
                files = fileSystem != null ? fileSystem.GetFilePaths(postersPath) : [.. Directory.EnumerateFiles(postersPath)];
                directoryFilesCache?[postersPath] = files;
            }

            foreach (var file in files)
            {
                string extension = Path.GetExtension(file);
                if (string.IsNullOrWhiteSpace(extension) || !PlexConstants.LocalMediaAssets.Artwork.ContainsKey(extension))
                    continue;
                string baseName = Path.GetFileNameWithoutExtension(file);
                if (string.IsNullOrWhiteSpace(baseName))
                    continue;

                foreach (var suffix in suffixes)
                    if (
                        IsIdMatch(baseName, collectionId, suffix)
                        || (!string.IsNullOrWhiteSpace(normalizedTitle) && IsNameMatch(baseName, normalizedTitle, suffix))
                        || (series != null && IsIdMatch(baseName, groupId, suffix))
                    )
                        return file;
            }
        }
        return null;
    }

    /// <summary>Locate a local collection image by matching against a Shoko group ID or group title.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="groupId">The Shoko group identifier.</param>
    /// <param name="suffix">Optional image type suffix (e.g. -logo, -backdrop, -square).</param>
    /// <param name="metadataService">Metadata service used for root and override resolution.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe directory lookups.</param>
    /// <returns>Path to poster or null.</returns>
    public static string? FindCollectionImagePathByGroup(IShokoSeries series, int groupId, string suffix, IMetadataService metadataService, IFileSystem? fileSystem = null) =>
        series == null || groupId <= 0
            ? null
            : FindCollectionImagePath(
                series,
                (series.TopLevelGroup != null ? TextHelper.ResolveCollectionTitle(series.TopLevelGroup) : null)
                    ?? series.TopLevelGroup?.PreferredTitle?.Value
                    ?? series.TopLevelGroup?.DefaultTitle?.Value
                    ?? string.Empty,
                groupId,
                [suffix],
                metadataService,
                fileSystem: fileSystem
            );

    /// <summary>Build a filesystem path for a collection image (poster, logo, or backdrop).</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="collectionName">Collection name.</param>
    /// <param name="collectionId">Collection ID.</param>
    /// <param name="suffix">Optional image type suffix (e.g. -logo, -backdrop, -square).</param>
    /// <param name="suffixes">The prioritized array of all allowed local filename suffixes.</param>
    /// <param name="metadataService">Metadata service used for root and override resolution.</param>
    /// <param name="allowPrimarySeriesFallback">Whether to use primary series poster as fallback.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe directory lookups.</param>
    /// <param name="allowGroupPreferred">Whether to use a preferred image explicitly configured on the Shoko group before falling back to the primary series.</param>
    /// <param name="seriesRootsCache">Optional per-run cache mapping series IDs to their resolved import roots.</param>
    /// <param name="directoryFilesCache">Optional per-run cache mapping collection image directories to their file paths.</param>
    /// <returns>Local filesystem path string or null.</returns>
    public static string? GetCollectionImage(
        IShokoSeries series,
        string collectionName,
        int collectionId,
        string suffix,
        string[] suffixes,
        IMetadataService metadataService,
        bool allowPrimarySeriesFallback = true,
        IFileSystem? fileSystem = null,
        bool allowGroupPreferred = true,
        IDictionary<int, IReadOnlyList<string>>? seriesRootsCache = null,
        IDictionary<string, string[]>? directoryFilesCache = null
    )
    {
        if (series == null || metadataService == null)
            return null;
        var posterPath = FindCollectionImagePath(
            series,
            collectionName,
            collectionId,
            suffixes,
            metadataService,
            fileSystem: fileSystem,
            seriesRootsCache: seriesRootsCache,
            directoryFilesCache: directoryFilesCache
        );
        if (!string.IsNullOrWhiteSpace(posterPath))
            return posterPath;

        ImageEntityType? imageType =
            suffix is "-logo" or "-clearlogo" ? ImageEntityType.Logo
            : suffix is "-art" or "-backdrop" or "-background" or "-fanart" ? ImageEntityType.Backdrop
            : suffix is "" or "-folder" or "-poster" or "-show" ? ImageEntityType.Primary
            : null;

        if (!imageType.HasValue || (!allowGroupPreferred && !allowPrimarySeriesFallback))
            return null;

        var group = metadataService.GetShokoGroupByID(series.TopLevelGroupID);
        if (allowGroupPreferred && group.GetPreferredOwnImage(imageType.Value) is { LocalPath: { Length: > 0 } groupImagePath })
            return groupImagePath;

        if (allowPrimarySeriesFallback)
        {
            var primarySeries = TextHelper.ResolvePrimarySeries(group) ?? series;

            var image = ImageHelper.FilterImagesByLanguage(primarySeries.GetAvailableImages(imageType.Value), Settings.TmdbImageLanguage, false).FirstOrDefault()
                ?? ImageHelper
                    .FilterImagesByLanguage(primarySeries.GetLinkedMovies(MetadataSource.TMDB).FirstOrDefault()?.GetAvailableImages(imageType.Value) ?? [], Settings.TmdbImageLanguage, false)
                    .FirstOrDefault();

            if (image != null && !string.IsNullOrWhiteSpace(image.LocalPath))
                return image.LocalPath;
        }
        return null;
    }

    #endregion

    #region Internal Helpers

    /// <summary>Sanitizes and normalizes a collection title string for comparison.</summary>
    /// <param name="value">The raw collection title.</param>
    /// <returns>The normalized collection key, or null if empty.</returns>
    private static string? NormalizeCollectionKey(string? value) =>
        !string.IsNullOrWhiteSpace(value) && TextHelper.CondenseSpaces(new string([.. value.Where(character => !VfsHelper.InvalidFileNameChars.Contains(character))]).Trim()) is var cleaned && cleaned.Length > 0
            ? cleaned.ToLowerInvariant()
            : null;

    /// <summary>Determine the filesystem import roots for a series.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="metadataService">Metadata service used for root and override resolution.</param>
    /// <returns>Unique set of root paths.</returns>
    private static HashSet<string> ResolveImportRoots(IShokoSeries series, IMetadataService metadataService)
    {
        var roots = new HashSet<string>(VfsShared.PathComparer);
        foreach (var video in MapHelper.GetActiveVideos(series, metadataService))
        foreach (var file in video.Files ?? [])
            if (file != null && VfsShared.ResolveImportRootPath(file) is string importRoot)
                roots.Add(importRoot);
        return roots;
    }

    /// <summary>Determines if a filename base matches a specific ID and suffix.</summary>
    /// <param name="value">The base filename string.</param>
    /// <param name="id">The expected numeric ID.</param>
    /// <param name="suffix">The expected image type suffix.</param>
    /// <returns>True if the value matches the ID and suffix.</returns>
    private static bool IsIdMatch(string value, int id, string suffix)
    {
        if (id <= 0)
            return false;
        string text = value.Trim();
        if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            text = text[..^suffix.Length].Trim();
        else if (suffix != "")
            return false;
        return int.TryParse(text.StartsWith("c", StringComparison.OrdinalIgnoreCase) ? text[1..] : text, out int parsed) && parsed == id;
    }

    /// <summary>Determines if a filename base matches a specific normalized title and suffix.</summary>
    /// <param name="baseName">The base filename string.</param>
    /// <param name="normalizedTitle">The normalized title to match against.</param>
    /// <param name="suffix">The expected image type suffix.</param>
    /// <returns>True if the value matches the title and suffix.</returns>
    private static bool IsNameMatch(string baseName, string normalizedTitle, string suffix) =>
        baseName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && NormalizeCollectionKey(suffix != "" ? baseName[..^suffix.Length].Trim() : baseName) == normalizedTitle;

    #endregion
}
