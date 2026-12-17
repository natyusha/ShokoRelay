using System.Globalization;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata.CrossReferences;

namespace ShokoRelay.Helpers;

/// <summary>Defines a mapping rule for custom VFS coordinate overrides.</summary>
/// <param name="Type">The source episode type to match.</param>
/// <param name="StartEp">The starting episode number to match.</param>
/// <param name="EndEp">The ending episode number to match (inclusive).</param>
/// <param name="TargetSeason">The target Plex season number.</param>
/// <param name="TargetEpisodeStart">The starting target Plex episode number.</param>
public sealed record CustomCoordRule(EpisodeType Type, int StartEp, int EndEp, int TargetSeason, int TargetEpisodeStart);

/// <summary>Parses an optional <see cref="ShokoRelayConstants.FileVfsOverrides"/> file to group multiple Shoko series IDs together.</summary>
public static class OverrideHelper
{
    #region Setup & Constants

    /// <summary>Cached dictionary of primary to secondary series ID manual mappings.</summary>
    private static volatile IReadOnlyDictionary<int, List<int>> s_groups = new Dictionary<int, List<int>>();

    /// <summary>Cached dictionary of custom episode coordinate overrides for specific secondary series.</summary>
    private static volatile IReadOnlyDictionary<int, List<CustomCoordRule>> s_coordOverrides = new Dictionary<int, List<CustomCoordRule>>();

    /// <summary>JIT Cache for automatically merged TMDB series groups.</summary>
    private static readonly ConcurrentDictionary<string, List<int>> s_tmdbGroups = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Tracks whether the override groups have been initialized.</summary>
    private static volatile bool s_isInitialized;

    /// <summary>Lock object for synchronizing override initialization.</summary>
    private static readonly Lock s_loadLock = new();

    /// <summary>The absolute path to the VFS overrides CSV file.</summary>
    private static string OverridesPath => Path.Combine(ConfigDirectory, ShokoRelayConstants.FileVfsOverrides);

    #endregion

    #region Loading Logic

    /// <summary>Ensures the override groups are loaded into the memory cache.</summary>
    public static void EnsureLoaded()
    {
        if (s_isInitialized)
            return;
        lock (s_loadLock)
        {
            if (s_isInitialized)
                return;
            LoadInternal();
            s_isInitialized = true;
        }
    }

    /// <summary>Forces a fresh reload of the overrides from the disk into the memory cache.</summary>
    public static void Reload()
    {
        lock (s_loadLock)
        {
            LoadInternal();
            s_isInitialized = true;
        }
    }

    /// <summary>Loads manual VFS series override groups from disk.</summary>
    private static void LoadInternal()
    {
        var newGroups = new Dictionary<int, List<int>>();
        var newCoordOverrides = new Dictionary<int, List<CustomCoordRule>>();
        string path = OverridesPath;
        void AddGroup(List<int> ids) => ids.ForEach(id => newGroups.TryAdd(id, ids));

        // Load Manual CSV Overrides
        if (File.Exists(path))
            try
            {
                foreach (var rawLine in VfsShared.ReadLinesShared(path))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0 || line[0] == '#')
                        continue;

                    var parts = TextHelper.SplitCsvLine(line).Select(part => part.Trim()).Where(part => part.Length > 0).ToList();
                    if (parts.Count == 0)
                        continue;

                    var (primaryId, primaryRules) = ParsePart(parts[0]);
                    if (primaryId <= 0)
                        continue;

                    if (primaryRules != null)
                        newCoordOverrides[primaryId] = primaryRules;

                    var group = new List<int> { primaryId };

                    for (int partIndex = 1; partIndex < parts.Count; partIndex++)
                    {
                        var (secondaryId, secondaryRules) = ParsePart(parts[partIndex]);
                        if (secondaryId <= 0)
                            continue;

                        if (secondaryRules != null)
                            newCoordOverrides[secondaryId] = secondaryRules;

                        group.Add(secondaryId);
                    }

                    if (group.Count >= 2)
                        AddGroup([.. group.Distinct()]);
                }
            }
            catch { }

        // Atomic swap & cache clear
        s_groups = newGroups;
        s_coordOverrides = newCoordOverrides;
        s_tmdbGroups.Clear();
    }

    /// <summary>Validates raw <c>anidb_vfs_overrides.csv</c> content for dead syntax/characters and missing AniDB series in Shoko.</summary>
    /// <param name="content">The raw CSV text to validate.</param>
    /// <param name="metadataService">Metadata service used to verify AniDB ID existence in Shoko.</param>
    /// <returns>A tuple of blocking syntax errors and non-blocking AniDB existence or duplicate warnings.</returns>
    public static (List<string> Errors, List<string> Warnings) ValidateOverrides(string? content, IMetadataService metadataService)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(content))
            return (errors, warnings);

        var seenAniDbIds = new Dictionary<int, int>();
        using var reader = new StringReader(content);
        string? rawLine;
        int lineNumber = 0;

        while ((rawLine = reader.ReadLine()) != null)
        {
            lineNumber++;
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed[0] == '#')
                continue;

            if (trimmed.Contains('#'))
            {
                errors.Add($"Line {lineNumber}: Inline '#' comments are not supported; move comments to their own '#' line.");
                continue;
            }

            var rawParts = trimmed.Split(',');
            if (rawParts.Any(static part => string.IsNullOrWhiteSpace(part)))
            {
                errors.Add($"Line {lineNumber}: Empty comma-separated entry found (remove extra or trailing commas).");
                continue;
            }

            var lineIds = new List<int>();
            bool hasCoordinates = false;
            bool lineHasError = false;

            foreach (var rawPart in rawParts)
            {
                string part = rawPart.Trim();
                if (part.Contains(';'))
                {
                    var semiParts = part.Split(';');
                    if (semiParts.Length > 2)
                    {
                        errors.Add($"Line {lineNumber}: Token '{part}' contains multiple ';' separators.");
                        lineHasError = true;
                        continue;
                    }

                    string idText = semiParts[0].Trim();
                    string coordText = semiParts[1].Trim();
                    if (!int.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int anidbId) || anidbId <= 0)
                    {
                        errors.Add($"Line {lineNumber}: Invalid AniDB ID '{idText}' in '{part}'.");
                        lineHasError = true;
                        continue;
                    }

                    if (string.IsNullOrEmpty(coordText))
                    {
                        errors.Add($"Line {lineNumber}: Missing coordinate rules after ';' in '{part}'.");
                        lineHasError = true;
                        continue;
                    }

                    foreach (var rawRule in coordText.Split('|'))
                    {
                        string ruleText = rawRule.Trim();
                        if (string.IsNullOrEmpty(ruleText))
                        {
                            errors.Add($"Line {lineNumber}: Empty '|' rule in '{part}' (remove extra or trailing '|').");
                            lineHasError = true;
                            continue;
                        }

                        var match = TextHelper.CustomCoordRegex().Match(ruleText);
                        if (!match.Success)
                        {
                            errors.Add($"Line {lineNumber}: Invalid coordinate rule '{ruleText}' in '{part}'.");
                            lineHasError = true;
                            continue;
                        }

                        int startEpisode = 0;
                        if (match.Groups[2].Success && (!int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out startEpisode) || startEpisode <= 0))
                        {
                            errors.Add($"Line {lineNumber}: Invalid start episode in '{ruleText}'.");
                            lineHasError = true;
                            continue;
                        }

                        if (
                            match.Groups[3].Success
                            && match.Groups[3].Value != "*"
                            && (!int.TryParse(match.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int endEpisode) || endEpisode < startEpisode)
                        )
                        {
                            errors.Add($"Line {lineNumber}: Invalid episode range '{ruleText}'.");
                            lineHasError = true;
                            continue;
                        }

                        if (
                            !int.TryParse(match.Groups[4].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int targetSeason)
                            || targetSeason < 0
                            || (match.Groups[5].Success && (!int.TryParse(match.Groups[5].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int targetEpisode) || targetEpisode <= 0))
                        )
                        {
                            errors.Add($"Line {lineNumber}: Season or episode number out of range in '{ruleText}'.");
                            lineHasError = true;
                            continue;
                        }

                        hasCoordinates = true;
                    }

                    lineIds.Add(anidbId);
                }
                else
                {
                    if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int anidbId) || anidbId <= 0)
                    {
                        errors.Add($"Line {lineNumber}: Invalid token '{part}' (expected positive AniDB ID, comma-separated IDs, or ';S##E##' rule).");
                        lineHasError = true;
                        continue;
                    }

                    lineIds.Add(anidbId);
                }
            }

            if (lineHasError)
                continue;

            if (lineIds.Count == 1 && !hasCoordinates)
            {
                errors.Add($"Line {lineNumber}: Single AniDB ID '{lineIds[0]}' without merged IDs or ';S##E##' coordinate rules has no effect.");
                continue;
            }

            for (int partIndex = 0; partIndex < lineIds.Count; partIndex++)
            {
                int anidbId = lineIds[partIndex];
                if (seenAniDbIds.TryGetValue(anidbId, out int firstLine))
                    warnings.Add($"Line {lineNumber}: AniDB ID {anidbId} already appears on line {firstLine}; only the first occurrence will apply.");
                else
                    seenAniDbIds[anidbId] = lineNumber;

                if (metadataService.GetShokoSeriesByAnidbID(anidbId) == null)
                    warnings.Add(
                        partIndex == 0
                            ? $"Line {lineNumber}: Primary AniDB ID {anidbId} was not found in Shoko (line will have no effect until imported)."
                            : $"Line {lineNumber}: AniDB ID {anidbId} was not found in Shoko."
                    );
            }
        }

        return (errors, warnings);
    }

    /// <summary>Parses an AniDB ID and optional custom coordinate rules from an override token.</summary>
    /// <param name="part">The raw CSV token to parse.</param>
    /// <returns>A tuple containing the AniDB ID and any parsed coordinate rules.</returns>
    private static (int Id, List<CustomCoordRule>? Rules) ParsePart(string part)
    {
        int anidbId = 0;
        List<CustomCoordRule>? ruleList = null;

        int separatorIndex = part.IndexOf(';');
        if (separatorIndex > 0)
        {
            var idText = part[..separatorIndex].Trim();
            var coordText = part[(separatorIndex + 1)..].Trim();
            if (int.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out anidbId) && anidbId > 0)
            {
                ruleList = [];
                foreach (var ruleText in coordText.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var match = TextHelper.CustomCoordRegex().Match(ruleText);
                    if (!match.Success)
                        continue;

                    string typePrefix = match.Groups[1].Value;
                    EpisodeType episodeType = EpisodeType.FromPrefix(typePrefix.ToUpperInvariant());

                    int startEpisode = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 1;
                    int endEpisode =
                        match.Groups[3].Success ? (match.Groups[3].Value == "*" ? int.MaxValue : int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture))
                        : match.Groups[2].Success ? startEpisode
                        : int.MaxValue;
                    if (endEpisode < startEpisode)
                        continue;

                    int targetSeason = int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);
                    int targetEpisode = match.Groups[5].Success ? int.Parse(match.Groups[5].Value, CultureInfo.InvariantCulture) : 1;

                    ruleList.Add(new CustomCoordRule(episodeType, startEpisode, endEpisode, targetSeason, targetEpisode));
                }
            }
        }
        else if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId))
            anidbId = parsedId;

        return (anidbId, ruleList?.Count > 0 ? ruleList : null);
    }

    #endregion

    #region Series Resolution

    /// <summary>Return the primary series id for the given Shoko series ID according to overrides and auto-merges.</summary>
    /// <param name="shokoSeriesId">The input series ID.</param>
    /// <param name="metadataService">Service used to resolve series mappings.</param>
    /// <param name="anidbAnimeId">Optional AniDB anime ID fallback when the series is no longer in the database.</param>
    /// <returns>The primary Shoko series ID, or the original ID if no override exists.</returns>
    public static int GetPrimary(int shokoSeriesId, IMetadataService metadataService, int? anidbAnimeId = null)
    {
        EnsureLoaded();

        if (!EnforceTmdbNumbering)
            return shokoSeriesId;

        var series = metadataService?.GetShokoSeriesByID(shokoSeriesId);
        int animeId = series?.AnidbAnimeID ?? anidbAnimeId ?? 0;
        if (animeId <= 0)
            return shokoSeriesId;

        // 1. Manual override takes precedence (abort entire line if primary series is not in Shoko)
        if (s_groups.TryGetValue(animeId, out var manualGroup) && manualGroup.Count > 0)
            return metadataService?.GetShokoSeriesByAnidbID(manualGroup[0])?.LocalID ?? shokoSeriesId;

        // 2. Auto TMDB Merge fast-path
        if (Settings.Advanced.MergeTmdbSeries)
        {
            if (series?.GetLinkedSeries(MetadataSource.TMDB)?.FirstOrDefault() is { } tmdbSeries && !string.IsNullOrWhiteSpace(tmdbSeries.ID.ID))
            {
                if (s_tmdbGroups.TryGetValue(tmdbSeries.ID.ID, out var linkedCachedGroup) && linkedCachedGroup.Count > 0)
                {
                    if (metadataService!.GetShokoSeriesByAnidbID(linkedCachedGroup[0]) is { } cachedPrimary)
                        return cachedPrimary.LocalID;
                    s_tmdbGroups.TryRemove(tmdbSeries.ID.ID, out _);
                }

                // Cache miss - resolve JIT via GetGroup
                var group = GetGroup(shokoSeriesId, metadataService!);
                return group.Count > 0 ? group[0] : shokoSeriesId;
            }

            // Fallback when the series row has already been removed from Shoko's database
            if (s_tmdbGroups.Values.FirstOrDefault(group => group.Contains(animeId)) is { Count: > 0 } cachedGroup)
                return metadataService?.GetShokoSeriesByAnidbID(cachedGroup[0])?.LocalID ?? shokoSeriesId;
        }

        return shokoSeriesId;
    }

    /// <summary>Retrieve the full group of series IDs associated with the specified series ID.</summary>
    /// <param name="shokoSeriesId">The input series ID.</param>
    /// <param name="metadataService">Service used to resolve series mappings.</param>
    /// <returns>A list of Shoko series IDs in the group (primary first).</returns>
    public static IReadOnlyList<int> GetGroup(int shokoSeriesId, IMetadataService metadataService)
    {
        EnsureLoaded();

        if (metadataService?.GetShokoSeriesByID(shokoSeriesId) is not { AnidbAnimeID: > 0 } series || !EnforceTmdbNumbering)
            return [shokoSeriesId];

        // 1. Manual override takes precedence; abort the entire override line if its primary series is missing from Shoko
        if (s_groups.TryGetValue(series.AnidbAnimeID, out var manualGroup) && manualGroup.Count > 0)
            return metadataService.GetShokoSeriesByAnidbID(manualGroup[0]) is null
                ? [shokoSeriesId]
                : [.. manualGroup.Select(metadataService.GetShokoSeriesByAnidbID).OfType<IShokoSeries>().Select(static shokoSeries => shokoSeries.LocalID)];

        // 2. Auto TMDB Merge Just-In-Time Resolution
        if (Settings.Advanced.MergeTmdbSeries && series.GetLinkedSeries(MetadataSource.TMDB)?.FirstOrDefault() is { } tmdbSeries && !string.IsNullOrWhiteSpace(tmdbSeries.ID.ID))
        {
            string tmdbIdText = tmdbSeries.ID.ID;
            if (s_tmdbGroups.TryGetValue(tmdbIdText, out var cachedGroup))
                return [.. cachedGroup.Select(metadataService.GetShokoSeriesByAnidbID).OfType<IShokoSeries>().Select(static shokoSeries => shokoSeries.LocalID)];

            var xrefs = metadataService.GetCrossReferencesForProviderEntry(tmdbSeries.ID).OfType<IMetadataSeriesCrossReference>().ToList();
            if (xrefs.Count > 1)
            {
                var groupIds = xrefs
                    .Select(static xref => xref.AnidbAnimeID)
                    .Distinct()
                    .Select(metadataService.GetShokoSeriesByAnidbID)
                    .OfType<IShokoSeries>()
                    .OrderBy(static seriesItem => seriesItem.AirDate ?? PartialDateOnly.MaxValue)
                    .ThenBy(static seriesItem => seriesItem.AnidbAnimeID)
                    .Select(static seriesItem => seriesItem.AnidbAnimeID)
                    .ToList();

                if (groupIds.Count > 1)
                {
                    s_tmdbGroups[tmdbIdText] = groupIds;
                    return [.. groupIds.Select(metadataService.GetShokoSeriesByAnidbID).OfType<IShokoSeries>().Select(static seriesItem => seriesItem.LocalID)];
                }
            }

            // Single-item result or isolated series: cache to prevent re-querying
            s_tmdbGroups[tmdbIdText] = [series.AnidbAnimeID];
        }

        return [shokoSeriesId];
    }

    /// <summary>Returns Shoko series IDs currently cached in any manual or auto-merged group containing the specified AniDB anime ID.</summary>
    /// <param name="anidbAnimeId">The AniDB anime ID to inspect prior to reloading.</param>
    /// <param name="metadataService">Service used to resolve AniDB anime IDs to Shoko series IDs.</param>
    /// <returns>A list of Shoko series IDs currently associated with the AniDB anime ID.</returns>
    public static List<int> GetCachedGroupIds(int anidbAnimeId, IMetadataService metadataService)
    {
        EnsureLoaded();
        if (anidbAnimeId <= 0)
            return [];

        var results = new HashSet<int>();
        if (s_groups.TryGetValue(anidbAnimeId, out var manualGroup))
            foreach (int memberAnidbId in manualGroup)
                if (metadataService.GetShokoSeriesByAnidbID(memberAnidbId) is { } memberSeries)
                    results.Add(memberSeries.LocalID);

        foreach (var tmdbGroup in s_tmdbGroups.Values)
            if (tmdbGroup.Contains(anidbAnimeId))
                foreach (int memberAnidbId in tmdbGroup)
                    if (metadataService.GetShokoSeriesByAnidbID(memberAnidbId) is { } memberSeries)
                        results.Add(memberSeries.LocalID);

        return [.. results];
    }

    /// <summary>Retrieves manual VFS coordinates for a specific episode, if defined in the overrides file.</summary>
    /// <param name="anidbAnimeId">The AniDB Anime ID the episode belongs to.</param>
    /// <param name="type">The source episode type to match against.</param>
    /// <param name="episodeNumber">The numeric episode number of the specific type.</param>
    /// <param name="metadataService">Optional metadata service used to verify that the override line's primary series exists in Shoko.</param>
    /// <returns>The overridden season and episode coordinates, or null if unconfigured or aborted.</returns>
    public static (int Season, int Episode)? GetCustomCoords(int anidbAnimeId, EpisodeType type, int episodeNumber, IMetadataService? metadataService = null)
    {
        EnsureLoaded();
        if (metadataService != null && s_groups.TryGetValue(anidbAnimeId, out var manualGroup) && manualGroup.Count > 0 && metadataService.GetShokoSeriesByAnidbID(manualGroup[0]) is null)
            return null;

        if (s_coordOverrides.TryGetValue(anidbAnimeId, out var rules))
            foreach (var rule in rules)
                if (rule.Type == type && episodeNumber >= rule.StartEp && episodeNumber <= rule.EndEp)
                    return (rule.TargetSeason, rule.TargetEpisodeStart + (episodeNumber - rule.StartEp));

        return null;
    }

    /// <summary>Determines whether the specified episode has explicit custom coordinate overrides configured.</summary>
    /// <param name="episode">The episode to check.</param>
    /// <param name="metadataService">Optional metadata service used to verify that the override line's primary series exists in Shoko.</param>
    /// <returns><c>true</c> if custom coordinates are configured for this episode; otherwise, <c>false</c>.</returns>
    public static bool HasCustomCoords(IEpisode episode, IMetadataService? metadataService = null) =>
        episode is IShokoEpisode { Series: { AnidbAnimeID: > 0 } shokoSeries } && GetCustomCoords(shokoSeries.AnidbAnimeID, episode.Type, episode.EpisodeNumber, metadataService).HasValue;

    #endregion
}
