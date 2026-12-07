using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using ShokoRelay.AnimeThemes;

namespace ShokoRelay.Actions.Scheduled;

/// <summary>Scheduled action to audit cached non-OP1 Theme.mp3 files for available OP upgrades.</summary>
/// <param name="mp3Generator">AnimeThemes MP3 generator.</param>
/// <param name="logger">Logger instance.</param>
public class AnimeThemesMp3AuditAction(AnimeThemesMp3Generator mp3Generator, ILogger<AnimeThemesMp3AuditAction> logger) : IScheduledAction
{
    #region Action Metadata

    /// <inheritdoc/>
    public string Name => $"{ShokoRelayConstants.Name}: Audit Theme.mp3 Files";

    /// <inheritdoc/>
    public string Description => "Audits cached non-OP1 Theme.mp3 files for available OP upgrades and repairs missing local slugs.";

    /// <inheritdoc/>
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc/>
    public TimeSpan? MinimumInterval => TimeSpan.FromHours(1);

    #endregion

    #region Execution

    /// <inheritdoc/>
    public Task Execute(IProgress<decimal> progress, CancellationToken token)
    {
        progress.Report(0);
        return ActionScheduleHelper.RunWithTaskLockAsync(
            ShokoRelayConstants.TaskAtMp3Audit,
            mp3Generator.AuditLock,
            async () =>
            {
                var result = await mp3Generator.AuditAsync(token, progress).ConfigureAwait(false);
                ReportHelper.WriteReport($"{ShokoRelayConstants.TaskAtMp3Audit}.report", result, ReportHelper.BuildAtMp3AuditReport, logger);
                progress.Report(100);
            },
            token
        );
    }

    #endregion
}
