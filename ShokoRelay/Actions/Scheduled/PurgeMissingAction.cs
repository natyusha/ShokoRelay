using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using ShokoRelay.Services;

namespace ShokoRelay.Actions.Scheduled;

/// <summary>Scheduled action to purge missing file records from Shoko and safely empty Plex trash.</summary>
/// <param name="shokoImportService">Shoko import service.</param>
/// <param name="plexClient">Plex client.</param>
/// <param name="logger">Logger instance.</param>
public class PurgeMissingAction(ShokoImportService shokoImportService, PlexClient plexClient, ILogger<PurgeMissingAction> logger) : IScheduledAction
{
    #region Action Metadata

    /// <inheritdoc/>
    public string Name => $"{ShokoRelayConstants.Name}: Purge Missing Files";

    /// <inheritdoc/>
    public string Description => "Removes missing file records from Shoko, triggers AniDB MyList deletion, and safely empties Plex trash.";

    /// <inheritdoc/>
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc/>
    public bool RequiresConfirmation => true;

    /// <inheritdoc/>
    public string ConfirmationMessage => "This will permanently remove missing file records from Shoko, trigger AniDB MyList deletion, and safely empty Plex trash if configured.";

    /// <inheritdoc/>
    public TimeSpan? MinimumInterval => TimeSpan.FromMinutes(10);

    #endregion

    #region Execution

    /// <inheritdoc/>
    public Task Execute(IProgress<decimal> progress, CancellationToken token)
    {
        progress.Report(0);
        return ActionScheduleHelper.RunWithTaskLockAsync(
            ShokoRelayConstants.TaskShokoPurgeMissing,
            VfsShared.VfsLock,
            async () =>
            {
                var result = await ActionScheduleHelper.RunPurgeMissingAsync(shokoImportService, plexClient, dryRun: false, trashOnly: false, threshold: null, progress, token).ConfigureAwait(false);
                ReportHelper.WriteReport(
                    $"{ShokoRelayConstants.TaskShokoPurgeMissing}.report",
                    result,
                    (builder, report) => ReportHelper.BuildPurgeMissingReport(builder, report.DryRun, report.TrashOnly, report.Removed, report.PlexRemoved, report.PlexMessages, report.SkippedOfflineFolders),
                    logger
                );
                progress.Report(100);
            },
            token
        );
    }

    #endregion
}
