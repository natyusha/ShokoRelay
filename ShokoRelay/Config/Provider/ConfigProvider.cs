using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Shoko.Abstractions.Plugin;

namespace ShokoRelay.Config;

/// <summary>Manages loading, saving, validation and normalization of the plugin configuration and Plex token/secrets file.</summary>
/// <remarks>Watches for external config changes to auto-invalidate the cache.</remarks>
public partial class ConfigProvider : IDisposable
{
    #region Setup & State

    /// <summary>Logger instance for configuration management operations.</summary>
    private readonly ILogger<ConfigProvider>? _logger;

    /// <summary>Service for accessing the current HTTP context, used for URL discovery.</summary>
    private readonly IHttpContextAccessor? _httpContextAccessor;

    /// <summary>Absolute path to Shoko Server's WebUI themes directory.</summary>
    private readonly string _themesPath;

    /// <summary>Shared JSON serializer options for reading and writing configuration files in declaration order.</summary>
    private static readonly JsonSerializerOptions s_options = new()
    {
        AllowTrailingCommas = true,
        WriteIndented = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { OrderPropertiesByDeclaration } },
    };

    /// <summary>Assigns JSON serialization order matching C# declaration order so Provider settings always precede nested sections.</summary>
    /// <param name="typeInfo">The JSON type metadata to configure.</param>
    private static void OrderPropertiesByDeclaration(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
            return;

        var declarationOrder = typeInfo
            .Type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(static prop => (prop.Name, Order: prop.MetadataToken))
            .ToDictionary(static entry => entry.Name, static entry => entry.Order, StringComparer.OrdinalIgnoreCase);

        foreach (var jsonProperty in typeInfo.Properties)
            if (declarationOrder.TryGetValue(jsonProperty.Name, out int order))
                jsonProperty.Order = order;
    }

    /// <summary>Pre-cached array of overridable configuration properties to eliminate reflection overhead on requests.</summary>
    private static readonly PropertyInfo[] s_overridableProps =
    [
        .. typeof(RelayConfig)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(static prop => prop.CanWrite && prop.PropertyType != typeof(AdvancedConfig) && prop.PropertyType != typeof(AutomationConfig) && prop.PropertyType != typeof(PlaybackConfig)),
    ];

    /// <summary>Case-insensitive lookup set of overridable provider property names for fast query-parameter detection.</summary>
    private static readonly HashSet<string> s_overridablePropNames = new(s_overridableProps.Select(static prop => prop.Name), StringComparer.OrdinalIgnoreCase);

    /// <summary>File path for the plugin preferences file.</summary>
    private readonly string _filePath;

    /// <summary>File path for the Plex token secrets file.</summary>
    private readonly string _tokenPath;

    /// <summary>File path for cached per-agent <c>/options/</c> override strings.</summary>
    private readonly string _agentOverridesPath;

    /// <summary>Synchronization lock for thread-safe access to cached configuration state.</summary>
    private readonly Lock _settingsLock = new();

    /// <summary>Synchronization lock for persisting per-agent override strings to disk.</summary>
    private readonly Lock _agentOverridesLock = new();

    /// <summary>Scoped override settings active for background per-library tasks.</summary>
    private static readonly AsyncLocal<RelayConfig?> s_scopedSettings = new();

    /// <summary>Cached raw <c>/options/{overrides}</c> strings keyed by sanitized Plex agent scheme.</summary>
    private readonly ConcurrentDictionary<string, string> _agentOverrides = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Cached cloned <see cref="RelayConfig"/> instances keyed by sanitized Plex agent scheme.</summary>
    private readonly ConcurrentDictionary<string, (RelayConfig BaseConfig, string RawOverrides, RelayConfig EffectiveConfig)> _parsedAgentConfigs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Cached scheme and custom provider name pairs keyed by route type and raw <c>/options/</c> segment to avoid per-request parsing allocations.</summary>
    private readonly ConcurrentDictionary<(bool IsMovie, string RawOverrides), (string AgentScheme, string CustomName)> _routeSchemeCache = new();

    /// <summary>Cached in-memory instance of the relay configuration.</summary>
    private RelayConfig? _settings;

    /// <summary>Cached list of Shoko-to-Plex user mappings parsed from settings.</summary>
    private List<UserMappingEntry>? _cachedUserMappings;

    /// <summary>Cached list of discovered Plex servers.</summary>
    private List<PlexAvailableServer>? _cachedServers;

    /// <summary>Cached admin username retrieved from the Plex account.</summary>
    private string? _cachedAdminUsername;

    /// <summary>Cached contents of the Plex token file to prevent continuous disk I/O.</summary>
    private TokenFile? _cachedTokenFile;

    /// <summary>File system watcher monitoring changes to preferences.json.</summary>
    private readonly FileSystemWatcher _settingsWatcher;

    /// <summary>File system watcher monitoring changes to plex.token.</summary>
    private readonly FileSystemWatcher _tokenWatcher;

    /// <summary>Monotonic timestamp in milliseconds until which self-initiated settings watcher events are suppressed.</summary>
    private long _suppressSettingsWatcherUntil;

    /// <summary>Monotonic timestamp in milliseconds until which self-initiated token watcher events are suppressed.</summary>
    private long _suppressTokenWatcherUntil;

    /// <summary>The absolute path to the plugin's base directory.</summary>
    public string PluginDirectory { get; }

    /// <summary>The absolute path to the plugin's configuration directory.</summary>
    public string ConfigDirectory { get; }

    /// <summary>The absolute path to the plugin's cache directory.</summary>
    public string CacheDirectory { get; }

    /// <summary>The absolute path to the plugin's task reports directory.</summary>
    /// <remarks>Does not use <see cref="IApplicationPaths.LogsPath"/> as these are not traditional logs but temporary report files.</remarks>
    public string ReportsDirectory => Path.Combine(CacheDirectory, "reports");

    /// <summary>The externally-reachable base URL of Shoko server. Priority: 1. Advanced.ShokoServerUrl setting, 2. Current HTTP Context, 3. Last discovered value, 4. Localhost fallback.</summary>
    public string ServerBaseUrl
    {
        get
        {
            var settings = GetSettings();
            return !string.IsNullOrWhiteSpace(settings.Advanced.ShokoServerUrl) ? settings.Advanced.ShokoServerUrl.Trim().TrimEnd('/')
                : DetectRequestBaseUrl() is { } detectedUrl ? detectedUrl
                : ReadTokenFile().AutoShokoServerUrl is { Length: > 0 } cachedUrl ? cachedUrl
                : "http://localhost:8111";
        }
    }

    /// <summary>Creates a new ConfigProvider using the specified paths provided by the host application.</summary>
    /// <param name="applicationPaths">Shoko application paths.</param>
    /// <param name="pluginPaths">Optional plugin-specific paths resolved by Shoko Server.</param>
    /// <param name="httpContextAccessor">Optional HTTP context accessor for URL discovery.</param>
    /// <param name="logger">Logger instance.</param>
    public ConfigProvider(IApplicationPaths applicationPaths, PluginPaths<Plugin>? pluginPaths = null, IHttpContextAccessor? httpContextAccessor = null, ILogger<ConfigProvider>? logger = null)
    {
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
        PluginDirectory = pluginPaths?.InstallPath ?? Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;

        ConfigDirectory = pluginPaths?.ConfigurationsPath ?? Path.Combine(applicationPaths.ConfigurationsPath, ShokoRelayConstants.PluginId);
        CacheDirectory = pluginPaths?.CachePath ?? Path.Combine(applicationPaths.CachePath, ShokoRelayConstants.PluginId);
        _themesPath = applicationPaths.ThemesPath;
        Directory.CreateDirectory(ConfigDirectory);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(ReportsDirectory);

        _filePath = Path.Combine(ConfigDirectory, ShokoRelayConstants.FilePreferences);
        _tokenPath = Path.Combine(ConfigDirectory, ShokoRelayConstants.FilePlexToken);
        _agentOverridesPath = Path.Combine(CacheDirectory, ShokoRelayConstants.FileAgentOverridesCache);
        LoadAgentOverrides();

        _settingsWatcher = SetupWatcher(_filePath, () => Environment.TickCount64 > Volatile.Read(ref _suppressSettingsWatcherUntil), InvalidateSettings);
        _tokenWatcher = SetupWatcher(_tokenPath, () => Environment.TickCount64 > Volatile.Read(ref _suppressTokenWatcherUntil), InvalidateTokenInfo);
    }

    #endregion

    #region Watcher Logic

    /// <summary>Initializes a file system watcher to detect external changes to configuration files.</summary>
    /// <param name="path">The file path to monitor.</param>
    /// <param name="shouldHandle">Predicate evaluated before invalidating to skip self-initiated writes.</param>
    /// <param name="onChanged">Callback invoked when an external file modification is detected.</param>
    /// <returns>The configured <see cref="FileSystemWatcher"/> instance.</returns>
    private static FileSystemWatcher SetupWatcher(string path, Func<bool> shouldHandle, Action onChanged)
    {
        var watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path)) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime };
        // Invokes the invalidation callback only when the write was not initiated by this plugin
        void HandleEvent(object sender, FileSystemEventArgs eventArgs)
        {
            try
            {
                if (shouldHandle())
                    onChanged();
            }
            catch { }
        }
        watcher.Changed += HandleEvent;
        watcher.Created += HandleEvent;
        watcher.Deleted += HandleEvent;
        watcher.Renamed += HandleEvent;
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    /// <summary>Invalidates cached settings in memory, forcing a reload on next access.</summary>
    private void InvalidateSettings()
    {
        lock (_settingsLock)
        {
            _settings = null;
            _cachedUserMappings = null;
        }
        _logger?.LogInformation("Config: Settings invalidated due to external file change");
    }

    /// <summary>Invalidates cached Plex token and discovery details in memory, forcing a reload on next access.</summary>
    private void InvalidateTokenInfo()
    {
        lock (_settingsLock)
        {
            _cachedServers = null;
            _cachedAdminUsername = null;
            _cachedTokenFile = null;
        }
        _logger?.LogInformation("Config: Plex token cache invalidated due to external file change");
    }

    /// <summary>Disposes the file system watchers monitoring configuration files.</summary>
    public void Dispose()
    {
        _settingsWatcher.Dispose();
        _tokenWatcher.Dispose();
        GC.SuppressFinalize(this);
    }

    #endregion

    #region Settings Management

    /// <summary>Return the current settings, loading from disk if not already cached and persisting sorted defaults when needed.</summary>
    /// <returns>The current <see cref="RelayConfig"/> instance.</returns>
    public RelayConfig GetSettings()
    {
        var current = _settings;
        if (current != null)
            return current;

        lock (_settingsLock)
        {
            if (_settings != null)
                return _settings;

            RelayConfig loaded;
            string? existingJson;
            try
            {
                existingJson = File.Exists(_filePath) ? ReadFileWithRetry(_filePath) : null;
                loaded = existingJson != null ? JsonSerializer.Deserialize<RelayConfig>(existingJson, s_options) ?? new() : new();
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "Config: Failed to load settings -> Using defaults temporarily");
                var fallback = new RelayConfig();
                ApplyDefaultValues(fallback);
                NormalizeVfsRoots(fallback);
                return fallback;
            }

            ApplyDefaultValues(loaded);
            NormalizeVfsRoots(loaded);
            NormalizePathMappings(loaded);
            NormalizeHardlinkedVfsPaths(loaded, _logger);
            NormalizeSubtitleMappings(loaded);
            NormalizeAnimeThemesMp3Folders(loaded);
            NormalizeCsvFields(loaded);
            NormalizeSettings(loaded, _logger);

            string normalizedJson = JsonSerializer.Serialize(loaded, s_options);
            if (!string.Equals(existingJson, normalizedJson, StringComparison.Ordinal))
                try
                {
                    Volatile.Write(ref _suppressSettingsWatcherUntil, Environment.TickCount64 + 500);
                    VfsShared.WriteTextAtomic(_filePath, normalizedJson);
                }
                catch (Exception exception)
                {
                    _logger?.LogWarning(exception, "Config: Failed to persist normalized settings to {FilePath}", _filePath);
                }

            return _settings = loaded;
        }
    }

    /// <summary>Return the current settings, applying any scoped task override or path/query overrides from the current HTTP request.</summary>
    /// <returns>The effective <see cref="RelayConfig"/> instance.</returns>
    public RelayConfig GetEffectiveSettings() => s_scopedSettings.Value ?? ResolveEffectiveContext().Settings;

    /// <summary>Activates a scoped <see cref="RelayConfig"/> with stored <c>/options/</c> overrides for the specified Plex agent scheme until disposed.</summary>
    /// <param name="agentScheme">The Plex library target's agent identifier.</param>
    /// <returns>A disposable scope restoring the previous effective settings on disposal.</returns>
    public IDisposable BeginAgentOverrideScope(string? agentScheme)
    {
        var previous = s_scopedSettings.Value;
        s_scopedSettings.Value = GetSettingsForAgent(agentScheme);
        return new OverrideScope(previous);
    }

    /// <summary>Restores the prior <see cref="AsyncLocal{T}"/> settings scope upon disposal.</summary>
    /// <param name="previous">The prior scoped configuration instance.</param>
    private sealed class OverrideScope(RelayConfig? previous) : IDisposable
    {
        /// <inheritdoc/>
        public void Dispose() => s_scopedSettings.Value = previous;
    }

    /// <summary>Gets the sanitized custom provider suffix when the active request uses an <c>/options/</c> route; otherwise <c>null</c>.</summary>
    /// <param name="isMovie">Whether the active response targets a movie provider scheme.</param>
    /// <returns>The custom suffix (defaulting to <c>options</c>), or <c>null</c> for non-options routes.</returns>
    public string? GetEffectiveCustomName(bool isMovie = false) => ResolveEffectiveContext().CustomName is { } rawCustomName ? SanitizeCustomName(rawCustomName, isMovie) : null;

    /// <summary>Resolves the active Plex metadata provider identifier scheme for the current HTTP request.</summary>
    /// <param name="isMovie">Whether the active response targets a movie provider scheme.</param>
    /// <returns>The base agent scheme or custom <c>/options/</c>-suffixed agent scheme.</returns>
    public string GetEffectiveAgentScheme(bool isMovie = false) => FormatAgentScheme(isMovie, ResolveEffectiveContext().CustomName);

    /// <summary>Determines whether the supplied request path targets a Shoko Relay movie metadata provider route.</summary>
    /// <param name="path">The HTTP request path string.</param>
    /// <returns><c>true</c> if the subpath begins with <c>/movie</c>; otherwise, <c>false</c>.</returns>
    public static bool IsMovieRequestPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;

        int baseIndex = path.IndexOf(ShokoRelayConstants.BasePath, StringComparison.OrdinalIgnoreCase);
        if (baseIndex < 0)
            return false;

        ReadOnlySpan<char> subPath = path.AsSpan(baseIndex + ShokoRelayConstants.BasePath.Length);
        return subPath.Equals("/movie", StringComparison.OrdinalIgnoreCase) || subPath.StartsWith("/movie/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Construct a sanitized payload of settings plus minimal Plex auth information for the dashboard.</summary>
    /// <returns>A sanitized configuration object for dashboard consumption.</returns>
    public object GetDashboardConfig()
    {
        var settings = GetSettings();
        if (string.IsNullOrWhiteSpace(settings.Advanced.ShokoServerUrl) && DetectRequestBaseUrl() is { } detectedUrl)
        {
            var tokenFile = ReadTokenFile();
            if (!string.Equals(tokenFile.AutoShokoServerUrl, detectedUrl, StringComparison.OrdinalIgnoreCase))
                UpdatePlexTokenInfo(autoUrl: detectedUrl);
        }

        var accounts = GetAllPlexAccounts();
        var primaryAccount = accounts.FirstOrDefault(static account => account.IsPrimary);
        var servers = GetPlexDiscoveredServers();
        var libraries = GetPlexDiscoveredLibraries();
        string? configuredPlexUrl = !string.IsNullOrWhiteSpace(settings.Advanced.PlexServerUrl) ? settings.Advanced.PlexServerUrl.Trim().TrimEnd('/') : null;
        string webUrl = configuredPlexUrl ?? primaryAccount?.Libraries.FirstOrDefault()?.ServerUrl ?? primaryAccount?.Servers.FirstOrDefault()?.PreferredUri ?? string.Empty;
        string statusText = libraries.Count == 1 ? "1 Relay Library" : $"{libraries.Count} Relay Libraries";

        var dict = JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(settings, s_options))!;
        dict["PlexLibrary"] = new
        {
            HasToken = !string.IsNullOrWhiteSpace(GetPlexToken()),
            ClientIdentifier = GetPlexClientIdentifier(),
            DiscoveredServers = servers,
            DiscoveredLibraries = libraries.Select(static library => new
            {
                library.Id,
                library.Title,
                library.Type,
                library.Agent,
                library.Uuid,
                library.ServerId,
                library.ServerName,
                library.ServerUrl,
                library.Locations,
                DisplayLabel = $"{(string.IsNullOrWhiteSpace(library.ServerName) ? "Plex" : library.ServerName)} ❯ {library.Title} ❯ {(string.IsNullOrWhiteSpace(library.Agent) ? "Unknown Agent" : library.Agent)}",
            }),
            Accounts = accounts.Select(static account => new
            {
                id = account.Id,
                isPrimary = account.IsPrimary,
                username = string.IsNullOrWhiteSpace(account.AdminUsername) ? "Plex Account" : account.AdminUsername,
                summaryText = $"{account.Servers.Count} Server{(account.Servers.Count == 1 ? "" : "s")} \u2022 {account.Libraries.Count} Librar{(account.Libraries.Count == 1 ? "y" : "ies")}",
            }),
            StatusText = statusText,
            WebUrl = webUrl,
        };
        dict["PlexAuth"] = new { ClientIdentifier = GetPlexClientIdentifier() };
        return SanitizeConfigObject(dict);
    }

    /// <summary>Validate, normalize and persist the supplied <paramref name="settings"/> to disk.</summary>
    /// <param name="settings">The <see cref="RelayConfig"/> instance to save.</param>
    public void SaveSettings(RelayConfig settings)
    {
        settings.Automation ??= new();
        settings.Playback ??= new();
        settings.Advanced ??= new();

        ApplyDefaultValues(settings);
        NormalizeVfsRoots(settings);

        // Sanitize server URLs before validation to prevent trailing slashes from failing the regex
        if (!string.IsNullOrWhiteSpace(settings.Advanced.ShokoServerUrl))
            settings.Advanced.ShokoServerUrl = settings.Advanced.ShokoServerUrl.Trim().TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(settings.Advanced.PlexServerUrl))
            settings.Advanced.PlexServerUrl = settings.Advanced.PlexServerUrl.Trim().TrimEnd('/');

        ValidateSettings(settings);
        NormalizePathMappings(settings);
        NormalizeHardlinkedVfsPaths(settings, _logger);
        NormalizeSubtitleMappings(settings);
        NormalizeAnimeThemesMp3Folders(settings);
        NormalizeCsvFields(settings);
        lock (_settingsLock)
        {
            Volatile.Write(ref _suppressSettingsWatcherUntil, Environment.TickCount64 + 500);
            VfsShared.WriteTextAtomic(_filePath, JsonSerializer.Serialize(settings, s_options));
            _settings = settings;
            _cachedUserMappings = null;
        }
    }

    /// <summary>Extracts the externally-reachable base URL from the current HTTP request headers, if an HTTP context is active.</summary>
    /// <remarks>
    ///   - Reads <c>X-Forwarded-Proto</c> and <c>X-Forwarded-Host</c> directly because Shoko's <c>Web.TrustedProxies</c> setting defaults to empty and requires a restart
    ///   - Only admin-authenticated dashboard requests persist the detected URL to <c>AutoShokoServerUrl</c>; unauthenticated requests affect only the active response
    /// </remarks>
    /// <returns>The detected base URL without trailing slash, or <c>null</c> when no HTTP context is active.</returns>
    public string? DetectRequestBaseUrl()
    {
        if (_httpContextAccessor?.HttpContext is not { } httpContext)
            return null;

        lock (httpContext.Items)
        {
            if (httpContext.Items.TryGetValue("DetectedRequestBaseUrl", out var cached) && cached is string cachedUrl)
                return cachedUrl;

            try
            {
                var request = httpContext.Request;

                // Inspect standard proxy headers to accurately detect HTTPS scheme and external hostname
                var scheme = request.Headers["X-Forwarded-Proto"].FirstOrDefault()?.Split(',')[0].Trim();
                if (string.IsNullOrEmpty(scheme) || (!scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && !scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
                    scheme = request.IsHttps ? "https" : request.Scheme;

                var rawHost = request.Headers["X-Forwarded-Host"].FirstOrDefault()?.Split(',')[0].Trim();
                var host = !string.IsNullOrEmpty(rawHost) && TextHelper.ForwardedHostRegex().IsMatch(rawHost) ? rawHost : request.Host.ToString();
                string detectedUrl = $"{scheme}://{host}{request.PathBase}".TrimEnd('/');
                httpContext.Items["DetectedRequestBaseUrl"] = detectedUrl;
                return detectedUrl;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }
    }

    /// <summary>Returns a snapshot of cached per-agent <c>/options/</c> override strings keyed by sanitized Plex agent scheme.</summary>
    /// <returns>A case-insensitive read-only dictionary of agent schemes to raw override strings.</returns>
    public IReadOnlyDictionary<string, string> GetAgentOverrides() => new Dictionary<string, string>(_agentOverrides, StringComparer.OrdinalIgnoreCase);

    #endregion

    #region Internal Helpers

    /// <summary>Reads a file with a brief retry mechanism to bypass transient file sharing locks.</summary>
    /// <param name="path">The file path to read.</param>
    /// <returns>The file contents.</returns>
    private static string ReadFileWithRetry(string path)
    {
        for (int attempt = 0; attempt < 3; attempt++)
            try
            {
                return VfsShared.ReadAllTextShared(path);
            }
            catch (IOException)
            {
                if (attempt == 2)
                    throw;
                Thread.Sleep(50);
            }
        return string.Empty;
    }

    #endregion
}
