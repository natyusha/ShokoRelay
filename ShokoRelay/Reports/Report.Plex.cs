using System.Text;
using ShokoRelay.Controllers;

namespace ShokoRelay.Reports;

public static partial class Report
{
    #region Plex Reports

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskPlexAuthRefresh"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Plex discovery result data.</param>
    public static void BuildDiscoveryReport(StringBuilder builder, PlexDiscoveryResult result)
    {
        var libraries = result.Libraries;
        string? customUrl = !string.IsNullOrWhiteSpace(result.CustomUrl) ? result.CustomUrl.Trim().TrimEnd('/') : null;
        int unreachableCount = result.UnreachableServers?.Count ?? 0;

        AppendHeader(builder, "Plex Discovery Report");
        if (result.Servers != null)
            builder.AppendLine($"  Servers Found            : {result.Servers.Count}");
        if (unreachableCount > 0)
            builder.AppendLine($"  Unreachable Servers      : {unreachableCount}");
        builder.AppendLine($"  Libraries Found          : {libraries.Count}");

        if (customUrl != null)
            builder.AppendLine($"  Configured Override URL  : {customUrl}");

        if (result.AccountServers is { Count: > 0 })
        {
            builder.AppendLine().AppendLine("Discovered Servers:");
            foreach (var server in result.AccountServers)
            {
                int libraryCount = libraries.Count(library => string.Equals(library.ServerId, server.ServerId, StringComparison.OrdinalIgnoreCase));
                string roleLabel = server.IsPrimary ? "Primary" : "Secondary";
                builder.AppendLine($"  - {server.ServerName} (ID: {server.ServerId}) [Account: {server.AccountName} ({roleLabel})]");
                builder.AppendLine($"    URL       : {(string.IsNullOrWhiteSpace(server.PreferredUri) ? "Unreachable / None" : server.PreferredUri)}");
                builder.AppendLine($"    Libraries : {libraryCount}");
            }
        }
        else if (result.Servers is { Count: > 0 })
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

        if (unreachableCount > 0)
        {
            builder.AppendLine().AppendLine("Failed / Offline Servers:");
            foreach (var server in result.UnreachableServers!)
            {
                string roleLabel = server.IsPrimary ? "Primary" : "Secondary";
                builder.AppendLine($"  - {server.ServerName} (ID: {server.ServerId}) [Account: {server.AccountName} ({roleLabel})]");
                builder.AppendLine($"    Last URI  : {(string.IsNullOrWhiteSpace(server.PreferredUri) ? "None" : server.PreferredUri)}");
            }
        }

        var tvLibraries = libraries.Where(library => !string.Equals(library.Type, "movie", StringComparison.OrdinalIgnoreCase)).ToList();
        var movieLibraries = libraries.Where(library => string.Equals(library.Type, "movie", StringComparison.OrdinalIgnoreCase)).ToList();

        // Formats a discovered library block including URL override state, agent options, and configured paths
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
            string accountSuffix = !string.IsNullOrWhiteSpace(library.AccountName) ? $" [Account: {library.AccountName}]" : "";

            builder.AppendLine($"  - [{library.ServerName}] {library.Title}{accountSuffix}");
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
        static string FormatArtworkBreakdown(Dictionary<string, int> counts) =>
            string.Join(", ", PlexConstants.CollectionImageConfigs.Select(config => $"{config.Label}={counts.GetValueOrDefault(config.Label, 0)}"));

        int existingCollections = Math.Max(0, result.TotalCollections - result.CollectionsCreated);
        var stats = new Dictionary<string, object>
        {
            ["Mode"] = result.DryRun ? "Dry Run" : "Live",
            ["Elapsed Time"] = $"{result.TotalElapsed.TotalSeconds:F2}s",
            ["Series Processed"] = result.Processed,
            ["Total Collections"] = $"{result.TotalCollections} (Created: {result.CollectionsCreated}, Existing: {existingCollections})",
            ["Collections Assigned"] = result.Created,
            ["Metadata Updated"] = result.MetadataUpdated,
            ["Locked Fields Skipped"] = result.LockedFieldsSkipped > 0 ? $"{result.LockedFieldsSkipped} ({result.CollectionsWithLockedFields} collections)" : 0,
            ["Images Uploaded"] = result.Uploaded > 0 ? $"{result.Uploaded} ({FormatArtworkBreakdown(result.UploadedByType)})" : 0,
            ["Images Already Uploaded"] = result.AlreadyUploaded > 0 ? $"{result.AlreadyUploaded} ({FormatArtworkBreakdown(result.AlreadyUploadedByType)})" : 0,
        };
        if (Settings.CollectionThemes || result.ThemesUploaded > 0 || result.ThemesAlreadyUploaded > 0)
        {
            stats["Themes Uploaded"] = result.ThemesUploaded;
            stats["Themes Already Uploaded"] = result.ThemesAlreadyUploaded;
        }
        if ((Settings.CollectionThemes && Settings.PlexThemeMusic) || result.ThemeUrlsAttempted > 0 || result.ThemeUrlsAlreadyApplied > 0)
        {
            stats["Plex Theme URLs Attempted"] = result.ThemeUrlsAttempted;
            stats["Plex Theme URLs Cached"] = result.ThemeUrlsAlreadyApplied;
        }
        stats["Empty Collections Deleted"] = result.DeletedEmptyCollections;
        stats["Errors"] = result.Errors;

        var items = new List<string>();
        if (!result.DryRun && result.TotalCollections > 0 && result.CollectionsWithLockedFields > 0)
        {
            double lockedPercent = (double)result.CollectionsWithLockedFields / result.TotalCollections * 100.0;
            if (lockedPercent >= 25.0)
                AddListSection(
                    items,
                    "Warnings:",
                    [
                        $"  {result.CollectionsWithLockedFields}/{result.TotalCollections} ({lockedPercent:F1}%) collections have locked metadata fields in Plex that were skipped.",
                        "  If these were locked by an earlier version of Shoko Relay, unlock them via Swagger (Shoko Relay V1 -> Plex -> POST /api/plugin/ShokoRelay/plex/collections/locks).",
                    ]
                );
        }

        AppendPerLibrarySummary(
            items,
            result.PerLibrary,
            static library => library.IsMovie,
            static library => library.ServerName,
            static library => library.TargetTitle,
            static library =>
                $"Series={library.Processed}, Collections={library.TotalCollections}, Assigned={library.Created}, "
                + $"Uploaded={library.Uploaded}, AlreadyUploaded={library.AlreadyUploaded}"
                + (library.ThemesUploaded > 0 || library.ThemesAlreadyUploaded > 0 ? $", Themes={library.ThemesUploaded}/{library.ThemesUploaded + library.ThemesAlreadyUploaded}" : "")
                + (library.ThemeUrlsAttempted > 0 || library.ThemeUrlsAlreadyApplied > 0 ? $", ThemeURLs={library.ThemeUrlsAttempted}/{library.ThemeUrlsAttempted + library.ThemeUrlsAlreadyApplied}" : "")
                + $", Deleted={library.DeletedEmptyCollections}"
                + (library.Errors > 0 ? $", Errors={library.Errors}" : "")
        );

        // Appends grouped assignment, upload/theme-URL, and removal lines for either TV or Movie libraries
        void AddItems(string header, bool isMovie)
        {
            var sectionLines = new List<string>();
            sectionLines.AddRange(
                result
                    .CreatedCollections.Where(assignment => assignment.IsMovie == isMovie)
                    .OrderBy(assignment => assignment.TargetTitle)
                    .ThenBy(assignment => assignment.CollectionName)
                    .Select(assignment => $"  ASSIGNED: [{assignment.TargetTitle}] {assignment.CollectionName} (Series: {assignment.SeriesId})")
            );
            sectionLines.AddRange(
                result
                    .UploadedDetails.Where(upload => upload.IsMovie == isMovie)
                    .OrderBy(upload => upload.TargetTitle)
                    .ThenBy(upload => upload.CollectionName)
                    .Select(upload =>
                        upload.IsThemeUrl
                            ? $"  ATTEMPTED: [{upload.TargetTitle}] Attempted theme from tvthemes.plexapp.com for collection -> {upload.CollectionName} (RatingKey: {upload.RatingKey})"
                            : $"  UPLOADED: [{upload.TargetTitle}] Applied {upload.Label} for collection -> {upload.CollectionName} (RatingKey: {upload.RatingKey})"
                    )
            );
            sectionLines.AddRange(
                result
                    .DeletedCollections.Where(deletion => deletion.IsMovie == isMovie)
                    .OrderBy(deletion => deletion.TargetTitle)
                    .ThenBy(deletion => deletion.CollectionName)
                    .Select(deletion => $"  REMOVED:  [{deletion.TargetTitle}] {deletion.CollectionName} (RatingKey: {deletion.RatingKey})")
            );
            AddListSection(items, header, sectionLines);
        }

        AddItems("TV Shows Libraries:", false);
        AddItems("Movie Libraries:", true);

        if (result.ErrorsList.Count > 0)
            AddListSection(items, "Errors:", result.ErrorsList.Select(error => $"  ERROR: {error}"));
        TrimTrailingBlankLine(items);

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
            ["Movies Processed"] = result.ProcessedMovies,
            ["Movies Updated"] = result.UpdatedMovies,
            ["Skipped (Unchanged)"] = result.SkippedUnchanged,
            ["Skipped (No Source)"] = result.SkippedNoSourceRating,
            ["Errors"] = result.Errors,
        };

        var items = new List<string>();
        AppendPerLibrarySummary(
            items,
            result.PerLibrary,
            static library => library.IsMovie,
            static library => library.ServerName,
            static library => library.TargetTitle,
            static library =>
                (
                    library.IsMovie
                        ? $"Movies={library.ProcessedMovies} (Updated={library.UpdatedMovies})"
                        : $"Shows={library.ProcessedShows} (Updated={library.UpdatedShows}), Episodes={library.ProcessedEpisodes} (Updated={library.UpdatedEpisodes})"
                )
                + $", Skipped={library.SkippedUnchanged + library.SkippedNoSourceRating}"
                + (library.Errors > 0 ? $", Errors={library.Errors}" : "")
        );

        // Appends formatted old-to-new rating update lines for a single media type (Series, Episode, or Movie)
        void AddChanges(string header, string type) =>
            AddListSection(
                items,
                header,
                result
                    .AppliedChanges.Where(change => change.Type == type)
                    .OrderBy(change => change.Title)
                    .Select(change => $"  {change.Title} ({change.RatingKey}): {change.OldRating?.ToString("F2") ?? "0.00"} -> {change.NewRating?.ToString("F2") ?? "0.00"}")
            );

        AddChanges("Series Updates:", "Series");
        AddChanges("Episode Updates:", "Episode");
        AddChanges("Movie Updates:", "Movie");

        if (result.ErrorsList.Count > 0)
            AddListSection(items, "Errors:", result.ErrorsList.Select(error => $"  ERROR: {error}"));
        TrimTrailingBlankLine(items);

        BuildReport(builder, "Audience Rating Report", stats, "Details:", items);
    }

    /// <summary>Build the report content for <see cref="ShokoRelayConstants.TaskPlexImagesSync"/>.</summary>
    /// <param name="builder"><inheritdoc cref="BuildReport" path="/param[@name='builder']" /></param>
    /// <param name="result">Image sync result data.</param>
    public static void BuildImageSyncReport(StringBuilder builder, ImageSyncResult result)
    {
        string[] uploadBreakdown =
        [
            $"Collection={result.CollectionPostersUploaded}",
            $"Series={result.SeriesArtUploaded}",
            $"Season={result.SeasonPostersUploaded}",
            $"LocalThumb={result.LocalThumbsUploaded}",
            $"PlexThumb={result.PlexThumbsUploaded}",
        ];
        var stats = new Dictionary<string, object>
        {
            ["Elapsed Time"] = $"{result.TotalElapsed.TotalSeconds:F2}s",
            ["Images Processed"] = result.Processed,
            ["Images Uploaded"] = result.Uploaded > 0 ? $"{result.Uploaded} ({string.Join(", ", uploadBreakdown)})" : 0,
            ["Images Already Uploaded"] = result.Skipped,
            ["Stale Images Purged"] = result.Purged,
            ["Errors"] = result.Errors,
        };
        var items = result.UploadedDetails.OrderBy(static detail => detail).Select(static detail => $"UPLOADED: {detail}").ToList();
        items.AddRange(result.ErrorsList.OrderBy(static error => error).Select(static error => $"ERROR: {error}"));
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
        builder.AppendLine(
            $"    Summary                  : Series={result.CollectionsResult.Processed}, Collections={result.CollectionsResult.TotalCollections}, "
                + $"Assigned={result.CollectionsResult.Created}, Uploaded={result.CollectionsResult.Uploaded}, Deleted={result.CollectionsResult.DeletedEmptyCollections}, Errors={result.CollectionsResult.Errors}"
        );
        builder.AppendLine($"    Report File URL          : {apiBase}/reports/{ShokoRelayConstants.TaskPlexCollectionsBuild}.report");
        builder.AppendLine($"  - Critic Rating Application: {result.RatingsElapsed.TotalSeconds:F2}s");
        builder.AppendLine(
            $"    Summary                  : Series={result.RatingsResult.UpdatedShows}/{result.RatingsResult.ProcessedShows}, "
                + $"Episodes={result.RatingsResult.UpdatedEpisodes}/{result.RatingsResult.ProcessedEpisodes}, "
                + $"Movies={result.RatingsResult.UpdatedMovies}/{result.RatingsResult.ProcessedMovies}, Errors={result.RatingsResult.Errors}"
        );
        builder.AppendLine($"    Report File URL          : {apiBase}/reports/{ShokoRelayConstants.TaskPlexRatingsApply}.report");

        if (result.ImageSyncElapsed.HasValue && result.ImageSyncResult is { } imageSync)
        {
            builder.AppendLine($"  - Plex Image Sync          : {result.ImageSyncElapsed.Value.TotalSeconds:F2}s");
            builder.AppendLine(
                $"    Summary                  : Processed={imageSync.Processed}, Uploaded={imageSync.Uploaded}, AlreadyUploaded={imageSync.Skipped}, Purged={imageSync.Purged}, Errors={imageSync.Errors}"
            );
            builder.AppendLine($"    Report File URL          : {apiBase}/reports/{ShokoRelayConstants.TaskPlexImagesSync}.report");
        }

        if (result.TrashElapsed.HasValue)
        {
            builder.AppendLine($"  - Empty Plex Trash         : {result.TrashElapsed.Value.TotalSeconds:F2}s");
            foreach (var message in result.TrashMessages ?? [])
                builder.AppendLine($"    -> {message}");
        }
    }

    #endregion
}
