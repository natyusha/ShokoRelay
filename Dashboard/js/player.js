/**
 * @file player.js
 * @description Video engine, controls, hotkeys, and bootstrap logic for the Shoko Relay stand-alone AnimeThemes VFS video player.
 */
(() => {
  const { base, shokoBase, configUrl, element, fetchJson, setTooltip, unwrapConfig, setValueByPath, openModal, updatePlaybackTooltip, saveSettings, getData, createPlayerTree } = window._sr;

  // DOM Elements
  /** @type {HTMLElement} */ const playerTime = element("time-display");
  /** @type {HTMLElement} */ const playerVolText = element("volume-text");
  /** @type {HTMLElement} */ const playerFullscreenBtn = element("fullscreen");
  /** @type {HTMLElement} */ const playerCloseBtn = element("close-session");
  /** @type {HTMLElement} */ const playerMuteBtn = element("volume-icon");
  /** @type {HTMLVideoElement} */ const playerVideo = element("video");
  /** @type {HTMLElement} */ const playerContainer = playerVideo.parentElement;
  /** @type {HTMLElement} */ const playerVideoBtn = element("video-toggle");
  /** @type {HTMLElement} */ const playerNextBtn = element("next");
  /** @type {HTMLElement} */ const playerModeBtn = element("mode");
  /** @type {HTMLElement} */ const playerTitle = element("title");
  /** @type {HTMLElement} */ const playerAnime = element("anime");
  /** @type {HTMLElement} */ const playerAnidb = element("anidb");
  /** @type {HTMLElement} */ const playerNowPlayingFav = element("now-playing-fav");
  /** @type {HTMLElement} */ const playerLocateBtn = element("locate-current");
  /** @type {HTMLElement} */ const playerFill = element("player-progress-fill");
  /** @type {HTMLElement} */ const playerTrack = element("player-progress-track");
  /** @type {HTMLElement} */ const helpModal = element("player-help-modal");

  /** @type {Function|null} Reference to the active modal close callback to support toggle hotkeys. */
  let activeModalClose = null;
  /** @type {string} The relative VFS path of the currently playing theme. */
  let currentWebmPath = "";
  /** @type {number|null} Reference to the active requestAnimationFrame for the progress bar. */
  let progressFrameId;
  /** @type {string} Local storage key for persisting the currently playing path. */
  const PATH_KEY = "player-current-path";

  /** @type {Set<string>} Track played paths during shuffle to ensure a full cycle before repeats. */
  const shuffleHistory = new Set();
  /** @type {string[]} The specific sequence of paths played during this shuffle session. */
  let navigationStack = [];
  /** @type {number} Current position in the navigationStack. */
  let stackIndex = -1;
  /** @type {string} Used to detect filter changes for history reset. */
  let lastFilterValue = "";
  /** @type {number|null} Reference to the timeout that triggers the idle state. */
  let idleTimer;

  // #region Helpers
  /**
   * Determines whether the current session is permitted to modify server-persisted player state such as favourites and playback mode.
   * @returns {boolean} True if authentication is disabled or the user is an authenticated administrator.
   */
  const canModifyServerState = () => {
    const auth = window._sr.authState;
    return !!auth && (!auth.required || !!auth.authenticated);
  };

  /**
   * Updates the disabled state and tooltips of favourite controls based on the current authentication state.
   * @returns {void}
   */
  const syncFavouriteControls = () => {
    const allowed = canModifyServerState();
    element("player")?.classList.toggle("fav-disabled", !allowed);
    if (playerNowPlayingFav) {
      playerNowPlayingFav.setAttribute("aria-disabled", String(!allowed));
      playerNowPlayingFav.title = allowed ? "Favourite" : "Authentication required to modify favourites";
    }
  };

  /**
   * Resets the idle timer and reveals the UI, suspending it if hovering over controls.
   * @param {MouseEvent} event - The mouse movement event.
   * @returns {void}
   */
  const resetIdle = (event) => {
    playerContainer.classList.remove("idle");
    clearTimeout(idleTimer);
    if (!event.target.closest(".ui-btn, #player-progress-track, #volume-text")) idleTimer = setTimeout(() => playerContainer.classList.add("idle"), 2000);
  };

  /**
   * Toggles the visibility of the video element to save system resources in audio-only mode.
   * @returns {void}
   */
  function toggleVideo() {
    if (!playerVideo) return;
    const isOff = playerVideoBtn.getAttribute("data-state") === "on";
    const newState = isOff ? "off" : "on";
    playerVideoBtn.setAttribute("data-state", newState);
    setTooltip(playerVideoBtn, `Turn Video ${isOff ? "On" : "Off"}`);
    playerContainer.classList.toggle("video-off", isOff);
    localStorage.setItem("player-video-state", newState);
  }

  /**
   * Converts a numeric time in seconds to a human-readable M:SS format.
   * @param {number} totalSeconds - The time in seconds.
   * @returns {string} The formatted duration string.
   */
  const formatTime = (totalSeconds) => {
    if (isNaN(totalSeconds)) return "0:00";
    const minutes = Math.floor(totalSeconds / 60);
    const seconds = Math.floor(totalSeconds % 60);
    return `${minutes}:${seconds < 10 ? "0" : ""}${seconds}`;
  };

  /**
   * Updates the visual progress bar fill width.
   * @returns {void}
   */
  const syncProgressUI = () => {
    if (playerFill && playerVideo.duration) playerFill.style.width = `${(playerVideo.currentTime / playerVideo.duration) * 100}%`;
  };

  /**
   * Adjusts current video playback time by a relative delta in seconds and updates the progress bar.
   * @param {number} deltaSeconds - Signed seconds offset to apply.
   * @param {boolean} [pauseFirst=false] - Whether to pause playback before seeking (frame stepping).
   * @returns {void}
   */
  const seek = (deltaSeconds, pauseFirst = false) => {
    if (!playerVideo?.src) return;
    if (pauseFirst) {
      playerVideo.pause();
      if (!Number.isFinite(playerVideo.duration)) return;
      playerVideo.currentTime = Math.max(0, Math.min(playerVideo.duration, playerVideo.currentTime + deltaSeconds));
      return;
    }
    playerVideo.currentTime += deltaSeconds;
    syncProgressUI();
  };

  /**
   * Adjusts video volume in clamped 0.00-1.00 increments, unmuting when raising volume.
   * @param {number} delta - Signed volume step (e.g. 0.05 or -0.05).
   * @returns {void}
   */
  const adjustVolume = (delta) => {
    if (!playerVideo) return;
    if (playerVideo.muted && delta > 0) playerVideo.muted = false;
    playerVideo.volume = Math.max(0, Math.min(1, Math.round((playerVideo.volume + delta) * 100) / 100));
  };

  /**
   * Synchronizes the volume percentage text and updates icon switching level.
   * @returns {void}
   */
  const syncVolumeUI = () => {
    if (!playerVideo) return;
    const volume = playerVideo.volume;
    const isMuted = playerVideo.muted || volume === 0;
    if (playerVolText) playerVolText.textContent = isMuted ? "Muted" : `${Math.round(volume * 100)}%`;
    if (playerMuteBtn) setTooltip(playerMuteBtn, isMuted ? "Unmute" : "Mute");
    if (playerContainer) playerContainer.dataset.volumeLevel = isMuted ? "mute" : volume > 0.66 ? "high" : volume > 0.33 ? "med" : "low";
    localStorage.setItem("player-volume", volume);
    localStorage.setItem("player-muted", playerVideo.muted);
  };

  /**
   * Toggles the help modal visibility, safely managing event listeners via the close callback.
   * @returns {void}
   */
  const toggleHelpModal = () => {
    if (activeModalClose) activeModalClose();
    else activeModalClose = openModal(helpModal, () => (activeModalClose = null));
  };

  /**
   * Resets the navigation stack and history tracking.
   * @returns {void}
   */
  const resetNavigationHistory = () => {
    shuffleHistory.clear();
    navigationStack = [];
    stackIndex = -1;
  };

  /**
   * Standard toggle for browser fullscreen API.
   * @returns {void}
   */
  const toggleFullscreen = () => (!document.fullscreenElement ? playerContainer.requestFullscreen().catch(() => {}) : document.exitFullscreen());

  /**
   * Configures a header metadata link element's text, tooltip, href, clickability, and optional color.
   * @param {HTMLAnchorElement|null} anchor - Target header anchor element.
   * @param {string} href - Destination URL or "#" when inactive.
   * @param {string} text - Visible link text.
   * @param {string} [color=""] - Optional explicit CSS color override.
   * @param {boolean} [isMissing=false] - Whether to apply the missing-collection styling class.
   * @returns {void}
   */
  const setHeaderLink = (anchor, href, text, color = "", isMissing = false) => {
    if (!anchor) return;
    const isActive = href !== "#";
    anchor.textContent = text;
    setTooltip(anchor, isActive && anchor.dataset.tooltipOverflowOnly ? text : "");
    anchor.href = href;
    anchor.style.pointerEvents = isActive ? "auto" : "none";
    anchor.style.color = color;
    anchor.classList.toggle("tree-missing", isMissing);
  };

  /**
   * Resets player header metadata text, links, and icon states to their idle defaults.
   * @returns {void}
   */
  const resetPlayerHeader = () => {
    if (playerTitle) {
      playerTitle.textContent = "AnimeThemes: VFS Video Player";
      setTooltip(playerTitle, playerTitle.textContent);
    }
    setHeaderLink(playerAnime, "#", "Select a theme to begin...");
    setHeaderLink(playerAnidb, "#", "");
    if (playerNowPlayingFav) {
      playerNowPlayingFav.style.pointerEvents = "none";
      playerNowPlayingFav.classList.remove("favourited");
    }
    if (playerLocateBtn) playerLocateBtn.style.pointerEvents = "none";
  };
  // #endregion

  // #region Player Engine
  /** @type {Object} Initialized player tree controller handling filtering, rendering, favourites, and live polling. */
  const playerTreeApi = createPlayerTree({
    getCurrentPath: () => currentWebmPath,
    canModifyServerState,
    onSelectTheme: (path) => {
      resetNavigationHistory();
      playFile(path);
    },
    onFavouriteChanged: (videoId, isFav) => {
      if (playerNowPlayingFav && playerTreeApi.findItemByPath(currentWebmPath)?.videoId === videoId) playerNowPlayingFav.classList.toggle("favourited", isFav);
    },
  });

  /**
   * Sets the video source, updates header metadata, highlights, and saves the active path.
   * @param {string} path - The relative VFS path to the WebM file.
   * @returns {void}
   */
  function playFile(path) {
    if (!playerVideo) return;
    currentWebmPath = path;
    localStorage.setItem(PATH_KEY, path);
    const streamUrl = `${base}/animethemes/webm/stream?path=${encodeURIComponent(path)}`;
    playerVideo.onerror = async () => {
      playerVideo.onerror = null;
      try {
        const verifyResponse = await fetch(`${base}/auth/verify?player=true`);
        if ((verifyResponse.status === 401 || verifyResponse.status === 403) && (await window._sr.ensureAuth?.({ dismissable: false })) && currentWebmPath === path) {
          playerVideo.src = streamUrl;
          playerVideo.play().catch(() => {});
        }
      } catch {}
    };
    playerVideo.src = streamUrl;
    playerVideo.play().catch(() => {});

    const item = playerTreeApi.findItemByPath(path);
    if (!item) {
      resetPlayerHeader();
    } else {
      if (playerTitle) {
        playerTitle.textContent = item.file;
        setTooltip(playerTitle, item.file);
      }
      if (playerNowPlayingFav) {
        playerNowPlayingFav.style.pointerEvents = "auto";
        playerNowPlayingFav.classList.toggle("favourited", playerTreeApi.isFavourite(item.videoId));
        playerNowPlayingFav.onclick = (event) => {
          event.stopPropagation();
          if (canModifyServerState()) playerTreeApi.toggleFavourite(item.videoId);
        };
      }
      if (playerLocateBtn) playerLocateBtn.style.pointerEvents = "auto";
      setHeaderLink(
        playerAnime,
        item.seriesId ? `${shokoBase}/webui/collection/series/${item.seriesId}/overview` : "#",
        item.series,
        item.seriesId ? "" : "var(--text-color)",
        item.group === playerTreeApi.MISSING_LABEL,
      );
      setHeaderLink(playerAnidb, item.anidbId ? `https://anidb.net/a${item.anidbId}` : "#", item.anidbId ? `[a${item.anidbId}]` : "");
    }
    playerTreeApi.setActivePath(path);
  }

  /**
   * Calculates and plays the next or previous track based on shuffle history and direction.
   * @param {boolean} [isShuffle=false] - Whether to use shuffle-based random selection.
   * @param {number} [direction=1] - Playback direction (1 for next, -1 for previous).
   * @returns {void}
   */
  function playMove(isShuffle = false, direction = 1) {
    const items = playerTreeApi.getFilteredItems();
    if (items.length === 0) return;

    const currentFilter = playerTreeApi.getFilterValue();
    if (currentFilter !== lastFilterValue) {
      resetNavigationHistory();
      lastFilterValue = currentFilter;
    }

    if (isShuffle) {
      if (navigationStack.length === 0 && currentWebmPath) {
        navigationStack.push(currentWebmPath);
        shuffleHistory.add(currentWebmPath);
        stackIndex = 0;
      }

      if (direction === 1) {
        if (stackIndex < navigationStack.length - 1) {
          stackIndex++;
        } else {
          let pool = items.filter((item) => !shuffleHistory.has(item.path));
          if (pool.length === 0) {
            shuffleHistory.clear();
            pool = items;
          }
          if (pool.length > 1) pool = pool.filter((item) => item.path !== currentWebmPath);
          const selectedItem = pool[crypto.getRandomValues(new Uint32Array(1))[0] % pool.length];
          navigationStack.push(selectedItem.path);
          shuffleHistory.add(selectedItem.path);
          stackIndex = navigationStack.length - 1;
        }
      } else if (direction === -1) {
        if (stackIndex > 0) stackIndex--;
        else return;
      }
      playFile(navigationStack[stackIndex]);
    } else {
      resetNavigationHistory();
      const currentIndex = items.findIndex((item) => item.path === currentWebmPath);
      playFile(items[(currentIndex + direction + items.length) % items.length].path);
    }
  }

  /**
   * Updates the data-state attribute of the play button.
   * @returns {void}
   */
  function syncPlaybackUI() {
    if (!playerNextBtn) return;
    const isPlaying = playerVideo && !playerVideo.paused && !playerVideo.ended;
    playerNextBtn.setAttribute("data-state", isPlaying ? "playing" : "idle");
    updatePlaybackTooltip(playerNextBtn);
  }

  /**
   * Toggles or cycles the playback mode on the dashboard and persists it to the server.
   * @param {number} [direction=1] - Cycle direction (1 for forward, -1 for backward).
   * @returns {Promise<void>}
   */
  async function updateMode(direction = 1) {
    if (!playerModeBtn) return;
    const nextMode = window._sr.cycleMode(playerModeBtn.getAttribute("data-mode") || "off", ["loop", "shuffle", "next", "off"], direction);
    playerModeBtn.setAttribute("data-mode", nextMode);
    updatePlaybackTooltip(playerModeBtn);
    resetNavigationHistory();

    if (!canModifyServerState()) {
      localStorage.setItem("player-playback-mode", nextMode);
      return;
    }

    const response = await fetchJson(configUrl);
    if (response.isOk) {
      const config = unwrapConfig(getData(response));
      setValueByPath(config, "Playback.AnimeThemesWebmMode", nextMode);
      await saveSettings(config);
    }
  }
  // #endregion

  // #region Initialization
  if (playerVideo) {
    const savedVolume = localStorage.getItem("player-volume");
    const savedMuted = localStorage.getItem("player-muted");
    if (savedVolume !== null) playerVideo.volume = parseFloat(savedVolume);
    if (savedMuted !== null) playerVideo.muted = savedMuted === "true";

    ["play", "pause", "ended", "loadstart"].forEach((event) => playerVideo.addEventListener(event, syncPlaybackUI));

    /**
     * Drives smooth requestAnimationFrame updates for the playback progress bar while playing.
     * @returns {void}
     */
    const updateProgressLoop = () => {
      syncProgressUI();
      if (!playerVideo.paused && !playerVideo.ended) progressFrameId = requestAnimationFrame(updateProgressLoop);
    };

    playerContainer.onmousemove = resetIdle;
    playerContainer.onmouseleave = () => {
      playerContainer.classList.remove("idle");
      clearTimeout(idleTimer);
    };

    playerVideo.addEventListener("play", () => {
      playerTrack?.classList.remove("paused");
      cancelAnimationFrame(progressFrameId);
      progressFrameId = requestAnimationFrame(updateProgressLoop);
    });

    playerVideo.addEventListener("pause", () => {
      playerTrack?.classList.add("paused");
      cancelAnimationFrame(progressFrameId);
    });

    playerVideo.addEventListener("ended", () => {
      playerTrack?.classList.add("paused");
      cancelAnimationFrame(progressFrameId);
      const playbackMode = playerModeBtn?.getAttribute("data-mode");
      setTimeout(() => {
        if (playbackMode === "loop") {
          playerVideo.currentTime = 0;
          playerVideo.play().catch(() => {});
        } else if (playbackMode === "shuffle" || playbackMode === "next") playMove(playbackMode === "shuffle", 1);
      }, 0);
    });

    playerVideo.addEventListener("volumechange", syncVolumeUI);
    playerVideo.addEventListener("timeupdate", () => {
      if (playerTime && playerVideo.duration) playerTime.textContent = `${formatTime(playerVideo.currentTime)} / ${formatTime(playerVideo.duration)}`;
      if (playerVideo.paused) syncProgressUI();
    });

    playerVideo.onclick = () => playerVideo.src && (playerVideo.paused ? playerVideo.play() : playerVideo.pause());
    playerVideo.ondblclick = toggleFullscreen;

    if (playerTrack) {
      /**
       * Seeks the video element proportionally to the pointer's horizontal position along the progress track.
       * @param {MouseEvent} event - The pointer event over the progress track.
       * @returns {void}
       */
      const updateSeek = (event) => {
        if (!playerVideo.duration) return;
        const bounds = playerTrack.getBoundingClientRect();
        playerVideo.currentTime = Math.max(0, Math.min(1, (event.clientX - bounds.left) / bounds.width)) * playerVideo.duration;
        if (playerVideo.paused) syncProgressUI();
      };
      playerTrack.onmousedown = (event) => {
        if (event.button === 1 && playerVideo.src) {
          event.preventDefault();
          playerVideo.paused ? playerVideo.play() : playerVideo.pause();
        } else if (event.button === 0) {
          updateSeek(event);
          const onMouseUp = () => {
            window.removeEventListener("mousemove", updateSeek);
            window.removeEventListener("mouseup", onMouseUp);
          };
          window.addEventListener("mousemove", updateSeek);
          window.addEventListener("mouseup", onMouseUp);
        }
      };
    }

    /**
     * Handles mouse wheel scrolling over volume controls to adjust playback volume.
     * @param {WheelEvent} event - The wheel event.
     * @returns {void}
     */
    const onVolumeWheel = (event) => {
      event.preventDefault();
      event.stopPropagation();
      resetIdle(event);
      adjustVolume(event.deltaY < 0 ? 0.05 : -0.05);
    };

    if (playerMuteBtn) {
      playerMuteBtn.onclick = (event) => {
        event.stopPropagation();
        if (playerVideo.src) playerVideo.muted = !playerVideo.muted;
      };
      playerMuteBtn.addEventListener("wheel", onVolumeWheel, { passive: false });
    }

    if (playerVolText) {
      playerVolText.onclick = (event) => event.stopPropagation();
      playerVolText.addEventListener("wheel", onVolumeWheel, { passive: false });
    }

    if (playerModeBtn) playerModeBtn.onclick = () => updateMode(1);

    if (playerNextBtn) {
      playerNextBtn.onclick = () => {
        if (playerVideo.src && (playerVideo.ended || playerVideo.paused)) {
          if (playerVideo.ended) playerVideo.currentTime = 0;
          playerVideo.play();
        } else playMove(playerModeBtn?.getAttribute("data-mode") === "shuffle", 1);
      };
    }

    if (playerFullscreenBtn) playerFullscreenBtn.onclick = toggleFullscreen;
    document.addEventListener("fullscreenchange", () => {
      const isFullscreen = !!document.fullscreenElement;
      playerFullscreenBtn.setAttribute("data-state", isFullscreen ? "fullscreen" : "idle");
      setTooltip(playerFullscreenBtn, isFullscreen ? "Exit Fullscreen" : "Fullscreen");
    });

    if (playerCloseBtn) {
      playerCloseBtn.onclick = () => {
        playerVideo.pause();
        playerVideo.removeAttribute("src");
        playerVideo.load();
        localStorage.removeItem(PATH_KEY);
        currentWebmPath = "";

        resetPlayerHeader();
        playerTreeApi.setActivePath("");
        if (playerFill) playerFill.style.width = "0%";
        if (playerTime) playerTime.textContent = "0:00 / 0:00";
      };
    }

    if (playerLocateBtn) playerLocateBtn.onclick = () => playerTreeApi.locatePath(currentWebmPath);
    const helpOpenBtn = element("help-open");
    if (helpOpenBtn) helpOpenBtn.onclick = toggleHelpModal;

    if (playerVideoBtn) {
      const savedVideoState = localStorage.getItem("player-video-state") || "on";
      playerVideoBtn.setAttribute("data-state", savedVideoState);
      setTooltip(playerVideoBtn, savedVideoState === "on" ? "Turn Video Off" : "Turn Video On");
      playerContainer.classList.toggle("video-off", savedVideoState === "off");
      playerVideoBtn.onclick = (event) => {
        event.stopPropagation();
        toggleVideo();
      };
    }

    window.addEventListener("keydown", (event) => {
      if (event.ctrlKey || event.metaKey || event.altKey) return;
      if (document.activeElement.tagName === "INPUT" || document.activeElement.tagName === "TEXTAREA" || document.querySelector(".modal-overlay.open")) return;
      const key = event.key.toLowerCase();
      const handledKeys = [" ", "k", "arrowleft", "arrowright", "j", "l", ",", ".", "b", "n", ";", "'", "arrowdown", "arrowup", "m", "f", "v", "r", "g", "h", "?", "q"];
      if (!handledKeys.includes(key)) return;
      event.preventDefault();
      const isShuffle = playerModeBtn?.getAttribute("data-mode") === "shuffle";
      // prettier-ignore
      switch (key) {
        case " ": case "k": if (playerVideo.src) { if (playerVideo.ended) { playerVideo.currentTime = 0; playerVideo.play(); } else { playerVideo.paused ? playerVideo.play() : playerVideo.pause(); } } else playMove(isShuffle, 1); break;
        case "arrowleft": seek(-5); break;
        case "arrowright": seek(5); break;
        case "j": seek(-10); break;
        case "l": seek(10); break;
        case ",": seek(-1 / 24, true); break;
        case ".": seek(1 / 24, true); break;
        case "b": playMove(isShuffle, -1); break;
        case "n": playMove(isShuffle, 1); break;
        case ";": updateMode(1); break;
        case "'": playerTreeApi.toggleFolderView(); break;
        case "arrowdown": adjustVolume(-0.05); break;
        case "arrowup": adjustVolume(0.05); break;
        case "m": if (playerVideo.src) playerVideo.muted = !playerVideo.muted; break;
        case "f": toggleFullscreen(); break;
        case "v": toggleVideo(); break;
        case "r": if (playerVideo.src) { playerVideo.currentTime = 0; playerVideo.play().catch(() => {}); } break;
        case "g": playerTreeApi.locatePath(currentWebmPath); break;
        case "h": { const favItem = playerTreeApi.findItemByPath(currentWebmPath); if (favItem) playerTreeApi.toggleFavourite(favItem.videoId); break; }
        case "?": toggleHelpModal(); break;
        case "q": playerCloseBtn?.click(); break;
      }
    });

    (async () => {
      await window._sr.authReady;
      syncFavouriteControls();
      playerTreeApi.showLoading();

      const summaryPromise = fetch(base + "/animethemes/webm/tree?summary=true").catch(() => null);
      const fullPromise = fetch(base + "/animethemes/webm/tree").catch(() => null);

      const summaryResponse = await summaryPromise;
      const summaryPayload = summaryResponse?.ok ? await summaryResponse.json().catch(() => null) : null;
      if (summaryPayload) {
        playerTreeApi.applySummaryPayload(summaryPayload);
        if (playerModeBtn) {
          const summaryMode = canModifyServerState() ? summaryPayload.playbackMode || "off" : localStorage.getItem("player-playback-mode") || summaryPayload.playbackMode || "off";
          playerModeBtn.setAttribute("data-mode", summaryMode);
          updatePlaybackTooltip(playerModeBtn);
        }
      }

      const treeRawResponse = await fullPromise;
      const treePayload = treeRawResponse?.ok ? await treeRawResponse.json().catch(() => null) : null;
      if (treeRawResponse?.ok && treePayload) {
        playerTreeApi.applyPayload(treePayload, !!summaryPayload);

        const savedPath = localStorage.getItem(PATH_KEY);
        if (savedPath && playerTreeApi.findItemByPath(savedPath)) {
          currentWebmPath = savedPath;
          playFile(savedPath);
          requestAnimationFrame(() => playerTreeApi.locatePath(savedPath));
        }

        if (playerModeBtn) {
          const mode = canModifyServerState() ? treePayload.playbackMode || "off" : localStorage.getItem("player-playback-mode") || treePayload.playbackMode || "off";
          playerModeBtn.setAttribute("data-mode", mode);
          updatePlaybackTooltip(playerModeBtn);
        }
      }
      syncVolumeUI();
      playerTreeApi.startLivePolling(treeRawResponse?.ok ? treeRawResponse.headers.get("ETag") || "" : "");
    })();
  }
  // #endregion
})();
