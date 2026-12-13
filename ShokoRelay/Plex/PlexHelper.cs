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
        var numSpan =
            idPart.StartsWith(PlexConstants.EpisodePrefix, StringComparison.OrdinalIgnoreCase) ? idPart[PlexConstants.EpisodePrefix.Length..]
            : idPart.StartsWith(PlexConstants.MoviePrefix, StringComparison.OrdinalIgnoreCase) ? idPart[PlexConstants.MoviePrefix.Length..]
            : [];
        if (numSpan.IsEmpty)
            return null;

        int partIndex = numSpan.IndexOf(PlexConstants.PartPrefix, StringComparison.OrdinalIgnoreCase);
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

    #endregion

    #region Path & String Utils

    /// <summary>All known hyphenated suffixes for local collection images ordered longest-first for base name extraction.</summary>
    private static readonly string[] s_collectionImageSuffixes =
    [
        .. PlexConstants.CollectionImageConfigs.SelectMany(static config => config.Suffixes).Where(static suffix => !string.IsNullOrEmpty(suffix)).OrderByDescending(static suffix => suffix.Length),
    ];

    /// <summary>Normalizes directory separators to forward slashes and trims trailing slashes for Plex-compatible path comparison.</summary>
    /// <param name="path">The filesystem path to normalize.</param>
    /// <returns>A normalized path string.</returns>
    public static string NormalizePathForPlex(string? path) => string.IsNullOrWhiteSpace(path) ? string.Empty : path.Replace('\\', '/').TrimEnd('/');

    /// <summary>Strips any known collection artwork suffix (such as <c>-poster</c> or <c>-logo</c>) from a filename base.</summary>
    /// <param name="baseName">The filename without extension.</param>
    /// <returns>The trimmed base collection name or ID without its artwork suffix.</returns>
    public static string StripCollectionImageSuffix(string baseName)
    {
        foreach (var suffix in s_collectionImageSuffixes)
            if (baseName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return baseName[..^suffix.Length].Trim();
        return baseName;
    }

    /// <summary>Checks if a Plex string value (which mimics a boolean, e.g. "1") represents true.</summary>
    /// <param name="value">The Plex string value to check.</param>
    /// <returns>True if the string equals "1"; otherwise, false.</returns>
    public static bool IsPlexTrue(string? value) => string.Equals(value, "1", StringComparison.Ordinal);

    /// <summary>Splits the configured newline-delimited <see cref="AdvancedConfig.CollectionExclusions"/> into trimmed keyword entries.</summary>
    /// <returns>An array of non-empty collection exclusion keywords.</returns>
    public static string[] GetExcludedCollectionKeywords() => (Settings.Advanced.CollectionExclusions ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Determines if a collection title matches any user-configured exclusion keywords.</summary>
    /// <param name="collectionTitle">The collection title to evaluate.</param>
    /// <param name="excludedKeywords">Optional pre-split array of exclusion keywords.</param>
    /// <returns>True if the collection matches an exclusion keyword and should be protected.</returns>
    public static bool IsCollectionExcluded(string? collectionTitle, string[]? excludedKeywords = null)
    {
        if (string.IsNullOrWhiteSpace(collectionTitle))
            return false;

        var keywords = excludedKeywords ?? GetExcludedCollectionKeywords();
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
    /// <param name="seriesRootsCache">Optional per-run cache mapping series IDs to their resolved import roots.</param>
    /// <param name="directoryFilesCache">Optional per-run cache mapping collection image directories to their file paths.</param>
    /// <returns>Path to poster or null.</returns>
    public static string? FindCollectionImagePathByGroup(
        IShokoSeries series,
        int groupId,
        string suffix,
        IMetadataService metadataService,
        IFileSystem? fileSystem = null,
        IDictionary<int, IReadOnlyList<string>>? seriesRootsCache = null,
        IDictionary<string, string[]>? directoryFilesCache = null
    ) =>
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
                fileSystem: fileSystem,
                seriesRootsCache: seriesRootsCache,
                directoryFilesCache: directoryFilesCache
            );

    #endregion

    #region Internal Helpers

    /// <summary>Sanitizes and normalizes a collection title string for comparison.</summary>
    /// <param name="value">The raw collection title.</param>
    /// <returns>The normalized collection key, or null if empty.</returns>
    internal static string? NormalizeCollectionKey(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && TextHelper.CondenseSpaces(new string([.. value.Where(static character => !VfsHelper.InvalidFileNameChars.Contains(character))]).Trim()) is var cleaned
        && cleaned.Length > 0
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
        return int.TryParse(text.StartsWith(PlexConstants.CollectionPrefix, StringComparison.OrdinalIgnoreCase) ? text[PlexConstants.CollectionPrefix.Length..] : text, out int parsed) && parsed == id;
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
