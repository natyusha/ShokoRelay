using System.Text;
using Shoko.Abstractions.FileSystem;
using Shoko.Abstractions.Video.Services;

namespace ShokoRelay.AnimeThemes;

/// <summary>Provides operations for building and applying mappings between anime theme files and AniDB/video identifiers.</summary>
/// <param name="apiClient">AnimeThemes API client.</param>
/// <param name="httpClient">HTTP client.</param>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="videoService">Shoko video service.</param>
/// <param name="fileSystem">Shoko file system service.</param>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="logger">Logger instance.</param>
public partial class AnimeThemesMapping(
    AnimeThemesApi apiClient,
    HttpClient httpClient,
    IMetadataService metadataService,
    IVideoService videoService,
    IFileSystem fileSystem,
    ConfigProvider configProvider,
    ILogger<AnimeThemesMapping> logger
)
{
    #region Setup

    private readonly AnimeThemesApi _apiClient = apiClient;

    /// <summary>Semaphore preventing concurrent AnimeThemes mapping build runs without blocking VFS operations.</summary>
    public readonly SemaphoreSlim MapBuildLock = new(1, 1);

    /// <summary>Monotonically incremented counter tracking mapping CSV updates for instant player cache invalidation.</summary>
    private static long s_mappingVersion;

    /// <summary>Monotonically incremented counter tracking WebM cache updates for instant player cache invalidation.</summary>
    private static long s_webmCacheVersion;

    /// <summary>Gets the current monotonic mapping CSV version.</summary>
    public static long MappingVersion => Volatile.Read(ref s_mappingVersion);

    /// <summary>Gets the current monotonic WebM cache version.</summary>
    public static long WebmCacheVersion => Volatile.Read(ref s_webmCacheVersion);

    #endregion

    #region Public API

    /// <summary>Loads the AnimeThemes mapping entries indexed by AniDB anime ID.</summary>
    /// <param name="configDirectory">The plugin configuration directory path.</param>
    /// <returns>A lookup mapping AniDB anime IDs to their parsed mapping entries.</returns>
    public static ILookup<int, AnimeThemesMappingEntry> LoadMappingLookup(string configDirectory)
    {
        string mapPath = Path.Combine(configDirectory, ShokoRelayConstants.FileAtMapping);
        if (!File.Exists(mapPath))
            return Enumerable.Empty<AnimeThemesMappingEntry>().ToLookup(static entry => entry.AniDbId);

        try
        {
            return AnimeThemesHelper.ParseMappingContentWithComments(VfsShared.ReadAllTextShared(mapPath)).Entries.Where(static entry => entry.AniDbId > 0).ToLookup(static entry => entry.AniDbId);
        }
        catch
        {
            return Enumerable.Empty<AnimeThemesMappingEntry>().ToLookup(static entry => entry.AniDbId);
        }
    }

    /// <summary>Download the mapping file from a direct raw URL and save it.</summary>
    /// <param name="rawUrl">Raw URL to download from.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The count of parsed entries imported, or 0 if empty or failed.</returns>
    public async Task<int> ImportMappingFromUrlAsync(string rawUrl, CancellationToken cancellationToken = default)
    {
        try
        {
            var content = await httpClient.GetStringAsync(rawUrl, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(content))
                return 0;

            await VfsShared.VfsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await VfsShared.WriteTextAtomicAsync(Path.Combine(configProvider.ConfigDirectory, ShokoRelayConstants.FileAtMapping), content, cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref s_mappingVersion);
            }
            finally
            {
                VfsShared.VfsLock.Release();
            }

            return AnimeThemesHelper.ParseMappingContentWithComments(content).Entries.Count;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "AnimeThemes Map: Failed to import mapping from URL");
            return 0;
        }
    }

    /// <summary>Scan configured import roots for AnimeThemes files and write a mapping CSV without holding the VFS lock during API queries.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    /// <returns>A build result with statistics.</returns>
    public async Task<AnimeThemesMappingBuildResult> BuildMappingFileAsync(CancellationToken cancellationToken = default, IProgress<decimal>? progress = null)
    {
        logger.LogInformation("AnimeThemes Map: Starting mapping task...");

        bool startedTask = TaskHelper.StartTask(ShokoRelayConstants.TaskAtMapBuild);
        try
        {
            var roots = VfsShared.GetAnimeThemesDirectories(videoService, onlyVfsEnabled: true, requireExists: true, fileSystem: fileSystem);
            if (roots.Count == 0)
                throw new DirectoryNotFoundException("AnimeThemes root folder not found");

            string mapPath = Path.Combine(configProvider.ConfigDirectory, ShokoRelayConstants.FileAtMapping);
            List<string> existingComments;
            List<AnimeThemesMappingEntry> parsedEntries;

            await VfsShared.VfsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                (existingComments, parsedEntries) = await ReadMappingFileAsync(mapPath, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                VfsShared.VfsLock.Release();
            }

            var entries = new List<AnimeThemesMappingEntry>();
            var existing = new Dictionary<string, AnimeThemesMappingEntry>(StringComparer.OrdinalIgnoreCase);
            var existingByFilename = new Dictionary<string, AnimeThemesMappingEntry>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in parsedEntries)
            {
                existing.TryAdd(entry.FilePath, entry);
                existingByFilename.TryAdd(Path.GetFileName(entry.FilePath), entry);
            }

            var filesBag = new ConcurrentBag<(string File, string RelativePath)>();
            var listingOptions = new FileSystemListingOptions
            {
                Recursive = true,
                Extensions = [".webm"],
                Filter = entry => !entry.IsDirectory || !entry.Name.Equals("misc", StringComparison.OrdinalIgnoreCase),
            };

            Parallel.ForEach(roots, DefaultParallelOptions(cancellationToken), root =>
            {
                try
                {
                    foreach (var file in fileSystem.GetFilePaths(root, listingOptions, cancellationToken))
                        filesBag.Add((file, "/" + Path.GetRelativePath(root, file).ToForwardSlashes()));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(exception, "AnimeThemes Map: Skipping unreachable root -> {Root}", root);
                }
            });

            var uniqueFiles = filesBag.DistinctBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
            var toProcess = new List<(string File, string RelativePath)>();

            var (reusedByPath, reusedByFilename) = (0, 0);
            foreach (var (file, relativePath) in uniqueFiles)
            {
                if (existing.TryGetValue(relativePath, out var oldEntry) && oldEntry.AniDbId > 0)
                {
                    entries.Add(oldEntry);
                    reusedByPath++;
                }
                else if (existingByFilename.TryGetValue(Path.GetFileName(file), out var oldByName) && oldByName.AniDbId > 0)
                {
                    entries.Add(oldByName with { FilePath = relativePath });
                    reusedByFilename++;
                }
                else
                    toProcess.Add((file, relativePath));
            }

            logger.LogInformation("AnimeThemes Map: Found {TotalCount} total files ({CachedCount} cached, {PendingCount} pending mapping resolution)...", uniqueFiles.Count, entries.Count, toProcess.Count);

            int reusedCount = entries.Count;
            var errorsBag = new ConcurrentBag<(int Year, string FilePath, string Message)>();
            var newMappingsBag = new ConcurrentBag<(int Year, string FilePath, string Message)>();
            var (errors, newlyMapped, missingAnidbId) = (0, 0, 0);
            bool wasCancelled = false;
            var itemProgress = progress.Throttle().ForItems(toProcess.Count);
            itemProgress.Report(0);

            try
            {
                await Parallel
                    .ForEachAsync(toProcess, DefaultParallelOptions(cancellationToken), async (item, token) =>
                    {
                        try
                        {
                            int year = GetYearForSort(item.RelativePath);
                            var (lookup, idMissing) = await FetchMetadataAsync(Path.GetFileName(item.File), null, token).ConfigureAwait(false);
                            if (lookup == null)
                            {
                                string errorMessage = $"Missing metadata for {item.RelativePath}";
                                errorsBag.Add((year, item.RelativePath, errorMessage));
                                logger.LogWarning("AnimeThemes Map: Failed to map '{Path}' -> Metadata missing", item.RelativePath);
                                Interlocked.Increment(ref errors);
                                return;
                            }

                            lock (entries)
                                entries.Add(new AnimeThemesMappingEntry(item.RelativePath, lookup));

                            if (idMissing)
                            {
                                Interlocked.Increment(ref missingAnidbId);
                                errorsBag.Add((year, item.RelativePath, $"AniDB ID still missing on AnimeThemes for {item.RelativePath}"));
                                logger.LogWarning("AnimeThemes Map: Recorded '{Path}' with missing AniDB ID", item.RelativePath);
                            }
                            else
                            {
                                Interlocked.Increment(ref newlyMapped);
                                string mapMessage = $"Mapped: {item.RelativePath} -> VideoID: {lookup.VideoId}, AniDB ID: {lookup.AniDbId}";
                                newMappingsBag.Add((year, item.RelativePath, mapMessage));
                                logger.LogDebug("AnimeThemes Map: Mapped '{Path}' -> VideoID: {VideoId}, AniDB ID: {AnidbId}", item.RelativePath, lookup.VideoId, lookup.AniDbId);
                            }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception exception)
                        {
                            int year = GetYearForSort(item.RelativePath);
                            string errorMessage = $"{item.RelativePath}: {exception.Message}";
                            errorsBag.Add((year, item.RelativePath, errorMessage));
                            logger.LogWarning(exception, "AnimeThemes Map: Exception mapping '{Path}' -> {Error}", item.RelativePath, exception.Message);
                            Interlocked.Increment(ref errors);
                        }
                        finally
                        {
                            itemProgress.Increment();
                        }
                    })
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                wasCancelled = true;
                logger.LogInformation("AnimeThemes Map: Cancelled -> flushing {Count} resolved mapping entries to disk...", entries.Count);
            }

            List<AnimeThemesMappingEntry> finalEntries;
            await VfsShared.VfsLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                // Re-read the mapping CSV before writing so entries added or updated during the crawl are preserved
                var (latestComments, latestEntries) = await ReadMappingFileAsync(mapPath, CancellationToken.None).ConfigureAwait(false);
                var mergedByPath = new Dictionary<string, AnimeThemesMappingEntry>(StringComparer.OrdinalIgnoreCase);

                foreach (var entry in entries)
                    mergedByPath[entry.FilePath] = entry;

                foreach (var latestEntry in latestEntries)
                    if (!mergedByPath.TryGetValue(latestEntry.FilePath, out var currentEntry) || (latestEntry.AniDbId > 0 && currentEntry.AniDbId <= 0))
                        mergedByPath[latestEntry.FilePath] = latestEntry;

                finalEntries = await SaveMappingFileAsync(mapPath, latestComments.Count > 0 ? latestComments : existingComments, mergedByPath.Values, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                VfsShared.VfsLock.Release();
            }

            if (wasCancelled)
                throw new OperationCanceledException(cancellationToken);

            logger.LogInformation("AnimeThemes Map: Finished mapping task -> {Count} entries written.", finalEntries.Count);
            List<string> finalMessages =
            [
                .. errorsBag.OrderBy(errorItem => errorItem.Year).ThenBy(errorItem => errorItem.FilePath).Select(errorItem => errorItem.Message),
                .. newMappingsBag.OrderBy(mappingItem => mappingItem.Year).ThenBy(mappingItem => mappingItem.FilePath).Select(mappingItem => mappingItem.Message),
            ];
            return new AnimeThemesMappingBuildResult(mapPath, finalEntries.Count, reusedCount, errors, finalMessages, reusedByPath, reusedByFilename, newlyMapped, missingAnidbId);
        }
        finally
        {
            if (startedTask)
                TaskHelper.FinishTask(ShokoRelayConstants.TaskAtMapBuild);
        }
    }

    /// <summary>Resolves metadata, appends newly downloaded theme entries to the mapping CSV, self-heals stuck entries, and applies VFS links for affected Shoko series.</summary>
    /// <param name="newFiles">Collection of relative file paths and filenames to map.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Count of new and self-healed mapping entries successfully written.</returns>
    public async Task<int> AppendEntriesToMappingFileAsync(IReadOnlyCollection<(string FilePath, string FileName)> newFiles, CancellationToken cancellationToken = default)
    {
        if (newFiles.Count == 0)
            return 0;

        string mapPath = Path.Combine(configProvider.ConfigDirectory, ShokoRelayConstants.FileAtMapping);
        var existingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await VfsShared.VfsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (_, initialEntries) = await ReadMappingFileAsync(mapPath, cancellationToken).ConfigureAwait(false);
            foreach (var entry in initialEntries)
                if (entry.AniDbId > 0)
                    existingPaths.Add(entry.FilePath);
        }
        finally
        {
            VfsShared.VfsLock.Release();
        }

        var resolvedEntries = new List<AnimeThemesMappingEntry>();
        foreach (var (relativePath, fileName) in newFiles)
        {
            if (existingPaths.Contains(relativePath))
                continue;

            try
            {
                var (lookup, _) = await FetchMetadataAsync(fileName, null, cancellationToken).ConfigureAwait(false);
                if (lookup != null)
                {
                    resolvedEntries.Add(new AnimeThemesMappingEntry(relativePath, lookup));
                    existingPaths.Add(relativePath);
                    if (lookup.AniDbId > 0)
                        logger.LogInformation("AnimeThemes Map: Auto-mapped '{Path}' -> VideoID: {VideoId}, AniDB ID: {AnidbId}", relativePath, lookup.VideoId, lookup.AniDbId);
                    else
                        logger.LogWarning("AnimeThemes Map: Recorded '{Path}' with missing AniDB ID", relativePath);
                }
                else
                    logger.LogWarning("AnimeThemes Map: Failed to auto-map '{Path}' -> Metadata missing", relativePath);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "AnimeThemes Map: Exception auto-mapping '{Path}'", relativePath);
            }
        }

        int addedCount = 0;
        var affectedAniDbIds = new HashSet<int>();
        if (resolvedEntries.Count > 0)
        {
            await VfsShared.VfsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var (latestComments, entries) = await ReadMappingFileAsync(mapPath, cancellationToken).ConfigureAwait(false);
                var existingByPath = entries.ToDictionary(entry => entry.FilePath, StringComparer.OrdinalIgnoreCase);

                foreach (var entry in resolvedEntries)
                {
                    if (existingByPath.TryGetValue(entry.FilePath, out var existingEntry))
                    {
                        if (existingEntry.AniDbId > 0)
                            continue;
                        entries.Remove(existingEntry);
                    }

                    entries.Add(entry);
                    existingByPath[entry.FilePath] = entry;
                    addedCount++;
                    if (entry.AniDbId > 0)
                        affectedAniDbIds.Add(entry.AniDbId);
                }

                if (addedCount > 0)
                {
                    await SaveMappingFileAsync(mapPath, latestComments, entries, cancellationToken).ConfigureAwait(false);
                    logger.LogInformation("AnimeThemes Map: Appended {Count} new entries to mapping file.", addedCount);
                }
            }
            finally
            {
                VfsShared.VfsLock.Release();
            }
        }

        var skippedHealPaths = resolvedEntries.Where(static entry => entry.AniDbId <= 0).Select(static entry => entry.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var healedAniDbIds = await HealMissingAniDbIdsAsync(cancellationToken, holdsVfsLock: false, skippedHealPaths).ConfigureAwait(false);
        foreach (int healedAniDbId in healedAniDbIds)
            affectedAniDbIds.Add(healedAniDbId);

        // Apply VFS links and update webm_animethemes.cache for newly mapped or healed Shoko series so they appear immediately in the Player
        var refreshSeriesIds = affectedAniDbIds.Select(anidbId => metadataService.GetShokoSeriesByAnidbID(anidbId)?.LocalID).OfType<int>().Distinct().ToList();
        if (refreshSeriesIds.Count > 0)
        {
            await VfsShared.VfsLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await ApplyMappingAsync(refreshSeriesIds, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                VfsShared.VfsLock.Release();
            }
        }

        return addedCount + healedAniDbIds.Count;
    }

    /// <summary>Re-queries GraphQL metadata for mapping entries stuck with <c>AniDbId &lt;= 0</c>, updates the CSV atomically, and returns the repaired AniDB IDs.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="holdsVfsLock">When <c>true</c>, assumes the caller already holds <see cref="VfsShared.VfsLock"/>.</param>
    /// <param name="skipPaths">Optional set of relative paths already queried in the current run to avoid duplicate API requests.</param>
    /// <returns>A list of AniDB IDs for each repaired entry.</returns>
    private async Task<List<int>> HealMissingAniDbIdsAsync(CancellationToken cancellationToken = default, bool holdsVfsLock = false, IReadOnlySet<string>? skipPaths = null)
    {
        string mapPath = Path.Combine(configProvider.ConfigDirectory, ShokoRelayConstants.FileAtMapping);
        List<AnimeThemesMappingEntry> missingEntries;

        if (!holdsVfsLock)
            await VfsShared.VfsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (_, initialEntries) = await ReadMappingFileAsync(mapPath, cancellationToken).ConfigureAwait(false);
            missingEntries = [.. initialEntries.Where(entry => entry.AniDbId <= 0 && (skipPaths == null || !skipPaths.Contains(entry.FilePath)))];
        }
        finally
        {
            if (!holdsVfsLock)
                VfsShared.VfsLock.Release();
        }

        if (missingEntries.Count == 0)
            return [];

        var healedByPath = new Dictionary<string, AnimeThemesMappingEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var staleEntry in missingEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var (lookup, _) = await FetchMetadataAsync(Path.GetFileName(staleEntry.FilePath), null, cancellationToken).ConfigureAwait(false);
                if (lookup is { AniDbId: > 0 })
                    healedByPath[staleEntry.FilePath] = new AnimeThemesMappingEntry(staleEntry.FilePath, lookup);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogDebug(exception, "AnimeThemes Map: Self-heal lookup failed for '{Path}'", staleEntry.FilePath);
            }
        }

        if (healedByPath.Count == 0)
            return [];

        var healedAniDbIds = new List<int>();
        if (!holdsVfsLock)
            await VfsShared.VfsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (latestComments, entries) = await ReadMappingFileAsync(mapPath, cancellationToken).ConfigureAwait(false);
            int healedCount = 0;

            for (int entryIndex = 0; entryIndex < entries.Count; entryIndex++)
                if (entries[entryIndex].AniDbId <= 0 && healedByPath.TryGetValue(entries[entryIndex].FilePath, out var healedEntry))
                {
                    entries[entryIndex] = healedEntry;
                    healedAniDbIds.Add(healedEntry.AniDbId);
                    healedCount++;
                    logger.LogInformation(
                        "AnimeThemes Map: Self-healed missing AniDB ID for '{Path}' -> VideoID: {VideoId}, AniDB ID: {AnidbId}",
                        healedEntry.FilePath,
                        healedEntry.VideoId,
                        healedEntry.AniDbId
                    );
                }

            if (healedCount > 0)
                await SaveMappingFileAsync(mapPath, latestComments, entries, cancellationToken).ConfigureAwait(false);

            return healedAniDbIds;
        }
        finally
        {
            if (!holdsVfsLock)
                VfsShared.VfsLock.Release();
        }
    }

    /// <summary>Tests, resolves, or updates mapping fields for a specific webm filename without redownloading, with optional persistence and AniDB ID override.</summary>
    /// <param name="webmFileName">The webm filename or relative path.</param>
    /// <param name="save">Whether to save the resolved mapping to anidb_animethemes_xrefs.csv.</param>
    /// <param name="overrideAnidbId">Optional AniDB ID override.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A tuple containing the mapping entry, error message, generated filename, save status, and list of updated fields.</returns>
    public async Task<(AnimeThemesMappingEntry? entry, string? error, string filename, bool wasSaved, List<string> changedFields)> ProcessSingleMappingAsync(
        string webmFileName,
        bool save = false,
        int? overrideAnidbId = null,
        CancellationToken cancellationToken = default
    )
    {
        if (
            string.IsNullOrWhiteSpace(webmFileName)
            || webmFileName.IndexOfAny(['\r', '\n', ',']) >= 0
            || webmFileName.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Contains("..", StringComparer.Ordinal)
        )
            return (null, "Invalid filename or path.", webmFileName, false, []);

        string fileName = Path.GetFileName(webmFileName);
        var (lookup, idMissing) = await FetchMetadataAsync(fileName, overrideAnidbId, cancellationToken).ConfigureAwait(false);
        if (lookup == null)
            return (null, "Missing metadata on AnimeThemes", webmFileName, false, []);

        string mapPath = Path.Combine(configProvider.ConfigDirectory, ShokoRelayConstants.FileAtMapping);
        await VfsShared.VfsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (existingComments, entries) = await ReadMappingFileAsync(mapPath, cancellationToken).ConfigureAwait(false);
            string relativePath = webmFileName.StartsWith('/') ? webmFileName : "";
            AnimeThemesMappingEntry? match = entries.FirstOrDefault(entry =>
                string.Equals(Path.GetFileName(entry.FilePath), fileName, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(relativePath) && string.Equals(entry.FilePath, relativePath, StringComparison.OrdinalIgnoreCase))
            );
            if (string.IsNullOrEmpty(relativePath) && match != null)
                relativePath = match.FilePath;

            if (string.IsNullOrEmpty(relativePath))
            {
                var matchedFile = VfsShared
                    .GetAnimeThemesDirectories(videoService, onlyVfsEnabled: true, requireExists: true, fileSystem: fileSystem)
                    .Select(dir =>
                        (
                            Root: dir,
                            File: fileSystem
                                .GetFilePaths(
                                    dir,
                                    new FileSystemListingOptions { Recursive = true, Filter = entry => entry.IsDirectory || entry.Name.Equals(fileName, StringComparison.OrdinalIgnoreCase) },
                                    cancellationToken
                                )
                                .FirstOrDefault()
                        )
                    )
                    .FirstOrDefault(candidate => candidate.File != null);

                if (matchedFile.File != null)
                    relativePath = "/" + Path.GetRelativePath(matchedFile.Root, matchedFile.File).ToForwardSlashes();
            }

            if (string.IsNullOrEmpty(relativePath))
                relativePath = "/unknown/" + fileName;

            // Preserve existing AniDB ID if already mapped and AnimeThemes still lacks the resource link
            int effectiveAnidbId = overrideAnidbId ?? (lookup.AniDbId > 0 ? lookup.AniDbId : (match?.AniDbId ?? 0));
            var effectiveLookup = lookup with { AniDbId = effectiveAnidbId };
            var entry = new AnimeThemesMappingEntry(relativePath, effectiveLookup);
            string generatedFileName = AnimeThemesHelper.BuildNewFileName(effectiveLookup, Path.GetExtension(fileName));

            var changedFields = new List<string>();
            if (match != null)
            {
                if (match.AniDbId != entry.AniDbId)
                    changedFields.Add($"AniDbId: {match.AniDbId} -> {entry.AniDbId}");
                if (!string.Equals(match.SongTitle, entry.SongTitle, StringComparison.Ordinal))
                    changedFields.Add($"SongTitle: \"{match.SongTitle}\" -> \"{entry.SongTitle}\"");
                if (!string.Equals(match.ArtistName, entry.ArtistName, StringComparison.Ordinal))
                    changedFields.Add($"ArtistName: \"{match.ArtistName}\" -> \"{entry.ArtistName}\"");
                if (match.Nc != entry.Nc)
                    changedFields.Add($"NC: {match.Nc} -> {entry.Nc}");
                if (!string.Equals(match.Slug, entry.Slug, StringComparison.Ordinal))
                    changedFields.Add($"Slug: {match.Slug} -> {entry.Slug}");
                if (match.Version != entry.Version)
                    changedFields.Add($"Version: {match.Version} -> {entry.Version}");
                if (match.Lyrics != entry.Lyrics)
                    changedFields.Add($"Lyrics: {match.Lyrics} -> {entry.Lyrics}");
                if (match.Subbed != entry.Subbed)
                    changedFields.Add($"Subbed: {match.Subbed} -> {entry.Subbed}");
                if (match.Uncen != entry.Uncen)
                    changedFields.Add($"Uncen: {match.Uncen} -> {entry.Uncen}");
                if (match.NSFW != entry.NSFW)
                    changedFields.Add($"NSFW: {match.NSFW} -> {entry.NSFW}");
                if (match.Spoiler != entry.Spoiler)
                    changedFields.Add($"Spoiler: {match.Spoiler} -> {entry.Spoiler}");
                if (!string.Equals(match.Source, entry.Source, StringComparison.Ordinal))
                    changedFields.Add($"Source: {match.Source} -> {entry.Source}");
                if (match.Resolution != entry.Resolution)
                    changedFields.Add($"Resolution: {match.Resolution} -> {entry.Resolution}");
                if (!string.Equals(match.Episodes, entry.Episodes, StringComparison.Ordinal))
                    changedFields.Add($"Episodes: \"{match.Episodes}\" -> \"{entry.Episodes}\"");
                if (!string.Equals(match.Overlap, entry.Overlap, StringComparison.Ordinal))
                    changedFields.Add($"Overlap: {match.Overlap} -> {entry.Overlap}");
            }

            if (!save)
                return (entry, idMissing && effectiveAnidbId <= 0 ? "AniDB ID missing on AnimeThemes" : null, generatedFileName, false, changedFields);

            entries.RemoveAll(existingEntry =>
                string.Equals(existingEntry.FilePath, relativePath, StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetFileName(existingEntry.FilePath), fileName, StringComparison.OrdinalIgnoreCase)
            );
            entries.Add(entry);

            await SaveMappingFileAsync(mapPath, existingComments, entries, cancellationToken).ConfigureAwait(false);

            if (changedFields.Count > 0)
                logger.LogInformation("AnimeThemes Map: Updated {Count} field(s) for '{Path}': {Fields}", changedFields.Count, relativePath, string.Join(", ", changedFields));
            else
                logger.LogInformation("AnimeThemes Map: Saved mapping for '{Path}' -> VideoID: {VideoId}, AniDB ID: {AnidbId}", relativePath, effectiveLookup.VideoId, effectiveLookup.AniDbId);

            // If the entry has a valid AniDB ID (or changed from a previous one), refresh the affected VFS symlinks immediately so the change is visible in Plex
            var refreshIds = new List<int>();
            if (match != null && match.AniDbId > 0 && match.AniDbId != entry.AniDbId && metadataService.GetShokoSeriesByAnidbID(match.AniDbId) is { } previousSeries)
                refreshIds.Add(previousSeries.LocalID);
            if (entry.AniDbId > 0 && metadataService.GetShokoSeriesByAnidbID(entry.AniDbId) is { } shokoSeries)
                refreshIds.Add(shokoSeries.LocalID);
            if (refreshIds.Count > 0)
                await ApplyMappingAsync(refreshIds, CancellationToken.None).ConfigureAwait(false);

            return (entry, null, generatedFileName, true, changedFields);
        }
        finally
        {
            VfsShared.VfsLock.Release();
        }
    }

    #endregion

    #region Metadata Fetching

    /// <summary>Fetches the theme metadata for a specific video filename.</summary>
    /// <param name="fileName">The basename of the video file.</param>
    /// <param name="overrideAnidbId">Optional manual AniDB ID override.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A tuple containing the mapped metadata lookup and a boolean indicating if the AniDB ID was missing.</returns>
    private async Task<(AnimeThemesVideoLookup? lookup, bool idMissing)> FetchMetadataAsync(string fileName, int? overrideAnidbId = null, CancellationToken cancellationToken = default)
    {
        var videoEntry = await _apiClient.FetchVideoWithArtistsAsync(fileName, cancellationToken).ConfigureAwait(false);
        if (videoEntry == null)
            return (null, false);
        var first = videoEntry.Entries?.Nodes?.FirstOrDefault();
        if (first?.Theme == null)
            return (null, false);

        string[] seasonOrder = ["Winter", "Spring", "Summer", "Fall"];
        var allAnime = videoEntry.Entries?.Nodes?.Select(entry => entry.Theme?.Anime).Where(anime => anime != null).ToList() ?? [];

        var best = allAnime
            .Select(entry => new
            {
                Entry = entry,
                Year = entry!.Year ?? 9999,
                SeasonOrder = entry.Season != null && Array.FindIndex(seasonOrder, season => string.Equals(season, entry.Season, StringComparison.OrdinalIgnoreCase)) is int seasonIndex && seasonIndex >= 0
                    ? seasonIndex
                    : 9999,
                Ids = entry
                    .ResourcesV2?.Where(resource => string.Equals(resource.Site, "ANIDB", StringComparison.OrdinalIgnoreCase) && resource.ExternalId is > 0)
                    .Select(resource => resource.ExternalId!.Value)
                    .OrderBy(id => id)
                    .ToList(),
            })
            .Where(candidate => candidate.Ids?.Count > 0)
            .OrderBy(candidate => candidate.Year)
            .ThenBy(candidate => candidate.SeasonOrder)
            .ThenBy(candidate => candidate.Ids?.FirstOrDefault() ?? 9999)
            .FirstOrDefault();

        int anidbId = overrideAnidbId ?? best?.Ids?[0] ?? 0;
        bool idMissing = anidbId <= 0;
        var theme = first.Theme;
        string normalizedOverlap = videoEntry.Overlap?.ToUpperInvariant() switch
        {
            "TRANS" => "Transition",
            "OVER" => "Over",
            "NONE" => "None",
            var raw => raw ?? "",
        };

        return (
            new AnimeThemesVideoLookup(
                videoEntry.Id,
                anidbId,
                videoEntry.Nc,
                theme.Slug ?? "",
                first.Version,
                string.Join(" / ", theme.Song?.Staff?.Select(staff => staff.Artist?.Name?.Main).Where(name => !string.IsNullOrEmpty(name)) ?? []),
                theme.Song?.Title?.Romaji ?? "",
                videoEntry.Lyrics,
                videoEntry.Subbed,
                videoEntry.Uncen,
                first.Nsfw,
                first.Spoiler,
                videoEntry.Source ?? "",
                videoEntry.Resolution ?? 0,
                first.Episodes ?? "",
                normalizedOverlap
            ),
            idMissing
        );
    }

    #endregion

    #region Internal Helpers

    /// <summary>Reads comments and mapping entries from an AnimeThemes mapping CSV file if it exists.</summary>
    /// <param name="mapPath">The full path to the mapping CSV file.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A tuple containing preserved comments and parsed mapping entries.</returns>
    private static async Task<(List<string> Comments, List<AnimeThemesMappingEntry> Entries)> ReadMappingFileAsync(string mapPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(mapPath))
            return ([], []);

        try
        {
            return AnimeThemesHelper.ParseMappingContentWithComments(await VfsShared.ReadAllTextSharedAsync(mapPath, cancellationToken).ConfigureAwait(false));
        }
        catch
        {
            return ([], []);
        }
    }

    /// <summary>Extracts the numeric year or decade from a file path for chronological sorting.</summary>
    /// <param name="path">The relative file path.</param>
    /// <returns>An integer representing the chronological year.</returns>
    private static int GetYearForSort(string path)
    {
        var parts = path.TrimLeadingSlashes().Split(['/', '\\']);
        if (parts.Length > 0)
        {
            string yearPart = parts[0];
            if (yearPart.EndsWith("s", StringComparison.OrdinalIgnoreCase) && int.TryParse(yearPart[..^1], out int decade))
                return 1900 + decade;
            if (int.TryParse(yearPart, out int year))
                return year;
        }
        return 9999;
    }

    /// <summary>Deduplicates, sorts, and atomically writes mapping entries to disk.</summary>
    /// <param name="mapPath">The full path to the mapping CSV file.</param>
    /// <param name="comments">Preserved header comment lines.</param>
    /// <param name="entries">The mapping entries to write.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The deduplicated and sorted list of entries written to disk.</returns>
    private static async Task<List<AnimeThemesMappingEntry>> SaveMappingFileAsync(string mapPath, List<string> comments, IEnumerable<AnimeThemesMappingEntry> entries, CancellationToken cancellationToken)
    {
        var finalEntries = entries.DistinctBy(static entry => entry.FilePath).OrderBy(static entry => GetYearForSort(entry.FilePath)).ThenBy(static entry => entry.FilePath).ToList();
        await VfsShared.WriteTextAtomicAsync(mapPath, SerializeMapping(comments, finalEntries), cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref s_mappingVersion);
        return finalEntries;
    }

    /// <summary>Serializes a list of mapping entries and optional comments into a CSV string with a standard header.</summary>
    /// <param name="comments">Optional list of preserved comment lines.</param>
    /// <param name="entries">The list of entries to serialize.</param>
    /// <returns>A formatted CSV string.</returns>
    private static string SerializeMapping(List<string>? comments, List<AnimeThemesMappingEntry> entries)
    {
        var stringBuilder = new StringBuilder();
        if (comments != null && comments.Count > 0)
        {
            int lastIndex = comments.Count - 1;
            while (lastIndex >= 0 && string.IsNullOrWhiteSpace(comments[lastIndex]))
                lastIndex--;

            for (int index = 0; index <= lastIndex; index++)
                stringBuilder.AppendLine(comments[index]);
            stringBuilder.AppendLine();
        }
        else
            stringBuilder.AppendLine("## Shoko Relay AniDB AnimeThemes Xrefs ##\n");

        stringBuilder.AppendLine("# filepath, videoId, anidbId, nc, slug, version, songTitle, artistName, lyrics, subbed, uncen, nsfw, spoiler, source, resolution, episodes, overlap");

        foreach (var entry in entries)
            stringBuilder.AppendLine(AnimeThemesHelper.SerializeEntry(entry));
        return stringBuilder.ToString();
    }

    #endregion
}
