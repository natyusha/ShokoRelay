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
    const clean = element("vfs-clean")?.getAttribute("aria-pressed") === "true";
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
        if (!response.isOk) {
          const errorMessage = response.data?.message || response.data?.Message || "Failed to save VFS overrides.";
          showToast(`VFS Overrides Invalid:<br />${window._sr.esc(errorMessage).replace(/\r?\n/g, "<br />")}`, "error", 0, "vfs-overrides");
          return;
        }

        const warnings = window._sr.getData(response)?.warnings || [];
        if (warnings.length > 0) showToast(`VFS Overrides Saved with Warnings:<br />${warnings.map(window._sr.esc).join("<br />")}`, "warning", 0, "vfs-overrides");
        else showToast("VFS Overrides Saved", "success", window._sr.TOAST_MS, "vfs-overrides");
        close();
      };
    };
  }
  // #endregion

  // #region Shoko: Automation
  /** @type {HTMLSelectElement} Dropdown element for configuring synchronized users. */
  const syncUsersSelect = element("sync-users");
  /** @type {string} LocalStorage key persisting whether User Mappings is displayed in raw mode. */
  const SYNC_RAW_MODE_KEY = "shoko-sync-mappings-raw";
  /** @type {Array<{name: string, title: string, role: string, displayName: string}>} Cached Plex user entries fetched via Detect Plex Users. */
  let detectedPlexUsers = [];
  /** @type {boolean} Tracks whether the detected Plex users picker is currently visible. */
  let isDetectedUsersVisible = false;
  /** @type {Animation|null} Active Web Animation instance for expanding/collapsing detected Plex users. */
  let detectedUsersAnimation = null;
  /** @type {HTMLInputElement|null} Last focused visual mapping row input for click-to-assign Plex user chips. */
  let activeMappingRowInput = null;
  /** @type {string|null} Shoko username of the active visual mapping row preserved across re-renders. */
  let activeMappingShokoUser = null;
  /** @type {Promise<*>} Tracks the latest in-flight user mappings save request. */
  let pendingMappingsSave = Promise.resolve();

  /**
   * Persists user mappings via the server endpoint and refreshes the UI from the normalized response.
   * @param {{raw?: string, rows?: Array<{shokoUser: string, plexUsers: string}>}} payload - Structured rows or raw mapping string.
   * @returns {Promise<void>}
   */
  function saveUserMappings(payload) {
    const run = pendingMappingsSave.then(async () => {
      const body = JSON.stringify(payload);
      const response = await fetchJson(`${base}/config/user-mappings`, {
        method: "POST",
        keepalive: new Blob([body]).size < 60000,
        headers: { "Content-Type": "application/json" },
        body,
      });
      if (!response.isOk) {
        if (response.status !== 0) toastOperation(response, "User Mappings");
        return;
      }
      window._sr.applyConfigSyncState?.(response.data);
    });
    pendingMappingsSave = run.catch(() => {});
    return run;
  }

  /**
   * Refreshes visual assignment highlights on detected Plex user chips from server-computed assignment state.
   * @param {boolean} [animate=false] - Whether to smoothly animate height changes when toggling visibility.
   * @returns {void}
   */
  function renderDetectedPlexUsers(animate = false) {
    const wrap = element("sync-detected-wrap");
    const container = element("sync-detected-users");
    const detectButton = element("sync-detect-users");
    if (!wrap || !container) return;

    const wasHidden = wrap.hidden;
    const shouldShow = isDetectedUsersVisible && detectedPlexUsers.length > 0;
    detectButton?.setAttribute("aria-pressed", String(shouldShow));

    /**
     * Populates detected Plex user chip buttons and assignment highlights inside the picker container.
     * @returns {void}
     */
    const populateChips = () => {
      const assignedSet = new Set((window._sr.userMappingsData?.assignedPlexUsers || []).map((name) => name.toLowerCase()));
      container.innerHTML = "";
      detectedPlexUsers.forEach((plexUser) => {
        const chip = document.createElement("button");
        chip.type = "button";
        chip.className = `plex-user-chip plex-auth${assignedSet.has(plexUser.name.toLowerCase()) ? " assigned" : ""}`;
        chip.textContent = plexUser.displayName || plexUser.name;
        chip.title = `${plexUser.role} ❯ Click to add to active Shoko user`;
        chip.onclick = () => assignDetectedPlexUser(plexUser.name);
        container.appendChild(chip);
      });
      window._sr.updateControlStates?.();
    };

    if (!animate || wasHidden === !shouldShow) {
      detectedUsersAnimation?.cancel();
      detectedUsersAnimation = null;
      wrap.style.height = "";
      if (!shouldShow) {
        wrap.hidden = true;
        container.innerHTML = "";
        return;
      }
      wrap.hidden = false;
      populateChips();
      return;
    }

    detectedUsersAnimation?.cancel();

    if (shouldShow) {
      wrap.hidden = false;
      populateChips();
      const endHeight = `${wrap.offsetHeight}px`;
      const animation = wrap.animate({ height: ["0px", endHeight] }, { duration: 250, easing: "ease" });
      detectedUsersAnimation = animation;
      animation.onfinish = animation.oncancel = () => {
        if (detectedUsersAnimation !== animation) return;
        detectedUsersAnimation = null;
        wrap.style.height = "";
      };
    } else {
      const startHeight = `${wrap.offsetHeight}px`;
      const animation = wrap.animate({ height: [startHeight, "0px"] }, { duration: 250, easing: "ease" });
      detectedUsersAnimation = animation;
      animation.onfinish = animation.oncancel = () => {
        if (detectedUsersAnimation !== animation) return;
        detectedUsersAnimation = null;
        wrap.style.height = "";
        if (!isDetectedUsersVisible) {
          wrap.hidden = true;
          container.innerHTML = "";
        }
      };
    }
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
   * Renders the per-Shoko-user visual mapping rows and raw mapping value from server-computed userMappingsData.
   * @returns {void}
   */
  function renderSyncUserMappings() {
    const rowsContainer = element("sync-user-rows");
    const rawInput = element("sync-user-mappings");
    if (!rowsContainer || !rawInput) return;

    const hadRowFocus = rowsContainer.contains(document.activeElement);
    const preferredShokoUser = activeMappingShokoUser;
    const mappingData = window._sr.userMappingsData || { raw: "", rows: [], assignedPlexUsers: [] };
    rawInput.value = mappingData.raw || "";
    const orderedEntries = Array.isArray(mappingData.rows) ? mappingData.rows : [];

    rowsContainer.innerHTML = "";
    activeMappingRowInput = null;

    if (!orderedEntries.length) {
      const empty = document.createElement("small");
      empty.textContent = "No Shoko users found. Use Raw String Mode to configure mappings.";
      rowsContainer.appendChild(empty);
    } else {
      /**
       * Collects all current row inputs and persists them through the server mapping endpoint.
       * @returns {Promise<void>}
       */
      const persistRows = () => {
        const rows = [...rowsContainer.querySelectorAll(".sync-user-row")].map((rowElement) => ({
          shokoUser: rowElement.dataset.shokoUser || "",
          plexUsers: rowElement.querySelector("input.sync-user-mapping-input")?.value || "",
        }));
        return saveUserMappings({ rows });
      };

      orderedEntries.forEach((entry, index) => {
        const row = document.createElement("div");
        row.className = "sync-user-row";
        row.dataset.shokoUser = entry.shokoUser;

        const nameSpan = document.createElement("span");
        nameSpan.className = "sync-user-name";
        nameSpan.title = entry.shokoUser;
        nameSpan.textContent = entry.shokoUser;
        const badgeLabel = entry.missing ? "Missing" : entry.isAdmin ? "Admin" : "";
        if (badgeLabel) {
          const badge = document.createElement("small");
          badge.className = "sync-user-badge";
          badge.textContent = ` (${badgeLabel})`;
          nameSpan.appendChild(badge);
        }

        const inputsWrap = document.createElement("div");
        inputsWrap.className = "sync-user-inputs";

        const input = document.createElement("input");
        input.type = "text";
        input.className = "plex-auth sync-user-mapping-input";
        input.placeholder = "PlexUser;PIN, PlexUser2";
        input.value = entry.plexUsers || "";
        input.onfocus = () => {
          activeMappingRowInput = input;
          activeMappingShokoUser = entry.shokoUser;
        };
        input.onchange = persistRows;

        const matchesPreferred = preferredShokoUser && preferredShokoUser.toLowerCase() === (entry.shokoUser || "").toLowerCase();
        if (matchesPreferred || (index === 0 && !activeMappingRowInput)) {
          activeMappingRowInput = input;
          activeMappingShokoUser = entry.shokoUser;
        }
        inputsWrap.appendChild(input);
        row.append(nameSpan, inputsWrap);
        rowsContainer.appendChild(row);
      });

      if (hadRowFocus && activeMappingRowInput) activeMappingRowInput.focus();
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

    if (rawInput) rawInput.onchange = () => saveUserMappings({ raw: rawInput.value });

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
          renderDetectedPlexUsers(true);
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
          renderDetectedPlexUsers(true);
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
        export: "Plex 🡺 Shoko",
        both: "Plex ⇄ Shoko",
        import: "Plex 🡸 Shoko",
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
        window._sr.setTooltip(dirToggle, directionLabels[syncDirection]);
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
        await pendingMappingsSave;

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
  // #endregion
})();
