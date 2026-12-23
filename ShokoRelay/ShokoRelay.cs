using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shoko.Abstractions.Core.Exceptions;
using Shoko.Abstractions.Core.Services;
using Shoko.Abstractions.Plugin;
using Shoko.Abstractions.Plugin.Models;
using Shoko.Abstractions.ScheduledActions.Services;
using Shoko.Abstractions.Video.Services;
using ShokoRelay.Actions;
using ShokoRelay.AnimeThemes;
using ShokoRelay.Sync;

namespace ShokoRelay;

#region Service Registration

/// <summary>Registers plugin services and background workers into the DI container.</summary>
public class ServiceRegistration : IPluginServiceRegistration
{
    /// <summary>The explicitly registered metadata source used to claim ownership of local images uploaded by this plugin.</summary>
    public static MetadataSource RelaySource { get; private set; }

    /// <summary>The explicitly registered metadata source used to claim ownership of Plex thumbnails uploaded by this plugin.</summary>
    public static MetadataSource RelayPlexSource { get; private set; }

    /// <summary>Initializes metadata sources before any reflective resolution or service provider building occurs.</summary>
    static ServiceRegistration()
    {
        RelaySource = MetadataSource.Register("Shoko Relay (Local)", ShokoRelayConstants.RelaySourceId, local: true, description: "Local images uploaded and managed by Shoko Relay.");
        RelayPlexSource = MetadataSource.Register("Shoko Relay (Plex)", ShokoRelayConstants.RelayPlexSourceId, local: true, description: "Plex thumbnails uploaded and managed by Shoko Relay.");
    }

    /// <inheritdoc/>
    public static void RegisterServices(IServiceCollection serviceCollection, IApplicationPaths applicationPaths)
    {
        _ = RelaySource;
        _ = RelayPlexSource;

        serviceCollection.AddHttpContextAccessor();

        string clientName = ShokoRelayConstants.Name.Replace(" ", "");
        serviceCollection
            .AddHttpClient(clientName, client => client.DefaultRequestHeaders.Add("User-Agent", $"{clientName}/{ShokoRelayConstants.Version}"))
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() =>
                new SocketsHttpHandler
                {
                    UseCookies = false,
                    AllowAutoRedirect = true,
                    AutomaticDecompression = DecompressionMethods.All,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                }
            );

        serviceCollection.AddSingleton(provider => provider.GetRequiredService<IHttpClientFactory>().CreateClient(clientName));
        serviceCollection.AddSingleton<ConfigProvider>();
        serviceCollection.AddSingleton(provider => new AnimeThemesApi(provider.GetRequiredService<HttpClient>(), provider.GetRequiredService<ILogger<AnimeThemesApi>>()));
        serviceCollection.AddSingleton<AnimeThemesMp3Generator>();
        serviceCollection.AddSingleton<AnimeThemesMapping>();
        serviceCollection.AddSingleton<AnimeThemesWebmDownloader>();
        serviceCollection.AddSingleton<PlexMetadata>();
        serviceCollection.AddSingleton<VfsAssetLinker>();
        serviceCollection.AddSingleton<VfsBuilder>();
        serviceCollection.AddSingleton<VfsWatcher>();
        serviceCollection.AddSingleton<CollectionService>();
        serviceCollection.AddSingleton<CriticRatingService>();
        serviceCollection.AddSingleton<ImageSyncService>();
        serviceCollection.AddSingleton<PlexAutomationService>();
        serviceCollection.AddSingleton<ShokoImportService>();
        serviceCollection.AddSingleton<SourceLinkService>();
        serviceCollection.AddSingleton(provider => new FfmpegService(applicationPaths.ApplicationPath, applicationPaths.DataPath, provider.GetRequiredService<ILogger<FfmpegService>>()));
        serviceCollection.AddSingleton<SyncToShoko>();
        serviceCollection.AddSingleton<SyncToPlex>();
        serviceCollection.AddSingleton<PlexAuth>();
        serviceCollection.AddSingleton<PlexClient>();
        serviceCollection.AddSingleton<PlexCollections>();

        serviceCollection.AddHostedService<ShokoRelay>();
    }
}

#endregion

#region Plugin Descriptor

/// <summary>Plugin entry point and descriptor for Shoko Server.</summary>
public class Plugin : IPlugin
{
    /// <inheritdoc/>
    public Guid ID => new(ShokoRelayConstants.PluginId);

    /// <inheritdoc/>
    public string Name => ShokoRelayConstants.Name;

    /// <inheritdoc/>
    public string? Description => ShokoRelayConstants.Description;

    /// <inheritdoc/>
    public string? EmbeddedThumbnailResourceName => "ShokoRelay.Assets.shoko-relay-logo.png";

    /// <inheritdoc/>
    public string? EmbeddedIconResourceName => "ShokoRelay.Assets.shoko-relay-icon.png";

    /// <inheritdoc/>
    public IReadOnlyList<PluginPage> GetPages() =>
        [
            new() { Name = "Dashboard", Url = $"{ShokoRelayConstants.BasePath}/dashboard" },
            new() { Name = "VFS Browser", Url = $"{ShokoRelayConstants.BasePath}/browser" },
            new() { Name = "AnimeThemes Player", Url = $"{ShokoRelayConstants.BasePath}/player" },
        ];
}

#endregion

/// <summary>Hosted service managing the VFS watcher and automation schedules.</summary>
public class ShokoRelay : BackgroundService
{
    #region Setup & State

    private readonly ILogger<ShokoRelay> _logger;
    private static ConfigProvider? s_configProvider;

    /// <summary>Access current plugin settings.</summary>
    public static RelayConfig Settings => s_configProvider?.GetEffectiveSettings() ?? new RelayConfig();

    /// <summary>Access the Shoko server base URL.</summary>
    public static string ServerBaseUrl => s_configProvider?.ServerBaseUrl ?? "http://localhost:8111";

    /// <summary>Access the plugin config directory.</summary>
    public static string ConfigDirectory => s_configProvider?.ConfigDirectory ?? string.Empty;

    /// <summary>Access the plugin cache directory.</summary>
    public static string CacheDirectory => s_configProvider?.CacheDirectory ?? string.Empty;

    /// <summary>Access the plugin reports directory.</summary>
    public static string ReportsDirectory => s_configProvider?.ReportsDirectory ?? string.Empty;

    /// <summary>Access the Shoko image manager service.</summary>
    public static IImageManager ImageManager { get; private set; } = null!;

    /// <summary>Access the Shoko metadata text manager service.</summary>
    public static IMetadataTextManager? TextManager { get; private set; }

    private readonly VfsWatcher _watcher;
    private readonly ConfigProvider _configProvider;
    private readonly ISystemService _systemService;
    private readonly IScheduledActionService _scheduledActionService;
    private readonly IMetadataService _metadataService;
    private readonly AnimeThemesMapping _atMapping;
    private readonly AnimeThemesMp3Generator _mp3Generator;
    private readonly IVideoService _videoService;

    /// <summary>Generates ParallelOptions pre-configured with the maximum degree of parallelism (clamped to at least 1) and an optional cancellation token.</summary>
    /// <param name="token">Optional cancellation token.</param>
    /// <returns>A configured ParallelOptions instance.</returns>
    public static ParallelOptions DefaultParallelOptions(CancellationToken token = default) => new() { MaxDegreeOfParallelism = Math.Max(1, Settings.Advanced.Parallelism), CancellationToken = token };

    /// <summary>Returns whether TMDB episode numbering should be used, forced to true if TMDB auto-merging is enabled.</summary>
    public static bool EnforceTmdbNumbering => Settings.Advanced.TmdbEpNumbering || Settings.Advanced.MergeTmdbSeries;

    /// <summary>Initializes the Relay hosted service.</summary>
    /// <param name="watcher">VFS filesystem event watcher.</param>
    /// <param name="configProvider">Configuration provider.</param>
    /// <param name="systemService">Shoko system state service.</param>
    /// <param name="scheduledActionService">Shoko scheduled action service.</param>
    /// <param name="metadataService">Shoko metadata service.</param>
    /// <param name="imageManager">Shoko image manager service.</param>
    /// <param name="textManager">Shoko metadata text manager service.</param>
    /// <param name="atMapping">AnimeThemes mapping service.</param>
    /// <param name="mp3Generator">AnimeThemes MP3 generator.</param>
    /// <param name="videoService">Shoko video service.</param>
    /// <param name="logger">Logger instance.</param>
    public ShokoRelay(
        VfsWatcher watcher,
        ConfigProvider configProvider,
        ISystemService systemService,
        IScheduledActionService scheduledActionService,
        IMetadataService metadataService,
        IImageManager imageManager,
        IMetadataTextManager textManager,
        AnimeThemesMapping atMapping,
        AnimeThemesMp3Generator mp3Generator,
        IVideoService videoService,
        ILogger<ShokoRelay> logger
    )
    {
        _watcher = watcher;
        _configProvider = configProvider;
        s_configProvider = configProvider;
        ImageManager = imageManager;
        TextManager = textManager;
        _systemService = systemService;
        _scheduledActionService = scheduledActionService;
        _metadataService = metadataService;
        _atMapping = atMapping;
        _mp3Generator = mp3Generator;
        _videoService = videoService;
        _logger = logger;
        _logger.LogInformation("ShokoRelay v{Version} initialized", ShokoRelayConstants.Version);
    }

    #endregion

    #region Background Service

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _logger.LogInformation("Relay waiting for Shoko Server to reach 'Started' state...");
            await _systemService.WaitForStartupAsync().WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (StartupFailedException exception)
        {
            _logger.LogError(exception, "Shoko Server failed to start -> Relay exiting.");
            return;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            _logger.LogInformation("Shoko Server started -> Caching overrides & initializing native scheduled actions...");
            var startupStopwatch = Stopwatch.StartNew();
            OverrideHelper.Reload(); // Warm up the VFS override cache.
            long overridesWarmMs = startupStopwatch.ElapsedMilliseconds;

            // Sync triggers from current configuration
            startupStopwatch.Restart();
            ActionScheduleHelper.SyncTriggers(Settings, _scheduledActionService);
            long triggersSyncMs = startupStopwatch.ElapsedMilliseconds;

            startupStopwatch.Restart();
            _watcher.Start();
            long watcherStartMs = startupStopwatch.ElapsedMilliseconds;
            _logger.LogInformation("Shoko Server startup hooks ready (overrides={OverridesMs}ms, triggers={TriggersMs}ms, watcher={WatcherMs}ms)", overridesWarmMs, triggersSyncMs, watcherStartMs);

            // Warm MP3, VFS browser, player tree, tag, credit, and sidecar caches asynchronously after VfsWatcher is active so file monitoring is never delayed
            _ = Task.Run(
                async () =>
                {
                    try
                    {
                        var agentSchemes = _configProvider.GetAgentOverrides().Keys.ToList();
                        _logger.LogInformation("Relay: Warming startup caches (MP3 cache, VFS tree, player tree, tags, {OverrideCount} agent override(s), credits, sidecar index)...", agentSchemes.Count);
                        var totalStopwatch = Stopwatch.StartNew();

                        var stepStopwatch = Stopwatch.StartNew();
                        _mp3Generator.GetCachedThemeMp3s();
                        long mp3WarmMs = stepStopwatch.ElapsedMilliseconds;

                        stepStopwatch.Restart();
                        await VfsTreeCache.WarmAsync(_videoService, _mp3Generator, _logger, stoppingToken).ConfigureAwait(false);
                        long vfsTreeWarmMs = stepStopwatch.ElapsedMilliseconds;

                        stepStopwatch.Restart();
                        _atMapping.GetWebmTreeResponse(summary: false);
                        _atMapping.GetWebmTreeResponse(summary: true);
                        long playerTreeWarmMs = stepStopwatch.ElapsedMilliseconds;

                        stepStopwatch.Restart();
                        TagHelper.WarmCache(_metadataService, stoppingToken);
                        long tagWarmMs = stepStopwatch.ElapsedMilliseconds;

                        stepStopwatch.Restart();
                        foreach (var agentScheme in agentSchemes)
                            using (_configProvider.BeginAgentOverrideScope(agentScheme))
                                TagHelper.WarmCache(_metadataService, stoppingToken);
                        long agentTagWarmMs = stepStopwatch.ElapsedMilliseconds;

                        stepStopwatch.Restart();
                        CastHelper.WarmCache(_metadataService, stoppingToken);
                        long creditWarmMs = stepStopwatch.ElapsedMilliseconds;

                        stepStopwatch.Restart();
                        _watcher.WarmSidecarIndex();
                        long sidecarWarmMs = stepStopwatch.ElapsedMilliseconds;

                        totalStopwatch.Stop();
                        _logger.LogInformation(
                            "Relay: Startup caches warmed in {TotalMs}ms "
                                + "(mp3Cache={Mp3Ms}ms, vfsTree={VfsTreeMs}ms, playerTree={PlayerTreeMs}ms, tags={TagMs}ms, agentTags={AgentTagMs}ms, credits={CreditMs}ms, sidecarIndex={SidecarMs}ms)",
                            totalStopwatch.ElapsedMilliseconds,
                            mp3WarmMs,
                            vfsTreeWarmMs,
                            playerTreeWarmMs,
                            tagWarmMs,
                            agentTagWarmMs,
                            creditWarmMs,
                            sidecarWarmMs
                        );
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception exception)
                    {
                        _logger.LogWarning(exception, "Relay: Failed to warm startup caches");
                    }
                },
                stoppingToken
            );

            // Keep the BackgroundService alive to hold VfsWatcher
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }
        finally
        {
            try
            {
                _watcher.Stop();
            }
            catch { }
        }
    }

    /// <inheritdoc/>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Relay stopping...");
        _watcher.Stop();
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    #endregion
}
