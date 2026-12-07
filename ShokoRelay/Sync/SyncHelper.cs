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
public static partial class SyncHelper
{
    #region Concurrency

    /// <summary>Global semaphore to prevent concurrent watched-state synchronization tasks.</summary>
    public static readonly SemaphoreSlim SyncLock = new(1, 1);

    #endregion

    #region Buckets & Merging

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
        new(
            plexUser,
            shokoUser,
            libraryName,
            shokoEpisodeId,
            seriesTitle,
            seasonNumber,
            episodeNumber,
            ratingKey,
            guid,
            filePath,
            lastViewedAt,
            wouldMark,
            alreadyWatchedInShoko,
            reason,
            plexUserRating,
            shokoUserRating,
            usedEarlierWatchDate,
            direction
        );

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

    #region Execution & Utils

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
