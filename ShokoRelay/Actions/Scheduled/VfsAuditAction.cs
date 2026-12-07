using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;

namespace ShokoRelay.Actions.Scheduled;

/// <summary>Scheduled action to audit VFS directories and remove broken symlinks and orphaned folders.</summary>
/// <param name="vfsBuilder">VFS builder.</param>
/// <param name="logger">Logger instance.</param>
public class VfsAuditAction(VfsBuilder vfsBuilder, ILogger<VfsAuditAction> logger) : IScheduledAction
{
    #region Action Metadata

    /// <inheritdoc/>
    public string Name => $"{ShokoRelayConstants.Name}: Audit VFS";

    /// <inheritdoc/>
    public string Description => "Scans VFS directories to remove broken symlinks and orphaned series folders.";

    /// <inheritdoc/>
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc/>
    public TimeSpan? MinimumInterval => TimeSpan.FromMinutes(10);

    #endregion

    #region Execution

    /// <inheritdoc/>
    public Task<ActionValidationResult?> Validate(CancellationToken token) => Task.FromResult(ActionScheduleHelper.ValidateVfsEnabled());

    /// <inheritdoc/>
    public Task Execute(IProgress<decimal> progress, CancellationToken token) =>
        ActionScheduleHelper.RunReportedTaskAsync(
            ShokoRelayConstants.TaskVfsAudit,
            VfsShared.VfsLock,
            () => Task.Run(() => vfsBuilder.Audit(token, progress), token),
            ReportHelper.BuildVfsAuditReport,
            progress,
            logger,
            token
        );

    #endregion
}
