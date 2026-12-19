using System.Text;
using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using Shoko.Abstractions.ScheduledActions.Services;
using ShokoRelay.Actions.Scheduled;
using ShokoRelay.Controllers;
using ShokoRelay.Sync;

namespace ShokoRelay.Actions;

/// <summary>Translates Shoko Relay dashboard configurations into native Shoko action triggers and provides shared execution/validation helpers.</summary>
public static class ActionScheduleHelper
{
    #region Schedule Sync

    /// <summary>Synchronizes the configured dashboard intervals with the native scheduled action service while preserving schedules customized in Shoko WebUI.</summary>
    /// <remarks>An action with non-empty Shoko triggers that differ from Relay's expected schedule is treated as trumped until cleared back to Manual Only (no triggers) in Shoko WebUI.</remarks>
    /// <param name="settings">The target relay configuration to apply.</param>
    /// <param name="scheduledActionService">The native scheduled action service.</param>
    /// <param name="previousSettings">Optional previous configuration used to detect user-edited triggers before applying new settings.</param>
    public static void SyncTriggers(RelayConfig settings, IScheduledActionService scheduledActionService, RelayConfig? previousSettings = null)
    {
        int offset = Math.Clamp(settings.Automation.UtcOffsetHours, -12, 14);
        int previousOffset = Math.Clamp((previousSettings ?? settings).Automation.UtcOffsetHours, -12, 14);

        Sync<ShokoImportAction>(scheduledActionService, settings.Automation.ShokoImportFrequencyHours, offset, (previousSettings ?? settings).Automation.ShokoImportFrequencyHours, previousOffset);
        Sync<PlexWatchedSyncAction>(scheduledActionService, settings.Automation.ShokoSyncWatchedFrequencyHours, offset, (previousSettings ?? settings).Automation.ShokoSyncWatchedFrequencyHours, previousOffset);
        Sync<PlexAutomationAction>(scheduledActionService, settings.Automation.PlexAutomationFrequencyHours, offset, (previousSettings ?? settings).Automation.PlexAutomationFrequencyHours, previousOffset);
    }

    /// <summary>Evaluates whether each Relay-managed scheduled action's active Shoko triggers are trumped by a custom schedule in Shoko WebUI.</summary>
    /// <param name="settings">The current relay configuration.</param>
    /// <param name="scheduledActionService">The native scheduled action service.</param>
    /// <returns>An object describing trumped status, trigger counts, tooltips, and next scheduled execution timestamps for each interval.</returns>
    public static object GetScheduleStatus(RelayConfig settings, IScheduledActionService scheduledActionService)
    {
        int offset = Math.Clamp(settings.Automation.UtcOffsetHours, -12, 14);

        // Builds the dashboard override status payload for a single scheduled action type
        object BuildStatus<TAction>(int freqHours)
            where TAction : class, IScheduledAction
        {
            var actionInfo = scheduledActionService.GetScheduledAction<TAction>();
            var expected = BuildExpectedTriggers(freqHours, offset);
            bool overridden = actionInfo != null && IsTrumped(actionInfo.Triggers, expected);
            return new
            {
                overridden,
                triggerCount = actionInfo?.Triggers.Count ?? 0,
                nextRunAt = actionInfo?.NextRunAt,
                tooltip = overridden ? "Overridden in Shoko Scheduled Actions\nSet to Manual Only in Shoko's WebUI to manage here." : null,
            };
        }

        return new
        {
            plexAuto = BuildStatus<PlexAutomationAction>(settings.Automation.PlexAutomationFrequencyHours),
            sync = BuildStatus<PlexWatchedSyncAction>(settings.Automation.ShokoSyncWatchedFrequencyHours),
            import = BuildStatus<ShokoImportAction>(settings.Automation.ShokoImportFrequencyHours),
        };
    }

    /// <summary>Formats human-readable schedule status lines for the diagnostic summary report.</summary>
    /// <param name="settings">The current relay configuration.</param>
    /// <param name="scheduledActionService">The native scheduled action service.</param>
    /// <returns>A list of formatted schedule status lines.</returns>
    public static List<string> GetScheduleDiagnosticLines(RelayConfig settings, IScheduledActionService scheduledActionService)
    {
        int offset = Math.Clamp(settings.Automation.UtcOffsetHours, -12, 14);

        // Formats a single aligned status line for the diagnostic text report
        string FormatLine<TAction>(string label, int freqHours)
            where TAction : class, IScheduledAction
        {
            var actionInfo = scheduledActionService.GetScheduledAction<TAction>();
            var expected = BuildExpectedTriggers(freqHours, offset);
            bool overridden = actionInfo != null && IsTrumped(actionInfo.Triggers, expected);
            int triggerCount = actionInfo?.Triggers.Count ?? 0;
            string nextRun = actionInfo?.NextRunAt is { } nextRunAt ? $"{nextRunAt:yyyy-MM-dd HH:mm:ss} UTC" : "None";
            return $"  {label, -16} | Interval={freqHours}h | Overridden={overridden} | Triggers={triggerCount} | NextRun={nextRun}";
        }

        return
        [
            FormatLine<PlexAutomationAction>("Plex Automation", settings.Automation.PlexAutomationFrequencyHours),
            FormatLine<PlexWatchedSyncAction>("Watch Sync", settings.Automation.ShokoSyncWatchedFrequencyHours),
            FormatLine<ShokoImportAction>("Auto Import", settings.Automation.ShokoImportFrequencyHours),
        ];
    }

    /// <summary>Translates a raw hour interval into optimal clock-aligned triggers and applies them unless trumped by Shoko WebUI.</summary>
    /// <typeparam name="TAction">The scheduled action type to synchronize.</typeparam>
    /// <param name="scheduledActionService">The native scheduled action service.</param>
    /// <param name="freqHours">The target configured interval in hours.</param>
    /// <param name="offset">The target configured UTC offset in hours.</param>
    /// <param name="previousFreqHours">The previous configured interval in hours.</param>
    /// <param name="previousOffset">The previous configured UTC offset in hours.</param>
    private static void Sync<TAction>(IScheduledActionService scheduledActionService, int freqHours, int offset, int previousFreqHours, int previousOffset)
        where TAction : class, IScheduledAction
    {
        var actionInfo = scheduledActionService.GetScheduledAction<TAction>();
        if (actionInfo == null || IsTrumped(actionInfo.Triggers, BuildExpectedTriggers(previousFreqHours, previousOffset)))
            return;

        var triggers = BuildExpectedTriggers(freqHours, offset);
        if (!TriggersMatch(actionInfo.Triggers, triggers))
            scheduledActionService.SetTriggers(actionInfo.ID, triggers);
    }

    /// <summary>Determines whether an action's active triggers have been customized in Shoko WebUI and therefore trump Relay's dashboard settings.</summary>
    /// <param name="actual">The active triggers currently registered in Shoko.</param>
    /// <param name="expected">The expected triggers derived from Relay configuration.</param>
    /// <returns><c>true</c> if non-empty Shoko WebUI triggers differ from Relay's expected triggers; otherwise, <c>false</c>.</returns>
    private static bool IsTrumped(IReadOnlyList<ActionTrigger> actual, List<ActionTrigger> expected) => actual.Count > 0 && !TriggersMatch(actual, expected);

    /// <summary>Builds the expected list of Shoko <see cref="ActionTrigger"/> entries for an interval and UTC offset.</summary>
    /// <param name="freqHours">The configured interval in hours.</param>
    /// <param name="offset">The configured UTC offset in hours.</param>
    /// <returns>The expected trigger list.</returns>
    private static List<ActionTrigger> BuildExpectedTriggers(int freqHours, int offset)
    {
        var triggers = new List<ActionTrigger>();
        if (freqHours > 0)
        {
            // If the interval divides evenly into 24 hours (excluding 1 hour), generate specific daily clock-aligned triggers mapped to the user's timezone via the UTC offset
            if (freqHours > 1 && freqHours <= 24 && 24 % freqHours == 0)
            {
                // Note: Uses the current local offset at sync time, so triggers can drift by 1 hour across DST transitions (fixed via a server restart or saving settings)
                double localOffsetMinutes = DateTimeOffset.Now.Offset.TotalMinutes;
                for (int hourOffset = 0; hourOffset < 24; hourOffset += freqHours)
                {
                    int totalMinutes = (((int)Math.Round(((offset + hourOffset) * 60.0) + localOffsetMinutes) % 1440) + 1440) % 1440;
                    triggers.Add(ActionTrigger.DailyAt(new TimeOnly(totalMinutes / 60, totalMinutes % 60)));
                }
            }
            else
                // For 1 hour, intervals greater than 24 hours, or non-divisors, fall back to a rolling interval
                triggers.Add(ActionTrigger.Every(TimeSpan.FromHours(freqHours)));
        }
        return triggers;
    }

    /// <summary>Compares an action's active triggers against the expected triggers without sensitivity to ordering.</summary>
    /// <param name="actual">The active triggers currently registered in Shoko.</param>
    /// <param name="expected">The expected triggers derived from Relay configuration.</param>
    /// <returns><c>true</c> if both trigger sets are identical; otherwise, <c>false</c>.</returns>
    private static bool TriggersMatch(IReadOnlyList<ActionTrigger> actual, List<ActionTrigger> expected) => actual.Count == expected.Count && actual.ToHashSet().SetEquals(expected);

    #endregion

    #region Action Helpers

    /// <summary>Validates that Plex authentication and at least one configured library target exist.</summary>
    /// <param name="plexClient">The Plex client.</param>
    /// <returns>An <see cref="ActionValidationResult"/> refusal if Plex is not configured; otherwise <c>null</c>.</returns>
    public static ActionValidationResult? ValidatePlexConfigured(PlexClient plexClient) => !plexClient.IsEnabled ? new("Plex server configuration is missing or no library is selected.") : null;

    /// <summary>Validates that Plex is configured and watched-state synchronization is enabled for at least one user group.</summary>
    /// <param name="plexClient">The Plex client.</param>
    /// <param name="configProvider">The configuration provider.</param>
    /// <returns>An <see cref="ActionValidationResult"/> refusal if disabled; otherwise <c>null</c>.</returns>
    public static ActionValidationResult? ValidateWatchedSync(PlexClient plexClient, ConfigProvider configProvider) =>
        ValidatePlexConfigured(plexClient) ?? (configProvider.GetSettings().Automation.ShokoSyncWatchedUserType == SyncUserType.None ? new("Watched sync is disabled because Sync Users is set to None.") : null);

    /// <summary>Validates that VFS generation is not disabled in Shoko Relay settings.</summary>
    /// <returns>An <see cref="ActionValidationResult"/> refusal if disabled; otherwise <c>null</c>.</returns>
    public static ActionValidationResult? ValidateVfsEnabled() => Settings.Advanced.DisableVfsGeneration ? new("VFS generation is disabled in Shoko Relay settings.") : null;

    /// <summary>Executes a watched-state synchronization run under the sync lock and writes the resulting report.</summary>
    /// <param name="syncToShoko">Plex-to-Shoko sync service.</param>
    /// <param name="syncToPlex">Shoko-to-Plex sync service.</param>
    /// <param name="sinceHours">Optional lookback window in hours.</param>
    /// <param name="import">True for Shoko-to-Plex; false for Plex-to-Shoko when <paramref name="bidirectional"/> is false.</param>
    /// <param name="bidirectional">True to run both directions sequentially.</param>
    /// <param name="progress">The queue job progress reporter.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="dryRun">Whether to preview changes without modifying Shoko or Plex.</param>
    /// <param name="ratings">Optional override for including user ratings.</param>
    /// <param name="includeProgress">Optional override for including playback progress.</param>
    /// <param name="ignoreRewatches">Optional override for ignoring rewatches and resolving the earliest Plex watch date.</param>
    /// <returns>A task representing the synchronized execution.</returns>
    public static Task RunWatchedSyncAsync(
        SyncToShoko syncToShoko,
        SyncToPlex syncToPlex,
        int? sinceHours,
        bool import,
        bool bidirectional,
        IProgress<decimal> progress,
        ILogger logger,
        CancellationToken cancellationToken,
        bool dryRun = false,
        bool? ratings = null,
        bool? includeProgress = null,
        bool? ignoreRewatches = null
    ) =>
        RunReportedTaskAsync(
            ShokoRelayConstants.TaskShokoSyncWatched,
            SyncHelper.SyncLock,
            () =>
                SyncHelper.ExecuteWatchedSyncAsync(
                    syncToShoko,
                    syncToPlex,
                    dryRun,
                    sinceHours,
                    ratings,
                    includeProgress,
                    ignoreRewatches,
                    import,
                    bidirectional,
                    users: null,
                    libraryName: null,
                    cancellationToken,
                    progress,
                    logger
                ),
            (builder, result) => Report.BuildSyncWatchedReport(builder, result, ratings, ignoreRewatches, includeProgress),
            progress,
            logger,
            cancellationToken
        );

    /// <summary>Executes missing-file purging and safe Plex trash emptying, returning the consolidated report payload.</summary>
    /// <param name="shokoImportService">Shoko import service.</param>
    /// <param name="plexClient">Plex client.</param>
    /// <param name="dryRun">Whether to preview without removing records or emptying trash.</param>
    /// <param name="trashOnly">Whether to skip Shoko database purging and only evaluate/empty Plex trash.</param>
    /// <param name="threshold">Optional percentage threshold override for Plex trash emptying.</param>
    /// <param name="progress">Optional progress reporter (0 to 100).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A <see cref="ShokoController.PurgeMissingResult"/> summarizing the run.</returns>
    public static async Task<ShokoController.PurgeMissingResult> RunPurgeMissingAsync(
        ShokoImportService shokoImportService,
        PlexClient plexClient,
        bool dryRun,
        bool trashOnly,
        int? threshold,
        IProgress<decimal>? progress,
        CancellationToken cancellationToken
    )
    {
        var skippedOfflineFolders = new List<string>();
        var ignoredMatchedPaths = new List<string>();
        List<string> removed = trashOnly ? [] : [.. await shokoImportService.PurgeMissingFilesAsync(dryRun, cancellationToken, skippedOfflineFolders, ignoredMatchedPaths).ConfigureAwait(false)];
        int ignoredCount = ignoredMatchedPaths.Count;
        int missingFromDiskCount = Math.Max(0, removed.Count - ignoredCount);
        progress?.Report(50);

        var plexRemoved = new List<string>();
        var plexMessages = new List<string>();
        int effectiveThreshold = threshold ?? Settings.Advanced.EmptyPlexTrashThreshold;

        if (effectiveThreshold > 0 && plexClient.IsEnabled)
            foreach (var target in plexClient.GetConfiguredTargets())
            {
                var (_, trashed, message) = await plexClient.EmptyTrashWithSafetyAsync(target, effectiveThreshold, dryRun, cancellationToken).ConfigureAwait(false);
                plexMessages.Add($"[{target.Title}] {message}");
                if (trashed.Count > 0)
                    plexRemoved.AddRange(trashed.Select(item => $"[{target.Title}] {item}"));
            }
        else if (trashOnly)
            plexMessages.Add("Empty Plex Trash is disabled. Configure a threshold under Provider Settings > Advanced or pass 'threshold=N'.");

        return new ShokoController.PurgeMissingResult(dryRun, trashOnly, removed.Count, removed, plexRemoved, plexMessages, skippedOfflineFolders, missingFromDiskCount, ignoredCount);
    }

    /// <summary>Executes a task under a concurrency semaphore, writes its report file, and updates dashboard active state and progress.</summary>
    /// <typeparam name="TResult">The task result payload type.</typeparam>
    /// <param name="taskName">The unique task identifier registered in <see cref="TaskHelper"/>.</param>
    /// <param name="semaphore">The concurrency semaphore protecting the operation.</param>
    /// <param name="executeAsync">The asynchronous work producing the report result.</param>
    /// <param name="reportBuilder">The report formatter delegate.</param>
    /// <param name="progress">The queue job progress reporter.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the synchronized execution.</returns>
    public static async Task RunReportedTaskAsync<TResult>(
        string taskName,
        SemaphoreSlim semaphore,
        Func<Task<TResult>> executeAsync,
        Action<StringBuilder, TResult> reportBuilder,
        IProgress<decimal> progress,
        ILogger logger,
        CancellationToken cancellationToken = default
    )
    {
        progress.Report(0);
        await RunWithTaskLockAsync(
                taskName,
                semaphore,
                async () =>
                {
                    var result = await executeAsync().ConfigureAwait(false);
                    Report.WriteReport($"{taskName}.report", result, reportBuilder, logger);
                    progress.Report(100);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>Executes an action body under a concurrency semaphore while tracking task active state for the dashboard UI.</summary>
    /// <param name="taskName">The unique task identifier registered in <see cref="TaskHelper"/>.</param>
    /// <param name="semaphore">The concurrency semaphore protecting the operation.</param>
    /// <param name="action">The asynchronous work to execute.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the synchronized execution.</returns>
    private static async Task RunWithTaskLockAsync(string taskName, SemaphoreSlim semaphore, Func<Task> action, CancellationToken cancellationToken = default)
    {
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool startedTask = false;
        try
        {
            startedTask = TaskHelper.StartTask(taskName);
            await action().ConfigureAwait(false);
        }
        finally
        {
            if (startedTask)
                TaskHelper.FinishTask(taskName);
            semaphore.Release();
        }
    }

    #endregion
}
