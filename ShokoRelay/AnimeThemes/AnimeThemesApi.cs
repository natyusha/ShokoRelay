using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShokoRelay.AnimeThemes;

/// <summary>HTTP client for AnimeThemes GraphQL API interactions with rate limiting and JSON deserialization.</summary>
/// <param name="httpClient">HTTP client.</param>
/// <param name="logger">Logger instance.</param>
public class AnimeThemesApi(HttpClient? httpClient = null, ILogger<AnimeThemesApi>? logger = null)
{
    #region Setup & State

    private const string AtApiBase = "https://rs.animethemes.moe/graphql";
    private static readonly TimeSpan s_minRequestInterval = TimeSpan.FromSeconds(0.7);
    private static readonly JsonSerializerOptions s_jsonOptions = new() { PropertyNameCaseInsensitive = true, NumberHandling = JsonNumberHandling.AllowReadingFromString };

    private readonly HttpClient _http = httpClient ?? new HttpClient();
    private readonly SemaphoreSlim _rateLock = new(1, 1);
    private readonly Lock _quotaLock = new();
    private DateTimeOffset _lastRequest = DateTimeOffset.MinValue;
    private DateTimeOffset _rateLimitReset = DateTimeOffset.MinValue;
    private int _rateLimitRemaining = 90;

    #endregion

    #region API Methods

    /// <summary>Fetch video metadata with included audio, theme info, anime data, and song staff artists by exact basename.</summary>
    /// <param name="videoBaseName">The basename (or filename without extension) of the video file to query.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A <see cref="VideoWithAudioEntry"/> containing metadata, or null if not found.</returns>
    public async Task<VideoWithAudioEntry?> FetchVideoWithArtistsAsync(string videoBaseName, CancellationToken cancellationToken)
    {
        string stem = Path.GetFileNameWithoutExtension(videoBaseName);
        if (string.IsNullOrWhiteSpace(stem))
            return null;

        const string Query =
            @"query($search: String!, $page: Int!) {
              search(search: $search, first: 25, page: $page) {
                videos {
                  pageInfo { hasNextPage }
                  data {
                    id basename filename nc subbed lyrics uncen resolution source overlap audio { link }
                    entries {
                      nodes {
                        version episodes nsfw spoiler
                        theme {
                          id slug
                          anime { id title { romaji } season year resourcesV2 { externalId site } }
                          song { title { romaji } staff { artist { name { main } } } }
                        }
                      }
                    }
                  }
                }
              }
            }";

        for (int pageNumber = 1; pageNumber <= 3; pageNumber++)
        {
            var videos = (await PostGraphQlAsync<SearchVideosResponse>(Query, new { search = stem, page = pageNumber }, cancellationToken).ConfigureAwait(false))?.Search?.Videos;
            var match = videos?.Data?.FirstOrDefault(video =>
                string.Equals(video.Basename, videoBaseName, StringComparison.OrdinalIgnoreCase) || string.Equals(video.Filename, stem, StringComparison.OrdinalIgnoreCase)
            );
            if (match != null || videos?.PageInfo?.HasNextPage != true)
                return match;
        }

        return null;
    }

    /// <summary>Fetch anime and available themes for MP3 generation with a given AniDB ID.</summary>
    /// <param name="anidbId">The AniDB ID of the series.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of <see cref="AnimeThemesEntry"/> containing theme metadata, or null if not found.</returns>
    public async Task<List<AnimeThemesEntry>?> FetchAnimeThemesAsync(int anidbId, CancellationToken cancellationToken) =>
        (
            await PostGraphQlAsync<FilterAnimeByExternalSiteResponse>(
                    @"query($anidbId: [Int!]) {
              filterAnimeByExternalSite(site: ANIDB, id: $anidbId) {
                title { romaji } slug
                themes { id slug }
              }
            }",
                    new { anidbId = new[] { anidbId } },
                    cancellationToken
                )
                .ConfigureAwait(false)
        )?.Anime;

    /// <summary>Fetch anime theme details for MP3 generation, including song staff artists.</summary>
    /// <param name="themeId">The internal AnimeThemes theme ID.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A <see cref="ThemeWithAudioWrapper"/> containing audio and artist info, or null if not found.</returns>
    public async Task<ThemeWithAudioWrapper?> FetchAnimeThemeWithArtistsAsync(int themeId, CancellationToken cancellationToken) =>
        (
            await PostGraphQlAsync<ThemeConnectionResponse>(
                    @"query($themeId: Int!) {
              themeConnection(filter: { idIn: [$themeId] }, pagination: { first: 1 }) {
                nodes {
                  id slug
                  song { title { romaji } staff { artist { name { main } } } }
                  entries {
                    version episodes nsfw spoiler
                    videos {
                      nodes { id basename link audio { link } }
                    }
                  }
                }
              }
            }",
                    new { themeId },
                    cancellationToken
                )
                .ConfigureAwait(false)
        )?.ThemeConnection?.Nodes?.FirstOrDefault();

    /// <summary>Fetch a cursor-paginated list of anime matching specific filters for bulk WebM downloads.</summary>
    /// <param name="year">Optional broadcast year filter.</param>
    /// <param name="season">Optional broadcast season filter.</param>
    /// <param name="name">Optional anime name filter.</param>
    /// <param name="afterCursor">Optional cursor from the previous page's <c>endCursor</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>An <see cref="AnimeConnection"/> containing a page of anime results.</returns>
    public async Task<AnimeConnection?> FetchAnimePageAsync(int? year, string? season, string? name, string? afterCursor, CancellationToken cancellationToken)
    {
        var filters = new List<string>();
        var variables = new Dictionary<string, object?> { ["after"] = afterCursor };
        var varDefs = new List<string> { "$after: String" };

        if (year.HasValue)
            filters.Add($"year: {year.Value}");
        if (!string.IsNullOrWhiteSpace(season) && season.All(char.IsAsciiLetter))
            filters.Add($"season: {season.ToUpperInvariant()}");
        if (!string.IsNullOrWhiteSpace(name))
        {
            varDefs.Add("$titleLike: String");
            variables["titleLike"] = $"%{name}%";
            filters.Add("titleLike: $titleLike");
        }

        string filterArg = filters.Count > 0 ? $", filter: {{ {string.Join(", ", filters)} }}" : string.Empty;
        string query =
            $@"query({string.Join(", ", varDefs)}) {{
          animeConnection(pagination: {{ first: 15, after: $after }}{filterArg}) {{
            pageInfo {{ hasNextPage endCursor }}
            nodes {{
              id title {{ romaji }} season year
              themes {{ id slug }}
            }}
          }}
        }}";

        return (await PostGraphQlAsync<AnimeConnectionResponse>(query, variables, cancellationToken).ConfigureAwait(false))?.AnimeConnection;
    }

    /// <summary>Fetches a cursor-paginated list of the most recently added AnimeThemes videos ordered by creation date descending.</summary>
    /// <param name="first">Maximum number of video entries to request on this page.</param>
    /// <param name="afterCursor">Optional cursor from the previous page's <c>endCursor</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A <see cref="RecentVideoConnection"/> containing a page of recently added videos.</returns>
    public async Task<RecentVideoConnection?> FetchRecentVideosAsync(int first, string? afterCursor, CancellationToken cancellationToken)
    {
        const string Query =
            @"query($first: Int, $after: String) {
          videoConnection(pagination: { first: $first, after: $after }, sort: [CREATED_AT_DESC]) {
            pageInfo { hasNextPage endCursor }
            nodes {
              id basename link
              entries {
                nodes {
                  theme {
                    anime { year season }
                  }
                }
              }
            }
          }
        }";

        return (await PostGraphQlAsync<RecentVideoConnectionResponse>(Query, new { first, after = afterCursor }, cancellationToken).ConfigureAwait(false))?.VideoConnection;
    }

    #endregion

    #region Internal Helpers

    /// <summary>Generic GraphQL request execution with automatic rate limiting and error handling.</summary>
    /// <typeparam name="T">The expected strong-typed data structure.</typeparam>
    /// <param name="query">The GraphQL query string.</param>
    /// <param name="variables">The variables object to supply to the query.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The deserialized object of type T, or default on error.</returns>
    private async Task<T?> PostGraphQlAsync<T>(string query, object variables, CancellationToken cancellationToken)
        where T : class
    {
        string json = JsonSerializer.Serialize(new { query, variables }, s_jsonOptions);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            await RateLimitAsync(cancellationToken).ConfigureAwait(false);

            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(AtApiBase, content, cancellationToken).ConfigureAwait(false);

            UpdateRateLimits(response);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                if (attempt == 1)
                {
                    logger?.LogWarning("AnimeThemes: Rate limit exceeded (429) on retry.");
                    return default;
                }

                DateTimeOffset rateLimitReset;
                lock (_quotaLock)
                    rateLimitReset = _rateLimitReset;

                var wait = response.Headers.RetryAfter?.Delta
                    ?? (
                        response.Headers.RetryAfter?.Date is { } retryDate
                            ? retryDate - DateTimeOffset.UtcNow
                            : (rateLimitReset > DateTimeOffset.UtcNow ? rateLimitReset - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(60))
                    );
                logger?.LogWarning("AnimeThemes: Rate limit exceeded (429). Retrying after {Seconds:F1}s", Math.Max(0, wait.TotalSeconds));
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("AnimeThemes: API returned {StatusCode}", response.StatusCode);
                return default;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var result = await JsonSerializer.DeserializeAsync<GraphQlResponse<T>>(stream, s_jsonOptions, cancellationToken).ConfigureAwait(false);

            if (result?.Errors != null && result.Errors.Count > 0)
                logger?.LogWarning("AnimeThemes: GraphQL returned errors: {Errors}", string.Join(", ", result.Errors.Select(error => error.Message)));

            return result?.Data;
        }

        return default;
    }

    /// <summary>Enforces proactive pacing and halts requests if the remaining quota has been exhausted.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async Task RateLimitAsync(CancellationToken cancellationToken)
    {
        await _rateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            TimeSpan quotaWait;
            lock (_quotaLock)
                quotaWait = _rateLimitRemaining <= 0 && _rateLimitReset > now ? _rateLimitReset - now : TimeSpan.Zero;

            // Preemptively wait if the server quota is completely exhausted
            if (quotaWait > TimeSpan.Zero)
            {
                logger?.LogDebug("AnimeThemes: Quota exhausted. Waiting {Seconds:F1}s for rate limit reset window", quotaWait.TotalSeconds);
                await Task.Delay(quotaWait, cancellationToken).ConfigureAwait(false);
                now = DateTimeOffset.UtcNow;
                lock (_quotaLock)
                    _rateLimitRemaining = 90;
            }

            var intervalWait = _lastRequest + s_minRequestInterval - now;
            if (intervalWait > TimeSpan.Zero)
                await Task.Delay(intervalWait, cancellationToken).ConfigureAwait(false);

            _lastRequest = DateTimeOffset.UtcNow;
        }
        finally
        {
            _rateLock.Release();
        }
    }

    /// <summary>Inspects rate limit headers to dynamically update remaining quota and reset timestamps.</summary>
    /// <param name="response">The HTTP response containing rate limit headers.</param>
    private void UpdateRateLimits(HttpResponseMessage response)
    {
        lock (_quotaLock)
        {
            if (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remainingValues) && int.TryParse(remainingValues.FirstOrDefault(), out int remaining))
                _rateLimitRemaining = remaining;

            if (response.Headers.TryGetValues("X-RateLimit-Reset", out var resetValues) && long.TryParse(resetValues.FirstOrDefault(), out long resetValue))
                _rateLimitReset =
                    resetValue > 10_000_000_000L ? DateTimeOffset.FromUnixTimeMilliseconds(resetValue)
                    : resetValue > 1_000_000_000L ? DateTimeOffset.FromUnixTimeSeconds(resetValue)
                    : resetValue > 0 ? DateTimeOffset.UtcNow.AddSeconds(resetValue)
                    : DateTimeOffset.MinValue;
        }
    }

    #endregion

    #region Data Models

    /// <summary>Standard GraphQL response envelope.</summary>
    /// <typeparam name="T">The type of the data payload.</typeparam>
    /// <param name="Data">Deserialized payload data.</param>
    /// <param name="Errors">List of GraphQL execution or validation errors.</param>
    public sealed record GraphQlResponse<T>(T? Data, List<GraphQlError>? Errors)
        where T : class;

    /// <summary>GraphQL error object.</summary>
    /// <param name="Message">Error description text.</param>
    public sealed record GraphQlError(string? Message);

    /// <summary>Response for search video queries.</summary>
    /// <param name="Search">The search container.</param>
    public sealed record SearchVideosResponse(SearchVideosContainer? Search);

    /// <summary>Container holding paginated video search results.</summary>
    /// <param name="Videos">The paginated video results container.</param>
    public sealed record SearchVideosContainer(VideoPagination? Videos);

    /// <summary>Container for offset-paginated video entries.</summary>
    /// <param name="Data">Collection of video entries.</param>
    /// <param name="PageInfo">Offset pagination metadata.</param>
    public sealed record VideoPagination(List<VideoWithAudioEntry>? Data, OffsetPageInfo? PageInfo);

    /// <summary>Offset pagination metadata.</summary>
    /// <param name="HasNextPage">True if another page exists.</param>
    public sealed record OffsetPageInfo(bool HasNextPage);

    /// <summary>Cursor pagination metadata.</summary>
    /// <param name="HasNextPage">True if additional pages exist.</param>
    /// <param name="EndCursor">Opaque cursor pointing to the last item of the current page.</param>
    public sealed record CursorPageInfo(bool HasNextPage, string? EndCursor);

    /// <summary>Response for anime filtering by external site queries.</summary>
    /// <param name="Anime">Matching anime entities.</param>
    public sealed record FilterAnimeByExternalSiteResponse([property: JsonPropertyName("filterAnimeByExternalSite")] List<AnimeThemesEntry>? Anime);

    /// <summary>Response for anime theme connection queries.</summary>
    /// <param name="ThemeConnection">The theme connection results container.</param>
    public sealed record ThemeConnectionResponse(ThemeConnection? ThemeConnection);

    /// <summary>Container for theme connection entries.</summary>
    /// <param name="Nodes">Collection of anime theme metadata wrappers.</param>
    public sealed record ThemeConnection(List<ThemeWithAudioWrapper>? Nodes);

    /// <summary>Response for cursor-paginated anime queries.</summary>
    /// <param name="AnimeConnection">Paginated anime response container.</param>
    public sealed record AnimeConnectionResponse(AnimeConnection? AnimeConnection);

    /// <summary>Multilingual title representation containing romanized text.</summary>
    /// <param name="Romaji">Romanized title string.</param>
    public sealed record TitleInfo(string? Romaji);

    /// <summary>Name representation containing primary display text.</summary>
    /// <param name="Main">Primary artist or creator name.</param>
    public sealed record NameInfo(string? Main);

    /// <summary>Represents an external database resource link.</summary>
    /// <param name="ExternalId">Numeric identifier on the external site.</param>
    /// <param name="Site">Identifier of the external site.</param>
    public sealed record ResourceItem([property: JsonPropertyName("externalId")] int? ExternalId, string? Site);

    /// <summary>Information about a performing artist or creator.</summary>
    /// <param name="Name">Name details of the artist.</param>
    public sealed record ArtistInfo(NameInfo? Name);

    /// <summary>Song staff entry associating an artist with a song.</summary>
    /// <param name="Artist">The credited artist details.</param>
    public sealed record SongStaffInfo(ArtistInfo? Artist);

    /// <summary>Metadata for a musical song, including title and participating staff.</summary>
    /// <param name="Title">The song composition title.</param>
    /// <param name="Staff">List of credited staff entries.</param>
    public sealed record SongInfo(TitleInfo? Title, List<SongStaffInfo>? Staff);

    /// <summary>Link to an audio or video resource.</summary>
    /// <param name="Link">The direct resource URL.</param>
    public sealed record AudioLink(string? Link);

    /// <summary>Minimal anime metadata associated with a video theme entry.</summary>
    /// <param name="Id">Anime ID.</param>
    /// <param name="Title">Title of the anime.</param>
    /// <param name="Season">Airing season enum string.</param>
    /// <param name="Year">Airing broadcast year.</param>
    /// <param name="ResourcesV2">Direct list of linked external database resources.</param>
    public sealed record VideoAnimeOnly(int Id, TitleInfo? Title, string? Season, int? Year, List<ResourceItem>? ResourcesV2);

    /// <summary>Detailed theme metadata including song information and series context.</summary>
    /// <param name="Id">Theme ID.</param>
    /// <param name="Slug">Theme type slug.</param>
    /// <param name="Song">Song metadata details.</param>
    /// <param name="Anime">Associated anime details.</param>
    public sealed record VideoThemeFull(int Id, string? Slug, SongInfo? Song, VideoAnimeOnly? Anime);

    /// <summary>Wrapper for a theme entry linked to a specific video version.</summary>
    /// <param name="Version">Version number of the theme entry.</param>
    /// <param name="Episodes">Episode range string.</param>
    /// <param name="Nsfw">Not Safe For Work status flag.</param>
    /// <param name="Spoiler">Spoiler status flag.</param>
    /// <param name="Theme">Associated theme metadata.</param>
    public sealed record VideoThemeEntryWrapper(int Version, string? Episodes, bool Nsfw, bool Spoiler, VideoThemeFull? Theme);

    /// <summary>Relay connection container for theme entries linked to a video.</summary>
    /// <param name="Nodes">List of theme entry nodes.</param>
    public sealed record VideoEntryConnection(List<VideoThemeEntryWrapper>? Nodes);

    /// <summary>Entry representing a video file and its associated technical attributes and audio links.</summary>
    /// <param name="Id">The unique video ID.</param>
    /// <param name="Basename">Physical basename including extension.</param>
    /// <param name="Filename">Video filename without extension.</param>
    /// <param name="Nc">No Credits status flag.</param>
    /// <param name="Subbed">Subtitles present flag.</param>
    /// <param name="Lyrics">Timed lyrics present flag.</param>
    /// <param name="Uncen">Uncensored status flag.</param>
    /// <param name="Resolution">Vertical video resolution in pixels.</param>
    /// <param name="Source">Media source type (e.g., BD, TV, WEB).</param>
    /// <param name="Overlap">Overlap enum string (NONE, TRANS, OVER).</param>
    /// <param name="Entries">Connection to associated theme entries.</param>
    /// <param name="Audio">Associated audio stream details.</param>
    public sealed record VideoWithAudioEntry(
        int Id,
        string? Basename,
        string? Filename,
        bool Nc,
        bool Subbed,
        bool Lyrics,
        bool Uncen,
        int? Resolution,
        string? Source,
        string? Overlap,
        VideoEntryConnection? Entries,
        AudioLink? Audio
    );

    /// <summary>Minimal theme information containing identifiers.</summary>
    /// <param name="Id">Theme ID.</param>
    /// <param name="Slug">Theme type slug.</param>
    public sealed record AnimeTheme(int Id, string? Slug);

    /// <summary>Entry representing an anime and its available themes.</summary>
    /// <param name="Title">Romanized anime title.</param>
    /// <param name="Slug">Anime URL slug ID.</param>
    /// <param name="Themes">List of themes associated with the anime.</param>
    public sealed record AnimeThemesEntry(TitleInfo? Title, string? Slug, List<AnimeTheme>? Themes);

    /// <summary>Entry representing a video and its audio link within a theme.</summary>
    /// <param name="Id">Video ID.</param>
    /// <param name="Basename">The original physical filename of the video.</param>
    /// <param name="Link">The direct video resource URL.</param>
    /// <param name="Audio">Associated audio stream link.</param>
    public sealed record ThemeVideoEntry(int Id, string? Basename, string? Link, AudioLink? Audio);

    /// <summary>Relay connection container for videos associated with a theme entry.</summary>
    /// <param name="Nodes">List of video nodes.</param>
    public sealed record EntryVideoConnection(List<ThemeVideoEntry>? Nodes);

    /// <summary>Entry representing a specific version or episode range for a theme.</summary>
    /// <param name="Version">Version number of the entry.</param>
    /// <param name="Episodes">Episode range string.</param>
    /// <param name="Nsfw">Not Safe For Work status flag.</param>
    /// <param name="Spoiler">Spoiler status flag.</param>
    /// <param name="Videos">Connection to associated video entries.</param>
    public sealed record ThemeAudioEntry(int Version, string? Episodes, bool Nsfw, bool Spoiler, EntryVideoConnection? Videos);

    /// <summary>Wrapper for theme metadata including song info and entry entries.</summary>
    /// <param name="Id">Theme ID.</param>
    /// <param name="Slug">Theme type slug.</param>
    /// <param name="Song">Song composition details.</param>
    /// <param name="Entries">List of theme entry versions and associations.</param>
    public sealed record ThemeWithAudioWrapper(int Id, string? Slug, SongInfo? Song, List<ThemeAudioEntry>? Entries);

    /// <summary>Anime entity containing themes for connection listings.</summary>
    /// <param name="Id">Anime ID.</param>
    /// <param name="Title">Title of the anime.</param>
    /// <param name="Season">Airing season enum string.</param>
    /// <param name="Year">Airing broadcast year.</param>
    /// <param name="Themes">Associated themes.</param>
    public sealed record AnimeThemeAnime(int Id, TitleInfo? Title, string? Season, int? Year, List<AnimeTheme>? Themes);

    /// <summary>Container for cursor-paginated anime list responses.</summary>
    /// <param name="Nodes">Page of anime entries.</param>
    /// <param name="PageInfo">Cursor pagination metadata.</param>
    public sealed record AnimeConnection(List<AnimeThemeAnime>? Nodes, CursorPageInfo? PageInfo);

    /// <summary>Response for cursor-paginated recent video queries.</summary>
    /// <param name="VideoConnection">The paginated recent video results container.</param>
    public sealed record RecentVideoConnectionResponse(RecentVideoConnection? VideoConnection);

    /// <summary>Container for cursor-paginated recent video entries.</summary>
    /// <param name="Nodes">Page of recent video entries.</param>
    /// <param name="PageInfo">Cursor pagination metadata.</param>
    public sealed record RecentVideoConnection(List<RecentVideoEntry>? Nodes, CursorPageInfo? PageInfo);

    /// <summary>Lightweight video entry returned by recent video connection queries.</summary>
    /// <param name="Id">The unique video ID.</param>
    /// <param name="Basename">Physical basename of the video file.</param>
    /// <param name="Link">The direct video resource URL.</param>
    /// <param name="Entries">Connection to associated theme entries.</param>
    public sealed record RecentVideoEntry(int Id, string? Basename, string? Link, VideoEntryConnection? Entries);

    #endregion
}
