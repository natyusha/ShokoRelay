using System.Text.Json;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Shoko.Abstractions.Metadata.Image.Options;
using Shoko.Abstractions.ScheduledActions.Services;
using Shoko.Abstractions.Video.Services;
using ShokoRelay.Actions.Scheduled;
using ShokoRelay.Jobs;
using ShokoRelay.Services;
using ShokoRelay.Sync;
using IoFile = System.IO.File;

namespace ShokoRelay.Controllers;

/// <summary>Handles Shoko-specific automation tasks including VFS construction and housekeeping.</summary>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="plexClient">Plex client.</param>
/// <param name="shokoImportService">Shoko import service.</param>
/// <param name="watchedSyncService">Watched state sync service (Plex to Shoko).</param>
/// <param name="videoService">Shoko video service.</param>
/// <param name="imageManager">Shoko image manager.</param>
/// <param name="imageSyncService">Shoko image sync service.</param>
/// <param name="plexMetadata">Plex metadata mapper.</param>
/// <param name="scheduledActionService">Shoko scheduled action service.</param>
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
    SyncToShoko watchedSyncService,
    IVideoService videoService,
    IImageManager imageManager,
    ImageSyncService imageSyncService,
    PlexMetadata plexMetadata,
    IScheduledActionService scheduledActionService,
    ILogger<ShokoController> logger
) : ShokoRelayBaseController(configProvider, metadataService, plexClient, logger)
{
    #region Virtual File System

    /// <summary>Cached serialized JSON payload of the VFS tree to bypass redundant disk and LINQ processing.</summary>
    private static string? s_cachedTreeJson;

    /// <summary>Last write timestamp of the blueprint file used to invalidate the cached JSON.</summary>
    private static DateTime s_lastBlueprintWriteUtc = DateTime.MinValue;

    /// <summary>Last blueprint save version used to invalidate the cached JSON.</summary>
    private static long s_lastBlueprintVersion = -1;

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
        if (ValidateFilterOrBadRequest(filter, out var filterIds) is { } guard)
            return Task.FromResult(guard);
        if (!run)
            return Task.FromResult<IActionResult>(Ok(new RelayResponse<object>(Status: "skipped", Message: "Set run=true to build the VFS")));

        string normalizedFilter = string.Join(",", filterIds.Order());
        string filterKey = RelayJobBase.ComputeFilterKey(normalizedFilter);
        return ExecuteQueuedJobAsync<VfsBuildJob>(ShokoRelayConstants.TaskVfsBuild, queue, job =>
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

    /// <summary>Updates the local VFS overrides CSV file.</summary>
    /// <param name="content">Raw CSV text.</param>
    /// <returns>Success or error response.</returns>
    [HttpPost("vfs/overrides")]
    public IActionResult SaveVfsOverrides([FromBody] string content)
    {
        try
        {
            Logger.LogInformation("Shoko: Updating VFS overrides file...");
            VfsShared.WriteTextAtomic(Path.Combine(ConfigDirectory, ShokoRelayConstants.FileVfsOverrides), content ?? string.Empty);
            OverrideHelper.Reload();
            plexMetadata.ClearCache();
            return Ok(new RelayResponse<object>());
        }
        catch (Exception exception)
        {
            return BadRequest(new RelayResponse<object>(Status: "error", Message: exception.Message));
        }
    }

    /// <summary>Returns a hierarchical representation of the VFS structure grouped by import root friendly names.</summary>
    /// <param name="refresh">When <c>true</c>, re-resolves series display titles from current provider settings and updates the blueprint cache before returning.</param>
    /// <returns>A JSON object containing the folder and file hierarchy.</returns>
    [HttpGet("vfs/tree")]
    public async Task<IActionResult> GetVfsTree([FromQuery] bool refresh = false)
    {
        SetNoCacheHeaders();

        IActionResult EmptyTree() =>
            Content( /*lang=json,strict*/
                "{\"roots\":[]}",
                "application/json"
            );

        if (!IoFile.Exists(VfsShared.BlueprintFilePath))
            return EmptyTree();

        if (refresh)
        {
            await VfsShared.VfsLock.WaitAsync(HttpContext.RequestAborted).ConfigureAwait(false);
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

        var lastWrite = IoFile.GetLastWriteTimeUtc(VfsShared.BlueprintFilePath);
        var version = VfsShared.BlueprintVersion;
        lock (s_treeCacheLock)
            if (s_cachedTreeJson != null && s_lastBlueprintWriteUtc == lastWrite && s_lastBlueprintVersion == version)
                return Content(s_cachedTreeJson, "application/json");

        try
        {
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

            using var stream = new FileStream(VfsShared.BlueprintFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var data = await JsonSerializer.DeserializeAsync<Dictionary<string, Dictionary<string, VfsBlueprintSeries>>>(stream, cancellationToken: HttpContext.RequestAborted).ConfigureAwait(false);
            if (data == null)
                return EmptyTree();

            // Map blueprint entries to their friendly Shoko names and group them to prevent redundant tabs for sub-directories.
            var roots = data.Select(root =>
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
                        .SelectMany(entry => entry.Series)
                        .GroupBy(series => series.SeriesId)
                        .Select(seriesGroup =>
                        {
                            var first = seriesGroup.First();
                            if (seriesGroup.Count() == 1)
                                return first;

                            var allRootFiles = seriesGroup.SelectMany(series => series.RootFiles).DistinctBy(file => file.Name).ToList();
                            var allSeasons = seriesGroup
                                .SelectMany(series => series.Seasons)
                                .GroupBy(season => season.Name)
                                .Select(seasonGroup =>
                                {
                                    var firstSeason = seasonGroup.First();
                                    return seasonGroup.Count() == 1 ? firstSeason : (firstSeason with { Files = [.. seasonGroup.SelectMany(season => season.Files).DistinctBy(file => file.Name)] });
                                })
                                .ToList();

                            return first with
                            {
                                RootFiles = allRootFiles,
                                Seasons = allSeasons,
                            };
                        })
                        .OrderBy(series => series.Title ?? "")
                        .ToList();

                    return new { name = group.Key, series = mergedSeries };
                })
                .OrderBy(root => root.name)
                .ToList();

            var json = JsonSerializer.Serialize(new { roots });
            var currentLastWrite = IoFile.GetLastWriteTimeUtc(VfsShared.BlueprintFilePath);
            var currentVersion = VfsShared.BlueprintVersion;
            lock (s_treeCacheLock)
            {
                if (currentLastWrite == lastWrite && currentVersion == version)
                {
                    s_cachedTreeJson = json;
                    s_lastBlueprintWriteUtc = lastWrite;
                    s_lastBlueprintVersion = version;
                }
            }

            // Bypass MVC's default Newtonsoft.Json formatter and return explicit System.Text.Json to preserve attribute-based casing
            return Content(json, "application/json");
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Shoko: Failed to parse VFS blueprint cache");
            return EmptyTree();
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
    public record PurgeMissingResult(bool DryRun, bool TrashOnly, int Processed, List<string> Removed, List<string> PlexRemoved, List<string> PlexMessages, List<string>? SkippedOfflineFolders = null);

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
        return Ok(new RelayResponse<object>(Data: new { scanned, scannedCount = scanned?.Count ?? 0 }));
    }

    /// <summary>Triggers an immediate import scan and returns the current scheduled action status.</summary>
    /// <returns>Trigger result.</returns>
    [HttpGet("shoko/import/start")]
    public async Task<IActionResult> StartShokoImportNow()
    {
        var scanned = await shokoImportService.TriggerImportAsync().ConfigureAwait(false);
        var actionInfo = scheduledActionService.GetScheduledAction<ShokoImportAction>();
        return Ok(
            new RelayResponse<object>(
                Data: new
                {
                    triggered = true,
                    scheduled = actionInfo?.Triggers.Count > 0,
                    nextRun = actionInfo?.NextRunAt,
                    scanned,
                }
            )
        );
    }

    #endregion

    #region Watched Sync
    /// <summary>Synchronizes watched status between Plex and Shoko.</summary>
    /// <param name="dryRun">Whether to skip writes.</param>
    /// <param name="sinceHours">Optional lookback window in hours to limit processed items.</param>
    /// <param name="ratings">Whether to include ratings in the sync. Defaults to configuration.</param>
    /// <param name="progress">Whether to include playback progress in the sync. Defaults to configuration.</param>
    /// <param name="ignoreRewatches">Whether to ignore rewatches and resolve the earliest Plex watch date. Defaults to configuration.</param>
    /// <param name="import">Direction: <c>true</c> for Plex←Shoko (Import to Plex), <c>false</c> for Plex→Shoko (Sync to Shoko). Ignored when <paramref name="bidirectional"/> is <c>true</c>.</param>
    /// <param name="bidirectional">When <c>true</c>, synchronizes in both directions sequentially (Plex→Shoko followed by Plex←Shoko).</param>
    /// <param name="users">Optional override for the sync users configuration (0: All, 1: Admin, 2: Extra, 3: Advanced, 4: None). Defaults to configuration.</param>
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

    /// <summary>Triggers an immediate watched-state sync and returns the current scheduled action status.</summary>
    /// <returns>Trigger result.</returns>
    [HttpGet("sync-watched/start")]
    public async Task<IActionResult> StartWatchedSyncNow()
    {
        if (!PlexClient.IsEnabled)
            return BadRequest(new RelayResponse<object>(Status: "error", Message: "Plex configuration missing."));
        if (!await SyncHelper.SyncLock.WaitAsync(0).ConfigureAwait(false))
            return Conflict(new RelayResponse<object>(Status: "busy", Message: "A conflicting operation is already in progress. Please wait for item to complete."));

        bool startedTask = TaskHelper.StartTask(ShokoRelayConstants.TaskShokoSyncWatched);
        try
        {
            var settings = ConfigProvider.GetSettings();
            int freqHours = settings.Automation.ShokoSyncWatchedFrequencyHours;
            int lookback = freqHours > 0 ? freqHours + 1 : 25;
            var result = await watchedSyncService.SyncWatchedAsync(false, lookback, cancellationToken: CancellationToken.None).ConfigureAwait(false);

            string reportFile = $"{ShokoRelayConstants.TaskShokoSyncWatched}.report";
            ReportHelper.WriteReport(
                reportFile,
                result,
                (builder, report) =>
                    ReportHelper.BuildSyncWatchedReport(
                        builder,
                        report,
                        report.Direction,
                        report.DryRun,
                        settings.Automation.ShokoSyncWatchedIncludeRatings,
                        settings.Automation.ShokoSyncWatchedIgnoreRewatches,
                        settings.Automation.ShokoSyncWatchedIncludeProgress
                    ),
                Logger
            );

            var actionInfo = scheduledActionService.GetScheduledAction<PlexWatchedSyncAction>();
            return Ok(
                new RelayResponse<object>(
                    Data: new
                    {
                        triggered = true,
                        scheduled = actionInfo?.Triggers.Count > 0,
                        nextRun = actionInfo?.NextRunAt,
                        result,
                    },
                    ReportUrl: $"{ApiBase}/reports/{reportFile}"
                )
            );
        }
        catch (Exception exception)
        {
            return StatusCode(500, new RelayResponse<object>(Status: "error", Message: exception.Message));
        }
        finally
        {
            if (startedTask)
                TaskHelper.FinishTask(ShokoRelayConstants.TaskShokoSyncWatched);
            SyncHelper.SyncLock.Release();
        }
    }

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
