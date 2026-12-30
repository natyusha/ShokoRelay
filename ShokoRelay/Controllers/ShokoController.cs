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
            return OkConditionalJson(
                "\"vfs-empty\"",
                /*lang=json,strict*/
                "{\"roots\":[]}",
                refresh
            );

        if (refresh)
            await RefreshBlueprintTitlesAsync(HttpContext.RequestAborted).ConfigureAwait(false);

        var (fullJson, summaryJson, _, currentEtag) = await VfsTreeCache.EnsureLoadedAsync(videoService, animeThemesMp3Generator, Logger, summary, HttpContext.RequestAborted).ConfigureAwait(false);
        return OkConditionalJson(
            currentEtag,
            (summary ? summaryJson : fullJson)
                ?? /*lang=json,strict*/
                "{\"roots\":[]}",
            refresh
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

        var (_, _, seriesNodes, _) = await VfsTreeCache.EnsureLoadedAsync(videoService, animeThemesMp3Generator, Logger, summaryEtag: false, HttpContext.RequestAborted).ConfigureAwait(false);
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

    /// <summary>Generates a CSV report of credits across Shoko series after applying default credit overrides.</summary>
    /// <param name="type">Credit bucket filter: <c>All</c> (follows configured settings), <c>Cast</c>, <c>Crew</c>, or <c>Companies</c> (bucket reports ignore settings).</param>
    /// <returns>A plain-text CSV report listing source, credit, and series count.</returns>
    [HttpGet("reports/credits")]
    public IActionResult GetCreditReport([FromQuery] CreditReportType type = CreditReportType.All)
    {
        Response.Headers.ContentDisposition = $"inline; filename=\"{ShokoRelayConstants.FileCreditsReport}\"";
        return Content(CastHelper.BuildCreditReport(MetadataService, type), "text/csv; charset=utf-8");
    }

    /// <summary>Generates a sectioned CSV report listing every Shoko series with its AniDB, TMDB, and AniList IDs and default titles grouped by link completeness.</summary>
    /// <param name="includeEpisodes">When <c>true</c>, includes indented per-episode link and default title rows beneath each series entry.</param>
    /// <returns>A plain-text CSV report grouped into Fully Linked, Missing TMDB Link, Missing AniList Link, and Has No Links sections.</returns>
    [HttpGet("reports/links")]
    public IActionResult GetLinksReport([FromQuery] bool includeEpisodes = false)
    {
        Response.Headers.ContentDisposition = $"inline; filename=\"{ShokoRelayConstants.FileLinksReport}\"";
        return Content(Report.BuildLinksReport(MetadataService, includeEpisodes), "text/csv; charset=utf-8");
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
