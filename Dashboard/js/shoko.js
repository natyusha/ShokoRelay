/**
 * @file shoko.js
 * @description Dedicated logic for Shoko VFS and Automation tasks on the Shoko Relay dashboard.
 */
(() => {
  const { base, configUrl, element, fetchJson, showToast, toastOperation, initToggle, openModal } = window._sr;

  // #region Param Providers
  /**
   * Collects VFS build parameters for the Action Dispatcher.
   * @returns {URLSearchParams} The compiled parameters.
   */
  window._sr.getVfsParams = () => {
    const params = new URLSearchParams();
    const filter = element("vfs-filter")?.value;
    const clean = element("vfs-clean")?.getAttribute("aria-pressed") === "true";
    if (filter) params.set("filter", filter);
    params.set("clean", clean);
    params.set("run", "true");
    return params;
  };
  // #endregion

  // #region Shoko: VFS
  /**
   * Initializes the VFS Overrides Editor modal and binds load/save handlers.
   * @returns {void}
   */
  function initVfsOverridesModal() {
    const overridesBtn = element("vfs-overrides");
    if (!overridesBtn) return;

    const overridesText = element("overrides-text");
    overridesBtn.onclick = async () => {
      const modal = element("overrides-modal");

      // Load current overrides content from server config.
      try {
        const configResponse = await fetchJson(configUrl);
        if (configResponse.isOk) overridesText.value = configResponse.data?.overrides || "";
      } catch {}
      const close = openModal(modal);
      element("overrides-cancel").onclick = close;
      element("overrides-save").onclick = async () => {
        const response = await fetchJson(base + "/vfs/overrides", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(overridesText.value) });
        if (response.isOk) {
          showToast("VFS Overrides Saved", "success");
          close();
        }
      };
    };
  }
  // #endregion

  // #region Shoko: Automation
  /** @type {HTMLSelectElement} Dropdown element for configuring synchronized users. */
  const syncUsersSelect = element("sync-users");
  /** @type {string} LocalStorage key persisting whether User Mappings is displayed in raw mode. */
  const SYNC_RAW_MODE_KEY = "shoko-sync-mappings-raw";
  /** @type {Array<{name: string, title: string, role: string}>} Cached Plex user entries fetched via Detect Plex Users. */
  let detectedPlexUsers = [];
  /** @type {boolean} Tracks whether the detected Plex users picker is currently visible. */
  let isDetectedUsersVisible = false;
  /** @type {HTMLInputElement|null} Last focused visual mapping row input for click-to-assign Plex user chips. */
  let activeMappingRowInput = null;

  /**
   * Parses the pipe-delimited UserMappings string into an ordered map keyed by lowercase Shoko username.
   * @param {string} rawText - The raw pipe-delimited mappings string.
   * @returns {Map<string, {shokoUser: string, plexUsers: string}>} Map of lowercase Shoko usernames to display names and comma-separated Plex entries.
   */
  function parseUserMappingsMap(rawText) {
    const map = new Map();
    (rawText || "").split("|").forEach((segment) => {
      const tokens = segment
        .split(",")
        .map((token) => token.trim())
        .filter(Boolean);
      if (tokens.length < 2) return;
      map.set(tokens[0].toLowerCase(), { shokoUser: tokens[0], plexUsers: tokens.slice(1).join(", ") });
    });
    return map;
  }

  /**
   * Serializes all visual mapping rows back into the pipe-delimited UserMappings format.
   * @returns {string} The serialized UserMappings string.
   */
  function serializeUserMappingRows() {
    const rowsContainer = element("sync-user-rows");
    if (!rowsContainer) return element("sync-user-mappings")?.value || "";

    const groups = [];
    rowsContainer.querySelectorAll(".sync-user-row").forEach((row) => {
      const shokoUser = row.dataset.shokoUser?.trim();
      const rawPlex = row.querySelector("input.sync-user-mapping-input")?.value || "";
      const plexTokens = rawPlex
        .split(",")
        .map((token) => token.trim())
        .filter(Boolean);
      if (shokoUser && plexTokens.length > 0) groups.push([shokoUser, ...plexTokens].join(","));
    });
    return groups.join("|");
  }

  /**
   * Refreshes visual assignment highlights on detected Plex user chips based on current row values.
   * @returns {void}
   */
  function renderDetectedPlexUsers() {
    const wrap = element("sync-detected-wrap");
    const container = element("sync-detected-users");
    const detectButton = element("sync-detect-users");
    if (!wrap || !container) return;

    if (!isDetectedUsersVisible || !detectedPlexUsers.length) {
      wrap.hidden = true;
      container.innerHTML = "";
      detectButton?.setAttribute("aria-pressed", "false");
      return;
    }

    detectButton?.setAttribute("aria-pressed", "true");
    const assignedSet = new Set();
    parseUserMappingsMap(element("sync-user-mappings")?.value || "").forEach((entry) => {
      entry.plexUsers.split(",").forEach((token) => {
        const nameOnly = token.split(";")[0].trim().toLowerCase();
        if (nameOnly) assignedSet.add(nameOnly);
      });
    });

    wrap.hidden = false;
    container.innerHTML = "";
    detectedPlexUsers.forEach((plexUser) => {
      const chip = document.createElement("button");
      chip.type = "button";
      chip.className = `plex-user-chip plex-auth${assignedSet.has(plexUser.name.toLowerCase()) ? " assigned" : ""}`;
      chip.textContent = plexUser.title && plexUser.title.toLowerCase() !== plexUser.name.toLowerCase() ? `${plexUser.title} (${plexUser.name})` : plexUser.name;
      chip.title = `${plexUser.role} — Click to add to active Shoko user`;
      chip.onclick = () => assignDetectedPlexUser(plexUser.name);
      container.appendChild(chip);
    });
    window._sr.updateControlStates?.();
  }

  /**
   * Appends or removes a detected Plex username inside the active Shoko user row (or raw string field) and persists settings.
   * @param {string} plexUserName - The Plex username to toggle.
   * @returns {void}
   */
  function assignDetectedPlexUser(plexUserName) {
    const rawMode = element("sync-mappings-mode")?.getAttribute("aria-pressed") === "true";
    const rawInput = element("sync-user-mappings");
    const targetInput = rawMode ? null : activeMappingRowInput && activeMappingRowInput.isConnected ? activeMappingRowInput : element("sync-user-rows")?.querySelector("input.sync-user-mapping-input");

    if (targetInput) {
      const tokens = targetInput.value
        .split(",")
        .map((token) => token.trim())
        .filter(Boolean);
      const existingIndex = tokens.findIndex((token) => token.split(";")[0].trim().toLowerCase() === plexUserName.toLowerCase());
      if (existingIndex >= 0) tokens.splice(existingIndex, 1);
      else tokens.push(plexUserName);

      targetInput.value = tokens.join(", ");
      targetInput.dispatchEvent(new Event("change"));
      targetInput.focus();
      return;
    }

    if (rawInput) {
      const prefix = rawInput.value.trim();
      rawInput.value = prefix ? `${prefix},${plexUserName}` : plexUserName;
      rawInput.dispatchEvent(new Event("change"));
      rawInput.focus();
    }
  }

  /**
   * Builds the per-Shoko-user visual mapping rows from shokoUsers and existing UserMappings.
   * @returns {void}
   */
  function renderSyncUserMappings() {
    const rowsContainer = element("sync-user-rows");
    const rawInput = element("sync-user-mappings");
    if (!rowsContainer || !rawInput) return;

    const existingMap = parseUserMappingsMap(rawInput.value);
    const shokoUsers = Array.isArray(window._sr.shokoUsers) ? window._sr.shokoUsers : [];
    const orderedEntries = [];
    const seen = new Set();

    shokoUsers.forEach((user) => {
      const lower = (user.username || "").toLowerCase();
      if (!lower || seen.has(lower)) return;
      seen.add(lower);
      orderedEntries.push({
        shokoUser: user.username,
        badge: user.isAdmin ? "Admin" : "",
        plexUsers: existingMap.get(lower)?.plexUsers || "",
      });
    });

    existingMap.forEach((entry, lower) => {
      if (!seen.has(lower)) {
        seen.add(lower);
        orderedEntries.push({
          shokoUser: entry.shokoUser,
          badge: "Missing",
          plexUsers: entry.plexUsers,
        });
      }
    });

    rowsContainer.innerHTML = "";
    activeMappingRowInput = null;

    if (!orderedEntries.length) {
      const empty = document.createElement("small");
      empty.textContent = "No Shoko users found. Use Raw String Mode to configure mappings.";
      rowsContainer.appendChild(empty);
    } else {
      orderedEntries.forEach((entry, index) => {
        const row = document.createElement("div");
        row.className = "sync-user-row";
        row.dataset.shokoUser = entry.shokoUser;

        const nameSpan = document.createElement("span");
        nameSpan.className = "sync-user-name";
        nameSpan.title = entry.shokoUser;
        nameSpan.textContent = entry.shokoUser;
        if (entry.badge) {
          const badge = document.createElement("small");
          badge.className = "sync-user-badge";
          badge.textContent = ` (${entry.badge})`;
          nameSpan.appendChild(badge);
        }

        const inputsWrap = document.createElement("div");
        inputsWrap.className = "sync-user-inputs";

        const input = document.createElement("input");
        input.type = "text";
        input.className = "plex-auth sync-user-mapping-input";
        input.placeholder = "PlexUser;PIN, PlexUser2";
        input.value = entry.plexUsers;
        input.onfocus = () => {
          activeMappingRowInput = input;
        };
        input.onchange = () => {
          rawInput.value = serializeUserMappingRows();
          rawInput.dispatchEvent(new Event("change"));
          renderDetectedPlexUsers();
        };

        if (index === 0) activeMappingRowInput = input;
        inputsWrap.appendChild(input);
        row.append(nameSpan, inputsWrap);
        rowsContainer.appendChild(row);
      });
    }

    renderDetectedPlexUsers();
    window._sr.updateControlStates?.();
  }

  /**
   * Synchronizes visibility between the visual user rows and raw pipe-delimited string input.
   * @param {boolean} rawMode - True to display the raw string input; false for per-user visual rows.
   * @returns {void}
   */
  function setSyncMappingsMode(rawMode) {
    const modeButton = element("sync-mappings-mode");
    const rowsContainer = element("sync-user-rows");
    const rawInput = element("sync-user-mappings");
    if (!modeButton || !rowsContainer || !rawInput) return;

    modeButton.setAttribute("aria-pressed", String(rawMode));
    rowsContainer.hidden = rawMode;
    rawInput.hidden = !rawMode;
    localStorage.setItem(SYNC_RAW_MODE_KEY, String(rawMode));
    if (!rawMode) renderSyncUserMappings();
  }

  window._sr.renderSyncUserMappings = renderSyncUserMappings;

  /**
   * Initializes the Sync Watched States modal controls and triggers.
   * @returns {void}
   */
  function initSyncWatchedModal() {
    const triggerButton = element("shoko-sync-watched");
    if (!triggerButton) return;

    const rawInput = element("sync-user-mappings");
    const modeButton = element("sync-mappings-mode");
    const detectButton = element("sync-detect-users");

    if (rawInput) {
      rawInput.addEventListener("change", () => {
        if (modeButton?.getAttribute("aria-pressed") !== "true") renderSyncUserMappings();
        else renderDetectedPlexUsers();
      });
    }

    if (modeButton) {
      modeButton.onclick = () => {
        const nextRawMode = modeButton.getAttribute("aria-pressed") !== "true";
        setSyncMappingsMode(nextRawMode);
      };
    }

    if (detectButton) {
      detectButton.onclick = async () => {
        if (isDetectedUsersVisible) {
          isDetectedUsersVisible = false;
          renderDetectedPlexUsers();
          return;
        }

        detectButton.disabled = true;
        try {
          const response = await fetchJson(base + "/plex/users");
          if (!response.isOk) {
            toastOperation(response, "Detect Plex Users");
            return;
          }
          detectedPlexUsers = window._sr.getData(response) || [];
          isDetectedUsersVisible = detectedPlexUsers.length > 0;
          if (!isDetectedUsersVisible) showToast("No Plex users found.", "info", window._sr.TOAST_MS);
          renderDetectedPlexUsers();
        } finally {
          detectButton.disabled = false;
          window._sr.updateControlStates?.();
        }
      };
    }

    triggerButton.onclick = () => {
      const modal = element("sync-modal");
      const startBtn = element("sync-start-button");
      const dryBtn = element("sync-dry-button");
      const dirToggle = element("sync-direction-toggle");
      const dirArrow = element("sync-direction-arrow");
      const directionModes = ["export", "both", "import"];
      const directionLabels = {
        export: "Plex to Shoko",
        both: "Bidirectional",
        import: "Shoko to Plex",
      };

      const savedDirection = localStorage.getItem("shoko-sync-direction");
      /** @type {"export"|"both"|"import"} Active watched sync direction mode. */
      let syncDirection = directionModes.includes(savedDirection) ? savedDirection : "export";

      /**
       * Updates the UI arrow, mode attribute, and accessibility label based on the active direction.
       * @returns {void}
       */
      const updateDir = () => {
        dirToggle.setAttribute("data-mode", syncDirection);
        dirToggle.setAttribute("aria-label", `Direction: ${directionLabels[syncDirection]}`);
        if (dirToggle.dataset.tooltipText !== undefined) dirToggle.dataset.tooltipText = directionLabels[syncDirection];
        else dirToggle.title = directionLabels[syncDirection];
        dirArrow.querySelector(".dir-icon-right")?.classList.toggle("hidden", syncDirection !== "export");
        dirArrow.querySelector(".dir-icon-both")?.classList.toggle("hidden", syncDirection !== "both");
        dirArrow.querySelector(".dir-icon-left")?.classList.toggle("hidden", syncDirection !== "import");
      };
      updateDir();
      isDetectedUsersVisible = false;
      setSyncMappingsMode(localStorage.getItem(SYNC_RAW_MODE_KEY) === "true");
      renderSyncUserMappings();
      const close = openModal(modal);
      dirToggle.onclick = () => {
        syncDirection = window._sr.cycleMode(syncDirection, directionModes);
        updateDir();
        localStorage.setItem("shoko-sync-direction", syncDirection);
      };

      if (syncUsersSelect) window._sr.updateControlStates?.();

      /**
       * Orchestrates the watched state synchronization request.
       * @param {boolean} isDryRun - Whether to perform a dry run preview.
       * @returns {Promise<void>}
       */
      const performSync = async (isDryRun) => {
        if (document.activeElement && ["INPUT", "SELECT", "TEXTAREA"].includes(document.activeElement.tagName)) document.activeElement.blur();
        await window._sr.flushSaves?.();

        const queryParams = new URLSearchParams({
          dryRun: isDryRun,
          ratings: element("sync-ratings").checked,
          progress: element("sync-progress").checked,
          ignoreRewatches: element("sync-ignore-rewatches").checked,
          users: element("sync-users").value,
          queue: "true",
        });

        const libraryName = element("sync-library")?.value.trim();
        if (libraryName) queryParams.set("libraryName", libraryName);
        if (syncDirection === "both") queryParams.set("bidirectional", "true");
        else if (syncDirection === "import") queryParams.set("import", "true");

        close();
        window._sr.runAction(triggerButton, async () => {
          const response = await fetchJson(`${base}/sync-watched?${queryParams}`);
          toastOperation(response, "Sync", { key: window._sr.tasks.shokoSyncWatched });
          return response.data?.status;
        });
      };

      startBtn.onclick = () => performSync(false);
      dryBtn.onclick = () => performSync(true);
      element("sync-cancel-button").onclick = close;
    };
  }
  // #endregion

  // #region Initialization
  initToggle("vfs-clean", true);
  initVfsOverridesModal();

  if (syncUsersSelect) syncUsersSelect.addEventListener("change", () => window._sr.updateControlStates?.());

  initSyncWatchedModal();
  window._sr.bindSeriesFilterSanitizer("vfs-filter");
  // #endregion
})();
