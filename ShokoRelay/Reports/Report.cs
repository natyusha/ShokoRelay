using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.ScheduledActions.Services;
using Shoko.Abstractions.Video.Enums;
using Shoko.Abstractions.Video.Services;
using ShokoRelay.Actions;
using ShokoRelay.Services;

namespace ShokoRelay.Reports;

/// <summary>Utility methods for writing plugin-specific diagnostic reports and CSV summaries.</summary>
public static partial class Report
{
    #region Report Storage

    /// <summary>Regex matching top-level error/unreachable server counters in saved report files.</summary>
    [GeneratedRegex(@"^\s{2}(?:Errors|Unreachable Servers)\s*:\s*(\d+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ReportStatErrorRegex();

    /// <summary>Regex matching inline sub-task error counters inside <c>plex-automation-run.report</c>.</summary>
    [GeneratedRegex(@"\bErrors=(\d+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ReportInlineErrorRegex();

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
            logger?.LogWarning(exception, "Report: Failed to write {FileName}", fileName);
        }
    }

    /// <summary>Reads the last-modified UTC timestamp and reported error count from an existing <c>.report</c> file.</summary>
    /// <param name="filePath">Full path to the report file on disk.</param>
    /// <returns>The UTC modification timestamp and total extracted error count.</returns>
    public static (DateTime LastModifiedUtc, int ErrorCount) ReadReportSummary(string filePath)
    {
        DateTime lastModifiedUtc = File.GetLastWriteTimeUtc(filePath);
        int errorCount = 0;
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            for (int lineIndex = 0; lineIndex < 60 && reader.ReadLine() is { } line; lineIndex++)
                if (ReportStatErrorRegex().Match(line) is { Success: true } statMatch && int.TryParse(statMatch.Groups[1].Value, out int statErrors))
                    errorCount += statErrors;
                else if (
                    line.StartsWith("    Summary", StringComparison.Ordinal)
                    && ReportInlineErrorRegex().Match(line) is { Success: true } inlineMatch
                    && int.TryParse(inlineMatch.Groups[1].Value, out int inlineErrors)
                )
                    errorCount += inlineErrors;
        }
        catch { }

        return (lastModifiedUtc, errorCount);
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

    #region Shared Helpers

    /// <summary>Appends a formatted Per-Library Summary section when more than one target library is present.</summary>
    /// <typeparam name="TLibrary">The per-library summary record type.</typeparam>
    /// <param name="items">Target report lines list.</param>
    /// <param name="libraries">Per-library summary entries.</param>
    /// <param name="isMovie">Accessor returning whether the library is a movie library.</param>
    /// <param name="getServerName">Accessor returning the parent Plex server display name.</param>
    /// <param name="getTitle">Accessor returning the library title.</param>
    /// <param name="formatCounts">Callback formatting the library's counters.</param>
    private static void AppendPerLibrarySummary<TLibrary>(
        List<string> items,
        IReadOnlyList<TLibrary> libraries,
        Func<TLibrary, bool> isMovie,
        Func<TLibrary, string> getServerName,
        Func<TLibrary, string> getTitle,
        Func<TLibrary, string> formatCounts
    )
    {
        if (libraries.Count <= 1)
            return;

        bool multiServer = libraries.Select(getServerName).Where(static name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
        items.Add("Per-Library Summary:");
        foreach (var library in libraries.OrderBy(isMovie).ThenBy(getServerName, StringComparer.OrdinalIgnoreCase).ThenBy(getTitle, StringComparer.OrdinalIgnoreCase))
        {
            string serverName = getServerName(library);
            string title = getTitle(library);
            string label = multiServer && !string.IsNullOrWhiteSpace(serverName) ? $"[{serverName}] {title}" : title;
            string typeTag = isMovie(library) ? "Movie" : "TV";
            items.Add($"  {label} ({typeTag}): {formatCounts(library)}");
        }
        items.Add("");
    }

    /// <summary>Appends a titled section with indented items and a trailing spacer line when non-empty.</summary>
    /// <param name="items">Target report lines list.</param>
    /// <param name="header">Section header line.</param>
    /// <param name="lines">Section body lines.</param>
    private static void AddListSection(List<string> items, string header, IEnumerable<string> lines)
    {
        var lineList = lines as IReadOnlyCollection<string> ?? [.. lines];
        if (lineList.Count == 0)
            return;

        items.Add(header);
        items.AddRange(lineList);
        items.Add("");
    }

    /// <summary>Removes a trailing blank spacer line from <paramref name="items"/> if present.</summary>
    /// <param name="items">Target report lines list.</param>
    private static void TrimTrailingBlankLine(List<string> items)
    {
        if (items.Count > 0 && string.IsNullOrEmpty(items[^1]))
            items.RemoveAt(items.Count - 1);
    }

    #endregion

    #region Diagnostics

    /// <summary>Generates a secret-free diagnostic summary report for troubleshooting and support.</summary>
    /// <param name="settings">Active relay configuration.</param>
    /// <param name="configProvider">Configuration provider.</param>
    /// <param name="videoService">Shoko video service.</param>
    /// <param name="fileSystem">Shoko file system service.</param>
    /// <param name="ffmpegStatus">Current FFmpeg availability status.</param>
    /// <param name="plexClient">Plex client.</param>
    /// <param name="scheduledActionService">Shoko scheduled action service.</param>
    /// <param name="pluginManager">Shoko plugin manager.</param>
    /// <param name="systemService">Shoko system lifecycle service.</param>
    /// <returns>Plain-text diagnostic summary.</returns>
    public static string BuildDiagnosticsReport(
        RelayConfig settings,
        ConfigProvider configProvider,
        IVideoService videoService,
        IFileSystem fileSystem,
        FfmpegStatus ffmpegStatus,
        PlexClient plexClient,
        IScheduledActionService scheduledActionService,
        IPluginManager pluginManager,
        ISystemService systemService
    )
    {
        var builder = new StringBuilder();
        AppendHeader(builder, "Diagnostic Summary");

        string linkModeDisplay =
            settings.Advanced.VfsGenerationMode == VfsGenerationMode.Automatic
                ? $"Automatic ({(VfsShared.ShouldUseHardLinks(settings) ? "Hard Links" : "Symbolic Links")})"
                : settings.Advanced.VfsGenerationMode.ToString();
        if (settings.Advanced.DisableVfsGeneration)
            linkModeDisplay += " [Disabled]";

        var accounts = configProvider.GetAllPlexAccounts();
        var targets = plexClient.GetConfiguredTargets();
        var agentOverrides = configProvider.GetAgentOverrides();
        var blueprintExists = File.Exists(VfsShared.BlueprintFilePath);
        int blueprintSeriesCount = 0;
        if (blueprintExists)
            blueprintSeriesCount = VfsShared.LoadBlueprint().Values.SelectMany(static dict => dict.Keys).Distinct().Count();

        var managedFolders = videoService.GetAllManagedFolders() ?? [];
        var activeVfsRoots = VfsShared.GetVfsBasePaths(videoService, onlyVfsEnabled: true, settings: settings).Select(basePath => Path.Combine(basePath, VfsShared.ResolveRootFolderName(settings))).ToList();

        var stats = new Dictionary<string, object>
        {
            ["Plugin"] = $"{ShokoRelayConstants.Name} v{ShokoRelayConstants.Version}",
            ["Runtime / ABI"] = $"{pluginManager.RuntimeIdentifier} / Abstractions {pluginManager.AbstractionVersion}",
            ["Operating System"] = $"{RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})",
            ["Server Uptime"] = $"{systemService.Uptime:d\\.hh\\:mm\\:ss}",
            ["Server Base URL"] = configProvider.ServerBaseUrl,
            ["Require Auth"] = settings.Advanced.RequireAuth,
            ["VFS Link Mode"] = linkModeDisplay,
            ["Movie Generation Mode"] = settings.Advanced.MovieGenerationMode,
            ["TMDB Ep Numbering"] = $"{settings.Advanced.TmdbEpNumbering} (Merge: {settings.Advanced.MergeTmdbSeries})",
            ["Sidecar Watch Mode"] = settings.Advanced.SidecarWatchMode,
            ["Defer VFS Creation"] = settings.Advanced.DeferVfsCreationUntilFixup,
            ["FFmpeg / FFprobe"] = ffmpegStatus.Available ? $"Available ({ffmpegStatus.Directory ?? "PATH"})" : "Not Detected",
            ["MediaInfo / RHash"] = $"{systemService.MediaInfoVersion ?? "n/a"} / {systemService.RHashVersion ?? "n/a"}",
            ["VFS Blueprint"] = blueprintExists ? $"Present ({blueprintSeriesCount} series, {File.GetLastWriteTimeUtc(VfsShared.BlueprintFilePath):yyyy-MM-dd HH:mm:ss} UTC)" : "Missing",
            ["Plex Integration"] = plexClient.IsEnabled ? $"Enabled ({accounts.Count} account(s), {targets.Count} library target(s))" : $"Disabled ({accounts.Count} account(s))",
            ["Automation"] =
                $"ScanOnVfs={settings.Automation.ScanOnVfsRefresh}, AutoScrobble={settings.Automation.AutoScrobble}, "
                + $"SyncUsers={settings.Automation.ShokoSyncWatchedUserType}, Mappings={configProvider.GetUserMappingEntries().Count}",
            ["Intervals (hrs)"] =
                $"Plex={settings.Automation.PlexAutomationFrequencyHours}, Sync={settings.Automation.ShokoSyncWatchedFrequencyHours}, Import={settings.Automation.ShokoImportFrequencyHours}, UtcOffset={settings.Automation.UtcOffsetHours}",
            ["Plex Metadata Path"] = string.IsNullOrWhiteSpace(settings.Advanced.PlexMetadataPath)
                ? "Not Configured"
                : $"{settings.Advanced.PlexMetadataPath} (Exists: {fileSystem.DirectoryExists(settings.Advanced.PlexMetadataPath)})",
            ["Empty Trash Threshold"] = settings.Advanced.EmptyPlexTrashThreshold > 0 ? $"{settings.Advanced.EmptyPlexTrashThreshold}%" : "Disabled",
        };

        foreach (var stat in stats)
            builder.AppendLine($"  {stat.Key.PadRight(25)}: {stat.Value}");

        var items = new List<string>();
        AddListSection(
            items,
            "Managed Folders:",
            managedFolders.Select(folder =>
            {
                bool vfsEnabled = VfsShared.IsVfsEnabledFolder(folder, settings);
                string status =
                    vfsEnabled ? "VFS Enabled"
                    : folder.DropFolderType.HasFlag(DropFolderType.Source) && !folder.DropFolderType.HasFlag(DropFolderType.Destination) ? "Skipped (Source-Only)"
                    : "Skipped (Excluded)";
                string vfsBase = VfsShared.ResolveVfsBasePath(folder, settings: settings) ?? "n/a";
                return $"  [{folder.ID}] {folder.Name} | Type={folder.DropFolderType} | Watch={folder.WatchForNewFiles} | {status} | Path={folder.Path} | VfsBase={vfsBase}";
            })
        );

        AddListSection(items, "VFS Root Folders:", activeVfsRoots.Select(root => $"  {root} (Exists: {fileSystem.DirectoryExists(root)})"));

        if (targets.Count > 0)
            AddListSection(
                items,
                "Discovered Plex Libraries:",
                targets.Select(target =>
                {
                    bool hasOptions = agentOverrides.ContainsKey(target.Agent);
                    string pathsText = target.Locations.Count > 0 ? string.Join(", ", target.Locations) : "None";
                    return $"  [{target.ServerName}] {target.Title} ({target.LibraryType}) | Agent={target.Agent} | OptionsCached={hasOptions} | URL={target.ServerUrl} | Paths={pathsText}";
                })
            );

        if (settings.Advanced.PathMappings.Count > 0)
            AddListSection(items, "Path Mappings:", settings.Advanced.PathMappings.Select(pair => $"  {pair.Value} <-> {pair.Key}"));

        var scheduleStatus = ActionScheduleHelper.GetScheduleStatus(settings, scheduledActionService);
        AddListSection(items, "Schedule Status:", ActionScheduleHelper.GetScheduleDiagnosticLines(settings, scheduledActionService));

        if (Directory.Exists(configProvider.ReportsDirectory))
            AddListSection(
                items,
                "Generated Reports:",
                Directory
                    .EnumerateFiles(configProvider.ReportsDirectory, "*.report")
                    .OrderBy(Path.GetFileName)
                    .Select(filePath =>
                    {
                        var (lastModifiedUtc, errorCount) = ReadReportSummary(filePath);
                        return $"  {Path.GetFileName(filePath), -32} | {lastModifiedUtc:yyyy-MM-dd HH:mm:ss} UTC | Errors={errorCount}";
                    })
            );

        TrimTrailingBlankLine(items);
        if (items.Count > 0)
        {
            builder.AppendLine();
            foreach (var item in items)
                builder.AppendLine(item);
        }

        return builder.ToString();
    }

    #endregion
}
