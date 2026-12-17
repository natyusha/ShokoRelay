/**
 * @file dashboard.js
 * @description Dashboard-exclusive task synchronization, lockouts, and endpoint routing.
 */
(() => {
  if (window.self === window.top) document.documentElement.style.scrollbarGutter = "stable";

  const { base, element, TOAST_MS, fetchJson, showToast, toastOperation, getData, openModal } = window._sr;

  /** @type {string[]} Array of all managed task identifiers configured on the server. */
  const MANAGED_TASK_IDS = Object.values(window._sr?.tasks || {});

  /** @type {string} LocalStorage key tracking acknowledged completion IDs across page loads without hiding results from other open tabs. */
  const SEEN_TASKS_KEY = "sr-seen-task-results";

  /**
   * Reads the persisted map of acknowledged task completion IDs from localStorage.
   * @returns {Object<string, string>} A map of task names to their last acknowledged completion IDs.
   */
  function loadSeenTaskResults() {
    try {
      const parsed = JSON.parse(localStorage.getItem(SEEN_TASKS_KEY) || "{}");
      return parsed && typeof parsed === "object" && !Array.isArray(parsed) ? parsed : {};
    } catch {
      return {};
    }
  }

  /** @type {Object<string, string>} Per-tab map of completion IDs already surfaced as toasts in this tab. */
  const seenTaskResults = loadSeenTaskResults();

  /**
   * Marks a completion ID as seen in the current tab and persists it so newly opened or refreshed tabs do not replay old toasts.
   * @param {string} taskName - The task identifier.
   * @param {string} resultId - The unique completion ID returned by the server.
   * @returns {void}
   */
  function markTaskResultSeen(taskName, resultId) {
    seenTaskResults[taskName] = resultId;
    try {
      const stored = loadSeenTaskResults();
      stored[taskName] = resultId;
      localStorage.setItem(SEEN_TASKS_KEY, JSON.stringify(stored));
    } catch {}
  }

  // #region Helpers
  /**
   * Toggle a button's loading state by adding/removing a spinner overlay.
   * @param {HTMLElement} button - The button element to modify.
   * @param {boolean} isLoading - Whether to enable or disable the loading state.
   * @returns {void}
   */
  function setButtonLoading(button, isLoading) {
    if (!button) return;
    button.classList.toggle("loading", isLoading);
    isLoading ? button.setAttribute("disabled", "") : button.removeAttribute("disabled");
    if (isLoading && !button.querySelector(".button-spinner")) {
      const spinner = document.createElement("span");
      spinner.className = "button-spinner";
      spinner.innerHTML = '<svg class="icon-svg"><use href="img/icons.svg#loading"></use></svg>';
      button.appendChild(spinner);
    } else if (!isLoading) button.querySelector(".button-spinner")?.remove();
  }

  /**
   * Fetches the list of generated task reports from the server and renders them with timestamps and error badges.
   * @returns {Promise<void>}
   */
  async function loadReports() {
    const reportsList = element("reports-list");
    if (!reportsList) return;

    const response = await fetchJson(base + "/reports/list");
    if (response.isOk) {
      const files = getData(response) || [];
      if (files.length > 0) {
        reportsList.innerHTML = "";
        files.forEach((file) => {
          const listItem = document.createElement("li");
          listItem.className = "report-item";

          const link = document.createElement("a");
          link.href = `${base}/reports/${file.name}`;
          link.target = "_blank";
          link.rel = "noopener noreferrer";
          link.textContent = file.friendlyName;
          link.className = "report-link";

          const nameMeta = document.createElement("small");
          nameMeta.textContent = `(${file.name})`;

          listItem.append(link, nameMeta);

          if (file.lastModifiedUtc) {
            const modifiedDate = new Date(file.lastModifiedUtc);
            if (!Number.isNaN(modifiedDate.getTime())) {
              const timeMeta = document.createElement("small");
              timeMeta.className = "report-time";
              timeMeta.textContent = `\u2022 ${modifiedDate.toLocaleString()}`;
              listItem.appendChild(timeMeta);
            }
          }

          if (file.errorCount > 0) {
            const errorBadge = document.createElement("span");
            errorBadge.className = "report-error-badge";
            errorBadge.textContent = `${file.errorCount} Error${file.errorCount === 1 ? "" : "s"}`;
            errorBadge.title = `${file.errorCount} error(s) recorded in the latest report`;
            listItem.appendChild(errorBadge);
          }

          reportsList.appendChild(listItem);
        });
      } else {
        reportsList.innerHTML = '<li class="placeholder">No reports generated yet. Click any "Generate" or automation button on the dashboard to start a task.</li>';
      }
    } else {
      reportsList.innerHTML = '<li class="placeholder">Failed to load task reports list from server.</li>';
    }
  }

  let isTaskSyncing = false;

  /**
   * Polls the server for active tasks and completed results, synchronizing the UI button states and disabling sub-tasks during automation runs.
   * @returns {Promise<void>}
   */
  async function syncActiveTasks() {
    if (isTaskSyncing) return;
    isTaskSyncing = true;
    try {
      const response = await fetchJson(base + "/tasks/active", {}, false);
      if (!response.isOk) return;
      const activeTasks = getData(response) || [];
      const isAutoRunning = activeTasks.includes(window._sr.tasks.plexAutomationRun);
      const isPlexLinked = !!window._sr.isPlexLinked;
      const isFfmpegMissing = window._sr.ffmpegStatus?.available === false;

      MANAGED_TASK_IDS.forEach((taskId) => {
        const button = element(taskId);
        if (!button) return;

        if (isAutoRunning && [window._sr.tasks.plexCollectionsBuild, window._sr.tasks.plexRatingsApply, window._sr.tasks.plexImagesSync].includes(taskId)) {
          setButtonLoading(button, false);
          button.disabled = true;
        } else {
          setButtonLoading(button, activeTasks.includes(taskId) || button.classList.contains("clicking"));
          if (button.classList.contains("plex-auth") && !isPlexLinked) button.disabled = true;
          if (isFfmpegMissing && [window._sr.tasks.atMp3Build, window._sr.tasks.atMp3Audit].includes(taskId)) button.disabled = true;
        }
      });

      const completeResponse = await fetchJson(base + "/tasks/completed", {}, false);
      const completeData = getData(completeResponse);
      if (completeResponse.isOk && completeData) {
        let hasNewReports = false;
        for (const [taskName, entry] of Object.entries(completeData)) {
          const button = element(taskName);
          if (button?.classList.contains("clicking")) continue;
          const resultId = entry?.id || entry?.Id;
          const result = entry?.result ?? entry?.Result ?? entry;
          if (resultId && seenTaskResults[taskName] === resultId) continue;

          const status = (result.status || result.Status || "").toLowerCase();
          const isOk = status === "ok" || status === "cancelled";

          toastOperation({ isOk, data: result }, button?.dataset.relayLabel || taskName.replace(/-/g, " "), { hideOnSucceed: 0, key: taskName });
          if (resultId) markTaskResultSeen(taskName, resultId);
          hasNewReports = true;
          if (taskName === window._sr.tasks.plexAuthRefresh) window._sr.refreshPlexState?.();
          if (taskName === window._sr.tasks.atMp3Build && status === "ok") window._sr.playBatchMp3Result?.(result);
          if ([window._sr.tasks.vfsBuild, window._sr.tasks.vfsAudit].includes(taskName))
            fetchJson(window._sr.configUrl, {}, false).then((cfgResponse) => cfgResponse.isOk && window._sr.applyConfigSyncState?.(cfgResponse.data));
        }
        if (hasNewReports) loadReports();
      }
    } finally {
      isTaskSyncing = false;
    }
  }

  /**
   * Core logic to wrap an async action with loading states and task management.
   * @param {HTMLElement} button - The button element trigger.
   * @param {Function} handler - The async function to execute.
   * @returns {Promise<void>}
   */
  async function runAction(button, handler) {
    if (!button || button.classList.contains("clicking")) return;
    button.classList.add("clicking");
    setButtonLoading(button, true);
    const taskId = button.id;
    let wasQueued = false;
    try {
      wasQueued = (await handler(button)) === "queued";
    } finally {
      button.classList.remove("clicking");
      if (wasQueued || (taskId && MANAGED_TASK_IDS.includes(taskId))) syncActiveTasks();
      else setTimeout(() => setButtonLoading(button, false), TOAST_MS);
      if (!wasQueued) loadReports();
    }
  }

  /**
   * Initialize a button as an aria-pressed toggle with a click handler.
   * @param {HTMLElement|string} button - The button element or its DOM id.
   * @param {boolean} [defaultState=false] - Initial pressed state.
   * @returns {HTMLElement|null} The resolved button element.
   */
  function initToggle(button, defaultState = false) {
    const buttonElement = typeof button === "string" ? element(button) : button;
    if (!buttonElement) return null;
    if (!buttonElement.hasAttribute("aria-pressed")) buttonElement.setAttribute("aria-pressed", String(!!defaultState));
    buttonElement.onclick = () => buttonElement.setAttribute("aria-pressed", buttonElement.getAttribute("aria-pressed") === "true" ? "false" : "true");
    return buttonElement;
  }

  /**
   * Initializes the Quick Actions Dry Run toggle button and synchronizes its tooltip text.
   * @returns {void}
   */
  function initQuickActionsDryRun() {
    const dryRunButton = initToggle("quick-actions-dry-run", false);
    if (!dryRunButton) return;

    const baseHandler = dryRunButton.onclick;
    dryRunButton.onclick = () => {
      baseHandler?.();
      const isPressed = dryRunButton.getAttribute("aria-pressed") === "true";
      window._sr.setTooltip(dryRunButton, `Dry Run Mode: ${isPressed ? "On" : "Off"}`);
    };
  }
  // #endregion

  // #region Global Exports
  Object.assign(window._sr, {
    runAction,
    initToggle,
    setButtonLoading,
    /**
     * Binds an async click handler to a button element wrapped with loading state management.
     * @param {HTMLElement|string} button - The button element or its DOM id.
     * @param {Function} handler - The async action handler to execute on click.
     * @returns {void}
     */
    withButtonAction: (button, handler) => {
      const buttonElement = typeof button === "string" ? element(button) : button;
      if (buttonElement) buttonElement.onclick = () => runAction(buttonElement, handler);
    },
  });
  // #endregion

  // #region Global Dispatcher
  document.addEventListener("click", (event) => {
    const target = event.target.closest("[data-relay-endpoint], [data-relay-action]");
    if (!target) return;

    const isDryRunMode = element("quick-actions-dry-run")?.getAttribute("aria-pressed") === "true" && target.dataset.relayDryRun === "true";

    /**
     * Dispatches a configured endpoint request or registered action for a clicked control.
     * @param {HTMLElement} button - The triggered button element.
     * @param {boolean} [forceDryRun=false] - Whether to force dryRun=true on the request endpoint.
     * @returns {Promise<*>} The returned server status when applicable.
     */
    const action = async (button, forceDryRun = false) => {
      let endpoint = button.dataset.relayEndpoint;
      const actionKey = button.dataset.relayAction;
      const label = button.dataset.relayLabel;
      const paramFnName = button.dataset.relayParams;
      const method = button.dataset.relayMethod || "GET";
      const persistAttr = button.dataset.relayPersist === "true";

      if (endpoint) {
        const useDryRun = forceDryRun || isDryRunMode;
        if (useDryRun && button.dataset.relayDryRun === "true")
          endpoint = /dryRun=false/i.test(endpoint) ? endpoint.replace(/dryRun=false/i, "dryRun=true") : `${endpoint}${endpoint.includes("?") ? "&" : "?"}dryRun=true`;

        let url = base + endpoint;
        if (paramFnName && typeof window._sr[paramFnName] === "function") {
          const paramString = window._sr[paramFnName]().toString();
          if (paramString) url += (url.includes("?") ? "&" : "?") + paramString;
        }
        if (MANAGED_TASK_IDS.includes(button.id)) url += (url.includes("?") ? "&" : "?") + "queue=true";
        const hideOnSucceed = persistAttr || useDryRun ? 0 : TOAST_MS;
        const response = await fetchJson(url, { method });
        toastOperation(response, label, { hideOnSucceed, key: MANAGED_TASK_IDS.includes(button.id) ? button.id : label });
        if (button.id === window._sr.tasks.plexAuthRefresh && response.isOk && response.data?.status !== "queued") window._sr.refreshPlexState?.();
        return response.data?.status;
      } else if (actionKey) {
        const handler = window._sr.actions[actionKey];
        if (handler) return await handler(button);
      }
    };

    event.preventDefault();
    const confirmMsg = target.dataset.relayConfirm;
    if (confirmMsg && !(isDryRunMode && target.dataset.relayConfirmDry === "true")) {
      const modal = element("confirm-modal");
      const message = element("confirm-message");
      const execBtn = element("confirm-exec");
      const dryBtn = element("confirm-dry");
      message.innerHTML = confirmMsg;
      execBtn.textContent = target.dataset.relayConfirmButton || "Confirm";
      dryBtn.style.display = target.dataset.relayConfirmDry === "true" ? "" : "none"; // Dynamically display the Dry Run button only if explicitly supported by the action
      const close = openModal(modal);
      element("confirm-cancel").onclick = close;
      execBtn.onclick = () => {
        close();
        runAction(target, (button) => action(button, false));
      };
      dryBtn.onclick = () => {
        close();
        runAction(target, (button) => action(button, true));
      };
    } else runAction(target, (button) => action(button, isDryRunMode));
  });
  // #endregion

  // #region Lifecycle Execution
  initQuickActionsDryRun();

  (async () => {
    await window._sr.authReady;
    setInterval(syncActiveTasks, 3000);
    syncActiveTasks();
    loadReports();
  })();
  // #endregion
})();
