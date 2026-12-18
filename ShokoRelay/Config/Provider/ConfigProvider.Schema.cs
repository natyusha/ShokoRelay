using System.Collections;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.RegularExpressions;
using Shoko.Abstractions.Web.Services;
using IoFile = System.IO.File;

namespace ShokoRelay.Config;

public partial class ConfigProvider
{
    #region Models & Reflection

    /// <summary>Schema definition for a configuration property.</summary>
    /// <param name="Path">The JSON path to the property.</param>
    /// <param name="Type">The UI data type.</param>
    /// <param name="Display">The display name.</param>
    /// <param name="Description">The descriptive tooltip text.</param>
    /// <param name="Prompt">Optional placeholder prompt text.</param>
    /// <param name="Pattern">Optional regular expression validation pattern.</param>
    /// <param name="PatternError">Optional validation error message when <paramref name="Pattern"/> fails.</param>
    /// <param name="DefaultValue">The hardcoded default value.</param>
    /// <param name="EnumValues">Possible values for enums.</param>
    /// <param name="Advanced">Whether this is an advanced setting.</param>
    /// <param name="Rebuild">Whether the setting requires a VFS rebuild.</param>
    /// <param name="Language">Whether this is a language setting.</param>
    public sealed record ConfigPropertySchema(
        string Path,
        string Type,
        string? Display,
        string? Description,
        string? Prompt,
        string? Pattern,
        string? PatternError,
        object? DefaultValue,
        object? EnumValues,
        bool Advanced,
        bool Rebuild,
        bool Language
    );

    /// <summary>Recursively builds a list of property metadata descriptors from <typeparamref name="TConfig"/> to expose as a JSON schema.</summary>
    /// <typeparam name="TConfig">The root configuration type.</typeparam>
    /// <returns>A list of schema descriptors representing the configuration properties.</returns>
    public static List<ConfigPropertySchema> BuildConfigSchema<TConfig>() => BuildConfigSchema(typeof(TConfig), "");

    /// <summary>Recursively builds a list of property metadata descriptors from a type to expose as a JSON schema.</summary>
    /// <param name="type">The type to reflect over and parse.</param>
    /// <param name="prefix">The dotted JSON prefix path used to represent nested properties.</param>
    /// <param name="isAdvancedBranch">True if the properties should inherit advanced setting visibility.</param>
    /// <returns>A list of schema descriptors representing the type's configuration properties.</returns>
    private static List<ConfigPropertySchema> BuildConfigSchema(Type type, string prefix, bool isAdvancedBranch = false)
    {
        var props = new List<ConfigPropertySchema>();
        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanRead || !prop.CanWrite)
                continue;
            var browsable = prop.GetCustomAttribute<BrowsableAttribute>();
            if (browsable != null && !browsable.Browsable)
                continue;

            bool isAdvanced = isAdvancedBranch || prop.Name == "Advanced";
            bool needsRebuild = prop.GetCustomAttribute<VfsRebuildAttribute>() != null;
            bool isLanguage = prop.GetCustomAttribute<LanguageSettingAttribute>() != null;
            string path = string.IsNullOrWhiteSpace(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
            var display = prop.GetCustomAttribute<DisplayAttribute>();
            var regex = prop.GetCustomAttribute<RegularExpressionAttribute>();
            var defaultValue = prop.GetCustomAttribute<DefaultValueAttribute>()?.Value;
            string? prompt = display?.GetPrompt();
            Type propType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;

            if (propType.IsEnum)
            {
                bool isFlags = propType.IsDefined(typeof(FlagsAttribute), false);
                var values = propType
                    .GetFields(BindingFlags.Public | BindingFlags.Static)
                    .OrderBy(field => field.MetadataToken)
                    .Select(field =>
                    {
                        int enumValue = Convert.ToInt32(field.GetValue(null));
                        return new
                        {
                            name = field.GetCustomAttribute<DisplayAttribute>()?.Name ?? field.Name,
                            key = field.Name,
                            value = enumValue,
                        };
                    })
                    .Where(enumItem => !isFlags || (enumItem.value > 0 && (enumItem.value & (enumItem.value - 1)) == 0))
                    .ToArray();
                props.Add(new ConfigPropertySchema(path, isFlags ? "flags" : "enum", display?.Name, display?.Description, prompt, null, null, defaultValue, values, isAdvanced, needsRebuild, isLanguage));
            }
            else if (propType == typeof(bool))
                props.Add(new ConfigPropertySchema(path, "bool", display?.Name, display?.Description, prompt, null, null, defaultValue, null, isAdvanced, needsRebuild, isLanguage));
            else if (propType == typeof(string))
                props.Add(new ConfigPropertySchema(path, "string", display?.Name, display?.Description, prompt, regex?.Pattern, regex?.ErrorMessage, defaultValue, null, isAdvanced, needsRebuild, isLanguage));
            else if (propType.IsPrimitive || propType == typeof(decimal))
                props.Add(new ConfigPropertySchema(path, "number", display?.Name, display?.Description, prompt, null, null, defaultValue, null, isAdvanced, needsRebuild, isLanguage));
            else if (typeof(IDictionary).IsAssignableFrom(propType))
                props.Add(new ConfigPropertySchema(path, "json", display?.Name, display?.Description, prompt, null, null, defaultValue, null, isAdvanced, needsRebuild, isLanguage));
            else if (propType.IsClass && !typeof(IEnumerable).IsAssignableFrom(propType))
                props.AddRange(BuildConfigSchema(propType, path, isAdvanced));
        }
        return props;
    }

    #endregion

    #region Change Detection

    /// <summary>Determines whether any Relay-managed scheduled interval or UTC offset changed between configuration snapshots.</summary>
    /// <param name="previous">The configuration snapshot prior to saving.</param>
    /// <param name="current">The newly saved configuration snapshot.</param>
    /// <returns><c>true</c> if scheduled triggers need synchronization; otherwise, <c>false</c>.</returns>
    public static bool HasScheduleSettingsChanged(RelayConfig previous, RelayConfig current) =>
        previous.Automation.UtcOffsetHours != current.Automation.UtcOffsetHours
        || previous.Automation.ShokoImportFrequencyHours != current.Automation.ShokoImportFrequencyHours
        || previous.Automation.ShokoSyncWatchedFrequencyHours != current.Automation.ShokoSyncWatchedFrequencyHours
        || previous.Automation.PlexAutomationFrequencyHours != current.Automation.PlexAutomationFrequencyHours;

    /// <summary>Determines whether any sidecar watcher, VFS root, or exclusion setting changed between configuration snapshots.</summary>
    /// <param name="previous">The configuration snapshot prior to saving.</param>
    /// <param name="current">The newly saved configuration snapshot.</param>
    /// <returns><c>true</c> if sidecar watchers or polling loops must be reconfigured; otherwise, <c>false</c>.</returns>
    public static bool HasSidecarSettingsChanged(RelayConfig previous, RelayConfig current) =>
        previous.Advanced.SidecarWatchMode != current.Advanced.SidecarWatchMode
        || previous.Advanced.PlexLocalExtras != current.Advanced.PlexLocalExtras
        || previous.Advanced.VfsGenerationMode != current.Advanced.VfsGenerationMode
        || !string.Equals(previous.Advanced.FolderExclusions, current.Advanced.FolderExclusions, StringComparison.Ordinal)
        || !string.Equals(previous.Advanced.ManagedFolderExclusions, current.Advanced.ManagedFolderExclusions, StringComparison.Ordinal)
        || !string.Equals(previous.Advanced.CollectionMetadataRootPath, current.Advanced.CollectionMetadataRootPath, StringComparison.Ordinal)
        || !string.Equals(previous.Advanced.AnimeThemesRootPath, current.Advanced.AnimeThemesRootPath, StringComparison.Ordinal)
        || !string.Equals(previous.Advanced.VfsRootPath, current.Advanced.VfsRootPath, StringComparison.Ordinal)
        || !string.Equals(previous.Advanced.MovieVfsRootPath, current.Advanced.MovieVfsRootPath, StringComparison.Ordinal);

    #endregion

    #region Theme CSS

    /// <summary>Builds the available dashboard theme entries combining built-in and Shoko WebUI themes.</summary>
    /// <param name="webThemeService">Shoko web theme service.</param>
    /// <returns>An ordered list of theme ID/name pairs.</returns>
    public static object GetDashboardThemes(IWebThemeService webThemeService) =>
        new[] { new { id = "default", name = "Default" }, new { id = "shoko-gray", name = "Shoko Gray" } }
            .Concat(
                webThemeService
                    .GetThemes(forceRefresh: false)
                    .Where(static theme => !string.Equals(theme.ID, "default", StringComparison.OrdinalIgnoreCase) && !string.Equals(theme.ID, "shoko-gray", StringComparison.OrdinalIgnoreCase))
                    .Select(static theme => new { id = theme.ID, name = theme.Name })
            )
            .ToList();

    /// <summary>Generates a dynamically mapped CSS stylesheet combining the selected Shoko WebUI theme with Relay CSS variables.</summary>
    /// <param name="webThemeService">Shoko web theme service.</param>
    /// <param name="rawThemeId">The configured theme identifier.</param>
    /// <returns>The generated CSS stylesheet text, or <see cref="string.Empty"/> for default/invalid themes.</returns>
    public string BuildDynamicThemeCss(IWebThemeService webThemeService, string rawThemeId)
    {
        if (string.IsNullOrWhiteSpace(rawThemeId) || rawThemeId.Equals("default", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        string themeId = Path.GetFileName(rawThemeId);
        if (!TextHelper.ThemeIdRegex().IsMatch(themeId))
            return string.Empty;
        if (string.Equals(themeId, "shoko-gray", StringComparison.OrdinalIgnoreCase))
            return """
                /* Shoko Gray Theme Variables */
                :root {
                  --bg-color: #282e38;
                  --panel-color: #2c333e;
                  --border-color: #21242b;
                  --inset-color: #1e2027;
                  --text-color: #cfd8e3;
                  --highlight-color: #44a3ff;
                  --button-color: #44a3ff;
                  --hover-color: #64b3ff;
                  --danger-color: #ff6c6c;
                  --warning-color: #f9c851;
                  --ok-color: #10c469;
                  --logo-outline: #000;
                  --logo-skin: #fdf5e8;
                  --logo-face-shadow: #fe514d;
                  --logo-eye-ref1: #e3e4d6;
                  --logo-eye-ref2: #e8c8bb;
                  --logo-eye-ref3: #ffc2b2;
                  --logo-eye-gradient1: #ae303b;
                  --logo-eye-gradient2: #ec4050;
                  --logo-eye-gradient3: #fd877d;
                  --logo-hair-gradient1: #c33144;
                  --logo-hair-gradient2: #6b8cdb;
                  --logo-hair-gradient3: #79f0f8;
                }
                """;

        string cssContent = string.Empty;
        if (webThemeService.GetTheme(themeId) is { } themeDefinition && (themeDefinition.Values.Count > 0 || !string.IsNullOrWhiteSpace(themeDefinition.CssContent)))
        {
            var valuesCss =
                themeDefinition.Values.Count > 0
                    ? $":root {{\n{string.Join("\n", themeDefinition.Values.Select(static variable => $"  --{(variable.Key.StartsWith("--", StringComparison.Ordinal) ? variable.Key[2..] : variable.Key)}: {variable.Value};"))}\n}}\n"
                    : string.Empty;
            var rawCss = themeDefinition.CssContent?.Trim() ?? string.Empty;
            string wrappedCss = rawCss;
            if (!string.IsNullOrEmpty(rawCss))
            {
                int braceIndex = rawCss.IndexOf('{');
                string prefix = braceIndex < 0 ? rawCss : rawCss[..braceIndex];
                int lastSemicolon = FindLastTopLevelSemicolon(prefix);

                if (braceIndex < 0 || lastSemicolon >= 0)
                {
                    int splitIndex = FindTopLevelAtRuleEnd(prefix);
                    string atRules = splitIndex > 0 ? prefix[..splitIndex].TrimEnd() : string.Empty;
                    string declarations = (braceIndex < 0 ? prefix[splitIndex..] : prefix[splitIndex..(lastSemicolon + 1)]).Trim();
                    string remainder = braceIndex < 0 ? string.Empty : rawCss[(lastSemicolon + 1)..].TrimStart();

                    if (!string.IsNullOrEmpty(declarations))
                        wrappedCss = $"{(string.IsNullOrEmpty(atRules) ? string.Empty : atRules + "\n")}:root {{\n{declarations}\n}}{(string.IsNullOrEmpty(remainder) ? string.Empty : "\n" + remainder)}";
                }
            }
            cssContent = $"{valuesCss}{wrappedCss}";
        }
        else if (Path.Combine(_themesPath, $"{themeId}.css") is var cssPath && IoFile.Exists(cssPath))
            cssContent = IoFile.ReadAllText(cssPath);

        return string.IsNullOrWhiteSpace(cssContent)
            ? string.Empty
            : cssContent
                + """

                    /* Shoko Relay Theme Variable Mapping */
                    :root {
                      --bg-color: var(--panel-background-alt, #0f0f0f);
                      --panel-color: var(--panel-background, #1c1c1c);
                      --border-color: var(--panel-border, #0f0f0f);
                      --inset-color: var(--panel-in, #151515);
                      --text-color: var(--panel-text, #ddd);
                      --highlight-color: var(--panel-icon-action, #94aad1);
                      --button-color: var(--button-primary, #a497b0);
                      --hover-color: var(--button-primary-hover, #ea005e);
                      --danger-color: var(--panel-icon-danger, #cc0000);
                      --warning-color: var(--panel-icon-warning, #f9c851);
                      --ok-color: var(--panel-text-important, #00ab3f);
                    }
                    """;
    }

    /// <summary>Finds the last semicolon in a CSS prefix while ignoring block comments and quoted string literals.</summary>
    /// <param name="cssPrefix">The CSS text preceding the first opening brace.</param>
    /// <returns>The zero-based index of the last top-level semicolon, or <c>-1</c> if none exists.</returns>
    private static int FindLastTopLevelSemicolon(string cssPrefix)
    {
        int lastSemicolon = -1;
        foreach (Match match in TextHelper.CssTopLevelSemicolonRegex().Matches(cssPrefix))
            if (match.Groups["semi"].Success)
                lastSemicolon = match.Index;
        return lastSemicolon;
    }

    /// <summary>Finds the end index of leading top-level CSS at-rules (such as <c>@import</c> or <c>@charset</c>) in a CSS prefix while ignoring comments and string literals.</summary>
    /// <param name="cssPrefix">The CSS text preceding the first opening brace.</param>
    /// <returns>The character index immediately following the last leading top-level at-rule semicolon, or <c>0</c> if none exist.</returns>
    private static int FindTopLevelAtRuleEnd(string cssPrefix)
    {
        int atRuleEnd = 0;
        int statementStart = 0;

        foreach (Match match in TextHelper.CssTopLevelSemicolonRegex().Matches(cssPrefix))
        {
            if (!match.Groups["semi"].Success)
                continue;

            string statement = cssPrefix[statementStart..(match.Index + 1)].TrimStart();
            while (statement.StartsWith("/*", StringComparison.Ordinal) && statement.IndexOf("*/", 2, StringComparison.Ordinal) is int commentEnd && commentEnd >= 0)
                statement = statement[(commentEnd + 2)..].TrimStart();

            if (!statement.StartsWith('@'))
                break;

            atRuleEnd = match.Index + 1;
            statementStart = atRuleEnd;
        }

        return atRuleEnd;
    }

    #endregion
}
