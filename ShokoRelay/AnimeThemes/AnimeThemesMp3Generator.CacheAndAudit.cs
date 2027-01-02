using Shoko.Abstractions.FileSystem;

namespace ShokoRelay.AnimeThemes;

public partial class AnimeThemesMp3Generator
{
    #region Cache Management

    /// <summary>Returns the cached dictionary of folders and slugs containing Theme.mp3 files.</summary>
    /// <returns>A read-only dictionary of folder paths to slugs.</returns>
    public IReadOnlyDictionary<string, string> GetCachedThemeMp3s()
    {
        lock (_cacheLock)
        {
            if (_themeMp3Cache == null)
                LoadCacheFromFile();
            return _themeMp3Cache ?? new(VfsShared.PathComparer);
        }
    }

    /// <summary>Forces a re-scan of all managed folder roots and rebuilds the cache.</summary>
    public void RefreshThemeMp3Cache()
    {
        lock (_cacheLock)
            RefreshThemeMp3CacheInternal();
    }

    /// <summary>Adds or updates a folder path in the Theme.mp3 cache.</summary>
    /// <param name="folderPath">Absolute path of the folder to add.</param>
    /// <param name="slug">The theme slug (e.g. OP1).</param>
    public void AddToThemeMp3Cache(string folderPath, string slug = "")
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return;
        lock (_cacheLock)
        {
            if (_themeMp3Cache == null)
                LoadCacheFromFile();
            _themeMp3Cache ??= new(VfsShared.PathComparer);
            _themeMp3Cache[folderPath] = $"{slug}|"; // clear any upgrade on new generation!
            SaveCacheToFile();
        }
    }

    /// <summary>Adds or updates multiple folder paths in the Theme.mp3 cache and persists once.</summary>
    /// <param name="entries">Collection of folder paths and standardized slugs to store.</param>
    public void AddBatchToThemeMp3Cache(IEnumerable<(string Folder, string Slug)> entries)
    {
        var list = entries.Where(static entry => !string.IsNullOrWhiteSpace(entry.Folder)).ToList();
        if (list.Count == 0)
            return;

        lock (_cacheLock)
        {
            if (_themeMp3Cache == null)
                LoadCacheFromFile();
            _themeMp3Cache ??= new(VfsShared.PathComparer);
            foreach (var (folderPath, slug) in list)
                _themeMp3Cache[folderPath] = $"{slug}|";
            SaveCacheToFile();
        }
    }

    #endregion

    #region Audit

    /// <summary>Audits the cache for non-OP themes, querying the AnimeThemes API to identify available OP upgrades, and rectifying missing local slugs via ID3 tags.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    /// <returns>An audit result summary.</returns>
    public async Task<ThemeMp3AuditResult> AuditAsync(CancellationToken cancellationToken, IProgress<decimal>? progress = null)
    {
        var upgrades = new ConcurrentBag<string>();
        var overriddenOps = new ConcurrentBag<string>();
        var overriddenEds = new ConcurrentBag<string>();
        var errors = new ConcurrentBag<string>();
        var (processed, fixedCount, opUpgradesFound, edUpgradesFound) = (0, 0, 0, 0);
        int cacheUpdated = 0;

        var cache = GetCachedThemeMp3s();
        var itemProgress = progress.Throttle().ForItems(cache.Count);
        itemProgress.Report(0);
        var videoFileLookup = new Lazy<Dictionary<string, IShokoSeries>>(() =>
        {
            var dict = new Dictionary<string, IShokoSeries>(VfsShared.PathComparer);
            foreach (var videoFile in videoService.GetAllVideoFiles() ?? [])
                try
                {
                    if (!string.IsNullOrWhiteSpace(videoFile.Path) && videoFile.Video?.Episodes?.FirstOrDefault()?.Series is { } series)
                        dict.TryAdd(videoFile.Path, series);
                }
                catch { }
            return dict;
        });

        logger.LogInformation("AnimeThemes MP3: Starting audit of {Count} cached themes...", cache.Count);

        try
        {
            await Parallel.ForEachAsync(cache, DefaultParallelOptions(cancellationToken), async (entry, token) =>
            {
                try
                {
                    string folder = entry.Key;
                    var parts = (entry.Value ?? "").Split('|', 2);
                    string slug = parts[0];
                    string upgrade = parts.Length > 1 ? parts[1] : "";

                    string themePath = Path.Combine(folder, "Theme.mp3");
                    if (!fileSystem.FileExists(themePath))
                        return;

                    if (string.IsNullOrEmpty(slug))
                        try
                        {
                            var tags = AnimeThemesHelper.ReadId3v2Tags(themePath, fileSystem);
                            if (tags.TryGetValue("Slug", out var rawSlug) && !string.IsNullOrEmpty(rawSlug))
                            {
                                slug = StandardizeSlug(rawSlug);
                                SetCacheEntry(folder, $"{slug}|{upgrade}");
                                Interlocked.Increment(ref fixedCount);
                                Interlocked.Exchange(ref cacheUpdated, 1);
                            }
                        }
                        catch { }

                    logger.LogDebug("AnimeThemes MP3: Auditing file -> {ThemePath} (Slug: {Slug})", themePath, string.IsNullOrEmpty(slug) ? "Unknown" : slug);

                    if (!string.IsNullOrEmpty(slug))
                    {
                        bool isOp = IsOp(slug);
                        bool isOp1 = AnimeThemesHelper.Op1Regex().IsMatch(slug);
                        bool isEd = IsEd(slug);
                        bool isEd1 = AnimeThemesHelper.Ed1Regex().IsMatch(slug);
                        int currentSlugNumber = ExtractSlugNumber(slug);

                        if (isOp && !isOp1)
                            overriddenOps.Add($"{folder} | {slug}");
                        else if (isEd && !isEd1)
                            overriddenEds.Add($"{folder} | {slug}");

                        if (!isOp1)
                        {
                            Interlocked.Increment(ref processed);
                            try
                            {
                                string? videoPath = FindFirstVideoInFolder(folder, recursive: true, token);
                                if (videoPath == null || !videoFileLookup.Value.TryGetValue(videoPath, out var series))
                                    return;

                                var anime = await _apiClient.FetchAnimeThemesAsync(series.AnidbAnimeID, token).ConfigureAwait(false);
                                var animethemes = anime?.FirstOrDefault()?.Themes ?? [];
                                var firstOpTheme = animethemes.Where(theme => theme.Slug != null && IsOp(theme.Slug)).OrderBy(theme => ExtractSlugNumber(theme.Slug!)).FirstOrDefault();
                                var firstEdTheme = animethemes.Where(theme => theme.Slug != null && IsEd(theme.Slug)).OrderBy(theme => ExtractSlugNumber(theme.Slug!)).FirstOrDefault();

                                int? firstOpNumber = firstOpTheme?.Slug != null ? ExtractSlugNumber(firstOpTheme.Slug) : null;
                                int? firstEdNumber = firstEdTheme?.Slug != null ? ExtractSlugNumber(firstEdTheme.Slug) : null;

                                bool hasOpUpgrade = firstOpTheme != null && (isEd || (isOp && firstOpNumber.HasValue && firstOpNumber.Value < currentSlugNumber));
                                bool hasEdUpgrade = !isOp && isEd && !isEd1 && firstOpTheme == null && firstEdTheme != null && firstEdNumber.HasValue && firstEdNumber.Value < currentSlugNumber;

                                if (hasOpUpgrade || hasEdUpgrade)
                                {
                                    if (hasOpUpgrade)
                                        Interlocked.Increment(ref opUpgradesFound);
                                    else
                                        Interlocked.Increment(ref edUpgradesFound);

                                    string newUpgrade = (hasOpUpgrade ? firstOpTheme!.Slug : firstEdTheme!.Slug)!;
                                    if (newUpgrade != upgrade)
                                    {
                                        upgrade = newUpgrade;
                                        SetCacheEntry(folder, $"{slug}|{upgrade}");
                                        Interlocked.Exchange(ref cacheUpdated, 1);
                                    }
                                    upgrades.Add($"{series.GetDisplayTitle() ?? series.LocalID.ToString()} [{series.LocalID}] (Currently: {slug}, Available: {newUpgrade})");
                                }
                                else if (!string.IsNullOrEmpty(upgrade))
                                {
                                    upgrade = "";
                                    SetCacheEntry(folder, $"{slug}|");
                                    Interlocked.Exchange(ref cacheUpdated, 1);
                                }
                            }
                            catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
                            {
                                errors.Add($"Failed to audit {folder}: {exception.Message}");
                                logger.LogWarning(exception, "AnimeThemes MP3: Failed to audit -> {Folder}", folder);
                            }
                        }
                    }
                }
                finally
                {
                    itemProgress.Increment();
                }
            });
        }
        finally
        {
            if (cacheUpdated != 0)
                lock (_cacheLock)
                    SaveCacheToFile();
        }

        logger.LogInformation("AnimeThemes MP3: Audit complete -> {Processed} non-default themes checked, {Upgrades} upgrades found, {Fixes} missing slugs fixed", processed, upgrades.Count, fixedCount);
        return new ThemeMp3AuditResult(processed, upgrades.Count, fixedCount, [.. upgrades], [.. overriddenOps], [.. overriddenEds], [.. errors], opUpgradesFound, edUpgradesFound);
    }

    #endregion

    #region Internal Helpers

    /// <summary>Loads the Theme.mp3 folder paths from the local cache file, constructing a dictionary.</summary>
    private void LoadCacheFromFile()
    {
        if (File.Exists(ThemeCacheFilePath))
            try
            {
                var dict = new ConcurrentDictionary<string, string>(
                    File.ReadLines(ThemeCacheFilePath)
                        .Where(line => !string.IsNullOrWhiteSpace(line))
                        .Select(line => line.Split('|', 3))
                        .Where(parts => parts.Length > 0 && !string.IsNullOrWhiteSpace(parts[0]))
                        .ToDictionary(parts => parts[0], parts => $"{(parts.Length > 1 ? parts[1] : "")}|{(parts.Length > 2 ? parts[2] : "")}", VfsShared.PathComparer)
                );
                if (!dict.IsEmpty)
                {
                    _themeMp3Cache = dict;
                    return;
                }
            }
            catch
            {
                logger.LogWarning("AnimeThemes MP3: Failed to read {FileName} -> Attempting full scan", ShokoRelayConstants.FileAtMp3Cache);
            }
        RefreshThemeMp3CacheInternal();
    }

    /// <summary>Forces a re-scan of all managed folder roots and rebuilds the dictionary cache.</summary>
    private void RefreshThemeMp3CacheInternal()
    {
        logger.LogInformation("AnimeThemes MP3: Building Theme.mp3 cache -> scanning all managed folders...");
        var excluded = VfsShared.GetIgnoredFolderNames(Settings);
        try
        {
            var roots = VfsShared.GetManagedFolderPaths(videoService, requireExists: true, fileSystem: fileSystem).Select(path => VfsShared.TrimRoot(path)!).ToList();

            var previousCache = _themeMp3Cache;
            var newCache = new ConcurrentDictionary<string, string>(VfsShared.PathComparer);

            Parallel.ForEach(roots, root =>
            {
                try
                {
                    var listingOptions = new FileSystemListingOptions
                    {
                        Recursive = true,
                        Extensions = [".mp3"],
                        Filter = entry =>
                            (entry.IsDirectory || entry.Name.Equals("Theme.mp3", StringComparison.OrdinalIgnoreCase))
                            && !VfsShared.IsPathIgnored(entry.Path, videoService, Settings, excluded, relativeTo: root, isDirectory: entry.IsDirectory, fileSystem: fileSystem),
                    };

                    foreach (var file in fileSystem.GetFilePaths(root!, listingOptions))
                    {
                        string directory = Path.GetDirectoryName(file)!;
                        string cachedValue = previousCache != null && previousCache.TryGetValue(directory, out var existingValue) ? existingValue : "|";
                        newCache.TryAdd(directory, cachedValue);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(exception, "AnimeThemes MP3: Skipping unreachable managed root during cache scan -> {Root}", root);
                }
            });

            _themeMp3Cache = newCache;
            SaveCacheToFile();
            logger.LogInformation("AnimeThemes MP3: Theme.mp3 cache refreshed -> {FolderCount} folders found across {RootCount} roots", _themeMp3Cache.Count, roots.Count);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "AnimeThemes MP3: RefreshThemeMp3Cache -> Repositories not ready");
            _themeMp3Cache ??= new(VfsShared.PathComparer);
        }
    }

    /// <summary>Save the current cached Theme.mp3 dictionary to the local cache file.</summary>
    private void SaveCacheToFile()
    {
        try
        {
            if (_themeMp3Cache == null)
                return;
            VfsShared.WriteLinesAtomic(ThemeCacheFilePath, _themeMp3Cache.Select(static entry => string.IsNullOrEmpty(entry.Value) ? entry.Key : $"{entry.Key}|{entry.Value}"));
            Interlocked.Increment(ref _cacheVersion);
        }
        catch { }
    }

    /// <summary>Updates a folder entry in the Theme.mp3 cache under the cache lock.</summary>
    /// <param name="folderPath">Absolute path of the folder to update.</param>
    /// <param name="value">The serialized slug and upgrade metadata value.</param>
    private void SetCacheEntry(string folderPath, string value)
    {
        lock (_cacheLock)
            _themeMp3Cache?[folderPath] = value;
    }

    #endregion
}
