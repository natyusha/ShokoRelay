using Shoko.Abstractions.Actions;
using Shoko.Abstractions.ScheduledActions;
using ShokoRelay.AnimeThemes;

namespace ShokoRelay.Actions.Scheduled;

#region All Series

/// <summary>Scheduled action to generate missing Theme.mp3 files across configured folders or all VFS-enabled managed folders.</summary>
/// <param name="mp3Generator">AnimeThemes MP3 generator.</param>
/// <param name="logger">Logger instance.</param>
public class AnimeThemesMp3GenerateAction(AnimeThemesMp3Generator mp3Generator, ILogger<AnimeThemesMp3GenerateAction> logger) : IScheduledAction
{
    /// <inheritdoc/>
    public string Name => $"{ShokoRelayConstants.Name}: Generate Theme.mp3 for All Series";

    /// <inheritdoc/>
    public string Description => "Generates missing Theme.mp3 files across configured folders or all VFS-enabled managed folders.";

    /// <inheritdoc/>
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc/>
    public TimeSpan? MinimumInterval => TimeSpan.FromHours(1);

    /// <inheritdoc/>
    public Task<ActionValidationResult?> Validate(CancellationToken token) => ValidateMp3Targets(mp3Generator);

    /// <summary>Validates that at least one eligible MP3 target folder exists before running a scheduled batch.</summary>
    /// <param name="mp3Generator">AnimeThemes MP3 generator.</param>
    /// <returns>A validation failure if no eligible folders resolve; otherwise, <c>null</c>.</returns>
    internal static Task<ActionValidationResult?> ValidateMp3Targets(AnimeThemesMp3Generator mp3Generator) =>
        Task.FromResult<ActionValidationResult?>(
            mp3Generator.ResolveScheduledTargetFolders().Count == 0
                ? new(Settings.Advanced.AnimeThemesMp3Folders.Count > 0 ? "None of the configured AnimeThemes MP3 folders exist or could be resolved." : "No VFS-enabled managed folders were found.")
                : null
        );

    /// <inheritdoc/>
    public Task Execute(IProgress<decimal> progress, CancellationToken token) =>
        ActionScheduleHelper.RunReportedTaskAsync(
            ShokoRelayConstants.TaskAtMp3Build,
            VfsShared.VfsLock,
            () => mp3Generator.ProcessScheduledBatchAsync(token, progress),
            Report.BuildAtMp3Report,
            progress,
            logger,
            token
        );
}

#endregion

#region Recently Imported Series

/// <summary>Scheduled action to generate missing Theme.mp3 files for the most recently imported series.</summary>
/// <param name="mp3Generator">AnimeThemes MP3 generator.</param>
/// <param name="logger">Logger instance.</param>
public class AnimeThemesMp3RecentAction(AnimeThemesMp3Generator mp3Generator, ILogger<AnimeThemesMp3RecentAction> logger) : IScheduledAction
{
    /// <inheritdoc/>
    public string Name => $"{ShokoRelayConstants.Name}: Generate Theme.mp3 for Recently Imported Series";

    /// <inheritdoc/>
    public string Description => "Generates missing Theme.mp3 files for the most recently imported series across configured or VFS-enabled managed folders.";

    /// <inheritdoc/>
    public ActionCategory Category => ActionCategory.PluginInferred;

    /// <inheritdoc/>
    public TimeSpan? MinimumInterval => TimeSpan.FromHours(1);

    /// <inheritdoc/>
    public Task<ActionValidationResult?> Validate(CancellationToken token) => AnimeThemesMp3GenerateAction.ValidateMp3Targets(mp3Generator);

    /// <inheritdoc/>
    public Task Execute(IProgress<decimal> progress, CancellationToken token) =>
        ActionScheduleHelper.RunReportedTaskAsync(
            ShokoRelayConstants.TaskAtMp3Build,
            VfsShared.VfsLock,
            () => mp3Generator.ProcessScheduledBatchAsync(token, progress, recent: Settings.Playback.AnimeThemesMp3RecentCount),
            Report.BuildAtMp3Report,
            progress,
            logger,
            token
        );
}

#endregion
