// ============================================================================
// Markdown Viewer — frontend application (vanilla JS, no build step)
// Talks to the ASP.NET Core minimal API in AppHost.cs.
// ============================================================================
(() => {
  "use strict";

  const API = "/api";

  /** @type {{path: string|null, raw: string, modifiedUtc: string|null, dirty: boolean, isEditing: boolean}} */
  const state = {
    path: null,
    raw: "",
    modifiedUtc: null, // the version on disk our edits are based on
    dirty: false,
    isEditing: false,
  };

  const desktopHost = window.chrome?.webview;

  let cmInstance = null;
  const openDirs = new Set();
  let liveRenderTimer = null;
  let treeData = null;

  // ---- DOM refs -------------------------------------------------------
  const $ = (sel) => document.querySelector(sel);
  const els = {
    sidebar: $("#sidebar"),
    sidebarToggle: $("#sidebar-toggle"),
    scrim: $("#scrim"),
    treeContainer: $("#tree-container"),
    searchInput: $("#search-input"),
    searchResults: $("#search-results-container"),
    main: $("#main"),
    topbarPath: $("#topbar-path"),
    topbarMeta: $("#topbar-meta"),
    editToggleBtn: $("#edit-toggle-btn"),
    saveBtn: $("#save-btn"),
    themeToggleBtn: $("#theme-toggle-btn"),
    themePicker: $("#theme-picker"),
    themeMenu: $("#theme-menu"),
    openFileBtn: $("#open-file-btn"),
    newFileBtn: $("#new-file-btn"),
    toast: $("#toast"),
  };

  // ==========================================================================
  // Utilities
  // ==========================================================================

  function debounce(fn, ms) {
    let t;
    return (...args) => {
      clearTimeout(t);
      t = setTimeout(() => fn(...args), ms);
    };
  }

  function escapeHtml(str) {
    return str.replace(/[&<>"']/g, (c) => ({
      "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;",
    }[c]));
  }

  let toastTimer = null;
  function showToast(message, isError = false) {
    els.toast.textContent = message;
    els.toast.style.background = isError ? "var(--destructive)" : "var(--fg)";
    els.toast.classList.add("is-visible");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => els.toast.classList.remove("is-visible"), 2600);
  }

  function setDirty(dirty) {
    if (state.dirty === dirty) return;
    state.dirty = dirty;
    desktopHost?.postMessage({ type: "dirty", value: dirty }); // lets the window ask before closing
  }

  const scripts = new Map();
  function loadScript(src) {
    if (!scripts.has(src)) {
      scripts.set(src, new Promise((resolve, reject) => {
        const el = document.createElement("script");
        el.src = src;
        el.async = false; // run in the order requested
        el.onload = resolve;
        el.onerror = () => { scripts.delete(src); reject(new Error(`Could not load ${src}`)); };
        document.head.append(el);
      }));
    }
    return scripts.get(src);
  }
  const loadScripts = (...srcs) => Promise.all(srcs.map((src) => loadScript(`vendor/${src}`)));

  async function api(path, options) {
    const res = await fetch(`${API}${path}`, {
      headers: { "Content-Type": "application/json" },
      ...options,
    });
    if (!res.ok) {
      const body = await res.json().catch(() => null);
      const error = new Error(body?.error || `Request failed (${res.status})`);
      error.changedOnDisk = body?.changedOnDisk;
      throw error;
    }
    return res.json();
  }

  function fileIconSvg() {
    return '<svg class="icon" viewBox="0 0 24 24" width="15" height="15"><path d="M13 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V9z"/><path d="M13 2v7h7"/></svg>';
  }
  function folderIconSvg() {
    return '<svg class="icon" viewBox="0 0 24 24" width="15" height="15"><path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7z"/></svg>';
  }
  function chevronSvg() {
    return '<svg class="icon chevron" viewBox="0 0 24 24" width="13" height="13"><path d="M9 6l6 6-6 6"/></svg>';
  }

  // ==========================================================================
  // Theme
  // ==========================================================================

  const THEMES = [
    { id: "light", label: "Light", dark: false, swatchBg: "#fdfbf7", swatchFg: "#15803d" },
    { id: "dark", label: "Dark", dark: true, swatchBg: "#0e1522", swatchFg: "#2fd66b" },
    { id: "sepia", label: "Sepia", dark: false, swatchBg: "#f4ecd8", swatchFg: "#15803d" },
    { id: "slate", label: "Slate", dark: true, swatchBg: "#1c2330", swatchFg: "#34d399" },
  ];

  function currentTheme() {
    return document.documentElement.getAttribute("data-theme") || "light";
  }

  function isDarkTheme(themeId) {
    return THEMES.find((t) => t.id === themeId)?.dark ?? false;
  }

  function applyTheme(theme) {
    document.documentElement.setAttribute("data-theme", theme);
    const dark = isDarkTheme(theme);

    const lightLink = $("#hljs-theme-light");
    const darkLink = $("#hljs-theme-dark");
    lightLink.disabled = dark;
    darkLink.disabled = !dark;

    if (window.mermaid) document.querySelectorAll(".prose").forEach(runMermaid);

    if (cmInstance) {
      cmInstance.setOption("theme", dark ? "material-darker" : "default");
    }

    renderThemeMenu();
  }

  function renderThemeMenu() {
    const active = currentTheme();
    els.themeMenu.innerHTML = THEMES.map((t) => `
      <li>
        <button type="button" class="theme-menu__item${t.id === active ? " is-active" : ""}" role="menuitemradio" aria-checked="${t.id === active}" data-theme-id="${t.id}">
          <span class="theme-menu__swatch" style="--swatch-bg:${t.swatchBg};--swatch-fg:${t.swatchFg}"></span>
          ${t.label}
        </button>
      </li>`).join("");
  }

  function openThemeMenu() {
    els.themeMenu.hidden = false;
    els.themeToggleBtn.setAttribute("aria-expanded", "true");
  }
  function closeThemeMenu() {
    els.themeMenu.hidden = true;
    els.themeToggleBtn.setAttribute("aria-expanded", "false");
  }

  els.themeToggleBtn.addEventListener("click", (e) => {
    e.stopPropagation();
    els.themeMenu.hidden ? openThemeMenu() : closeThemeMenu();
  });
  els.themeMenu.addEventListener("click", (e) => {
    const btn = e.target.closest(".theme-menu__item");
    if (!btn) return;
    document.cookie = `md-viewer-theme=${btn.dataset.themeId}; max-age=31536000; path=/; samesite=strict`;
    applyTheme(btn.dataset.themeId);
    closeThemeMenu();
  });
  document.addEventListener("click", (e) => {
    if (!els.themePicker.contains(e.target)) closeThemeMenu();
  });
  document.addEventListener("keydown", (e) => {
    if (e.key === "Escape") closeThemeMenu();
  });

  // ==========================================================================
  // Open file (desktop shell only)
  // ==========================================================================

  if (desktopHost) {
    els.openFileBtn.hidden = false;
    els.openFileBtn.addEventListener("click", () => {
      // Post a plain object, not a JSON string: WebView2's WebMessageAsJson on the C# side
      // reflects whatever was posted, so postMessage(JSON.stringify(...)) would arrive there
      // as a JSON-encoded *string* (double-encoded), not a JSON object, making
      // `type` property lookups fail silently.
      desktopHost.postMessage({ type: "open-file" });
    });
    // The window has already asked the user; don't let beforeunload ask a second time.
    // Reload as well, so the discarded text doesn't stay on screen looking like it is still being edited.
    window.addEventListener("discard-changes", () => {
      setDirty(false);
      openFile(state.path);
    });
  }

  // ==========================================================================
  // Rendering helpers (highlight.js / mermaid / KaTeX / heading anchors)
  // ==========================================================================

  async function runMermaid(container) {
    const nodes = [...container.querySelectorAll("div.mermaid")];
    if (!nodes.length) return;
    // Keep the source: Mermaid replaces it with the SVG, and a theme change has to render again.
    nodes.forEach((el) => { el.dataset.src ??= el.textContent; });
    try {
      await loadScripts("mermaid/mermaid.min.js");
      nodes.forEach((el) => {
        el.removeAttribute("data-processed");
        el.textContent = el.dataset.src;
      });
      mermaid.initialize({
        startOnLoad: false,
        theme: isDarkTheme(currentTheme()) ? "dark" : "default",
        securityLevel: "strict",
        fontFamily: "IBM Plex Sans",
      });
      await mermaid.run({ nodes: nodes.filter((el) => el.isConnected) });
    } catch (e) {
      console.warn("mermaid render failed", e);
    }
  }

  async function runHighlight(container) {
    // Only blocks that name a language: guessing tries every grammar, which is slow and often wrong.
    const blocks = container.querySelectorAll('pre code[class*="language-"]');
    if (!blocks.length) return;
    await loadScripts("hljs/hljs.min.js");
    blocks.forEach((block) => hljs.highlightElement(block));
  }

  async function runMath(container) {
    const nodes = container.querySelectorAll(".math");
    if (!nodes.length) return;
    await loadScripts("katex/katex.min.js", "katex/auto-render.min.js");
    nodes.forEach((el) => renderMathInElement(el, {
      delimiters: [
        { left: "\\(", right: "\\)", display: false },
        { left: "\\[", right: "\\]", display: true },
      ],
      throwOnError: false,
    }));
  }

  /** Resolves a link relative to the open document. Returns null for absolute URLs and "#anchors". */
  function resolveWorkspaceLink(href) {
    if (!href || /^([a-z][a-z\d+.-]*:|\/\/|#)/i.test(href)) return null;
    try {
      const url = new URL(href, `http://workspace/${state.path.split("/").map(encodeURIComponent).join("/")}`);
      return { path: decodeURIComponent(url.pathname.slice(1)), anchor: decodeURIComponent(url.hash.slice(1)) };
    } catch {
      return null; // malformed %-escape
    }
  }

  function addHeadingAnchors(container) {
    container.querySelectorAll("h1[id], h2[id], h3[id], h4[id], h5[id], h6[id]").forEach((h) => {
      if (h.querySelector(".heading-anchor")) return;
      const a = document.createElement("a");
      a.href = `#${h.id}`;
      a.className = "heading-anchor";
      a.textContent = "#";
      a.setAttribute("aria-hidden", "true");
      a.tabIndex = -1;
      h.appendChild(a);
    });
  }

  /** Shows server-rendered HTML in `container`, then adds images, highlighting, math and diagrams. */
  function renderProse(container, html) {
    // Images in a <template> don't load, so relative paths can be fixed before the first request.
    const template = document.createElement("template");
    template.innerHTML = html;
    // These act on the whole page: <meta http-equiv=refresh> navigates away, styles can hide our own buttons.
    template.content.querySelectorAll("meta, style, link").forEach((el) => el.remove());
    template.content.querySelectorAll("img[src], video[src], audio[src], source[src]").forEach((el) => {
      const link = resolveWorkspaceLink(el.getAttribute("src"));
      if (link) el.setAttribute("src", `${API}/asset?path=${encodeURIComponent(link.path)}`);
    });
    addHeadingAnchors(template.content);
    container.replaceChildren(template.content);

    runMermaid(container);
    runHighlight(container).catch(console.warn);
    runMath(container).catch(console.warn);
  }

  function scrollToAnchor(id, behavior) {
    // Look inside the document only: a heading called "Main" or "Toc" shares its id with our own layout.
    els.main.querySelector(`.prose #${CSS.escape(id)}`)?.scrollIntoView({ behavior, block: "start" });
  }

  els.main.addEventListener("click", (e) => {
    const a = e.target.closest("a[href]");
    if (!a) return;
    const href = a.getAttribute("href");

    if (href.startsWith("#")) {
      e.preventDefault();
      let id = href.slice(1);
      try { id = decodeURIComponent(id); } catch { /* use it as written */ }
      scrollToAnchor(id);
      return;
    }

    const link = resolveWorkspaceLink(href);
    if (!link) {
      a.target = "_blank"; // external: never navigate the app itself away
      a.rel = "noopener noreferrer";
      return;
    }
    e.preventDefault();
    if (/\.(md|markdown|mdx)$/i.test(link.path)) openFile(link.path, link.anchor);
    else showToast("Only markdown files can be opened here.", true);
  });

  // ==========================================================================
  // File tree
  // ==========================================================================

  async function loadTree() {
    treeData = await api("/tree");
    renderTree();
  }

  async function loadChildren(node) {
    node.children ??= (await api(`/tree?path=${encodeURIComponent(node.path)}`)).children;
  }

  /** Opens every folder above `path`. Returns false if the tree doesn't contain that file. */
  async function expandTo(path) {
    const parts = path.split("/");
    let node = treeData;
    for (let i = 1; i <= parts.length; i++) {
      const childPath = parts.slice(0, i).join("/");
      node = node?.children?.find((child) => child.path === childPath);
      if (!node) return false;
      if (node.type === "dir") {
        openDirs.add(childPath);
        await loadChildren(node);
      }
    }
    return true;
  }

  /** Shows the open file in the tree, refreshing the tree first if the file is new. */
  async function revealActiveFile() {
    const path = state.path;
    await treeReady;
    if (!(await expandTo(path))) {
      treeData = await api("/tree");
      await expandTo(path);
    }
    renderTree();
    els.treeContainer.querySelector(".is-active")?.scrollIntoView({ block: "nearest" });
  }

  function renderTree() {
    els.treeContainer.innerHTML = "";
    if (!treeData || !treeData.children || treeData.children.length === 0) {
      els.treeContainer.innerHTML = `<div class="empty-state" style="padding:var(--space-4)"><p>No markdown files yet. Use "New file" below to create one.</p></div>`;
      return;
    }
    els.treeContainer.appendChild(renderNodeChildren(treeData));
  }

  function renderNodeChildren(node) {
    const ul = document.createElement("ul");
    ul.className = "tree";
    for (const child of node.children) {
      ul.appendChild(child.type === "dir" ? renderDirNode(child) : renderFileNode(child));
    }
    return ul;
  }

  function renderDirNode(node) {
    const li = document.createElement("li");
    const isOpen = openDirs.has(node.path);

    const row = document.createElement("div");
    row.className = "tree-row" + (isOpen ? " is-open" : "");
    row.setAttribute("role", "button");
    row.setAttribute("tabindex", "0");
    row.setAttribute("aria-expanded", isOpen);
    row.innerHTML = `${chevronSvg()}${folderIconSvg()}<span class="name">${escapeHtml(node.name)}</span>`;
    row.addEventListener("click", () => {
      if (openDirs.has(node.path)) openDirs.delete(node.path);
      else openDirs.add(node.path);
      const updated = renderDirNode(node);
      li.replaceWith(updated);
      updated.firstChild.focus({ preventScroll: true });
    });
    row.addEventListener("keydown", (e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); row.click(); } });

    li.appendChild(row);
    if (isOpen && node.children) li.appendChild(renderNodeChildren(node));
    else if (isOpen) {
      loadChildren(node)
        .catch((e) => { openDirs.delete(node.path); showToast(e.message, true); })
        .then(() => {
          const hadFocus = li.contains(document.activeElement);
          const updated = renderDirNode(node);
          li.replaceWith(updated);
          if (hadFocus) updated.firstChild.focus({ preventScroll: true });
        });
    }
    return li;
  }

  function renderFileNode(node) {
    const li = document.createElement("li");
    const row = document.createElement("div");
    row.className = "tree-row" + (node.path === state.path ? " is-active" : "");
    row.setAttribute("role", "button");
    row.setAttribute("tabindex", "0");
    row.dataset.path = node.path;
    row.innerHTML = `<span style="width:13px;display:inline-block"></span>${fileIconSvg()}<span class="name">${escapeHtml(node.name)}</span>`;
    row.addEventListener("click", () => openFile(node.path));
    row.addEventListener("keydown", (e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); openFile(node.path); } });
    li.appendChild(row);
    return li;
  }

  // ==========================================================================
  // Search
  // ==========================================================================

  let searchAbort = null;
  const runSearch = debounce(async (input) => {
    searchAbort?.abort(); // also stops the server from reading more files for the old query
    const { signal } = searchAbort = new AbortController();
    const query = input.trim();
    if (!query) {
      els.searchResults.hidden = true;
      els.treeContainer.hidden = false;
      return;
    }
    els.treeContainer.hidden = true;
    els.searchResults.hidden = false;

    try {
      const { hits, incomplete } = await api(`/search?q=${encodeURIComponent(query)}`, { signal });
      renderSearchResults(hits, query);
      if (incomplete) showToast("This folder is very large, so not every file was searched.");
    } catch (e) {
      if (signal.aborted) return;
      els.searchResults.innerHTML = `<div class="empty-state" style="padding:var(--space-4)"><p>${escapeHtml(e.message)}</p></div>`;
    }
  }, 220);

  function highlightTerm(text, term) {
    const safeTerm = term.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
    // Split before escaping, so searching "amp" can't match inside "&amp;". Odd parts are the matches.
    return text.split(new RegExp(`(${safeTerm})`, "i"))
      .map((part, i) => (i % 2 ? `<mark>${escapeHtml(part)}</mark>` : escapeHtml(part)))
      .join("");
  }

  function renderSearchResults(hits, query) {
    if (!hits.length) {
      els.searchResults.innerHTML = `<div class="sidebar__section-label">No results</div>`;
      return;
    }
    const byFile = new Map();
    for (const hit of hits) {
      if (!byFile.has(hit.path)) byFile.set(hit.path, []);
      byFile.get(hit.path).push(hit);
    }

    const frag = document.createElement("ul");
    frag.className = "search-results";
    for (const [path, fileHits] of byFile) {
      const li = document.createElement("li");
      li.className = "search-hit";
      li.setAttribute("role", "button");
      li.tabIndex = 0;
      const snippet = fileHits.find((h) => h.snippet)?.snippet || "";
      li.innerHTML = `
        <div class="search-hit__title">${highlightTerm(fileHits[0].name, query)}</div>
        ${snippet ? `<div class="search-hit__snippet">${highlightTerm(snippet, query)}</div>` : ""}
      `;
      li.addEventListener("click", () => {
        els.searchInput.value = "";
        els.searchResults.hidden = true;
        els.treeContainer.hidden = false;
        openFile(path);
      });
      li.addEventListener("keydown", (e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); li.click(); } });
      frag.appendChild(li);
    }
    els.searchResults.innerHTML = "";
    els.searchResults.appendChild(frag);
  }

  els.searchInput.addEventListener("input", (e) => runSearch(e.target.value));

  // ==========================================================================
  // Main pane shells
  // ==========================================================================

  function renderViewShell() {
    els.main.innerHTML = `
      <div class="reader">
        <div class="reader__inner"><div class="prose"></div></div>
      </div>
      <aside class="toc" hidden>
        <div class="toc__label">On this page</div>
        <ul class="toc__list"></ul>
      </aside>`;
  }

  function renderEditShell() {
    els.main.innerHTML = `
      <div class="editor-pane">
        <div class="editor-pane__source">
          <div class="pane-label">Markdown source</div>
          <textarea aria-label="Markdown source"></textarea>
        </div>
        <div class="editor-pane__preview">
          <div class="pane-label">Live preview</div>
          <div class="reader__inner"><div class="prose"></div></div>
        </div>
      </div>`;
  }

  // ==========================================================================
  // Table of contents
  // ==========================================================================

  let tocObserver = null;

  function buildToc(headings) {
    tocObserver?.disconnect();

    const usable = headings.filter((h) => h.level <= 4);
    const toc = els.main.querySelector(":scope > .toc");
    toc.hidden = !usable.length;
    if (!usable.length) return;

    toc.querySelector(".toc__list").innerHTML = usable
      .map((h) => `<li><a href="#${encodeURIComponent(h.id)}" class="lvl-${h.level}">${escapeHtml(h.text)}</a></li>`)
      .join("");

    const links = toc.querySelectorAll("a");
    const linkFor = new Map();
    usable.forEach((h, i) => {
      const el = els.main.querySelector(`.prose #${CSS.escape(h.id)}`);
      if (el) linkFor.set(el, links[i]);
    });

    tocObserver = new IntersectionObserver(
      (entries) => {
        const visible = entries.find((entry) => entry.isIntersecting);
        if (!visible) return;
        links.forEach((l) => l.classList.toggle("is-active", l === linkFor.get(visible.target)));
      },
      { root: els.main.querySelector(".reader"), rootMargin: "0px 0px -70% 0px", threshold: 0 }
    );
    linkFor.forEach((_, el) => tocObserver.observe(el));
  }

  // ==========================================================================
  // Opening / viewing a file
  // ==========================================================================

  const hashFor = (path) => `#open=${encodeURIComponent(path)}`;

  let openId = 0;

  /** Opens a file in view mode. Resolves to false if the user cancelled or it failed; the current document then stays as it was. */
  async function openFile(path, anchor) {
    if (state.dirty && !confirm("You have unsaved changes. Discard them?")) return false;

    const id = ++openId;
    try {
      const data = await api(`/file?path=${encodeURIComponent(path)}`);
      if (id !== openId) return false; // another file was clicked meanwhile

      closeEditor();
      state.path = data.path;
      state.raw = data.rawContent;
      state.modifiedUtc = data.modifiedUtc;

      renderViewShell();
      renderProse(els.main.querySelector(".prose"), data.html);
      buildToc(data.headings);
      if (anchor) scrollToAnchor(anchor, "instant");

      updateTopbar(data);
      document.title = `${data.name} — Markdown Viewer`;
      // One history entry per file, so Back/Forward and reload work.
      if (location.hash !== hashFor(state.path)) history.pushState(null, "", hashFor(state.path));
      els.editToggleBtn.disabled = false;
      closeMobileSidebar();
      revealActiveFile().catch(console.warn);
      return true;
    } catch (e) {
      if (cmInstance) updateDirty(); // the editor stays open, so its edits count as unsaved again
      showToast(e.message, true);
      return false;
    }
  }

  function updateTopbar(data) {
    const parts = state.path.split("/");
    const dir = parts.slice(0, -1).join(" / ");
    els.topbarPath.innerHTML = dir
      ? `<span>${escapeHtml(dir)} /</span> <strong>${escapeHtml(parts.at(-1))}</strong>`
      : `<strong>${escapeHtml(parts.at(-1))}</strong>`;
    const words = data.wordCount ?? 0;
    const readMins = Math.max(1, Math.round(words / 200));
    els.topbarMeta.textContent = `${words.toLocaleString()} words · ${readMins} min read`;
  }

  // ==========================================================================
  // Edit mode
  // ==========================================================================

  async function enterEditMode() {
    if (!state.path || state.isEditing) return;
    const id = openId;
    try {
      await loadScripts(
        "codemirror/codemirror.js",
        "codemirror/mode/xml/xml.js",
        "codemirror/mode/markdown/markdown.js",
        "codemirror/addon/edit/continuelist.js",
        "codemirror/addon/display/placeholder.js"
      );
    } catch (e) {
      showToast(e.message, true);
      return;
    }
    if (id !== openId || state.isEditing) return; // something else happened while loading

    state.isEditing = true;
    tocObserver?.disconnect();
    renderEditShell();

    const host = els.main.querySelector("textarea");
    host.value = state.raw;
    const cm = cmInstance = CodeMirror.fromTextArea(host, {
      mode: "markdown",
      theme: isDarkTheme(currentTheme()) ? "material-darker" : "default",
      lineNumbers: true,
      lineWrapping: true,
      // Rendering every line lets the browser's Ctrl+F search the whole text, but is too slow for big files.
      viewportMargin: state.raw.length > 200_000 ? 10 : Infinity,
      extraKeys: { Enter: "newlineAndIndentContinueMarkdownList" },
      placeholder: "Start writing…",
    });
    savedGeneration = cm.changeGeneration(true);

    const previewEl = els.main.querySelector(".prose");
    renderLivePreview(state.raw, previewEl);

    cm.on("change", () => {
      updateDirty();
      clearTimeout(liveRenderTimer);
      liveRenderTimer = setTimeout(() => renderLivePreview(cm.getValue(), previewEl), 350);
    });

    els.editToggleBtn.classList.add("btn--active");
    els.saveBtn.hidden = false;
    els.saveBtn.disabled = true;
    cm.focus();
  }

  let savedGeneration = 0;
  function updateDirty() {
    setDirty(!cmInstance.isClean(savedGeneration));
    els.saveBtn.disabled = !state.dirty;
  }

  let previewId = 0;
  async function renderLivePreview(markdown, container) {
    const id = ++previewId;
    try {
      const data = await api("/render", { method: "POST", body: JSON.stringify({ content: markdown }) });
      if (id === previewId) renderProse(container, data.html);
    } catch (e) {
      if (id === previewId) container.innerHTML = `<p style="color:var(--destructive)">${escapeHtml(e.message)}</p>`;
    }
  }

  function closeEditor() {
    clearTimeout(liveRenderTimer);
    previewId++; // drop a preview that is still on its way
    cmInstance = null;
    state.isEditing = false;
    setDirty(false);
    els.editToggleBtn.classList.remove("btn--active");
    els.saveBtn.hidden = true;
  }

  let saving = false;
  async function saveCurrentFile() {
    if (!cmInstance || saving) return;
    saving = true;
    const cm = cmInstance;
    // CodeMirror works with "\n"; keep the file's own line endings.
    const content = cm.getValue(state.raw.includes("\r\n") ? "\r\n" : "\n");
    const generation = cm.changeGeneration(true);
    const put = (baseModifiedUtc) => api(`/file?path=${encodeURIComponent(state.path)}`, {
      method: "PUT",
      body: JSON.stringify({ content, baseModifiedUtc }),
    });

    try {
      let result;
      try {
        result = await put(state.modifiedUtc);
      } catch (e) {
        if (!e.changedOnDisk || cm !== cmInstance || !confirm(`${e.message}\n\nOverwrite it with your version?`)) throw e;
        result = await put(null);
      }
      if (cm !== cmInstance) return; // switched to another document while saving
      state.raw = content;
      state.modifiedUtc = result.modifiedUtc;
      savedGeneration = generation; // anything typed during the save is still unsaved
      updateDirty();
      showToast("Saved");
    } catch (e) {
      showToast(e.message, true);
    } finally {
      saving = false;
    }
  }

  function toggleEditMode() {
    if (state.isEditing) openFile(state.path);
    else enterEditMode();
  }

  els.editToggleBtn.addEventListener("click", toggleEditMode);
  els.saveBtn.addEventListener("click", saveCurrentFile);

  // ==========================================================================
  // New file
  // ==========================================================================

  els.newFileBtn.addEventListener("click", async () => {
    const path = prompt("Path for the new file (e.g. notes/idea.md):", "untitled.md");
    if (!path) return;
    try {
      const result = await api("/entries", { method: "POST", body: JSON.stringify({ path }) });
      if (await openFile(result.path)) enterEditMode();
      else loadTree().catch(console.warn); // created, but the user stayed on the current document
    } catch (e) {
      showToast(e.message, true);
    }
  });

  // ==========================================================================
  // Mobile sidebar
  // ==========================================================================

  function openMobileSidebar() {
    els.sidebar.classList.add("is-open");
    els.scrim.classList.add("is-visible");
  }
  function closeMobileSidebar() {
    els.sidebar.classList.remove("is-open");
    els.scrim.classList.remove("is-visible");
  }
  els.sidebarToggle.addEventListener("click", () => {
    els.sidebar.classList.contains("is-open") ? closeMobileSidebar() : openMobileSidebar();
  });
  els.scrim.addEventListener("click", closeMobileSidebar);

  // ==========================================================================
  // Keyboard shortcuts
  // ==========================================================================

  document.addEventListener("keydown", (e) => {
    const mod = e.metaKey || e.ctrlKey;
    if (mod && e.key.toLowerCase() === "k") {
      e.preventDefault();
      openMobileSidebar();
      els.searchInput.focus();
    } else if (mod && e.key.toLowerCase() === "e") {
      if (state.path) {
        e.preventDefault();
        toggleEditMode();
      }
    } else if (mod && e.key.toLowerCase() === "s") {
      if (state.isEditing) {
        e.preventDefault();
        saveCurrentFile();
      }
    }
  });

  window.addEventListener("beforeunload", (e) => {
    if (state.dirty) {
      e.preventDefault();
      e.returnValue = "";
    }
  });

  // ==========================================================================
  // Boot
  // ==========================================================================

  async function openFromHash() {
    // Used by the Windows desktop shell, Back/Forward and shareable links:
    // #open=<relative/path.md> opens that file.
    const match = location.hash.match(/^#open=(.+)$/);
    if (!match) return;
    let path;
    try { path = decodeURIComponent(match[1]); } catch { return; }
    if (path === state.path) return;
    // Cancelled or failed: make the address match the document that is still open.
    if (!(await openFile(path)) && state.path) history.replaceState(null, "", hashFor(state.path));
  }

  if (/Mac|iPhone|iPad/.test(navigator.platform)) {
    document.querySelectorAll("kbd").forEach((el) => { el.textContent = "⌘K"; });
  }
  applyTheme(currentTheme());
  // The file opens without waiting for the tree: scanning a huge folder can take a while.
  const treeReady = loadTree().catch((e) => showToast(`Could not load workspace: ${e.message}`, true));
  openFromHash();

  window.addEventListener("hashchange", openFromHash);
})();
