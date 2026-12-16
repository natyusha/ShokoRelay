using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace ShokoRelay.Services;

#region Data Models

/// <summary>Snapshot of FFmpeg and FFprobe binary availability on the host system.</summary>
/// <param name="Available">Whether both <c>ffmpeg</c> and <c>ffprobe</c> executables were located.</param>
/// <param name="Directory">Directory containing the located binaries, or <c>null</c> if unavailable.</param>
/// <param name="FfmpegPath">Resolved path to the <c>ffmpeg</c> executable, if found.</param>
/// <param name="FfprobePath">Resolved path to the <c>ffprobe</c> executable, if found.</param>
public sealed record FfmpegStatus(bool Available, string? Directory, string? FfmpegPath, string? FfprobePath);

#endregion

/// <summary>Wrapper around FFmpeg/FFprobe CLI tools used by the AnimeThemes subsystem.</summary>
/// <param name="applicationPath">The parent directory of the Shoko Server executable.</param>
/// <param name="dataPath">The Shoko Server data directory.</param>
/// <param name="logger">Logger instance.</param>
public sealed class FfmpegService(string applicationPath, string dataPath, ILogger<FfmpegService> logger)
{
    #region Setup & State

    /// <summary>Lock object for synchronizing FFmpeg binary discovery.</summary>
    private readonly Lock _ffmpegLock = new();

    /// <summary>Tracks whether FFmpeg paths have been successfully configured.</summary>
    private bool _ffmpegConfigured;

    /// <summary>Tracks whether both FFmpeg and FFprobe executables were located during the last check.</summary>
    private bool _ffmpegAvailable;

    /// <summary>The directory where FFmpeg/FFprobe binaries were last located.</summary>
    private string? _ffmpegDirectory;

    /// <summary>The last evaluated <see cref="AdvancedConfig.FFmpegPath"/> value used to detect runtime setting changes.</summary>
    private string? _lastConfiguredFfmpegPath;

    /// <summary>The resolved path to the FFmpeg executable.</summary>
    private string _ffmpegPath = "ffmpeg";

    /// <summary>The resolved path to the FFprobe executable.</summary>
    private string _ffprobePath = "ffprobe";

    /// <summary>The parent directory of the Shoko Server executable.</summary>
    private readonly string _applicationPath = applicationPath;

    /// <summary>The Shoko Server data directory.</summary>
    private readonly string _dataPath = dataPath;

    /// <summary>The current working directory for FFmpeg process execution.</summary>
    private string _workingDirectory = string.Empty;

    #endregion

    #region Public API

    /// <summary>Checks whether both FFmpeg and FFprobe binaries are available on disk or in the system PATH.</summary>
    /// <param name="forceRefresh">When <c>true</c>, forces a fresh binary scan regardless of cached state.</param>
    /// <returns>An <see cref="FfmpegStatus"/> describing binary availability and resolved paths.</returns>
    public FfmpegStatus GetAvailabilityStatus(bool forceRefresh = false)
    {
        lock (_ffmpegLock)
        {
            if (forceRefresh)
                _ffmpegConfigured = false;
            EnsureFfmpegConfigured();
            return new FfmpegStatus(_ffmpegAvailable, _ffmpegDirectory, _ffmpegAvailable ? _ffmpegPath : null, _ffmpegAvailable ? _ffprobePath : null);
        }
    }

    /// <summary>Probe a media file's duration using ffprobe and return the result as a TimeSpan.</summary>
    /// <param name="inputPath">Path to the media file.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The duration of the media.</returns>
    /// <exception cref="InvalidOperationException">Thrown if ffprobe output is unparseable.</exception>
    public async Task<TimeSpan> ProbeDurationAsync(string inputPath, CancellationToken cancellationToken)
    {
        EnsureFfmpegConfigured();
        var args = new List<string> { "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", inputPath };

        string output = await RunProcessCaptureAsync(_ffprobePath, args, cancellationToken).ConfigureAwait(false);
        return double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
            ? TimeSpan.FromSeconds(seconds)
            : throw new InvalidOperationException("Unable to parse duration from ffprobe output.");
    }

    /// <summary>Convert a media file to an MP3 with embedded metadata.</summary>
    /// <param name="inputPath">Source file path.</param>
    /// <param name="outputPath">Destination path for MP3 (filename or relative path).</param>
    /// <param name="title">Song title metadata tag.</param>
    /// <param name="slugDisplay">Display slug metadata tag (TIT3).</param>
    /// <param name="artist">Artist metadata tag.</param>
    /// <param name="album">Album metadata tag.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="workingDir">Optional working directory for the process.</param>
    /// <returns>A task representing the asynchronous conversion operation.</returns>
    public async Task ConvertToMp3FileAsync(string inputPath, string outputPath, string title, string slugDisplay, string artist, string album, CancellationToken cancellationToken, string? workingDir = null)
    {
        EnsureFfmpegConfigured();
        // csharpier-ignore
        var args = new List<string>
        {
            "-y", "-loglevel", "error", "-i", inputPath, "-vn", "-acodec", "libmp3lame", "-b:a", "320k",
            "-metadata", $"title={EscapeMetadata(title)}",      // Title
            "-metadata", $"TIT3={EscapeMetadata(slugDisplay)}", // Subtitle
            "-metadata", $"artist={EscapeMetadata(artist)}",    // Contributing artists
            "-metadata", $"album={EscapeMetadata(album)}",      // Album
            outputPath,
        };

        await RunProcessAsync(_ffmpegPath, args, cancellationToken, workingDir).ConfigureAwait(false);
    }

    #endregion

    #region Configuration Logic

    /// <summary>Ensures that the paths to the FFmpeg and FFprobe binaries are resolved and verified. Searches the Shoko utilities folders, configured paths, and the system PATH.</summary>
    private void EnsureFfmpegConfigured()
    {
        lock (_ffmpegLock)
        {
            string ffmpegName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
            string ffprobeName = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
            string configured = Settings.Advanced.FFmpegPath ?? string.Empty;
            bool pathSettingChanged = !string.Equals(_lastConfiguredFfmpegPath, configured, StringComparison.Ordinal);

            bool ffmpegValid = _ffmpegAvailable && File.Exists(_ffmpegPath);
            bool ffprobeValid = _ffmpegAvailable && File.Exists(_ffprobePath);

            if (_ffmpegConfigured && !pathSettingChanged && (!_ffmpegAvailable || (ffmpegValid && ffprobeValid)))
                return;

            bool previousAvailable = _ffmpegAvailable;
            string? previousDirectory = _ffmpegDirectory;
            bool hadCheckedBefore = _lastConfiguredFfmpegPath != null;

            _ffmpegConfigured = false;
            _lastConfiguredFfmpegPath = configured;

            // Reset paths to defaults before performing discovery
            _ffmpegPath = ffmpegName;
            _ffprobePath = ffprobeName;

            var (ffmpegFound, ffprobeFound, locatedDirectory) = (false, false, (string?)null);
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(configured))
            {
                try
                {
                    string full = Path.GetFullPath(configured);
                    if (Directory.Exists(full))
                        candidates.Add(full);
                    else if (File.Exists(full))
                    {
                        _ffmpegPath = full;
                        ffmpegFound = true;
                        string? directory = Path.GetDirectoryName(full);
                        if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                            candidates.Add(directory);
                        locatedDirectory ??= directory;
                    }
                    else
                        logger.LogWarning("FfmpegService: Configured FFmpeg path does not exist -> {Path}", full);
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "FfmpegService: Failed to resolve configured FFmpeg path");
                }
            }

            // Dynamically inspect Shoko Utilities folders and system PATH to find binaries placed after server start
            if (!string.IsNullOrWhiteSpace(_applicationPath) && Path.Combine(_applicationPath, "Utilities", "FFmpeg") is { } appUtilitiesDirectory && Directory.Exists(appUtilitiesDirectory))
                candidates.Add(appUtilitiesDirectory);
            if (!string.IsNullOrWhiteSpace(_dataPath) && Path.Combine(_dataPath, "Utilities", "FFmpeg") is { } dataUtilitiesDirectory && Directory.Exists(dataUtilitiesDirectory))
                candidates.Add(dataUtilitiesDirectory);

            if (Environment.GetEnvironmentVariable("PATH") is { Length: > 0 } systemPath)
                foreach (var entry in systemPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    try
                    {
                        string cleaned = entry.Trim('"');
                        if (!string.IsNullOrWhiteSpace(cleaned) && Directory.Exists(cleaned))
                            candidates.Add(cleaned);
                    }
                    catch { }

            foreach (string directory in candidates.Distinct(VfsShared.PathComparer))
            {
                if (!ffmpegFound)
                    (ffmpegFound, locatedDirectory) = TryFindBinary(directory, ffmpegName, ref _ffmpegPath, locatedDirectory);
                if (!ffprobeFound)
                    (ffprobeFound, locatedDirectory) = TryFindBinary(directory, ffprobeName, ref _ffprobePath, locatedDirectory);
                if (ffmpegFound && ffprobeFound)
                    break;
            }

            _ffmpegAvailable = ffmpegFound && ffprobeFound;
            _ffmpegDirectory = locatedDirectory;
            _workingDirectory = DetermineWorkingDirectory(locatedDirectory ?? _dataPath);

            bool stateChanged = !hadCheckedBefore || pathSettingChanged || previousAvailable != _ffmpegAvailable || !string.Equals(previousDirectory, _ffmpegDirectory, VfsShared.PathComparison);
            if (stateChanged)
                if (_ffmpegAvailable)
                    logger.LogInformation("FfmpegService: FFmpeg binaries configured at {Location}", locatedDirectory ?? "multiple locations");
                else
                    logger.LogWarning("FfmpegService: FFmpeg/FFprobe binaries not found in Utilities folders, FFmpeg Path, or system PATH");

            _ffmpegConfigured = true;
        }
    }

    /// <summary>Searches a specific directory for a binary and updates the provided path field if found.</summary>
    /// <param name="directory">The directory to search.</param>
    /// <param name="binaryName">The filename of the binary (e.g., ffmpeg.exe).</param>
    /// <param name="pathField">A reference to the string field storing the resolved path.</param>
    /// <param name="currentLocatedDirectory">The directory where a previous binary in the suite was found, used as a hint.</param>
    /// <returns>A tuple containing a boolean indicating success and the directory where the binary was located.</returns>
    private static (bool Found, string? LocatedDirectory) TryFindBinary(string directory, string binaryName, ref string pathField, string? currentLocatedDirectory)
    {
        string candidate = Path.Combine(directory, binaryName);
        if (!File.Exists(candidate))
            return (false, currentLocatedDirectory);

        pathField = candidate;
        return (true, currentLocatedDirectory ?? directory);
    }

    /// <summary>Resolves a valid working directory for process execution based on a preferred path hint.</summary>
    /// <param name="preferred">The preferred directory or file path to evaluate.</param>
    /// <returns>A confirmed absolute directory path.</returns>
    private string DetermineWorkingDirectory(string preferred) =>
        File.Exists(preferred) && Path.GetDirectoryName(preferred) is string directory && Directory.Exists(directory) ? directory
        : Directory.Exists(preferred) ? preferred
        : (!string.IsNullOrWhiteSpace(_dataPath) && Directory.Exists(_dataPath) ? _dataPath : Environment.CurrentDirectory);

    #endregion

    #region Process Execution

    /// <summary>Executes a process and captures its standard output stream as a string.</summary>
    /// <param name="fileName">The path to the executable.</param>
    /// <param name="args">The list of command line arguments.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The full string content of the process's standard output.</returns>
    private async Task<string> RunProcessCaptureAsync(string fileName, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var startInfo = CreateProcessStartInfo(fileName, args);
        startInfo.RedirectStandardOutput = true;

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = false };
        var stderr = new StringBuilder();
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data != null)
                stderr.AppendLine(eventArgs.Data);
        };

        try
        {
            process.Start();
            process.BeginErrorReadLine();

            string output = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            process.WaitForExit();

            return process.ExitCode != 0 ? throw new InvalidOperationException($"{fileName} exited with code {process.ExitCode}: {stderr.ToString().Trim()}") : output;
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(true);
            }
            catch { }
            throw;
        }
    }

    /// <summary>Executes an FFmpeg process with robust error handling and cancellation cleanup.</summary>
    /// <param name="fileName">The path to the FFmpeg/FFprobe binary.</param>
    /// <param name="args">The list of command line arguments.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="workingDir">Optional working directory for the process.</param>
    /// <returns>A task representing the asynchronous process execution.</returns>
    private async Task RunProcessAsync(string fileName, IReadOnlyList<string> args, CancellationToken cancellationToken, string? workingDir = null)
    {
        var startInfo = CreateProcessStartInfo(fileName, args, workingDir);
        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = false };
        var stderr = new StringBuilder();
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data != null)
                stderr.AppendLine(eventArgs.Data);
        };

        try
        {
            process.Start();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            process.WaitForExit();

            if (process.ExitCode != 0)
                throw new InvalidOperationException($"{fileName} exited with code {process.ExitCode}: {stderr.ToString().Trim()}");
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(true);
            }
            catch { }
            throw;
        }
    }

    /// <summary>Initializes a <see cref="ProcessStartInfo"/> object with common plugin requirements.</summary>
    /// <param name="fileName">The path to the executable file.</param>
    /// <param name="args">The list of command line arguments to provide to the process.</param>
    /// <param name="workingDir">Optional directory override for the process execution.</param>
    /// <returns>A pre-configured <see cref="ProcessStartInfo"/> instance.</returns>
    private ProcessStartInfo CreateProcessStartInfo(string fileName, IReadOnlyList<string> args, string? workingDir = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDir ?? (!string.IsNullOrEmpty(_workingDirectory) ? _workingDirectory : _dataPath),
        };

        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        return startInfo;
    }

    #endregion

    #region Internal Helpers

    /// <summary>Sanitizes metadata values by removing newlines and replacing double quotes with single quotes to ensure command-line argument integrity.</summary>
    /// <param name="value">The raw metadata string to sanitize.</param>
    /// <returns>A sanitized string safe for use in FFmpeg metadata arguments.</returns>
    private static string EscapeMetadata(string value) => value?.Replace("\r", "").Replace("\n", " ").Replace("\"", "'") ?? string.Empty;

    #endregion
}
