/**
 * @file plex.js
 * @description Dedicated logic for the Plex Auth and Automations on the Shoko Relay dashboard.
 */
(() => {
  const { base, configUrl, element, fetchJson, showToast, toastOperation, openModal, unwrapConfig, saveSettings, getData, withButtonAction } = window._sr;

  /** @type {string} The unique identifier for the current Plex PIN request. */
  let plexPinId = "";
  /** @type {number|null} Reference to the active Plex authentication polling timer. */
  let plexPollTimer = null;
  /** @type {number|null} Reference to the active secondary Plex account polling timer. */
  let secondaryPollTimer = null;
  /** @type {Array<{id: string, isPrimary: boolean, username: string, serverCount: number, libraryCount: number}>} Linked Plex accounts returned by /config. */
  let plexAccounts = [];

  // #region Helpers
  /**
   * Stops the active Plex authentication polling timer.
   * @returns {void}
   */
  function stopPlexPolling() {
    if (plexPollTimer) {
      clearInterval(plexPollTimer);
      plexPollTimer = null;
    }
  }

  /**
   * Stops any active secondary Plex account PIN polling timer and restores the Add button.
   * @returns {void}
   */
  function resetSecondaryAuthUI() {
    if (secondaryPollTimer) {
      clearInterval(secondaryPollTimer);
      secondaryPollTimer = null;
    }
    const container = element("plex-secondary-auth");
    if (!container) return;
    element("plex-secondary-login")?.remove();
    const addBtn = element("plex-add-account");
    if (addBtn) {
      addBtn.hidden = false;
      addBtn.disabled = false;
    }
  }

  /**
   * Resets the Plex section to show the 'Start Auth' button.
   * @returns {void}
   */
  function setPlexStartAction() {
    stopPlexPolling();
    const authAction = element("plex-auth-action");
    if (authAction) authAction.querySelectorAll(".plex-auth-state").forEach((authElement) => (authElement.hidden = authElement.tagName !== "BUTTON"));
    element("plex-login")?.remove();
    withButtonAction("plex-start", startPlexAuth);
  }
  // #endregion

  // #region Logic
  /**
   * Initiate the Plex OAuth flow and start polling for status.
   * @returns {Promise<void>}
   */
  async function startPlexAuth() {
    const response = await fetchJson(base + "/plex/auth");
    const pinData = getData(response);

    if (!response.isOk || !pinData?.pinId || !pinData?.authUrl) return setPlexStartAction();

    plexPinId = pinData.pinId;
    const authAction = element("plex-auth-action");
    if (authAction) {
      // Hide the initial buttons while the login link is active
      authAction.querySelectorAll(".plex-auth-state").forEach((authElement) => (authElement.hidden = true));

      // Create or update the login link
      let loginLink = element("plex-login");
      if (!loginLink) {
        loginLink = document.createElement("a");
        loginLink.id = "plex-login";
        loginLink.target = "_blank";
        loginLink.rel = "noopener noreferrer";
        authAction.appendChild(loginLink);
      }
      loginLink.href = pinData.authUrl;
      loginLink.textContent = "Login";
    }

    stopPlexPolling();
    plexPollTimer = setInterval(async () => {
      const statusResponse = await fetchJson(`${base}/plex/auth/status?pinId=${encodeURIComponent(plexPinId)}`);
      const statusData = getData(statusResponse);

      if (statusResponse.isOk && statusData?.tokenSaved) {
        stopPlexPolling();
        refreshPlexState();
      }
    }, 2000);
  }

  /**
   * Unlink the Plex account and refresh dashboard state.
   * @returns {Promise<void>}
   */
  async function unlinkPlex() {
    await fetchJson(base + "/plex/auth/unlink", { method: "POST" });
    refreshPlexState();
  }

  /**
   * Renders the primary and secondary Plex accounts inside the Plex Accounts modal.
   * @returns {void}
   */
  function renderPlexAccountsList() {
    const list = element("plex-accounts-list");
    if (!list) return;

    list.innerHTML = "";
    if (!plexAccounts.length) {
      const empty = document.createElement("small");
      empty.textContent = "No Plex accounts linked.";
      list.appendChild(empty);
      return;
    }

    plexAccounts.forEach((account) => {
      const id = account.Id || "";
      const isPrimary = !!account.IsPrimary;
      const username = account.Username || "Plex Account";
      const summaryText = account.SummaryText || "";

      const row = document.createElement("div");
      row.className = "plex-account-row";

      const info = document.createElement("div");
      info.className = "plex-account-info";

      const name = document.createElement("span");
      name.className = "plex-account-name";
      name.textContent = username;

      const meta = document.createElement("span");
      meta.className = "plex-account-meta";
      meta.textContent = summaryText;

      info.append(name, meta);
      row.appendChild(info);

      if (isPrimary) {
        const badge = document.createElement("span");
        badge.className = "plex-account-badge";
        badge.textContent = "Primary";
        badge.title = "Primary account cannot be removed here";
        row.appendChild(badge);
      } else {
        const removeBtn = document.createElement("button");
        removeBtn.type = "button";
        removeBtn.className = "danger plex-account-remove";
        removeBtn.textContent = "Remove";
        removeBtn.onclick = async () => {
          removeBtn.disabled = true;
          const response = await fetchJson(`${base}/plex/auth/accounts/${encodeURIComponent(id)}`, { method: "DELETE" });
          if (!response.isOk) {
            toastOperation(response, "Remove Plex Account");
            removeBtn.disabled = false;
            return;
          }
          showToast(`Removed secondary account '${username}'`, "success", 3000);
          await refreshPlexState();
        };
        row.appendChild(removeBtn);
      }

      list.appendChild(row);
    });
  }

  /**
   * Starts the Plex PIN OAuth flow for linking an additional secondary Plex account.
   * @returns {Promise<void>}
   */
  async function startSecondaryPlexAuth() {
    const container = element("plex-secondary-auth");
    const addBtn = element("plex-add-account");
    if (!container || !addBtn) return;

    addBtn.disabled = true;
    const response = await fetchJson(base + "/plex/auth");
    const pinData = getData(response);
    if (!response.isOk || !pinData?.pinId || !pinData?.authUrl) {
      toastOperation(response, "Add Plex Account");
      resetSecondaryAuthUI();
      return;
    }

    const pinId = pinData.pinId;
    addBtn.hidden = true;

    let loginLink = element("plex-secondary-login");
    if (!loginLink) {
      loginLink = document.createElement("a");
      loginLink.id = "plex-secondary-login";
      loginLink.target = "_blank";
      loginLink.rel = "noopener noreferrer";
      container.appendChild(loginLink);
    }
    loginLink.href = pinData.authUrl;
    loginLink.textContent = "Login (Secondary Account)";

    if (secondaryPollTimer) clearInterval(secondaryPollTimer);
    secondaryPollTimer = setInterval(async () => {
      const statusResponse = await fetchJson(`${base}/plex/auth/status?pinId=${encodeURIComponent(pinId)}&secondary=true`, {}, false);
      const statusData = getData(statusResponse);
      if (!statusResponse.isOk) {
        toastOperation(statusResponse, "Add Plex Account");
        resetSecondaryAuthUI();
        return;
      }
      if (statusData?.tokenSaved) {
        resetSecondaryAuthUI();
        showToast("Secondary Plex account linked", "success", 3000);
        await refreshPlexState();
      }
    }, 2000);
  }

  /**
   * Initializes the Plex Accounts modal open, close, and add-account handlers.
   * @returns {void}
   */
  function initPlexAccountsModal() {
    const openBtn = element("plex-accounts-open");
    const modal = element("plex-accounts-modal");
    const closeBtn = element("plex-accounts-close");
    const addBtn = element("plex-add-account");
    if (!openBtn || !modal) return;

    if (addBtn) addBtn.onclick = startSecondaryPlexAuth;
    openBtn.onclick = () => {
      resetSecondaryAuthUI();
      renderPlexAccountsList();
      const close = openModal(modal, resetSecondaryAuthUI);
      if (closeBtn) closeBtn.onclick = close;
    };
  }

  /**
   * Refresh the full Plex authentication and settings state from the server.
   * @returns {Promise<void>}
   */
  async function refreshPlexState() {
    await window._sr.flushSaves?.();
    const response = await fetchJson(configUrl);
    if (!response.isOk) {
      window._sr.isPlexLinked = false;
      window._sr.updateControlStates?.();
      return;
    }

    const settings = window._sr.syncConfig(unwrapConfig(response.data));
    if (response.data?.links) window._sr.providerLinks = response.data.links;
    if (response.data?.userMappings) {
      window._sr.userMappingsData = response.data.userMappings;
      window._sr.renderSyncUserMappings?.();
    }
    if (response.data?.scheduleStatus) window._sr.scheduleStatus = response.data.scheduleStatus;

    const plex = settings.PlexLibrary || {};
    const isLinked = !!plex.HasToken;
    plexAccounts = plex.Accounts || [];
    renderPlexAccountsList();

    window._sr.isPlexLinked = isLinked;
    window._sr.updateControlStates?.(settings);

    const bindField = (id, path, type) => window._sr.bindConfig(id, path, settings, saveSettings, type);
    bindField("plex-scan-vfs", "Automation.ScanOnVfsRefresh", "check");
    bindField("plex-scrobble", "Automation.AutoScrobble", "check");

    const authAction = element("plex-auth-action");
    if (authAction) authAction.querySelectorAll(".plex-auth-state").forEach((authElement) => (authElement.hidden = !(isLinked ? authElement.tagName === "DIV" : authElement.tagName === "BUTTON")));

    if (!isLinked) {
      withButtonAction("plex-start", startPlexAuth);
    } else {
      element("plex-login")?.remove();
      const unlinkBtn = element("plex-unlink");
      if (unlinkBtn) unlinkBtn.onclick = unlinkPlex;
    }

    const libraryStatus = element("plex-libraries-status");
    if (libraryStatus) libraryStatus.textContent = plex.StatusText || "0 Relay Libraries";

    const librariesSelect = element("plex-libraries-select");
    if (librariesSelect) {
      const libraries = plex.DiscoveredLibraries || [];
      librariesSelect.innerHTML = "";
      if (!isLinked || libraries.length === 0) {
        librariesSelect.add(new Option(isLinked ? "No Shoko Relay libraries detected" : "Start Plex Auth to discover libraries", ""));
        librariesSelect.disabled = true;
        librariesSelect.onchange = null;
        if (librariesSelect.dataset.tooltipText !== undefined) librariesSelect.dataset.tooltipText = "";
        else librariesSelect.removeAttribute("title");
      } else {
        librariesSelect.disabled = false;
        libraries.forEach((library, index) => librariesSelect.add(new Option(library.DisplayLabel || library.Title, String(index))));

        /**
         * Updates the discovered libraries dropdown tooltip with the selected library's server URL.
         * @returns {void}
         */
        const updateLibraryTooltip = () => {
          const selected = libraries[Number(librariesSelect.value) || 0];
          const tip = selected ? `${selected.ServerUrl || "Unknown URL"}` : "";
          if (librariesSelect.dataset.tooltipText !== undefined) librariesSelect.dataset.tooltipText = tip;
          else if (tip) librariesSelect.title = tip;
        };

        librariesSelect.onchange = updateLibraryTooltip;
        updateLibraryTooltip();
      }
    }

    const plexWebUrl = plex.WebUrl || "";
    const webLink = element("plex-web-link");
    if (webLink) {
      webLink.onclick = () => plexWebUrl && window.open(plexWebUrl, "_blank", "noopener,noreferrer");
      webLink.title = plexWebUrl ? `Open Plex Web @ ${plexWebUrl}` : "Open Plex Web App";
    }
  }
  // #endregion

  // #region Initialization
  initPlexAccountsModal();
  window._sr.refreshPlexState = refreshPlexState;
  (async () => {
    await window._sr.authReady;
    refreshPlexState();
  })();
  // #endregion
})();
