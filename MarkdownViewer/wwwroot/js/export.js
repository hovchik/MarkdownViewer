// ============================================================================
// Export of one document to a self-contained HTML file, or to the print dialog.
//
//   exportHtml({ markdown, path, name, renderProse, toast })
//   exportPdf({ markdown, path, name, renderProse, toast })
//
//   markdown     the text to export
//   path         the document's path in the workspace, for relative links
//   name         its file name; names the HTML file
//   renderProse  (container, html, { basePath, theme, mathOutput }) => promise, settled when everything is drawn
//   toast        (message, isError) => void
//
// Both report their own errors through `toast` and never reject.
// ============================================================================

const CSP = "default-src 'none'; img-src data: https: http:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'";

// template, noscript and the elements after it can hide markup from the removal, which the browser then reads from the file.
const REMOVED = "script, iframe, object, embed, base, form, meta, link, video, audio, " +
  "template, noscript, noembed, noframes, xmp, plaintext, [attributeName$='href' i]";

// Mermaid names a single font, which exported files don't have.
const DIAGRAM_CSS = `
.mermaid svg, .mermaid svg * { font-family: var(--font-ui) !important; }
.mermaid foreignObject { overflow: visible; }`;

const PAGE_CSS = `
.export { max-width: 760px; margin: 0 auto; padding: var(--space-7) var(--space-6); }`;

// Nothing can be scrolled on paper, so whatever scrolls on screen has to wrap or shrink.
const PRINT_CSS = `
body, body * { transition: none !important; }
@media print {
  body { background: #fff !important; }
  body > :not(.export) { display: none !important; }
  .export { position: static !important; width: auto !important; contain: none !important; }
  .export pre, .export pre code.hljs, .export div { overflow: visible !important; }
  .export pre code { padding: 0; white-space: pre-wrap; overflow-wrap: anywhere; }
  .export table { display: table; overflow-wrap: anywhere; }
}`;

let running = false;

export const exportHtml = (request) => run(request, "mathml", saveHtml);
export const exportPdf = (request) => run(request, undefined, print);

async function run(request, mathOutput, finish) {
  if (running) return request.toast("Another export is still running.", true);
  running = true;
  const container = document.createElement("div");
  try {
    await render(container, request, mathOutput);
    await finish(container, request);
  } catch (e) {
    container.remove();
    request.toast(`Could not export: ${e.message}`, true);
  } finally {
    running = false;
  }
}

async function get(url, options) {
  const res = await fetch(url, options);
  if (!res.ok) throw new Error((await res.json().catch(() => null))?.error || `Request failed (${res.status})`);
  return res;
}

const getCss = async (...urls) => (await Promise.all(urls.map(async (url) => (await get(url)).text()))).join("\n");

/** Renders the document off screen: Mermaid can't measure text in a hidden element. */
async function render(container, { markdown, path, renderProse }, mathOutput) {
  const res = await get("/api/render", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ content: markdown }),
  });
  const { html } = await res.json();

  container.className = "export prose";
  container.inert = true;
  // contain: a "position: fixed" element in the document can't cover the app.
  container.style.cssText = "position: fixed; top: 0; left: -100000px; width: 696px; contain: layout paint";
  document.body.append(container);
  await renderProse(container, html, { basePath: path, theme: "light", mathOutput });
  container.querySelectorAll(".heading-anchor").forEach((el) => el.remove());
  container.inert = false;
}

// ---- HTML file --------------------------------------------------------------

async function saveHtml(container, { name, toast }) {
  const css = await getCss("/vendor/hljs/styles/github.min.css", "/css/styles.css");
  const failed = await embedImages(container);
  removeActiveContent(container);
  container.removeAttribute("style");

  const title = name.replace(/\.(md|markdown|mdx)$/i, "");
  const page = document.implementation.createHTMLDocument(title);
  page.head.insertAdjacentHTML("afterbegin",
    `<meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="${CSP}">` +
    '<meta name="viewport" content="width=device-width, initial-scale=1">');
  const style = page.createElement("style");
  style.textContent = css + PAGE_CSS + DIAGRAM_CSS;
  page.head.append(style);
  page.body.append(container); // also takes it out of the app

  const link = document.createElement("a");
  link.href = URL.createObjectURL(new Blob([`<!doctype html>\n${page.documentElement.outerHTML}`], { type: "text/html" }));
  link.download = `${title}.html`;
  link.click();
  setTimeout(() => URL.revokeObjectURL(link.href), 60_000); // the browser may still be reading it

  if (failed) toast(`Exported without ${failed} ${failed === 1 ? "image" : "images"} that could not be read.`, true);
}

/** Puts workspace images into the page itself. Returns how many could not be read. */
async function embedImages(container) {
  const images = [...container.querySelectorAll("img[src]")].filter((img) => img.src.startsWith(`${location.origin}/`));
  const results = await Promise.all(images.map(async (img) => {
    // Other sizes and variants point to files that are not in the page.
    img.removeAttribute("srcset");
    img.closest("picture")?.querySelectorAll("source").forEach((el) => el.remove());
    try {
      img.src = await toDataUrl(await (await get(img.src)).blob());
      return true;
    } catch {
      img.removeAttribute("src"); // shows the alternative text
      return false;
    }
  }));
  return results.filter((ok) => !ok).length;
}

function toDataUrl(blob) {
  if (!blob.type.startsWith("image/")) throw new Error("Not an image");
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(reader.result);
    reader.onerror = () => reject(reader.error);
    reader.readAsDataURL(blob);
  });
}

/** The second layer behind the CSP of the file. It alone stops <meta http-equiv=refresh>, which a CSP allows. */
function removeActiveContent(container) {
  container.querySelectorAll(REMOVED).forEach((el) => el.remove());
  for (const el of container.querySelectorAll("*")) {
    for (const { name, value } of [...el.attributes]) {
      // Browsers ignore spaces and control characters in "java\nscript:".
      const runs = /^on/i.test(name) || (/href$/i.test(name) && /^javascript:/i.test(value.replace(/[\0- ]/g, "")));
      if (runs) el.removeAttribute(name);
    }
  }
}

// ---- Print / PDF ------------------------------------------------------------

async function print(container, { toast }) {
  const css = await getCss("/vendor/hljs/styles/github.min.css");
  if (!await imagesAndFonts(container)) toast("Some images may be missing.", true);

  // Added after the app's own highlight.js theme, so it wins over a dark one.
  const style = document.createElement("style");
  style.textContent = css + DIAGRAM_CSS + PRINT_CSS;
  document.head.append(style);
  document.body.prepend(container); // diagrams share ids, and the first arrowhead in the page counts, even a hidden one
  const root = document.documentElement;
  const { theme } = root.dataset;
  root.dataset.theme = "light";

  // Not every browser reports the end of printing, so the next key press or click counts too.
  const listeners = new AbortController();
  const restore = () => {
    listeners.abort();
    root.dataset.theme = theme;
    style.remove();
    container.remove();
  };
  for (const event of ["afterprint", "keydown", "click"]) {
    window.addEventListener(event, restore, { capture: true, signal: listeners.signal });
  }
  try {
    window.print();
  } catch (e) {
    restore();
    throw e;
  }
}

/** Resolves to false if they are not all there after 10 seconds. An image that fails counts as done. */
async function imagesAndFonts(container) {
  const images = [...container.querySelectorAll("img")];
  images.forEach((img) => { img.loading = "eager"; });
  container.getBoundingClientRect(); // fonts are requested by layout
  let timer;
  const limit = new Promise((resolve) => { timer = setTimeout(resolve, 10_000, false); });
  const loaded = Promise.all([document.fonts.ready, ...images.map((img) => img.decode().catch(() => {}))]).then(() => true);
  const inTime = await Promise.race([loaded, limit]);
  clearTimeout(timer);
  return inTime;
}
