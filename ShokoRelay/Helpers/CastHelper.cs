using System.Collections.Frozen;
using Newtonsoft.Json;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata.Containers;

namespace ShokoRelay.Helpers;

#region Data Models

/// <summary>Represents a metadata tag item for Plex responses.</summary>
public sealed class TagItem
{
    /// <summary>The display string for the tag.</summary>
    [JsonProperty("tag")]
    public string Tag { get; init; } = "";
}

/// <summary>Selects which credit bucket(s) are included in the generated credits CSV report.</summary>
public enum CreditReportType
{
    /// <summary>Combined report following configured <see cref="RelayConfig.CrewListings"/> and <see cref="RelayConfig.CompanyListings"/> settings.</summary>
    All = 0,

    /// <summary>Cast credits only (ignoring settings).</summary>
    Cast = 1,

    /// <summary>Crew credits only (ignoring settings).</summary>
    Crew = 2,

    /// <summary>Studio and production company credits only (ignoring settings).</summary>
    Companies = 3,
}

#endregion

/// <summary>Helper utilities for generating cast, crew and studio tag information suitable for Plex metadata responses.</summary>
public static class CastHelper
{
    #region Static Configuration

    // csharpier-ignore
    /// <summary>TMDB crew departments used to strip category prefixes from role names.</summary>
    private static readonly FrozenSet<string> s_tmdbDepartments = new[] {
        "Production", "Costume & Make-Up", "Lighting", "Actors", "Crew", "Directing", "Writing", "Editing", "Sound", "Visual Effects", "Camera", "Art"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Default blacklisted credit and studio keys loaded from the embedded CSV resource.</summary>
    private static readonly FrozenSet<string> s_creditBlacklist;

    /// <summary>Explicit studio and credit name merges mapping variant names to canonical names.</summary>
    private static readonly FrozenDictionary<string, string> s_creditMerges;

    /// <summary>Global cache mapping normalized credit keys (separated by Person vs. Company) to their preferred display names.</summary>
    private static readonly ConcurrentDictionary<(bool IsPerson, string NormalizedKey), CacheHelper.GlobalNameEntry> s_creditNames = new();

    /// <summary>Tracks Shoko series IDs already recorded into the global credit cache to prevent repeated-request count inflation.</summary>
    private static readonly ConcurrentDictionary<int, byte> s_recordedSeriesIds = new();

    /// <summary>Lock object for synchronizing initial credit cache warm-up.</summary>
    private static readonly Lock s_warmLock = new();

    /// <summary>Tracks whether the global credit cache has been warmed across all series.</summary>
    private static volatile bool s_isWarmed;

    /// <summary>Global cache mapping normalized studio keys to resolved TMDB logo URLs to avoid AniDB image requests.</summary>
    private static readonly ConcurrentDictionary<string, string> s_globalStudioThumbs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Statically initializes default credit blacklist and merges from the embedded resource and pre-seeds canonical names.</summary>
    static CastHelper()
    {
        var (blacklist, merges, _) = TextHelper.LoadEmbeddedOverrides(ShokoRelayConstants.FileDefaultCreditOverrides, NormalizeCreditKey);
        s_creditBlacklist = blacklist.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        s_creditMerges = merges.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    #endregion

    #region Credit Overrides

    /// <summary>Pre-warms the global credit, cast, crew, and studio display name cache across all series in Shoko.</summary>
    /// <param name="metadataService">The Shoko metadata service used to enumerate all series.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    public static void WarmCache(IMetadataService metadataService, CancellationToken cancellationToken = default) => EnsureWarmed(metadataService, cancellationToken);

    /// <summary>Ensures the global credit cache has been populated across all Shoko series.</summary>
    /// <param name="metadataService">Optional metadata service to enumerate all series.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    private static void EnsureWarmed(IMetadataService? metadataService, CancellationToken cancellationToken = default)
    {
        if (s_isWarmed || metadataService == null)
            return;

        lock (s_warmLock)
        {
            if (s_isWarmed)
                return;

            var creatorCache = new ConcurrentDictionary<MetadataGuid, (string Title, bool IsPerson)>();
            CacheHelper.WarmSeriesCache<WarmThreadState>(
                metadataService,
                s_recordedSeriesIds,
                (series, local) =>
                {
                    local.BestInSeries.Clear();
                    EnumerateSeriesCredits(
                        series,
                        null,
                        (rawName, isPerson, source) =>
                        {
                            if (string.IsNullOrWhiteSpace(rawName))
                                return;

                            int priority = GetSourcePriority(source);
                            if (!local.ResolveCache.TryGetValue(rawName, out var resolved))
                            {
                                string trimmed = rawName.Trim();
                                string normalizedKey = NormalizeCreditKey(trimmed);
                                bool skip = normalizedKey.Length == 0 || s_creditMerges.ContainsKey(normalizedKey) || IsCreditBlacklisted(trimmed);
                                resolved = local.ResolveCache[rawName] = (trimmed, normalizedKey, skip);
                            }

                            if (!resolved.Skip && (!local.BestInSeries.TryGetValue((isPerson, resolved.NormalizedKey), out var existing) || priority < existing.Priority))
                                local.BestInSeries[(isPerson, resolved.NormalizedKey)] = (priority, resolved.Trimmed);
                        },
                        creatorCache
                    );

                    foreach (var ((isPerson, normalizedKey), (priority, trimmed)) in local.BestInSeries)
                    {
                        var key = (isPerson, priority, normalizedKey, trimmed);
                        local.Counts[key] = local.Counts.GetValueOrDefault(key, 0) + 1;
                    }
                },
                local =>
                {
                    foreach (var ((isPerson, priority, normalizedKey, trimmed), count) in local.Counts)
                        s_creditNames.GetOrAdd((isPerson, normalizedKey), _ => new CacheHelper.GlobalNameEntry()).ResolveDisplayName(trimmed, priority, record: true, count);
                },
                cancellationToken
            );

            s_isWarmed = true;
        }
    }

    /// <summary>Records all cast, crew, and studio display name variants from a single series into the global cache once per series.</summary>
    /// <param name="series">The series metadata to inspect.</param>
    /// <param name="tmdbSeries">Optional pre-resolved TMDB series metadata.</param>
    private static void RecordSeriesCredits(ISeries series, ISeries? tmdbSeries)
    {
        var seenInSeries = new HashSet<(bool IsPerson, string NormalizedKey, int Priority)>();

        EnumerateSeriesCredits(series, tmdbSeries, (rawName, isPerson, source) =>
        {
            if (string.IsNullOrWhiteSpace(rawName) || IsCreditBlacklisted(rawName))
                return;

            string trimmed = rawName.Trim();
            string normalizedKey = NormalizeCreditKey(trimmed);
            if (normalizedKey.Length == 0 || s_creditMerges.ContainsKey(normalizedKey))
                return;

            int priority = GetSourcePriority(source);
            if (seenInSeries.Add((isPerson, normalizedKey, priority)))
                s_creditNames.GetOrAdd((isPerson, normalizedKey), _ => new CacheHelper.GlobalNameEntry()).ResolveDisplayName(trimmed, priority, record: true);
        });
    }

    /// <summary>Enumerates valid original-language cast, crew, and studio credits for a series, yielding raw name, person flag, and metadata source.</summary>
    /// <param name="series">The series metadata to inspect.</param>
    /// <param name="tmdbSeries">Optional pre-resolved TMDB series metadata.</param>
    /// <param name="onCredit">Callback invoked with (rawName, isPerson, source) for each credit entry.</param>
    /// <param name="creatorCache">Optional cache memoizing creator title and type by <c>CreatorID</c> during bulk scans.</param>
    /// <param name="includeCast">Whether to enumerate cast entries.</param>
    /// <param name="includeCrew">Whether to enumerate crew entries.</param>
    /// <param name="includeCompanies">Whether to enumerate studio/company entries.</param>
    private static void EnumerateSeriesCredits(
        ISeries series,
        ISeries? tmdbSeries,
        Action<string?, bool, MetadataSource> onCredit,
        ConcurrentDictionary<MetadataGuid, (string Title, bool IsPerson)>? creatorCache = null,
        bool includeCast = true,
        bool includeCrew = true,
        bool includeCompanies = true
    )
    {
        // Resolves a cast or crew creator's title and type, reusing the bulk scan cache when available
        void RecordCreator(MetadataGuid? creatorId, MetadataSource source, Func<ICreator?> getCreator)
        {
            if (creatorId is not { } validCreatorId)
                return;

            if (creatorCache != null && creatorCache.TryGetValue(validCreatorId, out var cachedCreator))
            {
                onCredit(cachedCreator.Title, cachedCreator.IsPerson, source);
                return;
            }

            if (getCreator() is not { } creator)
                return;

            bool isPerson = creator.Type == CreatorType.Person;
            string title = creator.Title ?? string.Empty;
            creatorCache?.TryAdd(validCreatorId, (title, isPerson));
            onCredit(title, isPerson, source);
        }

        if (includeCast)
        {
            string? originalLanguageCode = null;
            bool originalLanguageResolved = false;
            foreach (var cast in series.Cast ?? [])
                if (cast.CreatorID != null && !IsDubCast(cast, series, ref originalLanguageCode, ref originalLanguageResolved))
                    RecordCreator(cast.CreatorID, cast.Source, () => cast.Creator);
        }

        if (includeCrew)
            foreach (var crew in series.Crew ?? [])
                RecordCreator(crew.CreatorID, crew.Source, () => crew.Creator);

        if (includeCompanies)
        {
            var resolvedTmdb = tmdbSeries ?? (series as IShokoSeries)?.GetLinkedSeries(MetadataSource.TMDB)?.FirstOrDefault();
            var networkNames = resolvedTmdb?.Networks is { Count: > 0 } networks
                ? networks.Select(static network => network.Name).Where(static name => !string.IsNullOrWhiteSpace(name)).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;

            foreach (var studio in series.Studios ?? [])
                if (!string.IsNullOrWhiteSpace(studio.Name) && (networkNames == null || !networkNames.Contains(studio.Name)))
                    onCredit(studio.Name, false, studio.ID.Source);

            foreach (var studio in resolvedTmdb?.Studios ?? [])
                if (!string.IsNullOrWhiteSpace(studio.Name) && (networkNames == null || !networkNames.Contains(studio.Name)))
                    onCredit(studio.Name, false, MetadataSource.TMDB);
        }
    }

    /// <summary>Builds a diagnostic CSV report of credits across Shoko series after applying default credit overrides.</summary>
    /// <param name="metadataService">The Shoko metadata service used to enumerate all series.</param>
    /// <param name="reportType">Selects the combined configured report (<see cref="CreditReportType.All"/>) or an individual bucket ignoring settings.</param>
    /// <returns>A CSV-formatted string listing source, credit, and series count, with merged variants appended after semicolons.</returns>
    public static string BuildCreditReport(IMetadataService metadataService, CreditReportType reportType = CreditReportType.All)
    {
        bool includeCast = reportType is CreditReportType.All or CreditReportType.Cast;
        bool includeCrew = reportType == CreditReportType.Crew || (reportType == CreditReportType.All && Settings.CrewListings);
        bool includeCompanies = reportType == CreditReportType.Companies || (reportType == CreditReportType.All && Settings.CompanyListings);
        var creatorCache = new ConcurrentDictionary<MetadataGuid, (string Title, bool IsPerson)>();

        return new ReportCsvBuilder("Credit", "credit", NormalizeCreditKey, s_creditMerges, s_creditBlacklist, allowSamePrimaryMerge: false, headerSuffix: $"(Type = {reportType})").Build(
            metadataService.GetAllShokoSeries() ?? [],
            (series, record) =>
                EnumerateSeriesCredits(
                    series,
                    null,
                    (name, isPerson, source) =>
                    {
                        if (string.IsNullOrWhiteSpace(name))
                            return;

                        int sourceOrder =
                            source == MetadataSource.AniDB ? 0
                            : MetadataSource.TryGet("anilist", out var anilistSource) && source == anilistSource ? 1
                            : source == MetadataSource.TMDB ? 2
                            : 3;
                        record(source.Name, sourceOrder, name, isPerson ? "Person" : "Company");
                    },
                    creatorCache,
                    includeCast,
                    includeCrew,
                    includeCompanies
                )
        );
    }

    /// <summary>Determines if a credit or studio name is blacklisted.</summary>
    /// <param name="name">The credit or studio name to evaluate.</param>
    /// <returns>True if the credit should be filtered out.</returns>
    private static bool IsCreditBlacklisted(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && (s_creditBlacklist.Contains(NormalizeCreditKey(name)) || (s_creditMerges.TryGetValue(NormalizeCreditKey(name), out var target) && s_creditBlacklist.Contains(NormalizeCreditKey(target))));

    /// <summary>Resolves the preferred global credit or studio display name using explicit merges, source priority, and frequency.</summary>
    /// <param name="rawName">The raw studio, company, or creator name.</param>
    /// <param name="isPerson">True for Person creators; false for Studios/Companies.</param>
    /// <param name="priority">The source priority (1 = AniDB, 2 = TMDB, 3 = other sources).</param>
    /// <returns>The globally preferred display name.</returns>
    private static string ResolvePreferredCreditName(string rawName, bool isPerson, int priority = 2)
    {
        string trimmed = rawName.Trim();
        string normalizedKey = NormalizeCreditKey(trimmed);
        return normalizedKey.Length == 0 ? trimmed
            : s_creditMerges.TryGetValue(normalizedKey, out var mapped) ? mapped
            : s_creditNames.GetOrAdd((isPerson, normalizedKey), static _ => new CacheHelper.GlobalNameEntry()).ResolveDisplayName(trimmed, priority, record: false);
    }

    /// <summary>Normalizes a studio, company, or creator name for comparison by stripping trailing (JP) tags, diacritics, spaces, and punctuation.</summary>
    /// <param name="name">The name to normalize.</param>
    /// <returns>A normalized key string.</returns>
    private static string NormalizeCreditKey(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        string trimmed = name.Trim();
        if (trimmed.EndsWith(" (JP)", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^5].TrimEnd();

        return TextHelper.NormalizeAlphanumericKey(trimmed);
    }

    #endregion

    #region Cast and Crew Logic

    /// <summary>Return an array of objects representing cast (and optionally crew, studios, and production companies) for the specified media item.</summary>
    /// <param name="item">Item implementing <see cref="IWithCastAndCrew"/>.</param>
    /// <param name="metadataService">Optional metadata service to resolve animation studios and cross-references.</param>
    /// <param name="tmdbSeries">Optional TMDB series metadata to resolve companies and broadcasting networks.</param>
    /// <returns>An array of anonymous cast, crew, studio, and company objects suitable for Plex metadata responses.</returns>
    public static object[] GetCastAndCrew(IWithCastAndCrew item, IMetadataService? metadataService = null, ISeries? tmdbSeries = null)
    {
        EnsureWarmed(metadataService);

        if (item is ISeries seriesItem)
        {
            if (seriesItem is IShokoSeries shokoSeries && s_recordedSeriesIds.TryAdd(shokoSeries.LocalID, 0))
                RecordSeriesCredits(seriesItem, tmdbSeries);

            // Pre-populate global studio thumbs from this series' TMDB studios so both crew and company listings can reference them
            foreach (var studio in (seriesItem.Studios ?? []).Concat(tmdbSeries?.Studios ?? []))
                if (studio.ID.Source == MetadataSource.TMDB && !string.IsNullOrWhiteSpace(studio.Name))
                {
                    string studioKey = NormalizeCreditKey(ResolvePreferredCreditName(studio.Name, false, 2));
                    if (!s_globalStudioThumbs.ContainsKey(studioKey) && studio.GetPreferredImageUrl(ImageEntityType.Primary, Settings.TmdbImageLanguage, forceRemote: true) is { } logoUrl)
                        s_globalStudioThumbs[studioKey] = logoUrl;
                }
        }

        int order = 1;
        var finalRoles = new List<object>();

        // Deduplicates a single cast or crew role group by priority and appends formatted Plex role entries
        void ProcessRoleGroup<T>(IEnumerable<T> roles, Func<T, ICreator?> getCreator, Func<T, MetadataSource> getSource, Func<T, string?> getRole)
            where T : class
        {
            var seenRolePairs = new HashSet<(string Key, string Role)>();
            foreach (var (role, priority, tmdbMatch, otherMatch) in OrderAndDeduplicateRoles(roles, getCreator, getSource))
            {
                var creator = getCreator(role)!;
                string? roleName = getRole(role);
                if (!TryResolveCreditTag(creator, priority, out string tag, out string normalizedKey, out bool isPerson))
                    continue;
                if (!seenRolePairs.Add((normalizedKey, (roleName ?? string.Empty).Trim().ToUpperInvariant())))
                    continue;

                finalRoles.Add(
                    new
                    {
                        order = order++,
                        tag,
                        role = roleName,
                        thumb = ResolveCreditThumbUrl(creator, tmdbMatch, otherMatch, normalizedKey, isPerson, priority),
                    }
                );
            }
        }

        if (item.Cast != null)
        {
            string? originalLanguageCode = null;
            bool originalLanguageResolved = false;
            var filteredCast = new List<ICast>(item.Cast.Count);
            foreach (var cast in item.Cast)
                if (!IsDubCast(cast, item as IWithTitles, ref originalLanguageCode, ref originalLanguageResolved))
                    filteredCast.Add(cast);

            ProcessRoleGroup(filteredCast, static cast => cast.Creator, static cast => cast.Source, static cast => cast.Character?.Title ?? cast.Name);
        }

        if (Settings.CrewListings && item.Crew != null)
            foreach (var group in item.Crew.GroupBy(static crew => crew.RoleType))
                ProcessRoleGroup(group, static crew => crew.Creator, static crew => crew.Source, static crew => crew.RoleType == CrewRoleType.Music ? "Composer" : CleanCrewRole(crew.Name));

        if (Settings.CompanyListings && item is ISeries series)
        {
            var anidbMergedStudios = (metadataService != null && series is IShokoSeries { AnidbAnimeID: > 0 } shokoSeries) ? metadataService.GetMergedStudios(shokoSeries.AnidbAnimeID) : [];

            var animationStudioNames = anidbMergedStudios.Select(studio => studio.Name).Where(name => !string.IsNullOrWhiteSpace(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var networkNames = tmdbSeries?.Networks?.Select(network => network.Name).Where(name => !string.IsNullOrWhiteSpace(name)).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];

            // Process TMDB studios first so their high-resolution logos are cached and preferred over AniDB images
            var allStudios = (series.Studios ?? [])
                .Concat(tmdbSeries?.Studios ?? [])
                .Concat(anidbMergedStudios)
                .Where(studio => !string.IsNullOrWhiteSpace(studio.Name) && !networkNames.Contains(studio.Name) && !IsCreditBlacklisted(studio.Name))
                .OrderByDescending(studio => studio.ID.Source == MetadataSource.TMDB);

            var studioGroups = new Dictionary<string, (string Name, bool IsAnimationStudio, string? Thumb)>(StringComparer.OrdinalIgnoreCase);

            // Resolves a studio logo URL, reusing the warmed global TMDB cache when available
            string? ResolveStudioLogo(IStudio studioEntity, string normalizedKey) =>
                studioEntity.ID.Source == MetadataSource.TMDB && s_globalStudioThumbs.TryGetValue(normalizedKey, out var cachedThumb)
                    ? cachedThumb
                    : studioEntity.GetPreferredImageUrl(ImageEntityType.Primary, Settings.TmdbImageLanguage, forceRemote: true);

            foreach (var studio in allStudios)
            {
                string rawName = studio.Name.Trim();
                int priority = GetSourcePriority(studio.ID.Source);
                string preferredName = ResolvePreferredCreditName(rawName, false, priority);
                bool isAnimation = animationStudioNames.Contains(rawName) || animationStudioNames.Contains(preferredName);
                string key = NormalizeCreditKey(preferredName);

                if (!studioGroups.TryGetValue(key, out var existing))
                    studioGroups[key] = (preferredName, isAnimation, ResolveStudioLogo(studio, key));
                else
                    studioGroups[key] = (preferredName, existing.IsAnimationStudio || isAnimation, existing.Thumb ?? ResolveStudioLogo(studio, key));
            }

            foreach (var (name, isAnimation, thumb) in studioGroups.Values.OrderByDescending(studioItem => studioItem.IsAnimationStudio).ThenBy(studioItem => studioItem.Name))
                finalRoles.Add(
                    new
                    {
                        order = order++,
                        tag = name,
                        role = isAnimation ? "Studio" : "Production",
                        thumb,
                    }
                );
        }

        return [.. finalRoles];
    }

    /// <summary>Extracts director, producer, and writer tag arrays for a media item in a single pass over <see cref="IWithCastAndCrew.Crew"/>.</summary>
    /// <param name="item">Item with cast/crew data.</param>
    /// <param name="metadataService">Optional metadata service used to pre-warm cross-series deduplication.</param>
    /// <returns>A tuple containing formatted tag arrays for directors, producers, and writers.</returns>
    public static (object[] Directors, object[] Producers, object[] Writers) GetCrewByRole(IWithCastAndCrew item, IMetadataService? metadataService = null)
    {
        EnsureWarmed(metadataService);
        if (item.Crew is not { Count: > 0 } crewList)
            return ([], [], []);

        var (directors, producers, writers) = (new List<object>(), new List<object>(), new List<object>());
        var seenDirectors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenProducers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenWriters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (
            var group in crewList
                .Where(static crew => crew.RoleType is CrewRoleType.Director or CrewRoleType.Producer or CrewRoleType.SeriesComposer or CrewRoleType.SourceWork)
                .GroupBy(static crew => crew.RoleType)
        )
        {
            var (targetList, seenSet) = group.Key switch
            {
                CrewRoleType.Director => (directors, seenDirectors),
                CrewRoleType.Producer => (producers, seenProducers),
                _ => (writers, seenWriters),
            };

            foreach (var (role, priority, tmdbMatch, otherMatch) in OrderAndDeduplicateRoles(group, static crew => crew.Creator, static crew => crew.Source))
            {
                var creator = role.Creator!;
                if (TryResolveCreditTag(creator, priority, out string tag, out string normalizedKey, out bool isPerson) && seenSet.Add(normalizedKey))
                    targetList.Add(new { tag, thumb = ResolveCreditThumbUrl(creator, tmdbMatch, otherMatch, normalizedKey, isPerson, priority) });
            }
        }

        return ([.. directors], [.. producers], [.. writers]);
    }

    #endregion

    #region Studio Logic

    /// <summary>Assemble an array of <see cref="TagItem"/> objects representing the series' studios, utilizing Shoko's native cross-source merging.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="metadataService">The metadata service used to invoke cross-source merging.</param>
    /// <returns>An array of <see cref="TagItem"/> instances, one per distinct studio.</returns>
    public static TagItem[] GetStudioTags(ISeries series, IMetadataService metadataService)
    {
        EnsureWarmed(metadataService);

        if (series is not IShokoSeries { AnidbAnimeID: > 0 } shokoSeries || metadataService.GetMergedStudios(shokoSeries.AnidbAnimeID) is not { Count: > 0 } studios)
            return [];

        if (s_recordedSeriesIds.TryAdd(shokoSeries.LocalID, 0))
            RecordSeriesCredits(shokoSeries, null);

        return
        [
            .. studios
                .Where(static studio => !string.IsNullOrWhiteSpace(studio.Name) && !IsCreditBlacklisted(studio.Name))
                .Select(static studio => ResolvePreferredCreditName(studio.Name, false, GetSourcePriority(studio.ID.Source)))
                .Where(static name => !string.IsNullOrWhiteSpace(name))
                .DistinctBy(NormalizeCreditKey)
                .Select(static name => new TagItem { Tag = name }),
        ];
    }

    #endregion

    #region Internal Helpers

    /// <summary>Thread-local accumulation state used during parallel credit cache warming.</summary>
    private sealed class WarmThreadState
    {
        /// <summary>Memoized normalization results per raw credit name.</summary>
        public readonly Dictionary<string, (string Trimmed, string NormalizedKey, bool Skip)> ResolveCache = new(StringComparer.Ordinal);

        /// <summary>Observed series counts per credit variant tuple.</summary>
        public readonly Dictionary<(bool IsPerson, int Priority, string NormalizedKey, string Trimmed), int> Counts = [];

        /// <summary>Best-priority variant observed per credit key within the current series.</summary>
        public readonly Dictionary<(bool IsPerson, string NormalizedKey), (int Priority, string Trimmed)> BestInSeries = [];
    }

    /// <summary>Validates and resolves a creator's globally preferred credit display tag and normalized comparison key.</summary>
    /// <param name="creator">The creator metadata entity.</param>
    /// <param name="priority">Source priority (1 = AniDB, 2 = TMDB, 3 = other).</param>
    /// <param name="tag">Outputs the resolved display tag when valid.</param>
    /// <param name="normalizedKey">Outputs the normalized comparison key.</param>
    /// <param name="isPerson">Outputs whether the creator represents an individual person.</param>
    /// <returns><c>true</c> if the creator resolves to a non-blacklisted credit tag; otherwise, <c>false</c>.</returns>
    private static bool TryResolveCreditTag(ICreator creator, int priority, out string tag, out string normalizedKey, out bool isPerson)
    {
        isPerson = creator.Type == CreatorType.Person;
        tag = string.Empty;
        normalizedKey = string.Empty;
        string? rawName = creator.Title;
        if (string.IsNullOrWhiteSpace(rawName) || IsCreditBlacklisted(rawName))
            return false;

        tag = ResolvePreferredCreditName(rawName, isPerson, priority);
        normalizedKey = NormalizeCreditKey(tag);
        return normalizedKey.Length > 0 && !IsCreditBlacklisted(tag);
    }

    /// <summary>Resolves the base ISO 639-1 original language code across series, movies, episodes, and linked sources.</summary>
    /// <param name="item">The title-bearing metadata entity, or <c>null</c>.</param>
    /// <returns>The lowercase base language code, or <c>null</c> if unknown.</returns>
    private static string? ResolveOriginalLanguageCode(IWithTitles? item)
    {
        if (item == null)
            return null;

        string? code = item.OriginalLanguageCode ?? (item as IShokoSeries)?.AnidbAnime?.OriginalLanguageCode ?? (item as IEpisode)?.Series?.OriginalLanguageCode;
        if (string.IsNullOrWhiteSpace(code) && item is IShokoSeries shokoSeries && MetadataSource.TryGet("anilist", out var anilistSource))
            code = shokoSeries.GetLinkedSeries(anilistSource).FirstOrDefault()?.OriginalLanguageCode;

        if (string.IsNullOrWhiteSpace(code))
            return null;

        string trimmed = code.Trim();
        int dashIndex = trimmed.IndexOf('-');
        string normalized = (dashIndex > 0 ? trimmed[..dashIndex] : trimmed).ToLowerInvariant();
        return normalized is "unk" or "und" or "none" or "xx" ? null : normalized;
    }

    /// <summary>Determines whether a cast role belongs to a non-original-language dub, resolving the item's original language lazily only when needed.</summary>
    /// <param name="cast">The cast role metadata.</param>
    /// <param name="item">The parent title-bearing metadata entity.</param>
    /// <param name="originalLanguageCode">Cached resolved original language code.</param>
    /// <param name="originalLanguageResolved">Tracks whether <paramref name="originalLanguageCode"/> has already been evaluated.</param>
    /// <returns><c>true</c> if the cast entry is a dub role; otherwise, <c>false</c>.</returns>
    private static bool IsDubCast(ICast cast, IWithTitles? item, ref string? originalLanguageCode, ref bool originalLanguageResolved)
    {
        if (cast.Source == MetadataSource.AniDB || cast.Source == MetadataSource.TMDB || cast.Language is TitleLanguage.None or TitleLanguage.Unknown)
            return false;

        if (!originalLanguageResolved)
        {
            originalLanguageCode = ResolveOriginalLanguageCode(item);
            originalLanguageResolved = true;
        }

        string castCode = cast.Language.GetSpokenLanguage().GetLanguageAndCountryCode().languageCode;
        if (string.IsNullOrWhiteSpace(castCode) || castCode.Equals("unk", StringComparison.OrdinalIgnoreCase) || castCode.Equals("none", StringComparison.OrdinalIgnoreCase))
            return false;

        int dashIndex = castCode.IndexOf('-');
        if (dashIndex > 0)
            castCode = castCode[..dashIndex];

        string expectedCode = !string.IsNullOrWhiteSpace(originalLanguageCode) ? originalLanguageCode : "ja";
        return !castCode.Equals(expectedCode, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns the deduplication priority for a metadata source (1 = AniDB, 2 = TMDB, 3 = other sources).</summary>
    /// <param name="source">The metadata source.</param>
    /// <returns>The source priority value.</returns>
    private static int GetSourcePriority(MetadataSource source) =>
        source == MetadataSource.AniDB ? 1
        : source == MetadataSource.TMDB ? 2
        : 3;

    /// <summary>Orders and deduplicates cast or crew entries across AniDB, TMDB, and secondary sources while attaching matched secondary creators for portrait resolution.</summary>
    /// <typeparam name="T">The role metadata type.</typeparam>
    /// <param name="roles">The raw role entries for a single role group.</param>
    /// <param name="getCreator">Accessor returning the creator metadata for a role entry.</param>
    /// <param name="getSource">Accessor returning the metadata source for a role entry.</param>
    /// <returns>Deduplicated role entries paired with source priority and matched secondary creators.</returns>
    private static IEnumerable<(T Role, int Priority, ICreator? TmdbMatch, ICreator? OtherMatch)> OrderAndDeduplicateRoles<T>(
        IEnumerable<T> roles,
        Func<T, ICreator?> getCreator,
        Func<T, MetadataSource> getSource
    )
        where T : class
    {
        var byPriority = roles
            .Where(role => getCreator(role) != null)
            .GroupBy(role => GetSourcePriority(getSource(role)))
            .OrderBy(group => group.Key)
            .Select(group => (Priority: group.Key, Roles: group.ToList()))
            .ToList();
        if (byPriority.Count == 0)
            yield break;

        var tmdbRoles = byPriority.Where(entry => entry.Priority == 2).SelectMany(entry => entry.Roles).ToList();
        var otherRoles = byPriority.Where(entry => entry.Priority > 2).SelectMany(entry => entry.Roles).ToList();
        var tmdbIndex = tmdbRoles.Count > 0 ? new RoleIndex<T>(tmdbRoles, getCreator) : null;
        var otherIndex = otherRoles.Count > 0 ? new RoleIndex<T>(otherRoles, getCreator) : null;
        var matchedSecondary = new HashSet<T>();

        foreach (var (priority, priorityRoles) in byPriority)
        foreach (var role in priorityRoles)
        {
            if (priority > 1 && matchedSecondary.Contains(role))
                continue;

            var creator = getCreator(role)!;
            ICreator? tmdbMatch = null;
            if (priority < 2 && tmdbIndex?.FindMatch(creator, creator.Title) is { } matchedTmdb)
            {
                matchedSecondary.Add(matchedTmdb);
                tmdbMatch = getCreator(matchedTmdb);
            }

            ICreator? otherMatch = null;
            if (priority <= 2 && otherIndex?.FindMatch(creator, creator.Title) is { } matchedOther)
            {
                matchedSecondary.Add(matchedOther);
                otherMatch = getCreator(matchedOther);
            }

            yield return (role, priority, tmdbMatch, otherMatch);
        }
    }

    /// <summary>High-performance lookup index for matching AniDB cast and crew against secondary-source records.</summary>
    private sealed class RoleIndex<T>
        where T : class
    {
        /// <summary>Lookup index matching exact creator original titles without whitespace.</summary>
        private readonly Dictionary<string, T> _exactOriginal = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Lookup index matching creator alternative titles without whitespace.</summary>
        private readonly Dictionary<string, T> _altOriginal = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Lookup index matching creator primary and flipped names.</summary>
        private readonly Dictionary<string, T> _names = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Lookup index matching creator alternative names and their flipped variants.</summary>
        private readonly Dictionary<string, T> _altNames = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Removes ASCII spaces for matching unspaced original-script creator names.</summary>
        /// <param name="text">The raw creator name.</param>
        /// <returns>The name without spaces.</returns>
        private static string StripSpaces(string text) => text.Contains(' ') ? text.Replace(" ", "", StringComparison.Ordinal) : text;

        /// <summary>Indexes both <paramref name="value"/> and its flipped two-word variant into <paramref name="target"/>.</summary>
        /// <param name="target">Target lookup dictionary.</param>
        /// <param name="value">Primary name or alias.</param>
        /// <param name="item">Associated role entry.</param>
        private static void AddWithFlipped(Dictionary<string, T> target, string value, T item)
        {
            target.TryAdd(value, item);
            if (GetFlippedName(value) is { } flipped)
                target.TryAdd(flipped, item);
        }

        /// <summary>Initializes a new lookup index by indexing all provided role entries.</summary>
        /// <remarks>
        ///   - Indexes each creator's <c>OriginalTitle</c> without spaces, primary/flipped <c>Title</c>, and alternative <c>Titles</c> (both whitespace-stripped and with flipped variants).
        /// </remarks>
        /// <param name="items">Collection of role entries to index.</param>
        /// <param name="getCreator">Accessor function to retrieve the creator from a role entry.</param>
        public RoleIndex(IEnumerable<T> items, Func<T, ICreator?> getCreator)
        {
            foreach (var item in items)
            {
                if (getCreator(item) is not { } creator)
                    continue;

                if (creator.OriginalTitle?.Value is { Length: > 0 } originalTitle)
                    _exactOriginal.TryAdd(StripSpaces(originalTitle), item);

                if (!string.IsNullOrEmpty(creator.Title))
                    AddWithFlipped(_names, creator.Title, item);

                foreach (var title in creator.Titles ?? [])
                {
                    if (string.IsNullOrWhiteSpace(title.Value))
                        continue;

                    string alias = title.Value.Trim();
                    _altOriginal.TryAdd(StripSpaces(alias), item);
                    AddWithFlipped(_altNames, alias, item);
                }
            }
        }

        /// <summary>Finds the best matching secondary-source role entry for a given AniDB creator and name.</summary>
        /// <remarks>
        ///   Matching priority order:
        ///   1. <c>OriginalTitle</c> against secondary <c>OriginalTitle</c> (whitespace stripped)
        ///   2. <c>OriginalTitle</c> against secondary alternative <c>Titles</c> (whitespace stripped)
        ///   3. Romanised <c>Title</c> against secondary <c>Title</c>
        ///   4. Flipped romanised <c>Title</c> against secondary <c>Title</c>
        ///   5. Romanised <c>Title</c> against secondary alternative <c>Titles</c>
        ///   6. Flipped romanised <c>Title</c> against secondary alternative <c>Titles</c> (and their flipped variants)
        /// </remarks>
        /// <param name="anidbCreator">The AniDB creator entity.</param>
        /// <param name="anidbName">The fallback AniDB creator or character name.</param>
        /// <returns>The matching role entry, or <c>null</c> if no match is found.</returns>
        public T? FindMatch(ICreator anidbCreator, string anidbName)
        {
            string? originalNoSpace = anidbCreator.OriginalTitle?.Value is { Length: > 0 } originalName ? StripSpaces(originalName) : null;
            string name = anidbCreator.Title ?? anidbName;
            string? flippedName = GetFlippedName(name);

            return !string.IsNullOrEmpty(originalNoSpace) && _exactOriginal.TryGetValue(originalNoSpace, out var exactOriginalMatch) ? exactOriginalMatch
                : !string.IsNullOrEmpty(originalNoSpace) && _altOriginal.TryGetValue(originalNoSpace, out var altOriginalMatch) ? altOriginalMatch
                : !string.IsNullOrEmpty(name) && _names.TryGetValue(name, out var nameMatch) ? nameMatch
                : flippedName != null && _names.TryGetValue(flippedName, out var flippedNameMatch) ? flippedNameMatch
                : !string.IsNullOrEmpty(name) && _altNames.TryGetValue(name, out var altNameMatch) ? altNameMatch
                : flippedName != null && _altNames.TryGetValue(flippedName, out var altFlippedMatch) ? altFlippedMatch
                : null;
        }
    }

    /// <summary>Returns a flipped <c>"Last First"</c> / <c>"First Last"</c> variant for two-word creator names to bridge AniDB and TMDB/AniList naming order.</summary>
    /// <param name="name">The creator name to flip.</param>
    /// <returns>The flipped name string if the input has exactly two space-separated words; otherwise, <c>null</c>.</returns>
    private static string? GetFlippedName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: 2 } parts ? $"{parts[1]} {parts[0]}" : null;

    /// <summary>Resolves the preferred portrait or studio logo URL for a cast or crew credit.</summary>
    /// <param name="creator">Primary creator metadata.</param>
    /// <param name="tmdbMatch">Optional matched TMDB creator for image preference overrides.</param>
    /// <param name="otherMatch">Optional matched secondary creator (e.g. AniList) used when primary lacks a portrait.</param>
    /// <param name="normalizedKey">Pre-normalized credit lookup key.</param>
    /// <param name="isPerson">Whether the credit represents an individual person rather than a company.</param>
    /// <param name="priority">Source priority (1 = AniDB, 2 = TMDB, 3 = other sources).</param>
    /// <returns>The resolved thumbnail URL, or <c>null</c> if unavailable.</returns>
    private static string? ResolveCreditThumbUrl(ICreator creator, ICreator? tmdbMatch, ICreator? otherMatch, string normalizedKey, bool isPerson, int priority)
    {
        if (priority == 1 && Settings.TmdbCastImages && !isPerson && s_globalStudioThumbs.TryGetValue(normalizedKey, out var cachedLogo))
            return cachedLogo;

        var thumbImage = priority < 2 && Settings.TmdbCastImages && tmdbMatch?.PrimaryImage is { } tmdbImage ? tmdbImage : (creator.PrimaryImage ?? tmdbMatch?.PrimaryImage ?? otherMatch?.PrimaryImage);
        return thumbImage != null ? ImageHelper.GetImageUrl(thumbImage, forceRemote: true) : null;
    }

    /// <summary>Strips known TMDB department prefixes (e.g., <c>"Directing: "</c>) from crew role strings.</summary>
    /// <param name="role">The raw crew role string.</param>
    /// <returns>The cleaned role string.</returns>
    private static string CleanCrewRole(string? role)
    {
        if (string.IsNullOrWhiteSpace(role))
            return string.Empty;

        int colonIndex = role.IndexOf(':');
        return colonIndex > 0 && s_tmdbDepartments.Contains(role[..colonIndex].Trim()) ? role[(colonIndex + 1)..].Trim() : role.Trim();
    }

    #endregion
}
