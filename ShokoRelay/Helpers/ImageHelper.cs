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

    /// <summary>Resolves the preferred image URL for a collection, checking the Shoko group's own preferred image before falling back to its primary series.</summary>
    /// <param name="group">The Shoko group metadata.</param>
    /// <param name="primarySeries">The fallback primary series metadata.</param>
    /// <param name="type">The image type to retrieve.</param>
    /// <param name="languageSetting">The prioritized language setting string for series fallback.</param>
    /// <param name="forceRemote">If true, forces the returned URL to point to the remote CDN.</param>
    /// <returns>The resolved image URL, or <c>null</c> if none exists.</returns>
    public static string? GetCollectionImageUrl(IShokoGroup? group, ISeries primarySeries, ImageEntityType type, string languageSetting, bool forceRemote = false) =>
        group.GetPreferredOwnImage(type) is { } groupImage ? GetImageUrl(groupImage, forceRemote) : primarySeries.GetPreferredImageUrl(type, languageSetting, forceRemote);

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

        static IImage? FindPreferred(IEnumerable<IImage> source) => source.FirstOrDefault(image => image.IsPreferred) ?? source.FirstOrDefault(image => image.CrossReference?.IsPreferred == true);

        if (string.IsNullOrWhiteSpace(imageLanguage) || imageLanguage.Trim().Equals("SHOKO", StringComparison.OrdinalIgnoreCase))
            return addEveryImage
                ? all.OrderByDescending(image => image.IsPreferred).ThenByDescending(image => image.CrossReference?.IsPreferred == true)
                : (FindPreferred(all) is { } preferred ? [preferred] : all.Take(1));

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
            ordered.AddRange(remaining.OrderByDescending(image => image.IsPreferred).ThenByDescending(image => image.CrossReference?.IsPreferred == true));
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
            FilterImagesByLanguage(images.GetAvailableImages(type), imageLanguage, addEveryImage)
                .Select(image => new ImageInfo
                {
                    Alt = title,
                    Type = kind,
                    Url = GetImageUrl(image, forceRemote: addEveryImage),
                });

        return [.. Project(ImageEntityType.Backdrop, "background"), .. Project(ImageEntityType.Logo, "clearLogo"), .. Project(ImageEntityType.Primary, "coverPoster")];
    }

    /// <summary>Build an array of ImageInfo records for a collection, prioritizing any preferred image set on the Shoko group before falling back to its primary series.</summary>
    /// <param name="group">The Shoko group metadata.</param>
    /// <param name="primarySeries">The fallback primary series metadata.</param>
    /// <param name="title">Alt text for entries.</param>
    /// <param name="addEveryImage">Whether to include all images or only preferred ones.</param>
    /// <param name="imageLanguage">The prioritized language setting string.</param>
    /// <returns>An array of ImageInfo objects.</returns>
    public static ImageInfo[] GenerateCollectionImageArray(IShokoGroup? group, ISeries primarySeries, string title, bool addEveryImage, string imageLanguage)
    {
        IEnumerable<ImageInfo> Project(ImageEntityType type, string kind)
        {
            var groupImage = group.GetPreferredOwnImage(type);
            if (groupImage != null && !addEveryImage)
                return
                [
                    new ImageInfo
                    {
                        Alt = title,
                        Type = kind,
                        Url = GetImageUrl(groupImage, forceRemote: false),
                    },
                ];

            var seriesImages = FilterImagesByLanguage(primarySeries.GetAvailableImages(type), imageLanguage, addEveryImage)
                .Where(image => groupImage == null || image.ID != groupImage.ID)
                .Select(image => new ImageInfo
                {
                    Alt = title,
                    Type = kind,
                    Url = GetImageUrl(image, forceRemote: addEveryImage),
                });

            return groupImage != null
                ? new[]
                {
                    new ImageInfo
                    {
                        Alt = title,
                        Type = kind,
                        Url = GetImageUrl(groupImage, forceRemote: addEveryImage),
                    },
                }.Concat(seriesImages)
                : seriesImages;
        }

        return [.. Project(ImageEntityType.Backdrop, "background"), .. Project(ImageEntityType.Logo, "clearLogo"), .. Project(ImageEntityType.Primary, "coverPoster")];
    }

    /// <summary>Build an array of ImageInfo records for a standalone movie, utilizing unique TMDB posters for multi-part movies.</summary>
    /// <param name="seriesImages">The series providing fallback images.</param>
    /// <param name="movieImages">The specific movie providing images.</param>
    /// <param name="episodeNumber">The episode number to determine if unique posters are needed.</param>
    /// <param name="title">Alt text for entries.</param>
    /// <param name="addEveryImage">Whether to include all images or only preferred ones.</param>
    /// <param name="imageLanguage">The prioritized language setting string.</param>
    /// <param name="thumbUrl">Outputs the resolved primary thumbnail URL.</param>
    /// <returns>An array of ImageInfo objects.</returns>
    public static ImageInfo[] GenerateMovieImageArray(IWithImages seriesImages, IWithImages? movieImages, int episodeNumber, string title, bool addEveryImage, string imageLanguage, out string? thumbUrl)
    {
        string? defaultThumb = seriesImages.GetPreferredImageUrl(ImageEntityType.Primary, imageLanguage) ?? movieImages?.GetPreferredImageUrl(ImageEntityType.Primary, imageLanguage);
        thumbUrl = defaultThumb;

        var imagesArray = GenerateImageArray(seriesImages, title, addEveryImage, imageLanguage).ToList();

        // For multi-part movies, attempt to fetch a unique TMDB poster matching the language setting instead of repeating the default series poster
        if (episodeNumber > 1 && movieImages != null)
        {
            var tmdbImages = FilterImagesByLanguage(movieImages.GetAvailableImages(ImageEntityType.Primary), imageLanguage, true).ToList();
            var uniqueImage = tmdbImages.FirstOrDefault(image => GetImageUrl(image) != defaultThumb);

            if (uniqueImage != null)
            {
                thumbUrl = GetImageUrl(uniqueImage);
                imagesArray.RemoveAll(image => image.Type == "coverPoster");

                var uniqueImages = tmdbImages.Where(image => GetImageUrl(image) != defaultThumb).ToList();
                var selectedImages = addEveryImage ? uniqueImages : uniqueImages.Take(1);

                imagesArray.AddRange(
                    selectedImages.Select(image => new ImageInfo
                    {
                        Alt = title,
                        Type = "coverPoster",
                        Url = GetImageUrl(image, forceRemote: addEveryImage),
                    })
                );
            }
        }

        return [.. imagesArray];
    }

    /// <summary>Create a set of cover poster images specifically for a season entry.</summary>
    /// <remarks>
    ///   - Season posters are hardcoded by the caller to always use direct CDN routing when TMDB season posters are present.
    ///   - This forces 'addEveryImage' to true to bypass local metadata limitations until Shoko's WebUI supports selecting the preferred poster.
    /// </remarks>
    /// <param name="seriesImages">Fallback series images.</param>
    /// <param name="alt">Alt text for entries.</param>
    /// <param name="addEveryImage">Whether to include all images.</param>
    /// <param name="imageLanguage">The prioritized language setting string.</param>
    /// <param name="seasonPosters">Optional pre-resolved URLs.</param>
    /// <returns>An array of ImageInfo objects.</returns>
    public static ImageInfo[] BuildCoverPosterArray(IWithImages seriesImages, string alt, bool addEveryImage, string imageLanguage, IEnumerable<string>? seasonPosters = null) =>
        seasonPosters != null && seasonPosters.Any()
            ? (
                addEveryImage
                    ?
                    [
                        .. seasonPosters.Select(url => new ImageInfo
                        {
                            Alt = alt,
                            Type = "coverPoster",
                            Url = url,
                        }),
                    ]
                    :
                    [
                        new ImageInfo
                        {
                            Alt = alt,
                            Type = "coverPoster",
                            Url = seasonPosters.First(),
                        },
                    ]
            )
            :
            [
                .. FilterImagesByLanguage(seriesImages.GetAvailableImages(ImageEntityType.Primary), imageLanguage, addEveryImage)
                    .Select(image => new ImageInfo
                    {
                        Alt = alt,
                        Type = "coverPoster",
                        Url = GetImageUrl(image, forceRemote: addEveryImage),
                    }),
            ];

    /// <summary>Create a set of snapshot images specifically for an episode entry.</summary>
    /// <param name="images">The object providing images.</param>
    /// <param name="alt">Alt text for entries.</param>
    /// <param name="addEveryImage">Whether to include all images.</param>
    /// <param name="imageLanguage">The prioritized language setting string.</param>
    /// <returns>An array of ImageInfo objects.</returns>
    public static ImageInfo[] BuildSnapshotArray(IWithImages images, string alt, bool addEveryImage, string imageLanguage) =>
        [
            .. FilterImagesByLanguage(images.GetAvailableImages(ImageEntityType.Backdrop), imageLanguage, addEveryImage)
                .Select(image => new ImageInfo
                {
                    Alt = alt,
                    Type = "snapshot",
                    Url = GetImageUrl(image, forceRemote: addEveryImage),
                }),
        ];

    #endregion
}
