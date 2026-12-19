using Shoko.Abstractions.FileSystem;

namespace ShokoRelay.AnimeThemes;

public partial class AnimeThemesMapping
{
    #region Player Tree State

    /// <summary>Display group label for themes whose series are not in the local Shoko collection.</summary>
    private const string MissingCollectionLabel = "Missing from Collection";

    /// <summary>Lock object synchronizing reads and writes to the AnimeThemes favourites file.</summary>
    private static readonly Lock s_favsLock = new();

    /// <summary>Monotonically incremented counter tracking favourites updates for ETag generation.</summary>
    private static long s_favsVersion;

    /// <summary>Monotonically incremented counter tracking cached WebM tree rebuilds for ETag generation.</summary>
    private static long s_cachedWebmVersion;

    /// <summary>Cached pre-sorted WebM tree item list to keep Player loads instant.</summary>
    private static object? s_cachedWebmItems;

    /// <summary>Mapping CSV version associated with <see cref="s_cachedWebmItems"/>.</summary>
    private static long s_lastWebmMapVersion = -1;

    /// <summary>WebM cache version associated with <see cref="s_cachedWebmItems"/>.</summary>
    private static long s_lastWebmCacheVersion = -1;

    /// <summary>Configuration instance snapshot associated with <see cref="s_cachedWebmItems"/>.</summary>
    private static RelayConfig? s_lastWebmSettings;

    /// <summary>Blueprint save version associated with <see cref="s_cachedWebmItems"/>.</summary>
    private static long s_lastWebmBlueprintVersion = -1;

    /// <summary>Monotonic tick timestamp when <see cref="s_cachedWebmItems"/> was built.</summary>
    private static long s_cachedWebmTicks;

    /// <summary>Lock synchronizing rebuilds of the cached WebM tree payload.</summary>
    private static readonly Lock s_webmCacheLock = new();

    /// <summary>Normalized player tree item payload pre-sorted and pre-indexed for the standalone video player.</summary>
    /// <param name="Group">Shoko group title or missing-collection label.</param>
    /// <param name="Series">Resolved series display title.</param>
    /// <param name="SeriesId">Shoko Series ID, or <c>0</c> if missing from collection.</param>
    /// <param name="AnidbId">AniDB anime ID.</param>
    /// <param name="File">Unescaped display filename without extension.</param>
    /// <param name="RelPath">Relative source path inside the AnimeThemes root.</param>
    /// <param name="FolderSegments">Ordered folder path segments for source-folder view.</param>
    /// <param name="FolderSortKey">Chronological and alphabetical sort key for source-folder view.</param>
    /// <param name="SearchIndex">Pre-computed lowercase search text stripped of zero-width formatting characters.</param>
    /// <param name="Path">Normalized filesystem path used by the streaming endpoint.</param>
    /// <param name="VideoId">AnimeThemes video identifier.</param>
    /// <param name="Tags">Active attribute tag keywords (<c>nc</c>, <c>lyrics</c>, <c>subs</c>, <c>uncen</c>, <c>nsfw</c>, <c>spoil</c>, <c>trans</c>, <c>over</c>).</param>
    /// <param name="Nc">No Credits flag.</param>
    /// <param name="Lyrics">Karaoke lyrics flag.</param>
    /// <param name="Subs">Subtitles flag.</param>
    /// <param name="Uncen">Uncensored flag.</param>
    /// <param name="Nsfw">NSFW flag.</param>
    /// <param name="Spoiler">Spoiler flag.</param>
    /// <param name="Trans">Transitional overlap flag.</param>
    /// <param name="Over">Full overlap flag.</param>
    private sealed record WebmTreeItem(
        string Group,
        string Series,
        int SeriesId,
        int AnidbId,
        string File,
        string? RelPath,
        string[] FolderSegments,
        string FolderSortKey,
        string SearchIndex,
        string Path,
        int VideoId,
        string[] Tags,
        bool Nc,
        bool Lyrics,
        bool Subs,
        bool Uncen,
        bool Nsfw,
        bool Spoiler,
        bool Trans,
        bool Over
    );

    #endregion

    #region Player Tree & Favourites

    /// <summary>Returns the cached or rebuilt WebM player tree payload alongside an ETag and <c>304 Not Modified</c> check.</summary>
    /// <param name="ifNoneMatch">Optional <c>If-None-Match</c> header values supplied by the client.</param>
    /// <returns>A tuple describing whether the client copy matched, the active ETag, cached items, favourites, and playback mode.</returns>
    public (bool NotModified, string ETag, object? Items, List<int> Favourites, string PlaybackMode) GetWebmTree(IEnumerable<string?>? ifNoneMatch = null)
    {
        var currentSettings = Settings;
        long mapVersion = MappingVersion;
        long webmVersion = WebmCacheVersion;
        long blueprintVersion = VfsShared.BlueprintVersion;
        long favsVersion = Volatile.Read(ref s_favsVersion);
        long nowTicks = Environment.TickCount64;
        string playbackMode = currentSettings.Playback.AnimeThemesWebmMode;
        object? cachedItems = null;
        long cachedTreeVersion;

        lock (s_webmCacheLock)
            if (
                s_cachedWebmItems != null
                && ReferenceEquals(s_lastWebmSettings, currentSettings)
                && s_lastWebmMapVersion == mapVersion
                && s_lastWebmCacheVersion == webmVersion
                && s_lastWebmBlueprintVersion == blueprintVersion
                && nowTicks - s_cachedWebmTicks < 30_000
            )
            {
                cachedItems = s_cachedWebmItems;
                cachedTreeVersion = s_cachedWebmVersion;
            }
            else
                cachedTreeVersion = 0;

        if (cachedItems != null)
        {
            string cachedEtag = $"\"wt{cachedTreeVersion}-fav{favsVersion}-{playbackMode}\"";
            return ifNoneMatch?.Any(tag => string.Equals(tag, cachedEtag, StringComparison.Ordinal)) == true
                ? (true, cachedEtag, null, [], playbackMode)
                : (false, cachedEtag, cachedItems, GetFavouriteIds(), playbackMode);
        }

        var sortedItems = BuildWebmTreeItems(Path.Combine(configProvider.ConfigDirectory, ShokoRelayConstants.FileAtMapping), Path.Combine(configProvider.CacheDirectory, ShokoRelayConstants.FileAtWebmCache));

        lock (s_webmCacheLock)
        {
            s_cachedWebmItems = sortedItems;
            s_lastWebmSettings = currentSettings;
            s_lastWebmMapVersion = mapVersion;
            s_lastWebmCacheVersion = webmVersion;
            s_lastWebmBlueprintVersion = blueprintVersion;
            s_cachedWebmTicks = Environment.TickCount64;
            cachedTreeVersion = ++s_cachedWebmVersion;
        }

        string etag = $"\"wt{cachedTreeVersion}-fav{favsVersion}-{playbackMode}\"";
        return (false, etag, sortedItems, GetFavouriteIds(), playbackMode);
    }

    /// <summary>Reads the list of favourited AnimeThemes video IDs from disk under synchronization.</summary>
    /// <returns>The list of favourited video IDs.</returns>
    public List<int> GetFavouriteIds()
    {
        string path = Path.Combine(configProvider.ConfigDirectory, ShokoRelayConstants.FileAtFavs);
        lock (s_favsLock)
            return ReadFavouriteIdsUnlocked(path);
    }

    /// <summary>Toggles a <paramref name="videoId"/> in <see cref="ShokoRelayConstants.FileAtFavs"/> and bumps the favourites ETag version.</summary>
    /// <param name="videoId">The AnimeThemes video ID to toggle.</param>
    /// <returns><c>true</c> if the video is now favourited; otherwise, <c>false</c>.</returns>
    public bool ToggleFavourite(int videoId)
    {
        string path = Path.Combine(configProvider.ConfigDirectory, ShokoRelayConstants.FileAtFavs);
        lock (s_favsLock)
        {
            var ids = new HashSet<int>(ReadFavouriteIdsUnlocked(path));
            bool added = ids.Add(videoId);
            if (!added)
                ids.Remove(videoId);

            VfsShared.WriteLinesAtomic(path, ids.Order().Select(static id => id.ToString()));
            Interlocked.Increment(ref s_favsVersion);
            return added;
        }
    }

    #endregion

    #region Player Tree Helpers

    /// <summary>Parses the AnimeThemes mapping CSV and WebM cache, appends unmapped local files, and returns pre-sorted player item payloads.</summary>
    /// <param name="mapPath">Absolute path to the mapping CSV.</param>
    /// <param name="cachePath">Absolute path to the WebM cache file.</param>
    /// <returns>The sorted projected item list ready for JSON serialization.</returns>
    private object BuildWebmTreeItems(string mapPath, string cachePath)
    {
        var items = new List<WebmTreeItem>();
        var seriesTitleCache = new Dictionary<int, (string GroupTitle, string SeriesTitle, int AniDbId)>();
        var seenSeriesVideoKeys = new HashSet<(int SeriesId, int VideoId)>();
        var videoIdToRelativePath = new Dictionary<int, string>();
        List<AnimeThemesMappingEntry> entries = [];

        if (File.Exists(mapPath))
            try
            {
                entries = AnimeThemesHelper.ParseMappingContentWithComments(VfsShared.ReadAllTextShared(mapPath)).Entries;
                foreach (var entry in entries)
                    videoIdToRelativePath.TryAdd(entry.VideoId, entry.FilePath);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "AnimeThemes Player: Failed to parse mapping CSV for webm tree");
            }

        if (File.Exists(cachePath))
            try
            {
                foreach (var line in VfsShared.ReadLinesShared(cachePath))
                {
                    var pipeParts = line.Split('|');
                    string rawPath = pipeParts[0];
                    int videoId = (pipeParts.Length > 1 && int.TryParse(pipeParts[1], out var parsedVideoId)) ? parsedVideoId : 0;
                    int flags = (pipeParts.Length > 2 && int.TryParse(pipeParts[2], out var parsedFlags)) ? parsedFlags : 0;

                    var segments = rawPath.Replace('\\', '/').Trim().Split('/', StringSplitOptions.RemoveEmptyEntries);
                    int? seriesId = ResolveWebmTreeSeriesId(segments);
                    if (!seriesId.HasValue || (videoId > 0 && !seenSeriesVideoKeys.Add((seriesId.Value, videoId))))
                        continue;

                    if (!seriesTitleCache.TryGetValue(seriesId.Value, out var info))
                    {
                        if (metadataService.GetShokoSeriesByID(seriesId.Value) is { } series)
                        {
                            var (displayTitle, _, _) = TextHelper.ResolveFullSeriesTitles(series);
                            var group = metadataService.GetShokoGroupByID(series.TopLevelGroupID);
                            info = (group != null && TextHelper.ResolveCollectionTitle(group) is { Length: > 0 } groupTitle ? groupTitle : displayTitle, displayTitle, series.AnidbAnimeID);
                        }
                        else
                            info = ($"Series {seriesId.Value}", $"Series {seriesId.Value}", 0);
                        seriesTitleCache[seriesId.Value] = info;
                    }

                    items.Add(
                        BuildWebmTreeItem(
                            info.GroupTitle,
                            info.SeriesTitle,
                            seriesId.Value,
                            info.AniDbId,
                            Path.GetFileNameWithoutExtension(segments[^1]),
                            videoIdToRelativePath.GetValueOrDefault(videoId),
                            rawPath.Replace('\\', '/').Trim(),
                            videoId,
                            (flags & 1) != 0,
                            (flags & 2) != 0,
                            (flags & 4) != 0,
                            (flags & 8) != 0,
                            (flags & 16) != 0,
                            (flags & 32) != 0,
                            (flags & 64) != 0,
                            (flags & 128) != 0
                        )
                    );
                }
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "AnimeThemes Player: Failed to parse webm cache");
            }

        if (entries.Count > 0)
            AppendMissingMappingWebms(entries, items);

        return items
            .OrderBy(static item => item.Group == MissingCollectionLabel ? 0 : 1)
            .ThenBy(static item => item.Group, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static item => item.Series, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static item => item.File, StringComparer.OrdinalIgnoreCase)
            .Select(static item => new
            {
                group = item.Group,
                series = item.Series,
                seriesId = item.SeriesId,
                anidbId = item.AnidbId,
                file = item.File,
                relPath = item.RelPath,
                folderSegments = item.FolderSegments,
                folderSortKey = item.FolderSortKey,
                searchIndex = item.SearchIndex,
                path = item.Path,
                videoId = item.VideoId,
                tags = item.Tags,
                nc = item.Nc,
                lyrics = item.Lyrics,
                subs = item.Subs,
                uncen = item.Uncen,
                nsfw = item.Nsfw,
                spoiler = item.Spoiler,
                trans = item.Trans,
                over = item.Over,
            })
            .ToList();
    }

    /// <summary>Resolves the Shoko Series ID from the path segments of a cached VFS WebM entry.</summary>
    /// <param name="segments">The normalized path segments of the VFS entry.</param>
    /// <returns>The resolved primary Shoko Series ID, or <c>null</c> if it could not be determined.</returns>
    private int? ResolveWebmTreeSeriesId(string[] segments)
    {
        // Fast path: determine whether the ID preceding Shorts belongs to a Movie VFS (EpisodeID) or TV VFS (SeriesID)
        int shortsIndex = Array.FindIndex(segments, static segment => string.Equals(segment, "Shorts", StringComparison.OrdinalIgnoreCase));
        if (shortsIndex > 0 && int.TryParse(segments[shortsIndex - 1], out int directId))
        {
            bool isMovieVfs = shortsIndex > 1 && string.Equals(segments[shortsIndex - 2], VfsShared.ResolveMovieRootFolderName(), StringComparison.OrdinalIgnoreCase);
            return isMovieVfs
                ? (metadataService.GetShokoEpisodeByID(directId) is { ShokoSeriesID: var episodeSeriesId } ? OverrideHelper.GetPrimary(episodeSeriesId, metadataService) : null)
                : metadataService.GetShokoSeriesByID(directId)?.GetPrimaryId(metadataService);
        }

        if (shortsIndex < 0)
            for (int segmentIndex = segments.Length - 1; segmentIndex >= 0; segmentIndex--)
                if (int.TryParse(segments[segmentIndex], out int candidateId))
                {
                    if (metadataService.GetShokoSeriesByID(candidateId) is { } series)
                        return series.GetPrimaryId(metadataService);
                    if (metadataService.GetShokoEpisodeByID(candidateId) is { ShokoSeriesID: var episodeSeriesId })
                        return OverrideHelper.GetPrimary(episodeSeriesId, metadataService);
                }

        return null;
    }

    /// <summary>Constructs a pre-indexed player tree item including normalized tags, folder path segments, and search text.</summary>
    /// <param name="group">Shoko group title or missing-collection label.</param>
    /// <param name="series">Resolved series display title.</param>
    /// <param name="seriesId">Shoko Series ID, or <c>0</c> when missing.</param>
    /// <param name="anidbId">AniDB anime ID.</param>
    /// <param name="rawFile">Raw display filename without extension.</param>
    /// <param name="relPath">Relative source path inside the AnimeThemes root.</param>
    /// <param name="path">Normalized filesystem path used for streaming.</param>
    /// <param name="videoId">AnimeThemes video ID.</param>
    /// <param name="nc">No Credits flag.</param>
    /// <param name="lyrics">Karaoke lyrics flag.</param>
    /// <param name="subs">Subtitles flag.</param>
    /// <param name="uncen">Uncensored flag.</param>
    /// <param name="nsfw">NSFW flag.</param>
    /// <param name="spoiler">Spoiler flag.</param>
    /// <param name="trans">Transitional overlap flag.</param>
    /// <param name="over">Full overlap flag.</param>
    /// <returns>A populated <see cref="WebmTreeItem"/>.</returns>
    private static WebmTreeItem BuildWebmTreeItem(
        string group,
        string series,
        int seriesId,
        int anidbId,
        string rawFile,
        string? relPath,
        string path,
        int videoId,
        bool nc,
        bool lyrics,
        bool subs,
        bool uncen,
        bool nsfw,
        bool spoiler,
        bool trans,
        bool over
    )
    {
        string file = TextHelper.UnescapeUnicode(rawFile);
        var rawParts = (string.IsNullOrWhiteSpace(relPath) ? $"Unknown/{file}" : relPath).Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] folderSegments = [.. rawParts.Take(Math.Max(0, rawParts.Length - 1)), series];
        string folderSortKey =
            string.Join(
                '/',
                folderSegments.Select(static segment =>
                    segment.ToLowerInvariant() switch
                    {
                        "winter" => "0001",
                        "spring" => "0002",
                        "summer" => "0003",
                        "fall" => "0004",
                        var lower when lower.EndsWith('s') && int.TryParse(lower[..^1], out int decade) => (1900 + decade).ToString("D4"),
                        var lower when int.TryParse(lower, out int year) => year.ToString("D4"),
                        var lower => lower,
                    }
                )
            )
            + "/"
            + file.ToLowerInvariant();
        string searchIndex = $"{group} {series} {file} {relPath ?? ""}"
            .ToLowerInvariant()
            .Replace(TextHelper.ZeroWidthSpace, "", StringComparison.Ordinal)
            .Replace(TextHelper.HairSpace, "", StringComparison.Ordinal);

        var tags = new List<string>(8);
        if (nc)
            tags.Add("nc");
        if (lyrics)
            tags.Add("lyrics");
        if (subs)
            tags.Add("subs");
        if (uncen)
            tags.Add("uncen");
        if (nsfw)
            tags.Add("nsfw");
        if (spoiler)
            tags.Add("spoil");
        if (trans)
            tags.Add("trans");
        if (over)
            tags.Add("over");

        return new WebmTreeItem(group, series, seriesId, anidbId, file, relPath, folderSegments, folderSortKey, searchIndex, path, videoId, [.. tags], nc, lyrics, subs, uncen, nsfw, spoiler, trans, over);
    }

    /// <summary>Appends physically present WebM files from the AnimeThemes mapping CSV whose series are missing or have no active videos in Shoko.</summary>
    /// <param name="entries">Parsed entries from the AnimeThemes mapping CSV.</param>
    /// <param name="items">Target list receiving player tree item payloads.</param>
    private void AppendMissingMappingWebms(List<AnimeThemesMappingEntry> entries, List<WebmTreeItem> items)
    {
        try
        {
            // Scan physically present .webm files once into an in-memory dictionary
            var physicalThemes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var webmOptions = new FileSystemListingOptions { Recursive = true, Extensions = [".webm"] };
            foreach (var themeDir in VfsShared.GetAnimeThemesDirectories(videoService, onlyVfsEnabled: true, requireExists: true, fileSystem: fileSystem))
            foreach (var file in fileSystem.GetFilePaths(themeDir, webmOptions))
                physicalThemes.TryAdd(Path.GetRelativePath(themeDir, file).Replace('\\', '/').TrimStart('/'), file);

            if (physicalThemes.Count == 0)
                return;

            // Lazy lookup cache for series that physically exist in the local collection
            var localSeriesHasFiles = new Dictionary<int, bool>();

            foreach (var entry in entries)
            {
                string normalizedRelativePath = entry.FilePath.TrimLeadingSlashes().Replace('\\', '/');
                if (!physicalThemes.TryGetValue(normalizedRelativePath, out var absolutePath))
                    continue;

                // Check if anime is in Shoko and has active physical files without querying the entire database upfront
                if (entry.AniDbId > 0)
                {
                    if (!localSeriesHasFiles.TryGetValue(entry.AniDbId, out bool hasFiles))
                        localSeriesHasFiles[entry.AniDbId] = hasFiles =
                            metadataService.GetShokoSeriesByAnidbID(entry.AniDbId) is { } localSeries && MapHelper.GetActiveVideos(localSeries, metadataService).Any();
                    if (hasFiles)
                        continue;
                }

                // Parse series name gracefully directly from the file basename
                string rawFileName = Path.GetFileNameWithoutExtension(entry.FilePath);
                int dashIndex = rawFileName.IndexOf('-');
                string pseudoTitle = AnimeThemesHelper.PascalCaseRegex().Replace(dashIndex > 0 ? rawFileName[..dashIndex] : rawFileName, " ");
                var lookup = new AnimeThemesVideoLookup(entry);

                items.Add(
                    BuildWebmTreeItem(
                        MissingCollectionLabel,
                        pseudoTitle,
                        0,
                        entry.AniDbId,
                        AnimeThemesHelper.BuildNewFileName(lookup, ""),
                        entry.FilePath,
                        absolutePath.Replace('\\', '/').Trim(),
                        entry.VideoId,
                        entry.Nc,
                        entry.Lyrics,
                        entry.Subbed,
                        entry.Uncen,
                        entry.NSFW,
                        entry.Spoiler,
                        entry.Overlap == "Transition",
                        entry.Overlap == "Over"
                    )
                );
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "AnimeThemes Player: Failed to append missing themes to tree");
        }
    }

    /// <summary>Reads favourited video IDs from disk; caller must hold <see cref="s_favsLock"/>.</summary>
    /// <param name="path">Absolute path to the favourites CSV file.</param>
    /// <returns>The list of favourited video IDs.</returns>
    private static List<int> ReadFavouriteIdsUnlocked(string path)
    {
        if (!File.Exists(path))
            return [];
        try
        {
            return [.. File.ReadAllLines(path).Select(static line => line.Trim()).Where(static line => !line.StartsWith('#') && int.TryParse(line, out _)).Select(int.Parse)];
        }
        catch
        {
            return [];
        }
    }

    #endregion
}
