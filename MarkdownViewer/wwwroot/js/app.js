// ============================================================================
// Markdown Viewer — frontend application (vanilla JS, no build step)
// Talks to the ASP.NET Core minimal API in AppHost.cs.
// ============================================================================
import { exportHtml, exportPdf } from "./export.js";
import { createQuickOpen } from "./quick-open.js";
import { sourceLine, syncScroll } from "./scroll-sync.js";

(() => {
  "use strict";

  const API = "/api";

  /**
   * One entry per tab, in tab order:
   *   path                   relative to the workspace
   *   raw, modifiedUtc       text and time of the version on disk our edits are based on; always changed together.
   *                          raw is null when that text is unknown: a recovered draft whose file changed or is gone
   *   eol                    the file's own line ending
   *   el, tab, scroll        own panel inside #main, its tab, and the scroll position while hidden
   *   cm, savedGeneration    editor, or null in view mode
   *   stopSync               ends the synced scrolling of editor and preview
   *   rendered               settled when its latest rendering is complete, with diagrams, highlighting and math
   *   previewTimer, previewId
   *   diagramTheme           theme its diagrams were drawn in; null: draw them when the tab is shown
   *   tocObserver, wordCount
   *   work, busy             operation queue, and how many operations are in it
   *   draftPath, draftTimer  where its recovery copy is stored, or null; the timer for the next one
   *   draftChain             queue of recovery copy requests. Never waits for `work`
   *   noticed, misses        time of the last conflicting change reported, and how often in a row its file was missing
   *   stale                  load again when shown: its edits were discarded
   *   closed
   */
  const docs = [];
  let active = null;

  const desktopHost = window.chrome?.webview;

  const openDirs = new Set();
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
    tabs: $("#tabs"),
    main: $("#main"),
    emptyReader: $("#empty-reader"),
    topbarPath: $("#topbar-path"),
    topbarMeta: $("#topbar-meta"),
    editToggleBtn: $("#edit-toggle-btn"),
    saveBtn: $("#save-btn"),
    themeToggleBtn: $("#theme-toggle-btn"),
    themeMenu: $("#theme-menu"),
    exportBtn: $("#export-btn"),
    exportMenu: $("#export-menu"),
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

  const nameOf = (path) => path.split("/").at(-1);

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
      error.status = res.status;
      error.changedOnDisk = body?.changedOnDisk;
      throw error;
    }
    return res.json();
  }

  const fileUrl = (path) => `/file?path=${encodeURIComponent(path)}`;

  function fileIconSvg() {
    return '<svg class="icon" viewBox="0 0 24 24" width="15" height="15"><path d="M13 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V9z"/><path d="M13 2v7h7"/></svg>';
  }
  function folderIconSvg() {
    return '<svg class="icon" viewBox="0 0 24 24" width="15" height="15"><path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7z"/></svg>';
  }
  function chevronSvg() {
    return '<svg class="icon chevron" viewBox="0 0 24 24" width="13" height="13"><path d="M9 6l6 6-6 6"/></svg>';
  }

  function renameIconSvg() {
    return '<svg class="icon" viewBox="0 0 24 24"><path d="M16.5 3.5a2.1 2.1 0 0 1 3 3L7 19l-4 1 1-4L16.5 3.5z"/></svg>';
  }
  function deleteIconSvg() {
    return '<svg class="icon" viewBox="0 0 24 24"><path d="M4 7h16M9 7V4h6v3M6 7l1 13h10l1-13"/></svg>';
  }
  function closeIconSvg() {
    return '<svg class="icon" viewBox="0 0 24 24"><path d="M6 6l12 12M18 6L6 18"/></svg>';
  }

  /** Lets `button` open `list`, a role="menu" next to it. `choose` gets the item picked. Returns a function that closes it. */
  function createMenu(button, list, choose) {
    const close = () => {
      if (list.contains(document.activeElement)) button.focus();
      list.hidden = true;
      button.setAttribute("aria-expanded", "false");
    };

    button.addEventListener("click", () => {
      if (!list.hidden) return close();
      list.hidden = false;
      button.setAttribute("aria-expanded", "true");
      list.querySelector("[aria-checked=true], [role=menuitem]").focus();
    });
    list.addEventListener("click", (e) => {
      const item = e.target.closest("button");
      if (!item) return;
      close();
      choose(item);
    });
    list.addEventListener("keydown", (e) => {
      if (e.key === "Tab") return close(); // the browser then moves on from the button
      const items = [...list.querySelectorAll("button")];
      const index = items.indexOf(document.activeElement);
      const target = { ArrowUp: index - 1, ArrowDown: index + 1, Home: 0, End: -1 }[e.key];
      if (target === undefined) return;
      e.preventDefault();
      items.at(target % items.length).focus();
    });
    document.addEventListener("click", (e) => {
      if (!list.contains(e.target) && !button.contains(e.target)) close();
    });
    document.addEventListener("keydown", (e) => {
      if (e.key === "Escape") close();
    });
    return close;
  }

  // ==========================================================================
  // Document state
  // ==========================================================================

  const findDoc = (path) => docs.find((doc) => doc.path === path);
  const isDirty = (doc) => !doc.closed && !!doc.cm && !doc.cm.isClean(doc.savedGeneration);

  /**
   * Runs `fn` after the operations already waiting for this document, so a save, a reload and a close can't overlap.
   * Only for buttons, keys and events: waiting inside `fn` for another operation on the same document would never end.
   */
  function enqueue(doc, fn) {
    doc.busy++;
    doc.work = doc.work
      .then(() => (doc.closed ? undefined : fn()))
      .catch((e) => showToast(e.message, true))
      .finally(() => { doc.busy--; });
    return doc.work;
  }

  let reportedDirty = false;
  function updateDirty(doc) {
    updateTab(doc);
    scheduleDraft(doc);
    if (doc === active) els.saveBtn.disabled = !isDirty(doc);
    const dirty = docs.some(isDirty);
    if (dirty === reportedDirty) return;
    reportedDirty = dirty;
    desktopHost?.postMessage({ type: "dirty", value: dirty }); // lets the window ask before closing
  }

  // ==========================================================================
  // Recovery copies of unsaved text
  // ==========================================================================

  const draftUrl = (path) => `/draft?path=${encodeURIComponent(path)}`;
  const removeDraft = (path, doc) => draftRequest(path, doc, { method: "DELETE" });

  // By path: the last request, and the document whose text is stored. A rename or a closed tab frees a path for another one.
  const draftSlots = new Map();

  /** One request at a time per path, whichever tab it is from. Does not remove what another document has stored since. */
  function draftRequest(path, doc, options) {
    const key = comparablePath(path);
    const slot = draftSlots.get(key) ?? { last: Promise.resolve(), doc: null };
    draftSlots.set(key, slot);
    const send = async () => {
      const remove = options.method === "DELETE";
      if (remove && slot.doc && slot.doc !== doc) return;
      slot.doc = remove ? null : doc; // before the request, which may succeed without an answer
      await api(draftUrl(path), options);
    };
    return (slot.last = slot.last.then(send, send));
  }

  let closedDrafts = Promise.resolve(); // the queues of closed tabs
  let draftFailed = false;

  function scheduleDraft(doc) {
    if (isDirty(doc)) doc.draftTimer ??= setTimeout(() => syncDraft(doc), 1000);
    else if (doc.draftPath) syncDraft(doc);
  }

  /** Makes the stored draft match the document. One request at a time, decided when it runs; never rejects. */
  function syncDraft(doc) {
    clearTimeout(doc.draftTimer);
    doc.draftTimer = null;
    const store = () => storeDraft(doc);
    // Tried twice: a virus scanner may have the file open for a moment, and nothing else would try again before the next change.
    const retry = () => new Promise((resolve) => setTimeout(resolve, 200)).then(store);
    doc.draftChain = doc.draftChain.then(store).catch(retry).catch((e) => {
      console.warn("draft failed", e);
      if (!draftFailed) {
        showToast(isDirty(doc) ? "Could not save a recovery copy of your unsaved changes."
          : "Could not remove the recovery copy of your changes.", true);
      }
      draftFailed = true; // reported once, until a write succeeds
    });
    return doc.draftChain;
  }

  async function storeDraft(doc) {
    const { path, draftPath } = doc;
    if (!isDirty(doc)) {
      if (!draftPath) return;
      await Promise.all([...new Set([draftPath, path])].map((p) => removeDraft(p, doc))); // both, if moving it was cut short
      doc.draftPath = null;
      return;
    }

    const body = JSON.stringify({ content: doc.cm.getValue(doc.eol), baseModifiedUtc: doc.modifiedUtc });
    // On Windows, names that differ only in case share one draft file. Removing the old one later would remove the new one.
    const sameFile = draftPath?.toLowerCase() === path.toLowerCase();
    if (sameFile && draftPath !== path) await removeDraft(draftPath, doc);
    if (!draftPath || sameFile) doc.draftPath = path; // before the request, which may succeed without an answer
    await draftRequest(path, doc, { method: "PUT", body });
    draftFailed = false;
    if (doc.draftPath !== path) {
      await removeDraft(doc.draftPath, doc);
      doc.draftPath = path;
    }
  }

  /** Opens a tab for every draft left by a crash, without showing it yet. */
  async function recoverDrafts() {
    const drafts = await api("/drafts");
    if (!drafts.length) return;
    const files = await Promise.all(drafts.map(({ path }) => api(fileUrl(path)).catch(() => null))); // null: missing or unreadable
    await loadEditor();

    let count = 0;
    const changed = [];
    await Promise.all(drafts.map(({ path, content, baseModifiedUtc }, i) => {
      const file = files[i];
      if (file?.rawContent === content) return removeDraft(path).catch(console.warn); // killed between saving and removing it

      const unchanged = file?.modifiedUtc === baseModifiedUtc;
      const doc = createDoc(path);
      doc.draftPath = path;
      doc.raw = unchanged ? file.rawContent : null;
      doc.modifiedUtc = baseModifiedUtc; // so saving asks if the file changed
      if (!unchanged) doc.noticed = file?.modifiedUtc; // or the next check replaces the message below
      doc.eol = eolOf(doc.raw ?? content);
      doc.wordCount = file?.wordCount ?? content.trim().split(/\s+/).length;
      if (!unchanged) changed.push(` "${nameOf(path)}" ${file ? "changed on disk meanwhile" : "is missing or can't be read"}.`);
      count++;
      return enqueue(doc, () => enterEditMode(doc, content));
    }));
    const note = changed.length > 1 ? ` ${changed.length} files changed on disk meanwhile or are missing.` : changed.join("");
    if (count) showToast(`Recovered unsaved changes.${note}`);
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

    if (active && !active.stale) drawDiagrams(active); // hidden tabs follow when they are shown
    docs.forEach((doc) => doc.cm?.setOption("theme", dark ? "material-darker" : "default"));

    renderThemeMenu();
  }

  function renderThemeMenu() {
    const current = currentTheme();
    els.themeMenu.innerHTML = THEMES.map((t) => `
      <li>
        <button type="button" class="theme-menu__item${t.id === current ? " is-active" : ""}" role="menuitemradio" aria-checked="${t.id === current}" data-theme-id="${t.id}">
          <span class="theme-menu__swatch" style="--swatch-bg:${t.swatchBg};--swatch-fg:${t.swatchFg}"></span>
          ${t.label}
        </button>
      </li>`).join("");
  }

  createMenu(els.themeToggleBtn, els.themeMenu, (item) => {
    document.cookie = `md-viewer-theme=${item.dataset.themeId}; max-age=31536000; path=/; samesite=strict`;
    applyTheme(item.dataset.themeId);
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
    // The window has already asked the user. Not in the operation queue: the window waits for the answer.
    window.addEventListener("discard-changes", async () => {
      for (const doc of docs.filter(isDirty)) {
        doc.stale = true;
        closeEditor(doc);
        doc.el.replaceChildren(); // the discarded text must not look like it is still being edited
        if (doc === active) enqueue(doc, () => reloadStale(doc));
      }
      await Promise.all([closedDrafts, ...docs.map((doc) => doc.draftChain)]); // or the edits would return at the next start
      desktopHost.postMessage({ type: "discarded" });
    });
  }

  // ==========================================================================
  // Rendering helpers (highlight.js / mermaid / KaTeX / heading anchors)
  // ==========================================================================

  const isHidden = (el) => !el.getClientRects().length;

  // One after another: mermaid.initialize applies to the whole page.
  let mermaidQueue = Promise.resolve();
  function runMermaid(container, theme) {
    return (mermaidQueue = mermaidQueue.then(() => drawMermaid(container, theme)));
  }

  /** Resolves to the theme used, or null if the diagrams still have to be drawn. */
  async function drawMermaid(container, theme = currentTheme()) {
    const nodes = [...container.querySelectorAll("div.mermaid")];
    if (!nodes.length) return theme;
    // Keep the source: Mermaid replaces it with the SVG, and a theme change has to render again.
    nodes.forEach((el) => { el.dataset.src ??= el.textContent; });
    if (isHidden(container)) return null; // Mermaid can't measure text there
    try {
      await loadScripts("mermaid/mermaid.min.js");
      nodes.forEach((el) => {
        el.removeAttribute("data-processed");
        el.textContent = el.dataset.src;
      });
      mermaid.initialize({
        startOnLoad: false,
        theme: isDarkTheme(theme) ? "dark" : "default",
        securityLevel: "strict",
        // With its fallbacks: a label in a script the first font lacks is then measured in the font it is exported in.
        fontFamily: getComputedStyle(document.documentElement).getPropertyValue("--font-ui"),
      });
      await mermaid.run({ nodes: nodes.filter((el) => el.isConnected) });
    } catch (e) {
      console.warn("mermaid render failed", e);
    }
    return isHidden(container) ? null : theme;
  }

  async function drawDiagrams(doc) {
    const id = doc.previewId;
    const drawing = runMermaid(proseOf(doc));
    doc.rendered = Promise.all([doc.rendered, drawing]);
    const theme = await drawing;
    if (id === doc.previewId) doc.diagramTheme = theme;
  }

  async function runHighlight(container) {
    // Only blocks that name a language: guessing tries every grammar, which is slow and often wrong.
    const blocks = container.querySelectorAll('pre code[class*="language-"]');
    if (!blocks.length) return;
    await loadScripts("hljs/hljs.min.js");
    blocks.forEach((block) => hljs.highlightElement(block));
  }

  async function runMath(container, output) {
    const nodes = container.querySelectorAll(".math");
    if (!nodes.length) return;
    await loadScripts("katex/katex.min.js", "katex/auto-render.min.js");
    nodes.forEach((el) => renderMathInElement(el, {
      delimiters: [
        { left: "\\(", right: "\\)", display: false },
        { left: "\\[", right: "\\]", display: true },
      ],
      throwOnError: false,
      output,
    }));
  }

  /** Resolves a link relative to the document at `basePath`. Returns null for absolute URLs and "#anchors". */
  function resolveWorkspaceLink(href, basePath) {
    if (!href || /^([a-z][a-z\d+.-]*:|\/\/|#)/i.test(href)) return null;
    try {
      const url = new URL(href, `http://workspace/${basePath.split("/").map(encodeURIComponent).join("/")}`);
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

  /**
   * Shows server-rendered HTML in `container`, then adds images, highlighting, math and diagrams.
   * Resolves when all of that is done, to the theme the diagrams were drawn in (null: not drawn, the container is hidden).
   * `theme` and `mathOutput` (KaTeX's "output") are for export; without them it renders for the screen.
   */
  async function renderProse(container, html, { basePath, theme, mathOutput }) {
    // Images in a <template> don't load, so relative paths can be fixed before the first request.
    const template = document.createElement("template");
    template.innerHTML = html;
    // These act on the whole page: <meta http-equiv=refresh> navigates away, styles can hide our own buttons.
    template.content.querySelectorAll("meta, style, link").forEach((el) => el.remove());
    template.content.querySelectorAll("img[src], video[src], audio[src], source[src]").forEach((el) => {
      const link = resolveWorkspaceLink(el.getAttribute("src"), basePath);
      if (link) el.setAttribute("src", `${API}/asset?path=${encodeURIComponent(link.path)}`);
    });
    addHeadingAnchors(template.content);
    container.replaceChildren(template.content);

    const [drawnTheme] = await Promise.all([
      runMermaid(container, theme),
      runHighlight(container).catch(console.warn),
      runMath(container, mathOutput).catch(console.warn),
    ]);
    return drawnTheme;
  }

  async function renderDocument(doc, html) {
    doc.diagramTheme = null;
    const id = doc.previewId;
    const rendering = doc.rendered = renderProse(proseOf(doc), html, { basePath: doc.path });
    const theme = await rendering;
    if (id === doc.previewId) doc.diagramTheme = theme;
  }

  function scrollToAnchor(doc, id, behavior) {
    // Look inside the document only: a heading called "Main" or "Toc" shares its id with our own layout.
    doc.el.querySelector(`.prose #${CSS.escape(id)}`)?.scrollIntoView({ behavior, block: "start" });
  }

  els.main.addEventListener("click", (e) => {
    const a = e.target.closest("a[href]");
    if (!a) return;
    const href = a.getAttribute("href");

    if (href.startsWith("#")) {
      e.preventDefault();
      let id = href.slice(1);
      try { id = decodeURIComponent(id); } catch { /* use it as written */ }
      scrollToAnchor(active, id);
      return;
    }

    const link = resolveWorkspaceLink(href, active.path);
    if (!link) {
      a.target = "_blank"; // external: never navigate the app itself away
      a.rel = "noopener noreferrer";
      return;
    }
    e.preventDefault();
    if (/\.(md|markdown|mdx)$/i.test(link.path)) openFile(link.path, { anchor: link.anchor });
    else showToast("Only markdown files can be opened here.", true);
  });

  // ==========================================================================
  // File tree
  // ==========================================================================

  /** With `path`, also opens the folders above that file, and gives it the focus if the focus is in the list. */
  async function loadTree(path) {
    treeData = await api("/tree");
    if (path) await expandTo(path);
    redrawTree(path);
    if (path) rowFor(path)?.scrollIntoView({ block: "nearest" });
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
    const path = active?.path;
    await treeReady;
    if (path && !(await expandTo(path))) {
      treeData = await api("/tree");
      await expandTo(path);
    }
    redrawTree();
    els.treeContainer.querySelector(".is-active")?.scrollIntoView({ block: "nearest" });
  }

  let refreshingTree = false;

  /** Picks up files that other programs added, renamed or removed. Only when the user returns, never while idle. */
  async function refreshTree() {
    if (refreshingTree) return;
    refreshingTree = true;
    try {
      await treeReady;
      const previous = treeData;
      const fresh = await api("/tree");

      const find = (path) => path.split("/").reduce((node, _, i, parts) =>
        node?.children?.find((child) => child.path === parts.slice(0, i + 1).join("/")), fresh);
      // Open folders the scan had no time for. All at once, because each can take a second.
      const missing = [...openDirs].filter((path) => !find(path)?.children);
      const loaded = await Promise.all(missing.map((path) => api(`/tree?path=${encodeURIComponent(path)}`).catch((e) => {
        if (e.status === 404) openDirs.delete(path);
        return null;
      })));
      // From the top down: a folder can only be attached once its parent is.
      missing.map((path, i) => ({ path, children: loaded[i]?.children }))
        .sort((a, b) => a.path.split("/").length - b.path.split("/").length)
        .forEach(({ path, children }) => {
          const node = find(path);
          if (node && children) node.children ??= children;
        });

      if (treeData !== previous || JSON.stringify(fresh) === JSON.stringify(treeData)) return; // reloaded meanwhile, or no change
      treeData = fresh;
      redrawTree();
    } catch (e) {
      console.warn("tree refresh failed", e); // the user didn't ask for it, and the old list still works
    } finally {
      refreshingTree = false;
    }
  }

  const rowFor = (path) => els.treeContainer.querySelector(`[data-path="${CSS.escape(path)}"]`);

  /** Draws the tree again without moving what the user sees or losing the keyboard focus, which `path` can take over. */
  function redrawTree(path) {
    const scroller = els.treeContainer.parentElement;
    const rows = [...els.treeContainer.querySelectorAll(".tree-row")];
    const focused = els.treeContainer.contains(document.activeElement)
      ? rows.indexOf(document.activeElement.closest("li").querySelector(".tree-row")) : -1;
    const { scrollTop } = scroller;
    const top = scroller.getBoundingClientRect().top;
    const old = rows.map((row) => ({ path: row.dataset.path, rect: row.getBoundingClientRect() }));

    renderTree();

    scroller.scrollTop = scrollTop;
    const anchor = old.find((row) => row.rect.bottom > top && rowFor(row.path)); // the first visible row still there
    if (anchor) scroller.scrollTop += rowFor(anchor.path).getBoundingClientRect().top - anchor.rect.top;
    if (focused < 0) return;
    // The row itself, or if it is gone the nearest one below, then above.
    const candidates = [...old.slice(focused), ...old.slice(0, focused).reverse()].map((row) => row.path);
    const next = [path ?? candidates[0], ...candidates].find(rowFor);
    (next === undefined ? els.newFileBtn : rowFor(next)).focus({ preventScroll: true });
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
    row.dataset.path = node.path;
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
    li.className = "tree-file";
    const row = document.createElement("div");
    row.className = "tree-row" + (node.path === active?.path ? " is-active" : "");
    row.setAttribute("role", "button");
    row.setAttribute("tabindex", "0");
    row.dataset.path = node.path;
    row.innerHTML = `<span style="width:13px;display:inline-block"></span>${fileIconSvg()}<span class="name">${escapeHtml(node.name)}</span>`;
    row.setAttribute("aria-keyshortcuts", desktopHost ? "F2 Delete" : "F2");
    row.addEventListener("click", () => openFile(node.path));
    row.addEventListener("keydown", (e) => {
      const action = {
        "Enter": openFile, " ": openFile, "F2": renameFile, "Delete": desktopHost && deleteFile, // only the window has a Recycle Bin
      }[e.key];
      if (!action) return;
      e.preventDefault();
      action(node.path);
    });

    const actions = document.createElement("div");
    actions.className = "tree-file__actions";
    const addAction = (label, icon, run) => {
      const button = document.createElement("button");
      button.type = "button";
      button.tabIndex = -1; // the row has a key for it
      button.title = label;
      button.setAttribute("aria-label", `${label} ${node.name}`);
      button.innerHTML = icon;
      button.addEventListener("click", () => run(node.path));
      actions.append(button);
    };
    addAction("Rename or move", renameIconSvg(), renameFile);
    if (desktopHost) addAction("Delete", deleteIconSvg(), deleteFile);

    li.append(row, actions);
    return li;
  }

  // ==========================================================================
  // Renaming, moving and deleting files
  // ==========================================================================

  /** Runs `fn(path, doc)` in the queue of the tab that shows the file, or at once with null if there is none. */
  async function withFile(path, fn) {
    await recovered; // it may be about to get a tab
    const doc = findDoc(path);
    let started = false;
    if (doc) {
      await enqueue(doc, () => {
        started = true;
        return fn(doc.path, doc);
      });
    }
    if (!started) await fn(doc?.path ?? path, null).catch((e) => showToast(e.message, true)); // no tab, or it closed meanwhile
  }

  // What the server and Windows make of a typed path. On other systems this can only find a match too many.
  const comparablePath = (path) =>
    path.split(/[\\/]/).map((part) => part.replace(/[. ]+$/, "")).filter(Boolean).join("/").toLowerCase();
  const folderOf = (path) => path.split("/").slice(0, -1).join("/");

  function renameFile(path) {
    const newPath = prompt(`New name for "${nameOf(path)}". Change the folder to move it:`, path)?.trim();
    if (newPath && newPath !== path) withFile(path, (from, doc) => moveNow(from, newPath, doc));
  }

  async function moveNow(from, newPath, doc) {
    let path;
    try {
      // Its file is gone, so the server would allow it, and two tabs would then save to one file.
      if (docs.some((other) => other !== doc && other.path !== from && comparablePath(other.path) === comparablePath(newPath))) {
        throw new Error(`"${newPath}" is open in another tab. Close that tab first.`);
      }
      ({ path } = await api("/entries/move", { method: "POST", body: JSON.stringify({ path: from, newPath }) }));
      doc ??= findDoc(from); // opened meanwhile
      if (doc) await followFile(doc, path);
    } finally {
      loadTree(path).catch(console.warn);
    }
  }

  /** Lets a tab continue with the file at its new place. The file's time and text are the same as before. */
  async function followFile(doc, path) {
    const moved = folderOf(path) !== folderOf(doc.path);
    doc.path = path;
    syncDraft(doc);
    updateTab(doc);
    if (doc === active) {
      updateTopbar();
      history.replaceState(null, "", hashFor(path));
    }
    if (!moved || doc.stale) return; // stale: it is rendered when it is loaded again
    // Relative images now belong to another folder.
    if (doc.cm) renderLivePreview(doc);
    else showNewVersion(doc, await api(fileUrl(path)));
  }

  const deleteFile = (path) => withFile(path, deleteNow);

  async function deleteNow(path, doc) {
    const unsaved = doc && isDirty(doc) ? " Its unsaved changes will be lost." : "";
    if (!confirm(`Move "${path}" to the Recycle Bin?${unsaved}`)) return;
    const generation = doc?.cm?.changeGeneration(true);

    const { deleted, error } = await new Promise((resolve) => {
      window.addEventListener("delete-result", function answered({ detail }) {
        if (detail.path !== path) return;
        window.removeEventListener("delete-result", answered);
        resolve(detail);
      });
      desktopHost.postMessage({ type: "delete", path }); // no time limit: Windows may be asking the user
    });

    if (deleted || error) loadTree().catch(console.warn);
    if (error) throw new Error(error);
    // Text typed since the question stays: nobody agreed to lose it.
    if (deleted && doc && !(doc.cm && !doc.cm.isClean(generation))) closeNow(doc);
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

  const termPattern = (term) => new RegExp(`(${term.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")})`, "i");

  function highlightTerm(text, term) {
    // Split before escaping, so searching "amp" can't match inside "&amp;". Odd parts are the matches.
    return text.split(termPattern(term))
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
      const { snippet, line } = fileHits.find((h) => h.snippet) ?? { snippet: "", line: 0 };
      li.innerHTML = `
        <div class="search-hit__title">${highlightTerm(fileHits[0].name, query)}</div>
        ${snippet ? `<div class="search-hit__snippet">${highlightTerm(snippet, query)}</div>` : ""}
      `;
      li.addEventListener("click", () => {
        els.searchInput.value = "";
        els.searchResults.hidden = true;
        els.treeContainer.hidden = false;
        openFile(path, { line, term: query });
      });
      li.addEventListener("keydown", (e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); li.click(); } });
      frag.appendChild(li);
    }
    els.searchResults.innerHTML = "";
    els.searchResults.appendChild(frag);
  }

  els.searchInput.addEventListener("input", (e) => runSearch(e.target.value));

  // ==========================================================================
  // Jump to a search match
  // ==========================================================================

  // Text that is in the page but not to be read there.
  const UNREADABLE = "style, script, title, svg text, .heading-anchor, .katex-mathml";

  /** Shows line `line` of a document and marks `term` in it. Line 0 is the top of the document. */
  async function showMatch(doc, line, term) {
    const id = openId;
    await doc.work; // it may be entering or leaving edit mode
    for (let rendered; !doc.cm && rendered !== doc.rendered;) await (rendered = doc.rendered);
    if (id !== openId || doc !== active || doc.closed) return; // the user has moved on

    CSS.highlights?.delete("search-match");
    els.main.querySelectorAll(".search-match").forEach((el) => el.classList.remove("search-match"));

    if (doc.cm) selectMatch(doc.cm, line, term);
    else markMatch(doc, line, term);
  }

  /** Selects the match in the editor. Unsaved edits may have moved it, so the nearest line with the term counts. */
  function selectMatch(cm, line, term) {
    const pattern = termPattern(term);
    let found = null;
    for (let i = 0; line && i < cm.lineCount(); i++) {
      const match = pattern.exec(cm.getLine(i));
      const distance = Math.abs(i + 1 - line);
      if (match && !(distance >= found?.distance)) found = { line: i, ch: match.index, length: match[0].length, distance };
    }
    if (found) {
      const from = { line: found.line, ch: found.ch };
      const to = { line: found.line, ch: found.ch + found.length };
      cm.setSelection(from, to, { scroll: false });
      cm.scrollIntoView({ from, to }, cm.getScrollInfo().clientHeight / 3);
    } else {
      cm.scrollTo(null, 0);
    }
    cm.focus();
  }

  function markMatch(doc, line, term) {
    const prose = proseOf(doc);
    const scroller = scrollerOf(doc);
    const all = line ? [...prose.querySelectorAll("[data-line]")] : [];
    const containing = all.filter((el) => sourceLine(el) <= line && sourceLine(el, "end") >= line);
    const blocks = containing.filter((el, i) => !el.contains(containing[i + 1])); // the innermost ones

    const places = blocks.map((el) => {
      const range = new Range();
      range.selectNodeContents(el);
      return range;
    });
    if (line && !blocks.length) {
      // Front matter, or the document's own HTML, which has no line numbers but lies before the next block.
      const range = new Range();
      range.selectNodeContents(prose);
      const next = all.find((el) => sourceLine(el) > line);
      if (next) range.setEndBefore(next);
      places.push(range);
    }

    for (const place of places) {
      const match = findText(place, term);
      if (!match) continue;
      const parent = match.startContainer.parentElement;
      openDetails(parent);
      if (window.Highlight) CSS.highlights.set("search-match", new Highlight(match)); // doesn't change the document's HTML
      else (blocks.find((el) => el.contains(parent)) ?? parent).classList.add("search-match");
      scrollToMatch(match, parent, scroller);
      return;
    }

    const block = blocks.length > 1 ? blocks[0].closest("tr") ?? blocks[0] : blocks[0]; // all cells of a row share its line
    if (!block) {
      scroller.scrollTo({ top: 0, behavior: "instant" });
      return;
    }
    openDetails(block);
    block.classList.add("search-match");
    scrollToMatch(block, block.parentElement, scroller);
  }

  /** The first readable occurrence of `term` inside `place`, also across bold text and links, or null. */
  function findText(place, term) {
    const nodes = [];
    const walker = document.createTreeWalker(place.commonAncestorContainer, NodeFilter.SHOW_TEXT);
    while (walker.nextNode()) {
      const node = walker.currentNode;
      const parent = node.parentElement;
      if (place.intersectsNode(node) && !parent.closest(UNREADABLE)
        && (parent.checkVisibility() || parent.closest("details:not([open])"))) nodes.push(node);
    }
    const match = termPattern(term).exec(nodes.map((node) => node.data).join(""));
    if (!match) return null;

    const range = new Range();
    const end = match.index + match[0].length;
    let at = 0;
    for (const node of nodes) {
      if (match.index >= at && match.index < at + node.length) range.setStart(node, match.index - at);
      if (end > at && end <= at + node.length) {
        range.setEnd(node, end - at);
        return range;
      }
      at += node.length;
    }
  }

  function openDetails(el) {
    for (let closed; (closed = el.closest("details:not([open])"));) closed.open = true;
  }

  /** Brings an element or a range to the middle, also inside wide tables and code blocks, which scroll on their own. */
  function scrollToMatch(target, parent, scroller) {
    for (let el = parent; ; el = el.parentElement) {
      const at = target.getBoundingClientRect();
      const box = el.getBoundingClientRect();
      if (el === scroller || at.left < box.left || at.right > box.right || at.top < box.top || at.bottom > box.bottom) {
        el.scrollBy({
          left: at.left - box.left - Math.max(0, (el.clientWidth - at.width) / 2),
          top: at.top - box.top - Math.max(0, (el.clientHeight - at.height) / 2),
          behavior: "instant",
        });
      }
      if (el === scroller) return;
    }
  }

  // ==========================================================================
  // Main pane shells
  // ==========================================================================

  function renderViewShell(doc) {
    doc.scroll = { top: 0, editor: 0 };
    doc.el.innerHTML = `
      <div class="reader">
        <div class="reader__inner"><div class="prose"></div></div>
      </div>
      <aside class="toc" hidden>
        <div class="toc__label">On this page</div>
        <ul class="toc__list"></ul>
      </aside>`;
  }

  function renderEditShell(doc) {
    doc.scroll = { top: 0, editor: 0 };
    doc.el.innerHTML = `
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

  const proseOf = (doc) => doc.el.querySelector(".prose");
  const scrollerOf = (doc) => doc.el.querySelector(".reader, .editor-pane__preview");

  // ==========================================================================
  // Table of contents
  // ==========================================================================

  function buildToc(doc, headings) {
    doc.tocObserver?.disconnect();

    const usable = headings.filter((h) => h.level <= 4);
    const toc = doc.el.querySelector(":scope > .toc");
    toc.hidden = !usable.length;
    if (!usable.length) return;

    toc.querySelector(".toc__list").innerHTML = usable
      .map((h) => `<li><a href="#${encodeURIComponent(h.id)}" class="lvl-${h.level}">${escapeHtml(h.text)}</a></li>`)
      .join("");

    const links = toc.querySelectorAll("a");
    const linkFor = new Map();
    usable.forEach((h, i) => {
      const el = doc.el.querySelector(`.prose #${CSS.escape(h.id)}`);
      if (el) linkFor.set(el, links[i]);
    });

    doc.tocObserver = new IntersectionObserver(
      (entries) => {
        const visible = entries.find((entry) => entry.isIntersecting);
        if (!visible) return;
        links.forEach((l) => l.classList.toggle("is-active", l === linkFor.get(visible.target)));
      },
      { root: scrollerOf(doc), rootMargin: "0px 0px -70% 0px", threshold: 0 }
    );
    linkFor.forEach((_, el) => doc.tocObserver.observe(el));
  }

  // ==========================================================================
  // Tabs
  // ==========================================================================

  let lastDocId = 0;

  /** Adds a tab with an empty, hidden panel. */
  function createDoc(path) {
    const id = ++lastDocId;
    const el = document.createElement("div");
    el.className = "doc";
    el.id = `doc-panel-${id}`;
    el.hidden = true;
    el.setAttribute("role", "tabpanel");
    el.setAttribute("aria-labelledby", `doc-tab-${id}`);
    els.main.append(el);

    const tab = document.createElement("div");
    tab.className = "tab";
    tab.setAttribute("role", "presentation");
    tab.innerHTML = `
      <button type="button" class="tab__select" role="tab" id="doc-tab-${id}" aria-controls="doc-panel-${id}" aria-keyshortcuts="Delete">
        <span class="tab__name"></span>
        <span class="tab__unsaved" hidden><span class="visually-hidden">(unsaved)</span></span>
      </button>
      <button type="button" class="tab__close" tabindex="-1">${closeIconSvg()}</button>`;
    els.tabs.append(tab);

    const doc = {
      path, raw: null, modifiedUtc: null, eol: "\n",
      el, tab, scroll: { top: 0, editor: 0 },
      cm: null, savedGeneration: 0,
      stopSync: null, rendered: Promise.resolve(),
      previewTimer: null, previewId: 0,
      diagramTheme: currentTheme(),
      tocObserver: null, wordCount: 0,
      work: Promise.resolve(), busy: 0,
      draftPath: null, draftTimer: null, draftChain: Promise.resolve(),
      noticed: null, misses: 0,
      stale: false, closed: false,
    };
    docs.push(doc);

    tab.querySelector(".tab__select").addEventListener("click", () => selectTab(doc));
    tab.querySelector(".tab__close").addEventListener("click", () => closeTab(doc));
    tab.addEventListener("mousedown", (e) => { if (e.button === 1) e.preventDefault(); }); // no autoscroll
    tab.addEventListener("auxclick", (e) => { if (e.button === 1) closeTab(doc); });
    updateTab(doc);
    return doc;
  }

  function updateTab(doc) {
    const select = doc.tab.querySelector(".tab__select");
    doc.tab.classList.toggle("is-active", doc === active);
    select.setAttribute("aria-selected", doc === active);
    select.tabIndex = doc === active ? 0 : -1;
    select.title = doc.path;
    select.querySelector(".tab__name").textContent = nameOf(doc.path);
    select.querySelector(".tab__unsaved").hidden = !isDirty(doc);
    doc.tab.querySelector(".tab__close").setAttribute("aria-label", `Close ${nameOf(doc.path)}`);
  }

  const hashFor = (path) => `#open=${encodeURIComponent(path)}`;

  /** Shows a tab, or the empty state for null. With `push`, Back returns to the document shown before. */
  function activate(doc, push) {
    if (doc !== active) {
      const previous = active;
      const inPanel = previous?.el.contains(document.activeElement);
      const inTabs = els.tabs.contains(document.activeElement);

      if (previous) {
        previous.scroll = { top: scrollerOf(previous)?.scrollTop ?? 0, editor: previous.cm?.getScrollInfo().top ?? 0 };
        previous.el.hidden = true;
      }
      active = doc;
      if (previous) updateTab(previous);
      els.emptyReader.hidden = !!doc;
      els.tabs.hidden = !doc;
      updateTopbar();
      revealActiveFile().catch(console.warn);

      if (doc) {
        updateTab(doc);
        doc.el.hidden = false;
        doc.tab.scrollIntoView({ block: "nearest", inline: "nearest" });
        doc.cm?.refresh(); // CodeMirror can't measure while hidden
        if (inTabs) doc.tab.querySelector(".tab__select").focus();
        else if (inPanel) doc.cm?.focus();
        restoreScroll(doc);
        if (doc.stale) enqueue(doc, () => reloadStale(doc));
        else if (doc.diagramTheme !== currentTheme()) {
          // Diagrams change the height, so the first attempt may have ended too high. Unless something else scrolled since.
          const { scrollTop } = scrollerOf(doc);
          drawDiagrams(doc).then(() => {
            if (doc === active && scrollerOf(doc)?.scrollTop === scrollTop) restorePreviewScroll(doc);
          });
        }
      }
      checkForChanges();
    }

    // While a document is open the address names it, so Back/Forward and reload work.
    const hash = doc ? hashFor(doc.path) : "";
    if (location.hash !== hash) history[push ? "pushState" : "replaceState"](null, "", hash || location.pathname);
  }

  function restorePreviewScroll(doc) {
    scrollerOf(doc)?.scrollTo({ top: doc.scroll.top, behavior: "instant" });
  }
  function restoreScroll(doc) {
    restorePreviewScroll(doc);
    doc.cm?.scrollTo(null, doc.scroll.editor);
  }

  function selectTab(doc) {
    openId++; // a file still loading must not take over from this choice
    activate(doc, true);
  }
  const selectTabAt = (index) => selectTab(docs.at(index % docs.length));

  function closeTab(doc) {
    enqueue(doc, () => {
      if (isDirty(doc) && !confirm(`"${nameOf(doc.path)}" has unsaved changes. Close it and discard them?`)) return;
      closeNow(doc);
    });
  }

  function closeNow(doc) {
    const index = docs.indexOf(doc);
    const hadFocus = doc.tab.contains(document.activeElement);
    docs.splice(index, 1);
    closeEditor(doc);
    closedDrafts = Promise.all([closedDrafts, doc.draftChain]);
    doc.closed = true;
    if (doc === active) activate(docs[index] ?? docs[index - 1] ?? null, false);
    doc.el.remove();
    doc.tab.remove();
    if (!hadFocus) return;
    if (active) active.tab.querySelector(".tab__select").focus();
    else (isHidden(els.sidebarToggle) ? els.searchInput : els.sidebarToggle).focus(); // narrow: the search box is off screen
  }

  els.tabs.addEventListener("keydown", (e) => {
    if (e.ctrlKey || e.metaKey || e.altKey || e.shiftKey || !e.target.closest("[role=tab]")) return;
    const index = docs.indexOf(active);
    const target = { ArrowLeft: index - 1, ArrowRight: index + 1, Home: 0, End: docs.length - 1 }[e.key];
    if (target === undefined && e.key !== "Delete") return;
    e.preventDefault();
    if (e.key === "Delete") closeTab(active);
    else selectTabAt(target);
  });

  // ==========================================================================
  // Opening / viewing a file
  // ==========================================================================

  let openId = 0;

  /** Shows a file in its tab, opening one if needed. Resolves to false if it failed or another file was chosen meanwhile. */
  async function openFile(path, { anchor, line, term, edit = false, push = true } = {}) {
    const id = ++openId;
    await recovered; // or the file could get a second tab, and its new draft replace the one being recovered
    if (id !== openId) return false;
    let doc = findDoc(path);
    let data;
    if (!doc) {
      try {
        data = await api(fileUrl(path));
      } catch (e) {
        showToast(e.message, true);
        return false;
      }
      if (id !== openId) return false; // another file was clicked meanwhile
      doc = findDoc(data.path); // the server may spell the path differently
    }

    if (doc) {
      activate(doc, push);
      if (doc.stale) await doc.work;
      if (doc.closed) return false;
    } else {
      doc = createDoc(data.path);
      activate(doc, push); // first, because diagrams are only drawn in a visible tab
      showFile(doc, data);
    }
    if (anchor) scrollToAnchor(doc, anchor, "instant");
    if (line !== undefined) showMatch(doc, line, term).catch(console.warn);
    if (edit) enqueue(doc, () => enterEditMode(doc));
    closeMobileSidebar();
    return true;
  }

  const eolOf = (text) => (text.includes("\r\n") ? "\r\n" : "\n");

  function setDiskVersion(doc, data) {
    doc.raw = data.rawContent;
    doc.modifiedUtc = data.modifiedUtc;
    doc.eol = eolOf(data.rawContent);
    doc.wordCount = data.wordCount;
  }

  /** Shows the version on disk in view mode. */
  function showFile(doc, data) {
    closeEditor(doc);
    doc.stale = false;
    setDiskVersion(doc, data);

    renderViewShell(doc);
    renderDocument(doc, data.html);
    buildToc(doc, data.headings);
    if (doc === active) updateTopbar();
  }

  async function reloadStale(doc) {
    if (!doc.stale) return;
    try {
      showFile(doc, await api(fileUrl(doc.path)));
    } catch (e) {
      closeNow(doc); // there is nothing left to show in it
      throw e;
    }
  }

  // ==========================================================================
  // Changes made by other programs
  // ==========================================================================

  let checkTimer = null;
  let checkId = 0;

  /** Checks the document on screen now, and again 2 s after each check for as long as the page is visible. */
  async function checkForChanges() {
    clearTimeout(checkTimer);
    const id = ++checkId; // replaces a check that is still running
    if (!active || document.visibilityState !== "visible") return;
    try {
      await checkFile(active, id);
    } catch { /* locked, or the server is busy: try again next time */ }
    if (id === checkId) checkTimer = setTimeout(checkForChanges, 2000);
  }

  async function checkFile(doc, id) {
    const { path, modifiedUtc } = doc;
    // Not in the operation queue, so an answer may be older than a save, a rename or a reload.
    const outdated = () => id !== checkId || doc.busy || doc.stale || doc.closed
      || doc.path !== path || doc.modifiedUtc !== modifiedUtc;
    if (outdated()) return;

    let stat;
    try {
      stat = await api(`/stat?path=${encodeURIComponent(path)}`);
    } catch (e) {
      // Twice, because some programs replace a file by removing it first.
      if (e.status === 404 && !outdated() && ++doc.misses === 2) {
        showToast(`"${nameOf(path)}" was deleted or renamed outside the app. The text is still here.`);
      }
      return;
    }
    if (outdated()) return;
    doc.misses = 0;
    if (stat.modifiedUtc === modifiedUtc || (stat.modifiedUtc === doc.noticed && isDirty(doc))) return;

    const data = await api(fileUrl(path));
    if (outdated()) return;
    if (doc.raw !== null && data.rawContent === doc.raw) {
      doc.modifiedUtc = data.modifiedUtc;
      if (isDirty(doc)) syncDraft(doc); // it has to know the new time too
    } else if (isDirty(doc)) {
      if (data.modifiedUtc === doc.noticed) return;
      doc.noticed = data.modifiedUtc;
      showToast(`"${nameOf(path)}" changed on disk. Your unsaved changes are kept.`);
    } else {
      showNewVersion(doc, data);
    }
  }

  /** Replaces the text of a document without unsaved edits, keeping its mode, cursor and scroll position. */
  function showNewVersion(doc, data) {
    setDiskVersion(doc, data);
    updateTopbar();

    const { cm } = doc;
    if (cm) {
      cm.operation(() => { // "change" fires at the end, when the new text already counts as saved
        const selections = cm.listSelections();
        const { left, top } = cm.getScrollInfo();
        cm.setValue(data.rawContent);
        cm.setSelections(selections, undefined, { scroll: false });
        cm.scrollTo(left, top);
        cm.clearHistory(); // undo would bring back the old text, and saving that would not ask: its base is the new version
        doc.savedGeneration = cm.changeGeneration(true);
      });
      return;
    }

    const scroller = scrollerOf(doc);
    if (doc === active) doc.scroll.top = scroller.scrollTop; // a hidden tab has remembered it
    doc.previewId++; // drop diagrams of the old version that are still being drawn
    scroller.style.overflowAnchor = "none"; // or the browser moves the position itself while diagrams and images appear
    const rendered = renderDocument(doc, data.html);
    buildToc(doc, data.headings);
    const { scrollTop } = scroller; // lower than before if the text is too short without its diagrams and images
    const images = Promise.all([...proseOf(doc).querySelectorAll("img")].map((img) => img.decode().catch(() => {})));
    const limit = new Promise((resolve) => setTimeout(resolve, 1000)); // a slow server, or an image that loads when scrolled to
    Promise.all([rendered, Promise.race([images, limit])]).then(() => {
      if (doc === active && scrollerOf(doc) === scroller && scroller.scrollTop === scrollTop) restorePreviewScroll(doc);
      scroller.style.overflowAnchor = "";
    });
  }

  const emptyTopbarPath = els.topbarPath.innerHTML;

  function updateTopbar() {
    els.editToggleBtn.disabled = !active;
    els.exportBtn.disabled = !active;
    if (!active) closeExportMenu();
    els.editToggleBtn.classList.toggle("btn--active", !!active?.cm);
    els.saveBtn.hidden = !active?.cm;
    els.saveBtn.disabled = !active || !isDirty(active);
    document.title = active ? `${nameOf(active.path)} — Markdown Viewer` : "Markdown Viewer";
    if (!active) {
      els.topbarPath.innerHTML = emptyTopbarPath;
      els.topbarMeta.textContent = "";
      return;
    }

    const dir = active.path.split("/").slice(0, -1).join(" / ");
    const name = `<strong>${escapeHtml(nameOf(active.path))}</strong>`;
    els.topbarPath.innerHTML = dir ? `<span>${escapeHtml(dir)} /</span> ${name}` : name;
    const readMins = Math.max(1, Math.round(active.wordCount / 200));
    els.topbarMeta.textContent = `${active.wordCount.toLocaleString()} words · ${readMins} min read`;
  }

  // ==========================================================================
  // Edit mode
  // ==========================================================================

  const loadEditor = () => loadScripts(
    "codemirror/codemirror.js",
    "codemirror/mode/xml/xml.js",
    "codemirror/mode/markdown/markdown.js",
    "codemirror/addon/edit/continuelist.js",
    "codemirror/addon/display/placeholder.js"
  );

  /** With `draft`, the editor starts with that recovered text, which stays unsaved until it is saved. */
  async function enterEditMode(doc, draft = null) {
    if (doc.cm || doc.stale) return; // stale: discarded while this was waiting, a reload follows
    await loadEditor();

    doc.tocObserver?.disconnect();
    renderEditShell(doc);

    const host = doc.el.querySelector("textarea");
    const text = host.value = draft ?? doc.raw;
    const cm = doc.cm = CodeMirror.fromTextArea(host, {
      mode: "markdown",
      theme: isDarkTheme(currentTheme()) ? "material-darker" : "default",
      lineNumbers: true,
      lineWrapping: true,
      // Rendering every line lets the browser's Ctrl+F search the whole text, but is too slow for big files.
      viewportMargin: text.length > 200_000 ? 10 : Infinity,
      extraKeys: { Enter: "newlineAndIndentContinueMarkdownList" },
      placeholder: "Start writing…",
    });
    doc.savedGeneration = draft === null ? cm.changeGeneration(true) : -1; // -1: not even undo makes it clean
    updateDirty(doc);
    doc.stopSync = syncScroll(cm, scrollerOf(doc));
    renderLivePreview(doc);

    cm.on("change", () => {
      updateDirty(doc);
      clearTimeout(doc.previewTimer);
      doc.previewTimer = setTimeout(() => renderLivePreview(doc), 350);
    });

    cm.on("paste", (_, e) => {
      const images = [...e.clipboardData.files].filter(isImage);
      if (!images.length || e.clipboardData.getData("text/plain")) return; // Word and Excel add a picture of the text
      e.preventDefault();
      addImages(doc, images, cm.getCursor());
    });
    cm.on("drop", (_, e) => {
      const files = [...e.dataTransfer.files];
      const images = files.filter(isImage);
      if (images.length) {
        e.preventDefault(); // or CodeMirror inserts the content of the files as text
        addImages(doc, images, cm.coordsChar({ left: e.clientX, top: e.clientY }, "window"));
      }
      if (canOpenDropped && files.length) openDropped(e);
    });

    if (doc === active) {
      updateTopbar();
      cm.focus();
    }
  }

  // ==========================================================================
  // Pasted images and dropped files
  // ==========================================================================

  const isImage = (file) => file.type.startsWith("image/"); // the server names the types it takes
  const MAX_IMAGE_BYTES = 30_000_000; // the server's limit

  /** Stores images next to the document and inserts links to them at `pos`, also if the text around it changes meanwhile. */
  function addImages(doc, files, pos) {
    const { cm } = doc;
    const place = cm.setBookmark(pos);
    enqueue(doc, async () => {
      if (doc.cm !== cm) throw new Error("The image was not added, because the editor was closed.");
      const names = [];
      try {
        for (const file of files) {
          // The connection can break before the server's own answer to this is read.
          if (file.size > MAX_IMAGE_BYTES) throw new Error("The file is too large. The limit is 30 MB.");
          const { name } = await api(`/images?path=${encodeURIComponent(doc.path)}`, {
            method: "POST", headers: { "Content-Type": file.type }, body: file,
          });
          names.push(name);
        }
      } finally { // if one fails, keep those before it
        if (doc.cm !== cm) {
          if (names.length) showToast(`The editor was closed. The image was saved as "${names.join('", "')}".`);
        } else if (names.length) {
          cm.replaceRange(names.map(imageLink).join("\n"), place.find() ?? cm.getCursor());
        }
        place.clear();
      }
    });
  }

  const imageLink = (name) =>
    `![](${name.replace(/[ %#?()<>&\\:]/g, (c) => `%${c.charCodeAt(0).toString(16).toUpperCase()}`)})`;

  const canOpenDropped = !!desktopHost?.postMessageWithAdditionalObjects;

  /** Hands dropped files to the window, which can see their paths and opens a Markdown file. */
  function openDropped(e) {
    e.preventDefault();
    const files = [...e.dataTransfer.files].filter((file) => !isImage(file));
    if (files.length) desktopHost.postMessageWithAdditionalObjects({ type: "open-dropped" }, files);
  }

  if (canOpenDropped) {
    document.addEventListener("dragover", (e) => {
      if (e.dataTransfer.types.includes("Files")) e.preventDefault(); // allows the drop
    });
    document.addEventListener("drop", (e) => {
      if (!e.defaultPrevented && e.dataTransfer.files.length) openDropped(e); // the editor has handled its own
    });
  }

  async function renderLivePreview(doc) {
    const id = ++doc.previewId;
    try {
      const data = await api("/render", { method: "POST", body: JSON.stringify({ content: doc.cm.getValue() }) });
      if (id === doc.previewId) renderDocument(doc, data.html);
    } catch (e) {
      if (id === doc.previewId) proseOf(doc).innerHTML = `<p style="color:var(--destructive)">${escapeHtml(e.message)}</p>`;
    }
  }

  /** Back to the version on disk. If it can't be read, the editor and its edits stay. */
  async function leaveEditMode(doc) {
    if (isDirty(doc) && !confirm(`"${nameOf(doc.path)}" has unsaved changes. Discard them?`)) return;
    const generation = doc.cm.changeGeneration(true);
    const data = await api(fileUrl(doc.path));
    if (doc.cm && !doc.cm.isClean(generation)) return; // typed meanwhile: nobody agreed to discard that
    showFile(doc, data);
  }

  function closeEditor(doc) {
    clearTimeout(doc.previewTimer);
    doc.previewId++; // drop a preview that is still on its way
    doc.tocObserver?.disconnect();
    doc.stopSync?.();
    doc.stopSync = null;
    doc.cm = null;
    updateDirty(doc);
    if (doc === active) updateTopbar();
  }

  async function save(doc) {
    if (!isDirty(doc)) return; // saved or discarded while this was waiting
    const { cm } = doc;
    // CodeMirror works with "\n"; keep the file's own line endings.
    const content = cm.getValue(doc.eol);
    const generation = cm.changeGeneration(true);
    const put = (baseModifiedUtc) => api(fileUrl(doc.path), {
      method: "PUT",
      body: JSON.stringify({ content, baseModifiedUtc }),
    });

    let result;
    try {
      result = await put(doc.modifiedUtc);
    } catch (e) {
      if (!e.changedOnDisk || cm !== doc.cm || !confirm(`${nameOf(doc.path)}: ${e.message}\n\nOverwrite it with your version?`)) throw e;
      result = await put(null);
    }
    doc.raw = content;
    doc.modifiedUtc = result.modifiedUtc;
    doc.savedGeneration = generation; // anything typed during the save is still unsaved
    updateDirty(doc);
    syncDraft(doc); // text typed meanwhile is now based on the new version
    showToast("Saved");
  }

  function toggleEditMode() {
    const doc = active;
    enqueue(doc, () => (doc.cm ? leaveEditMode(doc) : enterEditMode(doc)));
  }
  function saveCurrentFile() {
    const doc = active;
    enqueue(doc, () => save(doc));
  }

  els.editToggleBtn.addEventListener("click", toggleEditMode);
  els.saveBtn.addEventListener("click", saveCurrentFile);

  // ==========================================================================
  // Export
  // ==========================================================================

  const closeExportMenu = createMenu(els.exportBtn, els.exportMenu, async (item) => {
    const doc = active;
    if (doc.stale) await doc.work; // its text is being loaded
    if (doc.closed) return;
    const run = item.dataset.format === "html" ? exportHtml : exportPdf;
    run({
      markdown: doc.cm ? doc.cm.getValue(doc.eol) : doc.raw,
      path: doc.path, name: nameOf(doc.path), renderProse, toast: showToast,
    });
  });

  // ==========================================================================
  // New file
  // ==========================================================================

  els.newFileBtn.addEventListener("click", async () => {
    const path = prompt("Path for the new file (e.g. notes/idea.md):", "untitled.md");
    if (!path) return;
    try {
      const result = await api("/entries", { method: "POST", body: JSON.stringify({ path }) });
      if (!(await openFile(result.path, { edit: true }))) loadTree().catch(console.warn); // created, but the user stayed on the current document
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

  const quickOpen = createQuickOpen({ openFile, api });

  document.addEventListener("keydown", (e) => {
    const mod = (e.metaKey || e.ctrlKey) && !e.altKey; // Ctrl+Alt is AltGr, which types characters
    // keyCode too: on a Cyrillic or Armenian layout the key is another letter, but the browser still prints.
    if (mod && (e.key.toLowerCase() === "p" || e.keyCode === 80)) {
      e.preventDefault();
      quickOpen.open();
    } else if (quickOpen.isOpen()) {
      return; // the others would act on the document behind it
    } else if (mod && e.key.toLowerCase() === "k") {
      e.preventDefault();
      openMobileSidebar();
      els.searchInput.focus();
    } else if (mod && e.key.toLowerCase() === "e") {
      if (active) {
        e.preventDefault();
        toggleEditMode();
      }
    } else if (mod && e.key.toLowerCase() === "s") {
      if (active?.cm) {
        e.preventDefault();
        saveCurrentFile();
      }
    } else if (mod && !e.shiftKey && e.key.toLowerCase() === "w") {
      if (active) {
        e.preventDefault();
        closeTab(active);
      }
    } else if (e.ctrlKey && e.key === "Tab") {
      if (active) {
        e.preventDefault();
        selectTabAt(docs.indexOf(active) + (e.shiftKey ? -1 : 1));
      }
    }
  });

  window.addEventListener("beforeunload", (e) => {
    if (docs.some(isDirty)) {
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
    let path;
    try { path = decodeURIComponent(location.hash.match(/^#open=(.+)$/)?.[1] ?? ""); } catch { /* malformed %-escape */ }
    openId++; // the address changed: a file still loading must not take over
    if (path && path === active?.path) return;
    if (path && await openFile(path, { push: false })) return;
    // Nothing to open, or it failed: make the address match the document that is still open.
    if (active) history.replaceState(null, "", hashFor(active.path));
  }

  if (/Mac|iPhone|iPad/.test(navigator.platform)) {
    document.querySelectorAll("kbd").forEach((el) => { el.textContent = "⌘K"; });
  }
  applyTheme(currentTheme());
  const recovered = recoverDrafts().catch((e) => showToast(`Could not recover unsaved changes: ${e.message}`, true));
  // The file opens without waiting for the tree: scanning a huge folder can take a while.
  const treeReady = loadTree().catch((e) => showToast(`Could not load workspace: ${e.message}`, true));
  Promise.all([recovered, openFromHash()]).then(() => {
    if (!active && docs.length) activate(docs[0], false); // the address names no file: show the first recovered one
  });

  window.addEventListener("hashchange", openFromHash);
  window.addEventListener("focus", refreshTree);
  document.addEventListener("visibilitychange", () => {
    checkForChanges();
    if (document.visibilityState === "visible") refreshTree();
  });
})();
