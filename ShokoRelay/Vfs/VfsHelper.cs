using System.Buffers;
using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace ShokoRelay.Vfs;

/// <summary>Utilities used during VFS generation including filename sanitization.</summary>
public static partial class VfsHelper
{
    #region Regex and Mappings

    /// <summary>Regex to match standard quotes with the intention of turning them curly.</summary>
    [GeneratedRegex("\"(.*?)\"")]
    private static partial Regex QuotedTextRegex();

    /// <summary>Regex to match whitespace except for Hair Space and Zero Width Space as they are part of some Plex Extra filename formatting.</summary>
    [GeneratedRegex(@"((?![\u200A\u200B])\s)+")]
    private static partial Regex WhitespaceRegex();

    /// <summary>Regex to identify Plex-style split tags in filenames.</summary>
    [GeneratedRegex(@"(?ix)(?:^|[\s._-])(cd|disc|disk|dvd|part|pt)[\s._-]*([1-8])(?!\d)")]
    internal static partial Regex PlexSplitTagRegex();

    /// <summary>Regex to match local extra directories with optional season suffixes.</summary>
    [GeneratedRegex(@"^(Behind The Scenes|Deleted Scenes|Featurettes|Interviews|Scenes|Shorts|Trailers|Other)(\s+[sS](\d+))?$", RegexOptions.IgnoreCase)]
    internal static partial Regex LocalExtraDirRegex();

    /// <summary>Regex to match Shoko non-standard extra filename prefixes (e.g. <c>C1 ❯</c>, <c>T02-pt1 ❯</c>).</summary>
    [GeneratedRegex(@"^[CTPOU]\d+(?:-pt\d+|-dup\d+)?\s❯")]
    internal static partial Regex ShokoExtraFilePrefixRegex();

    /// <summary>Regex to match local extra file suffixes.</summary>
    [GeneratedRegex(@"-(?:behindthescenes|deleted|featurette|interview|scene|short|trailer|other)\d*$", RegexOptions.IgnoreCase)]
    private static partial Regex LocalExtraFileRegex();

    /// <summary>Regex to match standard season or specials subfolder names.</summary>
    [GeneratedRegex(@"^(?:Season\s*\d+|Specials|S\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonSubfolderRegex();

    /// <summary>Regex to match Plex-standard local season poster filenames (<c>Season##</c> or <c>Season-Specials-Poster</c>).</summary>
    [GeneratedRegex(@"^season(?:(?<special>-specials-poster)|0*(?<number>[1-9]\d*))$", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonPosterRegex();

    /// <summary>Array of styled text replacements for cleaning episode titles.</summary>
    private static readonly (string Find, string Replace)[] s_styledReplacements = [("1/2", "½"), ("1/6", "⅙"), ("-->", "→"), ("<--", "←"), ("->", "→"), ("<-", "←")];

    /// <summary>Hardware-accelerated search values for locating invalid characters rapidly.</summary>
    public static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());

    /// <summary>Maps invalid Windows filename characters to visually similar Unicode replacements.</summary>
    private static readonly FrozenDictionary<char, char> s_replacementCharMap = new Dictionary<char, char>
    {
        ['\\'] = '⧵',
        ['/'] = '⁄',
        [':'] = '꞉',
        ['*'] = '＊',
        ['?'] = '？',
        ['<'] = '＜',
        ['>'] = '＞',
        ['|'] = '｜',
    }.ToFrozenDictionary();

    /// <summary>Hardware-accelerated search values for locating characters that require visual replacements.</summary>
    private static readonly SearchValues<char> s_replacementChars = SearchValues.Create([.. s_replacementCharMap.Keys]);

    #endregion

    #region Sanitization

    /// <summary>Sanitizes a string for use as a filename using fast hardware-accelerated SIMD instructions where possible.</summary>
    /// <param name="name">The name to sanitize.</param>
    /// <returns>A sanitized filename string.</returns>
    public static string SanitizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Unknown";

        string processed = name;
        if (name.AsSpan().IndexOfAny(InvalidFileNameChars) >= 0)
            processed = string.Create(name.Length, name, static (chars, state) =>
            {
                for (int charIndex = 0; charIndex < state.Length; charIndex++)
                    chars[charIndex] = InvalidFileNameChars.Contains(state[charIndex]) ? ' ' : state[charIndex];
            });

        var cleaned = TextHelper.CondenseSpaces(processed).Trim().TrimEnd('.');
        return cleaned.Length > 0 ? cleaned : "Unknown";
    }

    /// <summary>Cleans episode titles for filename use.</summary>
    /// <param name="title">The title string to clean.</param>
    /// <returns>A cleaned episode title string.</returns>
    public static string CleanEpisodeTitleForFilename(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return "";
        string cleanedTitle = title;
        foreach (var (find, replace) in s_styledReplacements)
            cleanedTitle = cleanedTitle.Replace(find, replace, StringComparison.Ordinal);
        cleanedTitle = QuotedTextRegex().Replace(cleanedTitle, "“$1”");

        // Zero-width space (\u200B) and hair space (\u200A) bypass Plex's undocumented behavior of automatically stripping OP/ED/extra prefixes from display titles while also sorting Openings before Endings
        if (cleanedTitle.StartsWith("Opening", StringComparison.OrdinalIgnoreCase))
            cleanedTitle = $"{TextHelper.HairSpace}O{TextHelper.ZeroWidthSpace}pening{cleanedTitle[7..]}";
        else if (cleanedTitle.StartsWith("Ending", StringComparison.OrdinalIgnoreCase))
            cleanedTitle = $"E{TextHelper.ZeroWidthSpace}nding{cleanedTitle[6..]}";

        if (cleanedTitle.AsSpan().IndexOfAny(s_replacementChars) >= 0)
            cleanedTitle = string.Create(cleanedTitle.Length, cleanedTitle, static (chars, state) =>
            {
                for (int charIndex = 0; charIndex < state.Length; charIndex++)
                    chars[charIndex] = s_replacementCharMap.TryGetValue(state[charIndex], out var replacementChar) ? replacementChar : state[charIndex];
            });

        return WhitespaceRegex().Replace(cleanedTitle, " ").Trim(' ');
    }

    #endregion

    #region Naming Logic

    /// <summary>Builds a standard episode filename based on coordinates, versioning, and variation status.</summary>
    /// <param name="mapping">The mapping containing coordinates and video data.</param>
    /// <param name="padding">The number of digits to pad the episode number with.</param>
    /// <param name="extension">The file extension (including the dot).</param>
    /// <param name="fileId">The unique Shoko video identifier.</param>
    /// <param name="omitFileId">Whether to exclude the Shoko video identifier from the filename.</param>
    /// <param name="partIndex">The 1-based index for multi-part files.</param>
    /// <param name="partCount">The total number of parts for the file.</param>
    /// <param name="versionIndex">The 1-based version index for duplicate items in the same variation bucket.</param>
    /// <param name="isVariation">Whether the file is marked as a variation in Shoko.</param>
    /// <returns>A formatted filename string (e.g., "S01E01-dup1 [123][variation].mkv").</returns>
    public static string BuildStandardFileName(
        MapHelper.FileMapping mapping,
        int padding,
        string extension,
        int fileId,
        bool omitFileId = false,
        int? partIndex = null,
        int? partCount = null,
        int? versionIndex = null,
        bool isVariation = false
    ) =>
        FormatVfsFileName(
            mapping.Coords.EndEpisode.HasValue && mapping.Coords.EndEpisode != mapping.Coords.Episode
                ? $"S{mapping.Coords.Season:D2}E{mapping.Coords.Episode.ToString($"D{padding}")}-E{mapping.Coords.EndEpisode.Value.ToString($"D{padding}")}"
                : $"S{mapping.Coords.Season:D2}E{mapping.Coords.Episode.ToString($"D{padding}")}",
            mapping,
            extension,
            fileId,
            omitFileId,
            partIndex,
            partCount,
            versionIndex,
            isVariation
        );

    /// <summary>Appends part indexing, versioning, file ID, and variation tags to a base VFS filename.</summary>
    /// <param name="baseName">The base prefix (e.g. "S01E01" or "Movie").</param>
    /// <param name="mapping">The mapping containing part and variation metadata.</param>
    /// <param name="extension">The file extension (including the dot).</param>
    /// <param name="fileId">The unique Shoko video identifier.</param>
    /// <param name="omitFileId">Whether to exclude the Shoko video identifier from the filename.</param>
    /// <param name="partIndex">The 1-based index for multi-part files.</param>
    /// <param name="partCount">The total number of parts for the file.</param>
    /// <param name="versionIndex">The 1-based version index for duplicate items in the same variation bucket.</param>
    /// <param name="isVariation">Whether the file is marked as a variation in Shoko.</param>
    /// <returns>A formatted VFS filename string.</returns>
    internal static string FormatVfsFileName(string baseName, MapHelper.FileMapping mapping, string extension, int fileId, bool omitFileId, int? partIndex, int? partCount, int? versionIndex, bool isVariation)
    {
        int totalParts = partCount ?? mapping.PartCount;
        if (totalParts > 1)
            return $"{baseName}{(isVariation ? "[variation]" : "")}-pt{partIndex ?? mapping.PartIndex}{extension}";

        string name = versionIndex.HasValue ? $"{baseName}-dup{versionIndex}" : baseName;
        string result = omitFileId ? name : $"{name} [{fileId}]";
        if (isVariation)
            result += "[variation]";
        return result + extension;
    }

    #endregion

    #region VFS/Plex Helpers

    /// <summary>Checks if a path resides within the VFS root directory.</summary>
    /// <param name="path">The folder path to evaluate.</param>
    /// <param name="vfsRoot">Outputs the resolved VFS root folder name.</param>
    /// <returns>True if the path intersects the VFS boundary.</returns>
    public static bool IsInVfsRoot(string path, out string vfsRoot)
    {
        vfsRoot = VfsShared.ResolveRootFolderName();
        string movieRoot = VfsShared.ResolveMovieRootFolderName();
        var segments = path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Contains(vfsRoot, StringComparer.OrdinalIgnoreCase))
            return true;
        if (segments.Contains(movieRoot, StringComparer.OrdinalIgnoreCase))
        {
            vfsRoot = movieRoot;
            return true;
        }
        return false;
    }

    /// <summary>Identifies local extra files from a string span and returns the start index of the suffix if matched.</summary>
    /// <param name="fileNameWithoutExtension">The filename without its extension to evaluate.</param>
    /// <param name="suffixIndex">The 0-based start index of the matched suffix, or -1 if not matched.</param>
    /// <returns>True if the filename matches a Plex local extra pattern; otherwise, false.</returns>
    public static bool IsLocalExtraFile(ReadOnlySpan<char> fileNameWithoutExtension, out int suffixIndex)
    {
        var enumerator = LocalExtraFileRegex().EnumerateMatches(fileNameWithoutExtension);
        return (suffixIndex = enumerator.MoveNext() ? enumerator.Current.Index : -1) >= 0;
    }

    /// <summary>Returns the parent series directory when <paramref name="directory"/> is a standard Season/Specials subfolder and its parent is not the managed folder root.</summary>
    /// <param name="directory">The directory path to inspect.</param>
    /// <param name="stopRoot">Optional managed folder root path at which upward traversal stops.</param>
    /// <param name="parentDir">Outputs the trimmed parent directory path when valid.</param>
    /// <returns><c>true</c> if <paramref name="directory"/> is a season subfolder with a valid parent above <paramref name="stopRoot"/>; otherwise, <c>false</c>.</returns>
    public static bool TryGetSeasonParentDirectory(string? directory, string? stopRoot, out string parentDir)
    {
        parentDir = string.Empty;
        if (string.IsNullOrWhiteSpace(directory) || !IsSeasonSubfolder(Path.GetFileName(directory)))
            return false;

        if (VfsShared.TrimRoot(Path.GetDirectoryName(directory)) is not { Length: > 0 } candidate)
            return false;

        if (!string.IsNullOrEmpty(stopRoot) && string.Equals(candidate, VfsShared.TrimRoot(stopRoot), VfsShared.PathComparison))
            return false;

        parentDir = candidate;
        return true;
    }

    /// <summary>Determines if a directory name matches a standard season or specials subfolder pattern.</summary>
    /// <param name="name">The directory name to evaluate.</param>
    /// <returns>True if the directory name is a season or specials folder.</returns>
    public static bool IsSeasonSubfolder(string name) => !string.IsNullOrWhiteSpace(name) && SeasonSubfolderRegex().IsMatch(name);

    /// <summary>Determines whether <paramref name="folderName"/> ends with a recognized Plex attachment directory suffix.</summary>
    /// <param name="folderName">The folder name to inspect.</param>
    /// <returns><c>true</c> if the folder is an attachment folder; otherwise, <c>false</c>.</returns>
    public static bool IsAttachmentFolder(string folderName) =>
        !string.IsNullOrEmpty(folderName) && PlexConstants.LocalMediaAssets.AttachmentFolderSuffixes.Any(suffix => folderName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

    /// <summary>Attempts to parse a Plex-standard local season poster base filename into its season number.</summary>
    /// <param name="baseName">The filename without extension.</param>
    /// <param name="seasonNumber">Outputs the parsed season number (<c>0</c> for specials).</param>
    /// <returns><c>true</c> if the filename matches <c>Season##</c> or <c>Season-Specials-Poster</c>; otherwise, <c>false</c>.</returns>
    public static bool TryParseSeasonPoster(string? baseName, out int seasonNumber)
    {
        seasonNumber = 0;
        if (string.IsNullOrWhiteSpace(baseName) || !baseName.StartsWith("season", StringComparison.OrdinalIgnoreCase))
            return false;

        var match = SeasonPosterRegex().Match(baseName);
        if (!match.Success)
            return false;

        if (match.Groups["special"].Success)
        {
            seasonNumber = PlexConstants.SeasonSpecials;
            return true;
        }

        return int.TryParse(match.Groups["number"].Value, out seasonNumber) && seasonNumber > 0;
    }

    #endregion
}
