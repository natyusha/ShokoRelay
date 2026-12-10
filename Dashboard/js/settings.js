/**
 * @file settings.js
 * @description Dedicated logic for building and persisting the Provider Settings form on the Shoko Relay dashboard.
 */
(() => {
  const { base, configUrl, element, esc, fetchJson, showToast, getValueByPath, setValueByPath, openModal, bindConfig, unwrapConfig, saveSettings } = window._sr;

  // #region Config Helpers
  /**
   * Copies text to the system clipboard, falling back to a temporary textarea when navigator.clipboard is unavailable over HTTP.
   * @param {string} text - The text string to copy.
   * @returns {Promise<boolean>} True if copying succeeded; otherwise false.
   */
  async function copyToClipboard(text) {
    if (navigator.clipboard?.writeText) {
      try {
        await navigator.clipboard.writeText(text);
        return true;
      } catch {}
    }

    const tempArea = document.createElement("textarea");
    tempArea.value = text;
    tempArea.style.position = "fixed";
    tempArea.style.opacity = "0";
    document.body.appendChild(tempArea);
    tempArea.select();
    let copied = false;
    try {
      copied = document.execCommand("copy");
    } catch {}
    tempArea.remove();
    return copied;
  }

  /**
   * Initializes the Provider Links modal, click-to-copy link fields, and pasted options importer.
   * @returns {void}
   */
  function initProviderLinksModal() {
    const openBtn = element("provider-links-open");
    const modal = element("provider-links-modal");
    if (!openBtn || !modal) return;

    const baseInput = element("provider-link-base");
    const movieInput = element("provider-link-movie");
    const optionsInput = element("provider-link-options");
    const movieOptionsInput = element("provider-link-movie-options");
    const webhookInput = element("plex-webhook-url");
    const importInput = element("provider-link-import");
    const importBtn = element("provider-link-import-btn");
    const closeBtn = element("provider-links-close");

    [baseInput, movieInput, optionsInput, movieOptionsInput, webhookInput].forEach((linkInput) => {
      if (!linkInput) return;
      linkInput.onclick = async () => {
        if (!linkInput.value) return;
        const copied = await copyToClipboard(linkInput.value);
        linkInput.blur();
        const isWebhook = linkInput === webhookInput;
        const targetLabel = isWebhook ? "webhook URL" : "provider link";
        showToast(copied ? `Copied ${targetLabel} to clipboard` : `Failed to copy ${targetLabel}`, copied ? "success" : "error", 2500, isWebhook ? "plex-webhook-copy" : "provider-link-copy");
      };
    });

    if (importInput && importBtn) {
      importInput.oninput = () => {
        importBtn.disabled = !importInput.value.trim();
      };
    }

    let closeModal = () => {};
    if (importBtn && importInput) {
      importBtn.onclick = async () => {
        importBtn.disabled = true;
        try {
          const response = await fetchJson(`${base}/config/import-link`, {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ link: importInput.value }),
          });
          if (response.isOk && response.data?.importedCount > 0) {
            importInput.value = "";
            closeModal();
            await loadConfig();
            showToast(`Imported ${response.data.importedCount} provider setting(s)`, "success", 3500, "provider-link-import");
          } else {
            showToast(response.data?.message || "Invalid /options/ provider link", "error", 4000, "provider-link-import");
          }
        } finally {
          importBtn.disabled = !importInput.value.trim();
        }
      };
    }

    openBtn.onclick = () => {
      const links = window._sr.providerLinks || {};
      if (baseInput) baseInput.value = links.BaseUrl || links.baseUrl || "";
      if (movieInput) movieInput.value = links.MovieUrl || links.movieUrl || "";
      if (optionsInput) optionsInput.value = links.OptionsUrl || links.optionsUrl || "";
      if (movieOptionsInput) movieOptionsInput.value = links.MovieOptionsUrl || links.movieOptionsUrl || "";
      if (webhookInput) webhookInput.value = links.WebhookUrl || links.webhookUrl || "";
      if (importInput) importInput.value = "";
      if (importBtn) importBtn.disabled = true;
      closeModal = openModal(modal);
      if (closeBtn) closeBtn.onclick = closeModal;
    };
  }

  /**
   * Attach a smooth open/close animation to a <details> element using the Web Animations API, persisting its open/closed state to localStorage.
   * @param {HTMLElement} details - The details element.
   * @param {HTMLElement} content - The inner content container.
   * @param {number} [duration=300] - Animation duration in ms.
   * @returns {void}
   */
  function initDetailsAnimation(details, content, duration = 300) {
    let animation = null;
    if (details.id) {
      const saved = localStorage.getItem(`details-state-${details.id}`);
      if (saved !== null) details.open = saved === "true";
    }
    details.querySelector("summary")?.addEventListener("click", (event) => {
      event.preventDefault();
      if (animation) animation.cancel();
      const isOpening = !details.open;
      if (isOpening) details.open = true;
      if (details.id) localStorage.setItem(`details-state-${details.id}`, String(isOpening));
      const startHeight = isOpening ? "0px" : content.offsetHeight + "px";
      const endHeight = isOpening ? content.offsetHeight + "px" : "0px";
      animation = content.animate({ height: [startHeight, endHeight] }, { duration, easing: "ease" });
      animation.onfinish = animation.oncancel = () => {
        if (!isOpening) details.open = false;
        animation = null;
        content.style.height = "";
      };
    });
  }

  /**
   * Applies or clears a disabled tooltip hint on a control's wrapper container.
   * @param {HTMLElement|null} targetElement - The control element to inspect.
   * @param {boolean} isDisabled - Whether the control is disabled.
   * @param {string} message - Tooltip text to show while disabled.
   * @returns {void}
   */
  function setControlHint(targetElement, isDisabled, message) {
    const parent = targetElement?.closest("label, .w100, .dsbld-wrap, div") || targetElement?.parentElement;
    if (!parent) return;
    if (isDisabled && message) parent.title = message;
    else {
      delete parent.dataset.tooltipText;
      parent.removeAttribute("title");
      parent.removeAttribute("aria-describedby");
    }
  }

  /**
   * Consolidates dynamic state updates for the dashboard. Evaluates Plex auth, Sync user setting, trumped Shoko WebUI schedules, and TMDB episode numbering constraints to disable controls.
   * @param {Object} [config] - The optional active configuration object to evaluate.
   * @returns {void}
   */
  window._sr.updateControlStates = (config) => {
    const isPlexLinked = !!window._sr.isPlexLinked;
    const isSyncActive = element("sync-users")?.value !== "3";

    document.querySelectorAll(".plex-auth, .sync-user").forEach((targetElement) => {
      const requiresPlex = targetElement.classList.contains("plex-auth");
      const requiresSync = targetElement.classList.contains("sync-user");
      const isDisabled = (requiresPlex && !isPlexLinked) || (requiresSync && !isSyncActive);

      if (["INPUT", "BUTTON", "SELECT", "TEXTAREA"].includes(targetElement.tagName)) targetElement.disabled = isDisabled;
      setControlHint(targetElement, isDisabled, requiresPlex && !isPlexLinked ? "Requires Plex Authentication" : "Requires Sync Users to be Selected");
    });

    const scheduleStatus = window._sr.scheduleStatus || {};
    const scheduleFields = {
      "plex-auto-frequency": scheduleStatus.plexAuto,
      "shoko-sync-frequency": scheduleStatus.sync,
      "shoko-import-frequency": scheduleStatus.import,
    };

    for (const [inputId, statusEntry] of Object.entries(scheduleFields)) {
      const inputElement = element(inputId);
      if (!inputElement) continue;

      const wrapper = inputElement.parentElement;
      const label = wrapper?.querySelector(`label[for="${inputId}"]`);
      const isTrumped = !!statusEntry?.overridden;
      const requiresPlex = inputElement.classList.contains("plex-auth") && !isPlexLinked;
      const requiresSync = inputElement.classList.contains("sync-user") && !isSyncActive;
      const isDisabled = isTrumped || requiresPlex || requiresSync;

      inputElement.disabled = isDisabled;
      wrapper?.classList.toggle("schedule-overridden", isTrumped);

      const nextRunDate = statusEntry?.nextRunAt ? new Date(statusEntry.nextRunAt) : null;
      const nextRunText = nextRunDate && !Number.isNaN(nextRunDate.getTime()) ? `\nNext run: ${nextRunDate.toLocaleString()}` : "";
      const trumpedTooltip = isTrumped ? `${statusEntry.tooltip || "Overridden in Shoko Scheduled Actions"}${nextRunText}` : "";

      if (label) {
        if (label.dataset.baseTooltip === undefined) label.dataset.baseTooltip = label.dataset.tooltipText || label.getAttribute("title") || "";
        const labelText = isTrumped ? `${label.dataset.baseTooltip} ❯ ${trumpedTooltip}` : `${label.dataset.baseTooltip}${nextRunText}`;
        if (label.dataset.tooltipText !== undefined) label.dataset.tooltipText = labelText;
        else label.title = labelText;
      }

      const inputTip = !isDisabled && nextRunText ? nextRunText.trimStart() : "";
      if (inputTip) {
        if (inputElement.dataset.tooltipText !== undefined) inputElement.dataset.tooltipText = inputTip;
        else inputElement.title = inputTip;
      } else {
        delete inputElement.dataset.tooltipText;
        inputElement.removeAttribute("title");
      }

      setControlHint(inputElement, isDisabled, isTrumped ? trumpedTooltip : `${requiresPlex ? "Requires Plex Authentication" : "Requires Sync Users to be Selected"}${nextRunText}`);
    }

    const overridesBtn = element("vfs-overrides");
    const activeConfig = config || window.relaySettings;
    if (overridesBtn && activeConfig) {
      const isDisabled = !(window._sr.getValueByPath(activeConfig, "Advanced.TmdbEpNumbering") || window._sr.getValueByPath(activeConfig, "Advanced.MergeTmdbSeries"));
      overridesBtn.disabled = isDisabled;
      setControlHint(overridesBtn, isDisabled, "Requires TMDB Episode Numbering or Auto-Merge");
    }
  };

  /**
   * Parses a flags enum value (bitmask integer or comma-separated string) into a numeric bitmask.
   * @param {number|string} value - The raw value from the configuration payload.
   * @param {Array<{name: string, value: number}>} enumValues - The single-bit flag schema definitions.
   * @returns {number} The resolved integer bitmask.
   */
  function parseFlagsValue(value, enumValues) {
    if (typeof value === "number") return value;
    if (typeof value !== "string" || !value.trim()) return 0;
    const trimmed = value.trim();
    if (/^\d+$/.test(trimmed)) return Number(trimmed);
    if (trimmed.toLowerCase() === "all") return enumValues.reduce((acc, enumValue) => acc | enumValue.value, 0);
    if (trimmed.toLowerCase() === "none") return 0;
    return trimmed.split(",").reduce((acc, part) => {
      const match = enumValues.find((enumValue) => enumValue.name.toLowerCase() === part.trim().toLowerCase());
      return match ? acc | match.value : acc;
    }, 0);
  }

  /**
   * Creates and appends a formatted field label element from a configuration property schema.
   * @param {HTMLElement} wrap - The container element to append the label to.
   * @param {Object} prop - The property schema object.
   * @returns {HTMLLabelElement} The created label element.
   */
  function createFieldLabel(wrap, prop) {
    const label = document.createElement("label");
    label.innerHTML = `<span>${esc(prop.Display || prop.Path.split(".").pop())}</span>${prop.Description ? `<small>${esc(prop.Description)}</small>` : ""}`;
    wrap.appendChild(label);
    return label;
  }

  /**
   * Generates a multiselect checkbox dropdown for Flags enum properties and binds it to the configuration state.
   * @param {HTMLElement} wrap - The container element to append to.
   * @param {Object} prop - The property schema object.
   * @param {Object} config - The active configuration object.
   * @param {number|string} value - The current property value.
   * @returns {void}
   */
  function createFlagsMultiselect(wrap, prop, config, value) {
    createFieldLabel(wrap, prop);

    const enumValues = prop.EnumValues || [];
    let mask = parseFlagsValue(value, enumValues);

    const container = document.createElement("div");
    container.className = "multiselect";

    const trigger = document.createElement("button");
    trigger.type = "button";
    trigger.className = "multiselect-trigger";
    const textSpan = document.createElement("span");
    textSpan.className = "multiselect-text";
    trigger.appendChild(textSpan);

    const menu = document.createElement("div");
    menu.className = "multiselect-menu";

    /**
     * Updates the multiselect summary text from the active bitmask.
     * @returns {void}
     */
    const updateSummary = () => {
      const activeNames = enumValues.filter((enumValue) => (mask & enumValue.value) === enumValue.value).map((enumValue) => enumValue.name);
      textSpan.textContent = activeNames.length ? activeNames.join(", ") : "None";
    };

    enumValues.forEach((enumValue) => {
      const itemLabel = document.createElement("label");
      itemLabel.className = "shoko-checkbox";
      itemLabel.innerHTML = `<input type="checkbox" value="${esc(enumValue.value)}">
        <span class="shoko-checkbox-icon" aria-hidden="true">
        <svg class="unchecked"><use href="img/icons.svg#checkbox-blank-circle-outline"></use></svg>
        <svg class="checked"><use href="img/icons.svg#checkbox-marked-circle-outline"></use></svg></span>
        <span class="shoko-checkbox-text"><span class="shoko-checkbox-title">${esc(enumValue.name)}</span></span>`;
      const checkbox = itemLabel.querySelector("input");
      checkbox.checked = (mask & enumValue.value) === enumValue.value;
      checkbox.onchange = async () => {
        mask = checkbox.checked ? mask | enumValue.value : mask & ~enumValue.value;
        updateSummary();
        setValueByPath(config, prop.Path, mask);
        await saveSettings(config);
      };
      menu.appendChild(itemLabel);
    });

    trigger.onclick = (clickEvent) => {
      clickEvent.stopPropagation();
      const willOpen = !container.classList.contains("open");
      document.querySelectorAll(".multiselect.open").forEach((openElement) => openElement.classList.remove("open"));
      if (willOpen) container.classList.add("open");
    };

    menu.onclick = (clickEvent) => clickEvent.stopPropagation();

    updateSummary();
    container.append(trigger, menu);
    wrap.appendChild(container);
  }

  /**
   * Generates a dual-textarea UI for mapping dictionaries and binds it to the configuration state.
   * @param {HTMLElement} wrap - The container element to append to.
   * @param {Object} prop - The property schema object.
   * @param {Object} config - The active configuration object.
   * @param {Object} value - The current dictionary value.
   * @param {string} leftHeader - The label for the left textarea.
   * @param {string} rightHeader - The label for the right textarea.
   * @param {boolean} keyOnLeft - If true, dictionary keys are placed on the left; otherwise, they are on the right.
   * @returns {void}
   */
  function createDualTextareaMapping(wrap, prop, config, value, leftHeader, rightHeader, keyOnLeft) {
    createFieldLabel(wrap, prop);

    const mappingContainer = document.createElement("div");
    mappingContainer.innerHTML = `<div class="full">
      <div><small>${esc(leftHeader)}</small><textarea class="mapping-left"></textarea></div>
      <div><small>${esc(rightHeader)}</small><textarea class="mapping-right"></textarea></div></div>`;
    wrap.appendChild(mappingContainer);

    const leftArea = mappingContainer.querySelector(".mapping-left");
    const rightArea = mappingContainer.querySelector(".mapping-right");
    const mappingDict = value || {};
    const keys = Object.keys(mappingDict); // Preserve user priority/order

    leftArea.value = keys.map((key) => (keyOnLeft ? key : mappingDict[key])).join("\n");
    rightArea.value = keys.map((key) => (keyOnLeft ? mappingDict[key] : key)).join("\n");

    leftArea.onchange = rightArea.onchange = async () => {
      const mappingValue = {};
      const leftLines = leftArea.value.split("\n");
      const rightLines = rightArea.value.split("\n");
      leftLines.forEach((leftValue, index) => {
        if (leftValue.trim() && rightLines[index]?.trim()) mappingValue[keyOnLeft ? leftValue.trim() : rightLines[index].trim()] = keyOnLeft ? rightLines[index].trim() : leftValue.trim();
      });
      setValueByPath(config, prop.Path, mappingValue);
      await saveSettings(config);
    };
  }
  // #endregion

  // #region Form Generation
  /**
   * Builds the configuration settings form dynamically based on the server schema.
   * @returns {Promise<void>}
   */
  async function loadConfig() {
    if (!element("config-form")) return;
    const [schemaResponse, configResponse] = await Promise.all([fetchJson(configUrl + "/schema"), fetchJson(configUrl)]);
    if (!schemaResponse.isOk || !configResponse.isOk) return showToast("Failed to Load Config", "error", 0);

    const schema = schemaResponse.data.properties || [];
    const rawConfig = configResponse.data || {};
    const config = window._sr.syncConfig(unwrapConfig(rawConfig));
    window._sr.providerLinks = rawConfig.links || {};
    window._sr.userMappingsData = rawConfig.userMappings || { raw: "", rows: [], assignedPlexUsers: [] };
    window._sr.scheduleStatus = rawConfig.scheduleStatus || {};
    const overridesBtn = element("vfs-overrides");

    element("config-form").innerHTML = "";
    if (element("overrides-text")) element("overrides-text").value = rawConfig.overrides || "";

    /**
     * Creates a collapsible settings section element with an inner content container.
     * @param {string} sectionId - The DOM element ID for the section.
     * @param {string} title - The visible summary heading text.
     * @param {boolean} [isOpen=false] - Whether the section starts expanded.
     * @returns {{section: HTMLDetailsElement, content: HTMLDivElement}} The constructed section and content elements.
     */
    function createFormSection(sectionId, title, isOpen = false) {
      const section = document.createElement("details");
      const content = document.createElement("div");
      section.id = sectionId;
      section.className = "details-anim";
      section.open = isOpen;
      section.innerHTML = `<summary>${esc(title)}</summary>`;
      content.className = "details-content";
      content.appendChild(document.createElement("hr"));
      return { section, content };
    }

    const primary = createFormSection("config-primary-settings", "Metadata", true);
    const language = createFormSection("config-lang-settings", "Language");
    const advanced = createFormSection("config-adv-settings", "Advanced");

    schema.forEach((prop) => {
      const wrap = document.createElement("div");
      if (prop.Rebuild) wrap.classList.add("vfs-rebuild");
      const value = getValueByPath(config, prop.Path);
      let input;

      if (prop.Path.endsWith("SelectedTheme")) {
        createFieldLabel(wrap, prop);
        input = document.createElement("select");

        (rawConfig.themes || []).forEach((theme) => {
          const option = new Option(theme.name, theme.id);
          option.selected = theme.id === value;
          input.add(option);
        });
        wrap.appendChild(input);

        /**
         * Persists settings and reloads the dynamic theme stylesheet on change.
         * @param {Object} activeConfig - The updated configuration object.
         * @returns {Promise<void>}
         */
        const customSave = async (activeConfig) => {
          await saveSettings(activeConfig);
          const link = document.querySelector('link[href*="theme.css"]');
          if (link) link.href = `../theme.css?t=${new Date().getTime()}`;
        };

        bindConfig(input, prop.Path, config, customSave, "text");
      } else if (prop.Type === "bool") {
        wrap.innerHTML = `<label class="shoko-checkbox"><input type="checkbox">
          <span class="shoko-checkbox-icon" aria-hidden="true">
          <svg class="unchecked"><use href="img/icons.svg#checkbox-blank-circle-outline"></use></svg>
          <svg class="checked"><use href="img/icons.svg#checkbox-marked-circle-outline"></use></svg></span>
          <span class="shoko-checkbox-text"><span class="shoko-checkbox-title">${esc(prop.Display || prop.Path)}</span>
          <small class="shoko-checkbox-desc" style="display:block">${esc(prop.Description || "")}</small></span></label>`;
        input = wrap.querySelector("input");
        bindConfig(input, prop.Path, config, saveSettings, "check");
        // Re-evaluate the overrides button state when either relevant setting is toggled.
        if (overridesBtn && ["Advanced.TmdbEpNumbering", "Advanced.MergeTmdbSeries"].includes(prop.Path)) input.addEventListener("change", () => window._sr.updateControlStates(config));
      } else if (prop.Type === "flags") {
        createFlagsMultiselect(wrap, prop, config, value);
      } else if (prop.Path.endsWith("PathMappings")) {
        createDualTextareaMapping(wrap, prop, config, value, "Working Base Paths", "Shoko Base Paths", false);
      } else if (prop.Path.endsWith("SubtitleLanguageMappings")) {
        createDualTextareaMapping(wrap, prop, config, value, "Original Tags", "Mapped Tags", true);
      } else {
        createFieldLabel(wrap, prop);
        input = document.createElement(prop.Type === "enum" ? "select" : prop.Type === "json" || prop.Path.endsWith("TagOverrides") || prop.Path.endsWith("Exclusions") ? "textarea" : "input");
        if (prop.Path === "TagOverrides") input.id = "resizable";
        if (prop.Type === "enum") {
          (prop.EnumValues || []).forEach((enumValue) => {
            const option = new Option(enumValue.name, enumValue.value);
            option.selected = String(enumValue.value) === String(value);
            input.add(option);
          });
        } else if (prop.Type === "number") {
          input.type = "number";
        } else if (input.tagName === "INPUT") {
          input.type = "text";
          if (prop.Prompt) input.placeholder = prop.Prompt;
        }
        wrap.appendChild(input);

        if (prop.Path === "Advanced.RequireAuth") {
          input.onchange = async () => {
            const nextValue = Number(input.value) || 0;
            if (nextValue !== 0) {
              const verifyResponse = await fetchJson(`${window._sr.base}/auth/verify?force=true`, {}, false);
              if (!verifyResponse.isOk) {
                const authed = await window._sr.ensureAuth?.({ dismissable: true });
                if (!authed) {
                  input.value = String(getValueByPath(config, prop.Path) ?? 0);
                  return;
                }
              }
            }
            setValueByPath(config, prop.Path, nextValue);
            await saveSettings(config);
            window._sr.authState = {
              authenticated: true,
              required: nextValue !== 0,
              allowPlayerAccess: nextValue === 2,
            };
            window._sr.updateLogoutButton?.();
          };
        } else if (prop.Pattern) {
          const regex = new RegExp(prop.Pattern);
          input.value = value ?? "";
          input.onchange = async () => {
            const cleanedValue = input.value.trim().replace(/\/+$/, "");
            if (cleanedValue && !regex.test(cleanedValue)) {
              showToast(prop.PatternError || "Invalid input format.", "error", 5000);
              input.value = getValueByPath(config, prop.Path) || "";
              return;
            }
            input.value = cleanedValue;
            setValueByPath(config, prop.Path, cleanedValue);
            await saveSettings(config);
          };
        } else if (prop.Path === "Advanced.FolderExclusions") {
          input.value = value ?? "";
          input.onchange = async () => {
            const cleanedValue = input.value
              .split(/\r?\n/)
              .map((line) => line.trim().replace(/^[\\/]+|[\\/]+$/g, ""))
              .filter((line) => line.length > 0)
              .join("\n");
            input.value = cleanedValue;
            setValueByPath(config, prop.Path, cleanedValue);
            await saveSettings(config);
          };
        } else bindConfig(input, prop.Path, config, saveSettings, prop.Type === "number" ? "number" : "text");
      }
      (prop.Advanced ? advanced.content : prop.Language ? language.content : primary.content).appendChild(wrap);
    });

    [primary, language, advanced].forEach(({ section, content }) => {
      if (content.children.length > 1) {
        element("config-form").appendChild(section);
        section.appendChild(content);
        initDetailsAnimation(section, content);
      }
    });

    const bindField = (id, path, type) => bindConfig(id, path, config, saveSettings, type);
    const autoMap = {
      "shoko-utc-offset": "UtcOffsetHours",
      "shoko-import-frequency": "ShokoImportFrequencyHours",
      "shoko-sync-frequency": "ShokoSyncWatchedFrequencyHours",
      "plex-auto-frequency": "PlexAutomationFrequencyHours",
    };
    for (const [id, path] of Object.entries(autoMap)) {
      bindField(id, "Automation." + path, "number");
      const inputElement = element(id);
      if (inputElement) {
        inputElement.oninput = () => {
          inputElement.value = inputElement.value.replace(id === "shoko-utc-offset" ? /[^-0-9]/g : /[^0-9]/g, "");
        };
      }
    }

    bindField("sync-ratings", "Automation.ShokoSyncWatchedIncludeRatings", "check");
    bindField("sync-progress", "Automation.ShokoSyncWatchedIncludeProgress", "check");
    bindField("sync-ignore-rewatches", "Automation.ShokoSyncWatchedIgnoreRewatches", "check");
    bindField("sync-users", "Automation.ShokoSyncWatchedUserType", "number");
    window._sr.renderSyncUserMappings?.();
    window._sr.initAtConfig?.(config, saveSettings);
    window._sr.updateControlStates(config);
  }
  // #endregion

  // #region Initialization
  document.addEventListener("click", () => document.querySelectorAll(".multiselect.open").forEach((openElement) => openElement.classList.remove("open")));

  // Help & Provider Links Modal Logic
  const helpBtn = element("settings-help-open");
  if (helpBtn) helpBtn.onclick = () => openModal(element("settings-help-modal"));
  initProviderLinksModal();

  (async () => {
    await window._sr.authReady;
    loadConfig();
  })();

  const reportsDetails = document.querySelector("#reports-list")?.closest(".details-anim");
  const reportsContent = reportsDetails?.querySelector(".details-content");
  if (reportsDetails && reportsContent) initDetailsAnimation(reportsDetails, reportsContent);
  // #endregion
})();
