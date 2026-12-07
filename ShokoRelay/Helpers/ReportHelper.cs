using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Text;
using ShokoRelay.AnimeThemes;
using ShokoRelay.Controllers;
using ShokoRelay.Services;
using ShokoRelay.Sync;

namespace ShokoRelay.Helpers;

/// <summary>Utility methods for writing plugin-specific diagnostic reports and CSV summaries.</summary>
public static partial class ReportHelper
{
    #region Report Storage

    /// <summary>Generates and writes a report to the plugin's reports directory using the provided builder logic.</summary>
    /// <typeparam name="T">The type of data being reported.</typeparam>
    /// <param name="fileName">Target filename.</param>
    /// <param name="data">Data object to process.</param>
    /// <param name="builder">Logic to format the data into the StringBuilder.</param>
    /// <param name="logger">Optional logger for reporting write failures.</param>
    public static void WriteReport<T>(string fileName, T data, Action<StringBuilder, T> builder, ILogger? logger = null)
    {
        try
        {
            var stringBuilder = new StringBuilder();
            builder(stringBuilder, data);
            string reportsDir = ReportsDirectory;
            Directory.CreateDirectory(reportsDir);
            VfsShared.WriteTextAtomic(Path.Combine(reportsDir, fileName), stringBuilder.ToString());
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "ReportHelper: Failed to write {FileName}", fileName);
        }
    }

    #endregion

    #region Generic Builder

    /// <summary>Builds a standardized report with a header, an aligned stats block, and an optional list of details.</summary>
    /// <param name="builder">Target builder.</param>
    /// <param name="title">The title for the report header.</param>
    /// <param name="stats">A dictionary of key-value pairs to display in the stats block.</param>
    /// <param name="listHeader">Optional header for the details list.</param>
    /// <param name="items">Optional collection of detail strings.</param>
    public static void BuildReport(StringBuilder builder, string title, Dictionary<string, object> stats, string? listHeader = null, IEnumerable<string>? items = null)
    {
        AppendHeader(builder, title);
        foreach (var stat in stats)
            builder.AppendLine($"  {stat.Key.PadRight(25)}: {stat.Value}");

        if (items?.Any() == true)
        {
            builder.AppendLine();
            if (!string.IsNullOrEmpty(listHeader))
                builder.AppendLine(listHeader);
            foreach (var item in items)
                builder.AppendLine($"  {item}");
        }
    }

    /// <summary>Appends a standardized header to a report string builder.</summary>
    /// <param name="builder">The string builder to append to.</param>
    /// <param name="title">The title for the report header.</param>
    private static void AppendHeader(StringBuilder builder, string title) =>
        builder.AppendLine($"{title} - {DateTime.Now:yyyy-MM-dd HH:mm:ss} - {ShokoRelayConstants.Name} v{ShokoRelayConstants.Version}").AppendLine(new string('-', 90)).AppendLine();

    #endregion

    #region Report Builders

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskPlexAuthRefresh"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Plex discovery result data.</param>
    public static void BuildDiscoveryReport(StringBuilder builder, PlexDiscoveryResult result)
    {
        var libraries = result.Libraries;
        string? customUrl = !string.IsNullOrWhiteSpace(result.CustomUrl) ? result.CustomUrl.Trim().TrimEnd('/') : null;

        AppendHeader(builder, "Plex Discovery Report");
        if (result.Servers != null)
            builder.AppendLine($"  Servers Found            : {result.Servers.Count}");
        builder.AppendLine($"  Libraries Found          : {libraries.Count}");

        if (customUrl != null)
            builder.AppendLine($"  Configured Override URL  : {customUrl}");

        if (result.Servers is { Count: > 0 })
        {
            builder.AppendLine().AppendLine("Discovered Servers:");
            foreach (var server in result.Servers)
            {
                int libraryCount = libraries.Count(library => string.Equals(library.ServerId, server.Id, StringComparison.OrdinalIgnoreCase));
                builder.AppendLine($"  - {server.Name} (ID: {server.Id})");
                builder.AppendLine($"    URL       : {(string.IsNullOrWhiteSpace(server.PreferredUri) ? "Unreachable / None" : server.PreferredUri)}");
                builder.AppendLine($"    Libraries : {libraryCount}");
            }
        }

        var tvLibraries = libraries.Where(library => !string.Equals(library.Type, "movie", StringComparison.OrdinalIgnoreCase)).ToList();
        var movieLibraries = libraries.Where(library => string.Equals(library.Type, "movie", StringComparison.OrdinalIgnoreCase)).ToList();

        void PrintLib(PlexAvailableLibrary library)
        {
            string urlLabel = (customUrl != null && string.Equals(library.ServerUrl.TrimEnd('/'), customUrl, StringComparison.OrdinalIgnoreCase)) ? " [Override]" : "";
            bool isOptionsAgent =
                !string.IsNullOrWhiteSpace(library.Agent)
                && !string.Equals(library.Agent, ShokoRelayConstants.AgentScheme, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(library.Agent, ShokoRelayConstants.MovieAgentScheme, StringComparison.OrdinalIgnoreCase);
            string optionsText =
                !isOptionsAgent ? "n/a"
                : result.AgentOverrides != null && result.AgentOverrides.TryGetValue(library.Agent, out var rawOverrides) && !string.IsNullOrWhiteSpace(rawOverrides)
                    ? rawOverrides.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
                : "Not Cached (Query provider in Plex)";

            builder.AppendLine($"  - [{library.ServerName}] {library.Title}");
            builder.AppendLine($"    URL     : {library.ServerUrl}{urlLabel}");
            builder.AppendLine($"    Agent   : {library.Agent}");
            builder.AppendLine($"    Options : {optionsText}");
            if (library.Locations.Count > 0)
                builder.AppendLine($"    Paths   : {string.Join(", ", library.Locations)}");
        }

        if (tvLibraries.Count > 0)
        {
            builder.AppendLine().AppendLine("TV Shows Libraries:");
            foreach (var library in tvLibraries)
                PrintLib(library);
        }

        if (movieLibraries.Count > 0)
        {
            builder.AppendLine().AppendLine("Movie Libraries:");
            foreach (var library in movieLibraries)
                PrintLib(library);
        }
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskPlexCollectionsBuild"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Build result data.</param>
    public static void BuildCollectionsReport(StringBuilder builder, BuildCollectionsResult result)
    {
        var stats = new Dictionary<string, object>
        {
            ["Mode"] = result.DryRun ? "Dry Run" : "Live",
            ["Elapsed Time"] = $"{result.TotalElapsed.TotalSeconds:F2}s",
            ["Series Processed"] = result.Processed,
            ["Collections Assigned"] = result.Created,
            ["Images Uploaded"] = result.Uploaded,
            ["Images Already Uploaded"] = result.AlreadyUploaded,
            ["Empty Collections Deleted"] = result.DeletedEmptyCollections,
            ["Errors"] = result.Errors,
        };

        var items = new List<string>();

        void AddItems(string header, bool isMovie)
        {
            var assigned = result.CreatedCollections.Where(assignment => assignment.IsMovie == isMovie).OrderBy(assignment => assignment.TargetTitle).ThenBy(assignment => assignment.CollectionName).ToList();
            var uploaded = result.UploadedDetails.Where(upload => upload.IsMovie == isMovie).OrderBy(upload => upload.TargetTitle).ThenBy(upload => upload.CollectionName).ToList();
            var deleted = result.DeletedCollections.Where(deletion => deletion.IsMovie == isMovie).OrderBy(deletion => deletion.TargetTitle).ThenBy(deletion => deletion.CollectionName).ToList();

            if (assigned.Count == 0 && uploaded.Count == 0 && deleted.Count == 0)
                return;

            items.Add(header);
            items.AddRange(assigned.Select(assignment => $"  ASSIGNED: [{assignment.TargetTitle}] {assignment.CollectionName} (Series: {assignment.SeriesId})"));
            items.AddRange(uploaded.Select(upload => $"  UPLOADED: [{upload.TargetTitle}] Applied {upload.Label} for collection -> {upload.CollectionName} (RatingKey: {upload.RatingKey})"));
            items.AddRange(deleted.Select(deletion => $"  REMOVED:  [{deletion.TargetTitle}] {deletion.CollectionName} (RatingKey: {deletion.RatingKey})"));
            items.Add("");
        }

        AddItems("TV Shows Libraries:", false);
        AddItems("Movie Libraries:", true);

        if (result.ErrorsList.Count > 0)
        {
            items.Add("Errors:");
            items.AddRange(result.ErrorsList.Select(error => $"  ERROR: {error}"));
        }

        BuildReport(builder, "Collection Build Report", stats, "Details:", items);
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskPlexRatingsApply"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Rating result data.</param>
    public static void BuildRatingsReport(StringBuilder builder, ApplyRatingsResult result)
    {
        var stats = new Dictionary<string, object>
        {
            ["Mode"] = result.DryRun ? "Dry Run" : "Live",
            ["Elapsed Time"] = $"{result.TotalElapsed.TotalSeconds:F2}s",
            ["Critic Rating Mode"] = Settings.CriticRatingMode,
            ["Series Processed"] = result.ProcessedShows,
            ["Series Updated"] = result.UpdatedShows,
            ["Episodes Processed"] = result.ProcessedEpisodes,
            ["Episodes Updated"] = result.UpdatedEpisodes,
            ["Errors"] = result.Errors,
        };

        var items = new List<string>();

        void AddChanges(string header, string type)
        {
            var changes = result.AppliedChanges.Where(change => change.Type == type).OrderBy(change => change.Title).ToList();
            if (changes.Count == 0)
                return;

            items.Add(header);
            items.AddRange(changes.Select(change => $"  {change.Title} ({change.RatingKey}): {change.OldRating?.ToString("F2") ?? "0.00"} -> {change.NewRating?.ToString("F2") ?? "0.00"}"));
            items.Add("");
        }

        AddChanges("Series Updates:", "Series");
        AddChanges("Episode Updates:", "Episode");
        AddChanges("Movie Updates:", "Movie");

        if (result.ErrorsList.Count > 0)
        {
            items.Add("Errors:");
            items.AddRange(result.ErrorsList.Select(error => $"  ERROR: {error}"));
        }

        BuildReport(builder, "Audience Rating Report", stats, "Details:", items);
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskPlexImagesSync"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Image sync result data.</param>
    public static void BuildImageSyncReport(StringBuilder builder, ImageSyncResult result)
    {
        var stats = new Dictionary<string, object>
        {
            ["Elapsed Time"] = $"{result.TotalElapsed.TotalSeconds:F2}s",
            ["Images Processed"] = result.Processed,
            ["Images Uploaded"] = result.Uploaded,
            ["Images Already Uploaded"] = result.Skipped,
            ["Errors"] = result.Errors,
        };
        var items = result.UploadedDetails.OrderBy(detail => detail).Select(detail => $"UPLOADED: {detail}").ToList();
        items.AddRange(result.ErrorsList.OrderBy(error => error).Select(error => $"ERROR: {error}"));
        BuildReport(builder, "Plex Image Sync Report", stats, "Details:", items);
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskPlexAutomationRun"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Automation run result data.</param>
    /// <param name="apiBase">The base API URL for report links.</param>
    public static void BuildPlexAutomationReport(StringBuilder builder, PlexAutomationRunResult result, string apiBase)
    {
        AppendHeader(builder, "Plex Automation Run Report");
        builder.AppendLine($"  Total Elapsed Time         : {result.TotalElapsed.TotalSeconds:F2}s");
        builder.AppendLine();
        builder.AppendLine("Tasks Executed:");
        builder.AppendLine($"  - Collection Generation    : {result.CollectionsElapsed.TotalSeconds:F2}s");
        builder.AppendLine($"    Report File URL          : {apiBase}/reports/{ShokoRelayConstants.TaskPlexCollectionsBuild}.report");
        builder.AppendLine($"  - Critic Rating Application: {result.RatingsElapsed.TotalSeconds:F2}s");
        builder.AppendLine($"    Report File URL          : {apiBase}/reports/{ShokoRelayConstants.TaskPlexRatingsApply}.report");

        if (result.ImageSyncElapsed.HasValue)
        {
            builder.AppendLine($"  - Plex Image Sync          : {result.ImageSyncElapsed.Value.TotalSeconds:F2}s");
            builder.AppendLine($"    Report File URL          : {apiBase}/reports/{ShokoRelayConstants.TaskPlexImagesSync}.report");
        }

        if (result.TrashElapsed.HasValue)
        {
            builder.AppendLine($"  - Empty Plex Trash         : {result.TrashElapsed.Value.TotalSeconds:F2}s");
            foreach (var message in result.TrashMessages ?? [])
                builder.AppendLine($"    -> {message}");
        }
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskVfsBuild"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Build result data.</param>
    public static void BuildVfsReport(StringBuilder builder, VfsBuildResult result)
    {
        var mode = Settings.Advanced.MovieGenerationMode;
        string modeName = typeof(MovieGenerationMode).GetField(mode.ToString())?.GetCustomAttribute<DisplayAttribute>()?.Name ?? mode.ToString();
        var vfsMode = Settings.Advanced.VfsGenerationMode;
        string vfsModeName = typeof(VfsGenerationMode).GetField(vfsMode.ToString())?.GetCustomAttribute<DisplayAttribute>()?.Name ?? vfsMode.ToString();
        string linkModeDisplay = vfsMode == VfsGenerationMode.Automatic ? $"{vfsModeName} ({(VfsShared.ShouldUseHardLinks() ? "Hard Links" : "Symbolic Links")})" : vfsModeName;
        if (Settings.Advanced.DisableVfsGeneration)
            linkModeDisplay += " [Simulated - VFS Disabled]";

        var stats = new Dictionary<string, object>
        {
            ["Elapsed Time"] = $"{result.TotalElapsed.TotalSeconds:F2}s",
            ["VFS Generation Mode"] = linkModeDisplay,
            ["Movie Generation Mode"] = modeName,
            ["Series Processed"] = result.SeriesProcessed,
            ["Consolidated (Overrides)"] = result.ConsolidatedSeries,
            ["Links Created"] = result.CreatedLinks,
            ["Links Skipped"] = result.Skipped,
            ["Errors"] = result.Errors.Count,
        };
        if (result.SkippedFolders is { Count: > 0 } skippedFolders)
            stats["Skipped Managed Folders"] = skippedFolders.Count;

        var items = new List<string>();
        if (result.SkippedFolders is { Count: > 0 } skippedManagedFolders)
        {
            items.Add("Skipped Managed Folders:");
            items.AddRange(skippedManagedFolders.Select(folderInfo => $"  {folderInfo}"));
            items.Add("");
        }

        if (result.CleanupDetails.Any())
        {
            items.Add("Cleanup Details:");
            items.AddRange(result.CleanupDetails.OrderBy(cleanup => cleanup.Path).Select(cleanup => $"[{cleanup.ElapsedMs, 5}ms] {cleanup.Path}"));
            items.Add("");
        }

        var tvSeries = result.SeriesDetails.Where(detail => !detail.IsMovie).ToList();
        var movies = result.SeriesDetails.Where(detail => detail.IsMovie).ToList();

        if (tvSeries.Count > 0)
        {
            items.Add("Processed Series Details:");
            items.AddRange(tvSeries.OrderByDescending(detail => detail.ElapsedMs).ThenBy(detail => detail.Name).Select(detail => $"[{detail.ElapsedMs, 5}ms] {detail.Name} ({detail.CreatedLinks} links)"));
        }

        if (movies.Count > 0)
        {
            if (tvSeries.Count > 0)
                items.Add("");
            items.Add("Processed Movie Details:");
            items.AddRange(movies.OrderByDescending(detail => detail.ElapsedMs).ThenBy(detail => detail.Name).Select(detail => $"[{detail.ElapsedMs, 5}ms] {detail.Name} ({detail.CreatedLinks} links)"));
        }

        if (result.SkippedDetails.Any())
        {
            items.Add("");
            items.Add("Skipped Items:");
            items.AddRange(result.SkippedDetails.OrderBy(skippedItem => skippedItem).Select(skippedItem => $"SKIPPED: {skippedItem}"));
        }
        items.AddRange(result.Errors.OrderBy(error => error).Select(error => $"ERROR: {error}"));

        BuildReport(builder, "VFS Generation Report", stats, "Report Details:", items);
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskVfsAudit"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Audit result data.</param>
    public static void BuildVfsAuditReport(StringBuilder builder, VfsAuditResult result)
    {
        var stats = new Dictionary<string, object>
        {
            ["Elapsed Time"] = $"{result.TotalElapsed.TotalSeconds:F2}s",
            ["Series Checked"] = result.SeriesChecked,
            ["Broken Links Removed"] = result.BrokenLinksRemoved,
            ["Orphaned Folders Removed"] = result.OrphanedFoldersRemoved,
            ["Errors"] = result.Errors.Count,
        };
        var items = result.RemovedItems.OrderBy(removedItem => removedItem).ToList();
        items.AddRange(result.Errors.OrderBy(error => error).Select(error => $"ERROR: {error}"));
        BuildReport(builder, "VFS Audit Report", stats, "Details:", items);
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskShokoPurgeMissing"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="dryRun">Dry run flag.</param>
    /// <param name="trashOnly">Whether Shoko database purging was skipped to evaluate/empty Plex trash only.</param>
    /// <param name="removed">List of removed paths.</param>
    /// <param name="plexRemoved">List of Plex trashed paths.</param>
    /// <param name="plexMessages">List of Plex trash status messages.</param>
    /// <param name="skippedOfflineFolders">Optional list of offline/unmounted managed folders skipped during missing-file evaluation.</param>
    public static void BuildPurgeMissingReport(
        StringBuilder builder,
        bool dryRun,
        bool trashOnly,
        IReadOnlyList<string>? removed,
        IReadOnlyList<string>? plexRemoved,
        IReadOnlyList<string>? plexMessages,
        IReadOnlyList<string>? skippedOfflineFolders = null
    )
    {
        var stats = new Dictionary<string, object>
        {
            ["Mode"] = dryRun ? "Dry Run" : "Live",
            ["Trash Only"] = trashOnly,
            ["Shoko Missing Files"] = removed?.Count ?? 0,
            ["Plex Trash Items"] = plexRemoved?.Count ?? 0,
        };
        if (skippedOfflineFolders?.Count > 0)
            stats["Skipped Offline Folders"] = skippedOfflineFolders.Count;

        var items = new List<string>();
        if (skippedOfflineFolders?.Count > 0)
        {
            items.Add("Skipped Offline Folders:");
            items.AddRange(skippedOfflineFolders.OrderBy(folder => folder).Select(folder => $"  {folder}"));
            items.Add("");
        }
        if (plexMessages?.Count > 0)
        {
            items.Add("Plex Trash Status:");
            items.AddRange(plexMessages.Select(message => $"  {message}"));
            items.Add("");
        }
        if (removed?.Count > 0)
        {
            items.Add("Shoko Removed Paths:");
            items.AddRange(removed.OrderBy(path => path).Select(path => $"  {path}"));
            items.Add("");
        }
        if (plexRemoved?.Count > 0)
        {
            items.Add("Plex Trashed Items:");
            items.AddRange(plexRemoved.OrderBy(path => path).Select(path => $"  {path}"));
        }

        BuildReport(builder, "Purge Missing Files Report", stats, "Details:", items);
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskShokoSyncWatched"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Sync result data.</param>
    /// <param name="direction">Sync direction string.</param>
    /// <param name="dryRun">Dry run flag.</param>
    /// <param name="includeRatings">Whether ratings were synced.</param>
    /// <param name="ignoreRewatches">Whether rewatches were ignored and earliest Plex play dates resolved.</param>
    /// <param name="includeProgress">Whether playback progress was synced.</param>
    public static void BuildSyncWatchedReport(StringBuilder builder, PlexWatchedSyncResult result, string direction, bool dryRun, bool includeRatings, bool ignoreRewatches = false, bool includeProgress = false)
    {
        var stats = new Dictionary<string, object>
        {
            ["Direction"] = direction,
            ["Mode"] = dryRun ? "Dry Run" : "Live",
            ["Include Ratings"] = includeRatings,
            ["Include Progress"] = includeProgress,
        };
        if (string.Equals(direction, "Plex->Shoko", StringComparison.OrdinalIgnoreCase) || string.Equals(direction, "Plex<->Shoko", StringComparison.OrdinalIgnoreCase))
            stats["Ignore Rewatches"] = ignoreRewatches;
        stats["Processed"] = result.Processed;
        stats["Marked"] = result.MarkedWatched;
        stats["Progress Updated"] = result.ProgressUpdated;
        stats["Skipped"] = result.Skipped;
        if (includeRatings || result.VotesFound > 0)
        {
            stats["Votes Found"] = result.VotesFound;
            stats["Votes Updated"] = result.VotesUpdated;
            stats["Votes Skipped"] = result.VotesSkipped;
        }
        if (result.Errors > 0)
            stats["Errors"] = result.Errors;

        var items = new List<string>();
        if (result.PerUser.Count > 0)
        {
            items.Add("Per-User Summary:");
            foreach (var (plexUser, userStats) in result.PerUser.OrderBy(userEntry => userEntry.Key))
                items.Add(
                    $"  {plexUser}: Processed={userStats.Processed}, Marked={userStats.MarkedWatched}, Progress={userStats.ProgressUpdated}, Skipped={userStats.Skipped}{(userStats.Errors > 0 ? $", Errors={userStats.Errors}" : "")}"
                );
            items.Add("");
        }

        foreach (var userGroup in result.PerUserChanges.OrderBy(userEntry => userEntry.Key))
        {
            string? shokoUser = userGroup.Value.FirstOrDefault(change => !string.IsNullOrWhiteSpace(change.ShokoUser))?.ShokoUser;
            items.Add(string.IsNullOrWhiteSpace(shokoUser) ? $"User: {userGroup.Key}" : $"User: {userGroup.Key} -> Shoko: {shokoUser}");
            var byLibrary = userGroup.Value.GroupBy(change => change.LibraryName ?? "Default").OrderBy(group => group.Key);

            foreach (var libraryGroup in byLibrary)
            {
                items.Add($"  Library: {libraryGroup.Key}");
                items.AddRange(
                    libraryGroup
                        .OrderBy(change => change.SeriesTitle)
                        .ThenBy(change => change.SeasonNumber)
                        .ThenBy(change => change.EpisodeNumber)
                        .Select(change =>
                        {
                            string firstPlaySuffix =
                                change.UsedEarlierWatchDate && change.LastViewedAt.HasValue
                                    ? $" (First Play: {change.LastViewedAt.Value.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)})"
                                    : "";
                            string ratingSuffix = change.PlexUserRating.HasValue ? $" ({change.PlexUserRating.Value.ToString("0.#", CultureInfo.InvariantCulture)})" : "";
                            string action = change.Reason switch
                            {
                                "progress_updated" => "Updated Progress",
                                "rating_updated" => $"Updated Rating{ratingSuffix}",
                                "marked_and_rated" => $"Marked{firstPlaySuffix} & Updated Rating{ratingSuffix}",
                                _ => change.WouldMark && string.IsNullOrEmpty(change.Reason) ? $"Marked{firstPlaySuffix}" : "Already Watched",
                            };
                            string directionTag = !string.IsNullOrWhiteSpace(change.Direction) ? $" [{change.Direction}]" : "";
                            return $"    - {change.SeriesTitle} (S{change.SeasonNumber:D2}E{change.EpisodeNumber:D2}) -> {action}{directionTag}";
                        })
                );
            }
        }

        if (result.ErrorsList.Count > 0)
        {
            items.Add("");
            items.Add("Errors:");
            items.AddRange(result.ErrorsList.Select(error => $"  ERROR: {error}"));
        }

        BuildReport(builder, "Sync Watched Report", stats, "Change Details:", items);
    }

    /// <summary>Formats and writes the watched-state sync report file using effective automation settings for any null overrides.</summary>
    /// <param name="result">The completed sync result.</param>
    /// <param name="ratings">Optional ratings override.</param>
    /// <param name="ignoreRewatches">Optional ignore-rewatches override.</param>
    /// <param name="includeProgress">Optional progress override.</param>
    /// <param name="logger">Optional logger for write failures.</param>
    public static void WriteSyncWatchedReport(PlexWatchedSyncResult result, bool? ratings = null, bool? ignoreRewatches = null, bool? includeProgress = null, ILogger? logger = null) =>
        WriteReport(
            $"{ShokoRelayConstants.TaskShokoSyncWatched}.report",
            result,
            (builder, report) =>
                BuildSyncWatchedReport(
                    builder,
                    report,
                    report.Direction,
                    report.DryRun,
                    ratings ?? Settings.Automation.ShokoSyncWatchedIncludeRatings,
                    ignoreRewatches ?? Settings.Automation.ShokoSyncWatchedIgnoreRewatches,
                    includeProgress ?? Settings.Automation.ShokoSyncWatchedIncludeProgress
                ),
            logger
        );

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskMapSymlinks"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Map result data.</param>
    public static void BuildSourceLinkReport(StringBuilder builder, SourceLinkResult result)
    {
        var stats = new Dictionary<string, object> { ["Mode"] = result.IsPurge ? "Purge" : "Map", ["Operations Completed"] = result.Count };
        BuildReport(builder, "Source Link Report", stats, result.IsPurge ? "Links Purged:" : "Links Created:", result.Details.OrderBy(detail => detail));
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskAtVfsBuild"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Build result data.</param>
    /// <param name="filter">Optional comma-separated list of Shoko or AniDB series IDs to filter the operation.</param>
    public static void BuildAtVfsBuildReport(StringBuilder builder, AnimeThemesMappingApplyResult result, List<int> filter)
    {
        var mode = VfsShared.ResolveAnimeThemesAbsolutePath() != null ? AnimeThemesTransferMode.Disabled : Settings.Advanced.AnimeThemesCrossRootMode;
        string modeName = typeof(AnimeThemesTransferMode).GetField(mode.ToString())?.GetCustomAttribute<DisplayAttribute>()?.Name ?? mode.ToString();

        var stats = new Dictionary<string, object>
        {
            ["Elapsed Time"] = $"{result.Elapsed.TotalSeconds:F2}s",
            ["Cross-Root Mode"] = modeName,
            ["Series Matched"] = result.SeriesMatched,
            ["Series Skipped"] = result.Skipped,
            ["Links Created"] = result.LinksCreated,
            ["Errors"] = result.Errors.Count,
        };
        if (mode != AnimeThemesTransferMode.Disabled || result.Hardlinked > 0 || result.Copied > 0 || result.Moved > 0)
        {
            stats["Files Hardlinked"] = result.Hardlinked;
            stats["Files Copied"] = result.Copied;
            stats["Files Moved"] = result.Moved;
        }
        if (filter.Count > 0)
            stats["Filter"] = string.Join(", ", filter);

        var items = new List<string>();
        if (result.TransferDetails.Count > 0)
        {
            items.Add("Cross-Root Transfers:");
            items.AddRange(result.TransferDetails.OrderBy(detail => detail).Select(detail => $"  {detail}"));
            items.Add("");
        }

        if (result.CacheEntries.Count > 0)
        {
            items.Add("Planned Links:");
            items.AddRange(result.CacheEntries.OrderBy(entry => entry.VfsPath).Select(entry => $"  {entry.VfsPath} (VideoID: {entry.VideoId})"));
        }

        if (result.Errors.Count > 0)
        {
            if (items.Count > 0)
                items.Add("");
            items.Add("Errors:");
            items.AddRange(result.Errors.OrderBy(error => error).Select(error => $"  ERROR: {error}"));
        }

        BuildReport(builder, "AnimeThemes: VFS Build Report", stats, "Details:", items);
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskAtMapBuild"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Map result data.</param>
    public static void BuildAtVfsMapReport(StringBuilder builder, AnimeThemesMappingBuildResult result)
    {
        var stats = new Dictionary<string, object>
        {
            ["Entries Written"] = result.EntriesWritten,
            ["Reused"] = result.Reused,
            ["Errors"] = result.Errors,
        };
        BuildReport(builder, "AnimeThemes: Mapping Build Report", stats, "Messages:", result.Messages);
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskAtMp3Build"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Batch result data.</param>
    public static void BuildAtMp3Report(StringBuilder builder, ThemeMp3BatchResult result)
    {
        var stats = new Dictionary<string, object>
        {
            ["Root"] = result.Root,
            ["Processed"] = result.Processed,
            ["Skipped"] = result.Skipped,
            ["Errors"] = result.Errors,
        };

        // Sort priority: [ok] (0), [skipped] (1), [error] (2). Secondary sort by Folder path since that is the primary text displayed in the report.
        var items = result
            .Items.OrderBy(item =>
                item.Status == "ok" ? 0
                : item.Status == "skipped" ? 1
                : 2
            )
            .ThenBy(item => item.Folder)
            .Select(item =>
            {
                string line = $"[{item.Status}] {item.Folder}";
                return item.Status == "ok" ? (!string.IsNullOrWhiteSpace(item.Slug) ? $"{line} | {item.Slug}" : line) : (!string.IsNullOrWhiteSpace(item.Message) ? $"{line} | {item.Message}" : line);
            })
            .ToList();

        BuildReport(builder, "AnimeThemes: MP3 Batch Report", stats, "Item Details:", items);
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskAtMp3Audit"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Audit result data.</param>
    public static void BuildAtMp3AuditReport(StringBuilder builder, ThemeMp3AuditResult result)
    {
        var stats = new Dictionary<string, object>
        {
            ["Non-OP1 Themes Checked"] = result.Processed,
            ["Missing Slugs Fixed"] = result.MissingSlugsFixed,
            ["Non-Standard Themes"] = result.UpgradesFound,
            ["Overridden Openings"] = result.OverriddenOps.Count,
            ["Overridden Endings"] = result.OverriddenEds.Count,
            ["Errors"] = result.ErrorsList.Count,
        };

        var items = new List<string>();

        if (result.Upgrades.Count > 0)
        {
            items.Add("Non-Standard Themes:");
            items.AddRange(result.Upgrades.OrderBy(upgrade => upgrade).Select(upgrade => $"  {upgrade}"));
            items.Add("");
        }

        if (result.OverriddenOps.Count > 0)
        {
            items.Add("Overridden Openings:");
            items.AddRange(result.OverriddenOps.OrderBy(overrideEntry => overrideEntry).Select(overrideEntry => $"  {overrideEntry}"));
            items.Add("");
        }

        if (result.OverriddenEds.Count > 0)
        {
            items.Add("Overridden Endings:");
            items.AddRange(result.OverriddenEds.OrderBy(overrideEntry => overrideEntry).Select(overrideEntry => $"  {overrideEntry}"));
            items.Add("");
        }

        if (result.ErrorsList.Count > 0)
        {
            items.Add("Errors:");
            items.AddRange(result.ErrorsList.OrderBy(error => error).Select(error => $"ERROR: {error}"));
        }

        BuildReport(builder, "AnimeThemes: MP3 Audit Report", stats, "Details:", items);
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskAtWebmDownload"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Download result data.</param>
    public static void BuildWebmDownloadReport(StringBuilder builder, WebmDownloadResult result)
    {
        var stats = new Dictionary<string, object>
        {
            ["Downloaded"] = result.Downloaded,
            ["Skipped"] = result.Skipped,
            ["Errors"] = result.Errors,
        };
        var items = result.Downloads.OrderBy(download => download).Select(download => $"DOWNLOADED: {download}").ToList();
        items.AddRange(result.Messages.OrderBy(message => message).Select(message => $"MESSAGE: {message}"));
        BuildReport(builder, "AnimeThemes: WebM Download Report", stats, "Details:", items);
    }

    #endregion
}
