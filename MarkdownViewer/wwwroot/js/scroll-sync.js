// ============================================================================
// Keeps the Markdown source and its preview at the same place while either one is scrolled.
//
//   syncScroll(cm, preview)  cm: CodeMirror editor; preview: the scrolling element around the ".prose".
//                            Returns a function that stops it.
//
//   sourceLine(el, name)     The 1-based line in data-line, or data-end with name "end". NaN if it isn't a whole
//                            number: a document can contain these attributes itself.
// ============================================================================

export const sourceLine = (el, name = "line") => (/^\d+$/.test(el.dataset[name]) ? Number(el.dataset[name]) : NaN);

export function syncScroll(cm, preview) {
  const prose = preview.querySelector(".prose");
  const editor = cm.getWrapperElement();

  let driver = editor; // the pane the user touched last; the other one only follows
  let line = 0; // 0-based source line at the top of both panes, with a fraction
  let points = null; // [{ line, top }] in rising order, null: measure again
  let frame = 0;
  // Where this module last saw or put each pane. Our own scrolling, a tab switch and a clamped preview are no user input.
  let editorTop = cm.getScrollInfo().top;
  let previewTop = preview.scrollTop;

  /** Pairs source lines with positions in the preview. */
  function measure() {
    const lineCount = cm.lineCount();
    const origin = preview.getBoundingClientRect().top - preview.scrollTop;

    // The longest run of blocks with rising lines, so a wrong number in the document's own HTML only loses itself.
    const runs = [{ line: 0, top: 0 }]; // runs[n]: the block with the lowest line that ends a run of n + 1 blocks
    for (const el of prose.querySelectorAll("[data-line]")) {
      const block = { line: sourceLine(el) - 1, el };
      if (!(block.line > 0 && block.line < lineCount) || el.closest(".footnotes") || !el.checkVisibility()) continue;
      let n = runs.length;
      while (runs[n - 1].line >= block.line) n--;
      if (runs[n]?.line === block.line) continue; // the outermost block of a line comes first
      block.previous = runs[n - 1];
      runs[n] = block;
    }
    const run = [];
    for (let block = runs.at(-1); block; block = block.previous) run.unshift(block);

    const result = [];
    for (const { line, el, top = el.getBoundingClientRect().top - origin } of run) {
      if (top >= (result.at(-1)?.top ?? 0)) result.push({ line, top }); // the document's own styles can move blocks
    }
    result.push({ line: lineCount, top: Math.max(preview.scrollHeight, result.at(-1).top) });
    return result;
  }

  /** Converts between "line" and "top", in proportion between the two blocks around the value. */
  function convert(value, from, to) {
    points ??= measure();
    const next = points.findIndex((point) => point[from] > value);
    if (next < 1) return next ? points.at(-1)[to] : points[0][to];
    const a = points[next - 1];
    const b = points[next];
    return a[to] + (b[to] - a[to]) * (value - a[from]) / (b[from] - a[from]);
  }

  function editorLine(top) {
    const index = cm.lineAtHeight(top, "local");
    const start = cm.heightAtLine(index, "local");
    return Math.max(0, index + (top - start) / (cm.heightAtLine(index + 1, "local") - start || 1));
  }

  function editorPosition(line) {
    if (!line) return 0; // above the editor's padding
    const index = Math.floor(line);
    const start = cm.heightAtLine(index, "local");
    return start + (line - index) * (cm.heightAtLine(index + 1, "local") - start);
  }

  function placePreview() {
    preview.scrollTop = convert(line, "line", "top");
    previewTop = preview.scrollTop; // may have been limited or rounded
  }

  function sync() {
    frame = 0;
    if (!preview.clientHeight) return; // the tab was hidden meanwhile
    if (driver === editor) {
      const { top } = cm.getScrollInfo();
      if (top === editorTop) return;
      editorTop = top;
      line = editorLine(top);
      placePreview();
    } else {
      if (preview.scrollTop === previewTop) return;
      previewTop = preview.scrollTop;
      line = convert(previewTop, "top", "line");
      cm.scrollTo(null, editorPosition(line));
      editorTop = cm.getScrollInfo().top;
    }
  }

  /** Keeps the same line at the top after the layout changed, unless the preview was scrolled since. */
  function layoutChanged() {
    points = null;
    if (!preview.clientHeight) return;
    const limited = previewTop > preview.scrollHeight - preview.clientHeight; // too short until its diagrams are drawn
    if (preview.scrollTop === previewTop || limited) placePreview();
  }

  for (const pane of [editor, preview]) {
    for (const type of ["wheel", "pointerdown", "touchstart", "keydown", "focusin"]) {
      pane.addEventListener(type, () => { driver = pane; }, { capture: true, passive: true });
    }
  }
  const scrolled = (pane) => () => {
    if (pane === driver) frame ||= requestAnimationFrame(sync);
  };
  cm.on("scroll", scrolled(editor));
  preview.addEventListener("scroll", scrolled(preview));

  // Images, fonts and the window change the size. Drawing again may not: with its diagrams back, the preview is as high as before.
  const sizes = new ResizeObserver(layoutChanged);
  sizes.observe(prose);
  const renders = new MutationObserver(layoutChanged);
  renders.observe(prose, { childList: true, subtree: true });

  document.fonts.ready.then(() => cm.refresh()); // it measured its lines before its font had arrived

  return () => {
    sizes.disconnect();
    renders.disconnect();
    cancelAnimationFrame(frame);
  };
}
