using System.Text.Json;
using Shoko.Abstractions.User.Services;

namespace ShokoRelay.Config;

public partial class ConfigProvider
{
    #region Plex Secrets & Tokens

    /// <summary>Represents a secondary linked Plex account stored in <c>plex.token</c>.</summary>
    public sealed class PlexAccountData
    {
        /// <summary>Unique identifier for the secondary account.</summary>
        public string Id { get; set; } = string.Empty;

        /// <summary>Plex authentication token for this account.</summary>
        public string Token { get; set; } = string.Empty;

        /// <summary>Resolved Plex username or display title for this account.</summary>
        public string AdminUsername { get; set; } = string.Empty;

        /// <summary>Owned Plex servers discovered for this account.</summary>
        public List<PlexAvailableServer> Servers { get; set; } = [];

        /// <summary>Shoko Relay libraries discovered for this account.</summary>
        public List<PlexAvailableLibrary> Libraries { get; set; } = [];
    }

    /// <summary>Snapshot of a linked Plex account (primary or secondary).</summary>
    /// <param name="Id">Unique identifier (<c>"primary"</c> or secondary ID).</param>
    /// <param name="IsPrimary">Whether this is the primary linked account.</param>
    /// <param name="Token">Plex authentication token.</param>
    /// <param name="AdminUsername">Resolved Plex username or display title.</param>
    /// <param name="Servers">Discovered owned servers.</param>
    /// <param name="Libraries">Discovered Shoko Relay libraries.</param>
    public sealed record PlexAccountInfoEntry(string Id, bool IsPrimary, string Token, string AdminUsername, IReadOnlyList<PlexAvailableServer> Servers, IReadOnlyList<PlexAvailableLibrary> Libraries);

    /// <summary>Data structure representing saved Plex tokens and server discovery details on disk.</summary>
    private sealed class TokenFile
    {
        /// <summary>The saved Plex authentication token.</summary>
        public string? Token { get; set; }

        /// <summary>The unique client identifier for this installation.</summary>
        public string? ClientIdentifier { get; set; }

        /// <summary>The cached username of the Plex account admin.</summary>
        public string? AdminUsername { get; set; }

        /// <summary>List of discovered Plex servers.</summary>
        public List<PlexAvailableServer>? Servers { get; set; }

        /// <summary>List of discovered Plex libraries.</summary>
        public List<PlexAvailableLibrary>? Libraries { get; set; }

        /// <summary>The auto-detected base URL of the Shoko server.</summary>
        public string? AutoShokoServerUrl { get; set; }

        /// <summary>Additional linked secondary Plex accounts.</summary>
        public List<PlexAccountData>? SecondaryAccounts { get; set; }
    }

    /// <summary>Deletes the Plex token/secrets file from disk.</summary>
    public void DeleteTokenFile()
    {
        try
        {
            lock (_settingsLock)
            {
                Volatile.Write(ref _suppressTokenWatcherUntil, Environment.TickCount64 + 500);
                if (File.Exists(_tokenPath))
                    File.Delete(_tokenPath);
                _cachedTokenFile = null;
                _cachedServers = null;
                _cachedAdminUsername = null;
            }
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "Config: Failed to delete token file");
        }
    }

    /// <summary>Retrieves the saved Plex authentication token.</summary>
    /// <returns>The Plex authentication token string.</returns>
    public string GetPlexToken() => ReadTokenFile().Token ?? "";

    /// <summary>Retrieves or generates the unique Plex client identifier.</summary>
    /// <returns>The Plex client identifier string.</returns>
    public string GetPlexClientIdentifier()
    {
        lock (_settingsLock)
        {
            var tokenFile = ReadTokenFile();
            if (string.IsNullOrWhiteSpace(tokenFile.ClientIdentifier))
            {
                tokenFile.ClientIdentifier = Guid.NewGuid().ToString("N");
                WriteTokenFile(tokenFile.Token, tokenFile.ClientIdentifier, tokenFile.AdminUsername, tokenFile.Servers, tokenFile.Libraries, tokenFile.AutoShokoServerUrl, tokenFile.SecondaryAccounts);
            }
            return tokenFile.ClientIdentifier;
        }
    }

    /// <summary>Returns all linked Plex accounts with non-empty tokens, primary account first.</summary>
    /// <returns>A list of linked <see cref="PlexAccountInfoEntry"/> records.</returns>
    public List<PlexAccountInfoEntry> GetAllPlexAccounts()
    {
        lock (_settingsLock)
        {
            var tokenFile = ReadTokenFile();
            var accounts = new List<PlexAccountInfoEntry>();
            if (!string.IsNullOrWhiteSpace(tokenFile.Token))
                accounts.Add(new PlexAccountInfoEntry("primary", IsPrimary: true, tokenFile.Token, tokenFile.AdminUsername ?? string.Empty, tokenFile.Servers ?? [], tokenFile.Libraries ?? []));

            foreach (var secondary in tokenFile.SecondaryAccounts ?? [])
                if (!string.IsNullOrWhiteSpace(secondary.Token))
                    accounts.Add(new PlexAccountInfoEntry(secondary.Id, IsPrimary: false, secondary.Token, secondary.AdminUsername ?? string.Empty, secondary.Servers ?? [], secondary.Libraries ?? []));

            return accounts;
        }
    }

    /// <summary>Retrieves the list of discovered Plex servers across all linked accounts.</summary>
    /// <returns>A list of <see cref="PlexAvailableServer"/> instances.</returns>
    public List<PlexAvailableServer> GetPlexDiscoveredServers()
    {
        lock (_settingsLock)
            return _cachedServers ??= [.. GetAllPlexAccounts().SelectMany(static account => account.Servers).DistinctBy(static server => server.Id, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Retrieves the list of discovered Plex libraries across all linked accounts with account ownership metadata.</summary>
    /// <returns>A list of <see cref="PlexAvailableLibrary"/> instances.</returns>
    public List<PlexAvailableLibrary> GetPlexDiscoveredLibraries()
    {
        lock (_settingsLock)
        {
            var libraries = new List<PlexAvailableLibrary>();
            foreach (var account in GetAllPlexAccounts())
            foreach (var library in account.Libraries)
                libraries.Add(
                    new PlexAvailableLibrary
                    {
                        Id = library.Id,
                        Title = library.Title,
                        Type = library.Type,
                        Agent = library.Agent,
                        Uuid = library.Uuid,
                        ServerId = library.ServerId,
                        ServerName = library.ServerName,
                        ServerUrl = library.ServerUrl,
                        Locations = library.Locations ?? [],
                        AccountId = account.Id,
                        AccountName = account.AdminUsername,
                    }
                );
            return libraries;
        }
    }

    /// <summary>Retrieves the cached Plex admin username.</summary>
    /// <returns>The admin username, or null if not yet discovered.</returns>
    public string? GetAdminUsername()
    {
        lock (_settingsLock)
            return _cachedAdminUsername ??= ReadTokenFile().AdminUsername;
    }

    /// <summary>Refreshes the admin username from the Plex API and updates the local storage.</summary>
    /// <param name="auth">Plex authentication service.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the refresh operation.</returns>
    public async Task RefreshAdminUsername(PlexAuth auth, CancellationToken cancellationToken)
    {
        if (await auth.GetAccountInfoAsync(GetPlexToken(), cancellationToken) is { } info)
        {
            _cachedAdminUsername = info.Title ?? info.Username;
            UpdatePlexTokenInfo(adminName: _cachedAdminUsername);
        }
    }

    /// <summary>Updates specific fields for the primary or a specified secondary account in <c>plex.token</c>.</summary>
    /// <param name="token">Optional new Plex token.</param>
    /// <param name="clientIdentifier">Optional new client identifier.</param>
    /// <param name="adminName">Optional new admin username.</param>
    /// <param name="servers">Optional list of discovered servers.</param>
    /// <param name="libraries">Optional list of discovered libraries.</param>
    /// <param name="autoUrl">Optional auto-detected Shoko Server URL.</param>
    /// <param name="accountId">Target account ID (<c>"primary"</c> by default).</param>
    public void UpdatePlexTokenInfo(
        string? token = null,
        string? clientIdentifier = null,
        string? adminName = null,
        List<PlexAvailableServer>? servers = null,
        List<PlexAvailableLibrary>? libraries = null,
        string? autoUrl = null,
        string accountId = "primary"
    )
    {
        lock (_settingsLock)
        {
            var existing = ReadTokenFile();
            var secondaries = existing.SecondaryAccounts ?? [];
            if (
                !string.Equals(accountId, "primary", StringComparison.OrdinalIgnoreCase)
                && secondaries.FirstOrDefault(account => string.Equals(account.Id, accountId, StringComparison.OrdinalIgnoreCase)) is { } targetSecondary
            )
            {
                if (token != null)
                    targetSecondary.Token = token;
                if (adminName != null)
                    targetSecondary.AdminUsername = adminName;
                if (servers != null)
                    targetSecondary.Servers = servers;
                if (libraries != null)
                    targetSecondary.Libraries = libraries;

                WriteTokenFile(existing.Token, clientIdentifier ?? existing.ClientIdentifier, existing.AdminUsername, existing.Servers, existing.Libraries, autoUrl ?? existing.AutoShokoServerUrl, secondaries);
                return;
            }

            WriteTokenFile(
                token ?? existing.Token,
                clientIdentifier ?? existing.ClientIdentifier,
                adminName ?? existing.AdminUsername,
                servers ?? existing.Servers,
                libraries ?? existing.Libraries,
                autoUrl ?? existing.AutoShokoServerUrl,
                secondaries
            );
        }
    }

    /// <summary>Adds or updates a secondary Plex account in <c>plex.token</c>, rejecting duplicates of the primary account.</summary>
    /// <param name="token">The Plex authentication token.</param>
    /// <param name="adminName">The resolved Plex username or title.</param>
    /// <param name="servers">Discovered servers owned by this account.</param>
    /// <param name="libraries">Discovered Shoko Relay libraries owned by this account.</param>
    /// <returns>The created or updated account ID, or <c>null</c> if the account matches the primary account.</returns>
    public string? AddOrUpdateSecondaryAccount(string token, string? adminName, List<PlexAvailableServer> servers, List<PlexAvailableLibrary> libraries)
    {
        lock (_settingsLock)
        {
            var existing = ReadTokenFile();
            string resolvedName = adminName?.Trim() ?? string.Empty;
            if (
                string.Equals(existing.Token, token, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(resolvedName) && string.Equals(existing.AdminUsername?.Trim(), resolvedName, StringComparison.OrdinalIgnoreCase))
            )
                return null;

            var secondaries = existing.SecondaryAccounts?.ToList() ?? [];
            var existingSecondary = secondaries.FirstOrDefault(account =>
                string.Equals(account.Token, token, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(resolvedName) && string.Equals(account.AdminUsername?.Trim(), resolvedName, StringComparison.OrdinalIgnoreCase))
            );

            if (existingSecondary != null)
            {
                existingSecondary.Token = token;
                if (!string.IsNullOrWhiteSpace(resolvedName))
                    existingSecondary.AdminUsername = resolvedName;
                existingSecondary.Servers = servers;
                existingSecondary.Libraries = libraries;
                WriteTokenFile(existing.Token, existing.ClientIdentifier, existing.AdminUsername, existing.Servers, existing.Libraries, existing.AutoShokoServerUrl, secondaries);
                return existingSecondary.Id;
            }

            string newId = Guid.NewGuid().ToString("N")[..8];
            secondaries.Add(
                new PlexAccountData
                {
                    Id = newId,
                    Token = token,
                    AdminUsername = resolvedName,
                    Servers = servers,
                    Libraries = libraries,
                }
            );
            WriteTokenFile(existing.Token, existing.ClientIdentifier, existing.AdminUsername, existing.Servers, existing.Libraries, existing.AutoShokoServerUrl, secondaries);
            return newId;
        }
    }

    /// <summary>Removes a secondary Plex account by ID from <c>plex.token</c> and returns its revoked token if found.</summary>
    /// <param name="accountId">The secondary account identifier.</param>
    /// <returns>The removed account's Plex token, or <c>null</c> if not found.</returns>
    public string? RemoveSecondaryAccount(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId) || string.Equals(accountId, "primary", StringComparison.OrdinalIgnoreCase))
            return null;

        lock (_settingsLock)
        {
            var existing = ReadTokenFile();
            var secondaries = existing.SecondaryAccounts?.ToList() ?? [];
            var target = secondaries.FirstOrDefault(account => string.Equals(account.Id, accountId, StringComparison.OrdinalIgnoreCase));
            if (target == null)
                return null;

            secondaries.Remove(target);
            WriteTokenFile(existing.Token, existing.ClientIdentifier, existing.AdminUsername, existing.Servers, existing.Libraries, existing.AutoShokoServerUrl, secondaries);
            return target.Token;
        }
    }

    /// <summary>Finds the linked Plex account owning the specified server UUID, or <c>null</c> if unrecognized.</summary>
    /// <param name="uuid">The Plex server machine UUID.</param>
    /// <returns>The owning <see cref="PlexAccountInfoEntry"/>, or <c>null</c>.</returns>
    public PlexAccountInfoEntry? FindAccountByServerUuid(string? uuid) =>
        string.IsNullOrWhiteSpace(uuid) ? null : GetAllPlexAccounts().FirstOrDefault(account => account.Servers.Any(server => string.Equals(server.Id, uuid, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Checks if the provided server UUID matches any managed server known across all linked accounts.</summary>
    /// <param name="uuid">The server UUID to check.</param>
    /// <returns>True if the server belongs to any linked account.</returns>
    public bool IsManagedServer(string? uuid) => FindAccountByServerUuid(uuid) != null;

    #endregion

    #region User Management

    /// <summary>Represents a configured mapping between a Shoko username and one or more Plex users.</summary>
    /// <param name="ShokoUser">The target Shoko username.</param>
    /// <param name="PlexUsers">The Plex usernames and optional 4-digit PINs assigned to this Shoko user.</param>
    public sealed record UserMappingEntry(string ShokoUser, List<(string PlexUser, string? Pin)> PlexUsers);

    /// <summary>Parses a pipe-delimited string of Shoko-to-Plex user mappings (<c>ShokoUser,PlexUser1;PIN,PlexUser2|ShokoUser2,PlexUser3</c>).</summary>
    /// <param name="rawInput">The raw configuration string to parse.</param>
    /// <returns>A list of parsed <see cref="UserMappingEntry"/> records.</returns>
    public static List<UserMappingEntry> ParseUserMappings(string? rawInput)
    {
        var entries = new List<UserMappingEntry>();
        var seenPlexUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var segment in (rawInput ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var tokens = segment.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (tokens.Length < 2 || string.IsNullOrWhiteSpace(tokens[0]))
                continue;

            string shokoUser = tokens[0].Trim();
            var plexUsers = new List<(string PlexUser, string? Pin)>();
            for (int tokenIndex = 1; tokenIndex < tokens.Length; tokenIndex++)
            {
                var (plexUser, pin) = ParseUserAndPin(tokens[tokenIndex]);
                if (string.IsNullOrWhiteSpace(plexUser) || !seenPlexUsers.Add(plexUser))
                    continue;

                plexUsers.Add((plexUser, pin));
            }

            if (plexUsers.Count > 0)
                entries.Add(new UserMappingEntry(shokoUser, plexUsers));
        }

        return entries;
    }

    /// <summary>Returns the parsed and cached list of Shoko-to-Plex user mappings configured in settings.</summary>
    /// <returns>A list of <see cref="UserMappingEntry"/> records.</returns>
    public List<UserMappingEntry> GetUserMappingEntries()
    {
        lock (_settingsLock)
            return _cachedUserMappings ??= ParseUserMappings(GetSettings().Automation.UserMappings);
    }

    /// <summary>Resolves the mapped Shoko username for a given Plex user, checking both literal names and the primary Plex admin alias.</summary>
    /// <param name="plexUser">The Plex username or <c>admin</c>.</param>
    /// <param name="adminUsername">Optional resolved Plex admin username for the target account.</param>
    /// <param name="isOwner">Whether the caller represents the owning Plex account.</param>
    /// <param name="isPrimaryOwner">Whether the owning account is the primary linked Plex account.</param>
    /// <returns>The mapped Shoko username, or <c>null</c> if unmapped.</returns>
    public string? ResolveMappedShokoUsername(string plexUser, string? adminUsername = null, bool isOwner = false, bool isPrimaryOwner = true)
    {
        foreach (var group in GetUserMappingEntries())
        foreach (var (mappedPlex, _) in group.PlexUsers)
        {
            if (((isOwner && isPrimaryOwner) || !string.Equals(mappedPlex, "admin", StringComparison.OrdinalIgnoreCase)) && string.Equals(mappedPlex, plexUser, StringComparison.OrdinalIgnoreCase))
                return group.ShokoUser;
            if (
                isOwner
                && (
                    (isPrimaryOwner && string.Equals(mappedPlex, "admin", StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(adminUsername) && string.Equals(mappedPlex, adminUsername, StringComparison.OrdinalIgnoreCase))
                )
            )
                return group.ShokoUser;
        }
        return null;
    }

    /// <summary>Builds the pre-parsed user-mapping view model combining local Shoko accounts and normalized <see cref="AutomationConfig.UserMappings"/> entries.</summary>
    /// <param name="userService">The Shoko user service.</param>
    /// <returns>An object containing the raw string, per-Shoko-user rows, and assigned lowercase Plex usernames.</returns>
    public object GetUserMappingUiData(IUserService userService)
    {
        var entries = GetUserMappingEntries();
        var byShokoUser = entries.ToDictionary(
            static entry => entry.ShokoUser,
            static entry => string.Join(", ", entry.PlexUsers.Select(static plex => plex.Pin != null ? $"{plex.PlexUser};{plex.Pin}" : plex.PlexUser)),
            StringComparer.OrdinalIgnoreCase
        );
        var rows = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var user in userService.GetUsers().OrderBy(static user => user.LocalID))
        {
            if (string.IsNullOrWhiteSpace(user.Username) || !seen.Add(user.Username))
                continue;

            rows.Add(
                new
                {
                    shokoUser = user.Username,
                    isAdmin = user.IsAdmin,
                    missing = false,
                    plexUsers = byShokoUser.GetValueOrDefault(user.Username, string.Empty),
                }
            );
        }

        foreach (var entry in entries)
            if (seen.Add(entry.ShokoUser))
                rows.Add(
                    new
                    {
                        shokoUser = entry.ShokoUser,
                        isAdmin = false,
                        missing = true,
                        plexUsers = byShokoUser[entry.ShokoUser],
                    }
                );

        var assignedPlexUsers = entries.SelectMany(static entry => entry.PlexUsers.Select(static plex => plex.PlexUser)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return new
        {
            raw = GetSettings().Automation.UserMappings,
            rows,
            assignedPlexUsers,
        };
    }

    #endregion

    #region Internal Helpers

    /// <summary>Reads and deserializes the Plex token secrets file from disk.</summary>
    /// <returns>A populated <see cref="TokenFile"/> instance or a new empty structure on failure.</returns>
    private TokenFile ReadTokenFile()
    {
        lock (_settingsLock)
        {
            if (_cachedTokenFile != null)
                return _cachedTokenFile;
            try
            {
                return _cachedTokenFile = File.Exists(_tokenPath)
                    ? JsonSerializer.Deserialize<TokenFile>(ReadFileWithRetry(_tokenPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new()
                    : new();
            }
            catch
            {
                return new();
            }
        }
    }

    /// <summary>Serializes and writes updated Plex token and discovery details to disk.</summary>
    /// <param name="token">Plex token.</param>
    /// <param name="clientIdentifier">Client identifier.</param>
    /// <param name="adminUsername">Admin username.</param>
    /// <param name="servers">Discovered servers list.</param>
    /// <param name="libraries">Discovered libraries list.</param>
    /// <param name="autoUrl">Auto-detected Shoko Server URL.</param>
    /// <param name="secondaryAccounts">Optional secondary linked Plex accounts.</param>
    private void WriteTokenFile(
        string? token,
        string? clientIdentifier,
        string? adminUsername,
        List<PlexAvailableServer>? servers = null,
        List<PlexAvailableLibrary>? libraries = null,
        string? autoUrl = null,
        List<PlexAccountData>? secondaryAccounts = null
    )
    {
        var tokenFile = new TokenFile
        {
            Token = token ?? "",
            ClientIdentifier = clientIdentifier ?? "",
            AdminUsername = adminUsername ?? "",
            Servers = servers ?? [],
            Libraries = libraries ?? [],
            AutoShokoServerUrl = autoUrl ?? "",
            SecondaryAccounts = secondaryAccounts ?? _cachedTokenFile?.SecondaryAccounts ?? [],
        };
        lock (_settingsLock)
        {
            Volatile.Write(ref _suppressTokenWatcherUntil, Environment.TickCount64 + 500);
            VfsShared.WriteTextAtomic(_tokenPath, JsonSerializer.Serialize(tokenFile, s_options));
            _cachedTokenFile = tokenFile;
            _cachedServers = null;
            _cachedAdminUsername = tokenFile.AdminUsername;
        }
    }

    /// <summary>Parses a single user token containing a username and optional semicolon-delimited 4-digit PIN.</summary>
    /// <param name="rawEntry">The raw user entry string.</param>
    /// <returns>A tuple containing the trimmed username and validated 4-digit PIN, or <c>null</c> if absent.</returns>
    private static (string Name, string? Pin) ParseUserAndPin(string rawEntry)
    {
        var parts = rawEntry.Split(';', 2);
        string name = parts[0].Trim();
        string? pin = parts.Length > 1 && parts[1].Trim() is { Length: 4 } trimmedPin && trimmedPin.All(char.IsDigit) ? trimmedPin : null;
        return (name, pin);
    }

    #endregion
}
