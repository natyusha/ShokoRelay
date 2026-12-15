using System.Text.Json;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.User.Update;
using ShokoRelay.Jobs;
using ShokoRelay.Sync;

namespace ShokoRelay.Controllers;

#region Data Models

/// <summary>Server discovery record paired with owning Plex account metadata.</summary>
/// <param name="ServerId">Server identifier.</param>
/// <param name="ServerName">Server display name.</param>
/// <param name="PreferredUri">Resolved server URI, or <c>null</c> if unreachable.</param>
/// <param name="AccountName">Owning Plex account username or label.</param>
/// <param name="IsPrimary">Whether the owning account is the primary linked account.</param>
public sealed record PlexDiscoveryAccountServer(string ServerId, string ServerName, string? PreferredUri, string AccountName, bool IsPrimary);

/// <summary>Result of a Plex discovery refresh.</summary>
/// <param name="Libraries">List of discovered libraries.</param>
/// <param name="CustomUrl">The custom server URL configured at the time of discovery.</param>
/// <param name="Servers">Optional list of discovered Plex servers.</param>
/// <param name="AgentOverrides">Optional snapshot of cached <c>/options/</c> override strings keyed by Plex agent scheme.</param>
/// <param name="AccountServers">Optional server records annotated with linked account ownership.</param>
/// <param name="UnreachableServers">Optional list of servers that failed all connection attempts.</param>
public sealed record PlexDiscoveryResult(
    List<PlexAvailableLibrary> Libraries,
    string? CustomUrl,
    List<PlexServerInfo>? Servers = null,
    IReadOnlyDictionary<string, string>? AgentOverrides = null,
    List<PlexDiscoveryAccountServer>? AccountServers = null,
    List<PlexDiscoveryAccountServer>? UnreachableServers = null
);

#endregion

/// <summary>Manages Plex-specific integrations including authentication, metadata automation, and image sync.</summary>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="plexClient">Plex client.</param>
/// <param name="plexAuth">Plex authentication service.</param>
/// <param name="plexCollections">Plex collection service.</param>
/// <param name="userService">Shoko user service.</param>
/// <param name="userDataService">Shoko user data service.</param>
/// <param name="plexMetadata">Plex metadata mapper.</param>
/// <param name="logger">Logger instance.</param>
[ApiController]
[RelayAdminAuthorize]
[Route(ShokoRelayConstants.BasePath)]
[ApiVersion(ShokoRelayConstants.ApiVersion)]
public class PlexController(
    ConfigProvider configProvider,
    IMetadataService metadataService,
    PlexClient plexClient,
    PlexAuth plexAuth,
    PlexCollections plexCollections,
    IUserService userService,
    IUserDataService userDataService,
    PlexMetadata plexMetadata,
    ILogger<PlexController> logger
) : ShokoRelayBaseController(configProvider, metadataService, plexClient, logger)
{
    #region Setup

    /// <summary>Cached serializer options for Plex webhooks to prevent duplicate reflection metadata construction.</summary>
    private static readonly JsonSerializerOptions s_webhookJsonOptions = new() { PropertyNameCaseInsensitive = false };

    #endregion

    #region Authentication

    /// <summary>Initiates the PIN‑based Plex authentication flow.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Auth response containing code and URL.</returns>
    [HttpGet("plex/auth")]
    public async Task<IActionResult> StartPlexAuth(CancellationToken cancellationToken = default)
    {
        try
        {
            PlexPinResponse pin = await plexAuth.CreatePinAsync(true, cancellationToken);
            if (string.IsNullOrWhiteSpace(pin.Id) || string.IsNullOrWhiteSpace(pin.Code))
                return StatusCode(502, new RelayResponse<object>(Status: "error", Message: "Plex response missing id/code."));

            string authUrl = plexAuth.BuildAuthUrl(pin.Code, ShokoRelayConstants.Name);
            return Ok(
                new RelayResponse<object>(
                    Data: new
                    {
                        pinId = pin.Id,
                        code = pin.Code,
                        authUrl,
                    }
                )
            );
        }
        catch (Exception exception)
        {
            return StatusCode(502, new RelayResponse<object>(Status: "error", Message: exception.Message));
        }
    }

    /// <summary>Polls the Plex authentication status for a previously created PIN.</summary>
    /// <param name="pinId">PIN ID.</param>
    /// <param name="secondary">When <c>true</c>, links the authenticated token as an additional secondary Plex account instead of replacing the primary account.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Status response.</returns>
    [HttpGet("plex/auth/status")]
    public async Task<IActionResult> GetPlexAuthStatus([FromQuery] string pinId, [FromQuery] bool secondary = false, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pinId))
            return BadRequest(new RelayResponse<object>(Status: "error", Message: "pinId is required"));

        try
        {
            var pin = await plexAuth.GetPinAsync(pinId, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(pin.AuthToken))
                return Ok(new RelayResponse<object>(Status: "pending"));

            string clientId = ConfigProvider.GetPlexClientIdentifier();
            var accountInfo = await plexAuth.GetAccountInfoAsync(pin.AuthToken, cancellationToken).ConfigureAwait(false);
            string? accountName = accountInfo?.Title ?? accountInfo?.Username;
            var discovery = await plexAuth.DiscoverShokoLibrariesAsync(pin.AuthToken, clientId, cancellationToken).ConfigureAwait(false);

            if (secondary)
            {
                var servers =
                    discovery.TokenValid && discovery.Servers?.Count > 0
                        ? discovery
                            .Servers.Select(static server => new PlexAvailableServer
                            {
                                Id = server.Id,
                                Name = server.Name,
                                PreferredUri = server.PreferredUri ?? string.Empty,
                                HttpsRequired = server.HttpsRequired,
                            })
                            .ToList()
                        : [];
                var libraries = PlexAuth.CollectDiscoveredLibraries(discovery.ShokoLibraries);

                if (ConfigProvider.AddOrUpdateSecondaryAccount(pin.AuthToken, accountName, servers, libraries) is not { } secondaryId)
                {
                    await plexAuth.RevokePlexTokenAsync(pin.AuthToken, clientId, cancellationToken).ConfigureAwait(false);
                    return Conflict(new RelayResponse<object>(Status: "error", Message: "This Plex account is already linked as the primary account."));
                }

                Logger.LogInformation("Plex: Secondary account linked -> {AccountName} ({AccountId})", accountName ?? "Plex Account", secondaryId);
                return Ok(new RelayResponse<object>(Data: new { tokenSaved = true, accountId = secondaryId }));
            }

            Logger.LogInformation("Plex: Authentication successful -> Saving primary token and discovering libraries...");
            ConfigProvider.UpdatePlexTokenInfo(token: pin.AuthToken, adminName: accountName);
            PersistDiscoveryResults(discovery);

            return Ok(new RelayResponse<object>(Data: new { tokenSaved = true }));
        }
        catch (Exception exception)
        {
            return StatusCode(502, new RelayResponse<object>(Status: "error", Message: exception.Message));
        }
    }

    /// <summary>Forces a rediscovery of servers and libraries.</summary>
    /// <param name="queue">When <c>true</c>, enqueues the job in Shoko's queue and returns immediately.</param>
    /// <returns>A discovery report response.</returns>
    [HttpPost("plex/auth/refresh")]
    public Task<IActionResult> RefreshPlexLibraries([FromQuery] bool queue = false) =>
        string.IsNullOrWhiteSpace(ConfigProvider.GetPlexToken())
            ? Task.FromResult<IActionResult>(Unauthorized(new RelayResponse<object>(Status: "error", Message: "Plex token is missing.")))
            : ExecuteQueuedJobAsync<PlexDiscoveryJob>(ShokoRelayConstants.TaskPlexAuthRefresh, queue);

    /// <summary>Revokes all linked Plex tokens and deletes the token file.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Success status.</returns>
    [HttpPost("plex/auth/unlink")]
    public async Task<IActionResult> UnlinkPlex(CancellationToken cancellationToken = default)
    {
        var accounts = ConfigProvider.GetAllPlexAccounts();
        if (accounts.Count == 0)
            return Ok(new RelayResponse<object>());

        Logger.LogInformation("Plex: Unlinking primary account and revoking tokens...");
        string clientId = ConfigProvider.GetPlexClientIdentifier();
        foreach (var account in accounts)
            await plexAuth.RevokePlexTokenAsync(account.Token, clientId, cancellationToken).ConfigureAwait(false);

        ConfigProvider.DeleteTokenFile();
        return Ok(new RelayResponse<object>());
    }

    /// <summary>Revokes and removes a secondary linked Plex account by identifier.</summary>
    /// <param name="accountId">The secondary account identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Success or error status.</returns>
    [HttpDelete("plex/auth/accounts/{accountId}")]
    public async Task<IActionResult> RemovePlexAccount(string accountId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(accountId) || string.Equals(accountId, "primary", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new RelayResponse<object>(Status: "error", Message: "The primary account cannot be removed from this menu."));

        if (ConfigProvider.RemoveSecondaryAccount(accountId) is not { } removedToken)
            return NotFound(new RelayResponse<object>(Status: "error", Message: "Secondary Plex account not found."));

        Logger.LogInformation("Plex: Removing secondary account ({AccountId}) and revoking token...", accountId);
        await plexAuth.RevokePlexTokenAsync(removedToken, ConfigProvider.GetPlexClientIdentifier(), cancellationToken).ConfigureAwait(false);
        return Ok(new RelayResponse<object>());
    }

    /// <summary>Lists Plex accounts accessible across all linked tokens (Admin, Home, Friend, and Shared Server users) for watch-sync mapping.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of discovered Plex user descriptors.</returns>
    [HttpGet("plex/users")]
    public async Task<IActionResult> GetPlexUsers(CancellationToken cancellationToken = default)
    {
        var accounts = ConfigProvider.GetAllPlexAccounts();
        if (accounts.Count == 0)
            return Unauthorized(new RelayResponse<object>(Status: "error", Message: "Plex token is missing."));

        try
        {
            var results = new List<object>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            static object CreateUserEntry(string name, string title, string role) =>
                new
                {
                    name,
                    title,
                    role,
                    displayName = !string.IsNullOrWhiteSpace(title) && !title.Equals(name, StringComparison.OrdinalIgnoreCase) ? $"{title} ({name})" : name,
                };

            foreach (var account in accounts)
            {
                string? adminName = account.AdminUsername?.Trim();
                if (string.IsNullOrWhiteSpace(adminName) && await plexAuth.GetAccountInfoAsync(account.Token, cancellationToken).ConfigureAwait(false) is { } info)
                {
                    adminName = (info.Title ?? info.Username)?.Trim();
                    if (!string.IsNullOrWhiteSpace(adminName))
                        ConfigProvider.UpdatePlexTokenInfo(adminName: adminName, accountId: account.Id);
                }

                string ownerIdentifier = account.IsPrimary ? "admin" : (adminName ?? $"account-{account.Id}");
                if (seenNames.Add(ownerIdentifier))
                    results.Add(CreateUserEntry(ownerIdentifier, string.IsNullOrWhiteSpace(adminName) ? "Admin" : adminName, "Admin"));

                if (!string.IsNullOrWhiteSpace(adminName))
                    seenNames.Add(adminName);

                var homeUsers = await plexAuth.GetHomeUsersAsync(account.Token, cancellationToken).ConfigureAwait(false);
                var friends = await plexAuth.GetFriendsAsync(account.Token, cancellationToken).ConfigureAwait(false);
                var sharedUsers = new List<PlexSharedServerUser>();

                foreach (var server in account.Servers)
                    if (!string.IsNullOrWhiteSpace(server.Id))
                        sharedUsers.AddRange(await plexAuth.GetSharedServersAsync(server.Id, account.Token, cancellationToken).ConfigureAwait(false));

                void AddDiscoveredUser(string? rawUsername, string? rawTitle, string role)
                {
                    string? identifier = !string.IsNullOrWhiteSpace(rawUsername) ? rawUsername.Trim() : rawTitle?.Trim();
                    if (
                        string.IsNullOrWhiteSpace(identifier)
                        || (role == "Home" && !string.IsNullOrWhiteSpace(adminName) && string.Equals(rawTitle?.Trim(), adminName, StringComparison.OrdinalIgnoreCase))
                        || !seenNames.Add(identifier)
                    )
                        return;

                    if (!string.IsNullOrWhiteSpace(rawTitle))
                        seenNames.Add(rawTitle.Trim());

                    results.Add(CreateUserEntry(identifier, rawTitle?.Trim() ?? identifier, role));
                }

                foreach (var homeUser in homeUsers)
                    AddDiscoveredUser(homeUser.Username, homeUser.Title, "Home");

                foreach (var friend in friends)
                    AddDiscoveredUser(friend.Username, friend.Title, "Friend");

                foreach (var shared in sharedUsers)
                {
                    string? identifier = !string.IsNullOrWhiteSpace(shared.Username) ? shared.Username.Trim() : shared.Email?.Trim();
                    if (string.IsNullOrWhiteSpace(identifier) || !seenNames.Add(identifier))
                        continue;

                    results.Add(CreateUserEntry(identifier, identifier, "Shared"));
                }
            }

            return Ok(new RelayResponse<object>(Data: results));
        }
        catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
        {
            return StatusCode(502, new RelayResponse<object>(Status: "error", Message: PlexClient.FormatNetworkError(exception, "Plex.tv")));
        }
    }

    #endregion

    #region Automation

    /// <summary>Triggers a partial library scan in Plex for specific series.</summary>
    /// <param name="filter">Comma-separated list of Shoko or AniDB series IDs to filter the operation.</param>
    /// <returns>A response containing the count of successful refresh requests sent.</returns>
    [HttpGet("plex/library/refresh")]
    public async Task<IActionResult> RefreshPlexSeries([FromQuery] string filter)
    {
        if (ValidateFilterOrBadRequest(filter, out var ids) is { } validation)
            return validation;
        if (!PlexClient.IsEnabled)
            return BadRequest(new RelayResponse<object>(Status: "error", Message: "Plex is not configured."));

        int triggeredCount = 0;
        foreach (var id in ids)
            if (MetadataService.GetShokoSeriesByID(id) is { } series)
                foreach (var path in VfsShared.ResolveSeriesVfsPaths(series, MetadataService))
                    if (await PlexClient.RefreshSectionPathAsync(path).ConfigureAwait(false))
                        triggeredCount++;

        return Ok(new RelayResponse<object>(Data: new { triggered = triggeredCount }));
    }

    /// <summary>Triggers a manual metadata refresh in Plex for a comma-separated list of series IDs.</summary>
    /// <param name="filter">Optional comma-separated list of Shoko or AniDB series IDs to filter the operation.</param>
    /// <returns>A task representing the result of the metadata refresh.</returns>
    [HttpGet("plex/metadata/refresh")]
    public async Task<IActionResult> RefreshPlexMetadata([FromQuery] string? filter = null)
    {
        if (ValidatePlexFilterRequest(filter, out var seriesList, out _) is { } guard)
            return guard;

        int refreshedCount = 0;
        var errors = new List<string>();
        var targets = PlexClient.GetConfiguredTargets();

        foreach (var series in seriesList)
        {
            if (series == null)
                continue;

            plexMetadata.InvalidateCache(series.LocalID);

            foreach (var target in targets)
                try
                {
                    var ratingKeys = await PlexClient.FindRatingKeysForShokoSeriesInSectionAsync(series.LocalID, target, MetadataService, HttpContext.RequestAborted).ConfigureAwait(false);
                    if (ratingKeys.Count > 0)
                        foreach (var ratingKey in ratingKeys)
                        {
                            if (await PlexClient.RefreshMetadataAsync(ratingKey, target, HttpContext.RequestAborted).ConfigureAwait(false))
                            {
                                refreshedCount++;
                                Logger.LogInformation(
                                    "Plex: Triggered manual metadata refresh for series -> {Title} [{LocalId}] (RatingKey: {RatingKey}) on {ServerName}",
                                    series.GetDisplayTitle(),
                                    series.LocalID,
                                    ratingKey,
                                    target.ServerName
                                );
                            }
                            else
                                errors.Add($"Failed to refresh metadata for series -> {series.GetDisplayTitle()} [{series.LocalID}] (RatingKey: {ratingKey}) on {target.ServerName}");
                        }
                    else
                        errors.Add($"Rating keys not found in Plex for series -> {series.GetDisplayTitle()} [{series.LocalID}] on {target.ServerName}");
                }
                catch (Exception exception)
                {
                    errors.Add($"Error refreshing metadata for series -> {series.GetDisplayTitle()} [{series.LocalID}] on {target.ServerName}: {exception.Message}");
                }
        }

        return errors.Count > 0 && refreshedCount == 0
            ? BadRequest(new RelayResponse<object>(Status: "error", Message: "Failed to refresh metadata on any target.", Data: new { errors }))
            : Ok(new RelayResponse<object>(Data: new { refreshedCount, errors }));
    }

    /// <summary>Triggers the generation of Plex collections.</summary>
    /// <param name="filter">Optional comma-separated list of Shoko or AniDB IDs.</param>
    /// <param name="assignment">If false, skips assigning series to collections and only applies posters.</param>
    /// <param name="clean">If true, prunes old cached custom posters from Plex's local metadata directory.</param>
    /// <param name="dryRun">If true, previews collection assignments, image uploads, and empty deletions without modifying Plex.</param>
    /// <param name="queue">When <c>true</c>, enqueues the job in Shoko's queue and returns immediately.</param>
    /// <returns>A collection build report.</returns>
    [HttpGet("plex/collections/build")]
    public Task<IActionResult> BuildPlexCollections(
        [FromQuery] string? filter = null,
        [FromQuery] bool assignment = true,
        [FromQuery] bool clean = true,
        [FromQuery] bool dryRun = false,
        [FromQuery] bool queue = false
    )
    {
        if (ValidatePlexFilterRequest(filter, out _, out var filterIds) is { } guard)
            return Task.FromResult(guard);

        string normalizedFilter = string.Join(",", filterIds.Order());
        string filterKey = RelayJobBase.ComputeFilterKey(normalizedFilter);
        return ExecuteQueuedJobAsync<PlexCollectionsJob>(ShokoRelayConstants.TaskPlexCollectionsBuild, queue, job =>
        {
            job.Filter = normalizedFilter;
            job.FilterKey = filterKey;
            job.Assignment = assignment;
            job.Clean = clean;
            job.DryRun = dryRun;
        });
    }

    /// <summary>Sets or removes lock flags on Plex collection metadata fields (<c>title</c>, <c>titleSort</c>, and <c>summary</c>).</summary>
    /// <param name="locked">When <c>true</c>, locks the selected fields; when <c>false</c> (default), unlocks them.</param>
    /// <param name="fields">Optional comma-separated field names among <c>title</c>, <c>titleSort</c>, and <c>summary</c>. Defaults to all three.</param>
    /// <param name="filter">Optional comma-separated list of Shoko or AniDB series IDs to limit to matching collections.</param>
    /// <param name="libraryName">Optional Plex library section title filter.</param>
    /// <param name="dryRun">When <c>true</c>, previews lock changes without modifying Plex.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A summary of processed, updated, and skipped collections.</returns>
    [HttpPost("plex/collections/locks")]
    public async Task<IActionResult> SetPlexCollectionLocks(
        [FromQuery] bool locked = false,
        [FromQuery] string? fields = null,
        [FromQuery] string? filter = null,
        [FromQuery] string? libraryName = null,
        [FromQuery] bool dryRun = false,
        CancellationToken cancellationToken = default
    )
    {
        if (!PlexClient.IsEnabled)
            return BadRequest(new RelayResponse<object>(Status: "error", Message: "Plex server configuration is missing or no library selected."));

        var selectedFields = new List<string>();
        if (string.IsNullOrWhiteSpace(fields))
            selectedFields.AddRange(PlexCollections.MetadataLockFields);
        else
        {
            var seenFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawField in fields.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string? canonicalField = PlexCollections.MetadataLockFields.FirstOrDefault(allowed => string.Equals(allowed, rawField, StringComparison.OrdinalIgnoreCase));
                if (canonicalField == null)
                    return BadRequest(new RelayResponse<object>(Status: "error", Message: $"Invalid collection field '{rawField}'. Allowed fields: {string.Join(", ", PlexCollections.MetadataLockFields)}."));

                if (seenFields.Add(canonicalField))
                    selectedFields.Add(canonicalField);
            }
        }

        var targets = PlexClient.GetConfiguredTargets();
        if (!string.IsNullOrWhiteSpace(libraryName))
        {
            string trimmedLibrary = libraryName.Trim();
            targets = [.. targets.Where(target => string.Equals(target.Title, trimmedLibrary, StringComparison.OrdinalIgnoreCase))];
            if (targets.Count == 0)
                return NotFound(new RelayResponse<object>(Status: "error", Message: $"Plex library '{trimmedLibrary}' was not found."));
        }

        List<IShokoSeries> filterSeries = [];
        if (!string.IsNullOrWhiteSpace(filter))
        {
            if (ValidatePlexFilterRequest(filter, out var resolvedSeries, out _) is { } guard)
                return guard;
            filterSeries = [.. resolvedSeries.OfType<IShokoSeries>()];
        }

        var (processed, updated, skipped, errors) = (0, 0, 0, 0);
        var items = new List<object>();
        var errorsList = new List<string>();
        string logPrefix = dryRun ? "[DRYRUN] " : string.Empty;
        string actionVerb = locked ? "Locking" : "Unlocking";

        await SyncHelper.SyncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var target in targets)
            {
                using var overrideScope = ConfigProvider.BeginAgentOverrideScope(target.Agent);
                List<PlexMetadataItem> collections;
                try
                {
                    collections = await PlexClient.GetSectionCollectionsAsync(target, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
                {
                    string errorDetail = PlexClient.FormatNetworkError(exception);
                    errors++;
                    errorsList.Add($"[{target.Title}] {errorDetail}");
                    Logger.LogWarning("PlexCollections: Failed to query collections in '{Title}' on {ServerName} -> {Error}", target.Title, target.ServerName, errorDetail);
                    continue;
                }

                if (filterSeries.Count > 0)
                {
                    var allowedTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    bool isMovieTarget = target.LibraryType == PlexLibraryType.Movie;
                    foreach (var series in filterSeries)
                    {
                        if (plexMetadata.GetCollectionName(series, isMovie: isMovieTarget) is { Length: > 0 } collectionName)
                            allowedTitles.Add(collectionName);
                        if (series.TopLevelGroup is { } group)
                        {
                            if (TextHelper.ResolveCollectionTitle(group) is { Length: > 0 } resolvedTitle)
                                allowedTitles.Add(resolvedTitle);
                            if (group.PreferredTitle?.Value is { Length: > 0 } preferredTitle)
                                allowedTitles.Add(preferredTitle);
                        }
                    }

                    collections = [.. collections.Where(collection => !string.IsNullOrWhiteSpace(collection.Title) && allowedTitles.Contains(collection.Title))];
                }

                var collectionEntries = collections
                    .Select(collection => (Parsed: int.TryParse(collection.RatingKey, out int ratingKey), RatingKey: ratingKey, Item: collection))
                    .Where(entry => entry.Parsed && entry.RatingKey > 0)
                    .ToList();

                if (collectionEntries.Count == 0)
                    continue;

                var lockedFieldsByCollection = await plexCollections.GetLockedFieldsMapAsync(collectionEntries.Select(entry => entry.RatingKey), target, cancellationToken).ConfigureAwait(false);

                foreach (var (_, ratingKey, collectionItem) in collectionEntries)
                {
                    processed++;
                    string collectionTitle = collectionItem.Title ?? "Unknown";

                    if (!lockedFieldsByCollection.TryGetValue(ratingKey, out var currentLockedFields))
                    {
                        errors++;
                        errorsList.Add($"[{target.Title}] Failed to read lock state for '{collectionTitle}' (RatingKey: {ratingKey})");
                        continue;
                    }

                    var fieldsToChange = selectedFields.Where(field => locked ? !currentLockedFields.Contains(field) : currentLockedFields.Contains(field)).ToList();
                    if (fieldsToChange.Count == 0)
                    {
                        skipped++;
                        continue;
                    }

                    if (dryRun || await plexCollections.SetCollectionFieldLocksAsync(ratingKey, fieldsToChange, locked, target, cancellationToken).ConfigureAwait(false))
                    {
                        updated++;
                        items.Add(
                            new
                            {
                                library = target.Title,
                                server = target.ServerName,
                                collection = collectionTitle,
                                ratingKey,
                                fields = fieldsToChange,
                            }
                        );
                        Logger.LogInformation(
                            "PlexCollections: {Prefix}{Action} [{Fields}] on collection '{Title}' (RatingKey: {RatingKey}) in '{Library}'",
                            logPrefix,
                            actionVerb,
                            string.Join(", ", fieldsToChange),
                            collectionTitle,
                            ratingKey,
                            target.Title
                        );
                    }
                    else
                    {
                        errors++;
                        errorsList.Add($"[{target.Title}] Failed to {(locked ? "lock" : "unlock")} fields for '{collectionTitle}' (RatingKey: {ratingKey})");
                    }
                }
            }
        }
        finally
        {
            SyncHelper.SyncLock.Release();
        }

        return Ok(
            new RelayResponse<object>(
                Data: new
                {
                    locked,
                    dryRun,
                    fields = selectedFields,
                    processed,
                    updated,
                    skipped,
                    errors,
                    items,
                    errorsList,
                }
            )
        );
    }

    /// <summary>Updates ratings in Plex based on Shoko metadata.</summary>
    /// <param name="filter">Optional comma-separated list of Shoko or AniDB series IDs to filter the operation.</param>
    /// <param name="dryRun">If true, previews rating changes without modifying Plex.</param>
    /// <param name="queue">When <c>true</c>, enqueues the job in Shoko's queue and returns immediately.</param>
    /// <returns>A ratings update report.</returns>
    [HttpGet("plex/ratings/apply")]
    public Task<IActionResult> ApplyAudienceRatings([FromQuery] string? filter = null, [FromQuery] bool dryRun = false, [FromQuery] bool queue = false)
    {
        if (ValidatePlexFilterRequest(filter, out _, out var filterIds) is { } guard)
            return Task.FromResult(guard);

        string normalizedFilter = string.Join(",", filterIds.Order());
        string filterKey = RelayJobBase.ComputeFilterKey(normalizedFilter);
        return ExecuteQueuedJobAsync<PlexRatingsJob>(ShokoRelayConstants.TaskPlexRatingsApply, queue, job =>
        {
            job.Filter = normalizedFilter;
            job.FilterKey = filterKey;
            job.DryRun = dryRun;
        });
    }

    /// <summary>Synchronizes Plex-generated episode screenshots back to Shoko.</summary>
    /// <param name="filter">Optional comma-separated list of Shoko or AniDB series IDs to filter the operation.</param>
    /// <param name="queue">When <c>true</c>, enqueues the job in Shoko's queue and returns immediately.</param>
    /// <returns>A task representing the result of the image synchronization run.</returns>
    [HttpGet("plex/images/sync")]
    public Task<IActionResult> SyncPlexImages([FromQuery] string? filter = null, [FromQuery] bool queue = false)
    {
        if (ValidatePlexFilterRequest(filter, out _, out var filterIds) is { } guard)
            return Task.FromResult(guard);

        string normalizedFilter = string.Join(",", filterIds.Order());
        string filterKey = RelayJobBase.ComputeFilterKey(normalizedFilter);
        return ExecuteQueuedJobAsync<PlexImagesSyncJob>(ShokoRelayConstants.TaskPlexImagesSync, queue, job =>
        {
            job.Filter = normalizedFilter;
            job.FilterKey = filterKey;
        });
    }

    /// <summary>Triggers collection, rating, and image sync automation back-to-back.</summary>
    /// <param name="queue">When <c>true</c>, enqueues the job in Shoko's queue and returns immediately.</param>
    /// <returns>A task representing the result of the automation run.</returns>
    [HttpGet("plex/automation/run")]
    public Task<IActionResult> RunPlexAutomationNow([FromQuery] bool queue = false) =>
        !PlexClient.IsEnabled
            ? Task.FromResult<IActionResult>(BadRequest(new RelayResponse<object>(Status: "error", Message: "Plex configuration missing.")))
            : ExecuteQueuedJobAsync<PlexAutomationJob>(ShokoRelayConstants.TaskPlexAutomationRun, queue);

    #endregion

    #region Webhook

    /// <summary>Handles scrobble, rating, and progress events from Plex webhooks.</summary>
    /// <returns>Webhook result status.</returns>
    [AllowAnonymous]
    [HttpPost("plex/webhook")]
    public async Task<IActionResult> PluginPlexWebhook()
    {
        if (!Settings.Automation.AutoScrobble)
            return Ok(new { status = "ignored", reason = "auto_scrobble_disabled" });

        // Extract and parses the raw JSON payload from the Plex webhook request stream
        string? payloadJson;
        if (Request.HasFormContentType && Request.Form.TryGetValue("payload", out var payloadForm))
            payloadJson = payloadForm.ToString();
        else
        {
            using var reader = new StreamReader(Request.Body, leaveOpen: true);
            payloadJson = await reader.ReadToEndAsync().ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(payloadJson))
            return BadRequest(new { status = "error", message = "invalid payload" });

        PlexWebhookPayload? webhookEvent = null;
        try
        {
            // Case sensitive to prevent a type conflict between "guid" (string) and "Guid" (array)
            webhookEvent = JsonSerializer.Deserialize<PlexWebhookPayload>(payloadJson, s_webhookJsonOptions);
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Plex: Failed to deserialize webhook payload. Raw JSON: {Json}", payloadJson);
        }

        if (webhookEvent?.Metadata == null)
            return BadRequest(new { status = "error", message = "invalid payload" });

        bool isScrobble = string.Equals(webhookEvent.Event, "media.scrobble", StringComparison.OrdinalIgnoreCase);
        bool isRate = string.Equals(webhookEvent.Event, "media.rate", StringComparison.OrdinalIgnoreCase);
        bool isProgress = string.Equals(webhookEvent.Event, "media.stop", StringComparison.OrdinalIgnoreCase) || string.Equals(webhookEvent.Event, "media.pause", StringComparison.OrdinalIgnoreCase);

        if (!(isScrobble || (isProgress && Settings.Automation.ShokoSyncWatchedIncludeProgress) || (isRate && Settings.Automation.ShokoSyncWatchedIncludeRatings)))
            return Ok(new { status = "ignored", reason = "unsupported_event_type" });

        // Validate the incoming webhook request source against known servers and authorized users
        bool allowed = false;
        string reason = "";
        string? mappedShokoUser = null;

        var owningAccount = ConfigProvider.FindAccountByServerUuid(webhookEvent.Server?.Uuid);
        if (owningAccount == null)
            reason = "unrecognized_server_uuid";
        else
        {
            var plexUser = webhookEvent.Account?.Title?.Trim();
            if (string.IsNullOrWhiteSpace(plexUser))
                reason = "empty_account_title";
            else
            {
                var userType = Settings.Automation.ShokoSyncWatchedUserType;
                string? adminName = string.IsNullOrWhiteSpace(owningAccount.AdminUsername) ? null : owningAccount.AdminUsername;
                if (string.IsNullOrEmpty(adminName) && (webhookEvent.Owner == true || ConfigProvider.GetUserMappingEntries().Count > 0))
                {
                    try
                    {
                        if (await plexAuth.GetAccountInfoAsync(owningAccount.Token, HttpContext.RequestAborted).ConfigureAwait(false) is { } accountInfo)
                        {
                            adminName = accountInfo.Title ?? accountInfo.Username;
                            if (!string.IsNullOrWhiteSpace(adminName))
                                ConfigProvider.UpdatePlexTokenInfo(adminName: adminName, accountId: owningAccount.Id);
                        }
                    }
                    catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, HttpContext.RequestAborted)) { }
                }

                string? accountIdText = webhookEvent.Account?.Id is > 0 ? webhookEvent.Account.Id.Value.ToString() : null;
                mappedShokoUser = ConfigProvider.ResolveMappedShokoUsername(plexUser, adminName, webhookEvent.Owner == true, owningAccount.IsPrimary)
                    ?? (accountIdText != null ? ConfigProvider.ResolveMappedShokoUsername(accountIdText, adminName, webhookEvent.Owner == true, owningAccount.IsPrimary) : null);
                bool isMapped = mappedShokoUser != null;

                if (userType == SyncUserType.None)
                    reason = "sync_users_set_to_none";
                else if (webhookEvent.Owner == true && (string.IsNullOrEmpty(adminName) || string.Equals(plexUser, adminName, StringComparison.OrdinalIgnoreCase)))
                {
                    bool adminAllowed = userType is SyncUserType.All or SyncUserType.Admin || (userType == SyncUserType.Mapped && isMapped);
                    allowed = adminAllowed;
                    reason = !adminAllowed ? "admin_excluded_by_config" : (string.IsNullOrEmpty(adminName) ? "allowed_owner_identity_assumed" : "allowed_admin");
                }
                else if (userType is SyncUserType.All or SyncUserType.Mapped && isMapped)
                    allowed = true;
                else
                    reason = $"user_not_authorized ({plexUser})";
            }
        }

        if (!allowed)
        {
            Logger.LogInformation("Plex: Webhook ignored -> {Reason} | User: {User} | Event: {Event}", reason, webhookEvent.Account?.Title, webhookEvent.Event);
            return Ok(new { status = "ignored", reason });
        }

        int? shokoEpisodeId = PlexHelper.ExtractShokoEpisodeIdFromGuid(webhookEvent.Metadata.Guid);
        if (!shokoEpisodeId.HasValue)
            return Ok(new { status = "ignored", reason = "no_shoko_guid" });

        var shokoEpisode = MetadataService.GetShokoEpisodeByID(shokoEpisodeId.Value);
        if (shokoEpisode == null)
            return Ok(new { status = "ignored", reason = "episode_not_found" });

        var user = !string.IsNullOrWhiteSpace(mappedShokoUser) ? userService.GetUserByUsername(mappedShokoUser) : userService.GetUsers().OrderBy(shokoUser => shokoUser.LocalID).FirstOrDefault();
        if (user == null)
        {
            if (!string.IsNullOrWhiteSpace(mappedShokoUser))
            {
                Logger.LogWarning("Plex: Webhook ignored -> mapped Shoko user '{ShokoUser}' not found for Plex user '{PlexUser}'", mappedShokoUser, webhookEvent.Account?.Title);
                return Ok(new { status = "ignored", reason = "mapped_shoko_user_not_found" });
            }
            return Ok(new { status = "ignored", reason = "no_shoko_user" });
        }

        bool isMovie = string.Equals(webhookEvent.Metadata.Type, "movie", StringComparison.OrdinalIgnoreCase);
        string typeLabel = isMovie ? "movie" : "episode";
        string itemTitle = isMovie ? (webhookEvent.Metadata.Title ?? shokoEpisode.Series?.GetDisplayTitle() ?? "Unknown") : $"S{webhookEvent.Metadata.ParentIndex ?? 0:D2}E{webhookEvent.Metadata.Index ?? 0:D2}";
        string seriesName = webhookEvent.Metadata.GrandparentTitle ?? shokoEpisode.Series?.GetDisplayTitle() ?? "Unknown Series";

        if (isRate)
        {
            if (webhookEvent.Metadata.UserRating is > 0)
            {
                double clampedRating = Math.Clamp(webhookEvent.Metadata.UserRating.Value, 1.0, 10.0);
                await userDataService.RateEpisode(shokoEpisode, user, clampedRating).ConfigureAwait(false);
                Logger.LogInformation("Plex: Rating applied -> user='{User}', series='{Series}', {Type}='{Item}', rating={Rating}", webhookEvent.Account?.Title, seriesName, typeLabel, itemTitle, clampedRating);
                return Ok(new { status = "ok", rated = true });
            }

            await userDataService.UnrateEpisode(shokoEpisode, user).ConfigureAwait(false);
            Logger.LogInformation("Plex: Rating removed -> user='{User}', series='{Series}', {Type}='{Item}'", webhookEvent.Account?.Title, seriesName, typeLabel, itemTitle);
            return Ok(new { status = "ok", rated = false });
        }

        DateTime? watchedAt = webhookEvent.Metadata.LastViewedAt > 0 ? DateTimeOffset.FromUnixTimeSeconds(webhookEvent.Metadata.LastViewedAt.Value).UtcDateTime : null;

        if (isProgress)
        {
            if (SyncHelper.IsWatched(userDataService.GetEpisodeUserData(shokoEpisode, user)))
                return Ok(new { status = "ignored", reason = "already_watched" });

            if (webhookEvent.Metadata.ViewOffset.HasValue && webhookEvent.Metadata.ViewOffset.Value > 0)
            {
                var update = new VideoUserDataUpdate { ProgressPosition = TimeSpan.FromMilliseconds(webhookEvent.Metadata.ViewOffset.Value), LastUpdatedAt = DateTime.UtcNow };
                foreach (var video in shokoEpisode.Videos ?? [])
                    await userDataService.SaveVideoUserData(video, user, update, VideoUserDataSaveReason.PlaybackProgress).ConfigureAwait(false);

                Logger.LogInformation(
                    "Plex: Progress updated -> user='{User}', series='{Series}', {Type}='{Item}', offset={Offset}",
                    webhookEvent.Account?.Title,
                    seriesName,
                    typeLabel,
                    itemTitle,
                    TimeSpan.FromMilliseconds(webhookEvent.Metadata.ViewOffset.Value)
                );
                return Ok(new { status = "ok", progress_updated = true });
            }
            return Ok(new { status = "ignored", reason = "no_view_offset" });
        }

        if (isScrobble && Settings.Automation.ShokoSyncWatchedIgnoreRewatches && SyncHelper.IsWatched(userDataService.GetEpisodeUserData(shokoEpisode, user)))
        {
            Logger.LogInformation("Plex: Scrobble ignored (already watched) -> user='{User}', series='{Series}', {Type}='{Item}'", webhookEvent.Account?.Title, seriesName, typeLabel, itemTitle);
            return Ok(new { status = "ignored", reason = "already_watched" });
        }

        var saved = await userDataService.SetEpisodeWatchedStatus(shokoEpisode, user, true, watchedAt, videoReason: VideoUserDataSaveReason.PlaybackEnd).ConfigureAwait(false);
        if (saved != null)
            Logger.LogInformation("Plex: Scrobble applied -> user='{User}', series='{Series}', {Type}='{Item}'", webhookEvent.Account?.Title, seriesName, typeLabel, itemTitle);
        return Ok(new { status = "ok", marked = saved != null });
    }

    #endregion
}
