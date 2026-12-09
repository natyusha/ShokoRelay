/**
 * @file plex.js
 * @description Dedicated logic for the Plex Auth and Automations on the Shoko Relay dashboard.
 */
(() => {
  const { base, configUrl, element, esc, fetchJson, unwrapConfig, saveSettings, getData, withButtonAction } = window._sr;

  /** @type {string} The unique identifier for the current Plex PIN request. */
  let plexPinId = "";
  /** @type {number|null} Reference to the active Plex authentication polling timer. */
  let plexPollTimer = null;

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
    window._sr.updateScheduleIndicators?.(response.data?.scheduleStatus);
    const plex = settings.PlexLibrary || {};
    const isLinked = !!plex.HasToken;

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
    if (libraryStatus) {
      const libraries = plex.DiscoveredLibraries || [];
      const count = libraries.length;
      let text = "0 Relay Libraries";
      if (count === 1) text = "1 Relay Library";
      else if (count > 1) text = `${count} Relay Libraries`;
      libraryStatus.textContent = text;
    }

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
        libraries.forEach((library, index) => {
          const serverName = library.ServerName || "Plex";
          librariesSelect.add(new Option(`${esc(serverName)} ❯ ${esc(library.Title)} ❯ ${esc(library.Agent || "Unknown Agent")}`, String(index)));
        });

        /**
         * Updates the discovered libraries dropdown tooltip with the selected library's server URL and agent identifier.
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

    // Resolve the Plex Web App link dynamically from discovered targets
    const plexWebUrl = settings.Advanced?.PlexServerUrl || plex.DiscoveredLibraries?.[0]?.ServerUrl || plex.DiscoveredServers?.[0]?.PreferredUri || "";
    const webLink = element("plex-web-link");
    if (webLink) {
      webLink.onclick = () => plexWebUrl && window.open(plexWebUrl, "_blank", "noopener,noreferrer");
      webLink.title = plexWebUrl ? `Open Plex Web @ ${plexWebUrl}` : "Open Plex Web App";
    }
  }
  // #endregion

  // #region Initialization
  window._sr.refreshPlexState = refreshPlexState;
  (async () => {
    await window._sr.authReady;
    refreshPlexState();
  })();
  // #endregion
})();
