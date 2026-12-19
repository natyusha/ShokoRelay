using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Shoko.Abstractions.Extensions;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.Text.Options;

namespace ShokoRelay.Helpers;

/// <summary>Provides a centralized collection of text processing utilities including Regex-based cleaning, language-based title resolution, and summary sanitization.</summary>
public static partial class TextHelper
{
    #region Compiled Regex

    /// <summary>Regex for isolating common prefixes from series titles.</summary>
    [GeneratedRegex(@"^(Gekijou ?(?:ban(?: 3D)?|Tanpen|Remix Ban|Henshuuban|Soushuuhen)|Eiga|OVA) (.*$)")]
    private static partial Regex SeriesPrefixRegex();

    /// <summary>Regex for removing redundant movie descriptors from titles.</summary>
    [GeneratedRegex(@"(:? The)?( Movie| Motion Picture)", RegexOptions.IgnoreCase)]
    internal static partial Regex MovieDescriptorRegex();

    /// <summary>Regex for identifying default or ambiguous episode titles.</summary>
    [GeneratedRegex(@"^(Episode|Volume|Special|Short|(Short )?Movie) [S0]?[1-9][0-9]*$")]
    internal static partial Regex DefaultTitleRegex();

    /// <summary>Regex for isolating and removing source notes from summaries.</summary>
    [GeneratedRegex(@"^\(?\b((Modified )?Sour?ces?|Note( [1-9])?|Summ?ary|From|See Also):(?!$| a daikon)([^\r\n]+|$)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex SourceNoteSummaryRegex();

    /// <summary>Regex for isolating and removing list indicators from summaries.</summary>
    [GeneratedRegex(@"^(\*|[\u2014~-] (adapted|source|description|summary|translated|written):?) ([^\r\n]+|$)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex ListIndicatorRegex();

    /// <summary>Regex for cleaning up AniDB links in summaries.</summary>
    [GeneratedRegex(@"(?:http:\/\/anidb\.net\/(?:ch|co|cr|[feast]|(?:character|creator|file|episode|anime|tag)\/)(?:\d+)) \[([^\]]+)]")]
    private static partial Regex AniDBLinkRegex();

    /// <summary>Regex for stripping broken BBCode italic tags from specific AniDB summaries.</summary>
    [GeneratedRegex(@"\[i\](?!""The Sasami|""Stellar|In the distant| occurred in)(.*?)\[\/i\]", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BbCodeItalicBugRegex();

    /// <summary>Regex for removing solitary BBCode italic tags.</summary>
    [GeneratedRegex(@"\[\/?i\]", RegexOptions.IgnoreCase)]
    private static partial Regex BbCodeSolitaryRegex();

    /// <summary>Regex for condensing multiple newlines into a single line break.</summary>
    [GeneratedRegex(@"(?:\r?\n[^\S\r\n]*){2,}")]
    private static partial Regex CondenseLinesRegex();

    /// <summary>Regex for condensing multiple horizontal spaces into a single space while preserving line breaks.</summary>
    [GeneratedRegex(@"[^\S\r\n]{2,}")]
    private static partial Regex CondenseSpacesRegex();

    /// <summary>Regex for decoding Unicode escape sequences.</summary>
    [GeneratedRegex(@"\\u([0-9a-fA-F]{4})")]
    private static partial Regex UnicodeEscapeRegex();

    /// <summary>Regex for parsing custom episode coordinate assignments from VFS override entries.</summary>
    [GeneratedRegex(@"^(?:([CSTPO])?(?:(\d+)(?:-(\d+|\*))?|\*))?[S](\d+)(?:[E](\d+))?$", RegexOptions.IgnoreCase)]
    public static partial Regex CustomCoordRegex();

    /// <summary>Regex validating host headers extracted from proxy forwarding headers.</summary>
    [GeneratedRegex(@"^[a-zA-Z0-9.\-_]+(:\d+)?$|^\[[a-fA-F0-9:]+\](:\d+)?$")]
    public static partial Regex ForwardedHostRegex();

    /// <summary>Regex matching valid Shoko theme identifiers.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]*$")]
    public static partial Regex ThemeIdRegex();

    /// <summary>Regex matching CSS block comments, quoted strings, or top-level semicolons.</summary>
    [GeneratedRegex(@"/\*[\s\S]*?\*/|""(?:\\[\s\S]|[^""\\])*""|'(?:\\[\s\S]|[^'\\])*'|(?<semi>;)")]
    internal static partial Regex CssTopLevelSemicolonRegex();

    /// <summary>Regex matching <c>{{ConstantName}}</c> placeholders in dashboard HTML templates.</summary>
    [GeneratedRegex(@"\{\{\s?(?<name>[A-Za-z0-9_]+)\s?\}\}")]
    public static partial Regex TemplatePlaceholderRegex();

    #endregion

    #region General Text Helpers

    /// <summary>Zero-width space character used to bypass Plex title stripping.</summary>
    public const string ZeroWidthSpace = "\u200B";

    /// <summary>Hair space character used to bypass Plex title stripping and force Openings before Endings.</summary>
    public const string HairSpace = "\u200A";

    /// <summary>Replace runs of two or more whitespace characters with a single space.</summary>
    /// <param name="inputText">The string to process.</param>
    /// <returns>The condensed string.</returns>
    public static string CondenseSpaces(string inputText) => CondenseSpacesRegex().Replace(inputText, " ");

    /// <summary>Normalizes text into a lowercase ASCII alphanumeric key by decomposing Unicode characters and stripping diacritics, whitespace, and punctuation.</summary>
    /// <param name="text">The raw input text.</param>
    /// <returns>The normalized lowercase alphanumeric key.</returns>
    public static string NormalizeAlphanumericKey(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var decomposed = text.Normalize(NormalizationForm.FormD);
        var keyBuilder = new StringBuilder(decomposed.Length);
        foreach (char character in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(character))
                keyBuilder.Append(char.ToLowerInvariant(character));

        return keyBuilder.ToString();
    }

    /// <summary>Replace literal commas with the unicode escape \u002C.</summary>
    /// <param name="value">The string to escape.</param>
    /// <returns>A CSV-safe string.</returns>
    public static string EscapeCsvCommas(string value) => value?.Replace(",", "\\u002C") ?? string.Empty;

    /// <summary>Decode \uXXXX escape sequences back into their actual Unicode characters.</summary>
    /// <param name="value">The string containing escape sequences.</param>
    /// <returns>A decoded string.</returns>
    public static string UnescapeUnicode(string value) =>
        string.IsNullOrEmpty(value) || !value.Contains(@"\u", StringComparison.Ordinal)
            ? value
            : UnicodeEscapeRegex().Replace(value, static match => ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString());

    /// <summary>Splits a CSV line on commas.</summary>
    /// <param name="line">The raw CSV line.</param>
    /// <returns>An array of fields.</returns>
    public static string[] SplitCsvLine(string line) => line?.Split(',') ?? [];

    /// <summary>Parses CSV lines from a reader stream into blacklist and merge mappings using a key normalization function.</summary>
    /// <param name="reader">The text reader stream containing the CSV content.</param>
    /// <param name="normalizeKey">Function used to generate normalized lookup keys.</param>
    /// <returns>A tuple containing blacklisted keys, merge mappings, and mentioned keys.</returns>
    public static (HashSet<string> Blacklist, Dictionary<string, string> Merges, HashSet<string> MergeMentioned) ParseOverrides(TextReader reader, Func<string, string> normalizeKey)
    {
        var blacklist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merges = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mergeMentioned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            int commentIndex = line.IndexOf("##", StringComparison.Ordinal);
            var trimmed = (commentIndex >= 0 ? line[..commentIndex] : line).Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;

            if (trimmed.StartsWith(';'))
            {
                var parts = SplitCsvLine(trimmed.TrimStart(';'));
                foreach (var part in parts)
                {
                    var item = UnescapeUnicode(part.Trim());
                    if (normalizeKey(item) is { Length: > 0 } normKey)
                        blacklist.Add(normKey);
                }
            }
            else
            {
                var parts = SplitCsvLine(trimmed);
                if (parts.Length < 2)
                    continue;

                var target = UnescapeUnicode(parts[0].Trim());
                if (string.IsNullOrWhiteSpace(target))
                    continue;

                var normalizedTarget = normalizeKey(target);
                if (normalizedTarget.Length > 0)
                    mergeMentioned.Add(normalizedTarget);

                for (int partIndex = 1; partIndex < parts.Length; partIndex++)
                {
                    var source = UnescapeUnicode(parts[partIndex].Trim());
                    if (normalizeKey(source) is { Length: > 0 } normSource)
                    {
                        merges[normSource] = target;
                        mergeMentioned.Add(normSource);
                    }
                }
            }
        }

        return (blacklist, merges, mergeMentioned);
    }

    /// <summary>Loads default blacklist and merge mappings from an embedded assembly CSV resource.</summary>
    /// <param name="fileNameSuffix">The resource filename suffix to locate (e.g. <c>default_tag_overrides.csv</c>).</param>
    /// <param name="normalizeKey">Function used to generate normalized lookup keys.</param>
    /// <returns>A tuple containing default blacklisted keys, merge dictionary, and mentioned key set.</returns>
    public static (HashSet<string> Blacklist, Dictionary<string, string> Merges, HashSet<string> MergeMentioned) LoadEmbeddedOverrides(string fileNameSuffix, Func<string, string> normalizeKey)
    {
        try
        {
            var assembly = typeof(TextHelper).Assembly;
            if (
                assembly.GetManifestResourceNames().FirstOrDefault(resourceName => resourceName.EndsWith(fileNameSuffix, StringComparison.OrdinalIgnoreCase)) is { } resourceName
                && assembly.GetManifestResourceStream(resourceName) is { } stream
            )
                using (stream)
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    return ParseOverrides(reader, normalizeKey);
        }
        catch { }

        return (new HashSet<string>(StringComparer.OrdinalIgnoreCase), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    #endregion

    #region Metadata Resolution

    /// <summary>Set of ambiguous AniDB episode titles that should be overridden by the series title.</summary>
    private static readonly FrozenSet<string> s_ambiguousTitles = new[] { "Complete Movie", "Music Video", "OAD", "OVA", "Short Movie", "Special", "TV Special", "Web" }.ToFrozenSet(
        StringComparer.OrdinalIgnoreCase
    );

    /// <summary>Determines whether a raw episode title matches the set of ambiguous AniDB release descriptors.</summary>
    /// <param name="title">The episode title to evaluate.</param>
    /// <returns><c>true</c> if the title is considered ambiguous; otherwise, <c>false</c>.</returns>
    internal static bool IsAmbiguousTitle(string title) => s_ambiguousTitles.Contains(title);

    /// <summary>Return an item's title according to preferred language codes, excluding short titles and respecting Shoko's source priorities.</summary>
    /// <param name="item">Object that exposes a Titles collection.</param>
    /// <param name="languageSetting">Comma-separated preferred language codes.</param>
    /// <param name="getFallbackItem">Optional lazy fallback item (such as a linked TMDB movie) evaluated per language before defaulting to Shoko's preferred title.</param>
    /// <returns>The best matching title string.</returns>
    public static string GetTitleByLanguage(IWithTitles item, string languageSetting, Func<IWithTitles?>? getFallbackItem = null)
    {
        static string FallbackPreferred(IWithTitles primary, IWithTitles? secondary) => primary.PreferredTitle?.Value is { Length: > 0 } primaryValue ? primaryValue : (secondary?.PreferredTitle?.Value ?? "");

        IWithTitles? resolvedFallback = null;
        bool fallbackResolved = false;
        IWithTitles? GetFallback()
        {
            if (!fallbackResolved)
            {
                resolvedFallback = getFallbackItem?.Invoke();
                fallbackResolved = true;
            }
            return resolvedFallback;
        }

        if (string.IsNullOrWhiteSpace(languageSetting))
            return FallbackPreferred(item, GetFallback());

        List<ITitle>? titles = null;
        TitleSelection? baseSelection = null;
        List<ITitle>? fallbackTitles = null;
        TitleSelection? fallbackSelection = null;

        foreach (var language in languageSetting.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (language.Equals("shoko", StringComparison.OrdinalIgnoreCase))
                return FallbackPreferred(item, GetFallback());

            if (TryMatchTitleByLanguage(item, language, ref titles, ref baseSelection) is { Length: > 0 } matchedTitle)
                return matchedTitle;

            if (GetFallback() is { } fallback && TryMatchTitleByLanguage(fallback, language, ref fallbackTitles, ref fallbackSelection) is { Length: > 0 } fallbackTitle)
                return fallbackTitle;
        }

        return FallbackPreferred(item, GetFallback());
    }

    /// <summary>Attempts to resolve an item's title for a single language token without falling back to the default preferred title.</summary>
    /// <param name="item">Object that exposes a Titles collection.</param>
    /// <param name="language">The single language code to evaluate.</param>
    /// <param name="titles">Cached filtered title collection for the item.</param>
    /// <param name="baseSelection">Cached base title selection for the item's entity type.</param>
    /// <returns>The matched title value, or <c>null</c> if no match was found.</returns>
    private static string? TryMatchTitleByLanguage(IWithTitles item, string language, ref List<ITitle>? titles, ref TitleSelection? baseSelection)
    {
        titles ??= [.. item.Titles.Where(static title => title.Type is not (TitleType.Short or TitleType.Sort))];

        if (TextManager != null && language.TryGetTitleLanguage(out var targetLanguage))
        {
            if (
                targetLanguage != TitleLanguage.Main
                && titles.FirstOrDefault(title => title.IsEnabled && title.Preference == TextPreference.Language && title.Language == targetLanguage && !string.IsNullOrEmpty(title.Value))
                    is { } languagePreference
            )
                return languagePreference.Value;

            baseSelection ??= TextManager.GetTitleSelection(
                item switch
                {
                    IEpisode => MetadataEntityType.Episode,
                    ISeason => MetadataEntityType.Season,
                    IMovie => MetadataEntityType.Movie,
                    _ => MetadataEntityType.Series,
                }
            );

            var steps = baseSelection
                .Steps.GroupBy(step => step.Source)
                .Select(group => new TitleSelectionStep
                {
                    Source = group.Key,
                    Language = targetLanguage,
                    AllowSynonyms = group.Any(step => step.AllowSynonyms),
                })
                .ToList();

            if (item is IMetadata metadataEntry && metadataEntry.Source != MetadataSource.Shoko && steps.All(step => step.Source != metadataEntry.Source && step.Source != null))
                steps.Add(
                    new TitleSelectionStep
                    {
                        Source = metadataEntry.Source,
                        Language = targetLanguage,
                        AllowSynonyms = true,
                    }
                );

            if (steps.Count == 0)
                steps.Add(
                    new TitleSelectionStep
                    {
                        Source = null,
                        Language = targetLanguage,
                        AllowSynonyms = true,
                    }
                );

            var selection = new TitleSelection
            {
                Steps = steps,
                RankGenericTitlesLast = baseSelection.RankGenericTitlesLast,
                UsePreferences = false,
            };

            if (TextManager.ChooseTitle(titles, selection) is { Value.Length: > 0 } chosen)
                return chosen.Value;
        }
        else
        {
            var match = titles
                .OrderBy(title =>
                    title.Type switch
                    {
                        TitleType.Main => 1,
                        TitleType.Official => 2,
                        TitleType.Synonym => 3,
                        _ => 4,
                    }
                )
                .FirstOrDefault(title => title.LanguageCode.Equals(language, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(title.Value));
            if (match != null)
                return match.Value;
        }

        return null;
    }

    /// <summary>Resolves the primary series for a Shoko group without throwing if the group contains no series.</summary>
    /// <param name="group">The Shoko group.</param>
    /// <returns>The resolved primary <see cref="IShokoSeries"/>, or <c>null</c> if unavailable.</returns>
    public static IShokoSeries? ResolvePrimarySeries(IShokoGroup? group) => (group is { AllSeries.Count: > 0 } ? group.MainSeries : null) ?? group?.Series?.FirstOrDefault();

    /// <summary>Resolves the display title for a Shoko group collection according to <see cref="RelayConfig.CollectionTitleLanguage"/>, using the group's primary series when non-SHOKO languages are configured.</summary>
    /// <param name="group">The Shoko group.</param>
    /// <param name="primarySeries">Optional pre-resolved primary series of the group.</param>
    /// <returns>The resolved collection title, or <c>null</c> if unavailable.</returns>
    public static string? ResolveCollectionTitle(IShokoGroup group, ISeries? primarySeries = null)
    {
        List<ITitle>? titles = null;
        TitleSelection? baseSelection = null;
        List<ITitle>? movieTitles = null;
        TitleSelection? movieSelection = null;
        return ResolveCollectionText(
            group,
            primarySeries,
            !string.IsNullOrWhiteSpace(group.PreferredTitle?.Value) ? group.PreferredTitle.Value : null,
            Settings.CollectionTitleLanguage,
            (series, language) =>
                TryMatchTitleByLanguage(series, language, ref titles, ref baseSelection)
                ?? (
                    (series as IShokoSeries)?.GetLinkedMovies(MetadataSource.TMDB).FirstOrDefault() is { } linkedMovie
                        ? TryMatchTitleByLanguage(linkedMovie, language, ref movieTitles, ref movieSelection)
                        : null
                ),
            series => series.PreferredTitle?.Value
        );
    }

    /// <summary>Resolves a collection display title for a Shoko group with fallbacks to its preferred and default titles.</summary>
    /// <param name="group">The Shoko group metadata.</param>
    /// <returns>The resolved group title, or <c>null</c> if none is available.</returns>
    public static string? ResolveCollectionTitleFallback(IShokoGroup? group) => group == null ? null : ResolveCollectionTitle(group) ?? group.PreferredTitle?.Value ?? group.DefaultTitle?.Value;

    /// <summary>Formats a title using Shoko WebUI sorting rules (stripping leading articles and punctuation, folding Latin accents, and prefixing non-A-Z starts with <c>#</c>).</summary>
    /// <param name="title">The display title to convert into a sortable string.</param>
    /// <returns>The formatted sort title string.</returns>
    public static string FormatShokoSortTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;

        string working = title.Trim();
        while (working.Length > 0)
        {
            int letterOrDigitIndex = 0;
            while (letterOrDigitIndex < working.Length && !char.IsLetterOrDigit(working[letterOrDigitIndex]))
                letterOrDigitIndex++;

            if (letterOrDigitIndex > 0)
            {
                working = working[letterOrDigitIndex..].TrimStart();
                continue;
            }

            int articleLength =
                working.StartsWith("The ", StringComparison.OrdinalIgnoreCase) ? 4
                : working.StartsWith("An ", StringComparison.OrdinalIgnoreCase) ? 3
                : working.StartsWith("A ", StringComparison.OrdinalIgnoreCase) ? 2
                : 0;
            if (articleLength > 0)
            {
                working = working[articleLength..].TrimStart();
                continue;
            }

            break;
        }

        if (working.Length == 0)
            return $"#{title.Trim()}";

        // Fold diacritics on Latin characters only so non-Latin scripts preserve their combining marks
        var foldedBuilder = new StringBuilder(working.Length);
        bool previousWasLatin = false;
        foreach (char character in working.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark && previousWasLatin)
                continue;

            foldedBuilder.Append(character);
            previousWasLatin = character is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');
        }

        string folded = foldedBuilder.ToString().Normalize(NormalizationForm.FormC).Trim();
        return folded.Length == 0 ? $"#{title.Trim()}"
            : char.IsAsciiLetter(folded[0]) ? folded
            : $"#{folded}";
    }

    /// <summary>Formats an NFO collection title override as a Plex sort title using <see cref="RelayConfig.UseShokoSortTitles"/>.</summary>
    /// <param name="nfoTitle">The NFO title override, or <c>null</c>.</param>
    /// <returns>The formatted sort title, or <c>null</c> when no override title is set.</returns>
    public static string? FormatNfoSortTitle(string? nfoTitle) => !string.IsNullOrWhiteSpace(nfoTitle) ? (Settings.UseShokoSortTitles ? FormatShokoSortTitle(nfoTitle) : nfoTitle) : null;

    /// <summary>Returns an explicitly stored (non-synthesized) Shoko sort title for <paramref name="item"/> when present.</summary>
    /// <param name="item">The metadata entry to inspect.</param>
    /// <returns>The trimmed manual sort title, or <c>null</c> if none is configured.</returns>
    public static string? GetManualSortTitle(IWithTitles? item)
    {
        if (item == null)
            return null;

        var sortTitle = TextManager != null ? TextManager.GetSortTitle(item) : item.SortTitle;
        return !sortTitle.IsSynthesized && !string.IsNullOrWhiteSpace(sortTitle.Value) ? sortTitle.Value.Trim() : null;
    }

    /// <summary>Appends an optional alternate title for Plex searchability when distinct from both the display title and resolved base sort title.</summary>
    /// <param name="baseSortTitle">The resolved base sort title.</param>
    /// <param name="displayTitle">The visible display title.</param>
    /// <param name="altTitle">Optional alternate language title.</param>
    /// <returns>The combined Plex <c>titleSort</c> string.</returns>
    public static string AppendAltSortTitle(string baseSortTitle, string displayTitle, string? altTitle) =>
        string.IsNullOrWhiteSpace(altTitle) || string.Equals(baseSortTitle, altTitle, StringComparison.OrdinalIgnoreCase) || string.Equals(displayTitle, altTitle, StringComparison.OrdinalIgnoreCase)
            ? baseSortTitle
            : $"{baseSortTitle} – {altTitle}";

    /// <summary>Attempts to resolve an item's description for a single language token without falling back to the default preferred overview.</summary>
    /// <param name="item">Object that exposes an Overviews collection.</param>
    /// <param name="language">The single language code to evaluate.</param>
    /// <param name="overviews">Cached overview collection for the item.</param>
    /// <param name="baseSelection">Cached base overview selection from Shoko's text manager.</param>
    /// <returns>The matched overview value, or <c>null</c> if no match was found.</returns>
    private static string? TryMatchDescriptionByLanguage(IWithOverviews item, string language, ref IReadOnlyList<IText>? overviews, ref OverviewSelection? baseSelection)
    {
        overviews ??= item.Overviews;

        if (TextManager != null && language.TryGetTitleLanguage(out var targetLanguage))
        {
            if (
                overviews.FirstOrDefault(overview => overview.IsEnabled && overview.Preference == TextPreference.Language && overview.Language == targetLanguage && !string.IsNullOrEmpty(overview.Value)) is
                { } languagePreference
            )
                return languagePreference.Value;

            baseSelection ??= TextManager.GetOverviewSelection();

            var steps = baseSelection.Steps.Select(step => step.Source).Distinct().Select(source => new OverviewSelectionStep { Source = source, Language = targetLanguage }).ToList();

            if (item is IMetadata metadataEntry && metadataEntry.Source != MetadataSource.Shoko && steps.All(step => step.Source != metadataEntry.Source && step.Source != null))
                steps.Add(new OverviewSelectionStep { Source = metadataEntry.Source, Language = targetLanguage });

            if (steps.Count == 0)
                steps.Add(new OverviewSelectionStep { Source = null, Language = targetLanguage });

            var selection = new OverviewSelection { Steps = steps, UsePreferences = false };

            if (TextManager.ChooseOverview(overviews, selection) is { Value.Length: > 0 } chosen)
                return chosen.Value;
        }
        else
        {
            var match = overviews.FirstOrDefault(overview => overview.LanguageCode.Equals(language, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(overview.Value));
            if (match != null)
                return match.Value;
        }

        return null;
    }

    /// <summary>Resolves and sanitizes a Shoko group description, prioritizing an explicit Shoko group description before falling back to the primary series.</summary>
    /// <param name="group">The Shoko group.</param>
    /// <param name="primarySeries">Optional pre-resolved primary series of the group.</param>
    /// <returns>The sanitized collection summary string.</returns>
    public static string ResolveCollectionDescription(IShokoGroup group, ISeries? primarySeries = null)
    {
        if (group.HasCustomOverview && !string.IsNullOrWhiteSpace(group.PreferredOverview?.Value))
        {
            string customSummary = SummarySanitizer(group.PreferredOverview.Value, Settings.SummaryMode);
            if (!string.IsNullOrWhiteSpace(customSummary))
                return customSummary;
        }

        var resolvedPrimary = primarySeries ?? ResolvePrimarySeries(group);
        if (resolvedPrimary == null)
            return string.Empty;

        var shokoPrimary = resolvedPrimary as IShokoSeries;
        var tmdbSeries = shokoPrimary?.GetLinkedSeries(MetadataSource.TMDB).FirstOrDefault();
        var tmdbMovie = shokoPrimary?.GetLinkedMovies(MetadataSource.TMDB).FirstOrDefault();
        return GetSanitizedDescription(resolvedPrimary, tmdbMovie, tmdbSeries);
    }

    /// <summary>Resolves the Plex <c>titleSort</c> for a collection, honouring manual Shoko sort titles, <see cref="RelayConfig.UseShokoSortTitles"/>, and inherited primary-series alternate titles.</summary>
    /// <param name="group">The Shoko group, or <c>null</c> for standalone multi-part movie collections.</param>
    /// <param name="primarySeries">The primary series associated with the collection.</param>
    /// <param name="collectionTitle">The resolved collection display title.</param>
    /// <param name="primaryAltTitle">Optional pre-resolved alternate title from the primary series.</param>
    /// <returns>The resolved Plex collection sort title string.</returns>
    public static string ResolveCollectionSortTitle(IShokoGroup? group, ISeries? primarySeries, string collectionTitle, string? primaryAltTitle = null)
    {
        bool inheritsPrimaryTitle = group == null || !group.HasCustomTitle;
        string? manualSort = GetManualSortTitle(group) ?? (inheritsPrimaryTitle ? GetManualSortTitle(primarySeries) : null);
        string baseSort = manualSort ?? (Settings.UseShokoSortTitles ? FormatShokoSortTitle(collectionTitle) : collectionTitle);

        string? altTitle = null;
        if (inheritsPrimaryTitle && primarySeries != null)
            altTitle = !string.IsNullOrWhiteSpace(primaryAltTitle) ? primaryAltTitle : ResolveFullSeriesTitles(primarySeries).OriginalTitle;

        return AppendAltSortTitle(baseSort, collectionTitle, altTitle);
    }

    /// <summary>Resolves a group-level text value by evaluating configured language priorities against the group's own text on <c>SHOKO</c> and its primary series for other languages.</summary>
    /// <param name="group">The Shoko group.</param>
    /// <param name="primarySeries">Optional pre-resolved primary series of the group.</param>
    /// <param name="groupText">The non-whitespace text configured on the group itself, if any.</param>
    /// <param name="languageSetting">Comma-separated preferred language codes.</param>
    /// <param name="tryMatch">Delegate matching a single language token against the primary series.</param>
    /// <param name="getFallback">Delegate retrieving the default preferred text from the primary series.</param>
    /// <returns>The resolved text, or <c>null</c> if unavailable.</returns>
    private static string? ResolveCollectionText(
        IShokoGroup group,
        ISeries? primarySeries,
        string? groupText,
        string languageSetting,
        Func<ISeries, string, string?> tryMatch,
        Func<ISeries, string?> getFallback
    )
    {
        if (string.IsNullOrWhiteSpace(languageSetting))
            return groupText;

        ISeries? resolvedPrimary = null;
        foreach (var language in languageSetting.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (language.Equals("shoko", StringComparison.OrdinalIgnoreCase))
            {
                if (groupText != null)
                    return groupText;
                continue;
            }

            resolvedPrimary ??= primarySeries ?? ResolvePrimarySeries(group);
            if (resolvedPrimary != null && tryMatch(resolvedPrimary, language) is { Length: > 0 } matched)
                return matched;
        }

        return groupText ?? ((resolvedPrimary ?? primarySeries ?? ResolvePrimarySeries(group)) is { } fallbackSeries ? getFallback(fallbackSeries) : null);
    }

    /// <summary>Resolves and sanitizes an item's description across optional fallback entities using Shoko's configured language priority and the active summary mode.</summary>
    /// <param name="item">Primary object that exposes an Overviews collection.</param>
    /// <param name="fallbacks">Optional fallback entities (such as parent series or linked TMDB entries) evaluated per language before defaulting to preferred overviews.</param>
    /// <returns>The cleanest available sanitized summary string.</returns>
    public static string GetSanitizedDescription(IWithOverviews? item, params IWithOverviews?[] fallbacks)
    {
        var candidates = new List<IWithOverviews>(1 + fallbacks.Length);
        if (item != null)
            candidates.Add(item);
        foreach (var fallback in fallbacks)
            if (fallback != null)
                candidates.Add(fallback);

        if (candidates.Count == 0)
            return "";

        string FirstSanitizedPreferred()
        {
            foreach (var candidate in candidates)
                if (SummarySanitizer(candidate.PreferredOverview?.Value, Settings.SummaryMode) is { Length: > 0 } sanitized)
                    return sanitized;
            return "";
        }

        string languageSetting = Settings.DescriptionLanguage;
        if (string.IsNullOrWhiteSpace(languageSetting))
            return FirstSanitizedPreferred();

        var overviews = new IReadOnlyList<IText>?[candidates.Count];
        var baseSelections = new OverviewSelection?[candidates.Count];

        foreach (var language in languageSetting.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (language.Equals("shoko", StringComparison.OrdinalIgnoreCase))
                return FirstSanitizedPreferred();

            for (int candidateIndex = 0; candidateIndex < candidates.Count; candidateIndex++)
                if (
                    TryMatchDescriptionByLanguage(candidates[candidateIndex], language, ref overviews[candidateIndex], ref baseSelections[candidateIndex]) is { Length: > 0 } matchedOverview
                    && SummarySanitizer(matchedOverview, Settings.SummaryMode) is { Length: > 0 } sanitized
                )
                    return sanitized;
        }

        return FirstSanitizedPreferred();
    }

    /// <summary>Determine display, sortable, and original titles for a series based on preferences, manual Shoko sort titles, and prefix reordering settings.</summary>
    /// <param name="series">The Shoko series metadata.</param>
    /// <param name="tmdbMovie">Optional linked TMDB movie metadata used as a per-language fallback when the series lacks a requested language title.</param>
    /// <returns>A tuple of (DisplayTitle, SortTitle, OriginalTitle).</returns>
    public static (string DisplayTitle, string SortTitle, string? OriginalTitle) ResolveFullSeriesTitles(ISeries series, IMovie? tmdbMovie = null)
    {
        IMovie? GetLinkedMovieFallback() => tmdbMovie ?? (series as IShokoSeries)?.GetLinkedMovies(MetadataSource.TMDB).FirstOrDefault();

        // Get Title according to the language preference
        string raw = GetTitleByLanguage(series, Settings.SeriesTitleLanguage, GetLinkedMovieFallback);

        // Move common title prefixes to the end of the title (e.g. OVA, Eiga)
        string display = (Settings.MoveCommonSeriesTitlePrefixes && !string.IsNullOrWhiteSpace(raw)) ? SeriesPrefixRegex().Replace(raw, "$2 — $1") : raw;

        // Get Alternate Title according to the language preference
        string? alternateTitle = GetTitleByLanguage(series, Settings.SeriesAltTitleLanguage, GetLinkedMovieFallback);

        // Duplicate check to avoid redundant metadata
        string? finalAlternate =
            (string.IsNullOrEmpty(alternateTitle) || alternateTitle.Equals(raw, StringComparison.OrdinalIgnoreCase) || alternateTitle.Equals(display, StringComparison.OrdinalIgnoreCase))
                ? null
                : alternateTitle;

        // Resolve base sort title from Shoko manual override or Shoko sort formatting, then append Alternate Title for Plex searchability
        string baseSort = GetManualSortTitle(series) ?? (Settings.UseShokoSortTitles ? FormatShokoSortTitle(display) : display);
        string sortTitle = AppendAltSortTitle(baseSort, display, finalAlternate);

        return (display, sortTitle, finalAlternate);
    }

    /// <summary>Compute the best title to display for an episode, handling ambiguous names and TMDB reassignments.</summary>
    /// <param name="episode">Episode metadata.</param>
    /// <param name="displaySeriesTitle">Resolved series title for fallback.</param>
    /// <param name="tmdbEpisode">Optional pre-resolved TMDB episode override.</param>
    /// <param name="metadataService">Optional metadata service used to verify manual override primary series presence.</param>
    /// <returns>The resolved episode title string.</returns>
    public static string ResolveEpisodeTitle(IEpisode episode, string displaySeriesTitle, IEpisode? tmdbEpisode = null, IMetadataService? metadataService = null)
    {
        string raw = GetTitleByLanguage(episode, Settings.EpisodeTitleLanguage);
        var resolvedTmdbEpisode = tmdbEpisode ?? (episode as IShokoEpisode)?.GetLinkedEpisodes(MetadataSource.TMDB)?.FirstOrDefault();
        string? tmdbTitle = resolvedTmdbEpisode != null ? GetTitleByLanguage(resolvedTmdbEpisode, Settings.EpisodeTitleLanguage) : null;

        // Replace ambiguous single entry titles (like "OVA") with the series title
        if (episode.EpisodeNumber == 1 && s_ambiguousTitles.Contains(raw))
        {
            string title = displaySeriesTitle;

            // Fallback to TMDB title or English series title as a last resort
            if (title == raw)
                title = !string.IsNullOrEmpty(tmdbTitle) ? tmdbTitle : (episode.Series != null ? GetTitleByLanguage(episode.Series, "en") : raw);

            // Append ambiguous title to series title if not already present
            if (title != raw && !title.Contains(raw))
            {
                // Reduce redundant movie descriptors for cleaner Plex display
                string result = (raw == "Complete Movie") ? MovieDescriptorRegex().Replace(title, "").Trim() : title;
                return $"{result} — {raw}";
            }
            return title;
        }

        // If TMDB episode group names is enabled and multiple links exist, prefer TMDB titles (unless custom VFS overrides bypassed grouping)
        if (
            Settings.TmdbEpGroupNames
            && episode is IShokoEpisode tmdbGrouped
            && !OverrideHelper.HasCustomCoords(tmdbGrouped, metadataService)
            && tmdbGrouped.GetLinkedEpisodes(MetadataSource.TMDB) is { Count: > 1 }
            && !string.IsNullOrEmpty(tmdbTitle)
        )
            return tmdbTitle;

        bool isUserPickedTitle =
            episode.PreferredTitle is { } preferredTitle && (preferredTitle.Source == MetadataSource.User || (preferredTitle.Preference != default && preferredTitle.Preference != TextPreference.Language));

        // Standard enumeration override (e.g. "Episode 1" -> "Actual Title")
        return (!isUserPickedTitle && !string.IsNullOrEmpty(tmdbTitle) && DefaultTitleRegex().IsMatch(raw) && !DefaultTitleRegex().IsMatch(tmdbTitle)) ? tmdbTitle : raw;
    }

    /// <summary>Clean up a summary string according to the configured sanitization mode (stripping notes, indicators, etc).</summary>
    /// <param name="result">The string to sanitize.</param>
    /// <param name="mode">The sanitization mode.</param>
    /// <returns>A sanitized summary string.</returns>
    private static string SummarySanitizer(string? result, SummaryMode mode)
    {
        if (string.IsNullOrWhiteSpace(result))
            return "";
        result = mode switch
        {
            SummaryMode.FullySanitize => ListIndicatorRegex().Replace(SourceNoteSummaryRegex().Replace(result, ""), ""),
            SummaryMode.AllowInfoLines => ListIndicatorRegex().Replace(result, ""),
            SummaryMode.AllowMiscLines => SourceNoteSummaryRegex().Replace(result, ""),
            _ => result,
        };

        // Remove AniDB-specific artifacts and bugs
        result = AniDBLinkRegex().Replace(result, "$1"); // Resolve [Link] tags
        result = BbCodeItalicBugRegex().Replace(result, ""); // Cleanup known AniDB API italic bug content
        result = BbCodeSolitaryRegex().Replace(result, ""); // Strip leftover BBCode tags

        return CondenseSpacesRegex().Replace(CondenseLinesRegex().Replace(result, Environment.NewLine), " ").Trim(' ', '\r', '\n');
    }

    #endregion
}
