using System.Text.Json;

namespace ShokoRelay.Vfs;

internal static partial class VfsShared
{
    #region Atomic Writes

    /// <summary>Atomically writes a file via a temporary path move using the supplied writer callback.</summary>
    /// <param name="path">The target file path.</param>
    /// <param name="writeTemp">Callback that writes the contents to the temporary file path.</param>
    public static void WriteAtomic(string path, Action<string> writeTemp)
    {
        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            writeTemp(tempPath);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch { }
            throw;
        }
    }

    /// <summary>Asynchronously and atomically writes a file via a temporary path move using the supplied writer callback.</summary>
    /// <param name="path">The target file path.</param>
    /// <param name="writeTemp">Asynchronous callback that writes the contents to the temporary file path.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe moves and deletions.</param>
    /// <returns>A task representing the asynchronous write operation.</returns>
    private static async Task WriteAtomicAsync(string path, Func<string, CancellationToken, Task> writeTemp, CancellationToken cancellationToken = default, IFileSystem? fileSystem = null)
    {
        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await writeTemp(tempPath, cancellationToken).ConfigureAwait(false);
            if (fileSystem != null)
                fileSystem.MoveFile(tempPath, path, overwrite: true);
            else
                File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (fileSystem != null)
                    fileSystem.DeleteFile(tempPath);
                else if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch { }
            throw;
        }
    }

    /// <summary>Atomically writes text content to a target file via a temporary file move.</summary>
    /// <param name="path">The target file path.</param>
    /// <param name="content">The text content to write.</param>
    public static void WriteTextAtomic(string path, string content) => WriteAtomic(path, temporaryPath => File.WriteAllText(temporaryPath, content));

    /// <summary>Asynchronously and atomically writes text content to a target file via a temporary file move.</summary>
    /// <param name="path">The target file path.</param>
    /// <param name="content">The text content to write.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>A task representing the asynchronous write operation.</returns>
    public static Task WriteTextAtomicAsync(string path, string content, CancellationToken cancellationToken = default) =>
        WriteAtomicAsync(path, (temporaryPath, token) => File.WriteAllTextAsync(temporaryPath, content, token), cancellationToken);

    /// <summary>Atomically writes lines of text to a target file via a temporary file move.</summary>
    /// <param name="path">The target file path.</param>
    /// <param name="lines">The lines to write.</param>
    public static void WriteLinesAtomic(string path, IEnumerable<string> lines) => WriteAtomic(path, temporaryPath => File.WriteAllLines(temporaryPath, lines));

    /// <summary>Asynchronously and atomically writes lines of text to a target file via a temporary file move.</summary>
    /// <param name="path">The target file path.</param>
    /// <param name="lines">The lines to write.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe writes.</param>
    /// <returns>A task representing the asynchronous write operation.</returns>
    public static Task WriteLinesAtomicAsync(string path, IEnumerable<string> lines, CancellationToken cancellationToken = default, IFileSystem? fileSystem = null) =>
        WriteAtomicAsync(
            path,
            async (temporaryPath, token) =>
            {
                if (fileSystem != null)
                {
                    await using var stream = fileSystem.OpenFile(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    await using var writer = new StreamWriter(stream);
                    foreach (var line in lines)
                        await writer.WriteLineAsync(line.AsMemory(), token).ConfigureAwait(false);
                }
                else
                    await File.WriteAllLinesAsync(temporaryPath, lines, token).ConfigureAwait(false);
            },
            cancellationToken,
            fileSystem
        );

    #endregion

    #region Shared Readers

    /// <summary>Opens a file for reading with permissive sharing flags so concurrent writers or deletes are never blocked.</summary>
    /// <param name="path">The file path to open.</param>
    /// <param name="fileSystem">Optional Shoko file system service for long-path-safe access.</param>
    /// <returns>A readable <see cref="Stream"/> opened with <c>FileShare.ReadWrite | FileShare.Delete</c>.</returns>
    public static Stream OpenReadShared(string path, IFileSystem? fileSystem = null) =>
        fileSystem != null
            ? fileSystem.OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
            : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>Reads all text from a file using permissive file-sharing flags so concurrent readers/writers do not collide.</summary>
    /// <param name="path">The file path to read.</param>
    /// <returns>The full text content of the file.</returns>
    public static string ReadAllTextShared(string path)
    {
        using var stream = OpenReadShared(path);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Asynchronously reads all text from a file using permissive file-sharing flags so concurrent readers/writers do not collide.</summary>
    /// <param name="path">The file path to read.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>The full text content of the file.</returns>
    public static async Task<string> ReadAllTextSharedAsync(string path, CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads non-empty trimmed lines from a file using permissive file-sharing flags.</summary>
    /// <param name="path">The file path to read.</param>
    /// <returns>A list of non-empty lines read from the file.</returns>
    public static List<string> ReadLinesShared(string path)
    {
        using var stream = OpenReadShared(path);
        using var reader = new StreamReader(stream);
        var lines = new List<string>();
        while (reader.ReadLine() is { } rawLine)
            if (!string.IsNullOrWhiteSpace(rawLine))
                lines.Add(rawLine);
        return lines;
    }

    #endregion

    #region Blueprint Cache

    /// <summary>Loads the VFS blueprint cache from disk.</summary>
    /// <returns>The deserialized concurrent dictionary representing the blueprint cache.</returns>
    public static ConcurrentDictionary<string, ConcurrentDictionary<int, VfsBlueprintSeries>> LoadBlueprint()
    {
        var blueprint = new ConcurrentDictionary<string, ConcurrentDictionary<int, VfsBlueprintSeries>>(PathComparer);
        if (File.Exists(BlueprintFilePath))
            try
            {
                using var stream = OpenReadShared(BlueprintFilePath);
                if (JsonSerializer.Deserialize<Dictionary<string, Dictionary<int, VfsBlueprintSeries>>>(stream) is { } existing)
                    foreach (var rootPair in existing)
                    {
                        var rootDict = blueprint.GetOrAdd(rootPair.Key, static _ => new());
                        foreach (var seriesPair in rootPair.Value)
                            rootDict.TryAdd(seriesPair.Key, seriesPair.Value);
                    }
            }
            catch { }
        return blueprint;
    }

    /// <summary>Saves the VFS blueprint cache to disk atomically.</summary>
    /// <param name="blueprint">The blueprint data to persist.</param>
    public static void SaveBlueprint(ConcurrentDictionary<string, ConcurrentDictionary<int, VfsBlueprintSeries>> blueprint)
    {
        try
        {
            WriteAtomic(BlueprintFilePath, temporaryPath =>
            {
                using var fileStream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None);
                JsonSerializer.Serialize(fileStream, blueprint);
            });
            Interlocked.Increment(ref s_blueprintVersion);
        }
        catch { }
    }

    #endregion
}
