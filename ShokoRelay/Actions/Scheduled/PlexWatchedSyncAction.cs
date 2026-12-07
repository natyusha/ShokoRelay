using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using ShokoRelay.Sync;

namespace ShokoRelay.Actions.Scheduled;

#region Plex to Shoko

/// <summary>Scheduled action to synchronize watched states and progress from Plex into Shoko.</summary>
/// <param name="syncToShoko">Watched state sync service (Plex to Shoko).</param>
/// <param name="syncToPlex">Watched state sync service (Shoko to Plex).</param>
/// <param name="plexClient">Plex client.</param>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="logger">Logger instance.</param>
public class PlexWatchedSyncAction(SyncToShoko syncToShoko, SyncToPlex syncToPlex, PlexClient plexClient, ConfigProvider configProvider, ILogger<PlexWatchedSyncAction> logger) : IScheduledAction
{
    /// <inheritdoc/>
    public string Name => $"{ShokoRelayConstants.Name}: Watch Sync (Plex to Shoko)";

    /// <inheritdoc/>
    public string Description => "Synchronizes watched states, ratings, and playback progress from Plex into Shoko.";

    /// <inheritdoc/>
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc/>
    public TimeSpan? MinimumInterval => TimeSpan.FromMinutes(10);

    /// <inheritdoc/>
    public Task<ActionValidationResult?> Validate(CancellationToken token) => Task.FromResult(ActionScheduleHelper.ValidateWatchedSync(plexClient, configProvider));

    /// <inheritdoc/>
    public Task Execute(IProgress<decimal> progress, CancellationToken token)
    {
        var frequency = configProvider.GetSettings().Automation.ShokoSyncWatchedFrequencyHours;
        int lookback = frequency > 0 ? frequency + 1 : 25;
        return ActionScheduleHelper.RunScheduledWatchedSyncAsync(syncToShoko, syncToPlex, lookback, import: false, bidirectional: false, progress, logger, token);
    }
}

#endregion

#region Shoko to Plex

/// <summary>Manual/Shoko-scheduled action to synchronize watched states and progress from Shoko into Plex.</summary>
/// <param name="syncToShoko">Watched state sync service (Plex to Shoko).</param>
/// <param name="syncToPlex">Watched state sync service (Shoko to Plex).</param>
/// <param name="plexClient">Plex client.</param>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="logger">Logger instance.</param>
public class PlexWatchedSyncToPlexAction(SyncToShoko syncToShoko, SyncToPlex syncToPlex, PlexClient plexClient, ConfigProvider configProvider, ILogger<PlexWatchedSyncToPlexAction> logger) : IScheduledAction
{
    /// <inheritdoc/>
    public string Name => $"{ShokoRelayConstants.Name}: Watch Sync (Shoko to Plex)";

    /// <inheritdoc/>
    public string Description => "Synchronizes watched states, ratings, and playback progress from Shoko into Plex.";

    /// <inheritdoc/>
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc/>
    public TimeSpan? MinimumInterval => TimeSpan.FromMinutes(10);

    /// <inheritdoc/>
    public Task<ActionValidationResult?> Validate(CancellationToken token) => Task.FromResult(ActionScheduleHelper.ValidateWatchedSync(plexClient, configProvider));

    /// <inheritdoc/>
    public Task Execute(IProgress<decimal> progress, CancellationToken token) =>
        ActionScheduleHelper.RunScheduledWatchedSyncAsync(syncToShoko, syncToPlex, sinceHours: null, import: true, bidirectional: false, progress, logger, token);
}

#endregion

#region Bidirectional

/// <summary>Manual/Shoko-scheduled action to synchronize watched states and progress in both directions between Plex and Shoko.</summary>
/// <param name="syncToShoko">Watched state sync service (Plex to Shoko).</param>
/// <param name="syncToPlex">Watched state sync service (Shoko to Plex).</param>
/// <param name="plexClient">Plex client.</param>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="logger">Logger instance.</param>
public class PlexWatchedSyncBidirectionalAction(SyncToShoko syncToShoko, SyncToPlex syncToPlex, PlexClient plexClient, ConfigProvider configProvider, ILogger<PlexWatchedSyncBidirectionalAction> logger)
    : IScheduledAction
{
    /// <inheritdoc/>
    public string Name => $"{ShokoRelayConstants.Name}: Watch Sync (Bidirectional)";

    /// <inheritdoc/>
    public string Description => "Synchronizes watched states, ratings, and playback progress in both directions between Plex and Shoko.";

    /// <inheritdoc/>
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc/>
    public TimeSpan? MinimumInterval => TimeSpan.FromMinutes(10);

    /// <inheritdoc/>
    public Task<ActionValidationResult?> Validate(CancellationToken token) => Task.FromResult(ActionScheduleHelper.ValidateWatchedSync(plexClient, configProvider));

    /// <inheritdoc/>
    public Task Execute(IProgress<decimal> progress, CancellationToken token) =>
        ActionScheduleHelper.RunScheduledWatchedSyncAsync(syncToShoko, syncToPlex, sinceHours: null, import: false, bidirectional: true, progress, logger, token);
}

#endregion
