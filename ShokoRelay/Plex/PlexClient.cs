using System.Text.Json;

namespace ShokoRelay.Plex;

/// <summary>HTTP client wrapper that communicates with one or more Plex servers.</summary>
/// <param name="httpClient">HTTP client.</param>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="logger">Logger instance.</param>
public partial class PlexClient(HttpClient httpClient, ConfigProvider configProvider, ILogger<PlexClient> logger)
{
    #region Setup & Properties

    private string Token => configProvider.GetPlexToken();
    private string ClientIdentifier => configProvider.GetPlexClientIdentifier();

    /// <summary>True when at least one linked account has a token and at least one library target has been discovered.</summary>
    public bool IsEnabled => configProvider.GetAllPlexAccounts().Any(static account => !string.IsNullOrWhiteSpace(account.Token)) && GetConfiguredTargets().Count > 0;

    /// <summary>Cached array of prioritized Shoko-to-Plex path mappings.</summary>
    private (string Source, string Target)[] _shokoToPlexMappings = [];

    /// <summary>Cached array of prioritized Plex-to-Shoko path mappings.</summary>
    private (string Source, string Target)[] _plexToShokoMappings = [];

    /// <summary>Reference to the last cached raw path mappings dictionary used to detect configuration changes.</summary>
    private Dictionary<string, string>? _lastCachedMappings;

    /// <summary>Exclusive lock used to ensure thread-safe path mapping cache compilation.</summary>
    private readonly Lock _mappingLock = new();

    /// <summary>Cached list of compiled library targets.</summary>
    private List<PlexLibraryTarget> _cachedTargets = [];

    /// <summary>Reference to the last evaluated discovered libraries list used for cache invalidation.</summary>
    private IReadOnlyList<PlexAvailableLibrary>? _lastDiscoveredLibraries;

    /// <summary>Reference to the last evaluated custom Plex URL used for cache invalidation.</summary>
    private string? _lastConfiguredPlexUrl;

    /// <summary>Exclusive lock used to ensure thread-safe library target cache compilation.</summary>
    private readonly Lock _targetsLock = new();

    #endregion

    #region Request Construction

    /// <summary>Create an HttpRequestMessage pre-configured with Plex authentication headers for a specific library target.</summary>
    /// <param name="method">HTTP method.</param>
    /// <param name="path">Relative API path.</param>
    /// <param name="target">The target Plex library providing server URL and default account token.</param>
    /// <param name="plexUserToken">Optional per-user token override.</param>
    /// <returns>A configured HttpRequestMessage.</returns>
    public HttpRequestMessage CreateRequest(HttpMethod method, string path, PlexLibraryTarget target, string? plexUserToken = null) =>
        CreateRequest(method, path, target?.ServerUrl, !string.IsNullOrWhiteSpace(plexUserToken) ? plexUserToken : target?.AccessToken);

    /// <summary>Create an HttpRequestMessage pre-configured with Plex authentication headers.</summary>
    /// <param name="method">HTTP method.</param>
    /// <param name="path">Relative API path.</param>
    /// <param name="baseServerUrl">The base URL of the Plex server.</param>
    /// <param name="plexUserToken">Optional per-user token override.</param>
    /// <returns>A configured HttpRequestMessage.</returns>
    public HttpRequestMessage CreateRequest(HttpMethod method, string path, string? baseServerUrl = null, string? plexUserToken = null)
    {
        if (string.IsNullOrWhiteSpace(baseServerUrl))
            throw new ArgumentException("Base server URL must be supplied", nameof(baseServerUrl));
        var request = new HttpRequestMessage(method, new Uri(new Uri(baseServerUrl.TrimEnd('/')), path));
        request.Headers.TryAddWithoutValidation("X-Plex-Token", !string.IsNullOrWhiteSpace(plexUserToken) ? plexUserToken : Token);
        if (!string.IsNullOrWhiteSpace(ClientIdentifier))
            request.Headers.TryAddWithoutValidation("X-Plex-Client-Identifier", ClientIdentifier);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        return request;
    }

    /// <summary>Sends an HTTP request to the Plex server.</summary>
    /// <param name="request">The configured request message.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The HTTP response message.</returns>
    public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken = default) => httpClient.SendAsync(request, cancellationToken);

    /// <summary>Executes a Plex API command request and logs failures with truncated response diagnostics.</summary>
    /// <param name="method">HTTP method.</param>
    /// <param name="path">Relative Plex API path.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="actionName">Human-readable action label used in log messages.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><c>true</c> if the request returned a success status code; otherwise, <c>false</c>.</returns>
    public async Task<bool> SendActionAsync(HttpMethod method, string path, PlexLibraryTarget target, string actionName, CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = CreateRequest(method, path, target);
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                logger.LogDebug("PlexClient: {Action} succeeded on {ServerName}", actionName, target.ServerName);
                return true;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            logger.LogWarning(
                "PlexClient: {Action} failed with status {StatusCode} on {ServerUrl}/{SectionId} -> Response {Response}",
                actionName,
                response.StatusCode,
                target.ServerUrl,
                target.SectionId,
                body?.Length > 1024 ? body[..1024] + "..." : body
            );
        }
        catch (Exception exception) when (IsNetworkOrTimeoutError(exception, cancellationToken))
        {
            logger.LogWarning("PlexClient: {Action} failed on {ServerUrl}:{SectionId} -> {Message}", actionName, target.ServerUrl, target.SectionId, FormatNetworkError(exception));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "PlexClient: {Action} failed for {ServerUrl}:{SectionId}", actionName, target.ServerUrl, target.SectionId);
        }

        return false;
    }

    /// <summary>Determines whether an exception represents an HTTP connectivity failure or timeout rather than caller-requested cancellation.</summary>
    /// <param name="exception">The exception to inspect.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns><c>true</c> if the exception is a network failure or HTTP timeout; otherwise, <c>false</c>.</returns>
    public static bool IsNetworkOrTimeoutError(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException || (exception is TaskCanceledException or TimeoutException && !cancellationToken.IsCancellationRequested);

    /// <summary>Formats a network or timeout exception into a concise single-line message without stack traces.</summary>
    /// <param name="exception">The caught exception.</param>
    /// <param name="targetName">Human-readable name of the target server for timeout messages.</param>
    /// <returns>A concise human-readable error description.</returns>
    public static string FormatNetworkError(Exception exception, string targetName = "Plex server") =>
        exception is TaskCanceledException or TimeoutException ? $"Request timed out ({targetName} unreachable)."
        : exception.InnerException is { Message: { Length: > 0 } inner } && exception.Message.Contains("inner exception", StringComparison.OrdinalIgnoreCase) ? inner
        : exception.Message;

    #endregion

    #region Target Discovery

    /// <summary>Returns a list of library targets across all linked accounts, caching the compiled list to prevent redundant allocations.</summary>
    /// <returns>A read-only list of configured library targets.</returns>
    public IReadOnlyList<PlexLibraryTarget> GetConfiguredTargets()
    {
        var accounts = configProvider.GetAllPlexAccounts();
        var customUrl = Settings.Advanced.PlexServerUrl;
        lock (_targetsLock)
        {
            if (_lastDiscoveredLibraries == null || _lastConfiguredPlexUrl != customUrl || !TargetsMatchAccounts(accounts))
            {
                _lastConfiguredPlexUrl = customUrl;
                string? trimmedUrl = !string.IsNullOrWhiteSpace(customUrl) ? customUrl.Trim().TrimEnd('/') : null;
                var compiled = new List<PlexLibraryTarget>();
                var librariesSnapshot = new List<PlexAvailableLibrary>();

                foreach (var account in accounts)
                foreach (var library in account.Libraries)
                {
                    librariesSnapshot.Add(library);
                    compiled.Add(
                        new PlexLibraryTarget
                        {
                            SectionId = library.Id,
                            Title = library.Title,
                            Type = library.Type ?? string.Empty,
                            Agent = library.Agent,
                            Uuid = library.Uuid,
                            ServerId = library.ServerId,
                            ServerName = library.ServerName,
                            ServerUrl = trimmedUrl ?? library.ServerUrl ?? string.Empty,
                            LibraryType = (library.Type ?? "").ToLowerInvariant() switch
                            {
                                "movie" => PlexLibraryType.Movie,
                                "artist" => PlexLibraryType.Music,
                                "photo" => PlexLibraryType.Photo,
                                _ => PlexLibraryType.Show,
                            },
                            Locations = library.Locations ?? [],
                            AccountId = account.Id,
                            AccountName = account.AdminUsername ?? string.Empty,
                            IsPrimaryAccount = account.IsPrimary,
                            AccessToken = account.Token ?? string.Empty,
                        }
                    );
                }

                _lastDiscoveredLibraries = librariesSnapshot;
                _cachedTargets = compiled;
            }
            return _cachedTargets;
        }
    }

    /// <summary>Checks whether the currently cached library target list still matches the active linked accounts.</summary>
    /// <param name="accounts">Current linked accounts.</param>
    /// <returns><c>true</c> if the cached targets reflect all account tokens and libraries; otherwise, <c>false</c>.</returns>
    private bool TargetsMatchAccounts(List<ConfigProvider.PlexAccountInfoEntry> accounts)
    {
        var expectedCount = accounts.Sum(static account => account.Libraries.Count);
        if (_cachedTargets.Count != expectedCount)
            return false;

        int index = 0;
        foreach (var account in accounts)
        foreach (var library in account.Libraries)
        {
            var cached = _cachedTargets[index++];
            if (
                cached.SectionId != library.Id
                || !string.Equals(cached.ServerId, library.ServerId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(cached.AccessToken, account.Token, StringComparison.Ordinal)
                || !string.Equals(cached.AccountName, account.AdminUsername, StringComparison.Ordinal)
            )
                return false;
        }

        return true;
    }

    /// <summary>Queries all linked Plex servers to locate a library section by title as a fallback when no Shoko Relay agent match exists.</summary>
    /// <param name="libraryName">The Plex library title to find.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A <see cref="PlexLibraryTarget"/> for the matched library, or <c>null</c> if not found.</returns>
    public async Task<PlexLibraryTarget?> GetFallbackLibraryTargetAsync(string libraryName, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(libraryName))
            return null;

        string? customUrl = !string.IsNullOrWhiteSpace(Settings.Advanced.PlexServerUrl) ? Settings.Advanced.PlexServerUrl.Trim().TrimEnd('/') : null;
        var candidates = configProvider
            .GetAllPlexAccounts()
            .SelectMany(account =>
                (
                    account.Servers.Count > 0 ? account.Servers
                    : customUrl != null ? [new PlexAvailableServer { Name = "Plex Server", PreferredUri = customUrl }]
                    : []
                ).Select(server => (Account: account, Server: server, Uri: customUrl ?? server.PreferredUri))
            )
            .Where(static candidate => !string.IsNullOrWhiteSpace(candidate.Uri))
            .ToList();

        foreach (var (account, server, preferredUri) in candidates)
        {
            string content;
            try
            {
                using var request = CreateRequest(HttpMethod.Get, "/library/sections", preferredUri, account.Token);
                using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    continue;

                content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsNetworkOrTimeoutError(exception, cancellationToken))
            {
                logger.LogWarning("PlexClient: Failed to query fallback library '{LibraryName}' -> {Message}", libraryName, FormatNetworkError(exception));
                continue;
            }

            try
            {
                using var jsonDocument = JsonDocument.Parse(content);
                if (!jsonDocument.RootElement.TryGetProperty("MediaContainer", out var metadataClient) || !metadataClient.TryGetProperty("Directory", out var directories))
                    continue;

                foreach (var directory in directories.EnumerateArray())
                    if (directory.TryGetProperty("title", out var titleProp) && string.Equals(titleProp.GetString(), libraryName, StringComparison.OrdinalIgnoreCase))
                    {
                        int id = directory.TryGetProperty("key", out var keyProp) && int.TryParse(keyProp.GetString(), out int parsedKey) ? parsedKey : 0;
                        if (id == 0)
                            continue;

                        string type = directory.TryGetProperty("type", out var typeProp) ? typeProp.GetString() ?? "" : "";
                        var locations = new List<string>();
                        if (directory.TryGetProperty("Location", out var locationEntries))
                            foreach (var location in locationEntries.EnumerateArray())
                                if (location.TryGetProperty("path", out var pathProp) && pathProp.GetString() is { } pathValue)
                                    locations.Add(pathValue);

                        return new PlexLibraryTarget
                        {
                            SectionId = id,
                            Title = titleProp.GetString() ?? libraryName,
                            Type = type,
                            Uuid = directory.TryGetProperty("uuid", out var uuidProp) ? uuidProp.GetString() ?? "" : "",
                            ServerId = server.Id,
                            ServerName = server.Name,
                            ServerUrl = preferredUri ?? string.Empty,
                            LibraryType = type.Equals("movie", StringComparison.OrdinalIgnoreCase) ? PlexLibraryType.Movie : PlexLibraryType.Show,
                            Locations = locations,
                            AccountId = account.Id,
                            AccountName = account.AdminUsername,
                            IsPrimaryAccount = account.IsPrimary,
                            AccessToken = account.Token,
                        };
                    }
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "PlexClient: Failed to parse sections for fallback library target '{LibraryName}'", libraryName);
            }
        }

        return null;
    }

    #endregion

    #region Path Mapping

    /// <summary>Map a Shoko path to the Plex path using configured mappings.</summary>
    /// <param name="path">Input Shoko path.</param>
    /// <returns>The mapped Plex path.</returns>
    public string MapShokoPathToPlexPath(string path) => MapPath(path, true);

    /// <summary>Reverse-map a Plex path back to Shoko.</summary>
    /// <param name="path">Input Plex path.</param>
    /// <returns>The original Shoko path.</returns>
    public string MapPlexPathToShokoPath(string path) => MapPath(path, false);

    /// <summary>Internal core for mapping paths between Shoko and Plex using cached, prioritized mappings.</summary>
    /// <param name="path">The absolute or relative path string to translate.</param>
    /// <param name="shokoToPlex">True if mapping from Shoko-to-Plex; false for Plex-to-Shoko.</param>
    /// <returns>The mapped/translated path string.</returns>
    private string MapPath(string path, bool shokoToPlex)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;

        var currentMappings = Settings.Advanced.PathMappings;
        if (currentMappings == null || currentMappings.Count == 0)
            return path;

        (string Source, string Target)[] list;
        lock (_mappingLock)
        {
            if (!ReferenceEquals(_lastCachedMappings, currentMappings))
            {
                var pairs = currentMappings.Select(mapping => new { Shoko = PlexHelper.NormalizePathForPlex(mapping.Key), Plex = PlexHelper.NormalizePathForPlex(mapping.Value) }).ToList();
                _shokoToPlexMappings = [.. pairs.Select(pair => (pair.Shoko, pair.Plex)).OrderByDescending(pair => pair.Shoko.Length)];
                _plexToShokoMappings = [.. pairs.Select(pair => (pair.Plex, pair.Shoko)).OrderByDescending(pair => pair.Plex.Length)];
                _lastCachedMappings = currentMappings;
            }
            list = shokoToPlex ? _shokoToPlexMappings : _plexToShokoMappings;
        }

        if (list.Length == 0)
            return path;

        string inputPath = PlexHelper.NormalizePathForPlex(path);
        var (matchSource, matchTarget) = list.FirstOrDefault(pair =>
            !string.IsNullOrEmpty(pair.Source)
            && (inputPath.Equals(pair.Source, StringComparison.OrdinalIgnoreCase) || inputPath.StartsWith(pair.Source.EndsWith('/') ? pair.Source : pair.Source + "/", StringComparison.OrdinalIgnoreCase))
        );
        if (matchSource == null)
            return path;

        string remainder = inputPath.Length > matchSource.Length ? inputPath[matchSource.Length..].TrimStart('/') : "";
        string result = string.IsNullOrEmpty(remainder) ? matchTarget : $"{matchTarget.TrimEnd('/')}/{remainder}";

        return shokoToPlex ? result : result.Replace('/', Path.DirectorySeparatorChar);
    }

    #endregion
}
