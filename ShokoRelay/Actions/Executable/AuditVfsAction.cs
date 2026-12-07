using Shoko.Abstractions.Actions;

namespace ShokoRelay.Actions.Executable;

/// <summary>Executable action to audit VFS directories and remove broken symlinks and orphaned folders.</summary>
/// <param name="vfsBuilder">VFS builder.</param>
/// <param name="logger">Logger instance.</param>
public class AuditVfsAction(VfsBuilder vfsBuilder, ILogger<AuditVfsAction> logger) : IExecutableAction, IProgressReportingAction
{
    #region Setup & Metadata

    private IProgress<decimal> _progress = null!;

    /// <inheritdoc/>
    public string Name => "Audit VFS";

    /// <inheritdoc/>
    public string? Description => "Scans VFS directories to remove broken symlinks and orphaned series folders.";

    /// <inheritdoc/>
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc/>
    public ActionPermission Permission => ActionPermission.Admin;

    #endregion

    #region Execution

    /// <inheritdoc/>
    public void SetProgress(IProgress<decimal> progress) => _progress = progress;

    /// <inheritdoc/>
    public Task<ActionValidationResult?> Validate(CancellationToken token = default) => Task.FromResult(ActionScheduleHelper.ValidateVfsEnabled());

    /// <inheritdoc/>
    public Task Execute(CancellationToken token = default) =>
        ActionScheduleHelper.RunReportedTaskAsync(
            ShokoRelayConstants.TaskVfsAudit,
            VfsShared.VfsLock,
            () => Task.Run(() => vfsBuilder.Audit(token, _progress), token),
            ReportHelper.BuildVfsAuditReport,
            _progress,
            logger,
            token
        );

    #endregion
}
