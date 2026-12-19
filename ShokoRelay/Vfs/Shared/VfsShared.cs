using System.Diagnostics;
using Shoko.Abstractions.FileSystem;

namespace ShokoRelay.Vfs;

/// <summary>Shared logic for VFS operations including symlink creation and concurrency management.</summary>
internal static partial class VfsShared
{
    #region Consts & Concurrency

    /// <summary>Global semaphore used to prevent concurrent structural VFS operations (Builds, Mapping, and MP3 generation).</summary>
    public static readonly SemaphoreSlim VfsLock = new(1, 1);

    /// <summary>OS-aware path comparer.</summary>
    public static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>OS-aware string comparison type for paths.</summary>
    public static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The absolute path to the VFS blueprint cache file.</summary>
    public static string BlueprintFilePath => Path.Combine(CacheDirectory, ShokoRelayConstants.FileVfsBlueprintCache);

    /// <summary>Monotonically incremented counter tracking blueprint saves for cache invalidation.</summary>
    private static long s_blueprintVersion;

    /// <summary>Gets the current monotonic blueprint save version.</summary>
    public static long BlueprintVersion => Volatile.Read(ref s_blueprintVersion);

    /// <summary>Runs a fire-and-forget task without flowing the caller's <see cref="ExecutionContext"/> (preventing stale <c>HttpContext</c> or actor leaks).</summary>
    /// <param name="action">The asynchronous work to execute.</param>
    public static void RunDetached(Func<Task> action)
    {
        using var suppressed = ExecutionContext.SuppressFlow();
        _ = Task.Run(action);
    }

    #endregion

    #region Link Operations

    /// <summary>Determines whether VFS links should be created as hard links rather than symbolic links for the current configuration and host OS.</summary>
    /// <param name="settings">Optional configuration settings override.</param>
    /// <returns><c>true</c> if hard links should be used; otherwise, <c>false</c> for symbolic links.</returns>
    public static bool ShouldUseHardLinks(RelayConfig? settings = null) =>
        (settings ?? Settings).Advanced.VfsGenerationMode switch
        {
            VfsGenerationMode.HardLinks => true,
            VfsGenerationMode.SymbolicLinks => false,
            _ => PlatformUtility.IsWindows,
        };

    /// <summary>Attempts to create a VFS hard link or symlink via <see cref="IFileSystem"/> so changes are hidden from Shoko's file watcher and long paths are supported.</summary>
    /// <param name="source">The physical source file.</param>
    /// <param name="destination">The destination link path.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="fileSystem">Optional Shoko file system service.</param>
    /// <param name="targetOverride">Optional specific symlink target string.</param>
    /// <param name="useRelativeTarget">Whether to resolve the symlink target path relatively.</param>
    /// <param name="skipExistenceCheck">If true, bypasses the filesystem check and writes the link directly.</param>
    /// <param name="checkVfsDisabled">Whether to apply VFS generation disable and link-mode settings.</param>
    /// <param name="useHardLinks">Optional override forcing hard links (<c>true</c>) or symlinks (<c>false</c>); defaults to <see cref="ShouldUseHardLinks"/> when <paramref name="checkVfsDisabled"/> is <c>true</c>.</param>
    /// <param name="onError">Optional callback invoked with the concise error reason when link creation fails.</param>
    /// <param name="onLinkCreated">Optional callback invoked with <c>true</c> for a hard link or <c>false</c> for a symbolic link when the link is created or verified.</param>
    /// <param name="skipParentDirCheck">When <c>true</c>, skips the parent <c>DirectoryExists</c> check because the caller already created the destination directory.</param>
    /// <returns>True if the link exists and is correct, or was successfully created.</returns>
    public static bool TryCreateLink(
        string source,
        string destination,
        ILogger logger,
        IFileSystem? fileSystem = null,
        string? targetOverride = null,
        bool useRelativeTarget = true,
        bool skipExistenceCheck = false,
        bool checkVfsDisabled = true,
        bool? useHardLinks = null,
        Action<string>? onError = null,
        Action<bool>? onLinkCreated = null,
        bool skipParentDirCheck = false
    )
    {
        if (checkVfsDisabled && Settings.Advanced.DisableVfsGeneration)
        {
            onLinkCreated?.Invoke(fileSystem != null && (useHardLinks ?? ShouldUseHardLinks()));
            return true;
        }

        bool createHardLink = fileSystem != null && (useHardLinks ?? (checkVfsDisabled && ShouldUseHardLinks()));
        string linkDir = Path.GetDirectoryName(destination) ?? string.Empty;
        string relativeTarget = targetOverride ?? source;
        if (targetOverride == null && useRelativeTarget && !string.IsNullOrWhiteSpace(linkDir))
            relativeTarget = Path.GetRelativePath(linkDir, source);

        string effectiveSource = createHardLink ? (fileSystem!.ResolveSymbolicLink(source) ?? source) : source;

        if (!skipParentDirCheck && !string.IsNullOrWhiteSpace(linkDir) && !(fileSystem?.DirectoryExists(linkDir) ?? Directory.Exists(linkDir)))
            try
            {
                if (fileSystem != null)
                    fileSystem.CreateDirectory(linkDir);
                else
                    Directory.CreateDirectory(linkDir);
            }
            catch (Exception exception)
            {
                string message = $"Parent directory unavailable '{linkDir}': {exception.Message}";
                logger.LogWarning("VFS: {Message}", message);
                logger.LogDebug(exception, "VFS: Parent directory creation stack trace -> {Directory}", linkDir);
                onError?.Invoke(message);
                return false;
            }

        if (!skipExistenceCheck)
        {
            try
            {
                if (fileSystem != null)
                {
                    var existingStat = fileSystem.GetStat(destination, followSymbolicLinks: false);
                    if (existingStat is SymbolicLinkStat symlinkStat)
                    {
                        if (!createHardLink && string.Equals(NormalizeSeparators(symlinkStat.Target ?? string.Empty), NormalizeSeparators(relativeTarget), PathComparison))
                        {
                            onLinkCreated?.Invoke(false);
                            return true;
                        }

                        if (symlinkStat.IsDirectoryLink == true)
                            fileSystem.DeleteDirectory(destination, recursive: false);
                        else
                            fileSystem.DeleteFile(destination);
                    }
                    else if (existingStat is FileStat fileStat)
                    {
                        if (createHardLink && fileSystem.GetFileStat(effectiveSource) is { } sourceStat && fileStat.Identity == sourceStat.Identity)
                        {
                            onLinkCreated?.Invoke(true);
                            return true;
                        }

                        fileSystem.DeleteFile(destination);
                    }
                    else if (existingStat is DirectoryStat)
                        fileSystem.DeleteDirectory(destination, recursive: true);
                    else if (existingStat is not null)
                        fileSystem.DeleteFile(destination);
                }
                else
                {
                    var fileInfo = new FileInfo(destination);
                    if (fileInfo.Exists || fileInfo.LinkTarget != null)
                    {
                        if (string.Equals(NormalizeSeparators(fileInfo.LinkTarget ?? string.Empty), NormalizeSeparators(relativeTarget), PathComparison))
                        {
                            onLinkCreated?.Invoke(false);
                            return true;
                        }

                        fileInfo.Delete();
                    }
                }
            }
            catch (Exception exception)
            {
                logger.LogWarning("VFS: Unable to remove existing link at -> {Destination}: {Message}", destination, exception.Message);
                logger.LogDebug(exception, "VFS: Existing link removal stack trace -> {Destination}", destination);
                onError?.Invoke(exception.Message);
                return false;
            }
        }

        // Internal wrapper around the OS/Shoko file APIs to create VFS hard links or relative symbolic links.
        try
        {
            var stopwatch = Stopwatch.StartNew();
            if (createHardLink)
                try
                {
                    fileSystem!.CreateHardLink(effectiveSource, destination);
                    stopwatch.Stop();
                    if (stopwatch.ElapsedMilliseconds > 20)
                        logger.LogDebug("VFS: Hardlink created -> '{Link}' in {Elapsed}ms", destination, stopwatch.ElapsedMilliseconds);
                    onLinkCreated?.Invoke(true);
                    return true;
                }
                catch (IOException ioException)
                {
                    string? sourceVolume = fileSystem!.GetFileStat(effectiveSource)?.Identity.VolumeID;
                    string? destinationVolume = !string.IsNullOrWhiteSpace(linkDir) ? fileSystem.GetDirectoryStat(linkDir)?.Identity.VolumeID : null;
                    bool isUnsupportedVolume =
                        (!string.IsNullOrWhiteSpace(linkDir) && fileSystem.GetVolumeMount(linkDir)?.Kind == VolumeKind.Network)
                        || fileSystem.GetVolumeMount(effectiveSource)?.Kind == VolumeKind.Network
                        || ioException.HResult is unchecked((int)0x80070032) or unchecked((int)0x80070001); // ERROR_NOT_SUPPORTED / ERROR_INVALID_FUNCTION
                    if (!isUnsupportedVolume && (sourceVolume == null || destinationVolume == null || string.Equals(sourceVolume, destinationVolume, StringComparison.OrdinalIgnoreCase)))
                        throw;

                    logger.LogDebug("VFS: Hardlink skipped ({Reason}); falling back to symlink -> '{Link}'", isUnsupportedVolume ? "network or unsupported volume" : "across volumes", destination);
                }

            if (fileSystem != null)
            {
                fileSystem.CreateSymbolicLink(relativeTarget, destination, isDirectory: false);
                stopwatch.Stop();
                if (stopwatch.ElapsedMilliseconds > 20)
                    logger.LogDebug("VFS: Symlink created -> '{Link}' in {Elapsed}ms", destination, stopwatch.ElapsedMilliseconds);
                onLinkCreated?.Invoke(false);
                return true;
            }

            var info = File.CreateSymbolicLink(destination, relativeTarget);
            stopwatch.Stop();
            if (stopwatch.ElapsedMilliseconds > 20)
                logger.LogDebug("VFS: Symlink created -> '{Link}' in {Elapsed}ms", destination, stopwatch.ElapsedMilliseconds); // only log slow operations, to avoid spamming the logs
            if (info.Exists)
                onLinkCreated?.Invoke(false);
            return info.Exists;
        }
        catch (Exception exception)
        {
            string message = IsWindowsSymlinkPrivilegeError(exception)
                ? $"{exception.Message} (Windows requires Developer Mode or Administrator privileges to create symbolic links: https://learn.microsoft.com/en-us/windows/advanced-settings/developer-mode)"
                : exception.Message;
            logger.LogWarning("VFS: Link creation failed -> {Link}: {Message}", destination, message);
            logger.LogDebug(exception, "VFS: Link creation stack trace -> {Link}", destination);
            onError?.Invoke(message);
            return false;
        }
    }

    /// <summary>Determines whether <paramref name="exception"/> indicates Windows rejected symbolic link creation due to missing <c>SeCreateSymbolicLinkPrivilege</c>.</summary>
    /// <param name="exception">The exception thrown while creating a symbolic link.</param>
    /// <returns><c>true</c> if the failure is a Windows symlink privilege error; otherwise, <c>false</c>.</returns>
    private static bool IsWindowsSymlinkPrivilegeError(Exception exception) =>
        OperatingSystem.IsWindows() && (exception.HResult == unchecked((int)0x80070522) || exception.Message.Contains("privilege", StringComparison.OrdinalIgnoreCase));

    /// <summary>Deletes a symbolic link without following its target, handling Windows directory symlinks safely.</summary>
    /// <param name="fileSystem">Shoko file system service.</param>
    /// <param name="path">The symbolic link path to delete.</param>
    public static void DeleteSymbolicLink(IFileSystem fileSystem, string path)
    {
        if (fileSystem.GetStat(path, followSymbolicLinks: false) is SymbolicLinkStat { IsDirectoryLink: true })
            fileSystem.DeleteDirectory(path, recursive: false);
        else
            fileSystem.DeleteFile(path);
    }

    #endregion
}
