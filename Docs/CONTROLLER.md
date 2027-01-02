# Controller

- All of the endpoints below are available under the plugin base path: `http(s)://{ShokoHost}:{ShokoPort}/api/plugin/ShokoRelay`
- They can be interacted with easily using **/swagger/** at: `http(s)://{ShokoHost}:{ShokoPort}/swagger/index.html?urls.primaryName=Shoko+Relay+V1`
  - There is a small **Relay API** button in the top right of the dashboard's "Quick Actions" panel that will go straight there

## Table of Contents

- [Dashboard / Config](#dashboard--config)
- [Metadata Provider](#metadata-provider)
- [Plex](#plex)
- [Shoko](#shoko)
- [AnimeThemes](#animethemes)

---

## Dashboard / Config

Endpoints managed by `DashboardController`

---

```
POST   /auth/login                                               -> Login
POST   /auth/logout                                              -> Logout
GET    /auth/verify?force={true|false}&player={true|false}       -> VerifyAuth
GET    /dashboard                                                -> GetDashboardPage
GET    /browser?seriesId={id}&anidbId={id}                       -> GetBrowserPage
GET    /player                                                   -> GetPlayerPage
GET    /dashboard/{*path}                                        -> GetAssetFile

GET    /config                                                   -> GetConfig
POST   /config                                                   -> SaveConfig
POST   /config/import-link                                       -> ImportProviderLink
POST   /config/user-mappings                                     -> SaveUserMappings
GET    /config/ffmpeg-check                                      -> CheckFfmpeg
GET    /config/schema                                            -> GetConfigSchema

GET    /theme.css                                                -> GetDynamicThemeCss

GET    /tasks/active                                             -> GetActiveTasks
GET    /tasks/completed                                          -> GetCompletedTasks

GET    /reports/list                                             -> GetReportsList
GET    /reports/{fileName}                                       -> GetReport

GET    /diagnostics                                              -> GetDiagnostics
```

- `Login` authenticates a Shoko administrator via username and password (`IUserService.AuthenticateUser`) and issues a signed `HttpOnly` session cookie.
  - Accepts an optional `rememberMe` boolean; when `true`, persists the session cookie for 30 days instead of a browser-session cookie.
- `Logout` clears the signed `HttpOnly` administrator session cookie.
- `VerifyAuth` checks whether the caller satisfies administrator authorization when `Advanced.RequireAuth` is enabled (or unconditionally when `force=true`, used before enabling auth).
  - Passing `player=true` permits an unauthenticated status check when `RequireAuth` is set to `Allow Player Access`.
- `GetDashboardPage` serves the main settings dashboard (`dashboard.cshtml`).
- `GetBrowserPage` serves the standalone VFS browser (`browser.cshtml`).
  - `seriesId`: (optional) automatically switch to a matching root tab, expand the series folder, and scroll directly to it via Shoko SeriesID.
  - `anidbId`: (optional) automatically switch to a matching root tab, expand the series folder, and scroll directly to it via AniDB ID.
- `GetPlayerPage` serves the standalone AnimeThemes video player (`player.cshtml`).
- `GetAssetFile` serves static assets (JS, CSS, fonts, images) from the `dashboard` folder using MIME type mapping and path traversal boundary checks.
- `GetConfig` returns the current configuration payload (JSON) used by the dashboard page.
  - The `ConfigProvider` handles serialization, sorting (Provider settings first in [RelayConfig.cs](https://github.com/natyusha/ShokoRelay/blob/master/ShokoRelay/Config/RelayConfig.cs) order), and sanitization. Structure is nested into `Automation`, `Playback`, and `Advanced`.
  - This also includes `anidb_vfs_overrides.csv`, available WebUI `themes`, pre-parsed `userMappings`, computed `links`, `scheduleStatus`, `ffmpeg` availability, and `vfsInitialized` state.
    - `scheduleStatus` indicates whether Shoko WebUI triggers have been customized and currently trump Relay's interval settings.
    - These entries are all in the response separately from the main payload.
- `SaveConfig` persists automation/provider settings (tokens handled separately) and synchronizes Shoko's non-trumped scheduled action triggers.
  - This returns updated `scheduleStatus`, `links`, `userMappings`, `ffmpeg`, `vfsInitialized`, and `normalized` text fields so cleaned values refresh immediately in the UI.
  - The text fields include: `folderExclusions`, `managedFolderExclusions`, `collectionExclusions`, `tagOverrides`.
  - `/config` does not expose the Plex token. Instead, the response includes `PlexLibrary.HasToken`.
- `ImportProviderLink` parses a pasted `/options/{overrides}` provider URL, applies matching provider overrides, and persists settings.
  - This returns the imported count alongside refreshed `links`, `scheduleStatus`, and `userMappings`.
- `SaveUserMappings` normalizes and persists watch-sync user mappings from either structured per-Shoko-user rows or a raw pipe-delimited string, returning updated `userMappings` and `scheduleStatus`.
- `CheckFfmpeg` re-scans configured and system paths to verify whether both `ffmpeg` and `ffprobe` binaries are available.
- `GetConfigSchema` returns a JSON schema representation of `RelayConfig` properties.
  - Properties within the `AdvancedConfig` class are automatically flagged with `Advanced: true`.
  - Properties flagged with `[LanguageSetting]` are automatically flagged with `Language: true`.
- `GetDynamicThemeCss` generates and serves a dynamically mapped CSS stylesheet.
  - It reads the selected Shoko WebUI theme (configured under `Advanced.SelectedTheme`) from Shoko's `themes/` directory via `IApplicationPaths`.
  - For custom WebUI themes, it appends a translation block that bridges Shoko's native CSS variables onto the plugin's custom layout variables.
- `GetActiveTasks` returns a list of unique task identifiers currently running on the server.
- `GetCompletedTasks` returns a dictionary of results for tasks that finished while the dashboard was disconnected or before a refresh.
- `GetReportsList` returns a JSON list of all currently generated task reports that exist on disk along with their UTC last-modified timestamps and extracted error counts.
- `GetReport` serves report files from the plugin's reports cache directory without browser caching.
  - Access is restricted strictly to files ending with `.report` inside the `reports/` cache directory to prevent directory traversal.
- `GetDiagnostics` generates and serves a secret-free plain-text diagnostic summary covering environment versions, managed folders, VFS state, FFmpeg status, discovered Plex libraries, and latest report statuses.

##### Notes:

- Authentication: When `Advanced.RequireAuth` is enabled, all endpoints under `DashboardController`, `ShokoController`, `PlexController`, and `AnimeThemesController` require Shoko administrator authentication.
  - This can be done using Shoko's standard `apikey` header for Swagger/curl, or the dashboard's `HttpOnly` session cookie via `POST /auth/login`.
    - Cookie-authenticated requests leave Shoko's `IActorContext` actor as system.
  - This excludes static UI pages/assets (`/dashboard`, `/browser`, `/player`, `/dashboard/{*path}`, `/theme.css`), `/auth/login`, `/auth/logout`, `/auth/verify`, and `MetadataController` (Plex requirement).
  - When set to `Allow Player Access`, the read-only AnimeThemes Player data endpoints (`/webm/tree`, `/webm/stream`, and `GET /animethemes/webm/favourites`) are also accessible without authentication.
    - Restricted-tag visibility filtering is not applied to player listings.
  - The following endpoint is also excluded: `POST /plex/webhook` (validated via server UUID and user rules).
- All long-running automation endpoints execute through Shoko's Job Queue (`Shoko.QueueProcessor`), making them visible with live progress and cancellable directly from Shoko's WebUI.
  - `queue=false` (default) awaits completion and returns the full `RelayResponse` with `reportUrl`.
  - `queue=true` (used by Dashboard buttons) enqueues the job and returns immediately (`status: "queued"`), while `/tasks/active` and `/tasks/completed` deliver the completion result and `reportUrl` once finished.
  - Endpoints with conditional modes only enter the queue when executing a batch/full job (`run=true` on `/vfs`, omitting `path` on `/animethemes/vfs/map`, and `batch=true` on `/animethemes/mp3`).

- All queued automation endpoints write a report file (via `RelayJobBase.ExecuteWithTaskTrackingAsync`) and include `reportUrl` in their completion payload.
  - `RelayResponse<T>` envelopes use camelCase JSON properties (`status`, `message`, `data`, `reportUrl`, `summary`, `errorCount`), with `summary` and `errorCount` populated server-side for completed jobs.

```
/animethemes/vfs/build?queue={true|false}                        -> at-vfs-build.report
/animethemes/vfs/map?queue={true|false}                          -> at-map-build.report (when path is omitted)
/animethemes/mp3?batch=true&queue={true|false}                   -> at-mp3-build.report (when batch=true)
/animethemes/mp3/audit?queue={true|false}                        -> at-mp3-audit.report
/animethemes/webm/download?queue={true|false}                    -> at-webm-download.report
/plex/auth/refresh?queue={true|false}                            -> plex-auth-refresh.report
/plex/collections/build?queue={true|false}                       -> plex-collections-build.report
/plex/ratings/apply?queue={true|false}                           -> plex-ratings-apply.report
/plex/images/sync?queue={true|false}                             -> plex-images-sync.report
/plex/automation/run?queue={true|false}                          -> plex-automation-run.report
/vfs?run=true&queue={true|false}                                 -> shoko-vfs-build.report (when run=true)
/vfs/audit?queue={true|false}                                    -> shoko-vfs-audit.report
/shoko/purge-missing?queue={true|false}                          -> shoko-purge-missing.report
/sync-watched?queue={true|false}                                 -> shoko-sync-watched.report
/map-symlinks?queue={true|false}                                 -> shoko-map-symlinks.report
```

---

## Metadata Provider

Endpoints managed by `MetadataController`

---

```
GET    /                                                         -> GetMediaProvider           (TV Shows)
GET    /options/{overrides}                                      -> GetMediaProvider           (TV Shows with option overrides)
GET    /movie                                                    -> GetMediaProvider           (Movies)
GET    /movie/options/{overrides}                                -> GetMediaProvider           (Movies with option overrides)
GET    /matches?filename={path}&title={id}&guid={guid}&manual=1  -> Match                      (for preview/testing)
POST   /matches?filename={path}&title={id}&guid={guid}&manual=1  -> Match

GET    /collections/{groupId}                                    -> GetCollection
GET    /collections/user/{groupId}                               -> GetCollectionImage         (image)
       [?name={string}&suffix={string}&t={ticks}]

GET    /metadata/{ratingKey}?includeChildren={0|1}               -> GetMetadata
GET    /metadata/{ratingKey}/children                            -> GetChildren
GET    /metadata/{ratingKey}/grandchildren                       -> GetGrandchildren
GET    /metadata/{ratingKey}/images                              -> GetMetadataImages
GET    /metadata/{ratingKey}/extras                              -> GetMetadataExtras
```

- `GetMediaProvider` returns the agent descriptor describing supported types for TV Shows (`/` or `/options/{overrides}`) or Movies (`/movie` or `/movie/options/{overrides}`).
- `Match` looks up a series by filename, title, or Shoko Relay GUID. Priority is given to manual IDs when `manual=1`, followed by IDs found in `filename`, then `guid`.
  - `filename`: The file path provided by Plex.
  - `title`: The Shoko Series ID (used when `manual=1`; also supports `a{AniDBID}` and `m{EpisodeID}` for movies).
  - `guid`: (largely unused) Optional Shoko Relay GUID fallback (e.g. `tv.plex.agents.custom.shoko://show/123` or `tv.plex.agents.custom.shoko.movie://movie/m890`) when `filename` is omitted.
  - `manual`: (default 0) set to 1 to force identification via the `title` parameter.
    - Manual title searches are intentionally omitted since files always originate from the VFS and encode expected IDs.
  - Testing the `GET` endpoint would use the following format: `/matches?title={ShokoSeriesID}&manual=1`
- `GetCollection` retrieves collection metadata for a given group ID, defaulting `contentRating` to the highest rating across its active series and applying any matching `.nfo` overrides (`<title>`, `<plot>`, `<mpaa>`).
- `GetCollectionImage` returns the image from the `!CollectionMetadata` directory matching the given Shoko group name/ID or a Plex smart collection rating key prefixed with 'sc'.
  - `t`: (optional) timestamp ticks used for cache busting.
  - `name`: (optional) the collection name for smart collections since they have no mapping to a group ID.
  - `suffix`: (optional) the artwork type suffix (e.g. -logo, -backdrop, -square).
- `GetMetadata` returns full metadata for a ratingKey (movie/series/season/episode).
  - `includeChildren`: (default 0) set to 1 to embed immediate children in the response.
- `GetChildren` / `GetGrandchildren` return only the immediate or second-level child items respectively.
  - Both endpoints utilize deferred, page-aligned slicing to minimize serialization and mapping overhead.
- `GetMetadataImages` returns a `MediaContainer` with an `Image` array used by Plex when fetching all artwork.
- `GetMetadataExtras` returns an empty `MediaContainer` to satisfy Plex requirements and prevent 404 errors during metadata refreshes.

##### Notes:

- Advanced Provider Overrides: Users can specify provider options directly via the base URL in Plex by appending an `options` segment.
  - Example: `http(s)://{ShokoHost}:{ShokoPort}/api/plugin/ShokoRelay/options/SeriesTitleLanguage=EN;TmdbImageLanguage=EN`
  - Because Plex requires every added Metadata Provider to have a unique `identifier`, `/options/{overrides}` appends a suffix to the scheme.
    - The format is as follows: `tv.plex.agents.custom.shoko.{customName}` and `tv.plex.agents.custom.shoko.movie.{customName}`, defaulting to `options` (`tv.plex.agents.custom.shoko.options`).
  - To add multiple `/options/` providers in Plex, set `CustomName=<name>` inside the overrides (e.g. `.../options/CustomName=english;SeriesTitleLanguage=EN;TmdbImageLanguage=EN`).
    - Non-alphanumeric characters are normalized to `-`.
  - Any setting under `#region Provider Config` in [RelayConfig.cs](https://github.com/natyusha/ShokoRelay/blob/master/ShokoRelay/Config/RelayConfig.cs) can be overridden per-request.
    - Semicolons are used as delimiters (multiline or delimiter-containing values such as `TagOverrides` support `\uXXXX` escapes).
  - Per-agent `/options/{overrides}` strings are cached by agent identifier in `agent_overrides.cache`.
    - This allows per-library Collection Generation and Critic Rating tasks to honour each library's overrides automatically once Plex has queried the `/options/` provider.
  - Settings primarily utilized by global tasks (e.g. `Sync`, `VFS`) fall outside the scope of Plex's per-library overrides and fall back to the globally configured dashboard values.
- TMDB episode-numbering is honoured when enabled (uses `IShokoEpisode.GetLinkedEpisodes(MetadataSource.TMDB)`).
- Hidden episodes are excluded from all metadata results.
- Supported `RatingKey` formats:
  - `123` (Shoko Series ID) / `a890` (AniDB Series ID)
  - `123s4` (Shoko Series Season 4) / `a123s4` (AniDB Series Season 4)
  - `e567` (Shoko Episode ID) / `ae567` (AniDB Episode ID)
  - `e567p2` (Shoko Episode Part 2) / `ae567p2` (AniDB Episode Part 2)
  - `m890` (Shoko Episode ID mapped as a Movie)
  - `m890p2` (Shoko Episode ID mapped as a Movie Part 2)
  - _AniDB IDs resolve to Shoko IDs and must be known to Shoko_
- Part suffixes support both physical multi-part files and virtual TMDB episode segments.
- Crossover episodes (files belonging to multiple series) are skipped for local metadata/subtitle linking to avoid conflicts.
- Shoko `PreferredOrdering` (including User orderings) and TMDB episode-numbering are honoured when enabled.
- External `Guid` arrays include all identifiers Shoko has access to across linked sources and cross-source mappings (`tmdb://`, `imdb://`, `tvdb://`, `anidb://`, `anilist://`, `mal://`, etc.).

---

## Plex

Endpoints are managed by `PlexController` and `PlexWebhookController`

---

### Plex: Authentication

```
GET    /plex/auth                                                -> StartPlexAuth
GET    /plex/auth/status?pinId={id}&secondary={true|false}       -> GetPlexAuthStatus
POST   /plex/auth/refresh?queue={true|false}                     -> RefreshPlexLibraries
POST   /plex/auth/unlink                                         -> UnlinkPlex
DELETE /plex/auth/accounts/{accountId}                           -> RemovePlexAccount
GET    /plex/users                                               -> GetPlexUsers
```

- `StartPlexAuth` initiates the PIN-based OAuth flow by requesting a unique pairing code and authorization URL from Plex.tv.
- `GetPlexAuthStatus` polls for PIN completion; upon success, it saves the authentication token to the primary account and triggers discovery of servers and Shoko Relay libraries.
  - `secondary`: when true, allows adding an account as a secondary.
- `RefreshPlexLibraries` uses all saved tokens to force re-discovery of accessible Plex servers, then updates server URIs and the list of Shoko Relay libraries.
- `UnlinkPlex` revokes all linked tokens at Plex.tv and deletes the `plex.token` file.
- `RemovePlexAccount` revokes a secondary account's token at Plex.tv and removes it from `plex.token`.
- `GetPlexUsers` queries Plex.tv and discovered servers across all linked accounts to list available Admin, Home, Friend, and Shared Server accounts for watch-sync user mapping.

---

### Plex: Automation

```
GET    /plex/library/refresh?filter={csv}                        -> RefreshPlexSeries
GET    /plex/metadata/refresh?filter={csv}                       -> RefreshPlexMetadata

GET    /plex/collections/build                                   -> BuildPlexCollections
       [?filter={csv}&assignment={true|false}&clean={true|false}&dryRun={true|false}&queue={true|false}]
POST   /plex/collections/locks                                   -> SetPlexCollectionLocks
       [?locked={true|false}&fields={csv}&filter={csv}&libraryName={name}&dryRun={true|false}]
DELETE /plex/collections/assets                                  -> ClearPlexCollectionAssets
       [?filter={csv}&libraryName={name}&dryRun={true|false}]

GET    /plex/ratings/apply                                       -> ApplyAudienceRatings
       [?filter={csv}&dryRun={true|false}&queue={true|false}]

GET    /plex/images/sync?filter={csv}&queue={true|false}         -> SyncPlexImages

GET    /plex/automation/run?queue={true|false}                   -> RunPlexAutomationNow
```

- `RefreshPlexSeries` triggers a partial library scan in Plex for a comma-separated list of series IDs.
- `RefreshPlexMetadata` triggers a manual metadata refresh in Plex for an optional comma-separated list of series IDs (resolving their rating keys and invalidating cached series contexts first).
- `BuildPlexCollections` generates Plex collections for a comma-separated list of series IDs (or all series if omitted).
  - `assignment`: (default true) if false, skips assigning series to collections and only applies metadata/artwork.
  - `clean`: (default true) if true and `PlexMetadataPath` is configured, prunes old cached custom posters and themes from Plex's local metadata directory.
  - `dryRun`: (default false) if true, previews collection assignments, image/theme uploads, and empty deletions without modifying Plex.
  - Artwork and theme audio are uploaded via direct file streaming to avoid loopback network restrictions on private IP addresses.
  - This will also scan Plex for smart collection names, allowing their metadata, artwork, and themes to be set.
  - Collection `contentRating` defaults to the highest (most restrictive) rating among the collection's contained series unless overridden by `<mpaa>` in a collection `.nfo`.
  - Collections matching keywords configured in `Advanced.CollectionExclusions` are protected from item unassignment and deletion.
- `SetPlexCollectionLocks` sets or removes Plex lock states on collection metadata fields (`title`, `titleSort`, `summary`, `contentRating`, `theme`) without modifying their current values.
  - `locked`: (default false) set to false to unlock fields so Shoko Relay can manage them, or true to lock them.
  - `fields`: (optional) comma-separated subset of `title`, `titleSort`, `summary`, `contentRating`, and `theme` (defaults to all five).
  - `filter`: (optional) comma-separated Shoko or AniDB (`a`-prefixed) series IDs to target matching collections.
  - `libraryName`: (optional) restrict processing to a specific Plex library title.
  - `dryRun`: (default false) if true, previews lock state changes without modifying Plex.
- `ClearPlexCollectionAssets` deletes all uploaded collection artwork (`posters`, `art`, `clearLogos`, `squareArt`) and `themes` from Plex's local `Uploads/` directories.
  - It also clears their active Plex metadata references and removes matching entries from `collections_shokorelay.cache`.
  - Requires `Advanced.PlexMetadataPath` (Plex Data Path) to be configured and accessible on disk.
  - `filter`: (optional) comma-separated Shoko or AniDB (`a`-prefixed) series IDs to target matching collections.
  - `libraryName`: (optional) restrict processing to a specific Plex library title.
  - `dryRun`: (default false) if true, previews asset and cache deletions without modifying disk, Plex, or `collections_shokorelay.cache`.
- `ApplyAudienceRatings` updates ratings for a comma-separated list of series IDs based on the configured source (AniDB/TMDB/AniList).
  - `dryRun`: (default false) if true, previews rating changes without modifying Plex.
- `SyncPlexImages` queries Plex for generated episode thumbnails and scans VFS/collection paths for all local images, uploading and marking them as preferred in Shoko.
  - The generated episode thumbnails will not be uploaded if `TmdbThumbnails` is enabled or a local thumbnail is present.
  - This includes season posters for default TMDB seasons as well as custom Shoko and alternate TMDB orderings.
- `RunPlexAutomationNow` triggers collection building, rating application, and image sync (if enabled) back-to-back for all series.

##### Notes:

- Each of the above (other than `RunPlexAutomationNow`) accepts an optional comma-separated `filter`.
  - The filter is comprised of Shoko or AniDB (prefixed with an 'a') series IDs.
- All operations respect the `Advanced.Parallelism` setting to prevent IO saturation.
- The scheduler is governed by `Automation.PlexAutomationFrequencyHours`.

---

### Plex: Webhook

```
POST /plex/webhook                                             -> PluginPlexWebhook
```

- `PluginPlexWebhook` handles Plex `media.scrobble`, `media.rate`, `media.stop`, and `media.pause` events.

##### Notes:

- Strict Validation:
  - Validates the `Server.uuid` against known servers to prevent leaks from shared libraries.
  - Distinguishes between the actual Admin account and managed users.
  - `Automation.UserMappings` allows managed and regular Plex users (Plex Home or shared server) to scrobble to specific Shoko users when `Sync Users` is set to `All` or `Mapped`.
- Success logs use the format: `user='Name', series='Title', episode='S01E01'`.
- Rating events update Shoko episode ratings via `IUserDataService.RateEpisode` (or remove them via `IUserDataService.UnrateEpisode` when cleared) if `Automation.ShokoSyncWatchedIncludeRatings` is enabled.
- Progress events (`media.stop` / `media.pause`) update the VideoUserData ProgressPosition via `IUserDataService.SaveVideoUserData`.
- When `Automation.ShokoSyncWatchedIgnoreRewatches` is enabled, `media.scrobble` events for episodes already marked watched in Shoko are ignored, preserving original `LastPlayedAt` watch dates.

---

## Shoko

Endpoints are managed by `ShokoController`

### Virtual File System (VFS)

```
GET    /vfs                                                      -> BuildVfs
       [?run={true|false}&clean={true|false}&filter={csv}&queue={true|false}]
GET    /vfs/audit?queue={true|false}                             -> AuditVfs

POST   /vfs/overrides                                            -> SaveVfsOverrides

GET    /vfs/tree?refresh={true|false}&summary={true|false}       -> GetVfsTree
GET    /vfs/tree/{seriesId}?root={name}                          -> GetVfsTreeSeries
```

- `BuildVfs` (all query parameters are optional).
  - `run`: (default false) set to true to execute the VFS construction.
  - `clean`: (default true) clear the existing root before building.
  - `filter`: (optional) comma-separated Shoko or AniDB (prefixed with an 'a') series IDs.
  - `queue`: (default false) when `run=true` and `queue=true`, enqueues the build in Shoko's queue and returns immediately.
- `AuditVfs` scans physical VFS directories against the database to find and remove orphaned folders and broken symlinks.
- `SaveVfsOverrides` accepts raw text for `anidb_vfs_overrides.csv`, rejecting syntax errors or dead characters on non-comment lines with `400 Bad Request` and returning warnings for AniDB IDs not yet in Shoko.
- `GetVfsTree` returns a hierarchical representation of the VFS structure by reading `vfs_blueprint.cache` in the plugin's `CachePath`.
  - This utilizes in-memory caching keyed to file modification time, blueprint version, and `Theme.mp3` cache version.
  - `refresh`: (default false) set to true to re-resolve series display titles from current provider settings and update the blueprint cache.
  - `summary`: (default false) set to true to omit nested `rootFiles` and `seasons` for rapid VFS Browser loading.
  - When `summary=false`, show-level local extra subfolders (such as `Scenes/` or `Shorts/`) are grouped into separate `isLocal` branches without `/metadata` links.
  - Each series includes a pre-resolved `theme` object (`hasTheme`, `slug`, `upgrade`, `state`, `tooltip`, `sourceDir`).
    - Each season includes pre-computed `displayName`, `isMovie`, `isLocal`, `metadataKey`, `metadataLabel`, and (for movies) `localSubfolders` fields.
  - When more than one root tab exists, a pre-merged virtual `All` tab is prepended.
  - Returns an `ETag` header and responds with `304 Not Modified` when `If-None-Match` matches (ignored when `refresh=true`).
- `GetVfsTreeSeries` returns the pre-serialized `rootFiles` and `seasons` payload for a single series ID (optionally scoped to `root`), used for lazy row expansion in the VFS Browser.

##### Notes:

- When `Automation.ScanOnVfsRefresh` is enabled, the controller schedules library scans for affected series automatically.
- When importing local metadata images, files named `Specials.<ext>` are renamed to `Season-Specials-Poster.<ext>` in the VFS.
- Any folder name listed in the `Folder Exclusions` setting (plus system folders like `!AnimeThemes`) is ignored during VFS generation.
  - If `PlexLocalExtras` is enabled, all folders and files matching Plex local extra formatting will be ignored as well.
  - If `IncludeStandardCredits` is disabled, standard AniDB `Credits` (OP/ED) episodes from your library are omitted from `Shorts/` unless remapped by an override or ordering.
- Overrides allow grouping multiple AniDB IDs under a single primary Shoko Series ID for Plex.
  - Secondary IDs must specify a `;S##` or `;S##E##` coordinate suffix when they do not share the same TMDB link as the primary.
  - Some examples include: `2369,4515;s0e101`, or open-ended ranges like `266;1187-*s34`, defaulting to `E1` when `E##` is omitted.
- `VfsWatcher` automatically triggers batch VFS builds when file events are detected.
- If `Advanced.DeferVfsCreationUntilFixup` is enabled, `VfsWatcher` postpones generating VFS links until the Plex Fixup Delay window settles.
  - This prevents Plex from potentially scanning intermediate states.
- Executing `BuildVfs` also generates or updates `vfs_blueprint.cache` in the plugin's `CachePath`.
- If `Advanced.DisableVfsGeneration` is enabled, the endpoints will act as if a dry-run is being performed.
  - This will simulate the build in memory to populate the caches and frontend UI without writing actual symlinks/directories to disk.
- If `Advanced.HardlinkedVfsPath` is configured, `!ShokoRelayVFS` and `!ShokoRelayMovieVFS` are written under the configured path instead of inside the managed folder.
  - The setting is a dictionary mapping Shoko managed folder names to custom output base paths (seeded with `"ManagedFolderName": ""` in `preferences.json` by default).
    - _Requires VFS generation to be using `HardLinks`, or `Automatic` on Windows._
- `Advanced.AnimeThemesRootPath` can be set to an absolute path when VFS generation uses hard links (`HardLinks`, or `Automatic` on Windows); otherwise, it acts as a per-root folder name.
  - When an absolute path is active, all themes are served from that single directory and `Advanced.AnimeThemesCrossRootMode` is bypassed (cross-volume links fall back to symbolic links).
- `Advanced.CollectionMetadataRootPath` can be set to either a per-root folder name or an absolute path in any VFS generation mode.
- `Advanced.AnimeThemesMp3Folders` is seeded with `[]` in `preferences.json` by default (leaving it empty scans all VFS-enabled managed folders).
  - It accepts folder paths, relative subfolders, or Shoko managed folder names/IDs to restrict scheduled `Theme.mp3` generation.
- `Advanced.SubtitleLanguageMappings` is seeded with `"OriginalTag": ""` in `preferences.json` by default.

---

### Shoko: Automation

```
GET    /shoko/purge-missing                                      -> PurgeMissingFiles          (for preview/testing)
       [?dryRun={true|false}&trashOnly={true|false}&threshold={int}&queue={true|false}]
POST   /shoko/purge-missing                                      -> PurgeMissingFiles
       [?dryRun={true|false}&trashOnly={true|false}&threshold={int}&queue={true|false}]

POST   /shoko/import                                             -> RunShokoImport

GET    /sync-watched                                             -> SyncPlexWatched            (for preview/testing)
       [?dryRun={true|false}&sinceHours={int}&ratings={true|false}&progress={true|false}&ignoreRewatches={true|false}&import={true|false}]
       [&bidirectional={true|false}&users={All|Admin|Mapped|None}&libraryName={name}&queue={true|false}]
POST   /sync-watched                                             -> SyncPlexWatched
       [?dryRun={true|false}&sinceHours={int}&ratings={true|false}&progress={true|false}&ignoreRewatches={true|false}&import={true|false}]
       [&bidirectional={true|false}&users={All|Admin|Mapped|None}&libraryName={name}&queue={true|false}]
```

- `PurgeMissingFiles` completely removes missing files from Shoko's DB and the AniDB MyList (physical files are never touched), or safely empties connected Plex library trash.
  - `dryRun`: (default true) set to false to actually remove records from Shoko/AniDB MyList and empty Plex trash.
  - `trashOnly`: (default false) set to true to bypass Shoko/AniDB MyList purging and only evaluate/empty Plex trash.
  - `threshold`: (optional) percentage threshold override (1-100) for Plex trash empty. Defaults to `Advanced.EmptyPlexTrashThreshold`.
- `RunShokoImport` triggers a scan of managed folders.
- `SyncPlexWatched` synchronizes watched state between Plex and Shoko (`Plex 🡺 Shoko`, `Plex 🡸 Shoko`, or `Plex ⇄ Shoko`).
  - `dryRun`: (default true) if true, skip database and Plex server writes.
  - `sinceHours`: (optional) limit processing to items viewed within this window.
  - `ratings`: (defaults to configuration) set to true/false to override the `Automation.ShokoSyncWatchedIncludeRatings` setting.
  - `progress`: (defaults to configuration) set to true/false to override the `Automation.ShokoSyncWatchedIncludeProgress` setting.
  - `ignoreRewatches`: (defaults to configuration) set to true/false to override the `Automation.ShokoSyncWatchedIgnoreRewatches` setting.
    - When enabled during a `Plex 🡺 Shoko` sync, unwatched Shoko episodes query Plex's `/status/sessions/history/all` endpoint.
    - This is done to use the earliest recorded `viewedAt` timestamp for `LastPlayedAt`.
  - `import`: (default false) Direction: true for `Plex 🡸 Shoko` (Import to Plex), false for `Plex 🡺 Shoko` (Sync to Shoko). Ignored when `bidirectional` is true.
  - `bidirectional`: (default false) set to true to synchronize in both directions sequentially (`Plex ⇄ Shoko`: `Plex 🡺 Shoko` followed by `Plex 🡸 Shoko`).
  - `users`: (defaults to configuration) restrict sync to specific user groups (`0: All`, `1: Admin`, `2: Mapped`, `3: None`).
  - `libraryName`: (optional) restrict processing to a specific Plex library name (e.g. `Anime`).
    - If the library does not use Shoko Relay and it is a `Plex 🡺 Shoko` sync, a fallback mode which matches physical filenames instead of GUIDs will be used.
  - Direction and exclusion settings are read from `AutomationConfig`.

##### Notes:

- The response for `PurgeMissingFiles` includes a `Processed` property containing the count of records removed.
- When syncing `Plex 🡸 Shoko` (`import=true`) with `Include Ratings` enabled, the Plex query includes both watched and unwatched items so ratings on already-watched episodes can also be updated.
  - This can be noticeably slower on large libraries than when ratings are disabled.
- Scheduled automations are anchored to UTC midnight using `Automation.UtcOffsetHours`.
- Plex Home user tokens are obtained transiently via Plex Home switching, and regular shared-server user tokens are read transiently from Plex.tv; neither is persisted.

---

### Shoko: Reports

```
GET   /reports/tags                                              -> GetTagReport
GET   /reports/credits?type={all|cast|crew|companies}            -> GetCreditReport
GET   /reports/links?includeEpisodes={true|false}                -> GetLinksReport
```

- `GetTagReport` generates an in-memory CSV report of all tags across Shoko series after applying the default tag overrides (`default_tag_overrides.csv`).
- `GetCreditReport` generates an in-memory CSV report of credits across Shoko series after applying the default credit overrides (`default_credit_overrides.csv`).
  - `type`: (default `all`) `all` follows the configured `CrewListings` and `CompanyListings` settings; `cast`, `crew`, and `companies` generate dedicated per-bucket reports ignoring those settings.
- `GetLinksReport` generates an in-memory CSV report listing every Shoko series using each source's default title.
  - Each series row includes the following data: `shokoId`, `anidbId`, `anidbTitle`, `tmdbId`, `tmdbTitle`, `anilistId`, `anilistTitle`.
  - `includeEpisodes`: (default `false`) set to `true` to include indented per-episode link and default title rows beneath each series entry.
    - Each episode row includes the following data: `epShokoId`, `anidbEpId`, `type`, `number`, `anidbEpTitle`, `tmdbEpId`, `tmdbEpTitle`, `anilistEpId`, `anilistEpTitle`.
  - The report is grouped into `Fully Linked`, `Missing TMDB Link`, `Missing AniList Link`, and `Has No Links` sections.

##### Notes:

- Each report is grouped by normalized key with merged variants appended after `;`.

---

### Shoko Extras

```
POST   /shoko/purge-relay-custom-images                          -> PurgeLocalImages
POST   /shoko/purge-all-custom-images                            -> PurgeAllLocalImages
```

- `PurgeLocalImages` removes and purges all custom user-submitted posters uploaded by Shoko Relay and Plex-generated episode screenshots from Shoko.
- `PurgeAllLocalImages` removes and purges all custom user-submitted posters and Plex-generated episode screenshots from Shoko.

##### Notes:

- `PurgeAllLocalImages` will be removed once Shoko's v3 API has similar functionality.

---

### Symlink Mapping

```
POST   /map-symlinks                                             -> ProcessSourceLinks
       [?mapFile={path}&purgeLinks={true|false}&queue={true|false}]
```

- `ProcessSourceLinks` manages relative symlinks from protected source folders to the library based on a text-based mapping file, or purges existing links.
  - `mapFile`: (required if not purging) path to the `.txt` file relative to the Import Root (e.g. `!Source/symlinks.txt`).
    - Enforces boundary validation and `.txt` extension checks to prevent directory traversal.
  - `purgeLinks`: (default false) set to true to recursively remove all symlinks and `_attach` folders in the import roots.

The mapping file uses a pipe-delimited (`|`) and semicolon-delimited (`;`) structure. While designed for multiple scripts, this plugin specifically extracts the source path, destination path, and tags.

`"original_path";comment;tag1,tag2|"symlink_path";comment;ext|title|subgroup|"audio_path";comment;lang;name`

##### Plugin Logic:

- Segment 1 (Source):
  - `Path`: Extracted from the first double-quoted string.
  - `Tags`: Extracted from the 3rd semicolon-separated group. Tags are split by commas and appended to the destination filename in brackets (e.g. `[tag1] [tag2]`).
- Segment 2 (Destination):
  - `Path`: Extracted from the second double-quoted string. Used as the base for the symlink and sidecar renaming.
- Segments 3+ (Optional):
  - Used by external scripts for title, subgroup, or external audio track info; ignored by this plugin.

##### Notes:

- If `purgeLinks` is `true`:
  - Explicitly excludes the configured VFS / AnimeThemes / Collection Metadata root folders and never deletes physical media files.
- If `purgeLinks` is `false` (default):
  - Source paths are resolved relative to the directory containing the mapping file.
  - Destination paths are resolved relative to the Import Root and validated against path traversal outside the root.
  - Sidecar Renaming: Sidecar files (any file starting with `{baseName}`) are linked and renamed by replacing the source base name with the tagged destination base name.
  - Attachment Handling: Source folders ending in `_attachments` (e.g. `Anime_attachments`) are created as physical `_attach` folders at the destination (e.g. `Anime_attach`).
    - Their contents (fonts) will be linked as individual relative file symlinks, allowing `purgeLinks` to remove them without touching the originals.
  - Relative Pathing: Links are created with relative targets and remain valid as long as the relative depth between the source and destination remains consistent.
  - Bookkeeping: Lines that are successfully processed are automatically prefixed with `#` to prevent redundant processing in future runs.

---

## AnimeThemes

Endpoints managed by `AnimeThemesController`

---

### VFS & Mapping

```
GET    /animethemes/vfs/build?filter={csv}&queue={true|false}    -> AnimeThemesVfsBuild
GET    /animethemes/vfs/map                                      -> AnimeThemesVfsMap
       [?path={filename}&save={true|false}&anidbId={int}&queue={true|false}]
POST   /animethemes/vfs/import                                   -> ImportAnimeThemesMapping
```

- `AnimeThemesVfsBuild` applies the mapping to VFS `Shorts` folders and updates theme entries directly in `vfs_blueprint.cache` (paired with `anidb_animethemes_xrefs.csv` for metadata).
  - `filter`: (optional) comma-separated Shoko or AniDB (prefixed with an 'a') series IDs.
  - Honours `Advanced.AnimeThemesCrossRootMode` (`Disabled`, `HardlinkOrCopy`, `Move`) to transfer missing `.webm` files across VFS-enabled managed folders before linking.
    - This records cross-root transfer counts and details in `at-vfs-build.report` too.
- `AnimeThemesVfsMap` generates the mapping CSV, tests a single filename mapping, or updates/populates mapping fields in the CSV without re-downloading the video.
  - `path`: (optional) provide a filename or relative path to preview its mapping result, or update it.
  - `save`: (default false) set to true to update or save the resolved metadata fields into `anidb_animethemes_xrefs.csv` and refresh its VFS link.
  - `anidbId`: (optional) manually override or provide the AniDB ID when saving.
  - `queue`: (default false) only applies when `path` is omitted; enqueues the full mapping build in Shoko's queue and returns immediately.
  - The filename generation respects the `Advanced.AnimeThemesAppendTags` setting.
- `ImportAnimeThemesMapping` downloads the curated mapping CSV (`anidb_animethemes_xrefs.csv`) from GitHub.
  - This overwrites the local file in the plugin's configuration directory, invalidates the player cache, and returns the imported entry `count`.

---

### WebM (Player Support & Download)

```
GET    /animethemes/webm/tree                                    -> AnimeThemesWebmTree
       [?refresh={true|false}&summary={true|false}]
GET    /animethemes/webm/stream?path={path}                      -> AnimeThemesWebmStream
HEAD   /animethemes/webm/stream?path={path}                      -> AnimeThemesWebmStream
GET    /animethemes/webm/favourites                              -> GetAnimeThemesFavourites
POST   /animethemes/webm/favourites                              -> UpdateAnimeThemesFavourite
POST   /animethemes/webm/download                                -> DownloadAnimeThemesWebm
       [?name={string}&year={int}&season={string}&recent={int}&force={true|false}&destination={path}&queue={true|false}]
```

- `AnimeThemesWebmTree` returns the pre-sorted, pre-indexed hierarchical tree (`items`), inlined `favourites`, and the configured `playbackMode`.
  - Each item includes `tags`, `folderSegments`, `folderOrder`, `path`, and `videoId` (text search indexing is computed lazily on the client to shrink payload size).
  - `summary`: (default false) set to true to return only compact top-level `groups`, `folderRoots`, `totalCount`, `favourites`, and `playbackMode` for instant initial Player paint.
  - `refresh`: (default false) set to true to force an immediate rebuild of cached items and unmapped local `.webm` files.
  - Derives placed items by joining `vfs_blueprint.cache` with `anidb_animethemes_xrefs.csv` (invalidating automatically when either changes).
    - This also caches pre-serialized JSON and in-memory favourites to avoid redundant disk I/O and allocation overhead.
  - Differentiates deterministically between TV and Movie VFS structures.
  - When `Advanced.RequireAuth` is set to `Allow Player Access`, this unauthenticated response includes full server filesystem paths (`path`) for streaming.
  - Returns an `ETag` header and responds with `304 Not Modified` when `If-None-Match` matches (ignored when `refresh=true`).
- `AnimeThemesWebmStream` supports HTTP range requests for seekable browser playback.
  - Enforces `.webm` extension validation to prevent arbitrary file streaming.
- `GetAnimeThemesFavourites` returns a list of `videoId` favourites from `favs_animethemes.csv` in the plugin's configuration directory.
- `UpdateAnimeThemesFavourite` toggles a `videoId` in the favourites list using a raw integer body.
- `DownloadAnimeThemesWebm` fetches WebM files from the AnimeThemes API and organizes them by Year/Season inside the configured `!AnimeThemes` folder.
  - Supports downloading by `name` (capped at 10 downloaded themes), `year`/`season` (including `season=current`), or `recent` (`1`–`100` most recently added videos on AnimeThemes sorted by `CREATED_AT_DESC`).
  - `recent` cannot be combined with `name`, `year`, or `season`.
  - At least one filter (`name`, `year`, `season`, or `recent`) is required to prevent accidentally downloading the entire database.
  - If a `season` is provided without a `year`, it automatically defaults to the current year.
  - `force`: (default false) set to true to overwrite existing `.webm` files.
  - `destination`: (optional) absolute path to a specific managed folder to force downloads into.
  - Files from before the year 2000 will be sorted by Decade/Season.
  - Automatically appends mapping entries for newly downloaded themes to the mapping CSV (`anidb_animethemes_xrefs.csv`).

---

### MP3

```
GET    /animethemes/mp3                                          -> AnimeThemesMp3
       [?path={path}&slug={slug}&offset={int}&batch={true|false}&force={true|false}&seasonal={true|false}&recent={int}&queue={true|false}&seriesId={int}]
GET    /animethemes/mp3/cache                                    -> GetAnimeThemesMp3Cache
GET    /animethemes/mp3/audit?queue={true|false}                 -> AuditAnimeThemesMp3
GET    /animethemes/mp3/stream?path={path}                       -> AnimeThemesMp3Stream
HEAD   /animethemes/mp3/stream?path={path}                       -> AnimeThemesMp3Stream
GET    /animethemes/mp3/random?refresh={true|false}              -> AnimeThemesMp3Random
```

- `AnimeThemesMp3` generates or batches `Theme.mp3` files using parallelism.
  - `path`: (optional when `batch=true`) relative or absolute Shoko/Plex path (empty runs across all qualifying VFS-enabled import roots).
  - `slug`: (optional) specific theme identifier (e.g. `OP1`).
  - `offset`: (default 0) selection index when multiple themes match.
  - `batch`: (default false) set to true to recursively process subfolders.
  - `force`: (default false) set to true to overwrite existing `Theme.mp3` files.
  - `seasonal`: (default false) if `batch=true`, filter processing to anime which started airing in the current season (with a one-month early buffer).
  - `recent`: (optional) if `batch=true`, limit processing to the N most recently imported Shoko series (1–1000, ordered by `LocalID` descending).
  - `queue`: (default false) enqueues batch runs (`AtMp3BatchJob`) or single-series VFS Browser runs (`AtMp3SingleJob`, with optional `seriesId` blueprint refresh) in Shoko's queue and returns immediately.
  - Response payloads use camelCase properties; skipped items include a normalized `skipReason` code (`exists`, `not-found`, `seasonal`, or `duplicate`).
- `GetAnimeThemesMp3Cache` returns the dictionary of cached `Theme.mp3` folder paths mapped to their respective theme slugs.
- `AuditAnimeThemesMp3` audits existing non-OP `Theme.mp3` files to check if an OP is available on AnimeThemes. It also repairs missing local cache slugs via ID3 tags.
- `AnimeThemesMp3Stream` embeds ID3v2 tags in response headers.
  - Headers: `X-Theme-Title`, `X-Theme-Slug`, `X-Theme-Artist`, `X-Theme-Album` (URI-encoded).
  - `X-Theme-Slug` is pre-shortened (`Opening` → `OP`, `Ending` → `ED`) while preserving variant suffixes.
- `AnimeThemesMp3Random` uses a startup cache persisted in `mp3_animethemes.cache` in the plugin's `CachePath`.
  - `refresh`: (default false) set to true to force a re-scan of managed roots for existing themes.

##### Notes:

- All paths may be Plex or Shoko relative; the controller translates them via `Advanced.PathMappings`.
- Mapping de-duplication logic:
  - BD Prioritization: If metadata for multiple video files results in the same filename, BD (Blu-ray) sources are prioritized.
    - If a BD source is available, all non-BD sources (TV, Web, etc.) for that specific filename are skipped.
  - Numbering: If multiple sources of the same priority (e.g. multiple BDs or multiple TV rips) result in the same filename, they are de-duplicated by appending ` (2)`, ` (3)`, etc.
  - Overrides: Themes originating from secondary series in an override group receive a prefix (e.g. `P2 ❯ `, `P3 ❯ `) to distinguish them from the primary series themes.
