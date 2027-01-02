using Newtonsoft.Json;
using Shoko.Abstractions.FileSystem;
using Shoko.Abstractions.Video.Services;

namespace ShokoRelay.AnimeThemes;

#region Data Models

/// <summary>Query parameters for MP3 generation requests.</summary>
/// <param name="Path">The filesystem path to the folder or root directory (empty runs across all qualifying VFS-enabled roots in batch mode).</param>
/// <param name="Slug">Optional specific theme slug filter (e.g., OP1, ED).</param>
/// <param name="Offset">The index offset to use when multiple themes match.</param>
/// <param name="Batch">Whether to process all subfolders recursively.</param>
/// <param name="Force">Whether to force generation even if Theme.mp3 exists.</param>
/// <param name="Seasonal">Whether to filter processing to the current anime season (with a one-month early buffer).</param>
/// <param name="Recent">Optional count of most recently imported series to target (ordered by Shoko series <c>LocalID</c> descending).</param>
public record AnimeThemesMp3Query(string? Path, string? Slug, int Offset = 0, bool Batch = false, bool Force = false, bool Seasonal = false, int? Recent = null);

/// <summary>Result of a single Theme.mp3 generation attempt.</summary>
/// <param name="Folder">The directory processed.</param>
/// <param name="Status">The status code (ok, skipped, error).</param>
/// <param name="Message">Optional error or status message.</param>
/// <param name="ThemePath">The local path to the generated MP3.</param>
/// <param name="VfsLinkPath">The path where the VFS symlink was created.</param>
/// <param name="AnimeTitle">The resolved anime title.</param>
/// <param name="AnimeSlug">The internal AnimeThemes slug for the anime.</param>
/// <param name="SeriesId">The Shoko Series ID.</param>
/// <param name="Slug">The specific theme slug (e.g. Opening 1).</param>
/// <param name="DurationSeconds">The duration of the resulting audio file.</param>
/// <param name="VfsLinksCreated">Number of VFS Theme.mp3 symlinks created or verified for this folder.</param>
/// <param name="SkipReason">Optional normalized skip reason code (<c>exists</c>, <c>not-found</c>, <c>seasonal</c>, or <c>duplicate</c>).</param>
public record ThemeMp3OperationResult(
    [property: JsonProperty("folder")] string Folder,
    [property: JsonProperty("status")] string Status,
    [property: JsonProperty("message")] string? Message,
    [property: JsonProperty("themePath")] string? ThemePath = null,
    [property: JsonProperty("vfsLinkPath")] string? VfsLinkPath = null,
    [property: JsonProperty("animeTitle")] string? AnimeTitle = null,
    [property: JsonProperty("animeSlug")] string? AnimeSlug = null,
    [property: JsonProperty("seriesId")] int? SeriesId = null,
    [property: JsonProperty("slug")] string? Slug = null,
    [property: JsonProperty("durationSeconds")] double? DurationSeconds = null,
    [property: JsonProperty("vfsLinksCreated")] int VfsLinksCreated = 0,
    [property: JsonProperty("skipReason")] string? SkipReason = null
);

/// <summary>Aggregated results of a batch MP3 generation operation.</summary>
/// <param name="Root">The root directory for the batch.</param>
/// <param name="Items">List of individual operation results.</param>
/// <param name="Processed">Count of successful generations.</param>
/// <param name="Skipped">Count of skipped folders.</param>
/// <param name="Errors">Count of encountered errors.</param>
/// <param name="VfsLinksCreated">Total VFS Theme.mp3 symlinks created or verified.</param>
/// <param name="SkippedAlreadyExists">Count skipped because Theme.mp3 already existed.</param>
/// <param name="SkippedNotFound">Count skipped because no matching theme entry was found on AnimeThemes.</param>
/// <param name="SkippedSeasonal">Count skipped due to the current season filter.</param>
/// <param name="SkippedDuplicateSeries">Count skipped because another folder already processed the same series.</param>
public record ThemeMp3BatchResult(
    [property: JsonProperty("root")] string Root,
    [property: JsonProperty("items")] IReadOnlyList<ThemeMp3OperationResult> Items,
    [property: JsonProperty("processed")] int Processed,
    [property: JsonProperty("skipped")] int Skipped,
    [property: JsonProperty("errors")] int Errors,
    [property: JsonProperty("vfsLinksCreated")] int VfsLinksCreated = 0,
    [property: JsonProperty("skippedAlreadyExists")] int SkippedAlreadyExists = 0,
    [property: JsonProperty("skippedNotFound")] int SkippedNotFound = 0,
    [property: JsonProperty("skippedSeasonal")] int SkippedSeasonal = 0,
    [property: JsonProperty("skippedDuplicateSeries")] int SkippedDuplicateSeries = 0
);

/// <summary>Aggregated results of an MP3 audit operation.</summary>
/// <param name="Processed">Number of non-OP1 themes evaluated.</param>
/// <param name="UpgradesFound">Number of non-standard themes found on AnimeThemes.</param>
/// <param name="MissingSlugsFixed">Number of missing slugs repaired via local ID3 tag reading.</param>
/// <param name="Upgrades">List of non-standard theme notification strings.</param>
/// <param name="OverriddenOps">List of overridden opening themes (e.g. OP2, OP3).</param>
/// <param name="OverriddenEds">List of overridden ending themes (e.g. ED2, ED3).</param>
/// <param name="ErrorsList">List of specific error messages.</param>
/// <param name="OpUpgradesFound">Number of themes with an available OP upgrade.</param>
/// <param name="EdUpgradesFound">Number of themes with an available lower-numbered ED upgrade.</param>
public record ThemeMp3AuditResult(
    int Processed,
    int UpgradesFound,
    int MissingSlugsFixed,
    List<string> Upgrades,
    List<string> OverriddenOps,
    List<string> OverriddenEds,
    List<string> ErrorsList,
    int OpUpgradesFound = 0,
    int EdUpgradesFound = 0
);

#endregion

/// <summary>Provides functionality for fetching, converting and previewing anime theme audio from the AnimeThemes API.</summary>
/// <param name="apiClient">AnimeThemes API client.</param>
/// <param name="httpClient">HTTP client.</param>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="videoService">Shoko video service.</param>
/// <param name="fileSystem">Shoko file system service.</param>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="ffmpegService">FFmpeg service.</param>
/// <param name="plexClient">Plex client.</param>
/// <param name="logger">Logger instance.</param>
public partial class AnimeThemesMp3Generator(
    AnimeThemesApi apiClient,
    HttpClient httpClient,
    IMetadataService metadataService,
    IVideoService videoService,
    IFileSystem fileSystem,
    ConfigProvider configProvider,
    FfmpegService ffmpegService,
    PlexClient plexClient,
    ILogger<AnimeThemesMp3Generator> logger
)
{
    #region Setup & Cache

    /// <summary>HTTP client for interacting with the AnimeThemes API.</summary>
    private readonly AnimeThemesApi _apiClient = apiClient;

    /// <summary>In-memory cache mapping physical folder paths to their associated theme slugs.</summary>
    private ConcurrentDictionary<string, string>? _themeMp3Cache;

    /// <summary>Monotonically incremented counter tracking MP3 cache mutations for downstream cache invalidation.</summary>
    private long _cacheVersion;

    /// <summary>Gets the current monotonic Theme.mp3 cache version.</summary>
    public long CacheVersion => Volatile.Read(ref _cacheVersion);

    /// <summary>Lock object used to synchronize access to the MP3 cache.</summary>
    private readonly Lock _cacheLock = new();

    /// <summary>Lock object used to synchronize VFS Theme.mp3 symlink updates across parallel batch workers.</summary>
    private readonly Lock _vfsLinkLock = new();

    /// <summary>Semaphore preventing concurrent Theme.mp3 audit runs.</summary>
    public readonly SemaphoreSlim AuditLock = new(1, 1);

    /// <summary>Gets the absolute file path to the persistent Theme.mp3 cache on disk.</summary>
    private string ThemeCacheFilePath => Path.Combine(configProvider.CacheDirectory, ShokoRelayConstants.FileAtMp3Cache);

    #endregion

    #region MP3 Generation

    /// <summary>Processes a folder (or all qualifying roots when empty) to generate MP3s for anime themes.</summary>
    /// <param name="query">Query parameters.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    /// <returns>A batch result object.</returns>
    public Task<ThemeMp3BatchResult> ProcessBatchAsync(AnimeThemesMp3Query query, CancellationToken cancellationToken, IProgress<decimal>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(query.Path))
            return ProcessScheduledBatchAsync(cancellationToken, progress, query.Slug, query.Offset, query.Force, query.Seasonal, query.Recent);

        string root = query.Path;
        if (!fileSystem.DirectoryExists(root))
        {
            logger.LogWarning("AnimeThemes MP3: Batch root not found -> {Root}", root);
            return Task.FromResult(new ThemeMp3BatchResult(root, [new(root, "error", "Batch root not found.")], 0, 0, 1));
        }

        if (VfsHelper.IsInVfsRoot(root, out string vfsRoot))
        {
            string message = $"Cannot execute batch generation inside the VFS directory '{vfsRoot}'. Target your physical managed folder instead.";
            logger.LogWarning("AnimeThemes MP3: {Message}", message);
            return Task.FromResult(new ThemeMp3BatchResult(root, [new(root, "error", message)], 0, 0, 1));
        }

        var folders = query.Recent is > 0 ? ResolveRecentSeriesFolders([root], query.Recent.Value) : DiscoverEligibleFolders(root, cancellationToken);
        return ExecuteFoldersBatchAsync(folders, query, root, cancellationToken, progress);
    }

    /// <summary>Runs batch MP3 generation across all scheduled target folders, deduplicating series across directories.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    /// <param name="slug">Optional specific theme slug filter.</param>
    /// <param name="offset">Optional theme selection offset.</param>
    /// <param name="force">Whether to overwrite existing Theme.mp3 files.</param>
    /// <param name="seasonal">Whether to filter to series airing in the current season.</param>
    /// <param name="recent">Optional count of most recently imported series to target.</param>
    /// <returns>An aggregated <see cref="ThemeMp3BatchResult"/> covering all scanned folders.</returns>
    public Task<ThemeMp3BatchResult> ProcessScheduledBatchAsync(
        CancellationToken cancellationToken,
        IProgress<decimal>? progress = null,
        string? slug = null,
        int offset = 0,
        bool force = false,
        bool seasonal = false,
        int? recent = null
    )
    {
        var roots = ResolveScheduledTargetFolders();
        if (roots.Count == 0)
            return Task.FromResult(new ThemeMp3BatchResult(string.Empty, [new(string.Empty, "error", "No eligible folders found.")], 0, 0, 1));

        string reportRoot = roots.Count == 1 ? roots[0] : string.Join(", ", roots);
        var folders = recent is > 0 ? ResolveRecentSeriesFolders(roots, recent.Value) : [.. roots.SelectMany(root => DiscoverEligibleFolders(root, cancellationToken)).Distinct(VfsShared.PathComparer)];
        return ExecuteFoldersBatchAsync(folders, new AnimeThemesMp3Query(null, slug, offset, Batch: true, Force: force, Seasonal: seasonal, Recent: recent), reportRoot, cancellationToken, progress);
    }

    /// <summary>Resolves physical series directories for the most recently imported Shoko series within the allowed target roots.</summary>
    /// <param name="allowedRoots">Root directories restricting matched series folders.</param>
    /// <param name="recentCount">Maximum number of most recently imported series to inspect.</param>
    /// <returns>A deduplicated list of physical series directories.</returns>
    private List<string> ResolveRecentSeriesFolders(IReadOnlyCollection<string> allowedRoots, int recentCount)
    {
        int clampedCount = Math.Clamp(recentCount, 1, 1000);
        var recentSeries = (metadataService.GetAllShokoSeries() ?? []).OrderByDescending(static series => series.LocalID).Take(clampedCount).ToList();
        var matchedDirs = new HashSet<string>(VfsShared.PathComparer);

        foreach (var series in recentSeries)
        foreach (var video in MapHelper.GetActiveVideos(series, metadataService))
        foreach (var file in video.Files ?? [])
        {
            if (!VfsShared.IsVfsEnabledFolder(file.ManagedFolder) || string.IsNullOrWhiteSpace(file.Path))
                continue;

            string? directory = VfsShared.TrimRoot(Path.GetDirectoryName(file.Path));
            if (string.IsNullOrEmpty(directory))
                continue;

            string? importRoot = VfsShared.ResolveImportRootPath(file);
            string seriesDir = VfsHelper.TryGetSeasonParentDirectory(directory, importRoot, out string parentDir) ? parentDir : directory;
            if (!VfsHelper.IsInVfsRoot(seriesDir, out _) && allowedRoots.Any(root => VfsShared.IsPathUnderDirectory(seriesDir, root, allowEqual: true)) && fileSystem.DirectoryExists(seriesDir))
                matchedDirs.Add(seriesDir);
        }

        return [.. matchedDirs];
    }

    /// <summary>Resolves the physical directories targeted by the scheduled AnimeThemes MP3 generation action.</summary>
    /// <returns>A deduplicated list of existing, non-VFS target directory paths.</returns>
    public List<string> ResolveScheduledTargetFolders()
    {
        var configured = Settings.Advanced.AnimeThemesMp3Folders;
        var vfsFolders = (videoService.GetAllManagedFolders() ?? []).Where(VfsShared.IsVfsEnabledFolder).ToList();
        if (configured is not { Count: > 0 })
            return [.. vfsFolders.Select(folder => VfsShared.TrimRoot(folder.Path)).OfType<string>().Where(fileSystem.DirectoryExists).Distinct(VfsShared.PathComparer)];

        var resolved = new List<string>();
        foreach (var rawEntry in configured)
        {
            string entry = (rawEntry ?? string.Empty).Trim();
            if (entry.Length == 0)
                continue;

            var matchedManaged = vfsFolders.FirstOrDefault(folder =>
                string.Equals(folder.Name, entry, StringComparison.OrdinalIgnoreCase) || string.Equals(folder.ID.ToString(), entry, StringComparison.OrdinalIgnoreCase)
            );
            if (matchedManaged?.Path is { Length: > 0 } managedPath && VfsShared.TrimRoot(managedPath) is { Length: > 0 } normalizedManaged && fileSystem.DirectoryExists(normalizedManaged))
            {
                resolved.Add(normalizedManaged);
                continue;
            }

            if (Path.IsPathRooted(entry))
            {
                string fullPath = VfsShared.TrimRoot(entry, fullPath: true)!;
                if (!VfsHelper.IsInVfsRoot(fullPath, out _) && fileSystem.DirectoryExists(fullPath))
                    resolved.Add(fullPath);
                else
                    logger.LogWarning("AnimeThemes MP3: Ignoring scheduled folder '{Path}' (missing or inside VFS root).", entry);
                continue;
            }

            string normalizedRelative = VfsShared.NormalizeSeparators(entry).TrimLeadingSlashes();
            foreach (var folder in vfsFolders)
            {
                if (string.IsNullOrWhiteSpace(folder.Path))
                    continue;

                string candidate = Path.GetFullPath(Path.Combine(folder.Path, normalizedRelative));
                if (VfsShared.IsPathUnderDirectory(candidate, folder.Path) && !VfsHelper.IsInVfsRoot(candidate, out _) && fileSystem.DirectoryExists(candidate))
                    resolved.Add(VfsShared.TrimRoot(candidate)!);
            }
        }

        return [.. resolved.Distinct(VfsShared.PathComparer)];
    }

    /// <summary>Handles a single folder request, downloading and converting the selected theme to an MP3.</summary>
    /// <param name="query">Query parameters.</param>
    /// <param name="batchProcessedSeries">Active batch-processed series tracker dictionary.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>An operation result object.</returns>
    public async Task<ThemeMp3OperationResult> ProcessSingleAsync(AnimeThemesMp3Query query, ConcurrentDictionary<int, byte>? batchProcessedSeries, CancellationToken cancellationToken)
    {
        string folder = query.Path ?? "";
        if (string.IsNullOrWhiteSpace(folder))
            return new("", "error", "Path is required.");

        logger.LogDebug("AnimeThemes MP3: Preparing context for folder -> {Folder}", folder);
        if (!fileSystem.DirectoryExists(folder))
            return new(folder, "error", "Folder not found.");

        if (VfsHelper.IsInVfsRoot(folder, out string vfsRoot))
            return new(folder, "error", $"Cannot generate Theme.mp3 inside the VFS directory '{vfsRoot}'. Target your physical managed folder instead.");

        string? videoPath = FindFirstVideoInFolder(folder, !query.Batch, cancellationToken);

        if (videoPath == null)
        {
            logger.LogDebug("AnimeThemes MP3: No recognized video files in folder -> {Folder}", folder);
            return new(folder, "error", "No video files found.");
        }

        var videoFile = videoService.GetVideoFileByAbsolutePath(videoPath);
        var series = videoFile?.Video?.Episodes?.FirstOrDefault()?.Series;
        if (series == null)
        {
            logger.LogWarning("AnimeThemes MP3: Series lookup failed for video -> {Video} in {Folder}", videoPath, folder);
            return new(folder, "error", videoFile == null ? "Video not recognized." : "Series lookup failed.");
        }

        logger.LogDebug("AnimeThemes MP3: Folder {Folder} maps to series -> {Title} [{LocalId}] (AniDB: {AnidbId})", folder, series.GetDisplayTitle(), series.LocalID, series.AnidbAnimeID);

        // Season Filter: Intentionally targets series that started airing in the current season (with a one-month early buffer) to avoid overly aggressive downloading
        // Only applied when Batch is true; ignored for individual folder requests
        if (query.Batch && query.Seasonal)
        {
            var now = DateTime.Now;
            int year = now.Year;
            var (start, end) = now.Month switch
            {
                >= 1 and <= 3 => (new DateTime(year - 1, 12, 1), new DateTime(year, 3, 31)),
                >= 4 and <= 6 => (new DateTime(year, 3, 1), new DateTime(year, 6, 30)),
                >= 7 and <= 9 => (new DateTime(year, 6, 1), new DateTime(year, 9, 30)),
                _ => (new DateTime(year, 9, 1), new DateTime(year, 12, 31)),
            };
            if (!series.AirDate.HasValue || series.AirDate.Value < start || series.AirDate.Value > end)
            {
                string skipMessage = "Series does not match the current season filter.";
                logger.LogDebug("AnimeThemes MP3: Skipped series -> {Title} [{LocalId}] ({Message})", series.GetDisplayTitle(), series.LocalID, skipMessage);
                return new(folder, "skipped", skipMessage, SkipReason: "seasonal");
            }
        }

        if (batchProcessedSeries != null && !batchProcessedSeries.TryAdd(series.LocalID, 0))
            return new(folder, "skipped", "Theme already processed for this series in another directory.", SkipReason: "duplicate");

        string themePath = Path.Combine(folder, "Theme.mp3");
        if (!query.Force && fileSystem.FileExists(themePath))
            return new(folder, "skipped", "Theme.mp3 already exists.", SkipReason: "exists");

        string? tempAudioPath = null;
        string? tempMp3Path = null;
        try
        {
            if (!query.Batch)
                logger.LogInformation("AnimeThemes MP3: Generating Theme.mp3 for series -> {Title} [{LocalId}] in {Folder}", series.GetDisplayTitle() ?? series.LocalID.ToString(), series.LocalID, folder);

            if (!string.IsNullOrWhiteSpace(query.Slug) && !AnimeThemesHelper.SlugRegex().IsMatch(query.Slug))
                throw new ArgumentException("Invalid slug format.");

            logger.LogDebug("AnimeThemes MP3: Fetching metadata for AniDB ID -> {AnidbId} (Slug: {Slug}, Offset: {Offset})", series.AnidbAnimeID, query.Slug ?? "Auto", query.Offset);
            var anime = await _apiClient.FetchAnimeThemesAsync(series.AnidbAnimeID, cancellationToken).ConfigureAwait(false);
            var entry = anime?.ElementAtOrDefault(query.Offset);

            string? audioUrl = null;
            var (slugRaw, slugDisplay, songTitle, artist, animeTitle, animeSlug) = ("", "", "", "", "", "");

            if (entry?.Themes != null && entry.Themes.Count > 0)
            {
                var validThemes = entry
                    .Themes.Where(theme =>
                    {
                        if (string.IsNullOrEmpty(query.Slug))
                            return theme.Slug != null && (IsOp(theme.Slug) || IsEd(theme.Slug));
                        var (baseSlug, _) = AnimeThemesHelper.ParseSlug(theme.Slug ?? "");
                        var (queryBase, _) = AnimeThemesHelper.ParseSlug(query.Slug);
                        return string.Equals(baseSlug, queryBase, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(baseSlug, queryBase + "1", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(baseSlug + "1", queryBase, StringComparison.OrdinalIgnoreCase);
                    })
                    .ToList();

                int index = 0;
                if (string.IsNullOrEmpty(query.Slug))
                {
                    var (bestTheme, bestIndex, _, _) = validThemes
                        .Select(
                            (theme, themeIndex) =>
                            {
                                string slug = theme.Slug ?? "";
                                var (baseSlug, _) = AnimeThemesHelper.ParseSlug(slug);
                                int numberValue = ExtractSlugNumber(baseSlug);

                                int group = IsOp(baseSlug) ? 1 : (IsEd(baseSlug) ? 2 : 3);
                                return (Theme: theme, OriginalIndex: themeIndex, Group: group, Number: numberValue);
                            }
                        )
                        .OrderBy(item => item.Group)
                        .ThenBy(item => item.Number)
                        .ThenBy(item => item.OriginalIndex)
                        .FirstOrDefault();

                    if (bestTheme != null)
                        index = bestIndex;
                }

                if (validThemes.Count > index)
                {
                    var themeDetail = await _apiClient.FetchAnimeThemeWithArtistsAsync(validThemes[index].Id, cancellationToken).ConfigureAwait(false);
                    audioUrl = themeDetail?.Entries?.FirstOrDefault()?.Videos?.Nodes?.FirstOrDefault()?.Audio?.Link;

                    if (!string.IsNullOrEmpty(audioUrl))
                    {
                        var (basePart, suffixPart) = AnimeThemesHelper.ParseSlug(themeDetail!.Slug ?? "");
                        slugRaw = themeDetail.Slug ?? "";
                        slugDisplay = $"{(basePart.StartsWith("OP", StringComparison.OrdinalIgnoreCase) ? "Opening" : "Ending")} {basePart[2..]}".Trim() + AnimeThemesHelper.FormatSlugTag(suffixPart);
                        songTitle = themeDetail.Song?.Title?.Romaji ?? "";

                        var artists = themeDetail.Song?.Staff?.Select(staff => staff.Artist).ToList();
                        artist =
                            artists?.Count > 1 ? string.Join("; ", artists.Select(artistItem => artistItem?.Name?.Main).Where(name => !string.IsNullOrEmpty(name))) : artists?.FirstOrDefault()?.Name?.Main ?? "";

                        animeTitle = entry.Title?.Romaji ?? "";
                        animeSlug = entry.Slug ?? "";

                        logger.LogDebug("AnimeThemes MP3: Selected theme for series -> {Title} [{LocalId}] ({Slug} - {SongTitle})", series.GetDisplayTitle(), series.LocalID, slugRaw, songTitle);
                    }
                }
            }

            if (string.IsNullOrEmpty(audioUrl))
            {
                string skipMessage = string.IsNullOrWhiteSpace(query.Slug) ? "Entry not found." : $"No entry for slug '{query.Slug}'.";
                if (!query.Batch)
                    logger.LogInformation("AnimeThemes MP3: Skipped series -> {Title} [{LocalId}] ({Message})", series.GetDisplayTitle(), series.LocalID, skipMessage);

                return new(folder, "skipped", skipMessage, SkipReason: "not-found");
            }

            // Download an audio file to a temporary location on disk
            logger.LogDebug("AnimeThemes MP3: Downloading audio from {Url}", audioUrl);
            using (var response = await httpClient.GetAsync(audioUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                string audioExtension = Uri.TryCreate(audioUrl, UriKind.Absolute, out var audioUri) ? Path.GetExtension(audioUri.AbsolutePath) : Path.GetExtension(audioUrl);
                tempAudioPath = Path.Combine(Path.GetTempPath(), $"at-{Guid.NewGuid():N}{audioExtension}");
                await using var streamIn = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var streamOut = File.Create(tempAudioPath);
                await streamIn.CopyToAsync(streamOut, cancellationToken).ConfigureAwait(false);
            }

            var duration = await ffmpegService.ProbeDurationAsync(tempAudioPath, cancellationToken).ConfigureAwait(false);
            string title = duration.TotalSeconds < 100 && !string.IsNullOrEmpty(songTitle) ? songTitle + " (TV Size)" : songTitle;

            logger.LogDebug("AnimeThemes MP3: Converting audio for -> {Title} [{LocalId}] ({Slug})", series.GetDisplayTitle(), series.LocalID, slugDisplay);
            tempMp3Path = Path.Combine(Path.GetTempPath(), $"at-{Guid.NewGuid():N}.mp3");
            await ffmpegService.ConvertToMp3FileAsync(tempAudioPath, tempMp3Path, title, slugDisplay, artist, animeTitle, cancellationToken).ConfigureAwait(false);
            VfsWatcher.SuppressSidecarPath(themePath);
            fileSystem.MoveFile(tempMp3Path, themePath, overwrite: true);

            // Create a relative symbolic link for the Theme.mp3 in the Shoko VFS directories
            int primaryId = series.GetPrimaryId(metadataService);
            var vfsPaths = VfsShared.ResolveSeriesVfsPaths(series, metadataService).ToList();
            string? vfsLink = null;
            int vfsLinksCreated = 0;
            lock (_vfsLinkLock)
                foreach (var vfsPath in vfsPaths)
                {
                    if (!Settings.Advanced.DisableVfsGeneration)
                        fileSystem.CreateDirectory(vfsPath);
                    string destination = Path.Combine(vfsPath, "Theme.mp3");

                    // In batch runs, avoid overwriting an existing primary Theme.mp3 symlink from a secondary override series
                    if (query.Batch && series.LocalID != primaryId && fileSystem.GetFileStat(destination) is not null)
                        continue;

                    logger.LogDebug("AnimeThemes MP3: Linking Theme.mp3 to VFS -> {Destination}", destination);
                    if (VfsShared.TryCreateLink(themePath, destination, logger, fileSystem))
                    {
                        vfsLink = destination; // Track the last successful link to trigger the Plex refresh
                        vfsLinksCreated++;
                    }
                }

            // After a successful VFS link is created, trigger a Plex metadata refresh to ensure the new Theme.mp3 is picked up by the server.
            if (!query.Batch && !string.IsNullOrEmpty(vfsLink) && plexClient.IsEnabled && !Settings.Advanced.DisableVfsGeneration)
                RefreshGeneratedSeriesInPlex([series.LocalID]);

            if (!query.Batch)
                AddToThemeMp3Cache(folder, StandardizeSlug(slugRaw));

            logger.LogInformation("AnimeThemes MP3: Successfully generated Theme.mp3 -> {Title} [{LocalId}] ({Slug})", series.GetDisplayTitle(), series.LocalID, slugDisplay);
            return new(folder, "ok", null, themePath, vfsLink, animeTitle, animeSlug, series.LocalID, slugRaw, duration.TotalSeconds, vfsLinksCreated);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "AnimeThemes MP3: Failed to process -> {Folder}", folder);
            return new(folder, "error", exception.Message);
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempAudioPath) && File.Exists(tempAudioPath))
                try
                {
                    logger.LogTrace("AnimeThemes MP3: Cleaning up temporary file -> {TempFile}", tempAudioPath);
                    File.Delete(tempAudioPath);
                }
                catch { }
            if (!string.IsNullOrEmpty(tempMp3Path) && File.Exists(tempMp3Path))
                try
                {
                    logger.LogTrace("AnimeThemes MP3: Cleaning up temporary MP3 file -> {TempFile}", tempMp3Path);
                    File.Delete(tempMp3Path);
                }
                catch { }
        }
    }

    #endregion

    #region Internal Helpers

    /// <summary>Discovers directories under <paramref name="root"/> that hold eligible non-ignored video files directly or via Season/Specials subfolders.</summary>
    /// <param name="root">The physical directory root to scan.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The list of eligible physical series directories.</returns>
    private List<string> DiscoverEligibleFolders(string root, CancellationToken cancellationToken)
    {
        // Scan recursively for directories that hold videos directly (or via immediate Season/Specials subfolders), pruning ignored/VFS paths before descending
        string ignoreBaseRoot = VfsShared.FindContainingManagedRoot(root, videoService, fullPath: true) ?? root;

        var ignoredNames = VfsShared.GetIgnoredFolderNames(Settings);
        var candidateDirs = new List<string>();
        if (!VfsShared.IsPathIgnored(root, videoService, Settings, ignoredNames, relativeTo: ignoreBaseRoot, isDirectory: true, fileSystem: fileSystem))
            try
            {
                candidateDirs.Add(root);
                candidateDirs.AddRange(
                    fileSystem.GetDirectoryPaths(
                        root,
                        new FileSystemListingOptions
                        {
                            Recursive = true,
                            Filter = entry => !VfsShared.IsPathIgnored(entry.Path, videoService, Settings, ignoredNames, relativeTo: ignoreBaseRoot, isDirectory: true, fileSystem: fileSystem),
                        },
                        cancellationToken
                    )
                );
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "AnimeThemes MP3: Skipping unreachable folder root -> {Root}", root);
                return [];
            }
        var candidateSet = candidateDirs.ToHashSet(VfsShared.PathComparer);

        return
        [
            .. candidateDirs.Where(dir =>
            {
                if (VfsHelper.TryGetSeasonParentDirectory(dir, null, out string parentDir) && candidateSet.Contains(parentDir))
                    return false;

                bool IsEligibleVideo(string file) =>
                    videoService.IsAllowedVideoExtension(file) && !VfsShared.IsPathIgnored(file, videoService, Settings, ignoredNames, relativeTo: ignoreBaseRoot, fileSystem: fileSystem);

                return fileSystem.GetFilePaths(dir, cancellationToken: cancellationToken).Any(IsEligibleVideo)
                    || fileSystem
                        .GetDirectoryPaths(dir, cancellationToken: cancellationToken)
                        .Where(subDir =>
                            VfsHelper.IsSeasonSubfolder(Path.GetFileName(subDir))
                            && !VfsShared.IsPathIgnored(subDir, videoService, Settings, ignoredNames, relativeTo: ignoreBaseRoot, isDirectory: true, fileSystem: fileSystem)
                        )
                        .SelectMany(subDir => fileSystem.GetFilePaths(subDir, cancellationToken: cancellationToken))
                        .Any(IsEligibleVideo);
            }),
        ];
    }

    /// <summary>Executes batch MP3 generation across a pre-resolved list of candidate series directories.</summary>
    /// <param name="folders">The eligible physical directories to process.</param>
    /// <param name="query">Query options governing slug, offset, force, and seasonal filtering.</param>
    /// <param name="reportRoot">Display root path recorded on the returned batch result.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    /// <returns>A batch result object.</returns>
    private async Task<ThemeMp3BatchResult> ExecuteFoldersBatchAsync(List<string> folders, AnimeThemesMp3Query query, string reportRoot, CancellationToken cancellationToken, IProgress<decimal>? progress)
    {
        logger.LogInformation("AnimeThemes MP3: Starting batch generation for root -> {Root}", reportRoot);
        var (results, processed, skipped, errors, vfsLinksCreated) = (new List<ThemeMp3OperationResult>(), 0, 0, 0, 0);
        var (skippedAlreadyExists, skippedNotFound, skippedSeasonal, skippedDuplicateSeries) = (0, 0, 0, 0);
        var processedSeries = new ConcurrentDictionary<int, byte>();
        var newlyGenerated = new ConcurrentBag<(string Folder, string Slug)>();
        var seriesIdsToRefresh = new ConcurrentBag<int>();
        bool wasCancelled = false;
        var itemProgress = progress.Throttle().ForItems(folders.Count);
        itemProgress.Report(0);

        try
        {
            await Parallel.ForEachAsync(folders, DefaultParallelOptions(cancellationToken), async (folder, token) =>
            {
                try
                {
                    var processResult = await ProcessSingleAsync(query with { Path = folder, Batch = true }, processedSeries, token).ConfigureAwait(false);
                    lock (results)
                    {
                        results.Add(processResult);
                        if (processResult.Status == "ok")
                        {
                            processed++;
                            vfsLinksCreated += processResult.VfsLinksCreated;
                            if (!string.IsNullOrWhiteSpace(processResult.Folder))
                                newlyGenerated.Add((processResult.Folder, StandardizeSlug(processResult.Slug)));
                            if (!string.IsNullOrEmpty(processResult.VfsLinkPath) && processResult.SeriesId is > 0)
                                seriesIdsToRefresh.Add(processResult.SeriesId.Value);
                        }
                        else if (processResult.Status == "skipped")
                        {
                            skipped++;
                            switch (processResult.SkipReason)
                            {
                                case "exists":
                                    skippedAlreadyExists++;
                                    break;
                                case "seasonal":
                                    skippedSeasonal++;
                                    break;
                                case "duplicate":
                                    skippedDuplicateSeries++;
                                    break;
                                default:
                                    skippedNotFound++;
                                    break;
                            }
                        }
                        else
                            errors++;
                    }
                }
                finally
                {
                    itemProgress.Increment();
                }
            });
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
            logger.LogInformation("AnimeThemes MP3: Batch generation cancelled -> flushing {Count} generated theme(s) to cache...", newlyGenerated.Count);
            lock (results)
                results.Add(new(reportRoot, "cancelled", "Batch generation was cancelled."));
        }
        finally
        {
            if (!newlyGenerated.IsEmpty)
                AddBatchToThemeMp3Cache(newlyGenerated);
        }

        if (!wasCancelled && !seriesIdsToRefresh.IsEmpty && plexClient.IsEnabled && !Settings.Advanced.DisableVfsGeneration)
            RefreshGeneratedSeriesInPlex([.. seriesIdsToRefresh.Distinct()]);

        logger.LogInformation("AnimeThemes MP3: Batch generation {Status} -> {Processed} processed, {Skipped} skipped, {Errors} errors", wasCancelled ? "cancelled" : "finished", processed, skipped, errors);
        return new ThemeMp3BatchResult(reportRoot, results, processed, skipped, errors, vfsLinksCreated, skippedAlreadyExists, skippedNotFound, skippedSeasonal, skippedDuplicateSeries);
    }

    /// <summary>Standardizes a raw or display theme slug into the canonical 'OP#' or 'ED#' format.</summary>
    /// <param name="slug">The slug string to parse.</param>
    /// <returns>The standardized slug (e.g. OP1, ED2), or the original slug if unparseable.</returns>
    private static string StandardizeSlug(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return "";
        string rawSlug = slug.Trim();
        var match = AnimeThemesHelper.SlugStandardizeRegex().Match(rawSlug);
        if (match.Success)
        {
            string type = match.Groups[1].Value.StartsWith("O", StringComparison.OrdinalIgnoreCase) ? "OP" : "ED";
            string numberValue = string.IsNullOrEmpty(match.Groups[2].Value) ? "1" : match.Groups[2].Value;
            return type + numberValue;
        }
        return rawSlug;
    }

    /// <summary>Schedules a single detached Plex metadata refresh pass after <see cref="AdvancedConfig.PlexScanDelay"/> for newly generated themes.</summary>
    /// <param name="seriesIds">The distinct Shoko series IDs whose Plex metadata should be refreshed.</param>
    private void RefreshGeneratedSeriesInPlex(IReadOnlyCollection<int> seriesIds)
    {
        if (seriesIds.Count == 0)
            return;

        VfsShared.RunDetached(async () =>
        {
            int bufferSeconds = Settings.Advanced.PlexScanDelay;
            if (bufferSeconds > 0)
                await Task.Delay(TimeSpan.FromSeconds(bufferSeconds)).ConfigureAwait(false);

            foreach (int seriesId in seriesIds)
                try
                {
                    logger.LogDebug("AnimeThemes MP3: Refreshing Plex metadata for series [{LocalId}]", seriesId);
                    await plexClient.RefreshSeriesMetadataAsync(seriesId, metadataService).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "AnimeThemes MP3: Failed to trigger Plex refresh for series [{LocalId}]", seriesId);
                }
        });
    }

    /// <summary>Finds the first allowed, non-ignored video file inside the specified folder (checking immediate season/specials subfolders when not fully recursive).</summary>
    /// <param name="folder">The folder path to search.</param>
    /// <param name="recursive">Whether to search subdirectories recursively.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The resolved physical video path, or <c>null</c> if none was found.</returns>
    private string? FindFirstVideoInFolder(string folder, bool recursive, CancellationToken cancellationToken)
    {
        var ignoredNames = VfsShared.GetIgnoredFolderNames(Settings);
        bool IsEligibleVideo(string file) => videoService.IsAllowedVideoExtension(file) && !VfsShared.IsPathIgnored(file, videoService, Settings, ignoredNames, relativeTo: folder, fileSystem: fileSystem);
        var listingOptions = new FileSystemListingOptions
        {
            Recursive = recursive,
            Filter = entry => !VfsShared.IsPathIgnored(entry.Path, videoService, Settings, ignoredNames, relativeTo: folder, isDirectory: entry.IsDirectory, fileSystem: fileSystem),
        };
        return fileSystem.GetFilePaths(folder, listingOptions, cancellationToken).FirstOrDefault(IsEligibleVideo) is { } directMatch ? directMatch
            : recursive ? null
            : fileSystem
                .GetDirectoryPaths(folder, cancellationToken: cancellationToken)
                .Where(subDir =>
                    VfsHelper.IsSeasonSubfolder(Path.GetFileName(subDir)) && !VfsShared.IsPathIgnored(subDir, videoService, Settings, ignoredNames, relativeTo: folder, isDirectory: true, fileSystem: fileSystem)
                )
                .SelectMany(subDir => fileSystem.GetFilePaths(subDir, cancellationToken: cancellationToken))
                .FirstOrDefault(IsEligibleVideo);
    }

    /// <summary>Checks if a slug corresponds to an Opening theme.</summary>
    /// <param name="slug">The theme slug string.</param>
    /// <returns>True if the slug represents an Opening theme.</returns>
    private static bool IsOp(string slug) => AnimeThemesHelper.OpRegex().IsMatch(slug);

    /// <summary>Checks if a slug corresponds to an Ending theme.</summary>
    /// <param name="slug">The theme slug string.</param>
    /// <returns>True if the slug represents an Ending theme.</returns>
    private static bool IsEd(string slug) => AnimeThemesHelper.EdRegex().IsMatch(slug);

    /// <summary>Extracts the numeric suffix from a theme slug, defaulting to 1 if unnumbered or unparseable.</summary>
    /// <param name="baseSlug">The base slug to extract numbers from.</param>
    /// <returns>The extracted number, or 1 if unnumbered.</returns>
    private static int ExtractSlugNumber(string baseSlug) => AnimeThemesHelper.NumberRegex().Match(baseSlug) is { Success: true } match && int.TryParse(match.Value, out var numberValue) ? numberValue : 1;

    #endregion
}
