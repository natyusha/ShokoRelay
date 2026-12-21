/**
 * @file browser.js
 * @description Logic for the Shoko Relay VFS Browser, providing a hierarchical view of the virtual filesystem.
 */
(() => {
  const { base, shokoBase, element, esc, fetchJson, showToast, toastOperation, getData, initSearchInteractions, TOAST_MS } = window._sr;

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
  /** @type {string} Last ETag returned by /vfs/tree for cheap 304 live-update checks. */
  let lastTreeEtag = "";
  /** @type {boolean} Prevents overlapping background tree checks. */
  let isCheckingTree = false;
  const initialQuery = new URLSearchParams(window.location.search);
  /** @type {number|null} Optional Shoko Series ID requested via query string to auto-expand and scroll to on initial load. */
  let pendingJumpSeriesId = Number.parseInt(initialQuery.get("seriesId") || "", 10) || null;
  /** @type {number|null} Optional AniDB ID requested via query string to auto-expand and scroll to on initial load. */
  let pendingJumpAnidbId = Number.parseInt(initialQuery.get("anidbId") || "", 10) || null;
  /** @type {number} Monotonically incremented token cancelling stale progressive render batches. */
  let activeRenderGen = 0;
  /** @type {Map<number, Object>} Maps Shoko Series IDs in the active tab to their summary objects for delegated handlers. */
  const activeSeriesById = new Map();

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
        const isLocalSubFolder =
          !!season.isLocal ||
          !season.isMovie ||
          subFolderName.toLowerCase().endsWith("_attach") ||
          files.some((file) => !/^[CTPOU]\d+(?:-pt\d+|-dup\d+)?\s❯/u.test(file.name) && !(subFolderName.toLowerCase() === "shorts" && file.name.toLowerCase().endsWith(".webm")));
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
    if (!details || details.dataset.rendered) return;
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
   * Generates a missing Theme.mp3 for a series from its summary button metadata.
   * @param {number} seriesId - The Shoko Series ID.
   * @param {string|null} sourceDir - Pre-resolved physical source directory.
   * @returns {Promise<void>}
   */
  async function generateSeriesTheme(seriesId, sourceDir) {
    if (!sourceDir) {
      showToast("VFS: No physical source files found to resolve paths", "error", TOAST_MS);
      return;
    }

    const label = `Theme MP3 [${seriesId}]`;
    showToast(`${label}: Generating...`, "info", TOAST_MS, label);

    const response = await fetchJson(`${base}/animethemes/mp3?path=${encodeURIComponent(sourceDir)}`);
    const themeData = getData(response);
    const themeStatus = themeData?.status;
    const themeMessage = themeData?.message;

    if (response.isOk && themeStatus === "skipped") {
      const isNoTheme = themeData?.skipReason === "not-found";
      toastOperation(response, label, {
        summary: themeMessage || "Skipped",
        hideOnSucceed: TOAST_MS,
        type: isNoTheme ? "warning" : "info",
        key: label,
      });
    } else {
      toastOperation(response, label, { hideOnSucceed: TOAST_MS, key: label });
      if (response.isOk && themeStatus === "ok") refreshSeries(seriesId);
    }
  }

  /** @type {HTMLLIElement} Pre-built reusable series row template cloned during tree rendering to avoid per-row HTML parsing. */
  const seriesRowTemplate = (() => {
    const listItem = document.createElement("li");
    listItem.innerHTML =
      '<details><summary><span class="tree-icon expand"></span><span class="tree-icon collapse"></span>' +
      '<span class="refresh-btn" title="Refresh VFS Folder">⟳</span><span class="theme-btn">♬</span>' +
      '<a class="vfs-link vfs-id-link" target="_blank" rel="noopener noreferrer"></a><span class="vfs-sep">❯</span>' +
      '<span class="vfs-title" data-tooltip-overflow-only="true"></span>' +
      '<a class="vfs-link small vfs-anidb-link" target="_blank" rel="noopener noreferrer" hidden></a>' +
      '<a class="vfs-link small vfs-meta-link" target="_blank" rel="noopener noreferrer"></a>' +
      "</summary><ul></ul></details>";
    return listItem;
  })();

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

    const themeInfo = series.theme || { hasTheme: false, state: "missing", tooltip: "Theme.mp3 Missing (Click to Generate)", sourceDir: null };
    themeBtn.className = `theme-btn ${themeInfo.hasTheme ? (themeInfo.state === "exists" ? "exists" : `exists ${themeInfo.state}`) : "missing"}`;
    themeBtn.title = themeInfo.tooltip;

    shokoLink.href = `${shokoBase}/webui/collection/series/${series.id}/overview`;
    shokoLink.textContent = series._idStr;

    titleSpan.textContent = series.title;
    titleSpan.title = series.title;

    if (series.anidbId) {
      anidbLink.hidden = false;
      anidbLink.href = `https://anidb.net/a${series.anidbId}`;
      anidbLink.textContent = `[a${series.anidbId}]`;
    }

    metaLink.href = `${base}/metadata/${series.id}?includeChildren=1`;
    metaLink.textContent = `[m${series.id}]`;

    details.dataset.seriesId = series._idStr;
    if (series._anidbStr) details.dataset.anidbId = series._anidbStr;
    return listItem;
  }

  /**
   * Renders the hierarchical tree for the currently active VFS root progressively in frames so huge libraries never freeze the UI.
   * @param {Set<string>|null} [openSeriesIds=null] - Optional set of Shoko Series IDs to re-expand after rendering.
   * @returns {void}
   */
  function renderActiveRoot(openSeriesIds = null) {
    if (!vfsTree) return;
    const renderGen = ++activeRenderGen;
    const root = displayRoots.find((rootItem) => rootItem.name === activeTabName);
    if (!root) {
      vfsTree.innerHTML = '<div class="placeholder">No VFS roots found. Ensure you have generated the VFS once.</div>';
      return;
    }

    const items = getFilteredItems();
    activeSeriesById.clear();
    for (const series of items) activeSeriesById.set(series.id, series);

    if (vfsCount) vfsCount.textContent = `${items.length} Series`;
    window._sr.hideTooltip?.(vfsTree);
    vfsTree.innerHTML = "";
    if (!items.length) {
      vfsTree.innerHTML = `<div class="placeholder">${uiFilter?.value ? "No matching folders" : "This root is empty"}</div>`;
      return;
    }

    const rootUl = document.createElement("ul");
    rootUl.className = "tree";
    vfsTree.appendChild(rootUl);

    const firstBatchSize = Math.min(items.length, 80);
    const firstFragment = document.createDocumentFragment();
    for (let index = 0; index < firstBatchSize; index++) firstFragment.appendChild(createSeriesRow(items[index]));
    rootUl.appendChild(firstFragment);

    let nextIndex = firstBatchSize;

    /**
     * Restores expanded series rows after all target nodes have been appended.
     * @returns {void}
     */
    const restoreExpandedSeries = () => {
      if (!openSeriesIds?.size || renderGen !== activeRenderGen) return;
      openSeriesIds.forEach((seriesId) => {
        const details = vfsTree?.querySelector(`details[data-series-id="${seriesId}"]`);
        if (details) {
          details.open = true;
          loadAndRenderSeriesDetails(details);
        }
      });
    };

    if (nextIndex >= items.length) {
      restoreExpandedSeries();
      return;
    }

    /**
     * Appends the remaining series rows in 200-item animation-frame chunks.
     * @returns {void}
     */
    const appendChunk = () => {
      if (renderGen !== activeRenderGen) return;
      const fragment = document.createDocumentFragment();
      const endIndex = Math.min(items.length, nextIndex + 200);
      for (; nextIndex < endIndex; nextIndex++) fragment.appendChild(createSeriesRow(items[nextIndex]));
      rootUl.appendChild(fragment);

      if (nextIndex < items.length) requestAnimationFrame(appendChunk);
      else restoreExpandedSeries();
    };

    requestAnimationFrame(appendChunk);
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
   * Switches tabs if needed, clears blocking filters, expands the target series node, and scrolls it smoothly into view.
   * @param {number|null} targetSeriesId - The Shoko Series ID to locate.
   * @param {number|null} targetAnidbId - The fallback AniDB ID to locate.
   * @returns {Promise<void>}
   */
  async function locateSeriesInTree(targetSeriesId, targetAnidbId) {
    if (!vfsTree || (!targetSeriesId && !targetAnidbId)) return;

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
        return;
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
      return;
    }

    // Cancel any progressive batching and render directly up through the target row so it is immediately present in the DOM
    ++activeRenderGen;
    activeSeriesById.clear();
    for (const series of activeItems) activeSeriesById.set(series.id, series);
    const targetIndex = activeItems.indexOf(targetSeries);
    const rootUl = document.createElement("ul");
    rootUl.className = "tree";
    const initialCount = Math.min(activeItems.length, Math.max(80, targetIndex + 20));
    const fragment = document.createDocumentFragment();
    for (let index = 0; index < initialCount; index++) fragment.appendChild(createSeriesRow(activeItems[index]));
    rootUl.appendChild(fragment);
    vfsTree.innerHTML = "";
    vfsTree.appendChild(rootUl);

    const selector = targetSeriesId ? `details[data-series-id="${targetSeriesId}"]` : `details[data-anidb-id="${targetAnidbId}"]`;
    const details = vfsTree.querySelector(selector);
    if (!details) return;

    details.open = true;
    await loadAndRenderSeriesDetails(details);
    details.querySelector("summary")?.scrollIntoView({ behavior: "smooth", block: "center" });
  }

  /**
   * Fetches the lightweight VFS summary tree (with pre-built All tab and Theme.mp3 status) and renders the tabs and tree view.
   * @param {boolean} [showLoading=true] - If true, displays the loading spinner before fetching.
   * @param {boolean} [refresh=false] - If true, asks the server to re-resolve series titles from current settings before returning the tree.
   * @param {boolean} [conditional=false] - If true, sends If-None-Match and skips re-rendering on 304 Not Modified.
   * @returns {Promise<void>}
   */
  async function loadVfsTree(showLoading = true, refresh = false, conditional = false) {
    if (conditional && isCheckingTree) return;
    isCheckingTree = true;
    try {
      if (showLoading) showLoadingSpinner();

      const treeEndpoint = refresh ? `${base}/vfs/tree?summary=true&refresh=true` : `${base}/vfs/tree?summary=true`;
      const headers = conditional && lastTreeEtag ? { "If-None-Match": lastTreeEtag } : {};
      const rawResponse = await fetch(treeEndpoint, { headers });
      if (rawResponse.status === 304) return;
      if (!rawResponse.ok) {
        if (!conditional && vfsTree) vfsTree.innerHTML = '<div class="placeholder">Failed to load VFS blueprint.</div>';
        return;
      }

      lastTreeEtag = rawResponse.headers.get("ETag") || "";
      const treePayload = await rawResponse.json();
      const roots = treePayload?.roots || [];
      indexRootSeries(roots);

      const prevScrollTop = conditional && vfsTree ? vfsTree.scrollTop : 0;
      const openSeriesIds = conditional ? new Set([...(vfsTree?.querySelectorAll("details[open][data-series-id]") || [])].map((details) => details.dataset.seriesId)) : null;

      displayRoots = roots;
      if (roots.length === 0 && vfsTree)
        vfsTree.innerHTML = '<div class="placeholder">No VFS directories found. Click the "Generate" button under the "Shoko: VFS" section on the dashboard to build your virtual folders.</div>';
      renderTabs();
      renderActiveRoot(openSeriesIds);
      if (conditional && vfsTree) vfsTree.scrollTop = prevScrollTop;

      if (pendingJumpSeriesId || pendingJumpAnidbId) {
        const targetSeriesId = pendingJumpSeriesId;
        const targetAnidbId = pendingJumpAnidbId;
        pendingJumpSeriesId = null;
        pendingJumpAnidbId = null;
        await locateSeriesInTree(targetSeriesId, targetAnidbId);
      }
    } catch {
      if (!conditional && vfsTree) vfsTree.innerHTML = '<div class="placeholder">Failed to load VFS blueprint.</div>';
    } finally {
      isCheckingTree = false;
    }
  }
  // #endregion

  // #region Initialization
  if (vfsTree) {
    vfsTree.addEventListener("click", (event) => {
      if (event.target.closest(".vfs-link")) {
        event.stopPropagation();
        return;
      }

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
    });

    vfsTree.addEventListener(
      "toggle",
      (event) => {
        const details = event.target;
        if (details instanceof HTMLDetailsElement && details.open && details.dataset.seriesId && !details.dataset.rendered) loadAndRenderSeriesDetails(details);
      },
      true,
    );
  }

  initSearchInteractions(uiFilter, uiFilterClear, () => renderActiveRoot());
  if (vfsRefresh) vfsRefresh.onclick = () => loadVfsTree(true, true);

  (async () => {
    await window._sr.authReady;
    await loadVfsTree(true);
    setInterval(() => {
      if (document.visibilityState === "visible") loadVfsTree(false, false, true);
    }, 5000);
    document.addEventListener("visibilitychange", () => {
      if (document.visibilityState === "visible") loadVfsTree(false, false, true);
    });
  })();
  // #endregion
})();
