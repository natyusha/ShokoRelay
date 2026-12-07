using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Services;

namespace ShokoRelay.Sync;

#region Data Models

/// <summary>Per-Plex-user counters used during synchronization.</summary>
/// <param name="Processed">Total items processed.</param>
/// <param name="MarkedWatched">Items marked watched.</param>
/// <param name="ProgressUpdated">Items whose playback progress was updated.</param>
/// <param name="Skipped">Items skipped.</param>
/// <param name="Errors">Errors encountered.</param>
public record PlexWatchedUserResult(int Processed = 0, int MarkedWatched = 0, int ProgressUpdated = 0, int Skipped = 0, int Errors = 0);

/// <summary>Represents a single change during sync.</summary>
/// <param name="PlexUser">Plex username.</param>
/// <param name="ShokoUser">Target Shoko username.</param>
/// <param name="LibraryName">Plex library section title.</param>
/// <param name="ShokoEpisodeId">Shoko episode ID.</param>
/// <param name="SeriesTitle">Series title.</param>
/// <param name="SeasonNumber">Season number.</param>
/// <param name="EpisodeNumber">Episode number.</param>
/// <param name="RatingKey">Plex rating key.</param>
/// <param name="Guid">Metadata GUID.</param>
/// <param name="FilePath">Physical file path.</param>
/// <param name="LastViewedAt">Last viewed timestamp.</param>
/// <param name="WouldMark">Whether it would be marked.</param>
/// <param name="AlreadyWatchedInShoko">Existing state in Shoko.</param>
/// <param name="Reason">Status reason string.</param>
/// <param name="PlexUserRating">Plex user rating.</param>
/// <param name="ShokoUserRating">Shoko user rating.</param>
/// <param name="UsedEarlierWatchDate">Whether an earlier Plex play timestamp was resolved from session history.</param>
/// <param name="Direction">Optional sync direction label populated during bidirectional sync runs.</param>
public record PlexWatchedChange(
    string PlexUser = "",
    string? ShokoUser = null,
    string? LibraryName = null,
    int ShokoEpisodeId = 0,
    string? SeriesTitle = null,
    int? SeasonNumber = null,
    int? EpisodeNumber = null,
    string? RatingKey = null,
    string? Guid = null,
    string? FilePath = null,
    DateTime? LastViewedAt = null,
    bool WouldMark = false,
    bool AlreadyWatchedInShoko = false,
    string? Reason = null,
    double? PlexUserRating = null,
    double? ShokoUserRating = null,
    bool UsedEarlierWatchDate = false,
    string? Direction = null
);

/// <summary>Aggregate result of a sync run.</summary>
/// <param name="Direction">Sync direction.</param>
/// <param name="DryRun">Whether this was a dry run.</param>
/// <param name="Processed">Global process count.</param>
/// <param name="MarkedWatched">Global mark count.</param>
/// <param name="ProgressUpdated">Global progress update count.</param>
/// <param name="Skipped">Global skip count.</param>
/// <param name="Errors">Global error count.</param>
/// <param name="VotesFound">Total votes identified.</param>
/// <param name="VotesUpdated">Total votes applied.</param>
/// <param name="VotesSkipped">Total votes matching current state.</param>
/// <param name="PerUser">Per-user stats.</param>
/// <param name="PerUserChanges">Detailed per-user change list.</param>
/// <param name="ErrorsList">Encountered error messages.</param>
public record PlexWatchedSyncResult(
    string Direction = "",
    bool DryRun = false,
    int Processed = 0,
    int MarkedWatched = 0,
    int ProgressUpdated = 0,
    int Skipped = 0,
    int Errors = 0,
    int VotesFound = 0,
    int VotesUpdated = 0,
    int VotesSkipped = 0,
    Dictionary<string, PlexWatchedUserResult>? PerUser = null,
    Dictionary<string, List<PlexWatchedChange>>? PerUserChanges = null,
    List<string>? ErrorsList = null
)
{
    /// <inheritdoc />
    public Dictionary<string, PlexWatchedUserResult> PerUser { get; init; } = PerUser ?? [];

    /// <inheritdoc />
    public Dictionary<string, List<PlexWatchedChange>> PerUserChanges { get; init; } = PerUserChanges ?? [];

    /// <inheritdoc />
    public List<string> ErrorsList { get; init; } = ErrorsList ?? [];
}

#endregion

/// <summary>Shared helpers used by sync services.</summary>
public static class SyncHelper
{
    #region Concurrency

    /// <summary>Global semaphore to prevent concurrent watched-state synchronization tasks.</summary>
    public static readonly SemaphoreSlim SyncLock = new(1, 1);

    #endregion

    #region Cache & Buckets

    /// <summary>Caches Plex Home and Shared Server token lookups for the duration of a single sync run.</summary>
    public sealed class PlexUserTokenCache
    {
        /// <summary>Cached list of Plex Home users.</summary>
        public List<PlexHomeUser>? HomeUsers { get; set; }

        /// <summary>Cached list of Plex devices for the admin account.</summary>
        public List<PlexDevice>? AdminDevices { get; set; }

        /// <summary>Cached list of shared server entries keyed by Plex server ID.</summary>
        public Dictionary<string, List<PlexSharedServerUser>> SharedServersByServer { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Cached list of Plex friends/users for display-title matching.</summary>
        public List<PlexFriendUser>? Friends { get; set; }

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

    /// <summary>Create result buckets for users.</summary>
    /// <param name="plexUserNames">Configured Plex usernames.</param>
    /// <param name="includeAdmin">Whether the admin bucket should be initialized.</param>
    /// <returns>A case-insensitive dictionary initialized with user result buckets.</returns>
    public static Dictionary<string, PlexWatchedUserResult> CreatePerUserBuckets(IEnumerable<string> plexUserNames, bool includeAdmin = true)
    {
        var perUser = new Dictionary<string, PlexWatchedUserResult>(StringComparer.OrdinalIgnoreCase);
        if (includeAdmin)
            perUser["admin"] = new();
        foreach (var userName in plexUserNames ?? [])
            if (!string.IsNullOrWhiteSpace(userName))
                perUser.TryAdd(userName, new());
        return perUser;
    }

    /// <summary>Add a change to the tracker.</summary>
    /// <param name="dict">The per-user change dictionary.</param>
    /// <param name="plexUser">The Plex username.</param>
    /// <param name="change">The change record to append.</param>
    public static void AddPerUserChange(Dictionary<string, List<PlexWatchedChange>> dict, string plexUser, PlexWatchedChange change)
    {
        if (change == null || !change.WouldMark)
            return;
        if (!dict.TryGetValue(plexUser, out var list))
            dict[plexUser] = list = [];
        list.Add(change);
    }

    /// <summary>Factory for watched changes.</summary>
    /// <param name="plexUser">Plex username.</param>
    /// <param name="shokoUser">Target Shoko username.</param>
    /// <param name="libraryName">Plex library section title.</param>
    /// <param name="shokoEpisodeId">Shoko episode ID.</param>
    /// <param name="seriesTitle">Series title.</param>
    /// <param name="seasonNumber">Season number.</param>
    /// <param name="episodeNumber">Episode number.</param>
    /// <param name="ratingKey">Plex rating key.</param>
    /// <param name="guid">Metadata GUID.</param>
    /// <param name="filePath">Physical file path.</param>
    /// <param name="lastViewedAt">Last viewed timestamp.</param>
    /// <param name="wouldMark">Whether it would be marked.</param>
    /// <param name="alreadyWatchedInShoko">Existing state in Shoko.</param>
    /// <param name="reason">Status reason string.</param>
    /// <param name="plexUserRating">Plex user rating.</param>
    /// <param name="shokoUserRating">Shoko user rating.</param>
    /// <param name="usedEarlierWatchDate">Whether an earlier Plex play timestamp was resolved from session history.</param>
    /// <param name="direction">Optional sync direction label.</param>
    /// <returns>A populated <see cref="PlexWatchedChange"/> record.</returns>
    public static PlexWatchedChange MakeChange(
        string plexUser,
        string? shokoUser = null,
        string? libraryName = null,
        int shokoEpisodeId = 0,
        string? seriesTitle = null,
        int? seasonNumber = null,
        int? episodeNumber = null,
        string? ratingKey = null,
        string? guid = null,
        string? filePath = null,
        DateTime? lastViewedAt = null,
        bool wouldMark = false,
        bool alreadyWatchedInShoko = false,
        string? reason = null,
        double? plexUserRating = null,
        double? shokoUserRating = null,
        bool usedEarlierWatchDate = false,
        string? direction = null
    ) =>
        new()
        {
            PlexUser = plexUser,
            ShokoUser = shokoUser,
            LibraryName = libraryName,
            ShokoEpisodeId = shokoEpisodeId,
            SeriesTitle = seriesTitle,
            SeasonNumber = seasonNumber,
            EpisodeNumber = episodeNumber,
            RatingKey = ratingKey,
            Guid = guid,
            FilePath = filePath,
            LastViewedAt = lastViewedAt,
            WouldMark = wouldMark,
            AlreadyWatchedInShoko = alreadyWatchedInShoko,
            Reason = reason,
            PlexUserRating = plexUserRating,
            ShokoUserRating = shokoUserRating,
            UsedEarlierWatchDate = usedEarlierWatchDate,
            Direction = direction,
        };

    /// <summary>Combines <c>Plex-&gt;Shoko</c> and <c>Plex&lt;-Shoko</c> sync results from a bidirectional run, tagging each change with its direction.</summary>
    /// <param name="toShoko">The result from the Plex-to-Shoko pass.</param>
    /// <param name="toPlex">The result from the Shoko-to-Plex pass.</param>
    /// <returns>A unified <see cref="PlexWatchedSyncResult"/> covering both passes.</returns>
    public static PlexWatchedSyncResult MergeSyncResults(PlexWatchedSyncResult toShoko, PlexWatchedSyncResult toPlex)
    {
        var mergedPerUser = new Dictionary<string, PlexWatchedUserResult>(StringComparer.OrdinalIgnoreCase);
        void AccumulateUsers(Dictionary<string, PlexWatchedUserResult> source)
        {
            foreach (var (user, stats) in source)
                mergedPerUser[user] = mergedPerUser.TryGetValue(user, out var existing)
                    ? new PlexWatchedUserResult(
                        existing.Processed + stats.Processed,
                        existing.MarkedWatched + stats.MarkedWatched,
                        existing.ProgressUpdated + stats.ProgressUpdated,
                        existing.Skipped + stats.Skipped,
                        existing.Errors + stats.Errors
                    )
                    : stats;
        }
        AccumulateUsers(toShoko.PerUser);
        AccumulateUsers(toPlex.PerUser);

        var mergedChanges = new Dictionary<string, List<PlexWatchedChange>>(StringComparer.OrdinalIgnoreCase);
        void AccumulateChanges(Dictionary<string, List<PlexWatchedChange>> source, string directionLabel)
        {
            foreach (var (user, changes) in source)
            {
                if (!mergedChanges.TryGetValue(user, out var list))
                    mergedChanges[user] = list = [];
                foreach (var change in changes)
                    list.Add(change with { Direction = directionLabel });
            }
        }
        AccumulateChanges(toShoko.PerUserChanges, "Plex->Shoko");
        AccumulateChanges(toPlex.PerUserChanges, "Plex<-Shoko");

        return new PlexWatchedSyncResult(
            Direction: "Plex<->Shoko",
            DryRun: toShoko.DryRun || toPlex.DryRun,
            Processed: toShoko.Processed + toPlex.Processed,
            MarkedWatched: toShoko.MarkedWatched + toPlex.MarkedWatched,
            ProgressUpdated: toShoko.ProgressUpdated + toPlex.ProgressUpdated,
            Skipped: toShoko.Skipped + toPlex.Skipped,
            Errors: toShoko.Errors + toPlex.Errors,
            VotesFound: toShoko.VotesFound + toPlex.VotesFound,
            VotesUpdated: toShoko.VotesUpdated + toPlex.VotesUpdated,
            VotesSkipped: toShoko.VotesSkipped + toPlex.VotesSkipped,
            PerUser: mergedPerUser,
            PerUserChanges: mergedChanges,
            ErrorsList: [.. toShoko.ErrorsList, .. toPlex.ErrorsList]
        );
    }

    #endregion

    #region Stat Counters

    /// <summary>Updates global and per-user sync counters.</summary>
    /// <param name="result">Current sync result.</param>
    /// <param name="perUser">Per-user counter dictionary.</param>
    /// <param name="user">Target Plex username.</param>
    /// <param name="global">Transform applied to the global sync result.</param>
    /// <param name="userTransform">Transform applied to the user's result.</param>
    /// <returns>The updated <see cref="PlexWatchedSyncResult"/>.</returns>
    private static PlexWatchedSyncResult UpdateStat(
        PlexWatchedSyncResult result,
        Dictionary<string, PlexWatchedUserResult>? perUser,
        string? user,
        Func<PlexWatchedSyncResult, PlexWatchedSyncResult> global,
        Func<PlexWatchedUserResult, PlexWatchedUserResult> userTransform
    )
    {
        result = global(result);
        if (perUser != null && !string.IsNullOrWhiteSpace(user) && perUser.TryGetValue(user, out var stats))
            perUser[user] = userTransform(stats);
        return result;
    }

    /// <summary>Increment processed count.</summary>
    /// <param name="result">Current sync result.</param>
    /// <param name="perUser">Per-user counter dictionary.</param>
    /// <param name="user">Target Plex username.</param>
    /// <returns>The updated <see cref="PlexWatchedSyncResult"/>.</returns>
    public static PlexWatchedSyncResult IncProcessed(PlexWatchedSyncResult result, Dictionary<string, PlexWatchedUserResult>? perUser, string? user = null) =>
        UpdateStat(result, perUser, user, entry => entry with { Processed = entry.Processed + 1 }, entry => entry with { Processed = entry.Processed + 1 });

    /// <summary>Increment marked count.</summary>
    /// <param name="result">Current sync result.</param>
    /// <param name="perUser">Per-user counter dictionary.</param>
    /// <param name="user">Target Plex username.</param>
    /// <returns>The updated <see cref="PlexWatchedSyncResult"/>.</returns>
    public static PlexWatchedSyncResult IncMarkedWatched(PlexWatchedSyncResult result, Dictionary<string, PlexWatchedUserResult>? perUser, string? user = null) =>
        UpdateStat(result, perUser, user, entry => entry with { MarkedWatched = entry.MarkedWatched + 1 }, entry => entry with { MarkedWatched = entry.MarkedWatched + 1 });

    /// <summary>Increment progress update count.</summary>
    /// <param name="result">Current sync result.</param>
    /// <param name="perUser">Per-user counter dictionary.</param>
    /// <param name="user">Target Plex username.</param>
    /// <returns>The updated <see cref="PlexWatchedSyncResult"/>.</returns>
    public static PlexWatchedSyncResult IncProgressUpdated(PlexWatchedSyncResult result, Dictionary<string, PlexWatchedUserResult>? perUser, string? user = null) =>
        UpdateStat(result, perUser, user, entry => entry with { ProgressUpdated = entry.ProgressUpdated + 1 }, entry => entry with { ProgressUpdated = entry.ProgressUpdated + 1 });

    /// <summary>Increment skip count.</summary>
    /// <param name="result">Current sync result.</param>
    /// <param name="perUser">Per-user counter dictionary.</param>
    /// <param name="user">Target Plex username.</param>
    /// <returns>The updated <see cref="PlexWatchedSyncResult"/>.</returns>
    public static PlexWatchedSyncResult IncSkipped(PlexWatchedSyncResult result, Dictionary<string, PlexWatchedUserResult>? perUser, string? user = null) =>
        UpdateStat(result, perUser, user, entry => entry with { Skipped = entry.Skipped + 1 }, entry => entry with { Skipped = entry.Skipped + 1 });

    /// <summary>Increment found votes.</summary>
    /// <param name="result">Current sync result.</param>
    /// <returns>The updated <see cref="PlexWatchedSyncResult"/>.</returns>
    public static PlexWatchedSyncResult IncVotesFound(PlexWatchedSyncResult result) => result with { VotesFound = result.VotesFound + 1 };

    /// <summary>Increment updated votes.</summary>
    /// <param name="result">Current sync result.</param>
    /// <returns>The updated <see cref="PlexWatchedSyncResult"/>.</returns>
    public static PlexWatchedSyncResult IncVotesUpdated(PlexWatchedSyncResult result) => result with { VotesUpdated = result.VotesUpdated + 1 };

    /// <summary>Increment skipped votes.</summary>
    /// <param name="result">Current sync result.</param>
    /// <returns>The updated <see cref="PlexWatchedSyncResult"/>.</returns>
    public static PlexWatchedSyncResult IncVotesSkipped(PlexWatchedSyncResult result) => result with { VotesSkipped = result.VotesSkipped + 1 };

    /// <summary>Record a sync error.</summary>
    /// <param name="result">Current sync result.</param>
    /// <param name="perUser">Per-user counter dictionary.</param>
    /// <param name="user">Target Plex username.</param>
    /// <param name="message">Optional error message to append.</param>
    /// <returns>The updated <see cref="PlexWatchedSyncResult"/>.</returns>
    public static PlexWatchedSyncResult RecordError(PlexWatchedSyncResult result, Dictionary<string, PlexWatchedUserResult>? perUser = null, string? user = null, string? message = null)
    {
        if (!string.IsNullOrWhiteSpace(message))
            result.ErrorsList.Add(message);
        return UpdateStat(result, perUser, user, stats => stats with { Errors = stats.Errors + 1 }, stats => stats with { Errors = stats.Errors + 1 });
    }

    #endregion

    #region Resolution & Fetching

    /// <summary>Executes a watched-state synchronization run in the requested direction.</summary>
    /// <param name="syncToShoko">Plex-to-Shoko sync service.</param>
    /// <param name="syncToPlex">Shoko-to-Plex sync service.</param>
    /// <param name="dryRun">Whether to skip writes.</param>
    /// <param name="sinceHours">Optional lookback window in hours.</param>
    /// <param name="ratings">Optional override for including user ratings.</param>
    /// <param name="includeProgress">Optional override for including playback progress.</param>
    /// <param name="ignoreRewatches">Optional override for ignoring rewatches.</param>
    /// <param name="import">True for Shoko-to-Plex; false for Plex-to-Shoko when <paramref name="bidirectional"/> is false.</param>
    /// <param name="bidirectional">True to run Plex-to-Shoko followed by Shoko-to-Plex and merge results.</param>
    /// <param name="users">Optional target user group override.</param>
    /// <param name="libraryName">Optional Plex library title filter.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    /// <returns>The completed <see cref="PlexWatchedSyncResult"/>.</returns>
    public static async Task<PlexWatchedSyncResult> ExecuteWatchedSyncAsync(
        SyncToShoko syncToShoko,
        SyncToPlex syncToPlex,
        bool dryRun,
        int? sinceHours,
        bool? ratings,
        bool? includeProgress,
        bool? ignoreRewatches,
        bool import,
        bool bidirectional,
        SyncUserType? users,
        string? libraryName,
        CancellationToken cancellationToken,
        IProgress<decimal>? progress
    )
    {
        if (bidirectional)
        {
            var toShokoResult = await syncToShoko
                .SyncWatchedAsync(dryRun, sinceHours, ratings, includeProgress, users, libraryName, cancellationToken, progress.Slice(0m, 50m), ignoreRewatches)
                .ConfigureAwait(false);
            var toPlexResult = await syncToPlex.SyncWatchedAsync(dryRun, sinceHours, ratings, includeProgress, users, libraryName, cancellationToken, progress.Slice(50m, 100m)).ConfigureAwait(false);
            return MergeSyncResults(toShokoResult, toPlexResult);
        }

        var result = import
            ? await syncToPlex.SyncWatchedAsync(dryRun, sinceHours, ratings, includeProgress, users, libraryName, cancellationToken, progress).ConfigureAwait(false)
            : await syncToShoko.SyncWatchedAsync(dryRun, sinceHours, ratings, includeProgress, users, libraryName, cancellationToken, progress, ignoreRewatches).ConfigureAwait(false);
        return result with { Direction = import ? "Plex<-Shoko" : "Plex->Shoko" };
    }

    /// <summary>Initialized execution context shared across Plex and Shoko watched-state sync runs.</summary>
    /// <param name="Result">The initialized sync result with per-user buckets populated.</param>
    /// <param name="DefaultUser">The fallback Shoko user.</param>
    /// <param name="IncludeAdmin">Whether the Plex admin user is included.</param>
    /// <param name="AdminShokoUser">Optional mapped Shoko username for the Plex admin.</param>
    /// <param name="ExtraUsers">Active non-admin Plex users with optional PINs and mapped Shoko usernames.</param>
    /// <param name="LogPrefix">Dry-run prefix applied to informational log messages.</param>
    public sealed record SyncRunContext(
        PlexWatchedSyncResult Result,
        IUser DefaultUser,
        bool IncludeAdmin,
        string? AdminShokoUser,
        List<(string Name, string? Pin, string? ShokoUser)> ExtraUsers,
        string LogPrefix
    );

    /// <summary>Initializes shared prerequisites, active sync users, and per-user buckets for a watched-state synchronization run.</summary>
    /// <param name="direction">The sync direction label (<c>Plex-&gt;Shoko</c> or <c>Plex&lt;-Shoko</c>).</param>
    /// <param name="dryRun">Whether this run is a dry run.</param>
    /// <param name="userType">Active sync user mode.</param>
    /// <param name="plexClient">Plex client.</param>
    /// <param name="userService">Shoko user service.</param>
    /// <param name="configProvider">Configuration provider.</param>
    /// <param name="plexAuth">Plex authentication service.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A tuple containing the initialized <see cref="SyncRunContext"/> when ready (or <c>null</c> to exit early) and the base result.</returns>
    public static async Task<(SyncRunContext? Context, PlexWatchedSyncResult EarlyResult)> InitializeSyncRunAsync(
        string direction,
        bool dryRun,
        SyncUserType userType,
        PlexClient plexClient,
        IUserService userService,
        ConfigProvider configProvider,
        PlexAuth plexAuth,
        CancellationToken cancellationToken
    )
    {
        OverrideHelper.Reload();
        var result = new PlexWatchedSyncResult { Direction = direction };
        if (userType == SyncUserType.None)
            return (null, result);

        result = result with { DryRun = dryRun };
        if (!plexClient.IsEnabled || userService.GetUsers().OrderBy(user => user.LocalID).FirstOrDefault() is not { } defaultUser)
            return (null, result);

        string? adminUsername = await GetOrRefreshAdminUsernameAsync(configProvider, plexAuth, cancellationToken).ConfigureAwait(false);
        var (includeAdmin, adminShokoUser, extraUsers) = ResolveActiveSyncUsers(configProvider, userType, adminUsername);
        if (!includeAdmin && extraUsers.Count == 0)
            return (null, result);

        result = result with { PerUser = CreatePerUserBuckets(extraUsers.Select(user => user.Name), includeAdmin) };
        return (new SyncRunContext(result, defaultUser, includeAdmin, adminShokoUser, extraUsers, dryRun ? "[DRYRUN] " : ""), result);
    }

    /// <summary>Retrieves the cached Plex admin username or refreshes it from Plex.tv when advanced user mappings require it.</summary>
    /// <param name="configProvider">Configuration provider.</param>
    /// <param name="plexAuth">Plex authentication service.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The resolved Plex admin username, or <c>null</c> if unavailable.</returns>
    public static async Task<string?> GetOrRefreshAdminUsernameAsync(ConfigProvider configProvider, PlexAuth plexAuth, CancellationToken cancellationToken = default)
    {
        string? adminUsername = configProvider.GetAdminUsername();
        if (string.IsNullOrWhiteSpace(adminUsername) && configProvider.GetAdvancedUserMappingEntries().Count > 0)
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
            result = RecordError(result, result.PerUser, plexUserName, message);
        }
        return resolved;
    }

    /// <summary>Builds the active list of Plex users (with optional PINs and mapped Shoko usernames) according to the sync user mode.</summary>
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

        var extraEntries = configProvider.GetExtraPlexUserEntries();
        var advancedEntries = configProvider.GetAdvancedUserMappingEntries();

        bool IsAdminAlias(string name) =>
            string.Equals(name, "admin", StringComparison.OrdinalIgnoreCase) || (!string.IsNullOrWhiteSpace(adminUsername) && string.Equals(name, adminUsername, StringComparison.OrdinalIgnoreCase));

        string? adminShokoUser = null;
        var advancedMap = new Dictionary<string, (string? Pin, string ShokoUser)>(StringComparer.OrdinalIgnoreCase);
        var advancedOrder = new List<string>();
        foreach (var group in advancedEntries)
        foreach (var (plexUser, pin) in group.PlexUsers)
        {
            if (IsAdminAlias(plexUser))
                adminShokoUser ??= group.ShokoUser;
            else if (advancedMap.TryAdd(plexUser, (pin, group.ShokoUser)))
                advancedOrder.Add(plexUser);
        }

        bool includeAdmin = userType is SyncUserType.All or SyncUserType.Admin || (userType == SyncUserType.Advanced && adminShokoUser != null);
        var extraUsers = new List<(string Name, string? Pin, string? ShokoUser)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (userType is SyncUserType.All or SyncUserType.Extra)
            foreach (var (name, pin) in extraEntries)
            {
                if (IsAdminAlias(name) || !seen.Add(name))
                    continue;
                var hasAdvanced = advancedMap.TryGetValue(name, out var advancedEntry);
                extraUsers.Add((name, pin ?? (hasAdvanced ? advancedEntry.Pin : null), hasAdvanced ? advancedEntry.ShokoUser : null));
            }

        if (userType is SyncUserType.All or SyncUserType.Advanced)
        {
            var extraPinLookup = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, pin) in extraEntries)
                if (!extraPinLookup.TryGetValue(name, out var existingPin) || (existingPin == null && pin != null))
                    extraPinLookup[name] = pin;

            foreach (var name in advancedOrder)
            {
                if (!seen.Add(name))
                    continue;
                var (pin, shokoUser) = advancedMap[name];
                extraUsers.Add((name, pin ?? extraPinLookup.GetValueOrDefault(name), shokoUser));
            }
        }

        return (includeAdmin, adminShokoUser, extraUsers);
    }

    /// <summary>Resolves a server-scoped Plex access token for a Home user or regular Shared Server friend.</summary>
    /// <param name="plexAuth">Plex Auth service.</param>
    /// <param name="configProvider">Configuration provider.</param>
    /// <param name="target">Target library.</param>
    /// <param name="userName">Plex username, title, email, or ID.</param>
    /// <param name="pin">Optional 4-digit Home PIN.</param>
    /// <param name="tokenCache">Per-sync-run token cache.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The resolved access token and whether it originated from a shared server entry.</returns>
    public static async Task<(string? Token, bool IsSharedFriend)> ResolvePlexUserTokenAsync(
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

        var adminToken = configProvider.GetPlexToken();
        if (string.IsNullOrWhiteSpace(adminToken))
        {
            logger?.LogInformation("WatchedSyncService: admin Plex token missing; cannot fetch token for Plex user '{User}'", userName);
            return tokenCache.ResolvedTokens[cacheKey] = (null, false);
        }

        PlexHomeUser? matchedHome = null;
        try
        {
            tokenCache.HomeUsers ??= await plexAuth.GetHomeUsersAsync(adminToken, cancellationToken).ConfigureAwait(false);
            matchedHome = FindHomeUser(tokenCache.HomeUsers, userName);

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
                tokenCache.AdminDevices ??= (await plexAuth.GetPlexServerListAsync(adminToken, configProvider.GetPlexClientIdentifier(), cancellationToken).ConfigureAwait(false)).Devices;
                string normalizedTarget = target.ServerUrl.TrimEnd('/');
                var ownedServers = tokenCache.AdminDevices.Where(device => device.Owned && device.Provides?.Contains("server", StringComparison.OrdinalIgnoreCase) == true).ToList();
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
                {
                    sharedUsers = await plexAuth.GetSharedServersAsync(serverId, adminToken, cancellationToken).ConfigureAwait(false);
                    tokenCache.SharedServersByServer[serverId] = sharedUsers;
                }

                tokenCache.Friends ??= await plexAuth.GetFriendsAsync(adminToken, cancellationToken).ConfigureAwait(false);
                var matchedFriend = FindFriendUser(tokenCache.Friends, userName);

                var sharedMatch = sharedUsers.FirstOrDefault(shared =>
                    !string.IsNullOrWhiteSpace(shared.AccessToken)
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

                if (sharedMatch != null)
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
    /// <param name="adminShokoUser">Optional mapped Shoko username for the admin user.</param>
    /// <param name="extraUsers">Active non-admin Plex users, optional PINs, and mapped Shoko usernames.</param>
    /// <param name="tokenCache">Per-sync-run token cache.</param>
    /// <param name="onlyUnwatched">Filter for unwatched items only. Null to return all items.</param>
    /// <param name="hasProgress">Filter for items actively in progress.</param>
    /// <param name="sinceHours">Optional lookback window.</param>
    /// <param name="result">Current sync results state.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A tuple containing the mapped user buckets and the updated sync result.</returns>
    public static async Task<(List<PlexUserBucket> Buckets, PlexWatchedSyncResult Result)> FetchUserBucketsAsync(
        PlexAuth plexAuth,
        PlexClient plexClient,
        ConfigProvider configProvider,
        PlexLibraryTarget target,
        bool includeAdmin,
        string? adminShokoUser,
        List<(string Name, string? Pin, string? ShokoUser)> extraUsers,
        PlexUserTokenCache tokenCache,
        bool? onlyUnwatched,
        bool? hasProgress,
        int? sinceHours,
        PlexWatchedSyncResult result,
        ILogger? logger,
        CancellationToken cancellationToken
    )
    {
        var userBuckets = new List<PlexUserBucket>();
        string typeLabel = target.LibraryType == PlexLibraryType.Movie ? "movies" : "episodes";
        long? minLast = sinceHours > 0 ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (sinceHours.Value * 3600) : null;

        if (includeAdmin)
            try
            {
                List<PlexMetadataItem> adminItems =
                    target.LibraryType == PlexLibraryType.Movie
                        ? await plexClient.GetSectionMoviesAsync(target, null, cancellationToken, onlyUnwatched, hasProgress, null, minLast).ConfigureAwait(false) ?? []
                        : await plexClient.GetSectionEpisodesAsync(target, null, cancellationToken, onlyUnwatched, hasProgress, null, minLast).ConfigureAwait(false) ?? [];

                logger?.LogInformation(
                    "WatchedSyncService: fetched {Count} {TypeLabel} for user admin in library '{Library}' on {Server} (since={Since})",
                    adminItems.Count,
                    typeLabel,
                    target.Title,
                    target.ServerName,
                    minLast?.ToString() ?? "NULL"
                );

                userBuckets.Add(new PlexUserBucket("admin", adminShokoUser, adminItems, null, false));
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                string errorDetail = PlexClient.FormatNetworkError(exception);
                string message = $"Failed to fetch {typeLabel} for Plex user 'admin' in '{target.Title}' on '{target.ServerName}'";
                logger?.LogWarning("WatchedSyncService: {Message} -> {Error}", message, errorDetail);
                result = RecordError(result, result.PerUser, "admin", $"{message} -> {errorDetail}");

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
                    string message = $"Could not resolve Plex access token for configured user '{name}' on '{target.ServerName}'";
                    logger?.LogWarning("WatchedSyncService: {Message}", message);
                    result = RecordError(result, result.PerUser, name, message);
                    continue;
                }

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
                result = RecordError(result, result.PerUser, name, $"{message} -> {errorDetail}");

                if (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
                    break;
            }

        return (userBuckets, result);
    }

    /// <summary>Resolves the Plex Media Server numeric <c>accountID</c> for a configured Plex user to scope session history queries.</summary>
    /// <param name="plexClient">Plex Client service.</param>
    /// <param name="target">Target Plex library.</param>
    /// <param name="userName">Plex username, title, email, or ID.</param>
    /// <param name="tokenCache">Per-sync-run token and account cache.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The resolved PMS account ID, or <c>null</c> if unavailable.</returns>
    public static async Task<int?> ResolvePlexAccountIdAsync(PlexClient plexClient, PlexLibraryTarget target, string userName, PlexUserTokenCache tokenCache, CancellationToken cancellationToken = default)
    {
        if (string.Equals(userName, "admin", StringComparison.OrdinalIgnoreCase))
            return 1;

        var cacheKey = (target.ServerId, userName);
        if (tokenCache.ResolvedAccountIds.TryGetValue(cacheKey, out var cachedId))
            return cachedId;

        var homeUser = FindHomeUser(tokenCache.HomeUsers, userName);
        var matchedFriend = FindFriendUser(tokenCache.Friends, userName);

        int? resolvedId = null;
        if (!string.IsNullOrWhiteSpace(target.ServerUrl))
        {
            if (!tokenCache.SystemAccountsByServer.TryGetValue(target.ServerUrl, out var systemAccounts))
                tokenCache.SystemAccountsByServer[target.ServerUrl] = systemAccounts = await plexClient.GetSystemAccountsAsync(target, cancellationToken).ConfigureAwait(false);

            var candidateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { userName };
            if (!string.IsNullOrWhiteSpace(homeUser?.Title))
                candidateNames.Add(homeUser.Title.Trim());
            if (!string.IsNullOrWhiteSpace(homeUser?.Username))
                candidateNames.Add(homeUser.Username.Trim());
            if (!string.IsNullOrWhiteSpace(matchedFriend?.Username))
                candidateNames.Add(matchedFriend.Username.Trim());
            if (!string.IsNullOrWhiteSpace(matchedFriend?.Title))
                candidateNames.Add(matchedFriend.Title.Trim());

            if (systemAccounts.FirstOrDefault(account => !string.IsNullOrWhiteSpace(account.Name) && candidateNames.Contains(account.Name.Trim())) is { Id: > 0 } matchedAccount)
                resolvedId = matchedAccount.Id;
        }

        if (!resolvedId.HasValue && homeUser is { Id: > 0 })
            resolvedId = homeUser.Id;

        if (!resolvedId.HasValue && !string.IsNullOrWhiteSpace(target.ServerId) && tokenCache.SharedServersByServer.TryGetValue(target.ServerId, out var sharedUsers))
        {
            var sharedMatch = sharedUsers.FirstOrDefault(shared =>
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
            );

            if (int.TryParse(sharedMatch?.UserId, out int sharedUserId) && sharedUserId > 0)
                resolvedId = sharedUserId;
        }

        return tokenCache.ResolvedAccountIds[cacheKey] = resolvedId;
    }

    #endregion

    #region Utils

    /// <summary>Matches a configured Plex user string against a cached list of Plex Home users.</summary>
    /// <param name="homeUsers">The cached Plex Home users.</param>
    /// <param name="userName">The configured username, display title, UUID, or numeric ID.</param>
    /// <returns>The matching <see cref="PlexHomeUser"/>, or <c>null</c> if none matched.</returns>
    private static PlexHomeUser? FindHomeUser(IEnumerable<PlexHomeUser>? homeUsers, string userName) =>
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
    private static PlexFriendUser? FindFriendUser(IEnumerable<PlexFriendUser>? friends, string userName) =>
        friends?.FirstOrDefault(friend =>
            string.Equals(friend.Title?.Trim(), userName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(friend.Username?.Trim(), userName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(friend.Email?.Trim(), userName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(friend.Id?.Trim(), userName, StringComparison.OrdinalIgnoreCase)
        );

    /// <summary>Determines whether a Shoko episode user-data record is actively watched.</summary>
    /// <remarks>
    ///   - Counterintuitively, Shoko's <see cref="IEpisodeUserData.IsWatched"/> can still return <c>true</c> when <c>WatchCount &gt; 0</c>
    ///   - Even after a user marks the episode unwatched (clearing <c>Watched</c> in API v3 / <see cref="IEpisodeUserData.LastPlayedAt"/> to <c>null</c>)
    ///   - Requiring a non-null <see cref="IEpisodeUserData.LastPlayedAt"/> matches Shoko WebUI's watched state and prevents false-positive syncs back to Plex
    /// </remarks>
    /// <param name="userData">The episode user-data record to inspect.</param>
    /// <returns><c>true</c> if the episode is actively watched; otherwise, <c>false</c>.</returns>
    public static bool IsWatched(IEpisodeUserData? userData) => userData is { IsWatched: true, LastPlayedAt: not null };

    /// <summary>Converts unix seconds to DateTime.</summary>
    /// <param name="unixSeconds">The unix timestamp in seconds.</param>
    /// <returns>A UTC DateTime or null if the input is invalid.</returns>
    public static DateTime? UnixSecondsToDateTime(long? unixSeconds) => (unixSeconds > 0) ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds.Value).UtcDateTime : null;

    #endregion
}
