using System.Collections;
using System.Collections.Frozen;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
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
using ShokoRelay.Services;
using IoFile = System.IO.File;

namespace ShokoRelay.Controllers;

/// <summary>Provides operations for serving the dashboard pages, static assets, and dynamic theme stylesheets.</summary>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="plexClient">Plex client.</param>
/// <param name="webThemeService">Shoko web theme service.</param>
/// <param name="applicationPaths">Shoko application paths.</param>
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
    IApplicationPaths applicationPaths,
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

        // Resolve the MIME content type for a given file path, prioritizing .cshtml templates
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
        var payload = ConfigProvider.GetDashboardConfig();
        var themes = new[] { new { id = "default", name = "Default" }, new { id = "shoko-gray", name = "Shoko Gray" } }
            .Concat(
                webThemeService
                    .GetThemes(forceRefresh: false)
                    .Where(theme => !string.Equals(theme.ID, "default", StringComparison.OrdinalIgnoreCase) && !string.Equals(theme.ID, "shoko-gray", StringComparison.OrdinalIgnoreCase))
                    .Select(theme => new { id = theme.ID, name = theme.Name })
            )
            .ToList();
        var currentSettings = ConfigProvider.GetSettings();
        var ffmpegStatus = ffmpegService.GetAvailabilityStatus(forceRefresh: true);
        var path = Path.Combine(ConfigProvider.ConfigDirectory, ShokoRelayConstants.FileVfsOverrides);
        return Ok(
            new
            {
                payload,
                overrides = IoFile.Exists(path) ? VfsShared.ReadAllTextShared(path) : string.Empty,
                themes,
                userMappings = ConfigProvider.GetUserMappingUiData(userService),
                links = ConfigProvider.BuildProviderLinks(),
                scheduleStatus = ActionScheduleHelper.GetScheduleStatus(currentSettings, scheduledActionService),
                ffmpeg = new { available = ffmpegStatus.Available, directory = ffmpegStatus.Directory },
                vfsInitialized = IsVfsInitialized(),
            }
        );
    }

    /// <summary>Accepts a new configuration object and persists it to disk.</summary>
    /// <param name="config">The configuration payload.</param>
    /// <returns>Success or error status alongside refreshed links, user mappings, and schedule status.</returns>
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
            if (HasScheduleSettingsChanged(previousSettings, config))
                ActionScheduleHelper.SyncTriggers(config, scheduledActionService, previousSettings);
            if (HasSidecarSettingsChanged(previousSettings, config))
                VfsShared.RunDetached(() =>
                {
                    vfsWatcher.ReconfigureSidecars();
                    return Task.CompletedTask;
                });
            if (config.Advanced.RequireAuth == RequireAuthMode.Disabled)
                RelayAuthSession.SignOut(HttpContext);
            bool refreshFfmpeg = !string.Equals(previousSettings.Advanced.FFmpegPath, config.Advanced.FFmpegPath, StringComparison.Ordinal);
            var ffmpegStatus = ffmpegService.GetAvailabilityStatus(forceRefresh: refreshFfmpeg);
            return Ok(
                new
                {
                    status = "ok",
                    scheduleStatus = ActionScheduleHelper.GetScheduleStatus(config, scheduledActionService),
                    links = ConfigProvider.BuildProviderLinks(),
                    userMappings = ConfigProvider.GetUserMappingUiData(userService),
                    ffmpeg = new { available = ffmpegStatus.Available, directory = ffmpegStatus.Directory },
                    vfsInitialized = IsVfsInitialized(),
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

            var current = ConfigProvider.GetSettings();
            return Ok(
                new
                {
                    status = "ok",
                    importedCount,
                    links = ConfigProvider.BuildProviderLinks(),
                    scheduleStatus = ActionScheduleHelper.GetScheduleStatus(current, scheduledActionService),
                    userMappings = ConfigProvider.GetUserMappingUiData(userService),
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
    public IActionResult GetConfigSchema() => Ok(new { properties = BuildConfigSchema(typeof(RelayConfig), "") });

    /// <summary>Generates and serves a dynamically mapped CSS file combining the selected Shoko WebUI theme with custom Relay variables.</summary>
    /// <returns>A dynamic CSS stylesheet content result.</returns>
    [AllowAnonymous]
    [HttpGet("theme.css")]
    public IActionResult GetDynamicThemeCss()
    {
        SetNoCacheHeaders();
        string rawThemeId = Settings.Advanced.SelectedTheme;
        if (string.IsNullOrWhiteSpace(rawThemeId) || rawThemeId.Equals("default", StringComparison.OrdinalIgnoreCase))
            return Content(string.Empty, "text/css");

        string themeId = Path.GetFileName(rawThemeId);
        if (!TextHelper.ThemeIdRegex().IsMatch(themeId))
            return Content(string.Empty, "text/css");
        if (string.Equals(themeId, "shoko-gray", StringComparison.OrdinalIgnoreCase))
            return Content(
                """
                /* Shoko Gray Theme Variables */
                :root {
                  --bg-color: #282e38;
                  --panel-color: #2c333e;
                  --border-color: #21242b;
                  --inset-color: #1e2027;
                  --text-color: #cfd8e3;
                  --highlight-color: #44a3ff;
                  --button-color: #44a3ff;
                  --hover-color: #64b3ff;
                  --danger-color: #ff6c6c;
                  --warning-color: #f9c851;
                  --ok-color: #10c469;
                  --logo-outline: #000;
                  --logo-skin: #fdf5e8;
                  --logo-face-shadow: #fe514d;
                  --logo-eye-ref1: #e3e4d6;
                  --logo-eye-ref2: #e8c8bb;
                  --logo-eye-ref3: #ffc2b2;
                  --logo-eye-gradient1: #ae303b;
                  --logo-eye-gradient2: #ec4050;
                  --logo-eye-gradient3: #fd877d;
                  --logo-hair-gradient1: #c33144;
                  --logo-hair-gradient2: #6b8cdb;
                  --logo-hair-gradient3: #79f0f8;
                }
                """,
                "text/css"
            );

        try
        {
            string cssContent = string.Empty;
            if (webThemeService.GetTheme(themeId) is { } themeDefinition && (themeDefinition.Values.Count > 0 || !string.IsNullOrWhiteSpace(themeDefinition.CssContent)))
            {
                var valuesCss =
                    themeDefinition.Values.Count > 0
                        ? $":root {{\n{string.Join("\n", themeDefinition.Values.Select(variable => $"  --{(variable.Key.StartsWith("--", StringComparison.Ordinal) ? variable.Key[2..] : variable.Key)}: {variable.Value};"))}\n}}\n"
                        : string.Empty;
                var rawCss = themeDefinition.CssContent?.Trim() ?? string.Empty;
                string wrappedCss = rawCss;
                if (!string.IsNullOrEmpty(rawCss))
                {
                    int braceIndex = rawCss.IndexOf('{');
                    string prefix = braceIndex < 0 ? rawCss : rawCss[..braceIndex];
                    int lastSemicolon = FindLastTopLevelSemicolon(prefix);

                    if (braceIndex < 0 || lastSemicolon >= 0)
                    {
                        int splitIndex = FindTopLevelAtRuleEnd(prefix);
                        string atRules = splitIndex > 0 ? prefix[..splitIndex].TrimEnd() : string.Empty;
                        string declarations = (braceIndex < 0 ? prefix[splitIndex..] : prefix[splitIndex..(lastSemicolon + 1)]).Trim();
                        string remainder = braceIndex < 0 ? string.Empty : rawCss[(lastSemicolon + 1)..].TrimStart();

                        if (!string.IsNullOrEmpty(declarations))
                            wrappedCss = $"{(string.IsNullOrEmpty(atRules) ? string.Empty : atRules + "\n")}:root {{\n{declarations}\n}}{(string.IsNullOrEmpty(remainder) ? string.Empty : "\n" + remainder)}";
                    }
                }
                cssContent = $"{valuesCss}{wrappedCss}";
            }
            else if (Path.Combine(applicationPaths.ThemesPath, $"{themeId}.css") is var cssPath && IoFile.Exists(cssPath))
                cssContent = IoFile.ReadAllText(cssPath);

            return string.IsNullOrWhiteSpace(cssContent)
                ? Content(string.Empty, "text/css")
                : Content(
                    cssContent
                        + """

                        /* Shoko Relay Theme Variable Mapping */
                        :root {
                          --bg-color: var(--panel-background-alt, #0f0f0f);
                          --panel-color: var(--panel-background, #1c1c1c);
                          --border-color: var(--panel-border, #0f0f0f);
                          --inset-color: var(--panel-in, #151515);
                          --text-color: var(--panel-text, #ddd);
                          --highlight-color: var(--panel-icon-action, #94aad1);
                          --button-color: var(--button-primary, #a497b0);
                          --hover-color: var(--button-primary-hover, #ea005e);
                          --danger-color: var(--panel-icon-danger, #cc0000);
                          --warning-color: var(--panel-icon-warning, #f9c851);
                          --ok-color: var(--panel-text-important, #00ab3f);
                        }
                        """,
                    "text/css"
                );
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Dashboard: Failed to generate dynamic mapped CSS for theme {ThemeId}", themeId);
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

        // Replace {{ConstantName}} placeholders with values from ShokoRelayConstants and request-scoped template tokens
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

    /// <summary>Schema definition for a configuration property.</summary>
    /// <param name="Path">The JSON path to the property.</param>
    /// <param name="Type">The UI data type.</param>
    /// <param name="Display">The display name.</param>
    /// <param name="Description">The descriptive tooltip text.</param>
    /// <param name="Prompt">Optional placeholder prompt text.</param>
    /// <param name="Pattern">Optional regular expression validation pattern.</param>
    /// <param name="PatternError">Optional validation error message when <paramref name="Pattern"/> fails.</param>
    /// <param name="DefaultValue">The hardcoded default value.</param>
    /// <param name="EnumValues">Possible values for enums.</param>
    /// <param name="Advanced">Whether this is an advanced setting.</param>
    /// <param name="Rebuild">Whether the setting requires a VFS rebuild.</param>
    /// <param name="Language">Whether this is a language setting.</param>
    private sealed record ConfigPropertySchema(
        string Path,
        string Type,
        string? Display,
        string? Description,
        string? Prompt,
        string? Pattern,
        string? PatternError,
        object? DefaultValue,
        object? EnumValues,
        bool Advanced,
        bool Rebuild,
        bool Language
    );

    /// <summary>Recursively builds a list of property metadata descriptors from a type to expose as a JSON schema.</summary>
    /// <param name="type">The type to reflect over and parse.</param>
    /// <param name="prefix">The dotted JSON prefix path used to represent nested properties.</param>
    /// <param name="isAdvancedBranch">True if the properties should inherit advanced setting visibility.</param>
    /// <returns>A list of schema descriptors representing the type's configuration properties.</returns>
    private static List<ConfigPropertySchema> BuildConfigSchema(Type type, string prefix, bool isAdvancedBranch = false)
    {
        var props = new List<ConfigPropertySchema>();
        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanRead || !prop.CanWrite)
                continue;
            var browsable = prop.GetCustomAttribute<BrowsableAttribute>();
            if (browsable != null && !browsable.Browsable)
                continue;

            bool isAdvanced = isAdvancedBranch || prop.Name == "Advanced";
            bool needsRebuild = prop.GetCustomAttribute<VfsRebuildAttribute>() != null; // Detect the custom attribute
            bool isLanguage = prop.GetCustomAttribute<LanguageSettingAttribute>() != null;
            string path = string.IsNullOrWhiteSpace(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
            var display = prop.GetCustomAttribute<DisplayAttribute>();
            var regex = prop.GetCustomAttribute<RegularExpressionAttribute>();
            var defaultValue = prop.GetCustomAttribute<DefaultValueAttribute>()?.Value;
            string? prompt = display?.GetPrompt();
            Type propType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;

            if (propType.IsEnum)
            {
                bool isFlags = propType.IsDefined(typeof(FlagsAttribute), false);
                var values = propType
                    .GetFields(BindingFlags.Public | BindingFlags.Static)
                    .OrderBy(field => field.MetadataToken)
                    .Select(field =>
                    {
                        int enumValue = Convert.ToInt32(field.GetValue(null));
                        return new
                        {
                            name = field.GetCustomAttribute<DisplayAttribute>()?.Name ?? field.Name,
                            key = field.Name,
                            value = enumValue,
                        };
                    })
                    .Where(enumItem => !isFlags || (enumItem.value > 0 && (enumItem.value & (enumItem.value - 1)) == 0))
                    .ToArray();
                props.Add(new ConfigPropertySchema(path, isFlags ? "flags" : "enum", display?.Name, display?.Description, prompt, null, null, defaultValue, values, isAdvanced, needsRebuild, isLanguage));
            }
            else if (propType == typeof(bool))
                props.Add(new ConfigPropertySchema(path, "bool", display?.Name, display?.Description, prompt, null, null, defaultValue, null, isAdvanced, needsRebuild, isLanguage));
            else if (propType == typeof(string))
                props.Add(new ConfigPropertySchema(path, "string", display?.Name, display?.Description, prompt, regex?.Pattern, regex?.ErrorMessage, defaultValue, null, isAdvanced, needsRebuild, isLanguage));
            else if (propType.IsPrimitive || propType == typeof(decimal))
                props.Add(new ConfigPropertySchema(path, "number", display?.Name, display?.Description, prompt, null, null, defaultValue, null, isAdvanced, needsRebuild, isLanguage));
            else if (typeof(IDictionary).IsAssignableFrom(propType))
                props.Add(new ConfigPropertySchema(path, "json", display?.Name, display?.Description, prompt, null, null, defaultValue, null, isAdvanced, needsRebuild, isLanguage));
            else if (propType.IsClass && !typeof(IEnumerable).IsAssignableFrom(propType))
                props.AddRange(BuildConfigSchema(propType, path, isAdvanced));
        }
        return props;
    }

    /// <summary>Checks whether at least one standard VFS root directory exists on disk (or VFS generation is disabled).</summary>
    /// <returns><c>true</c> if any VFS root exists or VFS generation is disabled; otherwise, <c>false</c>.</returns>
    private bool IsVfsInitialized() =>
        Settings.Advanced.DisableVfsGeneration
        || VfsShared.GetVfsBasePaths(videoService, onlyVfsEnabled: true).Any(basePath => fileSystem.DirectoryExists(Path.Combine(basePath, VfsShared.ResolveRootFolderName())));

    /// <summary>Finds the last semicolon in a CSS prefix while ignoring block comments and quoted string literals.</summary>
    /// <param name="cssPrefix">The CSS text preceding the first opening brace.</param>
    /// <returns>The zero-based index of the last top-level semicolon, or <c>-1</c> if none exists.</returns>
    private static int FindLastTopLevelSemicolon(string cssPrefix)
    {
        int lastSemicolon = -1;
        foreach (Match match in TextHelper.CssTopLevelSemicolonRegex().Matches(cssPrefix))
            if (match.Groups["semi"].Success)
                lastSemicolon = match.Index;
        return lastSemicolon;
    }

    /// <summary>Finds the end index of leading top-level CSS at-rules (such as <c>@import</c> or <c>@charset</c>) in a CSS prefix while ignoring comments and string literals.</summary>
    /// <param name="cssPrefix">The CSS text preceding the first opening brace.</param>
    /// <returns>The character index immediately following the last leading top-level at-rule semicolon, or <c>0</c> if none exist.</returns>
    private static int FindTopLevelAtRuleEnd(string cssPrefix)
    {
        int atRuleEnd = 0;
        int statementStart = 0;

        foreach (Match match in TextHelper.CssTopLevelSemicolonRegex().Matches(cssPrefix))
        {
            if (!match.Groups["semi"].Success)
                continue;

            string statement = cssPrefix[statementStart..(match.Index + 1)].TrimStart();
            while (statement.StartsWith("/*", StringComparison.Ordinal) && statement.IndexOf("*/", 2, StringComparison.Ordinal) is int commentEnd && commentEnd >= 0)
                statement = statement[(commentEnd + 2)..].TrimStart();

            if (!statement.StartsWith('@'))
                break;

            atRuleEnd = match.Index + 1;
            statementStart = atRuleEnd;
        }

        return atRuleEnd;
    }

    /// <summary>Determines whether any Relay-managed scheduled interval or UTC offset changed between configuration snapshots.</summary>
    /// <param name="previous">The configuration snapshot prior to saving.</param>
    /// <param name="current">The newly saved configuration snapshot.</param>
    /// <returns><c>true</c> if scheduled triggers need synchronization; otherwise, <c>false</c>.</returns>
    private static bool HasScheduleSettingsChanged(RelayConfig previous, RelayConfig current) =>
        previous.Automation.UtcOffsetHours != current.Automation.UtcOffsetHours
        || previous.Automation.ShokoImportFrequencyHours != current.Automation.ShokoImportFrequencyHours
        || previous.Automation.ShokoSyncWatchedFrequencyHours != current.Automation.ShokoSyncWatchedFrequencyHours
        || previous.Automation.PlexAutomationFrequencyHours != current.Automation.PlexAutomationFrequencyHours;

    /// <summary>Determines whether any sidecar watcher, VFS root, or exclusion setting changed between configuration snapshots.</summary>
    /// <param name="previous">The configuration snapshot prior to saving.</param>
    /// <param name="current">The newly saved configuration snapshot.</param>
    /// <returns><c>true</c> if sidecar watchers or polling loops must be reconfigured; otherwise, <c>false</c>.</returns>
    private static bool HasSidecarSettingsChanged(RelayConfig previous, RelayConfig current) =>
        previous.Advanced.SidecarWatchMode != current.Advanced.SidecarWatchMode
        || previous.Advanced.PlexLocalExtras != current.Advanced.PlexLocalExtras
        || previous.Advanced.VfsGenerationMode != current.Advanced.VfsGenerationMode
        || !string.Equals(previous.Advanced.FolderExclusions, current.Advanced.FolderExclusions, StringComparison.Ordinal)
        || !string.Equals(previous.Advanced.ManagedFolderExclusions, current.Advanced.ManagedFolderExclusions, StringComparison.Ordinal)
        || !string.Equals(previous.Advanced.CollectionImagesRootPath, current.Advanced.CollectionImagesRootPath, StringComparison.Ordinal)
        || !string.Equals(previous.Advanced.AnimeThemesRootPath, current.Advanced.AnimeThemesRootPath, StringComparison.Ordinal)
        || !string.Equals(previous.Advanced.VfsRootPath, current.Advanced.VfsRootPath, StringComparison.Ordinal)
        || !string.Equals(previous.Advanced.MovieVfsRootPath, current.Advanced.MovieVfsRootPath, StringComparison.Ordinal);

    #endregion
}
