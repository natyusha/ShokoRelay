using System.ComponentModel;

namespace ShokoRelay.Config;

#region Enums

/// <summary>Plex library section types used when filtering or identifying libraries.</summary>
public enum PlexLibraryType
{
    /// <summary>Movie library.</summary>
    Movie = 1,

    /// <summary>TV Show library.</summary>
    Show = 2,

    /// <summary>Music/Artist library.</summary>
    Music = 8,

    /// <summary>Photo library.</summary>
    Photo = 13,
}

#endregion

#region Targets

/// <summary>Runtime representation of a Plex library section discovered on a server.</summary>
public class PlexLibraryTarget
{
    /// <summary>Metadata agent identifier.</summary>
    [Browsable(false)]
    public string Agent { get; set; } = "";

    /// <summary>Section ID.</summary>
    [Browsable(false)]
    public int SectionId { get; set; } = 0;

    /// <summary>Section title.</summary>
    [Browsable(false)]
    public string Title { get; set; } = "";

    /// <summary>Section type.</summary>
    [Browsable(false)]
    public string Type { get; set; } = "";

    /// <summary>Section UUID.</summary>
    [Browsable(false)]
    public string Uuid { get; set; } = "";

    /// <summary>Plex internal type ID.</summary>
    [Browsable(false)]
    public PlexLibraryType LibraryType { get; set; } = PlexLibraryType.Show;

    /// <summary>Parent server ID.</summary>
    [Browsable(false)]
    public string ServerId { get; set; } = "";

    /// <summary>Parent server name.</summary>
    [Browsable(false)]
    public string ServerName { get; set; } = "";

    /// <summary>Base server URL.</summary>
    [Browsable(false)]
    public string ServerUrl { get; set; } = "";

    /// <summary>The list of physical root paths assigned to this library in Plex.</summary>
    [Browsable(false)]
    public List<string> Locations { get; set; } = [];

    /// <summary>Owning linked account identifier (<c>"primary"</c> or secondary account ID).</summary>
    [Browsable(false)]
    public string AccountId { get; set; } = "primary";

    /// <summary>Owning Plex account username or display title.</summary>
    [Browsable(false)]
    public string AccountName { get; set; } = "";

    /// <summary>Whether this target belongs to the primary linked Plex account.</summary>
    [Browsable(false)]
    public bool IsPrimaryAccount { get; set; } = true;

    /// <summary>Plex authentication token for the account owning this server.</summary>
    [Browsable(false)]
    public string AccessToken { get; set; } = "";
}

#endregion

#region Discovery

/// <summary>Information about a Plex server discovered during authentication.</summary>
public class PlexAvailableServer
{
    /// <summary>Server UUID.</summary>
    public string Id { get; set; } = "";

    /// <summary>Server name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Best connection URI.</summary>
    public string PreferredUri { get; set; } = "";

    /// <summary>Whether the server requires HTTPS.</summary>
    public bool HttpsRequired { get; set; } = false;
}

/// <summary>Metadata describing a library section exposed by a Plex server.</summary>
public class PlexAvailableLibrary
{
    /// <summary>Section ID.</summary>
    public int Id { get; set; }

    /// <summary>Section title.</summary>
    public string Title { get; set; } = "";

    /// <summary>Section type.</summary>
    public string Type { get; set; } = "";

    /// <summary>Metadata agent ID.</summary>
    public string Agent { get; set; } = "";

    /// <summary>Section UUID.</summary>
    public string Uuid { get; set; } = "";

    /// <summary>Parent server ID.</summary>
    [Browsable(false)]
    public string ServerId { get; set; } = "";

    /// <summary>Parent server name.</summary>
    [Browsable(false)]
    public string ServerName { get; set; } = "";

    /// <summary>Base server URL.</summary>
    [Browsable(false)]
    public string ServerUrl { get; set; } = "";

    /// <summary>The list of physical root paths assigned to this library in Plex.</summary>
    public List<string> Locations { get; set; } = [];

    /// <summary>Owning linked account identifier (<c>"primary"</c> or secondary account ID).</summary>
    [Browsable(false)]
    public string AccountId { get; set; } = "primary";

    /// <summary>Owning Plex account username or display title.</summary>
    [Browsable(false)]
    public string AccountName { get; set; } = "";
}

#endregion
