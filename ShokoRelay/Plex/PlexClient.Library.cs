using ShokoRelay.Sync;

namespace ShokoRelay.Plex;

public partial class PlexClient
{
    #region Library & Section

    /// <summary>Finds Plex library targets that match the given Shoko VFS path, returning the target and the mapped path to refresh.</summary>
    /// <param name="path">The Shoko-side filesystem path.</param>
    /// <returns>A list of matching targets and their localized paths.</returns>
    public List<(PlexLibraryTarget Target, string PathToRefresh)> GetMatchingTargetsForPath(string path)
    {
        var results = new List<(PlexLibraryTarget Target, string PathToRefresh)>();
        if (string.IsNullOrWhiteSpace(path))
            return results;

        string mapped = MapShokoPathToPlexPath(path);
        string normalizedMappedPath = PlexHelper.NormalizePathForPlex(mapped);
        var allTargets = GetConfiguredTargets();

        var exactMatches = allTargets
            .Where(target =>
                target.Locations.Any(location =>
                {
                    string normalizedLocation = PlexHelper.NormalizePathForPlex(location);
                    return normalizedMappedPath.Equals(normalizedLocation, StringComparison.OrdinalIgnoreCase) || normalizedMappedPath.StartsWith(normalizedLocation + "/", StringComparison.OrdinalIgnoreCase);
                })
            )
            .ToList();
        if (exactMatches.Count > 0)
            return [.. exactMatches.Select(target => (target, mapped))];

        // If Path Mappings aren't configured, safely infer the correct Plex path by matching the VFS root name to Plex's configured library locations.
        string vfsRootName = VfsShared.ResolveRootFolderName();
        string movieRootName = VfsShared.ResolveMovieRootFolderName();

        int GetRootIndex(string rootName) =>
            normalizedMappedPath.StartsWith(rootName + "/", StringComparison.OrdinalIgnoreCase) ? 0 : normalizedMappedPath.IndexOf($"/{rootName}/", StringComparison.OrdinalIgnoreCase);

        int vfsIndex = GetRootIndex(movieRootName);
        string? activeRootName = vfsIndex >= 0 ? movieRootName : ((vfsIndex = GetRootIndex(vfsRootName)) >= 0 ? vfsRootName : null);

        if (vfsIndex >= 0 && activeRootName != null)
        {
            int tokenLength = vfsIndex == 0 ? activeRootName.Length + 1 : activeRootName.Length + 2;
            string relativeSuffix = normalizedMappedPath[(vfsIndex + tokenLength)..];

            // Extract Shoko's parent directory name preceding the VFS root
            string shokoParentName =
                vfsIndex > 0 && normalizedMappedPath.LastIndexOf('/', vfsIndex - 1) is int parentStartIndex && parentStartIndex >= 0 ? normalizedMappedPath[(parentStartIndex + 1)..vfsIndex] : "";

            var potentialFallbacks = new List<(PlexLibraryTarget Target, string GuessedPath, bool IsParentMatch)>();

            foreach (var target in allTargets)
            foreach (var location in target.Locations)
            {
                string normalizedLocation = PlexHelper.NormalizePathForPlex(location);
                string locationSuffix = $"/{activeRootName}";

                if (normalizedLocation.EndsWith(locationSuffix, StringComparison.OrdinalIgnoreCase) || string.Equals(normalizedLocation, activeRootName, StringComparison.OrdinalIgnoreCase))
                {
                    // Detect Plex's native directory separator and format the path to match the target OS
                    char plexSeparator = location.Contains('\\') ? '\\' : '/';
                    string nativeSuffix = relativeSuffix.Replace('/', plexSeparator);
                    string guessedPath = $"{location.TrimEnd('\\', '/')}{plexSeparator}{nativeSuffix}";

                    // Extract Plex's parent directory name preceding the VFS root
                    int plexEndIndex = normalizedLocation.LastIndexOf(locationSuffix, StringComparison.OrdinalIgnoreCase);
                    string plexParentName =
                        plexEndIndex > 0 && normalizedLocation.LastIndexOf('/', plexEndIndex - 1) is int plexStartIndex && plexStartIndex >= 0 ? normalizedLocation[(plexStartIndex + 1)..plexEndIndex] : "";

                    bool isParentMatch = !string.IsNullOrEmpty(shokoParentName) && string.Equals(shokoParentName, plexParentName, StringComparison.OrdinalIgnoreCase);
                    potentialFallbacks.Add((target, guessedPath, isParentMatch));
                }
            }

            // Filter to only parent-matching locations if any exist; otherwise fallback to broad scan
            bool hasParentMatch = potentialFallbacks.Any(fallback => fallback.IsParentMatch);
            results.AddRange(potentialFallbacks.Where(fallback => !hasParentMatch || fallback.IsParentMatch).Select(fallback => (fallback.Target, fallback.GuessedPath)));
        }

        return results;
    }

    /// <summary>Request Plex to refresh a specific filesystem path, optimized to matching sections with an automatic path mapping fallback.</summary>
    /// <param name="path">The Shoko-side filesystem path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if at least one refresh request was successful.</returns>
    public async Task<bool> RefreshSectionPathAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(path))
            return false;

        var targets = GetMatchingTargetsForPath(path);
        bool anyOk = false;

        foreach (var (target, guessedPath) in targets)
        {
            try
            {
                using var request = CreateRequest(HttpMethod.Post, $"/library/sections/{target.SectionId}/refresh?path={Uri.EscapeDataString(guessedPath)}", target.ServerUrl);
                using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    anyOk = true;
                    logger.LogDebug("PlexClient: refresh triggered for -> '{Path}' on {ServerUrl}:{SectionId}", guessedPath, target.ServerUrl, target.SectionId);
                }
                else
                    logger.LogWarning("PlexClient: refresh failed ({StatusCode}) for folder -> '{Path}' in section {SectionId}", response.StatusCode, guessedPath, target.SectionId);
            }
            catch (Exception exception) when (IsNetworkOrTimeoutError(exception, cancellationToken))
            {
                logger.LogWarning("PlexClient: Refresh failed for '{Path}' in section {SectionId} -> {Message}", guessedPath, target.SectionId, FormatNetworkError(exception));
            }
        }

        if (!anyOk && targets.Count == 0)
            logger.LogWarning(
                "PlexClient: Path '{Path}' does not match any known Plex library locations! If Plex and Shoko run on different filesystems, please configure Path Mappings in the Shoko Relay dashboard.",
                PlexHelper.NormalizePathForPlex(MapShokoPathToPlexPath(path))
            );

        return anyOk;
    }

    /// <summary>Request Plex to re-run the metadata agent for a specific item (e.g., to fix missing initial metadata).</summary>
    /// <param name="ratingKey">The Plex rating key.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the refresh request was successful.</returns>
    public Task<bool> RefreshMetadataAsync(int ratingKey, PlexLibraryTarget target, CancellationToken cancellationToken = default) =>
        PutMetadataCommandAsync(ratingKey, "refresh", "Metadata refresh", target, cancellationToken);

    /// <summary>Triggers a Plex metadata refresh across all configured library targets for the specified Shoko series ID.</summary>
    /// <param name="shokoSeriesId">The Shoko series ID.</param>
    /// <param name="metadataService">Shoko metadata service.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The count of rating keys refreshed.</returns>
    public async Task<int> RefreshSeriesMetadataAsync(int shokoSeriesId, IMetadataService metadataService, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled || shokoSeriesId <= 0)
            return 0;

        int refreshed = 0;
        foreach (var target in GetConfiguredTargets())
        {
            var ratingKeys = await FindRatingKeysForShokoSeriesInSectionAsync(shokoSeriesId, target, metadataService, cancellationToken).ConfigureAwait(false);
            foreach (var ratingKey in ratingKeys)
                if (await RefreshMetadataAsync(ratingKey, target, cancellationToken).ConfigureAwait(false))
                    refreshed++;
        }
        return refreshed;
    }

    /// <summary>Request Plex to analyze the media for a specific item (e.g., to regenerate thumbnails or detect stream changes after a file replacement).</summary>
    /// <param name="ratingKey">The Plex rating key.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the analyze request was successful.</returns>
    public Task<bool> AnalyzeItemAsync(int ratingKey, PlexLibraryTarget target, CancellationToken cancellationToken = default) =>
        PutMetadataCommandAsync(ratingKey, "analyze", "Media analysis", target, cancellationToken);

    /// <summary>Evaluates and safely empties the trash for a given Plex library section based on a percentage threshold of items.</summary>
    /// <param name="target">The target Plex library.</param>
    /// <param name="threshold">The maximum allowed percentage of trashed items (1-100).</param>
    /// <param name="dryRun">If true, prevents the actual empty trash command from being sent.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A tuple containing success status, the list of trashed item display names, and a status message.</returns>
    public async Task<(bool Success, List<string> TrashedItems, string Message)> EmptyTrashWithSafetyAsync(PlexLibraryTarget target, int threshold, bool dryRun, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled || target == null || threshold <= 0)
            return (false, [], "Threshold is 0 or Plex is disabled.");

        try
        {
            int typeId = target.LibraryType == PlexLibraryType.Movie ? PlexConstants.TypeMovie : PlexConstants.TypeEpisode;

            // Get Total Library Size at the episode/movie level
            using var totalRequest = CreateRequest(HttpMethod.Get, $"/library/sections/{target.SectionId}/all?type={typeId}&X-Plex-Container-Start=0&X-Plex-Container-Size=0", target.ServerUrl);
            using var totalResponse = await httpClient.SendAsync(totalRequest, cancellationToken).ConfigureAwait(false);
            var totalContainer = await PlexApi.ReadContainerAsync(totalResponse, cancellationToken).ConfigureAwait(false);
            int totalSize = totalContainer?.TotalSize ?? totalContainer?.Size ?? 0;

            if (totalSize == 0)
                return (false, [], "Library is empty or unreachable.");

            // Get Trashed Items
            var trashedItems = new List<string>();
            var (start, trashedSize) = (0, 0);
            while (true)
            {
                using var trashRequest = CreateRequest(
                    HttpMethod.Get,
                    $"/library/sections/{target.SectionId}/all?type={typeId}&trash=1&X-Plex-Container-Start={start}&X-Plex-Container-Size=200",
                    target.ServerUrl
                );
                using var trashResponse = await httpClient.SendAsync(trashRequest, cancellationToken).ConfigureAwait(false);
                var trashContainer = await PlexApi.ReadContainerAsync(trashResponse, cancellationToken).ConfigureAwait(false);

                trashedSize = trashContainer?.TotalSize ?? trashContainer?.Size ?? trashedSize;

                if (trashContainer?.Metadata == null || trashContainer.Metadata.Count == 0)
                    break;

                foreach (var item in trashContainer.Metadata)
                {
                    string displayName = target.LibraryType == PlexLibraryType.Movie ? item.Title ?? "Unknown" : $"[{item.GrandparentTitle}] S{item.ParentIndex ?? 0:D2}E{item.Index ?? 0:D2} - {item.Title}";
                    trashedItems.Add(displayName);
                }

                trashedSize = trashContainer.TotalSize ?? trashContainer.Size ?? trashedItems.Count;

                if (trashedItems.Count >= trashedSize)
                    break;
                start += 200;
            }

            if (trashedSize == 0)
                return (true, [], "Trash is already empty.");

            double percent = (double)trashedSize / totalSize * 100;

            // Critical guard: if a network mount drops entirely, 100% of the library is trashed. Always abort regardless of threshold setting.
            if (percent >= 100)
                return (false, trashedItems, "Catastrophic failure detected: 100% of library is trashed. Aborting to prevent data loss.");

            if (percent > threshold)
                return (false, trashedItems, $"Safety threshold exceeded. {trashedSize}/{totalSize} ({percent:F1}%) items trashed (Limit: {threshold}%).");

            if (!dryRun)
            {
                using var emptyRequest = CreateRequest(HttpMethod.Put, $"/library/sections/{target.SectionId}/emptyTrash", target.ServerUrl);
                using var emptyResponse = await httpClient.SendAsync(emptyRequest, cancellationToken).ConfigureAwait(false);
                if (!emptyResponse.IsSuccessStatusCode)
                    return (false, trashedItems, $"Plex API rejected the empty trash request: {emptyResponse.StatusCode}");
            }

            return (true, trashedItems, $"Successfully processed {trashedSize} trashed items ({percent:F1}%).");
        }
        catch (Exception exception) when (IsNetworkOrTimeoutError(exception, cancellationToken))
        {
            string message = FormatNetworkError(exception);
            logger.LogWarning("PlexClient: Empty trash failed for section {SectionId} -> {Message}", target.SectionId, message);
            return (false, [], message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "PlexClient: Failed to process empty trash for section {SectionId}", target.SectionId);
            return (false, [], $"Exception during trash processing: {exception.Message}");
        }
    }

    #endregion

    #region Metadata Queries

    /// <summary>Fetches metadata items from a Plex server endpoint path.</summary>
    /// <param name="target">The target Plex library.</param>
    /// <param name="path">The relative Plex API path to query.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The deserialized list of metadata items, or an empty list if unavailable.</returns>
    public async Task<List<PlexMetadataItem>> GetMetadataItemsAsync(PlexLibraryTarget target, string path, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled || target == null || string.IsNullOrWhiteSpace(path))
            return [];

        try
        {
            using var request = CreateRequest(HttpMethod.Get, path, target.ServerUrl);
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return (await PlexApi.ReadContainerAsync(response, cancellationToken).ConfigureAwait(false))?.Metadata ?? [];
        }
        catch (Exception exception) when (IsNetworkOrTimeoutError(exception, cancellationToken))
        {
            logger.LogWarning("PlexClient: Metadata query failed on {ServerName} -> {Message}", target.ServerName, FormatNetworkError(exception));
            return [];
        }
    }

    /// <summary>Fetches Plex metadata items for a set of primary Shoko series IDs within the specified library target.</summary>
    /// <param name="target">The target Plex library.</param>
    /// <param name="primarySeriesIds">The primary Shoko series IDs to resolve.</param>
    /// <param name="metadataService">Shoko metadata service.</param>
    /// <param name="includeLeaves">When <c>true</c> on a show library, retrieves all descendant episode leaves instead of top-level show metadata.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of matching <see cref="PlexMetadataItem"/> entries.</returns>
    public async Task<List<PlexMetadataItem>> GetSectionItemsForSeriesAsync(
        PlexLibraryTarget target,
        IEnumerable<int> primarySeriesIds,
        IMetadataService metadataService,
        bool includeLeaves = false,
        CancellationToken cancellationToken = default
    )
    {
        var items = new List<PlexMetadataItem>();
        if (!IsEnabled || target == null)
            return items;

        foreach (var seriesId in primarySeriesIds)
        {
            var ratingKeys = await FindRatingKeysForShokoSeriesInSectionAsync(seriesId, target, metadataService, cancellationToken).ConfigureAwait(false);
            foreach (var ratingKey in ratingKeys)
            {
                string path =
                    includeLeaves && target.LibraryType != PlexLibraryType.Movie
                        ? $"/library/metadata/{ratingKey}/allLeaves?X-Plex-Container-Start=0&X-Plex-Container-Size=5000"
                        : $"/library/metadata/{ratingKey}?X-Plex-Container-Start=0&X-Plex-Container-Size=1";
                items.AddRange(await GetMetadataItemsAsync(target, path, cancellationToken).ConfigureAwait(false));
            }
        }
        return items;
    }

    /// <summary>Finds the Plex rating keys for a Shoko series within the given Plex section using its metadata GUID.</summary>
    /// <param name="shokoSeriesId">Shoko series ID.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="metadataService">Shoko metadata service.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of numeric rating keys if found, otherwise empty.</returns>
    public async Task<List<int>> FindRatingKeysForShokoSeriesInSectionAsync(int shokoSeriesId, PlexLibraryTarget target, IMetadataService metadataService, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled || shokoSeriesId <= 0 || target == null)
            return [];
        try
        {
            int primaryId = OverrideHelper.GetPrimary(shokoSeriesId, metadataService);
            string agentScheme = !string.IsNullOrWhiteSpace(target.Agent) ? target.Agent : (target.LibraryType == PlexLibraryType.Movie ? ShokoRelayConstants.MovieAgentScheme : ShokoRelayConstants.AgentScheme);
            if (target.LibraryType == PlexLibraryType.Movie)
            {
                var keys = new List<int>();
                var episodes = OverrideHelper
                    .GetGroup(primaryId, metadataService)
                    .Select(metadataService.GetShokoSeriesByID)
                    .OfType<IShokoSeries>()
                    .SelectMany(groupSeries => groupSeries.Episodes)
                    .DistinctBy(episode => episode.LocalID)
                    .Where(episode => episode.Type == EpisodeType.Episode && episode.Videos.Count > 0 && !MapHelper.IsHidden(episode));

                foreach (var episode in episodes)
                {
                    string guid = $"{agentScheme}://movie/{PlexConstants.MoviePrefix}{episode.LocalID}";
                    var item = (
                        await GetMetadataItemsAsync(target, $"/library/sections/{target.SectionId}/all?guid={Uri.EscapeDataString(guid)}&X-Plex-Container-Start=0&X-Plex-Container-Size=1", cancellationToken)
                            .ConfigureAwait(false)
                    ).FirstOrDefault();
                    if (int.TryParse(item?.RatingKey, out int key))
                        keys.Add(key);
                }
                return keys;
            }

            string showGuid = $"{agentScheme}://show/{primaryId}";
            var showItem = (
                await GetMetadataItemsAsync(target, $"/library/sections/{target.SectionId}/all?guid={Uri.EscapeDataString(showGuid)}&X-Plex-Container-Start=0&X-Plex-Container-Size=1", cancellationToken)
                    .ConfigureAwait(false)
            ).FirstOrDefault();
            return int.TryParse(showItem?.RatingKey, out int showKey) ? [showKey] : [];
        }
        catch (Exception exception)
        {
            logger.LogTrace(exception, "PlexClient: Failed to find rating key for Shoko series {SeriesId} in section {SectionId}", shokoSeriesId, target.SectionId);
            return [];
        }
    }

    /// <summary>List items in the given section with optional filters.</summary>
    /// <param name="target">The target Plex library.</param>
    /// <param name="token">Optional token override.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="onlyUnwatched">Filter for unwatched.</param>
    /// <param name="hasProgress">Filter for items actively in progress.</param>
    /// <param name="guidFilter">Filter for specific GUID.</param>
    /// <param name="minLastViewed">Filter for viewed after.</param>
    /// <param name="type">Plex type identifier.</param>
    /// <returns>A list of metadata items.</returns>
    public async Task<List<PlexMetadataItem>> GetSectionItemsAsync(
        PlexLibraryTarget target,
        string? token = null,
        CancellationToken cancellationToken = default,
        bool? onlyUnwatched = null,
        bool? hasProgress = null,
        string? guidFilter = null,
        long? minLastViewed = null,
        int? type = null
    )
    {
        var results = new List<PlexMetadataItem>();
        if (!IsEnabled || target == null)
            return results;
        int start = 0;
        while (true)
        {
            var queryParams = new List<string> { $"X-Plex-Container-Start={start}", "X-Plex-Container-Size=200" };
            if (type.HasValue)
                queryParams.Add($"type={type.Value}");
            if (onlyUnwatched.HasValue)
                queryParams.Add($"unwatched={(onlyUnwatched.Value ? 1 : 0)}");
            if (hasProgress.HasValue)
                queryParams.Add(hasProgress.Value ? "viewOffset>=1" : "viewOffset=0");
            if (!string.IsNullOrEmpty(guidFilter))
                queryParams.Add($"guid={Uri.EscapeDataString(guidFilter)}");
            if (minLastViewed.HasValue)
                queryParams.Add($"lastViewedAt>={minLastViewed.Value}");

            using var request = CreateRequest(HttpMethod.Get, $"/library/sections/{target.SectionId}/all?{string.Join("&", queryParams)}", target.ServerUrl, token);
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("PlexClient: Failed to query section {SectionId} on {ServerName} (HTTP {StatusCode})", target.SectionId, target.ServerName, response.StatusCode);
                break;
            }
            var container = await PlexApi.ReadContainerAsync(response, cancellationToken).ConfigureAwait(false);
            if (container?.Metadata == null || container.Metadata.Count == 0)
                break;
            results.AddRange(container.Metadata);
            if (results.Count >= (container.TotalSize ?? container.Size))
                break;
            start += 200;
        }
        return results;
    }

    /// <summary>List all collections in the given section.</summary>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of metadata items representing collections.</returns>
    public Task<List<PlexMetadataItem>> GetSectionCollectionsAsync(PlexLibraryTarget target, CancellationToken cancellationToken = default) =>
        GetSectionItemsAsync(target, null, cancellationToken, type: PlexConstants.TypeCollection);

    /// <summary>List all shows in the given section.</summary>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of metadata items.</returns>
    public Task<List<PlexMetadataItem>> GetSectionShowsAsync(PlexLibraryTarget target, CancellationToken cancellationToken = default) =>
        GetSectionItemsAsync(target, null, cancellationToken, type: PlexConstants.TypeShow);

    /// <summary>List all episodes in the given section with optional filters.</summary>
    /// <param name="target">The target Plex library.</param>
    /// <param name="token">Token override.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="onlyUnwatched">Filter for unwatched.</param>
    /// <param name="hasProgress">Filter for items actively in progress.</param>
    /// <param name="guidFilter">Filter for specific GUID.</param>
    /// <param name="minLastViewed">Filter for viewed after.</param>
    /// <returns>A list of metadata items.</returns>
    public Task<List<PlexMetadataItem>> GetSectionEpisodesAsync(
        PlexLibraryTarget target,
        string? token = null,
        CancellationToken cancellationToken = default,
        bool? onlyUnwatched = null,
        bool? hasProgress = null,
        string? guidFilter = null,
        long? minLastViewed = null
    ) => GetSectionItemsAsync(target, token, cancellationToken, onlyUnwatched, hasProgress, guidFilter, minLastViewed, PlexConstants.TypeEpisode);

    /// <summary>List all movies in the given section with optional filters.</summary>
    /// <param name="target">The target Plex library.</param>
    /// <param name="token">Token override.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="onlyUnwatched">Filter for unwatched.</param>
    /// <param name="hasProgress">Filter for items actively in progress.</param>
    /// <param name="guidFilter">Filter for specific GUID.</param>
    /// <param name="minLastViewed">Filter for viewed after.</param>
    /// <returns>A list of metadata items.</returns>
    public Task<List<PlexMetadataItem>> GetSectionMoviesAsync(
        PlexLibraryTarget target,
        string? token = null,
        CancellationToken cancellationToken = default,
        bool? onlyUnwatched = null,
        bool? hasProgress = null,
        string? guidFilter = null,
        long? minLastViewed = null
    ) => GetSectionItemsAsync(target, token, cancellationToken, onlyUnwatched, hasProgress, guidFilter, minLastViewed, PlexConstants.TypeMovie);

    /// <summary>Retrieves the local system accounts configured on the target Plex Media Server.</summary>
    /// <param name="target">The target Plex library whose server will be queried.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of <see cref="PlexSystemAccount"/> entries, or an empty list if unavailable.</returns>
    public async Task<List<PlexSystemAccount>> GetSystemAccountsAsync(PlexLibraryTarget target, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled || target == null || string.IsNullOrWhiteSpace(target.ServerUrl))
            return [];

        try
        {
            using var request = CreateRequest(HttpMethod.Get, "/accounts", target.ServerUrl);
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return (await PlexApi.ReadContainerAsync(response, cancellationToken).ConfigureAwait(false))?.Account ?? [];
        }
        catch (Exception exception) when (IsNetworkOrTimeoutError(exception, cancellationToken))
        {
            logger.LogDebug("PlexClient: Failed to query accounts on {ServerName} -> {Message}", target.ServerName, FormatNetworkError(exception));
            return [];
        }
    }

    /// <summary>Queries Plex playback session history to resolve the earliest recorded watch timestamp for a specific metadata item and user.</summary>
    /// <param name="target">The target Plex library whose server will be queried.</param>
    /// <param name="ratingKey">The Plex metadata rating key.</param>
    /// <param name="accountId">Optional Plex Media Server account ID; omit when scoping via <paramref name="userToken"/>.</param>
    /// <param name="userToken">Optional user-scoped Plex token used as fallback when <paramref name="accountId"/> is unavailable.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The earliest recorded UTC watch timestamp, or <c>null</c> if unavailable.</returns>
    public async Task<DateTime?> GetEarliestWatchedAtAsync(PlexLibraryTarget target, string ratingKey, int? accountId, string? userToken = null, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled || target == null || string.IsNullOrWhiteSpace(ratingKey) || (!(accountId is > 0) && string.IsNullOrWhiteSpace(userToken)))
            return null;

        try
        {
            string accountQuery = accountId is > 0 ? $"&accountID={accountId.Value}" : "";
            string path = $"/status/sessions/history/all?metadataItemID={Uri.EscapeDataString(ratingKey)}{accountQuery}&sort=viewedAt:asc&X-Plex-Container-Start=0&X-Plex-Container-Size=100";
            using var request = CreateRequest(HttpMethod.Get, path, target.ServerUrl, accountId is > 0 ? null : userToken);
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var historyItems = (await PlexApi.ReadContainerAsync(response, cancellationToken).ConfigureAwait(false))?.Metadata ?? [];

            DateTime? earliest = null;
            foreach (var historyEntry in historyItems)
                if (SyncHelper.UnixSecondsToDateTime(historyEntry.ViewedAt) is { } viewedDate && (!earliest.HasValue || viewedDate < earliest.Value))
                    earliest = viewedDate;
            return earliest;
        }
        catch (Exception exception) when (IsNetworkOrTimeoutError(exception, cancellationToken))
        {
            logger.LogDebug("PlexClient: Failed to query item history for RatingKey {RatingKey} on {ServerName} -> {Message}", ratingKey, target.ServerName, FormatNetworkError(exception));
            return null;
        }
    }

    /// <summary>Pages Plex playback session history for an entire library section and user, returning the earliest recorded watch date per rating key.</summary>
    /// <param name="target">The target Plex library.</param>
    /// <param name="accountId">Optional Plex Media Server account ID; omit when scoping via <paramref name="userToken"/>.</param>
    /// <param name="userToken">Optional user-scoped Plex token used as fallback when <paramref name="accountId"/> is unavailable.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A dictionary mapping Plex rating keys to their earliest recorded UTC watch timestamps.</returns>
    public async Task<Dictionary<string, DateTime>> GetEarliestWatchedMapForSectionAsync(PlexLibraryTarget target, int? accountId, string? userToken = null, CancellationToken cancellationToken = default)
    {
        var earliestByKey = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        if (!IsEnabled || target == null || (!(accountId is > 0) && string.IsNullOrWhiteSpace(userToken)))
            return earliestByKey;

        string accountQuery = accountId is > 0 ? $"&accountID={accountId.Value}" : "";
        string? effectiveToken = accountId is > 0 ? null : userToken;
        int start = 0;
        while (true)
        {
            try
            {
                string path = $"/status/sessions/history/all?librarySectionID={target.SectionId}{accountQuery}&sort=viewedAt:asc&X-Plex-Container-Start={start}&X-Plex-Container-Size=500";
                using var request = CreateRequest(HttpMethod.Get, path, target.ServerUrl, effectiveToken);
                using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    break;

                var container = await PlexApi.ReadContainerAsync(response, cancellationToken).ConfigureAwait(false);
                if (container?.Metadata == null || container.Metadata.Count == 0)
                    break;

                foreach (var historyEntry in container.Metadata)
                    if (!string.IsNullOrWhiteSpace(historyEntry.RatingKey) && SyncHelper.UnixSecondsToDateTime(historyEntry.ViewedAt) is { } viewedDate)
                        if (!earliestByKey.TryGetValue(historyEntry.RatingKey, out var existingDate) || viewedDate < existingDate)
                            earliestByKey[historyEntry.RatingKey] = viewedDate;

                int fetchedCount = start + container.Metadata.Count;
                if (fetchedCount >= (container.TotalSize ?? fetchedCount) || container.Metadata.Count < 500)
                    break;
                start += container.Metadata.Count;
            }
            catch (Exception exception) when (IsNetworkOrTimeoutError(exception, cancellationToken))
            {
                logger.LogWarning("PlexClient: Failed to query section history for section {SectionId} on {ServerName} -> {Message}", target.SectionId, target.ServerName, FormatNetworkError(exception));
                break;
            }
        }

        return earliestByKey;
    }

    #endregion

    #region Internal Helpers

    /// <summary>Sends a PUT command to a Plex metadata item endpoint (such as <c>refresh</c> or <c>analyze</c>).</summary>
    /// <param name="ratingKey">The Plex rating key.</param>
    /// <param name="command">The metadata sub-command segment.</param>
    /// <param name="commandLabel">Human-readable label used in log messages.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the command request succeeded.</returns>
    private Task<bool> PutMetadataCommandAsync(int ratingKey, string command, string commandLabel, PlexLibraryTarget target, CancellationToken cancellationToken) =>
        !IsEnabled || ratingKey <= 0 || target == null
            ? Task.FromResult(false)
            : SendActionAsync(HttpMethod.Put, $"/library/metadata/{ratingKey}/{command}", target, $"{commandLabel} for RatingKey {ratingKey}", cancellationToken);

    #endregion
}
