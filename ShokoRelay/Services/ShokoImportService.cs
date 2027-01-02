using Shoko.Abstractions.Video;
using Shoko.Abstractions.Video.Services;

namespace ShokoRelay.Services;

/// <summary>Service responsible for triggering server-side import and housekeeping actions.</summary>
/// <param name="videoService">Shoko video service.</param>
/// <param name="releaseService">Shoko video release service.</param>
/// <param name="fileSystem">Shoko file system service.</param>
/// <param name="logger">Logger instance.</param>
public class ShokoImportService(IVideoService videoService, IVideoReleaseService releaseService, IFileSystem fileSystem, ILogger<ShokoImportService> logger)
{
    #region Import Logic

    /// <summary>Trigger import scans for every managed folder to find new or unrecognized files.</summary>
    /// <param name="cancellationToken">Optional cancellation token checked before queuing scans.</param>
    /// <param name="throwOnError">When <c>true</c>, propagates scheduling failures instead of logging and returning.</param>
    /// <returns>A read-only list of folder names that were scheduled for scanning.</returns>
    public async Task<IReadOnlyList<string>> TriggerImportAsync(CancellationToken cancellationToken = default, bool throwOnError = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<string> folders = [];
        try
        {
            if (videoService.GetAllManagedFolders() is { } managedFolders)
                folders = [.. managedFolders.Select(folder => folder.Name ?? folder.Path ?? string.Empty).Where(name => !string.IsNullOrEmpty(name))];
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "ShokoImportService: failed to query managed folders");
        }

        try
        {
            await videoService.ScheduleScanForManagedFolders(onlyDropSources: false, options: new() { ForceScan = true }).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (throwOnError)
                throw;

            logger.LogWarning(exception, "ShokoImportService: failed to schedule folder scan");
        }

        return folders;
    }

    #endregion

    #region Housekeeping Logic

    /// <summary>Scan for video file entries whose physical file has disappeared or is now in an ignored location, and optionally remove those records.</summary>
    /// <param name="dryRun">When <c>true</c>, list missing files without deleting them.</param>
    /// <param name="cancellationToken">Optional cancellation token checked before modifying Shoko records.</param>
    /// <param name="skippedOfflineFolders">Optional collection populated with managed folders skipped because they appeared offline or unmounted.</param>
    /// <param name="ignoredMatchedPaths">Optional collection populated with paths matched by ignore rules rather than missing on disk.</param>
    /// <returns>A read-only list of paths for files that were identified as missing or ignored.</returns>
    public async Task<IReadOnlyList<string>> PurgeMissingFilesAsync(
        bool dryRun = false,
        CancellationToken cancellationToken = default,
        ICollection<string>? skippedOfflineFolders = null,
        ICollection<string>? ignoredMatchedPaths = null
    )
    {
        const string TaskName = ShokoRelayConstants.TaskShokoPurgeMissing;
        bool startedTask = !dryRun && TaskHelper.StartTask(TaskName);

        logger.LogInformation("ShokoImportService: Starting purge missing files task (Mode: {Mode})", dryRun ? "Dry Run" : "Live");

        try
        {
            var all = videoService.GetAllVideoFiles() ?? [];
            var ignoredNames = VfsShared.GetIgnoredFolderNames(Settings);
            var managedFolderStatus = new ConcurrentDictionary<int, Lazy<bool>>();
            var skippedOfflineBag = new ConcurrentBag<string>();
            var ignoredMatchedBag = new ConcurrentBag<string>();
            var toDeleteBag = new ConcurrentBag<IVideoFile>();

            // Evaluates each managed folder's mount health once across parallel workers
            bool IsFolderOnline(IManagedFolder? folder) =>
                folder != null
                && !string.IsNullOrWhiteSpace(folder.Path)
                && managedFolderStatus
                    .GetOrAdd(folder.ID, _ => new Lazy<bool>(() =>
                    {
                        bool online = VfsShared.IsManagedFolderOnline(folder, fileSystem);
                        if (!online)
                        {
                            logger.LogWarning("ShokoImportService: Managed folder '{FolderName}' [{FolderId}] is offline/unmounted -> Skipping missing file checks for its contents.", folder.Name, folder.ID);
                            skippedOfflineBag.Add($"'{folder.Name}' [{folder.ID}] ({folder.Path})");
                        }
                        return online;
                    }))
                    .Value;

            // A file is considered "missing" if its managed folder is online and it doesn't exist on disk OR if its path is blocked by Relay ignore rules
            Parallel.ForEach(all, DefaultParallelOptions(cancellationToken), videoFile =>
            {
                if (!IsFolderOnline(videoFile.ManagedFolder))
                    return;

                if (!fileSystem.FileExists(videoFile.Path))
                    toDeleteBag.Add(videoFile);
                else if (VfsShared.IsPathIgnored(videoFile.Path, videoService, Settings, ignoredNames, relativeTo: videoFile.ManagedFolder.Path, fileSystem: fileSystem))
                {
                    toDeleteBag.Add(videoFile);
                    ignoredMatchedBag.Add(videoFile.Path);
                }
            });

            if (skippedOfflineFolders != null)
                foreach (var offlineFolder in skippedOfflineBag)
                    skippedOfflineFolders.Add(offlineFolder);
            if (ignoredMatchedPaths != null)
                foreach (var ignoredPath in ignoredMatchedBag)
                    ignoredMatchedPaths.Add(ignoredPath);
            var toDelete = toDeleteBag.ToList();

            if (!dryRun && toDelete.Count > 0)
            {
                var verifiedOnlineFolderIds = toDelete
                    .Select(static file => file.ManagedFolder)
                    .OfType<IManagedFolder>()
                    .DistinctBy(static folder => folder.ID)
                    .Where(folder => VfsShared.IsManagedFolderOnline(folder, fileSystem))
                    .Select(static folder => folder.ID)
                    .ToHashSet();
                toDelete = [.. toDelete.Where(file => file.ManagedFolder != null && verifiedOnlineFolderIds.Contains(file.ManagedFolder.ID))];
            }

            if (!dryRun && toDelete.Count > 0)
            {
                logger.LogInformation("ShokoImportService: Removing {Count} missing files from database...", toDelete.Count);

                // Remove the file records from Shoko
                cancellationToken.ThrowIfCancellationRequested();
                await videoService.DeleteVideoFiles(toDelete, removeFiles: false, removeFolders: false).ConfigureAwait(false);

                // Purge unused releases from DB and remove from AniDB MyList
                cancellationToken.ThrowIfCancellationRequested();
                await releaseService.PurgeUnusedReleases(providerNames: null).ConfigureAwait(false);

                logger.LogInformation("ShokoImportService: Database and MyList cleanup complete");
            }

            return [.. toDelete.Select(videoFile => videoFile.Path)];
        }
        finally
        {
            if (startedTask)
                TaskHelper.FinishTask(TaskName);
        }
    }

    #endregion
}
