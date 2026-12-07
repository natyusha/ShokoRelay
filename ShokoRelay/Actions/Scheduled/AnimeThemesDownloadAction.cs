using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using Shoko.Abstractions.Video.Services;
using ShokoRelay.AnimeThemes;

namespace ShokoRelay.Actions.Scheduled;

/// <summary>Manual/Shoko-scheduled action to download the 10 most recently added WebM themes from AnimeThemes.</summary>
/// <param name="webmDownloader">AnimeThemes WebM downloader.</param>
/// <param name="videoService">Shoko video service.</param>
/// <param name="logger">Logger instance.</param>
public class AnimeThemesDownloadAction(AnimeThemesWebmDownloader webmDownloader, IVideoService videoService, ILogger<AnimeThemesDownloadAction> logger) : IScheduledAction
{
    #region Action Metadata

    /// <inheritdoc/>
    public string Name => $"{ShokoRelayConstants.Name}: Download Recent AnimeThemes";

    /// <inheritdoc/>
    public string Description => "Downloads the 10 most recently added WebM themes from AnimeThemes and maps them into the CSV.";

    /// <inheritdoc/>
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc/>
    public TimeSpan? MinimumInterval => TimeSpan.FromHours(1);

    #endregion

    #region Execution

    /// <inheritdoc/>
    public Task<ActionValidationResult?> Validate(CancellationToken token) =>
        Task.FromResult<ActionValidationResult?>(
            VfsShared.ResolveAnimeThemesAbsolutePath() == null && VfsShared.GetManagedFolderPaths(videoService, onlyVfsEnabled: true).Count == 0
                ? new("No VFS-enabled managed folder or AnimeThemes destination path is configured.")
                : null
        );

    /// <inheritdoc/>
    public Task Execute(IProgress<decimal> progress, CancellationToken token)
    {
        progress.Report(0);
        return ActionScheduleHelper.RunWithTaskLockAsync(
            ShokoRelayConstants.TaskAtWebmDownload,
            webmDownloader.DownloadLock,
            async () =>
            {
                var result = await webmDownloader.DownloadAsync(new AnimeThemesWebmQuery(null, null, null, Recent: 10), token, progress).ConfigureAwait(false);
                ReportHelper.WriteReport($"{ShokoRelayConstants.TaskAtWebmDownload}.report", result, ReportHelper.BuildWebmDownloadReport, logger);
                progress.Report(100);
            },
            token
        );
    }

    #endregion
}
