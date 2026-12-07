using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using ShokoRelay.AnimeThemes;

namespace ShokoRelay.Actions.Scheduled;

/// <summary>Scheduled action to generate missing Theme.mp3 files across configured folders or all VFS-enabled managed folders.</summary>
/// <param name="mp3Generator">AnimeThemes MP3 generator.</param>
/// <param name="logger">Logger instance.</param>
public class AnimeThemesMp3GenerateAction(AnimeThemesMp3Generator mp3Generator, ILogger<AnimeThemesMp3GenerateAction> logger) : IScheduledAction
{
    #region Action Metadata

    /// <inheritdoc/>
    public string Name => $"{ShokoRelayConstants.Name}: Generate Theme.mp3 Files";

    /// <inheritdoc/>
    public string Description => "Generates missing Theme.mp3 files across configured folders or all VFS-enabled managed folders.";

    /// <inheritdoc/>
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc/>
    public TimeSpan? MinimumInterval => TimeSpan.FromHours(1);

    #endregion

    #region Execution

    /// <inheritdoc/>
    public Task<ActionValidationResult?> Validate(CancellationToken token) =>
        Task.FromResult<ActionValidationResult?>(
            mp3Generator.ResolveScheduledTargetFolders().Count == 0
                ? new(Settings.Advanced.AnimeThemesMp3Folders.Count > 0 ? "None of the configured AnimeThemes MP3 folders exist or could be resolved." : "No VFS-enabled managed folders were found.")
                : null
        );

    /// <inheritdoc/>
    public Task Execute(IProgress<decimal> progress, CancellationToken token)
    {
        progress.Report(0);
        return ActionScheduleHelper.RunWithTaskLockAsync(
            ShokoRelayConstants.TaskAtMp3Build,
            VfsShared.VfsLock,
            async () =>
            {
                var result = await mp3Generator.ProcessScheduledBatchAsync(token, progress).ConfigureAwait(false);
                ReportHelper.WriteReport($"{ShokoRelayConstants.TaskAtMp3Build}.report", result, ReportHelper.BuildAtMp3Report, logger);
                progress.Report(100);
            },
            token
        );
    }

    #endregion
}
