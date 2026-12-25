/**
 * @file browser.js
 * @description Logic for the Shoko Relay VFS Browser, providing a hierarchical view of the virtual filesystem.
 */
(() => {
  const {
    base,
    shokoBase,
    element,
    fetchJson,
    setTooltip,
    showToast,
    toastOperation,
    getData,
    initSearchInteractions,
    createTreeDetailsTemplate,
    setTreeLink,
    initTreeDelegation,
    createChunkedTreeRenderer,
    captureTreeState,
    restoreTreeState,
    scrollToTreeElement,
    initLiveTreePolling,
    TOAST_MS,
  } = window._sr;

  /** @type {HTMLElement} The container element for the VFS tree. */
  const vfsTree = element("tree");
  /** @type {HTMLInputElement} The search filter input element. */
  const uiFilter = element("filter");
  /** @type {HTMLButtonElement} The clear button for the search filter. */
  const uiFilterClear = element("filter-clear");
  /** @type {HTMLElement} The element displaying the total series count. */
  const vfsCount = element("vfs-count");
  /** @type {HTMLButtonElement} The button used to refresh VFS Browser series titles and tree data. */
  const vfsRefresh = element("vfs-refresh");
  /** @type {HTMLElement} The container element for the root selection tabs. */
  const rootTabs = element("root-tabs");

  /** @type {string} Local storage key for persisting the active tab. */
  const TABS_KEY = "vfs-active-tab";

  /** @type {Object[]} Array of root objects (including virtual "All" tab) containing series hierarchies. */
  let displayRoots = [];
  /** @type {string} The name of the currently selected VFS root tab. */
  let activeTabName = localStorage.getItem(TABS_KEY) || "All";
  const initialQuery = new URLSearchParams(window.location.search);
  /** @type {number|null} Optional Shoko Series ID requested via query string to auto-expand and scroll to on initial load. */
  let pendingJumpSeriesId = Number.parseInt(initialQuery.get("seriesId") || "", 10) || null;
  /** @type {number|null} Optional AniDB ID requested via query string to auto-expand and scroll to on initial load. */
  let pendingJumpAnidbId = Number.parseInt(initialQuery.get("anidbId") || "", 10) || null;
  /** @type {Map<number, Object>} Maps Shoko Series IDs in the active tab to their summary objects for delegated handlers. */
  const activeSeriesById = new Map();
  /** @type {{render: Function, flush: Function, flushUntil: Function}} Shared progressive chunked renderer for the VFS tree. */
  const treeRenderer = createChunkedTreeRenderer(vfsTree);
  /** @type {Set<number>} Set of Shoko Series IDs with queued server-side Theme.mp3 generation jobs. */
  const queuedThemeIds = new Set();
  /** @type {number|null} Interval timer polling /tasks/active while queued Theme.mp3 jobs are running. */
  let themeQueuePollTimer = null;

  // #region Helpers
  /**
   * Renders a loading spinner inside the tree container to indicate active processing.
   * @returns {void}
   */
  function showLoadingSpinner() {
    if (vfsTree) vfsTree.innerHTML = '<div class="placeholder"><svg class="loading-spinner"><use href="img/icons.svg#loading"></use></svg><div>Loading VFS tree...</div></div>';
  }

  /**
   * Pre-indexes lowercase title and ID string properties on summary series entries for zero-allocation filtering.
   * @param {Object[]} roots - Root tab payloads returned by /vfs/tree.
   * @returns {void}
   */
  function indexRootSeries(roots) {
    for (const root of roots) {
      for (const series of root.series || []) {
        series._lowerTitle = (series.title || "").toLowerCase();
        series._idStr = String(series.id);
        series._anidbStr = series.anidbId ? String(series.anidbId) : "";
      }
    }
  }

  /**
   * Filters the series within the current active root based on user input. Raw integers will match Shoko Series IDs and titles. Supports prefix-based searching:
   * - "a{id}" (e.g., a1234) to restrict results to AniDB IDs starting with the query.
   * - "m{id}" (e.g., m1234) to restrict results to Shoko Series IDs starting with the query.
   * - Appending a trailing space (e.g., "a1234 ") forces an exact ID match.
   * @returns {Object[]} A filtered array of series objects.
   */
  function getFilteredItems() {
    const root = displayRoots.find((rootItem) => rootItem.name === activeTabName);
    if (!root) return [];
    const rawFilter = (uiFilter?.value || "").toLowerCase();
    const filterText = rawFilter.trim();
    if (!filterText) return root.series;

    const isExact = rawFilter.endsWith(" ");
    if (/^a\d+\s*$/.test(rawFilter.trimStart())) {
      const anidbId = filterText.substring(1);
      return root.series.filter((series) => (isExact ? series._anidbStr === anidbId : series._anidbStr.startsWith(anidbId)));
    }
    if (/^m\d+\s*$/.test(rawFilter.trimStart())) {
      const seriesId = filterText.substring(1);
      return root.series.filter((series) => (isExact ? series._idStr === seriesId : series._idStr.startsWith(seriesId)));
    }
    return root.series.filter((series) => series._lowerTitle.includes(filterText) || series._idStr.includes(filterText));
  }
  // #endregion

  // #region Tree & Navigation
  /**
   * Helper to construct a file leaf node with source path tooltip.
   * @param {Object} file - The file metadata object.
   * @returns {HTMLLIElement} The file list item element.
   */
  const createFileLeaf = (file) => {
    const listItem = document.createElement("li");
    const leaf = document.createElement("div");
    leaf.className = "leaf";

    const nameSpan = document.createElement("span");
    nameSpan.textContent = file.name;
    nameSpan.title = file.name;
    nameSpan.dataset.tooltipOverflowOnly = "true";

    const source = file.source || "Unknown";
    const sourceSpan = document.createElement("span");
    sourceSpan.className = "source-path";
    sourceSpan.textContent = source;
    sourceSpan.title = source;
    sourceSpan.dataset.tooltipOverflowOnly = "true";

    leaf.append(nameSpan, sourceSpan);
    listItem.appendChild(leaf);
    return listItem;
  };

  /**
   * Dynamically renders and appends file nodes inside a season container, automatically nesting subdirectories and tagging local subfolders.
   * @param {Object} season - The season data object.
   * @param {HTMLUListElement} seasonUl - The sub-list container element to append file nodes to.
   * @returns {void}
   */
  function renderSeasonContents(season, seasonUl) {
    const subfolders = new Map();
    const directFiles = [];

    season.files.forEach((file) => {
      const parts = file.name.replace(/\\/g, "/").split("/");
      if (parts.length > 1) {
        const subName = parts[0];
        const actualName = parts.slice(1).join("/");
        if (!subfolders.has(subName)) subfolders.set(subName, []);
        subfolders.get(subName).push({ ...file, name: actualName });
      } else directFiles.push(file);
    });

    directFiles.forEach((file) => seasonUl.appendChild(createFileLeaf(file)));

    [...subfolders.entries()]
      .sort((left, right) => left[0].localeCompare(right[0]))
      .forEach(([subFolderName, files]) => {
        const subFolderItem = document.createElement("li");
        const subList = document.createElement("ul");
        const isLocalSubFolder = !!season.isLocal || !season.isMovie || !!season.localSubfolders?.includes(subFolderName);
        const subBadge = isLocalSubFolder ? ' <span class="vfs-local">[local]</span>' : "";
        const subDetails = window._sr.createLazyDetails(subFolderName, subList, (container) => renderSeasonContents({ files, isLocal: isLocalSubFolder, isMovie: season.isMovie }, container), false, subBadge);
        subFolderItem.appendChild(subDetails);
        seasonUl.appendChild(subFolderItem);
      });
  }

  /**
   * Dynamically renders and appends movies, root files, local extra branches, and regular seasons for a specific series.
   * @param {Object} seriesDetails - The series detail payload containing rootFiles and seasons.
   * @param {HTMLUListElement} unorderedList - The container element to append items to.
   * @param {boolean} [forceRender=false] - If true, forces nested season files to render immediately.
   * @returns {void}
   */
  function renderSeriesContents(seriesDetails, unorderedList, forceRender = false) {
    const seasons = seriesDetails.seasons || [];
    const movieSeasons = seasons.filter((season) => season.isMovie);
    const localSeasons = seasons.filter((season) => season.isLocal);
    const regularSeasons = seasons.filter((season) => !season.isMovie && !season.isLocal);

    /**
     * Renders a single season, movie, or local extra branch into the series list.
     * @param {Object} season - The season metadata object.
     * @returns {void}
     */
    const renderSeason = (season) => {
      const seasonListItem = document.createElement("li");
      const seasonList = document.createElement("ul");
      const seasonBadge = season.isLocal
        ? ' <span class="vfs-local">[local]</span>'
        : season.metadataKey
          ? ` <a href="${base}/metadata/${season.metadataKey}?includeChildren=1" class="vfs-link small" target="_blank" rel="noopener noreferrer">[${season.metadataLabel || season.metadataKey}]</a>`
          : "";

      const seasonDetails = window._sr.createLazyDetails(
        season.displayName || season.name,
        seasonList,
        (container) => {
          renderSeasonContents(season, container);
        },
        forceRender,
        seasonBadge,
      );

      seasonListItem.appendChild(seasonDetails);
      unorderedList.appendChild(seasonListItem);
    };

    // Movie Branches First
    movieSeasons.forEach(renderSeason);

    // Direct Root Files Second (e.g. Theme.mp3)
    (seriesDetails.rootFiles || []).forEach((file) => unorderedList.appendChild(createFileLeaf(file)));

    // Show-Level Local Extra Branches Third (no /metadata link)
    localSeasons.forEach(renderSeason);

    // Regular TV Seasons Fourth
    regularSeasons.forEach(renderSeason);
  }

  /**
   * Fetches (once per snapshot) and renders the nested folders and files for an expanded series <details> element.
   * @param {HTMLDetailsElement} details - The expanded series <details> node.
   * @returns {Promise<void>}
   */
  async function loadAndRenderSeriesDetails(details) {
    if (!details || !details.dataset.seriesId || details.dataset.rendered) return;
    details.dataset.rendered = "true";

    const seriesId = Number(details.dataset.seriesId);
    const series = activeSeriesById.get(seriesId);
    const list = details.querySelector(":scope > ul");
    if (!series || !list) return;

    if (!series._details) {
      const response = await fetchJson(`${base}/vfs/tree/${series.id}?root=${encodeURIComponent(activeTabName)}`);
      if (!response.isOk || !response.data) {
        delete details.dataset.rendered;
        list.innerHTML = '<li><div class="placeholder">Failed to load series files.</div></li>';
        return;
      }
      series._details = response.data;
    }

    list.innerHTML = "";
    renderSeriesContents(series._details, list, false);
  }

  /**
   * Refreshes the VFS for a specific series and displays the result toast.
   * @param {number} seriesId - The Shoko Series ID to rebuild.
   * @returns {Promise<void>}
   */
  async function refreshSeries(seriesId) {
    const label = `VFS [${seriesId}]`;

    showToast(`${label}: Refreshing...`, "info", TOAST_MS, label);
    const response = await fetchJson(`${base}/vfs?run=true&clean=false&filter=${seriesId}`);

    toastOperation(response, label, { hideOnSucceed: TOAST_MS, key: label });

    if (response.isOk) await loadVfsTree(false); // Reload the tree data in-place without showing the full loading spinner
  }

  /**
   * Applies the effective Theme.mp3 button classes and tooltip accounting for queued server-side jobs.
   * @param {HTMLElement|null} themeBtn - The music note button element.
   * @param {Object|null} series - Summary series entry containing server theme metadata.
   * @returns {void}
   */
  function applyThemeButtonState(themeBtn, series) {
    if (!themeBtn || !series) return;
    const themeInfo = series.theme || { hasTheme: false, state: "missing", tooltip: "Theme.mp3 Missing (Click to Generate)", sourceDir: null };

    if (themeInfo.hasTheme) queuedThemeIds.delete(series.id);
    if (queuedThemeIds.has(series.id)) {
      themeBtn.className = "theme-btn queued";
      setTooltip(themeBtn, "Theme.mp3 Queued in Shoko Job Queue");
      return;
    }

    themeBtn.className = `theme-btn ${themeInfo.hasTheme ? (themeInfo.state === "exists" ? "exists" : `exists ${themeInfo.state}`) : "missing"}`;
    setTooltip(themeBtn, themeInfo.tooltip);
  }

  /**
   * Refreshes the rendered Theme.mp3 button element(s) for a specific series ID without rebuilding the entire tree.
   * @param {number} seriesId - The Shoko Series ID to update.
   * @returns {void}
   */
  function updateThemeButtonUI(seriesId) {
    const series = activeSeriesById.get(seriesId);
    if (!series || !vfsTree) return;
    vfsTree.querySelectorAll(`details[data-series-id="${seriesId}"] .theme-btn`).forEach((themeBtn) => applyThemeButtonState(themeBtn, series));
  }

  /**
   * Polls /tasks/active while queued Theme.mp3 jobs are pending and clears any remaining queued states once all jobs finish.
   * @returns {void}
   */
  function ensureThemeQueuePoll() {
    if (themeQueuePollTimer || queuedThemeIds.size === 0) return;
    themeQueuePollTimer = setInterval(async () => {
      if (queuedThemeIds.size === 0) {
        clearInterval(themeQueuePollTimer);
        themeQueuePollTimer = null;
        return;
      }

      const response = await fetchJson(`${base}/tasks/active`, {}, false);
      const activeTasks = getData(response) || [];
      if (response.isOk && !activeTasks.includes(window._sr.tasks?.atMp3Build || "at-mp3-build")) {
        const finishedIds = [...queuedThemeIds];
        queuedThemeIds.clear();
        clearInterval(themeQueuePollTimer);
        themeQueuePollTimer = null;
        finishedIds.forEach(updateThemeButtonUI);
        livePoller?.checkNow();
      }
    }, 3000);
  }

  /**
   * Enqueues a server-side Theme.mp3 generation job for a series in Shoko's Queue Processor.
   * @param {number} seriesId - The Shoko Series ID.
   * @param {string|null} sourceDir - Pre-resolved physical source directory.
   * @returns {Promise<void>}
   */
  async function generateSeriesTheme(seriesId, sourceDir) {
    if (!sourceDir) {
      showToast("VFS: No physical source files found to resolve paths", "error", TOAST_MS);
      return;
    }
    if (queuedThemeIds.has(seriesId)) return;

    const label = `Theme MP3 [${seriesId}]`;
    queuedThemeIds.add(seriesId);
    updateThemeButtonUI(seriesId);

    const response = await fetchJson(`${base}/animethemes/mp3?path=${encodeURIComponent(sourceDir)}&queue=true&seriesId=${seriesId}`);
    if (!response.isOk) {
      queuedThemeIds.delete(seriesId);
      updateThemeButtonUI(seriesId);
      toastOperation(response, label, { hideOnSucceed: TOAST_MS, key: label });
      return;
    }

    toastOperation(response, label, { hideOnSucceed: TOAST_MS, key: label });
    ensureThemeQueuePoll();
  }

  /** @type {HTMLLIElement} Pre-built reusable series row template cloned during tree rendering to avoid per-row HTML parsing. */
  const seriesRowTemplate = createTreeDetailsTemplate(
    '<span class="refresh-btn" title="Refresh VFS Folder">⟳</span><span class="theme-btn">♬</span>' +
      '<a class="vfs-link vfs-id-link" target="_blank" rel="noopener noreferrer"></a><span class="vfs-sep">❯</span>',
    ["vfs-anidb-link", "vfs-meta-link"],
  );

  /**
   * Constructs a single top-level series row by cloning <see cref="seriesRowTemplate"/> without HTML parsing or per-row listeners.
   * @param {Object} series - Summary series entry.
   * @returns {HTMLLIElement} Populated series list item node.
   */
  function createSeriesRow(series) {
    const listItem = seriesRowTemplate.cloneNode(true);
    const details = listItem.firstElementChild;
    const summary = details.firstElementChild;
    const themeBtn = summary.children[3];
    const shokoLink = summary.children[4];
    const titleSpan = summary.children[6];
    const anidbLink = summary.children[7];
    const metaLink = summary.children[8];

    applyThemeButtonState(themeBtn, series);

    setTreeLink(shokoLink, `${shokoBase}/webui/collection/series/${series.id}/overview`, series._idStr);
    titleSpan.textContent = series.title;
    titleSpan.title = series.title;
    setTreeLink(anidbLink, series.anidbId ? `https://anidb.net/a${series.anidbId}` : null, series.anidbId ? `[a${series.anidbId}]` : "");
    setTreeLink(metaLink, `${base}/metadata/${series.id}?includeChildren=1`, `[m${series.id}]`);

    details.dataset.seriesId = series._idStr;
    if (series._anidbStr) details.dataset.anidbId = series._anidbStr;
    return listItem;
  }

  /**
   * Renders the hierarchical tree for the currently active VFS root progressively in frames so huge libraries never freeze the UI.
   * @param {number} [initialBatchSize=80] - Optional minimum number of top-level rows rendered synchronously.
   * @returns {void}
   */
  function renderActiveRoot(initialBatchSize = 80) {
    if (!vfsTree) return;
    const root = displayRoots.find((rootItem) => rootItem.name === activeTabName);
    if (!root) {
      vfsTree.innerHTML = '<div class="placeholder">No VFS roots found. Ensure you have generated the VFS once.</div>';
      return;
    }

    const items = getFilteredItems();
    activeSeriesById.clear();
    for (const series of items) activeSeriesById.set(series.id, series);

    if (vfsCount) vfsCount.textContent = `${items.length} Series`;
    treeRenderer.render(items, createSeriesRow, {
      emptyHtml: `<div class="placeholder">${uiFilter?.value ? "No matching folders" : "This root is empty"}</div>`,
      initialBatchSize,
    });
  }

  /**
   * Renders the root selection tabs and attaches click handlers.
   * @returns {void}
   */
  function renderTabs() {
    if (!rootTabs) return;

    // Validate that the activeTabName actually exists in displayRoots, fallback to the first tab (usually "All") if not
    if (displayRoots.length > 0 && !displayRoots.some((root) => root.name === activeTabName)) {
      activeTabName = displayRoots[0].name;
      localStorage.setItem(TABS_KEY, activeTabName);
    }

    const existing = rootTabs.querySelectorAll(".tab-btn");
    const matchesRoots = existing.length === displayRoots.length && [...existing].every((btn, index) => btn.textContent === displayRoots[index].name);
    if (matchesRoots && existing.length > 0) {
      existing.forEach((btn) => btn.classList.toggle("active", btn.textContent === activeTabName));
      return;
    }
    rootTabs.innerHTML = "";

    displayRoots.forEach((root) => {
      const button = document.createElement("button");
      button.className = `tab-btn ${root.name === activeTabName ? "active" : ""}`;
      button.textContent = root.name;
      button.onclick = () => {
        activeTabName = root.name;
        localStorage.setItem(TABS_KEY, root.name);
        renderTabs();
        renderActiveRoot();
      };
      rootTabs.appendChild(button);
    });
  }

  /**
   * Switches tabs if needed, clears blocking filters, expands the target series node, and scrolls it into view.
   * @param {number|null} targetSeriesId - The Shoko Series ID to locate.
   * @param {number|null} targetAnidbId - The fallback AniDB ID to locate.
   * @returns {Promise<boolean>} True if the target series was located and expanded; otherwise false.
   */
  async function locateSeriesInTree(targetSeriesId, targetAnidbId) {
    if (!vfsTree || (!targetSeriesId && !targetAnidbId)) return false;

    /**
     * Checks whether a series matches the requested target Shoko Series ID or AniDB ID.
     * @param {Object} series - The blueprint series entry to test.
     * @returns {boolean} True if the series matches either target identifier.
     */
    const matchesTarget = (series) => (targetSeriesId && series.id === targetSeriesId) || (targetAnidbId && series.anidbId === targetAnidbId);
    const activeRoot = displayRoots.find((rootItem) => rootItem.name === activeTabName);
    if (!activeRoot || !activeRoot.series.some(matchesTarget)) {
      const targetRoot = displayRoots.find((rootItem) => rootItem.series.some(matchesTarget));
      if (!targetRoot) {
        showToast("VFS Browser: Series not found in current VFS blueprint.", "warning", TOAST_MS);
        return false;
      }
      activeTabName = targetRoot.name;
      localStorage.setItem(TABS_KEY, activeTabName);
      renderTabs();
    }

    if (uiFilter && uiFilter.value) {
      uiFilter.value = "";
      if (uiFilterClear) uiFilterClear.hidden = true;
    }

    const activeItems = getFilteredItems();
    const targetSeries = activeItems.find(matchesTarget);
    if (!targetSeries) {
      showToast("VFS Browser: Series not found in current VFS blueprint.", "warning", TOAST_MS);
      return false;
    }

    const targetIndex = activeItems.indexOf(targetSeries);
    renderActiveRoot(Math.max(80, targetIndex + 20));

    const selector = targetSeriesId ? `details[data-series-id="${targetSeriesId}"]` : `details[data-anidb-id="${targetAnidbId}"]`;
    const details = vfsTree.querySelector(selector);
    if (!details) return false;

    details.open = true;
    await loadAndRenderSeriesDetails(details);
    scrollToTreeElement(details.querySelector("summary"));
    return true;
  }

  /**
   * Applies a newly fetched summary tree payload, optionally preserving scroll position and expanded series nodes.
   * @param {Object} treePayload - Parsed JSON response from /vfs/tree?summary=true.
   * @param {boolean} [preserveState=false] - Whether to preserve scroll offset and expanded series nodes.
   * @returns {Promise<void>}
   */
  async function applyTreePayload(treePayload, preserveState = false) {
    const roots = treePayload?.roots || [];
    indexRootSeries(roots);

    const treeState = preserveState ? captureTreeState(vfsTree, "details[open][data-series-id]", (details) => details.dataset.seriesId) : null;

    displayRoots = roots;
    renderTabs();
    if (roots.length === 0) {
      activeSeriesById.clear();
      if (vfsCount) vfsCount.textContent = "0 Series";
      if (vfsTree) vfsTree.innerHTML = '<div class="placeholder">No VFS directories found. Click the "Generate" button under the "Shoko: VFS" section on the dashboard to build your virtual folders.</div>';
      return;
    }

    if (pendingJumpSeriesId || pendingJumpAnidbId) {
      const targetSeriesId = pendingJumpSeriesId;
      const targetAnidbId = pendingJumpAnidbId;
      pendingJumpSeriesId = null;
      pendingJumpAnidbId = null;
      if (await locateSeriesInTree(targetSeriesId, targetAnidbId)) return;
    }

    renderActiveRoot();
    if (treeState) restoreTreeState(vfsTree, treeState, treeRenderer.flush, (seriesId) => vfsTree?.querySelector(`details[data-series-id="${seriesId}"]`), loadAndRenderSeriesDetails);
  }

  let livePoller = null;

  /**
   * Fetches the lightweight VFS summary tree (with pre-built All tab and Theme.mp3 status) and renders the tabs and tree view.
   * @param {boolean} [showLoading=true] - If true, displays the loading spinner before fetching.
   * @param {boolean} [refresh=false] - If true, asks the server to re-resolve series titles from current settings before returning the tree.
   * @returns {Promise<void>}
   */
  async function loadVfsTree(showLoading = true, refresh = false) {
    try {
      if (showLoading) showLoadingSpinner();

      const treeEndpoint = refresh ? `${base}/vfs/tree?summary=true&refresh=true` : `${base}/vfs/tree?summary=true`;
      const rawResponse = await fetch(treeEndpoint);
      if (!rawResponse.ok) {
        if (vfsTree) vfsTree.innerHTML = '<div class="placeholder">Failed to load VFS blueprint.</div>';
        return;
      }

      livePoller?.setEtag(rawResponse.headers.get("ETag") || "");
      await applyTreePayload(await rawResponse.json(), false);
    } catch {
      if (vfsTree) vfsTree.innerHTML = '<div class="placeholder">Failed to load VFS blueprint.</div>';
    }
  }
  // #endregion

  // #region Initialization
  initTreeDelegation(vfsTree, {
    onClick: (event) => {
      const refreshBtn = event.target.closest(".refresh-btn");
      if (refreshBtn) {
        event.preventDefault();
        event.stopPropagation();
        const details = refreshBtn.closest("details[data-series-id]");
        if (details) refreshSeries(Number(details.dataset.seriesId));
        return;
      }

      const themeBtn = event.target.closest(".theme-btn.missing");
      if (themeBtn) {
        event.preventDefault();
        event.stopPropagation();
        const details = themeBtn.closest("details[data-series-id]");
        const series = details ? activeSeriesById.get(Number(details.dataset.seriesId)) : null;
        if (series) generateSeriesTheme(series.id, series.theme?.sourceDir || null);
      }
    },
    onExpand: loadAndRenderSeriesDetails,
  });

  initSearchInteractions(uiFilter, uiFilterClear, () => renderActiveRoot());
  if (vfsRefresh) vfsRefresh.onclick = () => loadVfsTree(true, true);

  (async () => {
    await window._sr.authReady;
    livePoller = initLiveTreePolling(`${base}/vfs/tree?summary=true`, {
      onUpdate: (payload) => applyTreePayload(payload, true),
    });
    await loadVfsTree(true);
  })();
  // #endregion
})();
