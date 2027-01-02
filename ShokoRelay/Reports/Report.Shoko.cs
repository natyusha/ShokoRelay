using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Shoko.Abstractions.Metadata.Containers;
using ShokoRelay.Controllers;
using ShokoRelay.Sync;

namespace ShokoRelay.Reports;

public static partial class Report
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

    /// <summary>Builds a sectioned CSV report listing every Shoko series and its TMDB/AniList links and default titles grouped by link completeness.</summary>
    /// <param name="metadataService">The Shoko metadata service used to enumerate all series.</param>
    /// <param name="includeEpisodes">When <c>true</c>, emits indented per-episode link and default title rows beneath each series row.</param>
    /// <returns>A CSV-formatted report string grouped into Fully Linked, Missing TMDB Link, Missing AniList Link, and Has No Links buckets.</returns>
    public static string BuildLinksReport(IMetadataService metadataService, bool includeEpisodes = false)
    {
        bool hasAniListSource = MetadataSource.TryGet("anilist", out var anilistSource);
        var fullyLinked = new List<string>();
        var missingTmdb = new List<string>();
        var missingAniList = new List<string>();
        var hasNoLinks = new List<string>();
        var (fullyLinkedCount, missingTmdbCount, missingAniListCount, hasNoLinksCount) = (0, 0, 0, 0);

        // Escapes a CSV field using RFC-4180 quoting while flattening embedded line breaks
        static string EscapeCsvField(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;

            string flat = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return flat.IndexOfAny([',', '"']) >= 0 ? $"\"{flat.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : flat;
        }

        // Resolves a provider entry's native site default title, falling back to its Main title or PreferredTitle if unavailable
        static string GetDefaultTitle(IWithTitles entity) =>
            entity.DefaultTitle?.Value is { Length: > 0 } defaultTitle
                ? defaultTitle
                : (entity.Titles.FirstOrDefault(static title => title.Type == TitleType.Main && !string.IsNullOrEmpty(title.Value))?.Value ?? entity.PreferredTitle?.Value ?? string.Empty);

        // Resolves an episode's AniDB-only title so linked provider titles cannot mask mismatches in the AniDB column
        static string GetAniDbEpisodeTitle(IShokoEpisode episode) =>
            episode.Titles.FirstOrDefault(static title => title.Source == MetadataSource.AniDB && title.Language == TitleLanguage.Main && !string.IsNullOrEmpty(title.Value))?.Value
            ?? episode.Titles.FirstOrDefault(static title => title.Source == MetadataSource.AniDB && title.Type == TitleType.Main && !string.IsNullOrEmpty(title.Value))?.Value
            ?? episode
                .Titles.FirstOrDefault(static title => title.Source == MetadataSource.AniDB && title.LanguageCode.Equals("en", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(title.Value))
                ?.Value
            ?? episode.DefaultTitle?.Value
            ?? string.Empty;

        // Orders standard episodes first, followed by specials, other, and remaining extra types
        static int GetEpisodeTypeOrder(EpisodeType type) =>
            type switch
            {
                EpisodeType.Episode => 0,
                EpisodeType.Special => 1,
                EpisodeType.Other => 2,
                _ => 3,
            };

        // Appends distinct linked movies into entries using optional TMDB type prefixes
        static void AppendMovies(IEnumerable<IMovie>? movies, List<(string Id, string Title)> entries, HashSet<MetadataGuid> seenIds, bool prefixType)
        {
            foreach (var linkedMovie in movies ?? [])
                if (seenIds.Add(linkedMovie.ID))
                    entries.Add((prefixType ? $"movie/{linkedMovie.ID.ID}" : linkedMovie.ID.ID, GetDefaultTitle(linkedMovie)));
        }

        // Formats collected (Id, Title) entries into semicolon-separated ID and title strings
        static (string Ids, string Titles) FormatLinkEntries(List<(string Id, string Title)> entries) =>
            entries.Count == 0
                ? (string.Empty, string.Empty)
                : (string.Join("; ", entries.Select(static entry => entry.Id)), string.Join("; ", entries.Select(static entry => entry.Title).Where(static title => !string.IsNullOrWhiteSpace(title))));

        // Collects distinct linked IDs and native default titles for a metadata source across series and episode-level movie links
        static (string Ids, string Titles) ResolveSourceLinks(IShokoSeries series, MetadataSource source, bool prefixType)
        {
            var entries = new List<(string Id, string Title)>();
            var seenIds = new HashSet<MetadataGuid>();

            foreach (var linkedSeries in series.GetLinkedSeries(source) ?? [])
                if (seenIds.Add(linkedSeries.ID))
                    entries.Add((prefixType ? $"tv/{linkedSeries.ID.ID}" : linkedSeries.ID.ID, GetDefaultTitle(linkedSeries)));

            AppendMovies((series.GetLinkedMovies(source) ?? []).Concat(series.Episodes.SelectMany(episode => episode.GetLinkedMovies(source) ?? [])), entries, seenIds, prefixType);
            return FormatLinkEntries(entries);
        }

        // Collects distinct linked episode/movie coordinates and native default titles for a single Shoko episode
        static (string Ids, string Titles) ResolveEpisodeLinks(IShokoEpisode episode, MetadataSource source, bool isTmdb)
        {
            var entries = new List<(string Id, string Title)>();
            var seenIds = new HashSet<MetadataGuid>();

            foreach (var linkedEpisode in episode.GetLinkedEpisodes(source) ?? [])
                if (seenIds.Add(linkedEpisode.ID))
                {
                    string? parentId = linkedEpisode.Series?.ID.ID;
                    string formattedId = !string.IsNullOrEmpty(parentId)
                        ? (isTmdb ? $"tv/{parentId}/s{linkedEpisode.SeasonNumber ?? 0}e{linkedEpisode.EpisodeNumber}" : $"{parentId}/e{linkedEpisode.EpisodeNumber}")
                        : (isTmdb ? $"ep/{linkedEpisode.ID.ID}" : linkedEpisode.ID.ID);
                    entries.Add((formattedId, GetDefaultTitle(linkedEpisode)));
                }

            AppendMovies(episode.GetLinkedMovies(source), entries, seenIds, isTmdb);
            return FormatLinkEntries(entries);
        }

        foreach (var series in (metadataService.GetAllShokoSeries() ?? []).OrderBy(static series => series.LocalID))
        {
            string anidbTitle = (series.AnidbAnime as IWithTitles)?.DefaultTitle?.Value is { Length: > 0 } animeDefault
                ? animeDefault
                : (
                    series.Titles.FirstOrDefault(static title => title.Source == MetadataSource.AniDB && title.Language == TitleLanguage.Main && !string.IsNullOrEmpty(title.Value))?.Value
                    ?? series.Titles.FirstOrDefault(static title => title.Source == MetadataSource.AniDB && title.Type == TitleType.Main && !string.IsNullOrEmpty(title.Value))?.Value
                    ?? series.DefaultTitle?.Value
                    ?? string.Empty
                );

            var (tmdbIds, tmdbTitles) = ResolveSourceLinks(series, MetadataSource.TMDB, prefixType: true);
            var (anilistIds, anilistTitles) = hasAniListSource ? ResolveSourceLinks(series, anilistSource!, prefixType: false) : (string.Empty, string.Empty);

            bool hasTmdb = tmdbIds.Length > 0;
            bool hasAniList = anilistIds.Length > 0;
            bool hasAnySeriesLink = hasTmdb || hasAniList;

            string row = string.Join(
                ',',
                series.LocalID,
                series.AnidbAnimeID,
                EscapeCsvField(anidbTitle),
                EscapeCsvField(tmdbIds),
                EscapeCsvField(tmdbTitles),
                EscapeCsvField(anilistIds),
                EscapeCsvField(anilistTitles)
            );

            List<string> targetBucket;
            if (hasTmdb && hasAniList)
            {
                targetBucket = fullyLinked;
                fullyLinkedCount++;
            }
            else if (!hasTmdb && !hasAniList)
            {
                targetBucket = hasNoLinks;
                hasNoLinksCount++;
            }
            else if (!hasTmdb)
            {
                targetBucket = missingTmdb;
                missingTmdbCount++;
            }
            else
            {
                targetBucket = missingAniList;
                missingAniListCount++;
            }

            targetBucket.Add(row);

            if (!includeEpisodes)
                continue;

            foreach (var episode in series.Episodes.OrderBy(static episode => GetEpisodeTypeOrder(episode.Type)).ThenBy(static episode => episode.EpisodeNumber).ThenBy(static episode => episode.LocalID))
            {
                var (tmdbEpisodeIds, tmdbEpisodeTitles) = ResolveEpisodeLinks(episode, MetadataSource.TMDB, isTmdb: true);
                var (anilistEpisodeIds, anilistEpisodeTitles) = hasAniListSource ? ResolveEpisodeLinks(episode, anilistSource!, isTmdb: false) : (string.Empty, string.Empty);
                bool hasAnyEpisodeLink = tmdbEpisodeIds.Length > 0 || anilistEpisodeIds.Length > 0;

                if (!hasAnyEpisodeLink && (!hasAnySeriesLink || episode.Type is not (EpisodeType.Episode or EpisodeType.Special or EpisodeType.Other)))
                    continue;

                targetBucket.Add(
                    "  "
                        + string.Join(
                            ',',
                            episode.LocalID,
                            episode.AnidbEpisodeID,
                            episode.Type,
                            episode.EpisodeNumber,
                            EscapeCsvField(GetAniDbEpisodeTitle(episode)),
                            EscapeCsvField(tmdbEpisodeIds),
                            EscapeCsvField(tmdbEpisodeTitles),
                            EscapeCsvField(anilistEpisodeIds),
                            EscapeCsvField(anilistEpisodeTitles)
                        )
                );
            }
        }

        int total = fullyLinkedCount + missingTmdbCount + missingAniListCount + hasNoLinksCount;
        string modePrefix = includeEpisodes ? "Include Episodes = True | " : string.Empty;
        var stringBuilder = new StringBuilder();
        stringBuilder.AppendLine(
            $"## Series Links Report ({modePrefix}Total: {total} | Fully Linked: {fullyLinkedCount} | Missing TMDB: {missingTmdbCount} | Missing AniList: {missingAniListCount} | Has No Links: {hasNoLinksCount}) ##"
        );

        // Appends a titled CSV bucket section with column headers and rows
        void AppendSection(string sectionTitle, int seriesCount, List<string> rows)
        {
            stringBuilder.AppendLine();
            stringBuilder.AppendLine($"## {sectionTitle} ({seriesCount}) ##");
            stringBuilder.AppendLine("#shokoId,anidbId,anidbTitle,tmdbId,tmdbTitle,anilistId,anilistTitle");
            if (includeEpisodes)
                stringBuilder.AppendLine("#  epShokoId,anidbEpId,type,number,anidbEpTitle,tmdbEpId,tmdbEpTitle,anilistEpId,anilistEpTitle");
            foreach (var row in rows)
                stringBuilder.AppendLine(row);
        }

        AppendSection("Fully Linked", fullyLinkedCount, fullyLinked);
        AppendSection("Missing TMDB Link", missingTmdbCount, missingTmdb);
        AppendSection("Missing AniList Link", missingAniListCount, missingAniList);
        AppendSection("Has No Links", hasNoLinksCount, hasNoLinks);

        return stringBuilder.ToString();
    }

    #endregion
}
