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

/// <summary>Details of a collection artwork upload operation.</summary>
/// <param name="TargetTitle">Title of the Plex target section.</param>
/// <param name="IsMovie">Whether the target library is a movie library.</param>
/// <param name="Label">Artwork label (poster, backdrop, logo, square art).</param>
/// <param name="CollectionName">Name of the collection.</param>
/// <param name="RatingKey">Plex collection rating key.</param>
public sealed record CollectionUploadDetail(string TargetTitle, bool IsMovie, string Label, string CollectionName, int RatingKey);

/// <summary>Details of a collection deletion operation.</summary>
/// <param name="TargetTitle">Title of the Plex target section.</param>
/// <param name="IsMovie">Whether the target library is a movie library.</param>
/// <param name="CollectionName">Name of the collection.</param>
/// <param name="RatingKey">Plex collection rating key.</param>
/// <param name="SectionId">Plex section ID.</param>
public sealed record CollectionDeletionDetail(string TargetTitle, bool IsMovie, string CollectionName, int RatingKey, int SectionId = 0);

#endregion

/// <summary>Provides utilities for working with Plex collections.</summary>
/// <param name="httpClient">HTTP client.</param>
/// <param name="plexClient">Plex client.</param>
/// <param name="fileSystem">Shoko file system service.</param>
/// <param name="logger">Logger instance.</param>
public class PlexCollections(HttpClient httpClient, PlexClient plexClient, IFileSystem fileSystem, ILogger<PlexCollections> logger)
{
    #region State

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
                target.ServerUrl
            );
            using var findResponse = await httpClient.SendAsync(findRequest, cancellationToken).ConfigureAwait(false);
            var findContainer = await PlexApi.ReadContainerAsync(findResponse, cancellationToken).ConfigureAwait(false);
            var existingMeta = findContainer?.Metadata?.FirstOrDefault(collection => string.Equals(collection.Title, collectionName, StringComparison.OrdinalIgnoreCase));
            if (int.TryParse(existingMeta?.RatingKey, out int existingId))
                return existingId;

            // Create a new collection in the specified target library
            string path = $"/library/collections?title={Uri.EscapeDataString(collectionName)}&titleSort={Uri.EscapeDataString(collectionName)}&sectionId={target.SectionId}&type={(int)target.LibraryType}";
            using var createRequest = plexClient.CreateRequest(HttpMethod.Post, path, target.ServerUrl);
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

    #region Poster Operations

    /// <summary>Uploads a custom collection image (poster, backdrop, logo, or square art) to Plex.</summary>
    /// <remarks>The image is streamed from the local disk and sent as the request body, avoiding loopback networking issues.</remarks>
    /// <param name="collectionId">Plex collection ID.</param>
    /// <param name="imagePath">The local filesystem path to the image.</param>
    /// <param name="subEndpoint">Plex metadata sub-endpoint (e.g. posters, arts, clearLogos, squareArts).</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the upload was successful; otherwise, false.</returns>
    public async Task<bool> UploadCollectionImageAsync(int collectionId, string imagePath, string subEndpoint, PlexLibraryTarget target, CancellationToken cancellationToken = default)
    {
        string action = $"Upload {subEndpoint} for {collectionId}";
        try
        {
            if (!fileSystem.FileExists(imagePath))
            {
                logger.LogWarning("PlexCollections: {Action} failed because the file does not exist at {ImagePath}", action, imagePath);
                return false;
            }

            using var fileStream = fileSystem.OpenFile(imagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var request = plexClient.CreateRequest(HttpMethod.Post, $"/library/metadata/{collectionId}/{subEndpoint}", target.ServerUrl);

            var content = new StreamContent(fileStream);
            content.Headers.ContentType = new MediaTypeHeaderValue(ImageHelper.GetMimeType(Path.GetExtension(imagePath)) ?? "image/jpeg");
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
                using var checkRequest = plexClient.CreateRequest(HttpMethod.Get, $"/library/metadata/{ratingKey}?X-Plex-Container-Size=1", target.ServerUrl);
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

        return await ExecuteActionAsync(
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
        ExecuteActionAsync(
            HttpMethod.Put,
            $"/library/metadata/{ratingKey}?collection%5B%5D.tag.tag-={Uri.EscapeDataString(collectionName)}",
            target,
            $"Remove '{collectionName}' from {ratingKey}",
            cancellationToken
        );

    #endregion

    #region Cleanup Operations

    /// <summary>Scans Plex libraries and deletes empty collections.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of deleted collection details.</returns>
    public async Task<List<CollectionDeletionDetail>> DeleteEmptyCollectionsAsync(CancellationToken cancellationToken = default)
    {
        var deleted = new List<CollectionDeletionDetail>();
        if (!IsEnabled)
            return deleted;

        var excludedKeywords = (Settings.Advanced.CollectionExclusions ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var target in plexClient.GetConfiguredTargets())
        {
            bool isMovie = target.LibraryType == PlexLibraryType.Movie;
            List<PlexMetadataItem> collections;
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
                // Exclude smart collections from automatic empty collection deletion
                if (PlexHelper.IsPlexTrue(collectionItem.Smart))
                    continue;

                if (PlexHelper.IsCollectionExcluded(collectionItem.Title, excludedKeywords))
                    continue;

                if (int.TryParse(collectionItem.RatingKey, out int id) && collectionItem.ChildCount == 0)
                {
                    // Never delete an empty duplicate collection when a populated collection with the same title exists, as Plex deletes matching tags across the section
                    if (!string.IsNullOrEmpty(collectionItem.Title) && nonEmptyTitles.Contains(collectionItem.Title))
                    {
                        logger.LogWarning(
                            "PlexCollections: Skipping empty duplicate collection '{Title}' (RatingKey: {RatingKey}) in section {SectionId} because a populated collection with the same title exists",
                            collectionItem.Title,
                            id,
                            target.SectionId
                        );
                        continue;
                    }

                    if (await ExecuteActionAsync(HttpMethod.Delete, $"/library/collections/{id}", target, $"Delete collection {id}", cancellationToken).ConfigureAwait(false))
                    {
                        logger.LogInformation("PlexCollections: Deleted empty collection '{Title}' (RatingKey: {RatingKey}) in section {SectionId}", collectionItem.Title ?? "Unknown", id, target.SectionId);
                        deleted.Add(new CollectionDeletionDetail(target.Title, isMovie, collectionItem.Title ?? "Unknown", id, target.SectionId));
                    }
                }
            }
        }
        return deleted;
    }

    #endregion

    #region Metadata Updates

    /// <summary>Updates the title, sort title, and summary of a collection.</summary>
    /// <param name="collectionId">Collection ID.</param>
    /// <param name="title">New title and sort title.</param>
    /// <param name="summary">New summary.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True on success.</returns>
    public Task<bool> UpdateCollectionMetadataAsync(int collectionId, string title, string summary, PlexLibraryTarget target, CancellationToken cancellationToken = default) =>
        ExecuteActionAsync(
            HttpMethod.Put,
            $"/library/metadata/{collectionId}?title={Uri.EscapeDataString(title)}&title.locked=1&titleSort={Uri.EscapeDataString(title)}&titleSort.locked=1&summary={Uri.EscapeDataString(summary)}&summary.locked=1",
            target,
            $"Update metadata for {collectionId}",
            cancellationToken
        );

    #endregion

    #region Internal Helpers

    /// <summary>Executes a generic Plex API action and handles response logging.</summary>
    /// <param name="method">HTTP method.</param>
    /// <param name="path">API path.</param>
    /// <param name="target">The target Plex library.</param>
    /// <param name="actionName">Display name for logging.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the request returned a success status code.</returns>
    private async Task<bool> ExecuteActionAsync(HttpMethod method, string path, PlexLibraryTarget target, string actionName, CancellationToken cancellationToken)
    {
        try
        {
            using var request = plexClient.CreateRequest(method, path, target.ServerUrl);
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return true;

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            logger.LogWarning(
                "PlexCollections: {Action} failed with status {StatusCode} on {ServerUrl}/{SectionId} -> Response {Response}",
                actionName,
                response.StatusCode,
                target.ServerUrl,
                target.SectionId,
                body?.Length > 1024 ? body[..1024] + "..." : body
            );
        }
        catch (Exception exception) when (PlexClient.IsNetworkOrTimeoutError(exception, cancellationToken))
        {
            logger.LogWarning("PlexCollections: {Action} failed on {ServerUrl}:{SectionId} -> {Message}", actionName, target.ServerUrl, target.SectionId, PlexClient.FormatNetworkError(exception));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "PlexCollections: {Action} failed for {ServerUrl}:{SectionId}", actionName, target.ServerUrl, target.SectionId);
        }
        return false;
    }

    #endregion
}
