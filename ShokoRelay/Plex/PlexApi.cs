using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShokoRelay.Plex;

/// <summary>Helper routines and data models for interacting with the Plex server API.</summary>
public static class PlexApi
{
    #region JSON Configuration

    /// <summary>Shared JsonSerializerOptions used for deserializing Plex responses.</summary>
    public static readonly JsonSerializerOptions JsonOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, NumberHandling = JsonNumberHandling.AllowReadingFromString };

    #endregion

    #region Deserialization Logic

    /// <summary>Read and deserialize a PlexMediaContainer from an HTTP response.</summary>
    /// <param name="response">The HTTP response message.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The parsed container, or null if deserialization fails.</returns>
    public static async Task<PlexMediaContainer?> ReadContainerAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
            return null;

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var wrapper = await JsonSerializer.DeserializeAsync<PlexMediaContainerWrapper>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
            return wrapper?.MediaContainer;
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            // Fail gracefully if Plex or a reverse proxy returns unexpected HTML/XML error pages instead of JSON.
            // This commonly happens if the backend metadata provider crashes due to API abstraction mismatches.
            return null;
        }
    }

    #endregion
}

#region Data Models

/// <summary>Internal wrapper type matching the Plex JSON structure for media containers.</summary>
public class PlexMediaContainerWrapper
{
    /// <summary>The nested media container.</summary>
    [JsonPropertyName("MediaContainer")]
    public PlexMediaContainer? MediaContainer { get; set; }
}

/// <summary>Represents the Plex MediaContainer element returned by API endpoints.</summary>
public class PlexMediaContainer
{
    /// <summary>List of metadata items in the container.</summary>
    [JsonPropertyName("Metadata")]
    public List<PlexMetadataItem>? Metadata { get; set; }

    /// <summary>List of local system accounts on the Plex Media Server.</summary>
    [JsonPropertyName("Account")]
    public List<PlexSystemAccount>? Account { get; set; }

    /// <summary>Number of items in this specific response.</summary>
    [JsonPropertyName("size")]
    public int? Size { get; set; }

    /// <summary>Total number of items across all pages.</summary>
    [JsonPropertyName("totalSize")]
    public int? TotalSize { get; set; }
}

/// <summary>Data model for individual metadata items contained in a Plex response.</summary>
public class PlexMetadataItem
{
    /// <summary>The Plex unique rating key.</summary>
    [JsonPropertyName("ratingKey")]
    public string? RatingKey { get; set; }

    /// <summary>The display title of the item.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>The sort title of the item.</summary>
    [JsonPropertyName("titleSort")]
    public string? TitleSort { get; set; }

    /// <summary>The summary description of the item.</summary>
    [JsonPropertyName("summary")]
    public string? Summary { get; set; }

    /// <summary>The ID of the library section containing this item.</summary>
    [JsonPropertyName("librarySectionID")]
    public int? LibrarySectionId { get; set; }

    /// <summary>The unique metadata GUID.</summary>
    [JsonPropertyName("guid")]
    public string? Guid { get; set; }

    /// <summary>The media type (e.g., show, season, episode).</summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    /// <summary>The index/number (e.g., episode number or season number).</summary>
    [JsonPropertyName("index")]
    public int? Index { get; set; }

    /// <summary>The relative URL path to the generated media thumbnail.</summary>
    [JsonPropertyName("thumb")]
    public string? Thumb { get; set; }

    /// <summary>The total number of times this item has been viewed.</summary>
    [JsonPropertyName("viewCount")]
    public int? ViewCount { get; set; }

    /// <summary>The current playback position in milliseconds.</summary>
    [JsonPropertyName("viewOffset")]
    public long? ViewOffset { get; set; }

    /// <summary>The total duration of the item in milliseconds.</summary>
    [JsonPropertyName("duration")]
    public long? Duration { get; set; }

    /// <summary>Unix timestamp of the last viewing.</summary>
    [JsonPropertyName("lastViewedAt")]
    public long? LastViewedAt { get; set; }

    /// <summary>Unix timestamp of a playback history session entry.</summary>
    [JsonPropertyName("viewedAt")]
    public long? ViewedAt { get; set; }

    /// <summary>Plex Media Server account ID associated with a playback history entry.</summary>
    [JsonPropertyName("accountID")]
    public int? AccountId { get; set; }

    /// <summary>Number of child items (e.g., episode count in a season).</summary>
    [JsonPropertyName("childCount")]
    public int? ChildCount { get; set; }

    /// <summary>User-specific state information.</summary>
    [JsonPropertyName("User")]
    public PlexMetadataUser? User { get; set; }

    /// <summary>Global critic rating value.</summary>
    [JsonPropertyName("rating")]
    public double? Rating { get; set; }

    /// <summary>Personal user rating value.</summary>
    [JsonPropertyName("userRating")]
    public double? UserRating { get; set; }

    /// <summary>List of collection tags assigned to the item.</summary>
    [JsonPropertyName("Collection")]
    public List<PlexTag>? Collection { get; set; }

    /// <summary>List of media elements containing physical file part information.</summary>
    [JsonPropertyName("Media")]
    public List<PlexMedia>? Media { get; set; }

    /// <summary>Grandparent (Show) title.</summary>
    [JsonPropertyName("grandparentTitle")]
    public string? GrandparentTitle { get; set; }

    /// <summary>Parent (Season) index.</summary>
    [JsonPropertyName("parentIndex")]
    public int? ParentIndex { get; set; }

    /// <summary>True if the collection is a smart collection.</summary>
    [JsonPropertyName("smart")]
    public string? Smart { get; set; }

    /// <summary>Content rating assigned to the metadata item.</summary>
    [JsonPropertyName("contentRating")]
    public string? ContentRating { get; set; }

    /// <summary>Relative URL path to the item's theme song in Plex, if set.</summary>
    [JsonPropertyName("theme")]
    public string? Theme { get; set; }

    /// <summary>List of field lock entries reported by Plex for this metadata item.</summary>
    [JsonPropertyName("Field")]
    public List<PlexField>? Field { get; set; }

    /// <summary>Returns the set of metadata field names currently marked as locked on this item.</summary>
    /// <returns>A case-insensitive set of locked field names.</returns>
    public HashSet<string> GetLockedFieldNames() =>
        Field?.Where(static field => field.IsLocked && !string.IsNullOrWhiteSpace(field.Name)).Select(static field => field.Name!).ToHashSet(StringComparer.OrdinalIgnoreCase)
        ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the calculated path to the metadata bundle inside Plex's Metadata directory.</summary>
    /// <returns>The relative metadata directory path, or null if the GUID is missing.</returns>
    public string? GetMetadataDirectory()
    {
        if (string.IsNullOrWhiteSpace(Guid))
            return null;

        byte[] bytes = Encoding.UTF8.GetBytes(Guid);
        byte[] hashBytes = SHA1.HashData(bytes);
        string hash = Convert.ToHexString(hashBytes).ToLowerInvariant();

        return Path.Combine("Collections", hash[..1], hash[1..] + ".bundle");
    }
}

/// <summary>Represents a tag entry within a Plex metadata item.</summary>
/// <param name="Tag">The tag value.</param>
public record PlexTag([property: JsonPropertyName("tag")] string? Tag);

/// <summary>Embedded user-specific information within a Plex metadata item.</summary>
/// <param name="LastViewedAt">Unix timestamp of when this user last viewed the item.</param>
public record PlexMetadataUser([property: JsonPropertyName("lastViewedAt")] long? LastViewedAt);

/// <summary>Plex media element containing physical part information.</summary>
public class PlexMedia
{
    /// <summary>List of physical file parts.</summary>
    [JsonPropertyName("Part")]
    public List<PlexPart>? Part { get; set; }
}

/// <summary>Plex physical file part.</summary>
public class PlexPart
{
    /// <summary>The absolute file path.</summary>
    [JsonPropertyName("file")]
    public string? File { get; set; }
}

/// <summary>Payload delivered by Plex webhooks.</summary>
public class PlexWebhookPayload
{
    /// <summary>Information about the Plex server.</summary>
    [JsonPropertyName("Server")]
    public PlexServer? Server { get; set; }

    /// <summary>Plex server identity details.</summary>
    public class PlexServer
    {
        /// <summary>Server title.</summary>
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        /// <summary>Server unique UUID.</summary>
        [JsonPropertyName("uuid")]
        public string? Uuid { get; set; }
    }

    /// <summary>The event type.</summary>
    [JsonPropertyName("event")]
    public string? Event { get; set; }

    /// <summary>True if triggered by a user.</summary>
    [JsonPropertyName("user")]
    public bool? User { get; set; }

    /// <summary>True if triggered by the server owner.</summary>
    [JsonPropertyName("owner")]
    public bool? Owner { get; set; }

    /// <summary>Account info.</summary>
    [JsonPropertyName("Account")]
    public PlexAccount? Account { get; set; }

    /// <summary>Metadata associated with the item.</summary>
    [JsonPropertyName("Metadata")]
    public PlexMetadata? Metadata { get; set; }

    /// <summary>Plex user account info.</summary>
    public class PlexAccount
    {
        /// <summary>Numeric Plex account ID.</summary>
        [JsonPropertyName("id")]
        public int? Id { get; set; }

        /// <summary>User account title.</summary>
        [JsonPropertyName("title")]
        public string? Title { get; set; }
    }

    /// <summary>Metadata section of a Plex webhook payload.</summary>
    public class PlexMetadata
    {
        /// <summary>Unique metadata GUID.</summary>
        [JsonPropertyName("guid")]
        public string? Guid { get; set; }

        /// <summary>Grandparent (Show) title.</summary>
        [JsonPropertyName("grandparentTitle")]
        public string? GrandparentTitle { get; set; }

        /// <summary>Parent (Season) index.</summary>
        [JsonPropertyName("parentIndex")]
        public int? ParentIndex { get; set; }

        /// <summary>Item title.</summary>
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        /// <summary>Item index (episode number).</summary>
        [JsonPropertyName("index")]
        public int? Index { get; set; }

        /// <summary>Unix timestamp of viewing.</summary>
        [JsonPropertyName("lastViewedAt")]
        public long? LastViewedAt { get; set; }

        /// <summary>The current playback position in milliseconds.</summary>
        [JsonPropertyName("viewOffset")]
        public long? ViewOffset { get; set; }

        /// <summary>The total duration of the item in milliseconds.</summary>
        [JsonPropertyName("duration")]
        public long? Duration { get; set; }

        /// <summary>Library section numeric ID.</summary>
        [JsonPropertyName("librarySectionID")]
        public int? LibrarySectionId { get; set; }

        /// <summary>Metadata type string.</summary>
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        /// <summary>Rating value from 0-10.</summary>
        [JsonPropertyName("userRating")]
        public double? UserRating { get; set; }
    }
}

/// <summary>Represents a local system account entry returned by Plex Media Server's <c>/accounts</c> endpoint.</summary>
/// <param name="Id">The numeric account ID on the server.</param>
/// <param name="Name">The account username.</param>
public sealed record PlexSystemAccount([property: JsonPropertyName("id")] int Id, [property: JsonPropertyName("name")] string? Name);

/// <summary>Represents a metadata field lock entry returned by Plex.</summary>
/// <param name="Name">The metadata field name (e.g., title, titleSort, summary).</param>
/// <param name="Locked">Raw JSON lock indicator (boolean, integer, or numeric string).</param>
public sealed record PlexField([property: JsonPropertyName("name")] string? Name, [property: JsonPropertyName("locked")] JsonElement? Locked)
{
    /// <summary>Indicates whether the field is currently locked in Plex.</summary>
    [JsonIgnore]
    public bool IsLocked =>
        Locked is { } element
        && element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => element.TryGetInt32(out int intValue) && intValue != 0,
            JsonValueKind.String => element.GetString() is { } text && (string.Equals(text, "1", StringComparison.Ordinal) || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase)),
            _ => false,
        };
}

#endregion
