using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace ShokoRelay.Config;

public partial class ConfigProvider
{
    #region Overrides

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
}
