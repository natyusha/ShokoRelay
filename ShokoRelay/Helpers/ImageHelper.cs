using Newtonsoft.Json;
using Shoko.Abstractions.Metadata.Containers;
using Shoko.Abstractions.Metadata.Image;
using Shoko.Abstractions.Metadata.Image.Options;

namespace ShokoRelay.Helpers;

#region Data Models

/// <summary>DTO describing an image for the dashboard and Plex endpoints.</summary>
public sealed class ImageInfo
{
    /// <summary>Alternate text for the image.</summary>
    [JsonProperty("alt")]
    public string Alt { get; init; } = "";

    /// <summary>The type of image (e.g., coverPoster, background).</summary>
    [JsonProperty("type")]
    public string Type { get; init; } = "";

    /// <summary>The fully qualified URL to the image.</summary>
    [JsonProperty("url")]
    public string Url { get; init; } = "";
}

#endregion

/// <summary>Utilities for generating image URLs and arrays suitable for Plex metadata and the web dashboard.</summary>
public static class ImageHelper
{
    #region URL Generation

    /// <summary>Construct a full URL for the given image.</summary>
    /// <param name="image">Image metadata object.</param>
    /// <param name="forceRemote">If true, forces the returned URL to point to the remote CDN (TMDB/AniDB), bypassing the local Shoko Server API.</param>
    /// <returns>A full URL string.</returns>
    public static string GetImageUrl(IImage image, bool forceRemote = false) =>
        forceRemote && !string.IsNullOrEmpty(image.ResourceID) && ImageManager?.GetTemplateUrlForSource(image.Source) is { Length: > 0 } template
            ? string.Format(template, template.EndsWith("/{0}", StringComparison.Ordinal) ? image.ResourceID.Replace('\\', '/').TrimStart('/') : image.ResourceID.Replace('\\', '/'))
            : $"{ServerBaseUrl}/api/v3/Image/{image.ID}";

    #endregion

    #region Image Builders

    /// <summary>Maps a file extension to its corresponding MIME content type for collection poster images.</summary>
    /// <param name="extension">The file extension string.</param>
    /// <returns>A MIME type string or null if unsupported.</returns>
    public static string? GetMimeType(string extension) => !string.IsNullOrWhiteSpace(extension) && PlexConstants.LocalMediaAssets.Artwork.TryGetValue(extension, out var mime) ? mime : null;

    /// <summary>Filters and returns only enabled, desired, and locally available images from the supplied entity.</summary>
    /// <param name="entity">The Shoko metadata entity.</param>
    /// <param name="type">The image type to retrieve.</param>
    /// <returns>A collection of available images.</returns>
    public static IEnumerable<IImage> GetAvailableImages(this IWithImages entity, ImageEntityType type)
    {
        var options = new ImageFilteringOptions
        {
            ImageType = type,
            IsEnabled = true,
            IsAvailable = true,
        };

        // Strictly prevent inherited series-level images from being returned for TMDB seasons
        if (entity is ISeason season && season.ID.Source == MetadataSource.TMDB)
            options.LinkedEntityImages = false;

        var images = entity.GetImages(options).ToList();

        // Exclude Plex-synced generated thumbnails from episode metadata responses so TMDB Thumbnails remain distinct
        if (entity is IEpisode && type == ImageEntityType.Backdrop)
            images = [.. images.Where(image => image.CrossReference?.Source != ServiceRegistration.RelayPlexSource)];

        if (entity is ISeries)
        {
            // Push TMDB Season type posters to the end of the array to prioritize TMDB Series posters
            images = [.. images.OrderBy(image => image.CrossReference?.EntityID.EntityType == MetadataEntityType.Season ? 1 : 0)];

            // Reverse AniDB images to prioritize the newest posters in their original positions
            var anidbReversed = new Queue<IImage>(images.Where(image => image.Source == MetadataSource.AniDB).Reverse());
            images = [.. images.Select(image => image.Source == MetadataSource.AniDB ? anidbReversed.Dequeue() : image)];
        }

        return images;
    }

    /// <summary>Gets the entity's own preferred available image for the specified type without inheriting from linked entities.</summary>
    /// <param name="entity">The Shoko metadata entity.</param>
    /// <param name="type">The image type to retrieve.</param>
    /// <returns>The entity's own preferred image, or <c>null</c> if none is explicitly set.</returns>
    public static IImage? GetPreferredOwnImage(this IWithImages? entity, ImageEntityType type) =>
        entity
            ?.GetImages(
                new ImageFilteringOptions
                {
                    ImageType = type,
                    IsPreferred = true,
                    IsEnabled = true,
                    IsAvailable = true,
                    LinkedEntityImages = false,
                }
            )
            .FirstOrDefault();

    /// <summary>Gets the URL of the preferred image for the entity based on the language setting.</summary>
    /// <param name="entity">The Shoko metadata entity.</param>
    /// <param name="type">The image type to retrieve.</param>
    /// <param name="languageSetting">The prioritized language setting string.</param>
    /// <param name="forceRemote">If true, forces the returned URL to point to the remote CDN.</param>
    /// <returns>The URL of the preferred image, or null if none exists.</returns>
    public static string? GetPreferredImageUrl(this IWithImages entity, ImageEntityType type, string languageSetting, bool forceRemote = false) =>
        FilterImagesByLanguage(entity.GetAvailableImages(type), languageSetting, false).FirstOrDefault() is { } image ? GetImageUrl(image, forceRemote) : null;

    /// <summary>Filters and orders images based on a prioritized list of language codes.</summary>
    /// <param name="images">The collection of images to filter.</param>
    /// <param name="imageLanguage">The prioritized language setting string.</param>
    /// <param name="addEveryImage">Whether to include all images or only preferred ones.</param>
    /// <returns>A filtered and ordered collection of images.</returns>
    public static IEnumerable<IImage> FilterImagesByLanguage(IEnumerable<IImage> images, string imageLanguage, bool addEveryImage)
    {
        var all = images.ToList();
        if (all.Count == 0)
            return all;

        // Rely strictly on IImage.IsPreferred (not CrossReference.IsPreferred) because ImageStub sets IsPreferred=false for linkedXref entries; otherwise a linked TMDB season poster can override a series poster.
        // Revisit/revert (restoring the CrossReference.IsPreferred == true fallback) if Shoko Server changes linked-image preference behavior.
        static IImage? FindPreferred(IEnumerable<IImage> source) => source.FirstOrDefault(image => image.IsPreferred);

        if (string.IsNullOrWhiteSpace(imageLanguage) || imageLanguage.Trim().Equals("SHOKO", StringComparison.OrdinalIgnoreCase))
            return addEveryImage ? all.OrderByDescending(image => image.IsPreferred) : (FindPreferred(all) is { } preferred ? [preferred] : all.Take(1));
        var languages = imageLanguage.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var ordered = new List<IImage>();
        var remaining = new List<IImage>(all);

        foreach (var language in languages)
        {
            if (language.Equals("shoko", StringComparison.OrdinalIgnoreCase))
            {
                if (FindPreferred(remaining) is { } preferredImage)
                {
                    ordered.Add(preferredImage);
                    remaining.Remove(preferredImage);
                }
            }
            else
            {
                var matches = remaining
                    .Where(image =>
                        (image.LanguageCode ?? "") is var code
                        && (code.Equals(language, StringComparison.OrdinalIgnoreCase) || (language.Equals("none", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(code)))
                    )
                    .ToList();

                foreach (var match in matches)
                {
                    ordered.Add(match);
                    remaining.Remove(match);
                }
            }

            if (!addEveryImage && ordered.Count > 0)
                return ordered.Take(1);
        }

        if (addEveryImage)
            ordered.AddRange(remaining.OrderByDescending(image => image.IsPreferred));
        else if (ordered.Count == 0 && remaining.Count > 0)
            ordered.Add(FindPreferred(remaining) ?? remaining.First());

        return ordered;
    }

    /// <summary>Build an array of ImageInfo records from the supplied images collection.</summary>
    /// <param name="images">The object providing images.</param>
    /// <param name="title">Alt text for entries.</param>
    /// <param name="addEveryImage">Whether to include all images or only preferred ones.</param>
    /// <param name="imageLanguage">The prioritized language setting string.</param>
    /// <returns>An array of ImageInfo objects.</returns>
    public static ImageInfo[] GenerateImageArray(IWithImages images, string title, bool addEveryImage, string imageLanguage)
    {
        IEnumerable<ImageInfo> Project(ImageEntityType type, string kind) =>
            FilterImagesByLanguage(images.GetAvailableImages(type), imageLanguage, addEveryImage).Select(image => CreateImageInfo(image, title, kind, forceRemote: addEveryImage));

        return [.. Project(ImageEntityType.Backdrop, "background"), .. Project(ImageEntityType.Logo, "clearLogo"), .. Project(ImageEntityType.Primary, "coverPoster")];
    }

    /// <summary>Creates an <see cref="ImageInfo"/> entry for the specified image.</summary>
    /// <param name="image">The Shoko image entity.</param>
    /// <param name="title">Alt text for the image.</param>
    /// <param name="kind">The Plex image type key.</param>
    /// <param name="forceRemote">If true, forces the URL to point to the remote CDN.</param>
    /// <returns>A populated <see cref="ImageInfo"/> instance.</returns>
    internal static ImageInfo CreateImageInfo(IImage image, string title, string kind, bool forceRemote) =>
        new()
        {
            Alt = title,
            Type = kind,
            Url = GetImageUrl(image, forceRemote),
        };

    #endregion
}
