using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Shoko.QueueProcessor.Abstractions;
using Shoko.QueueProcessor.Builder;
using Shoko.QueueProcessor.Concurrency;
using Shoko.QueueProcessor.Workers;
using ShokoRelay.Controllers;

namespace ShokoRelay.Jobs;

/// <summary>Base class for all Shoko Relay queue jobs providing progress, cancellation, and dashboard tracking.</summary>
/// <param name="cancellation">Scoped queue cancellation token accessor.</param>
/// <param name="progress">Scoped queue progress reporting accessor.</param>
/// <param name="logger">Logger instance.</param>
[LongRunning]
[RetryPolicy(MaxRetries = 0)]
public abstract class RelayJobBase(IJobCancellationAccessor cancellation, IJobProgressAccessor progress, ILogger logger) : IQueueJob
{
    #region Setup & Properties

    /// <summary>The controller API base URL used when generating report links.</summary>
    [JobKeyIgnore]
    public string ApiBase { get; set; } = string.Empty;

    /// <summary>Whether completion and error results should be surfaced via dashboard task polling.</summary>
    [JobKeyIgnore]
    public bool TrackInDashboard { get; set; } = true;

    /// <summary>The canonical queue job key computed by <see cref="JobKeyBuilder{T}"/> at enqueue time.</summary>
    [JobKeyIgnore]
    public string TrackedJobKey { get; set; } = string.Empty;

    /// <summary>The cancellation token bound to this queue job execution.</summary>
    [JsonIgnore]
    protected CancellationToken CancellationToken => cancellation.Token;

    /// <summary>The progress reporter bound to this queue job execution.</summary>
    [JsonIgnore]
    protected IProgress<decimal> Progress => progress.Progress;

    /// <summary>The logger instance bound to this queue job execution.</summary>
    [JsonIgnore]
    protected ILogger Logger => logger;

    /// <inheritdoc/>
    [JsonIgnore]
    public abstract string TypeName { get; }

    /// <inheritdoc/>
    [JsonIgnore]
    public abstract string Title { get; }

    /// <inheritdoc/>
    [JsonIgnore]
    public virtual Dictionary<string, object> Details => [];

    #endregion

    #region Execution

    /// <inheritdoc/>
    public abstract Task Process();

    /// <summary>Executes a tracked job operation, writes its report file, and propagates cancellation or failure cleanly to the queue worker.</summary>
    /// <typeparam name="TResult">The operation result payload type.</typeparam>
    /// <param name="taskName">The dashboard task identifier.</param>
    /// <param name="reportFileName">The target report filename.</param>
    /// <param name="reportBuilder">The report formatter delegate.</param>
    /// <param name="executeAsync">The asynchronous work to run.</param>
    /// <param name="isCancelled">Optional predicate evaluating whether a returned result ended early due to cancellation.</param>
    /// <param name="semaphore">Optional concurrency semaphore protecting shared resources.</param>
    /// <param name="summarize">Optional delegate returning a concise dashboard summary string and error count.</param>
    /// <returns>A task representing the synchronized job execution.</returns>
    protected async Task ExecuteWithTaskTrackingAsync<TResult>(
        string taskName,
        string reportFileName,
        Action<StringBuilder, TResult> reportBuilder,
        Func<Task<TResult>> executeAsync,
        Func<TResult, bool>? isCancelled = null,
        SemaphoreSlim? semaphore = null,
        Func<TResult, (string Summary, int ErrorCount)>? summarize = null
    )
    {
        string jobKey = !string.IsNullOrEmpty(TrackedJobKey) ? TrackedJobKey : JobKeyBuilder.BuildFor(this);
        string resolvedBase = string.IsNullOrWhiteSpace(ApiBase) ? $"{ServerBaseUrl}{ShokoRelayConstants.BasePath}" : ApiBase;
        string reportUrl = $"{resolvedBase}/reports/{reportFileName}";
        bool acquired = false;
        bool wroteReport = false;
        bool completed = false;

        try
        {
            if (semaphore != null)
            {
                await semaphore.WaitAsync(CancellationToken).ConfigureAwait(false);
                acquired = true;
            }

            TaskHelper.StartTask(taskName);
            Progress.Report(0);

            TResult result = await executeAsync().ConfigureAwait(false);
            Report.WriteReport(reportFileName, result, reportBuilder, logger);
            wroteReport = true;

            var (summary, errorCount) = summarize != null ? summarize(result) : (null, 0);
            bool cancelled = isCancelled?.Invoke(result) == true || CancellationToken.IsCancellationRequested;
            object response = cancelled
                ? new ShokoRelayBaseController.RelayResponse<TResult>(Status: "cancelled", Message: "Task was cancelled.", Data: result, ReportUrl: reportUrl, Summary: summary, ErrorCount: errorCount)
                : new ShokoRelayBaseController.RelayResponse<TResult>(Data: result, ReportUrl: reportUrl, Summary: summary, ErrorCount: errorCount);

            TaskHelper.CompleteTask(taskName, response, jobKey, storeForDashboard: TrackInDashboard);
            completed = true;
            if (cancelled)
                throw new OperationCanceledException(CancellationToken);

            Progress.Report(100);
        }
        catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
        {
            if (!completed)
                TaskHelper.CompleteTask(
                    taskName,
                    new ShokoRelayBaseController.RelayResponse<object>(Status: "cancelled", Message: "Task was cancelled.", ReportUrl: wroteReport ? reportUrl : null),
                    jobKey,
                    storeForDashboard: TrackInDashboard
                );
            throw;
        }
        catch (Exception exception)
        {
            string errorMessage = PlexClient.FormatNetworkError(exception, "remote server");
            if (!completed)
                TaskHelper.CompleteTask(taskName, new ShokoRelayBaseController.RelayResponse<object>(Status: "error", Message: errorMessage, ErrorCount: 1), jobKey, storeForDashboard: TrackInDashboard);
            if (PlexClient.IsNetworkOrTimeoutError(exception, CancellationToken))
            {
                logger.LogWarning("{TypeName}: {Message}", TypeName, errorMessage);
                return;
            }
            throw;
        }
        finally
        {
            if (acquired)
                semaphore?.Release();
        }
    }

    /// <summary>Formats a summary line with an appended error count when errors occurred.</summary>
    /// <param name="errorCount">The total error count.</param>
    /// <param name="summaryText">The base summary metrics text.</param>
    /// <returns>The formatted summary string paired with its error count.</returns>
    protected static (string Summary, int ErrorCount) BuildSummary(int errorCount, string summaryText) => (errorCount > 0 ? $"{summaryText}, errors: {errorCount}" : summaryText, errorCount);

    /// <summary>Produces a compact, key-length-safe identifier for comma-separated series filter strings.</summary>
    /// <param name="filter">The normalized filter string.</param>
    /// <returns><c>"all"</c>, the short filter string, or a 16-character SHA-256 hex digest for long filter lists.</returns>
    public static string ComputeFilterKey(string? filter) =>
        string.IsNullOrWhiteSpace(filter) ? "all"
        : filter.Length <= 64 ? filter
        : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(filter)))[..16];

    /// <summary>Parses a comma-separated list of integer primary series IDs.</summary>
    /// <param name="filter">The normalized comma-separated filter string.</param>
    /// <returns>The parsed list of series IDs.</returns>
    protected static List<int> ParsePrimaryFilterIds(string? filter) =>
        string.IsNullOrWhiteSpace(filter) ? [] : [.. filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse)];

    #endregion
}
