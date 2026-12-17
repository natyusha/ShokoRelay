using System.Collections;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;

namespace ShokoRelay.Config;

public partial class ConfigProvider
{
    #region Sanitization

    /// <summary>Convert any JsonElement trees within <paramref name="objectValue"/> into plain CLR values.</summary>
    /// <param name="objectValue">The JSON element or object to sanitize.</param>
    /// <returns>A sanitized object containing only plain CLR types.</returns>
    public object SanitizeConfigObject(object objectValue) =>
        objectValue switch
        {
            JsonElement jsonElement => SanitizeConfigElement(jsonElement),
            null => null!,
            _ => SanitizeConfigObject(JsonSerializer.Deserialize<object>(JsonSerializer.Serialize(objectValue, s_options), s_options)!),
        };

    /// <summary>Recursively converts a <see cref="JsonElement"/> into plain primitive or dictionary types.</summary>
    /// <param name="element">The JSON element to convert.</param>
    /// <returns>A converted object containing standard CLR types.</returns>
    private object SanitizeConfigElement(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.String => element.GetString()!,
            JsonValueKind.Number => element.TryGetInt32(out var intValue) ? intValue
            : element.TryGetInt64(out var longValue) ? longValue
            : element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Object => element.EnumerateObject().ToDictionary(property => property.Name, property => SanitizeConfigObject(property.Value)),
            JsonValueKind.Array => element.EnumerateArray().Select(item => SanitizeConfigObject(item)).ToList(),
            _ => null!,
        };

    #endregion

    #region Normalize & Validate

    /// <summary>Validates the configuration hierarchy using data annotation attributes and throws if any rule fails.</summary>
    /// <param name="settings">The configuration object hierarchy to validate.</param>
    private static void ValidateSettings(RelayConfig settings)
    {
        var validationResults = new List<ValidationResult>();
        bool isValid =
            Validator.TryValidateObject(settings, new ValidationContext(settings), validationResults, true)
            && Validator.TryValidateObject(settings.Automation, new ValidationContext(settings.Automation), validationResults, true)
            && Validator.TryValidateObject(settings.Playback, new ValidationContext(settings.Playback), validationResults, true)
            && Validator.TryValidateObject(settings.Advanced, new ValidationContext(settings.Advanced), validationResults, true);
        if (!isValid)
            throw new ArgumentException(
                $"Config validation failed: {string.Join("; ", validationResults.Select(static result => result.ErrorMessage).Where(static message => !string.IsNullOrWhiteSpace(message)))}"
            );
    }

    /// <summary>Applies default values to string properties on an object hierarchy where [DefaultValue] attributes exist.</summary>
    /// <param name="objectValue">The object to apply default values to.</param>
    private static void ApplyDefaultValues(object objectValue)
    {
        foreach (var prop in objectValue.GetType().GetProperties().Where(static prop => prop.CanRead && prop.CanWrite))
        {
            if (prop.PropertyType == typeof(string) && string.IsNullOrWhiteSpace(prop.GetValue(objectValue) as string) && prop.GetCustomAttribute<DefaultValueAttribute>() is { } defaultAttr)
                prop.SetValue(objectValue, defaultAttr.Value);
            else if (prop.PropertyType.IsClass && prop.PropertyType != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(prop.PropertyType) && prop.GetValue(objectValue) is { } nestedObject)
                ApplyDefaultValues(nestedObject);
        }
    }

    /// <summary>Ensures the standard VFS root and the Movie VFS root do not collide.</summary>
    /// <param name="settings">The relay configuration instance to normalize.</param>
    private static void NormalizeVfsRoots(RelayConfig settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.Advanced.VfsRootPath) && string.Equals(settings.Advanced.VfsRootPath.Trim(), settings.Advanced.MovieVfsRootPath?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            settings.Advanced.MovieVfsRootPath = ShokoRelayConstants.FolderMoviesDefault;
            if (string.Equals(settings.Advanced.VfsRootPath.Trim(), settings.Advanced.MovieVfsRootPath, StringComparison.OrdinalIgnoreCase))
                settings.Advanced.MovieVfsRootPath = "!ShokoRelayMovieVFS_Fallback";
        }
    }

    /// <summary>Normalizes path mapping keys and values to ensure consistent cross-platform separator formatting.</summary>
    /// <param name="settings">The relay configuration instance to update.</param>
    private static void NormalizePathMappings(RelayConfig settings)
    {
        if (settings.Advanced.PathMappings.Count == 0)
            return;

        var mapped = settings
            .Advanced.PathMappings.Where(static mappingPair => !string.IsNullOrWhiteSpace(mappingPair.Key) && !string.IsNullOrWhiteSpace(mappingPair.Value))
            .Select(static mappingPair =>
            {
                string normKey = VfsShared.NormalizeSeparators(mappingPair.Key).Trim();
                string key = normKey;
                try
                {
                    string fullKey = Path.IsPathRooted(normKey) ? Path.GetFullPath(normKey) : normKey;
                    string? pathRoot = Path.GetPathRoot(fullKey);
                    key = !string.IsNullOrEmpty(pathRoot) && string.Equals(fullKey, pathRoot, VfsShared.PathComparison) ? fullKey : fullKey.TrimEnd(Path.DirectorySeparatorChar);
                }
                catch { }

                string value =
                    (PlexHelper.NormalizePathForPlex(mappingPair.Value.Trim()) is var plexPath && !plexPath.StartsWith('/') && !plexPath.Contains(':') && !plexPath.StartsWith("//", StringComparison.Ordinal))
                        ? "/" + plexPath
                        : plexPath;
                return (Key: key, Value: value);
            })
            .Where(static mapping => !string.IsNullOrEmpty(mapping.Key) && !string.IsNullOrEmpty(mapping.Value));

        // Deduplicate keys before dictionary creation to prevent ArgumentException if duplicate paths were entered
        settings.Advanced.PathMappings = mapped
            .DistinctBy(static mapping => mapping.Key, VfsShared.PathComparer)
            .ToDictionary(static mapping => mapping.Key, static mapping => mapping.Value, VfsShared.PathComparer);
    }

    /// <summary>Normalizes custom hardlinked VFS base paths keyed by managed folder name, seeding a template entry when empty.</summary>
    /// <param name="settings">The relay configuration instance to update.</param>
    /// <param name="logger">Optional logger for warning on invalid non-rooted paths.</param>
    private static void NormalizeHardlinkedVfsPaths(RelayConfig settings, ILogger? logger = null)
    {
        var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        PopulateNormalizedMappings(settings.Advanced.HardlinkedVfsPath, normalized, "ManagedFolderName", (folderName, rawPath) =>
        {
            string trimmedPath = VfsShared.NormalizeSeparators(rawPath).Trim();
            try
            {
                if (!Path.IsPathRooted(trimmedPath))
                {
                    logger?.LogWarning("Config: Ignoring non-rooted HardlinkedVfsPath '{Path}' for managed folder '{FolderName}'", trimmedPath, folderName);
                    return null;
                }

                return VfsShared.TrimRoot(trimmedPath, fullPath: true);
            }
            catch (Exception exception)
            {
                logger?.LogWarning(exception, "Config: Ignoring invalid HardlinkedVfsPath '{Path}' for managed folder '{FolderName}'", trimmedPath, folderName);
                return null;
            }
        });

        settings.Advanced.HardlinkedVfsPath = normalized;
    }

    /// <summary>Normalizes the subtitle language mappings to ensure they are case-insensitive while preserving priority order, seeding a template entry when empty.</summary>
    /// <param name="settings">The relay configuration instance to update.</param>
    private static void NormalizeSubtitleMappings(RelayConfig settings)
    {
        var normalized = new OrderedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        PopulateNormalizedMappings(settings.Advanced.SubtitleLanguageMappings, normalized, "OriginalTag");
        settings.Advanced.SubtitleLanguageMappings = normalized;
    }

    /// <summary>Normalizes the configured folder list for scheduled AnimeThemes MP3 generation by trimming and deduplicating entries.</summary>
    /// <param name="settings">The relay configuration instance to update.</param>
    private static void NormalizeAnimeThemesMp3Folders(RelayConfig settings) =>
        settings.Advanced.AnimeThemesMp3Folders = [
            .. (settings.Advanced.AnimeThemesMp3Folders ?? [])
                .Select(static entry => (entry ?? string.Empty).Trim())
                .Where(static entry => entry.Length > 0)
                .Select(static entry => Path.IsPathRooted(entry) ? VfsShared.TrimRoot(entry) ?? entry : VfsShared.NormalizeSeparators(entry).TrimSlashes())
                .Where(static entry => entry.Length > 0)
                .Distinct(VfsShared.PathComparer),
        ];

    /// <summary>Normalizes comma-separated and newline-separated settings fields by trimming and removing duplicates.</summary>
    /// <param name="settings">The relay configuration instance to normalize.</param>
    private static void NormalizeCsvFields(RelayConfig settings)
    {
        static string NormalizeList(string? rawInput, char[] separators, string joinWith, StringComparer comparer, Func<string, string>? transform = null) =>
            string.Join(
                joinWith,
                (rawInput ?? "")
                    .Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(item => transform != null ? transform(item) : item)
                    .Where(item => item.Length > 0)
                    .Distinct(comparer)
            );

        if (!Enum.IsDefined(settings.Automation.ShokoSyncWatchedUserType))
            settings.Automation.ShokoSyncWatchedUserType = SyncUserType.None;

        settings.Automation.UserMappings = string.Join(
            "|",
            ParseUserMappings(settings.Automation.UserMappings)
                .Select(group => string.Join(",", group.PlexUsers.Select(plexEntry => plexEntry.Pin != null ? $"{plexEntry.PlexUser};{plexEntry.Pin}" : plexEntry.PlexUser).Prepend(group.ShokoUser)))
        );

        char[] lineSeparators = ['\r', '\n'];
        settings.Advanced.FolderExclusions = NormalizeList(settings.Advanced.FolderExclusions, lineSeparators, Environment.NewLine, VfsShared.PathComparer, line => line.TrimSlashes());
        settings.Advanced.ManagedFolderExclusions = NormalizeList(settings.Advanced.ManagedFolderExclusions, lineSeparators, Environment.NewLine, StringComparer.OrdinalIgnoreCase);
        settings.Advanced.CollectionExclusions = NormalizeList(settings.Advanced.CollectionExclusions, lineSeparators, Environment.NewLine, StringComparer.OrdinalIgnoreCase);
        settings.TagOverrides = NormalizeList(settings.TagOverrides, lineSeparators, Environment.NewLine, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Recursively scans an object for properties with [Range] attributes and clamps their values accordingly.</summary>
    /// <param name="objectValue">The configuration object to normalize.</param>
    /// <param name="logger">Optional logger instance for trace reporting.</param>
    private static void NormalizeSettings(object objectValue, ILogger? logger = null)
    {
        if (objectValue == null)
            return;
        var type = objectValue.GetType();
        var props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);

        foreach (var prop in props)
        {
            if (!prop.CanRead || !prop.CanWrite)
                continue;

            // Check for the Range attribute
            var range = prop.GetCustomAttribute<RangeAttribute>();
            if (range != null && prop.PropertyType == typeof(int))
            {
                int currentValue = (int)prop.GetValue(objectValue)!;
                int min = Convert.ToInt32(range.Minimum);
                int max = Convert.ToInt32(range.Maximum);

                int clampedValue = Math.Clamp(currentValue, min, max);
                if (currentValue != clampedValue)
                {
                    prop.SetValue(objectValue, clampedValue);
                    logger?.LogTrace("Config: Clamped {Property} from {Original} to {Clamped}", prop.Name, currentValue, clampedValue);
                }
            }
            // Recurse into nested config classes (AutomationConfig, AdvancedConfig, etc.)
            else if (prop.PropertyType.IsClass && prop.PropertyType != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(prop.PropertyType))
            {
                var nestedObject = prop.GetValue(objectValue);
                if (nestedObject != null)
                    NormalizeSettings(nestedObject, logger);
            }
        }
    }

    /// <summary>Copies trimmed, non-empty key/value pairs into <paramref name="target"/> and seeds <paramref name="placeholderKey"/> with an empty string when no valid entries exist.</summary>
    /// <param name="source">Source mapping entries to normalize.</param>
    /// <param name="target">Destination case-insensitive dictionary.</param>
    /// <param name="placeholderKey">Template key inserted with an empty value when <paramref name="target"/> is empty.</param>
    /// <param name="transformValue">Optional value validator/transformer returning <c>null</c> to skip invalid entries.</param>
    private static void PopulateNormalizedMappings(
        IEnumerable<KeyValuePair<string, string>>? source,
        IDictionary<string, string> target,
        string placeholderKey,
        Func<string, string, string?>? transformValue = null
    )
    {
        if (source != null)
            foreach (var (rawKey, rawValue) in source)
            {
                string trimmedKey = rawKey?.Trim() ?? string.Empty;
                string trimmedValue = rawValue?.Trim() ?? string.Empty;
                if (trimmedKey.Length == 0 || trimmedValue.Length == 0)
                    continue;

                string? resolvedValue = transformValue != null ? transformValue(trimmedKey, trimmedValue) : trimmedValue;
                if (!string.IsNullOrEmpty(resolvedValue))
                    target.TryAdd(trimmedKey, resolvedValue);
            }

        if (target.Count == 0)
            target[placeholderKey] = string.Empty;
    }

    #endregion
}
