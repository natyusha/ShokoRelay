using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace ShokoRelay.Config;

#region Attributes

/// <summary>Metadata attribute used to flag configuration properties that require a full VFS rebuild to take effect.</summary>
[AttributeUsage(AttributeTargets.Property)]
public class VfsRebuildAttribute : Attribute { }

/// <summary>Metadata attribute used to flag configuration properties that belong to the collapsible language settings section.</summary>
[AttributeUsage(AttributeTargets.Property)]
public class LanguageSettingAttribute : Attribute { }

#endregion

#region Enum Definitions

/// <summary>Levels of sanitization to apply when transferring the series summary to Plex.</summary>
public enum SummaryMode
{
    /// <summary>Strip all notes and indicators.</summary>
    [Display(Name = "Fully Sanitize")]
    FullySanitize = 0,

    /// <summary>Allow info lines.</summary>
    [Display(Name = "Allow Info Lines")]
    AllowInfoLines = 1,

    /// <summary>Allow misc lines.</summary>
    [Display(Name = "Allow Misc. Lines")]
    AllowMiscLines = 2,

    /// <summary>Allow both info and misc lines.</summary>
    [Display(Name = "Allow Both")]
    AllowBoth = 3,
}

/// <summary>Source to use for generic critic ratings applied to Plex metadata.</summary>
public enum CriticRatingMode
{
    /// <summary>Use AniDB rating.</summary>
    AniDB = 0,

    /// <summary>Use AniList rating.</summary>
    AniList = 3,

    /// <summary>Use TMDB rating.</summary>
    TMDB = 1,

    /// <summary>Do not apply ratings.</summary>
    None = 2,
}

/// <summary>Preferred source(s) for genre/tag information when populating Plex.</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TagSources
{
    /// <summary>Do not include any tags.</summary>
    None = 0,

    /// <summary>Include AniDB tags.</summary>
    AniDB = 1,

    /// <summary>Include AniList genres/tags.</summary>
    AniList = 8,

    /// <summary>Include TMDB genres/keywords.</summary>
    TMDB = 2,

    /// <summary>Include Shoko custom tags.</summary>
    User = 4,

    /// <summary>Combine all sources.</summary>
    All = AniDB | AniList | TMDB | User,
}

/// <summary>AniDB tag weight thresholds used to filter tags exposed to Plex.</summary>
public enum MinimumTagWeight
{
    /// <summary>Weight 0.</summary>
    [Display(Name = "000 ❯ ☆☆☆")]
    Zero = 0,

    /// <summary>Weight 100.</summary>
    [Display(Name = "100 ❯ ⯪☆☆")]
    OneHundred = 100,

    /// <summary>Weight 200.</summary>
    [Display(Name = "200 ❯ ★☆☆")]
    TwoHundred = 200,

    /// <summary>Weight 300.</summary>
    [Display(Name = "300 ❯ ★⯪☆")]
    ThreeHundred = 300,

    /// <summary>Weight 400.</summary>
    [Display(Name = "400 ❯ ★★☆")]
    FourHundred = 400,

    /// <summary>Weight 500.</summary>
    [Display(Name = "500 ❯ ★★⯪")]
    FiveHundred = 500,

    /// <summary>Weight 600.</summary>
    [Display(Name = "600 ❯ ★★★")]
    SixHundred = 600,
}

/// <summary>Defines which Plex users are included in synchronization tasks.</summary>
public enum SyncUserType
{
    /// <summary>Sync all configured users.</summary>
    [Display(Name = "All Users")]
    All = 0,

    /// <summary>Sync only the Plex server admin.</summary>
    [Display(Name = "Admin Only")]
    Admin = 1,

    /// <summary>Sync only users configured under User Mappings.</summary>
    [Display(Name = "User Mappings")]
    Mapped = 2,

    /// <summary>Disable sync for all users.</summary>
    [Display(Name = "None")]
    None = 3,
}

/// <summary>Target selection mode for AnimeThemes MP3 generation on the dashboard.</summary>
public enum AnimeThemesMp3GenerationMode
{
    /// <summary>Process all eligible series in the target folder(s).</summary>
    [Display(Name = "All Import Roots")]
    All = 0,

    /// <summary>Process only series that started airing in the current season (with a one-month early buffer).</summary>
    [Display(Name = "Current Season Only")]
    CurrentSeason = 1,

    /// <summary>Process only the most recently imported series.</summary>
    [Display(Name = "Recently Imported Series")]
    Recent = 2,
}

/// <summary>Determines how AnimeThemes files are handled when a series resides in a different managed folder than the theme files.</summary>
public enum AnimeThemesTransferMode
{
    /// <summary>Do not transfer AnimeThemes files across managed folders.</summary>
    [Display(Name = "Do Nothing")]
    Disabled = 0,

    /// <summary>Create a hardlink if on the same volume, otherwise copy the file.</summary>
    [Display(Name = "Hardlink (Copy Fallback)")]
    HardlinkOrCopy = 1,

    /// <summary>Move the AnimeThemes file to the target managed folder.</summary>
    [Display(Name = "Move")]
    Move = 2,
}

/// <summary>Levels of overlap allowed for AnimeThemes .webm files.</summary>
public enum AnimeThemesOverlapLevel
{
    /// <summary>Allow all overlaps.</summary>
    [Display(Name = "All Overlaps Allowed")]
    All = 0,

    /// <summary>Only allow transitional overlaps.</summary>
    [Display(Name = "Transitional Overlaps Allowed")]
    TransitionOnly = 1,

    /// <summary>Only allow non-overlapped themes.</summary>
    [Display(Name = "No Overlaps Allowed")]
    None = 2,
}

/// <summary>Authentication enforcement modes for Shoko Relay endpoints.</summary>
public enum RequireAuthMode
{
    /// <summary>Disable authentication requirements.</summary>
    [Display(Name = "Disabled")]
    Disabled = 0,

    /// <summary>Require Shoko administrator authentication for all protected endpoints.</summary>
    [Display(Name = "Full")]
    Full = 1,

    /// <summary>Require Shoko administrator authentication for all protected endpoints, except read-only AnimeThemes Player access.</summary>
    [Display(Name = "Allow Player Access")]
    AllowPlayerAccess = 2,
}

/// <summary>Determines the filesystem link type used when generating the VFS.</summary>
public enum VfsGenerationMode
{
    /// <summary>Automatically selects hard links on Windows and symbolic links on other platforms.</summary>
    Automatic = 0,

    /// <summary>Creates symbolic links for VFS entries.</summary>
    [Display(Name = "Symbolic Links")]
    SymbolicLinks = 1,

    /// <summary>Creates hard links for VFS entries.</summary>
    [Display(Name = "Hard Links")]
    HardLinks = 2,
}

/// <summary>Determines how manually added or updated local sidecar files are detected.</summary>
public enum SidecarWatchMode
{
    /// <summary>Automatically uses OS filesystem watchers with periodic polling fallback.</summary>
    Automatic = 0,

    /// <summary>Uses OS filesystem watchers only.</summary>
    [Display(Name = "Filesystem Watcher")]
    Watcher = 1,

    /// <summary>Uses periodic differential polling only.</summary>
    Polling = 2,

    /// <summary>Disables automatic local sidecar detection.</summary>
    Disabled = 3,
}

/// <summary>Determines how movie-type anime are structured within the VFS.</summary>
public enum MovieGenerationMode
{
    /// <summary>Do not generate standalone movie folders.</summary>
    [Display(Name = "Disabled")]
    Disabled = 0,

    /// <summary>Generate standalone movie folders but keep them in the standard VFS as well.</summary>
    [Display(Name = "Enabled (Maintain Movies in Standard VFS)")]
    EnabledMaintain = 1,

    /// <summary>Generate standalone movie folders and remove them from the standard VFS.</summary>
    [Display(Name = "Enabled (Remove Movies from Standard VFS)")]
    EnabledRemove = 2,
}

#endregion

#region Provider Config

/// <summary>Main configuration class representing options stored in preferences.json.</summary>
public class RelayConfig
{
    /// <summary>Whether to append prefixes like OVA to the end of titles.</summary>
    [Display(Name = "Move Common Series Title Prefixes", Description = "Enable to append 'Gekijouban', 'OVA', etc. to the series title, after an em dash '—'")]
    [DefaultValue(true)]
    public bool MoveCommonSeriesTitlePrefixes { get; set; } = true;

    /// <summary>Whether to display AniDB ratings with the Rotten Tomatoes audience rating icon.</summary>
    [Display(Name = "Spoof AniDB Ratings", Description = "Enable to use the Rotten Tomatoes audience rating icon to display AniDB ratings")]
    [DefaultValue(true)]
    public bool AnidbAsRottenTomatoes { get; set; } = true;

    /// <summary>Whether to display AniList ratings with the Rotten Tomatoes critic rating icon.</summary>
    [Display(Name = "Spoof AniList Ratings", Description = "Enable to use the Rotten Tomatoes critic rating icon to display AniList ratings")]
    [DefaultValue(true)]
    public bool AniListAsRottenTomatoes { get; set; } = true;

    /// <summary>Whether to derive ratings and descriptors from AniDB tags.</summary>
    [Display(Name = "Assumed Content Ratings", Description = "Enable to use content ratings and descriptors that are derived from AniDB tags")]
    [DefaultValue(true)]
    public bool AssumedContentRatings { get; set; } = true;

    /// <summary>Whether to include staff in Plex's cast list.</summary>
    [Display(Name = "Crew Listings", Description = "Enable to append staff listings to Plex's Cast & Crew section")]
    [DefaultValue(true)]
    public bool CrewListings { get; set; } = true;

    /// <summary>Whether to include production companies and studios in Plex's cast list.</summary>
    [Display(Name = "Company Listings", Description = "Enable to append production companies and studios to Plex's Cast & Crew section")]
    [DefaultValue(true)]
    public bool CompanyListings { get; set; } = true;

    /// <summary>Whether to grab theme music from Plex servers.</summary>
    [Display(Name = "Plex Theme Music", Description = "Enable to grab theme music files from Plex using TheTVDB IDs")]
    [DefaultValue(true)]
    public bool PlexThemeMusic { get; set; } = true;

    /// <summary>Whether to apply the primary series' Theme.mp3 or Plex theme music URL as the Plex collection theme fallback.</summary>
    [Display(Name = "Collection Theme Music", Description = "Enable to apply the primary series theme song in a Shoko group to Plex collections")]
    [DefaultValue(true)]
    public bool CollectionThemes { get; set; } = true;

    /// <summary>Whether to set the group poster as the Plex collection poster.</summary>
    [Display(Name = "Collection Images", Description = "Enable to apply the primary series images in a Shoko group to Plex collections")]
    [DefaultValue(true)]
    public bool CollectionImages { get; set; } = true;

    /// <summary>Whether to prefer TMDB titles for grouped episodes.</summary>
    [Display(Name = "TMDB Episode Group Names", Description = "Enable to prefer TMDB titles for grouped episodes, which often fixes duped titles")]
    [DefaultValue(true)]
    public bool TmdbEpGroupNames { get; set; } = true;

    /// <summary>Whether to use TMDB season-level posters.</summary>
    [Display(Name = "TMDB Season Posters", Description = "Enable to use TMDB season posters for multi-season series")]
    [DefaultValue(true)]
    public bool TmdbSeasonPosters { get; set; } = true;

    /// <summary>Whether to prefer TMDB cast and crew images.</summary>
    [Display(Name = "TMDB Cast & Crew Images", Description = "Enable to prefer TMDB cast & crew images over the ones from AniDB *recommended")]
    [DefaultValue(true)]
    public bool TmdbCastImages { get; set; } = true;

    /// <summary>Whether to use TMDB episode thumbnails.</summary>
    [Display(Name = "TMDB Thumbnails", Description = "Enable to use TMDB episode thumbnails instead of the ones generated by Plex")]
    [DefaultValue(false)]
    public bool TmdbThumbnails { get; set; } = false;

    /// <summary>Whether to provide all images to Plex or just the preferred ones.</summary>
    [Display(Name = "Add Every Image", Description = "Enable to add all images instead of Shoko's preferred one")]
    [DefaultValue(false)]
    public bool AddEveryImage { get; set; } = false;

    /// <summary>Whether to format series and collection sort titles using Shoko WebUI sorting rules.</summary>
    [Display(Name = "Use Shoko Sort Titles", Description = "Enable to format series and collection sort titles using Shoko's sorting rules")]
    [DefaultValue(false)]
    public bool UseShokoSortTitles { get; set; } = false;

    /// <summary>The summary sanitization level.</summary>
    [Display(Name = "Summary Mode", Description = "Select the summary sanitization level")]
    [DefaultValue(SummaryMode.FullySanitize)]
    public SummaryMode SummaryMode { get; set; } = SummaryMode.FullySanitize;

    /// <summary>The source for critic ratings.</summary>
    [Display(Name = "Critic Rating Mode", Description = "Select the preferred source for generic critic ratings in Plex")]
    [DefaultValue(CriticRatingMode.AniDB)]
    public CriticRatingMode CriticRatingMode { get; set; } = CriticRatingMode.AniDB;

    /// <summary>The source(s) for genre tags.</summary>
    [Display(Name = "Tag Sources", Description = "Select the included sources for genres in Plex")]
    [DefaultValue(TagSources.All)]
    public TagSources TagSources { get; set; } = TagSources.All;

    /// <summary>The threshold weight for AniDB tags.</summary>
    [Display(Name = "Minimum Tag Weight", Description = "Select the minimum AniDB tag weight to apply to series in Plex")]
    [DefaultValue(MinimumTagWeight.Zero)]
    public MinimumTagWeight MinimumTagWeight { get; set; } = MinimumTagWeight.Zero;

    /// <summary>Comma-separated list of tags to exclude or merge.</summary>
    [Display(Name = "Tag Overrides", Description = "A list of tags to merge or blacklist (see help for syntax)")]
    [DefaultValue("")]
    public string TagOverrides { get; set; } = "";

    /// <summary>Priority list of languages for series titles.</summary>
    [Display(Name = "Series Title Language", Description = "Priority, comma separated")]
    [DefaultValue("SHOKO")]
    [LanguageSetting]
    public string SeriesTitleLanguage { get; set; } = "SHOKO";

    /// <summary>Priority list of languages for alternate series titles.</summary>
    [Display(Name = "Series Alt Title Language", Description = "Priority, comma separated *this field is searchable in Plex")]
    [DefaultValue("EN, X-MAIN, SHOKO")]
    [LanguageSetting]
    public string SeriesAltTitleLanguage { get; set; } = "EN, X-MAIN, SHOKO";

    /// <summary>Priority list of languages for episode titles.</summary>
    [Display(Name = "Episode Title Language", Description = "Priority, comma separated")]
    [DefaultValue("SHOKO")]
    [LanguageSetting]
    public string EpisodeTitleLanguage { get; set; } = "SHOKO";

    /// <summary>Priority list of languages for collection, series, season, and episode descriptions.</summary>
    [Display(Name = "Description Language", Description = "Priority, comma separated")]
    [DefaultValue("SHOKO")]
    [LanguageSetting]
    public string DescriptionLanguage { get; set; } = "SHOKO";

    /// <summary>Priority list of languages for collection titles.</summary>
    /// <remarks>Since Shoko groups only have a single title this uses the primary series title when configured.</remarks>
    [Display(Name = "Collection Title Language", Description = "Priority, comma separated *uses the primary series title")]
    [DefaultValue("SHOKO")]
    [LanguageSetting]
    public string CollectionTitleLanguage { get; set; } = "SHOKO";

    /// <summary>Priority list of languages for TMDB season titles.</summary>
    [Display(Name = "TMDB Season Title Language", Description = "Priority, comma separated")]
    [DefaultValue("SHOKO")]
    [LanguageSetting]
    public string TmdbSeasonTitleLanguage { get; set; } = "SHOKO";

    /// <summary>Priority list of languages for TMDB images.</summary>
    [Display(Name = "TMDB Image Language", Description = "Priority, comma separated")]
    [DefaultValue("SHOKO")]
    [LanguageSetting]
    public string TmdbImageLanguage { get; set; } = "SHOKO";

    /// <summary>Automation settings.</summary>
    public AutomationConfig Automation { get; set; } = new();

    /// <summary>Playback and UI settings.</summary>
    public PlaybackConfig Playback { get; set; } = new();

    /// <summary>Advanced system settings.</summary>
    public AdvancedConfig Advanced { get; set; } = new();
}

#endregion

#region Automation Config

/// <summary>Settings related to automated tasks and synchronization.</summary>
public class AutomationConfig
{
    /// <summary>Whether to trigger Plex scans on VFS changes.</summary>
    [Display(Name = "Scan On VFS Refresh [Force Partial Scans]", Description = "Trigger partial library scans in Plex when the VFS is refreshed.")]
    [DefaultValue(false)]
    [Browsable(false)]
    public bool ScanOnVfsRefresh { get; set; } = false;

    /// <summary>Whether to handle Plex scrobble webhooks.</summary>
    [Display(Name = "Auto Scrobble", Description = "Enable instant handling of Plex webhook events (media.scrobble and, if ratings included, media.rate)")]
    [DefaultValue(false)]
    [Browsable(false)]
    public bool AutoScrobble { get; set; } = false;

    /// <summary>Anchor hour for scheduling.</summary>
    [Display(Name = "UTC Offset (hours)", Description = "Offset from UTC midnight used as the anchor for scheduling (-12 to +14)")]
    [Range(-12, 14, ErrorMessage = "UTC Offset must be between -12 and +14")]
    [DefaultValue(0)]
    [Browsable(false)]
    public int UtcOffsetHours { get; set; } = 0;

    /// <summary>Frequency for Plex metadata automation.</summary>
    [Display(Name = "Plex Automation Frequency (hours) [Plex Int.]", Description = "Run Plex automation tasks every N hours. Set to 0 to disable")]
    [Range(0, 168, ErrorMessage = "Plex Automation Frequency must be between 0 and 168")]
    [DefaultValue(0)]
    [Browsable(false)]
    public int PlexAutomationFrequencyHours { get; set; } = 0;

    /// <summary>Frequency for Shoko import detection.</summary>
    [Display(Name = "Auto Import Frequency (hours) [Import Int.]", Description = "Run Shoko import detection every N hours. Set to 0 to disable")]
    [Range(0, 24, ErrorMessage = "Auto Import Frequency must be between 0 and 24")]
    [DefaultValue(0)]
    [Browsable(false)]
    public int ShokoImportFrequencyHours { get; set; } = 0;

    /// <summary>Frequency for watched-state synchronization.</summary>
    [Display(Name = "Auto Sync Watched Frequency (hours) [Sync Int.]", Description = "Run watched-state sync every N hours. Set to 0 to disable")]
    [Range(0, 168, ErrorMessage = "Auto Sync Watched Frequency must be between 0 and 168")]
    [DefaultValue(0)]
    [Browsable(false)]
    public int ShokoSyncWatchedFrequencyHours { get; set; } = 0;

    /// <summary>Whether to include ratings in sync tasks.</summary>
    [Display(Name = "Include Ratings", Description = "When enabled, all sync/scrobble actions will also include user ratings/votes")]
    [DefaultValue(false)]
    [Browsable(false)]
    public bool ShokoSyncWatchedIncludeRatings { get; set; } = false;

    /// <summary>Whether to include progress in sync tasks.</summary>
    [Display(Name = "Include Progress", Description = "When enabled, all sync/scrobble actions will also include playback progress")]
    [DefaultValue(false)]
    [Browsable(false)]
    public bool ShokoSyncWatchedIncludeProgress { get; set; } = false;

    /// <summary>Whether to ignore rewatches on already-watched episodes and prefer the earliest Plex watch date when importing.</summary>
    [Display(Name = "Ignore Rewatches", Description = "When enabled, watched state sync and webhooks skip episodes already watched in Shoko and use the earliest Plex watch date")]
    [DefaultValue(false)]
    [Browsable(false)]
    public bool ShokoSyncWatchedIgnoreRewatches { get; set; } = false;

    /// <summary>Defines which users are included during watched-state synchronization.</summary>
    [Display(Name = "Sync Users", Description = "Defines which users are included during all sync/scrobble actions")]
    [DefaultValue(SyncUserType.None)]
    [Browsable(false)]
    public SyncUserType ShokoSyncWatchedUserType { get; set; } = SyncUserType.None;

    /// <summary>Pipe-delimited Shoko-to-Plex user mappings (e.g., ShokoUser,PlexUser1;PIN,PlexUser2|ShokoUser2,PlexUser3).</summary>
    [Display(Name = "User Mappings", Description = "Pipe-delimited Shoko to Plex user mappings")]
    [DefaultValue("")]
    [Browsable(false)]
    public string UserMappings { get; set; } = "";
}

#endregion

#region Playback Config

/// <summary>Settings related to dashboard playback functionality.</summary>
public class PlaybackConfig
{
    /// <summary>Playback mode for WebM themes.</summary>
    [Display(Name = "AnimeThemes WEBM Mode", Description = "Playback mode for WEBM themes: loop, shuffle, next or off")]
    [DefaultValue("loop")]
    [Browsable(false)]
    public string AnimeThemesWebmMode { get; set; } = "loop";

    /// <summary>Whether to automatically play generated MP3s.</summary>
    [Display(Name = "AnimeThemes MP3 Playback", Description = "Enable to play generated theme MP3 files in the dashboard after generation")]
    [DefaultValue(false)]
    [Browsable(false)]
    public bool AnimeThemesMp3Playback { get; set; } = false;

    /// <summary>Playback mode for generated MP3 themes.</summary>
    [Display(Name = "AnimeThemes MP3 Mode", Description = "Playback mode for MP3 themes: loop, shuffle or off")]
    [DefaultValue("loop")]
    [Browsable(false)]
    public string AnimeThemesMp3Mode { get; set; } = "loop";

    /// <summary>Target selection mode used by dashboard Theme.mp3 generation.</summary>
    [Display(Name = "AnimeThemes MP3 Generation Mode", Description = "Target selection mode for Theme.mp3 generation: All, CurrentSeason, or Recent")]
    [DefaultValue(AnimeThemesMp3GenerationMode.Recent)]
    [Browsable(false)]
    public AnimeThemesMp3GenerationMode AnimeThemesMp3GenerationMode { get; set; } = AnimeThemesMp3GenerationMode.Recent;

    /// <summary>Whether dashboard Theme.mp3 generation overwrites existing Theme.mp3 files.</summary>
    [Display(Name = "AnimeThemes MP3 Force Overwrite", Description = "Overwrite existing Theme.mp3 files during generation")]
    [DefaultValue(false)]
    [Browsable(false)]
    public bool AnimeThemesMp3Force { get; set; } = false;

    /// <summary>Whether dashboard Theme.mp3 generation processes subfolders recursively.</summary>
    [Display(Name = "AnimeThemes MP3 Recursive Batch", Description = "Recursively process subfolders when generating Theme.mp3 files")]
    [DefaultValue(true)]
    [Browsable(false)]
    public bool AnimeThemesMp3Batch { get; set; } = true;

    /// <summary>Default number of most recently imported series processed when using Recently Imported Series mode.</summary>
    [Display(Name = "AnimeThemes MP3 Recent Count", Description = "Number of most recently imported series to target in Recently Imported Series mode")]
    [Range(1, 1000, ErrorMessage = "Recent Count must be between 1 and 1000")]
    [DefaultValue(10)]
    [Browsable(false)]
    public int AnimeThemesMp3RecentCount { get; set; } = 10;
}

#endregion

#region Advanced Config

/// <summary>Low-level path and system configuration.</summary>
public class AdvancedConfig
{
    /// <summary>The base Shoko server URL as defined by the user.</summary>
    [Display(Name = "Shoko Server URL", Description = "A URL and port that Plex can access Shoko server from", Prompt = "e.g. http://localhost:8111")]
    [RegularExpression(@"^https?://([a-zA-Z0-9.-]+|\[[a-fA-F0-9:]+\])(:\d+)?$", ErrorMessage = "Invalid Shoko URL. Use http(s)://HOST:PORT")]
    [DefaultValue("")]
    public string ShokoServerUrl { get; set; } = "";

    /// <summary>The base Plex server URL as defined by the user.</summary>
    [Display(Name = "Plex Server URL", Description = "A URL and port used to communicate with Plex Media Server", Prompt = "e.g. http://localhost:32400")]
    [RegularExpression(@"^https?://([a-zA-Z0-9.-]+|\[[a-fA-F0-9:]+\])(:\d+)?$", ErrorMessage = "Invalid Plex URL. Use http(s)://HOST:PORT")]
    [DefaultValue("")]
    public string PlexServerUrl { get; set; } = "";

    /// <summary>Authentication enforcement mode for administrative plugin endpoints.</summary>
    [Display(Name = "Require Authentication", Description = "Applies to dashboard, config, report, and task endpoints")]
    [DefaultValue(RequireAuthMode.Disabled)]
    public RequireAuthMode RequireAuth { get; set; } = RequireAuthMode.Disabled;

    /// <summary>Filesystem link type used when generating VFS files.</summary>
    [Display(Name = "VFS Generation Mode", Description = "Determines if hardlinks or symlinks are used by the VFS")]
    [DefaultValue(VfsGenerationMode.Automatic)]
    [VfsRebuild]
    public VfsGenerationMode VfsGenerationMode { get; set; } = VfsGenerationMode.Automatic;

    /// <summary>Controls automatic detection for manually added or modified local sidecar files and collection images.</summary>
    [Display(Name = "Sidecar Watch Mode", Description = "Detect manually added sidecars, extras and collection images")]
    [DefaultValue(SidecarWatchMode.Automatic)]
    public SidecarWatchMode SidecarWatchMode { get; set; } = SidecarWatchMode.Automatic;

    /// <summary>Directory mappings between Shoko and the working device.</summary>
    [Display(Name = "Path Mappings", Description = "Mappings for working base paths to Shoko base paths")]
    public Dictionary<string, string> PathMappings { get; set; } = [];

    /// <summary>Folders to ignore when generating the VFS.</summary>
    [Display(Name = "Folder Exclusions", Description = "Per line folder names which you do not want the VFS to generate")]
    [DefaultValue("")]
    [VfsRebuild]
    public string FolderExclusions { get; set; } = "";

    /// <summary>Shoko managed folders to exclude from VFS generation.</summary>
    [Display(Name = "Managed Folder Exclusions", Description = "Per line Shoko Managed Folder names or IDs to ignore")]
    [DefaultValue("")]
    [VfsRebuild]
    public string ManagedFolderExclusions { get; set; } = "";

    /// <summary>Plex collection names or keywords to ignore and protect from automated removal.</summary>
    [Display(Name = "Collection Exclusions", Description = "Per line collection keywords to ignore and protect from deletion")]
    [DefaultValue("")]
    public string CollectionExclusions { get; set; } = "";

    /// <summary>Whether to sync unique local images and Plex-generated episode thumbnails back to Shoko and mark them as preferred.</summary>
    [Display(Name = "Plex Image Sync", Description = "Enable to automatically upload Plex's unique local and generated images back to Shoko")]
    [DefaultValue(false)]
    public bool EnableImageSync { get; set; } = false;

    /// <summary>Whether to defer initial VFS creation until the metadata fixup.</summary>
    [Display(Name = "Defer VFS Creation", Description = "Enable to wait for the configured Plex Fixup Delay before generating VFS links")]
    [DefaultValue(false)]
    public bool DeferVfsCreationUntilFixup { get; set; } = false;

    /// <summary>Whether to automatically merge Shoko series that are linked to the same TMDB series.</summary>
    [Display(Name = "Auto Merge TMDB Series", Description = "Enable to automatically merge Shoko series that share a TMDB series link")]
    [DefaultValue(false)]
    [VfsRebuild]
    public bool MergeTmdbSeries { get; set; } = false;

    /// <summary>Whether to apply TMDB numbering to the VFS and metadata.</summary>
    [Display(Name = "TMDB Episode Numbering", Description = "Enable to apply TMDB episode numbering to the provider and VFS")]
    [DefaultValue(true)]
    [VfsRebuild]
    public bool TmdbEpNumbering { get; set; } = true;

    /// <summary>Whether to apply Plex local extras to the VFS and metadata.</summary>
    [Display(Name = "Plex Local Extras", Description = "Enable to apply Plex local extras to the VFS")]
    [DefaultValue(true)]
    [VfsRebuild]
    public bool PlexLocalExtras { get; set; } = true;

    /// <summary>Whether to include standard AniDB Credits (OP/ED) episodes in the VFS.</summary>
    [Display(Name = "Include Standard OP/ED", Description = "Enable to include standard opening and ending files from your library in the VFS")]
    [DefaultValue(true)]
    [VfsRebuild]
    public bool IncludeStandardCredits { get; set; } = true;

    /// <summary>Whether to append metadata tags to AnimeThemes filenames.</summary>
    [Display(Name = "Append AnimeThemes Tags", Description = "Enable to append attributes like [SPOIL, SUBS] to AnimeThemes VFS filenames")]
    [DefaultValue(true)]
    [VfsRebuild]
    public bool AnimeThemesAppendTags { get; set; } = true;

    /// <summary>Whether to include duplicate AnimeThemes entries when a version with no credits exists.</summary>
    [Display(Name = "Prefer NC AnimeThemes Entries", Description = "Enable to remove regular OP/ED entries if the exact same 'No Credits' version exists")]
    [DefaultValue(true)]
    [VfsRebuild]
    public bool AnimeThemesPreferNc { get; set; } = true;

    /// <summary>Whether to generate standalone movie folders.</summary>
    [Display(Name = "Movie Generation Mode", Description = "Allows movies to be placed into a dedicated VFS root")]
    [DefaultValue(MovieGenerationMode.Disabled)]
    [VfsRebuild]
    public MovieGenerationMode MovieGenerationMode { get; set; } = MovieGenerationMode.Disabled;

    /// <summary>Behavior for transferring AnimeThemes files when a series resides in a different managed folder than the theme files.</summary>
    [Display(Name = "AnimeThemes Transfer Mode", Description = "How to handle themes that are not on the same root")]
    [DefaultValue(AnimeThemesTransferMode.HardlinkOrCopy)]
    [VfsRebuild]
    public AnimeThemesTransferMode AnimeThemesCrossRootMode { get; set; } = AnimeThemesTransferMode.HardlinkOrCopy;

    /// <summary>Minimum overlap level for AnimeThemes.</summary>
    [Display(Name = "AnimeThemes Overlap Level", Description = "The amount of overlap for themes to be included")]
    [DefaultValue(AnimeThemesOverlapLevel.All)]
    [VfsRebuild]
    public AnimeThemesOverlapLevel AnimeThemesOverlapLevel { get; set; } = AnimeThemesOverlapLevel.All;

    /// <summary>Folder name or absolute path (when using hard links) for downloaded themes.</summary>
    [Display(Name = "AnimeThemes Path", Description = "Per root folder (or hardlinks path) for AnimeThemes .webm files")]
    [DefaultValue(ShokoRelayConstants.FolderAnimeThemesDefault)]
    [VfsRebuild]
    public string AnimeThemesRootPath { get; set; } = ShokoRelayConstants.FolderAnimeThemesDefault;

    /// <summary>Folder name or absolute path for custom collection metadata (artwork, themes, and NFOs).</summary>
    [Display(Name = "Collection Metadata Path", Description = "Per root folder (or path) for custom local metadata")]
    [DefaultValue(ShokoRelayConstants.FolderCollectionMetadataDefault)]
    public string CollectionMetadataRootPath { get; set; } = ShokoRelayConstants.FolderCollectionMetadataDefault;

    /// <summary>Path to Plex's Metadata directory.</summary>
    [Display(Name = "Plex Data Path", Description = "Plex's Metadata directory path *must be accessible by Shoko")]
    [DefaultValue("")]
    public string PlexMetadataPath { get; set; } = "";

    /// <summary>Path to FFmpeg binaries.</summary>
    [Display(Name = "FFmpeg Path", Description = "Leave empty to use 'Utilities/FFmpeg' or the system PATH")]
    [DefaultValue("")]
    public string FFmpegPath { get; set; } = "";

    /// <summary>Percentage threshold for safely emptying Plex trash.</summary>
    [Display(Name = "Empty Plex Trash Threshold", Description = "A percent threshold (from 1-100). Set to 0 to disable")]
    [Range(0, 100, ErrorMessage = "Empty Plex Trash Threshold must be between 0 and 100")]
    [DefaultValue(1)]
    public int EmptyPlexTrashThreshold { get; set; } = 1;

    /// <summary>Plex RefreshMetadataAsync delay.</summary>
    [Display(Name = "Plex Fixup Delay", Description = "A delay (in minutes) post VFS file add *Requires 'Force Partial Scans'")]
    [Range(1, 60, ErrorMessage = "Plex Fixup Delay must be between 1 and 60")]
    [DefaultValue(2)]
    public int PlexFixupDelay { get; set; } = 2;

    /// <summary>Plex partial scan delay, and rating key polling interval for deferred mode.</summary>
    [Display(Name = "Plex Scan Delay", Description = "A delay (in seconds) post VFS file add *Requires 'Force Partial Scans'")]
    [Range(1, 60, ErrorMessage = "Plex Scan Delay must be between 1 and 60")]
    [DefaultValue(5)]
    public int PlexScanDelay { get; set; } = 5;

    /// <summary>Task parallelism limit.</summary>
    [Display(Name = "Parallelism", Description = "The concurrent operations cap *used by VFS and AnimeThemes batching")]
    [Range(1, 16, ErrorMessage = "Parallelism must be between 1 and 16")]
    [DefaultValue(4)]
    public int Parallelism { get; set; } = 4;

    /// <summary>The selected Shoko WebUI theme ID.</summary>
    [Display(Name = "Plugin Theme", Description = "Apply a Shoko WebUI theme to the dashboard/player/browser")]
    [DefaultValue("default")]
    public string SelectedTheme { get; set; } = "default";

    /// <summary>Whether to completely disable internal VFS generation.</summary>
    [Display(Name = "Disable VFS Generation", Description = "Disable internal VFS generation. *Requires external emulation of the complete VFS structure")]
    [DefaultValue(false)]
    [Browsable(false)]
    public bool DisableVfsGeneration { get; set; } = false;

    /// <summary>Folder name for the ShokoRelay VFS root.</summary>
    [Display(Name = "VFS Root Path", Description = "Per root location of the main virtual file system links")]
    [DefaultValue(ShokoRelayConstants.FolderVfsDefault)]
    [Browsable(false)]
    [VfsRebuild]
    public string VfsRootPath { get; set; } = ShokoRelayConstants.FolderVfsDefault;

    /// <summary>Folder name for the movie specific VFS root.</summary>
    [Display(Name = "Movie VFS Root Path", Description = "Per root location of movie specific VFS links, if enabled")]
    [DefaultValue(ShokoRelayConstants.FolderMoviesDefault)]
    [Browsable(false)]
    [VfsRebuild]
    public string MovieVfsRootPath { get; set; } = ShokoRelayConstants.FolderMoviesDefault;

    /// <summary>Optional custom base directory paths keyed by Shoko managed folder name for saving VFS folders when using hard links.</summary>
    [Display(Name = "Hardlinked VFS Path", Description = "Per managed folder name overrides for where VFS folders are saved when using hard links")]
    [Browsable(false)]
    public Dictionary<string, string> HardlinkedVfsPath { get; set; } = new(StringComparer.OrdinalIgnoreCase) { ["ManagedFolderName"] = "" };

    /// <summary>Optional list of folder paths, relative subfolders, or Shoko managed folder names/IDs restricting scheduled AnimeThemes MP3 generation (empty scans all VFS-enabled managed folders).</summary>
    [Display(Name = "AnimeThemes MP3 Folders", Description = "Optional folder paths, relative subfolders, or managed folder names/IDs restricting scheduled Theme.mp3 generation")]
    [Browsable(false)]
    public List<string> AnimeThemesMp3Folders { get; set; } = [];

    /// <summary>Whether to require language codes on subtitle files for them to be copied to the VFS.</summary>
    [Display(Name = "Require Subtitle Language Codes", Description = "Enable to require language codes on subtitle files for them to be copied to the VFS")]
    [DefaultValue(false)]
    [Browsable(false)]
    public bool RequireSubtitleLanguageCodes { get; set; } = false;

    /// <summary>Subtitle language mappings, in collision priority order.</summary>
    [Display(Name = "Subtitle Language Mappings", Description = "Per line mappings for subtitle language codes")]
    [Browsable(false)]
    [VfsRebuild]
    public OrderedDictionary<string, string> SubtitleLanguageMappings { get; set; } = new(StringComparer.OrdinalIgnoreCase) { ["OriginalTag"] = "" };
}

#endregion
