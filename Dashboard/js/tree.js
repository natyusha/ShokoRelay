/**
 * @file tree.js
 * @description Shared utilities for tree-based UI components including search interactions, debouncing, and lazy loading.
 */
(() => {
  // #region Helpers
  /**
   * Prevents rapid execution of expensive functions like tree rendering.
   * @param {Function} callback - The function to debounce.
   * @param {number} delayMs - Delay in milliseconds.
   * @returns {Function} A debounced wrapper around the supplied function.
   */
  window._sr.debounce = (callback, delayMs) => {
    let timeout;
    return (...args) => {
      clearTimeout(timeout);
      timeout = setTimeout(() => callback(...args), delayMs);
    };
  };
  // #endregion

  // #region Search & Tree
  /**
   * Initializes common search bar interactions including global hotkeys and performance-optimized rendering.
   * @param {HTMLInputElement} input - The filter input element.
   * @param {HTMLElement} clearBtn - The button to clear the input.
   * @param {Function} renderFn - The function to call when the filter changes.
   * @returns {void}
   */
  window._sr.initSearchInteractions = (input, clearBtn, renderFn) => {
    if (!input) return;
    const debouncedRender = window._sr.debounce(renderFn, 250);

    // Set the initial visibility of the clear button on page load (handles browser form autofill/recovery)
    if (clearBtn) clearBtn.hidden = !input.value;

    input.oninput = () => {
      if (clearBtn) clearBtn.hidden = !input.value;
      debouncedRender();
    };

    input.onkeydown = (event) => {
      if (event.key === "Enter") {
        event.preventDefault();
        input.blur();
      } else if (event.key === "Escape") {
        event.preventDefault();
        input.value = "";
        if (clearBtn) clearBtn.hidden = true;
        renderFn();
        input.blur();
      }
    };

    if (clearBtn) {
      clearBtn.onclick = () => {
        input.value = "";
        clearBtn.hidden = true;
        input.focus();
        setTimeout(renderFn, 10); // Defer to reduce perceived lag during input focus
      };
    }

    // Global Key Listener for search focus (shared across browser and player)
    window.addEventListener("keydown", (event) => {
      if (event.ctrlKey || event.metaKey || event.altKey) return;
      if (document.activeElement.tagName === "INPUT" || document.activeElement.tagName === "TEXTAREA" || document.querySelector(".modal-overlay.open")) return;
      if (event.key === "/") {
        event.preventDefault();
        input.focus();
      }
    });
  };

  /**
   * Constructs a standard folder details node with deferred child rendering, wrapping the title in a flex-safe span.
   * @param {string} name - The plain display text for the folder summary.
   * @param {HTMLUListElement} listElement - The container element to append items to.
   * @param {Function} renderFn - The callback function that generates and appends children.
   * @param {boolean} isOpen - If true, forces children to render immediately.
   * @param {string} [extraHtml=""] - Optional HTML appended after the escaped title span.
   * @returns {HTMLDetailsElement} The completed folder details node.
   */
  window._sr.createLazyDetails = (name, listElement, renderFn, isOpen, extraHtml = "") => {
    const details = document.createElement("details");
    const summary = document.createElement("summary");
    details.open = isOpen;
    if (name) details.dataset.name = name;
    const titleSpan = name ? `<span class="vfs-title" title="${window._sr.esc(name)}" data-tooltip-overflow-only="true">${window._sr.esc(name)}</span>` : "";
    summary.innerHTML = `<span class="tree-icon expand"></span><span class="tree-icon collapse"></span>${titleSpan}${extraHtml}`;
    summary.addEventListener("click", (event) => {
      if (event.target.closest(".vfs-link")) event.stopPropagation();
    });
    details.appendChild(summary);

    if (isOpen) {
      details.dataset.rendered = "true";
      renderFn(listElement);
      details.appendChild(listElement);
    } else {
      details.ontoggle = () => {
        if (details.open && !details.dataset.rendered) {
          details.dataset.rendered = "true";
          renderFn(listElement);
          details.appendChild(listElement);
        }
      };
    }
    return details;
  };

  /**
   * Builds a reusable <li><details><summary>...</summary><ul></ul></details></li> template node for high-speed tree cloning.
   * @param {string} [prefixHtml=""] - Optional HTML inserted between the toggle icons and the .vfs-title span.
   * @param {string[]} [suffixLinkClasses=[]] - Optional CSS class suffixes for hidden trailing metadata/external links.
   * @returns {HTMLLIElement} The constructed reusable template list item node.
   */
  window._sr.createTreeDetailsTemplate = (prefixHtml = "", suffixLinkClasses = []) => {
    const linksHtml = suffixLinkClasses.map((linkClass) => `<a class="vfs-link small${linkClass ? ` ${linkClass}` : ""}" target="_blank" rel="noopener noreferrer" hidden></a>`).join("");
    const listItem = document.createElement("li");
    listItem.innerHTML = `<details><summary><span class="tree-icon expand"></span><span class="tree-icon collapse"></span>${prefixHtml}<span class="vfs-title" data-tooltip-overflow-only="true"></span>${linksHtml}</summary><ul></ul></details>`;
    return listItem;
  };

  /**
   * Populates a pre-rendered anchor link inside a cloned tree row or hides it when href is empty.
   * @param {HTMLAnchorElement|null} anchor - Target anchor element.
   * @param {string|null} href - Destination URL, or null/empty to hide.
   * @param {string} [text=""] - Visible link text.
   * @returns {void}
   */
  window._sr.setTreeLink = (anchor, href, text = "") => {
    if (!anchor) return;
    if (!href) {
      anchor.hidden = true;
      return;
    }
    anchor.hidden = false;
    anchor.href = href;
    anchor.textContent = text;
  };

  /**
   * Attaches shared delegated click link-guarding and capturing lazy-expand toggle listeners to a tree container.
   * @param {HTMLElement|null} treeElement - The root #tree container element.
   * @param {Object} handlers - Event handler callbacks.
   * @param {Function} [handlers.onClick] - Invoked on non-.vfs-link clicks inside the tree.
   * @param {Function} [handlers.onExpand] - Invoked when an unrendered <details> element opens.
   * @returns {void}
   */
  window._sr.initTreeDelegation = (treeElement, { onClick, onExpand } = {}) => {
    if (!treeElement) return;
    if (onClick) {
      treeElement.addEventListener("click", (event) => {
        if (event.target.closest(".vfs-link")) {
          event.stopPropagation();
          return;
        }
        onClick(event);
      });
    }
    if (onExpand) {
      treeElement.addEventListener(
        "toggle",
        (event) => {
          const details = event.target;
          if (details instanceof HTMLDetailsElement && details.open && !details.dataset.rendered) onExpand(details);
        },
        true,
      );
    }
  };

  /**
   * Creates a progressive animation-frame chunked renderer for large top-level trees with cancellation and synchronous flush support.
   * @param {HTMLElement|null} treeElement - The root #tree container element.
   * @returns {{render: Function, flush: Function, flushUntil: Function}} Renderer controller with render(), flush(), and flushUntil() methods.
   */
  window._sr.createChunkedTreeRenderer = (treeElement) => {
    let activeGen = 0;
    let activeRootUl = null;
    let pendingItems = [];
    let pendingCreateItem = null;
    let pendingOnComplete = null;

    /**
     * Clears pending progressive state and increments the active render generation token.
     * @returns {number} The new generation token.
     */
    const resetRender = () => {
      activeRootUl = null;
      pendingItems = [];
      pendingCreateItem = null;
      pendingOnComplete = null;
      return ++activeGen;
    };

    /**
     * Renders a list of top-level entries progressively (first batch synchronously, remainder in 200-item animation-frame chunks).
     * @param {Array<*>} items - Top-level entries to render.
     * @param {Function} createItem - Factory returning an HTMLLIElement for each entry.
     * @param {Object} [options] - Optional rendering configuration.
     * @param {string} [options.emptyHtml=""] - Placeholder HTML displayed when items is empty.
     * @param {number} [options.initialBatchSize=80] - Number of top-level rows to append synchronously in frame 1.
     * @param {Function|null} [options.onComplete=null] - Invoked with the root <ul> once all items have been appended.
     * @returns {void}
     */
    const render = (items, createItem, { emptyHtml = "", initialBatchSize = 80, onComplete = null } = {}) => {
      if (!treeElement) return;
      const renderGen = resetRender();
      window._sr.hideTooltip?.(treeElement);
      treeElement.innerHTML = "";

      if (!items.length) {
        if (emptyHtml) treeElement.innerHTML = emptyHtml;
        return;
      }

      const rootUl = document.createElement("ul");
      rootUl.className = "tree";
      const firstBatch = Math.min(items.length, initialBatchSize);
      const firstFragment = document.createDocumentFragment();
      for (let index = 0; index < firstBatch; index++) firstFragment.appendChild(createItem(items[index]));
      rootUl.appendChild(firstFragment);
      treeElement.appendChild(rootUl);

      if (firstBatch >= items.length) {
        onComplete?.(rootUl);
        return;
      }

      activeRootUl = rootUl;
      pendingItems = items.slice(firstBatch);
      pendingCreateItem = createItem;
      pendingOnComplete = onComplete;

      /**
       * Appends remaining top-level rows in 200-item animation-frame chunks until complete or superseded.
       * @returns {void}
       */
      const appendChunk = () => {
        if (renderGen !== activeGen || !activeRootUl || !pendingCreateItem) return;
        const chunkCount = Math.min(pendingItems.length, 200);
        const fragment = document.createDocumentFragment();
        for (let index = 0; index < chunkCount; index++) fragment.appendChild(pendingCreateItem(pendingItems[index]));
        pendingItems.splice(0, chunkCount);
        activeRootUl.appendChild(fragment);

        if (pendingItems.length > 0) {
          requestAnimationFrame(appendChunk);
        } else {
          const completedUl = activeRootUl;
          const finishCallback = pendingOnComplete;
          resetRender();
          finishCallback?.(completedUl);
        }
      };

      requestAnimationFrame(appendChunk);
    };

    /**
     * Synchronously appends all remaining progressive rows so programmatic tree navigation or restore always finds target elements.
     * @returns {void}
     */
    const flush = () => {
      if (!activeRootUl || !pendingCreateItem || pendingItems.length === 0) return;
      const completedUl = activeRootUl;
      const createItem = pendingCreateItem;
      const remaining = pendingItems;
      const finishCallback = pendingOnComplete;
      resetRender();

      const fragment = document.createDocumentFragment();
      for (let index = 0; index < remaining.length; index++) fragment.appendChild(createItem(remaining[index]));
      completedUl.appendChild(fragment);
      finishCallback?.(completedUl);
    };

    /**
     * Synchronously appends pending progressive rows until predicate returns true for an item (flushing through 20 rows past the match).
     * @param {Function} predicate - Match function evaluated against each pending item.
     * @returns {void}
     */
    const flushUntil = (predicate) => {
      if (!activeRootUl || !pendingCreateItem || pendingItems.length === 0) return;
      const matchIndex = pendingItems.findIndex(predicate);
      if (matchIndex < 0) return;

      const count = Math.min(pendingItems.length, matchIndex + 20);
      const fragment = document.createDocumentFragment();
      for (let index = 0; index < count; index++) fragment.appendChild(pendingCreateItem(pendingItems[index]));
      pendingItems.splice(0, count);
      activeRootUl.appendChild(fragment);

      if (pendingItems.length === 0) {
        const completedUl = activeRootUl;
        const finishCallback = pendingOnComplete;
        resetRender();
        finishCallback?.(completedUl);
      }
    };

    return { render, flush, flushUntil };
  };

  /**
   * Captures scroll offset and currently expanded <details> keys before a tree re-render.
   * @param {HTMLElement|null} treeElement - The root #tree container element.
   * @param {string} openSelector - CSS selector matching expanded <details> elements.
   * @param {Function} getKey - Callback returning a string key for each matched <details> element.
   * @returns {{scrollTop: number, openKeys: Set<string>}} Captured scroll and expansion state.
   */
  window._sr.captureTreeState = (treeElement, openSelector, getKey) => ({
    scrollTop: treeElement ? treeElement.scrollTop : 0,
    openKeys: new Set([...(treeElement?.querySelectorAll(openSelector) || [])].map(getKey).filter(Boolean)),
  });

  /**
   * Flushes pending progressive chunks, re-opens previously expanded <details> nodes, and restores scroll position.
   * @param {HTMLElement|null} treeElement - The root #tree container element.
   * @param {{scrollTop: number, openKeys: Set<string>}|null} state - State returned by captureTreeState.
   * @param {Function} flushFn - Callback flushing remaining progressive render chunks before querying or scrolling.
   * @param {Function} findDetails - Callback mapping a saved key back to its new <details> element.
   * @param {Function} [onExpand] - Optional callback invoked after re-opening each restored <details> element.
   * @returns {void}
   */
  window._sr.restoreTreeState = (treeElement, state, flushFn, findDetails, onExpand) => {
    if (!treeElement || !state) return;
    if (state.openKeys.size > 0 || state.scrollTop > 0) flushFn?.();
    state.openKeys.forEach((key) => {
      const details = findDetails(key);
      if (details) {
        details.open = true;
        onExpand?.(details);
      }
    });
    treeElement.scrollTop = state.scrollTop;
  };

  /**
   * Scrolls a tree element into vertical center immediately and re-centers on the next animation frame to prevent content-visibility: auto height drift.
   * @param {HTMLElement|null} targetElement - The summary or leaf element to scroll into view.
   * @returns {void}
   */
  window._sr.scrollToTreeElement = (targetElement) => {
    if (!targetElement) return;
    targetElement.scrollIntoView({ behavior: "instant", block: "center" });
    requestAnimationFrame(() => {
      if (targetElement.isConnected) targetElement.scrollIntoView({ behavior: "instant", block: "center" });
    });
  };

  /**
   * Starts visibility-aware conditional ETag polling (304 Not Modified fast-path) for live tree updates.
   * @param {string} url - Endpoint URL supporting ETag / If-None-Match headers.
   * @param {Object} options - Polling callbacks and timing configuration.
   * @param {Function} options.onUpdate - Invoked with parsed JSON payload when the server returns 200 OK.
   * @param {string} [options.initialEtag=""] - Initial ETag from the page's initial fetch.
   * @param {number} [options.intervalMs=5000] - Foreground polling interval in milliseconds.
   * @returns {{setEtag: Function, checkNow: Function}} Controls to update the cached ETag or trigger an immediate check.
   */
  window._sr.initLiveTreePolling = (url, { onUpdate, initialEtag = "", intervalMs = 5000 }) => {
    let lastEtag = initialEtag;
    let isChecking = false;

    /**
     * Performs a conditional GET request with If-None-Match and applies updates only when modified.
     * @returns {Promise<void>}
     */
    const checkNow = async () => {
      if (isChecking || !lastEtag) return;
      isChecking = true;
      try {
        const response = await fetch(url, { headers: { "If-None-Match": lastEtag } });
        if (response.status === 304 || !response.ok) return;
        lastEtag = response.headers.get("ETag") || "";
        const payload = await response.json();
        await onUpdate(payload);
      } catch {
      } finally {
        isChecking = false;
      }
    };

    setInterval(() => {
      if (document.visibilityState === "visible") checkNow();
    }, intervalMs);
    document.addEventListener("visibilitychange", () => {
      if (document.visibilityState === "visible") checkNow();
    });

    return {
      setEtag: (etag) => {
        lastEtag = etag || "";
      },
      checkNow,
    };
  };
  // #endregion
})();
