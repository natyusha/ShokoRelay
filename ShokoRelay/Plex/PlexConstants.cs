using System.Collections.Frozen;

namespace ShokoRelay.Plex;

/// <summary>Centralized Plex constants for type codes, rating key prefixes, and supported features.</summary>
public static class PlexConstants
{
    #region Rating Key Prefixes

    /// <summary>Prefix for AniDB rating keys.</summary>
    public const string AniDbPrefix = "a";

    /// <summary>Prefix for collection rating keys.</summary>
    public const string CollectionPrefix = "c";

    /// <summary>Prefix for Plex smart collection rating keys.</summary>
    public const string SmartCollectionPrefix = "sc";

    /// <summary>Prefix for season rating keys.</summary>
    public const string SeasonPrefix = "s";

    /// <summary>Prefix for episode rating keys.</summary>
    public const string EpisodePrefix = "e";

    /// <summary>Prefix for movie rating keys.</summary>
    public const string MoviePrefix = "m";

    /// <summary>Prefix for multi-part file rating keys.</summary>
    public const string PartPrefix = "p";

    #endregion

    #region Metadata Type IDs

    /// <summary>Plex metadata type ID for movies.</summary>
    public const int TypeMovie = 1;

    /// <summary>Plex metadata type ID for shows.</summary>
    public const int TypeShow = 2;

    /// <summary>Plex metadata type ID for seasons.</summary>
    public const int TypeSeason = 3;

    /// <summary>Plex metadata type ID for episodes.</summary>
    public const int TypeEpisode = 4;

    /// <summary>Plex metadata type ID for trailers.</summary>
    public const int TypeTrailer = 5;

    /// <summary>Plex metadata type ID for people.</summary>
    public const int TypePerson = 7;

    /// <summary>Plex metadata type ID for artists.</summary>
    public const int TypeArtist = 8;

    /// <summary>Plex metadata type ID for albums.</summary>
    public const int TypeAlbum = 9;

    /// <summary>Plex metadata type ID for tracks.</summary>
    public const int TypeTrack = 10;

    /// <summary>Plex metadata type ID for clips.</summary>
    public const int TypeClip = 12;

    /// <summary>Plex metadata type ID for photos.</summary>
    public const int TypePhoto = 13;

    /// <summary>Plex metadata type ID for photo albums.</summary>
    public const int TypePhotoAlbum = 14;

    /// <summary>Plex metadata type ID for playlists.</summary>
    public const int TypePlaylist = 15;

    /// <summary>Plex metadata type ID for playlist folders.</summary>
    public const int TypePlaylistFolder = 16;

    /// <summary>Plex metadata type ID for collections.</summary>
    public const int TypeCollection = 18;

    #endregion

    #region Season Numbering

    /// <summary>Standard season number (1).</summary>
    public const int SeasonStandard = 1;

    /// <summary>Specials season number (0).</summary>
    public const int SeasonSpecials = 0;

    /// <summary>Credits season number (-1).</summary>
    public const int SeasonCredits = -1;

    /// <summary>Trailers season number (-2).</summary>
    public const int SeasonTrailers = -2;

    /// <summary>Parody season number (-3).</summary>
    public const int SeasonParody = -3;

    /// <summary>Other season number (-4).</summary>
    public const int SeasonOther = -4;

    /// <summary>Unknown season number (-9).</summary>
    public const int SeasonUnknown = -9;

    #endregion

    #region Subtypes & Extras

    /// <summary>Subfolder names recognized by Plex for show and season-level extras.</summary>
    public static readonly string[] LocalExtraDirs = ["Behind The Scenes", "Deleted Scenes", "Featurettes", "Interviews", "Scenes", "Shorts", "Trailers", "Other"];

    /// <summary>Filename suffixes recognized by Plex for episode-level inline extras.</summary>
    public static readonly string[] LocalExtraSuffixes = ["-behindthescenes", "-deleted", "-featurette", "-interview", "-scene", "-short", "-trailer", "-other"];

    /// <summary>Extra buckets used only when no TMDB match is present.</summary>
    public static readonly IReadOnlyDictionary<int, (string Folder, string Subtype)> ExtraSeasons = new Dictionary<int, (string Folder, string Subtype)>
    {
        { SeasonCredits, ("Shorts", "short") },
        { SeasonTrailers, ("Trailers", "trailer") },
        { SeasonParody, ("Scenes", "sceneOrSample") },
        { SeasonOther, ("Featurettes", "featurette") },
        { SeasonUnknown, ("Other", "other") },
    }.ToFrozenDictionary();

    #endregion

    #region Local Media Assets

    /// <summary>Extension-set lookup for recognized local media file types.</summary>
    public static class LocalMediaAssets
    {
        // csharpier-ignore
        /// <summary>Dictionary of image file extensions to MIME types considered local artwork by Plex.</summary>
        /// <remarks>Contrary to Plex's docs most of the formats supported by FreeImage work: https://freeimage.sourceforge.io/features.html</remarks>
        public static readonly FrozenDictionary<string, string> Artwork = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { ".bmp", "image/bmp" }, { ".gif", "image/gif" },  { ".jpe", "image/jpeg" }, { ".jpeg", "image/jpeg" }, { ".jpg", "image/jpeg" },
            { ".png", "image/png" }, { ".tbn", "image/jpeg" }, { ".tif", "image/tiff" }, { ".tiff", "image/tiff" }, { ".webp", "image/webp" }
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

        /// <summary>Series level metadata including: Audio extensions that Plex treats as theme songs and NFO Metadata files.</summary>
        public static readonly FrozenSet<string> SeriesMetadata = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp3", ".nfo" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        /// <summary>Supported subtitle file extensions.</summary>
        public static readonly FrozenSet<string> SubtitleExtensions = ((string[])[".ass", ".idx", ".smi", ".srt", ".ssa", ".sub", ".sup", ".vtt"]).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        /// <summary>Subtitle modifiers that are ignored during language remapping.</summary>
        public static readonly FrozenSet<string> SubtitleModifiers = ((string[])["cc", "default", "forced", "sdh"]).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        /// <summary>Episode level sidecar file extensions including subtitles, chapter definitions, and NFO metadata files.</summary>
        public static readonly FrozenSet<string> EpisodeMetadata = ((string[])[.. SubtitleExtensions, ".nfo", ".xml", ".chp"]).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        /// <summary>Directory suffixes representing external attachment folders.</summary>
        public static readonly FrozenSet<string> AttachmentFolderSuffixes = ((string[])["_attach", "_attachments"]).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        /// <summary>Combined set of all recognized non-video sidecar file extensions (artwork, series metadata, and episode metadata).</summary>
        public static readonly FrozenSet<string> AllSidecarExtensions = Artwork.Keys.Concat(SeriesMetadata).Concat(EpisodeMetadata).ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    #endregion

    #region Collection Assets

    /// <summary>Represents a configuration for a specific collection metadata asset type (artwork or theme audio).</summary>
    /// <param name="Prefix">The Plex metadata upload sub-endpoint and cache key prefix (e.g. posters, arts, clearLogos, squareArts, themes).</param>
    /// <param name="UploadFolder">The Plex metadata bundle <c>Uploads/</c> subfolder name (e.g. posters, art, clearLogos, squareArt, themes).</param>
    /// <param name="PlexElement">The Plex metadata element name used for deletion (e.g. poster, art, clearLogo, squareArt, theme).</param>
    /// <param name="Suffix">The representative hyphenated suffix used in URLs.</param>
    /// <param name="Suffixes">The prioritized array of all allowed local filename suffixes.</param>
    /// <param name="Label">The diagnostic label for logging and reports.</param>
    /// <param name="DefaultFallback">Whether Shoko fallback images are allowed for this type.</param>
    /// <param name="ImageType">The matching Shoko <see cref="ImageEntityType"/> for artwork fallback lookups, or <c>null</c> when not applicable.</param>
    public sealed record CollectionMetadataConfig(
        string Prefix,
        string UploadFolder,
        string PlexElement,
        string Suffix,
        string[] Suffixes,
        string Label,
        bool DefaultFallback,
        ImageEntityType? ImageType = null
    );

    /// <summary>The global prioritized list of supported collection artwork and theme metadata asset configurations.</summary>
    public static readonly IReadOnlyList<CollectionMetadataConfig> CollectionMetadataConfigs =
    [
        new("posters", "posters", "poster", "", ["-folder", "-poster", "-show", ""], "poster", true, ImageEntityType.Primary),
        new("arts", "art", "art", "-backdrop", ["-art", "-backdrop", "-background", "-fanart"], "backdrop", true, ImageEntityType.Backdrop),
        new("clearLogos", "clearLogos", "clearLogo", "-logo", ["-clearlogo", "-logo"], "logo", true, ImageEntityType.Logo),
        new("squareArts", "squareArt", "squareArt", "-square", ["-square", "-squareArt", "-backgroundSquare"], "square art", false),
        new("themes", "themes", "theme", "-theme", ["-theme", ""], "theme", false), // Partially custom: audio (.mp3) is handled separately from artwork uploads and breakdown reports
    ];

    /// <summary>The global prioritized list of supported collection artwork configurations (excluding theme audio).</summary>
    public static readonly IReadOnlyList<CollectionMetadataConfig> CollectionImageConfigs = [.. CollectionMetadataConfigs.Where(static config => config.Prefix != "themes")];

    #endregion
}
