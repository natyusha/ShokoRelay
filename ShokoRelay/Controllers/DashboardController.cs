using System.Collections.Frozen;
using System.Net;
using System.Reflection;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.ScheduledActions.Services;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.Video.Services;
using Shoko.Abstractions.Web.Services;
using Shoko.QueueProcessor.Abstractions;
using ShokoRelay.Actions;
using IoFile = System.IO.File;

namespace ShokoRelay.Controllers;

/// <summary>Provides operations for serving the dashboard pages, static assets, and dynamic theme stylesheets.</summary>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="plexClient">Plex client.</param>
/// <param name="webThemeService">Shoko web theme service.</param>
/// <param name="scheduledActionService">Shoko scheduled action service.</param>
/// <param name="userService">Shoko user service.</param>
/// <param name="throttleService">Shoko throttle service.</param>
/// <param name="queueScheduler">Shoko queue scheduler.</param>
/// <param name="vfsWatcher">VFS filesystem and sidecar watcher.</param>
/// <param name="videoService">Shoko video service.</param>
/// <param name="fileSystem">Shoko file system service.</param>
/// <param name="ffmpegService">FFmpeg binary service.</param>
/// <param name="pluginManager">Shoko plugin manager.</param>
/// <param name="systemService">Shoko system lifecycle service.</param>
/// <param name="logger">Logger instance.</param>
[ApiController]
[RelayAdminAuthorize]
[Route(ShokoRelayConstants.BasePath)]
[ApiVersion(ShokoRelayConstants.ApiVersion)]
public class DashboardController(
    ConfigProvider configProvider,
    IMetadataService metadataService,
    PlexClient plexClient,
    IWebThemeService webThemeService,
    IScheduledActionService scheduledActionService,
    IUserService userService,
    IAuthenticationThrottleService throttleService,
    IQueueScheduler queueScheduler,
    VfsWatcher vfsWatcher,
    IVideoService videoService,
    IFileSystem fileSystem,
    FfmpegService ffmpegService,
    IPluginManager pluginManager,
    ISystemService systemService,
    ILogger<DashboardController> logger
) : ShokoRelayBaseController(configProvider, metadataService, plexClient, logger)
{
    #region Setup

    private static readonly FileExtensionContentTypeProvider s_contentTypeProvider = new();

    private const string OverridesPlaceholder =
        "This allows shows which are separated on AniDB but part of the same TMDB listing to be combined into a single entry in Plex.\n"
        + "Each line should contain a comma separated list of AniDB IDs you wish to merge.\n"
        + "The first ID is the primary series and the others will be merged into it (for both VFS builds and metadata lookups).\n"
        + "If the series do not share a TMDB link, you must append a specific season and optional episode starting number: ';S##(E##)' (defaults to E1).\n"
        + "You can also map specific episodes, types, and ranges (including open-ended '*' wildcards) using '|' as a separator: ';1-10s1|11-*s2|s1s0e101|o1s0e102'.\n"
        + "Lines that are blank or start with a '#' are ignored. An example is shown below:\n\n"
        + "## Shoko Relay VFS Overrides\n\n# Fairy Tail (Shared TMDB Link)\n6662,8132,9980,13295\n\n"
        + "# Bleach (Movies as Specials)\n2369,4515;s0e101,5352;s0e102,6041;s0e103,7666;s0e104\n\n"
        + "# Fairy Tail (Manual Assignment)\n6662;1-48s1|49-96s2|97-150s3|151-175s4,8132;s0,9980;1-51s5|52-90s6|91-102s7,13295;s8";

    private static readonly string s_encodedOverridesPlaceholder = WebUtility.HtmlEncode(OverridesPlaceholder).Replace("\n", "&#10;", StringComparison.Ordinal);

    private static readonly string s_assetVersion = ResolveAssetVersion();

    private static readonly FrozenDictionary<string, string> s_templateConstants = typeof(ShokoRelayConstants)
        .GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
        .Where(static field => field.IsLiteral && !field.IsInitOnly)
        .ToFrozenDictionary(static field => field.Name, static field => field.GetValue(null)?.ToString() ?? string.Empty, StringComparer.Ordinal);

    /// <summary>Resolves a build-specific asset cache-busting token from the plugin version and embedded source revision.</summary>
    /// <returns>The version string used in static asset query parameters.</returns>
    private static string ResolveAssetVersion()
    {
        var metadata = typeof(DashboardController).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToList();
        string? releaseTag = metadata.FirstOrDefault(static attribute => attribute.Key == "ReleaseTag")?.Value;
        if (!string.IsNullOrWhiteSpace(releaseTag))
            return ShokoRelayConstants.Version;

        string? sourceRevision = metadata.FirstOrDefault(static attribute => attribute.Key == "SourceRevision")?.Value;
        return sourceRevision is { Length: >= 7 } ? $"{ShokoRelayConstants.Version}-{sourceRevision[..7]}" : ShokoRelayConstants.Version;
    }

    #endregion

    #region Auth & Pages

    /// <summary>Payload containing Shoko user credentials for dashboard authentication.</summary>
    /// <param name="Username">The Shoko username.</param>
    /// <param name="Password">The Shoko password.</param>
    /// <param name="RememberMe">When <c>true</c>, persists the session cookie across browser restarts.</param>
    public sealed record LoginRequest(string Username, string? Password, bool RememberMe = false);

    /// <summary>Authenticates a Shoko administrator by username and password and issues an HttpOnly session cookie.</summary>
    /// <param name="body">The login credentials payload.</param>
    /// <returns>An authenticated confirmation payload, or 401/403 if credentials are invalid or the user is not an administrator.</returns>
    [AllowAnonymous]
    [HttpPost("auth/login")]
    public IActionResult Login([FromBody] LoginRequest? body)
    {
        if (string.IsNullOrWhiteSpace(body?.Username))
            return BadRequest(new { status = "error", message = "Username is required." });

        string username = body.Username.Trim();
        if (throttleService.ThrottleAuthentication(HttpContext, username) is { } blocked)
            return blocked;

        var user = userService.AuthenticateUser(username, body.Password ?? string.Empty);
        if (user == null)
        {
            throttleService.RegisterFailure(HttpContext);
            return Unauthorized(new { status = "error", message = "Invalid username or password." });
        }

        throttleService.Reset(HttpContext);
        if (!user.IsAdmin)
            return StatusCode(StatusCodes.Status403Forbidden, new { status = "error", message = "Administrator privileges required." });

        RelayAuthSession.SignIn(HttpContext, user, body.RememberMe);
        return Ok(new { authenticated = true, username = user.Username });
    }

    /// <summary>Signs out the current administrator session by clearing the authentication cookie.</summary>
    /// <returns>A confirmation payload indicating the session is no longer authenticated.</returns>
    [AllowAnonymous]
    [HttpPost("auth/logout")]
    public IActionResult Logout()
    {
        RelayAuthSession.SignOut(HttpContext);
        return Ok(new { authenticated = false });
    }

    /// <summary>Verifies whether the caller is authorized, optionally enforcing an administrator session even before <c>Advanced.RequireAuth</c> is enabled.</summary>
    /// <param name="force">When <c>true</c>, validates an authenticated administrator session regardless of <c>Advanced.RequireAuth</c>.</param>
    /// <param name="player">When <c>true</c>, allows an unauthenticated status response if <c>Advanced.RequireAuth</c> is set to <see cref="RequireAuthMode.AllowPlayerAccess"/>.</param>
    /// <returns>An authenticated confirmation payload, or 401/403 if the caller is unauthenticated or not an administrator.</returns>
    [AllowAnonymous]
    [HttpGet("auth/verify")]
    public IActionResult VerifyAuth([FromQuery] bool force = false, [FromQuery] bool player = false)
    {
        var mode = Settings.Advanced.RequireAuth;
        if (!force && mode == RequireAuthMode.Disabled)
            return Ok(
                new
                {
                    authenticated = true,
                    required = false,
                    allowPlayerAccess = true,
                    mode,
                }
            );

        var user = userService.GetUserFromHttpContext(HttpContext) ?? RelayAuthSession.GetUser(HttpContext, userService);
        bool isAdmin = user?.IsAdmin == true;

        return !force && player && mode == RequireAuthMode.AllowPlayerAccess
                ? Ok(
                    new
                    {
                        authenticated = isAdmin,
                        required = true,
                        allowPlayerAccess = true,
                        mode,
                    }
                )
            : user == null ? Unauthorized(new { status = "error", message = "Authentication required." })
            : !isAdmin ? StatusCode(StatusCodes.Status403Forbidden, new { status = "error", message = "Administrator privileges required." })
            : Ok(
                new
                {
                    authenticated = true,
                    required = true,
                    allowPlayerAccess = mode == RequireAuthMode.AllowPlayerAccess,
                    mode,
                }
            );
    }

    /// <summary>Serves the main settings dashboard page.</summary>
    /// <returns>The settings dashboard HTML content.</returns>
    [AllowAnonymous]
    [HttpGet("dashboard")]
    public IActionResult GetDashboardPage() => ServePage("dashboard.cshtml");

    /// <summary>Serves the standalone VFS browser page.</summary>
    /// <returns>The VFS browser HTML content.</returns>
    [AllowAnonymous]
    [HttpGet("browser")]
    public IActionResult GetBrowserPage() => ServePage("browser.cshtml");

    /// <summary>Serves the standalone AnimeThemes video player page.</summary>
    /// <returns>The video player HTML content.</returns>
    [AllowAnonymous]
    [HttpGet("player")]
    public IActionResult GetPlayerPage() => ServePage("player.cshtml");

    /// <summary>Serves the static assets (JS, CSS, fonts, images) from the dashboard folder.</summary>
    /// <param name="path">The relative asset path.</param>
    /// <returns>The physical asset file.</returns>
    [AllowAnonymous]
    [HttpGet("dashboard/{*path}")]
    public IActionResult GetAssetFile([FromRoute] string? path = null)
    {
        if (string.IsNullOrWhiteSpace(path) || "player".Equals(path, StringComparison.OrdinalIgnoreCase) || "browser".Equals(path, StringComparison.OrdinalIgnoreCase))
            return NotFound();

        string dashboardDir = Path.GetFullPath(Path.Combine(ConfigProvider.PluginDirectory, "dashboard"));
        string requested = Path.GetFullPath(Path.Combine(dashboardDir, VfsShared.NormalizeSeparators(path)));

        return !VfsShared.IsPathUnderDirectory(requested, dashboardDir) || !IoFile.Exists(requested) || requested.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase)
            ? NotFound()
            : PhysicalFile(requested, s_contentTypeProvider.TryGetContentType(requested, out var contentType) ? contentType : "application/octet-stream");
    }

    #endregion

    #region Config Management

    /// <summary>Request payload containing a pasted <c>/options/</c> provider link to import.</summary>
    /// <param name="Link">The pasted provider URL.</param>
    public sealed record ImportLinkRequest(string? Link);

    /// <summary>Represents a single Shoko-to-Plex mapping row submitted by the Watch Sync modal.</summary>
    /// <param name="ShokoUser">The target Shoko username.</param>
    /// <param name="PlexUsers">Comma-separated Plex usernames and optional PINs.</param>
    public sealed record UserMappingRowRequest(string ShokoUser, string? PlexUsers);

    /// <summary>Request payload updating watch-sync user mappings via visual rows or raw string input.</summary>
    /// <param name="Raw">Optional raw pipe-delimited mapping string.</param>
    /// <param name="Rows">Optional structured per-Shoko-user mapping rows.</param>
    public sealed record SaveUserMappingsRequest(string? Raw = null, List<UserMappingRowRequest>? Rows = null);

    /// <summary>Returns the current configuration payload used by the dashboard UI.</summary>
    /// <returns>A JSON payload containing settings, VFS overrides, available WebUI themes, user mappings, provider links, and schedule status.</returns>
    [HttpGet("config")]
    public IActionResult GetConfig()
    {
        var currentSettings = ConfigProvider.GetSettings();
        var (links, userMappings, scheduleStatus, ffmpeg, vfsInitialized) = BuildConfigSyncPayload(currentSettings, forceFfmpegRefresh: false);
        var path = Path.Combine(ConfigProvider.ConfigDirectory, ShokoRelayConstants.FileVfsOverrides);
        return Ok(
            new
            {
                payload = ConfigProvider.GetDashboardConfig(),
                overrides = IoFile.Exists(path) ? VfsShared.ReadAllTextShared(path) : string.Empty,
                themes = ConfigProvider.GetDashboardThemes(webThemeService),
                userMappings,
                links,
                scheduleStatus,
                ffmpeg,
                vfsInitialized,
            }
        );
    }

    /// <summary>Accepts a new configuration object and persists it to disk.</summary>
    /// <param name="config">The configuration payload.</param>
    /// <returns>Success or error status alongside refreshed links, user mappings, normalized fields, and schedule status.</returns>
    [HttpPost("config")]
    public IActionResult SaveConfig([FromBody] RelayConfig config)
    {
        if (config == null)
            return BadRequest(new { status = "error", message = "Config payload is required." });

        try
        {
            Logger.LogInformation("Dashboard: Saving updated provider settings...");
            var previousSettings = ConfigProvider.GetSettings();
            ConfigProvider.SaveSettings(config);
            if (ConfigProvider.HasScheduleSettingsChanged(previousSettings, config))
                ActionScheduleHelper.SyncTriggers(config, scheduledActionService, previousSettings);
            if (ConfigProvider.HasSidecarSettingsChanged(previousSettings, config))
                VfsShared.RunDetached(() =>
                {
                    vfsWatcher.ReconfigureSidecars();
                    return Task.CompletedTask;
                });
            if (config.Advanced.RequireAuth == RequireAuthMode.Disabled)
                RelayAuthSession.SignOut(HttpContext);

            bool ffmpegChanged = !string.Equals(previousSettings.Advanced.FFmpegPath, config.Advanced.FFmpegPath, StringComparison.Ordinal);
            var (links, userMappings, scheduleStatus, ffmpeg, vfsInitialized) = BuildConfigSyncPayload(config, forceFfmpegRefresh: ffmpegChanged);
            return Ok(
                new
                {
                    status = "ok",
                    scheduleStatus,
                    links,
                    userMappings,
                    ffmpeg,
                    vfsInitialized,
                    normalized = new
                    {
                        folderExclusions = config.Advanced.FolderExclusions,
                        managedFolderExclusions = config.Advanced.ManagedFolderExclusions,
                        collectionExclusions = config.Advanced.CollectionExclusions,
                        tagOverrides = config.TagOverrides,
                    },
                }
            );
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { status = "error", message = exception.Message });
        }
    }

    /// <summary>Re-scans configured and system paths to verify whether FFmpeg and FFprobe binaries are available.</summary>
    /// <returns>The current FFmpeg availability status.</returns>
    [HttpGet("config/ffmpeg-check")]
    public IActionResult CheckFfmpeg()
    {
        var status = ffmpegService.GetAvailabilityStatus(forceRefresh: true);
        return Ok(new { available = status.Available, directory = status.Directory });
    }

    /// <summary>Parses a pasted <c>/options/</c> provider link and applies matching provider settings to global configuration.</summary>
    /// <param name="body">Request payload containing the pasted provider link.</param>
    /// <returns>The count of imported settings, or 400 if invalid.</returns>
    [HttpPost("config/import-link")]
    public IActionResult ImportProviderLink([FromBody] ImportLinkRequest? body)
    {
        if (string.IsNullOrWhiteSpace(body?.Link))
            return BadRequest(new { status = "error", message = "Invalid /options/ provider link." });

        try
        {
            int importedCount = ConfigProvider.ImportProviderLink(body.Link);
            if (importedCount <= 0)
                return BadRequest(new { status = "error", message = "Invalid /options/ provider link." });

            var (links, userMappings, scheduleStatus, ffmpeg, vfsInitialized) = BuildConfigSyncPayload(ConfigProvider.GetSettings(), forceFfmpegRefresh: false);
            return Ok(
                new
                {
                    status = "ok",
                    importedCount,
                    links,
                    scheduleStatus,
                    userMappings,
                    ffmpeg,
                    vfsInitialized,
                }
            );
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { status = "error", message = exception.Message });
        }
    }

    /// <summary>Normalizes and persists watch-sync user mappings from structured visual rows or a raw pipe-delimited string.</summary>
    /// <param name="body">Request payload containing structured rows or raw string input.</param>
    /// <returns>The normalized user-mapping view model and schedule status.</returns>
    [HttpPost("config/user-mappings")]
    public IActionResult SaveUserMappings([FromBody] SaveUserMappingsRequest? body)
    {
        if (body == null)
            return BadRequest(new { status = "error", message = "User mappings payload is required." });

        try
        {
            var cloned = ConfigProvider.CloneSettings(ConfigProvider.GetSettings());
            cloned.Automation.UserMappings =
                body.Rows != null
                    ? string.Join(
                        "|",
                        body.Rows.Select(static row => (User: row.ShokoUser?.Trim(), Plex: row.PlexUsers?.Trim()))
                            .Where(static pair => !string.IsNullOrEmpty(pair.User) && !string.IsNullOrEmpty(pair.Plex))
                            .Select(static pair => $"{pair.User},{pair.Plex}")
                    )
                    : body.Raw ?? string.Empty;

            ConfigProvider.SaveSettings(cloned);
            return Ok(
                new
                {
                    status = "ok",
                    userMappings = ConfigProvider.GetUserMappingUiData(userService),
                    scheduleStatus = ActionScheduleHelper.GetScheduleStatus(cloned, scheduledActionService),
                }
            );
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { status = "error", message = exception.Message });
        }
    }

    /// <summary>Builds and returns a JSON schema representation of the configuration properties.</summary>
    /// <returns>A schema list for dynamic form rendering.</returns>
    [HttpGet("config/schema")]
    public IActionResult GetConfigSchema() => Ok(new { properties = ConfigProvider.BuildConfigSchema<RelayConfig>() });

    /// <summary>Generates and serves a dynamically mapped CSS file combining the selected Shoko WebUI theme with custom Relay variables.</summary>
    /// <returns>A dynamic CSS stylesheet content result.</returns>
    [AllowAnonymous]
    [HttpGet("theme.css")]
    public IActionResult GetDynamicThemeCss()
    {
        SetNoCacheHeaders();
        try
        {
            return Content(ConfigProvider.BuildDynamicThemeCss(webThemeService, Settings.Advanced.SelectedTheme), "text/css");
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Dashboard: Failed to generate dynamic mapped CSS for theme {ThemeId}", Settings.Advanced.SelectedTheme);
            return Content(string.Empty, "text/css");
        }
    }

    #endregion

    #region Tasks

    /// <summary>Returns a list of currently running or queued tasks for the dashboard UI.</summary>
    /// <returns>A collection of active task identifiers.</returns>
    [HttpGet("tasks/active")]
    public IActionResult GetActiveTasks()
    {
        TaskHelper.ReconcileQueuedTasks(queueScheduler);
        return Ok(TaskHelper.ActiveTasks.Keys);
    }

    /// <summary>Returns results of tasks completed since the last check.</summary>
    /// <returns>A dictionary of completed task results keyed by task name.</returns>
    [HttpGet("tasks/completed")]
    public IActionResult GetCompletedTasks() => Ok(TaskHelper.GetCompletedTasks());

    #endregion

    #region Reports

    /// <summary>Returns a JSON list of all currently generated task reports that exist on disk along with timestamps and error counts.</summary>
    /// <returns>A list of report file metadata objects.</returns>
    [HttpGet("reports/list")]
    public IActionResult GetReportsList() =>
        !Directory.Exists(ConfigProvider.ReportsDirectory)
            ? Ok(Array.Empty<object>())
            : Ok(
                Directory
                    .EnumerateFiles(ConfigProvider.ReportsDirectory, "*.report")
                    .OrderBy(Path.GetFileName)
                    .Select(static filePath =>
                    {
                        string fileName = Path.GetFileName(filePath);
                        var (lastModifiedUtc, errorCount) = Report.ReadReportSummary(filePath);
                        return new
                        {
                            name = fileName,
                            friendlyName = TagHelper.TitleCase(Path.GetFileNameWithoutExtension(fileName).Replace("-", " ", StringComparison.Ordinal)),
                            lastModifiedUtc,
                            errorCount,
                        };
                    })
                    .ToList()
            );

    /// <summary>Generates a secret-free diagnostic summary report covering system paths, VFS folders, FFmpeg, Plex discovery, and recent report status.</summary>
    /// <returns>Plain-text diagnostic summary.</returns>
    [HttpGet("diagnostics")]
    public IActionResult GetDiagnostics()
    {
        SetNoCacheHeaders();
        var settings = ConfigProvider.GetSettings();
        var reportText = Report.BuildDiagnosticsReport(
            settings,
            ConfigProvider,
            videoService,
            fileSystem,
            ffmpegService.GetAvailabilityStatus(forceRefresh: true),
            PlexClient,
            scheduledActionService,
            pluginManager,
            systemService
        );
        return Content(reportText, "text/plain; charset=utf-8");
    }

    /// <summary>Serves report files from the plugin's reports directory without allowing browser caching or directory traversal.</summary>
    /// <param name="fileName">The report filename.</param>
    /// <returns>The report content as text/plain; charset=utf-8.</returns>
    [HttpGet("reports/{fileName}")]
    public IActionResult GetReport(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return BadRequest(new { status = "error", message = "fileName is required" });

        string reportsDir = Path.GetFullPath(ConfigProvider.ReportsDirectory);
        string safeFileName = Path.GetFileName(fileName);
        string requested = Path.GetFullPath(Path.Combine(reportsDir, safeFileName));

        if (!VfsShared.IsPathUnderDirectory(requested, reportsDir) || !safeFileName.EndsWith(".report", StringComparison.OrdinalIgnoreCase) || !IoFile.Exists(requested))
            return NotFound(new { status = "error", message = "report not found" });

        SetNoCacheHeaders();
        return PhysicalFile(requested, "text/plain; charset=utf-8");
    }

    #endregion

    #region Internal Helpers

    /// <summary>Serves a razor template page from the dashboard directory, processing constants and injecting the base path.</summary>
    /// <param name="fileName">The filename of the razor template to serve.</param>
    /// <returns>An HTML content result or NotFound if the template does not exist.</returns>
    private IActionResult ServePage(string fileName)
    {
        string dashboardDir = Path.GetFullPath(Path.Combine(ConfigProvider.PluginDirectory, "dashboard"));
        string requested = Path.GetFullPath(Path.Combine(dashboardDir, fileName));

        if (!VfsShared.IsPathUnderDirectory(requested, dashboardDir) || !IoFile.Exists(requested))
            return NotFound();

        SetNoCacheHeaders();
        string shokoBase = WebUtility.HtmlEncode(Request.PathBase.Value?.TrimEnd('/') ?? string.Empty);

        var html = TextHelper
            .TemplatePlaceholderRegex()
            .Replace(VfsShared.ReadAllTextShared(requested), match =>
                match.Groups["name"].Value switch
                {
                    "ShokoBase" => shokoBase,
                    "AssetVersion" => s_assetVersion,
                    "OverridesPlaceholder" => s_encodedOverridesPlaceholder,
                    var constantName when s_templateConstants.TryGetValue(constantName, out var constantValue) => constantValue,
                    _ => match.Value,
                }
            );

        if (html.IndexOf("<base", StringComparison.OrdinalIgnoreCase) < 0)
            html = html.Replace("<head>", $"<head>\n    <base href=\"{WebUtility.HtmlEncode($"{Request.PathBase}{ShokoRelayConstants.BasePath}/dashboard/")}\">", StringComparison.OrdinalIgnoreCase);
        return Content(html, "text/html");
    }

    /// <summary>Assembles the shared configuration sync state payload returned by config endpoints.</summary>
    /// <param name="settings">The active relay configuration.</param>
    /// <param name="forceFfmpegRefresh">Whether to force a fresh FFmpeg/FFprobe binary scan.</param>
    /// <returns>A tuple containing links, user mappings, schedule status, FFmpeg availability, and VFS initialization state.</returns>
    private (object links, object userMappings, object scheduleStatus, object ffmpeg, bool vfsInitialized) BuildConfigSyncPayload(RelayConfig settings, bool forceFfmpegRefresh)
    {
        var ffmpegStatus = ffmpegService.GetAvailabilityStatus(forceFfmpegRefresh);
        return (
            ConfigProvider.BuildProviderLinks(),
            ConfigProvider.GetUserMappingUiData(userService),
            ActionScheduleHelper.GetScheduleStatus(settings, scheduledActionService),
            new { available = ffmpegStatus.Available, directory = ffmpegStatus.Directory },
            IsVfsInitialized()
        );
    }

    /// <summary>Checks whether at least one standard VFS root directory exists on disk (or VFS generation is disabled).</summary>
    /// <returns><c>true</c> if any VFS root exists or VFS generation is disabled; otherwise, <c>false</c>.</returns>
    private bool IsVfsInitialized() =>
        Settings.Advanced.DisableVfsGeneration
        || VfsShared.GetVfsBasePaths(videoService, onlyVfsEnabled: true).Any(basePath => fileSystem.DirectoryExists(Path.Combine(basePath, VfsShared.ResolveRootFolderName())));

    #endregion
}
