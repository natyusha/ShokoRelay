<!-- prettier-ignore-start -->

![Shoko Relay Logo](https://raw.githubusercontent.com/natyusha/ShokoRelay/master/Assets/shoko-relay-logo-small.png "Shoko Relay")  
[![Discord](https://img.shields.io/discord/96234011612958720?logo=discord&logoColor=fff&label=Discord&color=5865F2 "Shoko Discord")](https://discord.gg/shokoanime)
[![Shoko Docs](https://img.shields.io/badge/VitePress-Shoko_Docs-4E7CF5?logo=vitepress&logoColor=fff)](https://docs.shokoanime.com/)
[![GitHub Latest](https://img.shields.io/github/v/tag/natyusha/ShokoRelay?label=Latest&logo=github&logoColor=fff)](https://github.com/natyusha/ShokoRelay/releases/latest)
-

<!-- prettier-ignore-end -->

This is a plugin for [Shoko](https://shokoanime.com/) that acts as a [Custom Metadata Provider](https://forums.plex.tv/t/announcement-custom-metadata-providers/934384) for Plex. It is a successor to the [ShokoRelay.bundle](https://github.com/natyusha/ShokoRelay.bundle) legacy agent/scanner and mirrors all of its functionality (including the automation scripts). Scanning is much faster and there are many new features included as well. Just like the old bundle, this is intended to work with series of all types within a single "TV Shows" library, but separate movie library support is included as well. All you need to get started is a populated [Shoko Server](https://shokoanime.com/downloads/shoko-server) (_version 6.0 or newer_) and [Plex Media Server](https://www.plex.tv/media-server-downloads/).

Due to the lack of a custom scanner, this plugin leverages a VFS (Virtual File System) to ensure that varied folder structures are supported. This means that your anime can be organized with whatever file or folder structure you want. There is one caveat, though. A folder cannot contain more than one AniDB series at a time if you want it to fully support every single type of [local media asset](https://support.plex.tv/articles/200220717-local-media-assets-tv-shows/) (posters, theme songs, etc.). The VFS will be automatically updated when any file changes are detected by Shoko.

## Installation

### Shoko

> [!WARNING]
> The VFS is created inside each of Shoko's managed folders (that aren't marked exclusively as a "Source") under a subfolder named `!ShokoRelayVFS`.
> While Shoko Relay includes an internal ignore rule to block scans of VFS folders during manual and scheduled imports, **Shoko's live file watcher ("Watch For New Files") bypasses plugin ignore rules entirely**.
> To stop Shoko Server from scanning the generated links and spawning duplicate file entries, it is highly recommended to add a manual exclusion as a safety net.
> This covers cases where Shoko Relay isn't loaded or a managed "Destination" folder has "Watch for New Files" enabled.
>
> To achieve this, navigate to Shoko's installation directory and add the following regex entry to `settings-server.json` under `Exclude`:
>
> ```json
> "Exclude": [
>   "[\\\\\\/]!ShokoRelayVFS[\\\\\\/]"
> ],
> ```

Installation can be completed via Shoko's WebUI (Recommended) or Manually. Both methods will be detailed below:

- ##### WebUI (Recommended)
  - Open Shoko's WebUI and navigate to: **Settings > Plugin Management > Repositories**
  - Click **Add Repository** and configure the following:
    - Name: `Shoko Relay`
    - Manifest URL: `https://raw.githubusercontent.com/natyusha/ShokoRelay/master/manifest.json`
  - Go to **Settings > Plugin Management > Browse** and find "Shoko Relay"
  - Click **Install**
- ##### Manual
  - Navigate to Shoko Server's `plugins` directory and create a new subfolder called `ShokoRelay`
  - Extract [the latest release](https://github.com/natyusha/ShokoRelay/releases/latest) into the `plugins/ShokoRelay` directory
  - It may be necessary to create the `plugins` (all lowercase) folder in Shoko's root first
- Restart Shoko Server after finishing either of the above installation methods

#### Setup

- Once the server has loaded, navigate to **Settings** in Shoko's WebUI and click the "Dashboard" button under **Plugins > Shoko Relay**
  - Shoko Relay's dashboard is also available at the following URL: `http(s)://{ShokoHost}:{ShokoPort}/api/plugin/ShokoRelay/dashboard`
- If you plan to rely on Plex's built-in automatic and partial scans instead of **Force Partial Scans**, enable **Provider Settings > Advanced > Defer VFS Creation** before generating the VFS
- ##### Mandatory:
  - Click the **Generate VFS** button in the "Shoko: VFS" section to initialize your collection
    - First-time generation may take several minutes to complete with a large library
  - A report of the run will be written to `reports/shoko-vfs-build.report` inside the plugin's cache directory
    - You can download the report via the dashboard's "Task Reports" section or a toast that will appear on task completion
  - Automatic VFS updates run in the background and everything that triggers them is documented under [VFS Updates](#vfs-updates)
- ##### Recommended:
  - Link the plugin to your Plex account via the **Start Plex Auth** button in the "Plex Authentication" panel
    - Once clicked, it will change to a **Login** link which will redirect you to `app.plex.tv/auth`
    - From there you can log in to Plex as normal using your credentials and then close the tab
    - This will enable: Auto Scanning, Scrobbling (via sync or webhook) and enhanced collection/ratings support
    - Separate Plex accounts and servers are also supported; click the **Plex Accounts** icon once linked to add them
      - The icon is located to the left of the Plex Web button at the top right of the dashboard's "Plex Authentication" panel
  - Configure the **Sync Users** under the **Quick Actions > Watch Sync Menu** (Sync Watched States Menu) to enable webhooks and syncing ([more info](#shoko-actions))
    - Note that watched state syncing only works with libraries configured to use the Shoko Relay metadata provider (unless the **Temporary Library Filter** is configured)
    - The other settings in the watched sync menu can also be configured now as desired
- There are additional options available in the "Provider Settings" panel which also contains a **Help** button in the top right
  - Once clicked, the help button opens a modal containing more information about some of the more complex options

> [!TIP]
> When using symlinks (**VFS Generation Mode** set to **Symbolic Links**, or when **Automatic** falls back to symlinks on Windows), Windows requires **Developer Mode** (or running Shoko Server as Administrator) to create them. See [Microsoft's Settings for developers](https://learn.microsoft.com/en-us/windows/advanced-settings/developer-mode) page for more details.
>
> Over an SMB share, symlinks may also be hidden depending on the [Samba Configuration](https://www.samba.org/samba/docs/current/man-html/smb.conf.5.html). An example entry for `smb.conf` that may help to mitigate this is listed below:
>
> ```ini
> [global]
>     follow symlinks = yes
> ```

<details>
<summary><b>Recommended Shoko Server Configuration</b></summary><br />

Enable the following options in Shoko to ensure that Plex has at least one source of metadata for everything:

- **Settings > AniDB > Download Options**
  - [x] Creator Images
- **Settings > Metadata**
  - **Source Defaults** (can also be set under "Use Own Image Options" per source)
    - [x] Download Backdrops
    - [x] Download Posters
    - [x] Download Logos
    - [x] Download Staff Images
    - [x] Download Studio Images
  - **TMDB**
    - **Providers**
      - [x] Series
      - [x] Seasons
      - [x] Episodes
      - [x] Movies
      - [x] Creators
      - [x] Studios
      - [x] Networks
    - Auto-Linker: TMDB
    - [x] Auto Link
    - [x] Auto Link Restricted
    - **TMDB Settings**
      - [x] Auto Download Alternate Ordering
      - [x] Download Cast and Crew
      - [x] Download Networks
  - **AniList** (If Installed)
    - **Providers**
      - [x] Series
      - [x] Seasons
      - [x] Episodes
      - [x] Creators
      - [x] Studios
    - Auto-Linker: AniList
    - [x] Auto Link
    - [x] Auto Link Restricted
    - **AniList Settings**
      - [x] Download Cast and Crew
- **Settings > Collection**
  - **Language Options**
    - It is recommended to use AniDB as the top priority for all language options with other providers as a fallback
  - **Relation Options**
    - [x] Auto Group Series
    - [x] Determine Main Series Using Relation Weighing

</details>

### Plex

#### Metadata Agent

- Navigate to **Settings > Metadata Agents**
- Click **Add Provider** in the Metadata Providers header and supply the following URL:
  - `http(s)://{ShokoHost}:{ShokoPort}/api/plugin/ShokoRelay`
  - This can be quickly copied from the **Provider Links** modal by clicking the link button (to the left of the settings help) at the top right of the dashboard's "Provider Settings" panel
- Click **Add Agent** in the Metadata Agents header, name it `Shoko Relay` and select it as the primary provider
- Optional: Under **additional providers**, select **Plex NFO Series**, then click the **+**
- Under **additional providers**, select **Plex Local Media**, then click the **+**
- Ensure that the additional provider(s) are above the **Shoko Relay** primary entry and **Save**
- Recommended: In Plex under **Settings > Library**, disable **Empty trash automatically after every scan**
  - This prevents Plex from deleting items if a drive or network share temporarily disconnects or while VFS links are being regenerated
  - Shoko Relay already empties the trash safely using the configured **Empty Plex Trash Threshold** whenever the Plex automation runs

#### Library

> [!TIP]
> If you previously used the legacy `ShokoRelay.bundle`, you can convert your existing libraries to the new agent to maintain watched states, loudness analysis, and video preview thumbnails.
> Files that end up with different episode assignments will _not_ migrate cleanly and must be cleaned up manually (this is guaranteed for "Other" type episodes that were in `Season -4`).\
> _See the **Legacy Library Conversion** section below for step-by-step instructions._

- The standard Shoko Relay agent setup requires a "TV Shows" type library to be created (or an existing one to be used)
- Under **Add Folders**, be sure to only enter the path to `!ShokoRelayVFS` as the directory
- Under **Advanced**, simply change the Scanner of the library to **Plex TV Series** and the Agent to **Shoko Relay**
  - You can override Provider Settings on a per-library basis by adding an additional Metadata Provider with `/options/` appended
    - The aforementioned **Provider Links** modal allows copying links which show the full format
    - The format is also described in [CONTROLLER.md/Metadata Provider](./Docs/CONTROLLER.md#metadata-provider)
    - _When adding multiple `/options/` providers in Plex, include `CustomName=<name>` in the options so each provider gets a unique identifier (defaults to `options`)_
    - _Overrides apply to live metadata requests as well as per-library Collection Generation and Critic Rating tasks (once Plex has queried the `/options/` provider at least once)_
- Additionally, it is highly recommended to set the following Advanced settings:
  - [x] Use season titles
  - [x] Use local assets
  - Collections: **Hide items which are in collections**
  - Seasons: **Hide for single-season series**

Once all of the desired libraries have been created, return to the Shoko Relay dashboard and click the **Refresh Plex Libraries** (**⟳**) button in the "Plex Authentication" panel. This ensures that said libraries are all discovered before running **Watch Sync** or Plex automations.

<details>
<summary><b>Legacy Library Conversion</b></summary><br />

> #### ⚠️ Warning
>
> Before making any changes to your legacy Plex libraries, make sure your watched states are backed up to Shoko:
>
> 1. Link your Plex account via **Start Plex Auth** (if not already linked), open **Quick Actions > Watch Sync Menu**, and set **Sync Direction** to **Plex 🡺 Shoko**.
> 2. Configure **Sync Users** (plus **User Mappings** if applicable) and **Include Ratings** / **Include Progress** / **Ignore Rewatches** as needed ([more info](#shoko-actions)).
> 3. Enter the legacy library's exact name into **Temporary Library Filter** and click **Dry Run** to verify the matches look right.
> 4. Once confirmed, re-open the **Watch Sync Menu** and click **Start Sync** to import your watched history via filename matching.
>
> While the conversion steps below are confirmed to work, several users have run into a Plex UI issue where the agent cannot be changed on a legacy library (the exact cause is unknown). If you encounter this problem, it is much faster to create a new Shoko Relay library instead of troubleshooting it. Once the new library is scanned, open the **Watch Sync Menu**, clear **Temporary Library Filter**, and set **Sync Direction** to **Plex 🡸 Shoko** to restore your backed-up watched states.

> #### ❗ Important
>
> These conversion steps **will not work** unless **Empty trash automatically after every scan** is disabled in Plex under **Settings > Library** (otherwise Plex will purge the items before the VFS links are recreated).

Due to the VFS only containing links to your media, any mismatched negative-season entries (such as `Season -4` / `Other` or other non-standard types) can be cleaned up directly in Plex without touching your source files:

1. Ensure **Empty trash automatically after every scan** is disabled in Plex under **Settings > Library**
2. Complete the library setup steps above using your original `ShokoRelay.bundle` library as the base
3. Wait for the initial library scan to finish, then run **Refresh All Metadata** on the converted library
4. Once complete, open the library's **Library** tab in Plex and change the view filter at the top from **TV Shows** to **Seasons**
5. Change the sort order from **By Show** to **By Season** so all remaining negative seasons (e.g. `Season -4`, `Other`, `Season -1`, etc.) are grouped together
6. Multi-select the negative seasons using `Shift+Click`, open the `...` menu, and click **Delete**
   - _This requires **Allow media deletion** to be enabled in Plex under **Settings > Library** and only deletes the VFS links, leaving your physical files untouched_
7. In Plex under **Settings > Troubleshooting**, run **Clean Bundles** and **Optimize Database**
8. Return to the Shoko Relay dashboard and click **Shoko: VFS > Generate** to recreate the deleted VFS links
9. Run **Scan Library Files** for the relevant libraries in Plex to re-import the decoupled entries

</details>

<details>
<summary><b>Legacy Agent Cleanup</b></summary><br />

Once you are happy with your new libraries, you can safely delete all of the old data left behind from any anime-related legacy agents you may have used. To do so, simply navigate to your [Plex Media Server data directory](https://support.plex.tv/articles/202915258-where-is-the-plex-media-server-data-directory-located/) and search for the full agent name. You can then delete all of the files and folders found that match the search result. Some example search terms are listed below:

```text
com.plexapp.agents.hama
com.plexapp.agents.shoko
com.plexapp.agents.shokorelay
```

</details>

## Automation Controls

### Force Partial Scans

- When **Force Partial Scans** is enabled, Plex's HTTP API will be used to scan folders modified by the VFS watcher
- On certain setups, this is much more reliable than Plex's default "Scan my library automatically" or "Run a partial scan when changes are detected" implementation
- _Requires Plex authentication **and** should not be used if Plex's auto scanning is enabled_

### Auto Scrobble

- When **Auto Scrobble** is enabled, Plex's [webhook](https://support.plex.tv/articles/115002267687-webhooks/) will be used to forward scrobble events to Shoko
- This can be enabled in the Plex Web/Desktop App under **Settings > Webhooks**
  - Click **Add Webhook** and enter: `http(s)://{ShokoHost}:{ShokoPort}/api/plugin/ShokoRelay/plex/webhook`
  - This can be quickly copied from the **Provider Links** modal by clicking the link button (to the left of the settings help) at the top right of the dashboard's **Provider Settings**
  - Click **Save Changes** to complete the process
- The webhook respects the **Include Ratings**, **Include Progress**, **Ignore Rewatches**, and **Sync Users** settings in the **Sync Watched States Menu**
  - When **Ignore Rewatches** is enabled, `media.scrobble` webhooks are skipped for episodes already marked watched in Shoko so original watch dates are not overwritten
  - **Sync Users** defaults to "None" and must be configured before the webhook will function
  - For clarity, "All" users means both the admin and all users configured under **User Mappings**
- Managed and regular Plex users must be added to **User Mappings** if you wish them to be included (available in the "Watch Sync Menu")
  - **User Mappings** allows scrobbling to specific Shoko users when **Sync Users** is set to **All** or **Mapped**
- _Requires Plex authentication **and** a Plex Pass subscription_

### Scheduling

- **UTC Offset**: An input which controls the starting time in UTC for scheduled tasks
- **Plex Int.**: An input which will schedule [Generate Collections](#collection-generation), [Apply Critic Ratings](#critic-rating-application), and [Sync Plex Images](#plex-image-sync) every `N` hours
  - These tasks will run on individual series automatically when new episodes are added regardless of the configured interval
  - An interval of 24 hours or above is recommended as Shoko rarely updates this information for old series
  - This will also safely empty any trash in the managed Plex libraries if **Empty Plex Trash Threshold** is configured
  - _Requires Plex authentication_
- **Sync Int.**: An input which will schedule watched state syncing from Plex to Shoko every `N` hours
  - This includes ratings (votes) and progress if **Include Ratings** or **Include Progress** are enabled respectively in the **Quick Actions > Watch Sync Menu** (Sync Watched States Menu)
    - The scheduled sync runs from Plex to Shoko while manual syncs support watched states, ratings, and playback progress in either direction
  - To speed up the process, the scheduled watched sync only considers things watched during the scheduled interval +1 hour
    - A full sync may need to be run if Shoko or Plex downtime exceeds the considered time period
  - _Requires Plex authentication_
- **Import Int.**: An input which will schedule Shoko to import new or unrecognized files every `N` hours
  - Make sure **Settings > Scheduled Actions > Download Missing Linked Metadata** has no triggers (manual only) if you use this
- The scheduled tasks above can be disabled by setting their configured interval to `0`.
  - If triggers are added or modified directly in Shoko's **Settings > Scheduled Actions**, Shoko Relay treats that action's schedule as trumped, which will highlight and disable it
  - The trumped actions (which can only apply to `Plex Int.`, `Sync Int.`, or `Import Int.`) will remain that way until the action is set back to **Manual Only** (no triggers) in Shoko's WebUI.

#### Run Plex Automation Now

The button in the top right of the "Automation Controls" panel will run all three Plex automations sequentially without waiting for the scheduled interval.

## Quick Actions

> [!TIP]
> Clicking the magic wand icon next to **Quick Actions** toggles Dry Run mode (fading out when active) for **Generate Collections**, **Apply Critic Ratings**, and **Purge Missing**.

### Collection Generation

- While Plex's Provider Framework assigns items to collections, it does not set their summaries or apply custom sort titles/artwork
  - This enhanced metadata must be injected manually via Plex's HTTP API instead
- Click the **Generate Collections** button in the "Quick Actions" section of the dashboard to start this process
- If **Provider Settings > Advanced > Plex Data Path** is configured, this action will also clean up old collection images and themes
- Collection `title`, `titleSort`, `summary`, `contentRating`, and `theme` fields are left unlocked, and any fields locked manually in Plex are skipped so your custom overrides are preserved
  - Collections whose fields were locked by earlier versions of Shoko Relay or other tools can be unlocked via `POST /api/plugin/ShokoRelay/plex/collections/locks` (under **Shoko Relay V1/Plex** in Swagger)
- Manually configured Shoko group descriptions are used as the collection's summary when set, with a fallback to the primary series description (using the configured **Description Language**)
- Collection content ratings default to the highest (most restrictive) content rating across the collection's contained series unless overridden by `<mpaa>` in a collection `.nfo`
- Collection sort titles append the primary series' alternate title when the collection is inheriting its name from the primary series to make it more easily searchable in Plex
  - Configuring a sort title for a group in Shoko will override this behaviour and apply it as configured
- Any collections matching keywords defined under **Provider Settings > Advanced > Collection Exclusions** will be ignored and protected from removal or item unassignment
- _Requires Plex authentication_

As a bonus, this supports using preferred images configured on the Shoko group (or falling back to the primary series images if configured under **Collection Images**) as the collection images. Custom local artwork, theme songs (`.mp3`), and `.nfo` metadata placed in the configured **Collection Metadata Path** (default `!CollectionMetadata`, supporting a per-root folder name or an absolute path) always apply when present, named after the Shoko group name (or `c{GroupID}` / bare ID when unambiguous; prefix with `c` when a group is named purely numerically like `86`) or smart collection title. Removing a previously applied `.mp3` from `!CollectionMetadata` clears the collection theme in Plex before evaluating fallbacks. When **Collection Theme Music** is enabled, collections without a local theme in `!CollectionMetadata` fall back to the primary series' local `Theme.mp3` and then to its **Plex Theme Music** URL (`tvthemes.plexapp.com`, when enabled and available). Empty collections (excluding smart collections) will also be removed automatically during collection generation.

Applying a hyphenated suffix to artwork or theme files allows additional assets to be set, and a `<collection>` `.nfo` file can override `<title>`, `<plot>`, and `<mpaa>` (requiring at least one field). Examples for a group named "Zanarkand" in Shoko:

- `Zanarkand.jpg` (or `Zanarkand-poster.jpg`)
- `Zanarkand-logo.png`
- `Zanarkand-square.jpg`
- `Zanarkand-background.jpg`
- `Zanarkand.mp3` (or `Zanarkand-theme.mp3`)
- `Zanarkand.nfo`

<details>
<summary><b>Example Collection .NFO</b></summary><br />

```xml
<?xml version="1.0" encoding="UTF-8" standalone="yes" ?>
<collection>
  <title>The Collection Title</title>
  <plot>A description of the collection.</plot>
  <mpaa>TV-14</mpaa>
</collection>
```

</details>

### Critic Rating Application

- The Provider Framework fully supports TMDB ratings but there is no support for custom rating sources like AniDB
- To mitigate this, the **Apply Critic Ratings** button in the "Quick Actions" section of the dashboard is available
  - This will add generic ratings to every series/episode (when available) in Plex which are what is used when sorting by "Critic Rating" in the UI
- The rating source for this can be configured (or disabled) under **Critic Rating Mode** in the Provider Settings (AniDB, TMDB, or AniList)
- _Requires Plex authentication_

### Plex Image Sync

- An optional Plex automation which syncs the following types of local metadata images back to Shoko and marks them as preferred:
  - Collection Posters in the configured **Collection Metadata Path**
  - Local posters from the VFS Root of a series (`poster.ext`, `folder.ext` or `show.ext`)
  - Local season posters from the VFS Root of a series (`Season##.ext` or `Season-Specials-Poster.ext`) for default TMDB seasons as well as custom Shoko and alternate TMDB orderings
  - Local backdrops from the VFS Root of a series (`art.ext`, `backdrop.ext`, `background.ext` or `fanart.ext`)
  - Local logos from the VFS Root of a series (`clearlogo.ext` or `logo.ext`)
  - Local episode thumbnails from the VFS Root of a series (with the same base filename as the corresponding episode)
  - Plex's auto-generated episode thumbnails (skipped if "TMDB Thumbnails" is enabled or a local thumbnail is present)
- This allows Shoko and Plex to share the same local image metadata with a single source of truth
- This will not run during the Plex Metadata Fixup or scheduled Plex Automation Interval unless **Provider Settings > Advanced > Plex Image Sync** is enabled
- _Requires Plex authentication_

### Shoko Actions

- **Run Import**: A button which will make Shoko rescan all managed folders for new or unrecognized files
- **Watch Sync Menu**: A button which opens a modal (Sync Watched States Menu) allowing for watched state syncing (`Plex 🡺 Shoko`, `Plex 🡸 Shoko`, or `Plex ⇄ Shoko`)
  - When **Ignore Rewatches** is enabled, `Plex 🡺 Shoko` syncs resolve the earliest recorded Plex play timestamp from `/status/sessions/history/all`
    - This applies to unwatched Shoko episodes and also causes `media.scrobble` webhooks to ignore episodes already watched in Shoko
  - There is also a **User Mappings** section available in the modal itself, showing per-Shoko-user inputs and a **Detect Plex Users** picker
    - This includes a raw-string toggle for `ShokoUser,PlexUser1;PIN,PlexUser2|ShokoUser2,PlexUser3` formatting
    - The only time a PIN is needed is when a Plex home user has one set. Shared accounts do not require one.
  - When syncing `Plex 🡺 Shoko`, the **Temporary Library Filter** can also be used to import watched states from non-Shoko Relay libraries via physical filename matching
  - When syncing `Plex 🡸 Shoko` with **Include Ratings** enabled, both watched and unwatched Plex items are queried so ratings on already-watched episodes can also be updated
    - This makes `Plex 🡸 Shoko` syncs significantly slower on large libraries
  - _Requires Plex authentication_
- **Purge Missing**: A button which will remove files that are no longer present from Shoko
  - If **Empty Plex Trash Threshold** is configured under **Provider Settings > Advanced**, this will safely empty the trash for your Plex libraries
  - Unlike the "Remove Missing Files" action in Shoko's WebUI, this will remove all traces of the files from the Shoko DB
  - This will also remove files that are in folders which the plugin has told Shoko to ignore
  - Entries will also trigger Shoko's configured **AniDB > MyList Options > Delete Action** when removed

## AnimeThemes Integration

Shoko Relay includes full [AnimeThemes](https://animethemes.moe/) integration. This allows those who are fans of anime openings and endings to have automatic OP/ED metadata for the majority of their collection.

### Themes as Video Extras

The plugin will look for '.webm' theme files in a folder called `!AnimeThemes` which is located in the root of your anime library (this works for any "destination" type folder managed by Shoko). The base folder name can be configured under **AnimeThemes Path** and if VFS Generation Mode is set to use hard links it can be an absolute path instead. These files must have the same name as they do on the AnimeThemes website and then a mapping must be generated for them, in what is essentially a 3-step process. Simply navigate to the "AnimeThemes: VFS" section of the dashboard page to get started.

1. Download anime theme videos and place them in the `!AnimeThemes` folder
   - There is a torrent available with 19,000+ themes and a button on the dashboard for downloading themes that aren't in said torrent
   - The button opens the "AnimeThemes Downloader" modal, which allows themes to be downloaded by recently added, the current season, or via name filter (up to 10 themes)
   - An endpoint (`/animethemes/webm/download`) is also available for scripted or expanded downloads
2. Generate a mapping for the videos by clicking the **Build Mapping File** button:
   - If you have the torrent, click the **Import Curated Mapping File** button to download the [current torrent mapping](https://raw.githubusercontent.com/natyusha/ShokoRelay/master/Data/anidb_animethemes_xrefs.csv)
     - This will overwrite any existing mappings if they exist
   - Mapping the torrent takes ~8 hours (due to rate limits) and generated mappings will be appended to it
3. Apply the mapping to the VFS by clicking the **Generate** button
   - The themes will be placed in the "Shorts" folder of their respective series

> [!TIP]
> By default, the plugin appends metadata attributes to the filename, such as `[SPOIL, SUBS]`. If you prefer a cleaner look, you can disable this by unchecking **Provider Settings > Advanced > Append AnimeThemes Tags** in the dashboard's Provider Settings. Note that a fresh "Generate" run is required to rename existing links after changing this setting.
> If you only want themes from AnimeThemes and want to exclude standard OP/ED (`Credits`) files already in your Shoko library, you can also uncheck **Provider Settings > Advanced > Include Standard OP/ED**.

### Themes as Series BGM

There is also support for generating `Theme.mp3` files as local metadata. This will add them to the VFS automatically and can be run for either a single series or as a batch operation. This process requires Shoko Relay to have access to [FFmpeg/FFprobe](https://ffmpeg.org/download.html). Place system-appropriate binaries in one of the following locations: Shoko Server's `Utilities` folder in a subfolder named `FFmpeg` (case-sensitive), or the system PATH. This is required due to AnimeThemes not providing the '.mp3' files that Plex requires for this feature (they use '.ogg').

- This is available under the "AnimeThemes: MP3" section of the dashboard
  - If `ffmpeg` or `ffprobe` is not detected, the section is greyed out with a re-check button in its header so you can verify again after installing them
- Enter an optional **Path Filter** (relative to Shoko or a mapping) to target a specific folder (leaving it empty runs across all qualifying import roots)
- Click the **Theme.mp3 Generation Settings** button (gear/AnimeThemes icon) to configure the **Generation Mode** and the **Force Overwrite** / **Recursive Batch** behaviour
  - The default generation mode is `Recently Imported Series` which considers the last 10 things imported into Shoko
- Two native scheduled actions are exposed in Shoko's WebUI: **Generate Theme.mp3 for All Series** and **Generate Theme.mp3 for Recently Imported Series**
- The **Audit Theme.mp3 Files** button will check for the availability of an opening for any theme file that isn't tagged as "Opening 1"
  - This is for cases where the ED was downloaded before the OP existed on AnimeThemes
- By default, this will grab the first available OP with a fallback to the first ED
- If you want a specific OP/ED you can enter it under **Slug**, e.g. `OP2`
- Rarely, a single AniDB entry will be mapped to multiple AnimeThemes entries. In cases like this, the **Off.** or "Index Override" can be set to pick the next match
  - Generally this means entering a `1`
- _Theme.mp3 generation can be queued for multiple folders from the [VFS Browser](#vfs-browser) page (runs via Shoko's Job Queue using default settings)_

#### Miniplayer

There is a mini media player included on the dashboard which will play downloaded themes if enabled. You can set it to looped playback or even have it shuffle through all of your Theme.mp3 files if desired. The progress bar is fully functional and you can pause playback by middle-clicking it.

### AnimeThemes Player

Shoko Relay includes a browser-based video player designed specifically for local AnimeThemes playback. It can be accessed via the **Open Video Player** icon (clapboard) within the "AnimeThemes: VFS" section of the dashboard, as an embed in Shoko's WebUI under **Settings > Plugins > Shoko Relay > AnimeThemes Player**, or via a dedicated URL: `http(s)://{ShokoHost}:{ShokoPort}/api/plugin/ShokoRelay/player`.

There is an included tree view which allows you to browse your themes by **Group > Series** (as they would appear in Plex) or by **Source Folder > Series**. Within the tree view, any series which is not associated with Shoko's collection will be greyed out (group view will also place them in the "Missing from Collection" branch). A search box is included which will filter the tree view based on series, group, folder or filename-level queries. The filter supports tag-based filtering syntax using `+` (inclusion) and `-` (exclusion) operators. Support for Loop, Shuffle, and Sequential playback is also available via a 4-stage toggle button.

> [!TIP]
> There is a help button in the top right of the video player which will show a full list of keybinds and filters.

#### Favourites

You can mark any theme as a favourite by clicking the heart icon **❤** next to its name in the tree view. Once marked as a favourite, the icon for a given item will change to be red in colour and it will be persisted to `favs_animethemes.csv` in the plugin's configuration folder based on its AnimeThemes VideoID. To quickly view only your marked themes, type `favs` into the search bar. This keyword can be combined with other search terms as well as tags (e.g., `+nc favs zanarkand`) to find specific favourites.

## Additional Information

### Advanced Plex Metadata

Shoko Relay has full support for all of Plex's features which involve local metadata or sidecar files:

- [Local Media Assets](https://support.plex.tv/articles/200220717-local-media-assets-tv-shows/)
  - Allows custom metadata to be added to Plex at either the series or episode level
  - This is primarily for posters or other artwork but local theme songs and subtitles are supported as well
  - _Requires the `Plex Local Media` provider to be added to the Shoko Relay Agent in Plex_
- [Local Files for Trailers and Extras](https://support.plex.tv/articles/local-files-for-tv-show-trailers-and-extras/)
  - Allows custom extras to be added to Plex at either the series, season or episode level
  - If enabled, anything inside a folder matching Plex extras naming conventions or with the inline filename suffixes will be ignored by Shoko
  - Season-level extras are applied by adding a special suffix to the standard folder names (` S#`) which is not part of Plex's spec
    - e.g. `Scenes S2` would place the extras in `###/Season 2/Scenes`
  - If you don't use and/or want this feature you can disable it under **Provider Settings > Advanced > Plex Local Extras**
  - _Requires the `Plex Local Media` provider to be added to the Shoko Relay Agent in Plex_
- [NFO Metadata Files](https://support.plex.tv/articles/using-nfo-metadata-files-with-plex/)
  - Allows overriding most metadata fields for series and episodes to whatever you want
  - Relay treats `.nfo` files just like any other local metadata and will place them in the VFS accordingly
  - _Requires the `Plex NFO Series` provider to be added to the Shoko Relay Agent in Plex_
- Be sure to read each of the above Plex articles if you need help figuring out the format for any of the local metadata

### Virtual File System (VFS)

> [!IMPORTANT]
> The VFS is created inside each of Shoko's "managed folders" if they are configured as a "Destination", have no type set, or have not been excluded via **Managed Folder Exclusions**.
> A subfolder named `!ShokoRelayVFS` will house it. By default (**VFS Generation Mode** set to **Automatic**), Shoko Relay creates hard links when Shoko Server runs on Windows and symbolic links on other platforms.\
> _Do not manage anything inside the VFS folders manually._

When building the VFS, files are placed into folders which are named according to their Shoko SeriesID. Within those folders, they will be split into subfolders depending on the type of episode. For regular episodes or specials, this means placement into a `Season #` or `Specials` folder. Files placed into those folders are named with the following pattern: `S##E##(-dup#) [{ShokoFileID}]([variation])(-pt#.ext).ext` (the parts in parentheses are conditional). Files with `-pt#` in their name will also have ` [{ShokoFileID}]` stripped to fully follow the format described in [Combining Episodes](#combining-episodes). To avoid conflicts, any file which is a crossover episode will not trigger local metadata/subtitle linking.\
_The ShokoFileID is unused by Plex and is there purely to help users visualize the file mappings._

Non-standard episodes are placed into a local series-level Extra folder. Due to Plex not having individual episode pages or metadata for files placed in said folders they will be named according to the episode name (with a prefix) `X# ❯ Title.ext`. The following table showcases the assignments.

| Prefix | Type    | Subfolder   |
| :----- | :------ | :---------- |
| S##E## | Episode | Season #    |
| S##E## | Special | Specials    |
| C# ❯   | Credits | Shorts      |
| T# ❯   | Trailer | Trailers    |
| P# ❯   | Parody  | Scenes      |
| O# ❯   | Other   | Featurettes |
| U# ❯   | Unknown | Other       |

#### "Other" Rule

`Other` type episodes have a special rule where they will attempt to place themselves in `Season 1` or `Specials` if either is empty of physical files. Otherwise, they will be placed in `Featurettes` and display as extras in Plex. This was implemented because these episodes are generally parts of a Movie and have a full set of metadata which would not appear if they were in Plex's local extras.

#### Extra-Only Series Rule

Plex requires a series to have at least one episode in a recognized season folder (`Season ##` or `Specials`) for it to be visible in a library. For series which are comprised entirely of Extras (non-standard episodes), the highest priority extra type will be promoted to `Season 1` which will allow Plex to display it. The following priority determines what is promoted first:

1. `Credits` (Shorts)
2. `Trailers` (Trailers)
3. `Parody` (Scenes)

Any remaining extras will stay in their respective subfolders as normal.

#### Crossover Episode Limitations

Crossover episodes are files which are linked to multiple episodes spanning separate AniDB series. Due to Plex's architecture, they will only function in one series at a time. Since the plugin doesn't know which episode the user prefers, unwanted crossover entries must be hidden via Shoko's series page. To work around this limitation, crossover episodes can also be modified (so the file's hash changes), then manually linked in Shoko to the desired episode.

#### VFS Audit

The VFS includes built-in audit functionality that scans existing VFS directories to find and prune orphaned folders, empty subdirectories, and broken symlinks whose source files were deleted or moved. It also updates the VFS Browser blueprint and generates a report at `reports/shoko-vfs-audit.report` in the plugin's cache directory. It can be accessed via the **VFS Audit** button (database checkmark) in the "Shoko: VFS" section of the dashboard.

#### VFS Browser

In order to help visualize the VFS and all of the files it contains, there is a "VFS Browser" page included with the plugin. It can be navigated to by clicking the folder icon in the top right of the "Shoko: VFS" section of the dashboard, as an embed in Shoko's WebUI under **Settings > Plugins > Shoko Relay > VFS Browser**, or by a dedicated URL: `http(s)://{ShokoHost}:{ShokoPort}/api/plugin/ShokoRelay/browser`. Unlike opening the VFS in a normal file browser, this will list the series title and the AniDB/Shoko IDs which correspond to each folder. Each ID will link directly to its source and there is also an included link to the `/metadata/` endpoint for series and seasons. Changing the series title settings will not automatically update cached titles in the VFS Browser; use the refresh button next to the series count in the header to reload them without rebuilding the VFS. VFS regeneration can be called on any series by clicking the "Refresh VFS Folder" **⟳** icon next to its name in the tree view (rebuilding only that series instead of running a full VFS build). Similar to the refresh button, there is a "Theme.mp3" **♬** button which tracks if a given VFS entry has a local AnimeThemes `.mp3` attached to it or not. Clicking the button will attempt to generate a theme for any series missing one.

Shoko Relay automatically registers a **VFS Browser** external resource link on every series in Shoko's collection. This links directly to the branch in the tree containing the series in question via `?seriesId={id}`. Global and per-series executable actions (**Build VFS**, **Audit VFS**, **Apply AnimeThemes VFS**, **Sync Watched States**, **Rebuild VFS**, **Refresh Plex Metadata**) are also exposed directly through Shoko's Actions menu and WebUI series pages.

#### VFS Updates

The VFS will automatically update in the background when Shoko Relay detects any of the following changes in Shoko:

- **File & Release Events:** Video files are added/matched, unlinked, renamed, moved, or deleted
- **Local Sidecars & Collection Metadata:** Posters, backdrops, logos, subtitles, NFOs, attachment folders, Plex local extras, and `!CollectionMetadata` files (artwork, `.mp3`, `.nfo`) are added, edited, or deleted
  - Governed by **Sidecar Watch Mode** and folder exclusions
- **Video & Episode Flags:** Videos are marked/unmarked as ignored/variation, or episodes are hidden/shown
- **Series Deletion:** Series are removed from Shoko, pruning their orphaned VFS folders and stale blueprint entries
- **TMDB Links & Ordering:** TMDB metadata cross-references are added, removed, or changed, or a linked TMDB series' preferred episode ordering changes
  - This only triggers when **TMDB Episode Numbering** or **Auto Merge TMDB Series** is enabled

Events are batched and debounced automatically, restoring AnimeThemes VFS links and invalidating cached metadata. Plex partial scans (if enabled) and metadata fixups will be triggered immediately unless `Defer VFS Creation` is enabled.

### Automatic Title Modification

#### Common Prefixes for Series

When a series starts with a common title prefix (and `Move Common Series Title Prefixes` is enabled in the Provider Settings), it will be moved to the end of the title. The prefixes considered common by the provider are governed by the following regex:

```regex
^(Gekijou ?(?:ban(?: 3D)?|Tanpen|Remix Ban|Henshuuban|Soushuuhen)|Eiga|OVA) (.*$)
```

#### Ambiguous Titles for Episodes

In cases where **Episode 1** uses an ambiguous episode title, the series title will be used instead (with the original title appended to it as necessary). The titles considered ambiguous by the provider are as follows: `Complete Movie`, `Music Video`, `OAD`, `OVA`, `Short Movie`, `Special`, `TV Special`, `Web`. This is skipped if the series title already contains the ambiguous title and also removes redundant movie descriptors like `The Movie` / `Motion Picture` when the title is `Complete Movie`.

Additionally, when using AniDB titles (which is recommended), generic episode titles are replaced with the linked TMDB episode title when available. If the title was manually picked in Shoko, it will ignore this rule (which is governed by the regex below):

```regex
^(Episode|Volume|Special|Short|(Short )?Movie) [S0]?[1-9][0-9]*$
```

> [!NOTE]
> The appended titles for both series and episodes will appear after an em dash (**—**), making it easy to search for anything affected by this.

### Separate Movie Libraries

If you prefer separate movie libraries (which is _not_ recommended), Shoko Relay provides an opt-in feature to allow this. By enabling **Movie Generation Mode** under **Provider Settings > Advanced**, the plugin will generate a dedicated VFS root for movies (`!ShokoRelayMovieVFS`) alongside the standard unified VFS.

#### Caveats

- Shoko groups that blend series and movies will be split across two entirely separate Plex libraries, breaking the chronological viewing order that Plex would usually provide for them
- For Shoko series entries containing multiple movies, VFS entries for specials will be duplicated across each movie as there is no way to automatically determine which one it belongs to
- Plex Movie libraries do not support individual metadata for specials, so they will be relegated to generic "Local Extras" without descriptions or any other metadata

<details>
<summary><b>Usage</b></summary><br />

- Navigate to **Settings > Metadata Agents**
- Click **Add Provider** in the Metadata Providers header and supply the following URL:
  - `http(s)://{ShokoHost}:{ShokoPort}/api/plugin/ShokoRelay/movie`
- Click **Add Agent** in the Metadata Agents header, name it `Shoko Relay Movie` and select it as the primary provider
- Optional: Under **additional providers**, select **Plex NFO Movie**, then click the **+**
- Under **additional providers**, select **Plex Local Media**, then click the **+**
- Ensure that the additional provider(s) are above the `Shoko Relay Movie` primary entry and **Save**
- Create a Plex "Movies" library and point it to a `!ShokoRelayMovieVFS` folder
- Be sure to set the Scanner to **Plex Movie** and the agent to **Shoko Relay Movie**

</details>

<details>
<summary><b>Info</b></summary><br />

#### VFS Mapping

When building the movie VFS, files are placed into folders which are named according to their Shoko EpisodeID. Movies placed into those folders are named with the following pattern: `Movie(-pt#)(-dup#) [{ShokoFileID}]([{isVariation}]).ext` (the parts in parentheses are conditional). Files with `-pt#` in their name will also have `[{ShokoFileID}]([{isVariation}])` stripped to fully follow the format described [here](https://support.plex.tv/articles/naming-and-organizing-your-movie-media-files/#toc-3). Non-standard episodes, are handled the same way as the [standard VFS](#virtual-file-system-vfs).\
_The ShokoFileID is unused by Plex and is there purely to help users visualize the file mappings._

#### VFS Browser

When enabled, movies will also appear in the [VFS Browser](#vfs-browser) as entries under their corresponding ShokoSeriesID.

</details>

### TMDB Matching

If you have a TMDB link for a given series in Shoko, it will have access to several features not available otherwise:

- Plex's default theme song support (using TheTVDB ID provided by TMDB cross references)
- Fallback for series/episode descriptions and titles (if AniDB is missing that information)
- Background/backdrop/logo image support as well as additional main series poster options (if available)

With **TMDB Episode Numbering** enabled in the Advanced Provider Settings, the following will also be supported:

- Season support for long-running anime including names, posters, titles and descriptions
- Combining multiple Shoko series into a single Plex entry
- Alternate episode ordering for seasons

#### Curated TMDB Mappings

If you don't have any TMDB links in Shoko, it is recommended that you start off with a curated list before auto-linking. Simply navigate to **Settings > Metadata > Cross-References** in Shoko and import the following file: [**Shoko: AniDB 🡺 TMDB Mappings**](https://gist.github.com/natyusha/129848213161c57101c9f39ed3f263ed)

### Alternate Episode Ordering

If you aren't happy with the default episode/season structure for a series, you can choose an alternate TMDB ordering or create a custom User ordering in Shoko.\
[**Additional Info Here**](https://docs.shokoanime.com/shoko-server/tmdb-features#alternate-episode-ordering)

> [!NOTE]
> If you select an alternate order for a series, TMDB season posters will no longer be automatically added to Plex.

### Combining Series & Custom Episode Mappings

This allows shows which are separated on AniDB but part of the same TMDB listing to be combined into a single entry in Plex. To achieve this, click the **VFS Overrides Editor** button in the "Shoko: VFS" section of the dashboard. It will open a modal which will create (or edit an existing) `anidb_vfs_overrides.csv` file in the plugin's config directory. Saving validates line syntax to catch dead characters/typos and warns if any referenced AniDB IDs are not currently present in Shoko. Each line should contain a comma-separated list of AniDB IDs you wish to merge. For this to work automatically, all of the AniDB IDs on the line must share the exact same TMDB link. The first ID is the _primary series_ and the others will be merged into it (for both VFS builds and metadata lookups).

If a secondary series does _not_ share a TMDB link (or if you want to manually map episodes of a single series), you can assign specific season and episode coordinates by appending episode information to the ID. The formatting is available in the details block below:

<details>
<summary><b>Advanced Episode Formatting</b></summary><br />

Custom episode assignments allow series to be mapped to specific seasons and episode numbers using the following syntax:

`{AniDB ID};{Episode Type}{Source Range}S##(E##)`

- **AniDB ID:** A single AniDB ID
- **Assignment Separator:** `;` separates the series ID from its assignments
- **Episode Type:** By default, regular episodes are assumed, meaning no episode type needs to be entered. Specific AniDB episode types can be targeted by prefixing the source episode number (or `*` for all of that type):
  - `S` - Specials (e.g. `s1s0e101`)
  - `C` - Credits / Theme Songs (e.g. `c1-2s0e201`)
  - `T` - Trailers
  - `P` - Parodies
  - `O` - Other (e.g. `o1s0e102`)
- **Source Range:** Ranges are specified with a hyphen (e.g. `1-10s1e1`), open-ended ongoing ranges with a `*` wildcard (e.g. `1187-*s34`), and single episodes without a hyphen (e.g. `12s1e13`)
- **Episode Separator:** `|` separates multiple assignments for the same series

#### Notes:

- All letters (`s`, `e`, and type prefixes) are case-insensitive and leading zeros are optional
- Omitting `E##` defaults the target starting episode to `E1` (e.g. `1187-*s34` is equivalent to `1187-*s34e1`)
- If no source range or type is specified (e.g. `;s0e101` or `;s8`), all regular episodes of the secondary series are mapped sequentially starting from that coordinate
- Custom assignments can also be used on a standalone line for a single series without merging secondary series

#### Examples:

- `1234;1-12s1|13-24s2` - Splits the first 24 episodes of a single series across Season 1 and Season 2 without merging other series
- `266;1187-*s34` - Maps episodes 1187 onward of an ongoing series sequentially into Season 34 starting at `S34E01`
- `1234,5678;s0e101,91011;s0e201` - Maps all regular episodes of AniDB IDs `5678` and `91011` sequentially into Specials of `1234` starting at episodes 101 and 201
- `1234,5678;1-12s1|13-24s2` - Splits the first 24 episodes of series `5678` across Season 1 and Season 2 of `1234`
- `1234,5678;1-10s1|s1s0e101|o1s0e102` - Maps `5678` into `1234` with regular episodes 1–10 to Season 1, Special 1 to S00E101, and Other 1 to S00E102

</details>

It is highly recommended to use this feature for series like "Akahori Gedou Hour Rabuge" where every episode is a crossover.

An example `anidb_vfs_overrides.csv` is available [here](https://raw.githubusercontent.com/natyusha/ShokoRelay/master/Data/anidb_vfs_overrides.csv).

> [!TIP]
> If you want all Shoko series which share a TMDB series link to be merged automatically, this can be achieved by enabling **Provider Settings > Advanced > Auto Merge TMDB Series**.
> This will automatically disable AniDB numbering for the affected series regardless of the configured **TMDB Episode Numbering** setting.

### Combining Episodes

Sometimes you may encounter a single episode which is split across multiple files. In order to ensure that all of the files are treated as a single entity, you can follow Plex's [Naming Conventions](https://support.plex.tv/articles/naming-and-organizing-your-tv-show-files/#toc-6). The VFS will automatically respect this type of file naming in the background. For an ideal playback experience, it is recommended to merge these types of files together.

> [!NOTE]
> Marking a file as a **Variation** in Shoko appends `[variation]` to its VFS filename so alternate versions remain distinct from the primary file.
> Since multi-part files are paired per variation state, **all** parts of a split episode must be marked as a Variation (or not marked at all) for `-pt#` naming and Plex multi-part combining to work.

### Assumed Content Ratings

If `Assumed Content Ratings` is enabled in the Provider Settings, the [target audience](https://anidb.net/tag/2606/animetb) and [content indicator](https://anidb.net/tag/2604/animetb) tags from AniDB will be used to roughly match the [TV Parental Guidelines](https://www.tvguidelines.org/resources/TheRatings.pdf) system. These ratings will take precedence over any ratings that TMDB might provide. The target audience tags will be checked for ratings from most restrictive to least, then the content indicators will be appended. If the tag weights for the content indicators are high enough (≥ 400 or ★★☆), the rating will be raised to compensate. A general overview is listed in the table below:

| Tag                         | Rating  |
| :-------------------------- | :------ |
| Kodomo                      | TV-Y    |
| Mina                        | TV-G    |
| Shoujo, Shounen             | TV-PG   |
| Josei, Seinen               | TV-14   |
| Sexual Humour               | TV-\*-D |
| Nudity, Sex                 | TV-\*-S |
| **★★☆** Violence            | TV-14-V |
| **★★☆** Nudity, **★⯪☆** Sex | TV-14-S |
| Borderline Porn (override)  | TV-MA   |
| **★★⯪** Nudity, **★★☆** Sex | TV-MA-S |
| **★★⯪** Violence            | TV-MA-V |
| 18 Restricted (override)    | X       |

### Task Reports

Most manual actions performed via the dashboard (as well as some direct API requests) generate a detailed report. These reports help you verify which items were processed and troubleshoot any skipped files or errors. A list of the actions which generate a report is provided below:

| Dashboard Action                      | Report Filename                 |
| :------------------------------------ | :------------------------------ |
| **AnimeThemes:** Generate VFS         | `at-vfs-build.report`           |
| **AnimeThemes:** Build Mapping        | `at-map-build.report`           |
| **AnimeThemes:** Generate MP3 (Batch) | `at-mp3-build.report`           |
| **AnimeThemes:** Audit MP3s           | `at-mp3-audit.report`           |
| **AnimeThemes:** Download WebMs       | `at-webm-download.report`       |
| **Plex:** Auth Refresh                | `plex-auth-refresh.report`      |
| **Plex:** Generate Collections        | `plex-collections-build.report` |
| **Plex:** Apply Critic Ratings        | `plex-ratings-apply.report`     |
| **Plex:** Sync Plex Images            | `plex-images-sync.report`       |
| **Plex:** Run Full Automation         | `plex-automation-run.report`    |
| **Shoko:** Generate VFS               | `shoko-vfs-build.report`        |
| **Shoko:** Audit VFS                  | `shoko-vfs-audit.report`        |
| **Shoko:** Purge Missing              | `shoko-purge-missing.report`    |
| **Shoko:** Sync Watched States        | `shoko-sync-watched.report`     |
| **Shoko:** Map Source Symlinks        | `shoko-map-symlinks.report`     |

#### How Reports Work

- Reports are stored in the `reports/` subfolder within the plugin's cache directory
- When a task completes, a toast notification appears on the dashboard with a **[view report]** link
- These files are overwritten each time the corresponding task is run
- To save a specific report, you must download or copy the text before running that task again
- Links to the currently generated reports (with last-modified timestamps, error badges, and a **Diagnostic Summary** permalink at the bottom) are available in the "Task Reports" section of the dashboard
- Long-running dashboard tasks execute through Shoko's Job Queue (`ShokoRelay_VFS`, `ShokoRelay_Plex`, and `AnimeThemes` queues)
  - These can be monitored or cancelled directly from Shoko's WebUI Dashboard under "Queue Processor"

### Plugin API

Controlling this plugin directly is possible via HTTP GET/POST; see [CONTROLLER.md](./Docs/CONTROLLER.md) for more information.

### Missing Info

Due to this plugin relying on Plex's metadata provider feature (which is still under development), some things may be missing or not work correctly.

#### Missing from Shoko's Abstractions

- **TMDB**: taglines

#### Missing Plex Provider Features

- Collection metadata like summaries and custom sort titles/artwork (currently implemented via Plex's HTTP API)
- Custom or generic rating icons

## TODO

- Ongoing
  - Expand [default_credit_overrides.csv](https://raw.githubusercontent.com/natyusha/ShokoRelay/master/Data/default_credit_overrides.csv) to provide better deduplication for studios that are added to cast entries
  - Expand [default_tag_overrides.csv](https://raw.githubusercontent.com/natyusha/ShokoRelay/master/Data/default_tag_overrides.csv) to provide better deduplication for tags (keywords) from TMDB
- Once available in Plex metadata providers:
  - Switch enhanced collection metadata support from the Plex HTTP API "Generate Collections" button to the provider
  - Add rich cast info (bios) for cast and crew (currently a feature exclusive to official Plex providers)
  - Add custom or generic series/episode ratings directly through the provider instead of via HTTP API
  - Include generic ratings for "old experience" Plex clients without using the HTTP API
