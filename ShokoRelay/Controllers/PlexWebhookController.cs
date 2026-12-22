using System.Text.Json;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Shoko.Abstractions.User.Enums;
using Shoko.Abstractions.User.Services;
using Shoko.Abstractions.User.Update;
using ShokoRelay.Sync;

namespace ShokoRelay.Controllers;

/// <summary>Handles incoming Plex webhook events for scrobbling, ratings, and playback progress.</summary>
/// <param name="configProvider">Configuration provider.</param>
/// <param name="metadataService">Shoko metadata service.</param>
/// <param name="plexClient">Plex client.</param>
/// <param name="plexAuth">Plex authentication service.</param>
/// <param name="userService">Shoko user service.</param>
/// <param name="userDataService">Shoko user data service.</param>
/// <param name="logger">Logger instance.</param>
[ApiController]
[Route(ShokoRelayConstants.BasePath)]
[ApiVersion(ShokoRelayConstants.ApiVersion)]
public class PlexWebhookController(
    ConfigProvider configProvider,
    IMetadataService metadataService,
    PlexClient plexClient,
    PlexAuth plexAuth,
    IUserService userService,
    IUserDataService userDataService,
    ILogger<PlexWebhookController> logger
) : ShokoRelayBaseController(configProvider, metadataService, plexClient, logger)
{
    #region Webhook Setup

    /// <summary>Cached serializer options for Plex webhooks to prevent duplicate reflection metadata construction.</summary>
    private static readonly JsonSerializerOptions s_webhookJsonOptions = new() { PropertyNameCaseInsensitive = false };

    #endregion

    #region Webhook Handler

    /// <summary>Handles scrobble, rating, and progress events from Plex webhooks.</summary>
    /// <returns>Webhook result status.</returns>
    [AllowAnonymous]
    [HttpPost("plex/webhook")]
    public async Task<IActionResult> PluginPlexWebhook()
    {
        if (!Settings.Automation.AutoScrobble)
            return Ok(new { status = "ignored", reason = "auto_scrobble_disabled" });

        // Extract and parse the raw JSON payload from the Plex webhook request stream
        string? payloadJson;
        if (Request.HasFormContentType && Request.Form.TryGetValue("payload", out var payloadForm))
            payloadJson = payloadForm.ToString();
        else
        {
            using var reader = new StreamReader(Request.Body, leaveOpen: true);
            payloadJson = await reader.ReadToEndAsync().ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(payloadJson))
            return BadRequest(new { status = "error", message = "invalid payload" });

        PlexWebhookPayload? webhookEvent = null;
        try
        {
            // Case sensitive to prevent a type conflict between "guid" (string) and "Guid" (array)
            webhookEvent = JsonSerializer.Deserialize<PlexWebhookPayload>(payloadJson, s_webhookJsonOptions);
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Plex: Failed to deserialize webhook payload. Raw JSON: {Json}", payloadJson);
        }

        if (webhookEvent?.Metadata == null)
            return BadRequest(new { status = "error", message = "invalid payload" });

        bool isScrobble = string.Equals(webhookEvent.Event, "media.scrobble", StringComparison.OrdinalIgnoreCase);
        bool isRate = string.Equals(webhookEvent.Event, "media.rate", StringComparison.OrdinalIgnoreCase);
        bool isProgress = string.Equals(webhookEvent.Event, "media.stop", StringComparison.OrdinalIgnoreCase) || string.Equals(webhookEvent.Event, "media.pause", StringComparison.OrdinalIgnoreCase);

        if (!(isScrobble || (isProgress && Settings.Automation.ShokoSyncWatchedIncludeProgress) || (isRate && Settings.Automation.ShokoSyncWatchedIncludeRatings)))
            return Ok(new { status = "ignored", reason = "unsupported_event_type" });

        // Validate the incoming webhook request source against known servers and authorized users
        bool allowed = false;
        string reason = "";
        string? mappedShokoUser = null;

        var owningAccount = ConfigProvider.FindAccountByServerUuid(webhookEvent.Server?.Uuid);
        if (owningAccount == null)
            reason = "unrecognized_server_uuid";
        else
        {
            var plexUser = webhookEvent.Account?.Title?.Trim();
            if (string.IsNullOrWhiteSpace(plexUser))
                reason = "empty_account_title";
            else
            {
                var userType = Settings.Automation.ShokoSyncWatchedUserType;
                string? adminName =
                    string.IsNullOrWhiteSpace(owningAccount.AdminUsername) && (webhookEvent.Owner == true || ConfigProvider.GetUserMappingEntries().Count > 0)
                        ? await plexAuth.GetOrRefreshAccountNameAsync(owningAccount.Token, owningAccount.AdminUsername, owningAccount.Id, HttpContext.RequestAborted).ConfigureAwait(false)
                        : (string.IsNullOrWhiteSpace(owningAccount.AdminUsername) ? null : owningAccount.AdminUsername);

                bool isOwnerAccount =
                    webhookEvent.Owner == true
                    && (webhookEvent.Account?.Id == 1 || (webhookEvent.Account?.Id is not > 1 && (string.IsNullOrEmpty(adminName) || string.Equals(plexUser, adminName, StringComparison.OrdinalIgnoreCase))));

                string? accountIdText = webhookEvent.Account?.Id is > 0 ? webhookEvent.Account.Id.Value.ToString() : null;
                mappedShokoUser = ConfigProvider.ResolveMappedShokoUsername(plexUser, adminName, isOwnerAccount, owningAccount.IsPrimary)
                    ?? (accountIdText != null ? ConfigProvider.ResolveMappedShokoUsername(accountIdText, adminName, isOwnerAccount, owningAccount.IsPrimary) : null);
                bool isMapped = mappedShokoUser != null;

                if (userType == SyncUserType.None)
                    reason = "sync_users_set_to_none";
                else if (isOwnerAccount)
                {
                    bool adminAllowed = userType is SyncUserType.All or SyncUserType.Admin || (userType == SyncUserType.Mapped && isMapped);
                    allowed = adminAllowed;
                    reason = !adminAllowed
                        ? "admin_excluded_by_config"
                        : (webhookEvent.Account?.Id == 1 ? "allowed_admin" : (string.IsNullOrEmpty(adminName) ? "allowed_owner_identity_assumed" : "allowed_admin"));
                }
                else if (userType is SyncUserType.All or SyncUserType.Mapped && isMapped)
                    allowed = true;
                else
                    reason = $"user_not_authorized ({plexUser})";
            }
        }

        if (!allowed)
        {
            Logger.LogInformation("Plex: Webhook ignored -> {Reason} | User: {User} | Event: {Event}", reason, webhookEvent.Account?.Title, webhookEvent.Event);
            return Ok(new { status = "ignored", reason });
        }

        int? shokoEpisodeId = PlexHelper.ExtractShokoEpisodeIdFromGuid(webhookEvent.Metadata.Guid);
        if (!shokoEpisodeId.HasValue)
            return Ok(new { status = "ignored", reason = "no_shoko_guid" });

        var shokoEpisode = MetadataService.GetShokoEpisodeByID(shokoEpisodeId.Value);
        if (shokoEpisode == null)
            return Ok(new { status = "ignored", reason = "episode_not_found" });

        var user = !string.IsNullOrWhiteSpace(mappedShokoUser) ? userService.GetUserByUsername(mappedShokoUser) : userService.GetUsers().OrderBy(shokoUser => shokoUser.LocalID).FirstOrDefault();
        if (user == null)
        {
            if (!string.IsNullOrWhiteSpace(mappedShokoUser))
            {
                Logger.LogWarning("Plex: Webhook ignored -> mapped Shoko user '{ShokoUser}' not found for Plex user '{PlexUser}'", mappedShokoUser, webhookEvent.Account?.Title);
                return Ok(new { status = "ignored", reason = "mapped_shoko_user_not_found" });
            }
            return Ok(new { status = "ignored", reason = "no_shoko_user" });
        }

        bool isMovie = string.Equals(webhookEvent.Metadata.Type, "movie", StringComparison.OrdinalIgnoreCase);
        string typeLabel = isMovie ? "movie" : "episode";
        string itemTitle = isMovie ? (webhookEvent.Metadata.Title ?? shokoEpisode.Series?.GetDisplayTitle() ?? "Unknown") : $"S{webhookEvent.Metadata.ParentIndex ?? 0:D2}E{webhookEvent.Metadata.Index ?? 0:D2}";
        string seriesName = webhookEvent.Metadata.GrandparentTitle ?? shokoEpisode.Series?.GetDisplayTitle() ?? "Unknown Series";

        if (isRate)
        {
            if (webhookEvent.Metadata.UserRating is > 0)
            {
                double clampedRating = Math.Clamp(webhookEvent.Metadata.UserRating.Value, 1.0, 10.0);
                await userDataService.RateEpisode(shokoEpisode, user, clampedRating).ConfigureAwait(false);
                Logger.LogInformation("Plex: Rating applied -> user='{User}', series='{Series}', {Type}='{Item}', rating={Rating}", webhookEvent.Account?.Title, seriesName, typeLabel, itemTitle, clampedRating);
                return Ok(new { status = "ok", rated = true });
            }

            await userDataService.UnrateEpisode(shokoEpisode, user).ConfigureAwait(false);
            Logger.LogInformation("Plex: Rating removed -> user='{User}', series='{Series}', {Type}='{Item}'", webhookEvent.Account?.Title, seriesName, typeLabel, itemTitle);
            return Ok(new { status = "ok", rated = false });
        }

        DateTime? watchedAt = webhookEvent.Metadata.LastViewedAt > 0 ? DateTimeOffset.FromUnixTimeSeconds(webhookEvent.Metadata.LastViewedAt.Value).UtcDateTime : null;

        if (isProgress)
        {
            if (SyncHelper.IsWatched(userDataService.GetEpisodeUserData(shokoEpisode, user)))
                return Ok(new { status = "ignored", reason = "already_watched" });

            if (webhookEvent.Metadata.ViewOffset.HasValue && webhookEvent.Metadata.ViewOffset.Value > 0)
            {
                var update = new VideoUserDataUpdate { ProgressPosition = TimeSpan.FromMilliseconds(webhookEvent.Metadata.ViewOffset.Value), LastUpdatedAt = DateTime.UtcNow };
                foreach (var video in shokoEpisode.Videos ?? [])
                    await userDataService.SaveVideoUserData(video, user, update, VideoUserDataSaveReason.PlaybackProgress).ConfigureAwait(false);

                Logger.LogInformation(
                    "Plex: Progress updated -> user='{User}', series='{Series}', {Type}='{Item}', offset={Offset}",
                    webhookEvent.Account?.Title,
                    seriesName,
                    typeLabel,
                    itemTitle,
                    TimeSpan.FromMilliseconds(webhookEvent.Metadata.ViewOffset.Value)
                );
                return Ok(new { status = "ok", progress_updated = true });
            }
            return Ok(new { status = "ignored", reason = "no_view_offset" });
        }

        if (isScrobble && Settings.Automation.ShokoSyncWatchedIgnoreRewatches && SyncHelper.IsWatched(userDataService.GetEpisodeUserData(shokoEpisode, user)))
        {
            Logger.LogInformation("Plex: Scrobble ignored (already watched) -> user='{User}', series='{Series}', {Type}='{Item}'", webhookEvent.Account?.Title, seriesName, typeLabel, itemTitle);
            return Ok(new { status = "ignored", reason = "already_watched" });
        }

        var saved = await userDataService.SetEpisodeWatchedStatus(shokoEpisode, user, true, watchedAt, videoReason: VideoUserDataSaveReason.PlaybackEnd).ConfigureAwait(false);
        if (saved != null)
            Logger.LogInformation("Plex: Scrobble applied -> user='{User}', series='{Series}', {Type}='{Item}'", webhookEvent.Account?.Title, seriesName, typeLabel, itemTitle);
        return Ok(new { status = "ok", marked = saved != null });
    }

    #endregion
}
