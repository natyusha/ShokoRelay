using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Services;

namespace ShokoRelay.Sync;

/// <summary>Provides helper methods for discovering, authenticating, and mapping Plex users (Admin, Home, Friend, and Shared) to Shoko accounts during watch-state synchronization.</summary>
public static class SyncUserHelper
{
    #region User Cache & Models

    /// <summary>Caches Plex Home and Shared Server token lookups per linked account for the duration of a single sync run.</summary>
    public sealed class PlexUserTokenCache
    {
        /// <summary>Cached lists of Plex Home users keyed by linked account ID.</summary>
        public Dictionary<string, List<PlexHomeUser>> HomeUsersByAccount { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Cached lists of Plex devices keyed by linked account ID.</summary>
        public Dictionary<string, List<PlexDevice>> AdminDevicesByAccount { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Cached lists of shared server entries keyed by Plex server ID.</summary>
        public Dictionary<string, List<PlexSharedServerUser>> SharedServersByServer { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Cached lists of Plex friends/users keyed by linked account ID.</summary>
        public Dictionary<string, List<PlexFriendUser>> FriendsByAccount { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Cached resolved tokens keyed by (ServerId, PlexUserName).</summary>
        public Dictionary<(string ServerId, string UserName), (string? Token, bool IsSharedFriend)> ResolvedTokens { get; } = [];

        /// <summary>Cached local PMS system accounts keyed by server URL.</summary>
        public Dictionary<string, List<PlexSystemAccount>> SystemAccountsByServer { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Cached resolved PMS account IDs keyed by (ServerId, PlexUserName).</summary>
        public Dictionary<(string ServerId, string UserName), int?> ResolvedAccountIds { get; } = [];
    }

    /// <summary>Represents a fetched Plex user bucket paired with its target Shoko username and token metadata.</summary>
    /// <param name="Name">The Plex username or <c>admin</c>.</param>
    /// <param name="ShokoUsername">The mapped Shoko username, or <c>null</c> to use the default Shoko user.</param>
    /// <param name="Items">The fetched Plex metadata items.</param>
    /// <param name="Token">The resolved Plex access token, or <c>null</c> for admin.</param>
    /// <param name="IsSharedFriend">Whether the token came from a non-Home shared server entry.</param>
    public sealed record PlexUserBucket(string Name, string? ShokoUsername, List<PlexMetadataItem> Items, string? Token, bool IsSharedFriend);

    #endregion

    #region User & Token Res.

    /// <summary>Ensures a per-user counter bucket exists in <paramref name="perUser"/>.</summary>
    /// <param name="perUser">The per-user dictionary.</param>
    /// <param name="userName">The Plex user key.</param>
    public static void EnsurePerUserBucket(Dictionary<string, PlexWatchedUserResult> perUser, string userName)
    {
        if (!string.IsNullOrWhiteSpace(userName))
            perUser.TryAdd(userName, new());
    }

    /// <summary>Builds the active admin and mapped user list scoped to a specific <see cref="PlexLibraryTarget"/>.</summary>
    /// <param name="configProvider">Configuration provider.</param>
    /// <param name="userType">Active sync user mode.</param>
    /// <param name="target">Target Plex library.</param>
    /// <param name="hasMultipleAccounts">Whether multiple Plex accounts are linked.</param>
    /// <returns>Whether the target's owning admin is included, its bucket/Shoko user names, and remaining mapped Plex users.</returns>
    public static (bool IncludeAdmin, string AdminBucketName, string? AdminShokoUser, List<(string Name, string? Pin, string? ShokoUser)> ExtraUsers) ResolveTargetUsers(
        ConfigProvider configProvider,
        SyncUserType userType,
        PlexLibraryTarget target,
        bool hasMultipleAccounts
    )
    {
        string adminBucketName = !string.IsNullOrWhiteSpace(target.AccountName) && (hasMultipleAccounts || !target.IsPrimaryAccount) ? target.AccountName : "admin";
        if (userType == SyncUserType.None)
            return (false, adminBucketName, null, []);
        if (userType == SyncUserType.Admin)
            return (target.IsPrimaryAccount, adminBucketName, null, []);

        string? targetAdminName = !string.IsNullOrWhiteSpace(target.AccountName) ? target.AccountName : configProvider.GetAdminUsername();
        var (adminShokoUser, mappedUsers) = CollectUserMappings(configProvider, userType, name =>
            (target.IsPrimaryAccount && string.Equals(name, "admin", StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(targetAdminName) && string.Equals(name, targetAdminName, StringComparison.OrdinalIgnoreCase))
        );
        return (userType == SyncUserType.All || (userType == SyncUserType.Mapped && adminShokoUser != null), adminBucketName, adminShokoUser, mappedUsers);
    }

    /// <summary>Builds the active list of mapped Plex users (with optional PINs and mapped Shoko usernames) according to the sync user mode.</summary>
    /// <param name="configProvider">Configuration provider.</param>
    /// <param name="userType">Active sync user mode.</param>
    /// <param name="adminUsername">Optional resolved Plex admin username.</param>
    /// <returns>A tuple indicating whether admin is included and the list of extra Plex users to fetch.</returns>
    public static (bool IncludeAdmin, string? AdminShokoUser, List<(string Name, string? Pin, string? ShokoUser)> ExtraUsers) ResolveActiveSyncUsers(
        ConfigProvider configProvider,
        SyncUserType userType,
        string? adminUsername
    )
    {
        if (userType == SyncUserType.None)
            return (false, null, []);

        var (adminShokoUser, mappedUsers) = CollectUserMappings(configProvider, userType, name =>
            string.Equals(name, "admin", StringComparison.OrdinalIgnoreCase) || (!string.IsNullOrWhiteSpace(adminUsername) && string.Equals(name, adminUsername, StringComparison.OrdinalIgnoreCase))
        );
        return (userType is SyncUserType.All or SyncUserType.Admin || (userType == SyncUserType.Mapped && adminShokoUser != null), adminShokoUser, mappedUsers);
    }

    /// <summary>Partitions configured user mappings into an optional admin Shoko user and a deduplicated list of non-admin Plex users.</summary>
    /// <param name="configProvider">Configuration provider.</param>
    /// <param name="userType">Active sync user mode.</param>
    /// <param name="isAdminAlias">Predicate identifying Plex names that map to the owning admin.</param>
    /// <returns>The resolved admin Shoko username (if mapped) and the list of extra mapped Plex users.</returns>
    private static (string? AdminShokoUser, List<(string Name, string? Pin, string? ShokoUser)> MappedUsers) CollectUserMappings(
        ConfigProvider configProvider,
        SyncUserType userType,
        Func<string, bool> isAdminAlias
    )
    {
        string? adminShokoUser = null;
        var mappedUsers = new List<(string Name, string? Pin, string? ShokoUser)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (userType is SyncUserType.All or SyncUserType.Mapped)
            foreach (var group in configProvider.GetUserMappingEntries())
            foreach (var (plexUser, pin) in group.PlexUsers)
            {
                if (isAdminAlias(plexUser))
                    adminShokoUser ??= group.ShokoUser;
                else if (seen.Add(plexUser))
                    mappedUsers.Add((plexUser, pin, group.ShokoUser));
            }

        return (adminShokoUser, mappedUsers);
    }

    /// <summary>Retrieves the cached Plex admin username or refreshes it from Plex.tv when user mappings require it.</summary>
    /// <param name="configProvider">Configuration provider.</param>
    /// <param name="plexAuth">Plex authentication service.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The resolved Plex admin username, or <c>null</c> if unavailable.</returns>
    public static async Task<string?> GetOrRefreshAdminUsernameAsync(ConfigProvider configProvider, PlexAuth plexAuth, CancellationToken cancellationToken = default)
    {
        string? adminUsername = configProvider.GetAdminUsername();
        if (string.IsNullOrWhiteSpace(adminUsername) && configProvider.GetUserMappingEntries().Count > 0)
        {
            try
            {
                await configProvider.RefreshAdminUsername(plexAuth, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
            {
                // Continue with cached/default admin identity if Plex.tv is temporarily unreachable
            }
            adminUsername = configProvider.GetAdminUsername();
        }
        return adminUsername;
    }

    /// <summary>Resolves the target Shoko user for a Plex user bucket, recording an error if an explicit mapping target does not exist.</summary>
    /// <param name="userService">Shoko user service.</param>
    /// <param name="defaultUser">Fallback default Shoko user.</param>
    /// <param name="mappedUsername">The mapped Shoko username, or <c>null</c> to use <paramref name="defaultUser"/>.</param>
    /// <param name="plexUserName">The Plex user name for logging and error reporting.</param>
    /// <param name="shokoUserLookup">Per-sync cache of resolved Shoko users.</param>
    /// <param name="result">Sync result updated if the mapped user is missing.</param>
    /// <param name="logger">Logger instance.</param>
    /// <returns>The resolved <see cref="IUser"/>, or <c>null</c> when a configured mapping could not be found.</returns>
    public static IUser? ResolveTargetShokoUser(
        IUserService userService,
        IUser defaultUser,
        string? mappedUsername,
        string plexUserName,
        Dictionary<string, IUser?> shokoUserLookup,
        ref PlexWatchedSyncResult result,
        ILogger logger
    )
    {
        if (string.IsNullOrWhiteSpace(mappedUsername))
            return defaultUser;

        if (!shokoUserLookup.TryGetValue(mappedUsername, out var resolved))
            shokoUserLookup[mappedUsername] = resolved = userService.GetUserByUsername(mappedUsername);

        if (resolved == null)
        {
            string message = $"Mapped Shoko user '{mappedUsername}' not found for Plex user '{plexUserName}'";
            logger.LogWarning("WatchedSyncService: {Message}", message);
            result = SyncHelper.RecordError(result, result.PerUser, plexUserName, message);
        }
        return resolved;
    }

    /// <summary>Resolves a server-scoped Plex access token for a Home user or regular Shared Server friend.</summary>
    /// <param name="plexAuth">Plex Auth service.</param>
    /// <param name="configProvider">Configuration provider.</param>
    /// <param name="target">Target library.</param>
    /// <param name="userName">Plex username, title, email, or ID.</param>
    /// <param name="pin">Optional 4-digit Home PIN.</param>
    /// <param name="tokenCache">Per-sync-run token cache.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The resolved access token and whether it originated from a shared server entry.</returns>
    private static async Task<(string? Token, bool IsSharedFriend)> ResolvePlexUserTokenAsync(
        PlexAuth plexAuth,
        ConfigProvider configProvider,
        PlexLibraryTarget target,
        string userName,
        string? pin,
        PlexUserTokenCache tokenCache,
        ILogger? logger = null,
        CancellationToken cancellationToken = default
    )
    {
        var cacheKey = (target.ServerId, userName);
        if (tokenCache.ResolvedTokens.TryGetValue(cacheKey, out var cached))
            return cached;

        string accountKey = string.IsNullOrWhiteSpace(target.AccountId) ? "primary" : target.AccountId;
        var adminToken = !string.IsNullOrWhiteSpace(target.AccessToken) ? target.AccessToken : configProvider.GetPlexToken();
        if (string.IsNullOrWhiteSpace(adminToken))
        {
            logger?.LogInformation("WatchedSyncService: admin Plex token missing; cannot fetch token for Plex user '{User}'", userName);
            return tokenCache.ResolvedTokens[cacheKey] = (null, false);
        }

        PlexHomeUser? matchedHome = null;
        try
        {
            if (!tokenCache.HomeUsersByAccount.TryGetValue(accountKey, out var homeUsers))
                tokenCache.HomeUsersByAccount[accountKey] = homeUsers = await plexAuth.GetHomeUsersAsync(adminToken, cancellationToken).ConfigureAwait(false);
            matchedHome = FindHomeUser(homeUsers, userName);

            if (matchedHome != null)
            {
                var switchedToken = await plexAuth.SwitchHomeUserAsync(matchedHome.Id, adminToken, pin, cancellationToken, matchedHome.Uuid).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(switchedToken))
                {
                    logger?.LogDebug("WatchedSyncService: fetched transient token for Plex Home user '{User}' (id={Id}) not persisted", userName, matchedHome.Id);
                    string? serverAccessToken = null;
                    var normalizedTargetServerUrl = string.IsNullOrWhiteSpace(target.ServerUrl) ? null : target.ServerUrl.TrimEnd('/');
                    try
                    {
                        var clientIdentifier = configProvider.GetPlexClientIdentifier();
                        var (_, _, allDevices) = await plexAuth.GetPlexServerListAsync(switchedToken, clientIdentifier, cancellationToken).ConfigureAwait(false);
                        foreach (var device in allDevices ?? [])
                        {
                            if (string.Equals(device.ClientIdentifier, target.ServerId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(device.AccessToken))
                            {
                                serverAccessToken = device.AccessToken;
                                break;
                            }
                            foreach (var connection in device?.Connections ?? [])
                            {
                                if (string.IsNullOrWhiteSpace(connection?.Uri) || normalizedTargetServerUrl == null)
                                    continue;
                                if (
                                    Uri.TryCreate(connection.Uri.TrimEnd('/'), UriKind.Absolute, out var connectionUri)
                                    && Uri.TryCreate(normalizedTargetServerUrl, UriKind.Absolute, out var targetUri)
                                    && string.Equals(connectionUri.Host, targetUri.Host, StringComparison.OrdinalIgnoreCase)
                                    && connectionUri.Port == targetUri.Port
                                )
                                {
                                    serverAccessToken = device!.AccessToken;
                                    break;
                                }
                                if (string.Equals(connection.Uri.TrimEnd('/'), normalizedTargetServerUrl, StringComparison.OrdinalIgnoreCase))
                                {
                                    serverAccessToken = device!.AccessToken;
                                    break;
                                }
                            }
                            if (!string.IsNullOrWhiteSpace(serverAccessToken))
                                break;
                        }
                    }
                    catch (Exception exception)
                    {
                        logger?.LogDebug(exception, "WatchedSyncService: failed to resolve server access token for Home user; falling back to switched user token");
                    }

                    return tokenCache.ResolvedTokens[cacheKey] = (!string.IsNullOrWhiteSpace(serverAccessToken) ? serverAccessToken : switchedToken, false);
                }

                logger?.LogInformation("WatchedSyncService: SwitchHomeUser returned no token for Home user '{User}' (id={Id}); checking Shared Servers...", userName, matchedHome.Id);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
                logger?.LogWarning("WatchedSyncService: Home lookup failed for Plex user '{User}' -> {Message}", userName, PlexClient.FormatNetworkError(exception));
            else
                logger?.LogWarning(exception, "WatchedSyncService: failed Home lookup for Plex user '{User}'", userName);
        }

        // Fallback for regular non-Home Plex friends (or Home users whose switch failed) via Shared Servers API
        string serverId = target.ServerId;
        if (string.IsNullOrWhiteSpace(serverId) && !string.IsNullOrWhiteSpace(target.ServerUrl))
        {
            try
            {
                if (!tokenCache.AdminDevicesByAccount.TryGetValue(accountKey, out var adminDevices))
                    tokenCache.AdminDevicesByAccount[accountKey] = adminDevices = (
                        await plexAuth.GetPlexServerListAsync(adminToken, configProvider.GetPlexClientIdentifier(), cancellationToken).ConfigureAwait(false)
                    ).Devices;
                string normalizedTarget = target.ServerUrl.TrimEnd('/');
                var ownedServers = adminDevices.Where(device => device.Owned && device.Provides?.Contains("server", StringComparison.OrdinalIgnoreCase) == true).ToList();
                serverId = ownedServers
                    .FirstOrDefault(device =>
                        device.Connections?.Any(connection => !string.IsNullOrWhiteSpace(connection.Uri) && string.Equals(connection.Uri.TrimEnd('/'), normalizedTarget, StringComparison.OrdinalIgnoreCase))
                        == true
                    )
                    ?.ClientIdentifier
                    ?? (ownedServers.Count == 1 ? ownedServers[0].ClientIdentifier : null)
                    ?? string.Empty;
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(serverId))
        {
            try
            {
                if (!tokenCache.SharedServersByServer.TryGetValue(serverId, out var sharedUsers))
                    tokenCache.SharedServersByServer[serverId] = sharedUsers = await plexAuth.GetSharedServersAsync(serverId, adminToken, cancellationToken).ConfigureAwait(false);

                if (!tokenCache.FriendsByAccount.TryGetValue(accountKey, out var friends))
                    tokenCache.FriendsByAccount[accountKey] = friends = await plexAuth.GetFriendsAsync(adminToken, cancellationToken).ConfigureAwait(false);
                var matchedFriend = FindFriendUser(friends, userName);
                if (FindSharedServerUser(sharedUsers, userName, matchedFriend, matchedHome, requireAccessToken: true) is { } sharedMatch)
                {
                    logger?.LogDebug("WatchedSyncService: resolved Shared Server token for regular Plex user '{User}'", userName);
                    return tokenCache.ResolvedTokens[cacheKey] = (sharedMatch.AccessToken, true);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
                    logger?.LogWarning("WatchedSyncService: Shared Server lookup failed for Plex user '{User}' -> {Message}", userName, PlexClient.FormatNetworkError(exception));
                else
                    logger?.LogWarning(exception, "WatchedSyncService: failed Shared Server lookup for Plex user '{User}'", userName);
            }
        }

        logger?.LogInformation("WatchedSyncService: no matching Home or Shared Server token found for Plex user '{User}' on server {ServerId}", userName, serverId);
        return tokenCache.ResolvedTokens[cacheKey] = (null, false);
    }

    /// <summary>Fetches user buckets for sync operations across Admin, Home, and Shared Server Plex users.</summary>
    /// <param name="plexAuth">Plex Auth service.</param>
    /// <param name="plexClient">Plex Client service.</param>
    /// <param name="configProvider">Configuration provider.</param>
    /// <param name="target">Target library.</param>
    /// <param name="includeAdmin">Whether to include the Plex admin user.</param>
    /// <param name="adminBucketName">Display/report bucket name for the owning account admin.</param>
    /// <param name="adminShokoUser">Optional mapped Shoko username for the admin user.</param>
    /// <param name="extraUsers">Active non-admin Plex users, optional PINs, and mapped Shoko usernames.</param>
    /// <param name="tokenCache">Per-sync-run token cache.</param>
    /// <param name="onlyUnwatched">Filter for unwatched items only. Null to return all items.</param>
    /// <param name="hasProgress">Filter for items actively in progress.</param>
    /// <param name="sinceHours">Optional lookback window.</param>
    /// <param name="result">Current sync results state.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="suppressMissingTokenError">When <c>true</c>, defers missing-token errors for users that may belong to another linked account.</param>
    /// <param name="resolvedUsers">Optional set populated with Plex usernames resolved on this target.</param>
    /// <param name="unresolvedUsers">Optional map recording unresolved Plex usernames and their server name for deferred reporting.</param>
    /// <returns>A tuple containing the mapped user buckets and the updated sync result.</returns>
    public static async Task<(List<PlexUserBucket> Buckets, PlexWatchedSyncResult Result)> FetchUserBucketsAsync(
        PlexAuth plexAuth,
        PlexClient plexClient,
        ConfigProvider configProvider,
        PlexLibraryTarget target,
        bool includeAdmin,
        string adminBucketName,
        string? adminShokoUser,
        List<(string Name, string? Pin, string? ShokoUser)> extraUsers,
        PlexUserTokenCache tokenCache,
        bool? onlyUnwatched,
        bool? hasProgress,
        int? sinceHours,
        PlexWatchedSyncResult result,
        ILogger? logger,
        CancellationToken cancellationToken,
        bool suppressMissingTokenError = false,
        HashSet<string>? resolvedUsers = null,
        Dictionary<string, string>? unresolvedUsers = null
    )
    {
        var userBuckets = new List<PlexUserBucket>();
        string typeLabel = target.LibraryType == PlexLibraryType.Movie ? "movies" : "episodes";
        long? minLast = sinceHours > 0 ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (sinceHours.Value * 3600) : null;

        if (includeAdmin)
            try
            {
                resolvedUsers?.Add(adminBucketName);
                EnsurePerUserBucket(result.PerUser, adminBucketName);
                List<PlexMetadataItem> adminItems =
                    target.LibraryType == PlexLibraryType.Movie
                        ? await plexClient.GetSectionMoviesAsync(target, null, cancellationToken, onlyUnwatched, hasProgress, null, minLast).ConfigureAwait(false) ?? []
                        : await plexClient.GetSectionEpisodesAsync(target, null, cancellationToken, onlyUnwatched, hasProgress, null, minLast).ConfigureAwait(false) ?? [];

                logger?.LogInformation(
                    "WatchedSyncService: fetched {Count} {TypeLabel} for user {User} in library '{Library}' on {Server} (since={Since})",
                    adminItems.Count,
                    typeLabel,
                    adminBucketName,
                    target.Title,
                    target.ServerName,
                    minLast?.ToString() ?? "NULL"
                );

                userBuckets.Add(new PlexUserBucket(adminBucketName, adminShokoUser, adminItems, null, false));
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                string errorDetail = PlexClient.FormatNetworkError(exception);
                string message = $"Failed to fetch {typeLabel} for Plex user '{adminBucketName}' in '{target.Title}' on '{target.ServerName}'";
                logger?.LogWarning("WatchedSyncService: {Message} -> {Error}", message, errorDetail);
                result = SyncHelper.RecordError(result, result.PerUser, adminBucketName, $"{message} -> {errorDetail}");

                // Abort remaining user lookups against this target if the Plex server itself is unreachable or timed out
                if (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
                    return (userBuckets, result);
            }

        foreach (var (name, pin, shokoUser) in extraUsers)
            try
            {
                var (effectiveToken, isSharedFriend) = await ResolvePlexUserTokenAsync(plexAuth, configProvider, target, name, pin, tokenCache, logger, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(effectiveToken))
                {
                    if (suppressMissingTokenError)
                    {
                        unresolvedUsers?.TryAdd(name, target.ServerName);
                        continue;
                    }

                    EnsurePerUserBucket(result.PerUser, name);
                    string message = $"Could not resolve Plex access token for configured user '{name}' on '{target.ServerName}'";
                    logger?.LogWarning("WatchedSyncService: {Message}", message);
                    result = SyncHelper.RecordError(result, result.PerUser, name, message);
                    continue;
                }

                resolvedUsers?.Add(name);
                EnsurePerUserBucket(result.PerUser, name);

                List<PlexMetadataItem> list =
                    target.LibraryType == PlexLibraryType.Movie
                        ? await plexClient.GetSectionMoviesAsync(target, effectiveToken, cancellationToken, onlyUnwatched, hasProgress, null, minLast).ConfigureAwait(false) ?? []
                        : await plexClient.GetSectionEpisodesAsync(target, effectiveToken, cancellationToken, onlyUnwatched, hasProgress, null, minLast).ConfigureAwait(false) ?? [];

                logger?.LogInformation(
                    "WatchedSyncService: fetched {Count} {TypeLabel} for user {User} in library '{Library}' on {Server} (since={Since})",
                    list.Count,
                    typeLabel,
                    name,
                    target.Title,
                    target.ServerName,
                    minLast?.ToString() ?? "NULL"
                );
                userBuckets.Add(new PlexUserBucket(name, shokoUser, list, effectiveToken, isSharedFriend));
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                string errorDetail = PlexClient.FormatNetworkError(exception);
                string message = $"Failed to fetch {typeLabel} for Plex user '{name}' in '{target.Title}' on '{target.ServerName}'";
                logger?.LogWarning("WatchedSyncService: {Message} -> {Error}", message, errorDetail);
                result = SyncHelper.RecordError(result, result.PerUser, name, $"{message} -> {errorDetail}");

                if (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
                    break;
            }

        return (userBuckets, result);
    }

    /// <summary>Records deferred missing-token errors for configured users that could not be resolved on any linked Plex server.</summary>
    /// <param name="result">Current sync result.</param>
    /// <param name="unresolvedUsers">Map of unresolved Plex usernames to the server name that failed resolution.</param>
    /// <param name="resolvedUsers">Set of Plex usernames resolved on at least one linked server.</param>
    /// <param name="logger">Logger instance.</param>
    /// <returns>The updated <see cref="PlexWatchedSyncResult"/>.</returns>
    public static PlexWatchedSyncResult RecordUnresolvedUserErrors(PlexWatchedSyncResult result, IReadOnlyDictionary<string, string> unresolvedUsers, IReadOnlySet<string> resolvedUsers, ILogger logger)
    {
        foreach (var (missingUser, serverName) in unresolvedUsers)
            if (!resolvedUsers.Contains(missingUser))
            {
                EnsurePerUserBucket(result.PerUser, missingUser);
                string message = $"Could not resolve Plex access token for configured user '{missingUser}' on '{serverName}'";
                logger.LogWarning("WatchedSyncService: {Message}", message);
                result = SyncHelper.RecordError(result, result.PerUser, missingUser, message);
            }

        return result;
    }

    #endregion

    #region Matching Helpers

    /// <summary>Matches a configured Plex user string against a cached list of Plex Home users.</summary>
    /// <param name="homeUsers">The cached Plex Home users.</param>
    /// <param name="userName">The configured username, display title, UUID, or numeric ID.</param>
    /// <returns>The matching <see cref="PlexHomeUser"/>, or <c>null</c> if none matched.</returns>
    internal static PlexHomeUser? FindHomeUser(IEnumerable<PlexHomeUser>? homeUsers, string userName) =>
        homeUsers?.FirstOrDefault(user =>
            string.Equals(user.Title?.Trim(), userName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(user.Username?.Trim(), userName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(user.Uuid, userName, StringComparison.OrdinalIgnoreCase)
            || (int.TryParse(userName, out int expectedId) && user.Id == expectedId)
        );

    /// <summary>Matches a configured Plex user string against a cached list of Plex friends.</summary>
    /// <param name="friends">The cached Plex friend entries.</param>
    /// <param name="userName">The configured username, display title, email, or user ID.</param>
    /// <returns>The matching <see cref="PlexFriendUser"/>, or <c>null</c> if none matched.</returns>
    internal static PlexFriendUser? FindFriendUser(IEnumerable<PlexFriendUser>? friends, string userName) =>
        friends?.FirstOrDefault(friend =>
            string.Equals(friend.Title?.Trim(), userName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(friend.Username?.Trim(), userName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(friend.Email?.Trim(), userName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(friend.Id?.Trim(), userName, StringComparison.OrdinalIgnoreCase)
        );

    /// <summary>Matches a configured Plex user string against a cached list of shared server entries.</summary>
    /// <param name="sharedUsers">The shared server user entries.</param>
    /// <param name="userName">The configured username, email, or user ID.</param>
    /// <param name="matchedFriend">Optional matching Plex friend entry.</param>
    /// <param name="matchedHome">Optional matching Plex Home entry.</param>
    /// <param name="requireAccessToken">When <c>true</c>, ignores entries without a non-empty access token.</param>
    /// <returns>The matching <see cref="PlexSharedServerUser"/>, or <c>null</c> if none matched.</returns>
    internal static PlexSharedServerUser? FindSharedServerUser(
        IEnumerable<PlexSharedServerUser>? sharedUsers,
        string userName,
        PlexFriendUser? matchedFriend = null,
        PlexHomeUser? matchedHome = null,
        bool requireAccessToken = false
    ) =>
        sharedUsers?.FirstOrDefault(shared =>
            (!requireAccessToken || !string.IsNullOrWhiteSpace(shared.AccessToken))
            && (
                string.Equals(shared.Username?.Trim(), userName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(shared.Email?.Trim(), userName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(shared.UserId?.Trim(), userName, StringComparison.OrdinalIgnoreCase)
                || (
                    matchedFriend != null
                    && (
                        (!string.IsNullOrWhiteSpace(matchedFriend.Username) && string.Equals(shared.Username?.Trim(), matchedFriend.Username.Trim(), StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrWhiteSpace(matchedFriend.Id) && string.Equals(shared.UserId?.Trim(), matchedFriend.Id.Trim(), StringComparison.OrdinalIgnoreCase))
                    )
                )
                || (
                    matchedHome != null
                    && (
                        (!string.IsNullOrWhiteSpace(matchedHome.Username) && string.Equals(shared.Username?.Trim(), matchedHome.Username.Trim(), StringComparison.OrdinalIgnoreCase))
                        || string.Equals(shared.UserId?.Trim(), matchedHome.Id.ToString(), StringComparison.OrdinalIgnoreCase)
                    )
                )
            )
        );

    #endregion
}
