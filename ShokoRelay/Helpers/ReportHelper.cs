using System.Text;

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
}
