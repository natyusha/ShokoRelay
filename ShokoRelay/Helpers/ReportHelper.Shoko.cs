using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using ShokoRelay.Controllers;
using ShokoRelay.Services;
using ShokoRelay.Sync;

namespace ShokoRelay.Helpers;

public static partial class ReportHelper
{
    #region Shoko & VFS Reports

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
            ["Operating System"] = RuntimeInformation.OSDescription,
            ["Elapsed Time"] = $"{result.TotalElapsed.TotalSeconds:F2}s",
            ["VFS Generation Mode"] = linkModeDisplay,
            ["Movie Generation Mode"] = modeName,
            ["Series Processed"] = result.SeriesProcessed,
            ["Consolidated (Overrides)"] = result.ConsolidatedSeries,
            ["Links Created"] = $"{result.CreatedLinks} (Video: {result.VideoLinks}, Sidecar: {result.SidecarLinks}, Extra: {result.ExtraLinks})",
            ["Link Types"] = $"Hardlinks: {result.Hardlinks}, Symlinks: {result.Symlinks}",
            ["AnimeThemes Restored"] = result.AnimeThemesLinks,
            ["Links Skipped"] = result.Skipped,
            ["Errors"] = result.Errors.Count,
        };
        if (result.SkippedFolders is { Count: > 0 } skippedFolders)
            stats["Skipped Managed Folders"] = skippedFolders.Count;

        var items = new List<string>();
        if (
            OperatingSystem.IsWindows()
            && (
                vfsMode == VfsGenerationMode.SymbolicLinks
                || !VfsShared.ShouldUseHardLinks()
                || result.Errors.Any(static error => error.Contains("Developer Mode", StringComparison.OrdinalIgnoreCase) || error.Contains("privilege", StringComparison.OrdinalIgnoreCase))
            )
        )
            AddListSection(
                items,
                "Windows Symbolic Link Notice:",
                [
                    "  Creating symbolic links on Windows requires Developer Mode or Administrator privileges.",
                    "  Enable Developer Mode: https://learn.microsoft.com/en-us/windows/advanced-settings/developer-mode",
                ]
            );

        if (result.SkippedFolders is { Count: > 0 } skippedManagedFolders)
            AddListSection(items, "Skipped Managed Folders:", skippedManagedFolders.Select(static folderInfo => $"  {folderInfo}"));

        if (result.PerRootLinks.Count > 1)
            AddListSection(items, "Per-Root Link Counts:", result.PerRootLinks.OrderBy(static pair => pair.Key, VfsShared.PathComparer).Select(static pair => $"  {pair.Key} ({pair.Value} links)"));

        if (result.CleanupDetails.Any())
            AddListSection(items, "Cleanup Details:", result.CleanupDetails.OrderBy(static cleanup => cleanup.Path).Select(static cleanup => $"[{cleanup.ElapsedMs, 5}ms] {cleanup.Path}"));

        AddListSection(
            items,
            "Processed Series Details:",
            result
                .SeriesDetails.Where(static detail => !detail.IsMovie)
                .OrderByDescending(static detail => detail.ElapsedMs)
                .ThenBy(static detail => detail.Name)
                .Select(static detail => $"[{detail.ElapsedMs, 5}ms] {detail.Name} ({detail.CreatedLinks} links)")
        );

        AddListSection(
            items,
            "Processed Movie Details:",
            result
                .SeriesDetails.Where(static detail => detail.IsMovie)
                .OrderByDescending(static detail => detail.ElapsedMs)
                .ThenBy(static detail => detail.Name)
                .Select(static detail => $"[{detail.ElapsedMs, 5}ms] {detail.Name} ({detail.CreatedLinks} links)")
        );

        if (result.SkippedDetails.Any())
            AddListSection(items, "Skipped Items:", result.SkippedDetails.OrderBy(static skippedItem => skippedItem).Select(static skippedItem => $"SKIPPED: {skippedItem}"));

        items.AddRange(result.Errors.OrderBy(static error => error).Select(static error => $"ERROR: {error}"));
        TrimTrailingBlankLine(items);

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
            ["Series Checked"] = $"{result.SeriesChecked} (TV: {result.TvSeriesChecked}, Movie: {result.MovieSeriesChecked})",
            ["Broken Links Removed"] = $"{result.BrokenLinksRemoved} (TV: {result.TvBrokenLinksRemoved}, Movie: {result.MovieBrokenLinksRemoved})",
            ["Orphaned Folders Removed"] = $"{result.OrphanedFoldersRemoved} (Series: {result.OrphanedSeriesFoldersRemoved}, Empty Subfolders: {result.EmptySubfoldersRemoved})",
            ["Errors"] = result.Errors.Count,
        };
        var items = result.RemovedItems.OrderBy(static removedItem => removedItem).ToList();
        items.AddRange(result.Errors.OrderBy(static error => error).Select(static error => $"ERROR: {error}"));
        BuildReport(builder, "VFS Audit Report", stats, "Details:", items);
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskShokoPurgeMissing"/> from a <see cref="ShokoController.PurgeMissingResult"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">The consolidated purge-missing result.</param>
    public static void BuildPurgeMissingReport(StringBuilder builder, ShokoController.PurgeMissingResult result)
    {
        int totalShokoRemoved = result.Removed?.Count ?? 0;
        var stats = new Dictionary<string, object>
        {
            ["Mode"] = result.DryRun ? "Dry Run" : "Live",
            ["Trash Only"] = result.TrashOnly,
            ["Shoko Missing Files"] = totalShokoRemoved > 0 ? $"{totalShokoRemoved} (Missing: {result.MissingFromDiskCount}, Ignored: {result.IgnoredRuleCount})" : 0,
            ["Plex Trash Items"] = result.PlexRemoved?.Count ?? 0,
        };
        if (result.SkippedOfflineFolders?.Count > 0)
            stats["Skipped Offline Folders"] = result.SkippedOfflineFolders.Count;

        var items = new List<string>();
        if (result.SkippedOfflineFolders?.Count > 0)
            AddListSection(items, "Skipped Offline Folders:", result.SkippedOfflineFolders.OrderBy(static folder => folder).Select(static folder => $"  {folder}"));
        if (result.PlexMessages?.Count > 0)
            AddListSection(items, "Plex Trash Status:", result.PlexMessages.Select(static message => $"  {message}"));
        if (result.Removed?.Count > 0)
            AddListSection(items, "Shoko Removed Paths:", result.Removed.OrderBy(static path => path).Select(static path => $"  {path}"));
        if (result.PlexRemoved?.Count > 0)
            AddListSection(items, "Plex Trashed Items:", result.PlexRemoved.OrderBy(static path => path).Select(static path => $"  {path}"));
        TrimTrailingBlankLine(items);

        BuildReport(builder, "Purge Missing Files Report", stats, "Details:", items);
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskShokoSyncWatched"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Sync result data.</param>
    /// <param name="includeRatings">Optional override for whether ratings were synced; defaults to configured automation settings.</param>
    /// <param name="ignoreRewatches">Optional override for whether rewatches were ignored; defaults to configured automation settings.</param>
    /// <param name="includeProgress">Optional override for whether playback progress was synced; defaults to configured automation settings.</param>
    public static void BuildSyncWatchedReport(StringBuilder builder, PlexWatchedSyncResult result, bool? includeRatings = null, bool? ignoreRewatches = null, bool? includeProgress = null)
    {
        bool resolvedRatings = includeRatings ?? Settings.Automation.ShokoSyncWatchedIncludeRatings;
        bool resolvedIgnoreRewatches = ignoreRewatches ?? Settings.Automation.ShokoSyncWatchedIgnoreRewatches;
        bool resolvedProgress = includeProgress ?? Settings.Automation.ShokoSyncWatchedIncludeProgress;

        var stats = new Dictionary<string, object>
        {
            ["Direction"] = result.Direction,
            ["Mode"] = result.DryRun ? "Dry Run" : "Live",
            ["Include Ratings"] = resolvedRatings,
            ["Include Progress"] = resolvedProgress,
        };
        if (string.Equals(result.Direction, "Plex 🡺 Shoko", StringComparison.OrdinalIgnoreCase) || string.Equals(result.Direction, "Plex ⇄ Shoko", StringComparison.OrdinalIgnoreCase))
            stats["Ignore Rewatches"] = resolvedIgnoreRewatches;
        stats["Processed"] = result.Processed;
        stats["Marked"] = result.MarkedWatched;
        stats["Progress Updated"] = result.ProgressUpdated;
        stats["Skipped"] = result.Skipped;
        if (result.ToShokoResult is { } toShoko && result.ToPlexResult is { } toPlex)
        {
            stats["Plex 🡺 Shoko"] = $"Processed={toShoko.Processed}, Marked={toShoko.MarkedWatched}, Progress={toShoko.ProgressUpdated}, Skipped={toShoko.Skipped}";
            stats["Plex 🡸 Shoko"] = $"Processed={toPlex.Processed}, Marked={toPlex.MarkedWatched}, Progress={toPlex.ProgressUpdated}, Skipped={toPlex.Skipped}";
        }
        if (resolvedRatings || result.VotesFound > 0)
        {
            stats["Votes Found"] = result.VotesFound;
            stats["Votes Updated"] = result.VotesUpdated;
            stats["Votes Skipped"] = result.VotesSkipped;
        }
        if (result.Errors > 0)
            stats["Errors"] = result.Errors;

        var items = new List<string>();
        if (result.SkippedReasons.Count > 0)
            AddListSection(
                items,
                "Skipped Breakdown:",
                result.SkippedReasons.OrderByDescending(static entry => entry.Value).ThenBy(static entry => entry.Key, StringComparer.OrdinalIgnoreCase).Select(static entry => $"  {entry.Key}: {entry.Value}")
            );

        if (result.PerUser.Count > 0)
            AddListSection(
                items,
                "Per-User Summary:",
                result
                    .PerUser.OrderBy(static userEntry => userEntry.Key)
                    .Select(static entry =>
                        $"  {entry.Key}: Processed={entry.Value.Processed}, Marked={entry.Value.MarkedWatched}, Progress={entry.Value.ProgressUpdated}, Skipped={entry.Value.Skipped}"
                        + (entry.Value.Errors > 0 ? $", Errors={entry.Value.Errors}" : "")
                    )
            );

        foreach (var userGroup in result.PerUserChanges.OrderBy(static userEntry => userEntry.Key))
        {
            string? shokoUser = userGroup.Value.FirstOrDefault(static change => !string.IsNullOrWhiteSpace(change.ShokoUser))?.ShokoUser;
            items.Add(string.IsNullOrWhiteSpace(shokoUser) ? $"User: {userGroup.Key}" : $"User: {userGroup.Key} -> Shoko: {shokoUser}");
            var byLibrary = userGroup.Value.GroupBy(static change => change.LibraryName ?? "Default").OrderBy(static group => group.Key);

            foreach (var libraryGroup in byLibrary)
            {
                items.Add($"  Library: {libraryGroup.Key}");
                items.AddRange(
                    libraryGroup
                        .OrderBy(static change => change.SeriesTitle)
                        .ThenBy(static change => change.SeasonNumber)
                        .ThenBy(static change => change.EpisodeNumber)
                        .Select(static change =>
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
            items.AddRange(result.ErrorsList.Select(static error => $"  ERROR: {error}"));
        }

        TrimTrailingBlankLine(items);
        BuildReport(builder, "Sync Watched Report", stats, "Change Details:", items);
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskMapSymlinks"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Map result data.</param>
    public static void BuildSourceLinkReport(StringBuilder builder, SourceLinkResult result)
    {
        var stats = new Dictionary<string, object> { ["Mode"] = result.IsPurge ? "Purge" : "Map", ["Operations Completed"] = result.Count };
        if (!result.IsPurge)
        {
            stats["Videos Linked"] = result.VideosLinked;
            stats["Sidecars Linked"] = result.SidecarsLinked;
            stats["Attachments Linked"] = result.AttachmentsLinked;
            stats["Missing Sources Skipped"] = result.MissingSourcesSkipped;
            if (result.PathEscapesRejected > 0)
                stats["Path Escapes Rejected"] = result.PathEscapesRejected;
        }
        BuildReport(builder, "Source Link Report", stats, result.IsPurge ? "Links Purged:" : "Links Created:", result.Details.OrderBy(static detail => detail));
    }

    #endregion
}
