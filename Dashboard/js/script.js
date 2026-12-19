/**
 * @file script.js
 * @description Core shared layout utilities, administrator session authentication, and fetch wrappers for the Shoko Relay client interface.
 */
(() => {
  /** @type {string} Base path for API requests determined dynamically from the location. */
  const base = location.pathname.split(/\/(?:dashboard|player|browser)/i)[0];

  /** @type {string} Root base URL for Shoko Server, safe for reverse-proxy sub-paths. */
  const shokoBase = location.origin + base.split(/\/api\//i)[0];

  /** @type {string} URL endpoint for configuration data. */
  const configUrl = base + "/config";

  /** @type {Promise<boolean>|null} Shared in-flight promise preventing duplicate auth modals. */
  let authPromptPromise = null;

  /** @type {number} Monotonically incremented each time an interactive login succeeds to prevent stale 401 retries from re-opening the modal. */
  let authGeneration = 0;

  /** @type {Object|null} Shared in-memory configuration object synchronized across all dashboard panels. */
  let sharedConfig = null;

  /** @type {boolean} Tracks whether the page is currently unloading so aborted fetches do not log spurious errors. */
  let isPageUnloading = false;
  window.addEventListener("beforeunload", () => {
    isPageUnloading = true;
  });
  window.addEventListener("pagehide", () => {
    isPageUnloading = true;
  });
  window.addEventListener("pageshow", () => {
    isPageUnloading = false;
  });

  /**
   * Shorthand helper for document.getElementById.
   * @param {string} id - The ID of the element to retrieve.
   * @returns {HTMLElement|null} The DOM element.
   */
  const element = (id) => document.getElementById(id);

  /**
   * Escapes characters in a string to prevent HTML attribute and content syntax corruption.
   * @param {string} stringValue - The raw string to escape.
   * @returns {string} The HTML-safe escaped string.
   */
  const esc = (stringValue) => (stringValue ?? "").toString().replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;").replace(/'/g, "&#39;");

  /** @type {number} Default auto-dismiss duration (ms) for transient toasts. Use 0 for persistent toasts. */
  const TOAST_MS = 5000;

  /** @type {Object<string, string>} Standardized labels for playback controls used by both MP3 and Video players. */
  const PLAYBACK_LABELS = { loop: "Loop", shuffle: "Shuffle", next: "Next", off: "Once", idle: "Play", playing: "Next" };

  // #region Auth Helpers
  /**
   * Synchronizes the floating logout button visibility with the current authentication state on the dashboard.
   * @returns {void}
   */
  function updateLogoutButton() {
    const logoutButton = element("auth-logout");
    if (!logoutButton) return;
    const auth = window._sr.authState;
    logoutButton.hidden = !(auth?.required && auth?.authenticated);
  }

  /**
   * Enables or disables interactive dashboard controls while waiting for authentication.
   * @param {boolean} locked - True to grey out and disable dashboard controls; false to restore them.
   * @returns {void}
   */
  function setAuthLocked(locked) {
    const dashboard = element("dashboard");
    if (!dashboard) return;
    dashboard.classList.toggle("auth-locked", locked);
    dashboard.querySelectorAll("button, input, select, textarea").forEach((control) => {
      if (locked) {
        if (!control.disabled) {
          control.dataset.authLockedDisabled = "true";
          control.disabled = true;
        }
      } else if (control.dataset.authLockedDisabled === "true") {
        control.disabled = false;
        delete control.dataset.authLockedDisabled;
      }
    });
  }

  /**
   * Prompts the user for Shoko administrator credentials and creates an authenticated session cookie.
   * @param {Object} [options] - Modal behavior options.
   * @param {boolean} [options.dismissable=true] - Whether the modal can be dismissed via Cancel, Escape, or backdrop click.
   * @returns {Promise<boolean>} True if authentication succeeded, or false if dismissed.
   */
  function ensureAuth({ dismissable = true } = {}) {
    if (authPromptPromise) return authPromptPromise;

    authPromptPromise = new Promise((resolve) => {
      let overlay = element("auth-modal");
      if (!overlay) {
        overlay = document.createElement("div");
        overlay.id = "auth-modal";
        overlay.className = "modal-overlay";
        overlay.setAttribute("role", "dialog");
        overlay.setAttribute("aria-modal", "true");
        overlay.innerHTML = `<div class="modal" role="document">
          <header>Authentication</header>
          <div class="modal-body">
            <label for="auth-username">Username</label>
            <input id="auth-username" type="text" autocomplete="username" placeholder="Enter your Shoko username" />
            <label for="auth-password">Password</label>
            <input id="auth-password" type="password" autocomplete="current-password" placeholder="Enter your Shoko password" />
            ${renderCheckboxHtml({ id: "auth-remember", title: "Remember Me", description: "Persist session across browser restarts" })}
          </div>
          <footer>
            <button id="auth-cancel" class="cancel" type="button">Cancel</button>
            <button id="auth-submit" type="button">Authenticate</button>
          </footer>
        </div>`;
        document.body.appendChild(overlay);
      }

      const usernameInput = element("auth-username");
      const passwordInput = element("auth-password");
      const rememberInput = element("auth-remember");
      const submitBtn = element("auth-submit");
      const cancelBtn = element("auth-cancel");
      usernameInput.value = "";
      passwordInput.value = "";
      if (rememberInput) rememberInput.checked = false;
      cancelBtn.hidden = !dismissable;

      let close = () => {};
      /**
       * Completes the authentication prompt and resolves the pending promise.
       * @param {boolean} isOk - True if login succeeded, false if dismissed.
       * @param {boolean} [fromModalClose=false] - Whether invoked from the modal close callback.
       * @returns {void}
       */
      const finish = (isOk, fromModalClose = false) => {
        if (!authPromptPromise) return;
        authPromptPromise = null;
        if (isOk) {
          authGeneration++;
          if (window._sr.authState) window._sr.authState.authenticated = true;
          updateLogoutButton();
        }
        if (!fromModalClose) close();
        resolve(isOk);
      };
      close = openModal(overlay, () => finish(false, true), dismissable);
      setTimeout(() => usernameInput.focus(), 15);

      cancelBtn.onclick = () => dismissable && finish(false);
      submitBtn.onclick = async () => {
        const username = usernameInput.value.trim();
        const password = passwordInput.value;
        const rememberMe = !!rememberInput?.checked;
        if (!username) {
          usernameInput.focus();
          return;
        }
        submitBtn.disabled = true;
        try {
          const check = await fetch(`${base}/auth/login`, {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ username, password, rememberMe }),
          });
          if (check.ok) {
            finish(true);
          } else {
            const errorMessage = check.status === 403 ? "Administrator privileges required." : "Invalid username or password.";
            showToast(errorMessage, "error", TOAST_MS);
            passwordInput.focus();
          }
        } catch {
          showToast("Failed to authenticate.", "error", TOAST_MS);
        } finally {
          submitBtn.disabled = false;
        }
      };

      const onKeyDown = (event) => {
        if (event.key === "Enter") submitBtn.click();
      };
      usernameInput.onkeydown = onKeyDown;
      passwordInput.onkeydown = onKeyDown;
    });

    return authPromptPromise;
  }

  /**
   * Verifies initial page authentication state, locking controls and prompting non-dismissably if required.
   * @returns {Promise<boolean>} True once the session is authorized or auth is not required.
   */
  async function checkInitialAuth() {
    const isPlayer = !!element("player");
    if (!isPlayer) setAuthLocked(true);
    try {
      const response = await fetch(`${base}/auth/verify${isPlayer ? "?player=true" : ""}`);
      if (response.ok) {
        const data = await response.json().catch(() => ({}));
        window._sr.authState = {
          authenticated: !!data.authenticated,
          required: !!data.required,
          allowPlayerAccess: !!data.allowPlayerAccess,
        };
        updateLogoutButton();
        if (!isPlayer) setAuthLocked(false);
        return true;
      }
      if (response.status === 401 || response.status === 403) {
        window._sr.authState = { authenticated: false, required: true, allowPlayerAccess: false };
        updateLogoutButton();
        const isOk = await ensureAuth({ dismissable: false });
        if (isOk) {
          window._sr.authState = { authenticated: true, required: true, allowPlayerAccess: false };
          updateLogoutButton();
          if (!isPlayer) setAuthLocked(false);
          return true;
        }
      }
    } catch {}
    if (!isPlayer) setAuthLocked(false);
    return true;
  }

  /**
   * Binds the floating dashboard logout button to clear the server session cookie and prompt for re-authentication.
   * @returns {void}
   */
  function initLogoutButton() {
    const logoutButton = element("auth-logout");
    if (!logoutButton) return;
    logoutButton.onclick = async () => {
      try {
        await fetch(`${base}/auth/logout`, { method: "POST" });
      } catch {}
      window._sr.authState = { ...(window._sr.authState || {}), authenticated: false };
      updateLogoutButton();
      setAuthLocked(true);
      const isOk = await ensureAuth({ dismissable: false });
      if (isOk) {
        window._sr.authState = { ...(window._sr.authState || {}), authenticated: true };
        setAuthLocked(false);
        updateLogoutButton();
      }
    };
  }
  // #endregion

  // #region Network Helpers
  /**
   * Fetch a URL and parse the response as JSON, returning a normalized result object.
   * @param {string} url - The URL to fetch.
   * @param {RequestInit} [options] - Optional fetch options.
   * @param {boolean} [allowPrompt=true] - Whether to prompt for authentication on 401/403 responses.
   * @returns {Promise<{isOk: boolean, status: number, data: *}>} The normalized fetch response object.
   */
  async function fetchJson(url, options = {}, allowPrompt = true) {
    try {
      const requestGeneration = authGeneration;
      const response = await fetch(url, options);
      if ((response.status === 401 || response.status === 403) && allowPrompt) {
        if (authGeneration !== requestGeneration) return fetchJson(url, options, false);
        setAuthLocked(true);
        const isOk = await ensureAuth({ dismissable: false });
        if (isOk) {
          setAuthLocked(false);
          return fetchJson(url, options, false);
        }
      }
      const text = await response.text();
      try {
        return { isOk: response.ok, status: response.status, data: JSON.parse(text) };
      } catch {
        return { isOk: response.ok, status: response.status, data: text };
      }
    } catch (error) {
      if (isPageUnloading || error?.name === "AbortError") return { isOk: false, status: 0, data: null };
      console.error("fetchJson error for", url, error);
      return { isOk: false, status: 0, data: { error: String(error), message: error?.message ?? String(error), url } };
    }
  }

  /**
   * Extracts the inner data object from a standardized server response envelope.
   * @param {Object} response - The normalized fetch response object.
   * @returns {*} The actual result data.
   */
  function getData(response) {
    return response?.data?.data ?? response?.data;
  }

  /**
   * Renders the shared Shoko Relay styled checkbox markup.
   * @param {Object} options - Checkbox rendering options.
   * @param {string} [options.id] - Optional input element ID.
   * @param {string} options.title - Main checkbox title label.
   * @param {string} [options.description] - Optional secondary description text.
   * @param {string|number} [options.value] - Optional input value attribute.
   * @param {boolean} [options.blockDescription=false] - Whether to render the description as a block element without a line break.
   * @returns {string} The HTML markup string for the checkbox label.
   */
  function renderCheckboxHtml({ id = "", title, description = "", value = "", blockDescription = false }) {
    const idAttr = id ? ` id="${esc(id)}"` : "";
    const valueAttr = value !== "" ? ` value="${esc(value)}"` : "";
    const descHtml = description ? (blockDescription ? `<small class="shoko-checkbox-desc" style="display:block">${esc(description)}</small>` : `<br /><small>${esc(description)}</small>`) : "";
    return `<label class="shoko-checkbox"><input${idAttr} type="checkbox"${valueAttr}>
      <span class="shoko-checkbox-icon" aria-hidden="true">
      <svg class="unchecked"><use href="img/icons.svg#checkbox-blank-circle-outline"></use></svg>
      <svg class="checked"><use href="img/icons.svg#checkbox-marked-circle-outline"></use></svg></span>
      <span class="shoko-checkbox-text"><span class="shoko-checkbox-title">${esc(title)}</span>${descHtml}</span></label>`;
  }
  // #endregion

  // #region Helpers
  /**
   * Builds a human-readable summary string and error count using server-provided summary fields with minimal fallback for validation errors.
   * @param {Object} response - The normalized fetch response object.
   * @returns {{text: string, errorCount: number}} Summarized details.
   */
  function summarizeResult(response) {
    const responseData = getData(response);
    const envelopeSummary = response?.data?.summary;
    const envelopeErrors = Number(response?.data?.errorCount) || 0;
    if (envelopeSummary) return { text: envelopeSummary, errorCount: envelopeErrors };
    if (!responseData) return { text: "", errorCount: envelopeErrors };
    if (responseData.errors && typeof responseData.errors === "object" && !Array.isArray(responseData.errors)) {
      const messages = Object.values(responseData.errors).flat();
      if (messages.length > 0) return { text: messages.join(", "), errorCount: messages.length };
    }
    if (response.isOk === false && responseData.title && !responseData.message) return { text: responseData.title, errorCount: 1 };
    const text = typeof responseData === "string" ? (responseData.length > 200 ? responseData.substring(0, 200) + "..." : responseData) : "";
    return { text, errorCount: envelopeErrors };
  }

  /**
   * Displays a toast notification.
   * @param {string} message - HTML message content.
   * @param {"info"|"success"|"warning"|"error"} [type="info"] - Toast severity.
   * @param {number} [timeout=5000] - Auto-dismiss delay in ms.
   * @param {string|null} [key=null] - Optional deduplication key; any existing toast with the same key is dismissed first.
   * @returns {HTMLElement|null} The toast element.
   */
  function showToast(message, type = "info", timeout = 5000, key = null) {
    const container = element("toast-container");
    if (!container) return null;
    if (key) container.querySelectorAll(".toast").forEach((existing) => existing.dataset.toastKey === key && (existing._dismiss ? existing._dismiss(true) : existing.click()));
    const toast = document.createElement("div");
    toast.className = `toast ${type || "info"}`;
    if (key) toast.dataset.toastKey = key;
    toast.tabIndex = 0;
    toast.innerHTML = `<span class="toast-message">${message}</span>`;
    if (timeout > 0) {
      const bar = document.createElement("div");
      bar.className = "toast-progress-bar";
      bar.style.animationDuration = `${timeout}ms`;
      toast.appendChild(bar);
    }
    container.appendChild(toast);
    requestAnimationFrame(() => toast.classList.add("visible"));
    let timer = null;
    /**
     * Dismisses the toast notification, optionally removing it immediately without fading.
     * @param {boolean} [immediate=false] - Whether to remove the DOM node immediately.
     * @returns {void}
     */
    const dismiss = (immediate = false) => {
      clearTimeout(timer);
      delete toast.dataset.toastKey;
      if (immediate) {
        toast.remove();
        return;
      }
      toast.classList.remove("visible");
      setTimeout(() => toast.remove(), 300);
    };
    timer = timeout > 0 ? setTimeout(dismiss, timeout) : null;
    toast._dismiss = dismiss;
    toast.onclick = () => dismiss();
    return toast;
  }

  /**
   * Show success/error toasts for HTTP responses with report-link injection and summary.
   * @param {Object} response - The normalized fetch response object.
   * @param {string} label - Identifies the operation.
   * @param {Object} [options] - Display options.
   * @returns {void}
   */
  function toastOperation(response, label, options = {}) {
    const { summary, hideOnSucceed, type, key } = options;
    const { text, errorCount } = summarizeResult(response);
    const reportUrl = response.data?.reportUrl;
    const reportLink = reportUrl ? `[<a href="${esc(reportUrl)}" target="_blank" rel="noopener noreferrer" class="report-link">view report</a>]` : "";
    const status = (response.data?.status || "").toLowerCase();
    const toastKey =
      key ||
      (reportUrl
        ? reportUrl
            .split("?")[0]
            .split("/")
            .pop()
            .replace(/\.report$/i, "")
        : label);

    if (response.isOk) {
      const display = summary || response.data?.message || (status !== "ok" ? status : null) || text || "Complete";
      const toastType = type || (status === "queued" ? "info" : status === "cancelled" ? "warning" : errorCount > 0 ? "error" : "success");
      const persistence = status === "queued" ? TOAST_MS : errorCount > 0 ? 0 : (hideOnSucceed ?? (reportUrl ? 0 : TOAST_MS));
      showToast(`${esc(label)}: ${esc(display)} ${reportLink}`, toastType, persistence, toastKey);
    } else {
      const display = summary || response.data?.message || text || (typeof response.data === "string" ? response.data : JSON.stringify(response.data));
      showToast(`${esc(label)} Failed: ${esc(display)} ${reportLink}`, "error", 0, toastKey);
    }
  }

  /**
   * Opens a modal and attaches automated close handlers.
   * @param {HTMLElement} modal - The modal element.
   * @param {Function|null} [onClose=null] - Optional callback invoked when the modal closes.
   * @param {boolean} [dismissable=true] - Whether clicking outside or pressing Escape can close the modal.
   * @returns {Function} Close function.
   */
  function openModal(modal, onClose = null, dismissable = true) {
    if (!modal) return () => {};
    modal.setAttribute("aria-hidden", "false");
    modal.classList.add("open");
    document.body.style.overflow = "hidden";
    const close = () => {
      modal.setAttribute("aria-hidden", "true");
      modal.classList.remove("open");
      document.body.style.overflow = "";
      if (dismissable) {
        modal.removeEventListener("click", onOverlay);
        document.removeEventListener("keydown", onKey);
      }
      onClose?.();
    };
    const onOverlay = (event) => event.target === modal && close();
    const onKey = (event) => event.key === "Escape" && close();
    if (dismissable) {
      modal.addEventListener("click", onOverlay);
      document.addEventListener("keydown", onKey);
    }
    const firstInput = modal.querySelector("[data-autofocus]") || modal.querySelector("button:not([hidden]), textarea, input:not([type='hidden'])");
    setTimeout(() => firstInput?.focus(), 10);
    return close;
  }

  /**
   * Updates or clears an element's tooltip text, synchronizing with the custom tooltip observer state.
   * @param {HTMLElement|null} targetElement - The element whose tooltip should be updated.
   * @param {string} [text=""] - The tooltip text to set, or empty to clear.
   * @returns {void}
   */
  function setTooltip(targetElement, text = "") {
    if (!targetElement) return;
    if (text) {
      if (targetElement.dataset.tooltipText !== undefined) targetElement.dataset.tooltipText = text;
      else targetElement.title = text;
    } else {
      delete targetElement.dataset.tooltipText;
      targetElement.removeAttribute("title");
      targetElement.removeAttribute("aria-describedby");
    }
  }

  /**
   * Updates element title from data-mode or data-state for tooltips.
   * @param {HTMLElement} targetElement - The target element.
   * @returns {void}
   */
  function updatePlaybackTooltip(targetElement) {
    if (!targetElement) return;
    const key = targetElement.getAttribute("data-mode") || targetElement.getAttribute("data-state");
    const label = PLAYBACK_LABELS[key];
    if (label) setTooltip(targetElement, label);
  }

  /** @type {Promise<*>} Tracks the latest in-flight settings persistence promise. */
  let pendingSettingsSave = Promise.resolve();

  /**
   * Persists the plugin configuration to the server.
   * @param {Object} config - The configuration object to save.
   * @returns {Promise<Object>} The server response.
   */
  function saveSettings(config) {
    const run = pendingSettingsSave.then(async () => {
      const cleanConfig = JSON.parse(JSON.stringify(config));
      delete cleanConfig.PlexLibrary;
      delete cleanConfig.PlexAuth;
      const body = JSON.stringify(cleanConfig);
      const response = await fetchJson(configUrl, {
        method: "POST",
        keepalive: new Blob([body]).size < 60000,
        headers: { "Content-Type": "application/json" },
        body,
      });
      if (!response.isOk && !isPageUnloading) toastOperation(response, "Settings Save");
      else if (response.isOk) window._sr.applyConfigSyncState?.(response.data);
      return response;
    });
    pendingSettingsSave = run.catch(() => {});
    return run;
  }

  /**
   * Waits for any pending configuration saves to complete before running dependent actions.
   * @returns {Promise<void>}
   */
  async function flushSaves() {
    await pendingSettingsSave;
  }
  /**
   * Animates a collapsible element's height open or closed using the Web Animations API, cancelling any overlapping animation on the same element.
   * @param {HTMLElement} targetElement - The element whose height is animated.
   * @param {boolean} isOpening - True to expand from 0px; false to collapse to 0px.
   * @param {number} [duration=250] - Animation duration in milliseconds.
   * @param {Object} [callbacks] - Optional lifecycle callbacks.
   * @param {Function} [callbacks.onStart] - Invoked immediately before measuring the target height when opening.
   * @param {Function} [callbacks.onFinish] - Invoked after completion or cancellation when this animation is still the latest.
   * @returns {Animation} The started Web Animation instance.
   */
  const activeHeightAnimations = new WeakMap();
  function animateHeight(targetElement, isOpening, duration = 250, { onStart, onFinish } = {}) {
    activeHeightAnimations.get(targetElement)?.cancel();
    if (isOpening) onStart?.();
    const startHeight = isOpening ? "0px" : `${targetElement.offsetHeight}px`;
    const endHeight = isOpening ? `${targetElement.offsetHeight}px` : "0px";
    const animation = targetElement.animate({ height: [startHeight, endHeight] }, { duration, easing: "ease" });
    activeHeightAnimations.set(targetElement, animation);
    animation.onfinish = animation.oncancel = () => {
      if (activeHeightAnimations.get(targetElement) !== animation) return;
      activeHeightAnimations.delete(targetElement);
      targetElement.style.height = "";
      onFinish?.();
    };
    return animation;
  }
  // #endregion

  // #region Global Object
  const authReady = checkInitialAuth();

  // Populate shared global object IMMEDIATELY so feature scripts can destructure it
  window._sr = Object.assign(window._sr || {}, {
    base,
    shokoBase,
    configUrl,
    authReady,
    element,
    esc,
    TOAST_MS,
    ensureAuth,
    updateLogoutButton,
    fetchJson,
    showToast,
    toastOperation,
    openModal,
    setTooltip,
    updatePlaybackTooltip,
    getData,
    saveSettings,
    flushSaves,
    summarizeResult,
    renderCheckboxHtml,
    animateHeight,
    actions: {},
    /**
     * Synchronizes links, user mappings, schedule override status, FFmpeg availability, normalized fields, and VFS state from a server /config response payload.
     * @param {Object|null|undefined} data - Response payload containing optional links, userMappings, scheduleStatus, ffmpeg, normalized, and vfsInitialized fields.
     * @returns {void}
     */
    applyConfigSyncState: (data) => {
      if (!data) return;
      if (data.links) window._sr.providerLinks = data.links;
      if (data.ffmpeg) window._sr.ffmpegStatus = data.ffmpeg;
      if (data.vfsInitialized !== undefined) window._sr.vfsInitialized = !!data.vfsInitialized;
      if (data.normalized) {
        const pathMap = {
          folderExclusions: "Advanced.FolderExclusions",
          managedFolderExclusions: "Advanced.ManagedFolderExclusions",
          collectionExclusions: "Advanced.CollectionExclusions",
          tagOverrides: "TagOverrides",
        };
        for (const [key, configPath] of Object.entries(pathMap)) {
          if (data.normalized[key] === undefined) continue;
          if (window.relaySettings) window._sr.setValueByPath(window.relaySettings, configPath, data.normalized[key]);
          const control = document.querySelector(`[data-config-path="${configPath}"]`);
          if (control && control !== document.activeElement) control.value = data.normalized[key];
        }
      }
      if (data.userMappings) {
        window._sr.userMappingsData = data.userMappings;
        if (window.relaySettings?.Automation) window.relaySettings.Automation.UserMappings = data.userMappings.raw || "";
        window._sr.renderSyncUserMappings?.();
      }
      if (data.scheduleStatus) window._sr.scheduleStatus = data.scheduleStatus;
      if (data.scheduleStatus || data.ffmpeg || data.vfsInitialized !== undefined) window._sr.updateControlStates?.();
    },
    /**
     * Merges a freshly fetched configuration payload into the shared in-memory configuration instance.
     * @param {Object} fresh - The unwrapped configuration object retrieved from the server.
     * @returns {Object} The shared configuration object reference.
     */
    syncConfig: (fresh) => {
      if (!sharedConfig) sharedConfig = fresh || {};
      else if (fresh) Object.assign(sharedConfig, fresh);
      window.relaySettings = sharedConfig;
      return sharedConfig;
    },
    /**
     * Unwraps a configuration payload envelope if present.
     * @param {Object} data - The raw response payload.
     * @returns {Object} The unwrapped configuration object.
     */
    unwrapConfig: (data) => (data?.payload !== undefined ? data.payload || {} : data || {}),
    /**
     * Retrieves a nested property value using a dot-delimited path.
     * @param {Object} objectValue - The source object.
     * @param {string} path - The dot-delimited property path.
     * @returns {*} The resolved property value, or undefined.
     */
    getValueByPath: (objectValue, path) => path.split(".").reduce((curr, key) => curr?.[key], objectValue),
    /**
     * Sets a nested property value using a dot-delimited path, creating intermediate objects as needed.
     * @param {Object} objectValue - The target object.
     * @param {string} path - The dot-delimited property path.
     * @param {*} value - The value to assign.
     * @returns {void}
     */
    setValueByPath: (objectValue, path, value) => {
      const parts = path.split(".");
      const last = parts.pop();
      const target = parts.reduce((curr, key) => ((curr[key] ??= {}), curr[key]), objectValue);
      target[last] = value;
    },
    /**
     * Binds an HTML form control to a nested configuration path and persists changes.
     * @param {HTMLElement|string} target - The DOM element or its ID.
     * @param {string} path - The dot-delimited configuration path.
     * @param {Object} config - The shared configuration object.
     * @param {Function} persistFn - Async function called to persist changes.
     * @param {"text"|"number"|"check"} [type="text"] - Input value parsing mode.
     * @returns {void}
     */
    bindConfig: (target, path, config, persistFn, type = "text") => {
      const targetElement = typeof target === "string" ? element(target) : target;
      if (!targetElement) return;
      const value = window._sr.getValueByPath(config, path);
      if (type === "check") targetElement.checked = !!value;
      else targetElement.value = value ?? "";
      targetElement.onchange = async () => {
        let newValue = type === "check" ? targetElement.checked : type === "number" ? Number(targetElement.value) || 0 : targetElement.value;
        window._sr.setValueByPath(config, path, newValue);
        await persistFn(config);
      };
    },
    /**
     * Cycles through an array of modes in a given direction.
     * @param {string} current - The currently active mode.
     * @param {string[]} modes - The ordered list of valid modes.
     * @param {number} [direction=1] - Step direction (1 for forward, -1 for backward).
     * @returns {string} The next mode in sequence.
     */
    cycleMode: (current, modes, direction = 1) => modes[(modes.indexOf(current) + direction + modes.length) % modes.length],
  });
  // #endregion

  // #region Feature Logic
  /**
   * Initializes the custom hover tooltip overlay for elements with title attributes.
   * @returns {void}
   */
  function initTooltips() {
    if (element("shoko-tooltip")) return;
    const tooltipElement = document.createElement("div");
    tooltipElement.id = "shoko-tooltip";
    tooltipElement.className = "tooltip-core tooltip-box tooltip-dark tooltip-place-top";
    tooltipElement.setAttribute("role", "status");
    tooltipElement.setAttribute("aria-hidden", "true");
    tooltipElement.innerHTML = '<div class="tooltip-arrow"></div><div class="rt-content"></div>';
    document.body.appendChild(tooltipElement);
    const content = tooltipElement.querySelector(".rt-content");
    let showTimer;
    let hideTimer;

    /**
     * Displays the hover tooltip positioned relative to the target element.
     * @param {HTMLElement} target - The hovered element providing tooltip text.
     * @returns {void}
     */
    const show = (target) => {
      clearTimeout(hideTimer);
      const text = target.dataset.tooltipText || target.getAttribute("data-tooltip") || target.getAttribute("title");
      if (target.disabled || !text || target === document.activeElement || target.matches("input:focus, textarea:focus, select:focus") || target.querySelector(":focus")) return;
      if (target.dataset.tooltipOverflowOnly === "true" && target.scrollWidth <= target.clientWidth) return;
      const isTruncated = target.dataset.tooltipTruncate === "true";
      const viewportWidth = document.documentElement.clientWidth;
      const viewportHeight = document.documentElement.clientHeight;
      const margin = 10;
      const maxTooltipWidth = Math.max(120, viewportWidth - margin * 2);

      content.textContent = text;
      tooltipElement.style.left = "0px";
      tooltipElement.style.top = "0px";
      tooltipElement.style.maxWidth = `${isTruncated ? Math.min(480, maxTooltipWidth) : maxTooltipWidth}px`;
      tooltipElement.className = `tooltip-core tooltip-box tooltip-dark tooltip-show${isTruncated ? " tooltip-truncate" : ""}`;
      tooltipElement.setAttribute("aria-hidden", "false");
      const disabledChild = target.tagName !== "LABEL" ? target.querySelector(":disabled, [disabled]") : null;
      const bounds = disabledChild ? disabledChild.getBoundingClientRect() : target.getBoundingClientRect();
      let place = "top";
      let top = bounds.top - tooltipElement.offsetHeight - margin;
      let left = bounds.left + bounds.width / 2 - tooltipElement.offsetWidth / 2;
      if (top < margin) {
        const spaceBelow = viewportHeight - bounds.bottom;
        if (spaceBelow > tooltipElement.offsetHeight + margin) {
          top = bounds.bottom + margin;
          place = "bottom";
        }
      }
      const minLeft = margin;
      const maxLeft = viewportWidth - tooltipElement.offsetWidth - margin;
      const clampedLeft = Math.max(minLeft, Math.min(left, maxLeft));
      const arrow = tooltipElement.querySelector(".tooltip-arrow");
      if (arrow) arrow.style.marginLeft = `${left - clampedLeft}px`;
      tooltipElement.classList.add(`tooltip-place-${place}`);
      tooltipElement.style.left = `${Math.round(clampedLeft + window.scrollX)}px`;
      tooltipElement.style.top = `${Math.round(top + window.scrollY)}px`;
      target.setAttribute("aria-describedby", "shoko-tooltip");
    };

    /**
     * Hides the hover tooltip and cancels any pending display timer.
     * @returns {void}
     */
    const hide = () => {
      clearTimeout(showTimer);
      clearTimeout(hideTimer);
      tooltipElement.classList.remove("tooltip-show");
      tooltipElement.classList.add("tooltip-closing");
      tooltipElement.setAttribute("aria-hidden", "true");
      hideTimer = setTimeout(() => {
        tooltipElement.classList.remove("tooltip-closing", "tooltip-truncate");
        tooltipElement.style.left = "0px";
        tooltipElement.style.top = "0px";
        content.textContent = "";
      }, 150);
    };

    window.addEventListener("blur", hide);
    document.addEventListener("mouseleave", hide);

    /**
     * Attaches custom tooltip handlers to an element carrying a title attribute.
     * @param {HTMLElement} target - The element to inspect and bind.
     * @returns {void}
     */
    const attach = (target) => {
      if (target.title) {
        target.dataset.tooltipText = target.title;
        target.removeAttribute("title");
        if (!target.dataset.tooltipAttached) {
          target.dataset.tooltipAttached = "true";
          target.addEventListener("mouseenter", () => {
            showTimer = setTimeout(() => {
              if (target.matches(":hover")) show(target);
            }, 100);
          });
          target.addEventListener("mouseleave", hide);
          target.addEventListener("mousedown", hide);
          target.addEventListener("focusin", hide);
          target.addEventListener("input", hide);
        }
      }
    };

    document.querySelectorAll("[title]").forEach(attach);
    new MutationObserver((mutations) => {
      mutations.forEach((mutation) => {
        mutation.addedNodes.forEach((node) => {
          if (node.nodeType === 1) {
            attach(node);
            node.querySelectorAll("[title]").forEach(attach);
          }
        });
        if (mutation.type === "attributes" && mutation.attributeName === "title" && mutation.target.nodeType === 1) attach(mutation.target);
      });
    }).observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ["title"] });
  }
  // #endregion

  // #region Lifecycle Execution
  initLogoutButton();
  initTooltips();
  // #endregion
})();
