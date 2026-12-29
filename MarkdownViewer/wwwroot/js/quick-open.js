// ============================================================================
// Quick open: find a file by typing part of its name or path.
//
//   createQuickOpen({ openFile, api })  Returns { open(), isOpen() }.
//
//   openFile  (path) => void
//   api       (path, options) => promise of the JSON answer; rejects with a message for the user
// ============================================================================

export function createQuickOpen({ openFile, api }) {
  const dialog = document.querySelector("#quick-open");
  const input = dialog.querySelector("input");
  const list = dialog.querySelector("[role=listbox]");
  const status = dialog.querySelector("[role=status]");

  let request = new AbortController();
  let ready = Promise.resolve(); // settled when the list matches the text

  function select(option) {
    list.querySelector("[aria-selected=true]")?.setAttribute("aria-selected", "false");
    option?.setAttribute("aria-selected", "true");
    option?.scrollIntoView({ block: "nearest" });
    input.setAttribute("aria-activedescendant", option?.id ?? "");
  }

  function show(hits, message = "") {
    list.replaceChildren(...hits.map(({ path, name }, i) => {
      const option = document.createElement("li");
      option.id = `quick-open-option-${i}`;
      option.className = "quick-open__option";
      option.dataset.path = path;
      option.setAttribute("role", "option");
      option.setAttribute("aria-selected", "false");
      const nameEl = document.createElement("span");
      nameEl.textContent = name;
      const folder = document.createElement("span");
      folder.className = "quick-open__folder";
      folder.textContent = path.slice(0, -name.length - 1);
      option.append(nameEl, " ", folder);
      return option;
    }));
    input.setAttribute("aria-expanded", hits.length > 0);
    status.textContent = message;
    list.scrollTop = 0;
    select(list.firstElementChild);
  }

  async function update() {
    request.abort(); // also stops the server from walking on for the old text
    const { signal } = request = new AbortController();
    const query = input.value.trim().replaceAll("\\", "/");
    if (!query) return show([]);
    await new Promise((resolve) => setTimeout(resolve, 150));
    if (signal.aborted) return;
    if (!list.children.length) status.textContent = "Searching…"; // a large folder can take a second
    try {
      const { hits, incomplete } = await api(`/search?names=true&q=${encodeURIComponent(query)}`, { signal });
      if (signal.aborted) return;
      show(hits, incomplete ? "Not every match is shown. Type more of the name." : hits.length ? "" : "No files found.");
    } catch (e) {
      if (!signal.aborted) show([], e.message);
    }
  }

  function choose(option) {
    if (!option || !dialog.open) return;
    dialog.close();
    openFile(option.dataset.path);
  }

  input.addEventListener("input", () => { ready = update(); });
  input.addEventListener("keydown", async (e) => {
    if (e.isComposing) return;
    const selected = list.querySelector("[aria-selected=true]");
    if (e.key === "ArrowDown" || e.key === "ArrowUp") {
      e.preventDefault();
      select(e.key === "ArrowDown" ? selected?.nextElementSibling ?? list.firstElementChild
        : selected?.previousElementSibling ?? list.lastElementChild);
    } else if (e.key === "Enter") {
      e.preventDefault();
      const { signal } = request;
      await ready; // the list may still belong to the text before
      if (!signal.aborted) choose(list.querySelector("[aria-selected=true]"));
    }
  });
  list.addEventListener("mousedown", (e) => e.preventDefault()); // the text box keeps the focus
  list.addEventListener("click", (e) => choose(e.target.closest("[role=option]")));
  dialog.addEventListener("close", () => request.abort());

  return {
    open() {
      if (dialog.open) return;
      input.value = "";
      ready = update();
      dialog.showModal();
    },
    isOpen: () => dialog.open,
  };
}
