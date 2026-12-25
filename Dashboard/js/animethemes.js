/**
 * @file animethemes.js
 * @description Dedicated logic for AnimeThemes VFS and Theme.mp3 generation on the Shoko Relay dashboard.
 */
(() => {
  const { base, element, esc, TOAST_MS, fetchJson, showToast, toastOperation, updatePlaybackTooltip, getData, summarizeResult, openModal, bindConfig } = window._sr;

  // #region Param Providers
  /**
   * Appends a parameter to URLSearchParams when its value is non-null and non-empty.
   * @param {URLSearchParams} params - The target search parameters collection.
   * @param {string} key - The parameter name.
   * @param {*} value - The parameter value.
   * @returns {void}
   */
  const setIfNotEmpty = (params, key, value) => {
    if (value != null && String(value) !== "") params.set(key, String(value));
  };

  /** @type {Object|null} Active dashboard configuration reference used to resolve persisted MP3 settings. */
  let activeAtConfig = null;

  /**
   * Collects MP3 generation parameters for the Action Dispatcher.
   * @returns {URLSearchParams} The compiled parameters.
   */
  window._sr.getAtParams = () => {
    const params = new URLSearchParams();
    ["path", "slug", "offset"].forEach((key) => setIfNotEmpty(params, key, element(`at-${key}`)?.value));
    const hasPath = !!params.get("path");
    const mode = Number(element("at-mp3-mode")?.value ?? activeAtConfig?.Playback?.AnimeThemesMp3GenerationMode ?? 2);
    const force = element("at-mp3-force")?.checked ?? !!activeAtConfig?.Playback?.AnimeThemesMp3Force;
    const batch = !hasPath || (element("at-mp3-batch")?.checked ?? activeAtConfig?.Playback?.AnimeThemesMp3Batch !== false);

    if (force) params.set("force", "true");
    if (batch) params.set("batch", "true");
    if (mode === 1) params.set("seasonal", "true");
    else if (mode === 2 && !hasPath) params.set("recent", String(activeAtConfig?.Playback?.AnimeThemesMp3RecentCount || 10));
    return params;
  };
  // #endregion

  // #region MP3 - State and UI
  /** @type {HTMLAudioElement|null} Reference to the active HTML5 Audio element. */
  let atAudio = null;
  /** @type {HTMLElement|null} Reference to the active 'Now Playing' toast element. */
  let nowPlayingToast = null;
  /** @type {string|null} The folder path of the currently playing theme. */
  let atCurrentFolder = null;

  const atTrack = element("at-progress-track");
  const atFill = element("at-progress-fill");

  /**
   * Dismiss the currently active 'Now Playing' toast notification if it exists.
   * @returns {void}
   */
  function dismissNowPlaying() {
    if (nowPlayingToast) {
      nowPlayingToast.click();
      nowPlayingToast = null;
    }
  }

  /**
   * Fetches metadata for a Theme.mp3 and displays a 'Now Playing' toast.
   * @param {string} folderPath - The folder path to query for theme headers.
   * @returns {Promise<void>}
   */
  async function showNowPlaying(folderPath) {
    try {
      const response = await fetch(`${base}/animethemes/mp3/stream?path=${encodeURIComponent(folderPath)}`, { method: "HEAD" });
      /**
       * Reads and URI-decodes an ID3 metadata response header.
       * @param {string} headerKey - The HTTP response header name.
       * @returns {string} The decoded header value, or an empty string if absent.
       */
      const getHeader = (headerKey) => {
        const value = response.headers.get(headerKey);
        if (!value) return "";
        try {
          return decodeURIComponent(value);
        } catch {
          return value;
        }
      };
      const title = getHeader("X-Theme-Title");
      if (!title) return;
      const slug = getHeader("X-Theme-Slug");
      const artist = getHeader("X-Theme-Artist");
      const album = getHeader("X-Theme-Album");
      let html = `<span class="np-line title">${esc(title)}</span>${artist ? `<span class="np-line artist">${esc(artist)}</span>` : ""}`;
      const meta = [album, slug].filter(Boolean).map(esc).join(" \u2014 ");
      if (meta) html += `<small class="np-line">${meta}</small>`;
      dismissNowPlaying();
      nowPlayingToast = showToast(html, "info", 0, "now-playing");
    } catch {}
  }

  /**
   * Synchronizes the MP3 playback UI states with the audio object.
   * @returns {void}
   */
  function syncPlaybackUI() {
    const isEnabled = element("at-playback")?.getAttribute("aria-pressed") === "true";
    const isActive = isEnabled && atAudio?.src && !atAudio.ended;
    atTrack?.classList.toggle("active", isActive);
    atTrack?.classList.toggle("paused", atAudio?.paused);
    if (!isActive && atFill) atFill.style.width = "0%";
    const playBtn = element("at-play");
    if (playBtn) {
      const isPlaying = atAudio && !atAudio.paused && !atAudio.ended;
      playBtn.setAttribute("data-state", isPlaying ? "playing" : "idle");
      updatePlaybackTooltip(playBtn);
    }
  }
  // #endregion

  // #region MP3 - Playback
  /**
   * Stream and play a Theme.mp3 in the background.
   * @param {string} folderPath - The folder containing the Theme.mp3 to stream.
   * @returns {Promise<void>}
   */
  async function playThemeMp3(folderPath) {
    if (element("at-playback")?.getAttribute("aria-pressed") !== "true" || !folderPath) return;
    if (!atAudio) {
      atAudio = new Audio();
      atAudio.volume = 0.5;
      atAudio.ontimeupdate = () => atFill && (atFill.style.width = (atAudio.currentTime / atAudio.duration) * 100 + "%");
      ["play", "pause"].forEach((event) => atAudio.addEventListener(event, syncPlaybackUI));
      atAudio.onended = async () => {
        syncPlaybackUI();
        if (element("at-mode")?.getAttribute("data-mode") === "shuffle") {
          const response = await fetchJson(base + "/animethemes/mp3/random");
          const randomData = getData(response);
          if (randomData?.path) playThemeMp3(randomData.path);
        } else dismissNowPlaying();
      };
    }
    atAudio.src = `${base}/animethemes/mp3/stream?path=${encodeURIComponent(folderPath)}`;
    atAudio.loop = element("at-mode")?.getAttribute("data-mode") === "loop";
    atAudio.play().catch(() => {});
    atCurrentFolder = folderPath;
    showNowPlaying(folderPath);
  }
  // #endregion

  // #region MP3 - Configuration
  /**
   * Initialize AnimeThemes config bindings.
   * @param {Object} config - The current config object.
   * @param {Function} persist - Async function to save config changes.
   * @returns {void}
   */
  window._sr.initAtConfig = (config, persist) => {
    activeAtConfig = config;
    const playback = element("at-playback");
    const modeButton = element("at-mode");
    const playButton = element("at-play");

    bindConfig("at-mp3-mode", "Playback.AnimeThemesMp3GenerationMode", config, persist, "number");
    bindConfig("at-mp3-force", "Playback.AnimeThemesMp3Force", config, persist, "check");
    bindConfig("at-mp3-batch", "Playback.AnimeThemesMp3Batch", config, persist, "check");

    /**
     * Retrieves a nested configuration value by dot-delimited path.
     * @param {string} path - The dot-delimited property path.
     * @returns {*} The resolved property value.
     */
    const getValue = (path) => window._sr.getValueByPath(config, path);

    if (playback) {
      /**
       * Synchronizes playback control visibility and UI state.
       * @param {boolean} isVisible - Whether playback controls should be visible.
       * @returns {void}
       */
      const sync = (isVisible) => {
        if (playButton) playButton.hidden = !isVisible;
        if (modeButton) modeButton.hidden = !isVisible;
        syncPlaybackUI();
      };

      const isEnabled = !!getValue("Playback.AnimeThemesMp3Playback");
      playback.setAttribute("aria-pressed", isEnabled);
      sync(isEnabled);

      playback.onclick = async () => {
        const nextPressed = playback.getAttribute("aria-pressed") !== "true";
        playback.setAttribute("aria-pressed", nextPressed);
        sync(nextPressed);

        if (!nextPressed && atAudio) {
          atAudio.pause();
          atAudio.removeAttribute("src");
          atAudio.load();
          atCurrentFolder = null;
          dismissNowPlaying();
        }

        window._sr.setValueByPath(config, "Playback.AnimeThemesMp3Playback", nextPressed);
        await persist(config);
      };
    }

    if (modeButton) {
      const currentMode = getValue("Playback.AnimeThemesMp3Mode") || "loop";
      modeButton.setAttribute("data-mode", currentMode);
      updatePlaybackTooltip(modeButton);

      modeButton.onclick = async () => {
        const nextMode = window._sr.cycleMode(modeButton.getAttribute("data-mode"), ["loop", "shuffle", "off"]);
        modeButton.setAttribute("data-mode", nextMode);
        updatePlaybackTooltip(modeButton);
        if (atAudio) atAudio.loop = nextMode === "loop";
        window._sr.setValueByPath(config, "Playback.AnimeThemesMp3Mode", nextMode);
        await persist(config);
      };
    }

    if (playButton) {
      playButton.onclick = async () => {
        if (atAudio?.src && (atAudio.paused || atAudio.ended)) {
          if (atAudio.ended) atAudio.currentTime = 0;
          atAudio.play();
          if (atCurrentFolder) showNowPlaying(atCurrentFolder);
        } else {
          const response = await fetchJson(base + "/animethemes/mp3/random");
          const randomData = getData(response);
          randomData?.path ? playThemeMp3(randomData.path) : showToast("No Theme.mp3 Files Found", "error", TOAST_MS);
        }
      };
    }
  };
  // #endregion

  // #region Actions Registry
  /**
   * Plays the first available Theme.mp3 from a completed batch MP3 result when the miniplayer is enabled.
   * @param {Object} payload - The batch response envelope or inner data object.
   * @returns {void}
   */
  window._sr.playBatchMp3Result = (payload) => {
    const data = payload?.data ?? payload;
    const items = data?.items || [];
    const playItem = items.find((item) => item.status === "ok") || (items.length === 1 && items[0].status === "skipped" && items[0].skipReason === "exists" ? items[0] : null);
    if (playItem?.folder) playThemeMp3(playItem.folder);
  };

  Object.assign(window._sr.actions, {
    /**
     * Action for generating series Theme.mp3 files and triggering playback.
     * @param {HTMLElement} [button] - The button element that triggered the action.
     * @returns {Promise<string|void>} Returns "queued" when enqueued as a batch job; otherwise undefined.
     */
    atMp3Build: async (button) => {
      const queryParams = window._sr.getAtParams();
      const isBatch = queryParams.get("batch") === "true";
      const label = "AnimeThemes MP3";
      const toastKey = button?.id || label;

      if (isBatch) queryParams.set("queue", "true");
      else showToast(`${label}: Generating...`, "info", TOAST_MS, toastKey);

      const response = await fetchJson(`${base}/animethemes/mp3?${queryParams}`);
      const responseData = getData(response);
      const responseStatus = (response.data?.status || "").toLowerCase();
      if (responseStatus === "queued") {
        toastOperation(response, label, { key: toastKey });
        return "queued";
      }

      const status = responseData?.status;
      const message = responseData?.message;
      const skipReason = responseData?.skipReason;
      const folder = responseData?.folder || queryParams.get("path");

      let summary = summarizeResult(response).text;
      let isNoTheme = false;

      // Handle specific skip scenarios for user-friendly feedback
      if (status === "skipped") {
        if (skipReason === "exists") {
          summary = `Skipped: "${folder}" already contains a Theme.mp3`;
        } else if (skipReason === "not-found") {
          summary = "Skipped: No theme found for this series";
          isNoTheme = true;
        } else {
          summary = message || "Skipped";
        }
      } else if (status === "error") {
        summary = message || "Unknown error";
      }

      if (response.isOk || status === "skipped") {
        toastOperation(response, label, {
          summary: summary || status || "Complete",
          hideOnSucceed: isBatch ? 0 : TOAST_MS,
          type: isNoTheme ? "warning" : undefined,
          key: toastKey,
        });

        // Trigger playback side effect if a theme exists locally (or play first downloaded theme from a batch)
        if (!isBatch && (status === "ok" || (status === "skipped" && skipReason === "exists"))) {
          if (folder) playThemeMp3(folder);
        } else if (isBatch) {
          window._sr.playBatchMp3Result(responseData);
        }
      } else {
        toastOperation(response, label, { summary, hideOnSucceed: 0, key: toastKey });
      }
    },
  });
  // #endregion

  // #region WebM - Downloader
  /**
   * Initializes the AnimeThemes Downloader modal controls and section download handlers.
   * @returns {void}
   */
  function initWebmDownloaderModal() {
    const triggerButton = element(window._sr.tasks.atWebmDownload);
    const modal = element("webm-download-modal");
    if (!triggerButton || !modal) return;

    const seasonButton = element("at-dl-season-btn");
    const nameInput = element("at-dl-name");
    const nameButton = element("at-dl-name-btn");
    const recentButton = element("at-dl-recent-btn");
    const cancelButton = element("at-dl-cancel");

    /**
     * Synchronizes the enabled state for the name filter download button based on active input value.
     * @returns {void}
     */
    const updateButtonStates = () => {
      if (nameButton) nameButton.disabled = !nameInput?.value.trim();
    };

    if (nameInput) nameInput.oninput = updateButtonStates;

    let closeModal = () => {};

    /**
     * Closes the downloader modal and executes a WebM download task under the shared dashboard task runner.
     * @param {URLSearchParams} queryParams - The query parameters for the download request.
     * @returns {void}
     */
    const startDownload = (queryParams) => {
      closeModal();
      window._sr.runAction(triggerButton, async () => {
        queryParams.set("queue", "true");
        const response = await fetchJson(`${base}/animethemes/webm/download?${queryParams}`, { method: "POST" });
        toastOperation(response, "WebM Download", { key: triggerButton.id });
        return response.data?.status;
      });
    };

    if (seasonButton) {
      seasonButton.onclick = () => startDownload(new URLSearchParams({ season: "current" }));
    }

    if (nameButton) {
      nameButton.onclick = () => {
        const animeName = nameInput?.value.trim();
        if (animeName) startDownload(new URLSearchParams({ name: animeName }));
      };
    }

    if (recentButton) {
      recentButton.onclick = () => startDownload(new URLSearchParams({ recent: "10" }));
    }

    triggerButton.onclick = () => {
      updateButtonStates();
      closeModal = window._sr.openModal(modal);
      if (cancelButton) cancelButton.onclick = closeModal;
    };
  }
  // #endregion

  // #region Initialization
  /**
   * Initializes real-time input sanitization event listeners for the Slug and Offset fields.
   * @returns {void}
   */
  function initAtSanitizers() {
    const slugInput = element("at-slug");
    if (slugInput) {
      slugInput.oninput = () => {
        slugInput.value = slugInput.value.replace(/[^a-zA-Z0-9-]/g, "").toUpperCase();
      };
    }

    const offsetInput = element("at-offset");
    if (offsetInput) {
      offsetInput.oninput = () => {
        offsetInput.value = offsetInput.value.replace(/[^0-9]/g, "");
      };
    }
  }

  if (atTrack) {
    atTrack.onclick = (event) => {
      if (atAudio?.duration && isFinite(atAudio.duration)) atAudio.currentTime = ((event.clientX - atTrack.getBoundingClientRect().left) / atTrack.offsetWidth) * atAudio.duration;
    };
    atTrack.onmousedown = (event) => {
      if (event.button === 1 && atAudio?.src) {
        event.preventDefault();
        atAudio.paused ? atAudio.play() : atAudio.pause();
      }
    };
  }

  /**
   * Initializes the Theme.mp3 Generation Settings modal open and close handlers.
   * @returns {void}
   */
  function initMp3SettingsModal() {
    const triggerButton = element("at-mp3-settings");
    const modal = element("at-mp3-settings-modal");
    const closeButton = element("at-mp3-settings-close");
    if (!triggerButton || !modal) return;

    triggerButton.onclick = () => {
      const closeModal = openModal(modal);
      if (closeButton) closeButton.onclick = closeModal;
    };
  }

  initAtSanitizers(); // Initialize sanitizers immediately on script load
  initMp3SettingsModal();
  initWebmDownloaderModal();
  // #endregion
})();
