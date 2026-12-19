using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;

namespace ShokoRelay.AnimeThemes;

#region Data Models

/// <summary>Represents a single theme mapping between a local file and AnimeThemes identifiers.</summary>
/// <param name="FilePath">Relative path to the theme file.</param>
/// <param name="VideoId">AnimeThemes video identifier.</param>
/// <param name="AniDbId">AniDB anime identifier.</param>
/// <param name="Nc">No Credits flag.</param>
/// <param name="Slug">Theme type slug (e.g., OP1, ED2).</param>
/// <param name="Version">Version number of the theme entry.</param>
/// <param name="ArtistName">Name of the performing artist.</param>
/// <param name="SongTitle">Title of the song.</param>
/// <param name="Lyrics">Presence of timed lyrics.</param>
/// <param name="Subbed">Presence of subtitles.</param>
/// <param name="Uncen">Uncensored status.</param>
/// <param name="NSFW">Not Safe For Work status.</param>
/// <param name="Spoiler">Spoiler status.</param>
/// <param name="Source">Media source type.</param>
/// <param name="Resolution">Vertical video resolution.</param>
/// <param name="Episodes">Episode range string.</param>
/// <param name="Overlap">Theme overlap status.</param>
public sealed record AnimeThemesMappingEntry(
    string FilePath,
    int VideoId,
    int AniDbId,
    bool Nc,
    string Slug,
    int Version,
    string ArtistName,
    string SongTitle,
    bool Lyrics,
    bool Subbed,
    bool Uncen,
    bool NSFW,
    bool Spoiler,
    string Source,
    int Resolution,
    string Episodes,
    string Overlap
)
{
    /// <summary>Constructs a mapping entry from a relative filepath and resolved video metadata.</summary>
    /// <param name="filePath">Relative path to the theme file.</param>
    /// <param name="lookup">Resolved video metadata lookup entry.</param>
    internal AnimeThemesMappingEntry(string filePath, AnimeThemesVideoLookup lookup)
        : this(
            filePath,
            lookup.VideoId,
            lookup.AniDbId,
            lookup.Nc,
            lookup.Slug,
            lookup.Version,
            lookup.ArtistName,
            lookup.SongTitle,
            lookup.Lyrics,
            lookup.Subbed,
            lookup.Uncen,
            lookup.NSFW,
            lookup.Spoiler,
            lookup.Source,
            lookup.Resolution,
            lookup.Episodes,
            lookup.Overlap
        ) { }
}

/// <summary>Result returned by a mapping file build operation.</summary>
/// <param name="MapPath">Absolute path to the generated mapping CSV.</param>
/// <param name="EntriesWritten">Count of entries written to the file.</param>
/// <param name="Reused">Count of entries reused from an existing mapping.</param>
/// <param name="Errors">Count of encountered errors.</param>
/// <param name="Messages">Detailed diagnostic messages.</param>
/// <param name="ReusedByPath">Count of reused entries matched by relative path.</param>
/// <param name="ReusedByFilename">Count of reused entries matched by filename fallback.</param>
/// <param name="NewlyMapped">Count of entries newly resolved with an AniDB ID.</param>
/// <param name="MissingAnidbId">Count of newly resolved entries still missing an AniDB ID.</param>
public sealed record AnimeThemesMappingBuildResult(
    string MapPath,
    int EntriesWritten,
    int Reused,
    int Errors,
    IReadOnlyList<string> Messages,
    int ReusedByPath = 0,
    int ReusedByFilename = 0,
    int NewlyMapped = 0,
    int MissingAnidbId = 0
);

/// <summary>Outcome of applying a mapping file to create VFS links.</summary>
/// <param name="LinksCreated">Count of successful symlinks.</param>
/// <param name="Skipped">Count of themes skipped due to missing files.</param>
/// <param name="SeriesMatched">Count of Shoko series that found theme matches.</param>
/// <param name="Hardlinked">Count of cross-root theme files hardlinked.</param>
/// <param name="Copied">Count of cross-root theme files copied.</param>
/// <param name="Moved">Count of cross-root theme files moved.</param>
/// <param name="Errors">List of error messages.</param>
/// <param name="CacheEntries">Data generated for the standalone video player cache.</param>
/// <param name="TransferDetails">Details of cross-root theme file transfers.</param>
/// <param name="Elapsed">Total time taken for the operation.</param>
/// <param name="TvLinks">Count of theme links created inside TV VFS folders.</param>
/// <param name="MovieLinks">Count of theme links created inside Movie VFS folders.</param>
/// <param name="FilteredByOverlap">Count of theme entries excluded by the configured overlap level.</param>
/// <param name="FilteredByPreferNc">Count of duplicate credited theme entries discarded in favour of NC versions.</param>
public sealed record AnimeThemesMappingApplyResult(
    int LinksCreated,
    int Skipped,
    int SeriesMatched,
    int Hardlinked,
    int Copied,
    int Moved,
    IReadOnlyList<string> Errors,
    IReadOnlyList<WebmCacheEntry> CacheEntries,
    IReadOnlyList<string> TransferDetails,
    TimeSpan Elapsed,
    int TvLinks = 0,
    int MovieLinks = 0,
    int FilteredByOverlap = 0,
    int FilteredByPreferNc = 0
);

/// <summary>Represents an entry for the WebM VFS cache used by the video player.</summary>
/// <param name="VfsPath">Relative path within the VFS.</param>
/// <param name="VideoId">AnimeThemes video identifier.</param>
/// <param name="Bitmask">Attribute flags bitmask.</param>
public sealed record WebmCacheEntry(string VfsPath, int VideoId, int Bitmask);

/// <summary>Thread-safe counters recording theme entries filtered during VFS resolution.</summary>
internal sealed class ThemeResolutionCounters
{
    /// <summary>Count of entries excluded by <see cref="AdvancedConfig.AnimeThemesOverlapLevel"/>.</summary>
    public int FilteredByOverlap;

    /// <summary>Count of credited entries excluded in favour of NC versions by <see cref="AdvancedConfig.AnimeThemesPreferNc"/>.</summary>
    public int FilteredByPreferNc;
}

/// <summary>Internal helper record used when looking up theme metadata by video identifier.</summary>
/// <inheritdoc cref="AnimeThemesMappingEntry" />
internal sealed record AnimeThemesVideoLookup(
    int VideoId,
    int AniDbId,
    bool Nc,
    string Slug,
    int Version,
    string ArtistName,
    string SongTitle,
    bool Lyrics,
    bool Subbed,
    bool Uncen,
    bool NSFW,
    bool Spoiler,
    string Source,
    int Resolution,
    string Episodes,
    string Overlap
)
{
    /// <summary>Constructs a lookup entry from an existing mapping entry.</summary>
    /// <param name="entry">The existing mapping entry.</param>
    internal AnimeThemesVideoLookup(AnimeThemesMappingEntry entry)
        : this(
            entry.VideoId,
            entry.AniDbId,
            entry.Nc,
            entry.Slug,
            entry.Version,
            entry.ArtistName,
            entry.SongTitle,
            entry.Lyrics,
            entry.Subbed,
            entry.Uncen,
            entry.NSFW,
            entry.Spoiler,
            entry.Source,
            entry.Resolution,
            entry.Episodes,
            entry.Overlap
        ) { }
}

/// <summary>Represents a resolved, deduplicated theme entry ready for VFS linking or blueprint registration.</summary>
/// <param name="Entry">The underlying mapping entry.</param>
/// <param name="FinalName">The resolved VFS filename inside the Shorts folder.</param>
/// <param name="RelativePath">The relative path inside the AnimeThemes root without leading slashes.</param>
/// <param name="SourcePath">The resolved physical source file path.</param>
/// <param name="TargetManagedRoot">The physical managed folder root holding (or receiving) the source file.</param>
/// <param name="OriginalSeriesId">The Shoko series ID that contributed this theme.</param>
/// <param name="ExistsLocally">Whether the source file already exists in the target root.</param>
internal sealed record ResolvedThemeCandidate(AnimeThemesMappingEntry Entry, string FinalName, string RelativePath, string SourcePath, string TargetManagedRoot, int OriginalSeriesId, bool ExistsLocally);

#endregion

/// <summary>Shared constants and helper utilities used throughout the AnimeThemes subcomponent.</summary>
internal static partial class AnimeThemesHelper
{
    #region Constants & Fields

    /// <summary>Regex for Plex Extra Credits which always start with a <c>C# ❯</c> prefix.</summary>
    [GeneratedRegex(@"^C\d+\s❯")]
    internal static partial Regex CreditsFileRegex();

    /// <summary>Regex for themes from secondary series in an override group which start with a <c>P# ❯</c> prefix.</summary>
    [GeneratedRegex(@"^P\d+\s❯")]
    internal static partial Regex OverrideThemeFileRegex();

    /// <summary>Regex for matching known AnimeThemes slug formats.</summary>
    [GeneratedRegex("^(?:op|ed)(?!0)[0-9]{0,2}(?:-(?:bd|web|tv|original))?$", RegexOptions.IgnoreCase)]
    internal static partial Regex SlugRegex();

    /// <summary>Regex for identifying Opening themes.</summary>
    [GeneratedRegex(@"^(?:OP|Opening)(?![a-z])", RegexOptions.IgnoreCase)]
    internal static partial Regex OpRegex();

    /// <summary>Regex for identifying default Opening 1 themes (including their alternate names and suffixes).</summary>
    [GeneratedRegex(@"^(?:OP|Opening)\s*(?:1\b|-|\(|$)", RegexOptions.IgnoreCase)]
    internal static partial Regex Op1Regex();

    /// <summary>Regex for identifying Ending themes.</summary>
    [GeneratedRegex(@"^(?:ED|Ending)(?![a-z])", RegexOptions.IgnoreCase)]
    internal static partial Regex EdRegex();

    /// <summary>Regex for identifying default Ending 1 themes (including their alternate names and suffixes).</summary>
    [GeneratedRegex(@"^(?:ED|Ending)\s*(?:1\b|-|\(|$)", RegexOptions.IgnoreCase)]
    internal static partial Regex Ed1Regex();

    /// <summary>Regex for inserting spaces into PascalCase strings accounting for numbers.</summary>
    [GeneratedRegex(@"(?<=[a-z])(?=[A-Z])|(?<=[a-z])(?=\d)|(?<=\d)(?=[A-Za-z])")]
    internal static partial Regex PascalCaseRegex();

    /// <summary>Regex for extracting digits from a theme slug.</summary>
    [GeneratedRegex(@"\d+")]
    internal static partial Regex NumberRegex();

    /// <summary>Regex for standardizing Opening and Ending slugs.</summary>
    [GeneratedRegex(@"^(Opening|Ending|OP|ED)\s*(\d*)", RegexOptions.IgnoreCase)]
    internal static partial Regex SlugStandardizeRegex();

    /// <summary>Dictionary mapping slug suffixes to their formatted display strings.</summary>
    private static readonly FrozenDictionary<string, string> s_slugFormatting = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        { "Animax", "Animax" },
        { "ATX", "AT-X" },
        { "BD", "Blu-ray" },
        { "BestSelection", "Best Selection" },
        { "EN", "English" },
        { "HD", "High Definition" },
        { "KO", "Korean" },
        { "NoitaminA", "noitaminA" },
        { "ORIGINAL", "Original" },
        { "Oversea", "Overseas" },
        { "Plus", "Plus" },
        { "RepeatShow", "Repeat Show" },
        { "ShounenHen", "Shounen-hen" },
        { "Sound", "Sound" },
        { "Theatrical2", "Theatrical 2" },
        { "Theatrical3", "Theatrical 3" },
        { "Theatrical4", "Theatrical 4" },
        { "Theatrical5", "Theatrical 5" },
        { "Theatrical6", "Theatrical 6" },
        { "Theatrical7", "Theatrical 7" },
        { "Theatrical8", "Theatrical 8" },
        { "TV", "Broadcast" },
        { "WEB", "Web" },
        { "YorinukiGintamaSan", "Yorinuki Gintama-san" },
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    #endregion

    #region Audio Tagging

    /// <summary>Reads ID3v2 text frames from an MP3 file header and maps common fields to friendly tag keys.</summary>
    /// <param name="filePath">The absolute path to the MP3 file.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe file access.</param>
    /// <returns>A dictionary of extracted tag keys and values.</returns>
    internal static Dictionary<string, string> ReadId3v2Tags(string filePath, IFileSystem? fileSystem = null)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using Stream fileStream =
            fileSystem != null
                ? fileSystem.OpenFile(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
                : new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> header = stackalloc byte[10];
        if (fileStream.Read(header) < 10 || header[0] != 'I' || header[1] != 'D' || header[2] != '3')
            return tags;

        int tagSize = (header[6] << 21) | (header[7] << 14) | (header[8] << 7) | header[9];
        int maxRead = Math.Min(tagSize, 65536);
        byte[] tagBytes = new byte[maxRead];
        int bytesRead = fileStream.Read(tagBytes, 0, maxRead);
        int position = 0;
        while (position + 10 <= bytesRead)
        {
            string id = Encoding.ASCII.GetString(tagBytes, position, 4);
            if (id[0] == '\0')
                break;
            int frameSize = (tagBytes[position + 4] << 24) | (tagBytes[position + 5] << 16) | (tagBytes[position + 6] << 8) | tagBytes[position + 7];
            if (frameSize <= 0 || position + 10 + frameSize > bytesRead)
                break;
            if (id.StartsWith('T') && id != "TXXX" && frameSize > 1)
            {
                string value = tagBytes[position + 10] switch
                {
                    1 => Encoding.Unicode.GetString(tagBytes, position + 11, frameSize - 1),
                    2 => Encoding.BigEndianUnicode.GetString(tagBytes, position + 11, frameSize - 1),
                    3 => Encoding.UTF8.GetString(tagBytes, position + 11, frameSize - 1),
                    _ => Encoding.Latin1.GetString(tagBytes, position + 11, frameSize - 1),
                };
                string tagKey = id switch
                {
                    "TIT2" => "Title",
                    "TIT3" => "Slug",
                    "TPE1" => "Artist",
                    "TALB" => "Album",
                    _ => id,
                };
                tags[tagKey] = value.TrimEnd('\0').Replace("\uFEFF", "", StringComparison.Ordinal);
            }
            position += 10 + frameSize;
        }
        return tags;
    }

    #endregion

    #region CSV Logic

    /// <summary>Parses a CSV string into a tuple containing preserved comments and a list of mapping entries.</summary>
    /// <param name="content">The raw CSV content string.</param>
    /// <returns>A tuple of comment lines and parsed entries.</returns>
    internal static (List<string> Comments, List<AnimeThemesMappingEntry> Entries) ParseMappingContentWithComments(string content)
    {
        var comments = new List<string>();
        var entries = new List<AnimeThemesMappingEntry>();
        if (string.IsNullOrWhiteSpace(content))
            return (comments, entries);

        bool passedHeader = false;
        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            string trimmedLine = line.Trim();
            if (trimmedLine.StartsWith("# filepath", StringComparison.OrdinalIgnoreCase))
            {
                passedHeader = true;
                continue;
            }
            if (trimmedLine.Length == 0 || trimmedLine.StartsWith('#'))
            {
                if (!passedHeader)
                    comments.Add(line);
                continue;
            }

            passedHeader = true;

            var fields = TextHelper.SplitCsvLine(trimmedLine);
            if (fields.Length < 17 || !int.TryParse(fields[1], out int videoId) || !int.TryParse(fields[2], out int anidbId) || !int.TryParse(fields[5], out int version))
                continue;

            entries.Add(
                new AnimeThemesMappingEntry(
                    fields[0],
                    videoId,
                    anidbId,
                    fields[3] == "1",
                    fields[4],
                    version,
                    TextHelper.UnescapeUnicode(fields[7]),
                    TextHelper.UnescapeUnicode(fields[6]),
                    fields[8] == "1",
                    fields[9] == "1",
                    fields[10] == "1",
                    fields[11] == "1",
                    fields[12] == "1",
                    fields[13],
                    int.TryParse(fields[14], out var parsedResolution) ? parsedResolution : 0,
                    fields[15],
                    fields[16]
                )
            );
        }
        return (comments, entries);
    }

    /// <summary>Serialize a single AnimeThemesMappingEntry to a comma-separated line.</summary>
    /// <param name="entry">The entry to serialize.</param>
    /// <returns>A CSV formatted string line.</returns>
    internal static string SerializeEntry(AnimeThemesMappingEntry entry) =>
        $"{entry.FilePath},{entry.VideoId},{entry.AniDbId},{(entry.Nc ? "1" : "0")},{entry.Slug},{entry.Version},"
        + $"{TextHelper.EscapeCsvCommas(entry.SongTitle)},{TextHelper.EscapeCsvCommas(entry.ArtistName)},"
        + $"{(entry.Lyrics ? "1" : "0")},{(entry.Subbed ? "1" : "0")},{(entry.Uncen ? "1" : "0")},"
        + $"{(entry.NSFW ? "1" : "0")},{(entry.Spoiler ? "1" : "0")},{entry.Source},{entry.Resolution},"
        + $"{TextHelper.EscapeCsvCommas(entry.Episodes)},{entry.Overlap}";

    #endregion

    #region Naming & Path Logic

    /// <summary>Resolves, deduplicates, and formats VFS theme links for an override group of series against a target root.</summary>
    /// <param name="overrideSeries">The ordered list of Shoko series in the override group (primary first).</param>
    /// <param name="entriesByAniDb">Parsed mapping entries indexed by AniDB anime ID.</param>
    /// <param name="resolveSource">Resolver returning the local existence flag, physical source path (or <c>null</c> to skip), and physical managed folder root for a relative theme path.</param>
    /// <param name="counters">Optional thread-safe counters tracking filtered overlap and Prefer-NC entries.</param>
    /// <returns>The deduplicated list of resolved theme link candidates.</returns>
    internal static List<ResolvedThemeCandidate> ResolveSeriesThemeLinks(
        IReadOnlyList<IShokoSeries> overrideSeries,
        ILookup<int, AnimeThemesMappingEntry> entriesByAniDb,
        Func<string, (bool ExistsLocally, string? SourcePath, string? TargetManagedRoot)> resolveSource,
        ThemeResolutionCounters? counters = null
    )
    {
        var results = new List<ResolvedThemeCandidate>();
        var potentialLinks = overrideSeries
            .SelectMany(
                (series, seriesIndex) =>
                    entriesByAniDb[series.AnidbAnimeID]
                        // Determine if a theme mapping's overlap level is allowed based on the configured overlap restriction
                        .Where(entry =>
                        {
                            bool allowed =
                                Settings.Advanced.AnimeThemesOverlapLevel == AnimeThemesOverlapLevel.All
                                || entry.Overlap.Equals("None", StringComparison.Ordinal)
                                || (Settings.Advanced.AnimeThemesOverlapLevel == AnimeThemesOverlapLevel.TransitionOnly && entry.Overlap.Equals("Transition", StringComparison.Ordinal));
                            if (!allowed && counters != null)
                                Interlocked.Increment(ref counters.FilteredByOverlap);
                            return allowed;
                        })
                        .Select(entry =>
                        {
                            string relativePath = entry.FilePath.TrimLeadingSlashes();
                            var (existsLocally, sourcePath, targetManagedRoot) = resolveSource(relativePath);
                            if (string.IsNullOrEmpty(sourcePath) || string.IsNullOrEmpty(targetManagedRoot))
                                return null;

                            var lookup = new AnimeThemesVideoLookup(entry);
                            return new
                            {
                                Entry = entry,
                                Lookup = lookup,
                                Signature = Path.GetFileNameWithoutExtension(BuildNewFileName(lookup with { Nc = false }, "")),
                                SourcePath = sourcePath,
                                TargetManagedRoot = targetManagedRoot,
                                Extension = Path.GetExtension(sourcePath),
                                RelativePath = relativePath,
                                SeriesIndex = seriesIndex,
                                OriginalId = series.LocalID,
                                ExistsLocally = existsLocally,
                            };
                        })
            )
            .Where(candidate => candidate != null)
            .GroupBy(candidate => candidate!.Signature);

        foreach (var signatureGroup in potentialLinks)
        {
            // If any BD source exists, discard non-BD sources. Otherwise, keep all (TV/WEB/etc).
            bool hasBD = signatureGroup.Any(candidate => candidate!.Entry.Source == "BD");
            var sourceSurvivors = hasBD ? [.. signatureGroup.Where(candidate => candidate!.Entry.Source == "BD")] : signatureGroup.ToList();

            // NC Filtering: If enabled, prefer versions without credits over those with credits
            var finalSurvivors =
                (Settings.Advanced.AnimeThemesPreferNc && sourceSurvivors.Any(candidate => candidate!.Entry.Nc)) ? [.. sourceSurvivors.Where(candidate => candidate!.Entry.Nc)] : sourceSurvivors;
            if (counters != null && finalSurvivors.Count < sourceSurvivors.Count)
                Interlocked.Add(ref counters.FilteredByPreferNc, sourceSurvivors.Count - finalSurvivors.Count);

            int counter = 1;
            foreach (var item in finalSurvivors)
            {
                string finalName = BuildNewFileName(item!.Lookup, (counter > 1 ? $" ({counter})" : "") + item.Extension, item.SeriesIndex);
                results.Add(new ResolvedThemeCandidate(item.Entry, finalName, item.RelativePath, item.SourcePath, item.TargetManagedRoot, item.OriginalId, item.ExistsLocally));
                counter++;
            }
        }

        return results;
    }

    /// <summary>Constructs a sanitized filename from theme metadata.</summary>
    /// <param name="lookup">The metadata lookup object.</param>
    /// <param name="extension">The file extension to append.</param>
    /// <param name="overrideIndex">The 0-based index of the series within an override group.</param>
    /// <returns>A formatted and sanitized filename.</returns>
    internal static string BuildNewFileName(AnimeThemesVideoLookup lookup, string extension, int overrideIndex = 0)
    {
        var (baseSlug, slugSuffix) = ParseSlug(lookup.Slug ?? "");
        string overridePrefix = overrideIndex > 0 ? $"P{overrideIndex + 1} ❯ " : "";
        string nc = lookup.Nc ? "NC" : "";
        string slug = string.IsNullOrWhiteSpace(baseSlug) ? "Theme" : baseSlug;

        // Zero-width space (\u200B) and hair space (\u200A) bypass Plex's undocumented behavior of automatically stripping OP/ED/extra prefixes from display titles and sort OP before ED
        if (slug.StartsWith("OP", StringComparison.OrdinalIgnoreCase))
            slug = $"{TextHelper.HairSpace}O{TextHelper.ZeroWidthSpace}P{slug[2..]}";
        else if (slug.StartsWith("ED", StringComparison.OrdinalIgnoreCase))
            slug = $"E{TextHelper.ZeroWidthSpace}D{slug[2..]}";

        string versionSuffix = lookup.Version > 1 ? $"v{lookup.Version}" : "";
        string title = string.IsNullOrWhiteSpace(lookup.SongTitle) ? "" : " ❯ " + lookup.SongTitle;
        string slugTag = FormatSlugTag(slugSuffix);

        var artistList = !string.IsNullOrWhiteSpace(lookup.ArtistName) ? lookup.ArtistName.Split(" / ", StringSplitOptions.RemoveEmptyEntries) : [];
        string artistDisplay = artistList.Length switch
        {
            >= 4 => "Various Artists",
            3 => $"{artistList[0]}, {artistList[1]} & {artistList[2]}",
            2 => $"{artistList[0]} & {artistList[1]}",
            1 => artistList[0],
            _ => "",
        };
        string artistText = string.IsNullOrWhiteSpace(artistDisplay) ? "" : " ❯ " + artistDisplay;

        var attributes = new List<string>();
        if (lookup.Lyrics)
            attributes.Add("LYRICS");
        if (lookup.Subbed)
            attributes.Add("SUBS");
        if (lookup.Uncen)
            attributes.Add("UNCEN");
        if (lookup.NSFW)
            attributes.Add("NSFW");
        if (lookup.Spoiler)
            attributes.Add("SPOIL");
        if (lookup.Overlap == "Transition")
            attributes.Add("TRANS");
        else if (lookup.Overlap == "Over")
            attributes.Add("OVER");

        string attributesText = (Settings.Advanced.AnimeThemesAppendTags && attributes.Count > 0) ? $" [{string.Join(", ", attributes)}]" : "";
        return VfsHelper.CleanEpisodeTitleForFilename($"{overridePrefix}{nc}{slug}{versionSuffix}{title}{slugTag}{artistText}{attributesText}{extension}");
    }

    /// <summary>Parses a theme slug into base and suffix components.</summary>
    /// <param name="slug">The raw slug from AnimeThemes.</param>
    /// <returns>A tuple containing the base slug and suffix.</returns>
    internal static (string baseSlug, string? suffix) ParseSlug(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return ("", null);
        int dashIndex = slug.IndexOf('-');
        string basePart = dashIndex < 0 ? slug : slug[..dashIndex];
        return (
            basePart.Equals("OP1", StringComparison.OrdinalIgnoreCase) || basePart.Equals("ED1", StringComparison.OrdinalIgnoreCase) ? basePart[..2] : basePart,
            dashIndex < 0 ? null : slug[(dashIndex + 1)..]
        );
    }

    /// <summary>Formats a slug variant suffix into a human-readable tag.</summary>
    /// <param name="suffix">The slug suffix (e.g. BD, TV).</param>
    /// <returns>A formatted string tag.</returns>
    internal static string FormatSlugTag(string? suffix) => string.IsNullOrWhiteSpace(suffix) ? "" : $" ({(s_slugFormatting.TryGetValue(suffix.Trim(), out var formatted) ? formatted : suffix)})";

    /// <summary>Formats a display theme slug by shortening <c>Opening</c>/<c>Ending</c> prefixes to <c>OP</c>/<c>ED</c> while preserving variant suffixes.</summary>
    /// <param name="rawSlug">The raw ID3v2 theme slug string.</param>
    /// <returns>The shortened display slug.</returns>
    internal static string FormatDisplaySlug(string? rawSlug) =>
        string.IsNullOrWhiteSpace(rawSlug)
            ? string.Empty
            : SlugStandardizeRegex().Replace(rawSlug.Trim(), static match => $"{(match.Groups[1].Value.StartsWith("O", StringComparison.OrdinalIgnoreCase) ? "OP" : "ED")}{match.Groups[2].Value}");

    #endregion
}
