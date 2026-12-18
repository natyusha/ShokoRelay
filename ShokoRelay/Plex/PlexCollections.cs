using System.Net;
using System.Net.Http.Headers;

namespace ShokoRelay.Plex;

#region Data Models

/// <summary>Details of a collection assignment operation.</summary>
/// <param name="TargetTitle">Title of the Plex target section.</param>
/// <param name="SectionId">Plex section ID.</param>
/// <param name="CollectionName">Name of the assigned collection.</param>
/// <param name="SeriesId">Shoko series ID.</param>
/// <param name="RatingKey">Plex rating key.</param>
/// <param name="IsMovie">Whether the target library is a movie library.</param>
public sealed record CollectionAssignmentDetail(string TargetTitle, int SectionId, string CollectionName, int SeriesId, int RatingKey, bool IsMovie);

/// <summary>Details of a collection artwork or theme upload operation.</summary>
/// <param name="TargetTitle">Title of the Plex target section.</param>
/// <param name="IsMovie">Whether the target library is a movie library.</param>
/// <param name="Label">Asset label (poster, backdrop, logo, square art, theme).</param>
/// <param name="CollectionName">Name of the collection.</param>
/// <param name="RatingKey">Plex collection rating key.</param>
/// <param name="IsThemeUrl">Whether this entry represents an attempted external Plex theme URL rather than a local file upload.</param>
public sealed record CollectionUploadDetail(string TargetTitle, bool IsMovie, string Label, string CollectionName, int RatingKey, bool IsThemeUrl = false);

/// <summary>Details of a collection deletion operation.</summary>
/// <param name="TargetTitle">Title of the Plex target section.</param>
/// <param name="IsMovie">Whether the target library is a movie library.</param>
/// <param name="CollectionName">Name of the collection.</param>
/// <param name="RatingKey">Plex collection rating key.</param>
/// <param name="SectionId">Plex section ID.</param>
/// <param name="ServerId">Parent Plex server identifier.</param>
public sealed record CollectionDeletionDetail(string TargetTitle, bool IsMovie, string CollectionName, int RatingKey, int SectionId = 0, string ServerId = "");

/// <summary>Outcome of updating unlocked metadata fields on a Plex collection.</summary>
/// <param name="Success">Whether the check and optional update succeeded.</param>
/// <param name="Updated">Whether a metadata <c>PUT</c> was sent to Plex.</param>
/// <param name="LockedFieldsSkipped">Number of managed fields skipped because they are locked in Plex.</param>
public readonly record struct CollectionMetadataUpdateResult(bool Success, bool Updated, int LockedFieldsSkipped);

/// <summary>Details of a single collection lock update operation.</summary>
/// <param name="Library">Plex library section title.</param>
/// <param name="Server">Plex server display name.</param>
/// <param name="Collection">Collection display title.</param>
/// <param name="RatingKey">Plex collection rating key.</param>
/// <param name="Fields">List of metadata field names updated.</param>
public sealed record CollectionLockItemDetail(string Library, string Server, string Collection, int RatingKey, List<string> Fields);

/// <summary>Result returned by <see cref="PlexCollections.SetCollectionLocksAsync"/>.</summary>
/// <param name="Locked">Whether the operation locked or unlocked fields.</param>
/// <param name="DryRun">Whether the operation was executed as a dry run.</param>
/// <param name="Fields">Normalized field names targeted by the operation.</param>
/// <param name="Processed">Total collections inspected.</param>
/// <param name="Updated">Total collections updated (or previewed in dry-run mode).</param>
/// <param name="Skipped">Total collections skipped because target fields already matched.</param>
/// <param name="Errors">Total errors encountered.</param>
/// <param name="Items">Detailed list of updated collection entries.</param>
/// <param name="ErrorsList">List of error messages.</param>
public sealed record CollectionLocksResult(
    bool Locked,
    bool DryRun,
    IReadOnlyList<string> Fields,
    int Processed,
    int Updated,
    int Skipped,
    int Errors,
    List<CollectionLockItemDetail> Items,
    List<string> ErrorsList
);

#endregion

/// <summary>Provides utilities for working with Plex collections.</summary>
/// <param name="httpClient">HTTP client.</param>
/// <param name="plexClient">Plex client.</param>
/// <param name="fileSystem">Shoko file system service.</param>
/// <param name="logger">Logger instance.</param>
public class PlexCollections(HttpClient httpClient, PlexClient plexClient, IFileSystem fileSystem, ILogger<PlexCollections> logger)
{
    #region State

    /// <summary>Collection metadata field names managed by Shoko Relay.</summary>
    public static readonly string[] MetadataLockFields = ["title", "titleSort", "summary", "contentRating", "theme"];

    /// <summary>Whether Plex integration is enabled.</summary>
    public bool IsEnabled => plexClient.IsEnabled;

    #endregion

    #region Collection Discovery

    /// <summary>Looks up or creates a collection in a specific library target.</summary>
    /// <param name="collectionName">The collection name.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The collection ID or null.</returns>
    public async Task<int?> GetOrCreateCollectionIdAsync(string collectionName, PlexLibraryTarget target, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(collectionName) || target == null)
            return null;

        try
        {
            // Find a collection ID by title, enforcing an exact match to prevent Plex search fuzziness from merging unrelated collections
            // IMPORTANT: The first equal sign for exact "==" matches must be URI encoded for it to function "%3D="
            using var findRequest = plexClient.CreateRequest(
                HttpMethod.Get,
                $"/library/sections/{target.SectionId}/collections?title%3D={Uri.EscapeDataString(collectionName)}&X-Plex-Container-Size=50",
                target
            );
            using var findResponse = await httpClient.SendAsync(findRequest, cancellationToken).ConfigureAwait(false);
            var findContainer = await PlexApi.ReadContainerAsync(findResponse, cancellationToken).ConfigureAwait(false);
            var existingMeta = findContainer?.Metadata?.FirstOrDefault(collection => string.Equals(collection.Title, collectionName, StringComparison.OrdinalIgnoreCase));
            if (int.TryParse(existingMeta?.RatingKey, out int existingId))
                return existingId;

            // Create a new collection in the specified target library
            string path = $"/library/collections?title={Uri.EscapeDataString(collectionName)}&titleSort={Uri.EscapeDataString(collectionName)}&sectionId={target.SectionId}&type={(int)target.LibraryType}";
            using var createRequest = plexClient.CreateRequest(HttpMethod.Post, path, target);
            using var createResponse = await httpClient.SendAsync(createRequest, cancellationToken).ConfigureAwait(false);
            if (!createResponse.IsSuccessStatusCode)
            {
                var body = await createResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                logger.LogWarning(
                    "PlexCollections: Create collection failed with status {StatusCode} for title {Title} on {ServerUrl}/{SectionId}. Response: {Response}",
                    createResponse.StatusCode,
                    collectionName,
                    target.ServerUrl,
                    target.SectionId,
                    body?.Length > 1024 ? body[..1024] + "..." : body
                );
                return null;
            }
            var createdContainer = await PlexApi.ReadContainerAsync(createResponse, cancellationToken).ConfigureAwait(false);
            var createdMeta = createdContainer?.Metadata?.FirstOrDefault(collection => string.Equals(collection.Title, collectionName, StringComparison.OrdinalIgnoreCase));
            return int.TryParse(createdMeta?.RatingKey, out int createdId) ? createdId : null;
        }
        catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
        {
            logger.LogWarning("PlexCollections: Network error during collection creation for {Title} -> {Message}", collectionName, PlexClient.FormatNetworkError(exception));
            return null;
        }
    }

    #endregion

    #region Upload Operations

    /// <summary>Uploads a custom collection image (poster, backdrop, logo, or square art) to Plex.</summary>
    /// <remarks>The image is streamed from the local disk and sent as the request body, avoiding loopback networking issues.</remarks>
    /// <param name="collectionId">Plex collection ID.</param>
    /// <param name="imagePath">The local filesystem path to the image.</param>
    /// <param name="subEndpoint">Plex metadata sub-endpoint (e.g. posters, arts, clearLogos, squareArts).</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the upload was successful; otherwise, false.</returns>
    public Task<bool> UploadCollectionImageAsync(int collectionId, string imagePath, string subEndpoint, PlexLibraryTarget target, CancellationToken cancellationToken = default) =>
        UploadCollectionAssetAsync(collectionId, imagePath, subEndpoint, ImageHelper.GetMimeType(Path.GetExtension(imagePath)) ?? "image/jpeg", target, cancellationToken);

    /// <summary>Uploads a custom collection theme audio file to Plex and unlocks the theme field so future edits are not blocked.</summary>
    /// <param name="collectionId">Plex collection ID.</param>
    /// <param name="themePath">The local filesystem path to the MP3 theme file.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the upload was successful; otherwise, false.</returns>
    public async Task<bool> UploadCollectionThemeAsync(int collectionId, string themePath, PlexLibraryTarget target, CancellationToken cancellationToken = default)
    {
        if (!await UploadCollectionAssetAsync(collectionId, themePath, "themes", "audio/mpeg", target, cancellationToken).ConfigureAwait(false))
            return false;

        await SetCollectionFieldLocksAsync(collectionId, ["theme"], locked: false, target, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Sets a collection's theme song in Plex to an external HTTP(S) audio URL and unlocks the theme field.</summary>
    /// <param name="collectionId">Plex collection ID.</param>
    /// <param name="themeUrl">The HTTP(S) MP3 theme URL.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if Plex accepted the theme URL; otherwise, false.</returns>
    public async Task<bool> SetCollectionThemeUrlAsync(int collectionId, string themeUrl, PlexLibraryTarget target, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled || collectionId <= 0 || string.IsNullOrWhiteSpace(themeUrl) || target == null)
            return false;

        try
        {
            using var request = plexClient.CreateRequest(HttpMethod.Put, $"/library/metadata/{collectionId}/theme?url={Uri.EscapeDataString(themeUrl)}", target);
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                await SetCollectionFieldLocksAsync(collectionId, ["theme"], locked: false, target, cancellationToken).ConfigureAwait(false);
                return true;
            }

            logger.LogDebug("PlexCollections: Set theme URL returned {StatusCode} for collection {CollectionId} -> {Url}", response.StatusCode, collectionId, themeUrl);
        }
        catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
        {
            logger.LogWarning(
                "PlexCollections: Set theme URL failed for collection {CollectionId} on {ServerUrl}/{SectionId} -> {Message}",
                collectionId,
                target.ServerUrl,
                target.SectionId,
                PlexClient.FormatNetworkError(exception)
            );
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "PlexCollections: Set theme URL failed for collection {CollectionId} on {ServerUrl}/{SectionId}", collectionId, target.ServerUrl, target.SectionId);
        }
        return false;
    }

    /// <summary>Deletes a collection artwork element (<c>poster</c>, <c>art</c>, <c>clearLogo</c>, or <c>squareArt</c>) in Plex when supported by the server.</summary>
    /// <param name="collectionId">Plex collection ID.</param>
    /// <param name="element">Plex element name (<c>poster</c>, <c>art</c>, <c>clearLogo</c>, or <c>squareArt</c>).</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if Plex accepted the deletion; otherwise, false.</returns>
    public async Task<bool> DeleteCollectionArtworkAsync(int collectionId, string element, PlexLibraryTarget target, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled || collectionId <= 0 || string.IsNullOrWhiteSpace(element) || target == null)
            return false;

        try
        {
            using var deleteRequest = plexClient.CreateRequest(HttpMethod.Delete, $"/library/metadata/{collectionId}/{element}", target);
            using var deleteResponse = await httpClient.SendAsync(deleteRequest, cancellationToken).ConfigureAwait(false);
            if (deleteResponse.IsSuccessStatusCode)
                return true;

            if (deleteResponse.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                return false;

            logger.LogDebug(
                "PlexCollections: Delete {Element} returned {StatusCode} for collection {CollectionId} on {ServerUrl}/{SectionId}",
                element,
                deleteResponse.StatusCode,
                collectionId,
                target.ServerUrl,
                target.SectionId
            );
        }
        catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
        {
            logger.LogWarning(
                "PlexCollections: Delete {Element} failed for collection {CollectionId} on {ServerUrl}/{SectionId} -> {Message}",
                element,
                collectionId,
                target.ServerUrl,
                target.SectionId,
                PlexClient.FormatNetworkError(exception)
            );
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "PlexCollections: Delete {Element} failed for collection {CollectionId} on {ServerUrl}/{SectionId}", element, collectionId, target.ServerUrl, target.SectionId);
        }
        return false;
    }

    /// <summary>Clears a collection's theme song in Plex and ensures the theme field remains unlocked.</summary>
    /// <param name="collectionId">Plex collection ID.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the theme was cleared; otherwise, false.</returns>
    public async Task<bool> DeleteCollectionThemeAsync(int collectionId, PlexLibraryTarget target, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled || collectionId <= 0 || target == null)
            return false;

        try
        {
            using var deleteRequest = plexClient.CreateRequest(HttpMethod.Delete, $"/library/metadata/{collectionId}/theme", target);
            using var deleteResponse = await httpClient.SendAsync(deleteRequest, cancellationToken).ConfigureAwait(false);
            if (deleteResponse.IsSuccessStatusCode)
            {
                await SetCollectionFieldLocksAsync(collectionId, ["theme"], locked: false, target, cancellationToken).ConfigureAwait(false);
                return true;
            }

            // Fallback for older PMS versions that do not support DELETE /library/metadata/{ids}/theme
            if (
                deleteResponse.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                && await plexClient.SendActionAsync(HttpMethod.Put, $"/library/metadata/{collectionId}?theme=&theme.locked=0", target, $"Clear theme for {collectionId}", cancellationToken).ConfigureAwait(false)
            )
                return true;

            logger.LogWarning(
                "PlexCollections: Delete theme failed with status {StatusCode} for collection {CollectionId} on {ServerUrl}/{SectionId}",
                deleteResponse.StatusCode,
                collectionId,
                target.ServerUrl,
                target.SectionId
            );
        }
        catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
        {
            logger.LogWarning(
                "PlexCollections: Delete theme failed for collection {CollectionId} on {ServerUrl}/{SectionId} -> {Message}",
                collectionId,
                target.ServerUrl,
                target.SectionId,
                PlexClient.FormatNetworkError(exception)
            );
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "PlexCollections: Delete theme failed for collection {CollectionId} on {ServerUrl}/{SectionId}", collectionId, target.ServerUrl, target.SectionId);
        }
        return false;
    }

    /// <summary>Streams a local collection image or theme audio file directly to the Plex metadata upload endpoint.</summary>
    /// <param name="collectionId">Plex collection ID.</param>
    /// <param name="filePath">The local filesystem path to the asset file.</param>
    /// <param name="subEndpoint">Plex metadata upload sub-endpoint (e.g. posters, arts, clearLogos, squareArts, themes).</param>
    /// <param name="contentType">MIME content type sent on the upload body.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the upload succeeded; otherwise, false.</returns>
    private async Task<bool> UploadCollectionAssetAsync(int collectionId, string filePath, string subEndpoint, string contentType, PlexLibraryTarget target, CancellationToken cancellationToken = default)
    {
        string action = $"Upload {subEndpoint} for {collectionId}";
        try
        {
            if (!fileSystem.FileExists(filePath))
            {
                logger.LogWarning("PlexCollections: {Action} failed because the file does not exist at {FilePath}", action, filePath);
                return false;
            }

            using var fileStream = fileSystem.OpenFile(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var request = plexClient.CreateRequest(HttpMethod.Post, $"/library/metadata/{collectionId}/{subEndpoint}", target);

            var content = new StreamContent(fileStream);
            content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            request.Content = content;

            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return true;

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            logger.LogWarning(
                "PlexCollections: {Action} failed with status {StatusCode} on {ServerUrl}/{SectionId} -> Response {Response}",
                action,
                response.StatusCode,
                target.ServerUrl,
                target.SectionId,
                body?.Length > 1024 ? body[..1024] + "..." : body
            );
        }
        catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
        {
            logger.LogWarning("PlexCollections: {Action} failed on {ServerUrl}:{SectionId} -> {Message}", action, target.ServerUrl, target.SectionId, PlexClient.FormatNetworkError(exception));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "PlexCollections: {Action} failed for {ServerUrl}:{SectionId}", action, target.ServerUrl, target.SectionId);
        }
        return false;
    }

    #endregion

    #region Item Assignment

    /// <summary>Assigns an item to a collection by updating metadata.</summary>
    /// <param name="ratingKey">The Plex rating key.</param>
    /// <param name="collectionName">Collection name.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="skipCheck">When <c>true</c>, skips the pre-flight Plex GET check if the caller has already verified collection membership.</param>
    /// <param name="tagIndex">The zero-based collection tag index to write so existing excluded collections are preserved.</param>
    /// <returns>True on success.</returns>
    public async Task<bool> AssignCollectionToItemByMetadataAsync(
        int ratingKey,
        string collectionName,
        PlexLibraryTarget target,
        CancellationToken cancellationToken = default,
        bool skipCheck = false,
        int tagIndex = 0
    )
    {
        if (!IsEnabled || ratingKey <= 0 || string.IsNullOrWhiteSpace(collectionName) || target == null)
            return false;

        if (!skipCheck)
            try
            {
                using var checkRequest = plexClient.CreateRequest(HttpMethod.Get, $"/library/metadata/{ratingKey}?X-Plex-Container-Size=1", target);
                using var checkResponse = await httpClient.SendAsync(checkRequest, cancellationToken).ConfigureAwait(false);
                if (
                    checkResponse.IsSuccessStatusCode
                    && (await PlexApi.ReadContainerAsync(checkResponse, cancellationToken).ConfigureAwait(false))
                        ?.Metadata?.FirstOrDefault()
                        ?.Collection?.Any(tagEntry => string.Equals(tagEntry.Tag, collectionName, StringComparison.OrdinalIgnoreCase)) == true
                )
                    return true;
            }
            catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
            {
                logger.LogWarning("PlexCollections: Pre-check failed for RatingKey {RatingKey} -> {Message}", ratingKey, PlexClient.FormatNetworkError(exception));
                return false;
            }

        return await plexClient
            .SendActionAsync(
                HttpMethod.Put,
                $"/library/metadata/{ratingKey}?collection%5B{Math.Max(0, tagIndex)}%5D.tag.tag={Uri.EscapeDataString(collectionName)}",
                target,
                $"Assign '{collectionName}' to {ratingKey}",
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>Removes a collection tag from an item by updating metadata.</summary>
    /// <param name="ratingKey">The Plex rating key.</param>
    /// <param name="collectionName">Collection name to remove.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True on success.</returns>
    public Task<bool> RemoveCollectionFromItemAsync(int ratingKey, string collectionName, PlexLibraryTarget target, CancellationToken cancellationToken = default) =>
        plexClient.SendActionAsync(
            HttpMethod.Put,
            $"/library/metadata/{ratingKey}?collection%5B%5D.tag.tag-={Uri.EscapeDataString(collectionName)}",
            target,
            $"Remove '{collectionName}' from {ratingKey}",
            cancellationToken
        );

    #endregion

    #region Cleanup Operations

    /// <summary>Scans all configured Plex libraries and deletes empty collections.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of deleted collection details.</returns>
    public Task<List<CollectionDeletionDetail>> DeleteEmptyCollectionsAsync(CancellationToken cancellationToken = default) =>
        DeleteEmptyCollectionsForTargetsAsync(plexClient.GetConfiguredTargets(), dryRun: false, preloadedCollections: null, cancellationToken);

    /// <summary>Evaluates and optionally deletes empty non-smart, non-excluded collections across the supplied Plex library targets.</summary>
    /// <param name="targets">Target Plex libraries to scan.</param>
    /// <param name="dryRun">When <c>true</c>, previews deletions without sending <c>DELETE</c> requests to Plex.</param>
    /// <param name="preloadedCollections">Optional pre-fetched collections keyed by <c>(ServerId, SectionId)</c> to avoid duplicate queries.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of deleted (or dry-run previewed) collection details.</returns>
    public async Task<List<CollectionDeletionDetail>> DeleteEmptyCollectionsForTargetsAsync(
        IReadOnlyList<PlexLibraryTarget> targets,
        bool dryRun = false,
        IReadOnlyDictionary<(string ServerId, int SectionId), List<PlexMetadataItem>>? preloadedCollections = null,
        CancellationToken cancellationToken = default
    )
    {
        var deleted = new List<CollectionDeletionDetail>();
        if (!IsEnabled || targets.Count == 0)
            return deleted;

        var excludedKeywords = PlexHelper.GetExcludedCollectionKeywords();
        string logPrefix = dryRun ? "[DRYRUN] " : string.Empty;

        foreach (var target in targets)
        {
            bool isMovie = target.LibraryType == PlexLibraryType.Movie;
            List<PlexMetadataItem> collections;
            if (preloadedCollections != null && preloadedCollections.TryGetValue((target.ServerId, target.SectionId), out var cached))
                collections = cached;
            else
                try
                {
                    collections = await plexClient.GetSectionCollectionsAsync(target, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
                {
                    logger.LogWarning("PlexCollections: Skipping empty collection cleanup in section {SectionId} -> {Message}", target.SectionId, PlexClient.FormatNetworkError(exception));
                    continue;
                }

            var nonEmptyTitles = collections
                .Where(collection => collection.ChildCount > 0 && !string.IsNullOrEmpty(collection.Title))
                .Select(collection => collection.Title)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var collectionItem in collections)
            {
                // Exclude smart and excluded collections from automatic empty collection deletion
                if (PlexHelper.IsPlexTrue(collectionItem.Smart) || PlexHelper.IsCollectionExcluded(collectionItem.Title, excludedKeywords))
                    continue;

                if (int.TryParse(collectionItem.RatingKey, out int collectionId) && collectionItem.ChildCount == 0)
                {
                    // Never delete an empty duplicate collection when a populated collection with the same title exists, as Plex deletes matching tags across the section
                    if (!string.IsNullOrEmpty(collectionItem.Title) && nonEmptyTitles.Contains(collectionItem.Title))
                    {
                        logger.LogWarning(
                            "PlexCollections: Skipping empty duplicate collection '{Title}' (RatingKey: {RatingKey}) in section {SectionId} because a populated collection with the same title exists",
                            collectionItem.Title,
                            collectionId,
                            target.SectionId
                        );
                        continue;
                    }

                    if (
                        dryRun
                        || await plexClient.SendActionAsync(HttpMethod.Delete, $"/library/collections/{collectionId}", target, $"Delete collection {collectionId}", cancellationToken).ConfigureAwait(false)
                    )
                    {
                        logger.LogInformation(
                            "PlexCollections: {Prefix}{Verb} empty collection '{Title}' (RatingKey: {RatingKey}) in section {SectionId}",
                            logPrefix,
                            dryRun ? "Would delete" : "Deleted",
                            collectionItem.Title ?? "Unknown",
                            collectionId,
                            target.SectionId
                        );
                        deleted.Add(new CollectionDeletionDetail(target.Title, isMovie, collectionItem.Title ?? "Unknown", collectionId, target.SectionId, target.ServerId));
                    }
                }
            }
        }
        return deleted;
    }

    #endregion

    #region Metadata Updates

    /// <summary>Queries Plex for full metadata (including locked field flags and active theme status) on a single collection.</summary>
    /// <param name="collectionId">Plex collection rating key.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The resolved <see cref="PlexMetadataItem"/>, or <c>null</c> if the lookup failed.</returns>
    public async Task<PlexMetadataItem?> GetCollectionMetadataAsync(int collectionId, PlexLibraryTarget target, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled || collectionId <= 0 || target == null)
            return null;

        try
        {
            using var request = plexClient.CreateRequest(HttpMethod.Get, $"/library/metadata/{collectionId}", target);
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var container = await PlexApi.ReadContainerAsync(response, cancellationToken).ConfigureAwait(false);
            return container?.Metadata?.FirstOrDefault();
        }
        catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
        {
            logger.LogWarning(
                "PlexCollections: Failed to query metadata for collection {CollectionId} on {ServerUrl}/{SectionId} -> {Message}",
                collectionId,
                target.ServerUrl,
                target.SectionId,
                PlexClient.FormatNetworkError(exception)
            );
            return null;
        }
    }

    /// <summary>Queries Plex for the set of currently locked metadata field names on a single collection.</summary>
    /// <param name="collectionId">Plex collection rating key.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A case-insensitive set of locked field names, or <c>null</c> if the lookup failed.</returns>
    public async Task<HashSet<string>?> GetCollectionLockedFieldsAsync(int collectionId, PlexLibraryTarget target, CancellationToken cancellationToken = default) =>
        (await GetCollectionMetadataAsync(collectionId, target, cancellationToken).ConfigureAwait(false))?.GetLockedFieldNames();

    /// <summary>Batch-fetches full <see cref="PlexMetadataItem"/> entries (including locks and theme state) for a set of Plex collections.</summary>
    /// <param name="collectionIds">Collection rating keys to inspect.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A dictionary mapping each resolved collection ID to its <see cref="PlexMetadataItem"/>.</returns>
    public async Task<Dictionary<int, PlexMetadataItem>> GetCollectionMetadataMapAsync(IEnumerable<int> collectionIds, PlexLibraryTarget target, CancellationToken cancellationToken = default)
    {
        var metadataMap = new Dictionary<int, PlexMetadataItem>();
        if (!IsEnabled || target == null)
            return metadataMap;

        foreach (int[] chunk in collectionIds.Where(static collectionId => collectionId > 0).Distinct().Chunk(50))
        {
            try
            {
                using var request = plexClient.CreateRequest(HttpMethod.Get, $"/library/metadata/{string.Join(',', chunk)}", target);
                using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var container = await PlexApi.ReadContainerAsync(response, cancellationToken).ConfigureAwait(false);
                if (container?.Metadata != null)
                    foreach (var item in container.Metadata)
                        if (int.TryParse(item.RatingKey, out int ratingKey))
                            metadataMap[ratingKey] = item;
            }
            catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
            {
                logger.LogWarning(
                    "PlexCollections: Batch collection metadata lookup failed on {ServerUrl}/{SectionId} -> {Message}",
                    target.ServerUrl,
                    target.SectionId,
                    PlexClient.FormatNetworkError(exception)
                );
                break;
            }

            foreach (int collectionId in chunk)
                if (!metadataMap.ContainsKey(collectionId) && await GetCollectionMetadataAsync(collectionId, target, cancellationToken).ConfigureAwait(false) is { } singleItem)
                    metadataMap[collectionId] = singleItem;
        }

        return metadataMap;
    }

    /// <summary>Batch-fetches locked metadata field names for a set of Plex collections, falling back to single lookups for any missing items.</summary>
    /// <param name="collectionIds">Collection rating keys to inspect.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A dictionary mapping each resolved collection ID to its case-insensitive set of locked field names.</returns>
    public async Task<Dictionary<int, HashSet<string>>> GetLockedFieldsMapAsync(IEnumerable<int> collectionIds, PlexLibraryTarget target, CancellationToken cancellationToken = default) =>
        (await GetCollectionMetadataMapAsync(collectionIds, target, cancellationToken).ConfigureAwait(false)).ToDictionary(static pair => pair.Key, static pair => pair.Value.GetLockedFieldNames());

    /// <summary>Updates unlocked title, sort title, summary, and content rating fields of a collection without locking them or overwriting locked user edits.</summary>
    /// <param name="collectionId">Collection ID.</param>
    /// <param name="title">New title, or <c>null</c> to leave unchanged.</param>
    /// <param name="titleSort">New sort title, or <c>null</c> to leave unchanged.</param>
    /// <param name="summary">New summary, or <c>null</c> to leave unchanged.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="lockedFields">Optional pre-fetched set of locked field names for this collection.</param>
    /// <param name="contentRating">New content rating (empty string clears), or <c>null</c> to leave unchanged.</param>
    /// <returns>A <see cref="CollectionMetadataUpdateResult"/> describing success, update execution, and skipped locked field count.</returns>
    public async Task<CollectionMetadataUpdateResult> UpdateCollectionMetadataAsync(
        int collectionId,
        string? title,
        string? titleSort,
        string? summary,
        PlexLibraryTarget target,
        CancellationToken cancellationToken = default,
        IReadOnlySet<string>? lockedFields = null,
        string? contentRating = null
    )
    {
        var effectiveLockedFields = lockedFields ?? await GetCollectionLockedFieldsAsync(collectionId, target, cancellationToken).ConfigureAwait(false);
        if (effectiveLockedFields == null)
        {
            logger.LogWarning(
                "PlexCollections: Skipping metadata update for collection {CollectionId} on {ServerUrl}/{SectionId} because lock state could not be read",
                collectionId,
                target.ServerUrl,
                target.SectionId
            );
            return new CollectionMetadataUpdateResult(false, false, 0);
        }

        var queryParams = new List<string>(4);
        int lockedFieldsSkipped = 0;

        void AddField(string fieldName, string? fieldValue)
        {
            if (fieldValue == null)
                return;

            if (!effectiveLockedFields.Contains(fieldName))
                queryParams.Add($"{fieldName}={Uri.EscapeDataString(fieldValue)}");
            else
                lockedFieldsSkipped++;
        }

        AddField("title", title);
        AddField("titleSort", titleSort);
        AddField("summary", summary);
        AddField("contentRating", contentRating);

        if (queryParams.Count == 0)
        {
            if (lockedFieldsSkipped > 0)
                logger.LogDebug("PlexCollections: Skipping metadata update for collection {CollectionId}; target fields are locked", collectionId);
            return new CollectionMetadataUpdateResult(true, false, lockedFieldsSkipped);
        }

        bool success = await plexClient
            .SendActionAsync(HttpMethod.Put, $"/library/metadata/{collectionId}?{string.Join('&', queryParams)}", target, $"Update metadata for {collectionId}", cancellationToken)
            .ConfigureAwait(false);
        return new CollectionMetadataUpdateResult(success, success, lockedFieldsSkipped);
    }

    /// <summary>Sets or clears the Plex lock state on the specified collection metadata fields without altering their current values.</summary>
    /// <param name="collectionId">Plex collection rating key.</param>
    /// <param name="fields">Collection metadata field names to update.</param>
    /// <param name="locked"><c>true</c> to lock the fields; <c>false</c> to unlock them.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True on success.</returns>
    public Task<bool> SetCollectionFieldLocksAsync(int collectionId, IReadOnlyCollection<string> fields, bool locked, PlexLibraryTarget target, CancellationToken cancellationToken = default)
    {
        if (!IsEnabled || collectionId <= 0 || fields.Count == 0 || target == null)
            return Task.FromResult(false);

        string lockFlag = locked ? "1" : "0";
        string query = string.Join('&', fields.Select(field => $"{field}.locked={lockFlag}"));
        return plexClient.SendActionAsync(
            HttpMethod.Put,
            $"/library/metadata/{collectionId}?{query}",
            target,
            $"{(locked ? "Lock" : "Unlock")} metadata fields ({string.Join(", ", fields)}) for {collectionId}",
            cancellationToken
        );
    }

    /// <summary>Resolves all Plex collection titles (group, primary movie, and NFO overrides) matching the supplied Shoko series filter.</summary>
    /// <param name="filterSeries">Shoko series filter entries.</param>
    /// <param name="isMovieTarget">Whether the target library is a standalone movie library.</param>
    /// <param name="plexMetadata">Plex metadata mapper used to resolve series collection titles.</param>
    /// <param name="metadataService">Metadata service used for collection NFO resolution.</param>
    /// <returns>A case-insensitive set of matching collection titles.</returns>
    public HashSet<string> ResolveFilteredCollectionTitles(IReadOnlyList<IShokoSeries> filterSeries, bool isMovieTarget, PlexMetadata plexMetadata, IMetadataService metadataService)
    {
        var allowedTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var series in filterSeries)
        {
            string? collectionName = plexMetadata.GetCollectionName(series, isMovie: isMovieTarget);
            if (!string.IsNullOrWhiteSpace(collectionName))
                allowedTitles.Add(collectionName);
            if (series.TopLevelGroup is { } group)
            {
                if (TextHelper.ResolveCollectionTitleFallback(group) is { Length: > 0 } resolvedTitle)
                    allowedTitles.Add(resolvedTitle);

                var primarySeries = TextHelper.ResolvePrimarySeries(group) ?? series;
                if (
                    PlexHelper.FindCollectionNfoPath(primarySeries, collectionName ?? string.Empty, group.LocalID, metadataService, fileSystem: fileSystem) is { } nfoPath
                    && PlexHelper.ParseCollectionNfo(nfoPath, fileSystem, logger)?.Title is { Length: > 0 } nfoTitle
                )
                    allowedTitles.Add(nfoTitle);
            }
        }
        return allowedTitles;
    }

    /// <summary>Sets or clears Plex lock flags on the selected metadata fields across matching collections.</summary>
    /// <param name="locked"><c>true</c> to lock fields; <c>false</c> to unlock them.</param>
    /// <param name="selectedFields">Normalized collection metadata field names to update.</param>
    /// <param name="targets">Target Plex libraries to inspect.</param>
    /// <param name="filterSeries">Optional Shoko series filter restricting updates to matching collections.</param>
    /// <param name="configProvider">Configuration provider used for per-target agent override scopes.</param>
    /// <param name="plexMetadata">Plex metadata mapper used to resolve series collection titles.</param>
    /// <param name="metadataService">Metadata service used for collection NFO resolution.</param>
    /// <param name="dryRun">When <c>true</c>, previews lock changes without modifying Plex.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A <see cref="CollectionLocksResult"/> summarizing processed, updated, and skipped collections.</returns>
    public async Task<CollectionLocksResult> SetCollectionLocksAsync(
        bool locked,
        IReadOnlyList<string> selectedFields,
        IReadOnlyList<PlexLibraryTarget> targets,
        IReadOnlyList<IShokoSeries> filterSeries,
        ConfigProvider configProvider,
        PlexMetadata plexMetadata,
        IMetadataService metadataService,
        bool dryRun = false,
        CancellationToken cancellationToken = default
    )
    {
        var (processed, updated, skipped, errors) = (0, 0, 0, 0);
        var items = new List<CollectionLockItemDetail>();
        var errorsList = new List<string>();
        string logPrefix = dryRun ? "[DRYRUN] " : string.Empty;
        string actionVerb = locked ? "Locking" : "Unlocking";

        foreach (var target in targets)
        {
            using var overrideScope = configProvider.BeginAgentOverrideScope(target.Agent);
            List<PlexMetadataItem> collections;
            try
            {
                collections = await plexClient.GetSectionCollectionsAsync(target, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
            {
                string errorDetail = PlexClient.FormatNetworkError(exception);
                errors++;
                errorsList.Add($"[{target.Title}] {errorDetail}");
                logger.LogWarning("PlexCollections: Failed to query collections in '{Title}' on {ServerName} -> {Error}", target.Title, target.ServerName, errorDetail);
                continue;
            }

            if (filterSeries.Count > 0)
            {
                var allowedTitles = ResolveFilteredCollectionTitles(filterSeries, target.LibraryType == PlexLibraryType.Movie, plexMetadata, metadataService);
                collections = [.. collections.Where(collection => !string.IsNullOrWhiteSpace(collection.Title) && allowedTitles.Contains(collection.Title))];
            }

            var collectionEntries = collections
                .Select(collection => (Parsed: int.TryParse(collection.RatingKey, out int ratingKey), RatingKey: ratingKey, Item: collection))
                .Where(entry => entry.Parsed && entry.RatingKey > 0)
                .ToList();

            if (collectionEntries.Count == 0)
                continue;

            var lockedFieldsByCollection = await GetLockedFieldsMapAsync(collectionEntries.Select(entry => entry.RatingKey), target, cancellationToken).ConfigureAwait(false);

            foreach (var (_, ratingKey, collectionItem) in collectionEntries)
            {
                processed++;
                string collectionTitle = collectionItem.Title ?? "Unknown";

                if (!lockedFieldsByCollection.TryGetValue(ratingKey, out var currentLockedFields))
                {
                    errors++;
                    errorsList.Add($"[{target.Title}] Failed to read lock state for '{collectionTitle}' (RatingKey: {ratingKey})");
                    continue;
                }

                var fieldsToChange = selectedFields.Where(field => locked ? !currentLockedFields.Contains(field) : currentLockedFields.Contains(field)).ToList();
                if (fieldsToChange.Count == 0)
                {
                    skipped++;
                    continue;
                }

                if (dryRun || await SetCollectionFieldLocksAsync(ratingKey, fieldsToChange, locked, target, cancellationToken).ConfigureAwait(false))
                {
                    updated++;
                    items.Add(new CollectionLockItemDetail(target.Title, target.ServerName, collectionTitle, ratingKey, fieldsToChange));
                    logger.LogInformation(
                        "PlexCollections: {Prefix}{Action} [{Fields}] on collection '{Title}' (RatingKey: {RatingKey}) in '{Library}'",
                        logPrefix,
                        actionVerb,
                        string.Join(", ", fieldsToChange),
                        collectionTitle,
                        ratingKey,
                        target.Title
                    );
                }
                else
                {
                    errors++;
                    errorsList.Add($"[{target.Title}] Failed to {(locked ? "lock" : "unlock")} fields for '{collectionTitle}' (RatingKey: {ratingKey})");
                }
            }
        }

        return new CollectionLocksResult(locked, dryRun, selectedFields, processed, updated, skipped, errors, items, errorsList);
    }

    #endregion
}
