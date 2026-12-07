using System.Collections;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text;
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
            .Select(prop => (prop.Name, Order: prop.MetadataToken))
            .ToDictionary(entry => entry.Name, entry => entry.Order, StringComparer.OrdinalIgnoreCase);

        foreach (var jsonProperty in typeInfo.Properties)
            if (declarationOrder.TryGetValue(jsonProperty.Name, out int order))
                jsonProperty.Order = order;
    }

    /// <summary>Pre-cached array of overridable configuration properties to eliminate reflection overhead on requests.</summary>
    private static readonly PropertyInfo[] s_overridableProps =
    [
        .. typeof(RelayConfig)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(prop => prop.CanWrite && prop.PropertyType != typeof(AdvancedConfig) && prop.PropertyType != typeof(AutomationConfig) && prop.PropertyType != typeof(PlaybackConfig)),
    ];

    /// <summary>Case-insensitive lookup set of overridable provider property names for fast query-parameter detection.</summary>
    private static readonly HashSet<string> s_overridablePropNames = new(s_overridableProps.Select(prop => prop.Name), StringComparer.OrdinalIgnoreCase);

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

    /// <summary>Cached list of extra Plex user entries parsed from settings.</summary>
    private List<(string Name, string? Pin)>? _cachedExtraUsers;

    /// <summary>Cached list of Shoko-to-Plex user mappings parsed from settings.</summary>
    private List<AdvancedUserMappingEntry>? _cachedAdvancedUserMappings;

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
        void HandleEvent(object sender, FileSystemEventArgs eventArgs)
        {
            if (shouldHandle())
                onChanged();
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
            _cachedExtraUsers = null;
            _cachedAdvancedUserMappings = null;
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

    #region Sanitization

    /// <summary>Convert any JsonElement trees within <paramref name="objectValue"/> into plain CLR values.</summary>
    /// <param name="objectValue">The JSON element or object to sanitize.</param>
    /// <returns>A sanitized object containing only plain CLR types.</returns>
    public object SanitizeConfigObject(object objectValue) =>
        objectValue switch
        {
            JsonElement jsonElement => SanitizeConfigElement(jsonElement),
            null => null!,
            _ => SanitizeConfigObject(JsonSerializer.Deserialize<object>(JsonSerializer.Serialize(objectValue, s_options), s_options)!),
        };

    /// <summary>Recursively converts a <see cref="JsonElement"/> into plain primitive or dictionary types.</summary>
    /// <param name="element">The JSON element to convert.</param>
    /// <returns>A converted object containing standard CLR types.</returns>
    private object SanitizeConfigElement(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.String => element.GetString()!,
            JsonValueKind.Number => element.TryGetInt32(out var intValue) ? intValue
            : element.TryGetInt64(out var longValue) ? longValue
            : element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Object => element.EnumerateObject().ToDictionary(property => property.Name, property => SanitizeConfigObject(property.Value)),
            JsonValueKind.Array => element.EnumerateArray().Select(item => SanitizeConfigObject(item)).ToList(),
            _ => null!,
        };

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

        var dict = JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(settings, s_options))!;
        dict["PlexLibrary"] = new
        {
            HasToken = !string.IsNullOrWhiteSpace(GetPlexToken()),
            ClientIdentifier = GetPlexClientIdentifier(),
            DiscoveredServers = GetPlexDiscoveredServers(),
            DiscoveredLibraries = GetPlexDiscoveredLibraries(),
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

        var validationResults = new List<ValidationResult>();
        bool isValid =
            Validator.TryValidateObject(settings, new ValidationContext(settings), validationResults, true)
            && Validator.TryValidateObject(settings.Automation, new ValidationContext(settings.Automation), validationResults, true)
            && Validator.TryValidateObject(settings.Playback, new ValidationContext(settings.Playback), validationResults, true)
            && Validator.TryValidateObject(settings.Advanced, new ValidationContext(settings.Advanced), validationResults, true);
        if (!isValid)
            throw new ArgumentException($"Config validation failed: {string.Join("; ", validationResults.Select(result => result.ErrorMessage).Where(message => !string.IsNullOrWhiteSpace(message)))}");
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
            _cachedExtraUsers = null; // Clear the cached extra users so they are re-parsed on the next sync after settings changes
            _cachedAdvancedUserMappings = null;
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

        var request = httpContext.Request;

        // Inspect standard proxy headers to accurately detect HTTPS scheme and external hostname
        var scheme = request.Headers["X-Forwarded-Proto"].FirstOrDefault()?.Split(',')[0].Trim();
        if (string.IsNullOrEmpty(scheme) || (!scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && !scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            scheme = request.IsHttps ? "https" : request.Scheme;

        var rawHost = request.Headers["X-Forwarded-Host"].FirstOrDefault()?.Split(',')[0].Trim();
        var host = !string.IsNullOrEmpty(rawHost) && TextHelper.ForwardedHostRegex().IsMatch(rawHost) ? rawHost : request.Host.ToString();
        return $"{scheme}://{host}{request.PathBase}".TrimEnd('/');
    }

    /// <summary>Returns a snapshot of cached per-agent <c>/options/</c> override strings keyed by sanitized Plex agent scheme.</summary>
    /// <returns>A case-insensitive read-only dictionary of agent schemes to raw override strings.</returns>
    public IReadOnlyDictionary<string, string> GetAgentOverrides() => new Dictionary<string, string>(_agentOverrides, StringComparer.OrdinalIgnoreCase);

    /// <summary>Loads previously recorded per-agent <c>/options/</c> override strings from the cache directory.</summary>
    private void LoadAgentOverrides()
    {
        if (!File.Exists(_agentOverridesPath))
            return;

        try
        {
            if (JsonSerializer.Deserialize<Dictionary<string, string>>(ReadFileWithRetry(_agentOverridesPath), s_options) is { } loaded)
                foreach (var (agentScheme, rawOverrides) in loaded)
                    if (!string.IsNullOrWhiteSpace(agentScheme) && !string.IsNullOrWhiteSpace(rawOverrides))
                        _agentOverrides[agentScheme] = rawOverrides;
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Config: Failed to load agent overrides cache from {FilePath}", _agentOverridesPath);
        }
    }

    /// <summary>Resolves and caches both the effective <see cref="RelayConfig"/> and optional <c>CustomName</c> suffix for the active HTTP request.</summary>
    /// <returns>A tuple containing the effective configuration and raw custom provider suffix (or <c>null</c> on non-options routes).</returns>
    private (RelayConfig Settings, string? CustomName) ResolveEffectiveContext()
    {
        var settings = GetSettings();
        var httpContext = _httpContextAccessor?.HttpContext;
        if (httpContext == null)
            return (settings, null);

        // Synchronize access to HttpContext.Items and Request metadata across parallel worker threads
        lock (httpContext.Items)
        {
            if (httpContext.Items.TryGetValue("EffectiveRelayContext", out var cached) && cached is ValueTuple<RelayConfig, string?> cachedContext)
                return cachedContext;

            string? overridePath;
            bool hasRouteOverrides;
            string? requestPath;
            try
            {
                requestPath = httpContext.Request.Path.Value;
                overridePath = httpContext.Request.RouteValues["overrides"]?.ToString();
                hasRouteOverrides = !string.IsNullOrWhiteSpace(overridePath);
                if (!hasRouteOverrides && httpContext.Request.Method != HttpMethods.Get)
                {
                    var defaultContext = (settings, (string?)null);
                    httpContext.Items["EffectiveRelayContext"] = defaultContext;
                    return defaultContext;
                }
            }
            catch (ObjectDisposedException)
            {
                return (settings, null);
            }

            string? customName = null;
            string? agentScheme = null;
            if (hasRouteOverrides)
            {
                bool isMovie = IsMovieRequestPath(requestPath);
                if (!_routeSchemeCache.TryGetValue((isMovie, overridePath!), out var routeInfo))
                {
                    if (_routeSchemeCache.Count >= 64)
                        _routeSchemeCache.Clear();

                    var parsedRoute = ParseOverridePairs(overridePath);
                    string resolvedCustomName = parsedRoute.TryGetValue("CustomName", out var configuredName) ? configuredName : "options";
                    routeInfo = (FormatAgentScheme(isMovie, resolvedCustomName), resolvedCustomName);
                    _routeSchemeCache[(isMovie, overridePath!)] = routeInfo;
                }

                (agentScheme, customName) = routeInfo;
                RecordAgentOverrides(agentScheme, overridePath!);
            }

            // Extract from Query String only when an overridable key is present, reusing cached agent configs on standard Plex requests
            bool hasOverridableQuery = false;
            if (httpContext.Request.Query.Count > 0)
                foreach (var queryParam in httpContext.Request.Query)
                    if (s_overridablePropNames.Contains(queryParam.Key))
                    {
                        hasOverridableQuery = true;
                        break;
                    }

            RelayConfig effectiveSettings;
            if (!hasOverridableQuery)
                effectiveSettings = agentScheme != null ? GetSettingsForAgent(agentScheme) : settings;
            else
            {
                var overrides = ParseOverridePairs(overridePath);
                foreach (var queryParam in httpContext.Request.Query)
                    overrides[queryParam.Key] = queryParam.Value.ToString();
                effectiveSettings = ApplyOverrides(settings, overrides);
            }

            var effectiveContext = (effectiveSettings, customName);
            httpContext.Items["EffectiveRelayContext"] = effectiveContext;
            return effectiveContext;
        }
    }

    /// <summary>Returns the <see cref="RelayConfig"/> for a specific Plex agent scheme, applying any recorded <c>/options/</c> overrides on top of global settings.</summary>
    /// <param name="agentScheme">The Plex library target's agent identifier.</param>
    /// <returns>A <see cref="RelayConfig"/> with any matching overrides applied, or global settings when none exist.</returns>
    private RelayConfig GetSettingsForAgent(string? agentScheme)
    {
        var baseSettings = GetSettings();
        if (string.IsNullOrWhiteSpace(agentScheme) || !_agentOverrides.TryGetValue(agentScheme, out var rawOverrides))
            return baseSettings;

        if (_parsedAgentConfigs.TryGetValue(agentScheme, out var cached) && ReferenceEquals(cached.BaseConfig, baseSettings) && string.Equals(cached.RawOverrides, rawOverrides, StringComparison.Ordinal))
            return cached.EffectiveConfig;

        var effective = ApplyOverrides(baseSettings, ParseOverridePairs(rawOverrides));
        _parsedAgentConfigs[agentScheme] = (baseSettings, rawOverrides, effective);
        return effective;
    }

    /// <summary>Formats a Plex metadata provider identifier scheme with an optional custom <c>/options/</c> suffix.</summary>
    /// <param name="isMovie">Whether the target route is a movie provider route.</param>
    /// <param name="rawCustomName">The raw custom suffix, or <c>null</c> for non-options routes.</param>
    /// <returns>The formatted Plex agent scheme identifier.</returns>
    private static string FormatAgentScheme(bool isMovie, string? rawCustomName)
    {
        string baseScheme = isMovie ? ShokoRelayConstants.MovieAgentScheme : ShokoRelayConstants.AgentScheme;
        return rawCustomName != null ? $"{baseScheme}.{SanitizeCustomName(rawCustomName, isMovie)}" : baseScheme;
    }

    /// <summary>Sanitizes a custom provider suffix to an RFC 3986-safe lowercase scheme segment, defaulting to <c>options</c> when empty or colliding with the movie scheme.</summary>
    /// <param name="rawName">The raw custom suffix value.</param>
    /// <param name="isMovie">Whether the target route is a movie provider route.</param>
    /// <returns>A sanitized lowercase suffix segment.</returns>
    private static string SanitizeCustomName(string? rawName, bool isMovie)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return "options";

        var builder = new StringBuilder(rawName.Length);
        foreach (char character in rawName.Trim().ToLowerInvariant())
            if (char.IsAsciiLetterOrDigit(character))
                builder.Append(character);
            else if (character is '-' or '_' or ' ' && builder.Length > 0 && builder[^1] != '-')
                builder.Append('-');

        string sanitized = builder.ToString().Trim('-');
        return sanitized.Length == 0 || (!isMovie && string.Equals(sanitized, "movie", StringComparison.Ordinal)) ? "options" : sanitized;
    }

    /// <summary>Parses semicolon-delimited <c>Key=Value</c> pairs from a route override segment.</summary>
    /// <param name="overridePath">The raw <c>{overrides}</c> path segment.</param>
    /// <returns>A case-insensitive dictionary of parsed override values.</returns>
    private static Dictionary<string, string> ParseOverridePairs(string? overridePath)
    {
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(overridePath))
            foreach (var pair in overridePath.Split(';', StringSplitOptions.RemoveEmptyEntries))
                if (pair.Split('=', 2) is { Length: 2 } pairTokens)
                    overrides[pairTokens[0].Trim()] = TextHelper.UnescapeUnicode(pairTokens[1].Trim());
        return overrides;
    }

    /// <summary>Records and persists the raw <c>/options/</c> string for a custom agent scheme when new or changed.</summary>
    /// <param name="agentScheme">The sanitized Plex agent scheme identifier.</param>
    /// <param name="rawOverrides">The raw route override segment.</param>
    private void RecordAgentOverrides(string agentScheme, string rawOverrides)
    {
        if (_agentOverrides.TryGetValue(agentScheme, out var existing) && string.Equals(existing, rawOverrides, StringComparison.Ordinal))
            return;

        lock (_agentOverridesLock)
        {
            if (_agentOverrides.TryGetValue(agentScheme, out existing) && string.Equals(existing, rawOverrides, StringComparison.Ordinal))
                return;

            _agentOverrides[agentScheme] = rawOverrides;
            _parsedAgentConfigs.TryRemove(agentScheme, out _);
            try
            {
                VfsShared.WriteTextAtomic(_agentOverridesPath, JsonSerializer.Serialize(_agentOverrides, s_options));
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "Config: Failed to persist agent overrides cache to {FilePath}", _agentOverridesPath);
            }
        }
    }

    /// <summary>Clones <paramref name="baseSettings"/> and applies matching provider overrides, returning <paramref name="baseSettings"/> unchanged when no overrides apply.</summary>
    /// <param name="baseSettings">The global configuration baseline.</param>
    /// <param name="overrides">Parsed key-value overrides.</param>
    /// <returns>The effective <see cref="RelayConfig"/>.</returns>
    private static RelayConfig ApplyOverrides(RelayConfig baseSettings, IReadOnlyDictionary<string, string> overrides)
    {
        if (overrides.Count == 0 || !s_overridableProps.Any(prop => overrides.ContainsKey(prop.Name)))
            return baseSettings;

        var cloned = JsonSerializer.Deserialize<RelayConfig>(JsonSerializer.Serialize(baseSettings, s_options), s_options)!;
        foreach (var prop in s_overridableProps)
            if (overrides.TryGetValue(prop.Name, out var rawValue) && !string.IsNullOrWhiteSpace(rawValue))
                try
                {
                    if (prop.PropertyType == typeof(string))
                        prop.SetValue(cloned, rawValue);
                    else if (prop.PropertyType == typeof(bool))
                        prop.SetValue(cloned, string.Equals(rawValue, "1") || string.Equals(rawValue, "true", StringComparison.OrdinalIgnoreCase));
                    else if (prop.PropertyType.IsEnum)
                        prop.SetValue(cloned, Enum.Parse(prop.PropertyType, rawValue, true));
                }
                catch
                { /* Ignore invalid override values */
                }

        return cloned;
    }

    #endregion

    #region Normalize & Validate

    /// <summary>Applies default values to string properties on an object hierarchy where [DefaultValue] attributes exist.</summary>
    /// <param name="objectValue">The object to apply default values to.</param>
    private static void ApplyDefaultValues(object objectValue)
    {
        foreach (var prop in objectValue.GetType().GetProperties().Where(prop => prop.CanRead && prop.CanWrite))
        {
            if (prop.PropertyType == typeof(string) && string.IsNullOrWhiteSpace(prop.GetValue(objectValue) as string) && prop.GetCustomAttribute<DefaultValueAttribute>() is { } defaultAttr)
                prop.SetValue(objectValue, defaultAttr.Value);
            else if (prop.PropertyType.IsClass && prop.PropertyType != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(prop.PropertyType) && prop.GetValue(objectValue) is { } nestedObject)
                ApplyDefaultValues(nestedObject);
        }
    }

    /// <summary>Ensures the standard VFS root and the Movie VFS root do not collide.</summary>
    /// <param name="settings">The relay configuration instance to normalize.</param>
    private static void NormalizeVfsRoots(RelayConfig settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.Advanced.VfsRootPath) && string.Equals(settings.Advanced.VfsRootPath.Trim(), settings.Advanced.MovieVfsRootPath?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            settings.Advanced.MovieVfsRootPath = ShokoRelayConstants.FolderMoviesDefault;
            if (string.Equals(settings.Advanced.VfsRootPath.Trim(), settings.Advanced.MovieVfsRootPath, StringComparison.OrdinalIgnoreCase))
                settings.Advanced.MovieVfsRootPath = "!ShokoRelayMovieVFS_Fallback";
        }
    }

    /// <summary>Normalizes path mapping keys and values to ensure consistent cross-platform separator formatting.</summary>
    /// <param name="settings">The relay configuration instance to update.</param>
    private static void NormalizePathMappings(RelayConfig settings)
    {
        if (settings.Advanced.PathMappings.Count == 0)
            return;

        var mapped = settings
            .Advanced.PathMappings.Where(mappingPair => !string.IsNullOrWhiteSpace(mappingPair.Key) && !string.IsNullOrWhiteSpace(mappingPair.Value))
            .Select(mappingPair =>
            {
                string normKey = VfsShared.NormalizeSeparators(mappingPair.Key).Trim();
                string key = normKey;
                try
                {
                    string fullKey = Path.IsPathRooted(normKey) ? Path.GetFullPath(normKey) : normKey;
                    string? pathRoot = Path.GetPathRoot(fullKey);
                    key = !string.IsNullOrEmpty(pathRoot) && string.Equals(fullKey, pathRoot, VfsShared.PathComparison) ? fullKey : fullKey.TrimEnd(Path.DirectorySeparatorChar);
                }
                catch { }

                string value =
                    (PlexHelper.NormalizePathForPlex(mappingPair.Value.Trim()) is var plexPath && !plexPath.StartsWith('/') && !plexPath.Contains(':') && !plexPath.StartsWith("//", StringComparison.Ordinal))
                        ? "/" + plexPath
                        : plexPath;
                return (Key: key, Value: value);
            })
            .Where(mapping => !string.IsNullOrEmpty(mapping.Key) && !string.IsNullOrEmpty(mapping.Value));

        // Deduplicate keys before dictionary creation to prevent ArgumentException if duplicate paths were entered
        settings.Advanced.PathMappings = mapped.DistinctBy(mapping => mapping.Key, VfsShared.PathComparer).ToDictionary(mapping => mapping.Key, mapping => mapping.Value, VfsShared.PathComparer);
    }

    /// <summary>Normalizes custom hardlinked VFS base paths keyed by managed folder name, seeding a template entry when empty.</summary>
    /// <param name="settings">The relay configuration instance to update.</param>
    /// <param name="logger">Optional logger for warning on invalid non-rooted paths.</param>
    private static void NormalizeHardlinkedVfsPaths(RelayConfig settings, ILogger? logger = null)
    {
        var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        PopulateNormalizedMappings(settings.Advanced.HardlinkedVfsPath, normalized, "ManagedFolderName", (folderName, rawPath) =>
        {
            string trimmedPath = VfsShared.NormalizeSeparators(rawPath).Trim();
            try
            {
                if (!Path.IsPathRooted(trimmedPath))
                {
                    logger?.LogWarning("Config: Ignoring non-rooted HardlinkedVfsPath '{Path}' for managed folder '{FolderName}'", trimmedPath, folderName);
                    return null;
                }

                return VfsShared.TrimRoot(trimmedPath, fullPath: true);
            }
            catch (Exception exception)
            {
                logger?.LogWarning(exception, "Config: Ignoring invalid HardlinkedVfsPath '{Path}' for managed folder '{FolderName}'", trimmedPath, folderName);
                return null;
            }
        });

        settings.Advanced.HardlinkedVfsPath = normalized;
    }

    /// <summary>Normalizes the configured folder list for scheduled AnimeThemes MP3 generation by trimming and deduplicating entries.</summary>
    /// <param name="settings">The relay configuration instance to update.</param>
    private static void NormalizeAnimeThemesMp3Folders(RelayConfig settings) =>
        settings.Advanced.AnimeThemesMp3Folders = [
            .. (settings.Advanced.AnimeThemesMp3Folders ?? [])
                .Select(entry => (entry ?? string.Empty).Trim())
                .Where(entry => entry.Length > 0)
                .Select(entry => Path.IsPathRooted(entry) ? VfsShared.TrimRoot(entry) ?? entry : VfsShared.NormalizeSeparators(entry).TrimSlashes())
                .Where(entry => entry.Length > 0)
                .Distinct(VfsShared.PathComparer),
        ];

    /// <summary>Normalizes the subtitle language mappings to ensure they are case-insensitive while preserving priority order, seeding a template entry when empty.</summary>
    /// <param name="settings">The relay configuration instance to update.</param>
    private static void NormalizeSubtitleMappings(RelayConfig settings)
    {
        var normalized = new OrderedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        PopulateNormalizedMappings(settings.Advanced.SubtitleLanguageMappings, normalized, "OriginalTag");
        settings.Advanced.SubtitleLanguageMappings = normalized;
    }

    /// <summary>Copies trimmed, non-empty key/value pairs into <paramref name="target"/> and seeds <paramref name="placeholderKey"/> with an empty string when no valid entries exist.</summary>
    /// <param name="source">Source mapping entries to normalize.</param>
    /// <param name="target">Destination case-insensitive dictionary.</param>
    /// <param name="placeholderKey">Template key inserted with an empty value when <paramref name="target"/> is empty.</param>
    /// <param name="transformValue">Optional value validator/transformer returning <c>null</c> to skip invalid entries.</param>
    private static void PopulateNormalizedMappings(
        IEnumerable<KeyValuePair<string, string>>? source,
        IDictionary<string, string> target,
        string placeholderKey,
        Func<string, string, string?>? transformValue = null
    )
    {
        if (source != null)
            foreach (var (rawKey, rawValue) in source)
            {
                string trimmedKey = rawKey?.Trim() ?? string.Empty;
                string trimmedValue = rawValue?.Trim() ?? string.Empty;
                if (trimmedKey.Length == 0 || trimmedValue.Length == 0)
                    continue;

                string? resolvedValue = transformValue != null ? transformValue(trimmedKey, trimmedValue) : trimmedValue;
                if (!string.IsNullOrEmpty(resolvedValue))
                    target.TryAdd(trimmedKey, resolvedValue);
            }

        if (target.Count == 0)
            target[placeholderKey] = string.Empty;
    }

    /// <summary>Normalizes comma-separated and newline-separated settings fields by trimming and removing duplicates.</summary>
    /// <param name="settings">The relay configuration instance to normalize.</param>
    private static void NormalizeCsvFields(RelayConfig settings)
    {
        static string NormalizeList(string? rawInput, char[] separators, string joinWith, StringComparer comparer, Func<string, string>? transform = null) =>
            string.Join(
                joinWith,
                (rawInput ?? "")
                    .Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(item => transform != null ? transform(item) : item)
                    .Where(item => item.Length > 0)
                    .Distinct(comparer)
            );

        settings.Automation.ExtraPlexUsers = NormalizeList(settings.Automation.ExtraPlexUsers, [','], ", ", StringComparer.OrdinalIgnoreCase);
        settings.Automation.AdvancedUserMappings = string.Join(
            "|",
            ParseAdvancedUserMappings(settings.Automation.AdvancedUserMappings)
                .Select(group => string.Join(",", group.PlexUsers.Select(plexEntry => plexEntry.Pin != null ? $"{plexEntry.PlexUser};{plexEntry.Pin}" : plexEntry.PlexUser).Prepend(group.ShokoUser)))
        );

        char[] lineSeparators = ['\r', '\n'];
        settings.Advanced.FolderExclusions = NormalizeList(settings.Advanced.FolderExclusions, lineSeparators, Environment.NewLine, VfsShared.PathComparer, line => line.TrimSlashes());
        settings.Advanced.ManagedFolderExclusions = NormalizeList(settings.Advanced.ManagedFolderExclusions, lineSeparators, Environment.NewLine, StringComparer.OrdinalIgnoreCase);
        settings.Advanced.CollectionExclusions = NormalizeList(settings.Advanced.CollectionExclusions, lineSeparators, Environment.NewLine, StringComparer.OrdinalIgnoreCase);
        settings.TagOverrides = NormalizeList(settings.TagOverrides, lineSeparators, Environment.NewLine, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Recursively scans an object for properties with [Range] attributes and clamps their values accordingly.</summary>
    /// <param name="objectValue">The configuration object to normalize.</param>
    /// <param name="logger">Optional logger instance for trace reporting.</param>
    private static void NormalizeSettings(object objectValue, ILogger? logger = null)
    {
        if (objectValue == null)
            return;
        var type = objectValue.GetType();
        var props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);

        foreach (var prop in props)
        {
            if (!prop.CanRead || !prop.CanWrite)
                continue;

            // Check for the Range attribute
            var range = prop.GetCustomAttribute<RangeAttribute>();
            if (range != null && prop.PropertyType == typeof(int))
            {
                int currentValue = (int)prop.GetValue(objectValue)!;
                int min = Convert.ToInt32(range.Minimum);
                int max = Convert.ToInt32(range.Maximum);

                int clampedValue = Math.Clamp(currentValue, min, max);
                if (currentValue != clampedValue)
                {
                    prop.SetValue(objectValue, clampedValue);
                    logger?.LogTrace("Config: Clamped {Property} from {Original} to {Clamped}", prop.Name, currentValue, clampedValue);
                }
            }
            // Recurse into nested config classes (AutomationConfig, AdvancedConfig, etc.)
            else if (prop.PropertyType.IsClass && prop.PropertyType != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(prop.PropertyType))
            {
                var nestedObject = prop.GetValue(objectValue);
                if (nestedObject != null)
                    NormalizeSettings(nestedObject, logger);
            }
        }
    }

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
