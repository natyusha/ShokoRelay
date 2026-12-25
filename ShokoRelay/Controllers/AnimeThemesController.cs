using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Shoko.Abstractions.Video.Services;
using ShokoRelay.AnimeThemes;
using ShokoRelay.Jobs;

namespace ShokoRelay.Controllers;

/// <summary>Provides operations for building AnimeThemes VFS mappings, generating MP3 series themes, and handling the standalone video player endpoints.</summary>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="plexClient">Plex client.</param>
/// <param name="animeThemesMp3Generator">AnimeThemes MP3 generator.</param>
/// <param name="animeThemesMapping">AnimeThemes mapping service.</param>
/// <param name="videoService">Shoko video service.</param>
/// <param name="fileSystem">Shoko file system service.</param>
/// <param name="logger">Logger instance.</param>
[ApiController]
[RelayAdminAuthorize]
[Route(ShokoRelayConstants.BasePath)]
[ApiVersion(ShokoRelayConstants.ApiVersion)]
public class AnimeThemesController(
    ConfigProvider configProvider,
    IMetadataService metadataService,
    PlexClient plexClient,
    AnimeThemesMp3Generator animeThemesMp3Generator,
    AnimeThemesMapping animeThemesMapping,
    IVideoService videoService,
    IFileSystem fileSystem,
    ILogger<AnimeThemesController> logger
) : ShokoRelayBaseController(configProvider, metadataService, plexClient, logger)
{
    #region Setup

    /// <summary>The raw URL to the curated AnimeThemes mapping CSV on GitHub.</summary>
    private const string AtRawMapUrl = "https://raw.githubusercontent.com/natyusha/ShokoRelay/master/Data/anidb_animethemes_xrefs.csv";

    #endregion

    #region VFS Mapping & Build

    /// <summary>Applies the anime‑themes mapping file to the directory structure.</summary>
    /// <param name="filter">Optional comma-separated list of Shoko or AniDB series IDs to filter the operation.</param>
    /// <param name="queue">When <c>true</c>, enqueues the job in Shoko's queue and returns immediately.</param>
    /// <returns>A task representing the result of the build outcome.</returns>
    [HttpGet("animethemes/vfs/build")]
    public Task<IActionResult> AnimeThemesVfsBuild([FromQuery] string? filter = null, [FromQuery] bool queue = false)
    {
        return ValidateFilterOrBadRequest(filter, out var filterIds) is { } guard
            ? Task.FromResult(guard)
            : ExecuteFilteredJobAsync<AtVfsBuildJob>(ShokoRelayConstants.TaskAtVfsBuild, queue, filterIds, static (job, normalizedFilter, filterKey) =>
            {
                job.Filter = normalizedFilter;
                job.FilterKey = filterKey;
            });
    }

    /// <summary>Generates the anime‑themes mapping CSV, tests a single filename mapping, or updates/saves a mapping.</summary>
    /// <param name="path">Optional webm filename or relative path to test or update mapping against.</param>
    /// <param name="save">Whether to save or update the mapping in the CSV file.</param>
    /// <param name="anidbId">Optional manual AniDB ID override.</param>
    /// <param name="queue">When <c>true</c>, enqueues the mapping build job in Shoko's queue and returns immediately.</param>
    /// <returns>A task representing the result of the mapping, test, or update.</returns>
    [HttpGet("animethemes/vfs/map")]
    public async Task<IActionResult> AnimeThemesVfsMap([FromQuery] string? path = null, [FromQuery] bool save = false, [FromQuery] int? anidbId = null, [FromQuery] bool queue = false)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            var (entry, error, generatedFilename, wasSaved, changedFields) = await animeThemesMapping.ProcessSingleMappingAsync(path, save, anidbId, HttpContext.RequestAborted).ConfigureAwait(false);
            return error != null
                ? Ok(new RelayResponse<object>(Status: "error", Message: error, Data: new { path }))
                : Ok(
                    new RelayResponse<object>(
                        Data: new
                        {
                            path,
                            saved = wasSaved,
                            generatedFilename,
                            changedFields,
                            csvLine = entry != null ? AnimeThemesHelper.SerializeEntry(entry) : null,
                            entry,
                        }
                    )
                );
        }

        return await ExecuteQueuedJobAsync<AtMapBuildJob>(ShokoRelayConstants.TaskAtMapBuild, queue).ConfigureAwait(false);
    }

    /// <summary>Downloads and imports the curated mapping CSV from GitHub.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of entries imported.</returns>
    [HttpPost("animethemes/vfs/import")]
    public async Task<IActionResult> ImportAnimeThemesMapping(CancellationToken cancellationToken = default)
    {
        Logger.LogInformation("AnimeThemes Map: Fetching curated mapping file from GitHub...");
        int count = await animeThemesMapping.ImportMappingFromUrlAsync(AtRawMapUrl, cancellationToken).ConfigureAwait(false);
        Logger.LogInformation("AnimeThemes Map: Import successful. {Count} entries updated.", count);
        return Ok(new RelayResponse<object>(Data: new { count }, Summary: $"imported: {count}"));
    }

    #endregion

    #region MP3 Generation

    /// <summary>Generates Theme.mp3 files for anime series (empty <c>path</c> with <c>batch=true</c> runs across all qualifying VFS-enabled roots).</summary>
    /// <param name="query">Parameters for the MP3 generation request.</param>
    /// <param name="queue">When <c>true</c>, enqueues generation in Shoko's queue and returns immediately.</param>
    /// <param name="seriesId">Optional Shoko Series ID to update in the VFS blueprint after queued single-series generation.</param>
    /// <returns>A task representing the result of the generation.</returns>
    [HttpGet("animethemes/mp3")]
    public async Task<IActionResult> AnimeThemesMp3([FromQuery] AnimeThemesMp3Query query, [FromQuery] bool queue = false, [FromQuery] int? seriesId = null)
    {
        string? fullFolderPath = null;
        if (string.IsNullOrWhiteSpace(query.Path))
        {
            if (!query.Batch)
                return BadRequest(new RelayResponse<object>(Status: "error", Message: "path is required when batch is false"));
        }
        else
        {
            string mappedPath = PlexClient.MapPlexPathToShokoPath(query.Path);
            try
            {
                if (Path.IsPathRooted(mappedPath))
                    fullFolderPath = VfsShared.TrimRoot(mappedPath, fullPath: true);
                else
                {
                    string relativeCandidate = VfsShared.NormalizeSeparators(mappedPath).TrimLeadingSlashes();
                    foreach (var folderPath in VfsShared.GetManagedFolderPaths(videoService))
                    {
                        string candidate = Path.GetFullPath(Path.Combine(folderPath, relativeCandidate));
                        if (VfsShared.IsPathUnderDirectory(candidate, folderPath) && fileSystem.DirectoryExists(candidate))
                        {
                            fullFolderPath = VfsShared.TrimRoot(candidate);
                            break;
                        }
                    }
                }
            }
            catch (ArgumentException)
            {
                return BadRequest(new RelayResponse<object>(Status: "error", Message: "Invalid path."));
            }

            if (string.IsNullOrEmpty(fullFolderPath) || !IsInsideManagedFolders(fullFolderPath, allowRoot: true))
                return BadRequest(new RelayResponse<object>(Status: "error", Message: "Path must be inside a configured Shoko managed folder."));
        }

        query = query with { Path = fullFolderPath };

        if (query.Batch)
            return await ExecuteQueuedJobAsync<AtMp3BatchJob>(ShokoRelayConstants.TaskAtMp3Build, queue, job =>
                {
                    job.FolderPath = fullFolderPath ?? string.Empty;
                    job.Slug = query.Slug;
                    job.Offset = query.Offset;
                    job.Force = query.Force;
                    job.Seasonal = query.Seasonal;
                    job.Recent = query.Recent;
                })
                .ConfigureAwait(false);

        if (queue)
            return await ExecuteQueuedJobAsync<AtMp3SingleJob>(
                    ShokoRelayConstants.TaskAtMp3Build,
                    queue: true,
                    job =>
                    {
                        job.FolderPath = fullFolderPath!;
                        job.SeriesId = seriesId;
                        job.Slug = query.Slug;
                        job.Offset = query.Offset;
                        job.Force = query.Force;
                    },
                    storeForDashboard: false
                )
                .ConfigureAwait(false);

        // Single generation does not require a persistent log file, but still uses the VfsLock for safety.
        if (!await VfsShared.VfsLock.WaitAsync(0).ConfigureAwait(false))
            return Conflict(new RelayResponse<object>(Status: "busy", Message: "A conflicting operation is already in progress. Please wait for item to complete."));

        try
        {
            var result = await animeThemesMp3Generator.ProcessSingleAsync(query, null, CancellationToken.None).ConfigureAwait(false);
            return result.Status == "error" ? BadRequest(new RelayResponse<object>(Status: "error", Message: result.Message, Data: result)) : Ok(new RelayResponse<ThemeMp3OperationResult>(Data: result));
        }
        finally
        {
            VfsShared.VfsLock.Release();
        }
    }

    /// <summary>Returns a random Theme.mp3 path from the current cache.</summary>
    /// <param name="refresh">If true, forces a cache refresh before selecting.</param>
    /// <returns>A JSON object containing the random path.</returns>
    [HttpGet("animethemes/mp3/random")]
    public async Task<IActionResult> AnimeThemesMp3Random([FromQuery] bool refresh = false)
    {
        if (refresh)
        {
            await VfsShared.VfsLock.WaitAsync(HttpContext.RequestAborted).ConfigureAwait(false);
            try
            {
                animeThemesMp3Generator.RefreshThemeMp3Cache();
            }
            finally
            {
                VfsShared.VfsLock.Release();
            }
        }
        var folders = animeThemesMp3Generator.GetCachedThemeMp3s().Keys.ToList();
        return folders.Count == 0
            ? NotFound(new RelayResponse<object>(Status: "error", Message: "No themes found"))
            : Ok(new RelayResponse<object>(Data: new { path = folders[Random.Shared.Next(folders.Count)] }));
    }

    /// <summary>Returns the dictionary of cached Theme.mp3 folder paths mapped to their respective theme slugs.</summary>
    /// <returns>A dictionary of paths and slugs.</returns>
    [HttpGet("animethemes/mp3/cache")]
    public IActionResult GetAnimeThemesMp3Cache() => Ok(new RelayResponse<IReadOnlyDictionary<string, string>>(Data: animeThemesMp3Generator.GetCachedThemeMp3s()));

    /// <summary>Audits existing non-OP Theme.mp3 files to check if an OP upgrade is now available on AnimeThemes.</summary>
    /// <param name="queue">When <c>true</c>, enqueues the job in Shoko's queue and returns immediately.</param>
    /// <returns>A task representing the result of the audit.</returns>
    [HttpGet("animethemes/mp3/audit")]
    public Task<IActionResult> AuditAnimeThemesMp3([FromQuery] bool queue = false) => ExecuteQueuedJobAsync<AtMp3AuditJob>(ShokoRelayConstants.TaskAtMp3Audit, queue);

    /// <summary>Streams an existing Theme.mp3 with ID3 tags embedded in response headers.</summary>
    /// <param name="path">The folder path containing the Theme.mp3.</param>
    /// <returns>A file stream result.</returns>
    [HttpGet]
    [HttpHead]
    [Route("animethemes/mp3/stream")]
    public IActionResult AnimeThemesMp3Stream([FromQuery] string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest();

        string themePath;
        try
        {
            themePath = Path.Combine(Path.GetFullPath(PlexClient.MapPlexPathToShokoPath(path)), "Theme.mp3");
        }
        catch (ArgumentException)
        {
            return BadRequest();
        }

        if (!IsInsideManagedFolders(themePath) || !fileSystem.FileExists(themePath))
            return NotFound();

        try
        {
            var tags = AnimeThemesHelper.ReadId3v2Tags(themePath, fileSystem);
            foreach (var tag in tags)
            {
                string headerValue = tag.Key.Equals("Slug", StringComparison.OrdinalIgnoreCase) ? AnimeThemesHelper.FormatDisplaySlug(tag.Value) : tag.Value;
                Response.Headers[$"X-Theme-{tag.Key}"] = Uri.EscapeDataString(headerValue);
            }
            Response.Headers["Access-Control-Expose-Headers"] = "X-Theme-Title, X-Theme-Slug, X-Theme-Artist, X-Theme-Album";
        }
        catch { }

        // Stream via FileStream rather than PhysicalFile to prevent browsers from receiving physical file paths or triggering security errors
        return File(VfsShared.OpenReadShared(themePath, fileSystem), "audio/mpeg", enableRangeProcessing: true);
    }

    #endregion

    #region WebM & Player

    /// <summary>Returns the pre-sorted, pre-indexed tree of WebM files and favourites for the standalone player.</summary>
    /// <remarks>Restricted-tag visibility (<c>IUser.IsAllowedToSee</c>) is intentionally not enforced here so <see cref="AllowPlayerAccessAttribute"/> remains usable without a user session.</remarks>
    /// <param name="refresh">When <c>true</c>, forces an immediate rescan of cached items and local unmapped WebM files.</param>
    /// <param name="summary">When <c>true</c>, returns only top-level group/series and source-folder headers for instant initial Player paint.</param>
    /// <returns>A JSON object containing the sorted theme list (or summary headers), favourites, and configured playback mode.</returns>
    [AllowPlayerAccess]
    [HttpGet("animethemes/webm/tree")]
    public IActionResult AnimeThemesWebmTree([FromQuery] bool refresh = false, [FromQuery] bool summary = false)
    {
        var (_, etag, jsonPayload) = animeThemesMapping.GetWebmTreeResponse(refresh, summary, MatchesIfNoneMatch);
        return OkConditionalJson(etag, jsonPayload, refresh);
    }

    /// <summary>Streams a WebM theme file from the VFS.</summary>
    /// <remarks>Restricted-tag visibility (<c>IUser.IsAllowedToSee</c>) is intentionally not enforced here so <see cref="AllowPlayerAccessAttribute"/> remains usable without a user session.</remarks>
    /// <param name="path">The relative VFS path to the WebM file.</param>
    /// <returns>A file stream result.</returns>
    [HttpGet]
    [HttpHead]
    [AllowPlayerAccess]
    [Route("animethemes/webm/stream")]
    public IActionResult AnimeThemesWebmStream([FromQuery] string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest();

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(PlexClient.MapPlexPathToShokoPath(path));
        }
        catch (ArgumentException)
        {
            return BadRequest();
        }

        // Stream via FileStream rather than PhysicalFile to prevent browsers from receiving physical file paths or triggering security errors
        return !IsInsideManagedOrVfsFolders(fullPath) || !string.Equals(Path.GetExtension(fullPath), ".webm", StringComparison.OrdinalIgnoreCase) || !fileSystem.FileExists(fullPath)
            ? NotFound()
            : File(VfsShared.OpenReadShared(fullPath, fileSystem), "video/webm", enableRangeProcessing: true);
    }

    /// <summary>Returns the list of videoIds marked as favourites.</summary>
    /// <returns>An array of video IDs.</returns>
    [AllowPlayerAccess]
    [HttpGet("animethemes/webm/favourites")]
    public IActionResult GetAnimeThemesFavourites() => Ok(new RelayResponse<List<int>>(Data: animeThemesMapping.GetFavouriteIds()));

    /// <summary>Toggles a VideoId in the favourites list.</summary>
    /// <param name="videoId">The AnimeThemes video ID to toggle.</param>
    /// <returns>A JSON object with the new favourite status.</returns>
    [HttpPost("animethemes/webm/favourites")]
    public IActionResult UpdateAnimeThemesFavourite([FromBody] int videoId)
    {
        if (videoId <= 0)
            return BadRequest(new RelayResponse<object>(Status: "error", Message: "Invalid videoId"));

        try
        {
            return Ok(new RelayResponse<object>(Data: new { videoId, isFavourite = animeThemesMapping.ToggleFavourite(videoId) }));
        }
        catch (Exception exception)
        {
            return StatusCode(500, new RelayResponse<object>(Status: "error", Message: exception.Message));
        }
    }

    /// <summary>Downloads AnimeThemes WebM files directly based on filters or recent additions.</summary>
    /// <param name="query">Filter parameters for downloading.</param>
    /// <param name="queue">When <c>true</c>, enqueues the job in Shoko's queue and returns immediately.</param>
    /// <returns>A task representing the result of the download operation.</returns>
    [HttpPost("animethemes/webm/download")]
    public Task<IActionResult> DownloadAnimeThemesWebm([FromQuery] AnimeThemesWebmQuery query, [FromQuery] bool queue = false)
    {
        if (query.Recent.HasValue)
        {
            if (query.Recent.Value is < 1 or > 100)
                return Task.FromResult<IActionResult>(BadRequest(new RelayResponse<object>(Status: "error", Message: "Recent count must be between 1 and 100.")));
            if (!string.IsNullOrWhiteSpace(query.Name) || query.Year.HasValue || !string.IsNullOrWhiteSpace(query.Season))
                return Task.FromResult<IActionResult>(BadRequest(new RelayResponse<object>(Status: "error", Message: "Cannot combine 'recent' with Name, Year, or Season filters.")));
        }
        else
        {
            if (string.Equals(query.Season?.Trim(), "current", StringComparison.OrdinalIgnoreCase))
            {
                var now = DateTime.Now;
                string currentSeason = now.Month switch
                {
                    <= 3 => "Winter",
                    <= 6 => "Spring",
                    <= 9 => "Summer",
                    _ => "Fall",
                };
                query = query with { Year = query.Year ?? now.Year, Season = currentSeason };
            }
            else if (!string.IsNullOrWhiteSpace(query.Season) && !query.Year.HasValue)
                query = query with { Year = DateTime.Now.Year };

            if (string.IsNullOrWhiteSpace(query.Name) && !query.Year.HasValue && string.IsNullOrWhiteSpace(query.Season))
                return Task.FromResult<IActionResult>(BadRequest(new RelayResponse<object>(Status: "error", Message: "At least one filter (Name, Year, Season, or Recent) is required.")));
        }

        return ExecuteQueuedJobAsync<AtWebmDownloadJob>(ShokoRelayConstants.TaskAtWebmDownload, queue, job =>
        {
            job.Name = query.Name;
            job.Year = query.Year;
            job.Season = query.Season;
            job.Recent = query.Recent;
            job.Force = query.Force;
            job.Destination = query.Destination;
        });
    }

    #endregion

    #region Internal Helpers

    /// <summary>Checks whether a normalized full path resides within any configured Shoko managed folder.</summary>
    /// <param name="fullPath">The full filesystem path to validate.</param>
    /// <param name="allowRoot">When <c>true</c>, also permits the managed folder root directory itself.</param>
    /// <returns><c>true</c> if the path is inside a managed folder; otherwise, <c>false</c>.</returns>
    private bool IsInsideManagedFolders(string fullPath, bool allowRoot = false) => VfsShared.GetManagedFolderPaths(videoService).Any(root => VfsShared.IsPathUnderDirectory(fullPath, root, allowRoot));

    /// <summary>Checks whether a normalized full path resides within any configured Shoko managed folder, active VFS base path, or absolute AnimeThemes root.</summary>
    /// <param name="fullPath">The full filesystem path to validate.</param>
    /// <returns><c>true</c> if the path is inside an allowed directory; otherwise, <c>false</c>.</returns>
    private bool IsInsideManagedOrVfsFolders(string fullPath) =>
        IsInsideManagedFolders(fullPath)
        || VfsShared.GetVfsBasePaths(videoService, onlyVfsEnabled: true).Any(vfsBase => VfsShared.IsPathUnderDirectory(fullPath, vfsBase))
        || (VfsShared.ResolveAnimeThemesAbsolutePath() is { } themeRoot && VfsShared.IsPathUnderDirectory(fullPath, themeRoot));

    #endregion
}
