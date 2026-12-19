using System.Xml;
using System.Xml.Linq;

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

    /// <summary>Cached collection theme configuration entry from <see cref="PlexConstants.CollectionMetadataConfigs"/>.</summary>
    private static readonly PlexConstants.CollectionMetadataConfig s_collectionThemeConfig = PlexConstants.CollectionMetadataConfigs.First(static config => config.Prefix == "themes");

    /// <summary>All known hyphenated suffixes for local collection images ordered longest-first for base name extraction.</summary>
    private static readonly string[] s_collectionImageSuffixes =
    [
        .. PlexConstants.CollectionImageConfigs.SelectMany(static config => config.Suffixes).Where(static suffix => !string.IsNullOrEmpty(suffix)).OrderByDescending(static suffix => suffix.Length),
    ];

    /// <summary>Normalizes directory separators to forward slashes and trims trailing slashes for Plex-compatible path comparison.</summary>
    /// <param name="path">The filesystem path to normalize.</param>
    /// <returns>A normalized path string.</returns>
    public static string NormalizePathForPlex(string? path) => string.IsNullOrWhiteSpace(path) ? string.Empty : path.Replace('\\', '/').TrimEnd('/');

    /// <summary>Builds a Plex theme music URL from a linked TMDB series' TVDB cross-source ID when available.</summary>
    /// <param name="tmdbSeries">The linked TMDB series metadata, or <c>null</c>.</param>
    /// <returns>The <c>tvthemes.plexapp.com</c> MP3 URL, or <c>null</c> if no TVDB ID is present.</returns>
    public static string? GetTvdbThemeUrl(ISeries? tmdbSeries) => tmdbSeries?.GetCrossSourceID("tvdb", MetadataEntityType.Series) is { Length: > 0 } tvdbId ? $"https://tvthemes.plexapp.com/{tvdbId}.mp3" : null;

    /// <summary>Determines whether a file extension belongs to a supported <c>!CollectionMetadata</c> asset (artwork, <c>.mp3</c>, or <c>.nfo</c>).</summary>
    /// <param name="extension">The file extension including its leading dot.</param>
    /// <returns><c>true</c> if the extension is supported; otherwise, <c>false</c>.</returns>
    public static bool IsCollectionMetadataExtension(string? extension) =>
        !string.IsNullOrEmpty(extension)
        && (PlexConstants.LocalMediaAssets.Artwork.ContainsKey(extension) || extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) || extension.Equals(".nfo", StringComparison.OrdinalIgnoreCase));

    /// <summary>Strips any known collection asset suffix (such as <c>-poster</c>, <c>-logo</c>, or <c>-theme</c>) based on the file extension.</summary>
    /// <param name="baseName">The filename without extension.</param>
    /// <param name="extension">The file extension including its leading dot.</param>
    /// <returns>The trimmed base collection name or ID without its asset suffix.</returns>
    public static string StripCollectionMetadataSuffix(string baseName, string? extension) =>
        string.Equals(extension, ".nfo", StringComparison.OrdinalIgnoreCase) ? baseName.Trim()
        : string.Equals(extension, ".mp3", StringComparison.OrdinalIgnoreCase)
            ? (
                s_collectionThemeConfig.Suffixes.FirstOrDefault(suffix => !string.IsNullOrEmpty(suffix) && baseName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) is { } themeSuffix
                    ? baseName[..^themeSuffix.Length].Trim()
                    : baseName.Trim()
            )
        : StripCollectionImageSuffix(baseName);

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

    #region Collection Assets

    /// <summary>Parsed metadata overrides from a collection <c>.nfo</c> XML file.</summary>
    /// <param name="Title">Optional overridden collection display title.</param>
    /// <param name="Summary">Optional collection description.</param>
    /// <param name="ContentRating">Optional collection content rating (<c>&lt;mpaa&gt;</c>).</param>
    public sealed record CollectionNfoData(string? Title, string? Summary, string? ContentRating);

    /// <summary>Parses a collection <c>.nfo</c> XML file for <c>&lt;title&gt;</c>, <c>&lt;plot&gt;</c>, and <c>&lt;mpaa&gt;</c> overrides.</summary>
    /// <param name="nfoPath">The local filesystem path to the <c>.nfo</c> file.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe file access.</param>
    /// <param name="logger">Optional logger for warning on malformed XML files.</param>
    /// <returns>The parsed <see cref="CollectionNfoData"/> when at least one supported field is populated; otherwise, <c>null</c>.</returns>
    public static CollectionNfoData? ParseCollectionNfo(string? nfoPath, IFileSystem? fileSystem = null, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(nfoPath))
            return null;

        try
        {
            if (!(fileSystem?.FileExists(nfoPath) ?? File.Exists(nfoPath)))
                return null;

            using Stream stream = VfsShared.OpenReadShared(nfoPath, fileSystem);
            using var xmlReader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var document = XDocument.Load(xmlReader);
            var root = document.Root;
            if (root == null || !string.Equals(root.Name.LocalName, "collection", StringComparison.OrdinalIgnoreCase))
                return null;

            string? ReadElement(string elementName)
            {
                var value = root.Elements().FirstOrDefault(element => string.Equals(element.Name.LocalName, elementName, StringComparison.OrdinalIgnoreCase))?.Value;
                return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }

            string? title = ReadElement("title");
            string? summary = ReadElement("plot");
            string? contentRating = ReadElement("mpaa");
            return title == null && summary == null && contentRating == null ? null : new CollectionNfoData(title, summary, contentRating);
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "PlexHelper: Failed to parse collection NFO '{Path}'", nfoPath);
            return null;
        }
    }

    /// <summary>Locates and parses a local collection <c>.nfo</c> file matching the supplied collection identifiers.</summary>
    /// <param name="series">Optional Shoko series to restrict the root path search to.</param>
    /// <param name="collectionName">The collection name.</param>
    /// <param name="collectionId">The collection ID.</param>
    /// <param name="metadataService">Metadata service used to resolve roots.</param>
    /// <param name="globalRoots">Optional pre-resolved list of active VFS root directories.</param>
    /// <param name="fileSystem">Optional Shoko file system service.</param>
    /// <param name="seriesRootsCache">Optional per-run cache mapping series IDs to their resolved import roots.</param>
    /// <param name="directoryFilesCache">Optional per-run cache mapping collection metadata directories to their file paths.</param>
    /// <param name="groupTitleKeys">Optional pre-computed set of normalized Shoko group titles.</param>
    /// <param name="matchParsedTitle">When <c>true</c>, falls back to matching <c>.nfo</c> files whose parsed <c>&lt;title&gt;</c> equals <paramref name="collectionName"/>.</param>
    /// <param name="logger">Optional logger for warning on malformed XML files.</param>
    /// <returns>A tuple containing the matched <c>.nfo</c> path (if found) and parsed <see cref="CollectionNfoData"/> (if valid).</returns>
    public static (string? Path, CollectionNfoData? Data) LoadCollectionNfo(
        IShokoSeries? series,
        string collectionName,
        int collectionId,
        IMetadataService metadataService,
        IReadOnlyList<string>? globalRoots = null,
        IFileSystem? fileSystem = null,
        IDictionary<int, IReadOnlyList<string>>? seriesRootsCache = null,
        IDictionary<string, string[]>? directoryFilesCache = null,
        IReadOnlySet<string>? groupTitleKeys = null,
        bool matchParsedTitle = false,
        ILogger? logger = null
    )
    {
        string? nfoPath = FindCollectionNfoPath(series, collectionName, collectionId, metadataService, globalRoots, fileSystem, seriesRootsCache, directoryFilesCache, groupTitleKeys, matchParsedTitle);
        return (nfoPath, ParseCollectionNfo(nfoPath, fileSystem, logger));
    }

    /// <summary>Locate a local custom asset for a collection by matching against its explicit <c>c{id}</c> prefix, name, alternate name, or bare ID across active roots.</summary>
    /// <param name="series">Optional Shoko series to restrict the root path search to.</param>
    /// <param name="collectionName">The collection name.</param>
    /// <param name="collectionId">The collection ID.</param>
    /// <param name="suffixes">The allowed filename suffixes in lookup priority order.</param>
    /// <param name="isAllowedExtension">Predicate evaluating whether a candidate file extension is valid.</param>
    /// <param name="metadataService">Metadata service used to resolve roots.</param>
    /// <param name="globalRoots">Optional pre-resolved list of active VFS root directories.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe directory lookups.</param>
    /// <param name="seriesRootsCache">Optional per-run cache mapping series IDs to their resolved import roots.</param>
    /// <param name="directoryFilesCache">Optional per-run cache mapping collection metadata directories to their file paths.</param>
    /// <param name="alternateName">Optional alternate collection title (e.g. original Shoko group title when overridden by an NFO).</param>
    /// <param name="groupTitleKeys">Optional pre-computed set of normalized Shoko group titles used to prevent bare numeric titles like <c>86</c> from matching unrelated group IDs.</param>
    /// <returns>Path to the matched asset file or <c>null</c>.</returns>
    public static string? FindCollectionAssetPath(
        IShokoSeries? series,
        string collectionName,
        int collectionId,
        string[] suffixes,
        Func<string, bool> isAllowedExtension,
        IMetadataService metadataService,
        IReadOnlyList<string>? globalRoots = null,
        IFileSystem? fileSystem = null,
        IDictionary<int, IReadOnlyList<string>>? seriesRootsCache = null,
        IDictionary<string, string[]>? directoryFilesCache = null,
        string? alternateName = null,
        IReadOnlySet<string>? groupTitleKeys = null
    )
    {
        string? normalizedTitle = NormalizeCollectionKey(collectionName);
        string? normalizedAlternate = NormalizeCollectionKey(alternateName);
        if (string.Equals(normalizedAlternate, normalizedTitle, StringComparison.Ordinal))
            normalizedAlternate = null;

        int groupId = series?.TopLevelGroupID ?? 0;
        if (string.IsNullOrWhiteSpace(normalizedTitle) && string.IsNullOrWhiteSpace(normalizedAlternate) && collectionId <= 0 && groupId <= 0)
            return null;

        string? absoluteMetadataPath = VfsShared.ResolveCollectionMetadataAbsolutePath();
        List<string> metadataDirs;
        if (absoluteMetadataPath != null)
            metadataDirs = [absoluteMetadataPath];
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

            string metadataFolderName = VfsShared.ResolveCollectionMetadataFolderName();
            metadataDirs = [.. roots.Select(root => Path.Combine(root, metadataFolderName))];
        }

        bool HasGroupNamed(string bareDigits) =>
            groupTitleKeys?.Contains(bareDigits) ?? (metadataService.GetAllShokoGroups()?.Any(group => NormalizeCollectionKey(TextHelper.ResolveCollectionTitleFallback(group)) == bareDigits) == true);

        foreach (var metadataDir in metadataDirs)
        {
            string[] files;
            if (directoryFilesCache != null && directoryFilesCache.TryGetValue(metadataDir, out var cachedFiles))
                files = cachedFiles;
            else
            {
                if (fileSystem != null ? !fileSystem.DirectoryExists(metadataDir) : !Directory.Exists(metadataDir))
                {
                    directoryFilesCache?[metadataDir] = [];
                    continue;
                }
                files = fileSystem != null ? fileSystem.GetFilePaths(metadataDir) : [.. Directory.EnumerateFiles(metadataDir)];
                directoryFilesCache?[metadataDir] = files;
            }

            foreach (var suffix in suffixes)
            {
                string? nameMatch = null;
                string? bareIdMatch = null;

                foreach (var file in files)
                {
                    string extension = Path.GetExtension(file);
                    if (string.IsNullOrWhiteSpace(extension) || !isAllowedExtension(extension))
                        continue;
                    string baseName = Path.GetFileNameWithoutExtension(file);
                    if (string.IsNullOrWhiteSpace(baseName))
                        continue;

                    if (IsExplicitIdMatch(baseName, collectionId, suffix) || (series != null && IsExplicitIdMatch(baseName, groupId, suffix)))
                        return file;

                    if (
                        nameMatch == null
                        && (
                            (!string.IsNullOrWhiteSpace(normalizedTitle) && IsNameMatch(baseName, normalizedTitle, suffix))
                            || (!string.IsNullOrWhiteSpace(normalizedAlternate) && IsNameMatch(baseName, normalizedAlternate, suffix))
                        )
                    )
                        nameMatch = file;
                    else if (bareIdMatch == null && (IsBareIdMatch(baseName, collectionId, suffix, out var matchedDigits) || (series != null && IsBareIdMatch(baseName, groupId, suffix, out matchedDigits))))
                        if (!HasGroupNamed(matchedDigits))
                            bareIdMatch = file;
                }

                if (nameMatch != null)
                    return nameMatch;
                if (bareIdMatch != null)
                    return bareIdMatch;
            }
        }
        return null;
    }

    /// <summary>Locate a local custom image for a collection by matching against its name or ID across active roots, considering optional suffixes.</summary>
    /// <param name="series">Optional Shoko series to restrict the root path search to.</param>
    /// <param name="collectionName">The collection name.</param>
    /// <param name="collectionId">The collection ID.</param>
    /// <param name="suffixes">The allowed filename suffixes for this image type.</param>
    /// <param name="metadataService">Metadata service used to resolve roots.</param>
    /// <param name="globalRoots">Optional pre-resolved list of active VFS root directories.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe directory lookups.</param>
    /// <param name="seriesRootsCache">Optional per-run cache mapping series IDs to their resolved import roots.</param>
    /// <param name="directoryFilesCache">Optional per-run cache mapping collection metadata directories to their file paths.</param>
    /// <param name="alternateName">Optional alternate collection title.</param>
    /// <param name="groupTitleKeys">Optional pre-computed set of normalized Shoko group titles.</param>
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
        IDictionary<string, string[]>? directoryFilesCache = null,
        string? alternateName = null,
        IReadOnlySet<string>? groupTitleKeys = null
    ) =>
        FindCollectionAssetPath(
            series,
            collectionName,
            collectionId,
            suffixes,
            static extension => PlexConstants.LocalMediaAssets.Artwork.ContainsKey(extension),
            metadataService,
            globalRoots,
            fileSystem,
            seriesRootsCache,
            directoryFilesCache,
            alternateName,
            groupTitleKeys
        );

    /// <summary>Locate a local collection image by matching against a Shoko group ID or group title.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="groupId">The Shoko group identifier.</param>
    /// <param name="suffix">Optional image type suffix (e.g. -logo, -backdrop, -square).</param>
    /// <param name="metadataService">Metadata service used for root and override resolution.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe directory lookups.</param>
    /// <param name="seriesRootsCache">Optional per-run cache mapping series IDs to their resolved import roots.</param>
    /// <param name="directoryFilesCache">Optional per-run cache mapping collection metadata directories to their file paths.</param>
    /// <param name="groupTitleKeys">Optional pre-computed set of normalized Shoko group titles.</param>
    /// <returns>Path to poster or null.</returns>
    public static string? FindCollectionImagePathByGroup(
        IShokoSeries series,
        int groupId,
        string suffix,
        IMetadataService metadataService,
        IFileSystem? fileSystem = null,
        IDictionary<int, IReadOnlyList<string>>? seriesRootsCache = null,
        IDictionary<string, string[]>? directoryFilesCache = null,
        IReadOnlySet<string>? groupTitleKeys = null
    )
    {
        if (series == null || groupId <= 0)
            return null;

        string baseName = TextHelper.ResolveCollectionTitleFallback(series.TopLevelGroup) ?? string.Empty;
        var (_, nfoData) = LoadCollectionNfo(
            series,
            baseName,
            groupId,
            metadataService,
            fileSystem: fileSystem,
            seriesRootsCache: seriesRootsCache,
            directoryFilesCache: directoryFilesCache,
            groupTitleKeys: groupTitleKeys
        );
        return FindCollectionImagePath(
            series,
            baseName,
            groupId,
            [suffix],
            metadataService,
            fileSystem: fileSystem,
            seriesRootsCache: seriesRootsCache,
            directoryFilesCache: directoryFilesCache,
            alternateName: nfoData?.Title,
            groupTitleKeys: groupTitleKeys
        );
    }

    /// <summary>Locate a local collection <c>.nfo</c> file by matching against the collection name or ID across active roots.</summary>
    /// <param name="series">Optional Shoko series to restrict the root path search to.</param>
    /// <param name="collectionName">The collection name.</param>
    /// <param name="collectionId">The collection ID.</param>
    /// <param name="metadataService">Metadata service used to resolve roots.</param>
    /// <param name="globalRoots">Optional pre-resolved list of active VFS root directories.</param>
    /// <param name="fileSystem">Optional Shoko file system service.</param>
    /// <param name="seriesRootsCache">Optional per-run cache mapping series IDs to their resolved import roots.</param>
    /// <param name="directoryFilesCache">Optional per-run cache mapping collection metadata directories to their file paths.</param>
    /// <param name="groupTitleKeys">Optional pre-computed set of normalized Shoko group titles.</param>
    /// <param name="matchParsedTitle">When <c>true</c>, falls back to matching <c>.nfo</c> files whose parsed <c>&lt;title&gt;</c> equals <paramref name="collectionName"/>.</param>
    /// <returns>Path to the <c>.nfo</c> file or <c>null</c>.</returns>
    public static string? FindCollectionNfoPath(
        IShokoSeries? series,
        string collectionName,
        int collectionId,
        IMetadataService metadataService,
        IReadOnlyList<string>? globalRoots = null,
        IFileSystem? fileSystem = null,
        IDictionary<int, IReadOnlyList<string>>? seriesRootsCache = null,
        IDictionary<string, string[]>? directoryFilesCache = null,
        IReadOnlySet<string>? groupTitleKeys = null,
        bool matchParsedTitle = false
    )
    {
        if (
            FindCollectionAssetPath(
                series,
                collectionName,
                collectionId,
                [""],
                static extension => extension.Equals(".nfo", StringComparison.OrdinalIgnoreCase),
                metadataService,
                globalRoots,
                fileSystem,
                seriesRootsCache,
                directoryFilesCache,
                groupTitleKeys: groupTitleKeys
            ) is
            { } matchedPath
        )
            return matchedPath;

        if (!matchParsedTitle || NormalizeCollectionKey(collectionName) is not { } normalizedTarget)
            return null;

        IEnumerable<string> metadataDirs = VfsShared.ResolveCollectionMetadataAbsolutePath() is { } absolutePath
            ? [absolutePath]
            : (globalRoots ?? []).Select(static root => Path.Combine(root, VfsShared.ResolveCollectionMetadataFolderName()));

        foreach (var metadataDir in metadataDirs)
        {
            if (directoryFilesCache == null || !directoryFilesCache.TryGetValue(metadataDir, out var files))
                continue;

            foreach (var file in files)
                if (
                    Path.GetExtension(file).Equals(".nfo", StringComparison.OrdinalIgnoreCase)
                    && ParseCollectionNfo(file, fileSystem)?.Title is { Length: > 0 } parsedTitle
                    && NormalizeCollectionKey(parsedTitle) == normalizedTarget
                )
                    return file;
        }

        return null;
    }

    /// <summary>Locate a local collection theme <c>.mp3</c> file (with or without <c>-theme</c>) across active roots.</summary>
    /// <param name="series">Optional Shoko series to restrict the root path search to.</param>
    /// <param name="collectionName">The collection name.</param>
    /// <param name="collectionId">The collection ID.</param>
    /// <param name="metadataService">Metadata service used to resolve roots.</param>
    /// <param name="globalRoots">Optional pre-resolved list of active VFS root directories.</param>
    /// <param name="fileSystem">Optional Shoko file system service.</param>
    /// <param name="seriesRootsCache">Optional per-run cache mapping series IDs to their resolved import roots.</param>
    /// <param name="directoryFilesCache">Optional per-run cache mapping collection metadata directories to their file paths.</param>
    /// <param name="alternateName">Optional alternate collection title.</param>
    /// <param name="groupTitleKeys">Optional pre-computed set of normalized Shoko group titles.</param>
    /// <returns>Path to the <c>.mp3</c> file or <c>null</c>.</returns>
    public static string? FindCollectionThemePath(
        IShokoSeries? series,
        string collectionName,
        int collectionId,
        IMetadataService metadataService,
        IReadOnlyList<string>? globalRoots = null,
        IFileSystem? fileSystem = null,
        IDictionary<int, IReadOnlyList<string>>? seriesRootsCache = null,
        IDictionary<string, string[]>? directoryFilesCache = null,
        string? alternateName = null,
        IReadOnlySet<string>? groupTitleKeys = null
    ) =>
        FindCollectionAssetPath(
            series,
            collectionName,
            collectionId,
            s_collectionThemeConfig.Suffixes,
            static extension => extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase),
            metadataService,
            globalRoots,
            fileSystem,
            seriesRootsCache,
            directoryFilesCache,
            alternateName,
            groupTitleKeys
        );

    /// <summary>Locates the local <c>Theme.mp3</c> file for a Shoko series across its VFS paths or physical source directories, resolving symbolic links to their physical target.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="metadataService">Metadata service used for VFS path and active video resolution.</param>
    /// <param name="fileSystem">Optional Shoko file system service.</param>
    /// <returns>The resolved physical path to <c>Theme.mp3</c>, or <c>null</c> if none exists.</returns>
    public static string? FindSeriesThemePath(IShokoSeries? series, IMetadataService metadataService, IFileSystem? fileSystem = null)
    {
        if (series == null)
            return null;

        bool CheckThemeCandidate(string directory, out string resolvedPath)
        {
            foreach (var fileName in new[] { "Theme.mp3", "theme.mp3" })
            {
                string candidate = Path.Combine(directory, fileName);
                resolvedPath = candidate;
                if (fileSystem != null)
                {
                    if (fileSystem.GetFileStat(candidate) is null)
                        continue;
                    resolvedPath = fileSystem.ResolveSymbolicLink(candidate) ?? candidate;
                    if (fileSystem.FileExists(resolvedPath))
                        return true;
                }
                else
                {
                    if (!File.Exists(candidate))
                        continue;
                    resolvedPath = File.ResolveLinkTarget(candidate, returnFinalTarget: true)?.FullName ?? candidate;
                    if (File.Exists(resolvedPath))
                        return true;
                }
            }

            resolvedPath = string.Empty;
            return false;
        }

        foreach (string vfsPath in VfsShared.ResolveSeriesVfsPaths(series, metadataService))
            if (CheckThemeCandidate(vfsPath, out string resolvedVfsTheme))
                return resolvedVfsTheme;

        var checkedDirs = new HashSet<string>(VfsShared.PathComparer);
        foreach (var video in MapHelper.GetActiveVideos(series, metadataService))
        foreach (var file in video.Files ?? [])
        {
            string? importRoot = VfsShared.ResolveImportRootPath(file);
            string? sourceDir = !string.IsNullOrWhiteSpace(file.Path) ? Path.GetDirectoryName(file.Path) : null;
            if (string.IsNullOrWhiteSpace(sourceDir))
                continue;

            if (checkedDirs.Add(sourceDir) && CheckThemeCandidate(sourceDir, out string directTheme))
                return directTheme;

            if (VfsHelper.TryGetSeasonParentDirectory(sourceDir, importRoot, out string parentDir) && checkedDirs.Add(parentDir) && CheckThemeCandidate(parentDir, out string parentTheme))
                return parentTheme;
        }

        return null;
    }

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

    /// <summary>Determines whether a filename base explicitly targets a numeric ID via the <c>c</c> collection prefix and optional suffix.</summary>
    /// <param name="value">The base filename string.</param>
    /// <param name="id">The expected numeric ID.</param>
    /// <param name="suffix">The expected asset suffix.</param>
    /// <returns>True if the value matches <c>c{id}{suffix}</c>.</returns>
    private static bool IsExplicitIdMatch(string value, int id, string suffix) =>
        TryStripSuffix(value, suffix, out string text)
        && id > 0
        && text.StartsWith(PlexConstants.CollectionPrefix, StringComparison.OrdinalIgnoreCase)
        && int.TryParse(text[PlexConstants.CollectionPrefix.Length..], out int parsed)
        && parsed == id;

    /// <summary>Determines if a filename base matches a specific normalized title and suffix.</summary>
    /// <param name="baseName">The base filename string.</param>
    /// <param name="normalizedTitle">The normalized title to match against.</param>
    /// <param name="suffix">The expected image type suffix.</param>
    /// <returns>True if the value matches the title and suffix.</returns>
    private static bool IsNameMatch(string baseName, string normalizedTitle, string suffix) =>
        baseName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && NormalizeCollectionKey(suffix != "" ? baseName[..^suffix.Length].Trim() : baseName) == normalizedTitle;

    /// <summary>Determines whether a filename base is a bare numeric ID (without the <c>c</c> prefix) matching <paramref name="id"/> and <paramref name="suffix"/>.</summary>
    /// <param name="value">The base filename string.</param>
    /// <param name="id">The expected numeric ID.</param>
    /// <param name="suffix">The expected asset suffix.</param>
    /// <param name="bareDigits">Outputs the matched bare numeric string.</param>
    /// <returns>True if the value matches <c>{id}{suffix}</c>.</returns>
    private static bool IsBareIdMatch(string value, int id, string suffix, out string bareDigits)
    {
        bareDigits = string.Empty;
        if (id <= 0 || !TryStripSuffix(value, suffix, out string text) || !int.TryParse(text, out int parsed) || parsed != id)
            return false;

        bareDigits = text;
        return true;
    }

    /// <summary>Strips a required asset suffix from <paramref name="value"/>.</summary>
    /// <param name="value">The base filename string.</param>
    /// <param name="suffix">The required asset suffix (empty for none).</param>
    /// <param name="stripped">Outputs the trimmed stem without <paramref name="suffix"/>.</param>
    /// <returns><c>true</c> if the suffix matched or was empty; otherwise, <c>false</c>.</returns>
    private static bool TryStripSuffix(string value, string suffix, out string stripped)
    {
        string text = value.Trim();
        if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            stripped = text[..^suffix.Length].Trim();
            return true;
        }

        stripped = string.Empty;
        return suffix == "";
    }

    #endregion
}
