using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;

namespace ShokoRelay.Plex;

#region Data Models

/// <summary>Represents a single connection endpoint for a Plex device.</summary>
/// <param name="Uri">Connection URI.</param>
/// <param name="Local">Local network status.</param>
/// <param name="Relay">Plex Relay status.</param>
public sealed record PlexDeviceConnection(string? Uri, bool Local, bool Relay);

/// <summary>Plex device resource returned by the Plex.tv resources API.</summary>
/// <param name="ClientIdentifier">Device UUID.</param>
/// <param name="Name">Device name.</param>
/// <param name="Provides">Capability list.</param>
/// <param name="AccessToken">Device access token.</param>
/// <param name="HttpsRequired">True if the server requires secure connections.</param>
/// <param name="Connections">Available network connections.</param>
/// <param name="Owned">True if the server is owned by the user; false if it is a shared server.</param>
public sealed record PlexDevice(string? ClientIdentifier, string? Name, string? Provides, string? AccessToken, bool HttpsRequired, List<PlexDeviceConnection>? Connections, bool Owned);

/// <summary>Summary of a Plex server connection.</summary>
/// <param name="Id">Server identifier.</param>
/// <param name="Name">Display name.</param>
/// <param name="PreferredUri">Best connection URL.</param>
/// <param name="HttpsRequired">True if HTTPS is mandatory.</param>
public sealed record PlexServerInfo(string Id, string Name, string? PreferredUri, bool HttpsRequired);

/// <summary>Summary of a Plex library section including physical locations.</summary>
/// <param name="Id">Section ID.</param>
/// <param name="Title">Library title.</param>
/// <param name="Type">Media type.</param>
/// <param name="Agent">Agent ID.</param>
/// <param name="Uuid">Section UUID.</param>
/// <param name="Locations">Root paths.</param>
public sealed record PlexLibraryInfo(int Id, string Title, string Type, string Agent, string Uuid, List<string> Locations);

/// <summary>Record representing a Plex Home user.</summary>
/// <param name="Id">Numeric ID.</param>
/// <param name="Title">Display title.</param>
/// <param name="Username">Actual username.</param>
/// <param name="Uuid">Unique identifier.</param>
public sealed record PlexHomeUser(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("username")] string? Username,
    [property: JsonPropertyName("uuid")] string? Uuid
);

/// <summary>Record representing a user with shared server access from Plex.tv.</summary>
/// <param name="Id">Shared server entry ID.</param>
/// <param name="UserId">Plex user ID.</param>
/// <param name="Username">Plex username.</param>
/// <param name="Email">Plex user email address.</param>
/// <param name="AccessToken">Server-scoped access token for this user.</param>
public sealed record PlexSharedServerUser(string? Id, string? UserId, string? Username, string? Email, string? AccessToken);

/// <summary>Record representing a Plex friend/user from the Plex.tv users list.</summary>
/// <param name="Id">Plex user ID.</param>
/// <param name="Title">Display title.</param>
/// <param name="Username">Actual username.</param>
/// <param name="Email">Email address.</param>
public sealed record PlexFriendUser(string? Id, string? Title, string? Username, string? Email);

#endregion

/// <summary>Handles authentication with Plex.tv, utilizing modern v2 JSON endpoints and legacy XML for user switching.</summary>
/// <param name="httpClient">HTTP client.</param>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="logger">Logger instance.</param>
public class PlexAuth(HttpClient httpClient, ConfigProvider configProvider, ILogger<PlexAuth> logger)
{
    #region Setup

    private const string BaseUrl = "https://plex.tv";
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    #endregion

    #region PIN Operations

    /// <summary>Request a new Plex authentication PIN from the Plex.tv v2 API.</summary>
    /// <param name="strong">Whether to request a high-entropy PIN.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A pin response containing ID and Code.</returns>
    public async Task<PlexPinResponse> CreatePinAsync(bool strong = true, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Post, new Uri($"{BaseUrl}/api/v2/pins{(strong ? "?strong=true" : "")}"));
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync<PlexPinResponse>(response, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("Plex pin response was empty.");
    }

    /// <summary>Construct the URL that the user must visit in order to authenticate the PIN.</summary>
    /// <param name="pinCode">The pin code string.</param>
    /// <param name="productName">Product name to show in Plex.</param>
    /// <param name="forwardUrl">Optional redirection URL.</param>
    /// <returns>An authorization URL.</returns>
    public string BuildAuthUrl(string pinCode, string productName, string? forwardUrl = null) =>
        pinCode.Length <= 4
            ? $"https://plex.tv/link/?pin={Uri.EscapeDataString(pinCode)}"
            : $"https://app.plex.tv/auth#?clientID={Uri.EscapeDataString(configProvider.GetPlexClientIdentifier())}&code={Uri.EscapeDataString(pinCode)}&context%5Bdevice%5D%5Bproduct%5D={Uri.EscapeDataString(productName)}{(string.IsNullOrWhiteSpace(forwardUrl) ? "" : $"&forwardUrl={Uri.EscapeDataString(forwardUrl)}")}";

    /// <summary>Retrieve the status for a specific Plex PIN from the v2 API.</summary>
    /// <param name="pinId">The PIN identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A pin response with current status and optional token.</returns>
    public async Task<PlexPinResponse> GetPinAsync(string pinId, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Get, new Uri($"{BaseUrl}/api/v2/pins/{Uri.EscapeDataString(pinId)}"));
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadJsonAsync<PlexPinResponse>(response, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("Plex pin response was empty.");
    }

    #endregion

    #region Server/Lib Discovery

    /// <summary>Query the Plex.tv v2 resources API for all accessible servers.</summary>
    /// <param name="token">Plex authentication token.</param>
    /// <param name="clientIdentifier">Client identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Tuple of token validity and lists of servers/devices.</returns>
    public async Task<(bool TokenValid, List<PlexServerInfo> Servers, List<PlexDevice> Devices)> GetPlexServerListAsync(string token, string clientIdentifier, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Get, new Uri("https://clients.plex.tv/api/v2/resources?includeHttps=1&includeRelay=1&includeIPv6=1"), token, clientIdentifier);
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return (response.StatusCode is not HttpStatusCode.Unauthorized and not HttpStatusCode.Forbidden, [], []);

        var devices = await ReadJsonAsync<List<PlexDevice>>(response, cancellationToken).ConfigureAwait(false) ?? [];

        var servers = devices
            .Where(device => device.Owned && device.Provides?.Contains("server", StringComparison.OrdinalIgnoreCase) == true)
            .Select(device =>
            {
                var validConnections = device.HttpsRequired ? device.Connections?.Where(connection => connection.Uri?.StartsWith("https", StringComparison.Ordinal) == true) : device.Connections;

                var preferredUri = validConnections
                    ?.OrderByDescending(connection =>
                        (connection.Local && !connection.Relay ? 100 : 0)
                        + (!connection.Relay ? 1 : 0)
                        + (
                            connection.Uri?.StartsWith("https", StringComparison.Ordinal) == true && (connection.Uri.Contains(".plex.direct", StringComparison.OrdinalIgnoreCase) || device.HttpsRequired)
                                ? 10
                                : 0
                        )
                    )
                    .FirstOrDefault()
                    ?.Uri;

                return new PlexServerInfo(device.ClientIdentifier ?? "", device.Name ?? "", preferredUri, device.HttpsRequired);
            })
            .ToList();

        return (true, servers, devices);
    }

    /// <summary>Fetch the list of library sections for a specific Plex server.</summary>
    /// <param name="token">Auth token.</param>
    /// <param name="clientIdentifier">Client ID.</param>
    /// <param name="url">Base server URL.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of library info objects.</returns>
    public async Task<List<PlexLibraryInfo>> GetPlexLibrariesAsync(string token, string clientIdentifier, string url, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Get, new Uri($"{url.TrimEnd('/')}/library/sections"), token, clientIdentifier);
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var wrapper = await ReadJsonAsync<LibrarySectionsResponse>(response, cancellationToken).ConfigureAwait(false);
        return wrapper
            ?.MediaContainer?.Directory?.Select(directory => new PlexLibraryInfo(
                int.TryParse(directory.Key, out int id) ? id : 0,
                directory.Title ?? "",
                directory.Type ?? "",
                directory.Agent ?? "",
                directory.Uuid ?? "",
                directory.Locations?.Select(location => location.Path).ToList() ?? []
            ))
            .Where(library => library.Id > 0)
            .ToList()
            ?? [];
    }

    /// <summary>Discover Shoko-enabled libraries across all accessible Plex servers.</summary>
    /// <param name="token">Admin token.</param>
    /// <param name="clientIdentifier">Client ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="unreachableServers">Optional collection populated with servers that failed all connection attempts.</param>
    /// <returns>Discovery results containing server and library pairs.</returns>
    public async Task<(bool TokenValid, List<PlexServerInfo> Servers, List<(PlexLibraryInfo Library, PlexServerInfo Server)> ShokoLibraries)> DiscoverShokoLibrariesAsync(
        string token,
        string clientIdentifier,
        CancellationToken cancellationToken = default,
        ICollection<PlexServerInfo>? unreachableServers = null
    )
    {
        var (tokenValid, servers, devices) = await GetPlexServerListAsync(token, clientIdentifier, cancellationToken).ConfigureAwait(false);
        var list = new List<(PlexLibraryInfo, PlexServerInfo)>();
        if (tokenValid)
        {
            async Task<bool> TryConnectAsync(string uri, PlexServerInfo server, bool isFallback)
            {
                try
                {
                    // Create a linked token source that cancels after 5 seconds to prevent offline servers from hanging discovery
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

                    var libraries = await GetPlexLibrariesAsync(token, clientIdentifier, uri, timeoutCts.Token).ConfigureAwait(false);
                    var matched = libraries.Where(library => IsShokoAgent(library.Agent)).ToList();
                    foreach (var library in matched)
                        list.Add((library, server with { PreferredUri = uri }));

                    if (matched.Count > 0)
                        logger.LogInformation(
                            "Plex Discovery: Connected to server -> {Name} ... {Uri} (Type: {Type}, Libraries: {Count})",
                            server.Name,
                            uri,
                            isFallback ? "Fallback" : "Preferred",
                            matched.Count
                        );
                    return true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    logger.LogDebug("Plex Discovery: Connection to {Uri} failed for server -> {Name} ... {Error}", uri, server.Name, exception.GetBaseException().Message);
                    return false;
                }
            }

            for (int serverIndex = 0; serverIndex < servers.Count; serverIndex++)
            {
                var server = servers[serverIndex];
                string? customUrl = !string.IsNullOrWhiteSpace(Settings.Advanced.PlexServerUrl) ? Settings.Advanced.PlexServerUrl.Trim().TrimEnd('/') : null;
                var isOk =
                    (!string.IsNullOrEmpty(customUrl) && await TryConnectAsync(customUrl, server with { PreferredUri = customUrl }, false).ConfigureAwait(false))
                    || (!string.IsNullOrEmpty(server.PreferredUri) && await TryConnectAsync(server.PreferredUri, server, false).ConfigureAwait(false));

                // Fallback: If preferred URI failed, try other endpoints
                if (!isOk && devices.FirstOrDefault(device => string.Equals(device.ClientIdentifier, server.Id, StringComparison.OrdinalIgnoreCase)) is { } matchedDevice && matchedDevice.Connections != null)
                {
                    var connections = server.HttpsRequired ? matchedDevice.Connections.Where(connection => connection.Uri?.StartsWith("https", StringComparison.Ordinal) == true) : matchedDevice.Connections;
                    foreach (var connection in connections)
                    {
                        if (string.IsNullOrEmpty(connection.Uri) || string.Equals(connection.Uri, server.PreferredUri, StringComparison.OrdinalIgnoreCase))
                            continue;

                        var workingServer = server with { PreferredUri = connection.Uri };
                        if (await TryConnectAsync(connection.Uri, workingServer, true).ConfigureAwait(false))
                        {
                            servers[serverIndex] = workingServer;
                            isOk = true;
                            break;
                        }
                    }
                }

                if (!isOk)
                {
                    unreachableServers?.Add(server);
                    logger.LogWarning("Plex Discovery: Failed to establish any connection to server -> {Name} ... check for DNS rebinding protection, firewall rules, or docker network isolation", server.Name);
                }
            }
        }
        return (tokenValid, servers, list);
    }

    /// <summary>De-duplicates and converts discovered Plex library and server pairs into stored library entries.</summary>
    /// <param name="pairs">Tuples of Library and Server information.</param>
    /// <param name="accountId">Owning linked Plex account identifier.</param>
    /// <param name="accountName">Owning linked Plex account display name.</param>
    /// <returns>A unique list of available libraries.</returns>
    public static List<PlexAvailableLibrary> CollectDiscoveredLibraries(IEnumerable<(PlexLibraryInfo Library, PlexServerInfo Server)>? pairs, string accountId = "primary", string accountName = "")
    {
        var collected = new List<PlexAvailableLibrary>();
        if (pairs == null)
            return collected;
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (library, server) in pairs)
        {
            var key = !string.IsNullOrWhiteSpace(library.Uuid) ? library.Uuid : $"{server.PreferredUri}::{library.Id}";
            if (!seenKeys.Add(key))
                continue;

            collected.Add(
                new PlexAvailableLibrary
                {
                    Id = library.Id,
                    Title = library.Title,
                    Type = library.Type,
                    Agent = library.Agent,
                    Uuid = !string.IsNullOrWhiteSpace(library.Uuid) ? library.Uuid : key,
                    ServerId = server.Id,
                    ServerName = server.Name,
                    ServerUrl = server.PreferredUri ?? string.Empty,
                    Locations = library.Locations,
                    AccountId = accountId,
                    AccountName = accountName,
                }
            );
        }
        return collected;
    }

    /// <summary>Persists the results of a Plex discovery run into the plugin secrets file for the specified account.</summary>
    /// <param name="configProvider">Configuration provider.</param>
    /// <param name="discovery">The discovery result payload containing servers and libraries.</param>
    /// <param name="accountId">Target account ID (<c>"primary"</c> by default).</param>
    /// <param name="adminName">Optional resolved Plex account username or title.</param>
    public static void PersistDiscoveryResults(
        ConfigProvider configProvider,
        (bool TokenValid, List<PlexServerInfo> Servers, List<(PlexLibraryInfo Library, PlexServerInfo Server)> ShokoLibraries) discovery,
        string accountId = "primary",
        string? adminName = null
    )
    {
        List<PlexAvailableServer>? servers =
            discovery.TokenValid && discovery.Servers?.Count > 0
                ?
                [
                    .. discovery.Servers.Select(static server => new PlexAvailableServer
                    {
                        Id = server.Id,
                        Name = server.Name,
                        PreferredUri = server.PreferredUri ?? string.Empty,
                        HttpsRequired = server.HttpsRequired,
                    }),
                ]
                : null;

        configProvider.UpdatePlexTokenInfo(adminName: adminName, servers: servers, libraries: CollectDiscoveredLibraries(discovery.ShokoLibraries), accountId: accountId);
    }

    #endregion

    #region Home & User Mgmt.

    /// <summary>Retrieve all managed/home users associated with the account via the v2 API.</summary>
    /// <param name="adminToken">Admin authentication token.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of home users.</returns>
    public async Task<List<PlexHomeUser>> GetHomeUsersAsync(string adminToken, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Get, new Uri($"{BaseUrl}/api/v2/home/users"), adminToken);
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var result = await ReadJsonAsync<PlexHomeResponse>(response, cancellationToken).ConfigureAwait(false);
        return result?.Users ?? [];
    }

    /// <summary>Retrieves all shared server entries (regular Plex friends and Home users) for a given server via XML or JSON.</summary>
    /// <param name="serverId">The Plex server machine/client identifier.</param>
    /// <param name="adminToken">The admin Plex authentication token.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of <see cref="PlexSharedServerUser"/> entries.</returns>
    public async Task<List<PlexSharedServerUser>> GetSharedServersAsync(string serverId, string adminToken, CancellationToken cancellationToken = default)
    {
        var users = new List<PlexSharedServerUser>();
        if (string.IsNullOrWhiteSpace(serverId) || string.IsNullOrWhiteSpace(adminToken))
            return users;

        try
        {
            using var request = CreateRequest(HttpMethod.Get, new Uri($"{BaseUrl}/api/servers/{Uri.EscapeDataString(serverId)}/shared_servers"), adminToken, acceptJson: false);
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("PlexAuth: Failed to query Shared Servers for server {ServerId} (HTTP {StatusCode})", serverId, response.StatusCode);
                return users;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(content))
                return users;

            if (content.TrimStart().StartsWith('{') || content.TrimStart().StartsWith('['))
            {
                using var json = JsonDocument.Parse(content);
                var items =
                    json.RootElement.ValueKind == JsonValueKind.Array ? json.RootElement.EnumerateArray()
                    : json.RootElement.TryGetProperty("MediaContainer", out var container) && container.TryGetProperty("SharedServer", out var sharedServers) ? sharedServers.EnumerateArray()
                    : default;
                foreach (var element in items)
                    users.Add(
                        new PlexSharedServerUser(
                            GetJsonString(element, "id"),
                            GetJsonString(element, "userID") ?? GetJsonString(element, "userId"),
                            GetJsonString(element, "username") ?? GetJsonString(element, "name"),
                            GetJsonString(element, "email"),
                            GetJsonString(element, "accessToken")
                        )
                    );
                return users;
            }

            var xmlDocument = new XmlDocument { XmlResolver = null };
            xmlDocument.LoadXml(content);
            var nodes = xmlDocument.SelectNodes("//SharedServer");
            if (nodes == null)
                return users;

            foreach (XmlNode node in nodes)
            {
                if (node.Attributes is not { } attributes)
                    continue;
                users.Add(
                    new PlexSharedServerUser(
                        attributes["id"]?.Value,
                        attributes["userID"]?.Value,
                        attributes["username"]?.Value ?? attributes["name"]?.Value,
                        attributes["email"]?.Value,
                        attributes["accessToken"]?.Value
                    )
                );
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "PlexAuth: Failed to parse Shared Servers response for server {ServerId}", serverId);
        }

        return users;
    }

    /// <summary>Retrieves the Plex.tv friend/user list to map display titles to usernames and user IDs.</summary>
    /// <param name="adminToken">The admin Plex authentication token.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of <see cref="PlexFriendUser"/> entries.</returns>
    public async Task<List<PlexFriendUser>> GetFriendsAsync(string adminToken, CancellationToken cancellationToken = default)
    {
        var friends = new List<PlexFriendUser>();
        if (string.IsNullOrWhiteSpace(adminToken))
            return friends;

        try
        {
            using var request = CreateRequest(HttpMethod.Get, new Uri($"{BaseUrl}/api/users"), adminToken, acceptJson: false);
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("PlexAuth: Failed to query Plex users list (HTTP {StatusCode})", response.StatusCode);
                return friends;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(content))
                return friends;

            var xmlDocument = new XmlDocument { XmlResolver = null };
            xmlDocument.LoadXml(content);
            if (xmlDocument.SelectNodes("//User") is not { } nodes)
                return friends;

            foreach (XmlNode node in nodes)
            {
                if (node.Attributes is not { } attributes)
                    continue;
                friends.Add(new PlexFriendUser(attributes["id"]?.Value, attributes["title"]?.Value, attributes["username"]?.Value, attributes["email"]?.Value));
            }
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "PlexAuth: Failed to parse Plex users list");
        }

        return friends;
    }

    /// <summary>Switch to a Plex Home managed user and return a transient token via v1 XML or v2 JSON endpoints.</summary>
    /// <param name="userId">Home user ID.</param>
    /// <param name="adminToken">Admin token.</param>
    /// <param name="pin">Optional user PIN.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="userUuid">Optional Home user UUID for v2 switch fallback.</param>
    /// <returns>The user token or null.</returns>
    public async Task<string?> SwitchHomeUserAsync(int userId, string adminToken, string? pin = null, CancellationToken cancellationToken = default, string? userUuid = null)
    {
        string pinQuery = string.IsNullOrWhiteSpace(pin) ? "" : $"?pin={Uri.EscapeDataString(pin)}";
        return await TrySwitchAsync(new Uri($"{BaseUrl}/api/home/users/{userId}/switch{pinQuery}"), false).ConfigureAwait(false) is { Length: > 0 } v1Token ? v1Token
            : !string.IsNullOrWhiteSpace(userUuid) ? await TrySwitchAsync(new Uri($"https://clients.plex.tv/api/v2/home/users/{Uri.EscapeDataString(userUuid)}/switch{pinQuery}"), true).ConfigureAwait(false)
            : null;

        async Task<string?> TrySwitchAsync(Uri uri, bool acceptJson)
        {
            try
            {
                using var request = CreateRequest(HttpMethod.Post, uri, adminToken, acceptJson: acceptJson);
                using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogWarning("PlexAuth: SwitchHomeUser failed for user {UserId} at {Path} (HTTP {StatusCode})", userId, uri.AbsolutePath, response.StatusCode);
                    return null;
                }

                var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(content))
                    return null;

                if (content.TrimStart().StartsWith('{'))
                {
                    using var json = JsonDocument.Parse(content);
                    return GetJsonString(json.RootElement, "authToken") ?? GetJsonString(json.RootElement, "auth_token");
                }

                var xmlDocument = new XmlDocument { XmlResolver = null };
                xmlDocument.LoadXml(content);
                var node = xmlDocument.SelectSingleNode("//user") ?? xmlDocument.DocumentElement;
                return node?.Attributes?["authToken"]?.Value ?? node?.Attributes?["authenticationToken"]?.Value;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "PlexAuth: Failed to parse Switch User response at {Path}", uri.AbsolutePath);
                return null;
            }
        }
    }

    /// <summary>Retrieve account information for the provided token via the v2 API.</summary>
    /// <param name="token">Token to query.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Account info or null.</returns>
    public async Task<PlexAccountInfo?> GetAccountInfoAsync(string token, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Get, new Uri($"{BaseUrl}/api/v2/user"), token);
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;
        var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var jsonDocument = JsonDocument.Parse(content);
        return new PlexAccountInfo(
            jsonDocument.RootElement.TryGetProperty("title", out var titleProp) ? titleProp.GetString() : null,
            jsonDocument.RootElement.TryGetProperty("username", out var userProp) ? userProp.GetString() : null
        );
    }

    /// <summary>Returns <paramref name="cachedName"/> when available, or queries Plex.tv to resolve and persist the account's display name.</summary>
    /// <param name="token">Plex authentication token for the account.</param>
    /// <param name="cachedName">Currently cached account username or title.</param>
    /// <param name="accountId">Linked account identifier (<c>"primary"</c> by default).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The resolved account name, or <c>null</c> if unavailable.</returns>
    public async Task<string?> GetOrRefreshAccountNameAsync(string token, string? cachedName, string accountId = "primary", CancellationToken cancellationToken = default)
    {
        string? trimmed = cachedName?.Trim();
        if (!string.IsNullOrWhiteSpace(trimmed))
            return trimmed;

        try
        {
            if (await GetAccountInfoAsync(token, cancellationToken).ConfigureAwait(false) is { } accountInfo)
            {
                string? resolved = (accountInfo.Title ?? accountInfo.Username)?.Trim();
                if (!string.IsNullOrWhiteSpace(resolved))
                    configProvider.UpdatePlexTokenInfo(adminName: resolved, accountId: accountId);
                return resolved;
            }
        }
        catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken)) { }

        return null;
    }

    #endregion

    #region Token Management

    /// <summary>Revokes an authentication token at Plex.tv via the v2 API.</summary>
    /// <param name="token">The token to revoke.</param>
    /// <param name="clientIdentifier">The client identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task RevokePlexTokenAsync(string token, string clientIdentifier, CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = CreateRequest(HttpMethod.Delete, new Uri($"{BaseUrl}/api/v2/user/authentication"), token, clientIdentifier);
            await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            logger.LogWarning("PlexAuth: Failed to revoke Plex token");
        }
    }

    #endregion

    #region Internal Helpers

    /// <summary>Creates an HTTP request message pre-configured with the required Plex application headers and optional authentication.</summary>
    /// <param name="method">The HTTP method to use for the request.</param>
    /// <param name="url">The fully qualified destination URI.</param>
    /// <param name="token">An optional Plex authentication token to embed in headers.</param>
    /// <param name="clientIdentifier">An optional Plex client identifier override.</param>
    /// <param name="acceptJson">Whether to request <c>application/json</c>; false requests <c>application/xml</c>.</param>
    /// <returns>A pre-configured HttpRequestMessage instance.</returns>
    private HttpRequestMessage CreateRequest(HttpMethod method, Uri url, string? token = null, string? clientIdentifier = null, bool acceptJson = true)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("X-Plex-Client-Identifier", clientIdentifier ?? configProvider.GetPlexClientIdentifier());
        request.Headers.TryAddWithoutValidation("X-Plex-Device-Name", "Shoko Server");
        request.Headers.TryAddWithoutValidation("X-Plex-Version", ShokoRelayConstants.Version);
        request.Headers.TryAddWithoutValidation("X-Plex-Product", ShokoRelayConstants.Name);
        request.Headers.TryAddWithoutValidation("X-Plex-Device", RuntimeInformation.OSDescription);
        request.Headers.TryAddWithoutValidation("X-Plex-Platform", "Shoko Plugin");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(acceptJson ? "application/json" : "application/xml"));
        if (!string.IsNullOrEmpty(token))
            request.Headers.TryAddWithoutValidation("X-Plex-Token", token);
        return request;
    }

    /// <summary>Reads and deserializes a JSON HTTP response body into a strongly-typed object with error logging.</summary>
    /// <typeparam name="T">The target type to deserialize the response content into.</typeparam>
    /// <param name="response">The HTTP response message to read from.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the async operation containing the deserialized object, or default on failure.</returns>
    private async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
            return default;
        var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<T>(content, s_jsonOptions);
        }
        catch (JsonException exception)
        {
            string snippet = content.Length > 512 ? content[..512] : content;
            logger.LogWarning(exception, "PlexAuth: Failed to parse JSON -> Body starts with {Snippet}", snippet);
            return default;
        }
    }

    /// <summary>Determines whether the specified Plex library agent identifier belongs to Shoko Relay (base or custom-named options provider).</summary>
    /// <param name="agent">The Plex library agent identifier string.</param>
    /// <returns><c>true</c> if the agent belongs to Shoko Relay; otherwise, <c>false</c>.</returns>
    private static bool IsShokoAgent(string? agent) =>
        !string.IsNullOrWhiteSpace(agent)
        && (agent.Equals(ShokoRelayConstants.AgentScheme, StringComparison.OrdinalIgnoreCase) || agent.StartsWith(ShokoRelayConstants.AgentScheme + ".", StringComparison.OrdinalIgnoreCase));

    /// <summary>Extracts a property from a JSON element as a string regardless of whether it is encoded as a string or number.</summary>
    /// <param name="element">The JSON object element.</param>
    /// <param name="propertyName">The property name to look up.</param>
    /// <returns>The property value as a string, or null if absent.</returns>
    private static string? GetJsonString(JsonElement element, string propertyName) =>
        !element.TryGetProperty(propertyName, out var prop) ? null
        : prop.ValueKind == JsonValueKind.String ? prop.GetString()
        : prop.ValueKind == JsonValueKind.Number ? prop.GetRawText()
        : null;

    #endregion

    #region Response Wrapper

    /// <summary>Wrapper for the Plex library sections response.</summary>
    /// <param name="MediaContainer">The container containing section directories.</param>
    private sealed record LibrarySectionsResponse(LibrarySectionsContainer? MediaContainer);

    /// <summary>Container for library section directories.</summary>
    /// <param name="Directory">The list of section entries.</param>
    private sealed record LibrarySectionsContainer(List<LibrarySectionEntry>? Directory);

    /// <summary>Metadata describing a library section entry from the Plex API.</summary>
    /// <param name="Key">The unique numeric key for the section.</param>
    /// <param name="Title">The display title of the library.</param>
    /// <param name="Type">The media type (e.g., show, movie).</param>
    /// <param name="Agent">The identifier of the metadata agent.</param>
    /// <param name="Uuid">The unique identifier for the section.</param>
    /// <param name="Locations">List of physical filesystem root paths.</param>
    private sealed record LibrarySectionEntry(string? Key, string? Title, string? Type, string? Agent, string? Uuid, [property: JsonPropertyName("Location")] List<LocationEntry>? Locations);

    /// <summary>Represents a physical location entry for a Plex library.</summary>
    /// <param name="Id">Location ID.</param>
    /// <param name="Path">Filesystem path.</param>
    private sealed record LocationEntry(int Id, string Path);

    /// <summary>Minimal Plex account information.</summary>
    /// <param name="Title">Account title.</param>
    /// <param name="Username">Account username.</param>
    public sealed record PlexAccountInfo(string? Title, string? Username);

    /// <summary>Wrapper for the Plex Home API response.</summary>
    /// <param name="Users">The list of users in the Plex Home.</param>
    private sealed record PlexHomeResponse([property: JsonPropertyName("users")] List<PlexHomeUser>? Users);

    #endregion
}

#region PIN Response & Conv.

/// <summary>Response from the Plex PIN API containing identifiers and tokens.</summary>
public class PlexPinResponse
{
    /// <summary>The unique identifier for the PIN request.</summary>
    [JsonConverter(typeof(StringOrNumberConverter)), JsonPropertyName("id")]
    public string? Id { get; set; }

    /// <summary>The user-facing code to be entered at plex.tv/link.</summary>
    public string? Code { get; set; }

    /// <summary>The transient authentication token.</summary>
    [JsonPropertyName("authToken")]
    public string? AuthTokenCamel { get; set; }

    /// <summary>The transient authentication token (snake_case).</summary>
    [JsonPropertyName("auth_token")]
    public string? AuthTokenSnake { get; set; }

    /// <summary>The resolved authentication token.</summary>
    [JsonIgnore]
    public string? AuthToken => AuthTokenSnake ?? AuthTokenCamel;
}

/// <summary>Custom converter to handle Plex IDs which can be returned as either integers or strings.</summary>
public sealed class StringOrNumberConverter : JsonConverter<string?>
{
    /// <inheritdoc/>
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number => reader.TryGetInt64(out long longValue) ? longValue.ToString() : reader.GetDouble().ToString(),
            _ => null,
        };

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

#endregion
