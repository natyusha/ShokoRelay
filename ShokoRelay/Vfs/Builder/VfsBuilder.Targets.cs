using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Enums;

namespace ShokoRelay.Vfs;

public partial class VfsBuilder
{
    #region Standard VFS

    /// <summary>Generates standard TV Show VFS symlinks, sidecars, and local extras for a series.</summary>
    /// <param name="state">The active series build state.</param>
    private void BuildVfs(SeriesBuildState state)
    {
        var versionCounters = state.CoordCounts.Where(group => group.Value > 1).ToDictionary(group => group.Key, _ => 1);

        foreach (var mapping in state.FileData.Mappings.OrderBy(map => map.Coords.Season).ThenBy(map => map.Coords.Episode).ThenBy(map => map.PartIndex ?? 0))
            try
            {
                if (!TryResolveAndValidate(state, mapping, out var sourceInfo))
                    continue;

                string rootPath = Path.Combine(sourceInfo.VfsBasePath, state.RootFolderName);
                string seriesPath = Path.Combine(rootPath, state.FolderId.ToString());
                string seasonName = PlexMapping.GetSeasonFolder(mapping.Coords.Season);
                string seasonPath = Path.Combine(seriesPath, VfsHelper.SanitizeName(seasonName));
                if (!EnsureTargetDirectories(state, rootPath, seriesPath, seasonPath))
                    continue;

                state.ResolvedVfsSeriesPaths.Add(seriesPath);

                int? versionIndex = GetNextVersionIndex(state, versionCounters, mapping, out bool hasPeer);
                bool isMultiPart = hasPeer && mapping.PartCount > 1 && mapping.PartIndex.HasValue;

                (string Folder, string Subtype) extraSeason = PlexMapping.TryGetExtraSeason(mapping.Coords.Season, out var extraMatch) ? extraMatch : ("Featurettes", "featurette");

                string fileName = PlexMapping.TryGetExtraSeason(mapping.Coords.Season, out _)
                    ? BuildExtrasFileName(
                        mapping,
                        extraSeason,
                        state.ExtraPad.GetValueOrDefault(mapping.Coords.Season, 1),
                        Path.GetExtension(sourceInfo.SourcePath),
                        state.DisplayTitle,
                        isMultiPart ? mapping.PartIndex : null,
                        isMultiPart ? mapping.PartCount : 1,
                        versionIndex,
                        mapping.IsVariation
                    )
                    : VfsHelper.SanitizeName(
                        VfsHelper.BuildStandardFileName(
                            mapping,
                            state.EpisodePad,
                            Path.GetExtension(sourceInfo.SourcePath),
                            mapping.Video!.LocalID,
                            isMultiPart,
                            isMultiPart ? mapping.PartIndex : null,
                            isMultiPart ? mapping.PartCount : 1,
                            versionIndex,
                            mapping.IsVariation
                        )
                    );

                var destinationFilePath = Path.Combine(seasonPath, fileName);

                if (TryCreateMappedVideoLink(state, sourceInfo.SourcePath, destinationFilePath, rootPath, seasonName, fileName))
                {
                    // Resolve Primary IDs to allow local asset linking for crossover files that have been consolidated via VFS Overrides.
                    bool isCrossover =
                        mapping.Video?.CrossReferences is { Count: > 1 } xrefs
                        && xrefs.Where(xref => xref.ShokoEpisode != null).Select(xref => OverrideHelper.GetPrimary(xref.ShokoEpisode!.ShokoSeriesID, metadataService)).Distinct().Count() > 1;

                    if (!isCrossover)
                    {
                        bool isPrimary = (mapping.PrimaryEpisode as IShokoEpisode)?.ShokoSeriesID == state.FolderId;
                        LinkLocalMetadataForFile(state, sourceInfo.SourcePath, seriesPath, seasonPath, destinationFilePath, rootPath, sourceInfo.ImportRoot, "", seasonName, isPrimary);
                    }
                }
            }
            catch (Exception exception)
            {
                state.Skipped++;
                state.Errors.Add($"Error processing mapping for {mapping.FileName}: {exception.Message}");
            }

        FlushSeriesMetadataLinks(state);

        // Plex Local Extras: Evaluates source directories exactly once, broadcasting results across all unique VFS roots.
        if (state.Session.SettingsSnapshot.Advanced.PlexLocalExtras)
            assetLinker.LinkLocalExtras(
                state.FileData,
                state.ResolvedVfsSeriesPaths,
                state.VideoBaseNames,
                state.EpisodePad,
                state.Session,
                (vfsBase, season, fileName, source) =>
                {
                    string rootPath = Path.Combine(vfsBase, state.RootFolderName);
                    string path = string.IsNullOrEmpty(season) ? Path.Combine(rootPath, state.FolderId.ToString(), fileName) : Path.Combine(rootPath, state.FolderId.ToString(), season, fileName);
                    state.Created++;
                    state.ExtraLinks++;
                    state.Planned++;
                    state.PerRootLinks[rootPath] = state.PerRootLinks.GetValueOrDefault(rootPath, 0) + 1;
                    state.ExpectedFiles.Add(path);
                    state.OnLink?.Invoke(rootPath, season, fileName, source);
                },
                state.SkipCheck,
                isHardLink => RecordLinkType(state, isHardLink)
            );
    }

    #endregion

    #region Movie VFS

    /// <summary>Generates standalone Movie VFS symlinks, sidecars, and extras for a movie series.</summary>
    /// <param name="state">The active series build state.</param>
    private void BuildMovieVfs(SeriesBuildState state)
    {
        var movieDirs = new Dictionary<string, (string ImportRoot, string FolderName)>(VfsShared.PathComparer);
        var mainMappings = state.FileData.Mappings.Where(mapping => mapping.PrimaryEpisode.Type == EpisodeType.Episode).ToList();
        var extraMappings = state.FileData.Mappings.Where(mapping => mapping.PrimaryEpisode.Type != EpisodeType.Episode).ToList();
        var movieVersionCounters = state.CoordCounts.Where(group => group.Value > 1).ToDictionary(group => group.Key, _ => 1);

        foreach (var mapping in mainMappings)
        {
            if (!TryResolveAndValidate(state, mapping, out var sourceInfo))
                continue;

            string folderName = mapping.PrimaryEpisode.ID.ID;
            string rootPath = Path.Combine(sourceInfo.VfsBasePath, state.MovieRootName);
            string moviePath = Path.Combine(rootPath, folderName);
            if (!EnsureTargetDirectories(state, rootPath, moviePath))
                continue;

            state.ResolvedVfsSeriesPaths.Add(moviePath);
            movieDirs.TryAdd(moviePath, (rootPath, folderName));

            int? versionIndex = GetNextVersionIndex(state, movieVersionCounters, mapping, out bool hasPeer);
            bool isMultiPart = hasPeer && mapping.PartCount > 1 && mapping.PartIndex.HasValue;

            string fileName = VfsHelper.SanitizeName(
                VfsHelper.FormatVfsFileName(
                    "Movie",
                    mapping,
                    Path.GetExtension(sourceInfo.SourcePath),
                    mapping.Video.LocalID,
                    isMultiPart,
                    isMultiPart ? mapping.PartIndex : null,
                    isMultiPart ? mapping.PartCount : 1,
                    versionIndex,
                    mapping.IsVariation
                )
            );
            string destinationFilePath = Path.Combine(moviePath, fileName);

            if (TryCreateMappedVideoLink(state, sourceInfo.SourcePath, destinationFilePath, rootPath, $"Movie ❯ {folderName}", fileName))
            {
                bool isPrimary = (mapping.PrimaryEpisode as IShokoEpisode)?.ShokoSeriesID == state.FolderId;
                LinkLocalMetadataForFile(state, sourceInfo.SourcePath, moviePath, moviePath, destinationFilePath, rootPath, sourceInfo.ImportRoot, $"Movie ❯ {folderName}", $"Movie ❯ {folderName}", isPrimary);
            }
        }

        FlushSeriesMetadataLinks(state);

        if (state.Session.SettingsSnapshot.Advanced.PlexLocalExtras)
            foreach (var mapping in extraMappings)
            {
                if (!TryResolveAndValidate(state, mapping, out var sourceInfo))
                    continue;

                int? extraVersionIndex = GetNextVersionIndex(state, movieVersionCounters, mapping, out bool hasExtraPeer);
                (string Folder, string Subtype) extraSeason = PlexMapping.TryGetExtraSeason(mapping.Coords.Season, out var extraMatch) ? extraMatch : ("Featurettes", "featurette");
                string fileName = BuildExtrasFileName(
                    mapping,
                    extraSeason,
                    state.ExtraPad.GetValueOrDefault(mapping.Coords.Season, 1),
                    Path.GetExtension(sourceInfo.SourcePath),
                    state.DisplayTitle,
                    hasExtraPeer ? mapping.PartIndex : null,
                    hasExtraPeer ? mapping.PartCount : 1,
                    extraVersionIndex,
                    mapping.IsVariation
                );

                foreach (var (moviePath, (rootPath, folderName)) in movieDirs)
                {
                    string extraPath = Path.Combine(moviePath, extraSeason.Folder);
                    if (!EnsureTargetDirectories(state, rootPath, extraPath))
                        continue;

                    string destinationFilePath = Path.Combine(extraPath, fileName);

                    if (state.ExpectedFiles.Contains(destinationFilePath))
                        continue;

                    if (
                        VfsShared.TryCreateLink(sourceInfo.SourcePath, destinationFilePath, logger, fileSystem, skipExistenceCheck: state.SkipCheck, onLinkCreated: isHardLink =>
                            RecordLinkType(state, isHardLink)
                        )
                    )
                    {
                        state.Created++;
                        state.ExtraLinks++;
                        state.Planned++;
                        state.PerRootLinks[rootPath] = state.PerRootLinks.GetValueOrDefault(rootPath, 0) + 1;
                        state.ExpectedFiles.Add(destinationFilePath);
                        state.OnLink?.Invoke(rootPath, $"Movie ❯ {folderName}", $"{extraSeason.Folder}/{fileName}", sourceInfo.SourcePath);
                    }
                }
            }
    }

    #endregion

    #region Internal Helpers

    /// <summary>Dictionary mapping local extra subtypes to their filename prefixes.</summary>
    private static readonly IReadOnlyDictionary<string, string> s_extraTypePrefixes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["trailer"] = "T",
        ["sceneOrSample"] = "P",
        ["featurette"] = "O",
        ["short"] = "C",
        ["other"] = "U",
    };

    /// <summary>Resolves the physical source location and target VFS base path for a mapping and validates that it is not ignored by exclusions.</summary>
    /// <param name="state">The active series build state.</param>
    /// <param name="mapping">The file mapping to resolve.</param>
    /// <param name="locationInfo">Outputs the resolved physical import root, target VFS base path, and physical source path.</param>
    /// <returns>True if the physical file exists and is eligible for linking; otherwise, false.</returns>
    private bool TryResolveAndValidate(SeriesBuildState state, MapHelper.FileMapping mapping, out (string ImportRoot, string VfsBasePath, string SourcePath) locationInfo)
    {
        (string ImportRoot, string VfsBasePath, string SourcePath)? resolvedLocation = null;
        foreach (var file in mapping.Video.Files ?? [])
        {
            if (!VfsShared.IsVfsEnabledFolder(file.ManagedFolder, state.Session.SettingsSnapshot))
                continue;
            var importRoot = VfsShared.ResolveImportRootPath(file);
            if (importRoot != null && ResolveSourcePath(file, importRoot) is { } sourcePath)
            {
                string vfsBase = VfsShared.ResolveVfsBasePath(file.ManagedFolder, importRoot) ?? importRoot;
                resolvedLocation = (importRoot, vfsBase, sourcePath);
                break;
            }
        }

        if (resolvedLocation == null)
        {
            state.Skipped++;
            var files = mapping.Video.Files ?? [];
            var sourceOnlyFolders = files
                .Where(file => file.ManagedFolder != null && file.ManagedFolder.DropFolderType.HasFlag(DropFolderType.Source) && !file.ManagedFolder.DropFolderType.HasFlag(DropFolderType.Destination))
                .Select(file => $"'{file.ManagedFolder.Name}'")
                .Distinct()
                .ToList();
            var excludedFolders = files
                .Where(file => file.ManagedFolder != null && !VfsShared.IsVfsEnabledFolder(file.ManagedFolder, state.Session.SettingsSnapshot))
                .Select(file => $"'{file.ManagedFolder.Name}'")
                .Distinct()
                .ToList();

            string skipReason =
                files.Count == 0 ? "[No Video Files]"
                : sourceOnlyFolders.Count > 0 ? $"[Source-Only Folder: {string.Join(", ", sourceOnlyFolders)}]"
                : excludedFolders.Count > 0 ? $"[Excluded Managed Folder: {string.Join(", ", excludedFolders)}]"
                : "[Missing File]";
            state.SkippedDetails.Add($"{skipReason} {state.Series.GetDisplayTitle()} [{state.Series.LocalID}] S{mapping.Coords.Season}E{mapping.Coords.Episode} - {mapping.FileName}");
            locationInfo = default;
            return false;
        }
        if (VfsShared.IsPathIgnored(resolvedLocation.Value.SourcePath, videoService, state.Session.SettingsSnapshot, state.IgnoredFolders, relativeTo: resolvedLocation.Value.ImportRoot, fileSystem: fileSystem))
        {
            state.Skipped++;
            state.SkippedDetails.Add($"[Excluded Path] {state.Series.GetDisplayTitle()} [{state.Series.LocalID}] S{mapping.Coords.Season}E{mapping.Coords.Episode} - {mapping.FileName}");
            locationInfo = default;
            return false;
        }
        locationInfo = resolvedLocation.Value;
        return true;
    }

    /// <summary>Resolves the physical source file path for a video file location.</summary>
    /// <param name="location">The video file location.</param>
    /// <param name="importRoot">The resolved import root path.</param>
    /// <returns>The existing physical file path, or <c>null</c> if not found.</returns>
    private string? ResolveSourcePath(IVideoFile location, string importRoot)
    {
        string original = location.Path;
        if (!string.IsNullOrWhiteSpace(original) && fileSystem.FileExists(original))
            return original;
        string relative = location.RelativePath.TrimLeadingSlashes();
        if (!string.IsNullOrWhiteSpace(relative))
        {
            string candidate = Path.Combine(importRoot, VfsShared.NormalizeSeparators(relative));
            if (fileSystem.FileExists(candidate))
                return candidate;
        }
        return null;
    }

    /// <summary>Ensures a VFS root and its nested target directories exist, skipping cleanly with one root-level error if the root is unreachable.</summary>
    /// <param name="state">The active series build state.</param>
    /// <param name="rootPath">The VFS root directory path.</param>
    /// <param name="subDirs">Ordered nested subdirectories to create under <paramref name="rootPath"/>.</param>
    /// <returns><c>true</c> if the root and all subdirectories exist; otherwise, <c>false</c>.</returns>
    private bool EnsureTargetDirectories(SeriesBuildState state, string rootPath, params string[] subDirs)
    {
        if (state.Session.UnavailableRoots.ContainsKey(rootPath) || !EnsureDirectory(rootPath, state.Session, isRoot: true))
        {
            state.Skipped++;
            return false;
        }

        foreach (string subDir in subDirs)
        {
            if (EnsureDirectory(subDir, state.Session))
                continue;

            state.Skipped++;
            if (!IsRootUnavailable(state.Session, rootPath))
                state.Errors.Add($"Directory unavailable: {subDir}");
            return false;
        }

        return true;
    }

    /// <summary>Safely ensures the existence of a target directory using lazy synchronization so concurrent workers never race ahead of directory creation.</summary>
    /// <param name="path">The absolute path of the directory to ensure.</param>
    /// <param name="session">The active build session tracking created directories.</param>
    /// <param name="isRoot">Whether this directory is a top-level VFS root.</param>
    /// <returns><c>true</c> if the directory exists or was created and verified; otherwise, <c>false</c>.</returns>
    private bool EnsureDirectory(string path, VfsBuildSession session, bool isRoot = false)
    {
        if (session.SettingsSnapshot.Advanced.DisableVfsGeneration)
            return true;

        if (session.UnavailableRoots.ContainsKey(path))
            return false;

        var lazyCreated = session.CreatedDirs.GetOrAdd(path, targetPath => new Lazy<bool>(() =>
        {
            try
            {
                fileSystem.CreateDirectory(targetPath);
                if (!fileSystem.DirectoryExists(targetPath))
                    throw new DirectoryNotFoundException($"Directory could not be verified after creation: '{targetPath}'");

                if (isRoot)
                    WriteIgnoreMarker(targetPath);
                return true;
            }
            catch (Exception exception)
            {
                if (isRoot)
                    session.UnavailableRoots.TryAdd(targetPath, exception.Message);
                logger.LogWarning("VFS: Failed to create {Kind}directory '{Path}' -> {Message}", isRoot ? "root " : "", targetPath, exception.Message);
                return false;
            }
        }));
        return lazyCreated.Value;
    }

    /// <summary>Checks whether a VFS root disappeared mid-build and records it in <see cref="VfsBuildSession.UnavailableRoots"/> to stop further error spam.</summary>
    /// <param name="session">The active build session.</param>
    /// <param name="rootPath">The VFS root directory path.</param>
    /// <returns><c>true</c> if the root is unavailable; otherwise, <c>false</c>.</returns>
    private bool IsRootUnavailable(VfsBuildSession session, string rootPath)
    {
        if (session.UnavailableRoots.ContainsKey(rootPath))
            return true;

        if (session.SettingsSnapshot.Advanced.DisableVfsGeneration || fileSystem.DirectoryExists(rootPath))
            return false;

        session.UnavailableRoots.TryAdd(rootPath, "Directory no longer exists or drive disconnected during build.");
        logger.LogError("VFS: Root directory '{Path}' became unavailable mid-build -> skipping remaining links for this root.", rootPath);
        return true;
    }

    /// <summary>Computes the collision version index and peer flag for a file mapping within its coordinate/variation bucket.</summary>
    /// <param name="state">The active series build state.</param>
    /// <param name="versionCounters">Mutable version counter dictionary keyed by coordinate and variation state.</param>
    /// <param name="mapping">The file mapping being evaluated.</param>
    /// <param name="hasPeer">Outputs <c>true</c> if multiple mappings share the same coordinate and variation bucket.</param>
    /// <returns>The 1-based duplicate version index, or <c>null</c> if not applicable.</returns>
    private static int? GetNextVersionIndex(SeriesBuildState state, Dictionary<(int Season, int Episode, bool IsVariation), int> versionCounters, MapHelper.FileMapping mapping, out bool hasPeer)
    {
        var key = (mapping.Coords.Season, mapping.Coords.Episode, mapping.IsVariation);
        hasPeer = state.CoordCounts.TryGetValue(key, out var count) && count > 1;
        return (hasPeer && !mapping.PartIndex.HasValue && versionCounters.TryGetValue(key, out var version)) ? (versionCounters[key] = version + 1) - 1 : null;
    }

    /// <summary>Builds a filename for extra content (trailers, credits, etc.) using special type prefixes and title metadata.</summary>
    /// <param name="mapping">The mapping containing coordinates and metadata.</param>
    /// <param name="extra">A tuple containing the target folder and the Plex extra subtype.</param>
    /// <param name="padding">The number of digits to pad the extra number with.</param>
    /// <param name="extension">The file extension (including the dot).</param>
    /// <param name="seriesTitle">The display title of the parent series used for name resolution.</param>
    /// <param name="partIndex">Optional 1-based index for multi-part extras.</param>
    /// <param name="partCount">Optional total number of parts for multi-part extras.</param>
    /// <param name="versionIndex">Optional version index for duplicate extras.</param>
    /// <param name="isVariation">Whether the file is marked as a variation in Shoko.</param>
    /// <returns>A sanitized and formatted filename string for Plex extras (e.g., "C01 ❯ Episode Title [variation].mkv").</returns>
    private string BuildExtrasFileName(
        MapHelper.FileMapping mapping,
        (string Folder, string Subtype) extra,
        int padding,
        string extension,
        string seriesTitle,
        int? partIndex = null,
        int? partCount = null,
        int? versionIndex = null,
        bool isVariation = false
    )
    {
        string episode = s_extraTypePrefixes.TryGetValue(extra.Subtype, out var prefix) ? prefix + mapping.Coords.Episode.ToString($"D{padding}") : mapping.Coords.Episode.ToString($"D{padding}");
        int totalParts = partCount ?? mapping.PartCount;
        string part = totalParts > 1 ? $"-pt{partIndex ?? mapping.PartIndex}" : (versionIndex.HasValue ? $"-dup{versionIndex}" : "");

        string name = $"{episode}{part} ❯ {VfsHelper.CleanEpisodeTitleForFilename(TextHelper.ResolveEpisodeTitle(mapping.PrimaryEpisode, seriesTitle, metadataService: metadataService))}";
        if (isVariation)
            name += "[variation]";
        return VfsHelper.SanitizeName(name + extension);
    }

    /// <summary>Validates destination uniqueness, creates the VFS symlink, and updates build counters and blueprint callbacks.</summary>
    /// <param name="state">The active series build state.</param>
    /// <param name="sourcePath">Physical source video path.</param>
    /// <param name="destinationFilePath">Target VFS symlink path.</param>
    /// <param name="rootPath">The VFS root path for blueprint registration.</param>
    /// <param name="seasonLabel">The blueprint season label.</param>
    /// <param name="fileName">The symlink filename.</param>
    /// <returns><c>true</c> if the link exists or was created successfully; otherwise, <c>false</c>.</returns>
    private bool TryCreateMappedVideoLink(SeriesBuildState state, string sourcePath, string destinationFilePath, string rootPath, string seasonLabel, string fileName)
    {
        if (state.ExpectedFiles.Contains(destinationFilePath))
        {
            state.Skipped++;
            state.SkippedDetails.Add($"[Duplicate Destination] {state.Series.GetDisplayTitle()} [{state.Series.LocalID}] -> {destinationFilePath}");
            return false;
        }

        string? linkError = null;
        if (
            VfsShared.TryCreateLink(
                sourcePath,
                destinationFilePath,
                logger,
                fileSystem,
                skipExistenceCheck: state.SkipCheck,
                onError: reason => linkError = reason,
                onLinkCreated: isHardLink => RecordLinkType(state, isHardLink),
                skipParentDirCheck: true
            )
        )
        {
            state.Created++;
            state.VideoLinks++;
            state.Planned++;
            state.PerRootLinks[rootPath] = state.PerRootLinks.GetValueOrDefault(rootPath, 0) + 1;
            state.ExpectedFiles.Add(destinationFilePath);
            state.OnLink?.Invoke(rootPath, seasonLabel, fileName, sourcePath);
            return true;
        }

        state.Skipped++;
        if (!IsRootUnavailable(state.Session, rootPath))
            state.Errors.Add(linkError != null ? $"Link failed: {sourcePath} -> {destinationFilePath} ({linkError})" : $"Link failed: {sourcePath} -> {destinationFilePath}");
        return false;
    }

    /// <summary>Queues series-level metadata directories (including season-subfolder parents) and links episode-level sidecar metadata for a newly created video symlink.</summary>
    /// <param name="state">The active series build state.</param>
    /// <param name="sourcePath">Absolute path to the physical source video file.</param>
    /// <param name="destinationSeriesDir">Target VFS series or movie root folder.</param>
    /// <param name="destinationEpisodeDir">Target VFS season or movie folder for episode sidecars.</param>
    /// <param name="destinationFilePath">Target VFS video symlink path.</param>
    /// <param name="importRoot">The physical import root path.</param>
    /// <param name="physicalImportRoot">The physical managed folder root used to guard parent-folder traversal.</param>
    /// <param name="seriesSeasonLabel">Blueprint season label for series-level metadata.</param>
    /// <param name="episodeSeasonLabel">Blueprint season label for episode-level sidecars.</param>
    /// <param name="isPrimary">Whether this file belongs to the primary series in the override group.</param>
    private void LinkLocalMetadataForFile(
        SeriesBuildState state,
        string sourcePath,
        string destinationSeriesDir,
        string destinationEpisodeDir,
        string destinationFilePath,
        string importRoot,
        string physicalImportRoot,
        string seriesSeasonLabel,
        string episodeSeasonLabel,
        bool isPrimary
    )
    {
        string sourceDir = Path.GetDirectoryName(sourcePath)!;
        if (state.LinkedSeriesMetaDirs.Add($"{sourceDir}\0{destinationSeriesDir}"))
            state.PendingSeriesMetaDirs.Add((sourceDir, destinationSeriesDir, importRoot, seriesSeasonLabel, isPrimary));

        // When episodes sit inside a Season/Specials subfolder, also queue the series root folder one level above
        if (VfsHelper.TryGetSeasonParentDirectory(sourceDir, physicalImportRoot, out string parentDir) && state.LinkedSeriesMetaDirs.Add($"{parentDir}\0{destinationSeriesDir}"))
            state.PendingSeriesMetaDirs.Add((parentDir, destinationSeriesDir, importRoot, seriesSeasonLabel, isPrimary));

        assetLinker.LinkEpisodeMetadata(
            sourcePath,
            sourceDir,
            Path.GetFileNameWithoutExtension(destinationFilePath),
            destinationEpisodeDir,
            state.Session.SubtitleFileCache,
            state.Session.AttachmentDirCache,
            ref state.Planned,
            ref state.Skipped,
            state.Errors,
            ref state.Created,
            (name, source) =>
            {
                state.SidecarLinks++;
                state.PerRootLinks[importRoot] = state.PerRootLinks.GetValueOrDefault(importRoot, 0) + 1;
                state.ExpectedFiles.Add(Path.Combine(destinationEpisodeDir, name));
                state.OnLink?.Invoke(importRoot, episodeSeasonLabel, name, source);
            },
            state.SkipCheck,
            isHardLink => RecordLinkType(state, isHardLink)
        );
    }

    /// <summary>Links queued series-level metadata directories, prioritizing primary series folders ahead of secondary override folders.</summary>
    /// <param name="state">The active series build state.</param>
    private void FlushSeriesMetadataLinks(SeriesBuildState state)
    {
        foreach (var (sourceDir, destinationSeriesDir, importRoot, seriesSeasonLabel, _) in state.PendingSeriesMetaDirs.OrderByDescending(item => item.IsPrimary))
            assetLinker.LinkSeriesMetadata(
                sourceDir,
                destinationSeriesDir,
                state.VideoBaseNames,
                state.Session.MetadataFileCache,
                ref state.Planned,
                ref state.Created,
                state.ExpectedFiles,
                (name, source) =>
                {
                    state.SidecarLinks++;
                    state.PerRootLinks[importRoot] = state.PerRootLinks.GetValueOrDefault(importRoot, 0) + 1;
                    state.ExpectedFiles.Add(Path.Combine(destinationSeriesDir, name));
                    state.OnLink?.Invoke(importRoot, seriesSeasonLabel, name, source);
                },
                state.SkipCheck,
                isHardLink => RecordLinkType(state, isHardLink)
            );
        state.PendingSeriesMetaDirs.Clear();
    }

    /// <summary>Increments the hardlink or symlink counter on <paramref name="state"/> based on the created link type.</summary>
    /// <param name="state">The active series build state.</param>
    /// <param name="isHardLink"><c>true</c> if a hard link was created; <c>false</c> for a symbolic link.</param>
    private static void RecordLinkType(SeriesBuildState state, bool isHardLink)
    {
        if (isHardLink)
            state.Hardlinks++;
        else
            state.Symlinks++;
    }

    #endregion
}
