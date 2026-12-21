using System.Text.Json;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Shoko.Abstractions.Metadata.Image.Options;
using Shoko.Abstractions.Video.Services;
using ShokoRelay.AnimeThemes;
using ShokoRelay.Jobs;
using IoFile = System.IO.File;

namespace ShokoRelay.Controllers;

/// <summary>Handles Shoko-specific automation tasks including VFS construction and housekeeping.</summary>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="plexClient">Plex client.</param>
/// <param name="shokoImportService">Shoko import service.</param>
/// <param name="videoService">Shoko video service.</param>
/// <param name="imageManager">Shoko image manager.</param>
/// <param name="imageSyncService">Shoko image sync service.</param>
/// <param name="plexMetadata">Plex metadata mapper.</param>
/// <param name="animeThemesMp3Generator">AnimeThemes MP3 generator.</param>
/// <param name="logger">Logger instance.</param>
[ApiController]
[RelayAdminAuthorize]
[Route(ShokoRelayConstants.BasePath)]
[ApiVersion(ShokoRelayConstants.ApiVersion)]
public class ShokoController(
    ConfigProvider configProvider,
    IMetadataService metadataService,
    PlexClient plexClient,
    ShokoImportService shokoImportService,
    IVideoService videoService,
    IImageManager imageManager,
    ImageSyncService imageSyncService,
    PlexMetadata plexMetadata,
    AnimeThemesMp3Generator animeThemesMp3Generator,
    ILogger<ShokoController> logger
) : ShokoRelayBaseController(configProvider, metadataService, plexClient, logger)
{
    #region Virtual File System

    /// <summary>Cached serialized JSON payload of the full VFS tree to bypass redundant disk and LINQ processing.</summary>
    private static string? s_cachedTreeJson;

    /// <summary>Cached serialized lightweight summary JSON payload (without nested files/seasons) for fast VFS Browser initial loads.</summary>
    private static string? s_cachedSummaryJson;

    /// <summary>Pre-serialized per-series detail JSON keyed by <c>(RootName, SeriesId)</c> for instant lazy expansion.</summary>
    private static Dictionary<(string RootName, int SeriesId), string> s_cachedSeriesNodesJson = [];

    /// <summary>Last write timestamp of the blueprint file used to invalidate the cached JSON.</summary>
    private static DateTime s_lastBlueprintWriteUtc = DateTime.MinValue;

    /// <summary>Last blueprint save version used to invalidate the cached JSON.</summary>
    private static long s_lastBlueprintVersion = -1;

    /// <summary>Last Theme.mp3 cache version used to invalidate the cached JSON.</summary>
    private static long s_lastMp3CacheVersion = -1;

    /// <summary>Lock object for synchronizing tree cache updates.</summary>
    private static readonly Lock s_treeCacheLock = new();

    /// <summary>Builds the VFS symlink tree for configured managed folders.</summary>
    /// <param name="clean">Whether to clear the existing root.</param>
    /// <param name="run">Flag required to execute build.</param>
    /// <param name="filter">Optional comma-separated list of Shoko or AniDB series IDs to filter the operation.</param>
    /// <param name="queue">When <c>true</c>, enqueues the job in Shoko's queue and returns immediately.</param>
    /// <returns>A task representing the result of the build outcome.</returns>
    [HttpGet("vfs")]
    public Task<IActionResult> BuildVfs([FromQuery] bool clean = true, [FromQuery] bool run = false, [FromQuery] string? filter = null, [FromQuery] bool queue = false)
    {
        return ValidateFilterOrBadRequest(filter, out var filterIds) is { } guard ? Task.FromResult(guard)
            : !run ? Task.FromResult<IActionResult>(Ok(new RelayResponse<object>(Status: "skipped", Message: "Set run=true to build the VFS")))
            : ExecuteFilteredJobAsync<VfsBuildJob>(ShokoRelayConstants.TaskVfsBuild, queue, filterIds, (job, normalizedFilter, filterKey) =>
            {
                job.Filter = normalizedFilter;
                job.FilterKey = filterKey;
                job.Clean = clean;
            });
    }

    /// <summary>Audits the VFS to find and remove orphaned series folders and broken symlinks.</summary>
    /// <param name="queue">When <c>true</c>, enqueues the job in Shoko's queue and returns immediately.</param>
    /// <returns>A task representing the result of the audit operation.</returns>
    [HttpGet("vfs/audit")]
    public Task<IActionResult> AuditVfs([FromQuery] bool queue = false) => ExecuteQueuedJobAsync<VfsAuditJob>(ShokoRelayConstants.TaskVfsAudit, queue);

    /// <summary>Updates the local VFS overrides CSV file after validating syntax and checking AniDB ID existence.</summary>
    /// <param name="content">Raw CSV text.</param>
    /// <returns>Success response with optional warnings, or 400 Bad Request if invalid syntax is detected.</returns>
    [HttpPost("vfs/overrides")]
    public IActionResult SaveVfsOverrides([FromBody] string content)
    {
        try
        {
            var (errors, warnings) = OverrideHelper.ValidateOverrides(content, MetadataService);
            if (errors.Count > 0)
                return BadRequest(new RelayResponse<object>(Status: "error", Message: string.Join(Environment.NewLine, errors), Data: new { errors, warnings }));

            Logger.LogInformation("Shoko: Updating VFS overrides file...");
            VfsShared.WriteTextAtomic(Path.Combine(ConfigDirectory, ShokoRelayConstants.FileVfsOverrides), content ?? string.Empty);
            OverrideHelper.Reload();
            plexMetadata.ClearCache();
            return Ok(new RelayResponse<object>(Data: new { warnings }));
        }
        catch (Exception exception)
        {
            return BadRequest(new RelayResponse<object>(Status: "error", Message: exception.Message));
        }
    }

    /// <summary>Returns a hierarchical representation of the VFS structure grouped by import root friendly names, including a virtual All tab and Theme.mp3 status.</summary>
    /// <param name="refresh">When <c>true</c>, re-resolves series display titles from current provider settings and updates the blueprint cache before returning.</param>
    /// <param name="summary">When <c>true</c>, omits nested <c>rootFiles</c> and <c>seasons</c> so the VFS Browser loads rapidly and fetches details lazily on expand.</param>
    /// <returns>A JSON object containing the folder and file hierarchy.</returns>
    [HttpGet("vfs/tree")]
    public async Task<IActionResult> GetVfsTree([FromQuery] bool refresh = false, [FromQuery] bool summary = false)
    {
        SetNoCacheHeaders();

        if (!IoFile.Exists(VfsShared.BlueprintFilePath))
            return Content( /*lang=json,strict*/
                "{\"roots\":[]}",
                "application/json"
            );

        if (refresh)
            await RefreshBlueprintTitlesAsync(HttpContext.RequestAborted).ConfigureAwait(false);

        var (fullJson, summaryJson, _, currentEtag) = await EnsureVfsTreeCacheAsync(summary, HttpContext.RequestAborted).ConfigureAwait(false);
        Response.Headers.ETag = currentEtag;
        if (!refresh && Request.Headers.IfNoneMatch.Any(tag => string.Equals(tag, currentEtag, StringComparison.Ordinal)))
            return StatusCode(304);

        string? payload = summary ? summaryJson : fullJson;
        // Bypass MVC's default Newtonsoft.Json formatter and return explicit System.Text.Json to preserve attribute-based casing
        return Content(
            payload
                ?? /*lang=json,strict*/
                "{\"roots\":[]}",
            "application/json"
        );
    }

    /// <summary>Returns the pre-serialized <c>rootFiles</c> and <c>seasons</c> detail JSON for a single VFS series when expanding a row in summary mode.</summary>
    /// <param name="seriesId">The primary Shoko Series ID.</param>
    /// <param name="root">Optional root tab name (defaults to <c>All</c> on multi-root setups).</param>
    /// <returns>A JSON object containing <c>rootFiles</c> and <c>seasons</c>, or <c>404 Not Found</c>.</returns>
    [HttpGet("vfs/tree/{seriesId:int}")]
    public async Task<IActionResult> GetVfsTreeSeries(int seriesId, [FromQuery] string? root = null)
    {
        SetNoCacheHeaders();

        if (!IoFile.Exists(VfsShared.BlueprintFilePath))
            return NotFound();

        var (_, _, seriesNodes, _) = await EnsureVfsTreeCacheAsync(summaryEtag: false, HttpContext.RequestAborted).ConfigureAwait(false);
        if (seriesNodes == null)
            return NotFound();

        if (!string.IsNullOrWhiteSpace(root) && seriesNodes.TryGetValue((root, seriesId), out string? exactJson))
            return Content(exactJson, "application/json");

        if (seriesNodes.TryGetValue(("All", seriesId), out string? allJson))
            return Content(allJson, "application/json");

        string? fallbackJson = seriesNodes.FirstOrDefault(entry => entry.Key.SeriesId == seriesId).Value;
        return fallbackJson != null ? Content(fallbackJson, "application/json") : NotFound();
    }

    /// <summary>Re-resolves series display titles in <c>vfs_blueprint.cache</c> against current provider settings.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async Task RefreshBlueprintTitlesAsync(CancellationToken cancellationToken)
    {
        await VfsShared.VfsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var blueprint = VfsShared.LoadBlueprint();
            bool updated = false;
            foreach (var rootDict in blueprint.Values)
            foreach (var seriesEntry in rootDict.ToList())
                if (MetadataService.GetShokoSeriesByID(seriesEntry.Key) is { } shokoSeries)
                {
                    string latestTitle = TextHelper.ResolveFullSeriesTitles(shokoSeries).DisplayTitle;
                    if (!string.Equals(seriesEntry.Value.Title, latestTitle, StringComparison.Ordinal))
                    {
                        rootDict[seriesEntry.Key] = seriesEntry.Value with { Title = latestTitle };
                        updated = true;
                    }
                }

            if (updated)
                VfsShared.SaveBlueprint(blueprint);
        }
        finally
        {
            VfsShared.VfsLock.Release();
        }
    }

    /// <summary>Ensures the full tree, summary tree, and per-series detail JSON caches are current and returns them alongside the active ETag.</summary>
    /// <param name="summaryEtag">Whether to generate the ETag for summary mode or full mode.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Cached JSON payloads and the active ETag string.</returns>
    private async Task<(string? FullJson, string? SummaryJson, Dictionary<(string RootName, int SeriesId), string>? SeriesNodes, string ETag)> EnsureVfsTreeCacheAsync(
        bool summaryEtag,
        CancellationToken cancellationToken
    )
    {
        var mp3Cache = animeThemesMp3Generator.GetCachedThemeMp3s();
        var mp3CacheVersion = animeThemesMp3Generator.CacheVersion;
        var lastWrite = IoFile.GetLastWriteTimeUtc(VfsShared.BlueprintFilePath);
        var version = VfsShared.BlueprintVersion;
        string currentEtag = $"\"vfs-{(summaryEtag ? "s-" : "")}{version}-{mp3CacheVersion}-{lastWrite.Ticks}\"";

        lock (s_treeCacheLock)
            if (s_cachedTreeJson != null && s_cachedSummaryJson != null && s_lastBlueprintWriteUtc == lastWrite && s_lastBlueprintVersion == version && s_lastMp3CacheVersion == mp3CacheVersion)
                return (s_cachedTreeJson, s_cachedSummaryJson, s_cachedSeriesNodesJson, currentEtag);

        try
        {
            var normalizedMp3Cache = new Dictionary<string, (string Slug, string Upgrade)>(StringComparer.OrdinalIgnoreCase);
            foreach (var (folderPath, rawValue) in mp3Cache)
            {
                var parts = (rawValue ?? string.Empty).Split('|', 2);
                normalizedMp3Cache[folderPath.Replace('\\', '/').TrimEnd('/')] = (parts[0], parts.Length > 1 ? parts[1] : string.Empty);
            }

            // Steps out of a Season/Specials subfolder to locate the series' physical directory for Theme.mp3 cache lookups
            static string? ResolveSeriesPhysicalDir(string? sourcePath)
            {
                if (string.IsNullOrWhiteSpace(sourcePath))
                    return null;

                string normalized = sourcePath.Replace('\\', '/');
                int slashIndex = normalized.LastIndexOf('/');
                if (slashIndex <= 0)
                    return null;

                string directDir = normalized[..slashIndex];
                int parentSlashIndex = directDir.LastIndexOf('/');
                string folderName = parentSlashIndex >= 0 ? directDir[(parentSlashIndex + 1)..] : directDir;
                return parentSlashIndex > 0 && VfsHelper.IsSeasonSubfolder(folderName) ? directDir[..parentSlashIndex] : directDir;
            }

            // Resolves Theme.mp3 existence, slug, upgrade status, tooltip text, and physical source directory
            object BuildThemeInfo(List<VfsBlueprintFile> rootFiles, List<VfsBlueprintSeason> seasons)
            {
                bool hasTheme = rootFiles.Any(static file => string.Equals(file.Name, "Theme.mp3", StringComparison.Ordinal));
                var validSeasons = seasons.Where(static season => season.Name.StartsWith("season", StringComparison.OrdinalIgnoreCase) || season.Name.Equals("specials", StringComparison.OrdinalIgnoreCase));
                var movieFiles = seasons.Where(static season => season.Name.StartsWith("Movie ❯ ", StringComparison.Ordinal)).SelectMany(static season => season.Files).ToList();
                var movieFile = movieFiles.FirstOrDefault(static file => !file.Name.Contains('/') && !file.Name.Contains('\\'))
                    ?? movieFiles.FirstOrDefault(static file => !file.Name.Replace('\\', '/').StartsWith("shorts/", StringComparison.OrdinalIgnoreCase));
                var firstFile = rootFiles.FirstOrDefault() ?? validSeasons.SelectMany(static season => season.Files).FirstOrDefault() ?? movieFile;

                string? sourceDir = ResolveSeriesPhysicalDir(firstFile?.Source);
                var (slug, upgrade) = (string.Empty, string.Empty);
                if (hasTheme && !string.IsNullOrWhiteSpace(firstFile?.Source))
                {
                    string normalizedSource = firstFile.Source.Replace('\\', '/');
                    int slashIndex = normalizedSource.LastIndexOf('/');
                    string? directDir = slashIndex > 0 ? normalizedSource[..slashIndex].TrimEnd('/') : null;
                    if ((directDir != null && normalizedMp3Cache.TryGetValue(directDir, out var directEntry)) || (sourceDir != null && normalizedMp3Cache.TryGetValue(sourceDir.TrimEnd('/'), out directEntry)))
                        (slug, upgrade) = directEntry;
                }

                bool isOp = !string.IsNullOrEmpty(slug) && AnimeThemesHelper.OpRegex().IsMatch(slug);
                bool isOp1 = !string.IsNullOrEmpty(slug) && AnimeThemesHelper.Op1Regex().IsMatch(slug);
                bool isOpAvail = hasTheme && !string.IsNullOrEmpty(upgrade);
                bool isOverridden = hasTheme && isOp && !isOp1;
                string state =
                    !hasTheme ? "missing"
                    : isOpAvail ? "op-avail"
                    : isOverridden ? "user-over"
                    : "exists";
                string tooltip = !hasTheme
                    ? "Theme.mp3 Missing (Click to Generate)"
                    : $"Theme.mp3 Exists{(string.IsNullOrEmpty(slug) ? string.Empty : $" ({slug})")}{(isOpAvail ? " (Opening Available)" : string.Empty)}";

                return new
                {
                    hasTheme,
                    slug,
                    upgrade,
                    state,
                    tooltip,
                    sourceDir,
                };
            }

            // Deduplicates root files and season files across multiple blueprint entries for the same series
            static (List<VfsBlueprintFile> RootFiles, List<VfsBlueprintSeason> Seasons) MergeSeriesEntries(IEnumerable<VfsBlueprintSeries> entries)
            {
                var rootFiles = entries.SelectMany(static series => series.RootFiles).DistinctBy(static file => (file.Name, file.Source)).ToList();
                var seasons = entries
                    .SelectMany(static series => series.Seasons)
                    .GroupBy(static season => season.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(static seasonGroup =>
                    {
                        var firstSeason = seasonGroup.First();
                        return firstSeason with { Files = [.. seasonGroup.SelectMany(static season => season.Files).DistinctBy(static file => (file.Name, file.Source))] };
                    })
                    .ToList();
                return (rootFiles, seasons);
            }

            // Separates flat root files from show-level local extra subfolder entries (e.g. "Scenes/extra.mkv")
            static (List<VfsBlueprintFile> DirectFiles, List<(string Folder, List<VfsBlueprintFile> Files)> LocalExtraGroups) PartitionRootFiles(List<VfsBlueprintFile> rawRootFiles)
            {
                var directFiles = new List<VfsBlueprintFile>();
                var extraGroups = new Dictionary<string, List<VfsBlueprintFile>>(StringComparer.OrdinalIgnoreCase);

                foreach (var file in rawRootFiles)
                {
                    string normalizedName = file.Name.Replace('\\', '/').TrimStart('/');
                    int slashIndex = normalizedName.IndexOf('/');
                    if (slashIndex <= 0)
                    {
                        directFiles.Add(file);
                        continue;
                    }

                    string folderName = normalizedName[..slashIndex];
                    string innerName = normalizedName[(slashIndex + 1)..];
                    if (!extraGroups.TryGetValue(folderName, out var list))
                        extraGroups[folderName] = list = [];
                    list.Add(new VfsBlueprintFile(innerName, file.Source));
                }

                return (
                    directFiles,
                    [
                        .. extraGroups
                            .OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                            .Select(static pair => (pair.Key, pair.Value.OrderBy(static file => file.Name, StringComparer.OrdinalIgnoreCase).ToList())),
                    ]
                );
            }

            // Projects movie, local extra, and standard season branches with display labels and metadata route keys
            static List<object> ProjectSeasons(List<VfsBlueprintSeason> seasons, List<(string Folder, List<VfsBlueprintFile> Files)> localExtraGroups, int seriesId)
            {
                var movieSeasons = seasons.Where(static season => season.Name.StartsWith("Movie ❯ ", StringComparison.Ordinal)).ToList();
                var regularSeasons = seasons.Where(static season => !season.Name.StartsWith("Movie ❯ ", StringComparison.Ordinal)).ToList();
                var projected = new List<object>(seasons.Count + localExtraGroups.Count);

                for (int movieIndex = 0; movieIndex < movieSeasons.Count; movieIndex++)
                {
                    var movieSeason = movieSeasons[movieIndex];
                    string movieId = movieSeason.Name.Length > 8 ? movieSeason.Name[8..] : string.Empty;
                    string? metadataKey = !string.IsNullOrEmpty(movieId) ? $"m{movieId}" : null;
                    projected.Add(
                        new
                        {
                            name = movieSeason.Name,
                            displayName = movieSeasons.Count > 1 ? $"Movie {movieIndex + 1}" : "Movie",
                            isMovie = true,
                            isLocal = false,
                            seasonId = movieSeason.SeasonId,
                            metadataKey,
                            metadataLabel = metadataKey,
                            files = movieSeason.Files,
                        }
                    );
                }

                foreach (var (folderName, extraFiles) in localExtraGroups)
                    projected.Add(
                        new
                        {
                            name = folderName,
                            displayName = folderName,
                            isMovie = false,
                            isLocal = true,
                            seasonId = (int?)null,
                            metadataKey = (string?)null,
                            metadataLabel = (string?)null,
                            files = extraFiles,
                        }
                    );

                foreach (var regularSeason in regularSeasons)
                    projected.Add(
                        new
                        {
                            name = regularSeason.Name,
                            displayName = regularSeason.Name,
                            isMovie = false,
                            isLocal = false,
                            seasonId = regularSeason.SeasonId,
                            metadataKey = regularSeason.SeasonId.HasValue ? $"{seriesId}s{regularSeason.SeasonId.Value}" : null,
                            metadataLabel = regularSeason.SeasonId.HasValue ? $"m{seriesId}s{regularSeason.SeasonId.Value}" : null,
                            files = regularSeason.Files,
                        }
                    );

                return projected;
            }

            // Normalize Managed Folder paths and effective VFS base paths to match blueprint keys consistently while filtering out VFS-disabled folders.
            var managedFolders = videoService
                .GetAllManagedFolders()
                ?.Where(VfsShared.IsVfsEnabledFolder)
                .Select(folder => new
                {
                    ManagedPath = VfsShared.TrimRoot(folder.Path) ?? string.Empty,
                    VfsBasePath = VfsShared.ResolveVfsBasePath(folder) ?? string.Empty,
                    folder.Name,
                })
                .ToList()
                ?? [];

            using var stream = VfsShared.OpenReadShared(VfsShared.BlueprintFilePath);
            var data = await JsonSerializer.DeserializeAsync<Dictionary<string, Dictionary<int, VfsBlueprintSeries>>>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (data == null)
                return (null, null, null, currentEtag);

            // Map blueprint entries to their friendly Shoko names and group them to prevent redundant tabs for sub-directories.
            var rawRoots = data.Select(root =>
                {
                    var parentDir = VfsShared.TrimRoot(Path.GetDirectoryName(root.Key)) ?? string.Empty;
                    var vfsBaseMatches = managedFolders.Where(folder => string.Equals(parentDir, folder.VfsBasePath, VfsShared.PathComparison)).ToList();
                    var match =
                        vfsBaseMatches.Count == 1
                            ? vfsBaseMatches[0]
                            : (vfsBaseMatches.Count == 0 ? managedFolders.FirstOrDefault(folder => string.Equals(parentDir, folder.ManagedPath, VfsShared.PathComparison)) : null);
                    var fallback = Path.GetFileName(parentDir);
                    string tabName = match?.Name ?? (!string.IsNullOrEmpty(fallback) ? fallback : (!string.IsNullOrEmpty(parentDir) ? parentDir : "Unknown"));

                    return new { Name = tabName, Series = root.Value.Values };
                })
                .GroupBy(rootGroup => rootGroup.Name)
                .Select(group =>
                {
                    // Safely merge TV and Movie blueprint entries sharing the same Shoko Series ID within a unified root tab
                    var mergedSeries = group
                        .SelectMany(static entry => entry.Series)
                        .GroupBy(static series => series.SeriesId)
                        .Select(seriesGroup =>
                        {
                            var first = seriesGroup.First();
                            var (rootFiles, seasons) = MergeSeriesEntries(seriesGroup);
                            return (first, rootFiles, seasons);
                        })
                        .OrderBy(static item => item.first.Title ?? string.Empty)
                        .ToList();

                    return (Name: group.Key, Series: mergedSeries);
                })
                .OrderBy(static root => root.Name)
                .ToList();

            var projectedRoots = new List<object>();
            var summaryRoots = new List<object>();
            var seriesNodes = new Dictionary<(string RootName, int SeriesId), string>();

            if (rawRoots.Count > 1)
            {
                var allFullSeries = new List<object>();
                var allSummarySeries = new List<object>();

                foreach (
                    var seriesGroup in rawRoots
                        .SelectMany(static root => root.Series.Select(static item => item.first with { RootFiles = item.rootFiles, Seasons = item.seasons }))
                        .GroupBy(static series => series.SeriesId)
                        .OrderBy(static seriesGroup => seriesGroup.First().Title ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                )
                {
                    var first = seriesGroup.First();
                    var (rootFiles, seasons) = MergeSeriesEntries(seriesGroup);
                    var (directFiles, localExtras) = PartitionRootFiles(rootFiles);
                    var projectedSeasons = ProjectSeasons(seasons, localExtras, first.SeriesId);
                    var theme = BuildThemeInfo(rootFiles, seasons);

                    allFullSeries.Add(
                        new
                        {
                            id = first.SeriesId,
                            anidbId = first.AnidbId,
                            title = first.Title,
                            rootFiles = directFiles,
                            seasons = projectedSeasons,
                            theme,
                        }
                    );
                    allSummarySeries.Add(
                        new
                        {
                            id = first.SeriesId,
                            anidbId = first.AnidbId,
                            title = first.Title,
                            theme,
                        }
                    );
                    seriesNodes[("All", first.SeriesId)] = JsonSerializer.Serialize(new { rootFiles = directFiles, seasons = projectedSeasons });
                }

                projectedRoots.Add(new { name = "All", series = allFullSeries });
                summaryRoots.Add(new { name = "All", series = allSummarySeries });
            }

            foreach (var (rootName, rootSeries) in rawRoots)
            {
                var rootFullSeries = new List<object>(rootSeries.Count);
                var rootSummarySeries = new List<object>(rootSeries.Count);

                foreach (var (first, rootFiles, seasons) in rootSeries)
                {
                    var (directFiles, localExtras) = PartitionRootFiles(rootFiles);
                    var projectedSeasons = ProjectSeasons(seasons, localExtras, first.SeriesId);
                    var theme = BuildThemeInfo(rootFiles, seasons);

                    rootFullSeries.Add(
                        new
                        {
                            id = first.SeriesId,
                            anidbId = first.AnidbId,
                            title = first.Title,
                            rootFiles = directFiles,
                            seasons = projectedSeasons,
                            theme,
                        }
                    );
                    rootSummarySeries.Add(
                        new
                        {
                            id = first.SeriesId,
                            anidbId = first.AnidbId,
                            title = first.Title,
                            theme,
                        }
                    );
                    seriesNodes[(rootName, first.SeriesId)] = JsonSerializer.Serialize(new { rootFiles = directFiles, seasons = projectedSeasons });
                }

                projectedRoots.Add(new { name = rootName, series = rootFullSeries });
                summaryRoots.Add(new { name = rootName, series = rootSummarySeries });
            }

            var fullJson = JsonSerializer.Serialize(new { roots = projectedRoots });
            var summaryJson = JsonSerializer.Serialize(new { roots = summaryRoots });
            var currentLastWrite = IoFile.GetLastWriteTimeUtc(VfsShared.BlueprintFilePath);
            var currentVersion = VfsShared.BlueprintVersion;
            var currentMp3Version = animeThemesMp3Generator.CacheVersion;

            lock (s_treeCacheLock)
            {
                if (currentLastWrite == lastWrite && currentVersion == version && currentMp3Version == mp3CacheVersion)
                {
                    s_cachedTreeJson = fullJson;
                    s_cachedSummaryJson = summaryJson;
                    s_cachedSeriesNodesJson = seriesNodes;
                    s_lastBlueprintWriteUtc = lastWrite;
                    s_lastBlueprintVersion = version;
                    s_lastMp3CacheVersion = currentMp3Version;
                }
            }

            return (fullJson, summaryJson, seriesNodes, currentEtag);
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Shoko: Failed to parse VFS blueprint cache");
            return (null, null, null, currentEtag);
        }
    }

    #endregion

    #region Automation

    /// <summary>Result data for a Purge Missing Files operation.</summary>
    /// <param name="DryRun">Whether the operation was a dry run.</param>
    /// <param name="TrashOnly">Whether only Plex trash was processed.</param>
    /// <param name="Processed">Count of Shoko database records removed.</param>
    /// <param name="Removed">List of Shoko file paths removed.</param>
    /// <param name="PlexRemoved">List of Plex trashed item display names.</param>
    /// <param name="PlexMessages">List of Plex trash status messages.</param>
    /// <param name="SkippedOfflineFolders">Optional list of offline or unmounted managed folders skipped during missing-file evaluation.</param>
    /// <param name="MissingFromDiskCount">Number of removed files missing from disk.</param>
    /// <param name="IgnoredRuleCount">Number of removed files matched by Relay ignore rules.</param>
    public record PurgeMissingResult(
        bool DryRun,
        bool TrashOnly,
        int Processed,
        List<string> Removed,
        List<string> PlexRemoved,
        List<string> PlexMessages,
        List<string>? SkippedOfflineFolders = null,
        int MissingFromDiskCount = 0,
        int IgnoredRuleCount = 0
    );

    /// <summary>Removes records for video files that no longer exist on disk from Shoko, or safely empties Plex trash.</summary>
    /// <param name="dryRun">Whether to skip writes.</param>
    /// <param name="trashOnly">If true, skips Shoko database purging and only evaluates/empties Plex trash.</param>
    /// <param name="threshold">Optional percentage threshold override (1-100) for Plex trash empty.</param>
    /// <param name="queue">When <c>true</c>, enqueues the job in Shoko's queue and returns immediately.</param>
    /// <returns>A task representing the result of the purge/empty operation.</returns>
    [HttpGet]
    [HttpPost]
    [Route("shoko/purge-missing")]
    public Task<IActionResult> PurgeMissingFiles([FromQuery] bool dryRun = true, [FromQuery] bool trashOnly = false, [FromQuery] int? threshold = null, [FromQuery] bool queue = false) =>
        ExecuteQueuedJobAsync<PurgeMissingJob>(ShokoRelayConstants.TaskShokoPurgeMissing, queue, job =>
        {
            job.DryRun = dryRun;
            job.TrashOnly = trashOnly;
            job.Threshold = threshold;
        });

    /// <summary>Triggers an import scan in Shoko.</summary>
    /// <returns>Scanned folder list.</returns>
    [HttpPost("shoko/import")]
    public async Task<IActionResult> RunShokoImport()
    {
        Logger.LogInformation("Shoko: Import scan triggered manually");
        var scanned = await shokoImportService.TriggerImportAsync().ConfigureAwait(false);
        int scannedCount = scanned?.Count ?? 0;
        return Ok(new RelayResponse<object>(Data: new { scanned, scannedCount }, Summary: $"scanned: {scannedCount}"));
    }

    #endregion

    #region Watched Sync

    /// <summary>Synchronizes watched status between Plex and Shoko.</summary>
    /// <param name="dryRun">Whether to skip writes.</param>
    /// <param name="sinceHours">Optional lookback window in hours to limit processed items.</param>
    /// <param name="ratings">Whether to include ratings in the sync. Defaults to configuration.</param>
    /// <param name="progress">Whether to include playback progress in the sync. Defaults to configuration.</param>
    /// <param name="ignoreRewatches">Whether to ignore rewatches and resolve the earliest Plex watch date. Defaults to configuration.</param>
    /// <param name="import">Direction: <c>true</c> for Plex 🡸 Shoko (Import to Plex), <c>false</c> for Plex 🡺 Shoko (Sync to Shoko). Ignored when <paramref name="bidirectional"/> is <c>true</c>.</param>
    /// <param name="bidirectional">When <c>true</c>, synchronizes in both directions sequentially (Plex 🡺 Shoko followed by Plex 🡸 Shoko).</param>
    /// <param name="users">Optional override for the sync users configuration (0: All, 1: Admin, 2: Mapped, 3: None). Defaults to configuration.</param>
    /// <param name="libraryName">Optional filter to restrict sync to a specific Plex library by name.</param>
    /// <param name="queue">When <c>true</c>, enqueues the job in Shoko's queue and returns immediately.</param>
    /// <returns>A task representing the result of the synchronization.</returns>
    [HttpGet]
    [HttpPost]
    [Route("sync-watched")]
    public Task<IActionResult> SyncPlexWatched(
        [FromQuery] bool dryRun = true,
        [FromQuery] int? sinceHours = null,
        [FromQuery] bool? ratings = null,
        [FromQuery] bool? progress = null,
        [FromQuery] bool? ignoreRewatches = null,
        [FromQuery] bool import = false,
        [FromQuery] bool bidirectional = false,
        [FromQuery] SyncUserType? users = null,
        [FromQuery] string? libraryName = null,
        [FromQuery] bool queue = false
    ) =>
        !PlexClient.IsEnabled
            ? Task.FromResult<IActionResult>(BadRequest(new RelayResponse<object>(Status: "error", Message: "Plex configuration missing.")))
            : ExecuteQueuedJobAsync<WatchSyncJob>(ShokoRelayConstants.TaskShokoSyncWatched, queue, job =>
            {
                job.DryRun = dryRun;
                job.SinceHours = sinceHours;
                job.Ratings = ratings;
                job.SyncProgress = progress;
                job.IgnoreRewatches = ignoreRewatches;
                job.Import = import;
                job.Bidirectional = bidirectional;
                job.Users = users;
                job.LibraryName = libraryName;
            });

    #endregion

    #region Reports

    /// <summary>Generates a CSV report of all tags across Shoko series after applying default tag overrides.</summary>
    /// <returns>A plain-text CSV report listing source, tag, and series count.</returns>
    [HttpGet("reports/tags")]
    public IActionResult GetTagReport()
    {
        Response.Headers.ContentDisposition = $"inline; filename=\"{ShokoRelayConstants.FileTagsReport}\"";
        return Content(TagHelper.BuildTagReport(MetadataService), "text/csv; charset=utf-8");
    }

    /// <summary>Generates a CSV report of all credits and studios across Shoko series after applying default credit overrides.</summary>
    /// <returns>A plain-text CSV report listing source, credit, and series count.</returns>
    [HttpGet("reports/credits")]
    public IActionResult GetCreditReport()
    {
        Response.Headers.ContentDisposition = $"inline; filename=\"{ShokoRelayConstants.FileCreditsReport}\"";
        return Content(CastHelper.BuildCreditReport(MetadataService), "text/csv; charset=utf-8");
    }

    #endregion

    #region Source Linking

    /// <summary>Processes pending source symlinks or purges existing links from import roots.</summary>
    /// <param name="mapFile">The relative path to the mapping file.</param>
    /// <param name="purgeLinks">If true, all symlinks in the import roots (outside of the VFS) will be removed.</param>
    /// <param name="queue">When <c>true</c>, enqueues the job in Shoko's queue and returns immediately.</param>
    /// <returns>A task representing the result of the link processing.</returns>
    [HttpPost("map-symlinks")]
    public Task<IActionResult> ProcessSourceLinks([FromQuery] string? mapFile = null, [FromQuery] bool purgeLinks = false, [FromQuery] bool queue = false) =>
        !purgeLinks && string.IsNullOrWhiteSpace(mapFile)
            ? Task.FromResult<IActionResult>(BadRequest(new RelayResponse<object>(Status: "error", Message: "mapFile parameter is required when not purging.")))
            : ExecuteQueuedJobAsync<SourceLinksJob>(ShokoRelayConstants.TaskMapSymlinks, queue, job =>
            {
                job.MapFile = mapFile ?? string.Empty;
                job.PurgeLinks = purgeLinks;
            });

    #endregion

    #region Image Management

    /// <summary>Wipes and purges all custom user-submitted posters and Plex-generated episode screenshots uploaded by Shoko Relay.</summary>
    /// <returns>A JSON response with the total number of purged images.</returns>
    [HttpPost("shoko/purge-relay-custom-images")]
    public async Task<IActionResult> PurgeLocalImages()
    {
        Logger.LogInformation("Shoko: Starting a manual purge of all Relay-owned images...");
        int purgedCount = await imageSyncService.PurgeAllRelayImagesAsync().ConfigureAwait(false);
        Logger.LogInformation("Shoko: Purging complete. Purged {Count} images.", purgedCount);
        return Ok(new RelayResponse<object>(Data: new { purged = purgedCount }));
    }

    /// <summary>LEGACY: Wipes and purges all custom user-submitted posters and Plex-generated episode screenshots from Shoko. Use with caution!</summary>
    /// <returns>A JSON response with the total number of purged images.</returns>
    [HttpPost("shoko/purge-all-custom-images")]
    public async Task<IActionResult> PurgeAllLocalImages()
    {
        Logger.LogWarning("Shoko: Starting a legacy manual purge of ALL user and locally-generated images. This will remove images not uploaded by Shoko Relay!");
        int purgedCount = 0;
        var localImages = imageManager
            .GetAllImages(new ImageFilteringOptions { ImageSource = MetadataSource.Generated })
            .Concat(imageManager.GetAllImages(new ImageFilteringOptions { ImageSource = MetadataSource.User }))
            .ToList();
        foreach (var image in localImages)
            if (await imageManager.PurgeImage(image).ConfigureAwait(false))
                purgedCount++;

        Logger.LogInformation("Shoko: Legacy purging complete. Purged {Count} images.", purgedCount);
        return Ok(new RelayResponse<object>(Data: new { purged = purgedCount }));
    }

    #endregion
}
