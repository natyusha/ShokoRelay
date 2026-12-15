using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text;
using ShokoRelay.AnimeThemes;

namespace ShokoRelay.Helpers;

public static partial class ReportHelper
{
    #region AnimeThemes Reports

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
            ["Links Created"] = $"{result.LinksCreated} (TV: {result.TvLinks}, Movie: {result.MovieLinks})",
            ["Filtered by Overlap"] = result.FilteredByOverlap,
            ["Filtered by Prefer NC"] = result.FilteredByPreferNc,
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
            AddListSection(items, "Cross-Root Transfers:", result.TransferDetails.OrderBy(static detail => detail).Select(static detail => $"  {detail}"));

        if (result.CacheEntries.Count > 0)
            AddListSection(items, "Planned Links:", result.CacheEntries.OrderBy(static entry => entry.VfsPath).Select(static entry => $"  {entry.VfsPath} (VideoID: {entry.VideoId})"));

        if (result.Errors.Count > 0)
            AddListSection(items, "Errors:", result.Errors.OrderBy(static error => error).Select(static error => $"  ERROR: {error}"));
        TrimTrailingBlankLine(items);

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
            ["Reused"] = $"{result.Reused} (Path: {result.ReusedByPath}, Filename: {result.ReusedByFilename})",
            ["Newly Mapped"] = result.NewlyMapped,
            ["Missing AniDB ID"] = result.MissingAnidbId,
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
            ["VFS Links Created"] = result.VfsLinksCreated,
            ["Skipped"] = $"{result.Skipped} (Exists: {result.SkippedAlreadyExists}, Not Found: {result.SkippedNotFound}, Seasonal: {result.SkippedSeasonal}, Duplicate Series: {result.SkippedDuplicateSeries})",
            ["Errors"] = result.Errors,
        };

        // Sort priority: [ok] (0), [skipped] (1), [error] (2). Secondary sort by Folder path since that is the primary text displayed in the report.
        var items = result
            .Items.OrderBy(static item =>
                item.Status == "ok" ? 0
                : item.Status == "skipped" ? 1
                : 2
            )
            .ThenBy(static item => item.Folder)
            .Select(static item =>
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
            ["Non-Standard Themes"] = $"{result.UpgradesFound} (OP: {result.OpUpgradesFound}, ED: {result.EdUpgradesFound})",
            ["Overridden Openings"] = result.OverriddenOps.Count,
            ["Overridden Endings"] = result.OverriddenEds.Count,
            ["Errors"] = result.ErrorsList.Count,
        };

        var items = new List<string>();
        if (result.Upgrades.Count > 0)
            AddListSection(items, "Non-Standard Themes:", result.Upgrades.OrderBy(static upgrade => upgrade).Select(static upgrade => $"  {upgrade}"));
        if (result.OverriddenOps.Count > 0)
            AddListSection(items, "Overridden Openings:", result.OverriddenOps.OrderBy(static overrideEntry => overrideEntry).Select(static overrideEntry => $"  {overrideEntry}"));
        if (result.OverriddenEds.Count > 0)
            AddListSection(items, "Overridden Endings:", result.OverriddenEds.OrderBy(static overrideEntry => overrideEntry).Select(static overrideEntry => $"  {overrideEntry}"));
        if (result.ErrorsList.Count > 0)
            AddListSection(items, "Errors:", result.ErrorsList.OrderBy(static error => error).Select(static error => $"ERROR: {error}"));
        TrimTrailingBlankLine(items);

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
            ["Skipped (Already Mapped)"] = result.SkippedAlreadyMapped,
            ["Unmapped Found Locally"] = result.UnmappedFoundLocally,
            ["Auto-Mapped"] = result.AutoMapped,
            ["Rate-Limit Retries"] = result.RateLimitRetries,
            ["Errors"] = result.Errors,
        };
        var items = result.Downloads.OrderBy(static download => download).Select(static download => $"DOWNLOADED: {download}").ToList();
        items.AddRange(result.Messages.OrderBy(static message => message).Select(static message => $"MESSAGE: {message}"));
        BuildReport(builder, "AnimeThemes: WebM Download Report", stats, "Details:", items);
    }

    #endregion
}
