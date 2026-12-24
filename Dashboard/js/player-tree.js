/**
 * @file player-tree.js
 * @description Tree rendering, filtering, hierarchy caching, favourites, and live polling for the AnimeThemes VFS video player.
 */
(() => {
  const {
    base,
    shokoBase,
    element,
    fetchJson,
    setTooltip,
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
  } = window._sr;

  /** @type {string} Label used for themes missing from the Shoko collection. */
  const MISSING_LABEL = "Missing from Collection";

  /**
   * Initializes the AnimeThemes player tree controller and returns its runtime API.
   * @param {Object} callbacks - Host player integration callbacks.
   * @param {Function} callbacks.getCurrentPath - Returns the currently playing theme path.
   * @param {Function} callbacks.canModifyServerState - Returns true when favourite/mode persistence is allowed.
   * @param {Function} callbacks.onSelectTheme - Invoked with a theme path when the user clicks a leaf row.
   * @param {Function} [callbacks.onFavouriteChanged] - Invoked with (videoId, isFav) whenever favourites update.
   * @returns {Object} The initialized player tree controller API.
   */
  window._sr.createPlayerTree = ({ getCurrentPath, canModifyServerState, onSelectTheme, onFavouriteChanged }) => {
    /** @type {HTMLElement|null} */ const playerTree = element("tree");
    /** @type {HTMLInputElement|null} */ const uiFilter = element("filter");
    /** @type {HTMLElement|null} */ const uiFilterClear = element("filter-clear");
    /** @type {HTMLElement|null} */ const playerSortBtn = element("sort-toggle");

    /** @type {Object[]} The pre-sorted list of WebM themes from the server. */
    let webmTreeData = [];
    /** @type {Object[]|null} Lazily sorted copy ordered by folderOrder for Source Folder view. */
    let webmTreeDataByFolder = null;
    /** @type {boolean} Tracks whether the full theme item list has finished hydrating. */
    let isFullLoaded = false;
    /** @type {Set<string>} Folder names clicked before the full item payload finished loading. */
    const pendingExpandFolders = new Set();
    /** @type {Set<string>|null} Cached multi-series group set for the full unfiltered theme list. */
    let cachedMultiSeriesGroups = null;
    /** @type {Object|null} Cached unfiltered hierarchy root for standard Collected Series view. */
    let cachedSeriesRootNode = null;
    /** @type {Object|null} Cached unfiltered hierarchy root for Source Folder view. */
    let cachedFolderRootNode = null;
    /** @type {Set<number>} Set of video IDs marked as favourite. */
    let favourites = new Set();
    /** @type {boolean} Determines if the tree renders using original folder structures instead of metadata groups. */
    let useFolderView = localStorage.getItem("player-folder-view") === "true";
    /** @type {WeakMap<HTMLDetailsElement, {node: Object, autoExpand: boolean}>} Tracks lazy folder node data for delegated toggle rendering. */
    const folderNodeData = new WeakMap();
    /** @type {{render: Function, flush: Function, flushUntil: Function}} Shared progressive chunked renderer for the player tree. */
    const treeRenderer = createChunkedTreeRenderer(playerTree);

    // #region Helpers
    /**
     * Synchronizes the sort button UI with the active folder view state.
     * @returns {void}
     */
    const syncSortUI = () => {
      if (!playerSortBtn) return;
      playerSortBtn.setAttribute("data-sort", useFolderView ? "source" : "series");
      setTooltip(playerSortBtn, useFolderView ? "Sort by Collected Series" : "Sort by Source Folder");
    };

    /**
     * Computes the set of group names that contain multiple series within the provided item list.
     * @param {Object[]} items - The list of theme entries.
     * @returns {Set<string>} Set of group names requiring a parent group folder.
     */
    const getMultiSeriesGroups = (items) => {
      const groupSeries = new Map();
      const multiGroups = new Set();
      items.forEach((item) => {
        const existing = groupSeries.get(item.group);
        if (existing === undefined) groupSeries.set(item.group, item.series);
        else if (existing !== item.series) multiGroups.add(item.group);
      });
      return multiGroups;
    };

    /**
     * Resolves the ordered folder path segments for an item under the active view mode.
     * @param {Object} item - The theme entry.
     * @param {Set<string>|null} multiSeriesGroups - Groups that contain multiple series.
     * @returns {string[]} The folder path segments leading to the item.
     */
    const getItemPathSegments = (item, multiSeriesGroups) =>
      useFolderView ? item.folderSegments : multiSeriesGroups.has(item.group) || item.group === MISSING_LABEL ? [item.group, item.series] : [item.series];

    /**
     * Returns the theme list sorted by folderOrder, building the sorted copy lazily on first use.
     * @returns {Object[]} The folder-ordered theme entries.
     */
    const getFolderSortedItems = () => (webmTreeDataByFolder ??= [...webmTreeData].sort((left, right) => left.folderOrder - right.folderOrder));

    /**
     * Builds and caches a normalized lowercase search index lazily on first text search.
     * @param {Object} item - The theme entry to index.
     * @returns {string} Cached lowercase search text stripped of zero-width formatting characters.
     */
    const getItemSearchIndex = (item) => (item._searchIndex ??= `${item.group} ${item.series} ${item.file} ${(item.folderSegments || []).join(" ")}`.toLowerCase().replace(/\u200B|\u200A/g, ""));

    /**
     * Stores the server theme list and resets cached sorted copies and unfiltered hierarchy trees.
     * @param {Object[]} items - Theme entries returned by /animethemes/webm/tree.
     * @returns {void}
     */
    const setWebmTreeItems = (items) => {
      webmTreeData = items || [];
      webmTreeDataByFolder = null;
      isFullLoaded = true;
      cachedMultiSeriesGroups = getMultiSeriesGroups(webmTreeData);
      cachedSeriesRootNode = null;
      cachedFolderRootNode = null;
    };

    /**
     * Evaluates the full list of themes against active search terms, heart status, and pre-indexed server tags, ordered to match the active tree view.
     * @returns {Object[]} The filtered and view-ordered list of theme entries.
     */
    const getFilteredItems = () => {
      if (!isFullLoaded) return [];
      const rawFilter = (uiFilter?.value || "").toLowerCase().trim();
      const sourceItems = useFolderView ? getFolderSortedItems() : webmTreeData;
      if (!rawFilter) return sourceItems;

      const words = rawFilter.split(/\s+/).filter(Boolean);
      const isFavQuery = words.includes("favs");
      const tagExclusions = [];
      const tagInclusions = [];
      const searchTerms = [];

      words.forEach((word) => {
        if (word === "favs") return;
        word.startsWith("-") ? tagExclusions.push(word.substring(1)) : word.startsWith("+") ? tagInclusions.push(word.substring(1)) : searchTerms.push(word);
      });

      return sourceItems.filter((item) => {
        if (isFavQuery && (!item.videoId || !favourites.has(item.videoId))) return false;
        const tags = item.tags || [];
        if (tagExclusions.some((tag) => tags.includes(tag)) || tagInclusions.some((tag) => !tags.includes(tag))) return false;
        return searchTerms.every((word) => getItemSearchIndex(item).includes(word));
      });
    };

    /**
     * Returns the trimmed filter input value for navigation history change detection.
     * @returns {string} Trimmed search filter text.
     */
    const getFilterValue = () => (uiFilter?.value || "").trim();

    /**
     * Looks up a theme item by its streaming path.
     * @param {string} path - The theme path to find.
     * @returns {Object|undefined} The matching theme item, if present.
     */
    const findItemByPath = (path) => webmTreeData.find((themeItem) => themeItem.path === path);

    /**
     * Displays the loading spinner placeholder inside the tree container.
     * @returns {void}
     */
    const showLoading = () => {
      if (playerTree) playerTree.innerHTML = '<div class="placeholder"><svg class="loading-spinner"><use href="img/icons.svg#loading"></use></svg><div>Loading video tree...</div></div>';
    };
    // #endregion

    // #region Rendering/Navigation
    /** @type {HTMLLIElement} Reusable folder row template cloned during tree rendering to avoid per-node HTML parsing. */
    const folderRowTemplate = createTreeDetailsTemplate("", ["vfs-series-link", "vfs-anidb-link"]);

    /** @type {HTMLLIElement} Reusable leaf row template cloned during tree rendering to avoid per-node listeners. */
    const leafRowTemplate = (() => {
      const listItem = document.createElement("li");
      listItem.innerHTML = '<div class="leaf"><span class="fav-icon">❤</span><span data-tooltip-overflow-only="true"></span></div>';
      return listItem;
    })();

    /**
     * Expands a lazy player folder <details> node and renders its direct child folders and theme leaves once.
     * @param {HTMLDetailsElement} details - The folder <details> element to populate.
     * @returns {void}
     */
    function expandFolderDetails(details) {
      if (!details || details.dataset.rendered) return;
      const entry = folderNodeData.get(details);
      if (!entry || !isFullLoaded) {
        if (!isFullLoaded && details.dataset.name) {
          pendingExpandFolders.add(details.dataset.name);
          const list = details.querySelector(":scope > ul");
          if (list && !list.firstChild) list.innerHTML = '<li><div class="placeholder">Loading...</div></li>';
        }
        return;
      }

      details.dataset.rendered = "true";
      const list = details.querySelector(":scope > ul");
      if (list) renderHierarchy(entry.node, list, entry.autoExpand);
    }

    /**
     * Constructs a single theme leaf list item by cloning leafRowTemplate.
     * @param {Object} item - The theme entry metadata.
     * @param {boolean} favAllowed - Whether modifying favourites is permitted in the current session.
     * @returns {HTMLLIElement} The completed file list item node.
     */
    function createPlayerFileLeaf(item, favAllowed) {
      const listItem = leafRowTemplate.cloneNode(true);
      const leaf = listItem.firstElementChild;
      const heart = leaf.children[0];
      const text = leaf.children[1];

      leaf.className = `leaf ${item.path === getCurrentPath() ? "active" : ""}`;
      leaf.dataset.path = item.path;
      if (item.videoId) leaf.dataset.videoId = String(item.videoId);

      heart.className = `fav-icon ${favourites.has(item.videoId) ? "favourited" : ""}`;
      heart.setAttribute("aria-disabled", String(!favAllowed));
      if (!favAllowed) heart.title = "Authentication Required to Modify Favourites";

      text.textContent = item.file;
      text.title = item.file;
      if (item.group === MISSING_LABEL) text.classList.add("tree-missing");
      return listItem;
    }

    /**
     * Constructs a single collapsible folder list item by cloning folderRowTemplate.
     * @param {string} folderName - The visible folder title.
     * @param {Object} childNode - The child hierarchy node.
     * @param {boolean} autoExpand - Whether nested children should expand immediately.
     * @returns {HTMLLIElement} The completed folder list item node.
     */
    function createPlayerFolderItem(folderName, childNode, autoExpand) {
      const listItem = folderRowTemplate.cloneNode(true);
      const details = listItem.firstElementChild;
      const summary = details.firstElementChild;
      const titleSpan = summary.children[2];
      const seriesLink = summary.children[3];
      const anidbLink = summary.children[4];

      if (folderName) details.dataset.name = folderName;
      titleSpan.textContent = folderName;
      titleSpan.title = folderName;
      if (childNode.isMissing || folderName === MISSING_LABEL) titleSpan.classList.add("tree-missing");

      if (childNode.isSeries) {
        setTreeLink(seriesLink, childNode.seriesId ? `${shokoBase}/webui/collection/series/${childNode.seriesId}/overview` : null, childNode.seriesId ? `[${childNode.seriesId}]` : "");
        setTreeLink(anidbLink, childNode.anidbId ? `https://anidb.net/a${childNode.anidbId}` : null, childNode.anidbId ? `[a${childNode.anidbId}]` : "");
      }

      folderNodeData.set(details, { node: childNode, autoExpand });
      if (autoExpand) {
        details.open = true;
        expandFolderDetails(details);
      }
      return listItem;
    }

    /**
     * Renders a pre-ordered hierarchy node into the target list container.
     * @param {Object} node - The current hierarchy node.
     * @param {HTMLUListElement} container - The target unordered list element.
     * @param {boolean} autoExpand - Whether child folders should expand immediately.
     * @returns {void}
     */
    function renderHierarchy(node, container, autoExpand) {
      const favAllowed = canModifyServerState();
      const fragment = document.createDocumentFragment();
      node.folders.forEach((childNode, folderName) => fragment.appendChild(createPlayerFolderItem(folderName, childNode, autoExpand)));
      node.files.forEach((file) => fragment.appendChild(createPlayerFileLeaf(file, favAllowed)));
      container.appendChild(fragment);
    }

    /**
     * Builds a hierarchical folder/file node tree from the supplied item list.
     * @param {Object[]} items - Theme entries to organize into folders.
     * @param {Set<string>|null} multiSeriesGroups - Multi-series group set when rendering Collected Series view.
     * @returns {{folders: Map<string, Object>, files: Object[]}} Root hierarchy node.
     */
    function buildHierarchyRoot(items, multiSeriesGroups) {
      const rootNode = { folders: new Map(), files: [] };
      items.forEach((item) => {
        let current = rootNode;
        getItemPathSegments(item, multiSeriesGroups).forEach((segment) => {
          if (!current.folders.has(segment)) current.folders.set(segment, { folders: new Map(), files: [] });
          current = current.folders.get(segment);
        });
        current.isSeries = true;
        current.seriesId = item.seriesId;
        current.anidbId = item.anidbId;
        if (item.group === MISSING_LABEL) current.isMissing = true;
        current.files.push(item);
      });
      return rootNode;
    }

    /**
     * Renders lightweight top-level folders immediately from /animethemes/webm/tree?summary=true while the full item list hydrates in parallel.
     * @param {Object} summaryPayload - Parsed JSON summary response.
     * @returns {void}
     */
    function applySummaryPayload(summaryPayload) {
      if (!playerTree || !summaryPayload || isFullLoaded) return;
      favourites = new Set(summaryPayload.favourites || []);
      const topEntries = useFolderView
        ? (summaryPayload.folderRoots || []).map((folderName) => ({ folderName, childNode: { folders: new Map(), files: [], isSeries: false, isMissing: false } }))
        : (summaryPayload.groups || []).map((group) => ({ folderName: group.name, childNode: { ...group, folders: new Map(), files: [] } }));

      treeRenderer.render(topEntries, (entry) => createPlayerFolderItem(entry.folderName, entry.childNode, false), {
        emptyHtml: '<div class="placeholder">No webm themes found. Click the "Generate" button under the "AnimeThemes: VFS" section of the dashboard to build your virtual folders.</div>',
      });
    }

    /**
     * Constructs the hierarchical DOM for the theme list progressively using cached hierarchies, template cloning, and delegated handlers.
     * @param {Object[]} items - The filtered list of theme entries.
     * @returns {void}
     */
    function renderTree(items) {
      if (!playerTree) return;
      const hasFilter = !!uiFilter?.value.trim();
      const isUnfilteredSource = !hasFilter && items === (useFolderView ? getFolderSortedItems() : webmTreeData);
      const autoExpand = hasFilter && items.length <= 500;

      const rootNode = isUnfilteredSource
        ? useFolderView
          ? (cachedFolderRootNode ??= buildHierarchyRoot(items, null))
          : (cachedSeriesRootNode ??= buildHierarchyRoot(items, cachedMultiSeriesGroups))
        : buildHierarchyRoot(items, useFolderView ? null : getMultiSeriesGroups(items));

      const topEntries = [];
      rootNode.folders.forEach((childNode, folderName) => topEntries.push({ folderName, childNode }));

      const favAllowed = canModifyServerState();
      treeRenderer.render(topEntries, (entry) => createPlayerFolderItem(entry.folderName, entry.childNode, autoExpand), {
        emptyHtml: `<div class="placeholder">${
          uiFilter?.value ? "No matches" : 'No webm themes found. Click the "Generate" button under the "AnimeThemes: VFS" section of the dashboard to build your virtual folders.'
        }</div>`,
        onComplete:
          rootNode.files.length > 0
            ? (rootUl) => {
                const fileFragment = document.createDocumentFragment();
                rootNode.files.forEach((file) => fileFragment.appendChild(createPlayerFileLeaf(file, favAllowed)));
                rootUl.appendChild(fileFragment);
              }
            : null,
      });
    }

    /**
     * Applies a newly fetched WebM tree response, optionally preserving scroll position and expanded folders.
     * @param {Object} treePayload - Parsed JSON response from /animethemes/webm/tree.
     * @param {boolean} [preserveState=false] - Whether to restore scroll position and open folders.
     * @returns {void}
     */
    function applyPayload(treePayload, preserveState = false) {
      const treeState = preserveState ? captureTreeState(playerTree, "details[open]", (details) => details.dataset.name) : null;
      if (treeState && pendingExpandFolders.size > 0) {
        pendingExpandFolders.forEach((folderName) => treeState.openKeys.add(folderName));
        pendingExpandFolders.clear();
      }
      favourites = new Set(treePayload?.favourites || []);
      setWebmTreeItems(treePayload?.items || []);
      renderTree(getFilteredItems());
      if (treeState) restoreTreeState(playerTree, treeState, treeRenderer.flush, (folderName) => playerTree?.querySelector(`details[data-name="${CSS.escape(folderName)}"]`), expandFolderDetails);

      const currentItem = findItemByPath(getCurrentPath());
      if (currentItem) onFavouriteChanged?.(currentItem.videoId, favourites.has(currentItem.videoId));
    }

    /**
     * Locates the specified theme path and scrolls it into center view while expanding its parent folders.
     * @param {string} targetPath - The theme path to locate.
     * @returns {void}
     */
    function locatePath(targetPath) {
      if (!targetPath || !playerTree || !isFullLoaded) return;
      const currentItem = findItemByPath(targetPath);
      if (!currentItem) return;

      let filteredItems = getFilteredItems();
      if (!filteredItems.some((item) => item.path === targetPath)) {
        if (uiFilter && uiFilter.value) {
          uiFilter.value = "";
          if (uiFilterClear) uiFilterClear.hidden = true;
        }
        filteredItems = getFilteredItems();
        renderTree(filteredItems);
      }

      playerTree.querySelectorAll("details[open]").forEach((details) => (details.open = false));
      const multiSeriesGroups = useFolderView ? null : !uiFilter?.value.trim() && filteredItems === webmTreeData ? cachedMultiSeriesGroups : getMultiSeriesGroups(filteredItems);
      const segments = getItemPathSegments(currentItem, multiSeriesGroups);
      if (segments.length > 0) treeRenderer.flushUntil((entry) => entry.folderName === segments[0]);

      let currentScope = playerTree;
      segments.forEach((segment) => {
        const details = [...currentScope.querySelectorAll(":scope > ul > li > details")].find(
          (detailsElement) => (detailsElement.dataset.name || detailsElement.querySelector(":scope > summary .vfs-title")?.textContent || "") === segment,
        );
        if (details) {
          details.open = true;
          expandFolderDetails(details);
          currentScope = details;
        }
      });

      const leaf = playerTree.querySelector(`.leaf[data-path="${CSS.escape(targetPath)}"]`);
      if (leaf) {
        setActivePath(targetPath);
        scrollToTreeElement(leaf);
      }
    }

    /**
     * Highlights the active theme leaf in the rendered tree.
     * @param {string} activePath - The path to highlight, or empty string to clear highlights.
     * @returns {void}
     */
    const setActivePath = (activePath) => {
      playerTree?.querySelectorAll(".leaf").forEach((leafElement) => leafElement.classList.toggle("active", !!activePath && leafElement.dataset.path === activePath));
    };

    /**
     * Toggles the favourite status of a video on the server and synchronizes UI heart icons.
     * @param {number} videoId - The AnimeThemes video ID to toggle.
     * @returns {Promise<void>}
     */
    async function toggleFavourite(videoId) {
      if (!canModifyServerState()) return;
      if (!videoId || videoId <= 0) return console.warn("VideoId missing.");
      const response = await fetchJson(base + "/animethemes/webm/favourites", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(videoId),
      });

      const isFav = getData(response)?.isFavourite;
      if (response.isOk && isFav !== undefined) {
        isFav ? favourites.add(videoId) : favourites.delete(videoId);
        playerTree?.querySelectorAll(`.leaf[data-video-id="${videoId}"] .fav-icon`).forEach((icon) => icon.classList.toggle("favourited", isFav));
        onFavouriteChanged?.(videoId, isFav);
        if (uiFilter?.value.toLowerCase().includes("favs")) renderTree(getFilteredItems());
      }
    }

    /**
     * Toggles the tree view between standard metadata grouping and source folder structures.
     * @returns {void}
     */
    function toggleFolderView() {
      useFolderView = !useFolderView;
      syncSortUI();
      localStorage.setItem("player-folder-view", useFolderView);
      renderTree(getFilteredItems());
      locatePath(getCurrentPath());
    }
    // #endregion

    // #region Initialization
    if (playerSortBtn) {
      syncSortUI();
      playerSortBtn.onclick = toggleFolderView;
    }

    initSearchInteractions(uiFilter, uiFilterClear, () => renderTree(getFilteredItems()));

    initTreeDelegation(playerTree, {
      onClick: (event) => {
        const favIcon = event.target.closest(".leaf .fav-icon");
        if (favIcon) {
          event.stopPropagation();
          const leaf = favIcon.closest(".leaf");
          const videoId = Number(leaf?.dataset.videoId);
          if (videoId && canModifyServerState()) toggleFavourite(videoId);
          return;
        }

        const leaf = event.target.closest(".leaf");
        if (leaf?.dataset.path) onSelectTheme(leaf.dataset.path);
      },
      onExpand: expandFolderDetails,
    });
    // #endregion

    return {
      MISSING_LABEL,
      getFilteredItems,
      getFilterValue,
      findItemByPath,
      isFavourite: (videoId) => favourites.has(videoId),
      showLoading,
      applySummaryPayload,
      applyPayload,
      locatePath,
      setActivePath,
      toggleFavourite,
      toggleFolderView,
      /**
       * Starts visibility-aware conditional ETag polling for live player tree updates.
       * @param {string} initialEtag - ETag returned by the initial /animethemes/webm/tree fetch.
       * @returns {{setEtag: Function, checkNow: Function}} Live polling controls.
       */
      startLivePolling: (initialEtag) =>
        initLiveTreePolling(base + "/animethemes/webm/tree", {
          initialEtag,
          onUpdate: (payload) => applyPayload(payload, true),
        }),
    };
  };
})();
