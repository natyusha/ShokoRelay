using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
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
/// <param name="collectionService">Collection build and asset service.</param>
/// <param name="plexMetadata">Plex metadata mapper.</param>
/// <param name="fileSystem">Shoko file system service.</param>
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
    CollectionService collectionService,
    PlexMetadata plexMetadata,
    IFileSystem fileSystem,
    ILogger<PlexController> logger
) : ShokoRelayBaseController(configProvider, metadataService, plexClient, logger)
{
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
                string? adminName = await plexAuth.GetOrRefreshAccountNameAsync(account.Token, account.AdminUsername, account.Id, cancellationToken).ConfigureAwait(false);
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
        foreach (var seriesId in ids)
            if (MetadataService.GetShokoSeriesByID(seriesId) is { } series)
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
        return ExecuteFilteredJobAsync<PlexCollectionsJob>(ShokoRelayConstants.TaskPlexCollectionsBuild, queue, filterIds, (job, normalizedFilter, filterKey) =>
        {
            job.Filter = normalizedFilter;
            job.FilterKey = filterKey;
            job.Assignment = assignment;
            job.Clean = clean;
            job.DryRun = dryRun;
        });
    }

    /// <summary>Sets or removes lock flags on Plex collection metadata fields (<c>title</c>, <c>titleSort</c>, <c>summary</c>, <c>contentRating</c>, and <c>theme</c>).</summary>
    /// <param name="locked">When <c>true</c>, locks the selected fields; when <c>false</c> (default), unlocks them.</param>
    /// <param name="fields">Optional comma-separated field names among <c>title</c>, <c>titleSort</c>, <c>summary</c>, <c>contentRating</c>, and <c>theme</c>. Defaults to all five.</param>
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
        if (ValidateCollectionTargetFilter(filter, libraryName, out var targets, out var filterSeries) is { } guard)
            return guard;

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

        await SyncHelper.SyncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await plexCollections
                .SetCollectionLocksAsync(locked, selectedFields, targets, filterSeries, ConfigProvider, plexMetadata, MetadataService, dryRun, cancellationToken)
                .ConfigureAwait(false);
            return Ok(new RelayResponse<CollectionLocksResult>(Data: result));
        }
        finally
        {
            SyncHelper.SyncLock.Release();
        }
    }

    /// <summary>Removes all uploaded Plex collection images and themes from the configured Plex Data Path and clears matching entries from <c>collections_shokorelay.cache</c>.</summary>
    /// <param name="filter">Optional comma-separated list of Shoko or AniDB series IDs to limit to matching collections.</param>
    /// <param name="libraryName">Optional Plex library section title filter.</param>
    /// <param name="dryRun">When <c>true</c>, previews deletions without removing files, modifying Plex, or saving the cache.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A summary of cleared collection images, themes, and cache entries.</returns>
    [HttpDelete("plex/collections/assets")]
    public async Task<IActionResult> ClearPlexCollectionAssets(
        [FromQuery] string? filter = null,
        [FromQuery] string? libraryName = null,
        [FromQuery] bool dryRun = false,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(Settings.Advanced.PlexMetadataPath) || !fileSystem.DirectoryExists(Settings.Advanced.PlexMetadataPath))
            return BadRequest(new RelayResponse<object>(Status: "error", Message: "Plex Data Path is not configured or does not exist."));

        if (ValidateCollectionTargetFilter(filter, libraryName, out var targets, out var filterSeries) is { } guard)
            return guard;

        bool isUnfilteredGlobal = filterSeries.Count == 0 && string.IsNullOrWhiteSpace(libraryName);
        await SyncHelper.SyncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await collectionService.ClearCollectionAssetsAsync(targets, filterSeries, isUnfilteredGlobal, dryRun, cancellationToken).ConfigureAwait(false);
            return Ok(new RelayResponse<ClearCollectionAssetsResult>(Data: result));
        }
        finally
        {
            SyncHelper.SyncLock.Release();
        }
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
        return ExecuteFilteredJobAsync<PlexRatingsJob>(ShokoRelayConstants.TaskPlexRatingsApply, queue, filterIds, (job, normalizedFilter, filterKey) =>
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
        return ExecuteFilteredJobAsync<PlexImagesSyncJob>(ShokoRelayConstants.TaskPlexImagesSync, queue, filterIds, static (job, normalizedFilter, filterKey) =>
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

    #region Internal Helpers

    /// <summary>Validates Plex library target selection and optional Shoko/AniDB series filter parameters.</summary>
    /// <param name="filter">Optional comma-separated list of Shoko or AniDB series IDs.</param>
    /// <param name="libraryName">Optional Plex library section title filter.</param>
    /// <param name="targets">Resolved Plex library targets (output).</param>
    /// <param name="filterSeries">Resolved Shoko series list when <paramref name="filter"/> is supplied (output).</param>
    /// <returns>An error <see cref="IActionResult"/> if validation failed; otherwise, <c>null</c>.</returns>
    private IActionResult? ValidateCollectionTargetFilter(string? filter, string? libraryName, out List<PlexLibraryTarget> targets, out List<IShokoSeries> filterSeries)
    {
        targets = [];
        filterSeries = [];
        if (!PlexClient.IsEnabled)
            return BadRequest(new RelayResponse<object>(Status: "error", Message: "Plex server configuration is missing or no library selected."));

        var resolvedTargets = PlexClient.GetConfiguredTargets();
        if (!string.IsNullOrWhiteSpace(libraryName))
        {
            string trimmedLibrary = libraryName.Trim();
            targets = [.. resolvedTargets.Where(target => string.Equals(target.Title, trimmedLibrary, StringComparison.OrdinalIgnoreCase))];
            if (targets.Count == 0)
                return NotFound(new RelayResponse<object>(Status: "error", Message: $"Plex library '{trimmedLibrary}' was not found."));
        }
        else
            targets = [.. resolvedTargets];

        if (!string.IsNullOrWhiteSpace(filter))
        {
            if (ValidatePlexFilterRequest(filter, out var resolvedSeries, out _) is { } guard)
                return guard;
            filterSeries = [.. resolvedSeries.OfType<IShokoSeries>()];
        }

        return null;
    }

    #endregion
}
