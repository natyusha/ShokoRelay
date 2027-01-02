using System.Diagnostics;
using Shoko.Abstractions.FileSystem;

namespace ShokoRelay.Vfs;

public partial class VfsBuilder
{
    #region Audit

    /// <summary>Audits the VFS to find and remove orphaned series folders and broken symlinks.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    /// <returns>A result object containing audit statistics.</returns>
    public VfsAuditResult Audit(CancellationToken cancellationToken = default, IProgress<decimal>? progress = null)
    {
        if (Settings.Advanced.DisableVfsGeneration)
        {
            logger.LogInformation("VFS Audit: Skipped -> VFS generation is disabled.");
            return new VfsAuditResult(0, 0, 0, [], []);
        }

        logger.LogInformation("VFS Audit: Starting task...");
        var stopwatch = Stopwatch.StartNew();

        var removed = new ConcurrentBag<string>();
        var errors = new ConcurrentBag<string>();
        var (brokenLinks, orphanedFolders, seriesChecked, blueprintUpdated) = (0, 0, 0, 0);
        var (tvSeriesChecked, movieSeriesChecked, tvBrokenLinksRemoved, movieBrokenLinksRemoved, orphanedSeriesFoldersRemoved, emptySubfoldersRemoved) = (0, 0, 0, 0, 0, 0);

        string rootName = VfsShared.ResolveRootFolderName();
        string movieRootName = VfsShared.ResolveMovieRootFolderName();
        var allRoots = VfsShared.GetVfsBasePaths(videoService, onlyVfsEnabled: true);

        var validFolderIds = new HashSet<int>();
        var validMovieFolders = new HashSet<int>();
        var allSeries = metadataService.GetAllShokoSeries();
        var mode = Settings.Advanced.MovieGenerationMode;

        if (allSeries != null)
            foreach (var series in allSeries)
            {
                int folderId = series.GetPrimaryId(metadataService);
                var (doStandard, doMovie) = MapHelper.GetGenerationModes(MapHelper.IsMovie(series), mode);

                if (doStandard)
                    validFolderIds.Add(folderId);

                if (doMovie)
                    foreach (var episode in series.Episodes.Where(episode => episode.Type == EpisodeType.Episode))
                        validMovieFolders.Add(episode.LocalID);
            }

        var blueprint = VfsShared.LoadBlueprint();
        var recursiveOptions = new FileSystemListingOptions { Recursive = true };
        var stagedProgress = progress.InStages(1m, 1m);
        stagedProgress.Report(0);

        void AuditRoot(string rootFolderName, HashSet<int> validIds, bool isMovieRoot)
        {
            var rootFolders = new List<string>();
            foreach (var vfsRoot in allRoots.Select(root => Path.Combine(root, rootFolderName)).Where(fileSystem.DirectoryExists))
                try
                {
                    rootFolders.AddRange(fileSystem.GetDirectoryPaths(vfsRoot, cancellationToken: cancellationToken));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"Failed to enumerate VFS root {vfsRoot}: {exception.Message}");
                    logger.LogWarning(exception, "VFS Audit: Skipping unreachable root -> {Root}", vfsRoot);
                }

            var rootProgress = stagedProgress.Throttle().ForItems(rootFolders.Count);
            if (rootFolders.Count == 0)
            {
                rootProgress.Report(0);
                return;
            }

            Parallel.ForEach(rootFolders, DefaultParallelOptions(cancellationToken), seriesFolder =>
            {
                try
                {
                    string folderName = Path.GetFileName(seriesFolder);

                    // Ignore special files/folders like .ignore
                    if (folderName.StartsWith('.'))
                        return;

                    if (!int.TryParse(folderName, out int parsedFolderId) || !validIds.Contains(parsedFolderId))
                    {
                        try
                        {
                            fileSystem.DeleteDirectory(seriesFolder, true);
                            Interlocked.Increment(ref orphanedFolders);
                            Interlocked.Increment(ref orphanedSeriesFoldersRemoved);
                            removed.Add($"[Orphaned Series] {seriesFolder}");

                            if (parsedFolderId > 0)
                                foreach (var rootDict in blueprint.Values)
                                    if (rootDict.TryRemove(parsedFolderId, out _))
                                        Interlocked.Exchange(ref blueprintUpdated, 1);
                        }
                        catch (Exception exception)
                        {
                            errors.Add($"Failed to delete orphaned folder {seriesFolder}: {exception.Message}");
                        }
                        return;
                    }

                    Interlocked.Increment(ref seriesChecked);
                    if (isMovieRoot)
                        Interlocked.Increment(ref movieSeriesChecked);
                    else
                        Interlocked.Increment(ref tvSeriesChecked);

                    IReadOnlyList<FileSystemEntry> filesToAudit;
                    try
                    {
                        filesToAudit = fileSystem.GetFileEntries(seriesFolder, recursiveOptions, cancellationToken);
                    }
                    catch (Exception exception)
                    {
                        errors.Add($"Failed to enumerate series folder {seriesFolder}: {exception.Message}");
                        return;
                    }

                    foreach (var entry in filesToAudit)
                        try
                        {
                            if (entry.IsSymbolicLink && entry.Stat == null)
                            {
                                VfsShared.DeleteSymbolicLink(fileSystem, entry.Path);
                                Interlocked.Increment(ref brokenLinks);
                                if (isMovieRoot)
                                    Interlocked.Increment(ref movieBrokenLinksRemoved);
                                else
                                    Interlocked.Increment(ref tvBrokenLinksRemoved);
                                removed.Add($"[Broken Link] {entry.Path}");
                            }
                        }
                        catch (Exception exception)
                        {
                            errors.Add($"Failed to process file {entry.Path}: {exception.Message}");
                        }

                    IReadOnlyList<string> subDirsToAudit;
                    try
                    {
                        subDirsToAudit = [.. fileSystem.GetDirectoryPaths(seriesFolder, recursiveOptions, cancellationToken).OrderByDescending(dir => dir.Length)];
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        errors.Add($"Failed to enumerate subfolders for {seriesFolder}: {exception.Message}");
                        return;
                    }

                    foreach (var subDir in subDirsToAudit)
                        try
                        {
                            if (fileSystem.IsDirectoryEmpty(subDir))
                            {
                                fileSystem.DeleteDirectory(subDir, false);
                                Interlocked.Increment(ref orphanedFolders);
                                Interlocked.Increment(ref emptySubfoldersRemoved);
                                removed.Add($"[Empty Folder] {subDir}");
                            }
                        }
                        catch { }
                }
                finally
                {
                    rootProgress.Increment();
                }
            });
        }

        AuditRoot(rootName, validFolderIds, isMovieRoot: false);
        stagedProgress.NextStage();
        AuditRoot(movieRootName, validMovieFolders, isMovieRoot: true);
        stagedProgress.Complete();

        if (blueprintUpdated > 0)
            VfsShared.SaveBlueprint(blueprint);

        stopwatch.Stop();
        logger.LogInformation(
            "VFS Audit: Task finished -> seriesChecked={Checked}, brokenLinksRemoved={Broken}, orphanedFoldersRemoved={Orphaned} in {Elapsed}ms.",
            seriesChecked,
            brokenLinks,
            orphanedFolders,
            stopwatch.ElapsedMilliseconds
        );
        return new VfsAuditResult(
            seriesChecked,
            brokenLinks,
            orphanedFolders,
            [.. removed.OrderBy(item => item)],
            [.. errors.OrderBy(item => item)],
            stopwatch.Elapsed,
            tvSeriesChecked,
            movieSeriesChecked,
            tvBrokenLinksRemoved,
            movieBrokenLinksRemoved,
            orphanedSeriesFoldersRemoved,
            emptySubfoldersRemoved
        );
    }

    #endregion
}
